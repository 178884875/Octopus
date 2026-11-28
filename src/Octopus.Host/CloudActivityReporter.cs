using Octopus.App.Remote;
using Octopus.Remote.Host;
using Octopus.Remote.Relay;

namespace Octopus.Host;

/// <summary>
/// Tracks user input and active agent turns inside the cloud container and reports
/// <c>{"type":"activity","busy":bool,"lastInputAt":&lt;unix&gt;}</c> over the relay control channel (design/cloud/01 §4.4):
/// immediately on state change or relay reconnect, otherwise every 60 seconds.
/// </summary>
internal sealed class CloudActivityReporter : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(60);

    private readonly RemoteHostRuntime _hostRuntime;
    private readonly RemoteHostService _service;
    private long _lastInputUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private volatile bool _forceReport = true;
    private bool _disposed;

    public CloudActivityReporter(RemoteHostRuntime hostRuntime, RemoteHostService service)
    {
        _hostRuntime = hostRuntime;
        _service = service;
        _service.UserInputRecorded += OnUserInput;
        _hostRuntime.Changed += OnHostRuntimeChanged;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        bool? lastBusy = null;
        long lastReportedInput = 0;
        var lastSentAt = DateTimeOffset.MinValue;

        using var timer = new PeriodicTimer(PollInterval);
        while (!cancellationToken.IsCancellationRequested)
        {
            if (_hostRuntime.RelayState == RelayLinkState.Online)
            {
                var busy = _hostRuntime.HasActiveAgentTurns;
                var inputUnix = Interlocked.Read(ref _lastInputUnixSeconds);
                var now = DateTimeOffset.UtcNow;
                var stateChanged = lastBusy != busy || _forceReport;
                var heartbeatDue = now - lastSentAt >= HeartbeatInterval;
                var freshInputDue = inputUnix != lastReportedInput && now - lastSentAt >= TimeSpan.FromSeconds(10);

                if (stateChanged || heartbeatDue || freshInputDue)
                {
                    _forceReport = false;
                    await _hostRuntime.ReportRelayActivityAsync(busy, DateTimeOffset.FromUnixTimeSeconds(inputUnix), cancellationToken).ConfigureAwait(false);
                    lastBusy = busy;
                    lastReportedInput = inputUnix;
                    lastSentAt = now;
                }
            }
            else
            {
                _forceReport = true;
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void OnUserInput()
    {
        Interlocked.Exchange(ref _lastInputUnixSeconds, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    }

    private void OnHostRuntimeChanged()
    {
        if (_hostRuntime.RelayState == RelayLinkState.Online)
        {
            _forceReport = true;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _service.UserInputRecorded -= OnUserInput;
        _hostRuntime.Changed -= OnHostRuntimeChanged;
    }
}
