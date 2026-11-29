namespace Octopus.Core.Memory;

/// <summary>String constants for how Octopus handles an existing user-owned <c>AGENTS.md</c> when syncing project memory.</summary>
public static class ProjectMemoryConflictStrategy
{
    /// <summary>Never overwrite user AGENTS.md; append a minimal Octopus reference block pointing to <c>@.octopus/memory.md</c>.</summary>
    public const string Reference = "reference";

    /// <summary>Back up user AGENTS.md to <c>.octopus/AGENTS.md.bak</c>, merge its text into <c>.octopus/memory.md</c>, and keep a pointer.</summary>
    public const string Merge = "merge";

    /// <summary>Do not touch AGENTS.md or CLAUDE.md in the repository; inject memory solely at agent launch time.</summary>
    public const string Separate = "separate";
}

public sealed record ProjectMemoryState(
    string? ProjectRoot,
    string GlobalMemoryPath,
    string GlobalContent,
    string? ProjectMemoryPath,
    string ProjectContent,
    bool HasExistingUserAgentsMd,
    bool ExistingAgentsMdReferencesOctopus,
    bool HasClaudeMd,
    string RecommendedConflictStrategy);

public sealed record MemorySyncResult(
    bool Succeeded,
    IReadOnlyList<string> UpdatedFiles,
    IReadOnlyList<string> PreservedUserFiles,
    string Summary,
    string? Error = null);
