namespace Octopus.App.Services.Forge;

public sealed record ForgeAvailability(
    bool IsAvailable,
    bool IsInstalled,
    bool IsAuthenticated,
    string ProviderName,
    string? Message = null,
    string? GuidanceCommand = null);

public sealed record PullRequestCheck(
    string Name,
    string State,
    string? Conclusion,
    string? WorkflowName = null,
    string? DetailsUrl = null,
    long? RunId = null)
{
    public bool IsFailed =>
        string.Equals(Conclusion, "FAILURE", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Conclusion, "TIMED_OUT", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Conclusion, "CANCELLED", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Conclusion, "ERROR", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(State, "FAILURE", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(State, "ERROR", StringComparison.OrdinalIgnoreCase);

    public bool IsPassed =>
        string.Equals(Conclusion, "SUCCESS", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Conclusion, "NEUTRAL", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Conclusion, "SKIPPED", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(State, "SUCCESS", StringComparison.OrdinalIgnoreCase);

    public bool IsPending => !IsPassed && !IsFailed;
}

public sealed record PullRequestReviewComment(
    long Id,
    string Author,
    string Body,
    string? Path,
    int? Line,
    string? Side,
    DateTimeOffset CreatedAt,
    string? Url = null,
    bool IsResolved = false);

public sealed record PullRequestInfo(
    int Number,
    string Title,
    string Body,
    string State,
    bool IsDraft,
    string Url,
    string HeadBranch,
    string BaseBranch,
    string? ReviewDecision,
    string? Mergeable,
    string? MergeStateStatus,
    IReadOnlyList<PullRequestCheck> Checks,
    IReadOnlyList<PullRequestReviewComment> Comments)
{
    public bool HasConflicts => string.Equals(Mergeable, "CONFLICTING", StringComparison.OrdinalIgnoreCase);
    public bool HasFailedChecks => Checks.Any(c => c.IsFailed);
    public bool HasPendingChecks => Checks.Any(c => c.IsPending);
    public int PassedChecksCount => Checks.Count(c => c.IsPassed);
    public int FailedChecksCount => Checks.Count(c => c.IsFailed);

    public string ChecksSummary => Checks.Count == 0
        ? "No CI checks"
        : HasFailedChecks
            ? $"CI {FailedChecksCount} failed / {Checks.Count}"
            : HasPendingChecks
                ? $"CI {PassedChecksCount}/{Checks.Count} running"
                : $"CI {PassedChecksCount}/{Checks.Count} passed";
}

public sealed record CreatePullRequestRequest(
    string Title,
    string Body,
    string BaseBranch,
    bool IsDraft,
    IReadOnlyList<string> Reviewers,
    string? HeadBranch = null);

public sealed record CreatePullRequestResult(
    bool Succeeded,
    PullRequestInfo? PullRequest,
    string? Url,
    string? Error = null);

public enum PullRequestReviewEvent
{
    Comment,
    Approve,
    RequestChanges,
}

public sealed record PendingReviewComment(
    string Path,
    int? Line,
    string Body,
    string Side = "RIGHT");

public sealed record SubmitPullRequestReviewRequest(
    int PrNumber,
    PullRequestReviewEvent Event,
    string Body,
    IReadOnlyList<PendingReviewComment> Comments);

public sealed record ForgeOperationResult(
    bool Succeeded,
    string? Message = null,
    string? Error = null);

/// <summary>
/// Provider-abstracted forge PR workflow (GitHub CLI first; designed so GitLab/Gitee providers can plug in cleanly).
/// </summary>
public interface IPullRequestProvider
{
    string ProviderId { get; }

    Task<ForgeAvailability> CheckAvailabilityAsync(string repositoryRoot, CancellationToken cancellationToken = default);
    Task<PullRequestInfo?> GetCurrentBranchPrAsync(string repositoryRoot, string? branchName = null, CancellationToken cancellationToken = default);
    Task<CreatePullRequestResult> CreatePullRequestAsync(string repositoryRoot, CreatePullRequestRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PullRequestCheck>> GetPrChecksAsync(string repositoryRoot, int prNumber, CancellationToken cancellationToken = default);
    Task<string?> GetFailedCheckLogSummaryAsync(string repositoryRoot, PullRequestCheck check, int maxLines = 80, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<PullRequestReviewComment>> GetPrReviewCommentsAsync(string repositoryRoot, int prNumber, CancellationToken cancellationToken = default);
    Task<ForgeOperationResult> SubmitReviewAsync(string repositoryRoot, SubmitPullRequestReviewRequest request, CancellationToken cancellationToken = default);
    Task<ForgeOperationResult> PostPrCommentAsync(string repositoryRoot, int prNumber, string body, CancellationToken cancellationToken = default);
    Task<ForgeOperationResult> FetchPrBranchAsync(string repositoryRoot, int prNumber, string localBranchName, CancellationToken cancellationToken = default);
}
