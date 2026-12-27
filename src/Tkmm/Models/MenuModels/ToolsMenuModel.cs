using Tkmm.Actions;
using Tkmm.Attributes;
using Tkmm.Components;
using Tkmm.Core;
using Tkmm.Dialogs;

namespace Tkmm.Models.MenuModels;

// ReSharper disable once ClassNeverInstantiated.Global
public sealed class ToolsMenuModel
{
#if !SWITCH
    [TkMenu(TkLocale.Menu_ToolsExportToSdCard, TkLocale.Menu_Tools, InputGesture = "Ctrl + E", Icon = TkIcons.SD_CARD)]
    public static Task ExportToSdCard()
    {
        return MergeActions.Instance.ExportToSdCard();
    }
    
    [TkMenu(TkLocale.Menu_DebugOpenMergedOutput, TkLocale.Menu_Tools, InputGesture = "Ctrl + Shift + O", Icon = TkIcons.FOLDER_TREE)]
    public static Task OpenMergedOutput()
    {
        return MergeActions.Instance.OpenMergedOutput();
    }

    [TkMenu(TkLocale.Menu_ToolsOpenSaveEditorCsv, TkLocale.Menu_Tools, Icon = "fa-solid fa-file-csv")]
    public static Task OpenSaveEditorCsv()
    {
        return MergeActions.Instance.OpenSaveEditorCsv();
    }

    [TkMenu(TkLocale.Menu_ToolsOpenMergeHistory, TkLocale.Menu_Tools, Icon = "fa-solid fa-clock-rotate-left")]
    public static Task OpenMergeHistory()
    {
        return MergeActions.Instance.OpenMergeHistory();
    }

    [TkMenu(TkLocale.Menu_ToolsOpenPlaytestReview, TkLocale.Menu_Tools, Icon = "fa-solid fa-clipboard-check")]
    public static Task OpenPlaytestReview()
    {
        return MergeActions.Instance.OpenPlaytestReview();
    }

    [TkMenu(TkLocale.Menu_ToolsOpenCodePatches, TkLocale.Menu_Tools, Icon = "fa-solid fa-microchip")]
    public static void OpenCodePatches()
    {
        MergeActions.Instance.OpenCodePatches();
    }
#endif
    
    [TkMenu(TkLocale.Menu_ToolsEmptyMergeOutput, TkLocale.Menu_Tools, InputGesture = "Alt + Delete", Icon = "fa-solid fa-trash-xmark")]
    public static void EmptyMergeOutput()
    {
        TKMM.EmptyMergeOutput(TKMM.MergedOutputFolder, removeSaveEditorCsv: true);
    }

    [TkMenu(TkLocale.Menu_ToolsResetConfigAndRestart, TkLocale.Menu_Tools, Icon = "fa-solid fa-rotate-left")]
    public static async Task ResetConfigAndRestart()
    {
        var result = await MessageDialog.Show(
            Locale[TkLocale.Menu_ToolsResetConfigAndRestart_Confirm],
            Locale[TkLocale.Menu_ToolsResetConfigAndRestart],
            MessageDialogButtons.YesNo);

        if (result is not MessageDialogResult.Yes) {
            return;
        }

        Config.Shared.Reset();

#if SWITCH
        Environment.Exit(0);
#else
        AppUpdater.Restart();
#endif
    }
}