using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Tkmm.ViewModels.Pages;

namespace Tkmm.Views.Pages;

public partial class HomePageView : UserControl
{
    public HomePageView()
    {
        InitializeComponent();
        DataContext = new HomePageViewModel();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        // Re-initialize to set behaviors 
        InitializeComponent();

        base.OnAttachedToVisualTree(e);
    }

    private void GridSplitter_DragCompleted(object? sender, Avalonia.Input.VectorEventArgs e)
    {
        HomePageViewModel.Layout.TopPanel = ResizeGridTarget.RowDefinitions[0].Height;
        HomePageViewModel.Layout.LowerPanel = ResizeGridTarget.RowDefinitions[2].Height;
        HomePageViewModel.Layout.Save();
    }

    private void ColumnSplitter_DragCompleted(object? sender, Avalonia.Input.VectorEventArgs e)
    {
        HomePageViewModel.Layout.LeftPanel = ModDisplayPage.ColumnDefinitions[0].Width;
        HomePageViewModel.Layout.RightPanel = ModDisplayPage.ColumnDefinitions[2].Width;
        HomePageViewModel.Layout.Save();
    }

    private void CodePatchRow_PointerEntered(object? sender, PointerEventArgs e)
    {
        if (DataContext is HomePageViewModel vm
            && sender is Control { DataContext: CodePatchListItemViewModel row }) {
            vm.SetHoveredCodePatchRow(row);
        }
    }

    private void CodePatchRow_PointerExited(object? sender, PointerEventArgs e)
    {
        if (DataContext is HomePageViewModel vm
            && sender is Control { DataContext: CodePatchListItemViewModel row }) {
            vm.ClearHoveredCodePatchRow(row);
        }
    }

    private void CodePatchList_PointerExited(object? sender, PointerEventArgs e)
    {
        if (DataContext is HomePageViewModel vm) {
            vm.ClearHoveredCodePatchRow(null);
        }
    }
}
