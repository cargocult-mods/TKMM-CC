using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using FluentAvalonia.UI.Windowing;
using Microsoft.Extensions.Logging;
using Tkmm.Components;
using Tkmm.Models;
using Tkmm.ViewModels;
using Tkmm.ViewModels.Pages;
using Tkmm.Wizard;
using TkSharp.Core;
#if SWITCH
using R2CSharp.Lib.ViewModels;
#endif

namespace Tkmm.Views;

public partial class ShellView : AppWindow
{
#if !SWITCH
    private double _lastNormalWidth;
    private double _lastNormalHeight;
#endif

    public ShellView()
    {
        InitializeComponent();
        SplashScreen = new SplashScreen();

        TitleBar.ExtendsContentIntoTitleBar = true;
        TitleBar.TitleBarHitTestType = TitleBarHitTestType.Complex;

        Bitmap bitmap = new(AssetLoader.Open(new Uri("avares://TKMM-CC/Assets/icon.ico")));
        Icon = bitmap.CreateScaledBitmap(new PixelSize(48, 48));

#if !SWITCH
        RestoreWindowLayout();
        Resized += OnWindowResized;
        Closing += OnWindowClosing;
#endif

        PageManager.Shared.PropertyChanged += (_, e) => {
            if (e.PropertyName == nameof(PageManager.Current)) {
                MainNavigation.Content = PageManager.Shared.Current?.Content;
            }
        };
        
#if SWITCH
        ShellViewModel.Shared.PropertyChanged += (_, e) => {
            if (e.PropertyName != nameof(ShellViewModel.Shared.IsVisibleR2CMenu)) {
                return;
            }
            MainNavigation.IsEnabled = !ShellViewModel.Shared.IsVisibleR2CMenu;
            MainMenu.IsEnabled = !ShellViewModel.Shared.IsVisibleR2CMenu;
            PowerOptionsMenu.IsEnabled = !ShellViewModel.Shared.IsVisibleR2CMenu;
        };
        
        LoadReboot2Config();
#endif
    }

#if !SWITCH
    private void RestoreWindowLayout()
    {
        var layout = HomePageViewModel.Layout;
        if (layout.WindowWidth is { } savedW && savedW >= MinWidth && !double.IsNaN(savedW) && !double.IsInfinity(savedW)) {
            Width = savedW;
        }
        if (layout.WindowHeight is { } savedH && savedH >= MinHeight && !double.IsNaN(savedH) && !double.IsInfinity(savedH)) {
            Height = savedH;
        }

        _lastNormalWidth = Width;
        _lastNormalHeight = Height;

        if (layout.WindowMaximized) {
            WindowState = WindowState.Maximized;
        }
    }

    private void OnWindowResized(object? sender, WindowResizedEventArgs e)
    {
        if (WindowState == WindowState.Normal
            && e.ClientSize.Width >= MinWidth
            && e.ClientSize.Height >= MinHeight) {
            _lastNormalWidth = e.ClientSize.Width;
            _lastNormalHeight = e.ClientSize.Height;
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        try {
            var layout = HomePageViewModel.Layout;
            layout.WindowMaximized = WindowState == WindowState.Maximized;
            if (WindowState == WindowState.Normal && Bounds.Width >= MinWidth && Bounds.Height >= MinHeight) {
                layout.WindowWidth = Bounds.Width;
                layout.WindowHeight = Bounds.Height;
            }
            else if (_lastNormalWidth >= MinWidth && _lastNormalHeight >= MinHeight) {
                layout.WindowWidth = _lastNormalWidth;
                layout.WindowHeight = _lastNormalHeight;
            }
            layout.Save();
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "Could not save window size layout.");
        }

        try {
            Tkmm.Core.Services.ModManagerStateSaver.Shared?.FlushPendingSave();
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "Could not flush pending mod manager state save on close.");
        }
    }
#endif

#if  SWITCH
    private async void LoadReboot2Config()
    {
        try {
            var viewModel = new CarouselPageViewModel();
            await R2CMenu.SetViewModelAsync(viewModel);
        }
        catch (Exception e) {
            TkLog.Instance.LogError(e, "Reboot2Config menu initialization failed");
        }
    }
#endif
    
    /// <summary>
    /// Start the setup wizard if this the first setup.
    /// </summary>
    public async void InitializeWizard()
    {
        try {
            if (!ShellViewModel.Shared.IsFirstTimeSetup) {
                return;
            }
            var wizard = new SetupWizard(WizardPresenter);
            await wizard.Start();

            ShellViewModel.Shared.IsFirstTimeSetup = false;
        }
        catch (Exception ex) {
            TkLog.Instance.LogError(ex, "Setup Wizard initialization failed");
        }
    }

    private void InputElement_OnKeyDown(object? sender, KeyEventArgs e)
    {
        // ReSharper disable once ConvertIfStatementToSwitchStatement
        if (e.Key is Key.PageUp) {
            if (PageManager.Shared.Current?.Id is { } page && (int)(page -= 1) > -1) {
                PageManager.Shared.Focus(page);
            }
        }
        
        if (e.Key is Key.PageDown) {
            if (PageManager.Shared.Current?.Id is not { } page) {
                return;
            }

            page += 1;

            if (Enum.IsDefined(page)) {
                PageManager.Shared.Focus(page);
            }
        }

#if SWITCH
        if (e.Key is not (Key.LWin or Key.RWin)) {
            return;
        }
        if (ShellViewModel.Shared.IsVisibleR2CMenu) {
            _ = ShellViewModel.Shared.HideR2CMenu();
        }
        else {
            ShellViewModel.Shared.ShowR2CMenu();
        }
#endif
    }
}
