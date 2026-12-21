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

    public static OptionWarningStatus GetOptionWarning(TkProfileMod? profileMod, TkModOption option)
    {
        var warnings = ExtractWarnings(option.Description);
        bool isChecked = IsOptionSelected(profileMod, option);

        if (warnings.Count == 0) {
            return new OptionWarningStatus(option.Id, HasWarning: false, IsChecked: isChecked, warnings, string.Empty);
        }

        var sb = new StringBuilder();
        sb.Append(isChecked ? "Warning" : "Warning (unchecked)");
        sb.Append(":\n");
        for (int i = 0; i < warnings.Count; i++) {
            if (i > 0) sb.Append('\n');
            sb.Append("• ").Append(warnings[i]);
        }

        return new OptionWarningStatus(option.Id, HasWarning: true, IsChecked: isChecked, warnings, sb.ToString());
    }

    public static ModWarningStatus GetModWarning(TkProfileMod profileMod)
    {
        var mod = profileMod.Mod;
        var modWarnings = ExtractWarnings(mod.Description);

        List<(string OptionName, IReadOnlyList<string> Warnings)> activeOptWarnings = [];
        List<(string OptionName, IReadOnlyList<string> Warnings)> inactiveOptWarnings = [];

        foreach (var group in mod.OptionGroups) {
            foreach (var opt in group.Options) {
                var optWarnings = ExtractWarnings(opt.Description);
                if (optWarnings.Count == 0) {
                    continue;
                }

                bool optChecked = IsOptionSelected(profileMod, opt);
                if (optChecked) {
                    activeOptWarnings.Add((opt.Name, optWarnings));
                }
                else {
                    inactiveOptWarnings.Add((opt.Name, optWarnings));
                }
            }
        }

        if (modWarnings.Count == 0 && activeOptWarnings.Count == 0 && inactiveOptWarnings.Count == 0) {
            return new ModWarningStatus(mod.Id, HasWarning: false, IsActive: false, string.Empty);
        }

        bool isActive = profileMod.IsEnabled && (modWarnings.Count > 0 || activeOptWarnings.Count > 0);
        var sb = new StringBuilder();

        if (modWarnings.Count > 0) {
            sb.Append(profileMod.IsEnabled ? "Mod warnings:" : "Mod warnings (mod unchecked):");
            foreach (var w in modWarnings) {
                sb.Append("\n• ").Append(w);
            }
        }

        if (activeOptWarnings.Count > 0) {
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(profileMod.IsEnabled ? "Submodule warnings:" : "Submodule warnings (mod unchecked):");
            foreach (var (name, warns) in activeOptWarnings) {
                foreach (var w in warns) {
                    sb.Append("\n• ").Append(name).Append(": ").Append(w);
                }
            }
        }

        if (inactiveOptWarnings.Count > 0) {
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append("Unchecked submodule warnings:");
            foreach (var (name, warns) in inactiveOptWarnings) {
                foreach (var w in warns) {
                    sb.Append("\n• ").Append(name).Append(" (unchecked): ").Append(w);
                }
            }
        }

        return new ModWarningStatus(mod.Id, HasWarning: true, IsActive: isActive, sb.ToString());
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
