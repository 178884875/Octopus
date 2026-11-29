using Octopus.App.Localization;
using Octopus.Core.Sandboxes;
using Octopus.Storage;
using TKCode.Arc.Localization;

namespace Octopus.App.Settings.Sandboxes;

internal static class SandboxText
{
    public static string Language
    {
        get
        {
            var current = ArcLanguage.Current.ToString();
            if (!string.IsNullOrWhiteSpace(current))
            {
                return current;
            }
            try
            {
                return Composition.AppHost.Get<ISettingsStore>().Current.Appearance.Language is { Length: > 0 } saved
                    ? saved
                    : "zh-CN";
            }
            catch
            {
                return "zh-CN";
            }
        }
    }

    private static bool Chinese => Language.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

    public static string Get(string zh, string en) => Chinese ? zh : en;

    public static string ProviderName(SandboxProviderKind kind) => kind switch
    {
        SandboxProviderKind.Docker => "Docker",
        SandboxProviderKind.Podman => "Podman",
        SandboxProviderKind.AppleContainer => AppLangResources.Get(AppLangResourceKind.SandboxProviderAppleContainer),
        SandboxProviderKind.RemoteDocker => AppLangResources.Get(AppLangResourceKind.SandboxProviderRemoteDocker),
        SandboxProviderKind.OpenSandbox => AppLangResources.Get(AppLangResourceKind.SandboxProviderOpenSandbox),
        SandboxProviderKind.OctopusCloud => AppLangResources.Get(AppLangResourceKind.SandboxProviderOctopusCloud),
        _ => kind.ToString(),
    };

    public static string NetworkPolicyName(SandboxNetworkPolicy policy) => policy switch
    {
        SandboxNetworkPolicy.Allow => AppLangResources.Get(AppLangResourceKind.SandboxNetworkAllow),
        SandboxNetworkPolicy.EgressOnly => AppLangResources.Get(AppLangResourceKind.SandboxNetworkEgressOnly),
        SandboxNetworkPolicy.Deny => AppLangResources.Get(AppLangResourceKind.SandboxNetworkDeny),
        _ => policy.ToString(),
    };

    public static string GitMountModeName(SandboxGitMountMode mode) => mode switch
    {
        SandboxGitMountMode.WorktreeGitEnabled => AppLangResources.Get(AppLangResourceKind.SandboxGitWorktreeEnabled),
        SandboxGitMountMode.HostGitOnly => AppLangResources.Get(AppLangResourceKind.SandboxGitHostOnly),
        _ => mode.ToString(),
    };

    public static string LifecyclePolicyName(SandboxLifecyclePolicy policy) => policy switch
    {
        SandboxLifecyclePolicy.Ephemeral => AppLangResources.Get(AppLangResourceKind.SandboxLifecycleEphemeral),
        SandboxLifecyclePolicy.Reusable => AppLangResources.Get(AppLangResourceKind.SandboxLifecycleReusable),
        _ => policy.ToString(),
    };

    public static string WorktreeModeName(SandboxWorktreeMode mode) => mode switch
    {
        SandboxWorktreeMode.PerWorktree => AppLangResources.Get(AppLangResourceKind.SandboxWorktreeModePerWorktree),
        SandboxWorktreeMode.SharedByProject => AppLangResources.Get(AppLangResourceKind.SandboxWorktreeModeShared),
        _ => mode.ToString(),
    };

    public static string CloudNoPerWorktreeNotice =>
        AppLangResources.Get(AppLangResourceKind.SandboxCloudNoPerWorktreeNotice);
}
