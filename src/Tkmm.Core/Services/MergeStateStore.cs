using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Tkmm.Core.TkOptimizer;
using TkSharp.Core;
using TkSharp.Core.Models;

namespace Tkmm.Core.Services;

public enum PendingMergeReason
{
    None,
    New,
    ChangedSinceLastMerge,
    VersionUpdated,
    ContentUpdated,
    OptionsChanged
}

public sealed record PendingMergeStatus(
    Ulid ModId,
    PendingMergeReason Reason,
    string? PreviousVersion,
    string? CurrentVersion,
    bool IsChecked = true,
    bool IsSubmodule = false)
{
    public bool IsPending => Reason is not PendingMergeReason.None;

    public string TooltipText => IsSubmodule
        ? FormatSubmoduleTooltip()
        : FormatModTooltip();

    private string FormatModTooltip() => IsChecked
        ? Reason switch {
            PendingMergeReason.New => "Unmerged (new)",
            PendingMergeReason.ChangedSinceLastMerge => "Unmerged (changed)",
            PendingMergeReason.VersionUpdated => FormatVersionUpdate("Unmerged", PreviousVersion, CurrentVersion, suffix: null),
            PendingMergeReason.ContentUpdated => "Unmerged (files updated)",
            PendingMergeReason.OptionsChanged => "Unmerged (options changed)",
            _ => string.Empty
        }
        : Reason switch {
            PendingMergeReason.New => "Never merged (unchecked)",
            PendingMergeReason.ChangedSinceLastMerge => "Changed (unchecked)",
            PendingMergeReason.VersionUpdated => FormatVersionUpdate(null, PreviousVersion, CurrentVersion, suffix: "unchecked"),
            PendingMergeReason.ContentUpdated => "Updated (unchecked)",
            PendingMergeReason.OptionsChanged => "Options changed (unchecked)",
            _ => string.Empty
        };

    private string FormatSubmoduleTooltip() => IsChecked
        ? Reason switch {
            PendingMergeReason.New => "Unmerged (new)",
            PendingMergeReason.ChangedSinceLastMerge => "Unmerged (changed)",
            PendingMergeReason.VersionUpdated => FormatVersionUpdate("Unmerged", PreviousVersion, CurrentVersion, suffix: null),
            PendingMergeReason.ContentUpdated => "Unmerged (updated)",
            _ => string.Empty
        }
        : Reason switch {
            PendingMergeReason.New => "Never merged (unchecked)",
            PendingMergeReason.ChangedSinceLastMerge => "Changed (unchecked)",
            PendingMergeReason.VersionUpdated => FormatVersionUpdate(null, PreviousVersion, CurrentVersion, suffix: "unchecked"),
            PendingMergeReason.ContentUpdated => "Updated (unchecked)",
            _ => string.Empty
        };

    private static string FormatVersionUpdate(string? prefix, string? oldVer, string? newVer, string? suffix)
    {
        var oldLabel = NormalizeVersionLabel(oldVer);
        var newLabel = NormalizeVersionLabel(newVer);

        string versionPart;
        if (oldLabel is not null && newLabel is not null && !oldLabel.Equals(newLabel, StringComparison.OrdinalIgnoreCase)) {
            versionPart = $"{oldLabel} -> {newLabel}";
        }
        else if (newLabel is not null) {
            versionPart = newLabel;
        }
        else {
            versionPart = "updated";
        }

        if (string.IsNullOrEmpty(prefix)) {
            return string.IsNullOrEmpty(suffix) ? versionPart : $"{versionPart} ({suffix})";
        }

        return string.IsNullOrEmpty(suffix)
            ? $"{prefix} ({versionPart})"
            : $"{prefix} ({versionPart}, {suffix})";
    }

    private static string? NormalizeVersionLabel(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) {
            return null;
        }

        var trimmed = version.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V')) {
            trimmed = trimmed[1..].Trim();
        }

        return trimmed.Length > 0 ? $"v{trimmed}" : null;
    }
}

public sealed class MergedModSnapshot
{
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string ContentSignature { get; set; } = string.Empty;
    public string OptionsSignature { get; set; } = string.Empty;
}

public sealed class MergeHistoryOptionEntry
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
}

public sealed class MergeHistoryModEntry
{
    public int Order { get; set; }
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public List<MergeHistoryOptionEntry> EnabledOptions { get; set; } = [];
}

public sealed class MergeHistoryDiff
{
    public DateTime? PreviousMergedAtUtc { get; set; }
    public List<string> AddedMods { get; set; } = [];
    public List<string> RemovedMods { get; set; } = [];
    public List<string> VersionChangedMods { get; set; } = [];
    public List<string> OptionChanges { get; set; } = [];
    public bool OrderChanged { get; set; }
    public bool SettingsChanged { get; set; }
}

public sealed class MergeHistoryEntry
{
    public DateTime MergedAtUtc { get; set; }
    public string MergedAtLocal { get; set; } = string.Empty;
    public string ProfileName { get; set; } = string.Empty;
    public string OutputPath { get; set; } = string.Empty;
    public string EffectiveSettings { get; set; } = string.Empty;
    public int EnabledModCount { get; set; }
    public List<MergeHistoryModEntry> Mods { get; set; } = [];
    public MergeHistoryDiff? DiffFromPrevious { get; set; }
}

public sealed class MergedOptionSnapshot
{
    public string Name { get; set; } = string.Empty;
    public string ModVersion { get; set; } = string.Empty;
    public string ContentSignature { get; set; } = string.Empty;
}

public sealed record ModDirtyState(
    Ulid ModId,
    bool IsCheckboxDirty,
    bool IsOptionsDirty,
    bool IsOrderDirty,
    bool IsContentDirty,
    string? CheckboxTooltip,
    string? OptionsTooltip,
    string? RowTooltip)
{
    public bool IsAnyDirty => IsCheckboxDirty || IsOptionsDirty || IsOrderDirty || IsContentDirty;
}

public sealed record OptionDirtyState(
    Ulid OptionId,
    bool IsToggleDirty,
    bool IsContentDirty,
    string? ToggleTooltip,
    string? RowTooltip)
{
    public bool IsAnyDirty => IsToggleDirty || IsContentDirty;
}

public sealed record StackDirtyState(
    bool IsDirty,
    bool OutputIntact,
    string ButtonTooltip,
    IReadOnlyDictionary<Ulid, ModDirtyState> Mods,
    IReadOnlyDictionary<Ulid, OptionDirtyState> Options,
    int RemovedMergedModCount,
    bool SettingsChanged)
{
    public static readonly StackDirtyState Clean = new(
        IsDirty: false,
        OutputIntact: true,
        ButtonTooltip: string.Empty,
        Mods: new Dictionary<Ulid, ModDirtyState>(),
        Options: new Dictionary<Ulid, OptionDirtyState>(),
        RemovedMergedModCount: 0,
        SettingsChanged: false);
}

public sealed record MergeRunDiffSummary(
    DateTime MergedAtUtc,
    bool HadPreviousMerge,
    HashSet<string> NewOrChangedModIds,
    HashSet<string> NewOrChangedOptionIds);

public sealed class OutputMergeSnapshot
{
    public DateTime MergedAtUtc { get; set; }
    public bool IsSeededBaseline { get; set; }
    public bool IsVerified { get; set; }
    public List<string> MergedModOrder { get; set; } = [];
    public string EffectiveSettingsSignature { get; set; } = string.Empty;
    public Dictionary<string, long> OutputFiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, MergedModSnapshot> MergedMods { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, MergedOptionSnapshot> MergedOptions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class MergeStateData
{
    public Dictionary<string, OutputMergeSnapshot> Outputs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, MergedModSnapshot> EverMergedMods { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool EverMergedInitialized { get; set; }
    public Dictionary<string, MergedOptionSnapshot> EverMergedOptions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool EverMergedOptionsInitialized { get; set; }
}

[JsonSerializable(typeof(MergeStateData))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class MergeStateJsonContext : JsonSerializerContext;

[JsonSerializable(typeof(MergeHistoryEntry))]
[JsonSourceGenerationOptions(WriteIndented = false, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal partial class MergeHistoryJsonContext : JsonSerializerContext;

/// <summary>
/// Persists the last merged mod and submodule (option) set per merge output folder — plus
/// ever-merged history for unchecked "radar" mods and submodules — in .data2/merge-state.json
/// without modifying TkSharp's state.db schema.
/// </summary>
public sealed partial class MergeStateStore
{
    public const string HistoryFileName = "merge-history.jsonl";
    private const int MaxHistoryEntries = 250;

    private static readonly Lock SyncLock = new();
    private static MergeStateStore? _shared;

    private readonly string _filePath;
    private readonly string _modsFolderPath;
    private readonly Dictionary<Ulid, string> _contentSignatureCache = [];
    private readonly Dictionary<(Ulid ModId, Ulid OptionId), string> _optionSignatureCache = [];
    private MergeStateData _data;

    [GeneratedRegex(@"\((v\d+(?:\.\d+)*[a-z]?)\)|\b(v\d+(?:\.\d+)*[a-z]?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OptionVersionRegex();

    public static MergeStateStore Shared => _shared ??= new MergeStateStore(
        Path.Combine(TKMM.BaseDirectory, ".data2", "merge-state.json"),
        TKMM.ModManager.ModsFolderPath);

    public string DataHistoryFilePath => Path.Combine(
        Path.GetDirectoryName(_filePath) ?? TKMM.BaseDirectory,
        HistoryFileName);

    public static string GetOutputHistoryPath(string? mergeOutputFolder = null)
        => Path.Combine(mergeOutputFolder ?? TKMM.MergedOutputFolder, HistoryFileName);

    public MergeStateStore(string filePath, string modsFolderPath)
    {
        _filePath = filePath;
        _modsFolderPath = modsFolderPath;
        _data = Load(filePath);
    }

    public void InvalidateContentSignature(Ulid modId)
    {
        lock (SyncLock) {
            _contentSignatureCache.Remove(modId);
            foreach (var key in _optionSignatureCache.Keys.Where(k => k.ModId == modId).ToList()) {
                _optionSignatureCache.Remove(key);
            }
        }
    }

    public static string FormatEffectiveSettingsSignature(
        bool enablePinwick,
        bool enablePinwickDebug,
        bool mergeAllMalsLocales,
        string gameLanguage,
        bool useRomfsLiteEx,
        string optimizerSignature,
        string disabledCodePatchesSignature = "")
    {
        bool effectiveDebug = enablePinwick && enablePinwickDebug;
        var baseSig = $"pinwick={enablePinwick};debug={effectiveDebug};allLocales={mergeAllMalsLocales};lang={gameLanguage};romfslite={useRomfsLiteEx};opt={optimizerSignature}";
        return string.IsNullOrEmpty(disabledCodePatchesSignature)
            ? baseSig
            : $"{baseSig};disabledCodePatches={disabledCodePatchesSignature}";
    }

    public static string ComputeEffectiveSettingsSignature(TkProfile profile)
    {
        var cfg = Config.Shared;
        bool useRomfsLiteEx = TKMM.ShouldUseRomfsLiteEx(profile);
        string optSig = TkOptimizerStore.GetProfileSignature(profile);
        string disabledCodePatchesSig = CodePatchStateStore.Shared.GetDisabledPatchesSignature(profile, TkOptimizerService.GetStaticId());
        return FormatEffectiveSettingsSignature(
            cfg.EnablePinwick,
            cfg.EnablePinwickDebug,
            cfg.MergeAllMalsLocales,
            cfg.GameLanguage,
            useRomfsLiteEx,
            optSig,
            disabledCodePatchesSig);
    }

    public void InvalidateOutput(string? mergeOutputFolder = null)
    {
        var outputKey = NormalizeOutputKey(mergeOutputFolder ?? TKMM.MergedOutputFolder);
        lock (SyncLock) {
            if (_data.Outputs.TryGetValue(outputKey, out var existing)) {
                existing.IsVerified = false;
                SaveUnsafe();
            }
        }
    }

    /// <summary>
    /// Returns true if this exact mod version has been included in a recorded merge at least once.
    /// Used by the 3-state crash-warning triangle to tone down from bright red (never merged)
    /// to softer red (merged, not yet marked proven working).
    /// </summary>
    public bool HasEverMergedModVersion(TkMod mod)
    {
        var modKey = mod.Id.ToString();
        var curVer = ModReviewStateStore.GetModVersionKey(mod);
        lock (SyncLock) {
            if (_data.EverMergedMods.TryGetValue(modKey, out var everSnap)
                && string.Equals(ModReviewStateStore.NormalizeVersionKey(everSnap.Version), curVer, StringComparison.OrdinalIgnoreCase)) {
                return true;
            }

            foreach (var output in _data.Outputs.Values) {
                if (output.MergedMods.TryGetValue(modKey, out var mergedSnap)
                    && string.Equals(ModReviewStateStore.NormalizeVersionKey(mergedSnap.Version), curVer, StringComparison.OrdinalIgnoreCase)) {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Returns true if this exact option version has been included in a recorded merge at least once.
    /// When the option carries its own version tag (e.g. "(v27)"), compares that tag; otherwise
    /// checks that both the option was merged and the parent mod version matches.
    /// </summary>
    public bool HasEverMergedOptionVersion(TkMod mod, TkModOption option)
    {
        var optKey = option.Id.ToString();
        var curTag = ModReviewStateStore.ExtractOptionVersionTag(option.Name);
        var curVer = ModReviewStateStore.GetOptionVersionKey(mod, option);

        lock (SyncLock) {
            bool MatchesOptionSnapshot(MergedOptionSnapshot snap)
            {
                if (curTag is not null) {
                    var snapTag = ModReviewStateStore.ExtractOptionVersionTag(snap.Name);
                    return snapTag is not null
                        && string.Equals(ModReviewStateStore.NormalizeVersionKey(snapTag), curVer, StringComparison.OrdinalIgnoreCase);
                }

                // Option has no independent version tag: prefer the parent mod version recorded on this option snapshot;
                // fall back to EverMergedMods only for legacy pre-cc.18 snapshots that lacked ModVersion.
                var modVer = ModReviewStateStore.GetModVersionKey(mod);
                if (!string.IsNullOrWhiteSpace(snap.ModVersion)) {
                    return string.Equals(ModReviewStateStore.NormalizeVersionKey(snap.ModVersion), modVer, StringComparison.OrdinalIgnoreCase);
                }

                var modKey = mod.Id.ToString();
                return _data.EverMergedMods.TryGetValue(modKey, out var modSnap)
                    && string.Equals(ModReviewStateStore.NormalizeVersionKey(modSnap.Version), modVer, StringComparison.OrdinalIgnoreCase);
            }

            if (_data.EverMergedOptions.TryGetValue(optKey, out var everOpt) && MatchesOptionSnapshot(everOpt)) {
                return true;
            }

            foreach (var output in _data.Outputs.Values) {
                if (output.MergedOptions.TryGetValue(optKey, out var mergedOpt) && MatchesOptionSnapshot(mergedOpt)) {
                    return true;
                }
            }

            return false;
        }
    }

    public MergeRunDiffSummary RecordMerge(TkProfile profile, string? mergeOutputFolder = null, string? effectiveSettingsOverride = null)
    {
        var outputPath = mergeOutputFolder ?? TKMM.MergedOutputFolder;
        var outputKey = NormalizeOutputKey(outputPath);
        var mergedMods = new Dictionary<string, MergedModSnapshot>(StringComparer.OrdinalIgnoreCase);
        var mergedOptions = new Dictionary<string, MergedOptionSnapshot>(StringComparer.OrdinalIgnoreCase);
        var mergedOrder = new List<string>();
        var historyMods = new List<MergeHistoryModEntry>();
        var effectiveSettings = effectiveSettingsOverride ?? ComputeEffectiveSettingsSignature(profile);
        var outputFiles = CaptureMergedOutputFiles(outputPath);
        var nowUtc = DateTime.UtcNow;
        var nowLocal = DateTimeOffset.Now;
        var newOrChangedModIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var newOrChangedOptionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hadPreviousMerge = false;

        MergeHistoryEntry? historyEntry = null;

        lock (SyncLock) {
            _data.Outputs.TryGetValue(outputKey, out var previousOutputSnapshot);

            int order = 0;
            foreach (var profileMod in profile.Mods) {
                if (!profileMod.IsEnabled) {
                    continue;
                }

                order++;
                var modId = profileMod.Mod.Id;
                _contentSignatureCache.Remove(modId);
                foreach (var key in _optionSignatureCache.Keys.Where(k => k.ModId == modId).ToList()) {
                    _optionSignatureCache.Remove(key);
                }

                var snap = BuildSnapshotUnsafe(profileMod);
                var modKey = modId.ToString();
                mergedOrder.Add(modKey);
                mergedMods[modKey] = snap;
                _data.EverMergedMods[modKey] = snap;

                var enabledOpts = new List<MergeHistoryOptionEntry>();
                foreach (var group in profileMod.Mod.OptionGroups) {
                    if (!profileMod.SelectedOptions.TryGetValue(group, out var selectedSet)) {
                        continue;
                    }
                    foreach (var opt in group.Options) {
                        if (!selectedSet.Contains(opt)) {
                            continue;
                        }
                        var optSnap = BuildOptionSnapshotUnsafe(profileMod.Mod, opt);
                        var optKey = opt.Id.ToString();
                        mergedOptions[optKey] = optSnap;
                        _data.EverMergedOptions[optKey] = optSnap;
                        enabledOpts.Add(new MergeHistoryOptionEntry {
                            Id = optKey,
                            Name = (opt.Name ?? string.Empty).Trim()
                        });
                    }
                }

                // Include any selected options not found via OptionGroups iteration order
                foreach (var (_, selectedSet) in profileMod.SelectedOptions) {
                    foreach (var opt in selectedSet) {
                        var optKey = opt.Id.ToString();
                        if (mergedOptions.ContainsKey(optKey)) {
                            continue;
                        }
                        var optSnap = BuildOptionSnapshotUnsafe(profileMod.Mod, opt);
                        mergedOptions[optKey] = optSnap;
                        _data.EverMergedOptions[optKey] = optSnap;
                        enabledOpts.Add(new MergeHistoryOptionEntry {
                            Id = optKey,
                            Name = (opt.Name ?? string.Empty).Trim()
                        });
                    }
                }

                historyMods.Add(new MergeHistoryModEntry {
                    Order = order,
                    Id = modKey,
                    Name = (profileMod.Mod.Name ?? string.Empty).Trim(),
                    Version = snap.Version,
                    EnabledOptions = enabledOpts
                });
            }

            var outputHistoryPath = GetOutputHistoryPath(outputPath);
            var previousHistory = TryReadLastHistoryEntry(outputHistoryPath, outputKey)
                ?? TryReadLastHistoryEntry(DataHistoryFilePath, outputKey);

            // Compute exact per-mod and per-option "New vs Carried" sets against the prior merge.
            if (previousOutputSnapshot is not null && !previousOutputSnapshot.IsSeededBaseline) {
                hadPreviousMerge = true;
                foreach (var (modKey, curMod) in mergedMods) {
                    if (!previousOutputSnapshot.MergedMods.TryGetValue(modKey, out var prevMod)
                        || !string.Equals(prevMod.Version, curMod.Version, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(prevMod.ContentSignature, curMod.ContentSignature, StringComparison.Ordinal)) {
                        newOrChangedModIds.Add(modKey);
                    }
                }

                foreach (var (optKey, curOpt) in mergedOptions) {
                    if (!previousOutputSnapshot.MergedOptions.TryGetValue(optKey, out var prevOpt)
                        || !string.Equals(prevOpt.Name, curOpt.Name, StringComparison.Ordinal)
                        || !string.Equals(prevOpt.ContentSignature, curOpt.ContentSignature, StringComparison.Ordinal)) {
                        newOrChangedOptionIds.Add(optKey);
                    }
                }
            }
            else if (previousHistory is not null) {
                hadPreviousMerge = true;
                var prevHistMods = previousHistory.Mods.ToDictionary(static m => m.Id, StringComparer.OrdinalIgnoreCase);
                var prevHistOpts = previousHistory.Mods
                    .SelectMany(static m => m.EnabledOptions)
                    .ToDictionary(static o => o.Id, StringComparer.OrdinalIgnoreCase);

                foreach (var curMod in historyMods) {
                    if (!prevHistMods.TryGetValue(curMod.Id, out var pm)
                        || !string.Equals(pm.Version, curMod.Version, StringComparison.OrdinalIgnoreCase)) {
                        newOrChangedModIds.Add(curMod.Id);
                    }

                    foreach (var curOpt in curMod.EnabledOptions) {
                        if (!prevHistOpts.TryGetValue(curOpt.Id, out var po)
                            || !string.Equals(po.Name, curOpt.Name, StringComparison.Ordinal)) {
                            newOrChangedOptionIds.Add(curOpt.Id);
                        }
                    }
                }
            }
            else {
                foreach (var modKey in mergedMods.Keys) {
                    newOrChangedModIds.Add(modKey);
                }
                foreach (var optKey in mergedOptions.Keys) {
                    newOrChangedOptionIds.Add(optKey);
                }
            }

            var diff = BuildHistoryDiff(previousHistory, previousOutputSnapshot, historyMods, effectiveSettings);

            historyEntry = new MergeHistoryEntry {
                MergedAtUtc = nowUtc,
                MergedAtLocal = nowLocal.ToString("O"),
                ProfileName = (profile.Name ?? string.Empty).Trim(),
                OutputPath = outputPath,
                EffectiveSettings = effectiveSettings,
                EnabledModCount = historyMods.Count,
                Mods = historyMods,
                DiffFromPrevious = diff
            };

            _data.EverMergedInitialized = true;
            _data.EverMergedOptionsInitialized = true;
            _data.Outputs[outputKey] = new OutputMergeSnapshot {
                MergedAtUtc = nowUtc,
                IsSeededBaseline = false,
                IsVerified = true,
                MergedModOrder = mergedOrder,
                EffectiveSettingsSignature = effectiveSettings,
                OutputFiles = outputFiles,
                MergedMods = mergedMods,
                MergedOptions = mergedOptions
            };

            SaveUnsafe();
            AppendHistoryLineUnsafe(DataHistoryFilePath, historyEntry);
            if (!string.Equals(NormalizeOutputKey(DataHistoryFilePath), NormalizeOutputKey(outputHistoryPath), StringComparison.OrdinalIgnoreCase)) {
                AppendHistoryLineUnsafe(outputHistoryPath, historyEntry);
            }
        }

        if (historyEntry is not null) {
            var modListSummary = historyEntry.Mods.Count == 0
                ? "(none)"
                : string.Join(", ", historyEntry.Mods.Select(static m => {
                    var label = FormatModLabel(m.Name, m.Version);
                    return m.EnabledOptions.Count > 0
                        ? $"{label} [{m.EnabledOptions.Count} opt: {string.Join("; ", m.EnabledOptions.Select(static o => o.Name))}]"
                        : label;
                }));
            TkLog.Instance.LogInformation(
                "[MergeHistory] Merged profile '{Profile}' ({Count} enabled mods) -> '{Output}': {Mods}",
                historyEntry.ProfileName, historyEntry.EnabledModCount, outputPath, modListSummary);
        }

        return new MergeRunDiffSummary(nowUtc, hadPreviousMerge, newOrChangedModIds, newOrChangedOptionIds);
    }

    public string ComputeCurrentRecipeSignature(
        TkProfile? profile,
        string? effectiveSettingsOverride = null)
    {
        if (profile is null) {
            return string.Empty;
        }

        var sb = new StringBuilder(256);
        sb.Append("cfg=").Append(effectiveSettingsOverride ?? ComputeEffectiveSettingsSignature(profile)).Append('\n');

        lock (SyncLock) {
            foreach (var pm in profile.Mods) {
                if (!pm.IsEnabled) {
                    continue;
                }

                var snap = BuildSnapshotUnsafe(pm);
                sb.Append(pm.Mod.Id).Append('|')
                    .Append(snap.Version).Append('|')
                    .Append(snap.ContentSignature).Append('|')
                    .Append(snap.OptionsSignature).Append('\n');
            }
        }

        return sb.ToString();
    }

    public StackDirtyState ComputeStackDirtyState(
        TkProfile? profile,
        string? mergeOutputFolder = null,
        string? effectiveSettingsOverride = null)
    {
        var modDirty = new Dictionary<Ulid, ModDirtyState>();
        var optDirty = new Dictionary<Ulid, OptionDirtyState>();
        if (profile is null) {
            return StackDirtyState.Clean;
        }

        var outputPath = mergeOutputFolder ?? TKMM.MergedOutputFolder;
        var outputKey = NormalizeOutputKey(outputPath);
        var currentSettings = effectiveSettingsOverride ?? ComputeEffectiveSettingsSignature(profile);

        lock (SyncLock) {
            if (!_data.Outputs.TryGetValue(outputKey, out var outputSnapshot)
                || !HasIntactMergedOutputUnsafe(outputPath, outputSnapshot)) {
                return new StackDirtyState(
                    IsDirty: true,
                    OutputIntact: false,
                    ButtonTooltip: "Apply Changes (output cleared or not yet merged)",
                    Mods: modDirty,
                    Options: optDirty,
                    RemovedMergedModCount: 0,
                    SettingsChanged: false);
            }

            var currentEnabledOrder = new List<string>();
            var presentModIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var pm in profile.Mods) {
                var key = pm.Mod.Id.ToString();
                presentModIds.Add(key);
                if (pm.IsEnabled) {
                    currentEnabledOrder.Add(key);
                }
            }

            var movedIds = FindMovedIds(outputSnapshot.MergedModOrder, currentEnabledOrder);

            int toggledCount = 0;
            int updatedCount = 0;
            int optionsChangedCount = 0;
            int movedCount = movedIds.Count;

            foreach (var profileMod in profile.Mods) {
                var mod = profileMod.Mod;
                var modKey = mod.Id.ToString();
                bool wasMerged = outputSnapshot.MergedMods.TryGetValue(modKey, out var mergedMod);
                bool isEnabled = profileMod.IsEnabled;

                bool checkboxDirty = false;
                bool optionsDirty = false;
                bool orderDirty = false;
                bool contentDirty = false;
                string? checkboxTip = null;
                string? optionsTip = null;
                string? rowTip = null;

                if (isEnabled != wasMerged) {
                    checkboxDirty = true;
                    checkboxTip = isEnabled ? "Enabled since last merge" : "Disabled since last merge";
                    toggledCount++;
                }
                else if (isEnabled && wasMerged && mergedMod is not null) {
                    var current = BuildSnapshotUnsafe(profileMod);

                    if (!string.Equals(mergedMod.Version, current.Version, StringComparison.OrdinalIgnoreCase)) {
                        contentDirty = true;
                        var prevLbl = NormalizeVersionShort(mergedMod.Version);
                        var curLbl = NormalizeVersionShort(current.Version);
                        rowTip = (prevLbl is not null && curLbl is not null)
                            ? $"Updated {prevLbl} -> {curLbl}"
                            : "Updated since last merge";
                        updatedCount++;
                    }
                    else if (!string.Equals(mergedMod.ContentSignature, current.ContentSignature, StringComparison.Ordinal)) {
                        contentDirty = true;
                        rowTip = "Files updated since last merge";
                        updatedCount++;
                    }

                    bool optSelectionChanged = !string.Equals(mergedMod.OptionsSignature, current.OptionsSignature, StringComparison.Ordinal);
                    bool anySelectedOptContentChanged = false;

                    foreach (var group in mod.OptionGroups) {
                        profileMod.SelectedOptions.TryGetValue(group, out var selectedSet);
                        foreach (var opt in group.Options) {
                            bool optChecked = selectedSet is not null && selectedSet.Contains(opt);
                            var optKey = opt.Id.ToString();
                            bool wasOptMerged = outputSnapshot.MergedOptions.TryGetValue(optKey, out var mergedOpt);

                            bool optToggleDirty = optChecked != wasOptMerged;
                            bool optContentDirty = false;
                            string? optToggleTip = optToggleDirty
                                ? (optChecked ? "Enabled since last merge" : "Disabled since last merge")
                                : null;
                            string? optRowTip = null;

                            if (!optToggleDirty && optChecked && wasOptMerged && mergedOpt is not null) {
                                var curOpt = BuildOptionSnapshotUnsafe(mod, opt);
                                if (!string.Equals(mergedOpt.ContentSignature, curOpt.ContentSignature, StringComparison.Ordinal)) {
                                    optContentDirty = true;
                                    anySelectedOptContentChanged = true;
                                    var prevVer = ExtractOptionVersion(mergedOpt.Name);
                                    var curVer = ExtractOptionVersion(curOpt.Name);
                                    optRowTip = VersionDiffers(prevVer, curVer)
                                        ? $"Updated {prevVer} -> {curVer}"
                                        : "Updated since last merge";
                                }
                            }

                            if (optToggleDirty || optContentDirty) {
                                optDirty[opt.Id] = new OptionDirtyState(
                                    opt.Id, optToggleDirty, optContentDirty, optToggleTip, optRowTip);
                            }
                        }
                    }

                    if (optSelectionChanged || anySelectedOptContentChanged) {
                        optionsDirty = true;
                        optionsTip = "Options changed since last merge";
                        optionsChangedCount++;
                    }

                    if (movedIds.Contains(modKey)) {
                        orderDirty = true;
                        rowTip = string.IsNullOrEmpty(rowTip)
                            ? "Moved in load order"
                            : $"{rowTip}; moved in load order";
                    }
                }

                if (checkboxDirty || optionsDirty || orderDirty || contentDirty) {
                    modDirty[mod.Id] = new ModDirtyState(
                        mod.Id,
                        checkboxDirty,
                        optionsDirty,
                        orderDirty,
                        contentDirty,
                        checkboxTip,
                        optionsTip,
                        rowTip);
                }
            }

            int removedCount = 0;
            foreach (var mergedKey in outputSnapshot.MergedMods.Keys) {
                if (!presentModIds.Contains(mergedKey)) {
                    removedCount++;
                }
            }

            bool settingsChanged = !string.Equals(
                outputSnapshot.EffectiveSettingsSignature ?? string.Empty,
                currentSettings,
                StringComparison.Ordinal);

            bool isDirty = removedCount > 0 || settingsChanged || modDirty.Count > 0;
            if (!isDirty) {
                return StackDirtyState.Clean;
            }

            List<string> summaryParts = [];
            if (toggledCount > 0) summaryParts.Add($"{toggledCount} {(toggledCount == 1 ? "mod" : "mods")} toggled");
            if (updatedCount > 0) summaryParts.Add($"{updatedCount} updated");
            if (optionsChangedCount > 0) summaryParts.Add($"{optionsChangedCount} {(optionsChangedCount == 1 ? "option group" : "option groups")} changed");
            if (movedCount > 0) summaryParts.Add("load order changed");
            if (removedCount > 0) summaryParts.Add($"{removedCount} {(removedCount == 1 ? "mod" : "mods")} removed");
            if (settingsChanged) summaryParts.Add("merge settings changed");

            string buttonTip = summaryParts.Count > 0
                ? $"Apply Changes ({string.Join(", ", summaryParts)})"
                : "Apply Changes";

            return new StackDirtyState(
                IsDirty: true,
                OutputIntact: true,
                ButtonTooltip: buttonTip,
                Mods: modDirty,
                Options: optDirty,
                RemovedMergedModCount: removedCount,
                SettingsChanged: settingsChanged);
        }
    }

    private static Dictionary<string, long> CaptureMergedOutputFiles(string outputPath)
    {
        var files = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(outputPath) || !Directory.Exists(outputPath)) {
            return files;
        }

        foreach (var target in TKMM.MergeOutputFolderTargets) {
            var targetPath = Path.Combine(outputPath, target);
            try {
                if (File.Exists(targetPath)) {
                    var info = new FileInfo(targetPath);
                    files[target] = info.Length;
                }
                else if (Directory.Exists(targetPath)) {
                    foreach (var file in Directory.EnumerateFiles(targetPath, "*", SearchOption.AllDirectories)) {
                        var rel = Path.GetRelativePath(outputPath, file).Replace('\\', '/');
                        files[rel] = new FileInfo(file).Length;
                    }
                }
            }
            catch {
                // Ignore unreadable paths; missing entries will fail integrity check below.
            }
        }

        return files;
    }

    private static bool HasIntactMergedOutputUnsafe(string outputPath, OutputMergeSnapshot snapshot)
    {
        if (!snapshot.IsVerified || snapshot.IsSeededBaseline) {
            return false;
        }

        if (snapshot.OutputFiles is null || snapshot.OutputFiles.Count == 0) {
            return snapshot.MergedModOrder.Count == 0 && snapshot.MergedMods.Count == 0;
        }

        if (string.IsNullOrWhiteSpace(outputPath) || !Directory.Exists(outputPath)) {
            return false;
        }

        foreach (var (relPath, expectedLength) in snapshot.OutputFiles) {
            var fullPath = Path.Combine(outputPath, relPath.Replace('/', Path.DirectorySeparatorChar));
            try {
                var info = new FileInfo(fullPath);
                if (!info.Exists || info.Length != expectedLength) {
                    return false;
                }
            }
            catch {
                return false;
            }
        }

        return true;
    }

    private static HashSet<string> FindMovedIds(IReadOnlyList<string> oldOrder, IReadOnlyList<string> newOrder)
    {
        var moved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (oldOrder.Count == 0 || newOrder.Count == 0) {
            return moved;
        }

        var oldIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < oldOrder.Count; i++) {
            oldIndex.TryAdd(oldOrder[i], i);
        }

        var commonNew = new List<(string Id, int OldPos)>();
        foreach (var id in newOrder) {
            if (oldIndex.TryGetValue(id, out var pos)) {
                commonNew.Add((id, pos));
            }
        }

        int n = commonNew.Count;
        if (n <= 1) {
            return moved;
        }

        // Longest Increasing Subsequence over OldPos: elements outside the LIS are the minimal moved set.
        var dp = new int[n];
        var prev = new int[n];
        int bestLen = 0;
        int bestEnd = 0;

        for (int i = 0; i < n; i++) {
            dp[i] = 1;
            prev[i] = -1;
            for (int j = 0; j < i; j++) {
                if (commonNew[j].OldPos < commonNew[i].OldPos && dp[j] + 1 > dp[i]) {
                    dp[i] = dp[j] + 1;
                    prev[i] = j;
                }
            }
            if (dp[i] > bestLen) {
                bestLen = dp[i];
                bestEnd = i;
            }
        }

        if (bestLen == n) {
            return moved;
        }

        var inLis = new bool[n];
        for (int cur = bestEnd; cur != -1; cur = prev[cur]) {
            inLis[cur] = true;
        }

        for (int i = 0; i < n; i++) {
            if (!inLis[i]) {
                moved.Add(commonNew[i].Id);
            }
        }

        return moved;
    }

    private static string? NormalizeVersionShort(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) {
            return null;
        }

        var trimmed = version.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V')) {
            trimmed = trimmed[1..].Trim();
        }

        return trimmed.Length > 0 ? $"v{trimmed}" : null;
    }

    public Dictionary<Ulid, PendingMergeStatus> ComputePending(TkProfile? profile, string? mergeOutputFolder = null)
        => ComputeAllPending(profile, mergeOutputFolder).Mods;

    public (Dictionary<Ulid, PendingMergeStatus> Mods, Dictionary<Ulid, PendingMergeStatus> Options) ComputeAllPending(
        TkProfile? profile, string? mergeOutputFolder = null)
    {
        var modResult = new Dictionary<Ulid, PendingMergeStatus>();
        var optResult = new Dictionary<Ulid, PendingMergeStatus>();
        if (profile is null) {
            return (modResult, optResult);
        }

        var outputPath = mergeOutputFolder ?? TKMM.MergedOutputFolder;
        var outputKey = NormalizeOutputKey(outputPath);

        lock (SyncLock) {
            if (!_data.Outputs.TryGetValue(outputKey, out var outputSnapshot)) {
                outputSnapshot = SeedBaselineIfOutputExistsUnsafe(profile, outputPath, outputKey);
            }

            if (!_data.EverMergedInitialized && outputSnapshot is not null) {
                InitializeEverMergedBaselineUnsafe(profile, outputSnapshot);
            }

            if (!_data.EverMergedOptionsInitialized && outputSnapshot is not null) {
                InitializeEverMergedOptionsBaselineUnsafe(profile, outputSnapshot);
            }

            foreach (var profileMod in profile.Mods) {
                var mod = profileMod.Mod;
                var modKey = mod.Id.ToString();

                if (profileMod.IsEnabled) {
                    if (outputSnapshot is null || !outputSnapshot.MergedMods.TryGetValue(modKey, out var merged)) {
                        var reason = outputSnapshot?.IsSeededBaseline == true
                            ? PendingMergeReason.ChangedSinceLastMerge
                            : PendingMergeReason.New;
                        string? prevVersion = null;

                        if (_data.EverMergedMods.TryGetValue(modKey, out var everSnap)) {
                            var cur = BuildSnapshotUnsafe(profileMod);
                            if (!string.Equals(everSnap.Version, cur.Version, StringComparison.OrdinalIgnoreCase)) {
                                reason = PendingMergeReason.VersionUpdated;
                                prevVersion = everSnap.Version;
                            }
                        }

                        modResult[mod.Id] = new PendingMergeStatus(mod.Id, reason, prevVersion, mod.Version, IsChecked: true);
                    }
                    else {
                        var current = BuildSnapshotUnsafe(profileMod);
                        if (!string.Equals(merged.Version, current.Version, StringComparison.OrdinalIgnoreCase)) {
                            modResult[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.VersionUpdated, merged.Version, current.Version, IsChecked: true);
                        }
                        else if (!string.Equals(merged.ContentSignature, current.ContentSignature, StringComparison.Ordinal)) {
                            modResult[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.ContentUpdated, merged.Version, current.Version, IsChecked: true);
                        }
                        else if (!string.Equals(merged.OptionsSignature, current.OptionsSignature, StringComparison.Ordinal)) {
                            modResult[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.OptionsChanged, merged.Version, current.Version, IsChecked: true);
                        }
                    }
                }
                else {
                    // Unchecked "radar" mod: dim indicator only if never merged or changed since the last time it was merged.
                    if (!_data.EverMergedMods.TryGetValue(modKey, out var everMerged)) {
                        var reason = outputSnapshot is not null
                            ? PendingMergeReason.ChangedSinceLastMerge
                            : PendingMergeReason.New;
                        modResult[mod.Id] = new PendingMergeStatus(mod.Id, reason, null, mod.Version, IsChecked: false);
                    }
                    else {
                        var current = BuildSnapshotUnsafe(profileMod);
                        if (!string.Equals(everMerged.Version, current.Version, StringComparison.OrdinalIgnoreCase)) {
                            modResult[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.VersionUpdated, everMerged.Version, current.Version, IsChecked: false);
                        }
                        else if (!string.Equals(everMerged.ContentSignature, current.ContentSignature, StringComparison.Ordinal)) {
                            modResult[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.ContentUpdated, everMerged.Version, current.Version, IsChecked: false);
                        }
                        else if (!string.Equals(everMerged.OptionsSignature, current.OptionsSignature, StringComparison.Ordinal)) {
                            modResult[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.OptionsChanged, everMerged.Version, current.Version, IsChecked: false);
                        }
                    }
                }

                // Per-submodule (option) status tracking
                foreach (var group in mod.OptionGroups) {
                    profileMod.SelectedOptions.TryGetValue(group, out var selectedSet);
                    foreach (var opt in group.Options) {
                        bool optChecked = selectedSet is not null && selectedSet.Contains(opt);
                        var optKey = opt.Id.ToString();
                        var curOpt = BuildOptionSnapshotUnsafe(mod, opt);
                        var curVer = ExtractOptionVersion(curOpt.Name);

                        if (optChecked) {
                            if (profileMod.IsEnabled
                                && outputSnapshot is not null
                                && outputSnapshot.MergedOptions.TryGetValue(optKey, out var mergedOpt)) {
                                if (!string.Equals(mergedOpt.ContentSignature, curOpt.ContentSignature, StringComparison.Ordinal)) {
                                    var prevVer = ExtractOptionVersion(mergedOpt.Name);
                                    var reason = VersionDiffers(prevVer, curVer)
                                        ? PendingMergeReason.VersionUpdated
                                        : PendingMergeReason.ContentUpdated;
                                    optResult[opt.Id] = new PendingMergeStatus(opt.Id, reason, prevVer, curVer, IsChecked: true, IsSubmodule: true);
                                }
                                continue;
                            }

                            // Option is checked, but not present in the last merge snapshot (either newly enabled,
                            // parent mod unchecked, or never merged)
                            if (_data.EverMergedOptions.TryGetValue(optKey, out var everOpt)) {
                                if (!string.Equals(everOpt.ContentSignature, curOpt.ContentSignature, StringComparison.Ordinal)) {
                                    var prevVer = ExtractOptionVersion(everOpt.Name);
                                    var reason = VersionDiffers(prevVer, curVer)
                                        ? PendingMergeReason.VersionUpdated
                                        : PendingMergeReason.ContentUpdated;
                                    optResult[opt.Id] = new PendingMergeStatus(opt.Id, reason, prevVer, curVer, IsChecked: profileMod.IsEnabled, IsSubmodule: true);
                                }
                                else if (profileMod.IsEnabled) {
                                    // Unchanged option re-enabled since last merge -> bright badge so user knows a Merge is needed
                                    optResult[opt.Id] = new PendingMergeStatus(opt.Id, PendingMergeReason.New, null, curVer, IsChecked: true, IsSubmodule: true);
                                }
                            }
                            else {
                                var reason = outputSnapshot?.IsSeededBaseline == true
                                    ? PendingMergeReason.ChangedSinceLastMerge
                                    : PendingMergeReason.New;
                                optResult[opt.Id] = new PendingMergeStatus(opt.Id, reason, null, curVer, IsChecked: profileMod.IsEnabled, IsSubmodule: true);
                            }
                        }
                        else {
                            // Unchecked "radar" submodule: dimmed badge only if never merged or updated since last merged.
                            if (!_data.EverMergedOptions.TryGetValue(optKey, out var everOpt)) {
                                var reason = outputSnapshot is not null
                                    ? PendingMergeReason.ChangedSinceLastMerge
                                    : PendingMergeReason.New;
                                optResult[opt.Id] = new PendingMergeStatus(opt.Id, reason, null, curVer, IsChecked: false, IsSubmodule: true);
                            }
                            else if (!string.Equals(everOpt.ContentSignature, curOpt.ContentSignature, StringComparison.Ordinal)) {
                                var prevVer = ExtractOptionVersion(everOpt.Name);
                                var reason = VersionDiffers(prevVer, curVer)
                                    ? PendingMergeReason.VersionUpdated
                                    : PendingMergeReason.ContentUpdated;
                                optResult[opt.Id] = new PendingMergeStatus(opt.Id, reason, prevVer, curVer, IsChecked: false, IsSubmodule: true);
                            }
                        }
                    }
                }
            }
        }

        return (modResult, optResult);
    }

    private OutputMergeSnapshot? SeedBaselineIfOutputExistsUnsafe(TkProfile profile, string outputPath, string outputKey)
    {
        var lastOutputWriteUtc = TryGetMergedOutputWriteTimeUtc(outputPath);
        if (lastOutputWriteUtc is null) {
            return null;
        }

        // Existing user upgrading to a build with merge tracking:
        // treat mods/options whose stored files predate the existing merged output as already seen/merged,
        // while still flagging any mod/option installed or updated after that last merge.
        var cutoffUtc = lastOutputWriteUtc.Value.AddSeconds(5);
        var seededMods = new Dictionary<string, MergedModSnapshot>(StringComparer.OrdinalIgnoreCase);
        var seededOptions = new Dictionary<string, MergedOptionSnapshot>(StringComparer.OrdinalIgnoreCase);

        foreach (var profileMod in profile.Mods) {
            var modId = profileMod.Mod.Id;
            var modWriteUtc = TryGetModFolderWriteTimeUtc(modId);
            if (modWriteUtc is null || modWriteUtc.Value <= cutoffUtc) {
                var snap = BuildSnapshotUnsafe(profileMod);
                var modKey = modId.ToString();
                if (profileMod.IsEnabled) {
                    seededMods[modKey] = snap;
                }
                _data.EverMergedMods.TryAdd(modKey, snap);
            }

            foreach (var group in profileMod.Mod.OptionGroups) {
                profileMod.SelectedOptions.TryGetValue(group, out var selectedSet);
                foreach (var opt in group.Options) {
                    var optWriteUtc = TryGetOptionFolderWriteTimeUtc(modId, opt.Id);
                    if (optWriteUtc is not null && optWriteUtc.Value > cutoffUtc) {
                        continue;
                    }

                    var optSnap = BuildOptionSnapshotUnsafe(profileMod.Mod, opt);
                    var optKey = opt.Id.ToString();
                    if (profileMod.IsEnabled && selectedSet is not null && selectedSet.Contains(opt)) {
                        seededOptions[optKey] = optSnap;
                    }
                    _data.EverMergedOptions.TryAdd(optKey, optSnap);
                }
            }
        }

        var snapshot = new OutputMergeSnapshot {
            MergedAtUtc = lastOutputWriteUtc.Value,
            IsSeededBaseline = true,
            MergedMods = seededMods,
            MergedOptions = seededOptions
        };

        _data.Outputs[outputKey] = snapshot;
        _data.EverMergedInitialized = true;
        _data.EverMergedOptionsInitialized = true;
        SaveUnsafe();
        return snapshot;
    }

    private void InitializeEverMergedBaselineUnsafe(TkProfile profile, OutputMergeSnapshot outputSnapshot)
    {
        // One-time upgrade path from earlier merge-state.json files that lacked EverMergedMods.
        foreach (var outSnap in _data.Outputs.Values) {
            foreach (var (modKey, modSnap) in outSnap.MergedMods) {
                _data.EverMergedMods.TryAdd(modKey, modSnap);
            }
        }

        var cutoffUtc = outputSnapshot.MergedAtUtc.AddSeconds(5);
        foreach (var profileMod in profile.Mods) {
            if (profileMod.IsEnabled) {
                continue;
            }

            var modKey = profileMod.Mod.Id.ToString();
            if (_data.EverMergedMods.ContainsKey(modKey)) {
                continue;
            }

            var modWriteUtc = TryGetModFolderWriteTimeUtc(profileMod.Mod.Id);
            if (modWriteUtc is not null && modWriteUtc.Value > cutoffUtc) {
                continue;
            }

            _data.EverMergedMods[modKey] = BuildSnapshotUnsafe(profileMod);
        }

        _data.EverMergedInitialized = true;
        SaveUnsafe();
    }

    private void InitializeEverMergedOptionsBaselineUnsafe(TkProfile profile, OutputMergeSnapshot outputSnapshot)
    {
        // One-time upgrade path from earlier merge-state.json files that lacked per-option tracking.
        foreach (var outSnap in _data.Outputs.Values) {
            foreach (var (optKey, optSnap) in outSnap.MergedOptions) {
                _data.EverMergedOptions.TryAdd(optKey, optSnap);
            }
        }

        var cutoffUtc = outputSnapshot.MergedAtUtc.AddSeconds(5);
        foreach (var profileMod in profile.Mods) {
            var modId = profileMod.Mod.Id;
            bool modWasMerged = outputSnapshot.MergedMods.ContainsKey(modId.ToString());

            foreach (var group in profileMod.Mod.OptionGroups) {
                profileMod.SelectedOptions.TryGetValue(group, out var selectedSet);
                foreach (var opt in group.Options) {
                    var optKey = opt.Id.ToString();
                    var optWriteUtc = TryGetOptionFolderWriteTimeUtc(modId, opt.Id);
                    if (optWriteUtc is not null && optWriteUtc.Value > cutoffUtc) {
                        continue;
                    }

                    var optSnap = BuildOptionSnapshotUnsafe(profileMod.Mod, opt);
                    if (modWasMerged && profileMod.IsEnabled && selectedSet is not null && selectedSet.Contains(opt)) {
                        outputSnapshot.MergedOptions.TryAdd(optKey, optSnap);
                    }
                    _data.EverMergedOptions.TryAdd(optKey, optSnap);
                }
            }
        }

        _data.EverMergedOptionsInitialized = true;
        SaveUnsafe();
    }

    private MergedModSnapshot BuildSnapshotUnsafe(TkProfileMod profileMod)
    {
        var mod = profileMod.Mod;
        if (!_contentSignatureCache.TryGetValue(mod.Id, out var contentSig)) {
            contentSig = ComputeContentSignature(mod);
            _contentSignatureCache[mod.Id] = contentSig;
        }

        return new MergedModSnapshot {
            Name = (mod.Name ?? string.Empty).Trim(),
            Version = (mod.Version ?? string.Empty).Trim(),
            ContentSignature = contentSig,
            OptionsSignature = ComputeOptionsSignature(profileMod)
        };
    }

    private MergedOptionSnapshot BuildOptionSnapshotUnsafe(TkMod mod, TkModOption opt)
    {
        var modId = mod.Id;
        var cacheKey = (modId, opt.Id);
        if (!_optionSignatureCache.TryGetValue(cacheKey, out var contentSig)) {
            contentSig = ComputeOptionContentSignature(modId, opt);
            _optionSignatureCache[cacheKey] = contentSig;
        }

        return new MergedOptionSnapshot {
            Name = (opt.Name ?? string.Empty).Trim(),
            ModVersion = (mod.Version ?? string.Empty).Trim(),
            ContentSignature = contentSig
        };
    }

    private string ComputeOptionContentSignature(Ulid modId, TkModOption opt)
    {
        var sb = new StringBuilder(192);
        sb.Append("opt=").Append(opt.Id).Append('|').Append((opt.Name ?? string.Empty).Trim()).Append('\n');

        if (opt.Changelog is { } optCl) {
            AppendChangelogSummary(sb, optCl);
            sb.Append('\n');
        }

        var optDir = Path.Combine(_modsFolderPath, modId.ToString(), opt.Id.ToString());
        AppendDirectoryMetadata(sb, optDir);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash.AsSpan(0, 8));
    }

    private string ComputeContentSignature(TkMod mod)
    {
        var sb = new StringBuilder(256);
        sb.Append("v=").Append((mod.Version ?? string.Empty).Trim()).Append('\n');

        if (mod.Changelog is { } cl) {
            AppendChangelogSummary(sb, cl);
        }

        foreach (var group in mod.OptionGroups.OrderBy(g => g.Name, StringComparer.Ordinal)) {
            sb.Append("grp=").Append(group.Name).Append('\n');
            foreach (var opt in group.Options.OrderBy(o => o.Id)) {
                sb.Append("opt=").Append(opt.Id).Append(':');
                if (opt.Changelog is { } optCl) {
                    AppendChangelogSummary(sb, optCl);
                }
                sb.Append('\n');
            }
        }

        // Include stored disk metadata under .data2/contents/{mod.Id} so even same-version,
        // same-filename file edits change the signature immediately.
        var modDir = Path.Combine(_modsFolderPath, mod.Id.ToString());
        AppendDirectoryMetadata(sb, modDir);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash.AsSpan(0, 8));
    }

    private static void AppendDirectoryMetadata(StringBuilder sb, string dirPath)
    {
        if (!Directory.Exists(dirPath)) {
            return;
        }

        try {
            long fileCount = 0;
            long totalBytes = 0;
            long maxWriteTicks = 0;

            foreach (var file in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories)) {
                var info = new FileInfo(file);
                fileCount++;
                totalBytes += info.Length;
                var ticks = info.LastWriteTimeUtc.Ticks;
                if (ticks > maxWriteTicks) {
                    maxWriteTicks = ticks;
                }
            }

            sb.Append("disk=").Append(fileCount).Append(':').Append(totalBytes).Append(':').Append(maxWriteTicks).Append('\n');
        }
        catch {
            // Ignore transient I/O errors; changelog summary still distinguishes structural changes.
        }
    }

    private static void AppendChangelogSummary(StringBuilder sb, TkChangelog cl)
    {
        foreach (var entry in cl.ChangelogFiles.OrderBy(e => e.Canonical, StringComparer.Ordinal)) {
            sb.Append(entry.Canonical).Append('|').Append((int)entry.Type).Append('|').Append(entry.ZsDictionaryId).Append(';');
        }

        foreach (var f in cl.MalsFiles.OrderBy(s => s, StringComparer.Ordinal)) {
            sb.Append("m:").Append(f).Append(';');
        }

        foreach (var f in cl.SubSdkFiles.OrderBy(s => s, StringComparer.Ordinal)) {
            sb.Append("s:").Append(f).Append(';');
        }

        foreach (var f in cl.ExeFiles.OrderBy(s => s, StringComparer.Ordinal)) {
            sb.Append("e:").Append(f).Append(';');
        }

        sb.Append("p:").Append(cl.PatchFiles.Count).Append("c:").Append(cl.CheatFiles.Count);
    }

    private static string ComputeOptionsSignature(TkProfileMod profileMod)
    {
        if (profileMod.SelectedOptions.Count == 0) {
            return string.Empty;
        }

        var ids = new List<string>();
        foreach (var (_, selectedSet) in profileMod.SelectedOptions) {
            foreach (var option in selectedSet) {
                ids.Add(option.Id.ToString());
            }
        }

        if (ids.Count == 0) {
            return string.Empty;
        }

        ids.Sort(StringComparer.Ordinal);
        return string.Join(',', ids);
    }

    private static string? ExtractOptionVersion(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) {
            return null;
        }

        Match? last = null;
        foreach (Match m in OptionVersionRegex().Matches(name)) {
            last = m;
        }

        if (last is null) {
            return null;
        }

        var val = last.Groups[1].Success ? last.Groups[1].Value : last.Groups[2].Value;
        return string.IsNullOrWhiteSpace(val) ? null : val;
    }

    private static bool VersionDiffers(string? prevVer, string? curVer)
    {
        return !string.IsNullOrWhiteSpace(prevVer)
            && !string.IsNullOrWhiteSpace(curVer)
            && !string.Equals(prevVer, curVer, StringComparison.OrdinalIgnoreCase);
    }

    private DateTime? TryGetModFolderWriteTimeUtc(Ulid modId)
        => TryGetFolderMaxWriteTimeUtc(Path.Combine(_modsFolderPath, modId.ToString()));

    private DateTime? TryGetOptionFolderWriteTimeUtc(Ulid modId, Ulid optionId)
        => TryGetFolderMaxWriteTimeUtc(Path.Combine(_modsFolderPath, modId.ToString(), optionId.ToString()));

    private static DateTime? TryGetFolderMaxWriteTimeUtc(string dirPath)
    {
        if (!Directory.Exists(dirPath)) {
            return null;
        }

        try {
            DateTime maxWrite = Directory.GetLastWriteTimeUtc(dirPath);
            foreach (var file in Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories)) {
                var wt = File.GetLastWriteTimeUtc(file);
                if (wt > maxWrite) {
                    maxWrite = wt;
                }
            }

            return maxWrite;
        }
        catch {
            return null;
        }
    }

    private static DateTime? TryGetMergedOutputWriteTimeUtc(string outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath) || !Directory.Exists(outputPath)) {
            return null;
        }

        DateTime? maxWrite = null;
        bool hasContent = false;

        foreach (var target in TKMM.MergeOutputFolderTargets) {
            var path = Path.Combine(outputPath, target);
            if (File.Exists(path)) {
                hasContent = true;
                var wt = File.GetLastWriteTimeUtc(path);
                if (maxWrite is null || wt > maxWrite.Value) {
                    maxWrite = wt;
                }
            }
            else if (Directory.Exists(path)) {
                try {
                    var dirWt = Directory.GetLastWriteTimeUtc(path);
                    foreach (var entry in Directory.EnumerateFileSystemEntries(path)) {
                        hasContent = true;
                        var wt = Directory.Exists(entry)
                            ? Directory.GetLastWriteTimeUtc(entry)
                            : File.GetLastWriteTimeUtc(entry);
                        if (maxWrite is null || wt > maxWrite.Value) {
                            maxWrite = wt;
                        }
                    }

                    if (hasContent && (maxWrite is null || dirWt > maxWrite.Value)) {
                        maxWrite = dirWt;
                    }
                }
                catch {
                    // Ignore unreadable entries
                }
            }
        }

        // Check RSIZETABLE folder when present since every romfs merge rewrites it.
        var resourceDir = Path.Combine(outputPath, "romfs", "System", "Resource");
        if (Directory.Exists(resourceDir)) {
            try {
                foreach (var file in Directory.EnumerateFiles(resourceDir)) {
                    hasContent = true;
                    var wt = File.GetLastWriteTimeUtc(file);
                    if (maxWrite is null || wt > maxWrite.Value) {
                        maxWrite = wt;
                    }
                }
            }
            catch {
                // Ignore
            }
        }

        return hasContent ? maxWrite : null;
    }

    private static string NormalizeOutputKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) {
            return "default";
        }

        try {
            return Path.GetFullPath(path.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch {
            return path.Trim();
        }
    }

    private static MergeStateData Load(string path)
    {
        try {
            if (!File.Exists(path)) {
                return new MergeStateData();
            }

            using var fs = File.OpenRead(path);
            return JsonSerializer.Deserialize(fs, MergeStateJsonContext.Default.MergeStateData)
                   ?? new MergeStateData();
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "Could not load merge state from {Path}; starting fresh.", path);
            return new MergeStateData();
        }
    }

    private static string FormatModLabel(string? name, string? version)
    {
        var safeName = string.IsNullOrWhiteSpace(name) ? "(unnamed)" : name.Trim();
        var ver = NormalizeVersionShort(version);
        return ver is not null && !safeName.Contains(ver, StringComparison.OrdinalIgnoreCase)
            ? $"{safeName} [{ver}]"
            : safeName;
    }

    private static readonly MergeHistoryJsonContext HistoryJsonContext = new(new JsonSerializerOptions {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    private static MergeHistoryEntry? TryReadLastHistoryEntry(string historyPath, string expectedOutputKey)
    {
        if (string.IsNullOrWhiteSpace(historyPath) || !File.Exists(historyPath)) {
            return null;
        }

        try {
            var lines = File.ReadAllLines(historyPath, Encoding.UTF8);
            for (int i = lines.Length - 1; i >= 0; i--) {
                var line = lines[i].Trim();
                if (line.Length == 0) {
                    continue;
                }
                var entry = JsonSerializer.Deserialize(line, HistoryJsonContext.MergeHistoryEntry);
                if (entry is null) {
                    continue;
                }
                if (string.Equals(NormalizeOutputKey(entry.OutputPath), expectedOutputKey, StringComparison.OrdinalIgnoreCase)) {
                    return entry;
                }
            }
        }
        catch {
            // Ignore malformed history lines
        }

        return null;
    }

    private static MergeHistoryDiff? BuildHistoryDiff(
        MergeHistoryEntry? prevHistory,
        OutputMergeSnapshot? prevSnapshot,
        List<MergeHistoryModEntry> currentMods,
        string currentSettings)
    {
        if (prevHistory is not null) {
            var prevById = prevHistory.Mods.ToDictionary(static m => m.Id, StringComparer.OrdinalIgnoreCase);
            var curById = currentMods.ToDictionary(static m => m.Id, StringComparer.OrdinalIgnoreCase);

            List<string> added = [];
            List<string> removed = [];
            List<string> verChanged = [];
            List<string> optChanges = [];

            foreach (var cur in currentMods) {
                if (!prevById.TryGetValue(cur.Id, out var prev)) {
                    added.Add(FormatModLabel(cur.Name, cur.Version));
                    continue;
                }

                if (!string.Equals(prev.Version, cur.Version, StringComparison.OrdinalIgnoreCase)) {
                    verChanged.Add($"{cur.Name} ({prev.Version} -> {cur.Version})");
                }

                var prevOpts = prev.EnabledOptions.ToDictionary(static o => o.Id, StringComparer.OrdinalIgnoreCase);
                var curOpts = cur.EnabledOptions.ToDictionary(static o => o.Id, StringComparer.OrdinalIgnoreCase);
                List<string> changes = [];

                foreach (var opt in cur.EnabledOptions) {
                    if (!prevOpts.TryGetValue(opt.Id, out var prevOpt)) {
                        changes.Add($"+{opt.Name}");
                    }
                    else if (!string.Equals(prevOpt.Name, opt.Name, StringComparison.Ordinal)) {
                        changes.Add($"~{prevOpt.Name} -> {opt.Name}");
                    }
                }
                foreach (var prevOpt in prev.EnabledOptions) {
                    if (!curOpts.ContainsKey(prevOpt.Id)) {
                        changes.Add($"-{prevOpt.Name}");
                    }
                }
                if (changes.Count > 0) {
                    optChanges.Add($"{cur.Name}: {string.Join(", ", changes)}");
                }
            }

            foreach (var prev in prevHistory.Mods) {
                if (!curById.ContainsKey(prev.Id)) {
                    removed.Add(FormatModLabel(prev.Name, prev.Version));
                }
            }

            bool orderChanged = FindMovedIds(
                prevHistory.Mods.Select(static m => m.Id).ToList(),
                currentMods.Select(static m => m.Id).ToList()).Count > 0;
            bool settingsChanged = !string.Equals(prevHistory.EffectiveSettings, currentSettings, StringComparison.Ordinal);

            return new MergeHistoryDiff {
                PreviousMergedAtUtc = prevHistory.MergedAtUtc,
                AddedMods = added,
                RemovedMods = removed,
                VersionChangedMods = verChanged,
                OptionChanges = optChanges,
                OrderChanged = orderChanged,
                SettingsChanged = settingsChanged
            };
        }

        if (prevSnapshot is not null && !prevSnapshot.IsSeededBaseline) {
            var curById = currentMods.ToDictionary(static m => m.Id, StringComparer.OrdinalIgnoreCase);
            List<string> added = [];
            List<string> removed = [];
            List<string> verChanged = [];

            foreach (var cur in currentMods) {
                if (!prevSnapshot.MergedMods.TryGetValue(cur.Id, out var prevMod)) {
                    added.Add(FormatModLabel(cur.Name, cur.Version));
                }
                else if (!string.Equals(prevMod.Version, cur.Version, StringComparison.OrdinalIgnoreCase)) {
                    verChanged.Add($"{cur.Name} ({prevMod.Version} -> {cur.Version})");
                }
            }

            foreach (var (prevId, prevMod) in prevSnapshot.MergedMods) {
                if (!curById.ContainsKey(prevId)) {
                    var label = !string.IsNullOrWhiteSpace(prevMod.Name)
                        ? FormatModLabel(prevMod.Name, prevMod.Version)
                        : FormatModLabel(prevId, prevMod.Version);
                    removed.Add(label);
                }
            }

            bool orderChanged = FindMovedIds(
                prevSnapshot.MergedModOrder,
                currentMods.Select(static m => m.Id).ToList()).Count > 0;
            bool settingsChanged = !string.Equals(prevSnapshot.EffectiveSettingsSignature ?? string.Empty, currentSettings, StringComparison.Ordinal);

            return new MergeHistoryDiff {
                PreviousMergedAtUtc = prevSnapshot.MergedAtUtc,
                AddedMods = added,
                RemovedMods = removed,
                VersionChangedMods = verChanged,
                OptionChanges = [],
                OrderChanged = orderChanged,
                SettingsChanged = settingsChanged
            };
        }

        return null;
    }

    private static void AppendHistoryLineUnsafe(string historyPath, MergeHistoryEntry entry)
    {
        if (string.IsNullOrWhiteSpace(historyPath)) {
            return;
        }

        try {
            var dir = Path.GetDirectoryName(historyPath);
            if (!string.IsNullOrEmpty(dir)) {
                Directory.CreateDirectory(dir);
            }

            var jsonLine = JsonSerializer.Serialize(entry, HistoryJsonContext.MergeHistoryEntry);
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

            List<string> lines = [];
            if (File.Exists(historyPath)) {
                foreach (var existing in File.ReadLines(historyPath, utf8NoBom)) {
                    if (!string.IsNullOrWhiteSpace(existing)) {
                        lines.Add(existing);
                    }
                }
            }

            lines.Add(jsonLine);
            if (lines.Count > MaxHistoryEntries) {
                lines.RemoveRange(0, lines.Count - MaxHistoryEntries);
            }

            var tmp = historyPath + ".tmp";
            using (var sw = new StreamWriter(tmp, append: false, utf8NoBom) { NewLine = "\n" }) {
                foreach (var line in lines) {
                    sw.WriteLine(line);
                }
            }

            File.Move(tmp, historyPath, overwrite: true);
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "Could not append merge history to {Path}.", historyPath);
        }
    }

    private void SaveUnsafe()
    {
        try {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) {
                Directory.CreateDirectory(dir);
            }

            var tmp = _filePath + ".tmp";
            using (var fs = File.Create(tmp)) {
                JsonSerializer.Serialize(fs, _data, MergeStateJsonContext.Default.MergeStateData);
            }

            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "Could not save merge state to {Path}.", _filePath);
        }
    }
}

public sealed partial class PendingMergeTracker : ObservableObject
{
    private readonly Lock _lock = new();
    private Dictionary<Ulid, PendingMergeStatus> _pending = [];
    private Dictionary<Ulid, PendingMergeStatus> _pendingOptions = [];
    private StackDirtyState _dirtyState = StackDirtyState.Clean;
    private string? _lastRecipeSignature;

    public static PendingMergeTracker Shared { get; } = new();

    /// <summary>
    /// Optional UI-thread dispatcher wired by the desktop shell so PropertyChanged notifications
    /// from background merges always marshal cleanly onto the UI thread.
    /// </summary>
    public static Action<Action>? UiThreadInvoker { get; set; }

    /// <summary>
    /// Raised when the active merged output is invalidated (e.g. EmptyMergeOutput or merge start)
    /// so the UI can dismiss any persistent "Merge Successful" toast immediately.
    /// </summary>
    public static event Action? MergeOutputInvalidated;

    /// <summary>
    /// Raised when the active profile's effective merge recipe actually changes (not merely on
    /// row selection) so the UI can dismiss the "Merge Successful" toast while keeping it visible
    /// when just browsing mod descriptions.
    /// </summary>
    public static event Action? StackRecipeEdited;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsStackDirty))]
    private int _stateGeneration;

    public StackDirtyState CurrentDirtyState {
        get {
            lock (_lock) {
                return _dirtyState;
            }
        }
    }

    public bool IsStackDirty {
        get {
            lock (_lock) {
                return _dirtyState.IsDirty;
            }
        }
    }

    public bool TryGetModDirty(Ulid modId, out ModDirtyState? state)
    {
        lock (_lock) {
            return _dirtyState.Mods.TryGetValue(modId, out state);
        }
    }

    public bool TryGetOptionDirty(Ulid optionId, out OptionDirtyState? state)
    {
        lock (_lock) {
            return _dirtyState.Options.TryGetValue(optionId, out state);
        }
    }

    public bool IsPending(Ulid modId)
    {
        lock (_lock) {
            return _pending.ContainsKey(modId);
        }
    }

    public bool TryGetStatus(Ulid modId, out PendingMergeStatus? status)
    {
        lock (_lock) {
            return _pending.TryGetValue(modId, out status);
        }
    }

    public bool IsOptionPending(Ulid optionId)
    {
        lock (_lock) {
            return _pendingOptions.ContainsKey(optionId);
        }
    }

    public bool TryGetOptionStatus(Ulid optionId, out PendingMergeStatus? status)
    {
        lock (_lock) {
            return _pendingOptions.TryGetValue(optionId, out status);
        }
    }

    public int PendingCount {
        get {
            lock (_lock) {
                return _pending.Count;
            }
        }
    }

    public void InvalidateAndRefresh(Ulid modId, TkProfile? profile = null, string? mergeOutputFolder = null)
    {
        MergeStateStore.Shared.InvalidateContentSignature(modId);
        Refresh(profile, mergeOutputFolder);
    }

    public void NotifyOutputInvalidated(string outputPath)
    {
        try {
            var activeOut = Path.GetFullPath(TKMM.MergedOutputFolder.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var targetOut = Path.GetFullPath(outputPath.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!string.Equals(activeOut, targetOut, StringComparison.OrdinalIgnoreCase)) {
                return;
            }
        }
        catch {
            // Fall through and refresh on path normalization failure
        }

        Refresh();
        MergeOutputInvalidated?.Invoke();
    }

    public void Refresh(TkProfile? profile = null, string? mergeOutputFolder = null, bool fromMergeSuccess = false, string? trigger = null)
    {
        var activeProfile = profile ?? TKMM.ModManager.CurrentProfile;
        var t0 = Stopwatch.GetTimestamp();
        var (nextMods, nextOptions) = MergeStateStore.Shared.ComputeAllPending(activeProfile, mergeOutputFolder);
        var t1 = Stopwatch.GetTimestamp();
        var nextDirty = MergeStateStore.Shared.ComputeStackDirtyState(activeProfile, mergeOutputFolder);
        var t2 = Stopwatch.GetTimestamp();
        var nextRecipe = MergeStateStore.Shared.ComputeCurrentRecipeSignature(activeProfile);
        var t3 = Stopwatch.GetTimestamp();

        var totalMs = Stopwatch.GetElapsedTime(t0, t3).TotalMilliseconds;
        if (fromMergeSuccess || totalMs >= 50) {
            var pendingMs = Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
            var dirtyMs = Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds;
            var recipeMs = Stopwatch.GetElapsedTime(t2, t3).TotalMilliseconds;
            TkLog.Instance.LogInformation(
                "[Perf] PendingMergeTracker.Refresh(trigger={Trigger}, fromMerge={FromMerge}): total={TotalMs:F0}ms (pending={PendingMs:F0}ms, dirty={DirtyMs:F0}ms, recipe={RecipeMs:F0}ms)",
                trigger ?? "unknown", fromMergeSuccess, totalMs, pendingMs, dirtyMs, recipeMs);
        }

        bool recipeChanged;
        lock (_lock) {
            recipeChanged = !fromMergeSuccess
                && _lastRecipeSignature is not null
                && !string.Equals(_lastRecipeSignature, nextRecipe, StringComparison.Ordinal);
            _lastRecipeSignature = nextRecipe;
            _pending = nextMods;
            _pendingOptions = nextOptions;
            _dirtyState = nextDirty;
        }

        if (recipeChanged) {
            StackRecipeEdited?.Invoke();
        }

        void Bump() => StateGeneration++;

        if (UiThreadInvoker is { } invoker) {
            invoker(Bump);
        }
        else {
            Bump();
        }
    }
}
