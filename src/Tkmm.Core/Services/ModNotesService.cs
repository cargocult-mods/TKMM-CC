using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using TkSharp.Core;
using TkSharp.Core.Models;

namespace Tkmm.Core.Services;

public enum ModNoteMatchKind
{
    None,
    Manual,
    Hint,
    AutoMatched
}

public sealed record ModNoteFileInfo(
    string FullPath,
    string RelativePath,
    string FileName,
    string Stem,
    string FirstHeading);

public sealed record ResolvedModNote(
    bool HasNote,
    string? FilePath,
    string? DisplayName,
    ModNoteMatchKind MatchKind,
    string TooltipText)
{
    public static readonly ResolvedModNote Empty = new(
        HasNote: false,
        FilePath: null,
        DisplayName: null,
        MatchKind: ModNoteMatchKind.None,
        TooltipText: "Link a test note");
}

public sealed class ModNotesLinkData
{
    public Dictionary<string, string> ModLinks { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> OptionLinks { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

[JsonSerializable(typeof(ModNotesLinkData))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class ModNotesLinkJsonContext : JsonSerializerContext;

/// <summary>
/// Generic, zero-.tkcl-customization mod test-notes linker.
/// Resolves plain .md/.txt notes from any user-configured ModNotesFolder (or direct file paths)
/// via three tiers:
///   1. Explicit user pin stored in .data2/mod-notes-links.json (keyed by stable Mod/Option ULID).
///   2. Optional invisible Markdown hint in Description (&lt;!-- note: my-note --&gt;), resolved inside ModNotesFolder.
///   3. Automatic filename / first-heading match inside ModNotesFolder for any third-party mod.
/// Opens notes in the OS default app or via an optional user-configured URI/command template.
/// </summary>
public sealed partial class ModNotesService
{
    public const string SuppressedSentinel = "__NONE__";

    private static readonly Lock SyncLock = new();
    private static ModNotesService? _shared;

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase) {
        "the", "of", "and", "in", "on", "to", "for", "a", "an", "with", "from", "by", "at",
        "mod", "mods", "test", "stack", "rework", "reworks", "system", "pack", "core", "compat",
        "standalone", "proto", "prototype", "debug", "optional", "v1", "v2", "v3"
    };

    private static readonly string[] NoteExtensions = [".md", ".txt"];

    private readonly string _linksFilePath;
    private ModNotesLinkData _data;

    private string? _cachedFolderPath;
    private DateTime _cachedAtUtc;
    private List<ModNoteFileInfo> _cachedNotes = [];

    [GeneratedRegex(@"<!--\s*notes?\s*:\s*([^\r\n]+?)\s*-->", RegexOptions.IgnoreCase)]
    private static partial Regex NoteHintCommentRegex();

    [GeneratedRegex(@"\((v\d+(?:\.\d+)*[a-z]?)\)|\b(v\d+(?:\.\d+)*[a-z]?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex VersionTokenRegex();

    [GeneratedRegex(@"[^a-z0-9]+", RegexOptions.IgnoreCase)]
    private static partial Regex NonAlnumRegex();

    public static ModNotesService Shared => _shared ??= new ModNotesService(
        Path.Combine(TKMM.BaseDirectory, ".data2", "mod-notes-links.json"));

    public ModNotesService(string linksFilePath)
    {
        _linksFilePath = linksFilePath;
        _data = Load(linksFilePath);
    }

    public static string? ExtractNoteHint(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) {
            return null;
        }

        var match = NoteHintCommentRegex().Match(markdown);
        if (!match.Success) {
            return null;
        }

        var raw = match.Groups[1].Value.Trim().Trim('"', '\'');
        if (string.IsNullOrWhiteSpace(raw) || raw.Contains("..", StringComparison.Ordinal)) {
            return null;
        }

        return raw;
    }

    public void InvalidateNoteCache()
    {
        lock (SyncLock) {
            _cachedFolderPath = null;
            _cachedAtUtc = DateTime.MinValue;
            _cachedNotes = [];
        }
    }

    public IReadOnlyList<ModNoteFileInfo> ListAvailableNotes(string? notesFolderOverride = null, bool forceRefresh = false)
    {
        var folder = (notesFolderOverride ?? Config.Shared.ModNotesFolder)?.Trim();
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) {
            return [];
        }

        lock (SyncLock) {
            if (!forceRefresh
                && string.Equals(_cachedFolderPath, folder, StringComparison.OrdinalIgnoreCase)
                && (DateTime.UtcNow - _cachedAtUtc).TotalSeconds < 10) {
                return [.. _cachedNotes];
            }
        }

        var scanned = ScanNotesFolder(folder);

        lock (SyncLock) {
            _cachedFolderPath = folder;
            _cachedAtUtc = DateTime.UtcNow;
            _cachedNotes = scanned;
            return [.. scanned];
        }
    }

    public ResolvedModNote ResolveModNote(TkMod mod, string? notesFolderOverride = null)
        => ResolveInternal(
            isOption: false,
            idKey: mod.Id.ToString(),
            displayName: mod.Name,
            description: mod.Description,
            notesFolderOverride: notesFolderOverride);

    public ResolvedModNote ResolveOptionNote(TkModOption option, string? notesFolderOverride = null)
        => ResolveInternal(
            isOption: true,
            idKey: option.Id.ToString(),
            displayName: ModReviewStateStore.CleanOptionDisplayName(option.Name),
            description: option.Description,
            notesFolderOverride: notesFolderOverride);

    public ResolvedModNote ResolveByMetadata(
        string idKey,
        bool isOption,
        string displayName,
        string? description,
        string? notesFolderOverride = null)
        => ResolveInternal(isOption, idKey, displayName, description, notesFolderOverride);

    public void SetModNoteLink(Ulid modId, string? pathOrRelative, string? notesFolderOverride = null)
        => SetLinkInternal(isOption: false, modId.ToString(), pathOrRelative, notesFolderOverride);

    public void SetOptionNoteLink(Ulid optionId, string? pathOrRelative, string? notesFolderOverride = null)
        => SetLinkInternal(isOption: true, optionId.ToString(), pathOrRelative, notesFolderOverride);

    public void SuppressModNote(Ulid modId)
        => SetLinkRaw(isOption: false, modId.ToString(), SuppressedSentinel);

    public void SuppressOptionNote(Ulid optionId)
        => SetLinkRaw(isOption: true, optionId.ToString(), SuppressedSentinel);

    public void ClearModNoteLink(Ulid modId)
        => SetLinkRaw(isOption: false, modId.ToString(), null);

    public void ClearOptionNoteLink(Ulid optionId)
        => SetLinkRaw(isOption: true, optionId.ToString(), null);

    public string CreateNoteFile(
        string displayName,
        string? versionDisplay,
        string? summary,
        string? notesFolderOverride = null)
    {
        var folder = (notesFolderOverride ?? Config.Shared.ModNotesFolder)?.Trim();
        if (string.IsNullOrWhiteSpace(folder)) {
            throw new InvalidOperationException("Set a Mod Test Notes Folder in Settings first.");
        }

        Directory.CreateDirectory(folder);

        var slug = MakeSlug(StripVersionTags(displayName));
        if (string.IsNullOrWhiteSpace(slug)) {
            slug = "mod-note";
        }

        var targetPath = Path.Combine(folder, $"{slug}.md");
        if (!File.Exists(targetPath)) {
            var sb = new StringBuilder();
            sb.Append("# ").Append(displayName.Trim()).Append('\n').Append('\n');
            if (!string.IsNullOrWhiteSpace(versionDisplay)) {
                sb.Append("Current build: `").Append(versionDisplay.Trim()).Append("`\n\n");
            }
            if (!string.IsNullOrWhiteSpace(summary)) {
                sb.Append("## Focus\n").Append(summary.Trim()).Append('\n').Append('\n');
            }
            sb.Append("## Playtest Notes\n- [ ] Tested in game\n");
            File.WriteAllText(targetPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            InvalidateNoteCache();
        }

        return targetPath;
    }

    public static string ExpandOpenTarget(string filePath, string? openCommandTemplate, string? notesFolder = null)
    {
        var fullPath = Path.GetFullPath(filePath);
        var template = (openCommandTemplate ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(template)) {
            return fullPath;
        }

        var fileName = Path.GetFileName(fullPath);
        var nameNoExt = Path.GetFileNameWithoutExtension(fullPath);
        var rel = fileName;

        var folder = (notesFolder ?? Config.Shared.ModNotesFolder)?.Trim();
        if (!string.IsNullOrWhiteSpace(folder)) {
            try {
                var fullFolder = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (fullPath.StartsWith(fullFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) {
                    rel = Path.GetRelativePath(fullFolder, fullPath).Replace('\\', '/');
                }
            }
            catch {
                // Keep filename fallback
            }
        }

        var ext = Path.GetExtension(rel);
        var relNoExt = !string.IsNullOrEmpty(ext) && rel.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
            ? rel[..^ext.Length]
            : rel;

        return template
            .Replace("{path_uri}", Uri.EscapeDataString(fullPath), StringComparison.OrdinalIgnoreCase)
            .Replace("{path}", fullPath, StringComparison.OrdinalIgnoreCase)
            .Replace("{file_uri}", Uri.EscapeDataString(fileName), StringComparison.OrdinalIgnoreCase)
            .Replace("{file}", fileName, StringComparison.OrdinalIgnoreCase)
            .Replace("{name_uri}", Uri.EscapeDataString(nameNoExt), StringComparison.OrdinalIgnoreCase)
            .Replace("{name}", nameNoExt, StringComparison.OrdinalIgnoreCase)
            .Replace("{rel_noext_uri}", EscapeUriPath(relNoExt), StringComparison.OrdinalIgnoreCase)
            .Replace("{rel_noext}", relNoExt, StringComparison.OrdinalIgnoreCase)
            .Replace("{rel_uri}", EscapeUriPath(rel), StringComparison.OrdinalIgnoreCase)
            .Replace("{rel}", rel, StringComparison.OrdinalIgnoreCase);
    }

    public static void OpenNote(string filePath, string? openCommandTemplate = null, string? notesFolder = null)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) {
            throw new FileNotFoundException("Linked note file could not be found.", filePath);
        }

        var template = (openCommandTemplate ?? Config.Shared.ModNotesOpenCommand)?.Trim();
        var expanded = ExpandOpenTarget(filePath, template, notesFolder);

        if (string.IsNullOrWhiteSpace(template) || expanded.Contains("://", StringComparison.Ordinal)) {
            Process.Start(new ProcessStartInfo {
                FileName = expanded,
                UseShellExecute = true
            });
            return;
        }

        var (exe, args) = SplitCommandLine(expanded);
        Process.Start(new ProcessStartInfo {
            FileName = exe,
            Arguments = args,
            UseShellExecute = true
        });
    }

    private ResolvedModNote ResolveInternal(
        bool isOption,
        string idKey,
        string displayName,
        string? description,
        string? notesFolderOverride)
    {
        var folder = (notesFolderOverride ?? Config.Shared.ModNotesFolder)?.Trim();

        // Tier 1: explicit user link / suppression in .data2/mod-notes-links.json
        string? savedLink;
        lock (SyncLock) {
            var dict = isOption ? _data.OptionLinks : _data.ModLinks;
            dict.TryGetValue(idKey, out savedLink);
        }

        if (string.Equals(savedLink, SuppressedSentinel, StringComparison.Ordinal)) {
            return ResolvedModNote.Empty;
        }

        if (!string.IsNullOrWhiteSpace(savedLink)) {
            var resolvedPath = ResolveStoredPath(savedLink, folder);
            if (resolvedPath is not null && File.Exists(resolvedPath)) {
                var name = Path.GetFileName(resolvedPath);
                return new ResolvedModNote(
                    HasNote: true,
                    FilePath: resolvedPath,
                    DisplayName: name,
                    MatchKind: ModNoteMatchKind.Manual,
                    TooltipText: $"Open pinned note: {name}");
            }
        }

        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) {
            return ResolvedModNote.Empty;
        }

        // Tier 2: invisible standard Markdown comment <!-- note: stem -->
        var hint = ExtractNoteHint(description);
        if (!string.IsNullOrWhiteSpace(hint)) {
            var hintPath = TryFindHintedFile(folder, hint);
            if (hintPath is not null) {
                var name = Path.GetFileName(hintPath);
                return new ResolvedModNote(
                    HasNote: true,
                    FilePath: hintPath,
                    DisplayName: name,
                    MatchKind: ModNoteMatchKind.Hint,
                    TooltipText: $"Open note: {name}");
            }
        }

        // Tier 3: automatic filename / heading match in ModNotesFolder
        var notes = ListAvailableNotes(folder);
        if (notes.Count == 0) {
            return ResolvedModNote.Empty;
        }

        var best = FindBestAutoMatch(displayName, notes);
        if (best is not null) {
            return new ResolvedModNote(
                HasNote: true,
                FilePath: best.FullPath,
                DisplayName: best.FileName,
                MatchKind: ModNoteMatchKind.AutoMatched,
                TooltipText: $"Open auto-matched note: {best.FileName}");
        }

        return ResolvedModNote.Empty;
    }

    private void SetLinkInternal(bool isOption, string idKey, string? pathOrRelative, string? notesFolderOverride)
    {
        if (string.IsNullOrWhiteSpace(pathOrRelative)) {
            SetLinkRaw(isOption, idKey, null);
            return;
        }

        var stored = pathOrRelative.Trim();
        var folder = (notesFolderOverride ?? Config.Shared.ModNotesFolder)?.Trim();
        if (!string.IsNullOrWhiteSpace(folder) && Path.IsPathRooted(stored)) {
            try {
                var fullFolder = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var fullTarget = Path.GetFullPath(stored);
                if (fullTarget.StartsWith(fullFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) {
                    stored = Path.GetRelativePath(fullFolder, fullTarget).Replace('\\', '/');
                }
            }
            catch {
                // Keep full path if relative calculation fails
            }
        }

        SetLinkRaw(isOption, idKey, stored);
    }

    private void SetLinkRaw(bool isOption, string idKey, string? rawValue)
    {
        lock (SyncLock) {
            var dict = isOption ? _data.OptionLinks : _data.ModLinks;
            if (string.IsNullOrWhiteSpace(rawValue)) {
                dict.Remove(idKey);
            }
            else {
                dict[idKey] = rawValue;
            }
            SaveUnsafe();
        }
    }

    private static string? ResolveStoredPath(string savedLink, string? notesFolder)
    {
        if (Path.IsPathRooted(savedLink)) {
            return savedLink;
        }

        if (string.IsNullOrWhiteSpace(notesFolder)) {
            return null;
        }

        var normalized = savedLink.Replace('/', Path.DirectorySeparatorChar);
        var direct = Path.Combine(notesFolder, normalized);
        if (File.Exists(direct)) {
            return direct;
        }

        foreach (var ext in NoteExtensions) {
            var withExt = direct + ext;
            if (File.Exists(withExt)) {
                return withExt;
            }
        }

        return direct;
    }

    private static string? TryFindHintedFile(string folder, string hint)
    {
        var normalized = hint.Replace('\\', '/').Trim().TrimStart('/');
        if (string.IsNullOrWhiteSpace(normalized) || normalized.Contains("..", StringComparison.Ordinal)) {
            return null;
        }

        var candidate = Path.Combine(folder, normalized.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(candidate)) {
            return candidate;
        }

        if (string.IsNullOrEmpty(Path.GetExtension(candidate))) {
            foreach (var ext in NoteExtensions) {
                var withExt = candidate + ext;
                if (File.Exists(withExt)) {
                    return withExt;
                }
            }
        }

        return null;
    }

    private static List<ModNoteFileInfo> ScanNotesFolder(string folder)
    {
        var results = new List<ModNoteFileInfo>();
        try {
            ScanDirectory(folder, folder, depth: 0, maxDepth: 1, results);
            results.Sort(static (a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "[ModNotes] Could not scan notes folder '{Folder}'.", folder);
        }

        return results;
    }

    private static void ScanDirectory(string root, string dir, int depth, int maxDepth, List<ModNoteFileInfo> output)
    {
        foreach (var file in Directory.EnumerateFiles(dir)) {
            var fileName = Path.GetFileName(file);
            if (fileName.StartsWith('.') || fileName.Contains(".sync-conflict-", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            var ext = Path.GetExtension(fileName);
            if (!NoteExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)) {
                continue;
            }

            var rel = Path.GetRelativePath(root, file).Replace('\\', '/');
            var stem = Path.GetFileNameWithoutExtension(fileName);
            var heading = ReadFirstHeading(file);
            output.Add(new ModNoteFileInfo(file, rel, fileName, stem, heading));
        }

        if (depth >= maxDepth) {
            return;
        }

        foreach (var sub in Directory.EnumerateDirectories(dir)) {
            var dirName = Path.GetFileName(sub);
            if (string.IsNullOrEmpty(dirName) || dirName.StartsWith('.')) {
                continue;
            }
            try {
                ScanDirectory(root, sub, depth + 1, maxDepth, output);
            }
            catch {
                // Skip unreadable subdirectories
            }
        }
    }

    private static string ReadFirstHeading(string filePath)
    {
        try {
            using var sr = new StreamReader(filePath, Encoding.UTF8);
            for (int i = 0; i < 12; i++) {
                var line = sr.ReadLine();
                if (line is null) {
                    break;
                }
                var trimmed = line.Trim();
                if (trimmed.StartsWith('#')) {
                    return trimmed.TrimStart('#').Trim();
                }
            }
        }
        catch {
            // Ignore unreadable file
        }

        return string.Empty;
    }

    internal static ModNoteFileInfo? FindBestAutoMatch(string displayName, IReadOnlyList<ModNoteFileInfo> notes)
    {
        var cleaned = StripVersionTags(displayName);
        if (string.IsNullOrWhiteSpace(cleaned)) {
            return null;
        }

        var targetSlug = MakeCompactKey(cleaned);
        var targetTokens = TokenizeSignificant(cleaned);
        if (targetSlug.Length < 3 && targetTokens.Count == 0) {
            return null;
        }

        // Prefer top-level notes inside ModNotesFolder first so subfolder specs/archives
        // with matching filenames never tie against the primary note; fall back to subfolders
        // if no top-level note matches.
        var topLevel = notes.Where(static n => !n.RelativePath.Contains('/', StringComparison.Ordinal)).ToList();
        var topMatch = FindBestInPool(targetSlug, targetTokens, topLevel);
        if (topMatch is not null) {
            return topMatch;
        }

        var nested = notes.Where(static n => n.RelativePath.Contains('/', StringComparison.Ordinal)).ToList();
        return FindBestInPool(targetSlug, targetTokens, nested);
    }

    private static ModNoteFileInfo? FindBestInPool(
        string targetSlug,
        HashSet<string> targetTokens,
        IReadOnlyList<ModNoteFileInfo> pool)
    {
        if (pool.Count == 0) {
            return null;
        }

        ModNoteFileInfo? bestNote = null;
        double bestScore = 0;
        double secondBest = 0;

        foreach (var note in pool) {
            var score = ScoreNoteMatch(targetSlug, targetTokens, note);
            if (score > bestScore) {
                secondBest = bestScore;
                bestScore = score;
                bestNote = note;
            }
            else if (score > secondBest) {
                secondBest = score;
            }
        }

        if (bestNote is null || bestScore < 0.68) {
            return null;
        }

        // Avoid ambiguous ties on weak fuzzy matches
        if (bestScore < 0.95 && (bestScore - secondBest) < 0.08) {
            return null;
        }

        return bestNote;
    }

    private static double ScoreNoteMatch(string targetSlug, HashSet<string> targetTokens, ModNoteFileInfo note)
    {
        var stemSlug = MakeCompactKey(note.Stem);
        if (targetSlug.Length >= 3 && string.Equals(targetSlug, stemSlug, StringComparison.Ordinal)) {
            return 1.0;
        }

        double best = 0;

        // Compare against filename stem tokens
        var stemTokens = TokenizeSignificant(note.Stem);
        best = Math.Max(best, ScoreTokenSets(targetTokens, stemTokens, isHeading: false));

        // Direct slug containment (e.g. "msqwellheads" contains "wellheads", or "tdohcorehoodofthedepths" vs "hoodsightcovenant")
        if (stemSlug.Length >= 5 && targetSlug.Length >= 5) {
            if (targetSlug.EndsWith(stemSlug, StringComparison.Ordinal) || stemSlug.EndsWith(targetSlug, StringComparison.Ordinal)) {
                best = Math.Max(best, 0.88);
            }
        }

        // Compare against first Markdown heading (e.g. "# Great Central Mine Ghost Town Hub (`TDOH ...`)")
        if (!string.IsNullOrWhiteSpace(note.FirstHeading)) {
            var headingSlug = MakeCompactKey(StripVersionTags(note.FirstHeading));
            if (targetSlug.Length >= 4 && headingSlug.Contains(targetSlug, StringComparison.Ordinal)) {
                best = Math.Max(best, 0.92);
            }

            var headingTokens = TokenizeSignificant(note.FirstHeading);
            best = Math.Max(best, ScoreTokenSets(targetTokens, headingTokens, isHeading: true));
        }

        return best;
    }

    private static double ScoreTokenSets(HashSet<string> targetTokens, HashSet<string> candidateTokens, bool isHeading)
    {
        if (targetTokens.Count == 0 || candidateTokens.Count == 0) {
            return 0;
        }

        int exactShared = 0;
        foreach (var t in targetTokens) {
            if (candidateTokens.Contains(t)) {
                exactShared++;
            }
            else if (t.Length >= 5) {
                // Allow simple plural/prefix stems like "furnace"/"furnaces", "capsule"/"capsules", "wellhead"/"wellheads"
                foreach (var c in candidateTokens) {
                    if (c.Length >= 5 && (c.StartsWith(t, StringComparison.Ordinal) || t.StartsWith(c, StringComparison.Ordinal))) {
                        exactShared++;
                        break;
                    }
                }
            }
        }

        if (exactShared == 0) {
            return 0;
        }

        double targetCoverage = (double)exactShared / targetTokens.Count;
        double candidateCoverage = (double)exactShared / candidateTokens.Count;
        double union = targetTokens.Count + candidateTokens.Count - exactShared;
        double jaccard = union > 0 ? exactShared / union : 0;

        if (exactShared >= 2 && targetCoverage >= 0.99 && candidateCoverage >= 0.99) {
            return isHeading ? 0.93 : 0.96;
        }

        if (exactShared >= 2 && targetCoverage >= 0.99) {
            return isHeading ? 0.84 : 0.88;
        }

        if (exactShared >= 2 && candidateCoverage >= 0.99) {
            return isHeading ? 0.80 : 0.86;
        }

        if (exactShared == 1 && targetTokens.Count == 1 && candidateTokens.Count == 1) {
            return isHeading ? 0.82 : 0.90;
        }

        if (exactShared >= 2 && jaccard >= 0.5) {
            return Math.Min(0.85, 0.55 + jaccard * 0.4);
        }

        return 0;
    }

    private static string StripVersionTags(string text)
    {
        var s = ModReviewStateStore.CleanOptionDisplayName(text);
        s = VersionTokenRegex().Replace(s, " ");
        return s.Trim();
    }

    private static string MakeSlug(string text)
    {
        var cleaned = text.Replace("'", string.Empty, StringComparison.Ordinal)
            .Replace("\u2019", string.Empty, StringComparison.Ordinal);
        var slug = NonAlnumRegex().Replace(cleaned.ToLowerInvariant(), "-").Trim('-');
        return slug;
    }

    private static string MakeCompactKey(string text)
    {
        var cleaned = text.Replace("'", string.Empty, StringComparison.Ordinal)
            .Replace("\u2019", string.Empty, StringComparison.Ordinal);
        return NonAlnumRegex().Replace(cleaned.ToLowerInvariant(), string.Empty);
    }

    private static HashSet<string> TokenizeSignificant(string text)
    {
        var cleaned = text.Replace("'", string.Empty, StringComparison.Ordinal)
            .Replace("\u2019", string.Empty, StringComparison.Ordinal);
        var parts = NonAlnumRegex().Split(cleaned.ToLowerInvariant());
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in parts) {
            if (p.Length < 3 || StopWords.Contains(p)) {
                continue;
            }
            if (p.All(char.IsDigit)) {
                continue;
            }
            set.Add(p);
        }
        return set;
    }

    private static string EscapeUriPath(string relPath)
    {
        return string.Join("/", relPath.Split('/').Select(Uri.EscapeDataString));
    }

    private static (string Exe, string Args) SplitCommandLine(string commandLine)
    {
        var trimmed = commandLine.Trim();
        if (trimmed.StartsWith('"')) {
            int endQuote = trimmed.IndexOf('"', 1);
            if (endQuote > 1) {
                var exe = trimmed[1..endQuote];
                var args = trimmed[(endQuote + 1)..].Trim();
                return (exe, args);
            }
        }

        int firstSpace = trimmed.IndexOf(' ');
        if (firstSpace < 0) {
            return (trimmed, string.Empty);
        }

        return (trimmed[..firstSpace], trimmed[(firstSpace + 1)..].Trim());
    }

    private static ModNotesLinkData Load(string path)
    {
        try {
            if (!File.Exists(path)) {
                return new ModNotesLinkData();
            }

            using var fs = File.OpenRead(path);
            return JsonSerializer.Deserialize(fs, ModNotesLinkJsonContext.Default.ModNotesLinkData)
                   ?? new ModNotesLinkData();
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "[ModNotes] Could not load notes links from {Path}; starting fresh.", path);
            return new ModNotesLinkData();
        }
    }

    private void SaveUnsafe()
    {
        try {
            var dir = Path.GetDirectoryName(_linksFilePath);
            if (!string.IsNullOrEmpty(dir)) {
                Directory.CreateDirectory(dir);
            }

            var tmp = _linksFilePath + ".tmp";
            using (var fs = File.Create(tmp)) {
                JsonSerializer.Serialize(fs, _data, ModNotesLinkJsonContext.Default.ModNotesLinkData);
            }

            File.Move(tmp, _linksFilePath, overwrite: true);
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "[ModNotes] Could not save notes links to {Path}.", _linksFilePath);
        }
    }
}

public sealed partial class ModNotesTracker : ObservableObject
{
    public static ModNotesTracker Shared { get; } = new();

    [ObservableProperty]
    private int _stateGeneration;

    public void NotifyChanged()
    {
        void Bump() => StateGeneration++;

        if (PendingMergeTracker.UiThreadInvoker is { } invoker) {
            invoker(Bump);
        }
        else {
            Bump();
        }
    }
}
