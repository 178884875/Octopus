using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Common;
using Octopus.Core.Sandboxes;
using Octopus.Sandbox;
using Octopus.Storage;
using TKCode.Arc;

namespace Octopus.App.Settings.Sandboxes;

public sealed class RuntimeStatusItem(
    SandboxProviderKind kind,
    bool available,
    string? version,
    string? detail)
{
    public SandboxProviderKind Kind { get; } = kind;
    public string Name { get; } = SandboxText.ProviderName(kind);
    public bool Available { get; } = available;
    public string BadgeText { get; } = available
        ? (string.IsNullOrWhiteSpace(version) ? SandboxText.Get("可用", "Ready") : version!)
        : SandboxText.Get("未检测到", "Unavailable");
    public string Detail { get; } = available
        ? (detail ?? "")
        : (detail ?? SandboxText.Get("未安装或未运行", "Not installed or not running"));
}

public sealed partial class SandboxProfileRowViewModel(
    SandboxProfile profile,
    bool isDefault,
    Action<SandboxProfile> edit,
    Action<SandboxProfile> duplicate,
    Action<SandboxProfile> setDefault,
    Func<SandboxProfile, Task> test,
    Func<SandboxProfile, Task> delete) : ObservableObject
{
    public SandboxProfile Profile { get; } = profile;
    public string Id => Profile.Id;
    public string Name => Profile.Name;
    public string ProviderLabel => SandboxText.ProviderName(Profile.ProviderKind);
    public bool SupportsPerWorktree => SandboxProviderCapabilities.For(Profile.ProviderKind).SupportsPerWorktreeSandbox;
    public string PerWorktreeBadge => SupportsPerWorktree
        ? SandboxText.Get("支持 1-Worktree-1-沙盒", "Per-Worktree Ready")
        : SandboxText.Get("单实例云主机", "Single Cloud Host");
    public string Summary => Profile.ProviderKind == SandboxProviderKind.OctopusCloud
        ? SandboxText.Get("官方免费云主机（2C / 4G / 20G），通过账号设备页面开通管理", "Official free cloud host (2C / 4G / 20G)")
        : $"{Profile.Image} · {SandboxText.NetworkPolicyName(Profile.NetworkPolicy)} · {Profile.Resources.CpuMilli / 1000.0:0.#}C / {Profile.Resources.MemoryMb}MiB";
    public bool IsDefault { get; } = isDefault;
    public string DefaultBadgeText => SandboxText.Get("默认", "Default");
    public string SetDefaultLabel => SandboxText.Get("设为默认", "Set Default");
    public string TestLabel => SandboxText.Get("测试", "Test");
    public string EditLabel => SandboxText.Get("编辑", "Edit");
    public string DuplicateLabel => SandboxText.Get("复制", "Duplicate");
    public string DeleteLabel => SandboxText.Get("删除", "Delete");

    [ObservableProperty] public partial string? TestResult { get; set; }
    [ObservableProperty] public partial bool HasTestResult { get; set; }
    [ObservableProperty] public partial bool TestSucceeded { get; set; }
    [ObservableProperty] public partial bool IsTesting { get; set; }

    [RelayCommand] private void Edit() => edit(Profile);
    [RelayCommand] private void Duplicate() => duplicate(Profile);
    [RelayCommand] private void SetDefault() => setDefault(Profile);
    [RelayCommand] private Task DeleteAsync() => delete(Profile);

    [RelayCommand]
    private async Task TestAsync()
    {
        if (IsTesting) return;
        IsTesting = true;
        try
        {
            await test(Profile);
        }
        finally
        {
            IsTesting = false;
        }
    }
}

public sealed partial class SandboxesSettingsViewModel : ObservableObject, IDisposable
{
    private readonly ISandboxStore _store;
    private readonly ISandboxManager _manager;
    private string? _editingId;

    public SandboxesSettingsViewModel(ISandboxStore store, ISandboxManager manager)
    {
        _store = store;
        _manager = manager;

        ProviderOptions =
        [
            new SelectOption(SandboxProviderKind.Docker, SandboxText.ProviderName(SandboxProviderKind.Docker)),
            new SelectOption(SandboxProviderKind.Podman, SandboxText.ProviderName(SandboxProviderKind.Podman)),
            new SelectOption(SandboxProviderKind.AppleContainer, SandboxText.ProviderName(SandboxProviderKind.AppleContainer)),
            new SelectOption(SandboxProviderKind.RemoteDocker, SandboxText.ProviderName(SandboxProviderKind.RemoteDocker)),
            new SelectOption(SandboxProviderKind.OpenSandbox, SandboxText.ProviderName(SandboxProviderKind.OpenSandbox)),
            new SelectOption(SandboxProviderKind.OctopusCloud, SandboxText.ProviderName(SandboxProviderKind.OctopusCloud)),
        ];

        NetworkPolicyOptions =
        [
            new SelectOption(SandboxNetworkPolicy.Allow, SandboxText.NetworkPolicyName(SandboxNetworkPolicy.Allow)),
            new SelectOption(SandboxNetworkPolicy.EgressOnly, SandboxText.NetworkPolicyName(SandboxNetworkPolicy.EgressOnly)),
            new SelectOption(SandboxNetworkPolicy.Deny, SandboxText.NetworkPolicyName(SandboxNetworkPolicy.Deny)),
        ];

        GitMountModeOptions =
        [
            new SelectOption(SandboxGitMountMode.WorktreeGitEnabled, SandboxText.GitMountModeName(SandboxGitMountMode.WorktreeGitEnabled)),
            new SelectOption(SandboxGitMountMode.HostGitOnly, SandboxText.GitMountModeName(SandboxGitMountMode.HostGitOnly)),
        ];

        LifecycleOptions =
        [
            new SelectOption(SandboxLifecyclePolicy.Ephemeral, SandboxText.LifecyclePolicyName(SandboxLifecyclePolicy.Ephemeral)),
            new SelectOption(SandboxLifecyclePolicy.Reusable, SandboxText.LifecyclePolicyName(SandboxLifecyclePolicy.Reusable)),
        ];

        _store.Changed += OnStoreChanged;
        ReloadProfiles();
        _ = DetectRuntimesAsync();
    }

    public string TitleText => SandboxText.Get("沙盒执行环境", "Sandbox Environments");
    public string SubtitleText => SandboxText.Get(
        "自行配置多后端容器与自建云端沙盒（Docker、Podman、Apple Container、Remote Docker、OpenSandbox）。在项目开启沙盒后，支持每个 Git Worktree 独立运行在专属容器中。",
        "Configure multi-provider container and cloud sandboxes (Docker, Podman, Apple Container, Remote Docker, OpenSandbox). Supports 1-worktree-1-sandbox isolation per project.");
    public string AddButtonText => SandboxText.Get("新建沙盒配置", "New Sandbox Profile");
    public string RefreshRuntimesText => SandboxText.Get("重新探测", "Refresh");
    public string RuntimesHeadingText => SandboxText.Get("本机容器运行时", "Local Container Runtimes");
    public string EmptyTitleText => SandboxText.Get("尚未配置沙盒模板", "No sandbox profiles configured yet");
    public string EmptyHintText => SandboxText.Get(
        "点击下方预设一键创建，或点击右上角「新建沙盒配置」自定义本机 Docker / Podman / Apple Container 或自建 OpenSandbox 云端集群。",
        "Create from a one-click preset below, or click New Sandbox Profile to configure Docker / Podman / Apple Container or self-hosted OpenSandbox.");
    public string QuickDockerLabel => SandboxText.Get("一键创建本机 Docker 沙盒", "Quick-create Local Docker");
    public string QuickOfflineLabel => SandboxText.Get("一键创建断网安全沙盒", "Quick-create Offline Sandbox");
    public string QuickOpenSandboxLabel => SandboxText.Get("接入自建 OpenSandbox 云端", "Connect Self-hosted OpenSandbox");
    public string BackLabel => SandboxText.Get("返回列表", "Back");
    public string SaveLabel => SandboxText.Get("保存配置", "Save Profile");
    public string TestConnectionLabel => SandboxText.Get("测试连接", "Test Connection");
    public string CloudNoticeText => SandboxText.CloudNoPerWorktreeNotice;

    public string NameLabel => SandboxText.Get("配置名称", "Profile Name");
    public string ProviderLabel => SandboxText.Get("沙盒后端", "Sandbox Provider");
    public string EndpointLabel => SandboxText.Get("连接地址 / Socket（留空自动探测）", "Endpoint / Socket (blank = auto-detect)");
    public string SshHostLabel => SandboxText.Get("SSH 主机别名（可选，来自 ~/.ssh/config，优先于 TCP 地址）", "SSH Host Alias (optional, from ~/.ssh/config)");
    public string CloudPoolLabel => SandboxText.Get("节点池 / Pool（可选，自建 ControlPlane 用）", "Scheduling Pool (optional, for ControlPlane)");
    public string ApiKeyLabel => SandboxText.Get("API Key / Token（安全存入系统钥匙串）", "API Key / Token (stored in OS Keychain)");
    public string ImageLabel => SandboxText.Get("容器镜像", "Container Image");
    public string ShellLabel => SandboxText.Get("容器默认 Shell", "Default Shell");
    public string NetworkLabel => SandboxText.Get("网络策略", "Network Policy");
    public string GitMountLabel => SandboxText.Get("Worktree .git 挂载策略", "Worktree .git Mount Policy");
    public string LifecycleLabel => SandboxText.Get("生命周期策略", "Lifecycle Policy");
    public string CpuLabel => SandboxText.Get("CPU 上限 (millicores，如 2000 = 2 核)", "CPU Limit (millicores, e.g. 2000 = 2 vCPU)");
    public string MemoryLabel => SandboxText.Get("内存上限 (MiB)", "Memory Limit (MiB)");
    public string PidsLabel => SandboxText.Get("最大进程数 (PIDs)", "Max PIDs");
    public string PortsLabel => SandboxText.Get("自动映射端口（逗号分隔，如 3000, 5173）", "Exposed Ports (comma-separated, e.g. 3000, 5173)");
    public string EnvAllowlistLabel => SandboxText.Get("宿主机环境变量白名单（逗号分隔）", "Host Env Allowlist (comma-separated)");
    public string AllowedDomainsLabel => SandboxText.Get("出站域名白名单（EgressOnly 生效，留空仅拦截内网 IP）", "Egress Domain Allowlist (for EgressOnly; blank blocks LAN/private IPs)");
    public string InitCommandsLabel => SandboxText.Get("首次创建后初始化命令（每行一条）", "Init Commands (one per line)");
    public string SecurityHintText => SandboxText.Get(
        "安全护栏默认开启：绝不挂载 ~/.ssh、~/.aws、~/.kube、~/.octopus 及钥匙串目录；容器默认启用 CapDrop ALL 与 no-new-privileges。",
        "Security guardrails are always on: ~/.ssh, ~/.aws, ~/.kube, ~/.octopus, and keychains are never mounted; containers run with CapDrop ALL and no-new-privileges.");

    public IReadOnlyList<SelectOption> ProviderOptions { get; }
    public IReadOnlyList<SelectOption> NetworkPolicyOptions { get; }
    public IReadOnlyList<SelectOption> GitMountModeOptions { get; }
    public IReadOnlyList<SelectOption> LifecycleOptions { get; }

    public ObservableCollection<RuntimeStatusItem> DetectedRuntimes { get; } = [];
    public ObservableCollection<SandboxProfileRowViewModel> Profiles { get; } = [];

    [ObservableProperty] public partial bool IsDetecting { get; set; }
    [ObservableProperty] public partial bool IsEmpty { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMainList))]
    public partial bool IsEditing { get; set; }

    public bool ShowMainList => !IsEditing;

    [ObservableProperty] public partial string EditorTitle { get; set; } = "";
    [ObservableProperty] public partial string EditName { get; set; } = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCloudProvider), nameof(NeedsEndpoint), nameof(NeedsSshHost), nameof(NeedsCloudPool), nameof(NeedsApiKey), nameof(ShowContainerFields), nameof(EndpointPlaceholder))]
    public partial object? EditProviderKind { get; set; } = SandboxProviderKind.Docker;

    [ObservableProperty] public partial string EditEndpoint { get; set; } = "";
    [ObservableProperty] public partial string EditSshHost { get; set; } = "";
    [ObservableProperty] public partial string EditCloudPool { get; set; } = "";
    [ObservableProperty] public partial string EditApiKey { get; set; } = "";
    [ObservableProperty] public partial bool EditHasExistingSecret { get; set; }
    [ObservableProperty] public partial string EditImage { get; set; } = SandboxProfile.DefaultImage;
    [ObservableProperty] public partial string EditShell { get; set; } = SandboxProfile.DefaultShell;
    [ObservableProperty] public partial object? EditNetworkPolicy { get; set; } = SandboxNetworkPolicy.Allow;
    [ObservableProperty] public partial object? EditGitMountMode { get; set; } = SandboxGitMountMode.WorktreeGitEnabled;
    [ObservableProperty] public partial object? EditLifecyclePolicy { get; set; } = SandboxLifecyclePolicy.Ephemeral;
    [ObservableProperty] public partial string EditCpuMilli { get; set; } = "2000";
    [ObservableProperty] public partial string EditMemoryMb { get; set; } = "4096";
    [ObservableProperty] public partial string EditPidsLimit { get; set; } = "512";
    [ObservableProperty] public partial string EditPorts { get; set; } = "3000, 5173";
    [ObservableProperty] public partial string EditEnvAllowlist { get; set; } = "";
    [ObservableProperty] public partial string EditAllowedDomains { get; set; } = "";
    [ObservableProperty] public partial string EditInitCommands { get; set; } = "";
    [ObservableProperty] public partial string? EditorStatusMessage { get; set; }
    [ObservableProperty] public partial bool HasEditorStatus { get; set; }
    [ObservableProperty] public partial bool IsTestingEditor { get; set; }

    private SandboxProviderKind CurrentProviderKind =>
        EditProviderKind is SandboxProviderKind k ? k : SandboxProviderKind.Docker;

    public bool IsCloudProvider => CurrentProviderKind == SandboxProviderKind.OctopusCloud;
    public bool ShowContainerFields => CurrentProviderKind != SandboxProviderKind.OctopusCloud;
    public bool NeedsEndpoint => CurrentProviderKind is SandboxProviderKind.Docker or SandboxProviderKind.Podman or SandboxProviderKind.RemoteDocker or SandboxProviderKind.OpenSandbox;
    public bool NeedsSshHost => CurrentProviderKind == SandboxProviderKind.RemoteDocker;
    public bool NeedsCloudPool => CurrentProviderKind == SandboxProviderKind.OpenSandbox;
    public bool NeedsApiKey => CurrentProviderKind == SandboxProviderKind.OpenSandbox;

    public string EndpointPlaceholder => CurrentProviderKind switch
    {
        SandboxProviderKind.OpenSandbox => "https://sandbox.example.com",
        SandboxProviderKind.RemoteDocker => "tcp://10.0.0.12:2375",
        SandboxProviderKind.Podman => "unix:///run/user/1000/podman/podman.sock",
        _ => "unix:///var/run/docker.sock",
    };

    [RelayCommand]
    private async Task DetectRuntimesAsync()
    {
        if (IsDetecting) return;
        IsDetecting = true;
        try
        {
            var results = await _manager.DetectLocalProvidersAsync();
            UiContext.PostToUi(() =>
            {
                DetectedRuntimes.Clear();
                foreach (var r in results)
                {
                    DetectedRuntimes.Add(new RuntimeStatusItem(r.Kind, r.Available, r.Version, r.Endpoint ?? r.Detail));
                }
            });
        }
        finally
        {
            IsDetecting = false;
        }
    }

    [RelayCommand]
    private void QuickCreateDocker()
    {
        var profile = new SandboxProfile
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = SandboxText.Get("本机 Docker (Node 22)", "Local Docker (Node 22)"),
            ProviderKind = SandboxProviderKind.Docker,
            Image = SandboxProfile.DefaultImage,
            NetworkPolicy = SandboxNetworkPolicy.Allow,
            LifecyclePolicy = SandboxLifecyclePolicy.Ephemeral,
            ExposedPorts = [3000, 5173],
        };
        _store.Update(doc =>
        {
            doc.Profiles.Add(profile);
            doc.DefaultProfileId ??= profile.Id;
        });
    }

    [RelayCommand]
    private void QuickCreateOffline()
    {
        var profile = new SandboxProfile
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = SandboxText.Get("断网安全沙盒 (Ubuntu 24.04)", "Offline Security Sandbox (Ubuntu 24.04)"),
            ProviderKind = SandboxProviderKind.Docker,
            Image = "ubuntu:24.04",
            NetworkPolicy = SandboxNetworkPolicy.Deny,
            MountPolicy = new SandboxMountPolicy { GitMountMode = SandboxGitMountMode.HostGitOnly },
            LifecyclePolicy = SandboxLifecyclePolicy.Ephemeral,
        };
        _store.Update(doc =>
        {
            doc.Profiles.Add(profile);
            doc.DefaultProfileId ??= profile.Id;
        });
    }

    [RelayCommand]
    private void QuickOpenSandboxEditor()
    {
        StartAdd();
        EditName = SandboxText.Get("自建 OpenSandbox 云端", "Self-hosted OpenSandbox");
        EditProviderKind = SandboxProviderKind.OpenSandbox;
        EditEndpoint = "http://localhost:5237";
    }

    [RelayCommand]
    private void StartAdd()
    {
        _editingId = null;
        EditorTitle = SandboxText.Get("新建沙盒配置", "New Sandbox Profile");
        EditName = SandboxText.Get("本机 Docker 沙盒", "Local Docker Sandbox");
        EditProviderKind = SandboxProviderKind.Docker;
        EditEndpoint = "";
        EditSshHost = "";
        EditCloudPool = "";
        EditApiKey = "";
        EditHasExistingSecret = false;
        EditImage = SandboxProfile.DefaultImage;
        EditShell = SandboxProfile.DefaultShell;
        EditNetworkPolicy = SandboxNetworkPolicy.Allow;
        EditGitMountMode = SandboxGitMountMode.WorktreeGitEnabled;
        EditLifecyclePolicy = SandboxLifecyclePolicy.Ephemeral;
        EditCpuMilli = SandboxResourceLimits.DefaultCpuMilli.ToString(CultureInfo.InvariantCulture);
        EditMemoryMb = SandboxResourceLimits.DefaultMemoryMb.ToString(CultureInfo.InvariantCulture);
        EditPidsLimit = SandboxResourceLimits.DefaultPidsLimit.ToString(CultureInfo.InvariantCulture);
        EditPorts = "3000, 5173";
        EditEnvAllowlist = "";
        EditAllowedDomains = "";
        EditInitCommands = "";
        EditorStatusMessage = null;
        HasEditorStatus = false;
        IsEditing = true;
    }

    [RelayCommand]
    private void CancelEdit()
    {
        IsEditing = false;
        EditorStatusMessage = null;
        HasEditorStatus = false;
    }

    [RelayCommand]
    private void ApplyImagePreset(string? image)
    {
        if (!string.IsNullOrWhiteSpace(image))
        {
            EditImage = image;
        }
    }

    [RelayCommand]
    private async Task TestEditorAsync()
    {
        if (IsTestingEditor) return;
        IsTestingEditor = true;
        try
        {
            var draft = BuildDraftProfile(_editingId ?? "test");
            var overrideKey = string.IsNullOrWhiteSpace(EditApiKey) ? null : EditApiKey.Trim();
            var result = await _manager.TestProfileAsync(draft, overrideKey);
            EditorStatusMessage = result.Available
                ? SandboxText.Get($"连接成功：{result.Version ?? "OK"} ({result.Endpoint ?? ""})", $"Connected: {result.Version ?? "OK"} ({result.Endpoint ?? ""})")
                : SandboxText.Get($"连接失败：{result.Detail}", $"Connection failed: {result.Detail}");
            HasEditorStatus = true;
        }
        finally
        {
            IsTestingEditor = false;
        }
    }

    [RelayCommand]
    private async Task SaveEditorAsync()
    {
        var id = string.IsNullOrWhiteSpace(_editingId) ? Guid.NewGuid().ToString("N") : _editingId;
        var draft = BuildDraftProfile(id);

        if (NeedsApiKey && !string.IsNullOrWhiteSpace(EditApiKey))
        {
            await _manager.SaveProfileSecretAsync(id, EditApiKey.Trim());
            draft.HasSecret = true;
        }
        else if (NeedsApiKey)
        {
            draft.HasSecret = EditHasExistingSecret;
        }
        else
        {
            draft.HasSecret = false;
        }

        _store.Update(doc =>
        {
            var idx = doc.Profiles.FindIndex(p => string.Equals(p.Id, id, StringComparison.Ordinal));
            if (idx >= 0)
            {
                doc.Profiles[idx] = draft;
            }
            else
            {
                doc.Profiles.Add(draft);
                if (string.IsNullOrWhiteSpace(doc.DefaultProfileId))
                {
                    doc.DefaultProfileId = draft.Id;
                }
            }
        });

        IsEditing = false;
    }

    private void BeginEdit(SandboxProfile profile)
    {
        _editingId = profile.Id;
        EditorTitle = SandboxText.Get($"编辑沙盒：{profile.Name}", $"Edit Sandbox: {profile.Name}");
        EditName = profile.Name;
        EditProviderKind = profile.ProviderKind;
        EditEndpoint = profile.Endpoint ?? "";
        EditSshHost = profile.SshHost ?? "";
        EditCloudPool = profile.CloudPool ?? "";
        EditApiKey = "";
        EditHasExistingSecret = profile.HasSecret;
        EditImage = profile.Image;
        EditShell = profile.Shell;
        EditNetworkPolicy = profile.NetworkPolicy;
        EditGitMountMode = profile.MountPolicy.GitMountMode;
        EditLifecyclePolicy = profile.LifecyclePolicy;
        EditCpuMilli = profile.Resources.CpuMilli.ToString(CultureInfo.InvariantCulture);
        EditMemoryMb = profile.Resources.MemoryMb.ToString(CultureInfo.InvariantCulture);
        EditPidsLimit = profile.Resources.PidsLimit.ToString(CultureInfo.InvariantCulture);
        EditPorts = string.Join(", ", profile.ExposedPorts);
        EditEnvAllowlist = string.Join(", ", profile.EnvAllowlist);
        EditAllowedDomains = string.Join(", ", profile.AllowedDomains);
        EditInitCommands = string.Join(Environment.NewLine, profile.InitCommands);
        EditorStatusMessage = null;
        HasEditorStatus = false;
        IsEditing = true;
    }

    private void DuplicateProfile(SandboxProfile source)
    {
        var copy = new SandboxProfile
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = source.Name + SandboxText.Get(" (副本)", " (Copy)"),
            ProviderKind = source.ProviderKind,
            Endpoint = source.Endpoint,
            SshHost = source.SshHost,
            CloudPool = source.CloudPool,
            Image = source.Image,
            Shell = source.Shell,
            InitCommands = [.. source.InitCommands],
            NetworkPolicy = source.NetworkPolicy,
            MountPolicy = new SandboxMountPolicy
            {
                ContainerWorkdir = source.MountPolicy.ContainerWorkdir,
                GitMountMode = source.MountPolicy.GitMountMode,
                BlockSensitiveHostPaths = source.MountPolicy.BlockSensitiveHostPaths,
                ReadOnlyExtraMounts = new Dictionary<string, string>(source.MountPolicy.ReadOnlyExtraMounts, StringComparer.Ordinal),
            },
            EnvAllowlist = [.. source.EnvAllowlist],
            ExtraEnv = new Dictionary<string, string>(source.ExtraEnv, StringComparer.Ordinal),
            Resources = new SandboxResourceLimits
            {
                CpuMilli = source.Resources.CpuMilli,
                MemoryMb = source.Resources.MemoryMb,
                PidsLimit = source.Resources.PidsLimit,
                IdleStopMinutes = source.Resources.IdleStopMinutes,
            },
            ExposedPorts = [.. source.ExposedPorts],
            AllowedDomains = [.. source.AllowedDomains],
            LifecyclePolicy = source.LifecyclePolicy,
        };
        _store.Update(doc => doc.Profiles.Add(copy));
    }

    private void SetDefaultProfile(SandboxProfile profile) =>
        _store.Update(doc => doc.DefaultProfileId = profile.Id);

    private async Task TestProfileRowAsync(SandboxProfile profile)
    {
        var row = Profiles.FirstOrDefault(r => r.Id == profile.Id);
        var result = await _manager.TestProfileAsync(profile);
        if (row is not null)
        {
            UiContext.PostToUi(() =>
            {
                row.TestSucceeded = result.Available;
                row.TestResult = result.Available
                    ? SandboxText.Get($"已连通：{result.Version ?? "OK"}", $"Connected: {result.Version ?? "OK"}")
                    : SandboxText.Get($"不可用：{result.Detail}", $"Unavailable: {result.Detail}");
                row.HasTestResult = true;
            });
        }
    }

    private async Task DeleteProfileAsync(SandboxProfile profile)
    {
        await _manager.SaveProfileSecretAsync(profile.Id, null);
        _store.Update(doc => doc.Profiles.RemoveAll(p => string.Equals(p.Id, profile.Id, StringComparison.Ordinal)));
    }

    private SandboxProfile BuildDraftProfile(string id)
    {
        var kind = CurrentProviderKind;
        var cpu = int.TryParse(EditCpuMilli.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCpu)
            ? parsedCpu
            : SandboxResourceLimits.DefaultCpuMilli;
        var mem = int.TryParse(EditMemoryMb.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMem)
            ? parsedMem
            : SandboxResourceLimits.DefaultMemoryMb;
        var pids = int.TryParse(EditPidsLimit.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPids)
            ? parsedPids
            : SandboxResourceLimits.DefaultPidsLimit;

        var ports = ParseIntList(EditPorts);
        var envAllowlist = EditEnvAllowlist
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var allowedDomains = EditAllowedDomains
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(d => d.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var initCmds = EditInitCommands
            .Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        return new SandboxProfile
        {
            Id = id,
            Name = string.IsNullOrWhiteSpace(EditName) ? SandboxText.ProviderName(kind) : EditName.Trim(),
            ProviderKind = kind,
            Endpoint = string.IsNullOrWhiteSpace(EditEndpoint) ? null : EditEndpoint.Trim(),
            SshHost = string.IsNullOrWhiteSpace(EditSshHost) ? null : EditSshHost.Trim(),
            CloudPool = string.IsNullOrWhiteSpace(EditCloudPool) ? null : EditCloudPool.Trim(),
            Image = string.IsNullOrWhiteSpace(EditImage) ? SandboxProfile.DefaultImage : EditImage.Trim(),
            Shell = string.IsNullOrWhiteSpace(EditShell) ? SandboxProfile.DefaultShell : EditShell.Trim(),
            NetworkPolicy = EditNetworkPolicy is SandboxNetworkPolicy np ? np : SandboxNetworkPolicy.Allow,
            MountPolicy = new SandboxMountPolicy
            {
                ContainerWorkdir = "/workspace",
                GitMountMode = EditGitMountMode is SandboxGitMountMode gm ? gm : SandboxGitMountMode.WorktreeGitEnabled,
                BlockSensitiveHostPaths = true,
            },
            LifecyclePolicy = EditLifecyclePolicy is SandboxLifecyclePolicy lp ? lp : SandboxLifecyclePolicy.Ephemeral,
            Resources = new SandboxResourceLimits
            {
                CpuMilli = cpu,
                MemoryMb = mem,
                PidsLimit = pids,
            },
            ExposedPorts = ports,
            EnvAllowlist = envAllowlist,
            AllowedDomains = allowedDomains,
            InitCommands = initCmds,
        };
    }

    private static List<int> ParseIntList(string raw)
    {
        var list = new List<int>();
        foreach (var token in raw.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port is >= 1 and <= 65535)
            {
                list.Add(port);
            }
        }
        return list.Distinct().Order().ToList();
    }

    private void OnStoreChanged(object? sender, EventArgs e) => UiContext.PostToUi(ReloadProfiles);

    private void ReloadProfiles()
    {
        var doc = _store.Current;
        Profiles.Clear();
        foreach (var p in doc.Profiles)
        {
            var isDefault = string.Equals(doc.DefaultProfileId, p.Id, StringComparison.Ordinal);
            Profiles.Add(new SandboxProfileRowViewModel(
                p,
                isDefault,
                BeginEdit,
                DuplicateProfile,
                SetDefaultProfile,
                TestProfileRowAsync,
                DeleteProfileAsync));
        }
        IsEmpty = Profiles.Count == 0;
    }

    public void Dispose() => _store.Changed -= OnStoreChanged;
}
