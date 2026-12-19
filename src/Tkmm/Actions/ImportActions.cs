using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using FluentAvalonia.UI.Controls;
using Humanizer;
using Microsoft.Extensions.Logging;
using Tkmm.Core;
using Tkmm.Core.Services;
using Tkmm.Dialogs;
using TkSharp.Core;
using TkSharp.Core.Models;

namespace Tkmm.Actions;

public sealed partial class ImportActions : GuardedActionGroup<ImportActions>
{
    public static readonly FilePickerFileType SupportedFormats = new("Supported Formats") {
        Patterns = ["*.tkcl","*.zip","*.rar","*.7z"]
    };
    
    public static readonly FilePickerFileType TkclFormat = new("TKCL") {
        Patterns = ["*.tkcl"]
    };

    protected override string ActionGroupName { get; } = nameof(ImportActions).Humanize();

    [RelayCommand]
    public Task ImportFromFile(CancellationToken ct = default)
        => ImportFromFile(null, ct);
    
    public async Task<bool> ImportFromFile(TkModContext? context, CancellationToken ct = default)
    {
        if (!await CanActionRun()) {
            return false;
        }

        var results = await App.XamlRoot.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
            Title = "Import from File",
            AllowMultiple = true,
            FileTypeFilter = [
                SupportedFormats,
                TkclFormat,
                FilePickerFileTypes.All
            ]
        });

        if (results.Count <= 0) {
            return false;
        }

        foreach (var targetFile in results) {
            try {
                var localPath = targetFile.TryGetLocalPath();
                TkStatus.Set(Locale[TkLocale.Status_Importing, targetFile.Name], TkIcons.PROGRESS);
                await using var stream = await targetFile.OpenReadAsync();
                if (await TKMM.Install(targetFile.Name, stream, TkclSelectionDialog.AttachTo(context), ct: ct) is { } result) {
                    if (localPath is not null) {
                        LocalModSourceStore.Shared.Record(result, localPath);
                    }
                    LocalModUpdateTracker.Shared.Clear(result.Id);
                    TkStatus.SetTemporary(Locale[TkLocale.Status_Imported, result.Name], TkIcons.CIRCLE_CHECK);
                    return true;
                }
            }
            catch (Exception ex) {
                TkLog.Instance.LogError(ex, "An error occured while importing the file '{TargetFile}'.", targetFile?.Name);
                await ErrorDialog.ShowAsync(ex);
            }
        }
        
        return false;
    }

    [RelayCommand]
    public Task ImportFromFolder(CancellationToken ct = default)
        => ImportFromFolder(null, ct);
    
    public async Task<bool> ImportFromFolder(TkModContext? context, CancellationToken ct = default)
    {
        if (!await CanActionRun()) {
            return false;
        }

        var results = await App.XamlRoot.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions {
            Title = "Import from Folder",
            AllowMultiple = true
        });

        if (results.Count <= 0) {
            return false;
        }

        foreach (var targetFolder in results) {
            try {
                if (targetFolder.TryGetLocalPath() is not { } folder) {
                    continue;
                }
                
                TkStatus.Set(Locale[TkLocale.Status_Importing, folder], TkIcons.GEAR_FOLDER);
                if (await TKMM.Install(folder, context: TkclSelectionDialog.AttachTo(context), ct: ct) is { } result) {
                    LocalModSourceStore.Shared.Record(result, folder);
                    LocalModUpdateTracker.Shared.Clear(result.Id);
                    TkStatus.SetTemporary(Locale[TkLocale.Status_Imported, result.Name], TkIcons.CIRCLE_CHECK);
                    return true;
                }
            }
            catch (Exception ex) {
                TkLog.Instance.LogError(ex, "An error occured while importing the folder '{TargetFolder}'.", targetFolder?.Name);
                await ErrorDialog.ShowAsync(ex);
            }
        }
        
        return false;
    }

    [RelayCommand]
    public Task ImportFromArgument(CancellationToken ct = default)
        => ImportFromArgument(null, ct);

    public async Task<bool> ImportFromArgument(TkModContext? context, CancellationToken ct = default)
    {
        if (!await CanActionRun()) {
            return false;
        }
        
        ContentDialog dialog = new() {
            Title = "Import from Argument",
            Content = new TextBox {
                Watermark = "Argument (File, Folder, URL, Mod ID)"
            },
            PrimaryButtonText = "Import",
            SecondaryButtonText = "Cancel",
        };
        
        if (await dialog.ShowAsync() is not ContentDialogResult.Primary) {
            return false;
        }
        
        if (dialog.Content is TextBox { Text: not null } textBox) {
            var argument = textBox.Text;
            try {
                TkStatus.Set(Locale[TkLocale.Status_Importing, argument], TkIcons.GEAR_FOLDER);
                if (await TKMM.Install(argument, context: TkclSelectionDialog.AttachTo(context), ct: ct) is { } result) {
                    if (File.Exists(argument) || Directory.Exists(argument)) {
                        LocalModSourceStore.Shared.Record(result, argument);
                    }
                    LocalModUpdateTracker.Shared.Clear(result.Id);
                    TkStatus.SetTemporary(Locale[TkLocale.Status_Imported, result.Name], TkIcons.CIRCLE_CHECK);
                    return true;
                }
            }
            catch (Exception ex) {
                TkLog.Instance.LogError(ex, "An error occured while importing the argument '{Argument}'.", argument);
                await ErrorDialog.ShowAsync(ex);
            }
        }

        return false;
    }

    [RelayCommand]
    public async Task Update(CancellationToken ct = default)
    {
        if (TKMM.ModManager.CurrentProfile?.Selected is not { } target) {
            return;
        }

        await UpdateManual(target, ct);
    }

    public async Task UpdateManual(TkProfileMod target, CancellationToken ct = default)
    {
        TaskDialog dialog = new() {
            Header = Locale[TkLocale.System_Popup_UpdateMod_Title],
            SubHeader = Locale[TkLocale.System_Popup_UpdateMod, target.Mod.Name],
            IconSource = new SymbolIconSource {
                Symbol = Symbol.Upload
            },
            Buttons = {
                new TaskDialogButton(Locale[TkLocale.Word_Argument], "arg"),
                new TaskDialogButton(Locale[TkLocale.Word_Folder], "folder"),
                new TaskDialogButton(Locale[TkLocale.Word_File], "file"),
            },
            XamlRoot = App.XamlRoot
        };

        TkModContext context = new(target.Mod.Id);

        Func<TkModContext, CancellationToken, Task<bool>>? exec = await dialog.ShowAsync() switch {
            "arg" => ImportFromArgument,
            "folder" => ImportFromFolder,
            "file" => ImportFromFile,
            _ => null
        };

        if (exec is null) {
            return;
        }
        
        TkStatus.Set(Locale[TkLocale.Status_Updating, target.Mod.Name], TkIcons.GEAR_FOLDER);
        if (await exec(context, ct)) {
            TkStatus.SetTemporary(Locale[TkLocale.Status_Updated, target.Mod.Name], TkIcons.CIRCLE_CHECK);
        }
    }

    /// <summary>
    /// Spot-check a single mod's remembered folder (or known folders) for a newer local file.
    /// </summary>
    public async Task CheckSingleModUpdate(TkProfileMod? target, CancellationToken ct = default)
    {
        target ??= TKMM.ModManager.CurrentProfile?.Selected;
        if (target is null) {
            return;
        }

        TkStatus.Set($"Checking updates for {target.Mod.Name}...", TkIcons.PROGRESS);
        var candidate = await Task.Run(() => LocalModUpdateScanner.FindUpdateForMod(target.Mod), ct);
        LocalModUpdateTracker.Shared.SetOne(target.Mod.Id, candidate);

        if (candidate is null) {
            var known = LocalModSourceStore.Shared.GetKnownFolders();
            var rec = LocalModSourceStore.Shared.Get(target.Mod.Id);
            string body = rec is not null
                ? $"No newer file found in:\n{rec.SourceDirectory}\n\nYou can also pick a file or folder manually."
                : known.Count > 0
                    ? $"No newer matching file found in {known.Count} known mod folder(s).\n\nYou can pick a folder to scan or browse for a file."
                    : $"No source folder is remembered yet for \"{target.Mod.Name}\".\n\nPick a local folder to scan or browse for the updated file.";

            ContentDialog noneDialog = new() {
                Title = $"Check Update: {target.Mod.Name}",
                Content = new TextBlock {
                    Text = body,
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = "Pick Folder to Scan",
                SecondaryButtonText = "Browse File...",
                CloseButtonText = "Close"
            };

            var choice = await noneDialog.ShowAsync();
            if (choice is ContentDialogResult.Primary) {
                if (await PickAndRememberScanFolderAsync() is not null) {
                    await CheckSingleModUpdate(target, ct);
                }
                else {
                    TkStatus.SetTemporaryShort("Update check cancelled.", TkIcons.CIRCLE_INFO);
                }
            }
            else if (choice is ContentDialogResult.Secondary) {
                await UpdateManual(target, ct);
            }
            else {
                TkStatus.SetTemporaryShort($"{target.Mod.Name} is up to date.", TkIcons.CIRCLE_CHECK);
            }

            return;
        }

        ContentDialog confirmDialog = new() {
            Title = $"Update {target.Mod.Name}?",
            Content = new StackPanel {
                Spacing = 6,
                Children = {
                    new TextBlock {
                        Text = $"Version: {candidate.CurrentVersionLabel} -> {candidate.NewVersionLabel} ({candidate.Reason})",
                        FontWeight = FontWeight.SemiBold,
                        TextWrapping = TextWrapping.Wrap
                    },
                    new TextBlock {
                        Text = $"File: {candidate.CandidateFileName}",
                        TextWrapping = TextWrapping.Wrap
                    },
                    new TextBlock {
                        Text = Path.GetDirectoryName(candidate.CandidatePath) ?? string.Empty,
                        FontSize = 11,
                        Opacity = 0.7,
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            },
            PrimaryButtonText = "Update",
            CloseButtonText = "Cancel"
        };

        if (await confirmDialog.ShowAsync() is not ContentDialogResult.Primary) {
            TkStatus.SetTemporaryShort("Update skipped.", TkIcons.CIRCLE_INFO);
            return;
        }

        await ApplyLocalUpdatesAsync([candidate], ct);
    }

    /// <summary>
    /// Scan all mods in the current profile for newer local versions.
    /// Silent badge-only mode when isUserInvoked == false (startup check); interactive subset picker when true.
    /// </summary>
    public async Task CheckAllModUpdates(bool isUserInvoked = true, CancellationToken ct = default)
    {
        var profile = TKMM.ModManager.CurrentProfile;
        if (profile is null || profile.Mods.Count == 0) {
            if (isUserInvoked) {
                TkStatus.SetTemporaryShort("No mods in current profile.", TkIcons.CIRCLE_INFO);
            }
            return;
        }

        var mods = profile.Mods.Select(static pm => pm.Mod).DistinctBy(static m => m.Id).ToList();

        if (isUserInvoked) {
            var hasAnyFolder = LocalModSourceStore.Shared.GetKnownFolders().Count > 0
                               || mods.Any(m => LocalModSourceStore.Shared.Get(m.Id) is not null);
            if (!hasAnyFolder) {
                if (await PickAndRememberScanFolderAsync() is null) {
                    return;
                }
            }

            TkStatus.Set($"Checking {mods.Count} mod(s) for local updates...", TkIcons.PROGRESS);
        }

        var candidates = await Task.Run(() => LocalModUpdateScanner.ScanAll(mods, ct: ct), ct);
        LocalModUpdateTracker.Shared.ReplaceAll(candidates);

        if (!isUserInvoked) {
            if (candidates.Count > 0) {
                TkStatus.SetTemporary($"{candidates.Count} local mod update(s) available.", TkIcons.CIRCLE_INFO);
            }
            return;
        }

        if (candidates.Count == 0) {
            TkStatus.SetTemporary("All local mods are up to date.", TkIcons.CIRCLE_CHECK);
            return;
        }

        var selected = await ShowBatchUpdateDialogAsync(candidates);
        if (selected is null || selected.Count == 0) {
            TkStatus.SetTemporaryShort("Update cancelled.", TkIcons.CIRCLE_INFO);
            return;
        }

        await ApplyLocalUpdatesAsync(selected, ct);
    }

    private static async Task<string?> PickAndRememberScanFolderAsync()
    {
        var folders = await App.XamlRoot.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions {
            Title = "Select Local Mods Folder to Scan for Updates",
            AllowMultiple = false
        });

        var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
        if (!string.IsNullOrWhiteSpace(path)) {
            LocalModSourceStore.Shared.AddKnownFolder(path);
        }

        return path;
    }

    private static async Task<List<LocalModUpdateCandidate>?> ShowBatchUpdateDialogAsync(
        IReadOnlyList<LocalModUpdateCandidate> candidates)
    {
        List<(CheckBox Box, LocalModUpdateCandidate Candidate)> rows = [];
        StackPanel listPanel = new() { Spacing = 8 };

        foreach (var candidate in candidates) {
            CheckBox cb = new() {
                IsChecked = true,
                VerticalAlignment = VerticalAlignment.Top,
                Content = new StackPanel {
                    Spacing = 2,
                    Children = {
                        new TextBlock {
                            Text = $"{candidate.Mod.Name}  ({candidate.CurrentVersionLabel} -> {candidate.NewVersionLabel})",
                            FontWeight = FontWeight.SemiBold,
                            TextWrapping = TextWrapping.Wrap
                        },
                        new TextBlock {
                            Text = $"{candidate.CandidateFileName}  [{candidate.Reason}]",
                            FontSize = 11,
                            Opacity = 0.75,
                            TextWrapping = TextWrapping.Wrap
                        }
                    }
                }
            };
            rows.Add((cb, candidate));
            listPanel.Children.Add(cb);
        }

        Button selectAllBtn = new() { Content = "Select All" };
        Button selectNoneBtn = new() { Content = "Select None" };
        selectAllBtn.Click += (_, _) => {
            foreach (var (box, _) in rows) box.IsChecked = true;
        };
        selectNoneBtn.Click += (_, _) => {
            foreach (var (box, _) in rows) box.IsChecked = false;
        };

        StackPanel content = new() {
            Spacing = 10,
            MinWidth = 440,
            Children = {
                new StackPanel {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { selectAllBtn, selectNoneBtn }
                },
                new ScrollViewer {
                    MaxHeight = 340,
                    Content = listPanel
                }
            }
        };

        ContentDialog dialog = new() {
            Title = $"Local Mod Updates Available ({candidates.Count})",
            Content = content,
            PrimaryButtonText = "Update Selected",
            CloseButtonText = "Cancel"
        };

        if (await dialog.ShowAsync() is not ContentDialogResult.Primary) {
            return null;
        }

        return rows.Where(static r => r.Box.IsChecked == true).Select(static r => r.Candidate).ToList();
    }

    private async Task ApplyLocalUpdatesAsync(IReadOnlyList<LocalModUpdateCandidate> updates, CancellationToken ct)
    {
        if (!await CanActionRun()) {
            return;
        }

        int succeeded = 0;
        int failed = 0;

        foreach (var candidate in updates) {
            try {
                TkStatus.Set($"Updating {candidate.Mod.Name} ({candidate.NewVersionLabel})...", TkIcons.GEAR_FOLDER);
                TkModContext context = new(candidate.Mod.Id);
                await using var stream = File.OpenRead(candidate.CandidatePath);
                if (await TKMM.Install(candidate.CandidateFileName, stream, TkclSelectionDialog.AttachTo(context), ct: ct) is { } updated) {
                    if (updated.Id != candidate.Mod.Id) {
                        LocalModSourceStore.Shared.Remove(candidate.Mod.Id);
                    }
                    LocalModSourceStore.Shared.Record(updated, candidate.CandidatePath);
                    LocalModUpdateTracker.Shared.Clear(candidate.Mod.Id);
                    LocalModUpdateTracker.Shared.Clear(updated.Id);
                    succeeded++;
                }
                else {
                    failed++;
                }
            }
            catch (Exception ex) {
                failed++;
                TkLog.Instance.LogError(ex, "Failed updating mod '{Mod}' from '{Path}'.", candidate.Mod.Name, candidate.CandidatePath);
                await ErrorDialog.ShowAsync(ex);
            }
        }

        if (failed == 0) {
            TkStatus.SetTemporary($"Updated {succeeded} mod(s).", TkIcons.CIRCLE_CHECK);
        }
        else {
            TkStatus.SetTemporary($"Updated {succeeded} mod(s); {failed} failed.", TkIcons.ERROR);
        }
    }
}
