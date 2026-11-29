using System.Collections.Concurrent;
using System.Text;

namespace Octopus.App.Services.Forge;

/// <summary>
/// Tracks active PR review state and pending inline/file comments per repository root so the Git panel and Diff tabs
/// share live PR context, pending reviews, and agent review-comment handoffs.
/// </summary>
public interface IPullRequestReviewSessionStore
{
    event EventHandler<string>? Changed;

    PullRequestInfo? GetActivePr(string repositoryRoot);
    void SetActivePr(string repositoryRoot, PullRequestInfo? pr);

    IReadOnlyList<PendingReviewComment> GetPendingComments(string repositoryRoot);
    void AddPendingComment(string repositoryRoot, PendingReviewComment comment);
    void RemovePendingComment(string repositoryRoot, PendingReviewComment comment);
    void ClearPendingComments(string repositoryRoot);

    /// <summary>Marks a PR as currently being addressed by an agent so the next push can offer/trigger an "已处理" reply.</summary>
    void MarkAgentAddressingPr(string repositoryRoot, int prNumber);
    int? ConsumeAgentAddressingPr(string repositoryRoot);
    int? PeekAgentAddressingPr(string repositoryRoot);

    string BuildAddressReviewCommentsPrompt(PullRequestInfo pr);
}

public sealed class PullRequestReviewSessionStore : IPullRequestReviewSessionStore
{
    private sealed class RepoSession
    {
        public PullRequestInfo? ActivePr { get; set; }
        public List<PendingReviewComment> PendingComments { get; } = [];
        public int? AgentAddressingPrNumber { get; set; }
    }

    private readonly ConcurrentDictionary<string, RepoSession> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public event EventHandler<string>? Changed;

    public PullRequestInfo? GetActivePr(string repositoryRoot)
    {
        var key = Normalize(repositoryRoot);
        return _sessions.TryGetValue(key, out var s) ? s.ActivePr : null;
    }

    public void SetActivePr(string repositoryRoot, PullRequestInfo? pr)
    {
        var key = Normalize(repositoryRoot);
        var session = _sessions.GetOrAdd(key, _ => new RepoSession());
        lock (session)
        {
            if (session.ActivePr is not null && pr is not null && session.ActivePr.Number != pr.Number)
            {
                session.PendingComments.Clear();
            }
            session.ActivePr = pr;
        }
        Changed?.Invoke(this, key);
    }

    public IReadOnlyList<PendingReviewComment> GetPendingComments(string repositoryRoot)
    {
        var key = Normalize(repositoryRoot);
        if (!_sessions.TryGetValue(key, out var session)) return [];
        lock (session)
        {
            return [.. session.PendingComments];
        }
    }

    public void AddPendingComment(string repositoryRoot, PendingReviewComment comment)
    {
        var key = Normalize(repositoryRoot);
        var session = _sessions.GetOrAdd(key, _ => new RepoSession());
        lock (session)
        {
            session.PendingComments.Add(comment);
        }
        Changed?.Invoke(this, key);
    }

    public void RemovePendingComment(string repositoryRoot, PendingReviewComment comment)
    {
        var key = Normalize(repositoryRoot);
        if (!_sessions.TryGetValue(key, out var session)) return;
        lock (session)
        {
            session.PendingComments.Remove(comment);
        }
        Changed?.Invoke(this, key);
    }

    public void ClearPendingComments(string repositoryRoot)
    {
        var key = Normalize(repositoryRoot);
        if (!_sessions.TryGetValue(key, out var session)) return;
        lock (session)
        {
            session.PendingComments.Clear();
        }
        Changed?.Invoke(this, key);
    }

    public void MarkAgentAddressingPr(string repositoryRoot, int prNumber)
    {
        var key = Normalize(repositoryRoot);
        var session = _sessions.GetOrAdd(key, _ => new RepoSession());
        lock (session)
        {
            session.AgentAddressingPrNumber = prNumber;
        }
        Changed?.Invoke(this, key);
    }

    public int? ConsumeAgentAddressingPr(string repositoryRoot)
    {
        var key = Normalize(repositoryRoot);
        if (!_sessions.TryGetValue(key, out var session)) return null;
        int? prNumber;
        lock (session)
        {
            prNumber = session.AgentAddressingPrNumber;
            session.AgentAddressingPrNumber = null;
        }
        if (prNumber is not null) Changed?.Invoke(this, key);
        return prNumber;
    }

    public int? PeekAgentAddressingPr(string repositoryRoot)
    {
        var key = Normalize(repositoryRoot);
        if (!_sessions.TryGetValue(key, out var session)) return null;
        lock (session)
        {
            return session.AgentAddressingPrNumber;
        }
    }

    public string BuildAddressReviewCommentsPrompt(PullRequestInfo pr)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Please address the GitHub Pull Request review comments and/or failing checks for PR #{pr.Number}: {pr.Title}");
        if (!string.IsNullOrWhiteSpace(pr.Url))
        {
            sb.AppendLine($"PR URL: {pr.Url}");
        }
        sb.AppendLine($"Branch: `{pr.HeadBranch}` -> `{pr.BaseBranch}`");
        sb.AppendLine();

        var failedChecks = pr.Checks.Where(c => c.IsFailed).ToList();
        if (failedChecks.Count > 0)
        {
            sb.AppendLine("### Failing CI Checks");
            foreach (var check in failedChecks)
            {
                sb.AppendLine($"- {check.Name} ({check.Conclusion ?? check.State})");
            }
            sb.AppendLine();
        }

        if (pr.Comments.Count > 0)
        {
            sb.AppendLine("### Review Comments");
            foreach (var c in pr.Comments)
            {
                var location = string.IsNullOrWhiteSpace(c.Path)
                    ? "General"
                    : c.Line is > 0 ? $"`{c.Path}:{c.Line}`" : $"`{c.Path}`";
                sb.AppendLine($"- **{c.Author}** ({location}):");
                sb.AppendLine($"  {c.Body.Replace("\r\n", "\n").Replace("\n", "\n  ")}");
            }
            sb.AppendLine();
        }

        sb.AppendLine("Make the necessary code fixes, run the relevant tests to verify, commit your changes cleanly, and let me know once ready to push.");
        return sb.ToString();
    }

    private static string Normalize(string repositoryRoot) =>
        string.IsNullOrWhiteSpace(repositoryRoot) ? "" : Path.GetFullPath(repositoryRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
