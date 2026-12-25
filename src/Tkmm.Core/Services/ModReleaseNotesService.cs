using System.Text.RegularExpressions;

namespace Tkmm.Core.Services;

/// <summary>
/// Extracts and strips "New in this version" release-notes sections from standard Markdown
/// inside Mod.Description and TkModOption.Description without modifying the .tkcl format.
/// Completely decoupled from merge state.
///
/// Supported forms:
///   ## New in this version        / ### What's new in this version   (Markdown heading + following lines)
///   **New in this version:** ...  / New in this version: ...         (inline text and/or following bullet lines)
///   > [!NEW] ...                  / [!NEW] ...                       (GFM/Obsidian callout)
///   <!-- new: ... -->                                                (HTML comment)
/// </summary>
public static partial class ModReleaseNotesService
{
    [GeneratedRegex(@"^\s*#{1,6}\s+(?:new\s+in\s+this\s+version|what['’]?s\s+new(?:\s+in\s+this\s+version)?)\s*:?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^\s*(?:\*\*|__)?(?:new\s+in\s+this\s+version|what['’]?s\s+new(?:\s+in\s+this\s+version)?)(?:\*\*|__)?\s*:\s*(?:\*\*|__)?\s*(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex LabelLineRegex();

    [GeneratedRegex(@"^\s*(?:>\s*)?\[!(?:NEW|CHANGELOG|WHATS[-_\s]?NEW)\]\s*:?\s*(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex CalloutHeaderRegex();

    [GeneratedRegex(@"<!--\s*(?:new|changelog|whats[-_\s]?new)\s*:\s*(.+?)\s*-->", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex AnyHtmlCommentRegex();

    [GeneratedRegex(@"^\s*>\s?(.*)$")]
    private static partial Regex BlockquoteLineRegex();

    [GeneratedRegex(@"^\s*#{1,6}\s+\S")]
    private static partial Regex AnyHeadingRegex();

    [GeneratedRegex(@"^\s*(?:[-*_]\s*){3,}$")]
    private static partial Regex HorizontalRuleRegex();

    [GeneratedRegex(@"^\s*(?:>\s*)?\[![A-Z_-]+\]", RegexOptions.IgnoreCase)]
    private static partial Regex AnyCalloutRegex();

    [GeneratedRegex(@"^\s*(?:[-*•]|\d+\.)\s+")]
    private static partial Regex BulletLineRegex();

    public static bool HasNewInThisVersion(string? markdown)
        => !string.IsNullOrEmpty(ExtractNewInThisVersion(markdown));

    public static string? ExtractNewInThisVersion(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) {
            return null;
        }

        var normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        List<string> sections = [];

        foreach (Match m in HtmlCommentRegex().Matches(normalized)) {
            var cleaned = CleanMultiline(m.Groups[1].Value);
            if (!string.IsNullOrEmpty(cleaned)) {
                sections.Add(cleaned);
            }
        }

        // Strip all HTML comments (including <!-- note: ... --> and already-extracted <!-- new: ... -->)
        // so invisible metadata hints never leak into release-note tooltips.
        var withoutComments = AnyHtmlCommentRegex().Replace(normalized, string.Empty);
        var lines = withoutComments.Split('\n');
        for (int i = 0; i < lines.Length; i++) {
            var line = lines[i];

            if (HeadingRegex().IsMatch(line)) {
                List<string> body = [];
                while (i + 1 < lines.Length) {
                    var next = lines[i + 1];
                    if (AnyHeadingRegex().IsMatch(next) || HorizontalRuleRegex().IsMatch(next) || AnyCalloutRegex().IsMatch(next)) {
                        break;
                    }
                    i++;
                    body.Add(next);
                }

                var cleaned = CleanMultiline(string.Join('\n', body));
                if (!string.IsNullOrEmpty(cleaned)) {
                    sections.Add(cleaned);
                }
                continue;
            }

            var callout = CalloutHeaderRegex().Match(line);
            if (callout.Success) {
                bool isBq = line.TrimStart().StartsWith('>');
                List<string> body = [];
                var first = callout.Groups[1].Value.Trim();
                if (!string.IsNullOrEmpty(first)) {
                    body.Add(first);
                }

                if (isBq) {
                    while (i + 1 < lines.Length) {
                        var next = lines[i + 1];
                        if (AnyCalloutRegex().IsMatch(next)) {
                            break;
                        }
                        var bq = BlockquoteLineRegex().Match(next);
                        if (!bq.Success) {
                            break;
                        }
                        i++;
                        body.Add(bq.Groups[1].Value);
                    }
                }

                var cleaned = CleanMultiline(string.Join('\n', body));
                if (!string.IsNullOrEmpty(cleaned)) {
                    sections.Add(cleaned);
                }
                continue;
            }

            var label = LabelLineRegex().Match(line);
            if (label.Success) {
                List<string> body = [];
                var first = label.Groups[1].Value.Trim();
                if (!string.IsNullOrEmpty(first)) {
                    body.Add(first);
                }

                while (i + 1 < lines.Length) {
                    var next = lines[i + 1];
                    if (string.IsNullOrWhiteSpace(next)
                        || AnyHeadingRegex().IsMatch(next)
                        || HorizontalRuleRegex().IsMatch(next)
                        || AnyCalloutRegex().IsMatch(next)) {
                        break;
                    }
                    if (!BulletLineRegex().IsMatch(next) && body.Count > 0 && !string.IsNullOrEmpty(first)) {
                        break;
                    }
                    i++;
                    body.Add(next);
                }

                var cleaned = CleanMultiline(string.Join('\n', body));
                if (!string.IsNullOrEmpty(cleaned)) {
                    sections.Add(cleaned);
                }
            }
        }

        if (sections.Count == 0) {
            return null;
        }

        return string.Join("\n", sections.Distinct(StringComparer.OrdinalIgnoreCase)).Trim();
    }

    public static string? StripNewInThisVersion(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) {
            return null;
        }

        var normalized = HtmlCommentRegex().Replace(
            markdown.Replace("\r\n", "\n").Replace('\r', '\n'),
            string.Empty);

        var lines = normalized.Split('\n');
        List<string> kept = [];

        for (int i = 0; i < lines.Length; i++) {
            var line = lines[i];

            if (HeadingRegex().IsMatch(line)) {
                while (i + 1 < lines.Length) {
                    var next = lines[i + 1];
                    if (AnyHeadingRegex().IsMatch(next) || HorizontalRuleRegex().IsMatch(next) || AnyCalloutRegex().IsMatch(next)) {
                        break;
                    }
                    i++;
                }
                continue;
            }

            var callout = CalloutHeaderRegex().Match(line);
            if (callout.Success) {
                if (line.TrimStart().StartsWith('>')) {
                    while (i + 1 < lines.Length && !AnyCalloutRegex().IsMatch(lines[i + 1]) && BlockquoteLineRegex().IsMatch(lines[i + 1])) {
                        i++;
                    }
                }
                continue;
            }

            var label = LabelLineRegex().Match(line);
            if (label.Success) {
                var hasInline = !string.IsNullOrWhiteSpace(label.Groups[1].Value);
                while (i + 1 < lines.Length) {
                    var next = lines[i + 1];
                    if (string.IsNullOrWhiteSpace(next)
                        || AnyHeadingRegex().IsMatch(next)
                        || HorizontalRuleRegex().IsMatch(next)
                        || AnyCalloutRegex().IsMatch(next)) {
                        break;
                    }
                    if (!BulletLineRegex().IsMatch(next) && hasInline) {
                        break;
                    }
                    i++;
                }
                continue;
            }

            kept.Add(line);
        }

        var result = string.Join('\n', kept).Trim();
        return string.IsNullOrEmpty(result) ? null : result;
    }

    private static string CleanMultiline(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) {
            return string.Empty;
        }

        List<string> cleanedLines = [];
        foreach (var rawLine in raw.Split('\n')) {
            var s = rawLine.Trim();
            if (s.Length == 0) {
                continue;
            }
            s = s.Replace("**", string.Empty).Replace("__", string.Empty).Replace('`', '\'');
            if (s.StartsWith("- ", StringComparison.Ordinal) || s.StartsWith("* ", StringComparison.Ordinal)) {
                s = "• " + s[2..].Trim();
            }
            cleanedLines.Add(s);
        }

        return string.Join('\n', cleanedLines).Trim();
    }
}
