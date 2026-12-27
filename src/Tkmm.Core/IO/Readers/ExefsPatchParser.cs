using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using SharpCompress.Archives;
using TkSharp.Core;
using TkSharp.Core.Models;
using TkSharp.Packaging;

namespace Tkmm.Core.IO.Readers;

public sealed record PatchParseDiagnostics(
    int RecordCount,
    int AlignedWordsWritten,
    int SkippedHeaderBytes,
    int SkippedUnalignedBytes,
    int SkippedMalformedLines);

public sealed record PatchParseResult(
    TkPatch? Patch,
    PatchParseDiagnostics Diagnostics);

/// <summary>
/// Full IPS32/PATCH and IPSwitch .pchtxt parser fixing TkSharp's 4-byte IPS limitation
/// (where non-4-byte records lost stream sync) and ignored @flag offset_shift / multi-word
/// .pchtxt payloads, without modifying the upstream lib/TkSharp submodule.
/// </summary>
public static class ExefsPatchParser
{
    private const uint NsoHeaderLength = 0x100;
    private const uint Ips32Eof = 0x45454F46; // "EEOF"
    private const uint Ips24Eof = 0x00454F46; // "EOF"

    private static readonly Dictionary<string, string> KnownTotkBuildVersions = new(StringComparer.OrdinalIgnoreCase) {
        ["082ce09b06e33a123cb1e2770f5f9147709033db"] = "1.0.0",
        ["d5ad6ac71ef53e3e52417c1b81dbc9b4142aa3b3"] = "1.1.0",
        ["168dd518d925c7a327677286e72feda833314919"] = "1.1.1",
        ["9a10ed9435c06733da597d8094d9000ab5d3ee60"] = "1.1.2",
        ["6f32c68dd3bc7d77aa714b80e92a096a737cda77"] = "1.2.0",
        ["9b4e43650501a4d4489b4bbfdb740f26af3cf850"] = "1.2.1",
        ["6265f94d606242ce730ef721a8037dda8e4bfc63"] = "1.4.0",
        ["965eab9ceb8eb867f747da772022c95065c9b927"] = "1.4.1",
        ["5cb42b1cf25469fb0635fd046453d843c18bc8ab"] = "1.4.2",
        ["277178b7dba1b6d4949a84778d4abc58b31b34f5"] = "1.4.3",
    };

    public static string FormatBuildIdVersion(string? nsoBinaryId)
    {
        if (string.IsNullOrWhiteSpace(nsoBinaryId)) {
            return "Unknown";
        }

        var trimmed = nsoBinaryId.Trim();
        if (KnownTotkBuildVersions.TryGetValue(trimmed, out var version)) {
            return version;
        }

        var shortId = trimmed.Length > 12 ? trimmed[..12].ToUpperInvariant() : trimmed.ToUpperInvariant();
        return $"build {shortId}";
    }

    public static bool TryGetKnownVersion(string? nsoBinaryId, out string version)
    {
        if (!string.IsNullOrWhiteSpace(nsoBinaryId)
            && KnownTotkBuildVersions.TryGetValue(nsoBinaryId.Trim(), out var found)) {
            version = found;
            return true;
        }

        version = string.Empty;
        return false;
    }

    public static PatchParseResult ParseIps(Stream stream, string nsoBinaryId)
    {
        using MemoryStream ms = new();
        stream.CopyTo(ms);
        return ParseIps(ms.ToArray(), nsoBinaryId);
    }

    public static PatchParseResult ParseIps(ReadOnlySpan<byte> data, string nsoBinaryId)
    {
        if (data.Length < 5) {
            return new PatchParseResult(null, new PatchParseDiagnostics(0, 0, 0, 0, 1));
        }

        bool isIps32 = data[0] == (byte)'I' && data[1] == (byte)'P' && data[2] == (byte)'S'
                       && data[3] == (byte)'3' && data[4] == (byte)'2';
        bool isIps24 = !isIps32 && data[0] == (byte)'P' && data[1] == (byte)'A' && data[2] == (byte)'T'
                       && data[3] == (byte)'C' && data[4] == (byte)'H';

        if (!isIps32 && !isIps24) {
            return new PatchParseResult(null, new PatchParseDiagnostics(0, 0, 0, 0, 1));
        }

        int addrSize = isIps32 ? 4 : 3;
        uint eofMarker = isIps32 ? Ips32Eof : Ips24Eof;

        var bytesByMainOffset = new SortedDictionary<uint, byte>();
        int pos = 5;
        int recordCount = 0;
        int skippedHeaderBytes = 0;

        while (pos + addrSize <= data.Length) {
            uint fileOffset = isIps32
                ? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4))
                : ((uint)data[pos] << 16) | ((uint)data[pos + 1] << 8) | data[pos + 2];
            pos += addrSize;

            if (fileOffset == eofMarker) {
                break;
            }

            if (pos + 2 > data.Length) {
                break;
            }

            ushort size = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
            pos += 2;

            if (size == 0) {
                // IPS / IPS32 RLE record: 2-byte repeat count + 1-byte fill value.
                if (pos + 3 > data.Length) {
                    break;
                }

                ushort repeatCount = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(pos, 2));
                byte fill = data[pos + 2];
                pos += 3;
                recordCount++;

                for (uint i = 0; i < repeatCount; i++) {
                    ulong target = (ulong)fileOffset + i;
                    if (target < NsoHeaderLength || target - NsoHeaderLength > uint.MaxValue) {
                        skippedHeaderBytes++;
                        continue;
                    }

                    bytesByMainOffset[(uint)(target - NsoHeaderLength)] = fill;
                }
            }
            else {
                if (pos + size > data.Length) {
                    break;
                }

                recordCount++;
                for (int i = 0; i < size; i++) {
                    ulong target = (ulong)fileOffset + (uint)i;
                    if (target < NsoHeaderLength || target - NsoHeaderLength > uint.MaxValue) {
                        skippedHeaderBytes++;
                        continue;
                    }

                    bytesByMainOffset[(uint)(target - NsoHeaderLength)] = data[pos + i];
                }

                pos += size;
            }
        }

        return BuildPatchFromBytes(nsoBinaryId.Trim(), bytesByMainOffset, recordCount, skippedHeaderBytes, skippedMalformedLines: 0);
    }

    public static PatchParseResult ParsePchTxt(Stream stream)
    {
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return ParsePchTxt(reader.ReadToEnd());
    }

    public static PatchParseResult ParsePchTxt(string text)
    {
        string? nsoBinaryId = null;
        long offsetShift = 0;
        bool enabled = false;
        int recordCount = 0;
        int skippedHeaderBytes = 0;
        int skippedMalformedLines = 0;
        var bytesByMainOffset = new SortedDictionary<uint, byte>();

        using StringReader reader = new(text);
        string? rawLine;
        while ((rawLine = reader.ReadLine()) is not null) {
            var line = StripLineComment(rawLine).Trim();
            if (line.Length == 0) {
                continue;
            }

            if (nsoBinaryId is null) {
                if (line.StartsWith("@nsobid-", StringComparison.OrdinalIgnoreCase) && line.Length > 8) {
                    var token = line[8..].Trim();
                    int ws = IndexOfWhitespace(token);
                    nsoBinaryId = ws >= 0 ? token[..ws] : token;
                    continue;
                }

                // Tolerate leading comments/directives only if @nsobid- hasn't appeared yet; non-@ lines abort.
                if (line[0] == '@') {
                    continue;
                }

                return new PatchParseResult(null, new PatchParseDiagnostics(0, 0, 0, 0, 1));
            }

            if (line[0] == '@') {
                if (line.StartsWith("@enabled", StringComparison.OrdinalIgnoreCase)) {
                    enabled = true;
                }
                else if (line.StartsWith("@stop", StringComparison.OrdinalIgnoreCase)
                         || line.StartsWith("@disabled", StringComparison.OrdinalIgnoreCase)
                         || line.StartsWith("@off", StringComparison.OrdinalIgnoreCase)) {
                    enabled = false;
                }
                else if (TryParseOffsetShiftDirective(line, out var parsedShift)) {
                    offsetShift = parsedShift;
                }

                continue;
            }

            if (!enabled) {
                continue;
            }

            if (!TryParsePchTxtWriteLine(line, out ulong rawOffset, out byte[] payload)) {
                skippedMalformedLines++;
                continue;
            }

            recordCount++;
            long ipsFileStart = (long)rawOffset + offsetShift;
            for (int i = 0; i < payload.Length; i++) {
                long target = ipsFileStart + i;
                if (target < NsoHeaderLength || target - NsoHeaderLength > uint.MaxValue) {
                    skippedHeaderBytes++;
                    continue;
                }

                bytesByMainOffset[(uint)(target - NsoHeaderLength)] = payload[i];
            }
        }

        if (string.IsNullOrWhiteSpace(nsoBinaryId)) {
            return new PatchParseResult(null, new PatchParseDiagnostics(0, 0, 0, 0, 1));
        }

        return BuildPatchFromBytes(nsoBinaryId, bytesByMainOffset, recordCount, skippedHeaderBytes, skippedMalformedLines);
    }

    public static bool RepairChangelogFromFolder(TkChangelog changelog, string rootFolder)
    {
        var exefsDir = FindSubdirectoryIgnoreCase(rootFolder, "exefs");
        if (exefsDir is null) {
            return false;
        }

        List<TkPatch> parsed = [];
        bool sawPatchFile = false;

        foreach (var file in Directory.EnumerateFiles(exefsDir, "*", SearchOption.TopDirectoryOnly)
                     .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)) {
            var ext = Path.GetExtension(file);
            if (ext.Equals(".ips", StringComparison.OrdinalIgnoreCase)) {
                sawPatchFile = true;
                var buildId = Path.GetFileNameWithoutExtension(file);
                try {
                    using var fs = File.OpenRead(file);
                    var res = ParseIps(fs, buildId);
                    if (res.Patch is not null) {
                        parsed.Add(res.Patch);
                        LogDiagnostics(file, res.Diagnostics);
                    }
                }
                catch (Exception ex) {
                    TkLog.Instance.LogWarning(ex, "[CodePatch] Failed to parse IPS file '{File}'.", file);
                }
            }
            else if (ext.Equals(".pchtxt", StringComparison.OrdinalIgnoreCase)) {
                sawPatchFile = true;
                try {
                    using var fs = File.OpenRead(file);
                    var res = ParsePchTxt(fs);
                    if (res.Patch is not null) {
                        parsed.Add(res.Patch);
                        LogDiagnostics(file, res.Diagnostics);
                    }
                }
                catch (Exception ex) {
                    TkLog.Instance.LogWarning(ex, "[CodePatch] Failed to parse pchtxt file '{File}'.", file);
                }
            }
        }

        if (!sawPatchFile) {
            return false;
        }

        changelog.PatchFiles.Clear();
        changelog.PatchFiles.AddRange(parsed);
        return true;
    }

    public static bool RepairModFromArchive(TkMod mod, IArchive archive)
    {
        // Fast check: skip archives with no exefs/*.ips or exefs/*.pchtxt files.
        var patchEntries = new List<(string RootPrefix, string FileName, string Ext, IArchiveEntry Entry)>();
        foreach (var entry in archive.Entries) {
            if (entry.IsDirectory || string.IsNullOrEmpty(entry.Key)) {
                continue;
            }

            if (TryMatchArchiveExefsPatch(entry.Key, out var rootPrefix, out var fileName, out var ext)) {
                patchEntries.Add((rootPrefix, fileName, ext, entry));
            }
        }

        if (patchEntries.Count == 0) {
            return false;
        }

        var byRoot = patchEntries
            .GroupBy(static x => x.RootPrefix, StringComparer.OrdinalIgnoreCase)
            .ToList();

        bool repairedAny = false;

        if (mod.OptionGroups.Count == 0) {
            // Single-root archive mod.
            if (byRoot.Count == 1) {
                var patches = ParseArchiveGroup(byRoot[0]);
                mod.Changelog.PatchFiles.Clear();
                mod.Changelog.PatchFiles.AddRange(patches);
                repairedAny = true;
            }

            return repairedAny;
        }

        // Multi-root archive mod: match each root prefix to the option created by ArchiveModReader.
        // ArchiveModReader sets Group.Name = parent folder (or "Options") and Option.Name = root leaf folder.
        var optionTargets = new List<(string GroupName, string OptionName, TkChangelog Changelog)>();
        foreach (var group in mod.OptionGroups) {
            foreach (var opt in group.Options) {
                optionTargets.Add((group.Name, opt.Name, opt.Changelog));
            }
        }

        foreach (var group in byRoot) {
            var (expectedGroup, expectedOption) = SplitArchiveRootNames(group.Key, mod.Name);
            var matched = optionTargets.FirstOrDefault(t =>
                string.Equals(t.GroupName, expectedGroup, StringComparison.OrdinalIgnoreCase)
                && string.Equals(t.OptionName, expectedOption, StringComparison.OrdinalIgnoreCase));

            if (matched.Changelog is null) {
                matched = optionTargets.FirstOrDefault(t =>
                    string.Equals(t.OptionName, expectedOption, StringComparison.OrdinalIgnoreCase));
            }

            if (matched.Changelog is not null) {
                var patches = ParseArchiveGroup(group);
                matched.Changelog.PatchFiles.Clear();
                matched.Changelog.PatchFiles.AddRange(patches);
                repairedAny = true;
            }
        }

        return repairedAny;
    }

    public static void RepairProjectFolderPatches(TkProject project)
    {
        if (!string.IsNullOrWhiteSpace(project.FolderPath) && Directory.Exists(project.FolderPath)) {
            RepairChangelogFromFolder(project.Mod.Changelog, project.FolderPath);
        }

        foreach (var group in project.Mod.OptionGroups) {
            foreach (var opt in group.Options) {
                if (project.TryGetPath(opt, out var optPath) && Directory.Exists(optPath)) {
                    RepairChangelogFromFolder(opt.Changelog, optPath);
                }
            }
        }
    }

    private static List<TkPatch> ParseArchiveGroup(
        IEnumerable<(string RootPrefix, string FileName, string Ext, IArchiveEntry Entry)> entries)
    {
        var parsed = new List<TkPatch>();
        foreach (var item in entries.OrderBy(static x => x.FileName, StringComparer.OrdinalIgnoreCase)) {
            try {
                using var stream = item.Entry.OpenEntryStream();
                var res = item.Ext.Equals(".ips", StringComparison.OrdinalIgnoreCase)
                    ? ParseIps(stream, Path.GetFileNameWithoutExtension(item.FileName))
                    : ParsePchTxt(stream);

                if (res.Patch is not null) {
                    parsed.Add(res.Patch);
                    LogDiagnostics(item.Entry.Key ?? item.FileName, res.Diagnostics);
                }
            }
            catch (Exception ex) {
                TkLog.Instance.LogWarning(ex, "[CodePatch] Failed to parse archive patch entry '{Entry}'.", item.Entry.Key);
            }
        }

        return parsed;
    }

    private static bool TryMatchArchiveExefsPatch(string key, out string rootPrefix, out string fileName, out string ext)
    {
        rootPrefix = string.Empty;
        fileName = string.Empty;
        ext = string.Empty;

        var normalized = key.Replace('\\', '/').TrimStart('/');
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) {
            return false;
        }

        // Only direct children of an exefs/ folder: [...]/exefs/<file>.ips or <file>.pchtxt
        if (!parts[^2].Equals("exefs", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        fileName = parts[^1];
        ext = Path.GetExtension(fileName);
        if (!ext.Equals(".ips", StringComparison.OrdinalIgnoreCase)
            && !ext.Equals(".pchtxt", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        rootPrefix = parts.Length > 2
            ? string.Join('/', parts[..^2])
            : string.Empty;
        return true;
    }

    private static (string GroupName, string OptionName) SplitArchiveRootNames(string rootPrefix, string archiveBaseName)
    {
        if (string.IsNullOrEmpty(rootPrefix)) {
            return ("Options", archiveBaseName);
        }

        var normalized = rootPrefix.Replace('\\', '/').TrimEnd('/');
        var lastSlash = normalized.LastIndexOf('/');
        if (lastSlash < 0) {
            return ("Options", normalized);
        }

        return (normalized[..lastSlash], normalized[(lastSlash + 1)..]);
    }

    private static PatchParseResult BuildPatchFromBytes(
        string nsoBinaryId,
        SortedDictionary<uint, byte> bytesByMainOffset,
        int recordCount,
        int skippedHeaderBytes,
        int skippedMalformedLines)
    {
        var patch = new TkPatch(nsoBinaryId);
        int skippedUnalignedBytes = 0;

        // Group written bytes by 4-byte aligned ARM64 word boundary.
        var wordAddresses = new HashSet<uint>();
        foreach (var off in bytesByMainOffset.Keys) {
            wordAddresses.Add(off & ~3u);
        }

        foreach (var wordAddr in wordAddresses.OrderBy(static a => a)) {
            bool has0 = bytesByMainOffset.TryGetValue(wordAddr, out byte b0);
            bool has1 = bytesByMainOffset.TryGetValue(wordAddr + 1, out byte b1);
            bool has2 = bytesByMainOffset.TryGetValue(wordAddr + 2, out byte b2);
            bool has3 = bytesByMainOffset.TryGetValue(wordAddr + 3, out byte b3);

            if (has0 && has1 && has2 && has3) {
                patch.Entries[wordAddr] = ((uint)b0 << 24) | ((uint)b1 << 16) | ((uint)b2 << 8) | b3;
            }
            else {
                if (has0) skippedUnalignedBytes++;
                if (has1) skippedUnalignedBytes++;
                if (has2) skippedUnalignedBytes++;
                if (has3) skippedUnalignedBytes++;
            }
        }

        var diag = new PatchParseDiagnostics(
            RecordCount: recordCount,
            AlignedWordsWritten: patch.Entries.Count,
            SkippedHeaderBytes: skippedHeaderBytes,
            SkippedUnalignedBytes: skippedUnalignedBytes,
            SkippedMalformedLines: skippedMalformedLines);
        return new PatchParseResult(patch, diag);
    }

    private static string StripLineComment(string line)
    {
        int idx = line.IndexOf("//", StringComparison.Ordinal);
        return idx >= 0 ? line[..idx] : line;
    }

    private static int IndexOfWhitespace(string s)
    {
        for (int i = 0; i < s.Length; i++) {
            if (char.IsWhiteSpace(s[i])) {
                return i;
            }
        }

        return -1;
    }

    private static bool TryParseOffsetShiftDirective(string line, out long shift)
    {
        shift = 0;
        var tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 3
            || !tokens[0].Equals("@flag", StringComparison.OrdinalIgnoreCase)
            || !tokens[1].Equals("offset_shift", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        var raw = tokens[2].Trim();
        bool negative = false;
        if (raw.StartsWith('-')) {
            negative = true;
            raw = raw[1..];
        }
        else if (raw.StartsWith('+')) {
            raw = raw[1..];
        }

        long parsed;
        if (raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) {
            if (!long.TryParse(raw[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out parsed)) {
                return false;
            }
        }
        else if (!long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)) {
            return false;
        }

        shift = negative ? -parsed : parsed;
        return true;
    }

    private static bool TryParsePchTxtWriteLine(string line, out ulong rawOffset, out byte[] payload)
    {
        rawOffset = 0;
        payload = [];

        var tokens = line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length < 2) {
            return false;
        }

        var addrToken = tokens[0];
        if (addrToken.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) {
            addrToken = addrToken[2..];
        }

        if (!ulong.TryParse(addrToken, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rawOffset)) {
            return false;
        }

        var valToken = tokens[1];
        if (valToken.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) {
            valToken = valToken[2..];
        }

        if (valToken.Length < 2 || (valToken.Length % 2) != 0) {
            return false;
        }

        for (int i = 0; i < valToken.Length; i++) {
            if (!Uri.IsHexDigit(valToken[i])) {
                return false;
            }
        }

        try {
            payload = Convert.FromHexString(valToken);
            return payload.Length > 0;
        }
        catch {
            return false;
        }
    }

    private static string? FindSubdirectoryIgnoreCase(string parent, string childName)
    {
        if (!Directory.Exists(parent)) {
            return null;
        }

        foreach (var dir in Directory.EnumerateDirectories(parent)) {
            if (Path.GetFileName(dir).Equals(childName, StringComparison.OrdinalIgnoreCase)) {
                return dir;
            }
        }

        return null;
    }

    private static void LogDiagnostics(string sourceName, PatchParseDiagnostics diag)
    {
        if (diag.SkippedHeaderBytes > 0 || diag.SkippedUnalignedBytes > 0 || diag.SkippedMalformedLines > 0) {
            TkLog.Instance.LogWarning(
                "[CodePatch] Parsed '{Source}': {Words} aligned 4-byte word(s) from {Records} record(s) (skipped {HeaderBytes} header byte(s), {UnalignedBytes} unaligned/partial byte(s), {BadLines} malformed line(s)).",
                sourceName, diag.AlignedWordsWritten, diag.RecordCount, diag.SkippedHeaderBytes,
                diag.SkippedUnalignedBytes, diag.SkippedMalformedLines);
        }
    }
}
