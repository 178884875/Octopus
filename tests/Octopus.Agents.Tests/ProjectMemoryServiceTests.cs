using Octopus.Agents.Memory;
using Octopus.Core.Memory;

namespace Octopus.Agents.Tests;

/// <summary>Tests for Issue #79 cross-agent project memory (non-destructive AGENTS.md handling, 3-tier inheritance, and CLI/ACP launch injection).</summary>
public sealed class ProjectMemoryServiceTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-memory-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    [Fact]
    public void Issue79_ReferenceMode_NeverOverwritesUserAgentsMd_And_IsIdempotent()
    {
        var globalPath = Path.Combine(_root, "data", "memory", "global.md");
        var projectDir = Path.Combine(_root, "project");
        Directory.CreateDirectory(projectDir);

        var userAgentsPath = Path.Combine(projectDir, "AGENTS.md");
        File.WriteAllText(userAgentsPath, "# Custom Repo Rules\n- Never touch legacy/\n");

        var service = new ProjectMemoryService(globalPath);
        var state = service.Inspect(projectDir);
        Assert.True(state.HasExistingUserAgentsMd);
        Assert.False(state.ExistingAgentsMdReferencesOctopus);

        var res1 = service.SaveAndSync(projectDir, "Always write unit tests.", "Use pnpm instead of npm.", ProjectMemoryConflictStrategy.Reference);
        Assert.True(res1.Succeeded, res1.Error);
        Assert.Contains(userAgentsPath, res1.PreservedUserFiles);

        var agentsAfter1 = File.ReadAllText(userAgentsPath);
        Assert.Contains("Never touch legacy/", agentsAfter1);
        Assert.Contains("@.octopus/memory.md", agentsAfter1);
        Assert.Equal("@AGENTS.md\n", File.ReadAllText(Path.Combine(projectDir, "CLAUDE.md")));

        // Saving again must not duplicate the reference block
        var res2 = service.SaveAndSync(projectDir, "Always write unit tests.", "Use pnpm instead of npm.", ProjectMemoryConflictStrategy.Reference);
        Assert.True(res2.Succeeded);
        var agentsAfter2 = File.ReadAllText(userAgentsPath);
        Assert.Equal(agentsAfter1, agentsAfter2);
    }

    [Fact]
    public void Issue79_MergeMode_BacksUpUserAgentsMd_And_SeparateMode_LeavesRepoUntouched()
    {
        var globalPath = Path.Combine(_root, "data2", "memory", "global.md");
        var projMerge = Path.Combine(_root, "proj-merge");
        var projSeparate = Path.Combine(_root, "proj-separate");
        Directory.CreateDirectory(projMerge);
        Directory.CreateDirectory(projSeparate);

        File.WriteAllText(Path.Combine(projMerge, "AGENTS.md"), "Handwritten rule 1\n");
        File.WriteAllText(Path.Combine(projSeparate, "AGENTS.md"), "Untouched rule\n");

        var service = new ProjectMemoryService(globalPath);

        var mergeRes = service.SaveAndSync(projMerge, "Global rule", "Extra project rule", ProjectMemoryConflictStrategy.Merge);
        Assert.True(mergeRes.Succeeded, mergeRes.Error);
        Assert.True(File.Exists(Path.Combine(projMerge, ".octopus", "AGENTS.md.bak")));
        var mergedMemory = File.ReadAllText(Path.Combine(projMerge, ".octopus", "memory.md"));
        Assert.Contains("Handwritten rule 1", mergedMemory);
        Assert.Contains("Extra project rule", mergedMemory);

        var sepRes = service.SaveAndSync(projSeparate, "Global rule", "Standalone project rule", ProjectMemoryConflictStrategy.Separate);
        Assert.True(sepRes.Succeeded);
        Assert.Equal("Untouched rule\n", File.ReadAllText(Path.Combine(projSeparate, "AGENTS.md")));
        Assert.False(File.Exists(Path.Combine(projSeparate, "CLAUDE.md")));
    }

    [Fact]
    public void Issue79_ThreeTierInheritance_And_CliAcpLaunchInjection()
    {
        var globalPath = Path.Combine(_root, "data3", "memory", "global.md");
        var projectDir = Path.Combine(_root, "proj3");
        var cacheDir = Path.Combine(_root, "cache3");
        Directory.CreateDirectory(projectDir);

        var service = new ProjectMemoryService(globalPath);
        service.SaveAndSync(projectDir, "Global preference: concise answers.", "Project rule: use pnpm.", ProjectMemoryConflictStrategy.Separate);

        var effective = service.BuildEffectiveMemoryMarkdown(projectDir, "Bot role: release manager.");
        Assert.Contains("Global preference: concise answers.", effective);
        Assert.Contains("Project rule: use pnpm.", effective);
        Assert.Contains("Bot role: release manager.", effective);

        var claudeAttachment = service.PlanCliAttachment("claude", projectDir, cacheDir);
        Assert.NotNull(claudeAttachment);
        Assert.Contains("--append-system-prompt", claudeAttachment.Arguments);
        Assert.True(claudeAttachment.Environment.ContainsKey("OCTOPUS_SHARED_MEMORY_FILE"));

        var openCodeAttachment = service.PlanCliAttachment("opencode", projectDir, cacheDir);
        Assert.NotNull(openCodeAttachment);
        Assert.True(openCodeAttachment.Environment.TryGetValue("OPENCODE_CONFIG_CONTENT", out var ocJson));
        Assert.Contains("instructions", ocJson);
        Assert.Contains("memory.md", ocJson);

        var acpEnv = service.BuildAcpLaunchEnv("opencode", projectDir, cacheDir);
        Assert.NotNull(acpEnv);
        Assert.True(acpEnv.ContainsKey("OPENCODE_CONFIG_CONTENT"));
        Assert.True(acpEnv.ContainsKey("OCTOPUS_SHARED_MEMORY_FILE"));
    }
}
