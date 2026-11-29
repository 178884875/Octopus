using System.Diagnostics;
using Octopus.Platform;
using Octopus.Platform.Unix;

namespace Octopus.Git.Tests;

/// <summary>Tests for Issue #76 branch comparison and selective file checkout in <see cref="GitService"/>.</summary>
public sealed class GitConvergenceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-git-converge-").FullName;
    private readonly string _repo;
    private readonly string? _gitExe;
    private readonly GitService _service;

    public GitConvergenceTests()
    {
        _repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(_repo);
        var locator = new UnixExecutableLocator();
        _gitExe = locator.FindAll("git", Environment.GetEnvironmentVariable("PATH")).FirstOrDefault();
        _service = new GitService(new ProcessRunner(), locator, new StubLoginEnvironment());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public async Task Issue76_BranchDiffSummary_And_RefFileDiffPair_SupportBaseAndDirectComparison()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit("shared.txt", "line1\nline2\n", "init");

        // Branch A adds a.txt and modifies shared.txt
        Git("checkout -b feat-a");
        WriteAndCommit("a.txt", "alpha1\nalpha2\n", "add a");
        WriteAndCommit("shared.txt", "line1\nfrom-a\n", "edit shared on a");

        // Branch B adds b.txt and modifies shared.txt differently
        Git("checkout main");
        Git("checkout -b feat-b");
        WriteAndCommit("b.txt", "beta1\n", "add b");
        WriteAndCommit("shared.txt", "line1\nfrom-b\n", "edit shared on b");

        var summaryA = await _service.GetBranchDiffSummaryAsync(_repo, "main", "feat-a", useThreeDot: true, ct);
        Assert.NotNull(summaryA);
        Assert.Equal(2, summaryA.CommitsAhead);
        Assert.Equal(0, summaryA.CommitsBehind);
        Assert.Contains(summaryA.Files, f => f.Path == "a.txt" && f.Kind == GitChangeKind.Added && f.AddedLines == 2);
        Assert.Contains(summaryA.Files, f => f.Path == "shared.txt" && f.Kind == GitChangeKind.Modified);

        // Direct A vs B comparison
        var directDiff = await _service.GetBranchDiffSummaryAsync(_repo, "feat-a", "feat-b", useThreeDot: false, ct);
        Assert.NotNull(directDiff);
        Assert.Contains(directDiff.Files, f => f.Path == "shared.txt");
        Assert.Contains(directDiff.Files, f => f.Path == "b.txt");

        var pair = await _service.GetRefFileDiffPairAsync(_repo, "feat-a", "feat-b", "shared.txt", useThreeDot: false, cancellationToken: ct);
        Assert.NotNull(pair);
        Assert.Contains("from-a", pair.OriginalText);
        Assert.Contains("from-b", pair.ModifiedText);

        var fileDiff = await _service.GetRefFileDiffAsync(_repo, "main", "feat-a", "a.txt", useThreeDot: true, cancellationToken: ct);
        Assert.NotNull(fileDiff);
        Assert.Equal(GitFileDiffKind.Text, fileDiff.Kind);
    }

    [Fact]
    public async Task Issue76_CheckoutFilesFromRef_AppliesOnlySelectedFilesIncludingDeletions()
    {
        if (_gitExe is null) return;
        var ct = TestContext.Current.CancellationToken;

        InitRepo();
        WriteAndCommit("keep.txt", "base\n", "init keep");
        WriteAndCommit("remove-me.txt", "gone soon\n", "init remove");

        Git("checkout -b feat-pick");
        WriteAndCommit("wanted.txt", "picked!\n", "add wanted");
        WriteAndCommit("unwanted.txt", "skip!\n", "add unwanted");
        File.Delete(Path.Combine(_repo, "remove-me.txt"));
        Git("add -A");
        Git("commit -m \"delete remove-me\"");

        Git("checkout main");
        var res = await _service.CheckoutFilesFromRefAsync(_repo, "feat-pick", ["wanted.txt", "remove-me.txt"], ct);
        Assert.True(res.Succeeded, res.Error);

        Assert.True(File.Exists(Path.Combine(_repo, "wanted.txt")));
        Assert.Equal("picked!\n", await File.ReadAllTextAsync(Path.Combine(_repo, "wanted.txt"), ct));
        Assert.False(File.Exists(Path.Combine(_repo, "unwanted.txt")));
        Assert.False(File.Exists(Path.Combine(_repo, "remove-me.txt")));
    }

    private void InitRepo()
    {
        Git("init -b main");
        Git("config user.email test@octopus.local");
        Git("config user.name OctopusTest");
    }

    private void WriteAndCommit(string relativePath, string content, string message)
    {
        var full = Path.Combine(_repo, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        Git($"add \"{relativePath}\"");
        Git($"commit -m \"{message}\"");
    }

    private void Git(string args)
    {
        using var proc = Process.Start(new ProcessStartInfo(_gitExe!, args)
        {
            WorkingDirectory = _repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        })!;
        proc.WaitForExit();
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {args} failed: {proc.StandardError.ReadToEnd()}");
        }
    }

    private sealed class StubLoginEnvironment : ILoginEnvironment
    {
        public Task<IReadOnlyDictionary<string, string>> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>
            {
                ["PATH"] = Environment.GetEnvironmentVariable("PATH") ?? "",
            });
    }
}
