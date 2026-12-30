using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Tkmm.Core.Services;
using TkSharp.Core.Models;

namespace Tkmm.ViewModels.Pages;

public sealed partial class ReviewItemViewModel : ObservableObject
{
    private readonly Action<ReviewItemViewModel, bool> _onStartedChanged;
    private readonly Action<ReviewItemViewModel, bool> _onPlayedChanged;
    private readonly Action<ReviewItemViewModel, bool> _onWarningProvenChanged;
    private bool _suppressCallbacks;

    public ReviewItemViewModel(
        Ulid modId,
        Ulid? optionId,
        TkProfileMod profileMod,
        TkModOption? option,
        string displayName,
        string versionDisplay,
        bool isNewThisRun,
        string checkSummary,
        string checkTooltip,
        bool isStarted,
        bool isPlayed,
        bool hasWarning,
        bool isWarningProven,
        string warningTooltip,
        ResolvedModNote note,
        Action<ReviewItemViewModel, bool> onStartedChanged,
        Action<ReviewItemViewModel, bool> onPlayedChanged,
        Action<ReviewItemViewModel, bool> onWarningProvenChanged)
    {
        ModId = modId;
        OptionId = optionId;
        ProfileMod = profileMod;
        Option = option;
        DisplayName = displayName;
        VersionDisplay = versionDisplay;
        IsNewThisRun = isNewThisRun;
        CheckSummary = checkSummary;
        CheckTooltip = checkTooltip;
        HasWarning = hasWarning;
        WarningTooltip = warningTooltip;
        Note = note;
        _isStarted = isStarted;
        _isPlayed = isPlayed;
        _isWarningProven = isWarningProven;
        _onStartedChanged = onStartedChanged;
        _onPlayedChanged = onPlayedChanged;
        _onWarningProvenChanged = onWarningProvenChanged;
    }

    public Ulid ModId { get; }
    public Ulid? OptionId { get; }
    public TkProfileMod ProfileMod { get; }
    public TkModOption? Option { get; }

    public string DisplayName { get; }
    public string VersionDisplay { get; }
    public string TitleWithVersion => string.IsNullOrWhiteSpace(VersionDisplay)
        ? DisplayName
        : $"{DisplayName} ({VersionDisplay})";

    public bool IsNewThisRun { get; }
    public string StatusLabel => IsNewThisRun ? "New" : "Carried";
    public string CheckSummary { get; }
    public string CheckTooltip { get; }

    public bool HasWarning { get; }
    public bool NoWarning => !HasWarning;
    public string WarningTooltip { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StartedButtonTooltip))]
    private bool _isStarted;

    [ObservableProperty]
    private bool _isPlayed;

    [ObservableProperty]
    private bool _isWarningProven;

    public string StartedButtonTooltip => IsStarted
        ? "Started (click to clear back to unplayed)"
        : "Mark as started (looked at, not finished yet)";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNote))]
    [NotifyPropertyChangedFor(nameof(NoNote))]
    [NotifyPropertyChangedFor(nameof(NoteTooltip))]
    private ResolvedModNote _note;

    public bool HasNote => Note.HasNote;
    public bool NoNote => !Note.HasNote;
    public string NoteTooltip => Note.TooltipText;

    // Keep controls and focus in place for progress-only refreshes.
    internal bool TryUpdateFrom(ReviewItemViewModel next)
    {
        if (ProfileMod != next.ProfileMod || Option != next.Option || DisplayName != next.DisplayName
            || VersionDisplay != next.VersionDisplay || IsNewThisRun != next.IsNewThisRun
            || CheckSummary != next.CheckSummary || CheckTooltip != next.CheckTooltip
            || HasWarning != next.HasWarning || WarningTooltip != next.WarningTooltip) {
            return false;
        }

        UpdateSilent(next.IsStarted, next.IsPlayed, next.IsWarningProven, next.Note);
        return true;
    }

    private void UpdateSilent(bool isStarted, bool isPlayed, bool isWarningProven, ResolvedModNote note)
    {
        _suppressCallbacks = true;
        try {
            IsStarted = isStarted;
            IsPlayed = isPlayed;
            IsWarningProven = isWarningProven;
            Note = note;
        }
        finally {
            _suppressCallbacks = false;
        }
    }

    partial void OnIsStartedChanged(bool value)
    {
        if (!_suppressCallbacks) {
            _onStartedChanged(this, value);
        }
    }

    partial void OnIsPlayedChanged(bool value)
    {
        if (!_suppressCallbacks) {
            _onPlayedChanged(this, value);
        }
    }

    partial void OnIsWarningProvenChanged(bool value)
    {
        if (!_suppressCallbacks) {
            _onWarningProvenChanged(this, value);
        }
    }
}

// Each bucket owns its expanders for the duration of a merge, even when its
// last row moves out and back on undo. Never change the Options page's IsEditing.
public sealed class ReviewBucket
{
    private readonly Dictionary<TkMod, ReviewModGroup> _groups = [];
    private DateTime? _mergedAtUtc;

    public ObservableCollection<ReviewModGroup> Mods { get; } = [];
    public ObservableCollection<ReviewItemViewModel> Items { get; } = [];

    internal void Refresh(TkProfile? profile, DateTime? mergedAtUtc, List<ReviewItemViewModel> rows)
    {
        if (_mergedAtUtc != mergedAtUtc) {
            _groups.Clear();
            _mergedAtUtc = mergedAtUtc;
        }

        var previous = Items.ToLookup(row => (row.ModId, row.OptionId));
        for (int i = 0; i < rows.Count; i++) {
            var row = rows[i];
            var existing = previous[(row.ModId, row.OptionId)].FirstOrDefault();
            if (existing?.TryUpdateFrom(row) == true) {
                rows[i] = existing;
            }
        }

        var byMod = rows.ToLookup(row => row.ProfileMod.Mod);
        List<ReviewModGroup> mods = [];
        List<ReviewItemViewModel> ordered = [];
        if (profile is not null) {
            foreach (var pm in profile.Mods) {
                var mod = pm.Mod;
                if (!byMod.Contains(mod)) {
                    continue;
                }

                if (!_groups.TryGetValue(mod, out var group)) {
                    _groups[mod] = group = new ReviewModGroup(mod);
                }
                group.Refresh(byMod[mod], ordered);
                mods.Add(group);
            }
        }

        Sync(Mods, mods);
        Sync(Items, ordered);
    }

    // Remove and insert only the affected entries instead of resetting the
    // entire visual tree when a checkbox moves one row between buckets.
    internal static void Sync<T>(ObservableCollection<T> current, List<T> next) where T : class
    {
        var keep = next.ToHashSet();
        for (int i = current.Count - 1; i >= 0; i--) {
            if (!keep.Contains(current[i])) {
                current.RemoveAt(i);
            }
        }
        for (int i = 0; i < next.Count; i++) {
            if (i < current.Count && current[i] == next[i]) {
                continue;
            }
            int oldIndex = current.IndexOf(next[i]);
            if (oldIndex < 0) {
                current.Insert(i, next[i]);
            }
            else {
                current.Move(oldIndex, i);
            }
        }
    }
}

public sealed partial class ReviewModGroup(TkMod mod) : ObservableObject
{
    private readonly Dictionary<TkModOptionGroup, ReviewOptionSection> _sections = [];

    public TkMod Mod { get; } = mod;
    public ObservableCollection<ReviewItemViewModel> RootItems { get; } = [];
    public ObservableCollection<ReviewOptionSection> Sections { get; } = [];

    [ObservableProperty]
    private bool _isExpanded = true;

    [ObservableProperty]
    private int _itemCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNew))]
    private int _newCount;

    public bool HasNew => NewCount > 0;

    internal void Refresh(IEnumerable<ReviewItemViewModel> rows, List<ReviewItemViewModel> ordered)
    {
        var byOption = rows.ToLookup(row => row.Option);
        var roots = byOption[null].ToList();
        ReviewBucket.Sync(RootItems, roots);
        ordered.AddRange(roots);

        List<ReviewOptionSection> sections = [];
        foreach (var group in Mod.OptionGroups) {
            var items = group.Options.SelectMany(option => byOption[option]).ToList();
            if (items.Count == 0) {
                continue;
            }

            if (!_sections.TryGetValue(group, out var section)) {
                _sections[group] = section = new ReviewOptionSection(group);
            }
            ReviewBucket.Sync(section.Items, items);
            sections.Add(section);
            ordered.AddRange(items);
        }

        ReviewBucket.Sync(Sections, sections);
        ItemCount = rows.Count();
        NewCount = rows.Count(row => row.IsNewThisRun);
    }
}

public sealed partial class ReviewOptionSection(TkModOptionGroup group) : ObservableObject
{
    public TkModOptionGroup Group { get; } = group;
    public ObservableCollection<ReviewItemViewModel> Items { get; } = [];

    [ObservableProperty]
    private bool _isExpanded = true;
}
