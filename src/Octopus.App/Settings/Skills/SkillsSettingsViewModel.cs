using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.Agents.Memory;
using Octopus.App.Plugins;
using Octopus.App.Plugins.Settings;
using Octopus.App.Services;
using Octopus.Core.Memory;
using Octopus.Plugins.Skills;

namespace Octopus.App.Settings.Skills;

public sealed record SkillListItemViewModel(SkillLibraryEntry Entry)
{
    public string Slug => Entry.Slug;
    public string Name => Entry.Name;
    public string Description => string.IsNullOrWhiteSpace(Entry.Description)
        ? PluginText.Get("(无描述)", "(No description)")
        : Entry.Description;
    public string Version => "v" + Entry.Version;
    public string Source => Entry.Source;
    public string ScopeLabel => Entry.Scope == SkillInstallScope.UserGlobal
        ? PluginText.Get("全局", "Global")
        : PluginText.Get("项目", "Project");
    public string TargetsLabel => Entry.SyncedTargetIds.Count == 0
        ? PluginText.Get("未同步到智能体", "Not synced")
        : PluginText.Get($"已同步 {Entry.SyncedTargetIds.Count} 个目标", $"Synced to {Entry.SyncedTargetIds.Count} target(s)");
    public bool IsThirdParty => Entry.IsThirdParty;
    public string ThirdPartyBadge => PluginText.Get("第三方", "3rd-party");
}

public sealed partial class SkillsSettingsViewModel : ObservableObject
{
    private readonly ISkillLibraryService _skills;
    private readonly IProjectMemoryService _memory;
    private readonly IProjectService _projects;
    private readonly IDialogService? _dialogs;
    private readonly bool _ready;

    public SkillsSettingsViewModel(
        ISkillLibraryService skills,
        IProjectMemoryService memory,
        IProjectService projects,
        IDialogService? dialogs = null)
    {
        _skills = skills;
        _memory = memory;
        _projects = projects;
        _dialogs = dialogs;

        ActiveTabKey = "skills";
        EditorScopeIndex = 0;
        MemoryConflictStrategyIndex = 0;
        _ready = true;

        RefreshSkills();
        RefreshMemory();
    }

    public ObservableCollection<SkillListItemViewModel> Skills { get; } = [];
    public ObservableCollection<SkillTargetRowViewModel> TargetRows { get; } = [];

    [ObservableProperty] public partial string ActiveTabKey { get; set; } = "skills";

    // --- Skills Library & Visual SKILL.md Editor ---
    [ObservableProperty] public partial SkillListItemViewModel? SelectedSkill { get; set; }
    [ObservableProperty] public partial string EditorName { get; set; } = "";
    [ObservableProperty] public partial string EditorDescription { get; set; } = "";
    [ObservableProperty] public partial string EditorVersion { get; set; } = "1.0.0";
    [ObservableProperty] public partial int EditorScopeIndex { get; set; }
    [ObservableProperty] public partial string EditorBody { get; set; } = "";
    [ObservableProperty] public partial string ImportPathInput { get; set; } = "";
    [ObservableProperty] public partial string RemoteUrlInput { get; set; } = "";
    [ObservableProperty] public partial string RemoteSha256Input { get; set; } = "";
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string? FeedbackMessage { get; set; }
    [ObservableProperty] public partial string? ErrorMessage { get; set; }

    // --- Cross-Agent Project Memory ---
    [ObservableProperty] public partial string GlobalMemoryContent { get; set; } = "";
    [ObservableProperty] public partial string ProjectMemoryContent { get; set; } = "";
    [ObservableProperty] public partial int MemoryConflictStrategyIndex { get; set; }
    [ObservableProperty] public partial bool HasExistingUserAgentsMd { get; set; }
    [ObservableProperty] public partial bool ExistingAgentsMdReferencesOctopus { get; set; }
    [ObservableProperty] public partial string MemoryStatusSummary { get; set; } = "";

    public string? CurrentProjectRoot => _projects.Current?.Path;
    public bool HasCurrentProject => !string.IsNullOrWhiteSpace(CurrentProjectRoot);
    public string CurrentProjectLabel => HasCurrentProject
        ? PluginText.Get($"当前项目：{_projects.Current!.Name} ({CurrentProjectRoot})", $"Current project: {_projects.Current!.Name} ({CurrentProjectRoot})")
        : PluginText.Get("当前未打开本地项目（仅编辑全局资产）", "No active local project (editing global assets only)");

    public bool IsSkillsTab => string.Equals(ActiveTabKey, "skills", StringComparison.Ordinal);
    public bool IsMemoryTab => string.Equals(ActiveTabKey, "memory", StringComparison.Ordinal);
    public bool HasFeedback => !string.IsNullOrWhiteSpace(FeedbackMessage);
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool ShowEmptySkills => Skills.Count == 0;
    public bool ShowUserAgentsMdWarning => HasCurrentProject && HasExistingUserAgentsMd;

    public SkillInstallScope EditorScope => EditorScopeIndex == 1 && HasCurrentProject
        ? SkillInstallScope.ProjectLocal
        : SkillInstallScope.UserGlobal;

    public string MemoryConflictStrategy => MemoryConflictStrategyIndex switch
    {
        1 => ProjectMemoryConflictStrategy.Merge,
        2 => ProjectMemoryConflictStrategy.Separate,
        _ => ProjectMemoryConflictStrategy.Reference,
    };

    // Bilingual labels
    public string PageTitle => PluginText.Get("技能与项目记忆", "Skills & Project Memory");
    public string PageSubtitle => PluginText.Get(
        "统一管理跨智能体技能库（SKILL.md）与三级继承共享记忆（全局 → 项目 → Bot），一次维护，Claude Code / Codex / OpenCode / Cursor / ACP 共同生效。",
        "Manage a unified cross-agent Skill library (SKILL.md) and 3-tier shared memory (Global → Project → Bot) across Claude Code, Codex, OpenCode, Cursor, and ACP.");
    public string TabSkillsLabel => PluginText.Get("技能库 (Skills)", "Skills Library");
    public string TabMemoryLabel => PluginText.Get("项目记忆 (Memory)", "Project Memory");
    public string SecurityNoticeTitle => PluginText.Get("第三方技能安全提示", "Third-Party Skill Security Notice");
    public string SecurityNoticeBody => PluginText.Get(
        "导入或安装第三方技能会向智能体注入新的行为指令。请仅导入可信来源，远程技能包建议开启 SHA-256 校验。",
        "Importing third-party skills grants AI agents new instructions. Only import from trusted sources and verify SHA-256 digests for remote bundles.");
    public string LabelNewSkill => PluginText.Get("新建技能", "New Skill");
    public string LabelSaveSkill => PluginText.Get("保存 SKILL.md", "Save SKILL.md");
    public string LabelDeleteSkill => PluginText.Get("删除技能", "Delete");
    public string LabelSyncTargets => PluginText.Get("同步到勾选的智能体目录", "Sync to Selected Agent Targets");
    public string LabelImportPath => PluginText.Get("本地目录 / ZIP 导入", "Import folder or .zip");
    public string LabelImportButton => PluginText.Get("导入", "Import");
    public string LabelRemoteImport => PluginText.Get("从 URL / 技能清单安装 (支持 SHA-256)", "Install from URL / Manifest (SHA-256)");
    public string LabelRemoteButton => PluginText.Get("拉取安装", "Install URL");
    public string LabelGlobalScope => PluginText.Get("全局 (User)", "Global (User)");
    public string LabelProjectScope => PluginText.Get("当前项目 (.octopus/skills)", "Current Project (.octopus/skills)");
    public string LabelSkillName => PluginText.Get("技能名称 (slug)", "Skill Name (slug)");
    public string LabelSkillDesc => PluginText.Get("简介 (frontmatter description)", "Description (frontmatter)");
    public string LabelSkillVersion => PluginText.Get("版本", "Version");
    public string LabelSkillBody => PluginText.Get("技能正文 (Markdown)", "Skill Instructions (Markdown)");
    public string LabelTargetAgents => PluginText.Get("跨智能体目标目录（原子写入）", "Cross-Agent Target Directories (Atomic Sync)");
    public string LabelEmptySkills => PluginText.Get("技能库为空。点击「新建技能」或导入目录/ZIP/URL 开始。", "No skills yet. Click New Skill or import a folder, .zip, or URL.");

    public string LabelGlobalMemory => PluginText.Get("全局共享记忆（所有项目与 Bot 继承）", "Global Shared Memory (inherited by all projects & bots)");
    public string LabelProjectMemory => PluginText.Get("当前项目记忆 (.octopus/memory.md)", "Project Memory (.octopus/memory.md)");
    public string LabelMemoryHierarchy => PluginText.Get("继承链：全局记忆 → 项目记忆 → Bot 差异记忆（启动 CLI / ACP 智能体时自动注入）", "Inheritance: Global → Project → Bot (injected into CLI & ACP agents at launch)");
    public string LabelConflictStrategy => PluginText.Get("现有 AGENTS.md 冲突处理策略", "Existing AGENTS.md Handling");
    public string LabelConflictRef => PluginText.Get("追加引用（不覆盖手写 AGENTS.md，仅追加 @.octopus/memory.md 引用）", "Reference only (preserve user AGENTS.md, append @.octopus/memory.md link)");
    public string LabelConflictMerge => PluginText.Get("合并并备份（先备份为 .octopus/AGENTS.md.bak，再合并进项目记忆）", "Merge with backup (back up to .octopus/AGENTS.md.bak, merge into memory)");
    public string LabelConflictSeparate => PluginText.Get("仅启动注入（完全不改动仓库内的 AGENTS.md / CLAUDE.md）", "Launch injection only (never touch repo AGENTS.md / CLAUDE.md)");
    public string LabelUserAgentsWarning => PluginText.Get(
        "检测到当前仓库已有手写的 AGENTS.md。Octopus 绝不会直接覆盖您的文件，请选择下方的非破坏性同步方式。",
        "Existing user-owned AGENTS.md detected in this repository. Octopus will never overwrite it blindly; choose a safe sync mode below.");
    public string LabelSaveAndSyncMemory => PluginText.Get("保存并同步到各智能体", "Save & Sync Across Agents");

    partial void OnActiveTabKeyChanged(string value)
    {
        OnPropertyChanged(nameof(IsSkillsTab));
        OnPropertyChanged(nameof(IsMemoryTab));
    }

    partial void OnFeedbackMessageChanged(string? value) => OnPropertyChanged(nameof(HasFeedback));
    partial void OnErrorMessageChanged(string? value) => OnPropertyChanged(nameof(HasError));

    partial void OnEditorScopeIndexChanged(int value)
    {
        if (!_ready) return;
        RefreshTargetRows();
    }

    partial void OnSelectedSkillChanged(SkillListItemViewModel? value)
    {
        if (value is null) return;
        EditorName = value.Entry.Slug;
        EditorDescription = value.Entry.Description;
        EditorVersion = value.Entry.Version;
        EditorScopeIndex = value.Entry.Scope == SkillInstallScope.ProjectLocal && HasCurrentProject ? 1 : 0;
        EditorBody = value.Entry.Body;
        RefreshTargetRows();
    }

    [RelayCommand] private void ShowSkillsTab() => ActiveTabKey = "skills";
    [RelayCommand] private void ShowMemoryTab() => ActiveTabKey = "memory";

    [RelayCommand]
    public void RefreshSkills()
    {
        var previousSlug = SelectedSkill?.Slug;
        Skills.Clear();
        foreach (var entry in _skills.ListSkills(CurrentProjectRoot))
        {
            Skills.Add(new SkillListItemViewModel(entry));
        }

        SelectedSkill = (previousSlug is not null ? Skills.FirstOrDefault(s => string.Equals(s.Slug, previousSlug, StringComparison.OrdinalIgnoreCase)) : null)
            ?? Skills.FirstOrDefault();
        OnPropertyChanged(nameof(ShowEmptySkills));
        RefreshTargetRows();
    }

    [RelayCommand]
    private void StartNewSkill()
    {
        SelectedSkill = null;
        EditorName = "";
        EditorDescription = "";
        EditorVersion = "1.0.0";
        EditorScopeIndex = 0;
        EditorBody = PluginText.Get(
            "# 使用规范\n\n- 请遵循项目的提交信息规范与测试要求。\n",
            "# Guidelines\n\n- Follow repository commit and testing conventions.\n");
        FeedbackMessage = null;
        ErrorMessage = null;
        RefreshTargetRows();
    }

    [RelayCommand]
    public void SaveCurrentSkill()
    {
        ErrorMessage = null;
        FeedbackMessage = null;
        try
        {
            var saved = _skills.SaveSkill(new SkillSaveRequest(
                EditorName,
                EditorDescription,
                EditorVersion,
                EditorBody,
                EditorScope,
                CurrentProjectRoot,
                SelectedSkill?.Entry.Source ?? "local"));

            RefreshSkills();
            SelectedSkill = Skills.FirstOrDefault(s => s.Slug == saved.Slug && s.Entry.Scope == saved.Scope);
            FeedbackMessage = PluginText.Get($"已保存技能 `{saved.Slug}` 到技能库。", $"Saved skill '{saved.Slug}' to library.");
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
    }

    [RelayCommand]
    public async Task DeleteSelectedSkillAsync()
    {
        if (SelectedSkill is null) return;
        var target = SelectedSkill.Entry;
        if (_dialogs is not null)
        {
            var ok = await _dialogs.ConfirmAsync(
                PluginText.Get("删除技能", "Delete Skill"),
                PluginText.Get(
                    $"确定删除技能 `{target.Slug}` 并清理其已同步的智能体副本吗？",
                    $"Delete skill '{target.Slug}' and remove its synced copies from agent directories?"),
                PluginText.Get("删除", "Delete"),
                isDanger: true);
            if (!ok) return;
        }

        _skills.DeleteSkill(target.Slug, target.Scope, CurrentProjectRoot, removeFromTargets: true);
        RefreshSkills();
        FeedbackMessage = PluginText.Get($"已删除技能 `{target.Slug}`。", $"Deleted skill '{target.Slug}'.");
    }

    [RelayCommand]
    public async Task ImportFromPathAsync()
    {
        if (string.IsNullOrWhiteSpace(ImportPathInput) || IsBusy) return;
        IsBusy = true;
        ErrorMessage = null;
        FeedbackMessage = null;
        try
        {
            var res = await _skills.ImportFromPathAsync(ImportPathInput, EditorScope, CurrentProjectRoot);
            if (!res.Succeeded || res.Skill is null)
            {
                ErrorMessage = res.Error ?? PluginText.Get("导入技能失败。", "Failed to import skill.");
                return;
            }
            ImportPathInput = "";
            RefreshSkills();
            SelectedSkill = Skills.FirstOrDefault(s => s.Slug == res.Skill.Slug && s.Entry.Scope == res.Skill.Scope);
            FeedbackMessage = PluginText.Get(
                $"已导入第三方技能 `{res.Skill.Slug}`（请审阅其正文后再同步到智能体）。",
                $"Imported third-party skill '{res.Skill.Slug}'. Review its instructions before syncing to agents.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ImportFromUrlAsync()
    {
        if (string.IsNullOrWhiteSpace(RemoteUrlInput) || IsBusy) return;
        IsBusy = true;
        ErrorMessage = null;
        FeedbackMessage = null;
        try
        {
            var res = await _skills.ImportFromRemoteUrlAsync(RemoteUrlInput, EditorScope, CurrentProjectRoot, RemoteSha256Input);
            if (!res.Succeeded || res.Skill is null)
            {
                ErrorMessage = res.Error ?? PluginText.Get("远程安装技能失败。", "Failed to install remote skill.");
                return;
            }
            RemoteUrlInput = "";
            RemoteSha256Input = "";
            RefreshSkills();
            SelectedSkill = Skills.FirstOrDefault(s => s.Slug == res.Skill.Slug && s.Entry.Scope == res.Skill.Scope);
            FeedbackMessage = PluginText.Get(
                $"已校验并安装远程技能 `{res.Skill.Slug}`。",
                $"Verified and installed remote skill '{res.Skill.Slug}'.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task SyncSelectedSkillToTargetsAsync()
    {
        if (SelectedSkill is null || IsBusy) return;
        var selectedIds = TargetRows.Where(r => r.IsSelected).Select(r => r.TargetId).ToList();
        if (selectedIds.Count == 0)
        {
            ErrorMessage = PluginText.Get("请至少勾选一个目标智能体目录。", "Select at least one target agent directory.");
            return;
        }

        IsBusy = true;
        ErrorMessage = null;
        FeedbackMessage = null;
        try
        {
            var batch = await _skills.SyncSkillToTargetsAsync(
                SelectedSkill.Entry.Slug,
                SelectedSkill.Entry.Scope,
                selectedIds,
                CurrentProjectRoot);

            RefreshSkills();
            FeedbackMessage = batch.FailedCount == 0
                ? PluginText.Get($"已将 `{SelectedSkill.Entry.Slug}` 同步到 {batch.SucceededCount} 个智能体目录。", $"Synced '{SelectedSkill.Entry.Slug}' to {batch.SucceededCount} agent target(s).")
                : PluginText.Get($"同步完成：成功 {batch.SucceededCount}，失败 {batch.FailedCount}。", $"Sync finished: {batch.SucceededCount} succeeded, {batch.FailedCount} failed.");
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void RefreshMemory()
    {
        var state = _memory.Inspect(CurrentProjectRoot);
        GlobalMemoryContent = state.GlobalContent;
        ProjectMemoryContent = state.ProjectContent;
        HasExistingUserAgentsMd = state.HasExistingUserAgentsMd;
        ExistingAgentsMdReferencesOctopus = state.ExistingAgentsMdReferencesOctopus;
        MemoryStatusSummary = state.HasExistingUserAgentsMd
            ? (state.ExistingAgentsMdReferencesOctopus
                ? PluginText.Get("现有 AGENTS.md 已包含 Octopus 共享记忆引用。", "Existing AGENTS.md already references Octopus shared memory.")
                : PluginText.Get("现有 AGENTS.md 为用户手写文件，尚未引用 .octopus/memory.md。", "Existing AGENTS.md is user-owned and does not yet reference .octopus/memory.md."))
            : PluginText.Get("保存时将同步 .octopus/memory.md、AGENTS.md 与 CLAUDE.md（@AGENTS.md）。", "Saving will sync .octopus/memory.md, AGENTS.md, and CLAUDE.md (@AGENTS.md).");
        OnPropertyChanged(nameof(ShowUserAgentsMdWarning));
    }

    [RelayCommand]
    public void SaveAndSyncMemory()
    {
        ErrorMessage = null;
        FeedbackMessage = null;
        var res = _memory.SaveAndSync(CurrentProjectRoot, GlobalMemoryContent, ProjectMemoryContent, MemoryConflictStrategy);
        if (res.Succeeded)
        {
            RefreshMemory();
            FeedbackMessage = res.Summary;
        }
        else
        {
            ErrorMessage = res.Error ?? res.Summary;
        }
    }

    private void RefreshTargetRows()
    {
        TargetRows.Clear();
        var slug = SelectedSkill?.Entry.Slug ?? SkillMarkdownCodec.NormalizeSlug(EditorName);
        var scope = SelectedSkill?.Entry.Scope ?? EditorScope;
        if (scope == SkillInstallScope.ProjectLocal && !HasCurrentProject) scope = SkillInstallScope.UserGlobal;

        foreach (var status in _skills.InspectTargetsForSkill(slug, scope, CurrentProjectRoot))
        {
            var selected = status.InstalledVersion is not null || status.Spec.DefaultSelected;
            TargetRows.Add(new SkillTargetRowViewModel(status, selected));
        }
    }
}
