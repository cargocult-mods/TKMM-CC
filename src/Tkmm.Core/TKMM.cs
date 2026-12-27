global using static TkSharp.Core.Common.TkLocalizationInterface;
using System.Diagnostics;
using System.IO.Compression;
using Microsoft.Extensions.Logging;
using Tkmm.Core.Helpers;
using Tkmm.Core.IO;
using Tkmm.Core.IO.Readers;
using Tkmm.Core.Providers;
using Tkmm.Core.Services;
using Tkmm.Core.TkOptimizer;
using TkSharp;
using TkSharp.Core;
using TkSharp.Core.Extensions;
using TkSharp.Core.Models;
using TkSharp.Extensions.GameBanana.Readers;
using TkSharp.Extensions.LibHac;
using TkSharp.IO.Writers;
using TkSharp.Merging;
using TkSharp.Packaging.IO.Serialization;

namespace Tkmm.Core;

// ReSharper disable once InconsistentNaming
public static class TKMM
{
#if USE_APPDATA
    public static readonly string BaseDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "tkmm2");
#elif SWITCH
    public static readonly string BaseDirectory = "/storage/.tkmm";
#else
    public static readonly string BaseDirectory = AppContext.BaseDirectory;
#endif
    public static readonly string[] MergeOutputFolderTargets = ["romfs", "romfslite", "RomfsLiteEX", "exefs", "cheats", "romfs_metadata.bin"];

    private static readonly TkModReaderProvider ReaderProvider;
    private static ITkThumbnailProvider? _thumbnailProvider;

    private static TkExtensibleRomProvider RomProvider => TkConfig.Shared.CreateRomProvider();
    
#if SWITCH
    public static readonly string MergedOutputFolder = "/flash/atmosphere/contents/0100F2C0115B6000";
#else
    public static string MergedOutputFolder => string.IsNullOrWhiteSpace(Config.Shared.MergeOutput)
        ? Path.Combine(BaseDirectory, "Merged") : Config.Shared.MergeOutput;
#endif

    public static ITkRom GetTkRom() => RomProvider.GetRom();

    public static ITkRom? TryGetTkRom()
        => TryGetTkRom(out _, out _, out _);

    public static ITkRom? TryGetTkRom(out string? error)
        => TryGetTkRom(out _, out _, out error);

    public static ITkRom? TryGetTkRom(out bool hasBaseGame, out bool hasUpdate)
        => TryGetTkRom(out hasBaseGame, out hasUpdate, out _);

    public static ITkRom? TryGetTkRom(out bool hasBaseGame, out bool hasUpdate, out string? error)
        => RomProvider.TryGetRom(out hasBaseGame, out hasUpdate, out error);

    public static Config Config => Config.Shared;

    public static TkModManager ModManager { get; }

    public static Task Initialize(ITkThumbnailProvider thumbnailProvider, CancellationToken ct = default)
    {
        _thumbnailProvider = thumbnailProvider;

        return Task.WhenAll(
            ModManager.Mods.Select(x => Task.Run(() => thumbnailProvider.ResolveThumbnail(x, ct), ct))
        );
    }

    public static async ValueTask<TkMod?> Install(object input, Stream? stream = null, TkModContext? context = null, TkProfile? profile = null, CancellationToken ct = default)
    {
        if (ReaderProvider.GetReader(input) is not { } reader) {
            TkLog.Instance.LogError("Could not locate mod reader for input: '{Input}'", input);
            return null;
        }

        if (await reader.ReadMod(input, stream, context, ct) is not { } mod) {
            TkLog.Instance.LogError("Failed to parse mod from input: '{Input}'", input);
            return null;
        }

        if (_thumbnailProvider?.ResolveThumbnail(mod, ct) is { } resolveThumbnail) {
            await resolveThumbnail;
        }

        var targetProfile = profile ?? ModManager.CurrentProfile;
        bool existedInProfile = targetProfile is not null && targetProfile.Mods.Any(pm => pm.Mod.Id == mod.Id);

        if (Config.Shared.ExpandModOptionGroupsByDefault) {
            foreach (var group in mod.OptionGroups) {
                group.IsEditing = true;
            }
        }

        ModManagerStateSaver.Shared?.FlushPendingSave();
        ModManager.Import(mod, profile);
        ModManagerStateSaver.Shared?.OnExternalDirectSaveCompleted();

        if (!existedInProfile
            && Config.Shared.OpenNewModsOnOptionsTab
            && mod.OptionGroups.Count > 0
            && (profile ?? ModManager.CurrentProfile) is { } activeProfile
            && activeProfile.Mods.FirstOrDefault(pm => pm.Mod.Id == mod.Id) is { } importedProfileMod) {
            importedProfileMod.IsEditingOptions = true;
        }

        PendingMergeTracker.Shared.InvalidateAndRefresh(mod.Id, profile ?? ModManager.CurrentProfile);
        ModReviewTracker.Shared.NotifyChanged();
        CodePatchAuditTracker.Shared.Refresh(profile ?? ModManager.CurrentProfile, trigger: "install");

#if !SWITCH
        if (ModHasRomfsLiteExFlag(mod)) {
            Config.Shared.UseRomfslite = true;
        }
#endif

        return mod;
    }

    public static async ValueTask Merge(TkProfile profile, string? ipsOutputPath = null, string? mergeOutput = null, CancellationToken ct = default)
    {
        ModManagerStateSaver.Shared?.FlushPendingSave();
        mergeOutput ??= MergedOutputFolder;

#if SWITCH
        // Since the FolderModWriter is writing to the merged output,
        // this path jumps back to write behind that folder.
        ipsOutputPath ??= Path.Combine("..", "..", "exefs_patches", "TKMM");
#endif

        // Keep merge prep off the UI thread so the trivia popup can keep updating.
        await Task.Run(async () => {
            var startTime = Stopwatch.GetTimestamp();
            var t0 = startTime;

            EmptyMergeOutput(mergeOutput);
            var emptyMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

            ITkModWriter writer = new FolderModWriter(mergeOutput);

            // Atmosphere 20.0+ / TotK Optimizer, or forced by an enabled mod flag.
            if (ShouldUseRomfsLiteEx(profile)) {
                writer = new RomfsLiteExModWriter(writer);
            }

            using var tkRom = GetTkRom();
            CodePatchAuditTracker.Shared.SetTargetBuild(tkRom.NsoBinaryId, tkRom.GameVersion, refresh: false);
            string[] locales = Config.Shared.MergeAllMalsLocales
                ? [.. Config.Shared.GameLanguages.Select(language => language.Value)]
                : [Config.Shared.GameLanguage];
            TkMerger merger = new(writer, tkRom, locales, ipsOutputPath);

            var tTargets = Stopwatch.GetTimestamp();
            var targets = GetMergeTargets(profile, tkRom, locales, out var pinwickChangelog, out var pinwickGameDataNames)
                .ToList();
            var targetsMs = Stopwatch.GetElapsedTime(tTargets).TotalMilliseconds;

            var tMerge = Stopwatch.GetTimestamp();
            await merger.MergeAsync(targets, ct).ConfigureAwait(false);
            var mergeAsyncMs = Stopwatch.GetElapsedTime(tMerge).TotalMilliseconds;

            var tOpt = Stopwatch.GetTimestamp();
            await TkOptimizerService.Context.ApplyAsync(writer, profile, ct).ConfigureAwait(false);
            var optMs = Stopwatch.GetElapsedTime(tOpt).TotalMilliseconds;

            var tRecord = Stopwatch.GetTimestamp();
            var mergeDiff = MergeStateStore.Shared.RecordMerge(profile, mergeOutput);
            var recordMs = Stopwatch.GetElapsedTime(tRecord).TotalMilliseconds;

            double refreshMs = 0;
            double reviewRunMs = 0;
            if (IsActiveMergeOutput(mergeOutput)) {
                var tRefresh = Stopwatch.GetTimestamp();
                PendingMergeTracker.Shared.Refresh(profile, mergeOutput, fromMergeSuccess: true, trigger: "post-merge");
                refreshMs = Stopwatch.GetElapsedTime(tRefresh).TotalMilliseconds;

                var tReview = Stopwatch.GetTimestamp();
                ModReviewStateStore.Shared.RecordMergedReviewRun(
                    profile,
                    mergeDiff,
                    autoOpen: Config.Shared.EnablePostMergeReviewScreen);
                if (Config.Shared.EnablePostMergeReviewScreen) {
                    CodePatchAuditTracker.Shared.CloseInspector();
                }
                ModReviewTracker.Shared.NotifyChanged();
                CodePatchAuditTracker.Shared.Refresh(profile, trigger: "post-merge");
                reviewRunMs = Stopwatch.GetElapsedTime(tReview).TotalMilliseconds;
            }

            double csvPrepMs = 0;
            try {
                var tCsv = Stopwatch.GetTimestamp();
                var exportRequest = SaveEditorGameDataExporter.Shared.CreateRequest(
                    profile,
                    mergeOutput,
                    ModManager.ModsFolderPath,
                    tkRom,
                    pinwickChangelog,
                    pinwickGameDataNames);
                SaveEditorGameDataExporter.Shared.SchedulePostMergeExport(exportRequest);
                csvPrepMs = Stopwatch.GetElapsedTime(tCsv).TotalMilliseconds;
            }
            catch (Exception ex) {
                TkLog.Instance.LogWarning(ex, "[SaveEditorCsv] Could not schedule background save editor CSV export.");
            }

            var delta = Stopwatch.GetElapsedTime(startTime);
            TkLog.Instance.LogInformation(
                "[Perf] Merge breakdown: total={TotalMs:F0}ms (empty={EmptyMs:F0}ms, targets+pinwick={TargetsMs:F0}ms, mergeAsync={MergeMs:F0}ms, optimizer={OptMs:F0}ms, recordMerge={RecordMs:F0}ms, refresh={RefreshMs:F0}ms, reviewRun={ReviewMs:F0}ms, csvPrep={CsvPrepMs:F0}ms)",
                delta.TotalMilliseconds, emptyMs, targetsMs, mergeAsyncMs, optMs, recordMs, refreshMs, reviewRunMs, csvPrepMs);
            TkLog.Instance.LogInformation("Elapsed time: {TotalMilliseconds}ms", delta.TotalMilliseconds);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Merges exefs, subsdk and cheats
    /// </summary>
    /// <param name="profile"></param>
    /// <param name="ct"></param>
    public static void MergeBasic(TkProfile? profile = null, CancellationToken ct = default)
    {
        DirectoryHelper.DeleteTargetsFromDirectory(MergedOutputFolder, ["cheats", "exefs"],
            target => Path.GetExtension(target.AsSpan()) is not ".ips", recursive: true);

        ITkModWriter writer = new FolderModWriter(MergedOutputFolder);

        var startTime = Stopwatch.GetTimestamp();

        var targets = GetMergeTargets(profile)
            .ToArray();

        TkMerger.MergeCheats(writer, targets);
        TkMerger.MergeExeFs(writer, targets);
        TkMerger.MergeSubSdk(writer, targets);

        var delta = Stopwatch.GetElapsedTime(startTime);
        TkLog.Instance.LogInformation("Elapsed time: {TotalMilliseconds}ms", delta.TotalMilliseconds);
    }

    public static void EmptyMergeOutput(string outputPath, bool removeSaveEditorCsv = false)
    {
        SaveEditorGameDataExporter.Shared.CancelPending();
        MergeStateStore.Shared.InvalidateOutput(outputPath);
        DirectoryHelper.DeleteTargetsFromDirectory(outputPath, MergeOutputFolderTargets, recursive: true);
        if (removeSaveEditorCsv) {
            SaveEditorGameDataExporter.RemoveCsv(outputPath);
        }
        PendingMergeTracker.Shared.NotifyOutputInvalidated(outputPath);
    }

    private static bool IsActiveMergeOutput(string outputPath)
    {
        try {
            var activeOut = Path.GetFullPath(MergedOutputFolder.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var targetOut = Path.GetFullPath(outputPath.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(activeOut, targetOut, StringComparison.OrdinalIgnoreCase);
        }
        catch {
            return true;
        }
    }

    static TKMM()
    {
        TkChangelogBuilder.Init(RomProvider, BaseDirectory);
        
        var legacyDataFolder = Path.Combine(BaseDirectory, ".data");
        var dataFolder = Path.Combine(BaseDirectory, ".data2");
        
        if (Directory.Exists(legacyDataFolder)) {
            try {
                if (!TkSystemUpdater.UpdateToData2(dataFolder, legacyDataFolder)) {
                    goto SkipLegacyUpdate;
                }
                
                try {
                    Directory.Delete(legacyDataFolder, true);
                }
                catch (Exception ex) {
                    TkLog.Instance.LogError(ex, "Could not delete legacy data folder");
                }
            }
            catch (Exception ex) {
                TkLog.Instance.LogError(ex, "Failed to upgrade legacy data folder");
            }
        } 
        
    SkipLegacyUpdate:
        ModManager = TkModManager.Create(dataFolder);
        ModManagerStateSaver.AttachShared(ModManager);
        ModManager.CurrentProfile = ModManager.GetCurrentProfile();

        ModManager.PropertyChanged += static (_, e) => {
            if (e.PropertyName == nameof(TkModManager.CurrentProfile)) {
                MergeBasic();
            }
        };

        ReaderProvider = new TkModReaderProvider(ModManager, RomProvider);
        ReaderProvider.Register(new PatchRepairSevenZipModReader(ModManager, RomProvider, ReaderProvider));
        ReaderProvider.Register(new PatchRepairFolderModReader(ModManager, RomProvider));
        ReaderProvider.Register(new PatchRepairArchiveModReader(ModManager, RomProvider, ReaderProvider));
        ReaderProvider.Register(new GameBananaModReader(ReaderProvider));
        ReaderProvider.Register(new External7zModReader(ModManager, RomProvider, ReaderProvider));

        Span<string> hiddenSystemFolders = [".data", ".data2", ".layout"];
        DirectoryHelper.HideTargetsInDirectory(BaseDirectory, hiddenSystemFolders);

        if (Environment.ProcessPath is null) {
            return;
        }
        
        const string processName = "Tkmm";
        RegistryHelper.CreateGameBananaWebProtocol(processName, Environment.ProcessPath);
        RegistryHelper.CreateFileAssociations(processName, ".tkcl", Environment.ProcessPath);
    }

    public static bool ShouldUseRomfsLiteEx(TkProfile? profile = null)
    {
        profile ??= ModManager.GetCurrentProfile();

        if (HasRomfsLiteExFlag(profile)) {
            return true;
        }

        return Config.Shared.UseRomfslite && TkOptimizerStore.IsProfileEnabled(profile);
    }

    private static bool HasRomfsLiteExFlag(TkProfile profile)
    {
        return profile.Mods.Any(static profileMod => profileMod.IsEnabled && ModHasRomfsLiteExFlag(profileMod.Mod));
    }

    private static bool ModHasRomfsLiteExFlag(TkMod mod)
    {
        const string flagFileName = "romfsliteex.flag";

        var extrasFolder = Path.Combine(ModManager.ModsFolderPath, mod.Id.ToString(), "extras");
        if (!Directory.Exists(extrasFolder)) {
            return false;
        }

        return Directory.EnumerateFiles(extrasFolder)
            .Any(static file => Path.GetFileName(file).Equals(flagFileName, StringComparison.OrdinalIgnoreCase));
    }

    private static IEnumerable<TkChangelog> GetMergeTargets(TkProfile? profile = null, ITkRom? tkRom = null, string[]? locales = null)
        => GetMergeTargets(profile, tkRom, locales, out _, out _);

    private static IEnumerable<TkChangelog> GetMergeTargets(
        TkProfile? profile,
        ITkRom? tkRom,
        string[]? locales,
        out TkChangelog? pinwickChangelog,
        out IReadOnlyList<string> pinwickGameDataNames)
    {
        pinwickChangelog = null;
        pinwickGameDataNames = [];

        profile ??= ModManager.GetCurrentProfile();
        var optimizerId = TkOptimizerService.GetStaticId();

        var modTargets = TkModManager.GetMergeTargets(profile, mod => mod.Mod.Id != optimizerId);
        var disabledCodePatchKeys = CodePatchStateStore.Shared.GetDisabledSourceKeys(profile);
        if (disabledCodePatchKeys.Count > 0) {
            var disabledChangelogs = CodePatchAuditService.CollectDisabledChangelogs(profile, disabledCodePatchKeys, optimizerId);
            if (disabledChangelogs.Count > 0) {
                modTargets = modTargets.Select(cl => disabledChangelogs.Contains(cl)
                    ? CodePatchAuditService.CloneWithoutPatchFiles(cl)
                    : cl);
            }
        }

        var targets = modTargets
            .Append(TkOptimizerService.GetMod(profile));
        
        if (ModsEnabledMalsProvider.CreateDefaultMalsChangelog(Config.Shared.GameLanguage) is { } defaultMalsChangelog)
        {
            targets = targets.Prepend(defaultMalsChangelog);
        }

        if (tkRom is not null && Config.Shared.EnablePinwick)
        {
            var pinwickRootDir = Path.Combine(BaseDirectory, "pinwick");
            var legacySidecarFolder = Path.Combine(BaseDirectory, "pinwick-sidecars");
            var targetLocales = locales ?? [Config.Shared.GameLanguage];
            if (PinwickMergeProvider.CreatePinwickChangelog(
                profile,
                ModManager.ModsFolderPath,
                targetLocales,
                tkRom,
                out var generatedNames,
                legacySidecarFolder,
                pinwickRootDir,
                enableDebug: Config.Shared.EnablePinwickDebug,
                reviewState: ModReviewStateStore.Shared) is { } compiledPinwick)
            {
                pinwickChangelog = compiledPinwick;
                pinwickGameDataNames = generatedNames;
                targets = targets.Append(compiledPinwick);
            }
        }
        
        return targets;
    }

    public static async ValueTask ExportPackage(TkMod target, Stream output)
    {
        await Task.Run(() => {
            var modPath = Path.Combine(ModManager.ModsFolderPath, target.Id.ToString());
            TkPackWriter.Write(output, target);
            ZipFile.CreateFromDirectory(modPath, output);
        });
    }

    public static async ValueTask ExportRomfs(TkMod target, string outputFolderPath, CancellationToken ct = default)
    {
        TkProfile profile = new() {
            Mods = {
                new TkProfileMod(target)
            }
        };
        
        // Make sure the optimizer is disabled
        TkOptimizerStore.CreateStore(profile)
            .IsEnabled = false;

        await Merge(profile, mergeOutput: outputFolderPath, ct: ct);
        TkOptimizerStore.Remove(profile);
    }
}