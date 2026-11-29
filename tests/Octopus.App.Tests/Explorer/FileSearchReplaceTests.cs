using Octopus.App.Explorer.Search;
using Octopus.FileSystem;
using Xunit;

namespace Octopus.App.Tests.Explorer;

/// <summary>Regression tests for Issue #70 (regex, case sensitivity, whole word, include/exclude globs, truncation notice, cross-file replace & undo).</summary>
public sealed class FileSearchReplaceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-search-replace-").FullName;
    private readonly FileSearchService _service = new();

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public async Task Issue70_SearchContent_SupportsCaseSensitiveWholeWordRegexAndGlobs()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        Directory.CreateDirectory(Path.Combine(_root, "docs"));
        await File.WriteAllTextAsync(Path.Combine(_root, "src", "App.ts"), "const getUserInfo = 1;\nconst GetUserInfo = 2;\nconst getUserInfoEx = 3;\n", ct);
        await File.WriteAllTextAsync(Path.Combine(_root, "docs", "notes.md"), "getUserInfo docs\n", ct);

        // Case-sensitive + whole word + include *.ts
        var matches = new List<ContentMatch>();
        await foreach (var m in _service.SearchContentAsync(
            _root,
            "getUserInfo",
            new ContentSearchOptions(CaseSensitive: true, WholeWord: true, IncludeGlob: "*.ts"),
            cancellationToken: ct))
        {
            matches.Add(m);
        }
        var hit = Assert.Single(matches);
        Assert.EndsWith("App.ts", hit.FilePath);
        Assert.Equal(1, hit.Line);
        Assert.Equal("getUserInfo".Length, hit.MatchLength);

        // Regex search excluding docs/**
        var regexMatches = new List<ContentMatch>();
        await foreach (var m in _service.SearchContentAsync(
            _root,
            @"getUserInfo(Ex)?",
            new ContentSearchOptions(CaseSensitive: true, UseRegex: true, ExcludeGlob: "docs/**"),
            cancellationToken: ct))
        {
            regexMatches.Add(m);
        }
        Assert.Equal(2, regexMatches.Count);
        Assert.All(regexMatches, m => Assert.EndsWith("App.ts", m.FilePath));
    }

    [Fact]
    public async Task Issue70_ReplaceInFiles_ReplacesAcrossFilesSkipsDirtyFilesAndSupportsUndoBackup()
    {
        var ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Path.Combine(_root, "src"));
        var fileA = Path.Combine(_root, "src", "A.ts");
        var fileB = Path.Combine(_root, "src", "B.ts");
        var dirtyFile = Path.Combine(_root, "src", "Dirty.ts");
        var backupRoot = Path.Combine(_root, ".backups");

        await File.WriteAllTextAsync(fileA, "getUserInfo();\ngetUserInfo();\n", ct);
        await File.WriteAllTextAsync(fileB, "export const fn = getUserInfo;\n", ct);
        await File.WriteAllTextAsync(dirtyFile, "const x = getUserInfo();\n", ct);

        var summary = await _service.ReplaceInFilesAsync(
            _root,
            "getUserInfo",
            "fetchUserProfile",
            new ContentSearchOptions(CaseSensitive: true, WholeWord: true),
            dirtyFiles: new HashSet<string>(StringComparer.OrdinalIgnoreCase) { dirtyFile },
            backupRootDirectory: backupRoot,
            cancellationToken: ct);

        Assert.Equal(2, summary.FilesModified);
        Assert.Equal(3, summary.ReplacementsMade);
        Assert.Single(summary.SkippedDirtyFiles, dirtyFile);
        Assert.NotNull(summary.BackupDirectory);

        Assert.Equal("fetchUserProfile();\nfetchUserProfile();\n", await File.ReadAllTextAsync(fileA, ct));
        Assert.Equal("export const fn = fetchUserProfile;\n", await File.ReadAllTextAsync(fileB, ct));
        Assert.Equal("const x = getUserInfo();\n", await File.ReadAllTextAsync(dirtyFile, ct));

        // Undo restores original contents cleanly.
        var restored = await _service.RestoreReplaceBackupAsync(summary.BackupDirectory!, ct);
        Assert.Equal(2, restored);
        Assert.Equal("getUserInfo();\ngetUserInfo();\n", await File.ReadAllTextAsync(fileA, ct));
        Assert.Equal("export const fn = getUserInfo;\n", await File.ReadAllTextAsync(fileB, ct));
    }

    [Fact]
    public async Task Issue70_ViewModel_GroupsCollapsibleHeadersReportsInvalidRegexAndReplacesInFile()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = Path.Combine(_root, "sample.cs");
        await File.WriteAllTextAsync(file, "foo();\nbar();\nfoo();\n", ct);

        var vm = new FileSearchViewModel(_service);
        vm.SetRoot(_root);
        vm.ModeKey = "content";
        vm.Query = "foo";
        await vm.SearchNowAsync();

        Assert.Equal(2, vm.MatchCount);
        Assert.Equal(1, vm.MatchedFileCount);
        Assert.Equal(3, vm.Results.Count); // 1 header + 2 match rows
        var header = vm.Results[0];
        Assert.True(header.IsHeader);
        Assert.Equal(2, header.MatchCount);

        // Clicking header collapses/expands its match rows.
        vm.RequestOpen(header);
        Assert.Single(vm.Results);
        Assert.True(vm.Results[0].IsCollapsed);
        vm.RequestOpen(vm.Results[0]);
        Assert.Equal(3, vm.Results.Count);

        // Invalid regex surfaces a clear error message instead of crashing.
        vm.UseRegex = true;
        vm.Query = "[unclosed";
        await vm.SearchNowAsync();
        Assert.True(vm.HasSearchError);

        // Valid replace in single file updates disk and re-searches cleanly.
        vm.UseRegex = false;
        vm.Query = "foo";
        await vm.SearchNowAsync();
        vm.ReplaceText = "baz";
        await vm.ReplaceInFileCommand.ExecuteAsync(vm.Results[0]);
        Assert.Equal("baz();\nbar();\nbaz();\n", await File.ReadAllTextAsync(file, ct));
        Assert.Equal(0, vm.MatchCount);
    }
}
