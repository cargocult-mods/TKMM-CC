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
/// Scans remembered local folders for newer versions of installed mods (by filename version tokens,
/// internal .tkcl metadata versions/IDs, or newer file timestamps on the same path).
/// </summary>
public static partial class LocalModUpdateScanner
{
    private static readonly string[] SupportedExtensions = [".tkcl", ".zip", ".7z", ".rar"];

    [GeneratedRegex(@"(?:^|[\s._\-\(\[])v(\d+(?:\.\d+)*)([a-z]?)(?:[\s._\-\)\]]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex PrefixVVersionRegex();

    [GeneratedRegex(@"(?:^|[\s._\-\(\[])(\d+\.\d+(?:\.\d+)*)([a-z]?)(?:[\s._\-\)\]]|$)", RegexOptions.IgnoreCase)]
    private static partial Regex BareSemverRegex();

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

        string installedBase = NormalizeBaseName(record?.SourceFileName is { Length: > 0 } sf ? sf : mod.Name);
        string altBase = NormalizeBaseName(mod.Name);
        bool installedIsCombo = IsComboBundleName(mod.Name) || (record is not null && IsComboBundleName(record.SourceFileName));

        var installedFileVer = TryExtractVersionFromName(record?.SourceFileName) ?? TryExtractVersionFromName(mod.Name);
        var installedMetaVer = TryParseVersion(mod.Version);
        bool hasNonDefaultMetaVer = installedMetaVer is not null && !IsDefaultOneZeroZero(mod.Version);

        LocalModUpdateCandidate? best = null;
        ParsedVersion? bestVersion = null;
        DateTime bestMtime = DateTime.MinValue;

        foreach (var folder in folders) {
            var entries = GetOrScanFolder(folder, folderCache);
            foreach (var file in entries) {
                if (!installedIsCombo && file.IsCombo) {
                    continue;
                }

                // Exact same path check
                bool isSamePath = record is not null
                    && !string.IsNullOrWhiteSpace(record.SourcePath)
                    && string.Equals(record.SourcePath, file.FullPath, StringComparison.OrdinalIgnoreCase);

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

                ParsedVersion? candVersion = null;
                string? currentLabel = null;
                string? newLabel = null;
                string? reason = null;

                // 1. Prefer internal .tkcl version comparison when candidate has a real .tkcl version
                if (tkcl is not null && TryParseVersion(tkcl.Version) is { } candTkclVer) {
                    var currentBaseline = hasNonDefaultMetaVer ? installedMetaVer : (installedFileVer ?? installedMetaVer);
                    if (currentBaseline is not null && candTkclVer.CompareTo(currentBaseline) > 0) {
                        candVersion = candTkclVer;
                        currentLabel = currentBaseline.Display;
                        newLabel = candTkclVer.Display;
                        reason = idMatched ? "tkcl version (same mod ID)" : "tkcl version";
                    }
                }

                // 2. Fallback to filename version comparison (e.g. Mabe v31a.zip -> v33.zip, Wellheads v12a -> v13)
                if (reason is null && file.FileVersion is { } candFileVer) {
                    var currentBaseline = installedFileVer ?? (hasNonDefaultMetaVer ? installedMetaVer : null);
                    if (currentBaseline is not null && candFileVer.CompareTo(currentBaseline) > 0) {
                        candVersion = candFileVer;
                        currentLabel = currentBaseline.Display;
                        newLabel = candFileVer.Display;
                        reason = "newer filename version";
                    }
                }

                // 3. Same file overwritten in place with a newer timestamp
                if (reason is null && isSamePath && record is not null
                    && record.SourceLastWriteUtc != default
                    && file.LastWriteUtc > record.SourceLastWriteUtc.AddSeconds(2)) {
                    currentLabel = installedFileVer?.Display ?? (hasNonDefaultMetaVer ? installedMetaVer!.Display : record.SourceLastWriteUtc.ToLocalTime().ToString("g"));
                    newLabel = file.FileVersion?.Display ?? file.LastWriteUtc.ToLocalTime().ToString("g");
                    reason = "source file modified";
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
        }

        return best;
    }

    public static string NormalizeBaseName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) {
            return string.Empty;
        }

        string s = name.Trim();

        // Strip known archive/mod extensions
        foreach (var ext in SupportedExtensions) {
            if (s.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) {
                s = s[..^ext.Length];
                break;
            }
        }

        // Strip version marker and any trailing release subtitle (e.g. "MSQ Wellheads v12a - Drowned...")
        var vMatch = PrefixVVersionRegex().Match(s);
        if (vMatch.Success && vMatch.Index >= 3) {
            s = s[..vMatch.Index];
        }
        else {
            var sMatch = BareSemverRegex().Match(s);
            if (sMatch.Success && sMatch.Index >= 3) {
                s = s[..sMatch.Index];
            }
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

        string stem = name.Trim();
        foreach (var ext in SupportedExtensions) {
            if (stem.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) {
                stem = stem[..^ext.Length];
                break;
            }
        }

        var vm = PrefixVVersionRegex().Match(stem);
        if (vm.Success) {
            return BuildParsedVersion(vm.Groups[1].Value, vm.Groups[2].Value);
        }

        var sm = BareSemverRegex().Match(stem);
        if (sm.Success) {
            return BuildParsedVersion(sm.Groups[1].Value, sm.Groups[2].Value);
        }

        return null;
    }

    public static ParsedVersion? TryParseVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) {
            return null;
        }

        string s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V')) {
            s = s[1..].Trim();
        }

        var m = Regex.Match(s, @"^(\d+(?:\.\d+)*)([a-z]?)(?:[-_\s]?(rc|beta|alpha|pre)(\d*))?$", RegexOptions.IgnoreCase);
        if (!m.Success) {
            return TryExtractVersionFromName(s);
        }

        return BuildParsedVersion(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value);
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
        int preRank = preTag.ToLowerInvariant() switch {
            "" => 3,
            "rc" => 2,
            "beta" => 1,
            "alpha" or "pre" => 0,
            _ => 1
        };
        int preOrdinal = int.TryParse(preNum, out var pn) ? pn : 0;
        string display = $"v{numeric}{letter}" + (string.IsNullOrEmpty(preTag) ? "" : $"-{preTag.ToLowerInvariant()}{preNum}");
        return new ParsedVersion(nums, letter, preRank, preOrdinal, display);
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
