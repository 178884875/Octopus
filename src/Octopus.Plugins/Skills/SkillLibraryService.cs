using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Octopus.Plugins.Marketplace;
using Octopus.Plugins.Packages;

namespace Octopus.Plugins.Skills;

public sealed record SkillLibraryEntry(
    string Slug,
    string Name,
    string Description,
    string Version,
    string Source,
    SkillInstallScope Scope,
    string DirectoryPath,
    string Body,
    IReadOnlyList<string> SyncedTargetIds,
    DateTimeOffset UpdatedAt,
    bool IsThirdParty);

public sealed record SkillSaveRequest(
    string Name,
    string Description,
    string Version,
    string Body,
    SkillInstallScope Scope,
    string? ProjectRoot = null,
    string? Source = null);

public sealed record SkillImportResult(
    bool Succeeded,
    SkillLibraryEntry? Skill,
    string? Error = null,
    bool IsThirdParty = true);

/// <summary>
/// Unified multi-skill library manager: stores global and per-project skills in Octopus-managed directories,
/// supports visual SKILL.md authoring, folder/zip/URL (with SHA-256 verification) imports, and atomic multi-target
/// synchronization across all built-in AI coding agent skill directories.
/// </summary>
public interface ISkillLibraryService
{
    string GlobalLibraryDirectory { get; }
    string? GetProjectLibraryDirectory(string? projectRoot);
    IReadOnlyList<SkillLibraryEntry> ListSkills(string? projectRoot = null);
    SkillLibraryEntry SaveSkill(SkillSaveRequest request);
    bool DeleteSkill(string slug, SkillInstallScope scope, string? projectRoot = null, bool removeFromTargets = false);
    Task<SkillImportResult> ImportFromPathAsync(string sourceFolderOrZip, SkillInstallScope scope, string? projectRoot = null, CancellationToken cancellationToken = default);
    Task<SkillImportResult> ImportFromRemoteUrlAsync(string url, SkillInstallScope scope, string? projectRoot = null, string? expectedSha256 = null, CancellationToken cancellationToken = default);
    IReadOnlyList<SkillTargetStatus> InspectTargetsForSkill(string slug, SkillInstallScope scope, string? projectRoot = null);
    Task<SkillInstallBatchResult> SyncSkillToTargetsAsync(string slug, SkillInstallScope scope, IReadOnlyList<string> targetIdsOrPaths, string? projectRoot = null, CancellationToken cancellationToken = default);
}

public sealed class SkillLibraryService : ISkillLibraryService, IDisposable
{
    private readonly string _globalLibraryDir;
    private readonly string _userHome;
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public SkillLibraryService(string globalLibraryDirectory, HttpClient? httpClient = null, string? userHomeDirectory = null)
    {
        _globalLibraryDir = Path.GetFullPath(globalLibraryDirectory);
        _userHome = string.IsNullOrWhiteSpace(userHomeDirectory)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userHomeDirectory;
        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            _ownsHttp = true;
        }
    }

    public string GlobalLibraryDirectory => _globalLibraryDir;

    public string? GetProjectLibraryDirectory(string? projectRoot) =>
        string.IsNullOrWhiteSpace(projectRoot) ? null : Path.Combine(Path.GetFullPath(projectRoot), ".octopus", "skills");

    public IReadOnlyList<SkillLibraryEntry> ListSkills(string? projectRoot = null)
    {
        var results = new List<SkillLibraryEntry>();
        ScanLibraryRoot(_globalLibraryDir, SkillInstallScope.UserGlobal, projectRoot, results);

        var projectDir = GetProjectLibraryDirectory(projectRoot);
        if (projectDir is not null)
        {
            ScanLibraryRoot(projectDir, SkillInstallScope.ProjectLocal, projectRoot, results);
        }

        return results
            .OrderBy(s => s.Scope)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public SkillLibraryEntry SaveSkill(SkillSaveRequest request)
    {
        var slug = SkillMarkdownCodec.NormalizeSlug(request.Name);
        if (string.IsNullOrEmpty(slug))
        {
            throw new ArgumentException("Skill name must contain letters or digits.", nameof(request));
        }

        var root = ResolveScopeRoot(request.Scope, request.ProjectRoot);
        var skillDir = Path.Combine(root, slug);
        Directory.CreateDirectory(skillDir);

        var version = string.IsNullOrWhiteSpace(request.Version) ? "1.0.0" : request.Version.Trim();
        var source = string.IsNullOrWhiteSpace(request.Source) ? "local" : request.Source.Trim();
        var doc = new SkillMarkdownDocument(slug, request.Description ?? "", version, source, request.Body ?? "");

        WriteSkillFilesAtomic(skillDir, doc);

        var synced = GetSyncedTargetIds(slug, request.Scope, request.ProjectRoot);
        return new SkillLibraryEntry(
            slug,
            doc.Name,
            doc.Description,
            doc.Version,
            doc.Source,
            request.Scope,
            skillDir,
            doc.Body,
            synced,
            DateTimeOffset.UtcNow,
            IsThirdPartySource(source));
    }

    public bool DeleteSkill(string slug, SkillInstallScope scope, string? projectRoot = null, bool removeFromTargets = false)
    {
        var normalized = SkillMarkdownCodec.NormalizeSlug(slug);
        if (string.IsNullOrEmpty(normalized)) return false;

        var root = ResolveScopeRoot(scope, projectRoot);
        var skillDir = Path.Combine(root, normalized);
        var deleted = false;
        if (Directory.Exists(skillDir))
        {
            ForceDeletePath(skillDir);
            deleted = true;
        }

        if (removeFromTargets)
        {
            foreach (var target in PluginSkillInstaller.BuiltInTargets)
            {
                var targetDir = ResolveTargetPathForSkill(target.Id, normalized, scope, projectRoot);
                if (Directory.Exists(targetDir) || File.Exists(targetDir))
                {
                    ForceDeletePath(targetDir);
                }
            }
        }

        return deleted;
    }

    public async Task<SkillImportResult> ImportFromPathAsync(
        string sourceFolderOrZip,
        SkillInstallScope scope,
        string? projectRoot = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFolderOrZip))
        {
            return new SkillImportResult(false, null, "Source folder or zip path is required.");
        }

        var fullSource = Path.GetFullPath(sourceFolderOrZip.Trim());
        var staging = Path.Combine(Path.GetTempPath(), $"octopus-skill-import-{Guid.NewGuid():N}");
        try
        {
            string skillSourceDir;
            string sourceTag;
            if (Directory.Exists(fullSource))
            {
                skillSourceDir = LocateSkillRoot(fullSource) ?? fullSource;
                sourceTag = $"import:folder";
            }
            else if (File.Exists(fullSource) && fullSource.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(staging);
                var bytes = await File.ReadAllBytesAsync(fullSource, cancellationToken).ConfigureAwait(false);
                ExtractSafeZip(bytes, staging);
                skillSourceDir = LocateSkillRoot(staging) ?? staging;
                sourceTag = $"import:zip";
            }
            else if (File.Exists(fullSource) && Path.GetFileName(fullSource).Equals("SKILL.md", StringComparison.OrdinalIgnoreCase))
            {
                skillSourceDir = Path.GetDirectoryName(fullSource)!;
                sourceTag = "import:file";
            }
            else
            {
                return new SkillImportResult(false, null, $"Path not found or unsupported format: {sourceFolderOrZip}");
            }

            var skillMdPath = Path.Combine(skillSourceDir, "SKILL.md");
            if (!File.Exists(skillMdPath))
            {
                return new SkillImportResult(false, null, "Imported folder or archive does not contain a SKILL.md file.");
            }

            var fallbackName = Path.GetFileName(skillSourceDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var rawMd = await File.ReadAllTextAsync(skillMdPath, cancellationToken).ConfigureAwait(false);
            var parsed = SkillMarkdownCodec.Parse(rawMd, fallbackName);
            var slug = SkillMarkdownCodec.NormalizeSlug(parsed.Name);
            if (string.IsNullOrEmpty(slug))
            {
                slug = SkillMarkdownCodec.NormalizeSlug(fallbackName);
            }
            if (string.IsNullOrEmpty(slug))
            {
                return new SkillImportResult(false, null, "Could not determine a valid skill name from SKILL.md.");
            }

            var destRoot = ResolveScopeRoot(scope, projectRoot);
            var destDir = Path.Combine(destRoot, slug);
            CopyDirectoryAtomic(skillSourceDir, destDir);

            // Ensure .skill-meta.json records imported version & source without clobbering extra asset files.
            var meta = new SkillMetaFile(slug, parsed.Version, null);
            var metaJson = JsonSerializer.Serialize(meta, SkillInstallerJson.Default.SkillMetaFile);
            await File.WriteAllTextAsync(Path.Combine(destDir, ".skill-meta.json"), metaJson, cancellationToken).ConfigureAwait(false);

            var entry = ReadSkillDirectory(destDir, scope, projectRoot, sourceOverride: parsed.Source == "local" ? sourceTag : parsed.Source);
            return new SkillImportResult(true, entry, IsThirdParty: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            return new SkillImportResult(false, null, ex.Message);
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    public async Task<SkillImportResult> ImportFromRemoteUrlAsync(
        string url,
        SkillInstallScope scope,
        string? projectRoot = null,
        string? expectedSha256 = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return new SkillImportResult(false, null, "Please provide a valid http(s) URL to a skill manifest, zip bundle, or SKILL.md.");
        }

        var staging = Path.Combine(Path.GetTempPath(), $"octopus-skill-remote-{Guid.NewGuid():N}");
        try
        {
            using var response = await _http.GetAsync(uri, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new SkillImportResult(false, null, $"Remote server returned HTTP {(int)response.StatusCode}.");
            }

            var payload = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (payload.Length == 0 || payload.Length > PluginInstaller.MaxUnpackedBytes)
            {
                return new SkillImportResult(false, null, "Remote skill payload is empty or exceeds maximum allowed size.");
            }

            var contentType = response.Content.Headers.ContentType?.MediaType ?? "";
            var looksJson = contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
                || uri.AbsolutePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                || uri.AbsolutePath.EndsWith("/manifest", StringComparison.OrdinalIgnoreCase);

            byte[] bundleBytes;
            var requiredSha = string.IsNullOrWhiteSpace(expectedSha256) ? null : expectedSha256.Trim();
            var remoteSourceLabel = $"url:{uri.Host}";

            if (looksJson)
            {
                var manifest = JsonSerializer.Deserialize(payload, SkillInstallerJson.Default.RemoteSkillManifest);
                if (manifest is null || string.IsNullOrWhiteSpace(manifest.BundleUrl) || !MarketplaceEndpointPolicy.IsValidSha256(manifest.Sha256))
                {
                    return new SkillImportResult(false, null, "Invalid RemoteSkillManifest JSON (requires bundleUrl and valid sha256).");
                }
                if (!Uri.TryCreate(uri, manifest.BundleUrl, out var bundleUri))
                {
                    return new SkillImportResult(false, null, "Invalid bundleUrl in remote skill manifest.");
                }
                using var bundleResp = await _http.GetAsync(bundleUri, cancellationToken).ConfigureAwait(false);
                if (!bundleResp.IsSuccessStatusCode)
                {
                    return new SkillImportResult(false, null, $"Failed to download skill bundle (HTTP {(int)bundleResp.StatusCode}).");
                }
                bundleBytes = await bundleResp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
                requiredSha = manifest.Sha256;
                remoteSourceLabel = $"marketplace:{uri.Host}";
            }
            else
            {
                bundleBytes = payload;
            }

            if (!string.IsNullOrWhiteSpace(requiredSha))
            {
                var actualSha = Convert.ToHexStringLower(SHA256.HashData(bundleBytes));
                if (!actualSha.Equals(requiredSha.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return new SkillImportResult(false, null, $"SHA-256 verification failed. Expected {requiredSha}, got {actualSha}.");
                }
            }

            Directory.CreateDirectory(staging);
            var isZip = bundleBytes.Length >= 4 && bundleBytes[0] == (byte)'P' && bundleBytes[1] == (byte)'K';
            if (isZip)
            {
                ExtractSafeZip(bundleBytes, staging);
                var skillRoot = LocateSkillRoot(staging) ?? staging;
                var import = await ImportFromPathAsync(skillRoot, scope, projectRoot, cancellationToken).ConfigureAwait(false);
                if (import.Succeeded && import.Skill is not null)
                {
                    return import with { Skill = import.Skill with { Source = remoteSourceLabel, IsThirdParty = true } };
                }
                return import;
            }
            else
            {
                // Raw SKILL.md download
                var text = Encoding.UTF8.GetString(bundleBytes);
                var fallback = Path.GetFileNameWithoutExtension(uri.AbsolutePath);
                var parsed = SkillMarkdownCodec.Parse(text, string.IsNullOrWhiteSpace(fallback) ? "remote-skill" : fallback);
                var saved = SaveSkill(new SkillSaveRequest(parsed.Name, parsed.Description, parsed.Version, parsed.Body, scope, projectRoot, remoteSourceLabel));
                return new SkillImportResult(true, saved, IsThirdParty: true);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or IOException or InvalidDataException or InvalidOperationException)
        {
            return new SkillImportResult(false, null, ex.Message);
        }
        finally
        {
            TryDeleteDirectory(staging);
        }
    }

    public IReadOnlyList<SkillTargetStatus> InspectTargetsForSkill(string slug, SkillInstallScope scope, string? projectRoot = null)
    {
        var normalized = SkillMarkdownCodec.NormalizeSlug(slug);
        var list = new List<SkillTargetStatus>(PluginSkillInstaller.BuiltInTargets.Count);
        foreach (var spec in PluginSkillInstaller.BuiltInTargets)
        {
            var resolved = ResolveTargetPathForSkill(spec.Id, normalized, scope, projectRoot);
            var rootFolder = GetAgentRootFolder(spec, scope, projectRoot);
            var detected = (!string.IsNullOrEmpty(rootFolder) && Directory.Exists(rootFolder)) || Directory.Exists(resolved);
            var installed = string.IsNullOrEmpty(normalized) ? null : PluginSkillInstaller.ReadInstalledVersion(resolved);
            list.Add(new SkillTargetStatus(spec, resolved, detected, installed));
        }
        return list;
    }

    public Task<SkillInstallBatchResult> SyncSkillToTargetsAsync(
        string slug,
        SkillInstallScope scope,
        IReadOnlyList<string> targetIdsOrPaths,
        string? projectRoot = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = SkillMarkdownCodec.NormalizeSlug(slug);
        if (string.IsNullOrEmpty(normalized))
        {
            throw new ArgumentException("Invalid skill slug.", nameof(slug));
        }

        var sourceDir = Path.Combine(ResolveScopeRoot(scope, projectRoot), normalized);
        if (!Directory.Exists(sourceDir))
        {
            throw new DirectoryNotFoundException($"Skill '{normalized}' was not found in the {scope} library.");
        }

        var version = PluginSkillInstaller.ReadInstalledVersion(sourceDir) ?? "1.0.0";
        var results = new List<SkillTargetWriteResult>(targetIdsOrPaths.Count);
        foreach (var target in targetIdsOrPaths.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dest = ResolveTargetPathForSkill(target, normalized, scope, projectRoot);
            var previous = PluginSkillInstaller.ReadInstalledVersion(dest);
            try
            {
                CopyDirectoryAtomic(sourceDir, dest);
                results.Add(new SkillTargetWriteResult(target, dest, true, previous, version, UsedSymlink: false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                results.Add(new SkillTargetWriteResult(target, dest, false, previous, version, UsedSymlink: false, Error: ex.Message));
            }
        }

        return Task.FromResult(new SkillInstallBatchResult(version, "library", results));
    }

    public string ResolveTargetPathForSkill(string targetIdOrPath, string slug, SkillInstallScope scope, string? projectRoot)
    {
        var baseRoot = scope == SkillInstallScope.UserGlobal
            ? _userHome
            : string.IsNullOrWhiteSpace(projectRoot)
                ? throw new InvalidOperationException("ProjectRoot is required for project-scoped skill sync.")
                : projectRoot;

        var spec = PluginSkillInstaller.BuiltInTargets.FirstOrDefault(t => t.Id.Equals(targetIdOrPath, StringComparison.OrdinalIgnoreCase));
        if (spec is not null)
        {
            var templateRel = scope == SkillInstallScope.UserGlobal ? spec.GlobalRelativePath : spec.ProjectRelativePath;
            var parentRel = Path.GetDirectoryName(templateRel) ?? ".agents/skills";
            return Path.GetFullPath(Path.Combine(baseRoot, parentRel, slug));
        }

        var expanded = targetIdOrPath.Trim();
        if (expanded.StartsWith("~/", StringComparison.Ordinal) || expanded.StartsWith("~\\", StringComparison.Ordinal))
        {
            expanded = Path.Combine(_userHome, expanded[2..]);
        }
        var full = Path.IsPathRooted(expanded) ? Path.GetFullPath(expanded) : Path.GetFullPath(Path.Combine(baseRoot, expanded));
        var leaf = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return leaf.Equals(slug, StringComparison.OrdinalIgnoreCase) ? full : Path.Combine(full, slug);
    }

    private string ResolveScopeRoot(SkillInstallScope scope, string? projectRoot) =>
        scope == SkillInstallScope.UserGlobal
            ? _globalLibraryDir
            : GetProjectLibraryDirectory(projectRoot) ?? throw new InvalidOperationException("No active project for project-scoped skill.");

    private void ScanLibraryRoot(string libraryRoot, SkillInstallScope scope, string? projectRoot, List<SkillLibraryEntry> output)
    {
        if (!Directory.Exists(libraryRoot)) return;
        foreach (var dir in Directory.EnumerateDirectories(libraryRoot))
        {
            var entry = ReadSkillDirectory(dir, scope, projectRoot);
            if (entry is not null) output.Add(entry);
        }
    }

    private SkillLibraryEntry? ReadSkillDirectory(string dir, SkillInstallScope scope, string? projectRoot, string? sourceOverride = null)
    {
        var skillMd = Path.Combine(dir, "SKILL.md");
        if (!File.Exists(skillMd)) return null;

        try
        {
            var slug = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var raw = File.ReadAllText(skillMd, Encoding.UTF8);
            var parsed = SkillMarkdownCodec.Parse(raw, slug);
            var source = sourceOverride ?? parsed.Source;
            var version = PluginSkillInstaller.ReadInstalledVersion(dir) ?? parsed.Version;
            var synced = GetSyncedTargetIds(slug, scope, projectRoot);
            var updated = new DateTimeOffset(File.GetLastWriteTimeUtc(skillMd), TimeSpan.Zero);

            return new SkillLibraryEntry(
                slug,
                parsed.Name,
                parsed.Description,
                version,
                source,
                scope,
                dir,
                parsed.Body,
                synced,
                updated,
                IsThirdPartySource(source));
        }
        catch (IOException)
        {
            return null;
        }
    }

    private IReadOnlyList<string> GetSyncedTargetIds(string slug, SkillInstallScope scope, string? projectRoot)
    {
        if (scope == SkillInstallScope.ProjectLocal && string.IsNullOrWhiteSpace(projectRoot)) return [];
        var synced = new List<string>();
        foreach (var spec in PluginSkillInstaller.BuiltInTargets)
        {
            var dest = ResolveTargetPathForSkill(spec.Id, slug, scope, projectRoot);
            if (File.Exists(Path.Combine(dest, "SKILL.md")))
            {
                synced.Add(spec.Id);
            }
        }
        return synced;
    }

    private string GetAgentRootFolder(SkillTargetSpec spec, SkillInstallScope scope, string? projectRoot)
    {
        var baseRoot = scope == SkillInstallScope.UserGlobal ? _userHome : (projectRoot ?? "");
        if (string.IsNullOrWhiteSpace(baseRoot)) return "";
        var rel = scope == SkillInstallScope.UserGlobal ? spec.GlobalRelativePath : spec.ProjectRelativePath;
        var firstSegment = rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return string.IsNullOrEmpty(firstSegment) ? "" : Path.Combine(baseRoot, firstSegment);
    }

    private static bool IsThirdPartySource(string source) =>
        !string.Equals(source, "local", StringComparison.OrdinalIgnoreCase) &&
        !string.Equals(source, "builtin", StringComparison.OrdinalIgnoreCase);

    private static void WriteSkillFilesAtomic(string skillDir, SkillMarkdownDocument doc)
    {
        Directory.CreateDirectory(skillDir);
        var mdContent = SkillMarkdownCodec.Format(doc);
        var mdPath = Path.Combine(skillDir, "SKILL.md");
        var mdTmp = mdPath + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(mdTmp, mdContent, Encoding.UTF8);
        File.Move(mdTmp, mdPath, overwrite: true);

        var meta = new SkillMetaFile(doc.Name, doc.Version, null);
        var metaJson = JsonSerializer.Serialize(meta, SkillInstallerJson.Default.SkillMetaFile);
        var metaPath = Path.Combine(skillDir, ".skill-meta.json");
        var metaTmp = metaPath + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(metaTmp, metaJson, Encoding.UTF8);
        File.Move(metaTmp, metaPath, overwrite: true);
    }

    private static string? LocateSkillRoot(string root)
    {
        if (File.Exists(Path.Combine(root, "SKILL.md"))) return root;
        foreach (var sub in Directory.EnumerateDirectories(root))
        {
            if (File.Exists(Path.Combine(sub, "SKILL.md"))) return sub;
        }
        return null;
    }

    private static void CopyDirectoryAtomic(string sourceDir, string destDir)
    {
        var parent = Path.GetDirectoryName(destDir);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        var tempDest = destDir + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            CopyDirectoryRecursive(sourceDir, tempDest);
            ForceDeletePath(destDir);
            Directory.Move(tempDest, destDir);
        }
        catch
        {
            TryDeleteDirectory(tempDest);
            throw;
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var sub in Directory.EnumerateDirectories(sourceDir))
        {
            CopyDirectoryRecursive(sub, Path.Combine(destinationDir, Path.GetFileName(sub)));
        }
    }

    private static void ExtractSafeZip(byte[] zipBytes, string destDir)
    {
        var rootFull = Path.GetFullPath(destDir);
        var rootPrefix = rootFull.EndsWith(Path.DirectorySeparatorChar) ? rootFull : rootFull + Path.DirectorySeparatorChar;
        using var ms = new MemoryStream(zipBytes, writable: false);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);
        if (zip.Entries.Count > PluginInstaller.MaxEntries)
        {
            throw new InvalidOperationException($"Skill archive has too many entries ({zip.Entries.Count}).");
        }

        long totalBytes = 0;
        foreach (var entry in zip.Entries)
        {
            var unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
            if ((unixMode & 0xF000) == 0xA000)
            {
                throw new InvalidOperationException($"Skill archive contains a symlink entry '{entry.FullName}', which is blocked for security.");
            }
            if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/')) continue;

            var normalized = entry.FullName.Replace('\\', '/');
            if (normalized.StartsWith('/') || normalized.Contains("..", StringComparison.Ordinal) || normalized.Contains(':'))
            {
                throw new InvalidOperationException($"Skill archive contains unsafe path '{entry.FullName}'.");
            }

            var targetPath = Path.GetFullPath(Path.Combine(rootFull, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!targetPath.StartsWith(rootPrefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Skill archive entry escapes target directory: '{entry.FullName}'.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            using var input = entry.Open();
            using var output = File.Create(targetPath);
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                totalBytes += read;
                if (totalBytes > PluginInstaller.MaxUnpackedBytes)
                {
                    throw new InvalidOperationException("Skill archive exceeds maximum unpacked size.");
                }
                output.Write(buffer, 0, read);
            }
        }
    }

    private static void ForceDeletePath(string path)
    {
        try
        {
            var dirInfo = new DirectoryInfo(path);
            if (dirInfo.LinkTarget is not null)
            {
                dirInfo.Delete();
                return;
            }
        }
        catch (IOException) { }

        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
        else if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (IOException) { }
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
