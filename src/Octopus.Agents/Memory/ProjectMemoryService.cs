using System.Text;
using System.Text.Json.Nodes;
using Octopus.Agents.Signals;
using Octopus.Core.Memory;
using Octopus.Platform;

namespace Octopus.Agents.Memory;

/// <summary>
/// Manages cross-agent shared memory with a 3-tier hierarchy (Global -> Project -> Bot), non-destructive handling of
/// existing user-owned <c>AGENTS.md</c>/<c>CLAUDE.md</c> files, and launch-time injection across Claude, Codex,
/// OpenCode, and ACP agents.
/// </summary>
public interface IProjectMemoryService
{
    string GlobalMemoryPath { get; }
    string? GetProjectMemoryPath(string? projectRoot);
    ProjectMemoryState Inspect(string? projectRoot);
    MemorySyncResult SaveAndSync(string? projectRoot, string globalContent, string projectContent, string conflictStrategy = ProjectMemoryConflictStrategy.Reference);
    string BuildEffectiveMemoryMarkdown(string? projectRoot, string? botExtraMemory = null);
    SignalAttachment? PlanCliAttachment(string agentId, string? projectRoot, string cacheDirectory);
    IReadOnlyDictionary<string, string>? BuildAcpLaunchEnv(string agentId, string? projectRoot, string cacheDirectory);
}

public sealed class ProjectMemoryService : IProjectMemoryService
{
    internal const string ManagedMarker = "<!-- octopus:managed-memory -->";
    internal const string ReferenceMarkerStart = "<!-- octopus:memory-ref:start -->";
    internal const string ReferenceMarkerEnd = "<!-- octopus:memory-ref:end -->";

    private readonly string _globalMemoryPath;

    public ProjectMemoryService(IAppPaths paths)
        : this(Path.Combine(paths.DataDirectory, "memory", "global.md"))
    {
    }

    public ProjectMemoryService(string globalMemoryPath)
    {
        _globalMemoryPath = Path.GetFullPath(globalMemoryPath);
    }

    public string GlobalMemoryPath => _globalMemoryPath;

    public string? GetProjectMemoryPath(string? projectRoot) =>
        string.IsNullOrWhiteSpace(projectRoot)
            ? null
            : Path.Combine(Path.GetFullPath(projectRoot), ".octopus", "memory.md");

    public ProjectMemoryState Inspect(string? projectRoot)
    {
        var globalContent = ReadTextOrEmpty(_globalMemoryPath);
        var projectMemoryPath = GetProjectMemoryPath(projectRoot);
        var projectContent = projectMemoryPath is null ? "" : ReadTextOrEmpty(projectMemoryPath);

        var hasUserAgentsMd = false;
        var agentsReferencesOctopus = false;
        var hasClaudeMd = false;

        if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
        {
            var agentsMdPath = Path.Combine(projectRoot, "AGENTS.md");
            if (File.Exists(agentsMdPath))
            {
                var agentsText = ReadTextOrEmpty(agentsMdPath);
                agentsReferencesOctopus = agentsText.Contains(".octopus/memory.md", StringComparison.OrdinalIgnoreCase)
                    || agentsText.Contains(ManagedMarker, StringComparison.Ordinal)
                    || agentsText.Contains(ReferenceMarkerStart, StringComparison.Ordinal);
                hasUserAgentsMd = !agentsText.Contains(ManagedMarker, StringComparison.Ordinal);
            }

            hasClaudeMd = File.Exists(Path.Combine(projectRoot, "CLAUDE.md"));
        }

        var recommended = hasUserAgentsMd && !agentsReferencesOctopus
            ? ProjectMemoryConflictStrategy.Reference
            : ProjectMemoryConflictStrategy.Reference;

        return new ProjectMemoryState(
            projectRoot,
            _globalMemoryPath,
            globalContent,
            projectMemoryPath,
            projectContent,
            hasUserAgentsMd,
            agentsReferencesOctopus,
            hasClaudeMd,
            recommended);
    }

    public MemorySyncResult SaveAndSync(
        string? projectRoot,
        string globalContent,
        string projectContent,
        string conflictStrategy = ProjectMemoryConflictStrategy.Reference)
    {
        var updated = new List<string>();
        var preserved = new List<string>();

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_globalMemoryPath)!);
            WriteAtomic(_globalMemoryPath, NormalizeText(globalContent));
            updated.Add(_globalMemoryPath);

            if (!string.IsNullOrWhiteSpace(projectRoot) && Directory.Exists(projectRoot))
            {
                var projectMemoryPath = GetProjectMemoryPath(projectRoot)!;
                Directory.CreateDirectory(Path.GetDirectoryName(projectMemoryPath)!);

                var normalizedProject = NormalizeText(projectContent);
                var agentsMdPath = Path.Combine(projectRoot, "AGENTS.md");
                var claudeMdPath = Path.Combine(projectRoot, "CLAUDE.md");

                var strategy = string.IsNullOrWhiteSpace(conflictStrategy)
                    ? ProjectMemoryConflictStrategy.Reference
                    : conflictStrategy.Trim().ToLowerInvariant();

                if (strategy == ProjectMemoryConflictStrategy.Separate)
                {
                    WriteAtomic(projectMemoryPath, normalizedProject);
                    updated.Add(projectMemoryPath);
                    if (File.Exists(agentsMdPath)) preserved.Add(agentsMdPath);
                    if (File.Exists(claudeMdPath)) preserved.Add(claudeMdPath);
                }
                else
                {
                    var agentsExists = File.Exists(agentsMdPath);
                    var existingAgentsText = agentsExists ? ReadTextOrEmpty(agentsMdPath) : "";
                    var isOctopusManaged = existingAgentsText.Contains(ManagedMarker, StringComparison.Ordinal);

                    if (strategy == ProjectMemoryConflictStrategy.Merge && agentsExists && !isOctopusManaged)
                    {
                        var backupPath = Path.Combine(projectRoot, ".octopus", "AGENTS.md.bak");
                        WriteAtomic(backupPath, existingAgentsText);
                        updated.Add(backupPath);

                        var mergedBody = string.IsNullOrWhiteSpace(normalizedProject)
                            ? existingAgentsText.Trim()
                            : existingAgentsText.Trim() + "\n\n" + normalizedProject.Trim();
                        WriteAtomic(projectMemoryPath, NormalizeText(mergedBody));
                        updated.Add(projectMemoryPath);

                        WriteAtomic(agentsMdPath, BuildManagedAgentsStub());
                        updated.Add(agentsMdPath);
                    }
                    else
                    {
                        WriteAtomic(projectMemoryPath, normalizedProject);
                        updated.Add(projectMemoryPath);

                        if (!agentsExists || isOctopusManaged)
                        {
                            WriteAtomic(agentsMdPath, BuildManagedAgentsStub());
                            updated.Add(agentsMdPath);
                        }
                        else
                        {
                            // Non-destructive Reference mode: keep every user line intact, only append/update the marked pointer block.
                            var patched = UpsertReferenceBlock(existingAgentsText);
                            if (!string.Equals(patched, existingAgentsText, StringComparison.Ordinal))
                            {
                                WriteAtomic(agentsMdPath, patched);
                                updated.Add(agentsMdPath);
                            }
                            preserved.Add(agentsMdPath);
                        }
                    }

                    // Keep CLAUDE.md pointing to @AGENTS.md without clobbering user-authored CLAUDE.md.
                    if (!File.Exists(claudeMdPath))
                    {
                        WriteAtomic(claudeMdPath, "@AGENTS.md\n");
                        updated.Add(claudeMdPath);
                    }
                    else
                    {
                        var existingClaude = ReadTextOrEmpty(claudeMdPath).Trim();
                        if (existingClaude == "@AGENTS.md" || existingClaude.Contains(ManagedMarker, StringComparison.Ordinal))
                        {
                            // Already aligned with AGENTS.md.
                        }
                        else
                        {
                            preserved.Add(claudeMdPath);
                        }
                    }
                }
            }

            var summary = preserved.Count > 0
                ? $"Updated {updated.Count} file(s); preserved user-owned {preserved.Count} file(s)."
                : $"Updated {updated.Count} memory file(s).";

            return new MemorySyncResult(true, updated, preserved, summary);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new MemorySyncResult(false, updated, preserved, ex.Message, ex.Message);
        }
    }

    public string BuildEffectiveMemoryMarkdown(string? projectRoot, string? botExtraMemory = null)
    {
        var global = ReadTextOrEmpty(_globalMemoryPath).Trim();
        var projectPath = GetProjectMemoryPath(projectRoot);
        var project = projectPath is null ? "" : ReadTextOrEmpty(projectPath).Trim();
        var bot = (botExtraMemory ?? "").Trim();

        if (global.Length == 0 && project.Length == 0 && bot.Length == 0) return "";

        var sb = new StringBuilder();
        if (global.Length > 0)
        {
            sb.AppendLine("## Global Memory (Octopus)");
            sb.AppendLine(global);
            sb.AppendLine();
        }
        if (project.Length > 0)
        {
            sb.AppendLine("## Project Memory (.octopus/memory.md)");
            sb.AppendLine(project);
            sb.AppendLine();
        }
        if (bot.Length > 0)
        {
            sb.AppendLine("## Bot Memory");
            sb.AppendLine(bot);
            sb.AppendLine();
        }
        return sb.ToString().Trim();
    }

    public SignalAttachment? PlanCliAttachment(string agentId, string? projectRoot, string cacheDirectory)
    {
        var effective = BuildEffectiveMemoryMarkdown(projectRoot);
        if (string.IsNullOrWhiteSpace(effective)) return null;

        var args = new List<string>();
        var env = new Dictionary<string, string>(StringComparer.Ordinal);

        var id = agentId.Trim().ToLowerInvariant();
        var memoryFiles = CollectExistingMemoryFiles(projectRoot);

        if (id == "opencode")
        {
            var overlay = BuildOpenCodeInstructionsOverlay(memoryFiles);
            if (overlay is not null) env["OPENCODE_CONFIG_CONTENT"] = overlay;
        }
        else if (id == "claude")
        {
            var trimmedPrompt = effective.Length > 4000 ? effective[..4000] + "\n..." : effective;
            args.Add("--append-system-prompt");
            args.Add(trimmedPrompt);
        }

        var combinedFile = WriteCachedCombinedMemory(cacheDirectory, effective);
        if (combinedFile is not null)
        {
            env["OCTOPUS_SHARED_MEMORY_FILE"] = combinedFile;
        }

        return args.Count == 0 && env.Count == 0 ? null : new SignalAttachment(args, env);
    }

    public IReadOnlyDictionary<string, string>? BuildAcpLaunchEnv(string agentId, string? projectRoot, string cacheDirectory)
    {
        var effective = BuildEffectiveMemoryMarkdown(projectRoot);
        if (string.IsNullOrWhiteSpace(effective)) return null;

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var memoryFiles = CollectExistingMemoryFiles(projectRoot);
        var combinedFile = WriteCachedCombinedMemory(cacheDirectory, effective);
        if (combinedFile is not null)
        {
            env["OCTOPUS_SHARED_MEMORY_FILE"] = combinedFile;
        }

        if (string.Equals(agentId.Trim(), "opencode", StringComparison.OrdinalIgnoreCase))
        {
            var overlay = BuildOpenCodeInstructionsOverlay(memoryFiles);
            if (overlay is not null) env["OPENCODE_CONFIG_CONTENT"] = overlay;
        }

        return env.Count == 0 ? null : env;
    }

    private List<string> CollectExistingMemoryFiles(string? projectRoot)
    {
        var list = new List<string>();
        if (File.Exists(_globalMemoryPath) && new FileInfo(_globalMemoryPath).Length > 0)
        {
            list.Add(_globalMemoryPath);
        }
        var projPath = GetProjectMemoryPath(projectRoot);
        if (projPath is not null && File.Exists(projPath) && new FileInfo(projPath).Length > 0)
        {
            list.Add(projPath);
        }
        return list;
    }

    private static string? BuildOpenCodeInstructionsOverlay(List<string> memoryFiles)
    {
        if (memoryFiles.Count == 0) return null;
        var arr = new JsonArray();
        foreach (var file in memoryFiles)
        {
            arr.Add((JsonNode?)JsonValue.Create(file));
        }
        var root = new JsonObject { ["instructions"] = arr };
        return root.ToJsonString();
    }

    private static string? WriteCachedCombinedMemory(string cacheDirectory, string effective)
    {
        try
        {
            Directory.CreateDirectory(cacheDirectory);
            var path = Path.Combine(cacheDirectory, "shared-memory.md");
            WriteAtomic(path, effective + "\n");
            return path;
        }
        catch (IOException)
        {
            return null;
        }
    }

    private static string BuildManagedAgentsStub() =>
        $"""
        {ManagedMarker}
        # Project Shared Instructions (Managed by Octopus)

        Read and follow the shared project memory at `@.octopus/memory.md` (and Octopus global memory if provided via `OCTOPUS_SHARED_MEMORY_FILE`).
        """;

    private static string UpsertReferenceBlock(string existing)
    {
        var block =
            $"""
            {ReferenceMarkerStart}
            ## Shared Project Memory (Octopus)
            Also read and follow `@.octopus/memory.md` for shared project conventions managed by Octopus.
            {ReferenceMarkerEnd}
            """;

        var startIdx = existing.IndexOf(ReferenceMarkerStart, StringComparison.Ordinal);
        var endIdx = existing.IndexOf(ReferenceMarkerEnd, StringComparison.Ordinal);
        if (startIdx >= 0 && endIdx > startIdx)
        {
            var afterEnd = endIdx + ReferenceMarkerEnd.Length;
            return existing[..startIdx] + block + existing[afterEnd..];
        }

        var trimmed = existing.TrimEnd();
        return trimmed.Length == 0 ? block + "\n" : trimmed + "\n\n" + block + "\n";
    }

    private static string ReadTextOrEmpty(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";
        }
        catch (IOException)
        {
            return "";
        }
    }

    private static string NormalizeText(string text)
    {
        var normalized = (text ?? "").Replace("\r\n", "\n").TrimEnd();
        return normalized.Length == 0 ? "" : normalized + "\n";
    }

    private static void WriteAtomic(string path, string content)
    {
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, content, Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }
}
