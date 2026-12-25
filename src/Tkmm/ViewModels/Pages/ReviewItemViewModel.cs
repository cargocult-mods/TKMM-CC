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
        string parentModName,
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
        ParentModName = parentModName;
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
    public string ParentModName { get; }
    public bool ShowParentModName => OptionId.HasValue && !string.IsNullOrWhiteSpace(ParentModName);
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

    public void UpdateSilent(bool isStarted, bool isPlayed, bool isWarningProven, ResolvedModNote note)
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
