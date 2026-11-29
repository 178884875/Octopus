using System.Diagnostics;
using System.Globalization;
using Octopus.Core.Sandboxes;
using Octopus.Core.Terminals;
using Octopus.Sandbox.Providers.Docker;
using Octopus.Terminal;

namespace Octopus.Sandbox.Providers.RemoteDocker;

/// <summary>
/// Remote Docker Engine sandbox provider supporting both direct <c>tcp://</c>/<c>http(s)://</c> Docker Engine API
/// endpoints and SSH hosts configured in <c>~/.ssh/config</c> (running <c>docker</c> over SSH with PTY passthrough).
/// </summary>
public sealed class RemoteDockerSandboxProvider : DockerSandboxProvider
{
    private readonly ITerminalConnectionFactory? _ptyFactory;

    public RemoteDockerSandboxProvider(ITerminalConnectionFactory? ptyFactory = null)
    {
        _ptyFactory = ptyFactory;
    }

    internal RemoteDockerSandboxProvider(Func<string?, DockerEngineClient> clientFactory) : base(clientFactory)
    {
    }

    public override SandboxProviderKind Kind => SandboxProviderKind.RemoteDocker;

    public override SandboxProviderCapabilities Capabilities => SandboxProviderCapabilities.For(SandboxProviderKind.RemoteDocker);

    public override async Task<SandboxDetectionResult> DetectAsync(
        string? endpointOverride = null,
        string? apiKey = null,
        string? sshHost = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(sshHost))
        {
            var res = await RunSshAsync(sshHost.Trim(), "docker version --format '{{.Server.Version}}'", cancellationToken).ConfigureAwait(false);
            return res.ExitCode == 0
                ? new SandboxDetectionResult(Kind, Available: true, Version: res.StdOut.Trim(), Endpoint: $"ssh://{sshHost.Trim()}")
                : new SandboxDetectionResult(Kind, Available: false, Endpoint: $"ssh://{sshHost.Trim()}", Detail: string.IsNullOrWhiteSpace(res.StdErr) ? "SSH docker check failed." : res.StdErr.Trim());
        }

        return await base.DetectAsync(endpointOverride, apiKey, sshHost, cancellationToken).ConfigureAwait(false);
    }

    public override async Task<SandboxInstanceInfo> EnsureInstanceAsync(
        SandboxInstanceSpec spec,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(spec.Profile.SshHost))
        {
            return await base.EnsureInstanceAsync(spec, onProgress, cancellationToken).ConfigureAwait(false);
        }

        var host = spec.Profile.SshHost.Trim();
        var name = !string.IsNullOrWhiteSpace(spec.ExistingInstanceId) ? spec.ExistingInstanceId : spec.InstanceName;
        var check = await RunSshAsync(host, $"docker inspect -f '{{{{.State.Running}}}}' {QuoteSh(name)}", cancellationToken).ConfigureAwait(false);
        if (check.ExitCode == 0)
        {
            if (!string.Equals(check.StdOut.Trim(), "true", StringComparison.OrdinalIgnoreCase))
            {
                onProgress?.Invoke($"Starting remote Docker container {name} on {host}...");
                _ = await RunSshAsync(host, $"docker start {QuoteSh(name)}", cancellationToken).ConfigureAwait(false);
            }
            return new SandboxInstanceInfo(name, Kind, SandboxInstanceState.Running, [], spec.ContainerWorkdir, spec.Labels);
        }

        var parts = new List<string>
        {
            "docker run -d",
            $"--name {QuoteSh(name)}",
            "--cap-drop=ALL",
            "--security-opt=no-new-privileges:true",
            $"-w {QuoteSh(spec.ContainerWorkdir)}",
        };
        if (spec.NetworkPolicy == SandboxNetworkPolicy.Deny)
        {
            parts.Add("--network none");
        }
        if (spec.Resources.CpuMilli > 0)
        {
            parts.Add($"--cpus={(spec.Resources.CpuMilli / 1000.0).ToString("0.##", CultureInfo.InvariantCulture)}");
        }
        if (spec.Resources.MemoryMb > 0)
        {
            parts.Add($"--memory={spec.Resources.MemoryMb}m");
        }
        if (spec.Resources.PidsLimit > 0)
        {
            parts.Add($"--pids-limit={spec.Resources.PidsLimit}");
        }
        foreach (var (k, v) in spec.Labels)
        {
            parts.Add($"--label {QuoteSh($"{k}={v}")}");
        }
        foreach (var (k, v) in spec.Environment)
        {
            parts.Add($"-e {QuoteSh($"{k}={v}")}");
        }
        foreach (var port in spec.ExposedPorts)
        {
            parts.Add($"-p 127.0.0.1::{port}");
        }
        parts.Add(QuoteSh(spec.Image));
        parts.Add("/bin/sh -c \"trap 'exit 0' TERM INT; while true; do sleep 3600 & wait \\$!; done\"");

        onProgress?.Invoke($"Creating remote Docker container ({spec.Image}) on {host}...");
        var run = await RunSshAsync(host, string.Join(' ', parts), cancellationToken).ConfigureAwait(false);
        if (run.ExitCode != 0)
        {
            throw new InvalidOperationException($"Remote Docker start on '{host}' failed: {run.StdErr.Trim()}");
        }

        if (spec.InitCommands is { Count: > 0 })
        {
            foreach (var cmd in spec.InitCommands)
            {
                if (string.IsNullOrWhiteSpace(cmd)) continue;
                onProgress?.Invoke($"Running init command on {host}: {cmd}");
                _ = await RunSshAsync(
                    host,
                    $"docker exec -w {QuoteSh(spec.ContainerWorkdir)} {QuoteSh(name)} {QuoteSh(spec.Shell)} -lc {QuoteSh(cmd)}",
                    cancellationToken).ConfigureAwait(false);
            }
        }

        return new SandboxInstanceInfo(name, Kind, SandboxInstanceState.Running, [], spec.ContainerWorkdir, spec.Labels);
    }

    public override async Task StopInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(profile.SshHost))
        {
            _ = await RunSshAsync(profile.SshHost.Trim(), $"docker stop {QuoteSh(instanceId)}", cancellationToken).ConfigureAwait(false);
            return;
        }
        await base.StopInstanceAsync(profile, instanceId, apiKey, cancellationToken).ConfigureAwait(false);
    }

    public override async Task DestroyInstanceAsync(
        SandboxProfile profile,
        string instanceId,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(profile.SshHost))
        {
            _ = await RunSshAsync(profile.SshHost.Trim(), $"docker rm -f -v {QuoteSh(instanceId)}", cancellationToken).ConfigureAwait(false);
            return;
        }
        await base.DestroyInstanceAsync(profile, instanceId, apiKey, cancellationToken).ConfigureAwait(false);
    }

    public override Task<ITerminalConnection> AttachTerminalAsync(
        SandboxProfile profile,
        string instanceId,
        SandboxExecSpec exec,
        int columns,
        int rows,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(profile.SshHost))
        {
            return base.AttachTerminalAsync(profile, instanceId, exec, columns, rows, apiKey, cancellationToken);
        }

        if (_ptyFactory is null)
        {
            throw new InvalidOperationException("No local PTY factory is available for SSH remote Docker attachment.");
        }

        var remoteCmd = new List<string> { "docker", "exec", "-it", "-w", QuoteSh(exec.WorkingDirectory) };
        foreach (var (k, v) in exec.Environment)
        {
            remoteCmd.Add($"-e {QuoteSh($"{k}={v}")}");
        }
        remoteCmd.Add(QuoteSh(instanceId));
        foreach (var arg in exec.Command)
        {
            remoteCmd.Add(QuoteSh(arg));
        }

        var launch = new LaunchSpec(
            "ssh",
            ["-t", profile.SshHost.Trim(), string.Join(' ', remoteCmd)],
            null,
            new Dictionary<string, string>(StringComparer.Ordinal));
        return Task.FromResult(_ptyFactory.Start(launch, columns, rows));
    }

    public override async Task<string> GetLogsAsync(
        SandboxProfile profile,
        string instanceId,
        int tailLines = 200,
        string? apiKey = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(profile.SshHost))
        {
            var tail = Math.Clamp(tailLines, 1, 2000);
            var res = await RunSshAsync(profile.SshHost.Trim(), $"docker logs --tail {tail} {QuoteSh(instanceId)}", cancellationToken).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(res.StdErr) ? res.StdOut : res.StdOut + "\n" + res.StdErr;
        }
        return await base.GetLogsAsync(profile, instanceId, tailLines, apiKey, cancellationToken).ConfigureAwait(false);
    }

    private static string QuoteSh(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static async Task<(int ExitCode, string StdOut, string StdErr)> RunSshAsync(
        string sshHost,
        string remoteCommand,
        CancellationToken cancellationToken)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "ssh",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                },
            };
            proc.StartInfo.ArgumentList.Add("-o");
            proc.StartInfo.ArgumentList.Add("BatchMode=yes");
            proc.StartInfo.ArgumentList.Add("-o");
            proc.StartInfo.ArgumentList.Add("ConnectTimeout=10");
            proc.StartInfo.ArgumentList.Add(sshHost);
            proc.StartInfo.ArgumentList.Add(remoteCommand);

            if (!proc.Start())
            {
                return (-1, "", "Failed to launch ssh.");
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
