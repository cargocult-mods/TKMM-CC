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
                    PendingMergeTracker.Shared.Refresh();
                }
            };
        }
#if RELEASE
        _ = Dispatcher.UIThread.InvokeAsync(async () => await SystemActions.CheckForUpdates(isUserInvoked: false));
#endif
        if (Config.Shared.CheckLocalModUpdatesOnStartup) {
            _ = Dispatcher.UIThread.InvokeAsync(async () => await ImportActions.Instance.CheckAllModUpdates(isUserInvoked: false));
        }
#if !SWITCH
        Config.PropertyChanged += (_, e) => {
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
        };
#endif
        PendingMergeTracker.Shared.Refresh();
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
