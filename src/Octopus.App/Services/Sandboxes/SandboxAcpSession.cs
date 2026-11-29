using System.Text;
using System.Text.Json;
using Octopus.Acp.Dialects;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Acp.Transport;
using Octopus.Core.Projects;
using Octopus.Sandbox;

namespace Octopus.App.Services.Sandboxes;

/// <summary>
/// NDJSON-over-sandbox-stdio <see cref="IAcpTransport"/> wrapping a Docker/Podman non-TTY multiplexed exec stream.
/// </summary>
public sealed class SandboxAcpTransport(
    ISandboxStdioConnection connection,
    Action<string>? onStderrChunk = null,
    int maxLineBytes = NdjsonLineFramer.DefaultMaxLineBytes) : IAcpTransport
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly NdjsonLineFramer _framer = new(maxLineBytes);

    public int MaxLineBytes => _framer.MaxLineBytes;

    public async Task SendAsync(string jsonLine, CancellationToken cancellationToken)
    {
        var bytes = Utf8NoBom.GetBytes(jsonLine + "\n");
        await connection.WriteStdinAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    public async Task RunReceiveLoopAsync(
        Action<JsonDocument> onMessage,
        Action<string> onOtherLine,
        Action<OversizedAcpLine> onOversized,
        CancellationToken cancellationToken)
    {
        await connection.ReadLoopAsync(
            onStdout: chunk => _framer.Feed(chunk.Span, onMessage, onOtherLine, onOversized),
            onStderr: chunk =>
            {
                if (onStderrChunk is not null && !chunk.IsEmpty)
                {
                    onStderrChunk(Encoding.UTF8.GetString(chunk.Span));
                }
            },
            cancellationToken).ConfigureAwait(false);
        _framer.Complete(onMessage, onOtherLine, onOversized);
    }

    public ValueTask DisposeAsync() => connection.DisposeAsync();
}

/// <summary>
/// Runs an ACP GUI conversation directly inside a sandbox container over non-TTY multiplexed stdio
/// (without mounting host credentials or exposing host filesystem/terminal handlers).
/// </summary>
public sealed class SandboxAcpSession(
    ISandboxManager sandboxes,
    Project project,
    ProjectWorkspace? workspace,
    AcpLaunchPlan plan,
    IAcpDialect dialect,
    AcpSessionCallbacks callbacks) : IAcpSession
{
    private const int MaxStderrChars = 32 * 1024;
    private static readonly HashSet<string> BlockedHostEnvKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "HOME", "USER", "LOGNAME", "SHELL", "PWD", "OLDPWD",
        "TMPDIR", "TEMP", "TMP", "SSH_AUTH_SOCK", "SSH_AGENT_PID",
        "DISPLAY", "WAYLAND_DISPLAY", "DBUS_SESSION_BUS_ADDRESS",
        "XDG_RUNTIME_DIR", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME",
        "TERM_PROGRAM", "TERM_SESSION_ID", "SECURITYSESSIONID",
        "Apple_PubSub_Socket_Render", "__CFBundleIdentifier", "__CF_USER_TEXT_ENCODING", "LAUNCHD_SOCKET",
    };

    private readonly object _stderrGate = new();
    private readonly StringBuilder _stderr = new();
    private readonly TaskCompletionSource _processExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ISandboxStdioConnection? _connection;
    private SandboxAcpTransport? _transport;
    private AcpSessionRuntime? _runtime;
    private bool _disposed;

    public event Action<AcpRuntimeEvent>? EventReceived;

    public bool IsConnected => _runtime is { IsClosed: false };
    public Task ProcessExited => _processExited.Task;
    public string? SessionId => _runtime?.SessionId;
    public AcpInitializeResult? Initialized => _runtime?.Initialized;
    public AcpSessionModeState? Modes => _runtime?.Modes;
    public IReadOnlyList<AcpSessionConfigOption> ConfigOptions => _runtime?.ConfigOptions ?? [];
    public AcpSessionModelState? Models => _runtime?.Models;
    public IReadOnlyList<AcpAvailableCommand> AvailableCommands => _runtime?.AvailableCommands ?? [];
    public IAcpDialect Dialect => dialect;
    public string SourceLabel => $"{plan.SourceLabel} (sandbox)";

    public string GetStderrSnapshot()
    {
        lock (_stderrGate)
        {
            return _stderr.ToString();
        }
    }

    public async Task<AcpSessionStartResult> StartAsync(
        string workingDirectory,
        IReadOnlyList<string>? additionalDirectories = null,
        string? resumeSessionId = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var profile = sandboxes.ResolveProfile(project, workspace);
        var containerWorkdir = string.IsNullOrWhiteSpace(profile?.MountPolicy.ContainerWorkdir)
            ? "/workspace"
            : profile.MountPolicy.ContainerWorkdir.Trim();

        var command = BuildContainerCommand(plan);
        var env = FilterPlanEnvironment(plan.Environment);
        var exec = new SandboxExecSpec(command, containerWorkdir, env);

        var connection = await sandboxes.AttachStdioAsync(
            project,
            workspace,
            exec,
            onProgress: null,
            cancellationToken).ConfigureAwait(false);
        _connection = connection;

        var transport = new SandboxAcpTransport(connection, AppendStderr);
        _transport = transport;

        // Security invariant: never expose host filesystem or host terminal handlers to an agent running inside a sandbox.
        var runtime = new AcpSessionRuntime(
            transport,
            new AcpSessionRuntimeOptions
            {
                Dialect = dialect,
                PermissionStrategy = plan.PermissionStrategy,
                PreferredProtocolVersion = callbacks.PreferredProtocolVersion,
                EnableFormElicitation = callbacks.EnableFormElicitation,
                EnableUrlElicitation = callbacks.EnableUrlElicitation,
                EnableClientFileSystem = false,
                EnableClientTerminal = false,
                EnableTerminalAuth = callbacks.EnableTerminalAuth,
                AgentVersion = plan.AgentVersion,
                InitializeTimeout = plan.InitializeTimeout ?? TimeSpan.FromSeconds(60),
                Environment = env,
                McpServers = callbacks.McpServers,
                GetActivePermissionMode = callbacks.GetActivePermissionMode,
                OnPermissionRequest = callbacks.OnPermissionRequest,
                OnQuestionRequest = callbacks.OnQuestionRequest,
                OnFormElicitationRequest = callbacks.OnFormElicitationRequest,
                OnUrlElicitationRequest = callbacks.OnUrlElicitationRequest,
            });
        runtime.EventReceived += evt =>
        {
            if (evt is AcpClosedEvent)
            {
                _processExited.TrySetResult();
            }
            EventReceived?.Invoke(evt);
        };
        _runtime = runtime;

        _ = connection.WaitForExitAsync().ContinueWith(
            _ => _processExited.TrySetResult(),
            TaskScheduler.Default);

        try
        {
            return await runtime.StartSessionAsync(containerWorkdir, additionalDirectories: null, resumeSessionId, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task<AcpPromptResult> PromptAsync(
        string text,
        IReadOnlyList<AcpPromptAttachment>? attachments = null,
        CancellationToken cancellationToken = default) =>
        RequireRuntime().PromptAsync(text, attachments, cancellationToken);

    public Task CancelAsync() => _runtime?.CancelAsync() ?? Task.CompletedTask;

    public Task SetModeAsync(string modeId, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetModeAsync(modeId, cancellationToken);

    public Task SetModelAsync(string modelId, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetModelAsync(modelId, cancellationToken);

    public Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetConfigOptionAsync(configId, value, cancellationToken);

    public Task SetBooleanConfigOptionAsync(string configId, bool value, CancellationToken cancellationToken = default) =>
        RequireRuntime().SetBooleanConfigOptionAsync(configId, value, cancellationToken);

    public Task AuthenticateAsync(string methodId, IReadOnlyDictionary<string, string>? meta = null, CancellationToken cancellationToken = default) =>
        RequireRuntime().AuthenticateAsync(methodId, meta, cancellationToken);

    public Task LogoutAsync(CancellationToken cancellationToken = default) =>
        RequireRuntime().LogoutAsync(cancellationToken);

    public Task<AcpSessionListResult> ListSessionsAsync(string? workingDirectory = null, string? cursor = null, CancellationToken cancellationToken = default) =>
        RequireRuntime().ListSessionsAsync(workingDirectory, cursor, cancellationToken);

    public Task<AcpSessionStartResult> ForkSessionAsync(string? workingDirectory = null, string? cursorId = null, CancellationToken cancellationToken = default) =>
        RequireRuntime().ForkSessionAsync(sessionId: null, workingDirectory: workingDirectory, cursorId: cursorId, cancellationToken: cancellationToken);

    public Task CloseSessionAsync(CancellationToken cancellationToken = default) =>
        _runtime?.CloseSessionAsync(cancellationToken: cancellationToken) ?? Task.CompletedTask;

    public Task DeleteSessionAsync(string sessionId, CancellationToken cancellationToken = default) =>
        RequireRuntime().DeleteSessionAsync(sessionId, cancellationToken);

    public Task ArchiveSessionAsync(CancellationToken cancellationToken = default) =>
        RequireRuntime().ArchiveSessionAsync(cancellationToken: cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_runtime is { } rt)
        {
            try { await rt.CancelAsync().ConfigureAwait(false); } catch { }
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                await rt.CloseSessionAsync(cancellationToken: closeCts.Token).ConfigureAwait(false);
            }
            catch { }
            rt.DrainNotifications();
            await rt.DisposeAsync().ConfigureAwait(false);
        }
        if (_transport is { } tr)
        {
            try { await tr.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        else if (_connection is { } conn)
        {
            try { await conn.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _processExited.TrySetResult();
    }

    internal static IReadOnlyList<string> BuildContainerCommand(AcpLaunchPlan plan)
    {
        var exe = ResolveContainerExecutableName(plan.Executable);
        var cmd = new List<string>(1 + plan.Arguments.Count) { exe };
        cmd.AddRange(plan.Arguments);
        return cmd;
    }

    internal static string ResolveContainerExecutableName(string executable)
    {
        var trimmed = (executable ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return "sh";
        }
        if (!trimmed.Contains('/') && !trimmed.Contains('\\'))
        {
            return StripWindowsWrapperExt(trimmed);
        }
        var name = Path.GetFileName(trimmed.Replace('\\', '/'));
        return string.IsNullOrWhiteSpace(name) ? trimmed : StripWindowsWrapperExt(name);
    }

    internal static Dictionary<string, string> FilterPlanEnvironment(IReadOnlyDictionary<string, string> planEnv)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in planEnv)
        {
            if (string.IsNullOrWhiteSpace(key) || value is null || BlockedHostEnvKeys.Contains(key))
            {
                continue;
            }
            // Only forward explicit agent/API/provider variables or keys injected beyond the raw host environment.
            var hostVal = Environment.GetEnvironmentVariable(key);
            if (hostVal is null || !string.Equals(hostVal, value, StringComparison.Ordinal) || IsAgentOrProxyEnvKey(key))
            {
                result[key] = value;
            }
        }
        return result;
    }

    private static bool IsAgentOrProxyEnvKey(string key) =>
        key.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase)
        || key.EndsWith("_BASE_URL", StringComparison.OrdinalIgnoreCase)
        || key.EndsWith("_TOKEN", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("ANTHROPIC_", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("OPENAI_", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("GEMINI_", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("GOOGLE_", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("CLAUDE_", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("CODEX_", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("OCTOPUS_", StringComparison.OrdinalIgnoreCase)
        || key.Equals("HTTP_PROXY", StringComparison.OrdinalIgnoreCase)
        || key.Equals("HTTPS_PROXY", StringComparison.OrdinalIgnoreCase)
        || key.Equals("NO_PROXY", StringComparison.OrdinalIgnoreCase);

    private static string StripWindowsWrapperExt(string name)
    {
        foreach (var ext in new[] { ".cmd", ".bat", ".exe", ".ps1" })
        {
            if (name.EndsWith(ext, StringComparison.OrdinalIgnoreCase) && name.Length > ext.Length)
            {
                return name[..^ext.Length];
            }
        }
        return name;
    }

    private void AppendStderr(string chunk)
    {
        lock (_stderrGate)
        {
            if (_stderr.Length + chunk.Length > MaxStderrChars)
            {
                var trim = Math.Min(_stderr.Length, MaxStderrChars / 2);
                _stderr.Remove(0, trim);
            }
            _stderr.Append(chunk);
        }
    }

    private AcpSessionRuntime RequireRuntime() =>
        _runtime ?? throw new InvalidOperationException("Sandbox ACP session has not been started.");
}

/// <summary>Factory producing <see cref="SandboxAcpSession"/> instances for sandboxed projects/worktrees.</summary>
public sealed class SandboxAcpSessionFactory(
    ISandboxManager sandboxes,
    Project project,
    ProjectWorkspace? workspace,
    AcpDialectRegistry dialects) : IAcpSessionFactory
{
    public IAcpSession Create(AcpLaunchPlan plan, AcpSessionCallbacks callbacks)
    {
        var dialect = dialects.Resolve(plan.DialectId);
        if (AcpLaunchResolver.IsRemoteTransport(plan.Transport))
        {
            return new AcpRemoteSession(plan, dialect, callbacks);
        }
        return new SandboxAcpSession(sandboxes, project, workspace, plan, dialect, callbacks);
    }
}
