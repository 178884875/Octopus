using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;
using Xunit;

namespace Octopus.Remote.Tests;

public class RelayHttpTests
{
    [Fact]
    public void Custom_roots_validator_accepts_when_no_ssl_policy_errors()
    {
        var validator = RelayHttp.CreateCustomRootsValidator(new X509Certificate2Collection());
        Assert.True(validator(new object(), certificate: null, chain: null, SslPolicyErrors.None));
    }

    [Fact]
    public void Custom_roots_validator_never_bypasses_hostname_or_missing_certificate_errors()
    {
        using var certs = TestCertificateChain.Create("octoterm.si");
        var roots = RelayHttp.LoadPemCertificates(certs.Root.ExportCertificatePem());
        var validator = RelayHttp.CreateCustomRootsValidator(roots);

        using var serverChain = BuildUntrustedChain(certs.Leaf, certs.Intermediate);
        Assert.False(validator(new object(), certs.Leaf, serverChain, SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.False(validator(
            new object(),
            certs.Leaf,
            serverChain,
            SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors));
        Assert.False(validator(new object(), certs.Leaf, serverChain, SslPolicyErrors.RemoteCertificateNotAvailable));
        Assert.False(validator(new object(), certificate: null, serverChain, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void Custom_roots_validator_trusts_leaf_and_intermediate_chaining_to_bundled_pem_root()
    {
        using var certs = TestCertificateChain.Create("octoterm.si");
        var roots = RelayHttp.LoadPemCertificates(certs.Root.ExportCertificatePem());
        Assert.Single(roots);

        var validator = RelayHttp.CreateCustomRootsValidator(roots);
        using var serverChain = BuildUntrustedChain(certs.Leaf, certs.Intermediate);

        Assert.True(validator(new object(), certs.Leaf, serverChain, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void Custom_roots_validator_rejects_chain_signed_by_untrusted_root()
    {
        using var certs = TestCertificateChain.Create("octoterm.si");
        using var otherRoot = TestCertificateChain.Create("other.example.com");
        var roots = RelayHttp.LoadPemCertificates(otherRoot.Root.ExportCertificatePem());
        var validator = RelayHttp.CreateCustomRootsValidator(roots);

        using var serverChain = BuildUntrustedChain(certs.Leaf, certs.Intermediate);

        Assert.False(validator(new object(), certs.Leaf, serverChain, SslPolicyErrors.RemoteCertificateChainErrors));

        var emptyValidator = RelayHttp.CreateCustomRootsValidator(RelayHttp.LoadPemCertificates("   \n\t  "));
        Assert.False(emptyValidator(new object(), certs.Leaf, serverChain, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void ConfigureWebSocket_applies_callback_only_to_wss_addresses()
    {
        var previous = RelayHttp.WebSocketCertificateValidationCallback;
        try
        {
            var callback = new RemoteCertificateValidationCallback(static (_, _, _, errors) => errors == SslPolicyErrors.None);
            RelayHttp.WebSocketCertificateValidationCallback = callback;

            using var wssSocket = new ClientWebSocket();
            RelayHttp.ConfigureWebSocket(wssSocket.Options, new Uri("wss://octoterm.si/v1/tunnels/abc"));
            Assert.Same(callback, wssSocket.Options.RemoteCertificateValidationCallback);

            using var wsSocket = new ClientWebSocket();
            RelayHttp.ConfigureWebSocket(wsSocket.Options, new Uri("ws://192.168.1.10:8080/octopus/v1"));
            Assert.Null(wsSocket.Options.RemoteCertificateValidationCallback);
        }
        finally
        {
            RelayHttp.WebSocketCertificateValidationCallback = previous;
        }
    }

    [Fact]
    public void Android_bundled_ca_roots_has_no_blank_lines_and_contains_isrg_roots()
    {
        var pemPath = FindAndroidCaRootsPem();
        var pem = File.ReadAllText(pemPath);

        // Pre-June-2025 Android Conscrypt (Android <= 12, MIUI 14, HarmonyOS) checks buffer[0] == '-' in
        // OpenSSLX509CertificateFactory.generateItem() without skipping blank lines or comments, silently stopping
        // after the first certificate when blocks are separated by blank lines.
        Assert.DoesNotContain("\r", pem, StringComparison.Ordinal);
        Assert.DoesNotContain("\n\n", pem, StringComparison.Ordinal);
        Assert.StartsWith("-----BEGIN CERTIFICATE-----\n", pem, StringComparison.Ordinal);

        const string endMarker = "-----END CERTIFICATE-----\n";
        var cursor = 0;
        var blockCount = 0;
        while (cursor < pem.Length)
        {
            Assert.True(
                pem.AsSpan(cursor).StartsWith("-----BEGIN CERTIFICATE-----\n", StringComparison.Ordinal),
                $"Expected PEM header immediately at offset {cursor}.");
            var endIndex = pem.IndexOf(endMarker, cursor, StringComparison.Ordinal);
            Assert.True(endIndex > cursor, $"Missing PEM footer after offset {cursor}.");
            cursor = endIndex + endMarker.Length;
            blockCount++;
        }

        var roots = RelayHttp.LoadPemCertificates(pem);
        Assert.Equal(blockCount, roots.Count);
        Assert.Contains(roots, c => c.Subject.Contains("CN=ISRG Root X1", StringComparison.Ordinal));
        Assert.Contains(roots, c => c.Subject.Contains("CN=ISRG Root X2", StringComparison.Ordinal));
    }

    private static string FindAndroidCaRootsPem()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Octopus.Mobile.Android", "Resources", "raw", "ca_roots.pem");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new FileNotFoundException("Could not locate src/Octopus.Mobile.Android/Resources/raw/ca_roots.pem from test output directory.");
    }

    [Fact]
    public void Quic_relay_tls_configuration_uses_standard_verification_by_default_without_permissive_override()
    {
        var previous = RelayHttp.WebSocketCertificateValidationCallback;
        try
        {
            RelayHttp.WebSocketCertificateValidationCallback = null;

            var ssl = GetQuicRelaySslOptions(new Uri("quic://relay.example.com:8443"));
            Assert.Equal("relay.example.com", ssl.TargetHost);
            Assert.NotNull(ssl.ApplicationProtocols);
            Assert.Contains(RelaySockets.QuicRelayAlpn, ssl.ApplicationProtocols!);
            Assert.Null(ssl.RemoteCertificateValidationCallback);
        }
        finally
        {
            RelayHttp.WebSocketCertificateValidationCallback = previous;
        }
    }

    [Fact]
    public void Quic_and_websocket_relay_tls_share_configured_custom_roots_trust_policy_and_enforce_hostname_and_chain_checks()
    {
        var previous = RelayHttp.WebSocketCertificateValidationCallback;
        try
        {
            using var trusted = TestCertificateChain.Create("relay.example.com");
            using var untrusted = TestCertificateChain.Create("other.example.com");
            var roots = RelayHttp.LoadPemCertificates(trusted.Root.ExportCertificatePem());
            var validator = RelayHttp.CreateCustomRootsValidator(roots);
            RelayHttp.WebSocketCertificateValidationCallback = validator;

            using var wssSocket = new ClientWebSocket();
            RelayHttp.ConfigureWebSocket(wssSocket.Options, new Uri("wss://relay.example.com/v1/tunnel/abc"));
            Assert.Same(validator, wssSocket.Options.RemoteCertificateValidationCallback);

            var quicSsl = GetQuicRelaySslOptions(new Uri("quic://relay.example.com:8443"));
            Assert.Equal("relay.example.com", quicSsl.TargetHost);
            Assert.Same(validator, quicSsl.RemoteCertificateValidationCallback);

            var quicValidator = quicSsl.RemoteCertificateValidationCallback!;
            using var trustedChain = BuildUntrustedChain(trusted.Leaf, trusted.Intermediate);
            using var untrustedChain = BuildUntrustedChain(untrusted.Leaf, untrusted.Intermediate);

            Assert.True(quicValidator(new object(), trusted.Leaf, trustedChain, SslPolicyErrors.None));
            Assert.True(quicValidator(new object(), trusted.Leaf, trustedChain, SslPolicyErrors.RemoteCertificateChainErrors));
            Assert.False(quicValidator(new object(), untrusted.Leaf, untrustedChain, SslPolicyErrors.RemoteCertificateChainErrors));
            Assert.False(quicValidator(new object(), trusted.Leaf, trustedChain, SslPolicyErrors.RemoteCertificateNameMismatch));
            Assert.False(quicValidator(
                new object(),
                trusted.Leaf,
                trustedChain,
                SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors));
            Assert.False(quicValidator(new object(), trusted.Leaf, trustedChain, SslPolicyErrors.RemoteCertificateNotAvailable));
            Assert.False(quicValidator(new object(), certificate: null, trustedChain, SslPolicyErrors.RemoteCertificateChainErrors));
        }
        finally
        {
            RelayHttp.WebSocketCertificateValidationCallback = previous;
        }
    }

    [Fact]
    public void Clearing_custom_trust_callback_restores_standard_tls_verification_for_both_websocket_and_quic()
    {
        var previous = RelayHttp.WebSocketCertificateValidationCallback;
        try
        {
            RelayHttp.WebSocketCertificateValidationCallback = static (_, _, _, errors) => errors == SslPolicyErrors.None;
            RelayHttp.WebSocketCertificateValidationCallback = null;

            using var wssSocket = new ClientWebSocket();
            RelayHttp.ConfigureWebSocket(wssSocket.Options, new Uri("wss://relay.example.com/v1/host"));
            Assert.Null(wssSocket.Options.RemoteCertificateValidationCallback);

            var quicSsl = GetQuicRelaySslOptions(new Uri("quic://relay.example.com:8443"));
            Assert.Null(quicSsl.RemoteCertificateValidationCallback);
        }
        finally
        {
            RelayHttp.WebSocketCertificateValidationCallback = previous;
        }
    }

    [Fact]
    public void Quic_tls_failure_cache_is_endpoint_scoped_bounded_expires_on_ttl_and_invalidates_on_validator_change()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var cache = new QuicTlsFailureCache(clock, ttl: TimeSpan.FromMinutes(5), maxEntries: 3);

        var ep1 = new Uri("quic://relay-a.example.com:8443");
        var ep2 = new Uri("quic://relay-b.example.com:8443");
        var ep3 = new Uri("quic://relay-c.example.com:8443");
        var ep4 = new Uri("quic://relay-d.example.com:8443");

        cache.RecordFailure(ep1, currentValidator: null, "tls failed ep1");
        Assert.True(cache.ShouldSkip(new Uri("quic://RELAY-A.example.com:8443/ignored"), currentValidator: null));
        Assert.False(cache.ShouldSkip(ep2, currentValidator: null));
        Assert.True(cache.TryGetDiagnostic(ep1, out var diag));
        Assert.Equal("tls failed ep1", diag);

        // Changing the active trust validator invalidates the cached failure so QUIC retries with the new policy.
        RemoteCertificateValidationCallback customValidator = static (_, _, _, e) => e == SslPolicyErrors.None;
        Assert.False(cache.ShouldSkip(ep1, customValidator));
        Assert.Equal(0, cache.Count);

        // Bounded capacity evicts the oldest entry when full.
        cache.RecordFailure(ep1, null, "d1");
        clock.Advance(TimeSpan.FromSeconds(10));
        cache.RecordFailure(ep2, null, "d2");
        clock.Advance(TimeSpan.FromSeconds(10));
        cache.RecordFailure(ep3, null, "d3");
        clock.Advance(TimeSpan.FromSeconds(10));
        cache.RecordFailure(ep4, null, "d4");
        Assert.Equal(3, cache.Count);
        Assert.False(cache.ShouldSkip(ep1, null));
        Assert.True(cache.ShouldSkip(ep2, null));
        Assert.True(cache.ShouldSkip(ep3, null));
        Assert.True(cache.ShouldSkip(ep4, null));

        // Advancing past TTL expires remaining entries so QUIC is retried.
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(cache.ShouldSkip(ep2, null));
        Assert.False(cache.ShouldSkip(ep3, null));
        Assert.False(cache.ShouldSkip(ep4, null));
    }

    [Fact]
    public async Task Quic_tls_failure_caches_endpoint_emits_diagnostic_and_falls_back_to_websocket_while_non_tls_errors_retry()
    {
        var ct = TestContext.Current.CancellationToken;
        var previousDialer = RelaySockets.QuicTunnelDialer;
        var previousDiagnostic = RelaySockets.QuicTlsDiagnostic;
        RelaySockets.QuicTlsFailures.Clear();

        try
        {
            var diagnostics = new List<string>();
            RelaySockets.QuicTlsDiagnostic = msg => { lock (diagnostics) diagnostics.Add(msg); };

            var quicAttempts = 0;
            RelaySockets.QuicTunnelDialer = (ep, _, _, _, _) =>
            {
                Interlocked.Increment(ref quicAttempts);
                return Task.FromException<Octopus.Remote.Transport.IMessageTransport?>(
                    new AuthenticationException("Synthetic self-signed certificate rejected."));
            };

            await using var relay = new FakeRelay
            {
                SelfHostedAccessKey = "synthetic-relay-key",
                QuicEndpoint = "quic://selfhosted.example.invalid:8443",
            };
            RelayCapabilitiesCache.Invalidate(relay.Endpoint.Url);

            using var host = DeviceIdentity.Create();
            using var device = DeviceIdentity.Create();
            await using var link = new RelayHostLink(relay.Endpoint, host, () => "Host", async transport =>
            {
                await using var channel = await SecureChannel.AcceptAsync(
                    transport,
                    host,
                    new DeviceDescription("Host", DeviceKind.Desktop),
                    new Door { Paired = { device.PublicKey } });
                while (await channel.ReceiveAsync() is { } message)
                {
                    await channel.SendAsync(Encoding.UTF8.GetBytes("ws-echo:" + Encoding.UTF8.GetString(message)));
                }
            })
            { RetryPause = TimeSpan.FromMilliseconds(50) };
            link.Start();

            var deadline = Environment.TickCount64 + 10_000;
            while (link.State != RelayLinkState.Online && Environment.TickCount64 < deadline)
            {
                await Task.Delay(15, ct);
            }
            Assert.Equal(RelayLinkState.Online, link.State);

            // First connection hits QUIC TLS failure, records negative cache + diagnostic, and falls back to WebSocket.
            var transport1 = await RelayDialer.ConnectAsync(relay.Endpoint, host.Id, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            await using (var ch1 = await SecureChannel.ConnectAsync(
                transport1,
                device,
                new DeviceDescription("Device", DeviceKind.Desktop),
                PeerExpectation.Paired(host.PublicKey)).WaitAsync(TimeSpan.FromSeconds(10), ct))
            {
                await ch1.SendAsync("ping1"u8.ToArray(), ct);
                var reply1 = Encoding.UTF8.GetString((await ch1.ReceiveAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct))!);
                Assert.Equal("ws-echo:ping1", reply1);
            }

            var attemptsAfterFirst = Volatile.Read(ref quicAttempts);
            Assert.True(attemptsAfterFirst >= 1);
            Assert.NotEmpty(diagnostics);
            Assert.Contains(diagnostics, d => d.Contains("selfhosted.example.invalid:8443", StringComparison.OrdinalIgnoreCase)
                && d.Contains("WebSocket", StringComparison.OrdinalIgnoreCase));

            // Second connection to the same endpoint skips QUIC entirely via the negative cache and uses WebSocket directly.
            var transport2 = await RelayDialer.ConnectAsync(relay.Endpoint, host.Id, ct).WaitAsync(TimeSpan.FromSeconds(10), ct);
            await using (var ch2 = await SecureChannel.ConnectAsync(
                transport2,
                device,
                new DeviceDescription("Device", DeviceKind.Desktop),
                PeerExpectation.Paired(host.PublicKey)).WaitAsync(TimeSpan.FromSeconds(10), ct))
            {
                await ch2.SendAsync("ping2"u8.ToArray(), ct);
                var reply2 = Encoding.UTF8.GetString((await ch2.ReceiveAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct))!);
                Assert.Equal("ws-echo:ping2", reply2);
            }
            Assert.Equal(attemptsAfterFirst, Volatile.Read(ref quicAttempts));

            // A different endpoint with a transient non-TLS IOException is NOT negatively cached and retries QUIC.
            var otherEndpoint = new Uri("quic://transient.example.invalid:8443");
            var nonTlsAttempts = 0;
            RelaySockets.QuicTunnelDialer = (_, _, _, _, _) =>
            {
                Interlocked.Increment(ref nonTlsAttempts);
                return Task.FromException<Octopus.Remote.Transport.IMessageTransport?>(new IOException("synthetic timeout"));
            };
            Assert.Null(await RelaySockets.TryConnectQuicTunnelAsync(otherEndpoint, "0123456789abcdef", "device", "tok", ct));
            Assert.Null(await RelaySockets.TryConnectQuicTunnelAsync(otherEndpoint, "0123456789abcdef", "device", "tok", ct));
            Assert.Equal(2, Volatile.Read(ref nonTlsAttempts));
        }
        finally
        {
            RelaySockets.QuicTunnelDialer = previousDialer;
            RelaySockets.QuicTlsDiagnostic = previousDiagnostic;
            RelaySockets.QuicTlsFailures.Clear();
        }
    }

    [Fact]
    public async Task Quic_tls_diagnostics_and_cache_key_normalize_endpoint_omit_userinfo_and_use_bounded_error_categories()
    {
        var ct = TestContext.Current.CancellationToken;
        var previousDialer = RelaySockets.QuicTunnelDialer;
        var previousDiagnostic = RelaySockets.QuicTlsDiagnostic;
        RelaySockets.QuicTlsFailures.Clear();

        try
        {
            const string userMarker = "synthetic-user-marker";
            const string passMarker = "synthetic-pass-marker";
            const string rawExceptionMarker = "synthetic-raw-exception-marker";

            var endpointWithUserInfo = new Uri($"quic://{userMarker}:{passMarker}@RELAY-NORM.example.invalid:8443/ignored/path?q=1#frag");
            var plainEndpoint = new Uri("quic://relay-norm.example.invalid:8443");
            var ipv6WithUserInfo = new Uri($"quic://{userMarker}:{passMarker}@[2001:db8::1]:8443/path");

            Assert.Equal("quic://relay-norm.example.invalid:8443", QuicTlsFailureCache.NormalizeEndpointKey(endpointWithUserInfo));
            Assert.Equal("quic://relay-norm.example.invalid:8443", QuicTlsFailureCache.NormalizeEndpointKey(plainEndpoint));
            Assert.Equal("quic://[2001:db8::1]:8443", QuicTlsFailureCache.NormalizeEndpointKey(ipv6WithUserInfo));

            // RelayServerInfo.TryGetQuicUri strips user-info and path/query/fragment to normalized scheme/host/port.
            var advertisedInfo = new RelayServerInfo(1, "self-hosted", "TestRelay", ["access_key"], ["quic", "ws"], QuicEndpoint: endpointWithUserInfo.AbsoluteUri);
            var parsedQuicUri = advertisedInfo.TryGetQuicUri();
            Assert.NotNull(parsedQuicUri);
            Assert.Equal("quic://relay-norm.example.invalid:8443", parsedQuicUri!.AbsoluteUri.TrimEnd('/'));
            Assert.Equal("", parsedQuicUri.UserInfo);

            // ClassifyTlsFailure always maps to the bounded public category allowlist and never returns raw text.
            var plainAuthCat = RelaySockets.ClassifyTlsFailure(new AuthenticationException(rawExceptionMarker));
            var cryptoCat = RelaySockets.ClassifyTlsFailure(new AuthenticationException(rawExceptionMarker, new CryptographicException("inner-crypto")));
            var aggregateCat = RelaySockets.ClassifyTlsFailure(new AggregateException(new AuthenticationException(rawExceptionMarker)));
            var fallbackCat = RelaySockets.ClassifyTlsFailure(new IOException(rawExceptionMarker));
            Assert.Equal(RelaySockets.TlsCategoryAuthenticationFailed, plainAuthCat);
            Assert.Equal(RelaySockets.TlsCategoryCertificateError, cryptoCat);
            Assert.Equal(RelaySockets.TlsCategoryAuthenticationFailed, aggregateCat);
            Assert.Equal(RelaySockets.TlsCategoryVerificationFailed, fallbackCat);
            foreach (var cat in new[] { plainAuthCat, cryptoCat, aggregateCat, fallbackCat })
            {
                Assert.Contains(cat, RelaySockets.AllowedTlsErrorCategories);
                Assert.DoesNotContain(rawExceptionMarker, cat, StringComparison.OrdinalIgnoreCase);
            }
            if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            {
                var callbackCat = RelaySockets.ClassifyTlsFailure(
                    new AuthenticationException(rawExceptionMarker, new QuicException(QuicError.CallbackError, null, rawExceptionMarker)));
                var handshakeCat = RelaySockets.ClassifyTlsFailure(
                    new AuthenticationException(rawExceptionMarker, new QuicException(QuicError.InternalError, null, rawExceptionMarker)));
                Assert.Equal(RelaySockets.TlsCategoryCallbackError, callbackCat);
                Assert.Equal(RelaySockets.TlsCategoryHandshakeFailed, handshakeCat);
                Assert.Contains(callbackCat, RelaySockets.AllowedTlsErrorCategories);
                Assert.Contains(handshakeCat, RelaySockets.AllowedTlsErrorCategories);
            }

            var diagnostics = new List<string>();
            RelaySockets.QuicTlsDiagnostic = msg => { lock (diagnostics) diagnostics.Add(msg); };

            var attempts = 0;
            RelaySockets.QuicTunnelDialer = (_, _, _, _, _) =>
            {
                Interlocked.Increment(ref attempts);
                return Task.FromException<Octopus.Remote.Transport.IMessageTransport?>(
                    new AuthenticationException(
                        rawExceptionMarker,
                        new CryptographicException("synthetic-inner-crypto-marker")));
            };

            Assert.Null(await RelaySockets.TryConnectQuicTunnelAsync(endpointWithUserInfo, "0123456789abcdef", "device", "tok", ct));
            Assert.Equal(1, Volatile.Read(ref attempts));

            // Plain normalized endpoint hits the same negative cache entry without a second dial.
            Assert.Null(await RelaySockets.TryConnectQuicTunnelAsync(plainEndpoint, "0123456789abcdef", "device", "tok", ct));
            Assert.Equal(1, Volatile.Read(ref attempts));

            var emitted = Assert.Single(diagnostics);
            Assert.True(RelaySockets.QuicTlsFailures.TryGetDiagnostic(plainEndpoint, out var retained));
            Assert.Equal(emitted, retained);

            foreach (var diag in new[] { emitted, retained })
            {
                Assert.Contains("quic://relay-norm.example.invalid:8443", diag, StringComparison.Ordinal);
                Assert.Contains("WebSocket", diag, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("tls_certificate_error", diag, StringComparison.Ordinal);
                Assert.DoesNotContain(userMarker, diag, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(passMarker, diag, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("@", diag, StringComparison.Ordinal);
                Assert.DoesNotContain(rawExceptionMarker, diag, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("synthetic-inner-crypto-marker", diag, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            RelaySockets.QuicTunnelDialer = previousDialer;
            RelaySockets.QuicTlsDiagnostic = previousDiagnostic;
            RelaySockets.QuicTlsFailures.Clear();
        }
    }

    private static SslClientAuthenticationOptions GetQuicRelaySslOptions(Uri quicEndpoint)
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            var options = RelaySockets.CreateQuicTunnelOptions(quicEndpoint);
            Assert.Equal(new DnsEndPoint(quicEndpoint.Host, quicEndpoint.Port), options.RemoteEndPoint);
            return options.ClientAuthenticationOptions;
        }

        throw new PlatformNotSupportedException("QUIC relay options require Linux, Windows, or macOS.");
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    [Fact]
    public async Task Quic_relay_tunnel_rejects_untrusted_self_signed_certificate_by_default()
    {
        if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            await RunQuicUntrustedCertificateTestAsync();
        }
    }

    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("macos")]
    private static async Task RunQuicUntrustedCertificateTestAsync()
    {
        if (!QuicListener.IsSupported || !QuicConnection.IsSupported)
        {
            return;
        }

        var previous = RelayHttp.WebSocketCertificateValidationCallback;
        RelayHttp.WebSocketCertificateValidationCallback = null;
        try
        {
            using var serverCert = CreateSelfSignedServerCertificate("127.0.0.1");
            await using var listener = await QuicListener.ListenAsync(new QuicListenerOptions
            {
                ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
                ApplicationProtocols = [RelaySockets.QuicRelayAlpn],
                ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
                {
                    DefaultStreamErrorCode = 0x0A,
                    DefaultCloseErrorCode = 0x0B,
                    ServerAuthenticationOptions = new SslServerAuthenticationOptions
                    {
                        ApplicationProtocols = [RelaySockets.QuicRelayAlpn],
                        ServerCertificate = serverCert,
                    },
                }),
            }, TestContext.Current.CancellationToken);

            var acceptedAny = 0;
            using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var acceptTask = Task.Run(async () =>
            {
                try
                {
                    await using var conn = await listener.AcceptConnectionAsync(acceptCts.Token);
                    Interlocked.Increment(ref acceptedAny);
                    await using var stream = await conn.AcceptInboundStreamAsync(acceptCts.Token);
                    var reqLen = new byte[4];
                    await stream.ReadExactlyAsync(reqLen, acceptCts.Token);
                    var reqBody = new byte[System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(reqLen)];
                    await stream.ReadExactlyAsync(reqBody, acceptCts.Token);
                    var okBytes = """{"ok":true}"""u8.ToArray();
                    var hdr = new byte[4];
                    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(hdr, okBytes.Length);
                    await stream.WriteAsync(hdr, acceptCts.Token);
                    await stream.WriteAsync(okBytes, acceptCts.Token);
                }
                catch (OperationCanceledException) { }
                catch (QuicException) { }
            }, acceptCts.Token);

            var quicUri = new Uri($"quic://127.0.0.1:{listener.LocalEndPoint.Port}");
            var transport = await RelaySockets.TryConnectQuicTunnelAsync(
                quicUri,
                "0123456789abcdef",
                "device",
                "synthetic-token",
                TestContext.Current.CancellationToken);

            acceptCts.Cancel();
            await acceptTask;

            if (transport is not null)
            {
                await transport.DisposeAsync();
            }

            Assert.Null(transport);
            Assert.Equal(0, Volatile.Read(ref acceptedAny));
        }
        finally
        {
            RelayHttp.WebSocketCertificateValidationCallback = previous;
        }
    }

    private static X509Certificate2 CreateSelfSignedServerCertificate(string hostOrIp)
    {
        var now = DateTimeOffset.UtcNow;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest($"CN={hostOrIp}", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var san = new SubjectAlternativeNameBuilder();
        if (IPAddress.TryParse(hostOrIp, out var ip))
        {
            san.AddIpAddress(ip);
        }
        else
        {
            san.AddDnsName(hostOrIp);
        }
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(now.AddHours(-1), now.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), password: null);
    }

    private static X509Chain BuildUntrustedChain(X509Certificate2 leaf, X509Certificate2 intermediate)
    {
        var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        _ = chain.ChainPolicy.ExtraStore.Add(intermediate);
        var trustedBySystem = chain.Build(leaf);
        Assert.False(trustedBySystem);
        return chain;
    }

    private sealed class TestCertificateChain : IDisposable
    {
        private TestCertificateChain(X509Certificate2 root, X509Certificate2 intermediate, X509Certificate2 leaf)
        {
            Root = root;
            Intermediate = intermediate;
            Leaf = leaf;
        }

        public X509Certificate2 Root { get; }

        public X509Certificate2 Intermediate { get; }

        public X509Certificate2 Leaf { get; }

        public static TestCertificateChain Create(string dnsName)
        {
            var now = DateTimeOffset.UtcNow;

            using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var rootRequest = new CertificateRequest($"CN=Octopus Test Root ({dnsName})", rootKey, HashAlgorithmName.SHA256);
            rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            rootRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(rootRequest.PublicKey, false));
            using var rootWithKey = rootRequest.CreateSelfSigned(now.AddDays(-1), now.AddDays(30));

            using var intermediateKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var intermediateRequest = new CertificateRequest($"CN=Octopus Test Intermediate ({dnsName})", intermediateKey, HashAlgorithmName.SHA256);
            intermediateRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
            intermediateRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            intermediateRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(intermediateRequest.PublicKey, false));
            intermediateRequest.CertificateExtensions.Add(
                X509AuthorityKeyIdentifierExtension.CreateFromCertificate(
                    rootWithKey,
                    includeKeyIdentifier: true,
                    includeIssuerAndSerial: false));
            using var intermediatePublic = intermediateRequest.Create(rootWithKey, now.AddHours(-12), now.AddDays(20), CreateSerialNumber());
            using var intermediateWithKey = intermediatePublic.CopyWithPrivateKey(intermediateKey);

            using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var leafRequest = new CertificateRequest($"CN={dnsName}", leafKey, HashAlgorithmName.SHA256);
            leafRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            leafRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") },
                critical: false));
            leafRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(leafRequest.PublicKey, false));
            leafRequest.CertificateExtensions.Add(
                X509AuthorityKeyIdentifierExtension.CreateFromCertificate(
                    intermediatePublic,
                    includeKeyIdentifier: true,
                    includeIssuerAndSerial: false));
            var sanBuilder = new SubjectAlternativeNameBuilder();
            sanBuilder.AddDnsName(dnsName);
            leafRequest.CertificateExtensions.Add(sanBuilder.Build());
            using var leafPublic = leafRequest.Create(intermediateWithKey, now.AddHours(-6), now.AddDays(10), CreateSerialNumber());

            return new TestCertificateChain(
                X509CertificateLoader.LoadCertificate(rootWithKey.RawData),
                X509CertificateLoader.LoadCertificate(intermediatePublic.RawData),
                X509CertificateLoader.LoadCertificate(leafPublic.RawData));
        }

        public void Dispose()
        {
            Leaf.Dispose();
            Intermediate.Dispose();
            Root.Dispose();
        }

        private static byte[] CreateSerialNumber()
        {
            var serial = RandomNumberGenerator.GetBytes(16);
            serial[0] = (byte)((serial[0] & 0x7F) | 0x01);
            return serial;
        }
    }
}
