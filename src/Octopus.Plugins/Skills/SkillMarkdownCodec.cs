using System.Text;

namespace Octopus.Plugins.Skills;

public sealed record SkillMarkdownDocument(
    string Name,
    string Description,
    string Version,
    string Source,
    string Body);

/// <summary>
/// Dependency-free, NativeAOT-safe YAML frontmatter parser and writer for <c>SKILL.md</c> files.
/// </summary>
public static class SkillMarkdownCodec
{
    public static SkillMarkdownDocument Parse(string content, string fallbackName = "untitled-skill")
    {
        var normalized = (content ?? "").Replace("\r\n", "\n").Replace('\r', '\n');
        var name = fallbackName;
        var description = "";
        var version = "1.0.0";
        var source = "local";
        var body = normalized;

        if (normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            var closingIndex = normalized.IndexOf("\n---", 4, StringComparison.Ordinal);
            if (closingIndex > 0)
            {
                var frontmatter = normalized[4..closingIndex];
                var afterClosing = closingIndex + 4;
                if (afterClosing < normalized.Length && normalized[afterClosing] == '\n') afterClosing++;
                body = normalized[afterClosing..].TrimStart('\n');

                foreach (var rawLine in frontmatter.Split('\n'))
                {
                    var line = rawLine.Trim();
                    if (line.Length == 0 || line.StartsWith('#')) continue;
                    var colon = line.IndexOf(':');
                    if (colon <= 0) continue;
                    var key = line[..colon].Trim().ToLowerInvariant();
                    var value = Unquote(line[(colon + 1)..].Trim());
                    switch (key)
                    {
                        case "name" when value.Length > 0:
                            name = value;
                            break;
                        case "description":
                            description = value;
                            break;
                        case "version" when value.Length > 0:
                            version = value;
                            break;
                        case "source" when value.Length > 0:
                            source = value;
                            break;
                    }
                }
            }
        }

        return new SkillMarkdownDocument(name, description, version, source, body.TrimEnd());
    }

    public static string Format(SkillMarkdownDocument doc)
    {
        var sb = new StringBuilder();
        sb.AppendLine("---");
        sb.Append("name: ").AppendLine(QuoteIfNeeded(doc.Name.Trim()));
        sb.Append("description: ").AppendLine(QuoteIfNeeded((doc.Description ?? "").Trim()));
        if (!string.IsNullOrWhiteSpace(doc.Version))
        {
            sb.Append("version: ").AppendLine(QuoteIfNeeded(doc.Version.Trim()));
        }
        if (!string.IsNullOrWhiteSpace(doc.Source))
        {
            sb.Append("source: ").AppendLine(QuoteIfNeeded(doc.Source.Trim()));
        }
        sb.AppendLine("---");
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(doc.Body))
        {
            sb.AppendLine(doc.Body.Replace("\r\n", "\n").TrimEnd());
        }
        return sb.ToString();
    }

    public static string NormalizeSlug(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return "";
        var sb = new StringBuilder(rawName.Length);
        var lastDash = false;
        foreach (var ch in rawName.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if ((ch is '-' or '_' or ' ' or '.') && sb.Length > 0 && !lastDash)
            {
                sb.Append('-');
                lastDash = true;
            }
        }
        var slug = sb.ToString().Trim('-');
        return slug is "" or "." or ".." ? "" : slug;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 &&
            ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
        {
            return value[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal);
        }
        return value;
    }

    private static string QuoteIfNeeded(string value)
    {
        if (value.Length == 0) return "\"\"";
        if (value.Contains(':') || value.Contains('#') || value.Contains('"') || value.Contains('\n') || value.StartsWith('-'))
        {
            return "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal) + "\"";
        }
        return value;
    }
}
