using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Octopus.Core.Common;

/// <summary>
/// Maps remote host paths (paired Octopus hosts, Cloud hosts, and SSH hosts) to deterministic
/// <c>octopus-file://</c> URIs so StreamMark's <c>ImagePipeline</c> can normalize, deduplicate, and persist them in
/// its two-tier memory + disk cache across desktop and mobile views and across app restarts.
/// </summary>
public static class RemoteMarkdownImageUri
{
    public const string Scheme = "octopus-file";
    private const string UncPrefix = "/__unc__/";

    /// <summary>
    /// Deterministic, DNS-safe, lowercase authority derived from <paramref name="machineId"/> so cache keys survive
    /// restarts and never trip <see cref="Uri"/> host validation regardless of host ID or SSH alias characters.
    /// </summary>
    public static string StableHostKey(string machineId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(machineId ?? ""));
        return "h-" + Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }

    /// <summary>Builds a directory <c>ImageBaseUri</c> for a remote folder on <paramref name="machineId"/>.</summary>
    public static string? BuildBaseUri(string machineId, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(machineId) || string.IsNullOrWhiteSpace(baseDirectory)) return null;
        var uri = BuildHostUri(machineId, baseDirectory);
        return uri is null ? null : uri.EndsWith('/') ? uri : uri + "/";
    }

    /// <summary>Builds an absolute <c>octopus-file://</c> URI for a remote path on <paramref name="machineId"/>.</summary>
    public static string? BuildHostUri(string machineId, string hostPath)
    {
        if (string.IsNullOrWhiteSpace(machineId) || string.IsNullOrWhiteSpace(hostPath)) return null;
        var trimmed = hostPath.Trim();
        var hostKey = StableHostKey(machineId);
        var encodedPath = EncodeHostPath(trimmed);
        return encodedPath is null ? null : $"{Scheme}://{hostKey}{encodedPath}";
    }

    /// <summary>Parses an <c>octopus-file://</c> URI back into its <paramref name="hostKey"/> and remote path.</summary>
    public static bool TryParseHostPath(Uri uri, out string hostKey, out string hostPath)
    {
        hostKey = "";
        hostPath = "";
        if (!string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase)) return false;
        hostKey = uri.IdnHost.ToLowerInvariant();
        if (hostKey.Length == 0) return false;

        var rawPath = uri.AbsolutePath;
        if (string.IsNullOrEmpty(rawPath) || rawPath == "/") return false;

        if (rawPath.StartsWith(UncPrefix, StringComparison.Ordinal))
        {
            var uncParts = UnescapeSegments(rawPath[UncPrefix.Length..]);
            if (uncParts.Count < 2) return false;
            hostPath = @"\\" + string.Join('\\', uncParts);
            return true;
        }

        var parts = UnescapeSegments(rawPath);
        if (parts.Count == 0) return false;

        if (parts[0] == "~")
        {
            hostPath = parts.Count == 1 ? "~" : "~/" + string.Join('/', parts.Skip(1));
            return true;
        }

        if (parts[0].Length == 2 && char.IsAsciiLetter(parts[0][0]) && parts[0][1] == ':')
        {
            hostPath = parts.Count == 1 ? parts[0] + @"\" : parts[0] + @"\" + string.Join('\\', parts.Skip(1));
            return true;
        }

        hostPath = "/" + string.Join('/', parts);
        return true;
    }

    /// <summary>Resolves a relative or absolute Markdown image target on a remote host against <paramref name="baseDirectory"/>.</summary>
    public static string? ResolveRemotePath(string? rawTarget, string? baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(rawTarget)) return null;
        var target = rawTarget.Trim();
        if (target.Length == 0 || target[0] == '#') return null;
        if (target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || target.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (target.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(target, UriKind.Absolute, out var uri) || !uri.IsFile) return null;
            if (uri.Host.Length > 0 && !string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)) return null;
            var local = StripLineSuffix(uri.LocalPath);
            return local.Length == 0 ? null : NormalizeHostPath(local, preferWindows: IsWindowsPath(local) || IsWindowsPath(baseDirectory));
        }

        if (!IsDrivePath(target) && HasNonPathScheme(target)) return null;

        var cleaned = Unescape(StripLocationSuffix(target)).Trim();
        if (cleaned.Length == 0) return null;

        var isWindows = IsWindowsPath(cleaned) || IsWindowsPath(baseDirectory);
        if (IsAbsoluteHostPath(cleaned))
        {
            return NormalizeHostPath(cleaned, preferWindows: isWindows);
        }

        if (string.IsNullOrWhiteSpace(baseDirectory)) return null;
        var sep = isWindows ? '\\' : '/';
        var combined = baseDirectory.TrimEnd('/', '\\') + sep + cleaned;
        return NormalizeHostPath(combined, preferWindows: isWindows);
    }

    /// <summary>Returns the parent directory of a remote POSIX or Windows path.</summary>
    public static string? ParentDirectoryOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.TrimEnd('/', '\\');
        var cut = trimmed.LastIndexOfAny(['/', '\\']);
        if (cut < 0) return null;
        if (cut == 0) return trimmed[..1];
        return trimmed[..cut];
    }

    /// <summary>
    /// Rewrites remote-host absolute image targets (<c>/abs/path</c>, <c>~/path</c>, <c>file:///path</c>,
    /// <c>C:\path</c>) and Windows-backslash relative image targets outside code blocks into <c>octopus-file://</c>
    /// (or forward-slash relative) URLs so StreamMark fetches them through the remote image fetcher instead of
    /// treating them as local machine <c>file:</c> paths. Web URLs (<c>http(s)://</c>), <c>data:</c> URIs, and
    /// standard relative paths pass through unchanged.
    /// </summary>
    public static string RewriteHostImageTargets(string markdown, string machineId, string? baseDirectory)
    {
        if (string.IsNullOrEmpty(markdown) || string.IsNullOrWhiteSpace(machineId)) return markdown;
        if (!markdown.Contains("![", StringComparison.Ordinal)
            && !markdown.Contains("<img", StringComparison.OrdinalIgnoreCase))
        {
            return markdown;
        }

        var sb = new StringBuilder(markdown.Length + 32);
        var changed = false;

        var i = 0;
        var atLineStart = true;
        string? activeFence = null;
        var inlineCodeTicks = 0;

        while (i < markdown.Length)
        {
            var ch = markdown[i];

            if (atLineStart && inlineCodeTicks == 0)
            {
                var lineStart = i;
                var ws = i;
                while (ws < markdown.Length && (markdown[ws] == ' ' || markdown[ws] == '\t')) ws++;
                if (ws - lineStart <= 3 && ws + 2 < markdown.Length && (markdown[ws] == '`' || markdown[ws] == '~'))
                {
                    var fenceChar = markdown[ws];
                    var fenceLen = 0;
                    while (ws + fenceLen < markdown.Length && markdown[ws + fenceLen] == fenceChar) fenceLen++;
                    if (fenceLen >= 3)
                    {
                        var lineEnd = markdown.IndexOf('\n', ws + fenceLen);
                        var sliceEnd = lineEnd < 0 ? markdown.Length : lineEnd + 1;
                        if (activeFence is null)
                        {
                            activeFence = new string(fenceChar, fenceLen);
                        }
                        else if (activeFence[0] == fenceChar && fenceLen >= activeFence.Length
                            && markdown.AsSpan(ws + fenceLen, (lineEnd < 0 ? markdown.Length : lineEnd) - (ws + fenceLen)).Trim().Length == 0)
                        {
                            activeFence = null;
                        }
                        sb.Append(markdown, lineStart, sliceEnd - lineStart);
                        i = sliceEnd;
                        atLineStart = true;
                        continue;
                    }
                }
            }

            if (activeFence is not null)
            {
                sb.Append(ch);
                atLineStart = ch == '\n';
                i++;
                continue;
            }

            if (ch == '`')
            {
                var ticks = 0;
                while (i + ticks < markdown.Length && markdown[i + ticks] == '`') ticks++;
                if (inlineCodeTicks == 0) inlineCodeTicks = ticks;
                else if (inlineCodeTicks == ticks) inlineCodeTicks = 0;
                sb.Append(markdown, i, ticks);
                i += ticks;
                atLineStart = false;
                continue;
            }

            if (inlineCodeTicks > 0)
            {
                sb.Append(ch);
                atLineStart = ch == '\n';
                i++;
                continue;
            }

            if (ch == '!' && i + 1 < markdown.Length && markdown[i + 1] == '['
                && TryRewriteMarkdownImage(markdown, i, machineId, baseDirectory, out var replacement, out var nextIdx))
            {
                sb.Append(replacement);
                changed = true;
                i = nextIdx;
                atLineStart = false;
                continue;
            }

            if (ch == '<' && i + 4 < markdown.Length
                && (markdown[i + 1] == 'i' || markdown[i + 1] == 'I')
                && (markdown[i + 2] == 'm' || markdown[i + 2] == 'M')
                && (markdown[i + 3] == 'g' || markdown[i + 3] == 'G')
                && (char.IsWhiteSpace(markdown[i + 4]) || markdown[i + 4] == '/')
                && TryRewriteHtmlImgTag(markdown, i, machineId, baseDirectory, out var imgReplacement, out var imgNextIdx))
            {
                sb.Append(imgReplacement);
                changed = true;
                i = imgNextIdx;
                atLineStart = false;
                continue;
            }

            sb.Append(ch);
            atLineStart = ch == '\n';
            i++;
        }

        return changed ? sb.ToString() : markdown;
    }

    /// <summary>Formats a byte count concisely for cache UI (<c>0 B</c>, <c>18.4 KB</c>, <c>12.5 MB</c>, <c>1.2 GB</c>).</summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        return bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024L * 1024 => $"{(bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture)} KB",
            < 1024L * 1024 * 1024 => $"{(bytes / (1024.0 * 1024)).ToString("0.#", CultureInfo.InvariantCulture)} MB",
            _ => $"{(bytes / (1024.0 * 1024 * 1024)).ToString("0.##", CultureInfo.InvariantCulture)} GB",
        };
    }

    /// <summary>Sniffs an HTTP content type from image header bytes or file extension.</summary>
    public static string? GuessContentType(ReadOnlySpan<byte> h, string path)
    {
        if (h.Length >= 8 && h[0] == 0x89 && h[1] == 'P' && h[2] == 'N' && h[3] == 'G' && h[4] == 0x0D && h[5] == 0x0A && h[6] == 0x1A && h[7] == 0x0A) return "image/png";
        if (h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF) return "image/jpeg";
        if (h.Length >= 6 && h[0] == 'G' && h[1] == 'I' && h[2] == 'F' && h[3] == '8' && (h[4] == '7' || h[4] == '9') && h[5] == 'a') return "image/gif";
        if (h.Length >= 12 && h[0] == 'R' && h[1] == 'I' && h[2] == 'F' && h[3] == 'F' && h[8] == 'W' && h[9] == 'E' && h[10] == 'B' && h[11] == 'P') return "image/webp";
        if (h.Length >= 2 && h[0] == 'B' && h[1] == 'M') return "image/bmp";
        if (h.Length >= 6 && h[0] == 0 && h[1] == 0 && h[2] == 1 && h[3] == 0 && h[5] == 0 && h[4] is >= 1 and <= 64) return "image/x-icon";

        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".svg" => "image/svg+xml",
            ".png" or ".apng" => "image/png",
            ".jpg" or ".jpeg" or ".jpe" or ".jfif" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".ico" => "image/x-icon",
            _ => null,
        };
    }

    private static bool TryRewriteMarkdownImage(
        string text,
        int start,
        string machineId,
        string? baseDir,
        out string replacement,
        out int nextIndex)
    {
        replacement = "";
        nextIndex = start;

        var closeBracket = -1;
        for (var j = start + 2; j < text.Length; j++)
        {
            if (text[j] == '\\' && j + 1 < text.Length) { j++; continue; }
            if (text[j] == '\n') return false;
            if (text[j] == ']') { closeBracket = j; break; }
        }
        if (closeBracket < 0 || closeBracket + 1 >= text.Length || text[closeBracket + 1] != '(') return false;

        var destStart = closeBracket + 2;
        while (destStart < text.Length && text[destStart] is ' ' or '\t') destStart++;
        if (destStart >= text.Length) return false;

        int urlStart;
        int urlEnd;
        int afterUrl;
        var angleWrapped = text[destStart] == '<';
        if (angleWrapped)
        {
            urlStart = destStart + 1;
            var closeAngle = text.IndexOf('>', urlStart);
            if (closeAngle < 0) return false;
            urlEnd = closeAngle;
            afterUrl = closeAngle + 1;
        }
        else
        {
            urlStart = destStart;
            var depth = 0;
            var j = urlStart;
            while (j < text.Length)
            {
                var c = text[j];
                if (c == '\\' && j + 1 < text.Length) { j += 2; continue; }
                if (c == '(') { depth++; j++; continue; }
                if (c == ')')
                {
                    if (depth == 0) break;
                    depth--;
                    j++;
                    continue;
                }
                if (char.IsWhiteSpace(c)) break;
                j++;
            }
            urlEnd = j;
            afterUrl = j;
        }

        var closeParen = -1;
        for (var j = afterUrl; j < text.Length; j++)
        {
            if (text[j] == '\n') return false;
            if (text[j] == ')') { closeParen = j; break; }
        }
        if (closeParen < 0 || urlEnd <= urlStart) return false;

        var rawUrl = text[urlStart..urlEnd].Trim();
        var rewritten = RewriteImageDestination(rawUrl, machineId, baseDir);
        if (rewritten is null) return false;

        var destSliceEnd = angleWrapped ? afterUrl : urlEnd;
        replacement = string.Concat(
            text.AsSpan(start, destStart - start),
            rewritten,
            text.AsSpan(destSliceEnd, closeParen - destSliceEnd + 1));
        nextIndex = closeParen + 1;
        return true;
    }

    private static bool TryRewriteHtmlImgTag(
        string text,
        int start,
        string machineId,
        string? baseDir,
        out string replacement,
        out int nextIndex)
    {
        replacement = "";
        nextIndex = start;

        var closeAngle = text.IndexOf('>', start + 4);
        if (closeAngle < 0) return false;

        var tag = text[start..(closeAngle + 1)];
        if (!FindSrcAttributeValue(tag, out var valStart, out var valLen) || valLen <= 0) return false;

        var rawUrl = tag.Substring(valStart, valLen).Trim();
        var rewritten = RewriteImageDestination(rawUrl, machineId, baseDir);
        if (rewritten is null) return false;

        replacement = string.Concat(tag.AsSpan(0, valStart), rewritten, tag.AsSpan(valStart + valLen));
        nextIndex = closeAngle + 1;
        return true;
    }

    private static bool FindSrcAttributeValue(string tag, out int valueStart, out int valueLength)
    {
        valueStart = 0;
        valueLength = 0;
        var i = 4;
        while (i < tag.Length)
        {
            while (i < tag.Length && char.IsWhiteSpace(tag[i])) i++;
            var attrStart = i;
            while (i < tag.Length && (char.IsLetterOrDigit(tag[i]) || tag[i] is '-' or '_')) i++;
            var attrName = tag.AsSpan(attrStart, i - attrStart);
            while (i < tag.Length && char.IsWhiteSpace(tag[i])) i++;
            if (i >= tag.Length || tag[i] != '=')
            {
                if (i == attrStart) i++;
                continue;
            }
            i++;
            while (i < tag.Length && char.IsWhiteSpace(tag[i])) i++;
            if (i >= tag.Length) return false;

            int vStart;
            int vEnd;
            if (tag[i] is '"' or '\'')
            {
                var quote = tag[i++];
                vStart = i;
                var close = tag.IndexOf(quote, vStart);
                if (close < 0) return false;
                vEnd = close;
                i = close + 1;
            }
            else
            {
                vStart = i;
                while (i < tag.Length && !char.IsWhiteSpace(tag[i]) && tag[i] is not ('>' or '/')) i++;
                vEnd = i;
            }

            if (attrName.Equals("src", StringComparison.OrdinalIgnoreCase))
            {
                valueStart = vStart;
                valueLength = vEnd - vStart;
                return true;
            }
        }
        return false;
    }

    private static string? RewriteImageDestination(string rawUrl, string machineId, string? baseDir)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        if (rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || rawUrl.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || rawUrl.StartsWith(Scheme + "://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var isFileUrl = rawUrl.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
        var isAbsolute = isFileUrl || IsAbsoluteHostPath(rawUrl);
        if (isAbsolute)
        {
            var resolved = ResolveRemotePath(rawUrl, baseDir);
            return resolved is null ? null : BuildHostUri(machineId, resolved);
        }

        if (rawUrl.Contains('\\'))
        {
            return rawUrl.Replace('\\', '/');
        }

        return null;
    }

    private static string? EncodeHostPath(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var segments = path[2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            return segments.Length < 2 ? null : UncPrefix + string.Join('/', segments.Select(Uri.EscapeDataString));
        }

        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal) || path == "~")
        {
            var rest = path.Length <= 2 ? [] : path[2..].Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            return rest.Length == 0 ? "/~" : "/~/" + string.Join('/', rest.Select(Uri.EscapeDataString));
        }

        if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
        {
            var drive = path[..2];
            var rest = path.Length <= 2 ? [] : path[2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            return rest.Length == 0 ? $"/{drive}" : $"/{drive}/" + string.Join('/', rest.Select(Uri.EscapeDataString));
        }

        var parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        return "/" + string.Join('/', parts.Select(Uri.EscapeDataString));
    }

    private static List<string> UnescapeSegments(string path)
    {
        var list = new List<string>();
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            list.Add(Unescape(part));
        }
        return list;
    }

    private static string StripLocationSuffix(string path)
    {
        var cut = path.IndexOfAny(['?', '#']);
        var withoutFragment = cut >= 0 ? path[..cut] : path;
        return StripLineSuffix(withoutFragment);
    }

    private static string StripLineSuffix(string path)
    {
        var end = path.Length;
        for (var pass = 0; pass < 2; pass++)
        {
            var colon = path.LastIndexOf(':', end - 1);
            if (colon <= 1 || colon == end - 1) break;
            var allDigits = true;
            for (var i = colon + 1; i < end; i++)
            {
                if (!char.IsAsciiDigit(path[i])) { allDigits = false; break; }
            }
            if (!allDigits) break;
            end = colon;
        }
        return path[..end];
    }

    private static bool IsDrivePath(string value) =>
        value.Length > 2 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '\\' or '/';

    private static bool IsWindowsPath(string? value) =>
        !string.IsNullOrEmpty(value) && (IsDrivePath(value) || value.StartsWith(@"\\", StringComparison.Ordinal));

    private static bool IsAbsoluteHostPath(string value) =>
        value.StartsWith('/') || value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal)
        || IsDrivePath(value) || value.StartsWith(@"\\", StringComparison.Ordinal);

    private static bool HasNonPathScheme(string url)
    {
        var colon = url.IndexOf(':');
        if (colon < 0) return false;
        var slash = url.IndexOfAny(['/', '\\', '?', '#']);
        if (slash >= 0 && colon > slash) return false;
        var before = url[..colon];
        var afterIsLine = colon + 1 < url.Length && char.IsAsciiDigit(url[colon + 1]);
        return !(afterIsLine && before.Contains('.'));
    }

    private static string NormalizeHostPath(string path, bool preferWindows)
    {
        var sep = preferWindows ? '\\' : '/';
        var normalized = path.Replace(preferWindows ? '/' : '\\', sep);

        string prefix;
        string rest;
        if (preferWindows && normalized.Length >= 3 && char.IsAsciiLetter(normalized[0]) && normalized[1] == ':' && normalized[2] == '\\')
        {
            prefix = normalized[..3];
            rest = normalized[3..];
        }
        else if (preferWindows && normalized.StartsWith(@"\\", StringComparison.Ordinal))
        {
            prefix = @"\\";
            rest = normalized[2..];
        }
        else if (normalized.StartsWith("~/", StringComparison.Ordinal) || normalized.StartsWith("~\\", StringComparison.Ordinal))
        {
            prefix = "~" + sep;
            rest = normalized[2..];
        }
        else if (normalized.StartsWith(sep))
        {
            prefix = sep.ToString();
            rest = normalized[1..];
        }
        else
        {
            prefix = "";
            rest = normalized;
        }

        var parts = new List<string>();
        foreach (var part in rest.Split(sep, StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0 && parts[^1] != "..") parts.RemoveAt(parts.Count - 1);
                else if (prefix.Length == 0) parts.Add("..");
                continue;
            }
            parts.Add(part);
        }
        return prefix + string.Join(sep, parts);
    }

    private static string Unescape(string path)
    {
        try { return Uri.UnescapeDataString(path); }
        catch (UriFormatException) { return path; }
    }
}
