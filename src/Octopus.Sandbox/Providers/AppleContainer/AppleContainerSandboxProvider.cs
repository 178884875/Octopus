using System.Diagnostics;
using System.Globalization;
using Octopus.Core.Sandboxes;
using Octopus.Core.Terminals;
using Octopus.Terminal;

namespace Octopus.Sandbox.Providers.AppleContainer;

/// <summary>
/// macOS native Apple Container (<c>container</c> CLI) sandbox provider. Uses <see cref="ITerminalConnectionFactory"/>
/// to attach interactive PTY sessions via <c>container exec -it</c>.
/// </summary>
public sealed class AppleContainerSandboxProvider(ITerminalConnectionFactory ptyFactory) : ISandboxProvider
{
    private const string BinaryName = "container";

    public SandboxProviderKind Kind => SandboxProviderKind.AppleContainer;

    public SandboxProviderCapabilities Capabilities => SandboxProviderCapabilities.For(Kind);

    public async Task<SandboxDetectionResult> DetectAsync(
        string? endpointOverride = null,
        string? apiKey = null,
        string? sshHost = null,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return new SandboxDetectionResult(Kind, Available: false, Detail: "Apple Container is only available on macOS.");
        }

        var binary = ResolveBinary(endpointOverride);
        var res = await RunCliAsync(binary, ["--version"], cancellationToken).ConfigureAwait(false);
        return res.ExitCode == 0
            ? new SandboxDetectionResult(Kind, Available: true, Version: res.StdOut.Trim(), Endpoint: binary)
            : new SandboxDetectionResult(Kind, Available: false, Endpoint: binary, Detail: string.IsNullOrWhiteSpace(res.StdErr) ? "container CLI not found" : res.StdErr.Trim());
    }

    public async Task<SandboxInstanceInfo> EnsureInstanceAsync(
        SandboxInstanceSpec spec,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsMacOS())
        {
            throw new PlatformNotSupportedException("Apple Container is only supported on macOS.");
        }

        var binary = ResolveBinary(spec.Profile.Endpoint);
        var name = !string.IsNullOrWhiteSpace(spec.ExistingInstanceId) ? spec.ExistingInstanceId : spec.InstanceName;

        var inspect = await RunCliAsync(binary, ["inspect", name], cancellationToken).ConfigureAwait(false);
        if (inspect.ExitCode == 0)
        {
            onProgress?.Invoke($"Starting Apple Container {name}...");
            _ = await RunCliAsync(binary, ["start", name], cancellationToken).ConfigureAwait(false);
            return new SandboxInstanceInfo(name, Kind, SandboxInstanceState.Running, [], spec.ContainerWorkdir, spec.Labels);
        }

        var args = new List<string> { "run", "-d", "--name", name, "--workdir", spec.ContainerWorkdir };
        if (spec.Resources.CpuMilli > 0)
        {
            var cpus = Math.Max(1, (int)Math.Ceiling(spec.Resources.CpuMilli / 1000.0));
            args.AddRange(["--cpus", cpus.ToString(CultureInfo.InvariantCulture)]);
        }
        if (spec.Resources.MemoryMb > 0)
        {
            args.AddRange(["--memory", $"{spec.Resources.MemoryMb}m"]);
        }
        if (spec.NetworkPolicy == SandboxNetworkPolicy.Deny)
        {
            args.AddRange(["--network", "none"]);
        }
        foreach (var mount in spec.Mounts)
        {
            args.AddRange(["--volume", $"{mount.HostPath}:{mount.ContainerPath}{(mount.ReadOnly ? ":ro" : "")}"]);
        }
        foreach (var (key, value) in spec.Environment)
        {
            args.AddRange(["--env", $"{key}={value}"]);
        }
        args.Add(spec.Image);
        args.AddRange(["/bin/sh", "-c", "trap 'exit 0' TERM INT; while true; do sleep 3600 & wait $!; done"]);

        onProgress?.Invoke($"Creating Apple Container ({spec.Image})...");
        var run = await RunCliAsync(binary, args, cancellationToken).ConfigureAwait(false);
        if (run.ExitCode != 0)
        {
            throw new InvalidOperationException($"Apple Container start failed: {run.StdErr.Trim()}");
        }

        if (spec.InitCommands is { Count: > 0 })
        {
            foreach (var cmd in spec.InitCommands)
            {
                onProgress?.Invoke($"Running init command: {cmd}");
                _ = await RunCliAsync(binary, ["exec", "-w", spec.ContainerWorkdir, name, spec.Shell, "-lc", cmd], cancellationToken).ConfigureAwait(false);
            }
        }

        return new SandboxInstanceInfo(name, Kind, SandboxInstanceState.Running, [], spec.ContainerWorkdir, spec.Labels);
    }

    public async Task<SandboxInstanceInfo?> InspectInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsMacOS())
        {
            return null;
        }
        var binary = ResolveBinary(profile.Endpoint);
        var res = await RunCliAsync(binary, ["inspect", instanceId], cancellationToken).ConfigureAwait(false);
        if (res.ExitCode != 0)
        {
            return null;
        }
        var running = res.StdOut.Contains("\"running\"", StringComparison.OrdinalIgnoreCase);
        return new SandboxInstanceInfo(
            instanceId,
            Kind,
            running ? SandboxInstanceState.Running : SandboxInstanceState.Stopped,
            [],
            profile.MountPolicy.ContainerWorkdir);
    }

    public async Task StopInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsMacOS()) return;
        _ = await RunCliAsync(ResolveBinary(profile.Endpoint), ["stop", instanceId], cancellationToken).ConfigureAwait(false);
    }

    public async Task DestroyInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsMacOS()) return;
        var binary = ResolveBinary(profile.Endpoint);
        _ = await RunCliAsync(binary, ["stop", instanceId], cancellationToken).ConfigureAwait(false);
        _ = await RunCliAsync(binary, ["rm", instanceId], cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<SandboxInstanceInfo>> ListManagedInstancesAsync(
        SandboxProfile profile,
        string? apiKey = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SandboxInstanceInfo>>([]);

    public Task<ITerminalConnection> AttachTerminalAsync(
        SandboxProfile profile,
        string instanceId,
        SandboxExecSpec exec,
        int columns,
        int rows,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        var binary = ResolveBinary(profile.Endpoint);
        var args = new List<string> { "exec", "-i", "-t", "-w", exec.WorkingDirectory };
        foreach (var (key, value) in exec.Environment)
        {
            args.AddRange(["-e", $"{key}={value}"]);
        }
        args.Add(instanceId);
        args.AddRange(exec.Command);

        var spec = new LaunchSpec(binary, args, null, new Dictionary<string, string>(StringComparer.Ordinal));
        return Task.FromResult(ptyFactory.Start(spec, columns, rows));
    }

    public async Task<string> GetLogsAsync(
        SandboxProfile profile,
        string instanceId,
        int tailLines = 200,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsMacOS()) return "";
        var res = await RunCliAsync(ResolveBinary(profile.Endpoint), ["logs", instanceId], cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(res.StdErr) ? res.StdOut : res.StdOut + "\n" + res.StdErr;
    }

    private static string ResolveBinary(string? endpointOverride) =>
        string.IsNullOrWhiteSpace(endpointOverride) ? BinaryName : endpointOverride.Trim();

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunCliAsync(
        string fileName,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            foreach (var arg in args)
            {
                proc.StartInfo.ArgumentList.Add(arg);
            }
            if (!proc.Start())
            {
                return (-1, "", $"Failed to start '{fileName}'.");
            }
            var stdoutTask = proc.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return (proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
        }
        catch (Exception e)
        {
            return (-1, "", e.Message);
        }
    }
}
