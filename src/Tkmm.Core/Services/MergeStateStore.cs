using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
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
    bool IsChecked = true)
{
    public bool IsPending => Reason is not PendingMergeReason.None;

    public string TooltipText => IsChecked
        ? Reason switch {
            PendingMergeReason.New => "Not yet merged (new in stack)",
            PendingMergeReason.ChangedSinceLastMerge => "Not yet merged (changed since last merge)",
            PendingMergeReason.VersionUpdated => FormatVersionUpdate("Not yet merged", PreviousVersion, CurrentVersion, suffix: null),
            PendingMergeReason.ContentUpdated => "Not yet merged (mod files updated)",
            PendingMergeReason.OptionsChanged => "Not yet merged (options changed)",
            _ => string.Empty
        }
        : Reason switch {
            PendingMergeReason.New => "Never merged (unchecked)",
            PendingMergeReason.ChangedSinceLastMerge => "Unmerged change since last merge (unchecked)",
            PendingMergeReason.VersionUpdated => FormatVersionUpdate("Unmerged update", PreviousVersion, CurrentVersion, suffix: ", unchecked"),
            PendingMergeReason.ContentUpdated => "Unmerged update (mod files updated, unchecked)",
            PendingMergeReason.OptionsChanged => "Unmerged change (options changed, unchecked)",
            _ => string.Empty
        };

    private static string FormatVersionUpdate(string prefix, string? oldVer, string? newVer, string? suffix)
    {
        var oldLabel = NormalizeVersionLabel(oldVer);
        var newLabel = NormalizeVersionLabel(newVer);
        var tail = suffix ?? string.Empty;

        if (oldLabel is not null && newLabel is not null && !oldLabel.Equals(newLabel, StringComparison.OrdinalIgnoreCase)) {
            return $"{prefix} ({oldLabel} -> {newLabel}{tail})";
        }

        if (newLabel is not null) {
            return $"{prefix} ({newLabel}{tail})";
        }

        return string.IsNullOrEmpty(tail) ? $"{prefix} (updated)" : $"{prefix} (updated{tail})";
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
    public string Version { get; set; } = string.Empty;
    public string ContentSignature { get; set; } = string.Empty;
    public string OptionsSignature { get; set; } = string.Empty;
}

public sealed class OutputMergeSnapshot
{
    public DateTime MergedAtUtc { get; set; }
    public bool IsSeededBaseline { get; set; }
    public Dictionary<string, MergedModSnapshot> MergedMods { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class MergeStateData
{
    public Dictionary<string, OutputMergeSnapshot> Outputs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, MergedModSnapshot> EverMergedMods { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool EverMergedInitialized { get; set; }
}

[JsonSerializable(typeof(MergeStateData))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class MergeStateJsonContext : JsonSerializerContext;

/// <summary>
/// Persists the last merged mod set per merge output folder (and per-mod ever-merged history
/// for unchecked "radar" mods) in .data2/merge-state.json without modifying TkSharp's state.db schema.
/// </summary>
public sealed class MergeStateStore
{
    private static readonly Lock SyncLock = new();
    private static MergeStateStore? _shared;

    private readonly string _filePath;
    private readonly string _modsFolderPath;
    private readonly Dictionary<Ulid, string> _contentSignatureCache = [];
    private MergeStateData _data;

    public static MergeStateStore Shared => _shared ??= new MergeStateStore(
        Path.Combine(TKMM.BaseDirectory, ".data2", "merge-state.json"),
        TKMM.ModManager.ModsFolderPath);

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
        }
    }

    public void RecordMerge(TkProfile profile, string? mergeOutputFolder = null)
    {
        var outputKey = NormalizeOutputKey(mergeOutputFolder ?? TKMM.MergedOutputFolder);
        var mergedMods = new Dictionary<string, MergedModSnapshot>(StringComparer.OrdinalIgnoreCase);

        lock (SyncLock) {
            foreach (var profileMod in profile.Mods) {
                if (!profileMod.IsEnabled) {
                    continue;
                }

                _contentSignatureCache.Remove(profileMod.Mod.Id);
                var snap = BuildSnapshotUnsafe(profileMod);
                var modKey = profileMod.Mod.Id.ToString();
                mergedMods[modKey] = snap;
                _data.EverMergedMods[modKey] = snap;
            }

            _data.EverMergedInitialized = true;
            _data.Outputs[outputKey] = new OutputMergeSnapshot {
                MergedAtUtc = DateTime.UtcNow,
                IsSeededBaseline = false,
                MergedMods = mergedMods
            };

            SaveUnsafe();
        }
    }

    public Dictionary<Ulid, PendingMergeStatus> ComputePending(TkProfile? profile, string? mergeOutputFolder = null)
    {
        var result = new Dictionary<Ulid, PendingMergeStatus>();
        if (profile is null) {
            return result;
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

                        result[mod.Id] = new PendingMergeStatus(mod.Id, reason, prevVersion, mod.Version, IsChecked: true);
                        continue;
                    }

                    var current = BuildSnapshotUnsafe(profileMod);
                    if (!string.Equals(merged.Version, current.Version, StringComparison.OrdinalIgnoreCase)) {
                        result[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.VersionUpdated, merged.Version, current.Version, IsChecked: true);
                        continue;
                    }

                    if (!string.Equals(merged.ContentSignature, current.ContentSignature, StringComparison.Ordinal)) {
                        result[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.ContentUpdated, merged.Version, current.Version, IsChecked: true);
                        continue;
                    }

                    if (!string.Equals(merged.OptionsSignature, current.OptionsSignature, StringComparison.Ordinal)) {
                        result[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.OptionsChanged, merged.Version, current.Version, IsChecked: true);
                    }
                }
                else {
                    // Unchecked "radar" mod: dim indicator only if never merged or changed since the last time it was merged.
                    if (!_data.EverMergedMods.TryGetValue(modKey, out var everMerged)) {
                        var reason = outputSnapshot is not null
                            ? PendingMergeReason.ChangedSinceLastMerge
                            : PendingMergeReason.New;
                        result[mod.Id] = new PendingMergeStatus(mod.Id, reason, null, mod.Version, IsChecked: false);
                        continue;
                    }

                    var current = BuildSnapshotUnsafe(profileMod);
                    if (!string.Equals(everMerged.Version, current.Version, StringComparison.OrdinalIgnoreCase)) {
                        result[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.VersionUpdated, everMerged.Version, current.Version, IsChecked: false);
                        continue;
                    }

                    if (!string.Equals(everMerged.ContentSignature, current.ContentSignature, StringComparison.Ordinal)) {
                        result[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.ContentUpdated, everMerged.Version, current.Version, IsChecked: false);
                        continue;
                    }

                    if (!string.Equals(everMerged.OptionsSignature, current.OptionsSignature, StringComparison.Ordinal)) {
                        result[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.OptionsChanged, everMerged.Version, current.Version, IsChecked: false);
                    }
                }
            }
        }

        return result;
    }

    private OutputMergeSnapshot? SeedBaselineIfOutputExistsUnsafe(TkProfile profile, string outputPath, string outputKey)
    {
        var lastOutputWriteUtc = TryGetMergedOutputWriteTimeUtc(outputPath);
        if (lastOutputWriteUtc is null) {
            return null;
        }

        // Existing user upgrading to a build with merge tracking:
        // treat mods whose stored files predate the existing merged output as already seen/merged,
        // while still flagging any mod installed or updated after that last merge.
        var cutoffUtc = lastOutputWriteUtc.Value.AddSeconds(5);
        var seededMods = new Dictionary<string, MergedModSnapshot>(StringComparer.OrdinalIgnoreCase);

        foreach (var profileMod in profile.Mods) {
            var modWriteUtc = TryGetModFolderWriteTimeUtc(profileMod.Mod.Id);
            if (modWriteUtc is not null && modWriteUtc.Value > cutoffUtc) {
                continue;
            }

            var snap = BuildSnapshotUnsafe(profileMod);
            var modKey = profileMod.Mod.Id.ToString();
            if (profileMod.IsEnabled) {
                seededMods[modKey] = snap;
            }

            _data.EverMergedMods.TryAdd(modKey, snap);
        }

        var snapshot = new OutputMergeSnapshot {
            MergedAtUtc = lastOutputWriteUtc.Value,
            IsSeededBaseline = true,
            MergedMods = seededMods
        };

        _data.Outputs[outputKey] = snapshot;
        _data.EverMergedInitialized = true;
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

    private MergedModSnapshot BuildSnapshotUnsafe(TkProfileMod profileMod)
    {
        var mod = profileMod.Mod;
        if (!_contentSignatureCache.TryGetValue(mod.Id, out var contentSig)) {
            contentSig = ComputeContentSignature(mod);
            _contentSignatureCache[mod.Id] = contentSig;
        }

        return new MergedModSnapshot {
            Version = (mod.Version ?? string.Empty).Trim(),
            ContentSignature = contentSig,
            OptionsSignature = ComputeOptionsSignature(profileMod)
        };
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
        if (Directory.Exists(modDir)) {
            try {
                long fileCount = 0;
                long totalBytes = 0;
                long maxWriteTicks = 0;

                foreach (var file in Directory.EnumerateFiles(modDir, "*", SearchOption.AllDirectories)) {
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

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash.AsSpan(0, 8));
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

    private DateTime? TryGetModFolderWriteTimeUtc(Ulid modId)
    {
        var modDir = Path.Combine(_modsFolderPath, modId.ToString());
        if (!Directory.Exists(modDir)) {
            return null;
        }

        try {
            DateTime maxWrite = Directory.GetLastWriteTimeUtc(modDir);
            foreach (var file in Directory.EnumerateFiles(modDir, "*", SearchOption.AllDirectories)) {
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

    public static PendingMergeTracker Shared { get; } = new();

    /// <summary>
    /// Optional UI-thread dispatcher wired by the desktop shell so PropertyChanged notifications
    /// from background merges always marshal cleanly onto the UI thread.
    /// </summary>
    public static Action<Action>? UiThreadInvoker { get; set; }

    [ObservableProperty]
    private int _stateGeneration;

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

    public void Refresh(TkProfile? profile = null, string? mergeOutputFolder = null)
    {
        var activeProfile = profile ?? TKMM.ModManager.CurrentProfile;
        var next = MergeStateStore.Shared.ComputePending(activeProfile, mergeOutputFolder);

        lock (_lock) {
            _pending = next;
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
