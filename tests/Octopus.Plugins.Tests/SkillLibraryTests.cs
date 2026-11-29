using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Octopus.Plugins.Skills;
using Xunit;

namespace Octopus.Plugins.Tests;

/// <summary>Tests for Issue #79 unified multi-skill library, visual SKILL.md codec, zip/URL+SHA-256 import, and multi-target atomic sync.</summary>
public sealed class SkillLibraryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-skill-lib-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void Issue79_SkillMarkdownCodec_RoundtripsFrontmatterAndBody()
    {
        var original = new SkillMarkdownDocument(
            "commit-conventions",
            "Use conventional commits: feat, fix, docs",
            "1.2.0",
            "local",
            "# Commit Rules\n\n- Keep subject under 72 chars.");

        var formatted = SkillMarkdownCodec.Format(original);
        var parsed = SkillMarkdownCodec.Parse(formatted);

        Assert.Equal("commit-conventions", parsed.Name);
        Assert.Equal("Use conventional commits: feat, fix, docs", parsed.Description);
        Assert.Equal("1.2.0", parsed.Version);
        Assert.Equal("local", parsed.Source);
        Assert.Contains("Keep subject under 72 chars.", parsed.Body);
        Assert.Equal("my-cool-skill", SkillMarkdownCodec.NormalizeSlug("  My Cool_Skill!  "));
    }

    [Fact]
    public async Task Issue79_SkillLibrary_SaveSyncDelete_And_MultiTargetAtomicInstall()
    {
        var ct = TestContext.Current.CancellationToken;
        var home = Path.Combine(_root, "home");
        var libDir = Path.Combine(_root, "library");
        var projectDir = Path.Combine(_root, "proj");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(projectDir);

        using var service = new SkillLibraryService(libDir, userHomeDirectory: home);

        var savedGlobal = service.SaveSkill(new SkillSaveRequest(
            "commit-style",
            "Enforce team commit format",
            "1.0.0",
            "Always start commit titles with feat/fix/chore.",
            SkillInstallScope.UserGlobal));

        var savedProject = service.SaveSkill(new SkillSaveRequest(
            "deploy-guide",
            "Project deployment checklist",
            "0.2.0",
            "Run pnpm test:unit before deploying.",
            SkillInstallScope.ProjectLocal,
            projectDir));

        var listed = service.ListSkills(projectDir);
        Assert.Equal(2, listed.Count);
        Assert.Contains(listed, s => s.Slug == "commit-style" && s.Scope == SkillInstallScope.UserGlobal);
        Assert.Contains(listed, s => s.Slug == "deploy-guide" && s.Scope == SkillInstallScope.ProjectLocal);

        var batch = await service.SyncSkillToTargetsAsync(
            savedGlobal.Slug,
            SkillInstallScope.UserGlobal,
            ["agents", "claude", "codex"],
            cancellationToken: ct);

        Assert.Equal(3, batch.SucceededCount);
        Assert.Equal(0, batch.FailedCount);
        Assert.True(File.Exists(Path.Combine(home, ".agents", "skills", "commit-style", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(home, ".claude", "skills", "commit-style", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(home, ".codex", "skills", "commit-style", "SKILL.md")));

        var targets = service.InspectTargetsForSkill("commit-style", SkillInstallScope.UserGlobal);
        Assert.Equal("1.0.0", targets.Single(t => t.Spec.Id == "claude").InstalledVersion);

        Assert.True(service.DeleteSkill(savedGlobal.Slug, SkillInstallScope.UserGlobal, removeFromTargets: true));
        Assert.False(File.Exists(Path.Combine(home, ".claude", "skills", "commit-style", "SKILL.md")));
        Assert.Equal("deploy-guide", savedProject.Slug);
    }

    [Fact]
    public async Task Issue79_SkillLibrary_ImportsZip_RejectsPathTraversal_And_VerifiesRemoteSha256()
    {
        var ct = TestContext.Current.CancellationToken;
        var home = Path.Combine(_root, "home2");
        var libDir = Path.Combine(_root, "library2");
        Directory.CreateDirectory(home);

        // Create a valid skill zip bundle
        var zipPath = Path.Combine(_root, "good-skill.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("awesome-skill/SKILL.md");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write("---\nname: awesome-skill\ndescription: Imported from zip\nversion: 2.0.0\n---\n\nDo great things.\n");
        }

        // Create a malicious zip with path traversal
        var badZipPath = Path.Combine(_root, "evil-skill.zip");
        using (var zip = ZipFile.Open(badZipPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("../escape.txt");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write("nope");
        }

        var zipBytes = await File.ReadAllBytesAsync(zipPath, ct);
        var sha = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

        var manifestJson = $$"""
            {
              "name": "awesome-skill",
              "version": "2.0.0",
              "pluginApiVersion": 1,
              "sha256": "{{sha}}",
              "bundleSize": {{zipBytes.Length}},
              "bundleUrl": "https://skills.example.test/awesome-skill.zip"
            }
            """;

        using var http = new HttpClient(new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("/manifest.json", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(manifestJson, Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes),
            };
        }));

        using var service = new SkillLibraryService(libDir, http, home);

        var imported = await service.ImportFromPathAsync(zipPath, SkillInstallScope.UserGlobal, cancellationToken: ct);
        Assert.True(imported.Succeeded, imported.Error);
        Assert.Equal("awesome-skill", imported.Skill!.Slug);
        Assert.True(imported.IsThirdParty);

        var rejected = await service.ImportFromPathAsync(badZipPath, SkillInstallScope.UserGlobal, cancellationToken: ct);
        Assert.False(rejected.Succeeded);

        // Remote manifest with matching SHA-256 succeeds
        var remoteOk = await service.ImportFromRemoteUrlAsync("https://skills.example.test/manifest.json", SkillInstallScope.UserGlobal, cancellationToken: ct);
        Assert.True(remoteOk.Succeeded, remoteOk.Error);

        // Direct bundle URL with mismatched SHA-256 fails
        var remoteBadSha = await service.ImportFromRemoteUrlAsync(
            "https://skills.example.test/awesome-skill.zip",
            SkillInstallScope.UserGlobal,
            expectedSha256: new string('0', 64),
            cancellationToken: ct);
        Assert.False(remoteBadSha.Succeeded);
        Assert.Contains("SHA-256", remoteBadSha.Error ?? "");
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }
}
