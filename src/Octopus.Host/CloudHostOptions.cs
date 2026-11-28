using Octopus.Platform;

namespace Octopus.Host;

/// <summary>Configuration read from environment variables when running <c>octopus-host</c> inside a cloud sandbox.</summary>
internal sealed class CloudHostOptions
{
    public string? RelayUrl { get; init; }
    public string? EnrollToken { get; init; }
    public string? DeviceName { get; init; }
    public string? MachineId { get; init; }
    public string? DataDirectory { get; init; }
    public string? AccessPassword { get; init; }
    public bool TrustAccountDevices { get; init; } = true;
    public bool LanEnabled { get; init; }
    public bool PrintAccessPassword { get; init; }

    public static CloudHostOptions FromEnvironment() => new()
    {
        RelayUrl = NonEmpty("OCTOPUS_RELAY_URL"),
        EnrollToken = NonEmpty("OCTOPUS_ENROLL_TOKEN"),
        DeviceName = NonEmpty("OCTOPUS_DEVICE_NAME"),
        MachineId = NonEmpty("OCTOPUS_MACHINE_ID"),
        DataDirectory = NonEmpty("OCTOPUS_DATA_DIR"),
        AccessPassword = NonEmpty("OCTOPUS_ACCESS_PASSWORD"),
        TrustAccountDevices = Flag("OCTOPUS_CLOUD_TRUST_ACCOUNT", defaultValue: true),
        LanEnabled = Flag("OCTOPUS_LAN_ENABLED", defaultValue: false),
        PrintAccessPassword = Flag("OCTOPUS_CLOUD_PRINT_PASSWORD", defaultValue: false),
    };

    private static string? NonEmpty(string name)
    {
        var value = Environment.GetEnvironmentVariable(name)?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private static bool Flag(string name, bool defaultValue)
    {
        var raw = Environment.GetEnvironmentVariable(name)?.Trim();
        if (string.IsNullOrEmpty(raw)) return defaultValue;
        return raw is "1" or "true" or "TRUE" or "True" or "yes" or "YES";
    }
}

/// <summary>Redirects Octopus data and cache folders into a mounted cloud volume (e.g. <c>/home/octo/.octopus</c>).</summary>
internal sealed class CloudAppPaths(string dataDirectory) : IAppPaths
{
    public string DataDirectory { get; } = Path.GetFullPath(dataDirectory);
    public string CacheDirectory { get; } = Path.Combine(Path.GetFullPath(dataDirectory), "cache");
}
