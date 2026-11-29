using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Octopus.Sandbox.DevContainer;

/// <summary>Parsed subset of a repository's <c>.devcontainer/devcontainer.json</c> (or <c>.devcontainer.json</c>).</summary>
public sealed record DevContainerSpec(
    string SourcePath,
    string? Name,
    string? Image,
    string? WorkspaceFolder,
    IReadOnlyList<int> ForwardPorts,
    IReadOnlyDictionary<string, string> ContainerEnv,
    IReadOnlyList<string> PostCreateCommands,
    string? DockerfilePath = null,
    string? BuildContextPath = null,
    IReadOnlyDictionary<string, string>? BuildArgs = null,
    IReadOnlyList<string>? Features = null)
{
    public bool HasDockerfile => !string.IsNullOrWhiteSpace(DockerfilePath);
}

/// <summary>Reads <c>.devcontainer/devcontainer.json</c> (JSONC) from a project directory for quick sandbox setup.</summary>
public static class DevContainerImporter
{
    private static readonly JsonDocumentOptions JsoncOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string? FindDevContainerFile(string? projectDirectory)
    {
        if (string.IsNullOrWhiteSpace(projectDirectory) || !Directory.Exists(projectDirectory))
        {
            return null;
        }

        var nested = Path.Combine(projectDirectory, ".devcontainer", "devcontainer.json");
        if (File.Exists(nested))
        {
            return nested;
        }

        var root = Path.Combine(projectDirectory, ".devcontainer.json");
        return File.Exists(root) ? root : null;
    }

    public static DevContainerSpec? TryLoadFromDirectory(string? projectDirectory)
    {
        var path = FindDevContainerFile(projectDirectory);
        if (path is null)
        {
            return null;
        }

        try
        {
            return ParseJson(File.ReadAllText(path), path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static DevContainerSpec? ParseJson(string json, string sourcePath = "devcontainer.json")
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json, JsoncOptions);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var name = TryGetString(root, "name");
        var image = TryGetString(root, "image");
        var workspaceFolder = TryGetString(root, "workspaceFolder");

        // Parse build.dockerfile / legacy dockerFile, build.context / context, and build.args.
        var rawDockerfile = TryGetString(root, "dockerFile");
        var rawContext = TryGetString(root, "context");
        var buildArgs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (root.TryGetProperty("build", out var buildEl) && buildEl.ValueKind == JsonValueKind.Object)
        {
            rawDockerfile = TryGetString(buildEl, "dockerfile") ?? rawDockerfile;
            rawContext = TryGetString(buildEl, "context") ?? rawContext;
            if (buildEl.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in argsEl.EnumerateObject())
                {
                    var val = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString(),
                        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => prop.Value.GetRawText(),
                        _ => null,
                    };
                    if (val is not null && !val.Contains("${localEnv:", StringComparison.OrdinalIgnoreCase))
                    {
                        buildArgs[prop.Name] = val;
                    }
                }
            }
        }

        string? dockerfilePath = null;
        string? buildContextPath = null;
        if (!string.IsNullOrWhiteSpace(rawDockerfile))
        {
            var baseDir = Path.GetDirectoryName(sourcePath);
            if (!string.IsNullOrWhiteSpace(baseDir) && Path.IsPathRooted(sourcePath))
            {
                dockerfilePath = Path.GetFullPath(Path.Combine(baseDir, rawDockerfile));
                buildContextPath = Path.GetFullPath(Path.Combine(baseDir, string.IsNullOrWhiteSpace(rawContext) ? "." : rawContext));
            }
            else
            {
                dockerfilePath = rawDockerfile;
                buildContextPath = string.IsNullOrWhiteSpace(rawContext) ? "." : rawContext;
            }
        }

        var features = new List<string>();
        if (root.TryGetProperty("features", out var featuresEl) && featuresEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in featuresEl.EnumerateObject())
            {
                if (!string.IsNullOrWhiteSpace(prop.Name))
                {
                    features.Add(prop.Name.Trim());
                }
            }
        }

        var ports = new List<int>();
        if (root.TryGetProperty("forwardPorts", out var portsEl) && portsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in portsEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out var n) && n is >= 1 and <= 65535)
                {
                    ports.Add(n);
                }
                else if (item.ValueKind == JsonValueKind.String
                    && int.TryParse(item.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    && parsed is >= 1 and <= 65535)
                {
                    ports.Add(parsed);
                }
            }
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        MergeEnvObject(root, "containerEnv", env);
        MergeEnvObject(root, "remoteEnv", env);

        var postCreate = new List<string>();
        if (root.TryGetProperty("postCreateCommand", out var postEl))
        {
            if (postEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(postEl.GetString()))
            {
                postCreate.Add(postEl.GetString()!.Trim());
            }
            else if (postEl.ValueKind == JsonValueKind.Array)
            {
                var tokens = postEl.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String)
                    .Select(e => e.GetString()!)
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToList();
                if (tokens.Count > 0)
                {
                    postCreate.Add(string.Join(' ', tokens));
                }
            }
        }

        return new DevContainerSpec(
            SourcePath: sourcePath,
            Name: name,
            Image: image,
            WorkspaceFolder: workspaceFolder,
            ForwardPorts: ports.Distinct().Order().ToList(),
            ContainerEnv: env,
            PostCreateCommands: postCreate,
            DockerfilePath: dockerfilePath,
            BuildContextPath: buildContextPath,
            BuildArgs: buildArgs.Count > 0 ? buildArgs : null,
            Features: features.Count > 0 ? features : null);
    }

    /// <summary>Computes the POSIX relative path of the Dockerfile inside its build context.</summary>
    public static string GetDockerfileRelativeToContext(DevContainerSpec spec)
    {
        if (string.IsNullOrWhiteSpace(spec.DockerfilePath))
        {
            return "Dockerfile";
        }
        if (string.IsNullOrWhiteSpace(spec.BuildContextPath))
        {
            return spec.DockerfilePath.Replace('\\', '/');
        }
        if (Path.IsPathRooted(spec.DockerfilePath) && Path.IsPathRooted(spec.BuildContextPath))
        {
            var rel = Path.GetRelativePath(spec.BuildContextPath, spec.DockerfilePath).Replace('\\', '/');
            if (!rel.StartsWith("..", StringComparison.Ordinal))
            {
                return rel;
            }
        }
        return Path.GetFileName(spec.DockerfilePath);
    }

    /// <summary>Builds a deterministic local Docker image tag for a project's devcontainer Dockerfile.</summary>
    public static string BuildDeterministicImageTag(string projectId, DevContainerSpec spec)
    {
        var input = $"{projectId}:{spec.DockerfilePath ?? ""}:{spec.BuildContextPath ?? ""}";
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..12];
        return $"octopus-dc-{hash}:latest";
    }

    private static string? TryGetString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()!.Trim()
            : null;

    private static void MergeEnvObject(JsonElement root, string property, Dictionary<string, string> target)
    {
        if (!root.TryGetProperty(property, out var el) || el.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        foreach (var prop in el.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.String)
            {
                var val = prop.Value.GetString() ?? "";
                // Skip host-referencing placeholders like ${localEnv:...} rather than passing raw templates.
                if (!val.Contains("${localEnv:", StringComparison.OrdinalIgnoreCase))
                {
                    target[prop.Name] = val;
                }
            }
        }
    }
}
