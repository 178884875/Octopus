using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Octopus.App.Plugins;
using Octopus.App.Services;
using Octopus.App.Services.Forge;

namespace Octopus.App.Files;

public sealed record PrCommentDisplayRow(string Author, string Location, string Body, bool IsPending, PendingReviewComment? PendingRef = null);

public sealed partial class DiffTabViewModel
{
    private readonly IPullRequestReviewSessionStore? _prReviewStore;
    private readonly IPullRequestProvider? _prProvider;
    private readonly IDialogService? _dialogs;

    /// <summary>Hook set by the view to read the current cursor line in the modified diff editor for inline comments.</summary>
    public Func<int?>? ReadCurrentModifiedLine { get; set; }

    public ObservableCollection<PrCommentDisplayRow> FileReviewComments { get; } = [];

    [ObservableProperty] public partial bool IsPrReviewOpen { get; set; }
    [ObservableProperty] public partial string NewCommentLineText { get; set; } = "";
    [ObservableProperty] public partial string NewCommentBody { get; set; } = "";
    [ObservableProperty] public partial string ReviewSummaryBody { get; set; } = "";
    [ObservableProperty] public partial bool IsSubmittingPrReview { get; set; }
    [ObservableProperty] public partial string? PrReviewFeedback { get; set; }

    public bool HasActivePrForDiff => _prReviewStore?.GetActivePr(Request.RepositoryRoot) is not null;
    public int PendingReviewCount => _prReviewStore?.GetPendingComments(Request.RepositoryRoot).Count ?? 0;
    public bool HasPrReviewFeedback => !string.IsNullOrWhiteSpace(PrReviewFeedback);

    public string PrReviewToggleLabel => PendingReviewCount > 0
        ? PluginText.Get($"PR 评审 ({PendingReviewCount})", $"PR Review ({PendingReviewCount})")
        : PluginText.Get("PR 评审", "PR Review");

    public string PrReviewHeaderTitle
    {
        get
        {
            var pr = _prReviewStore?.GetActivePr(Request.RepositoryRoot);
            return pr is null
                ? ""
                : PluginText.Get($"PR #{pr.Number} 评审 · {FileLabel}", $"PR #{pr.Number} Review · {FileLabel}");
        }
    }

    public string LabelLineOptional => PluginText.Get("行号（留空为文件级评论）", "Line (blank for file-level)");
    public string LabelUseCursorLine => PluginText.Get("取光标行", "Cursor line");
    public string LabelAddPendingComment => PluginText.Get("加入待提交评论", "Add Pending Comment");
    public string LabelReviewSummary => PluginText.Get("总评说明 (可选)", "Overall review summary (optional)");
    public string LabelSubmitApprove => PluginText.Get("批准 (Approve)", "Approve");
    public string LabelSubmitRequestChanges => PluginText.Get("请求修改", "Request Changes");
    public string LabelSubmitComment => PluginText.Get("仅评论", "Comment");

    partial void OnPrReviewFeedbackChanged(string? value) => OnPropertyChanged(nameof(HasPrReviewFeedback));

    private void InitPrReview()
    {
        if (_prReviewStore is not null)
        {
            _prReviewStore.Changed += OnPrReviewStoreChanged;
            RefreshPrReviewList();
        }
    }

    private void DisposePrReview()
    {
        _prReviewStore?.Changed -= OnPrReviewStoreChanged;
    }

    private void OnPrReviewStoreChanged(object? sender, string repoKey) => _ui.Post(() =>
    {
        if (!_disposed) RefreshPrReviewList();
    });

    private void RefreshPrReviewList()
    {
        FileReviewComments.Clear();
        if (_prReviewStore is null) return;

        var pr = _prReviewStore.GetActivePr(Request.RepositoryRoot);
        if (pr is not null)
        {
            foreach (var c in pr.Comments)
            {
                if (!string.IsNullOrWhiteSpace(c.Path) && !string.Equals(c.Path, Request.Path, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                var loc = string.IsNullOrWhiteSpace(c.Path)
                    ? PluginText.Get("PR 全局", "General")
                    : c.Line is > 0 ? $"L{c.Line}" : PluginText.Get("文件级", "File");
                FileReviewComments.Add(new PrCommentDisplayRow(c.Author, loc, c.Body, IsPending: false));
            }

            foreach (var p in _prReviewStore.GetPendingComments(Request.RepositoryRoot))
            {
                if (!string.Equals(p.Path, Request.Path, StringComparison.OrdinalIgnoreCase)) continue;
                var loc = p.Line is > 0
                    ? PluginText.Get($"待提交 · L{p.Line}", $"Pending · L{p.Line}")
                    : PluginText.Get("待提交 · 文件级", "Pending · File");
                FileReviewComments.Add(new PrCommentDisplayRow(PluginText.Get("我", "You"), loc, p.Body, IsPending: true, p));
            }
        }

        OnPropertyChanged(nameof(HasActivePrForDiff));
        OnPropertyChanged(nameof(PendingReviewCount));
        OnPropertyChanged(nameof(PrReviewToggleLabel));
        OnPropertyChanged(nameof(PrReviewHeaderTitle));
    }

    [RelayCommand]
    private void TogglePrReview()
    {
        IsPrReviewOpen = !IsPrReviewOpen;
        if (IsPrReviewOpen)
        {
            CaptureCursorLine();
            RefreshPrReviewList();
        }
    }

    [RelayCommand]
    private void CaptureCursorLine()
    {
        var line = ReadCurrentModifiedLine?.Invoke();
        if (line is > 0)
        {
            NewCommentLineText = line.Value.ToString(CultureInfo.InvariantCulture);
        }
    }

    [RelayCommand]
    private void AddPendingReviewComment()
    {
        if (_prReviewStore is null || string.IsNullOrWhiteSpace(NewCommentBody)) return;
        int? parsedLine = null;
        if (!string.IsNullOrWhiteSpace(NewCommentLineText))
        {
            if (int.TryParse(NewCommentLineText.Trim(), CultureInfo.InvariantCulture, out var n) && n > 0)
            {
                parsedLine = n;
            }
            else
            {
                PrReviewFeedback = PluginText.Get("行号必须是正整数，或留空以添加文件级评论。", "Line must be a positive integer, or leave blank for a file-level comment.");
                return;
            }
        }

        _prReviewStore.AddPendingComment(Request.RepositoryRoot, new PendingReviewComment(Request.Path, parsedLine, NewCommentBody.Trim()));
        NewCommentBody = "";
        PrReviewFeedback = PluginText.Get("已添加到待提交评审列表。", "Added to pending review.");
        RefreshPrReviewList();
    }

    [RelayCommand]
    private void RemovePendingReviewComment(PrCommentDisplayRow? row)
    {
        if (row?.PendingRef is null || _prReviewStore is null) return;
        _prReviewStore.RemovePendingComment(Request.RepositoryRoot, row.PendingRef);
        RefreshPrReviewList();
    }

    [RelayCommand]
    private Task SubmitPrApproveAsync() => SubmitPrReviewCoreAsync(PullRequestReviewEvent.Approve);

    [RelayCommand]
    private Task SubmitPrRequestChangesAsync() => SubmitPrReviewCoreAsync(PullRequestReviewEvent.RequestChanges);

    [RelayCommand]
    private Task SubmitPrCommentAsync() => SubmitPrReviewCoreAsync(PullRequestReviewEvent.Comment);

    public async Task<ForgeOperationResult?> SubmitPrReviewCoreAsync(PullRequestReviewEvent reviewEvent)
    {
        if (_prReviewStore is null || _prProvider is null || IsSubmittingPrReview) return null;
        var pr = _prReviewStore.GetActivePr(Request.RepositoryRoot);
        if (pr is null) return null;

        var pending = _prReviewStore.GetPendingComments(Request.RepositoryRoot);
        if (reviewEvent == PullRequestReviewEvent.Comment && pending.Count == 0 && string.IsNullOrWhiteSpace(ReviewSummaryBody))
        {
            PrReviewFeedback = PluginText.Get("请至少填写一条评论或总评说明。", "Add at least one comment or review summary first.");
            return null;
        }

        if (_dialogs is not null)
        {
            var eventText = reviewEvent switch
            {
                PullRequestReviewEvent.Approve => PluginText.Get("批准 (Approve)", "Approve"),
                PullRequestReviewEvent.RequestChanges => PluginText.Get("请求修改 (Request Changes)", "Request Changes"),
                _ => PluginText.Get("评论 (Comment)", "Comment"),
            };
            var ok = await _dialogs.ConfirmAsync(
                PluginText.Get($"确认提交 PR #{pr.Number} 评审", $"Confirm PR #{pr.Number} Review"),
                PluginText.Get(
                    $"将向 GitHub PR #{pr.Number} 提交「{eventText}」评审，包含 {pending.Count} 条行内/文件评论。",
                    $"Submit '{eventText}' review to GitHub PR #{pr.Number} with {pending.Count} pending comment(s)?"),
                PluginText.Get("提交评审", "Submit Review"),
                isDanger: reviewEvent == PullRequestReviewEvent.RequestChanges);
            if (!ok) return null;
        }

        IsSubmittingPrReview = true;
        PrReviewFeedback = null;
        try
        {
            var req = new SubmitPullRequestReviewRequest(pr.Number, reviewEvent, ReviewSummaryBody.Trim(), pending);
            var res = await _prProvider.SubmitReviewAsync(Request.RepositoryRoot, req);
            if (res.Succeeded)
            {
                _prReviewStore.ClearPendingComments(Request.RepositoryRoot);
                ReviewSummaryBody = "";
                PrReviewFeedback = PluginText.Get("评审已提交到 GitHub。", "Review submitted to GitHub.");
                var refreshed = await _prProvider.GetCurrentBranchPrAsync(Request.RepositoryRoot, pr.HeadBranch);
                if (refreshed is not null) _prReviewStore.SetActivePr(Request.RepositoryRoot, refreshed);
            }
            else
            {
                PrReviewFeedback = res.Error ?? PluginText.Get("提交评审失败。", "Failed to submit review.");
            }
            RefreshPrReviewList();
            return res;
        }
        finally
        {
            IsSubmittingPrReview = false;
        }
    }
}
