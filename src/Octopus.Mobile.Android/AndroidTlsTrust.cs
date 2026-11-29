using System.Security.Cryptography.X509Certificates;
using Java.Net;
using Java.Security;
using Java.Security.Cert;
using Javax.Net.Ssl;
using Xamarin.Android.Net;
using JavaX509Certificate = Java.Security.Cert.X509Certificate;

namespace Octopus.Mobile.Android;

/// <summary>
/// Builds a single cached <see cref="SSLSocketFactory"/> that delegates TLS validation to Android's default trust
/// manager first (preserving system CAs, user-installed CAs, and <c>network_security_config.xml</c>) and falls back
/// to the bundled public root CAs loaded individually as DER certificates when the platform trust store rejects a
/// chain. This protects HarmonyOS and older Android OEM ROMs (e.g. MIUI 14 / Android 12) whose Conscrypt or
/// NetworkSecurityConfig implementations lack newer roots like ISRG Root X2 or fail to parse multi-cert PEM bundles.
/// </summary>
internal static class AndroidTlsTrust
{
    public static SSLSocketFactory? SocketFactory { get; private set; }

    public static void Initialize(X509Certificate2Collection bundledRoots)
    {
        if (bundledRoots.Count == 0)
        {
            return;
        }

        var defaultTmf = TrustManagerFactory.GetInstance(TrustManagerFactory.DefaultAlgorithm);
        if (defaultTmf is null)
        {
            return;
        }

        defaultTmf.Init((KeyStore?)null);
        var primary = FindX509TrustManager(defaultTmf.GetTrustManagers());
        if (primary is null)
        {
            return;
        }

        var keyStore = KeyStore.GetInstance(KeyStore.DefaultType);
        var certFactory = CertificateFactory.GetInstance("X.509");
        if (keyStore is null || certFactory is null)
        {
            return;
        }

        keyStore.Load(null, null);
        var loaded = 0;
        for (var i = 0; i < bundledRoots.Count; i++)
        {
            try
            {
                using var derStream = new MemoryStream(bundledRoots[i].RawData, writable: false);
                var javaCert = certFactory.GenerateCertificate(derStream);
                if (javaCert is not null)
                {
                    keyStore.SetCertificateEntry($"ca_{loaded}", javaCert);
                    loaded++;
                }
            }
            catch (Exception ex)
            {
                // Skip any single root unsupported by an older device's provider rather than losing the whole bundle.
                Diagnostics.MobileDiagnostics.Warn("NET", $"Skipped bundled root CA #{i}: {ex.Message}");
            }
        }

        if (loaded == 0)
        {
            return;
        }

        var bundledTmf = TrustManagerFactory.GetInstance(TrustManagerFactory.DefaultAlgorithm);
        if (bundledTmf is null)
        {
            return;
        }

        bundledTmf.Init(keyStore);
        var fallback = FindX509TrustManager(bundledTmf.GetTrustManagers());
        if (fallback is null)
        {
            return;
        }

        var sslContext = SSLContext.GetInstance("TLS");
        if (sslContext is null)
        {
            return;
        }

        sslContext.Init(null, [new CompositeTrustManager(primary, fallback)], null);
        SocketFactory = sslContext.SocketFactory;
    }

    private static IX509TrustManager? FindX509TrustManager(ITrustManager[]? managers)
    {
        if (managers is null)
        {
            return null;
        }

        for (var i = 0; i < managers.Length; i++)
        {
            if (managers[i] is IX509TrustManager x509)
            {
                return x509;
            }
        }

        return null;
    }

    private sealed class CompositeTrustManager : X509ExtendedTrustManager
    {
        private readonly IX509TrustManager _primary;
        private readonly IX509TrustManager _fallback;

        public CompositeTrustManager(IX509TrustManager primary, IX509TrustManager fallback)
        {
            _primary = primary;
            _fallback = fallback;
        }

        public override void CheckClientTrusted(JavaX509Certificate[]? chain, string? authType) =>
            _primary.CheckClientTrusted(chain, authType);

        public override void CheckClientTrusted(JavaX509Certificate[]? chain, string? authType, Socket? socket)
        {
            if (_primary is X509ExtendedTrustManager extended)
            {
                extended.CheckClientTrusted(chain, authType, socket);
            }
            else
            {
                _primary.CheckClientTrusted(chain, authType);
            }
        }

        public override void CheckClientTrusted(JavaX509Certificate[]? chain, string? authType, SSLEngine? engine)
        {
            if (_primary is X509ExtendedTrustManager extended)
            {
                extended.CheckClientTrusted(chain, authType, engine);
            }
            else
            {
                _primary.CheckClientTrusted(chain, authType);
            }
        }

        public override void CheckServerTrusted(JavaX509Certificate[]? chain, string? authType)
        {
            try
            {
                _primary.CheckServerTrusted(chain, authType);
            }
            catch (CertificateException primaryError)
            {
                try
                {
                    _fallback.CheckServerTrusted(chain, authType);
                }
                catch (CertificateException)
                {
                    throw primaryError;
                }
            }
        }

        public override void CheckServerTrusted(JavaX509Certificate[]? chain, string? authType, Socket? socket)
        {
            try
            {
                VerifyServer(_primary, chain, authType, socket);
            }
            catch (CertificateException primaryError)
            {
                try
                {
                    VerifyServer(_fallback, chain, authType, socket);
                }
                catch (CertificateException)
                {
                    throw primaryError;
                }
            }
        }

        public override void CheckServerTrusted(JavaX509Certificate[]? chain, string? authType, SSLEngine? engine)
        {
            try
            {
                VerifyServer(_primary, chain, authType, engine);
            }
            catch (CertificateException primaryError)
            {
                try
                {
                    VerifyServer(_fallback, chain, authType, engine);
                }
                catch (CertificateException)
                {
                    throw primaryError;
                }
            }
        }

        public override JavaX509Certificate[]? GetAcceptedIssuers() =>
            _primary.GetAcceptedIssuers() ?? [];

        private static void VerifyServer(IX509TrustManager manager, JavaX509Certificate[]? chain, string? authType, Socket? socket)
        {
            if (manager is X509ExtendedTrustManager extended)
            {
                extended.CheckServerTrusted(chain, authType, socket);
            }
            else
            {
                manager.CheckServerTrusted(chain, authType);
            }
        }

        private static void VerifyServer(IX509TrustManager manager, JavaX509Certificate[]? chain, string? authType, SSLEngine? engine)
        {
            if (manager is X509ExtendedTrustManager extended)
            {
                extended.CheckServerTrusted(chain, authType, engine);
            }
            else
            {
                manager.CheckServerTrusted(chain, authType);
            }
        }
    }
}

/// <summary>
/// <see cref="AndroidMessageHandler"/> that reuses <see cref="AndroidTlsTrust.SocketFactory"/> across requests so
/// OkHttp keeps TLS connection pooling active while honoring both platform CAs and bundled fallback roots.
/// </summary>
internal sealed class BundledRootsAndroidMessageHandler : AndroidMessageHandler
{
    protected override SSLSocketFactory? ConfigureCustomSSLSocketFactory(HttpsURLConnection? connection) =>
        AndroidTlsTrust.SocketFactory;
}
