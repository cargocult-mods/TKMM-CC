using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Tkmm.Core.IO.Readers;
using TkSharp.Core;
using TkSharp.Core.Models;

namespace Tkmm.Core.Services;

public enum CodePatchRowKind
{
    Active,
    Disabled,
    VersionSkip,
    Empty,
    Builtin
}

public sealed record CodePatchSourceRef(
    Ulid? ModId,
    Ulid? OptionId,
    string ModName,
    string? OptionName,
    string DisplayName,
    string VersionDisplay,
    string DescriptionExcerpt,
    string FullDescription,
    bool IsTkmmBuiltin,
    int TotalEntries,
    bool HasOtherContent = false)
{
    public string SourceKey => IsTkmmBuiltin
        ? "tkmm:builtin-shop"
        : OptionId is { } optId
            ? $"{ModId}:{optId}"
            : $"{ModId}:base";
}

public sealed record CodePatchOverlapIssue(
    string PairKey,
    string Fingerprint,
    CodePatchSourceRef Higher,
    CodePatchSourceRef Lower,
    int OverwrittenCount,
    int DifferentByteCount,
    int IdenticalByteCount,
    int LowerSurvivingCount,
    int LowerTotalOverwrittenByAnyHigher,
    IReadOnlyList<uint> SampleOffsets,
    bool IsAcknowledged,
    string Headline,
    string DetailText)
{
    public bool HasDifferentBytes => DifferentByteCount > 0;
    public bool RequiresReview => HasDifferentBytes;
}

public sealed record CodePatchVersionSkipIssue(
    string SkipKey,
    string Fingerprint,
    CodePatchSourceRef Source,
    IReadOnlyList<string> AvailableBuildIds,
    string AvailableVersionsLabel,
    string TargetVersionLabel,
    bool IsAcknowledged,
    string Headline,
    string DetailText);

public sealed record CodePatchEmptyIssue(
    string EmptyKey,
    string Fingerprint,
    CodePatchSourceRef Source,
    IReadOnlyList<string> BuildIds,
    string VersionsLabel,
    bool IsAcknowledged,
    string Headline,
    string DetailText);

public sealed record CodePatchOrderedRow(
    int OrderNumber,
    CodePatchRowKind Kind,
    CodePatchSourceRef Source,
    bool IsPatchEnabled,
    bool CanTogglePatch,
    IReadOnlyList<CodePatchOverlapIssue> DifferingOverlapsFromHigher,
    IReadOnlyList<CodePatchOverlapIssue> MatchingOverlapsFromHigher,
    IReadOnlyList<int> OverriddenByOrderNumbers,
    IReadOnlyList<int> MatchedByOrderNumbers,
    IReadOnlyList<string> AffectedLowerSourceKeys,
    int LowerEffectiveDifferingOverwrites,
    CodePatchVersionSkipIssue? VersionSkip,
    CodePatchEmptyIssue? EmptyPatch)
{
    public bool HasDifferingClash => DifferingOverlapsFromHigher.Count > 0;
    public bool HasUnreviewedClash => DifferingOverlapsFromHigher.Any(static x => !x.IsAcknowledged);
    public bool AllClashesAllowed => HasDifferingClash && !HasUnreviewedClash;
    public bool HasMatchingOverlapOnly => !HasDifferingClash && MatchingOverlapsFromHigher.Count > 0;
    public bool IsFullyOverriddenDiffering =>
        HasDifferingClash && Source.TotalEntries > 0 && LowerEffectiveDifferingOverwrites >= Source.TotalEntries;
    public bool IsPartlyOverriddenDiffering =>
        HasDifferingClash && !IsFullyOverriddenDiffering;
}

public sealed record CodePatchAuditReport(
    string TargetNsoBinaryId,
    string TargetVersionLabel,
    bool TargetBuildKnown,
    IReadOnlyList<CodePatchOverlapIssue> Overlaps,
    IReadOnlyList<CodePatchVersionSkipIssue> VersionSkips,
    IReadOnlyList<CodePatchEmptyIssue> EmptyPatches,
    IReadOnlyList<CodePatchSourceRef> ActiveSources,
    IReadOnlyList<CodePatchOrderedRow> OrderedRows)
{
    public static readonly CodePatchAuditReport Empty = new(
        TargetNsoBinaryId: string.Empty,
        TargetVersionLabel: "Unknown",
        TargetBuildKnown: false,
        Overlaps: [],
        VersionSkips: [],
        EmptyPatches: [],
        ActiveSources: [],
        OrderedRows: []);

    public int UnreviewedOverlapCount => Overlaps.Count(static x => x.RequiresReview && !x.IsAcknowledged);
    public int UnreviewedSkipCount => VersionSkips.Count(static x => !x.IsAcknowledged);
    public int UnreviewedEmptyCount => EmptyPatches.Count(static x => !x.IsAcknowledged);
    public int TotalUnreviewedCount => UnreviewedOverlapCount + UnreviewedSkipCount + UnreviewedEmptyCount;

    public int AcknowledgedCount =>
        Overlaps.Count(static x => x.RequiresReview && x.IsAcknowledged)
        + VersionSkips.Count(static x => x.IsAcknowledged)
        + EmptyPatches.Count(static x => x.IsAcknowledged);

    public bool HasUnreviewedIssues => TotalUnreviewedCount > 0;

    public bool HasAnyCodePatches =>
        OrderedRows.Any(static r => !r.Source.IsTkmmBuiltin)
        || ActiveSources.Any(static s => !s.IsTkmmBuiltin)
        || VersionSkips.Count > 0
        || EmptyPatches.Count > 0;

    public string BannerSummaryText {
        get {
            var parts = new List<string>(3);
            if (UnreviewedOverlapCount > 0) {
                parts.Add(UnreviewedOverlapCount == 1
                    ? "1 code-patch clash"
                    : $"{UnreviewedOverlapCount} code-patch clashes");
            }

            if (UnreviewedSkipCount > 0) {
                parts.Add(UnreviewedSkipCount == 1
                    ? "1 skipped (wrong version)"
                    : $"{UnreviewedSkipCount} skipped (wrong version)");
            }

            if (UnreviewedEmptyCount > 0) {
                parts.Add(UnreviewedEmptyCount == 1
                    ? "1 empty code patch"
                    : $"{UnreviewedEmptyCount} empty code patches");
            }

            return string.Join(" · ", parts);
        }
    }
}

public sealed class CodePatchStateData
{
    public string LastKnownNsoBinaryId { get; set; } = string.Empty;
    public int LastKnownGameVersion { get; set; }
    public Dictionary<string, string> ExpectedOverlaps { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> IgnoredVersionSkips { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> IgnoredEmptyPatches { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<string>> DisabledPatchesByProfile { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

[JsonSerializable(typeof(CodePatchStateData))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class CodePatchStateJsonContext : JsonSerializerContext;

/// <summary>
/// Persists per-profile code-patch toggles and user-judged "Allow"/"Ignore" choices
/// in .data2/code-patch-state.json without touching TkSharp's state.db.
/// </summary>
public sealed class CodePatchStateStore
{
    private static readonly Lock SyncLock = new();
    private static CodePatchStateStore? _shared;

    private readonly string _filePath;
    private CodePatchStateData _data;

    public static CodePatchStateStore Shared => _shared ??= new CodePatchStateStore(
        Path.Combine(TKMM.BaseDirectory, ".data2", "code-patch-state.json"));

    public CodePatchStateStore(string filePath)
    {
        _filePath = filePath;
        _data = Load(filePath);
    }

    public (string NsoBinaryId, int GameVersion) GetLastKnownTargetBuild()
    {
        lock (SyncLock) {
            return (_data.LastKnownNsoBinaryId ?? string.Empty, _data.LastKnownGameVersion);
        }
    }

    public bool SetLastKnownTargetBuild(string? nsoBinaryId, int gameVersion)
    {
        var normalized = (nsoBinaryId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normalized)) {
            return false;
        }

        lock (SyncLock) {
            if (string.Equals(_data.LastKnownNsoBinaryId, normalized, StringComparison.OrdinalIgnoreCase)
                && _data.LastKnownGameVersion == gameVersion) {
                return false;
            }

            _data.LastKnownNsoBinaryId = normalized;
            _data.LastKnownGameVersion = gameVersion;
            SaveUnsafe();
            return true;
        }
    }

    public bool IsPatchDisabled(TkProfile? profile, string sourceKey)
    {
        if (profile is null || string.IsNullOrWhiteSpace(sourceKey)
            || string.Equals(sourceKey, "tkmm:builtin-shop", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        var profileKey = profile.Id.ToString();
        lock (SyncLock) {
            return _data.DisabledPatchesByProfile.TryGetValue(profileKey, out var list)
                && list.Contains(sourceKey, StringComparer.OrdinalIgnoreCase);
        }
    }

    public bool SetPatchDisabled(TkProfile? profile, string sourceKey, bool disabled)
    {
        if (profile is null || string.IsNullOrWhiteSpace(sourceKey)
            || string.Equals(sourceKey, "tkmm:builtin-shop", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        var profileKey = profile.Id.ToString();
        lock (SyncLock) {
            if (!_data.DisabledPatchesByProfile.TryGetValue(profileKey, out var list)) {
                if (!disabled) {
                    return false;
                }

                list = [];
                _data.DisabledPatchesByProfile[profileKey] = list;
            }

            bool changed;
            if (disabled) {
                if (list.Contains(sourceKey, StringComparer.OrdinalIgnoreCase)) {
                    return false;
                }

                list.Add(sourceKey);
                list.Sort(StringComparer.OrdinalIgnoreCase);
                changed = true;
            }
            else {
                int removed = list.RemoveAll(x => string.Equals(x, sourceKey, StringComparison.OrdinalIgnoreCase));
                changed = removed > 0;
                if (list.Count == 0) {
                    _data.DisabledPatchesByProfile.Remove(profileKey);
                }
            }

            if (changed) {
                SaveUnsafe();
            }

            return changed;
        }
    }

    public HashSet<string> GetDisabledSourceKeys(TkProfile? profile)
    {
        if (profile is null) {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        var profileKey = profile.Id.ToString();
        lock (SyncLock) {
            if (!_data.DisabledPatchesByProfile.TryGetValue(profileKey, out var list) || list.Count == 0) {
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            return new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Deterministic signature of disabled code-patch source keys that belong to currently-enabled
    /// mods/options in <paramref name="profile"/>. Empty string when no enabled code patches are disabled.
    /// </summary>
    public string GetDisabledPatchesSignature(TkProfile? profile, Ulid? excludedModId = null)
    {
        if (profile is null) {
            return string.Empty;
        }

        var disabled = GetDisabledSourceKeys(profile);
        if (disabled.Count == 0) {
            return string.Empty;
        }

        var activeDisabled = CodePatchAuditService.GetEnabledDisabledSourceKeys(profile, disabled, excludedModId);
        if (activeDisabled.Count == 0) {
            return string.Empty;
        }

        activeDisabled.Sort(StringComparer.OrdinalIgnoreCase);
        return string.Join(',', activeDisabled);
    }

    public bool IsOverlapExpected(string pairKey, string fingerprint)
    {
        lock (SyncLock) {
            return _data.ExpectedOverlaps.TryGetValue(pairKey, out var saved)
                && string.Equals(saved, fingerprint, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void SetOverlapExpected(string pairKey, string fingerprint, bool expected)
    {
        lock (SyncLock) {
            if (expected) {
                _data.ExpectedOverlaps[pairKey] = fingerprint;
            }
            else {
                _data.ExpectedOverlaps.Remove(pairKey);
            }

            SaveUnsafe();
        }
    }

    public void SetOverlapsExpected(IEnumerable<(string PairKey, string Fingerprint)> pairs, bool expected)
    {
        lock (SyncLock) {
            bool any = false;
            foreach (var (pairKey, fingerprint) in pairs) {
                if (expected) {
                    _data.ExpectedOverlaps[pairKey] = fingerprint;
                }
                else {
                    _data.ExpectedOverlaps.Remove(pairKey);
                }

                any = true;
            }

            if (any) {
                SaveUnsafe();
            }
        }
    }

    public bool IsVersionSkipIgnored(string skipKey, string fingerprint)
    {
        lock (SyncLock) {
            return _data.IgnoredVersionSkips.TryGetValue(skipKey, out var saved)
                && string.Equals(saved, fingerprint, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void SetVersionSkipIgnored(string skipKey, string fingerprint, bool ignored)
    {
        lock (SyncLock) {
            if (ignored) {
                _data.IgnoredVersionSkips[skipKey] = fingerprint;
            }
            else {
                _data.IgnoredVersionSkips.Remove(skipKey);
            }

            SaveUnsafe();
        }
    }

    public bool IsEmptyPatchIgnored(string emptyKey, string fingerprint)
    {
        lock (SyncLock) {
            return _data.IgnoredEmptyPatches.TryGetValue(emptyKey, out var saved)
                && string.Equals(saved, fingerprint, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void SetEmptyPatchIgnored(string emptyKey, string fingerprint, bool ignored)
    {
        lock (SyncLock) {
            if (ignored) {
                _data.IgnoredEmptyPatches[emptyKey] = fingerprint;
            }
            else {
                _data.IgnoredEmptyPatches.Remove(emptyKey);
            }

            SaveUnsafe();
        }
    }

    private static CodePatchStateData Load(string path)
    {
        try {
            if (!File.Exists(path)) {
                return new CodePatchStateData();
            }

            using var fs = File.OpenRead(path);
            var loaded = JsonSerializer.Deserialize(fs, CodePatchStateJsonContext.Default.CodePatchStateData)
                         ?? new CodePatchStateData();
            loaded.ExpectedOverlaps ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            loaded.IgnoredVersionSkips ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            loaded.IgnoredEmptyPatches ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            loaded.DisabledPatchesByProfile ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            return loaded;
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "[CodePatch] Could not load code patch state from {Path}; starting fresh.", path);
            return new CodePatchStateData();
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
                JsonSerializer.Serialize(fs, _data, CodePatchStateJsonContext.Default.CodePatchStateData);
            }

            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "[CodePatch] Could not save code patch state to {Path}.", _filePath);
        }
    }
}

/// <summary>
/// Analyzes all enabled mods/options in a TkProfile against the installed TOTK build ID
/// using the exact priority order of TkModManager.GetMergeTargets + TkMerger.MergeIps,
/// supporting per-profile IPS/pchtxt patch skipping without touching TkSharp or state.db.
/// </summary>
public static class CodePatchAuditService
{
    private sealed record ActivePatchLayer(
        int ApplyOrder,
        CodePatchSourceRef Source,
        Dictionary<uint, uint> EffectiveEntries);

    private sealed record ClassifiedEntry(
        int UiIndex,
        CodePatchRowKind Kind,
        CodePatchSourceRef Source,
        Dictionary<uint, uint> TargetEntries,
        CodePatchVersionSkipIssue? VersionSkip,
        CodePatchEmptyIssue? EmptyPatch);

    /// <summary>
    /// Creates a shallow copy of <paramref name="source"/> with <see cref="TkChangelog.PatchFiles"/>
    /// left empty so MergeIps skips only IPS/pchtxt patches while RomFS, Mals, cheats, SubSdk,
    /// and ExeFiles merge normally. Never mutates <paramref name="source"/>.
    /// </summary>
    public static TkChangelog CloneWithoutPatchFiles(TkChangelog source)
    {
        var copy = new TkChangelog {
            BuilderVersion = source.BuilderVersion,
            GameVersion = source.GameVersion,
            Source = source.Source,
            CheatFiles = [.. source.CheatFiles]
        };
        copy.ChangelogFiles.AddRange(source.ChangelogFiles);
        copy.MalsFiles.AddRange(source.MalsFiles);
        copy.SubSdkFiles.AddRange(source.SubSdkFiles);
        copy.ExeFiles.AddRange(source.ExeFiles);
        copy.Reserved1.AddRange(source.Reserved1);
        copy.Reserved2.AddRange(source.Reserved2);
        return copy;
    }

    public static HashSet<TkChangelog> CollectDisabledChangelogs(
        TkProfile profile,
        HashSet<string> disabledKeys,
        Ulid? excludedModId = null)
    {
        var result = new HashSet<TkChangelog>(ReferenceEqualityComparer.Instance);
        if (disabledKeys.Count == 0) {
            return result;
        }

        foreach (var item in CollectEnabledPatchContainersHighestFirst(profile, excludedModId)) {
            if (item.Changelog.PatchFiles.Count == 0) {
                continue;
            }

            if (disabledKeys.Contains(item.SourceKey)) {
                result.Add(item.Changelog);
            }
        }

        return result;
    }

    internal static List<string> GetEnabledDisabledSourceKeys(
        TkProfile profile,
        HashSet<string> disabledKeys,
        Ulid? excludedModId = null)
    {
        var matched = new List<string>();
        foreach (var item in CollectEnabledPatchContainersHighestFirst(profile, excludedModId)) {
            if (item.Changelog.PatchFiles.Count == 0) {
                continue;
            }

            if (disabledKeys.Contains(item.SourceKey)) {
                matched.Add(item.SourceKey);
            }
        }

        return matched;
    }

    public static CodePatchAuditReport Analyze(
        TkProfile? profile,
        string? targetNsoBinaryId,
        CodePatchStateStore? stateStore = null,
        Ulid? excludedModId = null)
    {
        var store = stateStore ?? CodePatchStateStore.Shared;
        var normalizedTarget = (targetNsoBinaryId ?? string.Empty).Trim();
        bool targetKnown = !string.IsNullOrEmpty(normalizedTarget);
        string targetVersionLabel = targetKnown
            ? ExefsPatchParser.FormatBuildIdVersion(normalizedTarget)
            : "Unknown";

        if (profile is null || profile.Mods.Count == 0) {
            return new CodePatchAuditReport(
                normalizedTarget, targetVersionLabel, targetKnown, [], [], [], [], []);
        }

        var disabledKeys = store.GetDisabledSourceKeys(profile);
        var orderedHighestFirst = CollectEnabledPatchContainersHighestFirst(profile, excludedModId);

        var classifiedHighestFirst = new List<ClassifiedEntry>();
        var versionSkips = new List<CodePatchVersionSkipIssue>();
        var emptyPatches = new List<CodePatchEmptyIssue>();

        // 1. Classify every enabled mod/option container that carries PatchFiles (highest priority first).
        foreach (var item in orderedHighestFirst) {
            var patches = item.Changelog.PatchFiles;
            if (patches.Count == 0) {
                continue;
            }

            bool isDisabled = disabledKeys.Contains(item.SourceKey);

            if (!targetKnown) {
                var nonEmptyAny = patches.Where(static p => p.Entries.Count > 0).ToList();
                if (nonEmptyAny.Count == 0) {
                    var emptyIssue = CreateEmptyPatchIssue(store, item, patches);
                    emptyPatches.Add(emptyIssue);
                    classifiedHighestFirst.Add(new ClassifiedEntry(
                        classifiedHighestFirst.Count, CodePatchRowKind.Empty, emptyIssue.Source, [], null, emptyIssue));
                    continue;
                }

                int totalParsed = nonEmptyAny.Sum(static p => p.Entries.Count);
                var srcRef = item.MakeSourceRef(totalParsed);
                classifiedHighestFirst.Add(new ClassifiedEntry(
                    classifiedHighestFirst.Count,
                    isDisabled ? CodePatchRowKind.Disabled : CodePatchRowKind.Active,
                    srcRef,
                    [],
                    null,
                    null));
                continue;
            }

            var matchingAll = patches
                .Where(p => p.NsoBinaryId.Trim().Equals(normalizedTarget, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (matchingAll.Count > 0) {
                var matchingEmpty = matchingAll.Where(static p => p.Entries.Count == 0).ToList();
                var matchingNonEmpty = matchingAll.Where(static p => p.Entries.Count > 0).ToList();

                if (matchingNonEmpty.Count == 0) {
                    var emptyIssue = CreateEmptyPatchIssue(store, item, matchingEmpty);
                    emptyPatches.Add(emptyIssue);
                    classifiedHighestFirst.Add(new ClassifiedEntry(
                        classifiedHighestFirst.Count, CodePatchRowKind.Empty, emptyIssue.Source, [], null, emptyIssue));
                    continue;
                }

                // Combine multiple matching PatchFiles inside the same mod/option in TkMerger order (last wins).
                var combined = new Dictionary<uint, uint>();
                foreach (var p in matchingNonEmpty) {
                    foreach (var (addr, val) in p.Entries) {
                        combined[addr] = val;
                    }
                }

                var srcRef = item.MakeSourceRef(combined.Count);
                classifiedHighestFirst.Add(new ClassifiedEntry(
                    classifiedHighestFirst.Count,
                    isDisabled ? CodePatchRowKind.Disabled : CodePatchRowKind.Active,
                    srcRef,
                    combined,
                    null,
                    null));
                continue;
            }

            var nonEmptyOtherBuilds = patches.Where(static p => p.Entries.Count > 0).ToList();
            if (nonEmptyOtherBuilds.Count == 0) {
                var emptyIssue = CreateEmptyPatchIssue(store, item, patches);
                emptyPatches.Add(emptyIssue);
                classifiedHighestFirst.Add(new ClassifiedEntry(
                    classifiedHighestFirst.Count, CodePatchRowKind.Empty, emptyIssue.Source, [], null, emptyIssue));
                continue;
            }

            var availableIds = nonEmptyOtherBuilds
                .Select(static p => p.NsoBinaryId.Trim())
                .Where(static id => !string.IsNullOrEmpty(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(static id => id, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var availableLabel = string.Join(", ", availableIds.Select(ExefsPatchParser.FormatBuildIdVersion));
            var skipSource = item.MakeSourceRef(nonEmptyOtherBuilds.Sum(static p => p.Entries.Count));
            var skipKey = $"{skipSource.SourceKey}@{normalizedTarget.ToUpperInvariant()}";
            var skipFp = ComputeFingerprint(
                $"skip|{skipKey}|{string.Join(',', nonEmptyOtherBuilds.OrderBy(static p => p.NsoBinaryId, StringComparer.OrdinalIgnoreCase).Select(static p => $"{p.NsoBinaryId.ToUpperInvariant()}:{p.Entries.Count}"))}");
            bool ignoredSkip = store.IsVersionSkipIgnored(skipKey, skipFp);

            var skipIssue = new CodePatchVersionSkipIssue(
                SkipKey: skipKey,
                Fingerprint: skipFp,
                Source: skipSource,
                AvailableBuildIds: availableIds,
                AvailableVersionsLabel: availableLabel,
                TargetVersionLabel: targetVersionLabel,
                IsAcknowledged: ignoredSkip,
                Headline: $"{skipSource.DisplayName} only has code patches for {availableLabel}",
                DetailText: $"Your installed game is TOTK {targetVersionLabel}, so TKMM skips these code patches ({availableLabel}) during Merge. Any gameplay features relying on them will not run.");
            versionSkips.Add(skipIssue);
            classifiedHighestFirst.Add(new ClassifiedEntry(
                classifiedHighestFirst.Count, CodePatchRowKind.VersionSkip, skipSource, [], skipIssue, null));
        }

        // 2. Build active merge layers in ascending apply order (lowest priority first, last write wins).
        var activeLayers = new List<ActivePatchLayer>();
        int applyOrder = 0;

        ActivePatchLayer? builtinLayer = null;
        if (targetKnown) {
            var tkmmShopDefaults = TkPatch.CreateWithDefaults(normalizedTarget.ToLowerInvariant(), shopParamLimit: 512);
            if (tkmmShopDefaults.Entries.Count > 0) {
                var tkmmRef = new CodePatchSourceRef(
                    ModId: null,
                    OptionId: null,
                    ModName: "TKMM Built-in",
                    OptionName: "Shop Item Limit (512)",
                    DisplayName: "TKMM Built-in > Shop Item Limit (512)",
                    VersionDisplay: string.Empty,
                    DescriptionExcerpt: "TKMM automatically raises the game's shop item cap to 512 on every merge so modded shops do not truncate.",
                    FullDescription: "TKMM automatically writes a 4-byte shop-item limit patch (512 items) into the merged IPS file on every merge.",
                    IsTkmmBuiltin: true,
                    TotalEntries: tkmmShopDefaults.Entries.Count,
                    HasOtherContent: false);

                builtinLayer = new ActivePatchLayer(
                    applyOrder++,
                    tkmmRef,
                    new Dictionary<uint, uint>(tkmmShopDefaults.Entries));
                activeLayers.Add(builtinLayer);
            }
        }

        for (int i = classifiedHighestFirst.Count - 1; i >= 0; i--) {
            var entry = classifiedHighestFirst[i];
            if (entry.Kind != CodePatchRowKind.Active) {
                continue;
            }

            activeLayers.Add(new ActivePatchLayer(
                applyOrder++,
                entry.Source,
                entry.TargetEntries));
        }

        // 3. Detect live per-write overlaps across active layers on the installed build.
        var overlaps = new List<CodePatchOverlapIssue>();
        var differingOverwritesByLowerSourceKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        if (targetKnown && activeLayers.Count >= 2) {
            var writersByAddress = new Dictionary<uint, List<(ActivePatchLayer Layer, uint Value)>>();
            foreach (var layer in activeLayers) {
                foreach (var (addr, val) in layer.EffectiveEntries) {
                    if (!writersByAddress.TryGetValue(addr, out var list)) {
                        list = new List<(ActivePatchLayer, uint)>(2);
                        writersByAddress[addr] = list;
                    }

                    list.Add((layer, val));
                }
            }

            var overwrittenAddressCountByLayer = new Dictionary<int, int>();
            var differingOverwrittenAddressCountByLayer = new Dictionary<int, int>();
            var pairCollisions = new Dictionary<(int HigherOrder, int LowerOrder), List<(uint Addr, uint HigherVal, uint LowerVal)>>();
            var layerByOrder = activeLayers.ToDictionary(static l => l.ApplyOrder);

            foreach (var (addr, writers) in writersByAddress) {
                if (writers.Count < 2) {
                    continue;
                }

                var winner = writers[^1];
                for (int i = 0; i < writers.Count - 1; i++) {
                    var lower = writers[i];
                    overwrittenAddressCountByLayer[lower.Layer.ApplyOrder] =
                        overwrittenAddressCountByLayer.GetValueOrDefault(lower.Layer.ApplyOrder) + 1;

                    if (winner.Value != lower.Value) {
                        differingOverwrittenAddressCountByLayer[lower.Layer.ApplyOrder] =
                            differingOverwrittenAddressCountByLayer.GetValueOrDefault(lower.Layer.ApplyOrder) + 1;
                    }

                    var key = (winner.Layer.ApplyOrder, lower.Layer.ApplyOrder);
                    if (!pairCollisions.TryGetValue(key, out var list)) {
                        list = [];
                        pairCollisions[key] = list;
                    }

                    list.Add((addr, winner.Value, lower.Value));
                }
            }

            foreach (var (layerOrder, diffCount) in differingOverwrittenAddressCountByLayer) {
                differingOverwritesByLowerSourceKey[layerByOrder[layerOrder].Source.SourceKey] = diffCount;
            }

            foreach (var ((higherOrder, lowerOrder), writes) in pairCollisions
                         .OrderByDescending(static kv => kv.Key.HigherOrder)
                         .ThenByDescending(static kv => kv.Key.LowerOrder)) {
                var higherLayer = layerByOrder[higherOrder];
                var lowerLayer = layerByOrder[lowerOrder];

                writes.Sort(static (a, b) => a.Addr.CompareTo(b.Addr));

                int diffCount = 0;
                int sameCount = 0;
                foreach (var w in writes) {
                    if (w.HigherVal == w.LowerVal) {
                        sameCount++;
                    }
                    else {
                        diffCount++;
                    }
                }

                int totalOverwrittenForLower = overwrittenAddressCountByLayer.GetValueOrDefault(lowerOrder);
                int lowerSurviving = Math.Max(0, lowerLayer.EffectiveEntries.Count - totalOverwrittenForLower);

                string pairKey = $"{higherLayer.Source.SourceKey}->{lowerLayer.Source.SourceKey}";
                string fp = ComputeOverlapFingerprint(
                    normalizedTarget,
                    higherLayer.EffectiveEntries.Count,
                    lowerLayer.EffectiveEntries.Count,
                    writes);
                bool expected = diffCount > 0 && store.IsOverlapExpected(pairKey, fp);

                var (headline, detail) = BuildOverlapCopy(
                    higherLayer.Source,
                    lowerLayer.Source,
                    writes.Count,
                    diffCount,
                    sameCount,
                    lowerSurviving);

                overlaps.Add(new CodePatchOverlapIssue(
                    PairKey: pairKey,
                    Fingerprint: fp,
                    Higher: higherLayer.Source,
                    Lower: lowerLayer.Source,
                    OverwrittenCount: writes.Count,
                    DifferentByteCount: diffCount,
                    IdenticalByteCount: sameCount,
                    LowerSurvivingCount: lowerSurviving,
                    LowerTotalOverwrittenByAnyHigher: totalOverwrittenForLower,
                    SampleOffsets: writes.Take(8).Select(static w => w.Addr).ToList(),
                    IsAcknowledged: expected,
                    Headline: headline,
                    DetailText: detail));
            }
        }

        // 4. Compute potential top-down overlap links across ALL target-matching rows (active + disabled)
        // so hovering a higher row always highlights the lower rows it interacts with, even while unticked.
        var affectedLowerKeysByHigher = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        if (targetKnown) {
            var allTargetLayersHighestFirst = new List<(string SourceKey, Dictionary<uint, uint> Entries)>();
            foreach (var entry in classifiedHighestFirst) {
                if (entry.TargetEntries.Count > 0) {
                    allTargetLayersHighestFirst.Add((entry.Source.SourceKey, entry.TargetEntries));
                }
            }

            if (builtinLayer is not null) {
                allTargetLayersHighestFirst.Add((builtinLayer.Source.SourceKey, builtinLayer.EffectiveEntries));
            }

            var potentialByAddress = new Dictionary<uint, List<string>>();
            foreach (var (sourceKey, entries) in allTargetLayersHighestFirst) {
                foreach (var addr in entries.Keys) {
                    if (!potentialByAddress.TryGetValue(addr, out var list)) {
                        list = new List<string>(2);
                        potentialByAddress[addr] = list;
                    }

                    list.Add(sourceKey);
                }
            }

            // Lists are in highest-priority-first order: index a is higher than every index b > a.
            foreach (var list in potentialByAddress.Values) {
                if (list.Count < 2) {
                    continue;
                }

                for (int a = 0; a < list.Count - 1; a++) {
                    if (!affectedLowerKeysByHigher.TryGetValue(list[a], out var set)) {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        affectedLowerKeysByHigher[list[a]] = set;
                    }

                    for (int b = a + 1; b < list.Count; b++) {
                        set.Add(list[b]);
                    }
                }
            }
        }

        // 5. Assemble the single priority-ordered list for the UI.
        bool builtinTouchedByActive = builtinLayer is not null
            && overlaps.Any(o => o.Lower.IsTkmmBuiltin);

        var rowEntries = new List<ClassifiedEntry>(classifiedHighestFirst);
        if (builtinTouchedByActive && builtinLayer is not null) {
            rowEntries.Add(new ClassifiedEntry(
                rowEntries.Count,
                CodePatchRowKind.Builtin,
                builtinLayer.Source,
                builtinLayer.EffectiveEntries,
                null,
                null));
        }

        var orderNumberBySourceKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < rowEntries.Count; i++) {
            orderNumberBySourceKey[rowEntries[i].Source.SourceKey] = i + 1;
        }

        var overlapsByLowerKey = overlaps
            .GroupBy(static o => o.Lower.SourceKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var orderedRows = new List<CodePatchOrderedRow>(rowEntries.Count);
        for (int i = 0; i < rowEntries.Count; i++) {
            var entry = rowEntries[i];
            int orderNum = i + 1;
            var key = entry.Source.SourceKey;

            overlapsByLowerKey.TryGetValue(key, out var incoming);
            incoming ??= [];

            var differing = incoming
                .Where(static o => o.HasDifferentBytes)
                .OrderBy(o => orderNumberBySourceKey.GetValueOrDefault(o.Higher.SourceKey, int.MaxValue))
                .ToList();
            var matching = incoming
                .Where(static o => !o.HasDifferentBytes)
                .OrderBy(o => orderNumberBySourceKey.GetValueOrDefault(o.Higher.SourceKey, int.MaxValue))
                .ToList();

            var overriddenByNums = differing
                .Select(o => orderNumberBySourceKey.GetValueOrDefault(o.Higher.SourceKey, 0))
                .Where(static n => n > 0)
                .Distinct()
                .OrderBy(static n => n)
                .ToList();
            var matchedByNums = matching
                .Select(o => orderNumberBySourceKey.GetValueOrDefault(o.Higher.SourceKey, 0))
                .Where(static n => n > 0)
                .Distinct()
                .OrderBy(static n => n)
                .ToList();

            var affectedLower = affectedLowerKeysByHigher.TryGetValue(key, out var lowerSet)
                ? lowerSet.Where(k => orderNumberBySourceKey.ContainsKey(k)).ToList()
                : [];

            bool canToggle = entry.Kind is CodePatchRowKind.Active or CodePatchRowKind.Disabled;
            bool isEnabled = entry.Kind is CodePatchRowKind.Active or CodePatchRowKind.Builtin;

            orderedRows.Add(new CodePatchOrderedRow(
                OrderNumber: orderNum,
                Kind: entry.Kind,
                Source: entry.Source,
                IsPatchEnabled: isEnabled,
                CanTogglePatch: canToggle,
                DifferingOverlapsFromHigher: differing,
                MatchingOverlapsFromHigher: matching,
                OverriddenByOrderNumbers: overriddenByNums,
                MatchedByOrderNumbers: matchedByNums,
                AffectedLowerSourceKeys: affectedLower,
                LowerEffectiveDifferingOverwrites: differingOverwritesByLowerSourceKey.GetValueOrDefault(key, 0),
                VersionSkip: entry.VersionSkip,
                EmptyPatch: entry.EmptyPatch));
        }

        var activeSourcesHighestFirst = activeLayers
            .OrderByDescending(static l => l.ApplyOrder)
            .Select(static l => l.Source)
            .ToList();

        return new CodePatchAuditReport(
            TargetNsoBinaryId: normalizedTarget,
            TargetVersionLabel: targetVersionLabel,
            TargetBuildKnown: targetKnown,
            Overlaps: overlaps,
            VersionSkips: versionSkips,
            EmptyPatches: emptyPatches,
            ActiveSources: activeSourcesHighestFirst,
            OrderedRows: orderedRows);
    }

    private static CodePatchEmptyIssue CreateEmptyPatchIssue(
        CodePatchStateStore store,
        PatchContainer item,
        IReadOnlyList<TkPatch> emptyList)
    {
        var buildIds = emptyList
            .Select(static p => p.NsoBinaryId.Trim())
            .Where(static id => !string.IsNullOrEmpty(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static id => id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var versionsLabel = buildIds.Count > 0
            ? string.Join(", ", buildIds.Select(ExefsPatchParser.FormatBuildIdVersion))
            : "unknown version";
        var emptySource = item.MakeSourceRef(totalEntries: 0);
        var emptyKey = $"{emptySource.SourceKey}:{string.Join(',', buildIds)}";
        var emptyFp = ComputeFingerprint($"empty|{emptyKey}|{emptyList.Count}");
        bool ignored = store.IsEmptyPatchIgnored(emptyKey, emptyFp);

        return new CodePatchEmptyIssue(
            EmptyKey: emptyKey,
            Fingerprint: emptyFp,
            Source: emptySource,
            BuildIds: buildIds,
            VersionsLabel: versionsLabel,
            IsAcknowledged: ignored,
            Headline: $"{emptySource.DisplayName} has an empty code patch ({versionsLabel}, 0 parsed records)",
            DetailText: $"This mod includes a code patch ({versionsLabel}), but 0 records were parsed into its changelog. Reimport the original archive or rebuild its .tkcl to recover lost records.");
    }

    private static (string Headline, string DetailText) BuildOverlapCopy(
        CodePatchSourceRef higher,
        CodePatchSourceRef lower,
        int totalOverlap,
        int diffCount,
        int sameCount,
        int lowerSurviving)
    {
        string locWord = totalOverlap == 1 ? "location" : "locations";
        string headline = $"{higher.DisplayName} overwrites {lower.DisplayName} at {totalOverlap} {locWord}";

        if (lower.IsTkmmBuiltin) {
            if (diffCount > 0) {
                return (headline,
                    $"{higher.DisplayName} replaces TKMM's built-in 512 shop-item limit with different bytes.");
            }

            return (headline,
                $"{higher.DisplayName} writes the same bytes as TKMM's built-in 512 shop-item limit.");
        }

        if (diffCount == 0) {
            return (headline,
                $"Both patches write the exact same bytes at {totalOverlap} shared {locWord}.");
        }

        string byteBreakdown = sameCount > 0
            ? $"{diffCount} different, {sameCount} matching"
            : $"{diffCount} different";

        if (lowerSurviving == 0) {
            return (headline,
                $"Higher priority wins ({byteBreakdown}). Every edit from {lower.DisplayName} is overwritten.");
        }

        string editWord = lowerSurviving == 1 ? "edit" : "edits";
        return (headline,
            $"Higher priority wins ({byteBreakdown}). {lowerSurviving} other {editWord} from {lower.DisplayName} stay in the merge, so that feature may stop working or crash.");
    }

    private sealed record PatchContainer(
        TkProfileMod ProfileMod,
        TkModOption? Option,
        TkChangelog Changelog)
    {
        public string SourceKey => Option is { } opt
            ? $"{ProfileMod.Mod.Id}:{opt.Id}"
            : $"{ProfileMod.Mod.Id}:base";

        public bool HasOtherContent =>
            Changelog.ChangelogFiles.Count > 0
            || Changelog.MalsFiles.Count > 0
            || Changelog.CheatFiles.Count > 0
            || Changelog.SubSdkFiles.Count > 0
            || Changelog.ExeFiles.Count > 0;

        public CodePatchSourceRef MakeSourceRef(int totalEntries)
        {
            var mod = ProfileMod.Mod;
            if (Option is { } opt) {
                var cleanOpt = ModReviewStateStore.CleanOptionDisplayName(opt.Name);
                if (string.IsNullOrWhiteSpace(cleanOpt)) {
                    cleanOpt = opt.Name;
                }

                var ver = ModReviewStateStore.GetOptionVersionDisplay(mod, opt);
                var (summary, full) = BuildDescriptionExcerpt(opt.Description, mod.Description);
                return new CodePatchSourceRef(
                    ModId: mod.Id,
                    OptionId: opt.Id,
                    ModName: mod.Name,
                    OptionName: cleanOpt,
                    DisplayName: $"{mod.Name} > {cleanOpt}",
                    VersionDisplay: ver,
                    DescriptionExcerpt: summary,
                    FullDescription: full,
                    IsTkmmBuiltin: false,
                    TotalEntries: totalEntries,
                    HasOtherContent: HasOtherContent);
            }

            var modVer = ModReviewStateStore.GetModVersionDisplay(mod);
            var (modSummary, modFull) = BuildDescriptionExcerpt(mod.Description, null);
            return new CodePatchSourceRef(
                ModId: mod.Id,
                OptionId: null,
                ModName: mod.Name,
                OptionName: null,
                DisplayName: mod.Name,
                VersionDisplay: modVer,
                DescriptionExcerpt: modSummary,
                FullDescription: modFull,
                IsTkmmBuiltin: false,
                TotalEntries: totalEntries,
                HasOtherContent: HasOtherContent);
        }
    }

    private static (string Excerpt, string Full) BuildDescriptionExcerpt(string? primaryDescription, string? fallbackDescription)
    {
        var stripped = ModWarningService.StripWarningAndSourceBoilerplate(primaryDescription);
        if (string.IsNullOrWhiteSpace(stripped) && !string.IsNullOrWhiteSpace(fallbackDescription)) {
            stripped = ModWarningService.StripWarningAndSourceBoilerplate(fallbackDescription);
        }

        if (string.IsNullOrWhiteSpace(stripped)) {
            return ("No description provided.", string.Empty);
        }

        var lines = stripped
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static l => !l.StartsWith("## ", StringComparison.Ordinal)
                               && !l.StartsWith("# ", StringComparison.Ordinal)
                               && !l.StartsWith("---", StringComparison.Ordinal))
            .ToList();

        var joined = string.Join(" ", lines.Take(3));
        if (string.IsNullOrWhiteSpace(joined)) {
            joined = stripped.Replace('\n', ' ').Trim();
        }

        joined = joined.Replace("**", string.Empty).Replace("__", string.Empty).Replace("`", string.Empty).Trim();
        string excerpt = joined.Length > 190 ? joined[..187].TrimEnd() + "..." : joined;
        return (excerpt, stripped);
    }

    private static List<PatchContainer> CollectEnabledPatchContainersHighestFirst(TkProfile profile, Ulid? excludedModId)
    {
        var result = new List<PatchContainer>();
        foreach (var pm in profile.Mods) {
            if (!pm.IsEnabled) {
                continue;
            }

            if (excludedModId is { } skipId && pm.Mod.Id == skipId) {
                continue;
            }

            var selectedOptions = new List<TkModOption>();
            foreach (var (group, options) in pm.SelectedOptions) {
                if (options.Count > 0) {
                    selectedOptions.AddRange(options);
                }
                else if (group.Type is OptionGroupType.MultiRequired or OptionGroupType.SingleRequired
                         && group.Options.Count > 0) {
                    selectedOptions.Add(group.Options[0]);
                }
            }

            foreach (var opt in selectedOptions.OrderByDescending(static o => o.Priority)) {
                result.Add(new PatchContainer(pm, opt, opt.Changelog));
            }

            result.Add(new PatchContainer(pm, null, pm.Mod.Changelog));
        }

        return result;
    }

    private static string ComputeOverlapFingerprint(
        string targetBuildId,
        int higherTotalEntries,
        int lowerTotalEntries,
        List<(uint Addr, uint HigherVal, uint LowerVal)> sortedWrites)
    {
        var sb = new StringBuilder(128 + sortedWrites.Count * 28);
        sb.Append(targetBuildId.ToUpperInvariant())
          .Append('|').Append(higherTotalEntries)
          .Append('|').Append(lowerTotalEntries);
        foreach (var (addr, h, l) in sortedWrites) {
            sb.Append('|').Append(addr.ToString("X8"))
              .Append(':').Append(h.ToString("X8"))
              .Append(':').Append(l.ToString("X8"));
        }

        return ComputeFingerprint(sb.ToString());
    }

    private static string ComputeFingerprint(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash[..12]);
    }
}

public sealed partial class CodePatchAuditTracker : ObservableObject
{
    public static CodePatchAuditTracker Shared { get; } = new();

    public static Action<Action>? UiThreadInvoker { get; set; }

    private readonly Lock _syncLock = new();
    private string _targetNsoBinaryId = string.Empty;
    private int _targetGameVersion;
    private bool _probeStarted;

    [ObservableProperty]
    private int _stateGeneration;

    [ObservableProperty]
    private bool _isInspectorOpen;

    public CodePatchAuditReport LatestReport { get; private set; } = CodePatchAuditReport.Empty;

    private CodePatchAuditTracker()
    {
        var (savedId, savedVer) = CodePatchStateStore.Shared.GetLastKnownTargetBuild();
        _targetNsoBinaryId = savedId;
        _targetGameVersion = savedVer;
    }

    public void EnsureTargetBuildProbedAsync()
    {
        lock (_syncLock) {
            if (_probeStarted) {
                return;
            }

            _probeStarted = true;
        }

        _ = Task.Run(() => {
            try {
                using var rom = TKMM.TryGetTkRom();
                if (rom is not null && !string.IsNullOrWhiteSpace(rom.NsoBinaryId)) {
                    SetTargetBuild(rom.NsoBinaryId, rom.GameVersion);
                }
            }
            catch (Exception ex) {
                TkLog.Instance.LogDebug(ex, "[CodePatch] Background ROM build-ID probe skipped.");
            }
        });
    }

    public void SetTargetBuild(string? nsoBinaryId, int gameVersion, bool refresh = true)
    {
        var normalized = (nsoBinaryId ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(normalized)) {
            return;
        }

        bool changed;
        lock (_syncLock) {
            changed = !string.Equals(_targetNsoBinaryId, normalized, StringComparison.OrdinalIgnoreCase)
                      || _targetGameVersion != gameVersion;
            _targetNsoBinaryId = normalized;
            _targetGameVersion = gameVersion;
        }

        CodePatchStateStore.Shared.SetLastKnownTargetBuild(normalized, gameVersion);
        if (refresh && (changed || !LatestReport.TargetBuildKnown)) {
            Refresh(trigger: "target-build-resolved");
        }
    }

    public void Refresh(TkProfile? profile = null, string? trigger = null)
    {
        profile ??= TKMM.ModManager.CurrentProfile;

        string targetId;
        lock (_syncLock) {
            targetId = _targetNsoBinaryId;
        }

        var report = CodePatchAuditService.Analyze(
            profile,
            targetId,
            CodePatchStateStore.Shared,
            excludedModId: TkOptimizerService.GetStaticId());

        LatestReport = report;
        NotifyChanged();
    }

    public void SetPatchEnabled(TkProfile? profile, string sourceKey, bool enabled)
    {
        profile ??= TKMM.ModManager.CurrentProfile;
        if (profile is null) {
            return;
        }

        if (!CodePatchStateStore.Shared.SetPatchDisabled(profile, sourceKey, disabled: !enabled)) {
            return;
        }

        PendingMergeTracker.Shared.Refresh(profile, trigger: "code-patch-toggled");
        Refresh(profile, trigger: "code-patch-toggled");
    }

    public void SetOverlapExpected(CodePatchOverlapIssue issue, bool expected)
    {
        CodePatchStateStore.Shared.SetOverlapExpected(issue.PairKey, issue.Fingerprint, expected);
        Refresh(trigger: expected ? "overlap-marked-expected" : "overlap-restored");
    }

    public void SetOverlapsExpected(IEnumerable<CodePatchOverlapIssue> issues, bool expected)
    {
        CodePatchStateStore.Shared.SetOverlapsExpected(
            issues.Select(static i => (i.PairKey, i.Fingerprint)),
            expected);
        Refresh(trigger: expected ? "overlaps-marked-expected" : "overlaps-restored");
    }

    public void SetVersionSkipIgnored(CodePatchVersionSkipIssue issue, bool ignored)
    {
        CodePatchStateStore.Shared.SetVersionSkipIgnored(issue.SkipKey, issue.Fingerprint, ignored);
        Refresh(trigger: ignored ? "skip-ignored" : "skip-restored");
    }

    public void SetEmptyPatchIgnored(CodePatchEmptyIssue issue, bool ignored)
    {
        CodePatchStateStore.Shared.SetEmptyPatchIgnored(issue.EmptyKey, issue.Fingerprint, ignored);
        Refresh(trigger: ignored ? "empty-ignored" : "empty-restored");
    }

    public void OpenInspector()
    {
        Refresh(trigger: "open-inspector");
        void SetOpen()
        {
            IsInspectorOpen = true;
            StateGeneration++;
        }

        if (UiThreadInvoker is { } invoker) {
            invoker(SetOpen);
        }
        else {
            SetOpen();
        }
    }

    public void CloseInspector()
    {
        void SetClosed()
        {
            IsInspectorOpen = false;
            StateGeneration++;
        }

        if (UiThreadInvoker is { } invoker) {
            invoker(SetClosed);
        }
        else {
            SetClosed();
        }
    }

    public void NotifyChanged()
    {
        void Bump() => StateGeneration++;
        if (UiThreadInvoker is { } invoker) {
            invoker(Bump);
        }
        else {
            Bump();
        }
    }
}
