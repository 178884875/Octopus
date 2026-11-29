using System.Buffers;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Octopus.FileSystem;

/// <summary>Recursive name and content search (with regex, whole-word, case sensitivity, globs, and cross-file replace).</summary>
public sealed class FileSearchService : IFileSearchService
{
    public const int MaxNameResults = 500;
    internal const int MaxMatchesPerFile = 20;
    internal const int MaxMatchesTotal = 1000;
    internal const int MaxLineLength = 300;
    internal const long MaxFileSize = 1024 * 1024;
    private const int BinaryProbeSize = 8192;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".idea", "dist", "build", "target", ".next", "__pycache__",
        ".gradle", ".venv", ".svn", ".hg",
    };

    private static readonly EnumerationOptions Options = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
    };

    public async IAsyncEnumerable<FileEntry> SearchNamesAsync(
        string root, string query, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(query)) yield break;
        // Best matches first needs the whole walk: collect on a worker, then order.
        var found = await Task.Run(() => CollectNames(root, query, cancellationToken), cancellationToken).ConfigureAwait(false);
        foreach (var entry in found)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return entry;
        }
    }

    private static List<FileEntry> CollectNames(string root, string query, CancellationToken token)
    {
        var matches = new List<(FileEntry Entry, int Rank)>();
        foreach (var entry in Walk(root, token))
        {
            var index = entry.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase);
            if (index < 0) continue;
            var rank = entry.Name.Equals(query, StringComparison.OrdinalIgnoreCase) ? 0 : index == 0 ? 1 : 2;
            matches.Add((entry, rank));
        }
        return matches
            .OrderBy(m => m.Rank)
            .ThenBy(m => m.Entry.FullPath.Length)
            .ThenBy(m => m.Entry.FullPath, StringComparer.OrdinalIgnoreCase)
            .Take(MaxNameResults)
            .Select(m => m.Entry)
            .ToList();
    }

    public IAsyncEnumerable<ContentMatch> SearchContentAsync(
        string root, string query, CancellationToken cancellationToken = default) =>
        SearchContentAsync(root, query, new ContentSearchOptions(), onTruncated: null, cancellationToken);

    public async IAsyncEnumerable<ContentMatch> SearchContentAsync(
        string root,
        string query,
        ContentSearchOptions options,
        Action<bool>? onTruncated = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(query)) yield break;
        var useLiteralFastPath = !options.UseRegex && !options.WholeWord;
        var literalComparison = options.CaseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var matcher = useLiteralFastPath ? null : CompileMatcher(query, options);
        var includeGlobs = ParseGlobs(options.IncludeGlob);
        var excludeGlobs = ParseGlobs(options.ExcludeGlob);
        var truncated = false;

        var channel = Channel.CreateBounded<ContentMatch>(new BoundedChannelOptions(256) { SingleReader = true, SingleWriter = true });
        var worker = Task.Run(() =>
        {
            Exception? error = null;
            try
            {
                var total = 0;
                foreach (var entry in Walk(root, cancellationToken))
                {
                    if (entry.IsDirectory) continue;
                    if (!MatchesPathFilters(root, entry.FullPath, includeGlobs, excludeGlobs)) continue;
                    var fileMatches = useLiteralFastPath
                        ? SearchFileLiteral(entry.FullPath, query, literalComparison, out var fileTruncated, cancellationToken)
                        : SearchFile(entry.FullPath, matcher!, out fileTruncated, cancellationToken);
                    foreach (var match in fileMatches)
                    {
                        if (fileTruncated) truncated = true;
                        channel.Writer.WriteAsync(match, cancellationToken).AsTask().GetAwaiter().GetResult();
                        if (++total >= MaxMatchesTotal)
                        {
                            truncated = true;
                            return;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                error = e;
            }
            finally
            {
                channel.Writer.TryComplete(error);
            }
        }, CancellationToken.None);

        try
        {
            await foreach (var match in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                yield return match;
        }
        finally
        {
            // Stops the walker when the consumer stops early.
            channel.Writer.TryComplete();
            await worker.ConfigureAwait(false);
            onTruncated?.Invoke(truncated);
        }
    }

    public Task<FileReplaceSummary> ReplaceInFilesAsync(
        string root,
        string query,
        string replacement,
        ContentSearchOptions options,
        IReadOnlyCollection<string>? targetFiles = null,
        IReadOnlySet<string>? dirtyFiles = null,
        string? backupRootDirectory = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(query))
        {
            return Task.FromResult(new FileReplaceSummary(0, 0, [], []));
        }
        var matcher = CompileMatcher(query, options);
        var includeGlobs = ParseGlobs(options.IncludeGlob);
        var excludeGlobs = ParseGlobs(options.ExcludeGlob);
        var targetSet = targetFiles is { Count: > 0 }
            ? new HashSet<string>(targetFiles, PathGlob.PlatformIgnoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            : null;
        var dirtySet = dirtyFiles is { Count: > 0 }
            ? new HashSet<string>(dirtyFiles, PathGlob.PlatformIgnoresCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            : null;

        return Task.Run(() =>
        {
            var modified = new List<string>();
            var skippedDirty = new List<string>();
            var totalReplacements = 0;
            string? backupDir = null;
            var backupManifest = new List<string>();

            var candidates = targetSet is not null
                ? targetSet
                : Walk(root, cancellationToken)
                    .Where(e => !e.IsDirectory && MatchesPathFilters(root, e.FullPath, includeGlobs, excludeGlobs))
                    .Select(e => e.FullPath);

            foreach (var filePath in candidates)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!File.Exists(filePath)) continue;
                var info = new FileInfo(filePath);
                if (info.Length > MaxFileSize) continue;

                byte[] rawBytes;
                try
                {
                    rawBytes = File.ReadAllBytes(filePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                if (IsBinary(rawBytes)) continue;

                var hasUtf8Bom = rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF;
                string originalText;
                try
                {
                    var utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
                    originalText = hasUtf8Bom
                        ? utf8Strict.GetString(rawBytes, 3, rawBytes.Length - 3)
                        : utf8Strict.GetString(rawBytes);
                }
                catch (DecoderFallbackException)
                {
                    continue;
                }

                var (updatedText, count) = ReplaceText(originalText, matcher, replacement, options.UseRegex);
                if (count == 0 || string.Equals(updatedText, originalText, StringComparison.Ordinal))
                {
                    continue;
                }

                if (dirtySet is not null && dirtySet.Contains(filePath))
                {
                    skippedDirty.Add(filePath);
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(backupRootDirectory))
                {
                    if (backupDir is null)
                    {
                        backupDir = Path.Combine(backupRootDirectory, DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
                        Directory.CreateDirectory(backupDir);
                    }
                    var backupFile = Path.Combine(backupDir, $"{backupManifest.Count:D4}.bak");
                    File.WriteAllBytes(backupFile, rawBytes);
                    backupManifest.Add($"{Path.GetFileName(backupFile)}\t{filePath}");
                }

                var outEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: hasUtf8Bom);
                var updatedBytes = outEncoding.GetBytes(updatedText);
                WriteAtomic(filePath, updatedBytes);
                modified.Add(filePath);
                totalReplacements += count;
            }

            if (backupDir is not null && backupManifest.Count > 0)
            {
                File.WriteAllLines(Path.Combine(backupDir, "manifest.tsv"), backupManifest, Encoding.UTF8);
            }

            return new FileReplaceSummary(modified.Count, totalReplacements, modified, skippedDirty, backupDir);
        }, cancellationToken);
    }

    public Task<int> RestoreReplaceBackupAsync(string backupDirectory, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            if (string.IsNullOrWhiteSpace(backupDirectory)) return 0;
            var manifestPath = Path.Combine(backupDirectory, "manifest.tsv");
            if (!File.Exists(manifestPath)) return 0;
            var restored = 0;
            foreach (var line in File.ReadAllLines(manifestPath, Encoding.UTF8))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var tab = line.IndexOf('\t');
                if (tab <= 0 || tab >= line.Length - 1) continue;
                var bakPath = Path.Combine(backupDirectory, line[..tab]);
                var originalPath = line[(tab + 1)..];
                if (!File.Exists(bakPath)) continue;
                var bytes = File.ReadAllBytes(bakPath);
                WriteAtomic(originalPath, bytes);
                restored++;
            }
            return restored;
        }, cancellationToken);

    private static Regex CompileMatcher(string query, ContentSearchOptions options)
    {
        var pattern = options.UseRegex ? query : Regex.Escape(query);
        if (options.WholeWord)
        {
            pattern = $@"(?<![\p{{L}}\p{{N}}_])(?:{pattern})(?![\p{{L}}\p{{N}}_])";
        }
        var regexOptions = RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline;
        if (!options.CaseSensitive)
        {
            regexOptions |= RegexOptions.IgnoreCase;
        }
        return new Regex(pattern, regexOptions, RegexTimeout);
    }

    private static (string Updated, int Count) ReplaceText(string text, Regex matcher, string replacement, bool useRegex)
    {
        var count = 0;
        var updated = matcher.Replace(text, m =>
        {
            count++;
            return useRegex ? m.Result(replacement) : replacement;
        });
        return (updated, count);
    }

    private static List<PathGlob> ParseGlobs(string? raw)
    {
        var globs = new List<PathGlob>();
        if (string.IsNullOrWhiteSpace(raw)) return globs;
        foreach (var part in raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length > 0)
            {
                globs.Add(new PathGlob(part, PathGlob.PlatformIgnoresCase));
            }
        }
        return globs;
    }

    private static bool MatchesPathFilters(string root, string fullPath, List<PathGlob> includeGlobs, List<PathGlob> excludeGlobs)
    {
        if (includeGlobs.Count == 0 && excludeGlobs.Count == 0) return true;
        var relative = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
        if (includeGlobs.Count > 0 && !includeGlobs.Any(g => g.IsMatch(relative)))
        {
            return false;
        }
        if (excludeGlobs.Count > 0 && excludeGlobs.Any(g => g.IsMatch(relative)))
        {
            return false;
        }
        return true;
    }

    private static bool IsBinary(byte[] bytes) =>
        Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, BinaryProbeSize)) >= 0;

    private static void WriteAtomic(string path, byte[] bytes)
    {
        var dir = Path.GetDirectoryName(path);
        var temp = Path.Combine(string.IsNullOrEmpty(dir) ? "." : dir, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            throw;
        }
    }

    private static IEnumerable<ContentMatch> SearchFileLiteral(
        string path,
        string query,
        StringComparison comparison,
        out bool truncated,
        CancellationToken token)
    {
        truncated = false;
        List<ContentMatch>? matches = null;
        byte[]? rentedBytes = null;
        char[]? rentedChars = null;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            var fileLen64 = stream.Length;
            if (fileLen64 == 0 || fileLen64 > MaxFileSize) return [];
            var fileLen = (int)fileLen64;

            rentedBytes = ArrayPool<byte>.Shared.Rent(fileLen);
            var totalRead = 0;
            while (totalRead < fileLen)
            {
                var read = stream.Read(rentedBytes, totalRead, fileLen - totalRead);
                if (read == 0) break;
                totalRead += read;
            }
            if (totalRead == 0) return [];

            var rawSpan = rentedBytes.AsSpan(0, totalRead);
            var probeLen = Math.Min(totalRead, BinaryProbeSize);
            if (rawSpan[..probeLen].IndexOf((byte)0) >= 0) return [];

            // Strip UTF-8 BOM if present to match StreamReader behavior.
            if (rawSpan.Length >= 3 && rawSpan[0] == 0xEF && rawSpan[1] == 0xBB && rawSpan[2] == 0xBF)
            {
                rawSpan = rawSpan[3..];
            }

            var maxChars = Encoding.UTF8.GetMaxCharCount(rawSpan.Length);
            rentedChars = ArrayPool<char>.Shared.Rent(maxChars);
            var charCount = Encoding.UTF8.GetChars(rawSpan, rentedChars);
            var textSpan = rentedChars.AsSpan(0, charCount);
            var querySpan = query.AsSpan();

            // Fast whole-file reject: ~98% of files do not contain the literal query and exit with 0 string allocations.
            if (textSpan.IndexOf(querySpan, comparison) < 0)
            {
                return [];
            }

            var pos = 0;
            var lineNumber = 0;
            while (pos < textSpan.Length)
            {
                lineNumber++;
                if ((lineNumber & 0xFF) == 0) token.ThrowIfCancellationRequested();

                var remaining = textSpan[pos..];
                var nl = remaining.IndexOfAny('\n', '\r');
                ReadOnlySpan<char> lineSpan;
                if (nl < 0)
                {
                    lineSpan = remaining;
                    pos = textSpan.Length;
                }
                else
                {
                    lineSpan = remaining[..nl];
                    pos += nl + 1;
                    if (remaining[nl] == '\r' && pos < textSpan.Length && textSpan[pos] == '\n')
                    {
                        pos++;
                    }
                }

                var idx = lineSpan.IndexOf(querySpan, comparison);
                if (idx < 0) continue;

                var previewSpan = lineSpan.Length > MaxLineLength ? lineSpan[..MaxLineLength] : lineSpan;
                (matches ??= []).Add(new ContentMatch(path, lineNumber, idx, new string(previewSpan), query.Length));
                if (matches.Count >= MaxMatchesPerFile)
                {
                    truncated = true;
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Unreadable file: no matches.
        }
        finally
        {
            if (rentedChars is not null) ArrayPool<char>.Shared.Return(rentedChars);
            if (rentedBytes is not null) ArrayPool<byte>.Shared.Return(rentedBytes);
        }
        return matches is null ? [] : matches;
    }

    private static IEnumerable<ContentMatch> SearchFile(string path, Regex matcher, out bool truncated, CancellationToken token)
    {
        truncated = false;
        var matches = new List<ContentMatch>();
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaxFileSize) return matches;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var probeLen = Math.Min(BinaryProbeSize, (int)Math.Min(info.Length, BinaryProbeSize));
            if (probeLen > 0)
            {
                var probe = ArrayPool<byte>.Shared.Rent(probeLen);
                try
                {
                    var read = stream.Read(probe, 0, probeLen);
                    if (Array.IndexOf(probe, (byte)0, 0, read) >= 0) return matches;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(probe);
                }
            }
            stream.Position = 0;
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var number = 0;
            while (reader.ReadLine() is { } line)
            {
                number++;
                if ((number & 0xFF) == 0) token.ThrowIfCancellationRequested();
                Match m;
                try
                {
                    m = matcher.Match(line);
                }
                catch (RegexMatchTimeoutException)
                {
                    continue;
                }
                if (!m.Success) continue;
                var text = line;
                if (text.Length > MaxLineLength) text = text[..MaxLineLength];
                matches.Add(new ContentMatch(path, number, m.Index, text, m.Length));
                if (matches.Count >= MaxMatchesPerFile)
                {
                    truncated = true;
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Unreadable file: no matches.
        }
        return matches;
    }

    /// <summary>Every file and folder below <paramref name="root"/>, breadth-first so shallow matches come early.</summary>
    private static IEnumerable<FileEntry> Walk(string root, CancellationToken token)
    {
        var queue = new Queue<string>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            token.ThrowIfCancellationRequested();
            var directory = queue.Dequeue();
            IEnumerable<(FileEntry Entry, bool Enter)> children;
            try
            {
                // The enumerator's own entry data, not a lookup per entry: a search walks the whole tree on every pause in
                // typing, and on a large repository that lookup was most of the time.
                children = new FileSystemEnumerable<(FileEntry, bool)>(directory, static (ref FileSystemEntry e) =>
                {
                    var name = e.FileName.ToString();
                    var isDirectory = e.IsDirectory;
                    // A link is listed but not entered: it could loop back.
                    var enter = isDirectory && (e.Attributes & FileAttributes.ReparsePoint) == 0;
                    return (new FileEntry(name, e.ToFullPath(), isDirectory, name.StartsWith('.') || e.IsHidden), enter);
                }, Options)
                {
                    ShouldIncludePredicate = static (ref FileSystemEntry e) => !(e.IsDirectory && SkippedDirectories.Contains(e.FileName.ToString())),
                };
            }
            catch (Exception)
            {
                continue;
            }
            using var enumerator = children.GetEnumerator();
            while (true)
            {
                (FileEntry Entry, bool Enter) child;
                try
                {
                    if (!enumerator.MoveNext()) break;
                    child = enumerator.Current;
                }
                catch (Exception)
                {
                    break;
                }
                yield return child.Entry;
                if (child.Enter) queue.Enqueue(child.Entry.FullPath);
            }
        }
    }
}
