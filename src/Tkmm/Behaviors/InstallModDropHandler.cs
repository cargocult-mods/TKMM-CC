using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Xaml.Interactions.DragAndDrop;
using Microsoft.Extensions.Logging;
using Tkmm.Actions;
using Tkmm.Core.Services;
using TkSharp.Core;

namespace Tkmm.Behaviors;

public class InstallModDropHandler : DropHandlerBase
{
    public override bool Validate(object? sender, DragEventArgs e, object? sourceContext, object? targetContext, object? state)
    {
        if (e.DataTransfer.Contains(ModListDragDropBehavior.DragPayloadFormat)) {
            return false;
        }

        return true;
    }

    public override async void Drop(object? sender, DragEventArgs e, object? sourceContext, object? targetContext)
    {
        if (e.DataTransfer.Contains(ModListDragDropBehavior.DragPayloadFormat)) {
            return;
        }

        try {
            if (e.DataTransfer.TryGetFiles() is { } paths) {
                foreach (var item in paths) {
                    switch (item) {
                        case IStorageFile file:
                            var localFilePath = file.TryGetLocalPath();
                            await using (var input = await file.OpenReadAsync()) {
                                if (await ModActions.Instance.Install(file.Name, input) is { } installedFileMod && localFilePath is not null) {
                                    LocalModSourceStore.Shared.Record(installedFileMod, localFilePath);
                                }
                            }
                            break;
                        case IStorageFolder folder when folder.TryGetLocalPath() is { } folderPath:
                            if (await ModActions.Instance.Install(folderPath) is { } installedFolderMod) {
                                LocalModSourceStore.Shared.Record(installedFolderMod, folderPath);
                            }
                            break;
                    }
                }
            }
            else if (e.DataTransfer.TryGetText() is { } arg) {
                if (await ModActions.Instance.Install(arg) is { } installedArgMod && (File.Exists(arg) || Directory.Exists(arg))) {
                    LocalModSourceStore.Shared.Record(installedArgMod, arg);
                }
            }
        }
        catch (Exception ex) {
            TkLog.Instance.LogError(ex, "Failed to install drag/drop target: {TargetData}.", e.DataTransfer.TryGetText());
        }
    }
}