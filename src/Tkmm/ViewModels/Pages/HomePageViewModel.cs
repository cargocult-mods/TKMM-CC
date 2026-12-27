using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentAvalonia.UI.Controls;
using Tkmm.Actions;
using Tkmm.Components;
using Tkmm.Core;
using Tkmm.Core.Helpers;
using Tkmm.Core.Services;
using Tkmm.Core.TkOptimizer;
using Tkmm.Dialogs;
using Tkmm.Helpers;
using Tkmm.Models;
using TkSharp;
using TkSharp.Core;
using TkSharp.Core.Models;

namespace Tkmm.ViewModels.Pages;

public partial class HomePageViewModel : ObservableObject
{
    public static LayoutConfig Layout { get; } = LayoutConfig.Load("HomePageLayout");

    public static TkModManager ModManager => TKMM.ModManager;

    public static LocalModUpdateTracker UpdateTracker => LocalModUpdateTracker.Shared;

    public static PendingMergeTracker MergeTracker => PendingMergeTracker.Shared;

    public static ModReviewTracker ReviewTracker => ModReviewTracker.Shared;

    public static ModNotesTracker NotesTracker => ModNotesTracker.Shared;

    public static CodePatchAuditTracker CodePatchTracker => CodePatchAuditTracker.Shared;

    public ObservableCollection<ReviewItemViewModel> PendingReviewItems { get; } = [];
    public ObservableCollection<ReviewItemViewModel> NotYetSignedOffItems { get; } = [];
    public ObservableCollection<ReviewItemViewModel> ReviewedItems { get; } = [];

    public ObservableCollection<CodePatchListItemViewModel> CodePatchRows { get; } = [];

    private string? _hoveredCodePatchSourceKey;

    [ObservableProperty]
    private bool _isCodePatchInspectorVisible;

    [ObservableProperty]
    private bool _hasUnreviewedCodePatchIssues;

    [ObservableProperty]
    private string _codePatchBannerText = string.Empty;

    [ObservableProperty]
    private bool _showCodePatchToolbarButton;

    [ObservableProperty]
    private string _codePatchToolbarButtonText = "Code Patches";

    [ObservableProperty]
    private string _codePatchHeaderSubtitle = string.Empty;

    [ObservableProperty]
    private string _codePatchTargetPillText = string.Empty;

    [ObservableProperty]
    private bool _hasCodePatchTargetPill;

    [ObservableProperty]
    private bool _hasCodePatchRows;

    [ObservableProperty]
    private bool _noCodePatchRows;

    [ObservableProperty]
    private bool _isReviewScreenVisible;

    [ObservableProperty]
    private bool _showModDisplayPage = true;

    [ObservableProperty]
    private bool _showReviewToolbarButton;

    [ObservableProperty]
    private string _reviewToolbarButtonText = "Review";

    [ObservableProperty]
    private string _reviewHeaderSubtitle = string.Empty;

    [ObservableProperty]
    private int _reviewNewCount;

    [ObservableProperty]
    private int _reviewStartedCount;

    [ObservableProperty]
    private int _reviewCarriedCount;

    [ObservableProperty]
    private int _reviewPendingCount;

    [ObservableProperty]
    private bool _hasReviewNew;

    [ObservableProperty]
    private bool _hasReviewStarted;

    [ObservableProperty]
    private bool _hasReviewCarried;

    [ObservableProperty]
    private bool _hasPendingReviewItems;

    [ObservableProperty]
    private bool _hasUnplayedReviewItems;

    [ObservableProperty]
    private bool _allReviewItemsPlayed;

    [ObservableProperty]
    private bool _hasNotYetSignedOff;

    [ObservableProperty]
    private string _notYetSignedOffHeader = "Not yet signed off (0)";

    [ObservableProperty]
    private bool _hasReviewedItems;

    [ObservableProperty]
    private string _reviewedHeader = "Reviewed this run (0)";

    public string ReviewNewPillText => $"{ReviewNewCount} new";
    public string ReviewStartedPillText => $"{ReviewStartedCount} started";
    public string ReviewCarriedPillText => $"{ReviewCarriedCount} carried";
    public string ReviewPendingPillText => $"{ReviewPendingCount} left";

    partial void OnReviewNewCountChanged(int value) => OnPropertyChanged(nameof(ReviewNewPillText));
    partial void OnReviewStartedCountChanged(int value) => OnPropertyChanged(nameof(ReviewStartedPillText));
    partial void OnReviewCarriedCountChanged(int value) => OnPropertyChanged(nameof(ReviewCarriedPillText));
    partial void OnReviewPendingCountChanged(int value) => OnPropertyChanged(nameof(ReviewPendingPillText));

    private static HomePageViewModel? _activeInstance;
    private static bool _mergeTrackerWired;
    private static readonly HashSet<TkModOptionGroup> InitializedOptionGroups = new(ReferenceEqualityComparer.Instance);
    private static TkProfile? _observedProfile;
    private static string? _lastObservedStackKey;

    public Config Config => Config.Shared;

#if SWITCH
    public bool IsHybridMode => false;
#else
    public bool IsHybridMode => Config.TkmmMode.IsHybrid;
#endif

    public bool ShowApplyButton => !IsHybridMode;

    public bool ShowApplyDropDown => IsHybridMode;

    public HomePageViewModel()
    {
        _activeInstance = this;

        if (!_mergeTrackerWired) {
            _mergeTrackerWired = true;
            ModManagerStateSaver.UiThreadInvoker = static action => Dispatcher.UIThread.Post(action);
            PendingMergeTracker.UiThreadInvoker = static action => Dispatcher.UIThread.Post(action);
            CodePatchAuditTracker.UiThreadInvoker = static action => Dispatcher.UIThread.Post(action);
            PendingMergeTracker.StackRecipeEdited += static () => App.DismissMergeSuccessToast();
            PendingMergeTracker.MergeOutputInvalidated += static () => App.DismissMergeSuccessToast();
            TkProfile.StateChanged += static () => {
                if (ProfileModOrderHelper.IsBatching) {
                    return;
                }
                UiStallMonitor.NoteUiAction("profile-state-changed");
                if (HasProfileStackChanged(ModManager.CurrentProfile)) {
                    PendingMergeTracker.Shared.Refresh(trigger: "profile-state-changed");
                    ModReviewTracker.Shared.NotifyChanged();
                    CodePatchAuditTracker.Shared.Refresh(ModManager.CurrentProfile, trigger: "profile-state-changed");
                }
            };
            TkOptimizerStore.StateChanged += static () => PendingMergeTracker.Shared.Refresh(trigger: "optimizer-changed");
            ModManager.PropertyChanged += static (_, e) => {
                if (e.PropertyName is nameof(TkModManager.CurrentProfile)) {
                    _lastObservedStackKey = null;
                    AttachProfileOptionExpansion(ModManager.CurrentProfile);
                    PendingMergeTracker.Shared.Refresh(trigger: "profile-switched");
                    ModReviewTracker.Shared.NotifyChanged();
                    CodePatchAuditTracker.Shared.Refresh(ModManager.CurrentProfile, trigger: "profile-switched");
                }
            };
            ModReviewTracker.Shared.PropertyChanged += static (_, e) => {
                if (e.PropertyName is nameof(ModReviewTracker.StateGeneration)) {
                    _activeInstance?.ScheduleRefreshReviewScreen();
                }
            };
            ModNotesTracker.Shared.PropertyChanged += static (_, e) => {
                if (e.PropertyName is nameof(ModNotesTracker.StateGeneration)) {
                    _activeInstance?.ScheduleRefreshReviewScreen();
                }
            };
            CodePatchAuditTracker.Shared.PropertyChanged += static (_, e) => {
                if (e.PropertyName is nameof(CodePatchAuditTracker.StateGeneration) or nameof(CodePatchAuditTracker.IsInspectorOpen)) {
                    _activeInstance?.ScheduleRefreshCodePatchInspector();
                }
            };
            if (Application.Current is { } app) {
                app.ActualThemeVariantChanged += static (_, _) => ModReviewTracker.Shared.NotifyChanged();
            }
        }

        AttachProfileOptionExpansion(ModManager.CurrentProfile);
#if RELEASE
        _ = Dispatcher.UIThread.InvokeAsync(async () => await SystemActions.CheckForUpdates(isUserInvoked: false));
#endif
        if (Config.Shared.CheckLocalModUpdatesOnStartup) {
            _ = Dispatcher.UIThread.InvokeAsync(async () => await ImportActions.Instance.CheckAllModUpdates(isUserInvoked: false));
        }
        Config.PropertyChanged += (_, e) => {
            if (e.PropertyName is nameof(Config.ExpandModOptionGroupsByDefault)) {
                if (Config.Shared.ExpandModOptionGroupsByDefault) {
                    ExpandAllProfileOptionGroups(ModManager.CurrentProfile, force: true);
                }
                return;
            }
            if (e.PropertyName is nameof(Config.EnablePostMergeReviewScreen)) {
                if (!Config.Shared.EnablePostMergeReviewScreen && ModReviewStateStore.Shared.IsReviewScreenOpen) {
                    ModReviewTracker.Shared.SetReviewScreenOpen(false);
                }
                else {
                    ScheduleRefreshReviewScreen();
                }
                return;
            }
#if !SWITCH
            if (e.PropertyName is nameof(Config.ModNotesFolder) or nameof(Config.ModNotesOpenCommand)) {
                ModNotesService.Shared.InvalidateNoteCache();
                ModNotesTracker.Shared.NotifyChanged();
                return;
            }
            if (e.PropertyName is nameof(Config.MergeOutput)
                or nameof(Config.EnablePinwick)
                or nameof(Config.EnablePinwickDebug)
                or nameof(Config.MergeAllMalsLocales)
                or nameof(Config.GameLanguage)
                or nameof(Config.UseRomfslite)) {
                PendingMergeTracker.Shared.Refresh(trigger: $"config-{e.PropertyName}");
                return;
            }

            if (e.PropertyName is not nameof(Config.TkmmMode)) {
                return;
            }

            OnPropertyChanged(nameof(IsHybridMode));
            OnPropertyChanged(nameof(ShowApplyButton));
            OnPropertyChanged(nameof(ShowApplyDropDown));
#endif
        };
        _lastObservedStackKey = ComputeProfileStackKey(ModManager.CurrentProfile);
        PendingMergeTracker.Shared.Refresh(trigger: "home-init");
        CodePatchAuditTracker.Shared.EnsureTargetBuildProbedAsync();
        CodePatchAuditTracker.Shared.Refresh(ModManager.CurrentProfile, trigger: "home-init");
        RefreshReviewScreen();
        RefreshCodePatchInspector();
    }

    private static bool HasProfileStackChanged(TkProfile? profile)
    {
        var key = ComputeProfileStackKey(profile);
        if (string.Equals(_lastObservedStackKey, key, StringComparison.Ordinal)) {
            return false;
        }
        _lastObservedStackKey = key;
        return true;
    }

    private static string ComputeProfileStackKey(TkProfile? profile)
    {
        if (profile is null) {
            return string.Empty;
        }

        var sb = new System.Text.StringBuilder(256);
        sb.Append(profile.Id).Append(':');
        foreach (var pm in profile.Mods) {
            sb.Append(pm.Mod.Id).Append('|')
              .Append(pm.IsEnabled ? '1' : '0').Append('|')
              .Append(pm.Mod.Version).Append('|');
            foreach (var group in pm.Mod.OptionGroups) {
                if (pm.SelectedOptions.TryGetValue(group, out var selected) && selected.Count > 0) {
                    foreach (var opt in group.Options) {
                        if (selected.Contains(opt)) {
                            sb.Append(opt.Id).Append(',');
                        }
                    }
                }
            }
            sb.Append(';');
        }
        return sb.ToString();
    }

    private static void AttachProfileOptionExpansion(TkProfile? profile)
    {
        if (_observedProfile is not null) {
            _observedProfile.PropertyChanged -= OnProfilePropertyChanged;
        }

        _observedProfile = profile;
        if (profile is not null) {
            profile.PropertyChanged += OnProfilePropertyChanged;
            ExpandAllProfileOptionGroups(profile, force: false);
        }
    }

    private static void OnProfilePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TkProfile.Selected) && sender is TkProfile profile) {
            EnsureModOptionGroupsExpanded(profile.Selected?.Mod, force: false);
        }
    }

    private static void ExpandAllProfileOptionGroups(TkProfile? profile, bool force)
    {
        if (profile is null || !Config.Shared.ExpandModOptionGroupsByDefault) {
            return;
        }

        foreach (var pm in profile.Mods) {
            EnsureModOptionGroupsExpanded(pm.Mod, force);
        }
    }

    private static void EnsureModOptionGroupsExpanded(TkMod? mod, bool force)
    {
        if (mod is null || !Config.Shared.ExpandModOptionGroupsByDefault) {
            return;
        }

        foreach (var group in mod.OptionGroups) {
            if (force || InitializedOptionGroups.Add(group)) {
                group.IsEditing = true;
            }
        }
    }

    [RelayCommand]
    private static async Task ShowContributors()
    {
        ContentDialog dialog = new() {
            Title = "Contributors",
            Content = new TextBlock {
                Text = string.Join("\n", TKMM.ModManager.GetCurrentProfile().Selected?.Mod.Contributors
                    .Select(contributor => $"{contributor.Author}: {contributor.Contribution}") ?? []
                ),
                TextWrapping = TextWrapping.WrapWithOverflow
            },
            IsPrimaryButtonEnabled = true,
            PrimaryButtonText = "Dismiss"
        };

        await dialog.ShowAsync();
    }

    [RelayCommand]
    private static Task Apply()
    {
#if SWITCH
        return MergeActions.Instance.Merge();
#else
        return Config.Shared.TkmmMode.IsSwitch
            ? MergeActions.Instance.ExportToSdCard()
            : MergeActions.Instance.Merge();
#endif
    }

    [RelayCommand]
    private static Task ApplyToEmulator()
    {
        return MergeActions.Instance.Merge();
    }

    [RelayCommand]
    private static Task ApplyToSdCard()
    {
#if SWITCH
        return Task.CompletedTask;
#else
        return MergeActions.Instance.ExportToSdCard();
#endif
    }

    [RelayCommand]
    private static Task Install()
    {
        return ImportActions.Instance.ImportFromFile();
    }

    [RelayCommand]
    private static Task Update()
    {
        return ImportActions.Instance.Update();
    }

    [RelayCommand]
    private static Task CheckAllUpdates()
    {
        return ImportActions.Instance.CheckAllModUpdates(isUserInvoked: true);
    }

    [RelayCommand]
    private static Task CheckModUpdate(TkProfileMod? target)
    {
        return ImportActions.Instance.CheckSingleModUpdate(target);
    }

    [RelayCommand]
    private static Task UpdateModManual(TkProfileMod? target)
    {
        return target is not null
            ? ImportActions.Instance.UpdateManual(target)
            : ImportActions.Instance.Update();
    }

    [RelayCommand]
    private static void MoveUp()
    {
        ProfileModOrderHelper.MoveUp(TKMM.ModManager.GetCurrentProfile());
    }

    [RelayCommand]
    private static void MoveDown()
    {
        ProfileModOrderHelper.MoveDown(TKMM.ModManager.GetCurrentProfile());
    }

    [RelayCommand]
    private static void MoveToTop()
    {
        ProfileModOrderHelper.MoveToTop(TKMM.ModManager.GetCurrentProfile());
    }

    [RelayCommand]
    private static void MoveToBottom()
    {
        ProfileModOrderHelper.MoveToBottom(TKMM.ModManager.GetCurrentProfile());
    }

    [RelayCommand]
    private static Task Remove(TkProfileMod? target)
    {
        return ModActions.Instance.RemoveModFromProfile();
    }

    [RelayCommand]
    private static Task Uninstall(TkProfileMod? target)
    {
        return ModActions.Instance.UninstallMod();
    }

    public static string? BuildClickModDotConfirmBody(TkProfileMod target, ModReviewStateStore? store = null)
    {
        var review = store ?? ModReviewStateStore.Shared;
        var mod = target.Mod;
        var notPlayedChecked = review.GetUnplayedCheckedOptions(target);
        int startedCheckedCount = notPlayedChecked.Count(o => review.IsOptionStarted(mod, o));
        bool hasRoot = ModReviewStateStore.HasRootPayload(mod);
        bool rootStarted = hasRoot && review.IsModStarted(mod);
        bool rootUnplayed = hasRoot && review.GetModStage(mod) == ModReviewStage.Unplayed;

        bool needsConfirm = notPlayedChecked.Count >= 2
            || startedCheckedCount > 0
            || rootStarted
            || (rootUnplayed && notPlayedChecked.Count > 0);
        if (!needsConfirm) {
            return null;
        }

        if (notPlayedChecked.Count == 0) {
            return $"Mark \"{mod.Name}\" (started) as seen?";
        }

        var lines = notPlayedChecked
            .Take(8)
            .Select(o => {
                var label = ModReviewStateStore.CleanOptionDisplayName(o.Name);
                return review.IsOptionStarted(mod, o)
                    ? $"• {label} (started)"
                    : $"• {label}";
            })
            .ToList();
        if (notPlayedChecked.Count > 8) {
            lines.Add($"• +{notPlayedChecked.Count - 8} more");
        }

        string itemWord = notPlayedChecked.Count == 1 ? "option" : "options";
        var parts = new List<string>();
        if (rootStarted) {
            parts.Add($"Base mod \"{mod.Name}\" (started) will also be marked as seen.");
        }
        else if (rootUnplayed) {
            parts.Add($"Base mod \"{mod.Name}\" (unplayed) will also be marked as seen.");
        }

        parts.Add($"Mark {notPlayedChecked.Count} open {itemWord} as seen?\n\n{string.Join("\n", lines)}");
        return string.Join("\n\n", parts);
    }

    public static async Task ExecuteClickModDotAsync(
        TkProfileMod? target,
        Func<string, string, Task<bool>> confirmAsync,
        ModReviewStateStore? store = null,
        Action? onChanged = null)
    {
        if (target is null) {
            return;
        }

        var review = store ?? ModReviewStateStore.Shared;
        while (true) {
            var body = BuildClickModDotConfirmBody(target, review);
            if (body is null) {
                break;
            }

            if (!await confirmAsync(target.Mod.Name, body)) {
                return;
            }

            // Re-check in case review state changed while the confirmation dialog was open.
            var bodyAfter = BuildClickModDotConfirmBody(target, review);
            if (string.Equals(bodyAfter, body, StringComparison.Ordinal)) {
                break;
            }
        }

        review.SetModAndCheckedOptionsPlayed(target, played: true);
        if (onChanged is not null) {
            onChanged();
        }
        else if (store is null) {
            ReviewTracker.NotifyChanged();
        }
    }

    [RelayCommand]
    private static Task ClickModDot(TkProfileMod? target)
    {
        return ExecuteClickModDotAsync(
            target,
            confirmAsync: static async (title, body) => {
                ContentDialog dialog = new() {
                    Title = title,
                    Content = new TextBlock {
                        Text = body,
                        TextWrapping = TextWrapping.WrapWithOverflow,
                        MaxWidth = 420
                    },
                    PrimaryButtonText = "Mark seen",
                    CloseButtonText = "Cancel",
                    DefaultButton = ContentDialogButton.Primary
                };
                return await dialog.ShowAsync() is ContentDialogResult.Primary;
            });
    }

    [RelayCommand]
    private static void ClickOptionDot(TkModOption? target)
    {
        if (target is null || ModManager.CurrentProfile?.Selected is not { } selected) {
            return;
        }

        ReviewTracker.SetOptionPlayed(selected.Mod, target, played: true);
    }

    [RelayCommand]
    private static async Task ClickModWarning(TkProfileMod? target)
    {
        if (target is null) {
            return;
        }

        var status = ModWarningService.GetModWarning(target);
        if (!status.HasWarning) {
            return;
        }

        ContentDialog dialog = new() {
            Title = status.DialogTitle,
            Content = new TextBlock {
                Text = status.DialogBodyText,
                TextWrapping = TextWrapping.WrapWithOverflow,
                MaxWidth = 420
            },
            PrimaryButtonText = "Proven working",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };

        if (await dialog.ShowAsync() is ContentDialogResult.Primary) {
            ReviewTracker.SetModAndCheckedWarningsProven(target, proven: true);
        }
    }

    [RelayCommand]
    private static async Task ClickOptionWarning(TkModOption? target)
    {
        if (target is null || ModManager.CurrentProfile?.Selected is not { } selected) {
            return;
        }

        var status = ModWarningService.GetOptionWarning(selected, target);
        if (!status.ShowBadge) {
            return;
        }

        ContentDialog dialog = new() {
            Title = status.DialogTitle,
            Content = new TextBlock {
                Text = status.DialogBodyText,
                TextWrapping = TextWrapping.WrapWithOverflow,
                MaxWidth = 420
            },
            PrimaryButtonText = "Proven working",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        };

        if (await dialog.ShowAsync() is ContentDialogResult.Primary) {
            ReviewTracker.SetOptionWarningProven(selected.Mod, target, proven: true);
        }
    }

    [RelayCommand]
    private static void MarkModSeen(TkProfileMod? target)
    {
        if (target is not null) {
            ReviewTracker.SetModAndCheckedOptionsPlayed(target, played: true);
        }
    }

    [RelayCommand]
    private static void MarkModStarted(TkProfileMod? target)
    {
        if (target is not null) {
            ReviewTracker.SetModAndCheckedOptionsStarted(target, started: true);
        }
    }

    [RelayCommand]
    private static void MarkModNew(TkProfileMod? target)
    {
        if (target is not null) {
            ReviewTracker.SetModAndCheckedOptionsPlayed(target, played: false);
        }
    }

    [RelayCommand]
    private static void RestoreModWarnings(TkProfileMod? target)
    {
        if (target is not null) {
            ReviewTracker.SetModAndCheckedWarningsProven(target, proven: false);
        }
    }

    [RelayCommand]
    private static void MarkOptionSeen(TkModOption? target)
    {
        if (target is not null && ModManager.CurrentProfile?.Selected is { } selected) {
            ReviewTracker.SetOptionPlayed(selected.Mod, target, played: true);
        }
    }

    [RelayCommand]
    private static void MarkOptionStarted(TkModOption? target)
    {
        if (target is not null && ModManager.CurrentProfile?.Selected is { } selected) {
            ReviewTracker.SetOptionStarted(selected.Mod, target, started: true);
        }
    }

    [RelayCommand]
    private static void MarkOptionNew(TkModOption? target)
    {
        if (target is not null && ModManager.CurrentProfile?.Selected is { } selected) {
            ReviewTracker.SetOptionPlayed(selected.Mod, target, played: false);
        }
    }

    [RelayCommand]
    private static void RestoreOptionWarning(TkModOption? target)
    {
        if (target is not null && ModManager.CurrentProfile?.Selected is { } selected) {
            ReviewTracker.SetOptionWarningProven(selected.Mod, target, proven: false);
        }
    }

    private void ScheduleRefreshReviewScreen()
    {
        if (Dispatcher.UIThread.CheckAccess()) {
            RefreshReviewScreen();
        }
        else {
            Dispatcher.UIThread.Post(RefreshReviewScreen);
        }
    }

    public void RefreshReviewScreen()
    {
        var profile = ModManager.CurrentProfile;
        bool hasMods = profile is { Mods.Count: > 0 };
        var run = ModReviewStateStore.Shared.GetActiveReviewRunSnapshot();

        var nextPending = new List<ReviewItemViewModel>();
        var nextNotSignedOff = new List<ReviewItemViewModel>();
        var nextReviewed = new List<ReviewItemViewModel>();

        if (hasMods && run is { Items.Count: > 0 } && profile is not null) {
            var modLookup = new Dictionary<string, TkProfileMod>(StringComparer.OrdinalIgnoreCase);
            foreach (var pm in profile.Mods) {
                modLookup.TryAdd(pm.Mod.Id.ToString(), pm);
            }

            foreach (var entry in run.Items) {
                if (!modLookup.TryGetValue(entry.ModId, out var pm)) {
                    continue;
                }

                var mod = pm.Mod;
                TkModOption? opt = null;
                if (!string.IsNullOrWhiteSpace(entry.OptionId)) {
                    opt = mod.OptionGroups
                        .SelectMany(static g => g.Options)
                        .FirstOrDefault(o => string.Equals(o.Id.ToString(), entry.OptionId, StringComparison.OrdinalIgnoreCase));
                    if (opt is null) {
                        continue;
                    }
                }

                bool isStarted;
                bool isPlayed;
                bool hasWarning;
                bool isWarningProven;
                string warningTooltip;
                string checkSummary;
                string checkTooltip;
                ResolvedModNote note;

                if (opt is not null) {
                    isPlayed = ModReviewStateStore.Shared.IsOptionPlayed(mod, opt);
                    isStarted = !isPlayed && ModReviewStateStore.Shared.IsOptionStarted(mod, opt);
                    var warnings = ModWarningService.ExtractWarnings(opt.Description);
                    hasWarning = warnings.Count > 0;
                    isWarningProven = hasWarning && ModReviewStateStore.Shared.IsOptionWarningProven(mod, opt);
                    warningTooltip = hasWarning
                        ? string.Join("\n", warnings.Select(static w => $"• {w}"))
                        : string.Empty;
                    (checkSummary, checkTooltip) = ModReviewStateStore.BuildCheckSummary(opt.Description);
                    note = ModNotesService.Shared.ResolveOptionNote(opt);
                }
                else {
                    isPlayed = ModReviewStateStore.Shared.IsModPlayed(mod);
                    isStarted = !isPlayed && ModReviewStateStore.Shared.IsModStarted(mod);
                    var warnings = ModWarningService.ExtractWarnings(mod.Description);
                    hasWarning = warnings.Count > 0;
                    isWarningProven = hasWarning && ModReviewStateStore.Shared.IsModWarningProven(mod);
                    warningTooltip = hasWarning
                        ? string.Join("\n", warnings.Select(static w => $"• {w}"))
                        : string.Empty;
                    (checkSummary, checkTooltip) = ModReviewStateStore.BuildCheckSummary(mod.Description);
                    note = ModNotesService.Shared.ResolveModNote(mod);
                }

                var vm = new ReviewItemViewModel(
                    modId: mod.Id,
                    optionId: opt?.Id,
                    profileMod: pm,
                    option: opt,
                    displayName: entry.DisplayName,
                    parentModName: entry.ModName,
                    versionDisplay: entry.VersionDisplay,
                    isNewThisRun: entry.IsNewThisRun,
                    checkSummary: checkSummary,
                    checkTooltip: checkTooltip,
                    isStarted: isStarted,
                    isPlayed: isPlayed,
                    hasWarning: hasWarning,
                    isWarningProven: isWarningProven,
                    warningTooltip: warningTooltip,
                    note: note,
                    onStartedChanged: HandleReviewItemStartedChanged,
                    onPlayedChanged: HandleReviewItemPlayedChanged,
                    onWarningProvenChanged: HandleReviewItemWarningChanged);

                if (!isPlayed) {
                    nextPending.Add(vm);
                }
                else if (hasWarning && !isWarningProven) {
                    nextNotSignedOff.Add(vm);
                }
                else {
                    nextReviewed.Add(vm);
                }
            }
        }

        // Order pending items: New first, then Carried (preserving merge order within each group
        // so clicking Started highlights the row in place without jumping under the cursor).
        var orderedPending = nextPending
            .OrderByDescending(static x => x.IsNewThisRun)
            .ToList();

        ReplaceCollection(PendingReviewItems, orderedPending);
        ReplaceCollection(NotYetSignedOffItems, nextNotSignedOff);
        ReplaceCollection(ReviewedItems, nextReviewed);

        ReviewNewCount = orderedPending.Count(static x => x.IsNewThisRun);
        ReviewStartedCount = orderedPending.Count(static x => x.IsStarted);
        ReviewCarriedCount = orderedPending.Count(static x => !x.IsNewThisRun);
        ReviewPendingCount = orderedPending.Count;
        HasReviewNew = ReviewNewCount > 0;
        HasReviewStarted = ReviewStartedCount > 0;
        HasReviewCarried = ReviewCarriedCount > 0;
        HasPendingReviewItems = orderedPending.Count > 0;
        HasUnplayedReviewItems = orderedPending.Any(static x => !x.IsStarted);
        AllReviewItemsPlayed = orderedPending.Count == 0;

        HasNotYetSignedOff = nextNotSignedOff.Count > 0;
        NotYetSignedOffHeader = $"Not yet signed off ({nextNotSignedOff.Count})";

        HasReviewedItems = nextReviewed.Count > 0;
        ReviewedHeader = $"Reviewed this run ({nextReviewed.Count})";

        if (run is not null) {
            var localMerged = run.MergedAtUtc.ToLocalTime();
            var timeLabel = localMerged.Date == DateTime.Today
                ? $"Today {localMerged:h:mm tt}"
                : localMerged.ToString("MMM d, h:mm tt");
            ReviewHeaderSubtitle = $"{run.ProfileName}  ·  Merged {timeLabel}";
        }
        else {
            ReviewHeaderSubtitle = string.Empty;
        }

        UpdatePageVisibility();

        bool canShowToolbar = hasMods
            && Config.Shared.EnablePostMergeReviewScreen
            && run is { Items.Count: > 0 };
        ShowReviewToolbarButton = canShowToolbar;
        ReviewToolbarButtonText = orderedPending.Count > 0
            ? $"Review ({orderedPending.Count})"
            : "Review";
    }

    private void UpdatePageVisibility()
    {
        var profile = ModManager.CurrentProfile;
        bool hasMods = profile is { Mods.Count: > 0 };
        var run = ModReviewStateStore.Shared.GetActiveReviewRunSnapshot();
        bool codePatchOpen = hasMods && CodePatchAuditTracker.Shared.IsInspectorOpen;
        bool reviewOpen = hasMods && !codePatchOpen && run is { IsOpen: true, Items.Count: > 0 };

        IsCodePatchInspectorVisible = codePatchOpen;
        IsReviewScreenVisible = reviewOpen;
        ShowModDisplayPage = hasMods && !codePatchOpen && !reviewOpen;
    }

    private void ScheduleRefreshCodePatchInspector()
    {
        if (Dispatcher.UIThread.CheckAccess()) {
            RefreshCodePatchInspector();
        }
        else {
            Dispatcher.UIThread.Post(RefreshCodePatchInspector);
        }
    }

    public void RefreshCodePatchInspector()
    {
        var profile = ModManager.CurrentProfile;
        bool hasMods = profile is { Mods.Count: > 0 };
        var report = CodePatchAuditTracker.Shared.LatestReport;

        var rows = report.OrderedRows
            .Select(r => new CodePatchListItemViewModel(r, HandleCodePatchRowEnabledChanged))
            .ToList();

        ReplaceCollection(CodePatchRows, rows);
        ApplyCodePatchHoverHighlights();

        HasCodePatchRows = rows.Count > 0;
        NoCodePatchRows = rows.Count == 0;
        HasUnreviewedCodePatchIssues = hasMods && report.HasUnreviewedIssues;
        CodePatchBannerText = report.BannerSummaryText;

        HasCodePatchTargetPill = report.TargetBuildKnown;
        CodePatchTargetPillText = report.TargetBuildKnown
            ? $"TOTK {report.TargetVersionLabel}"
            : string.Empty;

        CodePatchHeaderSubtitle = report.TargetBuildKnown
            ? "Top wins clashes. Unticking skips only that IPS/pchtxt patch; other mod files stay on."
            : "Game version not detected yet; configure or merge once to check code patches against your game version.";

        ShowCodePatchToolbarButton = hasMods && (report.HasAnyCodePatches || report.HasUnreviewedIssues);
        CodePatchToolbarButtonText = report.TotalUnreviewedCount > 0
            ? $"Code Patches ({report.TotalUnreviewedCount})"
            : "Code Patches";

        UpdatePageVisibility();
    }

    public void SetHoveredCodePatchRow(CodePatchListItemViewModel? row)
    {
        _hoveredCodePatchSourceKey = row?.SourceKey;
        ApplyCodePatchHoverHighlights();
    }

    public void ClearHoveredCodePatchRow(CodePatchListItemViewModel? row)
    {
        if (row is null || string.Equals(_hoveredCodePatchSourceKey, row.SourceKey, StringComparison.OrdinalIgnoreCase)) {
            _hoveredCodePatchSourceKey = null;
            ApplyCodePatchHoverHighlights();
        }
    }

    private void ApplyCodePatchHoverHighlights()
    {
        HashSet<string>? affected = null;
        if (!string.IsNullOrEmpty(_hoveredCodePatchSourceKey)) {
            var sourceRow = CodePatchRows.FirstOrDefault(r =>
                string.Equals(r.SourceKey, _hoveredCodePatchSourceKey, StringComparison.OrdinalIgnoreCase));
            if (sourceRow is not null && sourceRow.AffectedLowerSourceKeys.Count > 0) {
                affected = new HashSet<string>(sourceRow.AffectedLowerSourceKeys, StringComparer.OrdinalIgnoreCase);
            }
        }

        foreach (var item in CodePatchRows) {
            item.IsHighlightedByHover = affected is not null && affected.Contains(item.SourceKey);
        }
    }

    private void HandleCodePatchRowEnabledChanged(CodePatchListItemViewModel item, bool enabled)
    {
        _hoveredCodePatchSourceKey = null;
        CodePatchAuditTracker.Shared.SetPatchEnabled(ModManager.CurrentProfile, item.SourceKey, enabled);
    }

    [RelayCommand]
    private void OpenCodePatchInspector()
    {
        CodePatchAuditTracker.Shared.OpenInspector();
    }

    [RelayCommand]
    private void CloseCodePatchInspector()
    {
        _hoveredCodePatchSourceKey = null;
        CodePatchAuditTracker.Shared.CloseInspector();
    }

    [RelayCommand]
    private void ExecuteCodePatchRowAction(CodePatchListItemViewModel? item)
    {
        if (item is null) {
            return;
        }

        var row = item.Row;
        if (row.Kind == CodePatchRowKind.VersionSkip && row.VersionSkip is { } skip) {
            CodePatchAuditTracker.Shared.SetVersionSkipIgnored(skip, ignored: !skip.IsAcknowledged);
            return;
        }

        if (row.Kind == CodePatchRowKind.Empty && row.EmptyPatch is { } empty) {
            CodePatchAuditTracker.Shared.SetEmptyPatchIgnored(empty, ignored: !empty.IsAcknowledged);
            return;
        }

        if (row.HasDifferingClash) {
            bool markExpected = row.HasUnreviewedClash;
            CodePatchAuditTracker.Shared.SetOverlapsExpected(row.DifferingOverlapsFromHigher, expected: markExpected);
        }
    }

    [RelayCommand]
    private void OpenCodePatchRowMod(CodePatchListItemViewModel? item)
    {
        if (item is not null) {
            SelectCodePatchSource(item.Row.Source);
        }
    }

    private void SelectCodePatchSource(CodePatchSourceRef source)
    {
        if (source.IsTkmmBuiltin || source.ModId is not { } modId) {
            return;
        }

        var profile = ModManager.CurrentProfile;
        var pm = profile?.Mods.FirstOrDefault(m => m.Mod.Id == modId);
        if (profile is null || pm is null) {
            return;
        }

        profile.Selected = pm;
        if (source.OptionId.HasValue && pm.Mod.OptionGroups.Count > 0) {
            pm.IsEditingOptions = true;
        }

        if (ModReviewStateStore.Shared.IsReviewScreenOpen) {
            ReviewTracker.SetReviewScreenOpen(false);
        }

        _hoveredCodePatchSourceKey = null;
        CodePatchAuditTracker.Shared.CloseInspector();
    }

    private static void ReplaceCollection<T>(ObservableCollection<T> target, IList<T> items)
    {
        target.Clear();
        foreach (var item in items) {
            target.Add(item);
        }
    }

    private void HandleReviewItemStartedChanged(ReviewItemViewModel item, bool started)
    {
        if (item.Option is not null) {
            ReviewTracker.SetOptionStarted(item.ProfileMod.Mod, item.Option, started);
        }
        else {
            ReviewTracker.SetModStarted(item.ProfileMod.Mod, started);
        }
    }

    private void HandleReviewItemPlayedChanged(ReviewItemViewModel item, bool played)
    {
        if (item.Option is not null) {
            ReviewTracker.SetOptionPlayed(item.ProfileMod.Mod, item.Option, played);
        }
        else {
            ReviewTracker.SetModPlayed(item.ProfileMod.Mod, played);
        }
    }

    private void HandleReviewItemWarningChanged(ReviewItemViewModel item, bool proven)
    {
        if (item.Option is not null) {
            ReviewTracker.SetOptionWarningProven(item.ProfileMod.Mod, item.Option, proven);
        }
        else {
            ReviewTracker.SetModWarningProven(item.ProfileMod.Mod, proven);
        }
    }

    [RelayCommand]
    private void OpenReviewScreen()
    {
        if (ModReviewStateStore.Shared.HasActiveReviewRun) {
            CodePatchAuditTracker.Shared.CloseInspector();
            ReviewTracker.SetReviewScreenOpen(true);
        }
    }

    [RelayCommand]
    private void CloseReviewScreen()
    {
        ReviewTracker.SetReviewScreenOpen(false);
    }

    [RelayCommand]
    private async Task MarkAllReviewPlayed()
    {
        var unplayed = PendingReviewItems.Where(static x => !x.IsStarted).ToList();
        if (unplayed.Count == 0) {
            return;
        }

        int startedCount = PendingReviewItems.Count - unplayed.Count;
        if (unplayed.Count >= 2 || startedCount > 0) {
            string itemWord = unplayed.Count == 1 ? "item" : "items";
            string startedNote = startedCount > 0
                ? $"\n\n{startedCount} started {(startedCount == 1 ? "item" : "items")} will stay open."
                : string.Empty;

            ContentDialog dialog = new() {
                Title = "Mark all unplayed as played?",
                Content = new TextBlock {
                    Text = $"Mark {unplayed.Count} unplayed {itemWord} from this run as played?{startedNote}\n\nCrash warnings stay separate and are not signed off.",
                    TextWrapping = TextWrapping.WrapWithOverflow,
                    MaxWidth = 420
                },
                PrimaryButtonText = "Mark all played",
                CloseButtonText = "Cancel",
                DefaultButton = ContentDialogButton.Primary
            };

            if (await dialog.ShowAsync() is not ContentDialogResult.Primary) {
                return;
            }
        }

        foreach (var item in unplayed) {
            if (item.Option is not null) {
                ModReviewStateStore.Shared.SetOptionPlayed(item.ProfileMod.Mod, item.Option, played: true);
            }
            else {
                ModReviewStateStore.Shared.SetModPlayed(item.ProfileMod.Mod, played: true);
            }
        }

        ReviewTracker.NotifyChanged();
    }

    [RelayCommand]
    private async Task OpenReviewItemNote(ReviewItemViewModel? item)
    {
        if (item is null) {
            return;
        }

        if (!item.Note.HasNote || string.IsNullOrWhiteSpace(item.Note.FilePath)) {
            await LinkReviewItemNote(item);
            return;
        }

        try {
            ModNotesService.OpenNote(item.Note.FilePath);
        }
        catch (Exception ex) {
            await ErrorDialog.ShowAsync(ex);
        }
    }

    [RelayCommand]
    private async Task LinkReviewItemNote(ReviewItemViewModel? item)
    {
        if (item is null) {
            return;
        }

        await ShowLinkNoteDialogAsync(
            isOption: item.Option is not null,
            targetId: item.Option?.Id ?? item.ModId,
            displayName: item.DisplayName,
            versionDisplay: item.VersionDisplay,
            summary: item.CheckSummary,
            currentNote: item.Note);
    }

    [RelayCommand]
    private async Task OpenOrLinkModNote(TkProfileMod? target)
    {
        if (target is null) {
            return;
        }

        var resolved = ModNotesService.Shared.ResolveModNote(target.Mod);
        await ShowLinkNoteDialogAsync(
            isOption: false,
            targetId: target.Mod.Id,
            displayName: target.Mod.Name,
            versionDisplay: ModReviewStateStore.GetModVersionDisplay(target.Mod),
            summary: ModReviewStateStore.BuildCheckSummary(target.Mod.Description).Summary,
            currentNote: resolved);
    }

    [RelayCommand]
    private async Task OpenOrLinkOptionNote(TkModOption? target)
    {
        if (target is null || ModManager.CurrentProfile?.Selected is not { } selected) {
            return;
        }

        var resolved = ModNotesService.Shared.ResolveOptionNote(target);
        await ShowLinkNoteDialogAsync(
            isOption: true,
            targetId: target.Id,
            displayName: ModReviewStateStore.CleanOptionDisplayName(target.Name),
            versionDisplay: ModReviewStateStore.GetOptionVersionDisplay(selected.Mod, target),
            summary: ModReviewStateStore.BuildCheckSummary(target.Description).Summary,
            currentNote: resolved);
    }

    private static async Task ShowLinkNoteDialogAsync(
        bool isOption,
        Ulid targetId,
        string displayName,
        string versionDisplay,
        string summary,
        ResolvedModNote currentNote)
    {
        var notesFolder = Config.Shared.ModNotesFolder?.Trim();
        bool hasFolder = !string.IsNullOrWhiteSpace(notesFolder) && Directory.Exists(notesFolder);
        var allNotes = hasFolder ? ModNotesService.Shared.ListAvailableNotes(notesFolder, forceRefresh: true) : [];

        var filterBox = new TextBox {
            Watermark = "Filter notes by filename or heading..."
        };

        var filtered = new ObservableCollection<ModNoteFileInfo>(allNotes);
        var listBox = new ListBox {
            ItemsSource = filtered,
            Height = 200,
            IsVisible = hasFolder && allNotes.Count > 0
        };

        if (currentNote.HasNote && !string.IsNullOrWhiteSpace(currentNote.FilePath)) {
            var currentItem = allNotes.FirstOrDefault(n =>
                string.Equals(n.FullPath, currentNote.FilePath, StringComparison.OrdinalIgnoreCase));
            if (currentItem is not null) {
                listBox.SelectedItem = currentItem;
            }
        }

        listBox.DisplayMemberBinding = new Avalonia.Data.Binding(nameof(ModNoteFileInfo.RelativePath));

        filterBox.TextChanged += (_, _) => {
            var q = (filterBox.Text ?? string.Empty).Trim();
            filtered.Clear();
            foreach (var n in allNotes) {
                if (string.IsNullOrEmpty(q)
                    || n.RelativePath.Contains(q, StringComparison.OrdinalIgnoreCase)
                    || n.FirstHeading.Contains(q, StringComparison.OrdinalIgnoreCase)) {
                    filtered.Add(n);
                }
            }
        };

        var statusLine = currentNote.HasNote
            ? $"Current: {currentNote.DisplayName} ({currentNote.MatchKind switch {
                ModNoteMatchKind.Manual => "pinned",
                ModNoteMatchKind.Hint => "from mod hint",
                ModNoteMatchKind.AutoMatched => "auto-matched",
                _ => "linked"
            }})"
            : hasFolder
                ? $"Notes folder: {notesFolder}"
                : "No Mod Test Notes Folder configured yet (Settings -> Playtesting & Notes). You can still browse for any .md or .txt note file.";

        var actionRow = new StackPanel {
            Orientation = Orientation.Horizontal,
            Spacing = 8
        };

        string? pickedExternalPath = null;
        bool openCurrentRequested = false;
        bool openSettingsRequested = false;
        bool unlinkRequested = false;
        bool createRequested = false;
        ContentDialog? dialog = null;

        if (currentNote.HasNote && !string.IsNullOrWhiteSpace(currentNote.FilePath)) {
            var openBtn = new Button { Content = "Open note" };
            openBtn.Click += (_, _) => {
                openCurrentRequested = true;
                dialog?.Hide(ContentDialogResult.None);
            };
            actionRow.Children.Add(openBtn);
        }

        var browseBtn = new Button { Content = "Browse file..." };
        browseBtn.Click += async (_, _) => {
            var files = await App.XamlRoot.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
                Title = $"Select test note for {displayName}",
                AllowMultiple = false,
                FileTypeFilter = [
                    new FilePickerFileType("Notes") { Patterns = ["*.md", "*.txt"] },
                    FilePickerFileTypes.All
                ]
            });

            if (files is [{ } file] && file.TryGetLocalPath() is { } localPath) {
                pickedExternalPath = localPath;
                dialog?.Hide(ContentDialogResult.Primary);
            }
        };
        actionRow.Children.Add(browseBtn);

        if (hasFolder) {
            var createBtn = new Button { Content = "Create new note" };
            createBtn.Click += (_, _) => {
                createRequested = true;
                dialog?.Hide(ContentDialogResult.Primary);
            };
            actionRow.Children.Add(createBtn);
        }
        else {
            var settingsBtn = new Button { Content = "Open Settings" };
            settingsBtn.Click += (_, _) => {
                openSettingsRequested = true;
                dialog?.Hide(ContentDialogResult.None);
            };
            actionRow.Children.Add(settingsBtn);
        }

        if (currentNote.HasNote) {
            var unlinkBtn = new Button { Content = "Unlink" };
            unlinkBtn.Click += (_, _) => {
                unlinkRequested = true;
                dialog?.Hide(ContentDialogResult.Secondary);
            };
            actionRow.Children.Add(unlinkBtn);
        }

        var panel = new StackPanel {
            Spacing = 8,
            Width = 460
        };
        panel.Children.Add(new TextBlock {
            Text = statusLine,
            TextWrapping = TextWrapping.WrapWithOverflow,
            Opacity = 0.85,
            FontSize = 12
        });

        if (hasFolder && allNotes.Count > 0) {
            panel.Children.Add(filterBox);
            panel.Children.Add(listBox);
        }
        else if (hasFolder) {
            panel.Children.Add(new TextBlock {
                Text = "No .md or .txt files found in your notes folder yet. Use Create new note or Browse file.",
                TextWrapping = TextWrapping.WrapWithOverflow,
                FontStyle = FontStyle.Italic,
                Opacity = 0.75
            });
        }

        panel.Children.Add(actionRow);

        dialog = new ContentDialog {
            Title = $"Test Note: {displayName}",
            Content = panel,
            PrimaryButtonText = hasFolder && allNotes.Count > 0 ? "Pin selected" : string.Empty,
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Close
        };

        var result = await dialog.ShowAsync();

        if (openCurrentRequested && !string.IsNullOrWhiteSpace(currentNote.FilePath)) {
            try {
                ModNotesService.OpenNote(currentNote.FilePath);
            }
            catch (Exception ex) {
                await ErrorDialog.ShowAsync(ex);
            }
            return;
        }

        if (openSettingsRequested) {
            PageManager.Shared.Focus(Page.Settings);
            return;
        }

        if (unlinkRequested) {
            if (isOption) {
                ModNotesService.Shared.SuppressOptionNote(targetId);
            }
            else {
                ModNotesService.Shared.SuppressModNote(targetId);
            }
            ModNotesTracker.Shared.NotifyChanged();
            return;
        }

        if (createRequested) {
            try {
                var created = ModNotesService.Shared.CreateNoteFile(displayName, versionDisplay, summary, notesFolder);
                if (isOption) {
                    ModNotesService.Shared.SetOptionNoteLink(targetId, created, notesFolder);
                }
                else {
                    ModNotesService.Shared.SetModNoteLink(targetId, created, notesFolder);
                }
                ModNotesTracker.Shared.NotifyChanged();
                ModNotesService.OpenNote(created);
            }
            catch (Exception ex) {
                await ErrorDialog.ShowAsync(ex);
            }
            return;
        }

        if (!string.IsNullOrWhiteSpace(pickedExternalPath)) {
            if (isOption) {
                ModNotesService.Shared.SetOptionNoteLink(targetId, pickedExternalPath, notesFolder);
            }
            else {
                ModNotesService.Shared.SetModNoteLink(targetId, pickedExternalPath, notesFolder);
            }
            ModNotesTracker.Shared.NotifyChanged();
            return;
        }

        if (result is ContentDialogResult.Primary && listBox.SelectedItem is ModNoteFileInfo selectedNote) {
            if (isOption) {
                ModNotesService.Shared.SetOptionNoteLink(targetId, selectedNote.FullPath, notesFolder);
            }
            else {
                ModNotesService.Shared.SetModNoteLink(targetId, selectedNote.FullPath, notesFolder);
            }
            ModNotesTracker.Shared.NotifyChanged();
        }
    }
}
