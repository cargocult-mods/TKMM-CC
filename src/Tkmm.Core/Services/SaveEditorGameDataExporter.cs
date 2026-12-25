using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Hashing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using BymlLibrary;
using BymlLibrary.Nodes.Containers;
using CommunityToolkit.HighPerformance;
using Microsoft.Extensions.Logging;
using Revrs;
using SarcLibrary;
using Tkmm.Core.Providers;
using TkSharp.Core;
using TkSharp.Core.Models;
using TkSharp.Merging.ChangelogBuilders.GameData;
using TkSharp.Merging.Mergers.GameData;

namespace Tkmm.Core.Services;

public sealed record SaveEditorExportSource(
    string DisplayName,
    string? CacheKey,
    string ContentSignature,
    string? SourceRootFolder,
    TkChangelog Changelog);

public sealed record SaveEditorExportRequest(
    string OutputPath,
    int GameVersion,
    string RecipeSignature,
    byte[]? ZsDicPackBytes,
    IReadOnlyList<SaveEditorExportSource> Sources,
    IReadOnlyList<string> KnownNames);

public sealed record SaveEditorExportResult(
    bool SkippedByCache,
    string CsvPath,
    int TotalVariables,
    int NamedVariables,
    int UnnamedVariables,
    int EnumValueRules,
    double ScanSeconds,
    double MatchSeconds,
    double TotalSeconds,
    int SourcesScanned,
    int SourcesFromCache);

/// <summary>
/// Exports a Marc Robledo TOTK Master Editor compatible CSV (<c>mod-gamedata.csv</c>)
/// of all non-vanilla saved 32-bit GameData variables added by the currently merged mods.
/// Runs asynchronously in the background after Merge completes so Merge adds zero wait,
/// caches scanned tokens per installed mod/option version, and pools tokens across all
/// enabled mods when matching hashes.
/// </summary>
public sealed class SaveEditorGameDataExporter
{
    public const string CsvFileName = "mod-gamedata.csv";
    private const int ExporterVersion = 1;
    private const int WordCacheFormatVersion = 1;
    private const int MaxNonArchiveBytes = 15_000_000;
    private const int MaxArchiveBytes = 64_000_000;

    private static readonly HashSet<string> Valid32BitTables = new(
        SaveDataWriter.ValidTables.Where(static t => !string.Equals(t, "Bool64bitKey", StringComparison.Ordinal)),
        StringComparer.Ordinal);

    private static readonly int[] VanillaCheckVersions = [121, 120, 112, 111, 110, 100];

    private static readonly string[] SkipExtensions = [
        ".bfres", ".mc", ".bntx", ".txtg", ".bphsh", ".bwav", ".bars", ".bfsha", ".bnsh", ".bfevtm"
    ];

    private static readonly string[] FocusedPathKeywords = [
        "rsdb/actorinfo", "rsdb/challenge", "rsdb/location", "rsdb/pouchactorinfo",
        "rsdb/attachmentactorinfo", "rsdb/gamedata", "actorparam", "shop", "recipe", "banc/"
    ];

    private static readonly string[] FocusedTokenPrefixes = [
        "Weapon_", "Armor_", "Item_", "Shield_", "Bow_", "Arrow_", "Enemy_", "Npc_", "Obj_",
        "SpObj_", "Animal_", "FldObj_", "DgnObj_", "TBox_", "CC_", "Dm_", "Dungeon",
        "CheckPoint", "MinusField", "MainField"
    ];

    private sealed record NameTemplate(byte[] Prefix, byte[] Suffix, bool IsTop);

    private sealed class ModVariableInfo
    {
        public required uint Hash { get; init; }
        public required string TableName { get; set; }
        public List<string>? RawValues { get; set; }
        public List<string> OwnerMods { get; } = [];
    }

    private sealed class SourceWords
    {
        public HashSet<string> ExactTokens { get; } = new(StringComparer.Ordinal);
        public HashSet<string> FocusedBases { get; } = new(StringComparer.Ordinal);
        public HashSet<string> EventCandidates { get; } = new(StringComparer.Ordinal);
        public HashSet<string> ExplicitNames { get; } = new(StringComparer.Ordinal);
    }

    private static readonly Lazy<(NameTemplate[] Full, NameTemplate[] Top)> TemplatesLazy = new(LoadEmbeddedTemplates);

    private static SaveEditorGameDataExporter? _shared;
    public static SaveEditorGameDataExporter Shared => _shared ??= new SaveEditorGameDataExporter(
        Path.Combine(TKMM.BaseDirectory, ".data2", "gamedata-word-cache"));

    private readonly string _wordCacheDir;
    private readonly Lock _jobLock = new();
    private CancellationTokenSource? _activeCts;
    private Task<SaveEditorExportResult?>? _activeTask;
    private byte[]? _cachedZsDicPackBytes;

    public SaveEditorGameDataExporter(string wordCacheDir)
    {
        _wordCacheDir = wordCacheDir;
    }

    public static string GetCsvPath(string? mergeOutput = null)
        => Path.Combine(mergeOutput ?? TKMM.MergedOutputFolder, CsvFileName);

    public static void RemoveCsv(string? mergeOutput = null)
    {
        TryDeleteFile(GetCsvPath(mergeOutput));
    }

    public bool IsExportRunning {
        get {
            lock (_jobLock) {
                return _activeTask is { IsCompleted: false };
            }
        }
    }

    public void CancelPending()
    {
        CancellationTokenSource? oldCts;
        lock (_jobLock) {
            oldCts = _activeCts;
            _activeCts = null;
            _activeTask = null;
        }

        if (oldCts is not null) {
            try {
                oldCts.Cancel();
            }
            catch {
                // Ignore cancellation exceptions
            }
            finally {
                oldCts.Dispose();
            }
        }
    }

    public async Task<SaveEditorExportResult?> WaitForPendingAsync(CancellationToken ct = default)
    {
        Task<SaveEditorExportResult?>? task;
        lock (_jobLock) {
            task = _activeTask;
        }

        if (task is null) {
            return null;
        }

        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    public void SchedulePostMergeExport(SaveEditorExportRequest request)
    {
        CancellationTokenSource? oldCts;
        var cts = new CancellationTokenSource();

        lock (_jobLock) {
            oldCts = _activeCts;
            _activeCts = cts;
            _activeTask = Task.Run(() => RunExportSafe(request, cts.Token), cts.Token);
        }

        if (oldCts is not null) {
            try {
                oldCts.Cancel();
            }
            catch {
                // Ignore
            }
            finally {
                oldCts.Dispose();
            }
        }
    }

    public Task<SaveEditorExportResult> ExportNowAsync(SaveEditorExportRequest request, CancellationToken ct = default)
    {
        return Task.Run(() => RunExport(request, ct), ct);
    }

    /// <summary>
    /// Builds a self-contained export request from the current profile and ROM before the ROM is disposed.
    /// </summary>
    public SaveEditorExportRequest CreateRequest(
        TkProfile profile,
        string mergeOutput,
        string modsFolderPath,
        ITkRom tkRom,
        TkChangelog? pinwickChangelog,
        IReadOnlyList<string>? pinwickKnownNames)
    {
        byte[]? zsDicBytes = _cachedZsDicPackBytes;
        if (zsDicBytes is null) {
            try {
                using var buf = tkRom.GetVanilla("Pack/ZsDic.pack.zs", out var isMissing);
                if (!isMissing && buf.Span.Length > 0) {
                    zsDicBytes = buf.Span.ToArray();
                    _cachedZsDicPackBytes = zsDicBytes;
                }
            }
            catch (Exception ex) {
                TkLog.Instance.LogWarning(ex, "[SaveEditorCsv] Could not snapshot ZsDic.pack.zs; continuing without ROM zstd dictionaries.");
            }
        }

        List<SaveEditorExportSource> sources = [];
        var recipeBuilder = new StringBuilder(512);
        recipeBuilder.Append("v=").Append(ExporterVersion)
            .Append("|gv=").Append(tkRom.GameVersion)
            .Append("|pw=").Append(pinwickChangelog is not null)
            .Append('\n');

        var optimizerId = TkOptimizerService.GetStaticId();
        var enabledMods = profile.Mods
            .Where(pm => pm.IsEnabled && pm.Mod.Id != optimizerId)
            .ToList();

        // Match TkModManager.GetMergeTargets priority order (lowest -> highest priority so later overrides earlier)
        for (int i = enabledMods.Count - 1; i >= 0; i--) {
            var pm = enabledMods[i];
            var mod = pm.Mod;
            var modRootDir = Path.Combine(modsFolderPath, mod.Id.ToString());

            if (mod.Changelog is { Source: not null } rootCl) {
                var rootSig = ComputeRomfsFolderSignature(modRootDir, rootCl);
                sources.Add(new SaveEditorExportSource(
                    DisplayName: mod.Name,
                    CacheKey: $"{mod.Id}_root",
                    ContentSignature: rootSig,
                    SourceRootFolder: modRootDir,
                    Changelog: rootCl));
                recipeBuilder.Append(mod.Id).Append("|root|").Append(rootSig).Append('\n');
            }

            var selectedOpts = pm.SelectedOptions.Values
                .SelectMany(static g => g)
                .OrderBy(static o => o.Priority)
                .ToList();

            foreach (var opt in selectedOpts) {
                if (opt.Changelog is not { Source: not null } optCl) {
                    continue;
                }

                var optDir = Path.Combine(modRootDir, opt.Id.ToString());
                var optSig = ComputeRomfsFolderSignature(optDir, optCl);
                sources.Add(new SaveEditorExportSource(
                    DisplayName: mod.Name,
                    CacheKey: $"{mod.Id}_{opt.Id}",
                    ContentSignature: optSig,
                    SourceRootFolder: optDir,
                    Changelog: optCl));
                recipeBuilder.Append(mod.Id).Append('|').Append(opt.Id).Append('|').Append(optSig).Append('\n');
            }
        }

        if (pinwickChangelog is { Source: not null }) {
            sources.Add(new SaveEditorExportSource(
                DisplayName: "Auto-Pinwick",
                CacheKey: null,
                ContentSignature: string.Empty,
                SourceRootFolder: null,
                Changelog: pinwickChangelog));

            if (pinwickKnownNames is { Count: > 0 }) {
                foreach (var name in pinwickKnownNames.OrderBy(static s => s, StringComparer.Ordinal)) {
                    recipeBuilder.Append("pw:").Append(name).Append('\n');
                }
            }
        }

        var recipeHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(recipeBuilder.ToString()))).AsSpan(0, 16).ToString();

        return new SaveEditorExportRequest(
            OutputPath: mergeOutput,
            GameVersion: tkRom.GameVersion,
            RecipeSignature: recipeHash,
            ZsDicPackBytes: zsDicBytes,
            Sources: sources,
            KnownNames: pinwickKnownNames ?? []);
    }

    private SaveEditorExportResult? RunExportSafe(SaveEditorExportRequest request, CancellationToken ct)
    {
        try {
            return RunExport(request, ct);
        }
        catch (OperationCanceledException) {
            TkLog.Instance.LogInformation("[SaveEditorCsv] Background export cancelled (superseded by a newer merge or output clear).");
            return null;
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "[SaveEditorCsv] Background export failed; merge output is unaffected.");
            return null;
        }
    }

    private SaveEditorExportResult RunExport(SaveEditorExportRequest request, CancellationToken ct)
    {
        var totalSw = Stopwatch.StartNew();
        var csvPath = GetCsvPath(request.OutputPath);

        if (IsExistingCsvUpToDate(csvPath, request.RecipeSignature, out var cachedTotal, out var cachedNamed, out var cachedUnnamed)) {
            totalSw.Stop();
            TkLog.Instance.LogInformation(
                "[SaveEditorCsv] Reusing existing {File} ({Named}/{Total} named, unchanged recipe {Recipe}).",
                CsvFileName, cachedNamed, cachedTotal, request.RecipeSignature);
            return new SaveEditorExportResult(
                SkippedByCache: true,
                CsvPath: csvPath,
                TotalVariables: cachedTotal,
                NamedVariables: cachedNamed,
                UnnamedVariables: cachedUnnamed,
                EnumValueRules: 0,
                ScanSeconds: 0,
                MatchSeconds: 0,
                TotalSeconds: totalSw.Elapsed.TotalSeconds,
                SourcesScanned: 0,
                SourcesFromCache: request.Sources.Count);
        }

        ct.ThrowIfCancellationRequested();

        using var zstd = CreateZstd(request.ZsDicPackBytes);

        // 1. Collect all non-vanilla saved 32-bit variables across merged changelogs.
        var variables = CollectModVariables(request.Sources, request.GameVersion, zstd, ct);
        if (variables.Count == 0) {
            TryDeleteFile(csvPath);
            totalSw.Stop();
            TkLog.Instance.LogInformation("[SaveEditorCsv] No custom saved GameData variables in current merge; removed stale {File} if present.", CsvFileName);
            return new SaveEditorExportResult(
                SkippedByCache: false,
                CsvPath: csvPath,
                TotalVariables: 0,
                NamedVariables: 0,
                UnnamedVariables: 0,
                EnumValueRules: 0,
                ScanSeconds: 0,
                MatchSeconds: 0,
                TotalSeconds: totalSw.Elapsed.TotalSeconds,
                SourcesScanned: 0,
                SourcesFromCache: 0);
        }

        // 2. Scan or load cached words per enabled mod/option, then pool across all enabled sources.
        var scanSw = Stopwatch.StartNew();
        var poolExact = new HashSet<string>(StringComparer.Ordinal);
        var poolFocused = new HashSet<string>(StringComparer.Ordinal);
        var poolEvents = new HashSet<string>(StringComparer.Ordinal);
        var poolExplicit = new HashSet<string>(request.KnownNames, StringComparer.Ordinal);

        int sourcesScanned = 0;
        int sourcesFromCache = 0;

        foreach (var source in request.Sources) {
            ct.ThrowIfCancellationRequested();

            SourceWords words;
            if (!string.IsNullOrWhiteSpace(source.CacheKey)
                && TryLoadWordCache(source.CacheKey, source.ContentSignature, out var cachedWords)) {
                words = cachedWords;
                sourcesFromCache++;
            }
            else {
                words = ScanSourceWords(source, zstd, ct);
                sourcesScanned++;
                if (!string.IsNullOrWhiteSpace(source.CacheKey) && !string.IsNullOrEmpty(source.ContentSignature)) {
                    SaveWordCache(source.CacheKey, source.ContentSignature, words);
                }
            }

            poolExact.UnionWith(words.ExactTokens);
            poolFocused.UnionWith(words.FocusedBases);
            poolEvents.UnionWith(words.EventCandidates);
            poolExplicit.UnionWith(words.ExplicitNames);
        }

        scanSw.Stop();

        // 3. Pooled hash matching (Pass 0 explicit -> Pass 1 exact+events -> Pass 2 focused x 816 -> Pass 3 broad x 71).
        var matchSw = Stopwatch.StartNew();
        var resolved = ResolveNames(variables.Keys, poolExplicit, poolExact, poolFocused, poolEvents, ct);
        matchSw.Stop();

        // 4. Write Marc Robledo Master Editor CSV atomically with Unix '\n' endings.
        ct.ThrowIfCancellationRequested();
        var (csvContent, enumRuleCount) = FormatMasterEditorCsv(
            variables,
            resolved,
            request.RecipeSignature,
            out int namedCount,
            out int unnamedCount);

        WriteAtomicUtf8Lf(csvPath, csvContent);
        totalSw.Stop();

        TkLog.Instance.LogInformation(
            "[SaveEditorCsv] Wrote {Path}: {Named}/{Total} named ({Unnamed} unnamed, {EnumRules} EnumValues rules) in {Total:F2}s (scan={Scan:F2}s [{Scanned} scanned, {Cached} cached], match={Match:F2}s).",
            csvPath, namedCount, variables.Count, unnamedCount, enumRuleCount,
            totalSw.Elapsed.TotalSeconds, scanSw.Elapsed.TotalSeconds, sourcesScanned, sourcesFromCache, matchSw.Elapsed.TotalSeconds);

        return new SaveEditorExportResult(
            SkippedByCache: false,
            CsvPath: csvPath,
            TotalVariables: variables.Count,
            NamedVariables: namedCount,
            UnnamedVariables: unnamedCount,
            EnumValueRules: enumRuleCount,
            ScanSeconds: scanSw.Elapsed.TotalSeconds,
            MatchSeconds: matchSw.Elapsed.TotalSeconds,
            TotalSeconds: totalSw.Elapsed.TotalSeconds,
            SourcesScanned: sourcesScanned,
            SourcesFromCache: sourcesFromCache);
    }

    private static TkZstd? CreateZstd(byte[]? zsDicPackBytes)
    {
        if (zsDicPackBytes is null || zsDicPackBytes.Length == 0) {
            return null;
        }

        var copy = new byte[zsDicPackBytes.Length];
        Buffer.BlockCopy(zsDicPackBytes, 0, copy, 0, zsDicPackBytes.Length);
        return new TkZstd(copy.AsSpan());
    }

    private static Dictionary<uint, ModVariableInfo> CollectModVariables(
        IReadOnlyList<SaveEditorExportSource> sources,
        int gameVersion,
        TkZstd? zstd,
        CancellationToken ct)
    {
        var result = new Dictionary<uint, ModVariableInfo>();
        var tableHashes = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var table in Valid32BitTables) {
            tableHashes[table] = XxHash3.HashToUInt64(table.AsSpan().Cast<char, byte>());
        }

        foreach (var source in sources) {
            ct.ThrowIfCancellationRequested();
            var cl = source.Changelog;
            if (cl.Source is null) {
                continue;
            }

            foreach (var entry in cl.ChangelogFiles) {
                if (entry.Type == ChangelogEntryType.Placeholder) {
                    continue;
                }

                if (!entry.Canonical.Equals("GameData/GameDataList.Product.byml", StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }

                var rawBytes = ReadBestVersionEntryBytes(cl, entry, gameVersion);
                if (rawBytes is null || rawBytes.Length == 0) {
                    continue;
                }

                byte[] bymlBytes = rawBytes;
                if (TkZstd.IsCompressed(rawBytes)) {
                    if (!TryDecompress(zstd, rawBytes, MaxArchiveBytes, out var decompressed)) {
                        continue;
                    }
                    bymlBytes = decompressed;
                }

                try {
                    var parsed = Byml.FromBinary(bymlBytes);
                    if (parsed.Value is not IDictionary<string, Byml> root) {
                        continue;
                    }

                    IDictionary<string, Byml> tables = root.TryGetValue("Data", out var dataNode)
                        && dataNode.Value is IDictionary<string, Byml> dataMap
                        ? dataMap
                        : root;

                    foreach (var (tableName, tableNode) in tables) {
                        if (!tableHashes.TryGetValue(tableName, out var tableNameHash)) {
                            continue;
                        }

                        if (tableNode.Value is IDictionary<uint, Byml> hashMap) {
                            foreach (var (hash, entryNode) in hashMap) {
                                ProcessGameDataEntry(result, hash, tableName, tableNameHash, entryNode, gameVersion, source.DisplayName);
                            }
                        }
                        else if (tableNode.Value is IList<Byml> arr) {
                            foreach (var entryNode in arr) {
                                if (entryNode.Value is not IDictionary<string, Byml> map) {
                                    continue;
                                }
                                if (!map.TryGetValue("Hash", out var hNode) || hNode.Value is not uint hash) {
                                    continue;
                                }
                                ProcessGameDataEntry(result, hash, tableName, tableNameHash, entryNode, gameVersion, source.DisplayName);
                            }
                        }
                    }
                }
                catch (Exception ex) {
                    TkLog.Instance.LogWarning(ex, "[SaveEditorCsv] Could not parse GameDataList in '{Mod}'.", source.DisplayName);
                }
            }
        }

        return result;
    }

    private static void ProcessGameDataEntry(
        Dictionary<uint, ModVariableInfo> result,
        uint hash,
        string tableName,
        ulong tableNameHash,
        Byml entryNode,
        int gameVersion,
        string ownerModName)
    {
        if (entryNode.Value is BymlChangeType.Remove) {
            result.Remove(hash);
            return;
        }

        if (entryNode.Value is not IDictionary<string, Byml> map) {
            return;
        }

        if (IsVanillaGameDataHash(gameVersion, tableNameHash, hash)) {
            return;
        }

        if (!map.TryGetValue("SaveFileIndex", out var sfiNode) || !TryGetInt32(sfiNode, out var saveFileIndex) || saveFileIndex < 0) {
            return;
        }

        List<string>? rawValues = null;
        if ((tableName is "Enum" or "EnumArray")
            && map.TryGetValue("RawValues", out var rvNode)
            && rvNode.Value is IList<Byml> rvList) {
            rawValues = new List<string>(rvList.Count);
            foreach (var item in rvList) {
                if (item.Value is string s && !string.IsNullOrEmpty(s)) {
                    rawValues.Add(s);
                }
            }
            if (rawValues.Count == 0) {
                rawValues = null;
            }
        }

        if (result.TryGetValue(hash, out var existing)) {
            existing.TableName = tableName;
            if (rawValues is not null) {
                existing.RawValues = rawValues;
            }
            if (!existing.OwnerMods.Contains(ownerModName, StringComparer.OrdinalIgnoreCase)) {
                existing.OwnerMods.Add(ownerModName);
            }
        }
        else {
            var info = new ModVariableInfo {
                Hash = hash,
                TableName = tableName,
                RawValues = rawValues
            };
            info.OwnerMods.Add(ownerModName);
            result[hash] = info;
        }
    }

    private static bool TryGetInt32(Byml node, out int value)
    {
        switch (node.Value) {
            case int i:
                value = i;
                return true;
            case uint u:
                value = unchecked((int)u);
                return true;
            case long l:
                value = unchecked((int)l);
                return true;
            default:
                value = -1;
                return false;
        }
    }

    private static bool IsVanillaGameDataHash(int gameVersion, ulong tableNameHash, uint hash)
    {
        try {
            if (GameDataIndex.TryGetIndex(gameVersion, tableNameHash, hash, out _)) {
                return true;
            }

            foreach (var ver in VanillaCheckVersions) {
                if (ver == gameVersion) {
                    continue;
                }
                if (GameDataIndex.TryGetIndex(ver, tableNameHash, hash, out _)) {
                    return true;
                }
            }
        }
        catch (KeyNotFoundException) {
            return false;
        }

        return false;
    }

    private static byte[]? ReadBestVersionEntryBytes(TkChangelog cl, TkChangelogEntry entry, int gameVersion)
    {
        if (cl.Source is null) {
            return null;
        }

        List<string> candidates = [];
        if (entry.Versions.Count == 0) {
            candidates.Add($"romfs/{entry.Canonical}");
        }
        else {
            if (entry.Versions.Contains(gameVersion)) {
                candidates.Add($"romfs/{entry.Canonical}{gameVersion}");
            }
            foreach (var v in entry.Versions.Where(v => v <= gameVersion).OrderByDescending(static v => v)) {
                var p = $"romfs/{entry.Canonical}{v}";
                if (!candidates.Contains(p, StringComparer.OrdinalIgnoreCase)) {
                    candidates.Add(p);
                }
            }
            foreach (var v in entry.Versions.OrderByDescending(static v => v)) {
                var p = $"romfs/{entry.Canonical}{v}";
                if (!candidates.Contains(p, StringComparer.OrdinalIgnoreCase)) {
                    candidates.Add(p);
                }
            }
            candidates.Add($"romfs/{entry.Canonical}");
        }

        foreach (var path in candidates) {
            if (!cl.Source.Exists(path)) {
                continue;
            }

            using var s = cl.Source.OpenRead(path);
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }

        return null;
    }

    private static SourceWords ScanSourceWords(SaveEditorExportSource source, TkZstd? zstd, CancellationToken ct)
    {
        var words = new SourceWords();

        if (!string.IsNullOrWhiteSpace(source.SourceRootFolder) && Directory.Exists(source.SourceRootFolder)) {
            // Optional author-supplied name list (extras/gamedata-names.txt, one variable name per line)
            var extraNamesPath = Path.Combine(source.SourceRootFolder, "extras", "gamedata-names.txt");
            if (File.Exists(extraNamesPath)) {
                try {
                    foreach (var rawLine in File.ReadLines(extraNamesPath, Encoding.UTF8)) {
                        var line = rawLine.Trim();
                        if (line.Length > 0 && !line.StartsWith('#')) {
                            words.ExplicitNames.Add(line);
                        }
                    }
                }
                catch {
                    // Ignore unreadable optional file
                }
            }

            // Scan ONLY this source's romfs/ subtree (never sibling option folders under a root mod folder).
            var romfsDir = Path.Combine(source.SourceRootFolder, "romfs");
            if (Directory.Exists(romfsDir)) {
                foreach (var file in Directory.EnumerateFiles(romfsDir, "*", SearchOption.AllDirectories)) {
                    ct.ThrowIfCancellationRequested();
                    var relPath = Path.GetRelativePath(romfsDir, file).Replace('\\', '/');
                    if (relPath.Contains("GameDataList", StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }

                    AddFilenameStem(relPath, words);
                    if (ShouldSkipByExtension(relPath)) {
                        continue;
                    }

                    try {
                        var fi = new FileInfo(file);
                        if (fi.Length == 0 || fi.Length > MaxArchiveBytes) {
                            continue;
                        }

                        var raw = File.ReadAllBytes(file);
                        ScanMaybeCompressedBlob(relPath, raw, zstd, words, ct);
                    }
                    catch {
                        // Ignore unreadable files
                    }
                }
            }
        }
        else if (source.Changelog.Source is { } src) {
            // In-memory changelog fallback (e.g. Auto-Pinwick or test sources)
            foreach (var entry in source.Changelog.ChangelogFiles) {
                ct.ThrowIfCancellationRequested();
                if (entry.Type == ChangelogEntryType.Placeholder
                    || entry.Canonical.Contains("GameDataList", StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }

                AddFilenameStem(entry.Canonical, words);
                if (ShouldSkipByExtension(entry.Canonical)) {
                    continue;
                }

                var raw = ReadBestVersionEntryBytes(source.Changelog, entry, 121);
                if (raw is { Length: > 0 and <= MaxArchiveBytes }) {
                    ScanMaybeCompressedBlob(entry.Canonical, raw, zstd, words, ct);
                }
            }

            foreach (var mals in source.Changelog.MalsFiles) {
                ct.ThrowIfCancellationRequested();
                var p = $"romfs/{mals}";
                if (!src.Exists(p)) {
                    continue;
                }
                try {
                    using var s = src.OpenRead(p);
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    ScanMaybeCompressedBlob(mals, ms.ToArray(), zstd, words, ct);
                }
                catch {
                    // Ignore
                }
            }
        }

        // Promote well-known prefix underscore tokens into focused bases (matches v2 prototype).
        foreach (var tok in words.ExactTokens) {
            if (tok.Length <= 70 && tok.Contains('_') && !tok.Contains('.')) {
                foreach (var prefix in FocusedTokenPrefixes) {
                    if (tok.StartsWith(prefix, StringComparison.Ordinal)) {
                        words.FocusedBases.Add(tok);
                        break;
                    }
                }
            }
        }

        return words;
    }

    private static void ScanMaybeCompressedBlob(string path, byte[] raw, TkZstd? zstd, SourceWords words, CancellationToken ct)
    {
        if (TkZstd.IsCompressed(raw)) {
            int maxSize = IsLikelyArchive(path) ? MaxArchiveBytes : MaxNonArchiveBytes;
            if (!TryDecompress(zstd, raw, maxSize, out var decompressed)) {
                return;
            }
            ScanBlob(path, decompressed, zstd, words, ct);
        }
        else {
            ScanBlob(path, raw, zstd, words, ct);
        }
    }

    private static void ScanBlob(string path, Span<byte> data, TkZstd? zstd, SourceWords words, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        AddFilenameStem(path, words);
        if (data.Length == 0 || ShouldSkipByExtension(path)) {
            return;
        }

        // SARC magic: "SARC"
        if (data.Length >= 20 && data[0] == (byte)'S' && data[1] == (byte)'A' && data[2] == (byte)'R' && data[3] == (byte)'C') {
            try {
                RevrsReader reader = new(data);
                ImmutableSarc sarc = new(ref reader);
                foreach (var (entryName, entryData) in sarc) {
                    if (!string.IsNullOrEmpty(entryName)) {
                        if (TkZstd.IsCompressed(entryData)) {
                            ScanMaybeCompressedBlob(entryName, entryData.ToArray(), zstd, words, ct);
                        }
                        else {
                            ScanBlob(entryName, entryData, zstd, words, ct);
                        }
                    }
                }
            }
            catch {
                // Fall back silently on malformed SARC
            }
            return;
        }

        if (data.Length > MaxNonArchiveBytes) {
            return;
        }

        bool isEventFlow = path.Contains("eventflow/", StringComparison.OrdinalIgnoreCase)
            && path.Contains(".bfevfl", StringComparison.OrdinalIgnoreCase);

        bool isFocusedFile = false;
        if (!isEventFlow) {
            foreach (var kw in FocusedPathKeywords) {
                if (path.Contains(kw, StringComparison.OrdinalIgnoreCase)) {
                    isFocusedFile = true;
                    break;
                }
            }
        }

        string? eventStem = null;
        if (isEventFlow) {
            eventStem = ExtractStem(path);
            if (!string.IsNullOrEmpty(eventStem)) {
                words.EventCandidates.Add($"HavePlayedEvent.{eventStem}");
            }
        }

        ExtractAsciiTokens(data, words, isEventFlow, eventStem, isFocusedFile);
    }

    private static void ExtractAsciiTokens(
        ReadOnlySpan<byte> data,
        SourceWords words,
        bool isEventFlow,
        string? eventStem,
        bool isFocusedFile)
    {
        var exactLookup = words.ExactTokens.GetAlternateLookup<ReadOnlySpan<char>>();
        var focusedLookup = words.FocusedBases.GetAlternateLookup<ReadOnlySpan<char>>();
        Span<char> charBuf = stackalloc char[128];

        int i = 0;
        int len = data.Length;
        while (i < len) {
            if (!IsTokenByte(data[i])) {
                i++;
                continue;
            }

            int start = i;
            i++;
            while (i < len && IsTokenByte(data[i])) {
                i++;
            }

            int tokLen = i - start;
            if (tokLen < 3 || tokLen > 120) {
                continue;
            }

            bool hasDot = false;
            int firstDot = -1;
            for (int k = 0; k < tokLen; k++) {
                byte b = data[start + k];
                charBuf[k] = (char)b;
                if (b == (byte)'.' && !hasDot) {
                    hasDot = true;
                    firstDot = k;
                }
            }

            var tokSpan = charBuf[..tokLen];
            string? materialized = null;

            if (!exactLookup.Contains(tokSpan)) {
                materialized = new string(tokSpan);
                words.ExactTokens.Add(materialized);
            }

            if (isEventFlow && !hasDot && tokLen <= 50 && !string.IsNullOrEmpty(eventStem)) {
                materialized ??= new string(tokSpan);
                words.EventCandidates.Add($"HavePlayedEvent.{eventStem}_{materialized}");
                words.EventCandidates.Add($"HavePlayedEvent.{eventStem}.{materialized}");
            }
            else if (isFocusedFile) {
                if (!hasDot && tokLen <= 80) {
                    if (!focusedLookup.Contains(tokSpan)) {
                        materialized ??= new string(tokSpan);
                        words.FocusedBases.Add(materialized);
                    }
                }
                else if (hasDot && firstDot is >= 3 and <= 80) {
                    var prefixSpan = charBuf[..firstDot];
                    if (!focusedLookup.Contains(prefixSpan)) {
                        words.FocusedBases.Add(new string(prefixSpan));
                    }
                }
            }
        }
    }

    private static bool IsTokenByte(byte b)
    {
        return (b >= (byte)'A' && b <= (byte)'Z')
            || (b >= (byte)'a' && b <= (byte)'z')
            || (b >= (byte)'0' && b <= (byte)'9')
            || b == (byte)'_' || b == (byte)'.' || b == (byte)'-';
    }

    private static void AddFilenameStem(string path, SourceWords words)
    {
        var stem = ExtractStem(path);
        if (stem.Length >= 3) {
            words.ExactTokens.Add(stem);
            words.FocusedBases.Add(stem);
        }
    }

    private static string ExtractStem(string path)
    {
        var name = Path.GetFileName(path);
        int dot = name.IndexOf('.');
        return dot >= 0 ? name[..dot] : name;
    }

    private static bool ShouldSkipByExtension(string path)
    {
        var span = path.AsSpan();
        if (span.EndsWith(".zs", StringComparison.OrdinalIgnoreCase)) {
            span = span[..^3];
        }

        foreach (var ext in SkipExtensions) {
            if (span.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) {
                return true;
            }
        }

        return false;
    }

    private static bool IsLikelyArchive(string path)
    {
        var span = path.AsSpan();
        if (span.EndsWith(".zs", StringComparison.OrdinalIgnoreCase)) {
            span = span[..^3];
        }

        return span.EndsWith(".pack", StringComparison.OrdinalIgnoreCase)
            || span.EndsWith(".sarc", StringComparison.OrdinalIgnoreCase)
            || span.EndsWith(".sbfarc", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryDecompress(TkZstd? zstd, byte[] compressed, int maxSize, out byte[] decompressed)
    {
        decompressed = [];
        try {
            int size = TkZstd.GetDecompressedSize(compressed);
            if (size <= 0 || size > maxSize) {
                return false;
            }

            if (zstd is not null) {
                decompressed = new byte[size];
                zstd.Decompress(compressed, decompressed, out _);
                return true;
            }

            using var fallback = new ZstdSharp.Decompressor();
            decompressed = new byte[size];
            fallback.Unwrap(compressed, decompressed);
            return true;
        }
        catch {
            return false;
        }
    }

    private static Dictionary<uint, string> ResolveNames(
        IEnumerable<uint> targetHashes,
        HashSet<string> poolExplicit,
        HashSet<string> poolExact,
        HashSet<string> poolFocused,
        HashSet<string> poolEvents,
        CancellationToken ct)
    {
        var remaining = new HashSet<uint>(targetHashes);
        var found = new Dictionary<uint, string>();

        // Pass 0: Explicit known names (Auto-Pinwick + author gamedata-names.txt)
        foreach (var name in poolExplicit) {
            if (remaining.Count == 0) break;
            uint h = MurmurHash3_32Utf8(name);
            if (remaining.Remove(h)) {
                found[h] = name;
            }
        }

        if (remaining.Count == 0) {
            return found;
        }

        // Pass 1: Direct exact tokens + EventFlow HavePlayedEvent candidates
        foreach (var tok in poolExact) {
            if (remaining.Count == 0) break;
            uint h = MurmurHash3_32Utf8(tok);
            if (remaining.Remove(h)) {
                found[h] = tok;
            }
        }

        foreach (var ev in poolEvents) {
            if (remaining.Count == 0) break;
            uint h = MurmurHash3_32Utf8(ev);
            if (remaining.Remove(h)) {
                found[h] = ev;
            }
        }

        if (remaining.Count == 0) {
            return found;
        }

        var (fullTemplates, topTemplates) = TemplatesLazy.Value;

        // Pass 2: Focused bases x all 816 vanilla templates
        if (poolFocused.Count > 0 && fullTemplates.Length > 0) {
            var hits = MatchBatch(remaining, poolFocused, fullTemplates, ct);
            foreach (var (h, name) in hits) {
                if (remaining.Remove(h)) {
                    found[h] = name;
                }
            }
        }

        if (remaining.Count == 0) {
            return found;
        }

        // Pass 3: Broad underscore tokens x 71 top templates
        if (topTemplates.Length > 0) {
            var broad = new List<string>();
            foreach (var tok in poolExact) {
                if (tok.Length is >= 4 and <= 70
                    && tok.Contains('_')
                    && !tok.Contains('.')
                    && !poolFocused.Contains(tok)) {
                    broad.Add(tok);
                }
            }

            if (broad.Count > 0) {
                var hits = MatchBatch(remaining, broad, topTemplates, ct);
                foreach (var (h, name) in hits) {
                    if (remaining.Remove(h)) {
                        found[h] = name;
                    }
                }
            }
        }

        return found;
    }

    private static ConcurrentDictionary<uint, string> MatchBatch(
        HashSet<uint> targetSet,
        IEnumerable<string> bases,
        NameTemplate[] templates,
        CancellationToken ct)
    {
        var hits = new ConcurrentDictionary<uint, string>();
        if (targetSet.Count == 0 || templates.Length == 0) {
            return hits;
        }

        // Build open-addressed power-of-2 hash table for ultra-fast membership checks.
        int tableSize = 4;
        while (tableSize < targetSet.Count * 4) {
            tableSize <<= 1;
        }

        var table = new uint[tableSize];
        uint mask = (uint)(tableSize - 1);
        bool hasZero = false;

        foreach (var h in targetSet) {
            if (h == 0) {
                hasZero = true;
                continue;
            }
            uint idx = h & mask;
            while (table[idx] != 0) {
                idx = (idx + 1) & mask;
            }
            table[idx] = h;
        }

        var baseList = bases as IList<string> ?? [.. bases];
        var options = new ParallelOptions {
            CancellationToken = ct,
            MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2)
        };

        Parallel.ForEach(Partitioner.Create(0, baseList.Count), options, range => {
            Span<byte> baseBuf = stackalloc byte[256];
            Span<byte> fullBuf = stackalloc byte[512];

            for (int i = range.Item1; i < range.Item2; i++) {
                if ((i & 0x3F) == 0) {
                    ct.ThrowIfCancellationRequested();
                }

                var baseStr = baseList[i];
                int baseByteLen = Encoding.UTF8.GetByteCount(baseStr);
                if (baseByteLen == 0 || baseByteLen > 240) {
                    continue;
                }

                Encoding.UTF8.GetBytes(baseStr, baseBuf);
                var baseBytes = baseBuf[..baseByteLen];

                for (int t = 0; t < templates.Length; t++) {
                    var tmpl = templates[t];
                    int totalLen = tmpl.Prefix.Length + baseByteLen + tmpl.Suffix.Length;
                    if (totalLen > fullBuf.Length) {
                        continue;
                    }

                    int pos = 0;
                    if (tmpl.Prefix.Length > 0) {
                        tmpl.Prefix.CopyTo(fullBuf);
                        pos += tmpl.Prefix.Length;
                    }
                    baseBytes.CopyTo(fullBuf[pos..]);
                    pos += baseByteLen;
                    if (tmpl.Suffix.Length > 0) {
                        tmpl.Suffix.CopyTo(fullBuf[pos..]);
                    }

                    uint h = MurmurHash3_32(fullBuf[..totalLen]);
                    if (ContainsHash(table, mask, hasZero, h)) {
                        hits.TryAdd(h, Encoding.UTF8.GetString(fullBuf[..totalLen]));
                    }
                }
            }
        });

        return hits;
    }

    private static bool ContainsHash(uint[] table, uint mask, bool hasZero, uint hash)
    {
        if (hash == 0) {
            return hasZero;
        }

        uint idx = hash & mask;
        while (true) {
            uint entry = table[idx];
            if (entry == hash) {
                return true;
            }
            if (entry == 0) {
                return false;
            }
            idx = (idx + 1) & mask;
        }
    }

    private static uint MurmurHash3_32Utf8(string text)
    {
        int byteCount = Encoding.UTF8.GetByteCount(text);
        if (byteCount <= 256) {
            Span<byte> buf = stackalloc byte[byteCount];
            Encoding.UTF8.GetBytes(text, buf);
            return MurmurHash3_32(buf);
        }

        return MurmurHash3_32(Encoding.UTF8.GetBytes(text));
    }

    public static uint MurmurHash3_32(ReadOnlySpan<byte> data, uint seed = 0)
    {
        const uint c1 = 0xcc9e2d51;
        const uint c2 = 0x1b873593;
        int len = data.Length;
        int nblocks = len >> 2;
        uint h1 = seed;

        for (int i = 0; i < nblocks; i++) {
            uint k1 = MemoryMarshal.Read<uint>(data[(i << 2)..]);
            k1 *= c1;
            k1 = (k1 << 15) | (k1 >> 17);
            k1 *= c2;
            h1 ^= k1;
            h1 = (h1 << 13) | (h1 >> 19);
            h1 = h1 * 5 + 0xe6546b64;
        }

        uint tail = 0;
        int rem = len & 3;
        int tailStart = nblocks << 2;
        if (rem >= 3) tail ^= (uint)data[tailStart + 2] << 16;
        if (rem >= 2) tail ^= (uint)data[tailStart + 1] << 8;
        if (rem >= 1) {
            tail ^= data[tailStart];
            tail *= c1;
            tail = (tail << 15) | (tail >> 17);
            tail *= c2;
            h1 ^= tail;
        }

        h1 ^= (uint)len;
        h1 ^= h1 >> 16;
        h1 *= 0x85ebca6b;
        h1 ^= h1 >> 13;
        h1 *= 0xc2b2ae35;
        h1 ^= h1 >> 16;
        return h1;
    }

    private static (string Csv, int EnumRuleCount) FormatMasterEditorCsv(
        Dictionary<uint, ModVariableInfo> variables,
        Dictionary<uint, string> resolvedNames,
        string recipeSignature,
        out int namedCount,
        out int unnamedCount)
    {
        namedCount = 0;
        unnamedCount = 0;

        var rows = new List<(uint Hash, string HashHex, string TableName, string VarName, string? Label, List<string>? RawValues)>(variables.Count);
        foreach (var info in variables.Values) {
            var hashHex = info.Hash.ToString("x8");
            if (resolvedNames.TryGetValue(info.Hash, out var name)) {
                namedCount++;
                rows.Add((info.Hash, hashHex, info.TableName, SanitizeCsvField(name), null, info.RawValues));
            }
            else {
                unnamedCount++;
                var unknownName = $"Unknown_{hashHex}";
                var ownerLabel = info.OwnerMods.Count > 0
                    ? SanitizeCsvField(string.Join(" / ", info.OwnerMods.Take(2)))
                    : "Mod";
                rows.Add((info.Hash, hashHex, info.TableName, unknownName, $"{ownerLabel}: {unknownName}", info.RawValues));
            }
        }

        rows.Sort(static (a, b) => {
            int c = string.Compare(a.VarName, b.VarName, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : string.Compare(a.HashHex, b.HashHex, StringComparison.Ordinal);
        });

        // Group Enum/EnumArray variables sharing identical RawValues into EnumValues; lines BEFORE variable rows.
        var enumGroups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var row in rows) {
            if (row.RawValues is not { Count: > 0 }) {
                continue;
            }
            var valuesKey = string.Join(",", row.RawValues.Select(SanitizeEnumToken));
            if (string.IsNullOrEmpty(valuesKey)) {
                continue;
            }
            if (!enumGroups.TryGetValue(valuesKey, out var names)) {
                names = [];
                enumGroups[valuesKey] = names;
            }
            names.Add(SanitizeEnumToken(row.VarName));
        }

        var sb = new StringBuilder(Math.Max(1024, rows.Count * 64));
        sb.Append("# TKMM-CC Mod Variables for TOTK Savegame Editor\n");
        sb.Append("# GeneratedUtc=").Append(DateTime.UtcNow.ToString("O"))
            .Append(" | Recipe=").Append(recipeSignature)
            .Append(" | ExporterVersion=").Append(ExporterVersion)
            .Append(" | Total=").Append(rows.Count)
            .Append(" | Named=").Append(namedCount)
            .Append(" | Unnamed=").Append(unnamedCount)
            .Append('\n');

        int enumRuleCount = 0;
        if (enumGroups.Count > 0) {
            sb.Append("\n# Enum values (must appear before variable rows)\n");
            foreach (var (valuesKey, names) in enumGroups.OrderBy(static kv => kv.Value[0], StringComparer.OrdinalIgnoreCase)) {
                // Chunk long variable lists so each EnumValues line stays readable and compact.
                const int chunkSize = 12;
                for (int offset = 0; offset < names.Count; offset += chunkSize) {
                    int count = Math.Min(chunkSize, names.Count - offset);
                    sb.Append("EnumValues;");
                    for (int k = 0; k < count; k++) {
                        if (k > 0) sb.Append(',');
                        sb.Append(names[offset + k]);
                    }
                    sb.Append(';').Append(valuesKey).Append('\n');
                    enumRuleCount++;
                }
            }
        }

        sb.Append("\n# Mod GameData variables\n");
        foreach (var row in rows) {
            sb.Append(row.HashHex).Append(';').Append(row.TableName).Append(';').Append(row.VarName);
            if (!string.IsNullOrEmpty(row.Label)) {
                sb.Append(';').Append(row.Label);
            }
            sb.Append('\n');
        }

        return (sb.ToString(), enumRuleCount);
    }

    private static string SanitizeCsvField(string value)
    {
        return value.Replace(';', ',').Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    private static string SanitizeEnumToken(string value)
    {
        return value.Replace(';', '_').Replace(',', '_').Replace('\r', ' ').Replace('\n', ' ').Trim();
    }

    private static bool IsExistingCsvUpToDate(
        string csvPath,
        string recipeSignature,
        out int total,
        out int named,
        out int unnamed)
    {
        total = 0;
        named = 0;
        unnamed = 0;

        if (!File.Exists(csvPath)) {
            return false;
        }

        try {
            using var sr = new StreamReader(csvPath, Encoding.UTF8);
            _ = sr.ReadLine();
            var metaLine = sr.ReadLine();
            if (string.IsNullOrWhiteSpace(metaLine) || !metaLine.StartsWith('#')) {
                return false;
            }

            if (!metaLine.Contains($"Recipe={recipeSignature}", StringComparison.Ordinal)
                || !metaLine.Contains($"ExporterVersion={ExporterVersion}", StringComparison.Ordinal)) {
                return false;
            }

            total = ExtractHeaderInt(metaLine, "Total=");
            named = ExtractHeaderInt(metaLine, "Named=");
            unnamed = ExtractHeaderInt(metaLine, "Unnamed=");
            return true;
        }
        catch {
            return false;
        }
    }

    private static int ExtractHeaderInt(string line, string key)
    {
        int idx = line.IndexOf(key, StringComparison.Ordinal);
        if (idx < 0) return 0;
        idx += key.Length;
        int end = idx;
        while (end < line.Length && char.IsDigit(line[end])) {
            end++;
        }
        return int.TryParse(line.AsSpan(idx, end - idx), out var val) ? val : 0;
    }

    private static string ComputeRomfsFolderSignature(string sourceRootFolder, TkChangelog cl)
    {
        var sb = new StringBuilder(192);
        sb.Append("cf=").Append(cl.ChangelogFiles.Count).Append("|mf=").Append(cl.MalsFiles.Count).Append('\n');

        var romfsDir = Path.Combine(sourceRootFolder, "romfs");
        if (Directory.Exists(romfsDir)) {
            long count = 0;
            long totalBytes = 0;
            long maxTicks = 0;
            try {
                foreach (var file in Directory.EnumerateFiles(romfsDir, "*", SearchOption.AllDirectories)) {
                    var fi = new FileInfo(file);
                    count++;
                    totalBytes += fi.Length;
                    if (fi.LastWriteTimeUtc.Ticks > maxTicks) {
                        maxTicks = fi.LastWriteTimeUtc.Ticks;
                    }
                }
            }
            catch {
                // Ignore transient I/O errors
            }
            sb.Append("romfs=").Append(count).Append(':').Append(totalBytes).Append(':').Append(maxTicks).Append('\n');
        }

        var extraNamesPath = Path.Combine(sourceRootFolder, "extras", "gamedata-names.txt");
        if (File.Exists(extraNamesPath)) {
            var fi = new FileInfo(extraNamesPath);
            sb.Append("extra=").Append(fi.Length).Append(':').Append(fi.LastWriteTimeUtc.Ticks).Append('\n');
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash.AsSpan(0, 8));
    }

    private bool TryLoadWordCache(string cacheKey, string expectedSignature, out SourceWords words)
    {
        words = new SourceWords();
        var path = GetWordCacheFilePath(cacheKey);
        if (!File.Exists(path)) {
            return false;
        }

        try {
            using var sr = new StreamReader(path, Encoding.UTF8);
            var header = sr.ReadLine();
            if (!string.Equals(header, $"v={WordCacheFormatVersion}|{expectedSignature}", StringComparison.Ordinal)) {
                return false;
            }

            HashSet<string>? target = null;
            string? line;
            while ((line = sr.ReadLine()) is not null) {
                if (line == "[EXACT]") { target = words.ExactTokens; continue; }
                if (line == "[FOCUSED]") { target = words.FocusedBases; continue; }
                if (line == "[EVENTS]") { target = words.EventCandidates; continue; }
                if (line == "[EXPLICIT]") { target = words.ExplicitNames; continue; }
                if (target is not null && line.Length > 0) {
                    target.Add(line);
                }
            }

            return true;
        }
        catch {
            return false;
        }
    }

    private void SaveWordCache(string cacheKey, string contentSignature, SourceWords words)
    {
        try {
            Directory.CreateDirectory(_wordCacheDir);
            var path = GetWordCacheFilePath(cacheKey);
            var tmp = path + ".tmp";

            using (var sw = new StreamWriter(tmp, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { NewLine = "\n" }) {
                sw.WriteLine($"v={WordCacheFormatVersion}|{contentSignature}");
                sw.WriteLine("[EXACT]");
                foreach (var s in words.ExactTokens) sw.WriteLine(s);
                sw.WriteLine("[FOCUSED]");
                foreach (var s in words.FocusedBases) sw.WriteLine(s);
                sw.WriteLine("[EVENTS]");
                foreach (var s in words.EventCandidates) sw.WriteLine(s);
                sw.WriteLine("[EXPLICIT]");
                foreach (var s in words.ExplicitNames) sw.WriteLine(s);
            }

            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "[SaveEditorCsv] Could not save word cache for '{Key}'.", cacheKey);
        }
    }

    private string GetWordCacheFilePath(string cacheKey)
    {
        var safe = new StringBuilder(cacheKey.Length);
        foreach (char c in cacheKey) {
            safe.Append(char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_');
        }
        return Path.Combine(_wordCacheDir, $"{safe}.txt");
    }

    private static void WriteAtomicUtf8Lf(string path, string content)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) {
            Directory.CreateDirectory(dir);
        }

        var tmp = path + ".tmp";
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, path, overwrite: true);
    }

    private static void TryDeleteFile(string path)
    {
        try {
            if (File.Exists(path)) {
                File.Delete(path);
            }
        }
        catch {
            // Ignore
        }
    }

    private static (NameTemplate[] Full, NameTemplate[] Top) LoadEmbeddedTemplates()
    {
        var asm = Assembly.GetExecutingAssembly();
        var resName = asm.GetManifestResourceNames()
            .FirstOrDefault(static n => n.EndsWith("GameDataTemplates.txt", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Embedded resource GameDataTemplates.txt not found in Tkmm.Core.");

        List<NameTemplate> full = [];
        List<NameTemplate> top = [];

        using var stream = asm.GetManifestResourceStream(resName)!;
        using var sr = new StreamReader(stream, Encoding.UTF8);
        string? line;
        while ((line = sr.ReadLine()) is not null) {
            if (line.Length == 0 || line[0] == '#') {
                continue;
            }

            var parts = line.Split('\t');
            if (parts.Length < 3) {
                continue;
            }

            bool isTop = parts[0].Equals("T", StringComparison.OrdinalIgnoreCase);
            var tmpl = new NameTemplate(
                Prefix: Encoding.UTF8.GetBytes(parts[1]),
                Suffix: Encoding.UTF8.GetBytes(parts[2]),
                IsTop: isTop);

            full.Add(tmpl);
            if (isTop) {
                top.Add(tmpl);
            }
        }

        return ([.. full], [.. top]);
    }
}
