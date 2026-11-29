using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Octopus.Platform;

namespace Octopus.App.Services.Forge;

/// <summary>GitHub PR lifecycle provider backed by the local <c>gh</c> CLI (reusing user auth, no extra OAuth flow).</summary>
public sealed partial class GhCliPullRequestProvider(
    IProcessRunner runner,
    IExecutableLocator locator,
    ILoginEnvironment loginEnvironment) : IPullRequestProvider
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan LongTimeout = TimeSpan.FromSeconds(45);
    private string? _ghPath;
    private string? _gitPath;

    public string ProviderId => "github-gh";

    public async Task<ForgeAvailability> CheckAvailabilityAsync(string repositoryRoot, CancellationToken cancellationToken = default)
    {
        var (gh, env) = await ResolveGhAsync(cancellationToken).ConfigureAwait(false);
        if (gh is null)
        {
            var installCmd = OperatingSystem.IsWindows()
                ? "winget install GitHub.cli"
                : OperatingSystem.IsMacOS()
                    ? "brew install gh"
                    : "sudo apt install gh";
            return new ForgeAvailability(
                IsAvailable: false,
                IsInstalled: false,
                IsAuthenticated: false,
                ProviderName: "GitHub (gh)",
                Message: "GitHub CLI (gh) is not installed or not found on PATH.",
                GuidanceCommand: installCmd);
        }

        var auth = await runner.RunAsync(gh, ["auth", "status"], env, repositoryRoot, DefaultTimeout, cancellationToken).ConfigureAwait(false);
        if (!auth.Succeeded)
        {
            return new ForgeAvailability(
                IsAvailable: false,
                IsInstalled: true,
                IsAuthenticated: false,
                ProviderName: "GitHub (gh)",
                Message: "GitHub CLI is installed but not logged in. Run `gh auth login` in a terminal to sign in.",
                GuidanceCommand: "gh auth login");
        }

        return new ForgeAvailability(true, true, true, "GitHub (gh)");
    }

    public async Task<PullRequestInfo?> GetCurrentBranchPrAsync(string repositoryRoot, string? branchName = null, CancellationToken cancellationToken = default)
    {
        var (gh, env) = await ResolveGhAsync(cancellationToken).ConfigureAwait(false);
        if (gh is null) return null;

        var args = new List<string> { "pr", "view" };
        if (!string.IsNullOrWhiteSpace(branchName))
        {
            args.Add(branchName.Trim());
        }
        args.Add("--json");
        args.Add("number,title,body,state,isDraft,url,headRefName,baseRefName,reviewDecision,mergeable,mergeStateStatus,statusCheckRollup,comments");

        var result = await runner.RunAsync(gh, args, env, repositoryRoot, DefaultTimeout, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded || string.IsNullOrWhiteSpace(result.StandardOutput)) return null;

        GhPrViewDto? dto;
        try
        {
            dto = JsonSerializer.Deserialize(result.StandardOutput, GhPrJsonContext.Default.GhPrViewDto);
        }
        catch (JsonException)
        {
            return null;
        }
        if (dto is null || dto.Number <= 0) return null;

        var checks = MapChecks(dto.StatusCheckRollup);
        var comments = new List<PullRequestReviewComment>();
        if (dto.Comments is not null)
        {
            var syntheticId = 1L;
            foreach (var c in dto.Comments)
            {
                if (string.IsNullOrWhiteSpace(c.Body)) continue;
                comments.Add(new PullRequestReviewComment(
                    syntheticId++,
                    c.Author?.Login ?? "unknown",
                    c.Body,
                    Path: null,
                    Line: null,
                    Side: null,
                    c.CreatedAt ?? DateTimeOffset.UtcNow,
                    c.Url));
            }
        }

        var inlineComments = await GetInlineCommentsInternalAsync(gh, env, repositoryRoot, dto.Number, cancellationToken).ConfigureAwait(false);
        comments.AddRange(inlineComments);

        return new PullRequestInfo(
            dto.Number,
            dto.Title ?? $"PR #{dto.Number}",
            dto.Body ?? "",
            dto.State ?? "OPEN",
            dto.IsDraft,
            dto.Url ?? "",
            dto.HeadRefName ?? branchName ?? "",
            dto.BaseRefName ?? "main",
            dto.ReviewDecision,
            dto.Mergeable,
            dto.MergeStateStatus,
            checks,
            comments);
    }

    public async Task<CreatePullRequestResult> CreatePullRequestAsync(string repositoryRoot, CreatePullRequestRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Title))
        {
            return new CreatePullRequestResult(false, null, null, "Pull request title is required.");
        }

        var availability = await CheckAvailabilityAsync(repositoryRoot, cancellationToken).ConfigureAwait(false);
        if (!availability.IsAvailable)
        {
            return new CreatePullRequestResult(false, null, null, availability.Message ?? "GitHub CLI is unavailable.");
        }

        var (gh, env) = await ResolveGhAsync(cancellationToken).ConfigureAwait(false);
        if (gh is null) return new CreatePullRequestResult(false, null, null, "gh executable not found.");

        var args = new List<string>
        {
            "pr", "create",
            "--title", request.Title.Trim(),
            "--body", request.Body ?? "",
        };
        if (!string.IsNullOrWhiteSpace(request.BaseBranch))
        {
            args.Add("--base");
            args.Add(request.BaseBranch.Trim());
        }
        if (!string.IsNullOrWhiteSpace(request.HeadBranch))
        {
            args.Add("--head");
            args.Add(request.HeadBranch.Trim());
        }
        if (request.IsDraft)
        {
            args.Add("--draft");
        }
        foreach (var reviewer in request.Reviewers)
        {
            var trimmed = reviewer.Trim().TrimStart('@');
            if (trimmed.Length == 0) continue;
            args.Add("--reviewer");
            args.Add(trimmed);
        }

        var res = await runner.RunAsync(gh, args, env, repositoryRoot, LongTimeout, cancellationToken).ConfigureAwait(false);
        if (!res.Succeeded)
        {
            var err = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
            return new CreatePullRequestResult(false, null, null, string.IsNullOrWhiteSpace(err) ? "gh pr create failed." : err.Trim());
        }

        var url = res.StandardOutput
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(line => line.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || line.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

        var created = await GetCurrentBranchPrAsync(repositoryRoot, request.HeadBranch, cancellationToken).ConfigureAwait(false);
        return new CreatePullRequestResult(true, created, url ?? created?.Url);
    }

    public async Task<IReadOnlyList<PullRequestCheck>> GetPrChecksAsync(string repositoryRoot, int prNumber, CancellationToken cancellationToken = default)
    {
        var (gh, env) = await ResolveGhAsync(cancellationToken).ConfigureAwait(false);
        if (gh is null || prNumber <= 0) return [];

        var res = await runner.RunAsync(
            gh,
            ["pr", "view", prNumber.ToString(CultureInfo.InvariantCulture), "--json", "statusCheckRollup"],
            env,
            repositoryRoot,
            DefaultTimeout,
            cancellationToken).ConfigureAwait(false);

        if (!res.Succeeded || string.IsNullOrWhiteSpace(res.StandardOutput)) return [];
        try
        {
            var dto = JsonSerializer.Deserialize(res.StandardOutput, GhPrJsonContext.Default.GhPrViewDto);
            return MapChecks(dto?.StatusCheckRollup);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public async Task<string?> GetFailedCheckLogSummaryAsync(string repositoryRoot, PullRequestCheck check, int maxLines = 80, CancellationToken cancellationToken = default)
    {
        var (gh, env) = await ResolveGhAsync(cancellationToken).ConfigureAwait(false);
        if (gh is null) return null;

        var runId = check.RunId ?? ExtractRunId(check.DetailsUrl);
        if (runId is null)
        {
            return string.IsNullOrWhiteSpace(check.DetailsUrl)
                ? $"Check '{check.Name}' ended with {check.Conclusion ?? check.State} (no GitHub Actions run log id found)."
                : $"Check '{check.Name}' failed ({check.Conclusion ?? check.State}). Details: {check.DetailsUrl}";
        }

        var res = await runner.RunAsync(
            gh,
            ["run", "view", runId.Value.ToString(CultureInfo.InvariantCulture), "--log-failed"],
            env,
            repositoryRoot,
            LongTimeout,
            cancellationToken).ConfigureAwait(false);

        if (!res.Succeeded || string.IsNullOrWhiteSpace(res.StandardOutput))
        {
            return string.IsNullOrWhiteSpace(res.StandardError)
                ? $"Failed to load log for run {runId.Value}."
                : res.StandardError.Trim();
        }

        var lines = res.StandardOutput.Split('\n');
        var bounded = lines.Length <= maxLines
            ? res.StandardOutput.Trim()
            : string.Join('\n', lines[^maxLines..]).Trim();
        return bounded;
    }

    public async Task<IReadOnlyList<PullRequestReviewComment>> GetPrReviewCommentsAsync(string repositoryRoot, int prNumber, CancellationToken cancellationToken = default)
    {
        var (gh, env) = await ResolveGhAsync(cancellationToken).ConfigureAwait(false);
        if (gh is null || prNumber <= 0) return [];
        return await GetInlineCommentsInternalAsync(gh, env, repositoryRoot, prNumber, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ForgeOperationResult> SubmitReviewAsync(string repositoryRoot, SubmitPullRequestReviewRequest request, CancellationToken cancellationToken = default)
    {
        var (gh, env) = await ResolveGhAsync(cancellationToken).ConfigureAwait(false);
        if (gh is null) return new ForgeOperationResult(false, Error: "GitHub CLI (gh) is not available.");

        var repoSlug = await ResolveRepoNameWithOwnerAsync(gh, env, repositoryRoot, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoSlug))
        {
            return new ForgeOperationResult(false, Error: "Could not resolve GitHub repository owner/name.");
        }

        var eventName = request.Event switch
        {
            PullRequestReviewEvent.Approve => "APPROVE",
            PullRequestReviewEvent.RequestChanges => "REQUEST_CHANGES",
            _ => "COMMENT",
        };

        var payload = new GhReviewPayloadDto
        {
            Event = eventName,
            Body = request.Body ?? "",
            Comments = request.Comments
                .Where(c => !string.IsNullOrWhiteSpace(c.Path) && !string.IsNullOrWhiteSpace(c.Body))
                .Select(c => new GhReviewInlineCommentPayloadDto
                {
                    Path = c.Path.Trim(),
                    Body = c.Body.Trim(),
                    Line = c.Line is > 0 ? c.Line : null,
                    Side = c.Line is > 0 ? (string.IsNullOrWhiteSpace(c.Side) ? "RIGHT" : c.Side) : null,
                    SubjectType = c.Line is > 0 ? null : "file",
                })
                .ToList(),
        };

        var tempFile = Path.Combine(Path.GetTempPath(), $"octopus-pr-review-{Guid.NewGuid():N}.json");
        try
        {
            var json = JsonSerializer.Serialize(payload, GhPrJsonContext.Default.GhReviewPayloadDto);
            await File.WriteAllTextAsync(tempFile, json, cancellationToken).ConfigureAwait(false);

            var endpoint = $"repos/{repoSlug}/pulls/{request.PrNumber.ToString(CultureInfo.InvariantCulture)}/reviews";
            var res = await runner.RunAsync(
                gh,
                ["api", "--method", "POST", endpoint, "--input", tempFile],
                env,
                repositoryRoot,
                LongTimeout,
                cancellationToken).ConfigureAwait(false);

            if (!res.Succeeded)
            {
                var err = string.IsNullOrWhiteSpace(res.StandardError) ? res.StandardOutput : res.StandardError;
                return new ForgeOperationResult(false, Error: string.IsNullOrWhiteSpace(err) ? "Failed to submit PR review." : err.Trim());
            }

            return new ForgeOperationResult(true, $"Submitted {eventName} review on PR #{request.PrNumber}.");
        }
        finally
        {
            try
            {
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
            catch (IOException) { }
        }
    }

    public async Task<ForgeOperationResult> PostPrCommentAsync(string repositoryRoot, int prNumber, string body, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(body)) return new ForgeOperationResult(false, Error: "Comment body is required.");
        var (gh, env) = await ResolveGhAsync(cancellationToken).ConfigureAwait(false);
        if (gh is null) return new ForgeOperationResult(false, Error: "GitHub CLI (gh) is not available.");

        var res = await runner.RunAsync(
            gh,
            ["pr", "comment", prNumber.ToString(CultureInfo.InvariantCulture), "--body", body.Trim()],
            env,
            repositoryRoot,
            DefaultTimeout,
            cancellationToken).ConfigureAwait(false);

        return res.Succeeded
            ? new ForgeOperationResult(true, $"Posted comment to PR #{prNumber}.")
            : new ForgeOperationResult(false, Error: string.IsNullOrWhiteSpace(res.StandardError) ? "Failed to post PR comment." : res.StandardError.Trim());
    }

    public async Task<ForgeOperationResult> FetchPrBranchAsync(string repositoryRoot, int prNumber, string localBranchName, CancellationToken cancellationToken = default)
    {
        if (prNumber <= 0 || string.IsNullOrWhiteSpace(localBranchName))
        {
            return new ForgeOperationResult(false, Error: "PR number and local branch name are required.");
        }

        var (git, env) = await ResolveGitAsync(cancellationToken).ConfigureAwait(false);
        if (git is null) return new ForgeOperationResult(false, Error: "git executable not found.");

        var refspec = $"pull/{prNumber.ToString(CultureInfo.InvariantCulture)}/head:{localBranchName.Trim()}";
        var res = await runner.RunAsync(
            git,
            ["-C", repositoryRoot, "fetch", "origin", refspec],
            env,
            repositoryRoot,
            LongTimeout,
            cancellationToken).ConfigureAwait(false);

        return res.Succeeded
            ? new ForgeOperationResult(true, $"Fetched PR #{prNumber} into branch '{localBranchName.Trim()}'.")
            : new ForgeOperationResult(false, Error: string.IsNullOrWhiteSpace(res.StandardError) ? "git fetch PR failed." : res.StandardError.Trim());
    }

    private async Task<IReadOnlyList<PullRequestReviewComment>> GetInlineCommentsInternalAsync(
        string gh,
        IReadOnlyDictionary<string, string> env,
        string repositoryRoot,
        int prNumber,
        CancellationToken cancellationToken)
    {
        var repoSlug = await ResolveRepoNameWithOwnerAsync(gh, env, repositoryRoot, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(repoSlug)) return [];

        var endpoint = $"repos/{repoSlug}/pulls/{prNumber.ToString(CultureInfo.InvariantCulture)}/comments";
        var res = await runner.RunAsync(gh, ["api", endpoint], env, repositoryRoot, DefaultTimeout, cancellationToken).ConfigureAwait(false);
        if (!res.Succeeded || string.IsNullOrWhiteSpace(res.StandardOutput)) return [];

        try
        {
            var dtos = JsonSerializer.Deserialize(res.StandardOutput, GhPrJsonContext.Default.ListGhApiReviewCommentDto);
            if (dtos is null || dtos.Count == 0) return [];
            return dtos
                .Where(d => !string.IsNullOrWhiteSpace(d.Body))
                .Select(d => new PullRequestReviewComment(
                    d.Id,
                    d.User?.Login ?? "unknown",
                    d.Body!,
                    d.Path,
                    d.Line ?? d.OriginalLine,
                    d.Side,
                    d.CreatedAt ?? DateTimeOffset.UtcNow,
                    d.HtmlUrl))
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private async Task<string?> ResolveRepoNameWithOwnerAsync(
        string gh,
        IReadOnlyDictionary<string, string> env,
        string repositoryRoot,
        CancellationToken cancellationToken)
    {
        var res = await runner.RunAsync(gh, ["repo", "view", "--json", "nameWithOwner"], env, repositoryRoot, DefaultTimeout, cancellationToken).ConfigureAwait(false);
        if (!res.Succeeded || string.IsNullOrWhiteSpace(res.StandardOutput)) return null;
        try
        {
            var dto = JsonSerializer.Deserialize(res.StandardOutput, GhPrJsonContext.Default.GhRepoViewDto);
            return dto?.NameWithOwner;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IReadOnlyList<PullRequestCheck> MapChecks(List<GhCheckRollupDto>? rollup)
    {
        if (rollup is null || rollup.Count == 0) return [];
        var list = new List<PullRequestCheck>(rollup.Count);
        foreach (var item in rollup)
        {
            var name = !string.IsNullOrWhiteSpace(item.Name)
                ? item.Name!
                : !string.IsNullOrWhiteSpace(item.Context) ? item.Context! : "check";
            var state = item.Status ?? item.State ?? "PENDING";
            var url = item.DetailsUrl ?? item.TargetUrl;
            list.Add(new PullRequestCheck(
                name,
                state,
                item.Conclusion,
                item.WorkflowName,
                url,
                ExtractRunId(url)));
        }
        return list;
    }

    internal static long? ExtractRunId(string? detailsUrl)
    {
        if (string.IsNullOrWhiteSpace(detailsUrl)) return null;
        var match = ActionsRunIdRegex().Match(detailsUrl);
        return match.Success && long.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    [GeneratedRegex(@"/actions/runs/(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ActionsRunIdRegex();

    private async Task<(string? Executable, IReadOnlyDictionary<string, string> Env)> ResolveGhAsync(CancellationToken cancellationToken)
    {
        var loginEnv = await loginEnvironment.GetAsync(cancellationToken).ConfigureAwait(false);
        var env = BuildEnv(loginEnv);
        _ghPath ??= locator.FindAll("gh", env.GetValueOrDefault("PATH")).FirstOrDefault();
        return (_ghPath, env);
    }

    private async Task<(string? Executable, IReadOnlyDictionary<string, string> Env)> ResolveGitAsync(CancellationToken cancellationToken)
    {
        var loginEnv = await loginEnvironment.GetAsync(cancellationToken).ConfigureAwait(false);
        var env = BuildEnv(loginEnv);
        _gitPath ??= locator.FindAll("git", env.GetValueOrDefault("PATH")).FirstOrDefault();
        return (_gitPath, env);
    }

    private static Dictionary<string, string> BuildEnv(IReadOnlyDictionary<string, string> loginEnv)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GH_PROMPT_DISABLED"] = "1",
        };
        foreach (var key in new[] { "PATH", "HOME", "GH_TOKEN", "GITHUB_TOKEN", "GH_CONFIG_DIR", "XDG_CONFIG_HOME" })
        {
            if (loginEnv.TryGetValue(key, out var val) && !string.IsNullOrEmpty(val))
            {
                env[key] = val;
            }
        }
        return env;
    }
}

internal sealed class GhRepoViewDto
{
    public string? NameWithOwner { get; set; }
}

internal sealed class GhAuthorDto
{
    public string? Login { get; set; }
}

internal sealed class GhPrCommentDto
{
    public GhAuthorDto? Author { get; set; }
    public string? Body { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public string? Url { get; set; }
}

internal sealed class GhCheckRollupDto
{
    public string? Name { get; set; }
    public string? Context { get; set; }
    public string? Status { get; set; }
    public string? State { get; set; }
    public string? Conclusion { get; set; }
    public string? WorkflowName { get; set; }
    public string? DetailsUrl { get; set; }
    public string? TargetUrl { get; set; }
}

internal sealed class GhPrViewDto
{
    public int Number { get; set; }
    public string? Title { get; set; }
    public string? Body { get; set; }
    public string? State { get; set; }
    public bool IsDraft { get; set; }
    public string? Url { get; set; }
    public string? HeadRefName { get; set; }
    public string? BaseRefName { get; set; }
    public string? ReviewDecision { get; set; }
    public string? Mergeable { get; set; }
    public string? MergeStateStatus { get; set; }
    public List<GhCheckRollupDto>? StatusCheckRollup { get; set; }
    public List<GhPrCommentDto>? Comments { get; set; }
}

internal sealed class GhApiReviewCommentDto
{
    public long Id { get; set; }
    public GhAuthorDto? User { get; set; }
    public string? Body { get; set; }
    public string? Path { get; set; }
    public int? Line { get; set; }
    [JsonPropertyName("original_line")]
    public int? OriginalLine { get; set; }
    public string? Side { get; set; }
    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; set; }
    [JsonPropertyName("html_url")]
    public string? HtmlUrl { get; set; }
}

internal sealed class GhReviewInlineCommentPayloadDto
{
    [JsonPropertyName("path")]
    public required string Path { get; set; }
    [JsonPropertyName("body")]
    public required string Body { get; set; }
    [JsonPropertyName("line")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Line { get; set; }
    [JsonPropertyName("side")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Side { get; set; }
    [JsonPropertyName("subject_type")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SubjectType { get; set; }
}

internal sealed class GhReviewPayloadDto
{
    [JsonPropertyName("event")]
    public required string Event { get; set; }
    [JsonPropertyName("body")]
    public required string Body { get; set; }
    [JsonPropertyName("comments")]
    public List<GhReviewInlineCommentPayloadDto> Comments { get; set; } = [];
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(GhRepoViewDto))]
[JsonSerializable(typeof(GhPrViewDto))]
[JsonSerializable(typeof(List<GhApiReviewCommentDto>))]
[JsonSerializable(typeof(GhReviewPayloadDto))]
internal sealed partial class GhPrJsonContext : JsonSerializerContext;
