using System.Text.Json;
using Octopus.Core.Sandboxes;
using Octopus.Platform;

namespace Octopus.Storage;

/// <summary>Stores non-secret sandbox profile definitions in <c>&lt;DataDirectory&gt;/sandboxes.json</c>.</summary>
public sealed class JsonSandboxStore(IAppPaths paths) : ISandboxStore
{
    private readonly string _path = Path.Combine(paths.DataDirectory, "sandboxes.json");
    private readonly object _gate = new();
    private bool _loaded;

    public SandboxesDocument Current
    {
        get
        {
            EnsureLoaded();
            return field;
        }
        private set;
    } = new();

    public Exception? LastError { get; private set; }

    public event EventHandler? Changed;

    public void Load()
    {
        lock (_gate)
        {
            Current = Read();
            _loaded = true;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Update(Action<SandboxesDocument> mutate)
    {
        lock (_gate)
        {
            if (!_loaded)
            {
                Current = Read();
                _loaded = true;
            }
            mutate(Current);
            Current = Normalize(Current);
            try
            {
                var text = JsonSerializer.Serialize(Current, OctopusJsonContext.FileTypeInfo<SandboxesDocument>());
                AtomicFile.WriteAllText(_path, text);
                LastError = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                LastError = e;
            }
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        lock (_gate)
        {
            if (_loaded) return;
            Current = Read();
            _loaded = true;
        }
    }

    private SandboxesDocument Read()
    {
        if (!File.Exists(_path) || !AtomicFile.TryReadAllText(_path, out var text)) return new SandboxesDocument();
        try
        {
            return Normalize(JsonSerializer.Deserialize(text, OctopusJsonContext.FileTypeInfo<SandboxesDocument>()));
        }
        catch (JsonException)
        {
            AtomicFile.Quarantine(_path);
            return new SandboxesDocument();
        }
    }

    public static SandboxesDocument Normalize(SandboxesDocument? document)
    {
        document ??= new SandboxesDocument();
        document.Profiles ??= [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        document.Profiles.RemoveAll(p =>
            p is null
            || string.IsNullOrWhiteSpace(p.Id)
            || !seen.Add(p.Id.Trim()));

        foreach (var profile in document.Profiles)
        {
            profile.Id = profile.Id.Trim();
            profile.Name = string.IsNullOrWhiteSpace(profile.Name) ? profile.Id : profile.Name.Trim();
            profile.Endpoint = string.IsNullOrWhiteSpace(profile.Endpoint) ? null : profile.Endpoint.Trim();
            profile.SshHost = string.IsNullOrWhiteSpace(profile.SshHost) ? null : profile.SshHost.Trim();
            profile.CloudPool = string.IsNullOrWhiteSpace(profile.CloudPool) ? null : profile.CloudPool.Trim();
            profile.Image = string.IsNullOrWhiteSpace(profile.Image) ? SandboxProfile.DefaultImage : profile.Image.Trim();
            profile.Shell = string.IsNullOrWhiteSpace(profile.Shell) ? SandboxProfile.DefaultShell : profile.Shell.Trim();

            profile.InitCommands = (profile.InitCommands ?? [])
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .ToList();

            profile.MountPolicy ??= new SandboxMountPolicy();
            profile.MountPolicy.ContainerWorkdir = string.IsNullOrWhiteSpace(profile.MountPolicy.ContainerWorkdir)
                ? "/workspace"
                : profile.MountPolicy.ContainerWorkdir.Trim();
            if (!profile.MountPolicy.ContainerWorkdir.StartsWith('/'))
            {
                profile.MountPolicy.ContainerWorkdir = "/" + profile.MountPolicy.ContainerWorkdir;
            }
            profile.MountPolicy.ReadOnlyExtraMounts ??= [];
            foreach (var key in profile.MountPolicy.ReadOnlyExtraMounts.Keys.Where(string.IsNullOrWhiteSpace).ToList())
            {
                profile.MountPolicy.ReadOnlyExtraMounts.Remove(key);
            }

            profile.EnvAllowlist = (profile.EnvAllowlist ?? [])
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToList();

            profile.AllowedDomains = (profile.AllowedDomains ?? [])
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d.Trim().ToLowerInvariant())
                .Distinct(StringComparer.Ordinal)
                .ToList();

            profile.ExtraEnv ??= [];
            foreach (var key in profile.ExtraEnv.Keys.Where(string.IsNullOrWhiteSpace).ToList())
            {
                profile.ExtraEnv.Remove(key);
            }

            profile.Resources ??= new SandboxResourceLimits();
            profile.Resources.CpuMilli = Math.Clamp(profile.Resources.CpuMilli, 0, 128_000);
            profile.Resources.MemoryMb = Math.Clamp(profile.Resources.MemoryMb, 0, 512_000);
            profile.Resources.PidsLimit = Math.Clamp(profile.Resources.PidsLimit, 0, 65_536);
            profile.Resources.IdleStopMinutes = Math.Clamp(profile.Resources.IdleStopMinutes, 0, 10_080);

            profile.ExposedPorts = (profile.ExposedPorts ?? [])
                .Where(p => p is >= 1 and <= 65535)
                .Distinct()
                .Order()
                .ToList();
        }

        if (!string.IsNullOrWhiteSpace(document.DefaultProfileId))
        {
            document.DefaultProfileId = document.DefaultProfileId.Trim();
            if (!document.Profiles.Any(p => string.Equals(p.Id, document.DefaultProfileId, StringComparison.Ordinal)))
            {
                document.DefaultProfileId = document.Profiles.FirstOrDefault()?.Id;
            }
        }
        else
        {
            document.DefaultProfileId = document.Profiles.FirstOrDefault()?.Id;
        }

        return document;
    }
}
