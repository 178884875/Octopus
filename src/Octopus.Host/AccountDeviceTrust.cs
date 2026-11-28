using System.Security.Cryptography;
using Octopus.App.Remote;
using Octopus.Remote.Relay;
using Octopus.Remote.Security;

namespace Octopus.Host;

/// <summary>
/// Verifies whether an incoming peer device belongs to the same Octopus account as this cloud host by consulting
/// <c>GET /v1/devices</c> (cached 60 seconds, force-refreshed once on miss; design/cloud/01 §7.2).
/// </summary>
internal sealed class AccountDeviceTrust(RelayAccess relay) : IDisposable
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private List<byte[]> _trustedKeys = [];

    public async Task<bool> IsTrustedAsync(DevicePublicKey peerKey, DeviceDescription description, CancellationToken cancellationToken)
    {
        if (await MatchesCachedAsync(peerKey, forceRefresh: false, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        // Cache miss: refresh once immediately in case the user just signed in on a new device.
        return await MatchesCachedAsync(peerKey, forceRefresh: true, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> MatchesCachedAsync(DevicePublicKey peerKey, bool forceRefresh, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (forceRefresh || DateTimeOffset.UtcNow - _cachedAt >= CacheLifetime)
            {
                await RefreshLockedAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var candidate in _trustedKeys)
            {
                if (candidate.Length == peerKey.Bytes.Length && CryptographicOperations.FixedTimeEquals(candidate, peerKey.Bytes))
                {
                    return true;
                }
            }

            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RefreshLockedAsync(CancellationToken cancellationToken)
    {
        var endpoint = await relay.GetAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        if (endpoint is null)
        {
            _trustedKeys = [];
            return;
        }

        IReadOnlyList<RelayDevice> devices;
        try
        {
            devices = await RelayAccountClient.ListDevicesAsync(endpoint, cancellationToken).ConfigureAwait(false);
        }
        catch (RelayException)
        {
            // Keep the previous cache on transient relay error rather than dropping known devices.
            return;
        }

        var keys = new List<byte[]>(devices.Count);
        foreach (var device in devices)
        {
            if (device.Current || string.IsNullOrWhiteSpace(device.PublicKey)) continue;
            try
            {
                var raw = Convert.FromBase64String(device.PublicKey);
                if (raw.Length == DevicePublicKey.Length) keys.Add(raw);
            }
            catch (FormatException)
            {
            }
        }

        _trustedKeys = keys;
        _cachedAt = DateTimeOffset.UtcNow;
    }

    public void Invalidate()
    {
        _cachedAt = DateTimeOffset.MinValue;
    }

    public void Dispose() => _gate.Dispose();
}
