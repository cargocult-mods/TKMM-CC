using System.Text;
using System.Text.RegularExpressions;
using TkSharp.Core.Models;

namespace Tkmm.Core.Services;

public sealed record OptionWarningStatus(
    Ulid OptionId,
    bool HasWarning,
    bool IsChecked,
    IReadOnlyList<string> Warnings,
    string TooltipText);

public sealed record ModWarningStatus(
    Ulid ModId,
    bool HasWarning,
    bool IsActive,
    string TooltipText);

/// <summary>
/// Extracts author/builder warning notices from standard Markdown callouts or inline tags
/// inside Mod.Description and TkModOption.Description without modifying the .tkcl format.
/// Supported forms:
///   > [!WARNING] ...        / > [!CAUTION] ...     (single- or multi-line GFM/Obsidian callouts)
///   [!WARNING] ...          / [!CAUTION] ... / [!RISK] ...
///   <!-- warning: ... -->   / <!-- caution: ... -->
/// </summary>
public static partial class ModWarningService
{
    [GeneratedRegex(@"^\s*(?:>\s*)?\[!(?:WARNING|CAUTION|RISK|CRASH[-_\s]?RISK)\]\s*:?\s*(.*)$", RegexOptions.IgnoreCase)]
    private static partial Regex CalloutHeaderRegex();

    [GeneratedRegex(@"<!--\s*(?:warning|caution|risk)\s*:\s*(.+?)\s*-->", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlCommentWarningRegex();

    [GeneratedRegex(@"^\s*>\s?(.*)$")]
    private static partial Regex BlockquoteLineRegex();

    [GeneratedRegex(@"^\s*\[[^\]]+\]\s*")]
    private static partial Regex LeadingSlotTagRegex();

    [GeneratedRegex(@"\s*\(v\d+(?:\.\d+)*[a-z]?\)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingVersionTagRegex();

    [GeneratedRegex(@"(?:\s|^)Source:\s+[^\r\n]+?\.(?:zip|tkcl|7z|rar)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingSourceZipRegex();

    public static IReadOnlyList<string> ExtractWarnings(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) {
            return [];
        }

        List<string> results = [];
        var normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');

        foreach (Match m in HtmlCommentWarningRegex().Matches(normalized)) {
            var cleaned = CleanWarningText(m.Groups[1].Value);
            if (!string.IsNullOrEmpty(cleaned) && !results.Contains(cleaned, StringComparer.OrdinalIgnoreCase)) {
                results.Add(cleaned);
            }
        }

        var lines = normalized.Split('\n');
        for (int i = 0; i < lines.Length; i++) {
            var line = lines[i];
            var headerMatch = CalloutHeaderRegex().Match(line);
            if (!headerMatch.Success) {
                continue;
            }

            bool isBlockquote = line.TrimStart().StartsWith('>');
            List<string> parts = [];
            var firstRest = headerMatch.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(firstRest)) {
                parts.Add(firstRest);
            }

            if (isBlockquote) {
                while (i + 1 < lines.Length) {
                    var nextLine = lines[i + 1];
                    if (CalloutHeaderRegex().IsMatch(nextLine)) {
                        break;
                    }
                    var bqMatch = BlockquoteLineRegex().Match(nextLine);
                    if (!bqMatch.Success) {
                        break;
                    }
                    i++;
                    var bodyLine = bqMatch.Groups[1].Value.Trim();
                    if (!string.IsNullOrEmpty(bodyLine)) {
                        parts.Add(bodyLine);
                    }
                }
            }

            var combined = CleanWarningText(string.Join(" ", parts));
            if (string.IsNullOrEmpty(combined)) {
                combined = "Check mod notes for warnings or crash risks.";
            }

            if (!results.Contains(combined, StringComparer.OrdinalIgnoreCase)) {
                results.Add(combined);
            }
        }

        return results;
    }

    /// <summary>
    /// Strips raw [!WARNING]/[!CAUTION]/[!RISK] callouts, HTML warning comments, and trailing
    /// "Source: foo.zip" boilerplate so option row hover tooltips stay clean and non-repetitive.
    /// </summary>
    public static string? StripWarningAndSourceBoilerplate(string? description)
    {
        if (string.IsNullOrWhiteSpace(description)) {
            return null;
        }

        var normalized = HtmlCommentWarningRegex().Replace(
            description.Replace("\r\n", "\n").Replace('\r', '\n'),
            string.Empty);

        var lines = normalized.Split('\n');
        List<string> kept = [];

        for (int i = 0; i < lines.Length; i++) {
            var line = lines[i];
            if (CalloutHeaderRegex().IsMatch(line)) {
                bool isBlockquote = line.TrimStart().StartsWith('>');
                if (isBlockquote) {
                    while (i + 1 < lines.Length && !CalloutHeaderRegex().IsMatch(lines[i + 1]) && BlockquoteLineRegex().IsMatch(lines[i + 1])) {
                        i++;
                    }
                }
                continue;
            }

            var trimmed = TrailingSourceZipRegex().Replace(line, string.Empty).Trim();
            if (!string.IsNullOrEmpty(trimmed)) {
                kept.Add(trimmed);
            }
        }

        var result = string.Join("\n", kept).Trim();
        return string.IsNullOrEmpty(result) ? null : result;
    }

    /// <summary>
    /// Decides whether the "Only Unmerged" bulk action should enable an option.
    /// Skips default-off options carrying a warning (e.g. known-bad/on-hold modules)
    /// so one click never silently re-enables broken modules.
    /// </summary>
    public static bool ShouldSelectForOnlyUnmerged(TkModOption option, bool isPending)
    {
        if (!isPending) {
            return false;
        }

        if (!option.IsDefaultSelected && ExtractWarnings(option.Description).Count > 0) {
            return false;
        }

        return true;
    }

    public static OptionWarningStatus GetOptionWarning(TkProfileMod? profileMod, TkModOption option)
    {
        var warnings = ExtractWarnings(option.Description);
        bool isChecked = IsOptionSelected(profileMod, option);

        if (warnings.Count == 0) {
            return new OptionWarningStatus(option.Id, HasWarning: false, IsChecked: isChecked, warnings, string.Empty);
        }

        string tooltip;
        if (warnings.Count == 1) {
            tooltip = isChecked ? warnings[0] : $"{warnings[0]} (unchecked)";
        }
        else {
            var sb = new StringBuilder();
            for (int i = 0; i < warnings.Count; i++) {
                if (i > 0) sb.Append('\n');
                sb.Append("• ").Append(warnings[i]);
            }
            if (!isChecked) {
                sb.Append(" (unchecked)");
            }
            tooltip = sb.ToString();
        }

        return new OptionWarningStatus(option.Id, HasWarning: true, IsChecked: isChecked, warnings, tooltip);
    }

    /// <summary>
    /// Computes mod-level warning status. Only mod-level warnings and warnings on CHECKED
    /// submodules cascade up to the parent mod row (turning a risky submodule off clears
    /// the parent's red badge).
    /// </summary>
    public static ModWarningStatus GetModWarning(TkProfileMod profileMod)
    {
        var mod = profileMod.Mod;
        var modWarnings = ExtractWarnings(mod.Description);

        List<(string OptionName, IReadOnlyList<string> Warnings)> activeOptWarnings = [];

        foreach (var group in mod.OptionGroups) {
            foreach (var opt in group.Options) {
                if (!IsOptionSelected(profileMod, opt)) {
                    continue;
                }

                var optWarnings = ExtractWarnings(opt.Description);
                if (optWarnings.Count > 0) {
                    activeOptWarnings.Add((opt.Name, optWarnings));
                }
            }
        }

        if (modWarnings.Count == 0 && activeOptWarnings.Count == 0) {
            return new ModWarningStatus(mod.Id, HasWarning: false, IsActive: false, string.Empty);
        }

        bool isActive = profileMod.IsEnabled;
        List<string> items = [];

        foreach (var w in modWarnings) {
            items.Add(w);
        }

        foreach (var (name, warns) in activeOptWarnings) {
            var shortName = ShortenOptionName(name);
            foreach (var w in warns) {
                items.Add(string.IsNullOrEmpty(shortName) ? w : $"{shortName}: {w}");
            }
        }

        string tooltip = items.Count == 1
            ? (isActive ? items[0] : $"{items[0]} (mod unchecked)")
            : string.Join("\n", items.Select(static x => $"• {x}")) + (isActive ? string.Empty : "\n(mod unchecked)");

        return new ModWarningStatus(mod.Id, HasWarning: true, IsActive: isActive, tooltip);
    }

    private static string ShortenOptionName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) {
            return string.Empty;
        }

        var s = LeadingSlotTagRegex().Replace(name.Trim(), string.Empty);
        s = TrailingVersionTagRegex().Replace(s, string.Empty);
        return s.Trim();
    }

    private static bool IsOptionSelected(TkProfileMod? profileMod, TkModOption option)
    {
        if (profileMod is null) {
            return false;
        }

        foreach (var (_, selected) in profileMod.SelectedOptions) {
            if (selected.Contains(option)) {
                return true;
            }
        }

        return false;
    }

    private static string CleanWarningText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) {
            return string.Empty;
        }

        // Collapse whitespace and strip simple markdown bold/code wrappers so tooltips read cleanly
        var collapsed = Regex.Replace(raw.Trim(), @"\s+", " ");
        collapsed = collapsed.Replace("**", string.Empty).Replace("__", string.Empty).Replace('`', '\'');
        return collapsed.Trim();
    }
}
