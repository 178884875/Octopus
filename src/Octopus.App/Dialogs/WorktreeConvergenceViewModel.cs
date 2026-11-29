using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Activity;
using Octopus.App.Files;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Git;

namespace Octopus.App.Dialogs;

public sealed partial class ConvergenceFileRowViewModel : ObservableObject
{
    private readonly Action _onChanged;

    public ConvergenceFileRowViewModel(GitBranchDiffFile file, bool selected, Action onChanged)
    {
        File = file;
        _onChanged = onChanged;
        IsSelected = selected;
    }

    public GitBranchDiffFile File { get; }
    public string Path => File.Path;
    public string? OriginalPath => File.OriginalPath;
    public string StatsText => $"+{File.AddedLines} -{File.DeletedLines}";
    public string KindBadge => File.Kind switch
    {
        GitChangeKind.Added => "A",
        GitChangeKind.Deleted => "D",
        GitChangeKind.Renamed => "R",
        _ => "M",
    };

    [ObservableProperty] public partial bool IsSelected { get; set; }

    partial void OnIsSelectedChanged(bool value) => _onChanged();
}

public sealed partial class WorktreeConvergenceRowViewModel : ObservableObject
{
    private readonly Action _onDecisionChanged;

    public WorktreeConvergenceRowViewModel(WorktreeReviewSnapshot snapshot, Action onDecisionChanged)
    {
        Snapshot = snapshot;
        _onDecisionChanged = onDecisionChanged;
        Decision = WorkspaceTriageDecision.Undecided;
    }

    public WorktreeReviewSnapshot Snapshot { get; }
    public string WorkspaceId => Snapshot.Workspace.Id;
    public string Branch => Snapshot.Branch;
    public string BaseRef => Snapshot.BaseRef;
    public string AgentName => Snapshot.AgentName;
    public string TaskKey => Snapshot.Workspace.Task?.Key ?? "";
    public bool HasTask => !string.IsNullOrWhiteSpace(TaskKey);
    public bool HasUncommitted => Snapshot.UncommittedCount > 0;
    public string UncommittedText => PluginText.Get($"{Snapshot.UncommittedCount} 未提交", $"{Snapshot.UncommittedCount} uncommitted");

    public string DiffStatsText => Snapshot.ChangedFileCount == 0
        ? PluginText.Get("无分支差异", "No branch diff")
        : PluginText.Get(
            $"{Snapshot.ChangedFileCount} 文件 +{Snapshot.AddedLines} -{Snapshot.DeletedLines}",
            $"{Snapshot.ChangedFileCount} file(s) +{Snapshot.AddedLines} -{Snapshot.DeletedLines}");

    public string ActivityLabel => Snapshot.Activity switch
    {
        ItemActivity.Working => PluginText.Get("● 运行中", "● Running"),
        ItemActivity.Waiting => PluginText.Get("⚠ 等待确认", "⚠ Waiting"),
        ItemActivity.Done => PluginText.Get("✓ 已完成", "✓ Done"),
        ItemActivity.Error => PluginText.Get("✕ 出错", "✕ Error"),
        _ => PluginText.Get("空闲", "Idle"),
    };

    public string LastActivityText => FormatRelative(Snapshot.LastActivityAt);

    [ObservableProperty] public partial WorkspaceTriageDecision Decision { get; set; }
    [ObservableProperty] public partial bool IsActiveSelection { get; set; }

    public bool IsKeep => Decision == WorkspaceTriageDecision.Keep;
    public bool IsDiscard => Decision == WorkspaceTriageDecision.Discard;
    public bool IsLater => Decision == WorkspaceTriageDecision.Later;

    [RelayCommand] private void MarkKeep() => Decision = Decision == WorkspaceTriageDecision.Keep ? WorkspaceTriageDecision.Undecided : WorkspaceTriageDecision.Keep;
    [RelayCommand] private void MarkDiscard() => Decision = Decision == WorkspaceTriageDecision.Discard ? WorkspaceTriageDecision.Undecided : WorkspaceTriageDecision.Discard;
    [RelayCommand] private void MarkLater() => Decision = Decision == WorkspaceTriageDecision.Later ? WorkspaceTriageDecision.Undecided : WorkspaceTriageDecision.Later;

    partial void OnDecisionChanged(WorkspaceTriageDecision value)
    {
        OnPropertyChanged(nameof(IsKeep));
        OnPropertyChanged(nameof(IsDiscard));
        OnPropertyChanged(nameof(IsLater));
        _onDecisionChanged();
    }

    private static string FormatRelative(DateTimeOffset? timestamp)
    {
        if (timestamp is null) return "—";
        var delta = DateTimeOffset.UtcNow - timestamp.Value.ToUniversalTime();
        if (delta.TotalMinutes < 1) return PluginText.Get("刚刚", "just now");
        if (delta.TotalMinutes < 60) return PluginText.Get($"{(int)delta.TotalMinutes} 分钟前", $"{(int)delta.TotalMinutes}m ago");
        if (delta.TotalHours < 24) return PluginText.Get($"{(int)delta.TotalHours} 小时前", $"{(int)delta.TotalHours}h ago");
        return PluginText.Get($"{(int)delta.TotalDays} 天前", $"{(int)delta.TotalDays}d ago");
    }
}

public sealed partial class WorktreeConvergenceViewModel : ObservableObject
{
    private readonly Project _project;
    private readonly IWorkspaceConvergenceService _convergence;
    private readonly IGitService _git;
    private readonly IDialogService? _dialogs;
    private readonly IItemOpener? _opener;
    private readonly Action<DiffTabRequest>? _openDiff;
    private readonly Action<string>? _switchToWorkspace;
    private readonly Dictionary<string, HashSet<string>> _selectedFilesByWorkspace = new(StringComparer.Ordinal);
    private readonly bool _ready;

    public WorktreeConvergenceViewModel(
        Project project,
        IWorkspaceConvergenceService convergence,
        IGitService git,
        IDialogService? dialogs = null,
        IItemOpener? opener = null,
        Action<DiffTabRequest>? openDiff = null,
        Action<string>? switchToWorkspace = null)
    {
        _project = project;
        _convergence = convergence;
        _git = git;
        _dialogs = dialogs;
        _opener = opener;
        _openDiff = openDiff;
        _switchToWorkspace = switchToWorkspace;

        StrategyIndex = 0;
        IntegrationBranchName = $"converge/{DateTime.Now:MMdd-HHmm}";
        _ready = true;
        _ = RefreshAsync();
    }

    public event EventHandler? StateChanged;

    public ObservableCollection<WorktreeConvergenceRowViewModel> Rows { get; } = [];
    public ObservableCollection<ConvergenceFileRowViewModel> ComparedFiles { get; } = [];
    public ObservableCollection<string> CompareAgainstChoices { get; } = [];

    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial bool IsExecuting { get; set; }
    [ObservableProperty] public partial string TargetBranch { get; set; } = "main";
    [ObservableProperty] public partial int StrategyIndex { get; set; }
    [ObservableProperty] public partial string IntegrationBranchName { get; set; } = "";
    [ObservableProperty] public partial bool RebaseBeforeMerge { get; set; }
    [ObservableProperty] public partial bool RemoveMergedWorkspaces { get; set; } = true;
    [ObservableProperty] public partial WorktreeConvergenceRowViewModel? SelectedRow { get; set; }
    [ObservableProperty] public partial string? CompareAgainstSelection { get; set; }
    [ObservableProperty] public partial ConvergencePreflightReport? Preflight { get; set; }
    [ObservableProperty] public partial string? StatusMessage { get; set; }
    [ObservableProperty] public partial string? ErrorMessage { get; set; }
    [ObservableProperty] public partial ConvergenceResult? LastResult { get; set; }
    [ObservableProperty] public partial string DiffPreviewText { get; set; } = "";

    public ConvergenceStrategy Strategy => StrategyIndex switch
    {
        1 => ConvergenceStrategy.CombineIntoBranch,
        2 => ConvergenceStrategy.CherryPickFiles,
        _ => ConvergenceStrategy.SequentialMerge,
    };

    public bool IsCombineStrategy => Strategy == ConvergenceStrategy.CombineIntoBranch;
    public bool IsCherryPickStrategy => Strategy == ConvergenceStrategy.CherryPickFiles;
    public bool ShowEmpty => !IsLoading && Rows.Count == 0;
    public bool HasSelectedRow => SelectedRow is not null;
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);
    public bool HasErrorMessage => !string.IsNullOrWhiteSpace(ErrorMessage);
    public bool HasConflictResult => LastResult is { HasConflicts: true };
    public bool CanCompareWithAgent => SelectedRow is not null && FindCompareTargetRow() is not null && _opener is not null;
    public bool CanExecute => !IsLoading && !IsExecuting && Preflight is { CanProceed: true };

    public string KeepCountSummary
    {
        get
        {
            var keep = Rows.Count(r => r.IsKeep);
            var discard = Rows.Count(r => r.IsDiscard);
            var later = Rows.Count(r => r.IsLater);
            return PluginText.Get(
                $"保留 {keep} · 丢弃 {discard} · 稍后 {later}",
                $"Keep {keep} · Discard {discard} · Later {later}");
        }
    }

    public string PreflightCleanText => Preflight is null
        ? ""
        : Preflight.TargetBranchClean
            ? PluginText.Get($"✓ 目标分支 {Preflight.TargetBranch} 工作区干净", $"✓ Target branch '{Preflight.TargetBranch}' is clean")
            : PluginText.Get($"⚠ 目标分支 {Preflight.TargetBranch} 有 {Preflight.TargetUncommittedCount} 处未提交改动", $"⚠ Target '{Preflight.TargetBranch}' has {Preflight.TargetUncommittedCount} uncommitted change(s)");

    public string PreflightCleanupSummary => Preflight is null || Preflight.BranchesToDelete.Count == 0
        ? PluginText.Get("不会删除任何 worktree 或分支", "No worktrees or branches will be deleted")
        : PluginText.Get(
            $"将清理 {Preflight.BranchesToDelete.Count} 个 worktree / 分支：{string.Join(", ", Preflight.BranchesToDelete)}",
            $"Will remove {Preflight.BranchesToDelete.Count} worktree(s)/branch(es): {string.Join(", ", Preflight.BranchesToDelete)}");

    public string PreflightBlockingText => Preflight?.BlockingReason ?? "";
    public bool HasPreflightBlocking => !string.IsNullOrWhiteSpace(PreflightBlockingText);

    public string ExecuteButtonText => Strategy switch
    {
        ConvergenceStrategy.CombineIntoBranch => PluginText.Get("合并到整合分支", "Combine into Branch"),
        ConvergenceStrategy.CherryPickFiles => PluginText.Get("应用勾选文件", "Apply Selected Files"),
        _ => PluginText.Get("执行收敛合并", "Converge & Merge"),
    };

    // Localized labels for AXAML
    public string LabelTargetBranch => PluginText.Get("目标分支", "Target branch");
    public string LabelStrategy => PluginText.Get("收敛策略", "Strategy");
    public string LabelStrategyMerge => PluginText.Get("逐个合并", "Sequential merge");
    public string LabelStrategyCombine => PluginText.Get("合并为一", "Combine into one");
    public string LabelStrategyCherryPick => PluginText.Get("只取部分文件", "Pick selected files");
    public string LabelIntegrationBranch => PluginText.Get("整合分支名", "Integration branch");
    public string LabelRebase => PluginText.Get("合并前先 Rebase 到最新目标分支", "Rebase onto latest target before merge");
    public string LabelRemoveMerged => PluginText.Get("合并完成后清理已合并 worktree 和分支", "Clean up merged worktrees & branches");
    public string LabelCompareAgainst => PluginText.Get("对比基准", "Compare vs");
    public string LabelAskAgentCompare => PluginText.Get("让智能体对比 A/B", "Ask Agent to Compare A/B");
    public string LabelAskAgentConflict => PluginText.Get("让智能体解决冲突", "Ask Agent to Resolve Conflict");
    public string LabelSwitchWorkspace => PluginText.Get("切到工作区", "Switch");
    public string LabelKeep => PluginText.Get("保留", "Keep");
    public string LabelDiscard => PluginText.Get("丢弃", "Discard");
    public string LabelLater => PluginText.Get("稍后", "Later");
    public string LabelEmpty => PluginText.Get("当前项目暂无并行分支 worktree。", "No parallel branch worktrees in this project.");

    [RelayCommand]
    public async Task RefreshAsync()
    {
        if (IsLoading) return;
        IsLoading = true;
        ErrorMessage = null;
        try
        {
            var previousDecisions = Rows.ToDictionary(r => r.WorkspaceId, r => r.Decision, StringComparer.Ordinal);
            var previousSelectedId = SelectedRow?.WorkspaceId;

            TargetBranch = await _convergence.ResolveDefaultTargetBranchAsync(_project);
            var snapshots = await _convergence.InspectProjectAsync(_project, TargetBranch);

            Rows.Clear();
            foreach (var snap in snapshots)
            {
                var row = new WorktreeConvergenceRowViewModel(snap, OnTriageChanged);
                if (previousDecisions.TryGetValue(row.WorkspaceId, out var prev))
                {
                    row.Decision = prev;
                }
                if (!_selectedFilesByWorkspace.ContainsKey(row.WorkspaceId))
                {
                    _selectedFilesByWorkspace[row.WorkspaceId] = new HashSet<string>(
                        snap.DiffSummary.Files.Select(f => f.Path),
                        StringComparer.Ordinal);
                }
                Rows.Add(row);
            }

            SelectedRow = (previousSelectedId is not null ? Rows.FirstOrDefault(r => r.WorkspaceId == previousSelectedId) : null)
                ?? Rows.FirstOrDefault();

            RebuildCompareChoices();
            await LoadComparedFilesAsync();
            await RefreshPreflightAsync();
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsLoading = false;
            NotifyDerived();
        }
    }

    [RelayCommand]
    private void SelectRow(WorktreeConvergenceRowViewModel? row)
    {
        if (row is null) return;
        SelectedRow = row;
    }

    [RelayCommand]
    private void SwitchToRowWorkspace(WorktreeConvergenceRowViewModel? row)
    {
        if (row is null) return;
        _switchToWorkspace?.Invoke(row.WorkspaceId);
    }

    [RelayCommand]
    private async Task PreviewFileAsync(ConvergenceFileRowViewModel? fileRow)
    {
        if (fileRow is null || SelectedRow is null) return;
        var (baseRef, headRef, useThreeDot) = ResolveCompareRefs();
        var diff = await _git.GetRefFileDiffAsync(_project.Path, baseRef, headRef, fileRow.Path, fileRow.OriginalPath, useThreeDot);
        if (diff is null || diff.Lines.Count == 0)
        {
            DiffPreviewText = PluginText.Get("(无文本差异或为二进制文件)", "(No text diff or binary file)");
            return;
        }

        DiffPreviewText = string.Join('\n', diff.Lines.Take(120).Select(l => l.Kind switch
        {
            GitDiffLineKind.Added => "+ " + l.Text,
            GitDiffLineKind.Removed => "- " + l.Text,
            GitDiffLineKind.Hunk => l.Text,
            _ => "  " + l.Text,
        }));
    }

    [RelayCommand]
    private void OpenFileDiff(ConvergenceFileRowViewModel? fileRow)
    {
        if (fileRow is null || SelectedRow is null || _openDiff is null) return;
        var (baseRef, headRef, useThreeDot) = ResolveCompareRefs();
        var request = DiffTabRequest.ForBranchCompare(_project.Path, baseRef, headRef, fileRow.Path, fileRow.OriginalPath, useThreeDot);
        _openDiff(request);
    }

    [RelayCommand]
    private async Task AskAgentCompareAsync()
    {
        if (_opener is null || SelectedRow is null) return;
        var other = FindCompareTargetRow();
        if (other is null) return;
        var direct = await _convergence.CompareBranchesAsync(_project.Path, SelectedRow.Branch, other.Branch);
        var prompt = _convergence.BuildAgentComparisonPrompt(SelectedRow.Snapshot, other.Snapshot, direct);
        _opener.OpenDefaultAgent(workspaceId: null, new AgentLaunchOptions { Prompt = prompt });
        StatusMessage = PluginText.Get(
            $"已将 {SelectedRow.Branch} 与 {other.Branch} 的对比评审交给智能体。",
            $"Sent comparison of '{SelectedRow.Branch}' vs '{other.Branch}' to an agent tab.");
    }

    [RelayCommand]
    private void AskAgentResolveConflict()
    {
        if (_opener is null || LastResult is not { HasConflicts: true }) return;
        var prompt = _convergence.BuildConflictResolutionPrompt(
            TargetBranch,
            LastResult.ConflictingBranch ?? "",
            LastResult.ConflictedPaths);
        _opener.OpenDefaultAgent(workspaceId: null, new AgentLaunchOptions { Prompt = prompt });
        StatusMessage = PluginText.Get("已打开智能体协助解决合并冲突。", "Opened an agent tab to help resolve the merge conflicts.");
    }

    public async Task<ConvergenceResult?> ExecuteConvergenceAsync()
    {
        if (IsExecuting) return null;
        await RefreshPreflightAsync();
        if (Preflight is not { CanProceed: true })
        {
            ErrorMessage = Preflight?.BlockingReason;
            return null;
        }

        // Secondary confirmation listing every worktree/branch that will be merged or deleted.
        if (_dialogs is not null)
        {
            var keepBranches = Rows.Where(r => r.IsKeep).Select(r => r.Branch).ToList();
            var deleteLines = Preflight.BranchesToDelete.Count > 0
                ? PluginText.Get(
                    $"\n\n即将删除的 worktree 与分支 ({Preflight.BranchesToDelete.Count})：\n• {string.Join("\n• ", Preflight.BranchesToDelete)}",
                    $"\n\nWorktrees & branches to delete ({Preflight.BranchesToDelete.Count}):\n• {string.Join("\n• ", Preflight.BranchesToDelete)}")
                : "";
            var keepLines = keepBranches.Count > 0
                ? PluginText.Get(
                    $"将按「{ExecuteButtonText}」收敛到 {Preflight.TargetBranch}：\n• {string.Join("\n• ", keepBranches)}",
                    $"Will converge into '{Preflight.TargetBranch}' ({ExecuteButtonText}):\n• {string.Join("\n• ", keepBranches)}")
                : PluginText.Get("仅清理选定丢弃的工作区。", "Only cleaning up discarded worktrees.");

            var confirmed = await _dialogs.ConfirmAsync(
                PluginText.Get("确认收敛与清理", "Confirm Worktree Convergence"),
                keepLines + deleteLines,
                ExecuteButtonText,
                isDanger: Preflight.BranchesToDelete.Count > 0);
            if (!confirmed) return null;
        }

        IsExecuting = true;
        ErrorMessage = null;
        StatusMessage = null;
        try
        {
            var result = await _convergence.ExecuteAsync(BuildRequest());
            LastResult = result;
            if (result.Succeeded)
            {
                StatusMessage = result.Summary;
                await RefreshAsync();
            }
            else
            {
                ErrorMessage = result.Error ?? result.Summary;
            }
            return result;
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            return null;
        }
        finally
        {
            IsExecuting = false;
            NotifyDerived();
        }
    }

    public ConvergenceRequest BuildRequest()
    {
        var keepIds = Rows.Where(r => r.IsKeep).Select(r => r.WorkspaceId).ToList();
        var discardIds = Rows.Where(r => r.IsDiscard).Select(r => r.WorkspaceId).ToList();
        var selectedFiles = _selectedFilesByWorkspace.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<string>)kv.Value.ToList(),
            StringComparer.Ordinal);

        return new ConvergenceRequest(
            _project,
            TargetBranch,
            Strategy,
            RebaseBeforeMerge,
            keepIds,
            discardIds,
            RemoveMergedWorkspaces,
            IntegrationBranchName,
            selectedFiles);
    }

    partial void OnSelectedRowChanged(WorktreeConvergenceRowViewModel? value)
    {
        foreach (var row in Rows)
        {
            row.IsActiveSelection = ReferenceEquals(row, value);
        }
        RebuildCompareChoices();
        _ = LoadComparedFilesAsync();
        NotifyDerived();
    }

    partial void OnCompareAgainstSelectionChanged(string? value)
    {
        if (!_ready) return;
        _ = LoadComparedFilesAsync();
        NotifyDerived();
    }

    partial void OnStrategyIndexChanged(int value)
    {
        if (!_ready) return;
        NotifyDerived();
        _ = RefreshPreflightAsync();
    }

    partial void OnTargetBranchChanged(string value)
    {
        if (!_ready) return;
        _ = RefreshPreflightAsync();
    }

    partial void OnIntegrationBranchNameChanged(string value)
    {
        if (!_ready) return;
        _ = RefreshPreflightAsync();
    }

    partial void OnRemoveMergedWorkspacesChanged(bool value)
    {
        if (!_ready) return;
        _ = RefreshPreflightAsync();
    }

    private void OnTriageChanged()
    {
        NotifyDerived();
        _ = RefreshPreflightAsync();
    }

    private void RebuildCompareChoices()
    {
        CompareAgainstChoices.Clear();
        var baseChoice = PluginText.Get($"基准 ({TargetBranch})", $"Base ({TargetBranch})");
        CompareAgainstChoices.Add(baseChoice);
        foreach (var row in Rows)
        {
            if (SelectedRow is not null && row.WorkspaceId == SelectedRow.WorkspaceId) continue;
            CompareAgainstChoices.Add(row.Branch);
        }
        CompareAgainstSelection = baseChoice;
    }

    private WorktreeConvergenceRowViewModel? FindCompareTargetRow()
    {
        if (string.IsNullOrWhiteSpace(CompareAgainstSelection)) return null;
        return Rows.FirstOrDefault(r => string.Equals(r.Branch, CompareAgainstSelection, StringComparison.Ordinal));
    }

    private (string BaseRef, string HeadRef, bool UseThreeDot) ResolveCompareRefs()
    {
        if (SelectedRow is null) return (TargetBranch, TargetBranch, true);
        var other = FindCompareTargetRow();
        return other is not null
            ? (other.Branch, SelectedRow.Branch, false)
            : (SelectedRow.BaseRef, SelectedRow.Branch, true);
    }

    private async Task LoadComparedFilesAsync()
    {
        ComparedFiles.Clear();
        DiffPreviewText = "";
        if (SelectedRow is null) return;

        var (baseRef, headRef, useThreeDot) = ResolveCompareRefs();
        var summary = useThreeDot && string.Equals(baseRef, SelectedRow.BaseRef, StringComparison.Ordinal)
            ? SelectedRow.Snapshot.DiffSummary
            : await _git.GetBranchDiffSummaryAsync(_project.Path, baseRef, headRef, useThreeDot);

        if (summary is null) return;

        var selectedSet = _selectedFilesByWorkspace.TryGetValue(SelectedRow.WorkspaceId, out var set)
            ? set
            : (_selectedFilesByWorkspace[SelectedRow.WorkspaceId] = new HashSet<string>(StringComparer.Ordinal));

        foreach (var file in summary.Files)
        {
            var isChecked = selectedSet.Contains(file.Path);
            ConvergenceFileRowViewModel? fileVm = null;
            fileVm = new ConvergenceFileRowViewModel(file, isChecked, () =>
            {
                if (fileVm is null) return;
                if (fileVm.IsSelected) selectedSet.Add(fileVm.Path);
                else selectedSet.Remove(fileVm.Path);
                _ = RefreshPreflightAsync();
            });
            ComparedFiles.Add(fileVm);
        }

        if (ComparedFiles.Count > 0)
        {
            await PreviewFileAsync(ComparedFiles[0]);
        }
    }

    private async Task RefreshPreflightAsync()
    {
        try
        {
            Preflight = await _convergence.EvaluatePreflightAsync(BuildRequest());
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        NotifyDerived();
    }

    private void NotifyDerived()
    {
        OnPropertyChanged(nameof(Strategy));
        OnPropertyChanged(nameof(IsCombineStrategy));
        OnPropertyChanged(nameof(IsCherryPickStrategy));
        OnPropertyChanged(nameof(ShowEmpty));
        OnPropertyChanged(nameof(HasSelectedRow));
        OnPropertyChanged(nameof(HasStatusMessage));
        OnPropertyChanged(nameof(HasErrorMessage));
        OnPropertyChanged(nameof(HasConflictResult));
        OnPropertyChanged(nameof(CanCompareWithAgent));
        OnPropertyChanged(nameof(CanExecute));
        OnPropertyChanged(nameof(KeepCountSummary));
        OnPropertyChanged(nameof(PreflightCleanText));
        OnPropertyChanged(nameof(PreflightCleanupSummary));
        OnPropertyChanged(nameof(PreflightBlockingText));
        OnPropertyChanged(nameof(HasPreflightBlocking));
        OnPropertyChanged(nameof(ExecuteButtonText));
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
}
