using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using Tkmm.Core.Services;

namespace Tkmm.ViewModels.Pages;

public sealed partial class CodePatchListItemViewModel : ObservableObject
{
    private readonly Action<CodePatchListItemViewModel, bool> _onToggleEnabled;
    private bool _suppressToggleCallback;

    [ObservableProperty]
    private bool _isPatchEnabled;

    [ObservableProperty]
    private bool _isHighlightedByHover;

    public CodePatchListItemViewModel(
        CodePatchOrderedRow row,
        Action<CodePatchListItemViewModel, bool> onToggleEnabled)
    {
        Row = row;
        _onToggleEnabled = onToggleEnabled;
        _suppressToggleCallback = true;
        _isPatchEnabled = row.IsPatchEnabled;
        _suppressToggleCallback = false;

        OrderLabel = $"{row.OrderNumber}.";
        DisplayName = FormatSourceTitle(row.Source);
        CanTogglePatch = row.CanTogglePatch;
        CanOpenMod = !row.Source.IsTkmmBuiltin && row.Source.ModId.HasValue;
        IsDimmed = row.Kind is CodePatchRowKind.Disabled or CodePatchRowKind.VersionSkip or CodePatchRowKind.Empty;
        AffectedLowerSourceKeys = row.AffectedLowerSourceKeys;

        (StatusText, HasWarningIcon, HasAllowedIcon, IsWarningStatus, IsOffWithRiskStatus, ShowActionButton, IsPrimaryAction, ActionButtonText) =
            BuildPresentation(row);

        IsMutedStatus = !IsWarningStatus && !IsOffWithRiskStatus && !HasAllowedIcon;
        TooltipText = BuildTooltip(row);
    }

    public CodePatchOrderedRow Row { get; }
    public string SourceKey => Row.Source.SourceKey;
    public string OrderLabel { get; }
    public string DisplayName { get; }
    public bool CanTogglePatch { get; }
    public bool CanOpenMod { get; }
    public bool IsDimmed { get; }
    public IReadOnlyList<string> AffectedLowerSourceKeys { get; }

    public string StatusText { get; }
    public bool HasWarningIcon { get; }
    public bool HasAllowedIcon { get; }
    public bool IsWarningStatus { get; }
    public bool IsOffWithRiskStatus { get; }
    public bool IsMutedStatus { get; }

    public bool ShowActionButton { get; }
    public bool IsPrimaryAction { get; }
    public bool IsSubtleAction => ShowActionButton && !IsPrimaryAction;
    public string ActionButtonText { get; }
    public string TooltipText { get; }

    partial void OnIsPatchEnabledChanged(bool value)
    {
        if (_suppressToggleCallback || !CanTogglePatch) {
            return;
        }

        _onToggleEnabled(this, value);
    }

    internal static string FormatSourceTitle(CodePatchSourceRef src)
    {
        if (src.IsTkmmBuiltin) {
            return "TKMM Built-in Shop Item Limit (512)";
        }

        var baseName = !string.IsNullOrWhiteSpace(src.OptionName)
            ? src.OptionName
            : src.ModName;

        if (string.IsNullOrWhiteSpace(src.VersionDisplay)) {
            return baseName;
        }

        if (baseName.Contains($"({src.VersionDisplay})", StringComparison.OrdinalIgnoreCase)
            || baseName.EndsWith($" {src.VersionDisplay}", StringComparison.OrdinalIgnoreCase)) {
            return baseName;
        }

        return $"{baseName} ({src.VersionDisplay})";
    }

    private static (
        string StatusText,
        bool HasWarningIcon,
        bool HasAllowedIcon,
        bool IsWarningStatus,
        bool IsOffWithRiskStatus,
        bool ShowActionButton,
        bool IsPrimaryAction,
        string ActionButtonText)
        BuildPresentation(CodePatchOrderedRow row)
    {
        if (row.Kind == CodePatchRowKind.Disabled) {
            return row.Source.HasOtherContent
                ? ("Code off: some features may not work", false, false, false, true, false, false, string.Empty)
                : ("Code patch off", false, false, false, false, false, false, string.Empty);
        }

        if (row.Kind == CodePatchRowKind.VersionSkip && row.VersionSkip is { } skip) {
            if (!skip.IsAcknowledged) {
                return ($"Skipped ({skip.AvailableVersionsLabel} only)", true, false, true, false, true, true, "Ignore");
            }

            return ($"Ignored ({skip.AvailableVersionsLabel} only)", false, false, false, false, true, false, "Undo");
        }

        if (row.Kind == CodePatchRowKind.Empty && row.EmptyPatch is { } empty) {
            if (!empty.IsAcknowledged) {
                return ("Empty patch (reimport archive)", true, false, true, false, true, true, "Ignore");
            }

            return ("Ignored (empty patch)", false, false, false, false, true, false, "Undo");
        }

        if (row.HasUnreviewedClash) {
            var refs = FormatOrderRefs(row.OverriddenByOrderNumbers);
            var text = row.IsFullyOverriddenDiffering
                ? $"Fully overridden by {refs} (no effect)"
                : $"Partly overridden by {refs} (may break/crash)";
            return (text, true, false, true, false, true, true, "Allow");
        }

        if (row.AllClashesAllowed) {
            var refs = FormatOrderRefs(row.OverriddenByOrderNumbers);
            return ($"Allowed with {refs}", false, true, false, false, true, false, "Undo");
        }

        if (row.HasMatchingOverlapOnly) {
            var refs = FormatOrderRefs(row.MatchedByOrderNumbers);
            return ($"Matches {refs}", false, false, false, false, false, false, string.Empty);
        }

        return ("No clash", false, false, false, false, false, false, string.Empty);
    }

    private static string FormatOrderRefs(IReadOnlyList<int> nums)
    {
        return nums.Count == 0
            ? "higher patch"
            : string.Join(", ", nums.Select(static n => $"#{n}"));
    }

    private static string BuildTooltip(CodePatchOrderedRow row)
    {
        var sb = new StringBuilder(220);
        sb.Append(row.Source.DisplayName);
        if (!string.IsNullOrWhiteSpace(row.Source.VersionDisplay)
            && !row.Source.DisplayName.Contains(row.Source.VersionDisplay, StringComparison.OrdinalIgnoreCase)) {
            sb.Append(" (").Append(row.Source.VersionDisplay).Append(')');
        }

        if (row.Source.TotalEntries > 0) {
            sb.Append(" · ").Append(row.Source.TotalEntries == 1 ? "1 edit" : $"{row.Source.TotalEntries:N0} edits");
        }

        if (!string.IsNullOrWhiteSpace(row.Source.DescriptionExcerpt)
            && !string.Equals(row.Source.DescriptionExcerpt, "No description provided.", StringComparison.Ordinal)) {
            var excerpt = row.Source.DescriptionExcerpt.Length > 130
                ? row.Source.DescriptionExcerpt[..127].TrimEnd() + "..."
                : row.Source.DescriptionExcerpt;
            sb.AppendLine().Append(excerpt);
        }

        if (row.Kind == CodePatchRowKind.Disabled) {
            sb.AppendLine().Append(row.Source.HasOtherContent
                ? "Code patch off for this profile. Other mod files stay on, so features relying on this code may stop working."
                : "Code patch off for this profile.");
        }
        else if (row.Kind == CodePatchRowKind.VersionSkip && row.VersionSkip is { } skip) {
            sb.AppendLine().Append(skip.DetailText);
        }
        else if (row.Kind == CodePatchRowKind.Empty && row.EmptyPatch is { } empty) {
            sb.AppendLine().Append(empty.DetailText);
        }
        else if (row.HasDifferingClash) {
            foreach (var overlap in row.DifferingOverlapsFromHigher) {
                sb.AppendLine().Append(overlap.DetailText);
            }
        }
        else if (row.HasMatchingOverlapOnly) {
            sb.AppendLine().Append("Writes the exact same bytes at shared locations as the higher patch.");
        }

        return sb.ToString().TrimEnd();
    }
}
