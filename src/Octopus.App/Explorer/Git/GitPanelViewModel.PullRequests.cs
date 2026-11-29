using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.App.Services.Forge;
using Octopus.App.Services.Workspaces;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;

namespace Octopus.App.Explorer.Git;

public sealed record PrCheckRowViewModel(PullRequestCheck Check)
{
    public string Name => Check.Name;
    public string StatusIcon => Check.IsFailed ? "✕" : Check.IsPassed ? "✓" : "●";
    public string StatusText => Check.Conclusion ?? Check.State;
    public bool IsFailed => Check.IsFailed;
    public bool IsPassed => Check.IsPassed;
    public bool CanViewLog => Check.IsFailed;
    public string ViewLogLabel => PluginText.Get("日志", "Log");
}

public sealed partial class GitPanelViewModel
{
    private readonly IPullRequestProvider? _pullRequests;
    private readonly IPullRequestReviewSessionStore? _prReviewStore;
    private readonly IProjectService? _projects;
    private readonly IWorkspaceManager? _workspaceManager;
    private readonly IItemOpener? _itemOpener;
    private readonly IFileOpener? _fileOpener;

    [ObservableProperty] public partial PullRequestInfo? ActivePr { get; private set; }
    [ObservableProperty] public partial ForgeAvailability? PrAvailability { get; private set; }
    [ObservableProperty] public partial bool IsLoadingPr { get; private set; }
    [ObservableProperty] public partial bool IsPrChecksExpanded { get; set; }
    [ObservableProperty] public partial string? FailedCheckLogSummary { get; private set; }
    [ObservableProperty] public partial string? PrFeedbackMessage { get; private set; }

    public ObservableCollection<PrCheckRowViewModel> PrChecks { get; } = [];

    public bool ShowPrSection => _pullRequests is not null && ReferenceEquals(_git, _local) && !string.IsNullOrWhiteSpace(_root);
    public bool HasActivePr => ActivePr is not null;
    public bool ShowCreatePrButton => ShowPrSection && ActivePr is null && (PrAvailability is null || PrAvailability.IsAvailable);
    public bool ShowPrUnavailableBanner => ShowPrSection && PrAvailability is { IsAvailable: false };
    public bool HasPrChecks => PrChecks.Count > 0;
    public bool HasFailedCheckLog => !string.IsNullOrWhiteSpace(FailedCheckLogSummary);
    public bool HasPrFeedback => !string.IsNullOrWhiteSpace(PrFeedbackMessage);
    public bool CanHandOffPrToAgent => HasActivePr && _itemOpener is not null && (ActivePr!.Comments.Count > 0 || ActivePr.HasFailedChecks);
    public bool HasPendingAgentReply => HasActivePr && _root is not null && _prReviewStore?.PeekAgentAddressingPr(_root) == ActivePr!.Number;

    public string PrUnavailableText => PrAvailability is null
        ? ""
        : string.IsNullOrWhiteSpace(PrAvailability.GuidanceCommand)
            ? (PrAvailability.Message ?? "")
            : $"{PrAvailability.Message} ({PrAvailability.GuidanceCommand})";

    public string PrHeaderTitle => ActivePr is null ? "" : $"PR #{ActivePr.Number}: {ActivePr.Title}";

    public string PrStatusBadge
    {
        get
        {
            if (ActivePr is null) return "";
            if (ActivePr.IsDraft) return PluginText.Get("草稿", "Draft");
            if (ActivePr.HasConflicts) return PluginText.Get("有冲突", "Conflicts");
            return ActivePr.ReviewDecision?.ToUpperInvariant() switch
            {
                "APPROVED" => PluginText.Get("已批准", "Approved"),
                "CHANGES_REQUESTED" => PluginText.Get("需修改", "Changes requested"),
                _ => string.Equals(ActivePr.State, "MERGED", StringComparison.OrdinalIgnoreCase)
                    ? PluginText.Get("已合并", "Merged")
                    : PluginText.Get("待评审", "Review pending"),
            };
        }
    }

    public string PrChecksSummaryText => ActivePr?.ChecksSummary ?? "";
    public string PrCommentsBadge => ActivePr is null ? "" : PluginText.Get($"{ActivePr.Comments.Count} 条评论", $"{ActivePr.Comments.Count} comment(s)");
    public string CreatePrLabel => PluginText.Get("创建 Pull Request", "Create Pull Request");
    public string RefreshPrLabel => PluginText.Get("刷新 PR", "Refresh PR");
    public string OpenPrInBrowserLabel => PluginText.Get("浏览器打开", "Open");
    public string CheckoutPrWorktreeLabel => PluginText.Get("拉取到本地评审", "Review Locally");
    public string AgentAddressPrLabel => PluginText.Get("让智能体处理评审", "Agent Fix Review");
    public string ReplyAddressedLabel => PluginText.Get("回复已处理", "Reply Resolved");
    public string ToggleChecksLabel => IsPrChecksExpanded
        ? PluginText.Get("收起 CI 检查", "Hide CI checks")
        : PluginText.Get("查看 CI 检查", "Show CI checks");

    partial void OnActivePrChanged(PullRequestInfo? value) => NotifyPrProperties();
    partial void OnPrAvailabilityChanged(ForgeAvailability? value) => NotifyPrProperties();
    partial void OnIsPrChecksExpandedChanged(bool value) => OnPropertyChanged(nameof(ToggleChecksLabel));
    partial void OnFailedCheckLogSummaryChanged(string? value) => OnPropertyChanged(nameof(HasFailedCheckLog));
    partial void OnPrFeedbackMessageChanged(string? value) => OnPropertyChanged(nameof(HasPrFeedback));

    private void ResetPrState()
    {
        ActivePr = null;
        PrAvailability = null;
        IsPrChecksExpanded = false;
        FailedCheckLogSummary = null;
        PrFeedbackMessage = null;
        PrChecks.Clear();
        NotifyPrProperties();
    }

    [RelayCommand]
    public async Task RefreshPrStatusAsync()
    {
        if (!ShowPrSection || _pullRequests is null || _root is not { } root) return;
        IsLoadingPr = true;
        PrFeedbackMessage = null;
        FailedCheckLogSummary = null;
        try
        {
            var availability = await _pullRequests.CheckAvailabilityAsync(root);
            PrAvailability = availability;
            if (!availability.IsAvailable)
            {
                ActivePr = null;
                PrChecks.Clear();
                _prReviewStore?.SetActivePr(root, null);
                return;
            }

            var pr = await _pullRequests.GetCurrentBranchPrAsync(root, string.IsNullOrWhiteSpace(BranchName) ? null : BranchName);
            ActivePr = pr;
            _prReviewStore?.SetActivePr(root, pr);
            PrChecks.Clear();
            if (pr is not null)
            {
                foreach (var check in pr.Checks)
                {
                    PrChecks.Add(new PrCheckRowViewModel(check));
                }
            }
        }
        catch (Exception ex)
        {
            PrFeedbackMessage = ex.Message;
        }
        finally
        {
            IsLoadingPr = false;
            NotifyPrProperties();
        }
    }

    [RelayCommand]
    public async Task CreatePullRequestAsync()
    {
        if (!ShowPrSection || _pullRequests is null || _dialogs is null || _root is not { } root) return;

        var availability = await _pullRequests.CheckAvailabilityAsync(root);
        PrAvailability = availability;
        if (!availability.IsAvailable)
        {
            PrFeedbackMessage = PrUnavailableText;
            return;
        }

        var currentBranch = string.IsNullOrWhiteSpace(BranchName) ? "HEAD" : BranchName;
        var baseBranches = Branches
            .Where(b => !b.IsRemote && !string.Equals(b.Name, currentBranch, StringComparison.Ordinal))
            .Select(b => b.Name)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (baseBranches.Count == 0) baseBranches.Add("main");

        var lastCommit = await _git.GetLastCommitMessageAsync(root);
        var defaultTitle = !string.IsNullOrWhiteSpace(lastCommit)
            ? lastCommit.Split('\n')[0].Trim()
            : currentBranch;

        var request = await _dialogs.AskCreatePullRequestAsync(currentBranch, baseBranches, defaultTitle);
        if (request is null) return;

        // Mandatory secondary confirmation before performing external GitHub PR creation.
        var confirmed = await _dialogs.ConfirmAsync(
            PluginText.Get("确认创建 Pull Request", "Confirm Pull Request Creation"),
            PluginText.Get(
                $"即将从分支 `{currentBranch}` 向 `{request.BaseBranch}` 创建{(request.IsDraft ? "草稿 " : "")}PR：\n\n{request.Title}",
                $"Create {(request.IsDraft ? "draft " : "")}Pull Request from `{currentBranch}` into `{request.BaseBranch}`?\n\n{request.Title}"),
            PluginText.Get("确认创建", "Create PR"));
        if (!confirmed) return;

        IsLoadingPr = true;
        PrFeedbackMessage = null;
        try
        {
            var result = await _pullRequests.CreatePullRequestAsync(root, request);
            if (!result.Succeeded)
            {
                PrFeedbackMessage = result.Error ?? PluginText.Get("创建 PR 失败。", "Failed to create Pull Request.");
                return;
            }

            if (result.PullRequest is { } created)
            {
                ActivePr = created;
                _prReviewStore?.SetActivePr(root, created);
                AttachPrToWorkspace(root, currentBranch, created);
            }
            else if (!string.IsNullOrWhiteSpace(result.Url))
            {
                PrFeedbackMessage = PluginText.Get($"已创建 PR：{result.Url}", $"Created PR: {result.Url}");
                await RefreshPrStatusAsync();
                if (ActivePr is not null) AttachPrToWorkspace(root, currentBranch, ActivePr);
            }
        }
        finally
        {
            IsLoadingPr = false;
            NotifyPrProperties();
        }
    }

    [RelayCommand]
    private void TogglePrChecks() => IsPrChecksExpanded = !IsPrChecksExpanded;

    [RelayCommand]
    private async Task ViewFailedCheckLogAsync(PrCheckRowViewModel? row)
    {
        if (row is null || _pullRequests is null || _root is not { } root) return;
        IsLoadingPr = true;
        try
        {
            var summary = await _pullRequests.GetFailedCheckLogSummaryAsync(root, row.Check);
            FailedCheckLogSummary = string.IsNullOrWhiteSpace(summary)
                ? PluginText.Get("未获取到失败日志摘要。", "No failed log excerpt available.")
                : summary;
        }
        finally
        {
            IsLoadingPr = false;
        }
    }

    [RelayCommand]
    private void OpenActivePrInBrowser()
    {
        if (ActivePr is not null && !string.IsNullOrWhiteSpace(ActivePr.Url))
        {
            _fileOpener?.OpenUrl(ActivePr.Url);
        }
    }

    [RelayCommand]
    private async Task CheckoutPrToWorktreeAsync()
    {
        if (ActivePr is null || _pullRequests is null || _workspaceManager is null || _projects?.Current is not { } project || _root is not { } root) return;

        var localBranch = $"pr-{ActivePr.Number}";
        IsLoadingPr = true;
        PrFeedbackMessage = null;
        try
        {
            var fetched = await _pullRequests.FetchPrBranchAsync(project.Path, ActivePr.Number, localBranch);
            if (!fetched.Succeeded)
            {
                PrFeedbackMessage = fetched.Error ?? PluginText.Get("拉取 PR 分支失败。", "Failed to fetch PR branch.");
                return;
            }

            var taskLink = new WorkspaceTaskLink
            {
                Kind = WorkspaceTaskKind.GitHubPr,
                Key = $"PR #{ActivePr.Number}",
                Title = ActivePr.Title,
                Url = ActivePr.Url,
                Body = ActivePr.Body,
            };

            var created = await _workspaceManager.CreateAsync(
                project,
                new CreateWorkspaceRequest(
                    CreateBranch: false,
                    BranchName: localBranch,
                    BaseRef: ActivePr.BaseBranch,
                    IsRemoteBranch: false,
                    Task: taskLink,
                    InjectTaskPrompt: false,
                    AfterCreate: WorkspaceAfterCreate.None));

            if (created.Succeeded && created.Workspace is { } ws)
            {
                _prReviewStore?.SetActivePr(ws.Path, ActivePr);
                PrFeedbackMessage = PluginText.Get(
                    $"已将 PR #{ActivePr.Number} 检出到独立工作区 `{localBranch}`，可在 Diff 查看器中进行行内评审。",
                    $"Checked out PR #{ActivePr.Number} into worktree `{localBranch}` for local diff review.");
            }
            else if (!created.Succeeded)
            {
                PrFeedbackMessage = created.Error ?? PluginText.Get("创建 PR 评审工作区失败。", "Failed to create PR review worktree.");
            }
        }
        finally
        {
            IsLoadingPr = false;
            NotifyPrProperties();
        }
    }

    [RelayCommand]
    private void AskAgentAddressPrReview()
    {
        if (ActivePr is null || _itemOpener is null || _prReviewStore is null || _root is not { } root) return;

        var prompt = _prReviewStore.BuildAddressReviewCommentsPrompt(ActivePr);
        _prReviewStore.MarkAgentAddressingPr(root, ActivePr.Number);

        string? wsId = null;
        if (_projects?.Current is { } project)
        {
            wsId = project.Workspaces.FirstOrDefault(w =>
                string.Equals(w.Path, root, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(w.Branch, BranchName, StringComparison.Ordinal))?.Id;
        }

        _itemOpener.OpenDefaultAgent(wsId, new AgentLaunchOptions { Prompt = prompt });
        PrFeedbackMessage = PluginText.Get(
            $"已将 PR #{ActivePr.Number} 的评审意见交给智能体；push 后可一键回复「已处理」。",
            $"Handed PR #{ActivePr.Number} comments to an agent tab; push to post a resolved reply.");
        NotifyPrProperties();
    }

    [RelayCommand]
    private async Task ReplyPrAddressedAsync()
    {
        if (ActivePr is null || _pullRequests is null || _root is not { } root) return;
        if (_dialogs is not null)
        {
            var ok = await _dialogs.ConfirmAsync(
                PluginText.Get("确认回复 PR 评论", "Confirm PR Reply"),
                PluginText.Get(
                    $"将在 PR #{ActivePr.Number} 下发表评论：「已根据评审意见完成修改并推送。」",
                    $"Post comment on PR #{ActivePr.Number}: \"Addressed the review feedback and pushed updates.\""),
                PluginText.Get("发送回复", "Post Reply"));
            if (!ok) return;
        }

        var body = PluginText.Get("已根据评审意见完成修改并推送。", "Addressed the review feedback and pushed updates.");
        var res = await _pullRequests.PostPrCommentAsync(root, ActivePr.Number, body);
        if (res.Succeeded)
        {
            _prReviewStore?.ConsumeAgentAddressingPr(root);
            PrFeedbackMessage = PluginText.Get($"已在 PR #{ActivePr.Number} 回复处理结果。", $"Posted reply to PR #{ActivePr.Number}.");
            NotifyPrProperties();
        }
        else
        {
            PrFeedbackMessage = res.Error ?? PluginText.Get("发送 PR 回复失败。", "Failed to post reply.");
        }
    }

    private async Task HandlePostPushPrReplyAsync(string root)
    {
        if (_pullRequests is null || _prReviewStore is null) return;
        var prNumber = _prReviewStore.PeekAgentAddressingPr(root);
        if (prNumber is null) return;

        var res = await _pullRequests.PostPrCommentAsync(
            root,
            prNumber.Value,
            PluginText.Get("已根据评审意见完成修改并推送最新提交。", "Addressed the review feedback and pushed the latest commits."));
        if (res.Succeeded)
        {
            _prReviewStore.ConsumeAgentAddressingPr(root);
            PrFeedbackMessage = PluginText.Get(
                $"推送完成，已自动在 PR #{prNumber.Value} 回帖说明「已处理」。",
                $"Push succeeded; automatically posted a resolved reply on PR #{prNumber.Value}.");
            NotifyPrProperties();
        }
    }

    private void AttachPrToWorkspace(string root, string branch, PullRequestInfo pr)
    {
        if (_projects?.Current is not { } project) return;
        var ws = project.Workspaces.FirstOrDefault(w =>
            string.Equals(w.Path, root, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(w.Branch, branch, StringComparison.Ordinal));
        if (ws is null) return;

        ws.Task = new WorkspaceTaskLink
        {
            Kind = WorkspaceTaskKind.GitHubPr,
            Key = $"PR #{pr.Number}",
            Title = pr.Title,
            Url = pr.Url,
            Body = pr.Body,
        };
        _projects.UpdateWorkspace(project, ws);
    }

    private void NotifyPrProperties()
    {
        OnPropertyChanged(nameof(ShowPrSection));
        OnPropertyChanged(nameof(HasActivePr));
        OnPropertyChanged(nameof(ShowCreatePrButton));
        OnPropertyChanged(nameof(ShowPrUnavailableBanner));
        OnPropertyChanged(nameof(HasPrChecks));
        OnPropertyChanged(nameof(CanHandOffPrToAgent));
        OnPropertyChanged(nameof(HasPendingAgentReply));
        OnPropertyChanged(nameof(PrUnavailableText));
        OnPropertyChanged(nameof(PrHeaderTitle));
        OnPropertyChanged(nameof(PrStatusBadge));
        OnPropertyChanged(nameof(PrChecksSummaryText));
        OnPropertyChanged(nameof(PrCommentsBadge));
        OnPropertyChanged(nameof(ToggleChecksLabel));
    }
}
