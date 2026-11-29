using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Settings.Sandboxes;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Sandbox;
using Octopus.Sandbox.DevContainer;
using Octopus.Storage;
using TKCode.Arc;

namespace Octopus.App.Dialogs;

/// <summary>View model for configuring sandbox execution and per-worktree isolation on a project.</summary>
public sealed partial class ProjectSandboxViewModel : ObservableObject
{
    private readonly Project _project;
    private readonly IReadOnlyList<SandboxProfile> _profiles;
    private readonly ISandboxManager? _sandboxManager;

    public ProjectSandboxViewModel(Project project, ISandboxStore? sandboxStore, ISandboxManager? sandboxManager = null)
    {
        _project = project;
        _sandboxManager = sandboxManager;
        _profiles = sandboxStore?.Current.Profiles ?? [];

        var profileOptions = new List<SelectOption>();
        foreach (var profile in _profiles)
        {
            var badge = SandboxProviderCapabilities.For(profile.ProviderKind).SupportsPerWorktreeSandbox
                ? SandboxText.ProviderName(profile.ProviderKind)
                : $"{SandboxText.ProviderName(profile.ProviderKind)} · {SandboxText.Get("单实例", "Single Host")}";
            profileOptions.Add(new SelectOption(profile.Id, $"{profile.Name} ({badge})"));
        }
        ProfileOptions = profileOptions;

        WorktreeModeOptions =
        [
            new SelectOption(SandboxWorktreeMode.PerWorktree, SandboxText.WorktreeModeName(SandboxWorktreeMode.PerWorktree)),
            new SelectOption(SandboxWorktreeMode.SharedByProject, SandboxText.WorktreeModeName(SandboxWorktreeMode.SharedByProject)),
        ];

        NetworkOverrideOptions =
        [
            new SelectOption("", SandboxText.Get("继承沙盒配置默认", "Inherit from sandbox profile")),
            new SelectOption(SandboxNetworkPolicy.Allow, SandboxText.NetworkPolicyName(SandboxNetworkPolicy.Allow)),
            new SelectOption(SandboxNetworkPolicy.EgressOnly, SandboxText.NetworkPolicyName(SandboxNetworkPolicy.EgressOnly)),
            new SelectOption(SandboxNetworkPolicy.Deny, SandboxText.NetworkPolicyName(SandboxNetworkPolicy.Deny)),
        ];

        GitMountOverrideOptions =
        [
            new SelectOption("", SandboxText.Get("继承沙盒配置默认", "Inherit from sandbox profile")),
            new SelectOption(SandboxGitMountMode.WorktreeGitEnabled, SandboxText.GitMountModeName(SandboxGitMountMode.WorktreeGitEnabled)),
            new SelectOption(SandboxGitMountMode.HostGitOnly, SandboxText.GitMountModeName(SandboxGitMountMode.HostGitOnly)),
        ];

        IsCloudOrRemoteProject = !ProjectLocation.IsOnThisComputer(project);
        var current = project.Sandbox;
        Enabled = !IsCloudOrRemoteProject && current?.Enabled == true;
        SelectedProfileId = current?.ProfileId
            ?? sandboxStore?.Current.DefaultProfileId
            ?? _profiles.FirstOrDefault()?.Id;
        SelectedWorktreeMode = current?.WorktreeMode ?? SandboxWorktreeMode.PerWorktree;
        ImageOverride = current?.ImageOverride ?? "";
        SelectedNetworkOverride = current?.NetworkPolicyOverride is { } np ? np : "";
        SelectedGitMountOverride = current?.GitMountModeOverride is { } gm ? gm : "";
        ExtraPorts = current?.ExtraExposedPorts is { Count: > 0 } ports ? string.Join(", ", ports) : "";
        _detectedDevContainer = !IsCloudOrRemoteProject ? DevContainerImporter.TryLoadFromDirectory(project.Path) : null;
    }

    private readonly DevContainerSpec? _detectedDevContainer;
    public bool HasDevContainer => _detectedDevContainer is not null;
    public bool HasDevContainerDockerfile => _detectedDevContainer?.HasDockerfile == true && _sandboxManager is not null;
    public string DevContainerSummary => _detectedDevContainer is null
        ? ""
        : _detectedDevContainer.HasDockerfile && string.IsNullOrWhiteSpace(_detectedDevContainer.Image)
            ? SandboxText.Get(
                $"检测到 .devcontainer Dockerfile（{Path.GetFileName(_detectedDevContainer.DockerfilePath)}）",
                $"Detected .devcontainer Dockerfile ({Path.GetFileName(_detectedDevContainer.DockerfilePath)})")
            : SandboxText.Get(
                $"检测到 .devcontainer 配置（镜像：{_detectedDevContainer.Image ?? "未指定"}）",
                $"Detected .devcontainer config (image: {_detectedDevContainer.Image ?? "unspecified"})");
    public string ImportDevContainerLabel => SandboxText.Get("一键导入", "Import");
    public string BuildDevContainerLabel => SandboxText.Get("构建镜像", "Build Image");

    [ObservableProperty] public partial bool IsBuildingDevContainer { get; set; }
    [ObservableProperty] public partial string BuildStatusText { get; set; } = "";
    public bool HasBuildStatus => !string.IsNullOrWhiteSpace(BuildStatusText);

    partial void OnBuildStatusTextChanged(string value) => OnPropertyChanged(nameof(HasBuildStatus));

    [RelayCommand]
    private void ImportDevContainer()
    {
        if (_detectedDevContainer is null) return;
        if (!string.IsNullOrWhiteSpace(_detectedDevContainer.Image))
        {
            ImageOverride = _detectedDevContainer.Image;
        }
        if (_detectedDevContainer.ForwardPorts.Count > 0)
        {
            ExtraPorts = string.Join(", ", _detectedDevContainer.ForwardPorts);
        }
        Enabled = true;
    }

    [RelayCommand]
    private async Task BuildDevContainerAsync()
    {
        if (_detectedDevContainer is null || !_detectedDevContainer.HasDockerfile || _sandboxManager is null || IsBuildingDevContainer)
        {
            return;
        }
        IsBuildingDevContainer = true;
        BuildStatusText = SandboxText.Get("正在打包并构建 Dockerfile 镜像…", "Building Dockerfile image…");
        try
        {
            var tag = await _sandboxManager.BuildDevContainerImageAsync(
                _project,
                _detectedDevContainer,
                SelectedProfileId as string,
                line => Dispatcher.UIThread.Post(() => BuildStatusText = line));
            ImageOverride = tag;
            if (_detectedDevContainer.ForwardPorts.Count > 0 && string.IsNullOrWhiteSpace(ExtraPorts))
            {
                ExtraPorts = string.Join(", ", _detectedDevContainer.ForwardPorts);
            }
            Enabled = true;
            BuildStatusText = SandboxText.Get($"镜像构建完成：{tag}", $"Built image: {tag}");
        }
        catch (Exception ex)
        {
            BuildStatusText = SandboxText.Get($"构建失败：{ex.Message}", $"Build failed: {ex.Message}");
        }
        finally
        {
            IsBuildingDevContainer = false;
        }
    }

    public bool IsCloudOrRemoteProject { get; }
    public bool CanConfigureLocalSandbox => !IsCloudOrRemoteProject;
    public bool HasProfiles => _profiles.Count > 0;
    public bool HasNoProfiles => _profiles.Count == 0;

    public IReadOnlyList<SelectOption> ProfileOptions { get; }
    public IReadOnlyList<SelectOption> WorktreeModeOptions { get; }
    public IReadOnlyList<SelectOption> NetworkOverrideOptions { get; }
    public IReadOnlyList<SelectOption> GitMountOverrideOptions { get; }

    public string EnableLabel => SandboxText.Get("在该项目启用沙盒执行", "Enable sandbox execution for this project");
    public string ProfileLabel => SandboxText.Get("沙盒配置（在 设置 → 沙盒 中自定义）", "Sandbox Profile (configure in Settings → Sandboxes)");
    public string WorktreeModeLabel => SandboxText.Get("Git Worktree 沙盒分配方式", "Git Worktree Sandbox Allocation");
    public string ImageOverrideLabel => SandboxText.Get("覆盖镜像（可选，留空沿用配置）", "Image Override (optional)");
    public string NetworkOverrideLabel => SandboxText.Get("覆盖网络策略（可选）", "Network Policy Override (optional)");
    public string GitMountOverrideLabel => SandboxText.Get("覆盖 .git 挂载策略（可选）", "Git Mount Override (optional)");
    public string ExtraPortsLabel => SandboxText.Get("额外暴露端口（逗号分隔，可选）", "Extra Exposed Ports (comma-separated, optional)");
    public string NoProfilesNotice => SandboxText.Get(
        "还没有可用的沙盒配置，请先前往「设置 → 沙盒」添加一个 Docker / Podman / Apple Container 或自建 OpenSandbox 配置。",
        "No sandbox profiles configured yet. Add one in Settings → Sandboxes first.");
    public string CloudNotice => SandboxText.CloudNoPerWorktreeNotice;
    public string PerWorktreeHint => SandboxText.Get(
        "开启「每个 Worktree 独立一个沙盒」后，每个新建的分支工作区都将获得专属容器、独立依赖与冲突隔离的动态端口；删除 Worktree 时自动销毁容器。",
        "With per-worktree isolation enabled, each Git worktree gets its own dedicated container, dependencies, and dynamic ports, automatically destroyed when removed.");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOptions), nameof(ShowCloudWarning), nameof(CanChoosePerWorktree))]
    public partial bool Enabled { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCloudWarning), nameof(CanChoosePerWorktree))]
    public partial object? SelectedProfileId { get; set; }

    [ObservableProperty] public partial object? SelectedWorktreeMode { get; set; }
    [ObservableProperty] public partial string ImageOverride { get; set; } = "";
    [ObservableProperty] public partial object? SelectedNetworkOverride { get; set; } = "";
    [ObservableProperty] public partial object? SelectedGitMountOverride { get; set; } = "";
    [ObservableProperty] public partial string ExtraPorts { get; set; } = "";

    private SandboxProfile? SelectedProfile =>
        SelectedProfileId is string id
            ? _profiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal))
            : null;

    public bool ShowOptions => CanConfigureLocalSandbox && Enabled && HasProfiles;

    public bool CanChoosePerWorktree =>
        CanConfigureLocalSandbox
        && SelectedProfile is { } p
        && SandboxProviderCapabilities.For(p.ProviderKind).SupportsPerWorktreeSandbox;

    public bool ShowCloudWarning =>
        IsCloudOrRemoteProject
        || (Enabled && SelectedProfile is { ProviderKind: SandboxProviderKind.OctopusCloud });

    public ProjectSandboxConfig? BuildConfig()
    {
        if (IsCloudOrRemoteProject || !Enabled)
        {
            return new ProjectSandboxConfig
            {
                Enabled = false,
                ProfileId = SelectedProfileId as string,
                WorktreeMode = SelectedWorktreeMode is SandboxWorktreeMode m ? m : SandboxWorktreeMode.PerWorktree,
                SharedInstanceId = _project.Sandbox?.SharedInstanceId,
            };
        }

        var profile = SelectedProfile;
        var mode = SelectedWorktreeMode is SandboxWorktreeMode selectedMode
            ? selectedMode
            : SandboxWorktreeMode.PerWorktree;
        if (profile is not null && !SandboxProviderCapabilities.For(profile.ProviderKind).SupportsPerWorktreeSandbox)
        {
            mode = SandboxWorktreeMode.SharedByProject;
        }

        var ports = new List<int>();
        foreach (var token in ExtraPorts.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535)
            {
                ports.Add(port);
            }
        }

        return new ProjectSandboxConfig
        {
            Enabled = true,
            ProfileId = profile?.Id,
            WorktreeMode = mode,
            ImageOverride = string.IsNullOrWhiteSpace(ImageOverride) ? null : ImageOverride.Trim(),
            NetworkPolicyOverride = SelectedNetworkOverride is SandboxNetworkPolicy np ? np : null,
            GitMountModeOverride = SelectedGitMountOverride is SandboxGitMountMode gm ? gm : null,
            ExtraExposedPorts = ports.Distinct().Order().ToList(),
            SharedInstanceId = _project.Sandbox?.SharedInstanceId,
        };
    }
}
