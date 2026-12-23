using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FluentAvalonia.UI.Controls;
using Tkmm.Actions;
using Tkmm.Core;
using Tkmm.Core.Services;
using Tkmm.Models;
using TkSharp;
using TkSharp.Core.Models;

namespace Tkmm.ViewModels.Pages;

public partial class HomePageViewModel : ObservableObject
{
    public static LayoutConfig Layout { get; } = LayoutConfig.Load("HomePageLayout");

    public static TkModManager ModManager => TKMM.ModManager;

    public static LocalModUpdateTracker UpdateTracker => LocalModUpdateTracker.Shared;

    public static PendingMergeTracker MergeTracker => PendingMergeTracker.Shared;

    private static bool _mergeTrackerWired;
    private static readonly HashSet<TkModOptionGroup> InitializedOptionGroups = new(ReferenceEqualityComparer.Instance);
    private static TkProfile? _observedProfile;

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
        if (!_mergeTrackerWired) {
            _mergeTrackerWired = true;
            PendingMergeTracker.UiThreadInvoker = static action => Dispatcher.UIThread.Post(action);
            TkProfile.StateChanged += static () => PendingMergeTracker.Shared.Refresh();
            ModManager.PropertyChanged += static (_, e) => {
                if (e.PropertyName is nameof(TkModManager.CurrentProfile)) {
                    AttachProfileOptionExpansion(ModManager.CurrentProfile);
                    PendingMergeTracker.Shared.Refresh();
                }
            };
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
#if !SWITCH
            if (e.PropertyName is nameof(Config.MergeOutput)) {
                PendingMergeTracker.Shared.Refresh();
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
        PendingMergeTracker.Shared.Refresh();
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
    private static void SelectAllOptions(TkModOptionGroup? group)
    {
        if (group is null) {
            return;
        }

        foreach (var opt in group.Options) {
            if (!opt.IsEnabled && opt.CanChangeState) {
                opt.IsEnabled = true;
            }
        }
    }

    [RelayCommand]
    private static void SelectNoOptions(TkModOptionGroup? group)
    {
        if (group is null) {
            return;
        }

        foreach (var opt in group.Options) {
            if (opt.IsEnabled && opt.CanChangeState) {
                opt.IsEnabled = false;
            }
        }
    }

    [RelayCommand]
    private static void SelectUnmergedOptions(TkModOptionGroup? group)
    {
        if (group is null) {
            return;
        }

        // Enable safe unmerged options first (skipping default-off warned/known-bad options)
        // so MultiRequired never blocks unchecking unchanged ones.
        foreach (var opt in group.Options) {
            bool want = ModWarningService.ShouldSelectForOnlyUnmerged(
                opt, PendingMergeTracker.Shared.IsOptionPending(opt.Id));
            if (want && !opt.IsEnabled && opt.CanChangeState) {
                opt.IsEnabled = true;
            }
        }

        foreach (var opt in group.Options) {
            bool want = ModWarningService.ShouldSelectForOnlyUnmerged(
                opt, PendingMergeTracker.Shared.IsOptionPending(opt.Id));
            if (!want && opt.IsEnabled && opt.CanChangeState) {
                opt.IsEnabled = false;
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
        TKMM.ModManager.GetCurrentProfile().MoveUp();
    }

    [RelayCommand]
    private static void MoveDown()
    {
        TKMM.ModManager.GetCurrentProfile().MoveDown();
    }

    [RelayCommand]
    private static void MoveToTop()
    {
        TKMM.ModManager.GetCurrentProfile().MoveToTop();
    }

    [RelayCommand]
    private static void MoveToBottom()
    {
        TKMM.ModManager.GetCurrentProfile().MoveToBottom();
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
}
