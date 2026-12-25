using System.Text;
using System.Text.RegularExpressions;
using TkSharp.Core.Models;

namespace Tkmm.Core.Services;

public sealed record OptionWarningStatus(
    Ulid OptionId,
    bool HasWarning,
    bool IsChecked,
    IReadOnlyList<string> Warnings,
    string TooltipText,
    bool IsProven = false,
    bool HasEverMerged = false,
    string DialogTitle = "",
    string DialogBodyText = "")
{
    public bool ShowBadge => HasWarning && !IsProven;
}

public sealed record ModWarningStatus(
    Ulid ModId,
    bool HasWarning,
    bool IsActive,
    string TooltipText,
    bool HasEverMerged = false,
    string DialogTitle = "",
    string DialogBodyText = "");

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

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex AnyHtmlCommentRegex();

    [GeneratedRegex(@"^\s*>\s?(.*)$")]
    private static partial Regex BlockquoteLineRegex();

    [GeneratedRegex(@"^\s*\[[^\]]+\]\s*")]
    private static partial Regex LeadingSlotTagRegex();

    [GeneratedRegex(@"\s*(?:\[parked\s+(?:good|broken)\]|\(parked\s+(?:good|broken)\))\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingParkedTagRegex();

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

        var normalized = AnyHtmlCommentRegex().Replace(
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

    public static OptionWarningStatus GetOptionWarning(
        TkProfileMod? profileMod,
        TkModOption option,
        ModReviewStateStore? reviewState = null,
        MergeStateStore? mergeState = null)
    {
        var warnings = ExtractWarnings(option.Description);
        bool isChecked = IsOptionSelected(profileMod, option);

        if (warnings.Count == 0) {
            return new OptionWarningStatus(option.Id, HasWarning: false, IsChecked: isChecked, warnings, string.Empty);
        }

        var review = reviewState ?? ModReviewStateStore.Shared;
        var merge = mergeState ?? MergeStateStore.Shared;

        bool isProven = profileMod is not null && review.IsOptionWarningProven(profileMod.Mod, option);
        bool hasEverMerged = profileMod is not null && merge.HasEverMergedOptionVersion(profileMod.Mod, option);

        string bodyText = warnings.Count == 1
            ? warnings[0]
            : string.Join("\n", warnings.Select(static w => $"• {w}"));

        string stateTag = !isChecked
            ? (hasEverMerged ? "merged, off" : "off")
            : (hasEverMerged ? "merged" : "not merged yet");

        string tooltip = $"Crash risk ({stateTag}):\n{bodyText}\nClick to mark proven working";
        string dialogTitle = ModReviewStateStore.CleanOptionDisplayName(option.Name);
        if (string.IsNullOrWhiteSpace(dialogTitle)) {
            dialogTitle = option.Name;
        }

        return new OptionWarningStatus(
            option.Id,
            HasWarning: true,
            IsChecked: isChecked,
            warnings,
            tooltip,
            IsProven: isProven,
            HasEverMerged: hasEverMerged,
            DialogTitle: dialogTitle,
            DialogBodyText: bodyText);
    }

    /// <summary>
    /// Computes mod-level warning status. Only un-proven mod-level warnings and un-proven warnings
    /// on CHECKED submodules cascade up to the parent mod row (turning a risky submodule off or
    /// marking it proven working clears the parent's red triangle).
    /// </summary>
    public static ModWarningStatus GetModWarning(
        TkProfileMod profileMod,
        ModReviewStateStore? reviewState = null,
        MergeStateStore? mergeState = null)
    {
        var mod = profileMod.Mod;
        var review = reviewState ?? ModReviewStateStore.Shared;
        var merge = mergeState ?? MergeStateStore.Shared;

        var rawModWarnings = ExtractWarnings(mod.Description);
        IReadOnlyList<string> modWarnings = rawModWarnings.Count > 0 && !review.IsModWarningProven(mod)
            ? rawModWarnings
            : [];

        List<(TkModOption Option, IReadOnlyList<string> Warnings, bool Merged)> activeOptWarnings = [];

        foreach (var group in mod.OptionGroups) {
            foreach (var opt in group.Options) {
                if (!IsOptionSelected(profileMod, opt)) {
                    continue;
                }

                var optWarnings = ExtractWarnings(opt.Description);
                if (optWarnings.Count == 0 || review.IsOptionWarningProven(mod, opt)) {
                    continue;
                }

                bool optMerged = merge.HasEverMergedOptionVersion(mod, opt);
                activeOptWarnings.Add((opt, optWarnings, optMerged));
            }
        }

        if (modWarnings.Count == 0 && activeOptWarnings.Count == 0) {
            return new ModWarningStatus(mod.Id, HasWarning: false, IsActive: false, string.Empty);
        }

        bool isActive = profileMod.IsEnabled;
        bool modLevelMerged = modWarnings.Count == 0 || merge.HasEverMergedModVersion(mod);
        bool allMerged = modLevelMerged && activeOptWarnings.All(static x => x.Merged);

        List<string> tooltipItems = [];
        List<string> dialogItems = [];

        foreach (var w in modWarnings) {
            tooltipItems.Add(w);
            dialogItems.Add(w);
        }

        bool singleOptionDialog = modWarnings.Count == 0 && activeOptWarnings.Count == 1;
        string dialogTitle = singleOptionDialog
            ? ModReviewStateStore.CleanOptionDisplayName(activeOptWarnings[0].Option.Name)
            : mod.Name;
        if (string.IsNullOrWhiteSpace(dialogTitle)) {
            dialogTitle = mod.Name;
        }

        foreach (var (opt, warns, _) in activeOptWarnings) {
            var shortName = ShortenOptionName(opt.Name);
            foreach (var w in warns) {
                tooltipItems.Add(string.IsNullOrEmpty(shortName) ? w : $"{shortName}: {w}");
                dialogItems.Add(singleOptionDialog || string.IsNullOrEmpty(shortName) ? w : $"{shortName}: {w}");
            }
        }

        string tooltipBody = tooltipItems.Count == 1
            ? tooltipItems[0]
            : string.Join("\n", tooltipItems.Select(static x => $"• {x}"));

        string dialogBody = dialogItems.Count == 1
            ? dialogItems[0]
            : string.Join("\n", dialogItems.Select(static x => $"• {x}"));

        string stateTag = !isActive
            ? (allMerged ? "merged, mod unchecked" : "mod unchecked")
            : (allMerged ? "merged" : "not merged yet");

        string tooltip = $"Crash risk ({stateTag}):\n{tooltipBody}\nClick to mark proven working";

        return new ModWarningStatus(
            mod.Id,
            HasWarning: true,
            IsActive: isActive,
            tooltip,
            HasEverMerged: allMerged,
            DialogTitle: dialogTitle,
            DialogBodyText: dialogBody);
    }

    private static string ShortenOptionName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) {
            return string.Empty;
        }

        var s = LeadingSlotTagRegex().Replace(name.Trim(), string.Empty);
        s = TrailingParkedTagRegex().Replace(s, string.Empty);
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
