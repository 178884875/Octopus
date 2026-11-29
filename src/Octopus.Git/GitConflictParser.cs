namespace Octopus.Git;

public enum GitConflictChoice
{
    Ours,
    Theirs,
    Both,
}

public sealed record GitConflictHunk(
    int Index,
    int StartLine,
    int EndLine,
    string OursLabel,
    string TheirsLabel,
    string OursText,
    string? BaseText,
    string TheirsText);

/// <summary>Parses and resolves standard Git conflict markers (<c>&lt;&lt;&lt;&lt;&lt;&lt;&lt;</c> / <c>=======</c> / <c>&gt;&gt;&gt;&gt;&gt;&gt;&gt;</c>, including diff3 <c>|||||||</c>).</summary>
public static class GitConflictParser
{
    private const string StartMarker = "<<<<<<<";
    private const string BaseMarker = "|||||||";
    private const string MidMarker = "=======";
    private const string EndMarker = ">>>>>>>";

    public static bool HasConflictMarkers(string text) => Parse(text).Count > 0;

    public static IReadOnlyList<GitConflictHunk> Parse(string text)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');
        var hunks = new List<GitConflictHunk>();

        var i = 0;
        while (i < lines.Length)
        {
            if (!lines[i].StartsWith(StartMarker, StringComparison.Ordinal))
            {
                i++;
                continue;
            }

            var startLine = i;
            var oursLabel = lines[i].Length > StartMarker.Length ? lines[i][StartMarker.Length..].Trim() : "HEAD";
            var ours = new List<string>();
            List<string>? baseLines = null;
            var theirs = new List<string>();
            var section = 0; // 0 = ours, 1 = base, 2 = theirs
            var endLine = -1;
            var theirsLabel = "";

            for (var j = i + 1; j < lines.Length; j++)
            {
                var line = lines[j];
                if (section == 0 && line.StartsWith(BaseMarker, StringComparison.Ordinal))
                {
                    section = 1;
                    baseLines = [];
                    continue;
                }
                if (section is 0 or 1 && line.StartsWith(MidMarker, StringComparison.Ordinal))
                {
                    section = 2;
                    continue;
                }
                if (section == 2 && line.StartsWith(EndMarker, StringComparison.Ordinal))
                {
                    endLine = j;
                    theirsLabel = line.Length > EndMarker.Length ? line[EndMarker.Length..].Trim() : "incoming";
                    break;
                }

                if (section == 0) ours.Add(line);
                else if (section == 1) baseLines!.Add(line);
                else theirs.Add(line);
            }

            if (endLine < 0) break;

            hunks.Add(new GitConflictHunk(
                Index: hunks.Count,
                StartLine: startLine + 1,
                EndLine: endLine + 1,
                OursLabel: oursLabel,
                TheirsLabel: theirsLabel,
                OursText: string.Join('\n', ours),
                BaseText: baseLines is null ? null : string.Join('\n', baseLines),
                TheirsText: string.Join('\n', theirs)));
            i = endLine + 1;
        }

        return hunks;
    }

    /// <summary>Resolves one conflict hunk by zero-based index and returns the updated document text.</summary>
    public static string ResolveHunk(string text, int hunkIndex, GitConflictChoice choice)
    {
        var hunks = Parse(text);
        if (hunkIndex < 0 || hunkIndex >= hunks.Count) return text;
        var target = hunks[hunkIndex];

        var usesCrLf = text.Contains("\r\n", StringComparison.Ordinal);
        var newline = usesCrLf ? "\r\n" : "\n";
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');

        var output = new List<string>(lines.Length);
        for (var i = 0; i < lines.Length; i++)
        {
            if (i == target.StartLine - 1)
            {
                AppendChoice(output, target, choice);
                i = target.EndLine - 1;
            }
            else
            {
                output.Add(lines[i]);
            }
        }
        return string.Join(newline, output);
    }

    /// <summary>Resolves every conflict hunk in <paramref name="text"/> with <paramref name="choice"/>.</summary>
    public static string ResolveAll(string text, GitConflictChoice choice)
    {
        var hunks = Parse(text);
        if (hunks.Count == 0) return text;

        var usesCrLf = text.Contains("\r\n", StringComparison.Ordinal);
        var newline = usesCrLf ? "\r\n" : "\n";
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');

        var output = new List<string>(lines.Length);
        var hunkIdx = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            if (hunkIdx < hunks.Count && i == hunks[hunkIdx].StartLine - 1)
            {
                AppendChoice(output, hunks[hunkIdx], choice);
                i = hunks[hunkIdx].EndLine - 1;
                hunkIdx++;
            }
            else
            {
                output.Add(lines[i]);
            }
        }
        return string.Join(newline, output);
    }

    private static void AppendChoice(List<string> output, GitConflictHunk hunk, GitConflictChoice choice)
    {
        switch (choice)
        {
            case GitConflictChoice.Ours:
                if (hunk.OursText.Length > 0) output.AddRange(hunk.OursText.Split('\n'));
                break;
            case GitConflictChoice.Theirs:
                if (hunk.TheirsText.Length > 0) output.AddRange(hunk.TheirsText.Split('\n'));
                break;
            case GitConflictChoice.Both:
                if (hunk.OursText.Length > 0) output.AddRange(hunk.OursText.Split('\n'));
                if (hunk.TheirsText.Length > 0) output.AddRange(hunk.TheirsText.Split('\n'));
                break;
        }
    }
}
