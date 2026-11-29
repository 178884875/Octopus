using Octopus.App.Services.Forge;
using Octopus.Platform;
using Xunit;

namespace Octopus.App.Tests.Forge;

/// <summary>Tests for Issue #75 GitHub PR lifecycle provider (<see cref="GhCliPullRequestProvider"/>) and review session store.</summary>
public sealed class GitHubPrWorkflowTests
{
    [Fact]
    public async Task Issue75_CheckAvailability_ReportsMissingGh_And_UnauthenticatedGuidance()
    {
        var ct = TestContext.Current.CancellationToken;

        // 1. Missing gh executable
        var missingProvider = new GhCliPullRequestProvider(
            new ScriptedProcessRunner((_, _) => new ProcessResult(1, "", "not found", false)),
            new StubExecutableLocator([]),
            new StubLoginEnvironment());

        var missing = await missingProvider.CheckAvailabilityAsync("/tmp/repo", ct);
        Assert.False(missing.IsAvailable);
        Assert.False(missing.IsInstalled);
        Assert.False(string.IsNullOrWhiteSpace(missing.GuidanceCommand));

        // 2. Installed but not logged in
        var unauthProvider = new GhCliPullRequestProvider(
            new ScriptedProcessRunner((_, _) => new ProcessResult(1, "", "You are not logged into any GitHub hosts.", false)),
            new StubExecutableLocator(["/usr/local/bin/gh"]),
            new StubLoginEnvironment());

        var unauth = await unauthProvider.CheckAvailabilityAsync("/tmp/repo", ct);
        Assert.False(unauth.IsAvailable);
        Assert.True(unauth.IsInstalled);
        Assert.False(unauth.IsAuthenticated);
        Assert.Equal("gh auth login", unauth.GuidanceCommand);
    }

    [Fact]
    public async Task Issue75_CreateAndInspectPr_ParsesChecks_Logs_And_InlineReviewSubmission()
    {
        var ct = TestContext.Current.CancellationToken;
        string? capturedReviewJson = null;
        string? capturedTempPath = null;
        var seenCommands = new List<string>();

        var runner = new ScriptedProcessRunner((exe, args) =>
        {
            var argList = args.ToList();
            var cmd = string.Join(' ', argList);
            seenCommands.Add(cmd);

            if (argList.SequenceEqual(["auth", "status"]))
            {
                return new ProcessResult(0, "Logged in to github.com", "", false);
            }
            if (argList.Count >= 2 && argList[0] == "pr" && argList[1] == "create")
            {
                Assert.Contains("--title", argList);
                Assert.Contains("Add PR workflow", argList);
                Assert.Contains("--base", argList);
                Assert.Contains("main", argList);
                Assert.Contains("--draft", argList);
                Assert.Contains("--reviewer", argList);
                Assert.Contains("alice", argList);
                return new ProcessResult(0, "https://github.com/AIDotNet/Octopus/pull/99\n", "", false);
            }
            if (argList.Count >= 2 && argList[0] == "pr" && argList[1] == "view")
            {
                return new ProcessResult(0,
                    """
                    {
                      "number": 99,
                      "title": "Add PR workflow",
                      "body": "Implements issue 75",
                      "state": "OPEN",
                      "isDraft": true,
                      "url": "https://github.com/AIDotNet/Octopus/pull/99",
                      "headRefName": "feat/pr-75",
                      "baseRefName": "main",
                      "reviewDecision": "REVIEW_REQUIRED",
                      "mergeable": "MERGEABLE",
                      "mergeStateStatus": "CLEAN",
                      "statusCheckRollup": [
                        { "name": "build", "status": "COMPLETED", "conclusion": "SUCCESS", "detailsUrl": "https://github.com/AIDotNet/Octopus/actions/runs/123456/job/1" },
                        { "name": "unit-tests", "status": "COMPLETED", "conclusion": "FAILURE", "detailsUrl": "https://github.com/AIDotNet/Octopus/actions/runs/987654/job/2" }
                      ],
                      "comments": [
                        { "author": { "login": "bob" }, "body": "Please add error handling.", "createdAt": "2026-11-29T10:00:00Z" }
                      ]
                    }
                    """,
                    "",
                    false);
            }
            if (argList.Count >= 2 && argList[0] == "repo" && argList[1] == "view")
            {
                return new ProcessResult(0, """{"nameWithOwner":"AIDotNet/Octopus"}""", "", false);
            }
            if (argList.Count >= 2 && argList[0] == "api" && argList[1] == "repos/AIDotNet/Octopus/pulls/99/comments")
            {
                return new ProcessResult(0,
                    """
                    [
                      { "id": 501, "user": { "login": "alice" }, "body": "Use cancellation token here.", "path": "src/Foo.cs", "line": 42, "side": "RIGHT", "created_at": "2026-11-29T11:00:00Z" }
                    ]
                    """,
                    "",
                    false);
            }
            if (argList.Count >= 4 && argList[0] == "run" && argList[1] == "view" && argList[2] == "987654")
            {
                return new ProcessResult(0, "FAIL: Expected 200, got 500\nStack trace line 1", "", false);
            }
            if (argList.Count >= 4 && argList[0] == "api" && argList[1] == "--method" && argList[2] == "POST")
            {
                var inputIdx = argList.IndexOf("--input");
                if (inputIdx >= 0 && inputIdx + 1 < argList.Count)
                {
                    capturedTempPath = argList[inputIdx + 1];
                    capturedReviewJson = File.ReadAllText(capturedTempPath);
                }
                return new ProcessResult(0, """{"id": 777}""", "", false);
            }
            return new ProcessResult(0, "", "", false);
        });

        var provider = new GhCliPullRequestProvider(
            runner,
            new StubExecutableLocator(["/usr/local/bin/gh"]),
            new StubLoginEnvironment());

        var created = await provider.CreatePullRequestAsync(
            "/tmp/repo",
            new CreatePullRequestRequest("Add PR workflow", "Implements issue 75", "main", IsDraft: true, ["alice"], "feat/pr-75"),
            ct);

        Assert.True(created.Succeeded, created.Error);
        Assert.NotNull(created.PullRequest);
        Assert.Equal(99, created.PullRequest.Number);
        Assert.True(created.PullRequest.HasFailedChecks);
        Assert.Equal(2, created.PullRequest.Checks.Count);
        Assert.Equal(2, created.PullRequest.Comments.Count);
        Assert.Contains(created.PullRequest.Comments, c => c.Path == "src/Foo.cs" && c.Line == 42);

        // Failed check log extraction
        var failedCheck = created.PullRequest.Checks.Single(c => c.IsFailed);
        var logSummary = await provider.GetFailedCheckLogSummaryAsync("/tmp/repo", failedCheck, cancellationToken: ct);
        Assert.NotNull(logSummary);
        Assert.Contains("Expected 200, got 500", logSummary);

        // Submit review with both line-level and file-level comments
        var submit = await provider.SubmitReviewAsync(
            "/tmp/repo",
            new SubmitPullRequestReviewRequest(
                99,
                PullRequestReviewEvent.RequestChanges,
                "Please fix two items.",
                [
                    new PendingReviewComment("src/Foo.cs", 42, "Pass ct"),
                    new PendingReviewComment("README.md", null, "Update docs"),
                ]),
            ct);

        Assert.True(submit.Succeeded, submit.Error);
        Assert.NotNull(capturedReviewJson);
        Assert.Contains("\"REQUEST_CHANGES\"", capturedReviewJson);
        Assert.Contains("\"line\":42", capturedReviewJson);
        Assert.Contains("\"subject_type\":\"file\"", capturedReviewJson);
        Assert.False(File.Exists(capturedTempPath!)); // temp payload must be cleaned up
    }

    [Fact]
    public void Issue75_ReviewSessionStore_TracksPendingComments_AgentPrompt_And_PostPushReply()
    {
        var store = new PullRequestReviewSessionStore();
        var pr = new PullRequestInfo(
            42,
            "Fix login race",
            "Body",
            "OPEN",
            false,
            "https://github.com/org/repo/pull/42",
            "fix/login",
            "main",
            "CHANGES_REQUESTED",
            "MERGEABLE",
            "CLEAN",
            [new PullRequestCheck("ci", "COMPLETED", "FAILURE")],
            [new PullRequestReviewComment(1, "reviewer", "Avoid static lock", "src/Auth.cs", 18, "RIGHT", DateTimeOffset.UtcNow)]);

        store.SetActivePr("/tmp/my-repo", pr);
        store.AddPendingComment("/tmp/my-repo", new PendingReviewComment("src/Auth.cs", 20, "Add test"));
        Assert.Single(store.GetPendingComments("/tmp/my-repo"));

        var prompt = store.BuildAddressReviewCommentsPrompt(pr);
        Assert.Contains("PR #42", prompt);
        Assert.Contains("src/Auth.cs:18", prompt);
        Assert.Contains("Avoid static lock", prompt);
        Assert.Contains("Failing CI Checks", prompt);

        store.MarkAgentAddressingPr("/tmp/my-repo", 42);
        Assert.Equal(42, store.PeekAgentAddressingPr("/tmp/my-repo"));
        Assert.Equal(42, store.ConsumeAgentAddressingPr("/tmp/my-repo"));
        Assert.Null(store.PeekAgentAddressingPr("/tmp/my-repo"));
    }

    private sealed class ScriptedProcessRunner(Func<string, IEnumerable<string>, ProcessResult> handler) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(
            string fileName,
            IEnumerable<string> arguments,
            IReadOnlyDictionary<string, string>? environment = null,
            string? workingDirectory = null,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(fileName, arguments));
    }

    private sealed class StubExecutableLocator(IReadOnlyList<string> paths) : IExecutableLocator
    {
        public IReadOnlyList<string> FindAll(string name, string? pathVariable) => paths;
    }

    private sealed class StubLoginEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string> { ["PATH"] = "/usr/local/bin" });
    }
}
