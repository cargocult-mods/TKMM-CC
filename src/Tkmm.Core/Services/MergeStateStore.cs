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
    VersionUpdated,
    ContentUpdated,
    OptionsChanged
}

public sealed record PendingMergeStatus(
    Ulid ModId,
    PendingMergeReason Reason,
    string? PreviousVersion,
    string? CurrentVersion)
{
    public bool IsPending => Reason is not PendingMergeReason.None;

    public string TooltipText => Reason switch {
        PendingMergeReason.New => "Not yet merged (new in stack)",
        PendingMergeReason.VersionUpdated => FormatVersionUpdate(PreviousVersion, CurrentVersion),
        PendingMergeReason.ContentUpdated => "Not yet merged (mod files updated)",
        PendingMergeReason.OptionsChanged => "Not yet merged (options changed)",
        _ => string.Empty
    };

    private static string FormatVersionUpdate(string? oldVer, string? newVer)
    {
        var oldLabel = NormalizeVersionLabel(oldVer);
        var newLabel = NormalizeVersionLabel(newVer);
        if (oldLabel is not null && newLabel is not null && !oldLabel.Equals(newLabel, StringComparison.OrdinalIgnoreCase)) {
            return $"Not yet merged (updated: {oldLabel} -> {newLabel})";
        }

        if (newLabel is not null) {
            return $"Not yet merged (updated to {newLabel})";
        }

        return "Not yet merged (updated)";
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
    public Dictionary<string, MergedModSnapshot> MergedMods { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class MergeStateData
{
    public Dictionary<string, OutputMergeSnapshot> Outputs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

[JsonSerializable(typeof(MergeStateData))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class MergeStateJsonContext : JsonSerializerContext;

/// <summary>
/// Persists the last merged mod set per merge output folder in .data2/merge-state.json
/// without modifying TkSharp's state.db schema.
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
                mergedMods[profileMod.Mod.Id.ToString()] = BuildSnapshotUnsafe(profileMod);
            }

            _data.Outputs[outputKey] = new OutputMergeSnapshot {
                MergedAtUtc = DateTime.UtcNow,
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

            foreach (var profileMod in profile.Mods) {
                if (!profileMod.IsEnabled) {
                    continue;
                }

                var mod = profileMod.Mod;
                var modKey = mod.Id.ToString();

                if (outputSnapshot is null || !outputSnapshot.MergedMods.TryGetValue(modKey, out var merged)) {
                    result[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.New, null, mod.Version);
                    continue;
                }

                var current = BuildSnapshotUnsafe(profileMod);
                if (!string.Equals(merged.Version, current.Version, StringComparison.OrdinalIgnoreCase)) {
                    result[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.VersionUpdated, merged.Version, current.Version);
                    continue;
                }

                if (!string.Equals(merged.ContentSignature, current.ContentSignature, StringComparison.Ordinal)) {
                    result[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.ContentUpdated, merged.Version, current.Version);
                    continue;
                }

                if (!string.Equals(merged.OptionsSignature, current.OptionsSignature, StringComparison.Ordinal)) {
                    result[mod.Id] = new PendingMergeStatus(mod.Id, PendingMergeReason.OptionsChanged, merged.Version, current.Version);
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
        // treat currently enabled mods whose stored files predate the existing merged output as already merged,
        // while still flagging any mod installed or updated after that last merge.
        var cutoffUtc = lastOutputWriteUtc.Value.AddSeconds(5);
        var seededMods = new Dictionary<string, MergedModSnapshot>(StringComparer.OrdinalIgnoreCase);

        foreach (var profileMod in profile.Mods) {
            if (!profileMod.IsEnabled) {
                continue;
            }

            var modWriteUtc = TryGetModFolderWriteTimeUtc(profileMod.Mod.Id);
            if (modWriteUtc is not null && modWriteUtc.Value > cutoffUtc) {
                continue;
            }

            seededMods[profileMod.Mod.Id.ToString()] = BuildSnapshotUnsafe(profileMod);
        }

        var snapshot = new OutputMergeSnapshot {
            MergedAtUtc = lastOutputWriteUtc.Value,
            MergedMods = seededMods
        };

        _data.Outputs[outputKey] = snapshot;
        SaveUnsafe();
        return snapshot;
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
