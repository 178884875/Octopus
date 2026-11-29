using CommunityToolkit.Mvvm.ComponentModel;
using Octopus.App.Plugins;
using Octopus.App.Services.Forge;

namespace Octopus.App.Dialogs;

public sealed partial class CreatePullRequestViewModel : ObservableObject
{
    public CreatePullRequestViewModel(
        string currentBranch,
        IReadOnlyList<string> baseBranches,
        string? defaultTitle,
        string? defaultBody = null)
    {
        CurrentBranch = currentBranch;
        BaseBranches = baseBranches.Count > 0 ? baseBranches : ["main"];
        BaseBranch = BaseBranches.FirstOrDefault(b =>
            string.Equals(b, "main", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(b, "master", StringComparison.OrdinalIgnoreCase)) ?? BaseBranches[0];
        Title = string.IsNullOrWhiteSpace(defaultTitle) ? currentBranch : defaultTitle.Trim();
        Body = defaultBody ?? "";
    }

    public event EventHandler? ValidationChanged;

    public string CurrentBranch { get; }
    public IReadOnlyList<string> BaseBranches { get; }

    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial string Body { get; set; } = "";
    [ObservableProperty] public partial string BaseBranch { get; set; } = "main";
    [ObservableProperty] public partial bool IsDraft { get; set; }
    [ObservableProperty] public partial string ReviewersText { get; set; } = "";

    public bool CanConfirm => !string.IsNullOrWhiteSpace(Title) && !string.IsNullOrWhiteSpace(BaseBranch);

    public string LabelHeadBranch => PluginText.Get($"源分支：{CurrentBranch}", $"Head branch: {CurrentBranch}");
    public string LabelTitle => PluginText.Get("PR 标题", "Pull Request Title");
    public string LabelBaseBranch => PluginText.Get("目标 Base 分支", "Base branch");
    public string LabelBody => PluginText.Get("描述 (支持 Markdown)", "Description (Markdown)");
    public string LabelBodyPlaceholder => PluginText.Get("## 变更说明\n- ...", "## Summary\n- ...");
    public string LabelDraft => PluginText.Get("创建为草稿 PR (Draft)", "Create as Draft PR");
    public string LabelReviewers => PluginText.Get("评审人 (GitHub 用户名，逗号分隔，可选)", "Reviewers (comma-separated GitHub handles, optional)");
    public string LabelConfirmHint => PluginText.Get(
        "创建 PR 属于对外操作，确认后将调用本地 gh CLI 向 GitHub 创建 Pull Request。",
        "Creating a PR is an external action. Confirming will run local gh CLI to open the Pull Request on GitHub.");

    partial void OnTitleChanged(string value)
    {
        OnPropertyChanged(nameof(CanConfirm));
        ValidationChanged?.Invoke(this, EventArgs.Empty);
    }

    partial void OnBaseBranchChanged(string value)
    {
        OnPropertyChanged(nameof(CanConfirm));
        ValidationChanged?.Invoke(this, EventArgs.Empty);
    }

    public CreatePullRequestRequest? BuildRequest()
    {
        if (!CanConfirm) return null;
        var reviewers = ReviewersText
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(r => r.TrimStart('@'))
            .Where(r => r.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new CreatePullRequestRequest(
            Title.Trim(),
            Body.Trim(),
            BaseBranch.Trim(),
            IsDraft,
            reviewers,
            HeadBranch: CurrentBranch);
    }
}
