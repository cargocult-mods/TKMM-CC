using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using Revrs.Extensions;
using TkSharp.Core;
using TkSharp.Core.IO.Serialization;
using TkSharp.Core.Models;
using static TkSharp.Core.IO.Serialization.TkBinaryWriter;

namespace Tkmm.Core.Services;

public sealed record LocalModUpdateCandidate(
    TkMod Mod,
    string CandidatePath,
    string CandidateFileName,
    string CurrentVersionLabel,
    string NewVersionLabel,
    string Reason,
    bool IsTkcl);

public sealed record TkclPeekInfo(Ulid Id, string Name, string Version);

/// <summary>
/// Holds the latest scanned local mod updates so the Home page mod list can display per-row alert badges.
/// </summary>
public sealed partial class LocalModUpdateTracker : ObservableObject
{
    private readonly ConcurrentDictionary<Ulid, LocalModUpdateCandidate> _available = new();

    public static LocalModUpdateTracker Shared { get; } = new();

    [ObservableProperty]
    private int _scanGeneration;

    public int Count => _available.Count;

    public bool HasUpdate(Ulid modId) => _available.ContainsKey(modId);

    public bool TryGetUpdate(Ulid modId, out LocalModUpdateCandidate? candidate)
        => _available.TryGetValue(modId, out candidate);

    public IReadOnlyList<LocalModUpdateCandidate> GetAll() => [.. _available.Values];

    public void ReplaceAll(IEnumerable<LocalModUpdateCandidate> candidates)
    {
        _available.Clear();
        foreach (var c in candidates) {
            _available[c.Mod.Id] = c;
        }

        ScanGeneration++;
        OnPropertyChanged(nameof(Count));
    }

    public void SetOne(Ulid modId, LocalModUpdateCandidate? candidate)
    {
        if (candidate is null) {
            _available.TryRemove(modId, out _);
        }
        else {
            _available[modId] = candidate;
        }

        ScanGeneration++;
        OnPropertyChanged(nameof(Count));
    }

    public void Clear(Ulid modId)
    {
        if (_available.TryRemove(modId, out _)) {
            ScanGeneration++;
            OnPropertyChanged(nameof(Count));
        }
    }
}

/// <summary>
/// Scans remembered local folders for newer versions of installed mods across arbitrary real-world
/// naming schemes (semver, v-prefixed, beta/rc/alpha/preview/wip/test, hotfix/patch/fix/rev/build,
/// date stamps, browser copy suffixes, internal .tkcl metadata IDs/versions, and newer same-version builds).
/// </summary>
public static partial class LocalModUpdateScanner
{
    private static readonly string[] SupportedExtensions = [".tkcl", ".zip", ".7z", ".rar"];

    // Qualifier right after a version number: tight delimiter (" ", "_", ".", or single "-" without surrounding spaces)
    // so release subtitles like "v2a - Grounded Test" or "v72 - Playtest fixes" are never misread as qualifiers.
    private const string QualifierPattern =
        @"(?:(?:(?<!\s)-|[\s._])?(?:(alpha|dev|wip|preview|pre|test|beta|rc|hotfix|patch|fix|rev|build|update|upd)[\s._\-]?(\d*)|(b|p|r)(\d+)))?";

    // Prefixed versions: v2, v2.1.0, v2.1.0 beta3, ver 2.1, version_1.4.2-rc1, (v33)
    [GeneratedRegex(
        @"(?:^|[\s._\-\(\[])(?:version|ver|v)[\s._\-]?(\d+(?:\.\d+)*)([a-z]?)" + QualifierPattern + @"(?=[\s._\-\)\]]|$)",
        RegexOptions.IgnoreCase)]
    private static partial Regex PrefixVVersionRegex();

    // Bare dotted versions: 2.1.0, 2.1.0 beta3, 1.4.2-rc1, 2.0a, 1.8.1_hotfix2
    [GeneratedRegex(
        @"(?:^|[\s._\-\(\[])(\d+\.\d+(?:\.\d+)*)([a-z]?)" + QualifierPattern + @"(?=[\s._\-\)\]]|$)",
        RegexOptions.IgnoreCase)]
    private static partial Regex BareSemverRegex();

    // Standalone named revision/prerelease/build token when no numeric version precedes it:
    // e.g. "MyMod beta 3.tkcl", "MyMod rc2.zip", "MyMod rev4.zip", "MyMod build 12.zip", "MyMod hotfix 2.zip"
    [GeneratedRegex(
        @"(?:^|[\s._\-\(\[])(?:(alpha|dev|wip|preview|pre|test|beta|rc|hotfix|patch|fix|rev|build|update|upd)[\s._\-]?(\d+)|(r)(\d+))(?=[\s._\-\)\]]|$)",
        RegexOptions.IgnoreCase)]
    private static partial Regex StandaloneTagVersionRegex();

    // Date-stamped builds: 2026-12-19, 2026_12_19, 2026.12.19, or 20261219
    [GeneratedRegex(
        @"(?:^|[\s._\-\(\[])(20\d{2})(?:[\-._]?([01]\d)[\-._]?([0-3]\d))(?=[\s._\-\)\]]|$)",
        RegexOptions.IgnoreCase)]
    private static partial Regex DateVersionRegex();

    // Game-version bracket/paren tags like [1.2.1], (1.2.1), [TOTK 1.2.1], (for 1.2.0), [TOTK]
    [GeneratedRegex(
        @"[\(\[]\s*(?:(?:for\s+)?(?:totk|zelda)\s+)?(?:(?:1\.[012]\.\d)|(?:totk))\s*[\)\]]",
        RegexOptions.IgnoreCase)]
    private static partial Regex GameTagRegex();

    // Trailing browser duplicate copy suffix like " (1)", " (2)"
    [GeneratedRegex(@"\s*\(\d+\)\s*$")]
    private static partial Regex BrowserCopySuffixRegex();

    [GeneratedRegex(@"[\s._\-]+")]
    private static partial Regex WhitespaceSepRegex();

    [GeneratedRegex(@"[^a-z0-9\s]")]
    private static partial Regex NonAlnumRegex();

    public static List<LocalModUpdateCandidate> ScanAll(
        IEnumerable<TkMod> mods,
        LocalModSourceStore? store = null,
        IReadOnlyList<string>? extraFolders = null,
        CancellationToken ct = default)
    {
        store ??= LocalModSourceStore.Shared;
        Dictionary<string, List<ScannedFileInfo>> folderCache = new(StringComparer.OrdinalIgnoreCase);
        List<LocalModUpdateCandidate> results = [];

        foreach (var mod in mods) {
            ct.ThrowIfCancellationRequested();
            if (FindUpdateForMod(mod, store, extraFolders, folderCache) is { } candidate) {
                results.Add(candidate);
            }
        }

        return results;
    }

    public static LocalModUpdateCandidate? FindUpdateForMod(
        TkMod mod,
        LocalModSourceStore? store = null,
        IReadOnlyList<string>? extraFolders = null,
        Dictionary<string, List<ScannedFileInfo>>? folderCache = null)
    {
        store ??= LocalModSourceStore.Shared;
        folderCache ??= new Dictionary<string, List<ScannedFileInfo>>(StringComparer.OrdinalIgnoreCase);

        var record = store.Get(mod.Id);
        List<string> folders = [];
        HashSet<string> seenFolders = new(StringComparer.OrdinalIgnoreCase);

        void TryAddFolder(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            try {
                var full = Path.GetFullPath(dir);
                if (Directory.Exists(full) && seenFolders.Add(full)) {
                    folders.Add(full);
                }
            }
            catch {
                // Ignore invalid path
            }
        }

        TryAddFolder(record?.SourceDirectory);
        if (extraFolders is not null) {
            foreach (var f in extraFolders) TryAddFolder(f);
        }
        foreach (var f in store.GetKnownFolders()) TryAddFolder(f);

        if (folders.Count == 0) {
            return null;
        }

        // Collect all candidate files across folders once
        List<ScannedFileInfo> allFiles = [];
        foreach (var folder in folders) {
            allFiles.AddRange(GetOrScanFolder(folder, folderCache));
        }

        // If the mod was imported before local-sources.json existed (record == null), try recovering its
        // original .tkcl source file in the scanned folders by exact Mod ID so beta/timestamp baselines work!
        string? baselinePath = record?.SourcePath;
        string? baselineFileName = record?.SourceFileName;
        DateTime baselineMtimeUtc = record?.SourceLastWriteUtc ?? default;

        if (record is null) {
            foreach (var file in allFiles) {
                if (!file.IsTkcl) continue;
                var peek = file.GetOrPeekTkcl();
                if (peek is not null && peek.Id == mod.Id) {
                    baselinePath = file.FullPath;
                    baselineFileName = file.FileName;
                    baselineMtimeUtc = file.LastWriteUtc;
                    break;
                }
            }
        }

        string installedBase = NormalizeBaseName(!string.IsNullOrWhiteSpace(baselineFileName) ? baselineFileName : mod.Name);
        string altBase = NormalizeBaseName(mod.Name);
        bool installedIsCombo = IsComboBundleName(mod.Name) || IsComboBundleName(baselineFileName);

        var installedFileVer = TryExtractVersionFromName(baselineFileName) ?? TryExtractVersionFromName(mod.Name);
        var installedMetaVer = TryParseVersion(mod.Version);
        bool hasNonDefaultMetaVer = installedMetaVer is not null && !IsDefaultOneZeroZero(mod.Version);
        var installedEffectiveVer = CombineMetaAndFileVersion(installedMetaVer, hasNonDefaultMetaVer, installedFileVer);

        LocalModUpdateCandidate? best = null;
        ParsedVersion? bestVersion = null;
        DateTime bestMtime = DateTime.MinValue;

        foreach (var file in allFiles) {
            if (!installedIsCombo && file.IsCombo) {
                continue;
            }

            bool isSamePath = !string.IsNullOrWhiteSpace(baselinePath)
                && string.Equals(baselinePath, file.FullPath, StringComparison.OrdinalIgnoreCase);

            bool idMatched = false;
            bool nameMatched = isSamePath
                || (!string.IsNullOrWhiteSpace(installedBase) && NamesMatch(installedBase, file.BaseName))
                || (!string.IsNullOrWhiteSpace(altBase) && NamesMatch(altBase, file.BaseName));

            // Peek internal .tkcl metadata when either name matched OR it's a .tkcl file (fast <1ms header read)
            TkclPeekInfo? tkcl = null;
            if (file.IsTkcl || (nameMatched && file.IsZip)) {
                tkcl = file.GetOrPeekTkcl();
                if (tkcl is not null && tkcl.Id == mod.Id) {
                    idMatched = true;
                }
                else if (!nameMatched && tkcl is not null && !string.IsNullOrWhiteSpace(tkcl.Name)) {
                    var tkclBase = NormalizeBaseName(tkcl.Name);
                    if (NamesMatch(installedBase, tkclBase) || NamesMatch(altBase, tkclBase)) {
                        nameMatched = true;
                    }
                }
            }

            if (!idMatched && !nameMatched) {
                continue;
            }

            var candMetaVer = tkcl is not null ? TryParseVersion(tkcl.Version) : null;
            bool candHasNonDefaultMeta = candMetaVer is not null && !IsDefaultOneZeroZero(tkcl?.Version);
            var candEffectiveVer = CombineMetaAndFileVersion(candMetaVer, candHasNonDefaultMeta, file.FileVersion);

            ParsedVersion? candVersion = null;
            string? currentLabel = null;
            string? newLabel = null;
            string? reason = null;

            // 1. Compare combined effective versions (handles semver, vN, beta/rc/alpha/wip/test -> final -> hotfix/rev/letter)
            if (candEffectiveVer is not null && installedEffectiveVer is not null) {
                int cmp = candEffectiveVer.CompareTo(installedEffectiveVer);
                if (cmp > 0) {
                    candVersion = candEffectiveVer;
                    currentLabel = installedEffectiveVer.Display;
                    newLabel = candEffectiveVer.Display;
                    if (tkcl is not null && candMetaVer is not null && installedMetaVer is not null && candMetaVer.CompareTo(installedMetaVer) > 0) {
                        reason = idMatched ? "tkcl version (same mod ID)" : "tkcl version";
                    }
                    else {
                        reason = idMatched ? "newer filename version (same mod ID)" : "newer filename version";
                    }
                }
                else if (cmp < 0) {
                    // Explicitly older version sitting in the folder (e.g. beta2 when beta3 is installed): never suggest!
                    continue;
                }
            }

            // 2. Same file overwritten in place with a newer timestamp
            if (reason is null && isSamePath && baselineMtimeUtc != default
                && file.LastWriteUtc > baselineMtimeUtc.AddSeconds(2)) {
                candVersion = candEffectiveVer;
                currentLabel = installedEffectiveVer?.Display ?? baselineMtimeUtc.ToLocalTime().ToString("g");
                newLabel = candEffectiveVer?.Display ?? file.LastWriteUtc.ToLocalTime().ToString("g");
                reason = "source file modified";
            }

            // 3. Different file for the same mod with equal version (or both unversioned) and strictly newer timestamp
            //    (e.g. "MyMod v2.1.0 - fix.tkcl" or "MyMod (1).zip" dropped after "MyMod v2.1.0.tkcl")
            if (reason is null && !isSamePath && baselineMtimeUtc != default
                && file.LastWriteUtc > baselineMtimeUtc.AddSeconds(2)
                && (candEffectiveVer is null || installedEffectiveVer is null || candEffectiveVer.CompareTo(installedEffectiveVer) == 0)) {
                candVersion = candEffectiveVer;
                currentLabel = installedEffectiveVer?.Display ?? baselineMtimeUtc.ToLocalTime().ToString("g");
                newLabel = candEffectiveVer?.Display ?? file.LastWriteUtc.ToLocalTime().ToString("g");
                reason = idMatched ? "newer build (same mod ID)" : "newer build (same version)";
            }

            if (reason is null) {
                continue;
            }

            bool isBetter = best is null
                || (candVersion is not null && (bestVersion is null || candVersion.CompareTo(bestVersion) > 0))
                || (candVersion is not null && bestVersion is not null && candVersion.CompareTo(bestVersion) == 0 && file.LastWriteUtc > bestMtime)
                || (candVersion is null && bestVersion is null && file.LastWriteUtc > bestMtime);

            if (isBetter) {
                best = new LocalModUpdateCandidate(
                    mod,
                    file.FullPath,
                    file.FileName,
                    currentLabel ?? mod.Version,
                    newLabel ?? file.FileName,
                    reason,
                    tkcl is not null);
                bestVersion = candVersion;
                bestMtime = file.LastWriteUtc;
            }
        }

        return best;
    }

    public static string NormalizeBaseName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) {
            return string.Empty;
        }

        string s = StripExtensionAndNoise(name);

        // Find the earliest version/date/standalone-tag token (at index >= 3 so short mod names aren't emptied)
        int cutIndex = int.MaxValue;

        void ConsiderMatch(Match m)
        {
            if (m.Success && m.Index >= 3 && m.Index < cutIndex) {
                cutIndex = m.Index;
            }
        }

        ConsiderMatch(PrefixVVersionRegex().Match(s));
        ConsiderMatch(BareSemverRegex().Match(s));
        ConsiderMatch(DateVersionRegex().Match(s));
        ConsiderMatch(StandaloneTagVersionRegex().Match(s));

        if (cutIndex < int.MaxValue) {
            s = s[..cutIndex];
        }

        s = s.ToLowerInvariant();
        s = NonAlnumRegex().Replace(s, " ");
        s = WhitespaceSepRegex().Replace(s, " ").Trim();
        return s;
    }

    public static bool NamesMatch(string a, string b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) {
            return false;
        }

        return string.Equals(a, b, StringComparison.Ordinal);
    }

    public static ParsedVersion? TryExtractVersionFromName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) {
            return null;
        }

        string stem = StripExtensionAndNoise(name);

        // 1. Prefer v/ver/version-prefixed matches (e.g. "v2.1.0 beta3", "ver 2.0", "ELink2 v3")
        var vMatches = PrefixVVersionRegex().Matches(stem);
        if (vMatches.Count > 0) {
            var chosen = PickBestTokenMatch(stem, vMatches);
            return BuildFromVersionMatch(chosen);
        }

        // 2. Bare dotted semver (e.g. "2.1.0 beta3", "1.4.2-rc1")
        var sMatches = BareSemverRegex().Matches(stem);
        if (sMatches.Count > 0) {
            var chosen = PickBestTokenMatch(stem, sMatches);
            return BuildFromVersionMatch(chosen);
        }

        // 3. Date-stamped builds (e.g. "2026-12-19" or "20261219")
        var dMatches = DateVersionRegex().Matches(stem);
        if (dMatches.Count > 0) {
            var dm = PickBestTokenMatch(stem, dMatches);
            if (int.TryParse(dm.Groups[1].Value, out int yr)
                && int.TryParse(dm.Groups[2].Value, out int mo) && mo is >= 1 and <= 12
                && int.TryParse(dm.Groups[3].Value, out int dy) && dy is >= 1 and <= 31) {
                return new ParsedVersion([yr, mo, dy], "", FinalReleaseRank, 0, $"{yr:D4}-{mo:D2}-{dy:D2}");
            }
        }

        // 4. Standalone revision/prerelease/build token without preceding numeric version (e.g. "MyMod beta 3", "MyMod rev4")
        var tMatches = StandaloneTagVersionRegex().Matches(stem);
        if (tMatches.Count > 0) {
            var tm = PickBestTokenMatch(stem, tMatches);
            string tag = !string.IsNullOrEmpty(tm.Groups[1].Value) ? tm.Groups[1].Value : tm.Groups[3].Value;
            string num = !string.IsNullOrEmpty(tm.Groups[2].Value) ? tm.Groups[2].Value : tm.Groups[4].Value;
            return BuildParsedVersion("0", "", tag, num);
        }

        return null;
    }

    public static ParsedVersion? TryParseVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) {
            return null;
        }

        string s = raw.Trim();
        if (s.StartsWith("version", StringComparison.OrdinalIgnoreCase)) {
            s = s[7..].TrimStart(' ', '.', '_', '-');
        }
        else if (s.StartsWith("ver", StringComparison.OrdinalIgnoreCase)) {
            s = s[3..].TrimStart(' ', '.', '_', '-');
        }
        else if (s.StartsWith('v') || s.StartsWith('V')) {
            s = s[1..].TrimStart(' ', '.', '_', '-');
        }

        var m = Regex.Match(
            s,
            @"^(\d+(?:\.\d+)*)([a-z]?)" + QualifierPattern + @"$",
            RegexOptions.IgnoreCase);
        if (!m.Success) {
            return TryExtractVersionFromName(s);
        }

        return BuildFromVersionMatch(m);
    }

    private const int FinalReleaseRank = 4;

    private static string StripExtensionAndNoise(string name)
    {
        string s = name.Trim();
        foreach (var ext in SupportedExtensions) {
            if (s.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) {
                s = s[..^ext.Length];
                break;
            }
        }

        s = BrowserCopySuffixRegex().Replace(s, "");
        s = GameTagRegex().Replace(s, " ");
        return s.Trim();
    }

    private static Match PickBestTokenMatch(string stem, MatchCollection matches)
    {
        if (matches.Count == 1) {
            return matches[0];
        }

        // If the final version token sits right at the end of the filename (e.g. "TDOH Compat - Mabe v33 ... ELink2 v2"),
        // it represents the package's own version; otherwise (e.g. "MSQ Wellheads v13 - subtitle"), use the first token.
        var last = matches[^1];
        string tail = stem[(last.Index + last.Length)..].Trim(' ', ')', ']', '-', '_', '.');
        return tail.Length == 0 ? last : matches[0];
    }

    private static ParsedVersion? BuildFromVersionMatch(Match m)
    {
        string numeric = m.Groups[1].Value;
        string letter = m.Groups[2].Value;
        string tag = !string.IsNullOrEmpty(m.Groups[3].Value) ? m.Groups[3].Value : m.Groups[5].Value;
        string tagNum = !string.IsNullOrEmpty(m.Groups[4].Value) ? m.Groups[4].Value : m.Groups[6].Value;
        return BuildParsedVersion(numeric, letter, tag, tagNum);
    }

    private static ParsedVersion? BuildParsedVersion(string numeric, string letterSuffix, string preTag = "", string preNum = "")
    {
        var parts = numeric.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) {
            return null;
        }

        int[] nums = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++) {
            if (!int.TryParse(parts[i], out nums[i])) {
                return null;
            }
        }

        string letter = letterSuffix.ToLowerInvariant();
        string normTag = preTag.ToLowerInvariant();
        int rank = normTag switch {
            "" => FinalReleaseRank,
            "alpha" or "dev" or "wip" => 0,
            "pre" or "preview" or "test" => 1,
            "beta" or "b" => 2,
            "rc" => 3,
            "hotfix" or "patch" or "fix" or "rev" or "r" or "build" or "p" or "upd" or "update" => 5,
            _ => 2
        };

        int ordinal = int.TryParse(preNum, out var pn) ? pn : 0;
        string displayTag = normTag switch {
            "b" => "beta",
            "p" => "patch",
            "r" => "rev",
            "upd" => "update",
            _ => normTag
        };

        string display = numeric == "0" && !string.IsNullOrEmpty(displayTag)
            ? $"{displayTag}{preNum}"
            : $"v{numeric}{letter}" + (string.IsNullOrEmpty(displayTag) ? "" : $"-{displayTag}{preNum}");

        return new ParsedVersion(nums, letter, rank, ordinal, display);
    }

    private static ParsedVersion? CombineMetaAndFileVersion(
        ParsedVersion? metaVer,
        bool hasNonDefaultMetaVer,
        ParsedVersion? fileVer)
    {
        if (!hasNonDefaultMetaVer) {
            return fileVer ?? metaVer;
        }

        if (fileVer is null) {
            return metaVer;
        }

        if (metaVer is not null && metaVer.HasSameNumbers(fileVer)) {
            if (metaVer.HasQualifier && !fileVer.HasQualifier) {
                return metaVer;
            }
            return fileVer;
        }

        return metaVer;
    }

    private static bool IsDefaultOneZeroZero(string? version)
    {
        if (string.IsNullOrWhiteSpace(version)) return true;
        var v = version.Trim().TrimStart('v', 'V');
        return v is "1.0.0" or "1.0" or "0.0.0";
    }

    private static bool IsComboBundleName(string? name)
        => !string.IsNullOrWhiteSpace(name) && name.TrimStart().StartsWith("[Combo", StringComparison.OrdinalIgnoreCase);

    public static TkclPeekInfo? TryPeekTkclMetadata(string filePath)
    {
        try {
            if (filePath.EndsWith(".tkcl", StringComparison.OrdinalIgnoreCase)) {
                using var fs = File.OpenRead(filePath);
                return TryReadTkclHeader(fs);
            }

            if (filePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) {
                using var zip = ZipFile.OpenRead(filePath);
                var tkclEntry = zip.Entries.FirstOrDefault(e =>
                    e.FullName.EndsWith(".tkcl", StringComparison.OrdinalIgnoreCase) && e.Length > 16);
                if (tkclEntry is not null) {
                    using var entryStream = tkclEntry.Open();
                    using var ms = new MemoryStream();
                    // Copy up to 256 KB (metadata header sits right at the start)
                    byte[] buf = new byte[16384];
                    int total = 0;
                    int read;
                    while (total < 262144 && (read = entryStream.Read(buf, 0, buf.Length)) > 0) {
                        ms.Write(buf, 0, read);
                        total += read;
                    }
                    ms.Position = 0;
                    return TryReadTkclHeader(ms);
                }
            }
        }
        catch {
            // Corrupt or unreadable archive; fall back cleanly to filename matching
        }

        return null;
    }

    private static TkclPeekInfo? TryReadTkclHeader(Stream stream)
    {
        try {
            if (stream.Read<uint>() != TKPK_MAGIC) {
                return null;
            }

            if (stream.Read<uint>() != TKPK_VERSION) {
                return null;
            }

            var mod = TkBinaryReader.ReadTkMod(new TkModContext(), stream, NoOpSystemProvider.Instance);
            return new TkclPeekInfo(mod.Id, mod.Name ?? string.Empty, mod.Version ?? string.Empty);
        }
        catch {
            return null;
        }
    }

    private static List<ScannedFileInfo> GetOrScanFolder(string folder, Dictionary<string, List<ScannedFileInfo>> cache)
    {
        if (cache.TryGetValue(folder, out var existing)) {
            return existing;
        }

        List<ScannedFileInfo> list = [];
        try {
            foreach (var file in Directory.EnumerateFiles(folder)) {
                var ext = Path.GetExtension(file);
                if (!SupportedExtensions.Any(e => ext.Equals(e, StringComparison.OrdinalIgnoreCase))) {
                    continue;
                }

                var fileName = Path.GetFileName(file);
                list.Add(new ScannedFileInfo(
                    file,
                    fileName,
                    NormalizeBaseName(fileName),
                    TryExtractVersionFromName(fileName),
                    File.GetLastWriteTimeUtc(file),
                    ext.Equals(".tkcl", StringComparison.OrdinalIgnoreCase),
                    ext.Equals(".zip", StringComparison.OrdinalIgnoreCase),
                    IsComboBundleName(fileName)));
            }
        }
        catch {
            // Folder unreadable or disconnected share
        }

        cache[folder] = list;
        return list;
    }

    public sealed class ScannedFileInfo(
        string fullPath,
        string fileName,
        string baseName,
        ParsedVersion? fileVersion,
        DateTime lastWriteUtc,
        bool isTkcl,
        bool isZip,
        bool isCombo)
    {
        private bool _peeked;
        private TkclPeekInfo? _tkcl;

        public string FullPath { get; } = fullPath;
        public string FileName { get; } = fileName;
        public string BaseName { get; } = baseName;
        public ParsedVersion? FileVersion { get; } = fileVersion;
        public DateTime LastWriteUtc { get; } = lastWriteUtc;
        public bool IsTkcl { get; } = isTkcl;
        public bool IsZip { get; } = isZip;
        public bool IsCombo { get; } = isCombo;

        public TkclPeekInfo? GetOrPeekTkcl()
        {
            if (!_peeked) {
                _peeked = true;
                _tkcl = TryPeekTkclMetadata(FullPath);
            }
            return _tkcl;
        }
    }

    public sealed record ParsedVersion(int[] Numbers, string LetterSuffix, int PreReleaseRank, int PreReleaseNumber, string Display)
        : IComparable<ParsedVersion>
    {
        public bool HasQualifier => PreReleaseRank != FinalReleaseRank || !string.IsNullOrEmpty(LetterSuffix);

        public bool HasSameNumbers(ParsedVersion other)
        {
            int len = Math.Max(Numbers.Length, other.Numbers.Length);
            for (int i = 0; i < len; i++) {
                int a = i < Numbers.Length ? Numbers[i] : 0;
                int b = i < other.Numbers.Length ? other.Numbers[i] : 0;
                if (a != b) return false;
            }
            return true;
        }

        public int CompareTo(ParsedVersion? other)
        {
            if (other is null) return 1;
            int len = Math.Max(Numbers.Length, other.Numbers.Length);
            for (int i = 0; i < len; i++) {
                int a = i < Numbers.Length ? Numbers[i] : 0;
                int b = i < other.Numbers.Length ? other.Numbers[i] : 0;
                int cmp = a.CompareTo(b);
                if (cmp != 0) return cmp;
            }

            int preCmp = PreReleaseRank.CompareTo(other.PreReleaseRank);
            if (preCmp != 0) return preCmp;

            int preNumCmp = PreReleaseNumber.CompareTo(other.PreReleaseNumber);
            if (preNumCmp != 0) return preNumCmp;

            return string.Compare(LetterSuffix, other.LetterSuffix, StringComparison.Ordinal);
        }
    }

    private sealed class NoOpSystemProvider : ITkSystemProvider
    {
        public static readonly NoOpSystemProvider Instance = new();
        public ITkModWriter GetSystemWriter(TkModContext context, bool enableRomfsBucketing = true) => throw new NotSupportedException();
        public ITkSystemSource GetSystemSource(string relativeFolderPath) => NoOpSystemSource.Instance;
    }

    private sealed class NoOpSystemSource : ITkSystemSource
    {
        public static readonly NoOpSystemSource Instance = new();
        public Stream OpenRead(string relativeFilePath) => Stream.Null;
        public bool Exists(string relativeFilePath) => false;
        public ITkSystemSource GetRelative(string relativeSourcePath) => this;
    }
}
