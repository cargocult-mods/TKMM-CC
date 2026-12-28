using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BfevLibrary;
using BfevLibrary.Core;
using BymlLibrary;
using BymlLibrary.Nodes.Containers;
using BymlLibrary.Nodes.Containers.HashMap;
using MessageStudio.Formats.BinaryText;
using Microsoft.Extensions.Logging;
using Revrs;
using SarcLibrary;
using TkSharp.Core;
using TkSharp.Core.IO.ModSources;
using TkSharp.Core.IO.Serialization;
using TkSharp.Core.Models;
using TkSharp.IO.Writers;
using TkSharp.Merging;

namespace Tkmm.Core.Providers;

public static partial class PinwickMergeProvider
{
    private const int SchemaVersion = 1;
    private const int SortBase = 4000;
    private const int AutoCollapseMax = 4;
    private const int ChoiceMax = 24;
    private const int LineMax = 40;
    private const int JournalMax = 47;

    private static readonly uint HashNotReady = MurmurHash3_32("NotReady");
    private static readonly uint HashReady = MurmurHash3_32("Ready");
    private static readonly uint HashLead = MurmurHash3_32("Lead");
    private static readonly uint HashShelved = MurmurHash3_32("Shelved");
    private static readonly uint HashComplete = MurmurHash3_32("Complete");
    private static readonly uint HashPinwickMet = MurmurHash3_32("CC_HO.Met");

    private static readonly HashSet<string> AllowedKinds = new(StringComparer.Ordinal) {
        "quest", "exploration", "sandbox", "test-bench"
    };

    private static readonly HashSet<string> AllowedLayers = new(StringComparer.Ordinal) {
        "surface", "sky", "depths"
    };

    private static readonly HashSet<string> ForbiddenRoutingKeys = new(StringComparer.OrdinalIgnoreCase) {
        "deck", "sheet", "menu", "batch", "target_sheet", "group"
    };

    private static readonly string[] BannedWords = [
        "mod", "mods", "batch", "zip", "restbl", "romfs", "tkmm", "layer",
        "stub", "combo", "installed", "dlc", "quest marker", "waypoint"
    ];

    private static readonly string[] Emotions = [
        "Normal_Face", "Pleasure_Face", "Anger_Face", "Sorrow_Face", "Surprise_Face", "Thinking_Face", "Serious_Face",
        "Normal", "Pleasure", "Angry", "Sorrow", "Surprise", "Thinking", "Serious"
    ];

    private static readonly HashSet<string> SafeVoices = new(StringComparer.Ordinal) {
        "TalkPositive", "TalkPositive_00", "TalkPositive_01", "Greeting", "Greeting_00", "Greeting_01",
        "Happy", "Happy_00", "Happy_01", "LaughS", "LaughS_00", "LaughS_01", "LaughL",
        "Think", "Think_00", "Think_01", "Notice", "Notice_00", "Notice_01",
        "Sad", "Sad_00", "Sad_01", "QuestionNormal", "QuestionNormal_00", "QuestionNormal_01",
        "SurpriseL", "SurpriseM", "SurpriseM_01", "SurpriseS", "SurpriseS_00", "SurpriseS_01",
        "Chat_00", "Chat_01", "Ease_00", "Ease_01", "Scare", "Angry_01", "Tired_01",
        "Sigh", "Sigh_00", "Sigh_01", "Trouble", "Trouble_00", "Understand_00", "Determination_00", "TalkDeny_00"
    };

    private static readonly Dictionary<string, (string ChoiceLabel, string[] Intro)> SheetSpecs = new(StringComparer.Ordinal) {
        ["Above"] = ("Above ground.", ["{Normal}Reports from Hyrule's roads and skies.", "Mark them all, or pick one?"]),
        ["Below"] = ("Below ground.", ["{Normal}Strange reports from the dark below.", "Mark them all, or look through them?"]),
        ["Benches"] = ("Field benches.", ["{Normal}Zonai rigs and tablets folk left out.", "Mark them all, or inspect one?"]),
        ["All"] = ("Field notes.", ["{Normal}Here are the leads I've pinned down.", "Mark them all, or pick one?"]),
    };

    [GeneratedRegex(@"^[A-Za-z0-9_]{2,20}$")]
    private static partial Regex LeadIdRegex();

    [GeneratedRegex(@"\{(~?)([A-Za-z_]+)(?::([A-Za-z_0-9]+))?\}|\{p\}")]
    private static partial Regex MarkupRegex();

    [GeneratedRegex(@"\s+v\d+[a-z]?.*$", RegexOptions.IgnoreCase)]
    private static partial Regex ModVersionSuffixRegex();

    private sealed class DebugFlagSpec
    {
        public required string Label { get; init; }
        public required List<(string Flag, bool? Value)> Flags { get; init; }
    }

    private sealed class ManifestEntry
    {
        public required string Id { get; init; }
        public required string Kind { get; init; }
        public required List<string> Tags { get; init; }
        public required List<(float X, float Y, float Z)> Pins { get; init; }
        public string? PinSource { get; init; }
        public bool HasPinAnchors { get; init; }
        public string? LayerOverride { get; init; }
        public required string Label { get; init; }
        public required string[] Note { get; init; }
        public required string[] Crumb { get; init; }
        public required string Journal { get; init; }
        public string? ChallengeId { get; init; }
        public string? Title { get; init; }
        public string? LeadTitle { get; init; }
        public string? LeadVersion { get; init; }
        public List<string> ClearFlags { get; init; } = [];
        public bool ClearRequireAll { get; init; }
        public bool KeepOpen { get; init; }
        public List<DebugFlagSpec> DebugFlags { get; init; } = [];
        public string? MatchMod { get; init; }
        public string? ModZip { get; init; }
    }

    private sealed class CompiledLead
    {
        public required string Key { get; init; }
        public required string Kind { get; init; }
        public required List<string> Tags { get; init; }
        public required List<(float X, float Y, float Z)> Pins { get; init; }
        public required string Label { get; init; }
        public required string[] Note { get; init; }
        public required string[] Crumb { get; init; }
        public required string Journal { get; init; }
        public required string Layer { get; init; }
        public required string Title { get; init; }
        public string? ChallengeId { get; init; }
        public uint? StepEnumHash { get; init; }
        public List<string> ClearFlags { get; init; } = [];
        public bool ClearRequireAll { get; init; }
        public bool KeepOpen { get; init; }
        public List<DebugFlagSpec> DebugFlags { get; init; } = [];
        public bool IsFresh { get; init; } = true;
        public bool HasBoolExp => !KeepOpen && (StepEnumHash.HasValue || ClearFlags.Count > 0);
        public bool UseForceProgress => !KeepOpen && ClearFlags.Count > 0;
        public List<TkChangelog> SourceChangelogs { get; init; } = [];
    }

    private sealed record SheetGroup(string Key, string ChoiceLabel, string[] Intro, List<CompiledLead> Leads);

    private sealed class DialogueOverrides
    {
        public string? NpcName { get; set; }
        public Dictionary<string, string> GreetingPlain { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string[]> GreetingBoxes { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string[]> Messages { get; } = new(StringComparer.Ordinal);
        public Dictionary<int, string> Choices { get; } = [];
        public Dictionary<string, (string? Label, string[]? Intro)> Sheets { get; } = new(StringComparer.Ordinal);
        public string? JournalReady { get; set; }
    }

    public static TkChangelog? CreatePinwickChangelog(
        TkProfile profile,
        string modsFolderPath,
        string[] locales,
        ITkRom tkRom,
        string? sidecarFolderPath = null,
        string? pinwickRootDir = null,
        bool enableDebug = false,
        Services.ModReviewStateStore? reviewState = null)
        => CreatePinwickChangelog(
            profile,
            modsFolderPath,
            locales,
            tkRom,
            out _,
            sidecarFolderPath,
            pinwickRootDir,
            enableDebug,
            reviewState);

    public static TkChangelog? CreatePinwickChangelog(
        TkProfile profile,
        string modsFolderPath,
        string[] locales,
        ITkRom tkRom,
        out IReadOnlyList<string> generatedGameDataNames,
        string? sidecarFolderPath = null,
        string? pinwickRootDir = null,
        bool enableDebug = false,
        Services.ModReviewStateStore? reviewState = null)
    {
        generatedGameDataNames = [];
        try {
            var enabledMods = profile.Mods
                .Where(static pm => pm.IsEnabled)
                .Select(pm => (ProfileMod: pm, ActiveEntries: GetActiveChangelogs(pm)))
                .Where(static x => x.ActiveEntries.Count > 0)
                .ToList();

            if (enabledMods.Count == 0) {
                return null;
            }

            // Respect any manually enabled standalone Pinwick mod in the profile to avoid double placement
            foreach (var (pm, entries) in enabledMods) {
                var changelogs = entries.Select(static e => e.Changelog).ToList();
                if (IsManualPinwickMod(changelogs)) {
                    TkLog.Instance.LogInformation(
                        "[Pinwick] Skipping auto-Pinwick because manual Pinwick mod '{ModName}' is already enabled.",
                        pm.Mod.Name);
                    return null;
                }
            }

            var targetLocales = locales.Length > 0 ? locales : ["USen"];
            List<string> overrideDirs = [];
            List<string> sidecarDirs = [];
            if (!string.IsNullOrWhiteSpace(pinwickRootDir)) {
                var overridesDir = Path.Combine(pinwickRootDir, "overrides");
                if (Directory.Exists(overridesDir)) overrideDirs.Add(overridesDir);
                var primarySidecars = Path.Combine(pinwickRootDir, "sidecars");
                if (Directory.Exists(primarySidecars)) sidecarDirs.Add(primarySidecars);
            }
            if (!string.IsNullOrWhiteSpace(sidecarFolderPath) && Directory.Exists(sidecarFolderPath)) {
                if (!sidecarDirs.Contains(sidecarFolderPath, StringComparer.OrdinalIgnoreCase)) {
                    sidecarDirs.Add(sidecarFolderPath);
                }
            }

            var leads = DiscoverLeads(enabledMods, targetLocales[0], overrideDirs, sidecarDirs, reviewState);
            if (leads.Count == 0) {
                return null;
            }

            int freshCount = leads.Count(static l => l.IsFresh);
            TkLog.Instance.LogInformation(
                "[Pinwick] Compiling dynamic Pinwick changelog for {Count} lead(s) ({Fresh} new, {Older} older, debug={Debug}): {Leads}",
                leads.Count, freshCount, leads.Count - freshCount, enableDebug, string.Join(", ", leads.Select(static l => l.Key)));

            generatedGameDataNames = CollectGeneratedGameDataNames(leads);
            return BuildPinwickChangelog(leads, targetLocales, tkRom, pinwickRootDir, enableDebug);
        }
        catch (Exception ex) {
            TkLog.Instance.LogError(ex, "[Pinwick] Failed to build dynamic Pinwick changelog; continuing merge without auto-Pinwick.");
            return null;
        }
    }

    private static List<string> CollectGeneratedGameDataNames(List<CompiledLead> leads)
    {
        HashSet<string> names = new(StringComparer.Ordinal) { "CC_HO.Met" };
        foreach (var lead in leads) {
            names.Add(MarkedFlag(lead.Key));
            names.Add($"Step_{Cid(lead.Key)}");
            names.Add($"ChallengeLogState_Challenge.{Cid(lead.Key)}");
            if (!string.IsNullOrWhiteSpace(lead.ChallengeId)) {
                names.Add($"Step_{lead.ChallengeId}");
                names.Add($"ChallengeLogState_Challenge.{lead.ChallengeId}");
            }
            foreach (var cf in lead.ClearFlags) {
                if (!string.IsNullOrWhiteSpace(cf)) {
                    names.Add(cf);
                }
            }
            foreach (var df in lead.DebugFlags) {
                foreach (var (flag, _) in df.Flags) {
                    if (!string.IsNullOrWhiteSpace(flag)) {
                        names.Add(flag);
                    }
                }
            }
        }
        return [.. names];
    }

    private static List<(TkChangelog Changelog, TkModOption? Option)> GetActiveChangelogs(TkProfileMod profileMod)
    {
        List<(TkChangelog Changelog, TkModOption? Option)> list = [];
        if (profileMod.Mod.Changelog is { Source: not null } rootCl) {
            list.Add((rootCl, null));
        }
        foreach (var group in profileMod.SelectedOptions.Values) {
            foreach (var opt in group.OrderByDescending(static o => o.Priority)) {
                if (opt.Changelog is { Source: not null } optCl) {
                    list.Add((optCl, opt));
                }
            }
        }
        return list;
    }

    private static bool IsManualPinwickMod(List<TkChangelog> changelogs)
    {
        foreach (var cl in changelogs) {
            foreach (var entry in cl.ChangelogFiles) {
                if (entry.Canonical.Equals("Event/EventFlow/Npc_CC_HO_Cartographer.bfevfl", StringComparison.OrdinalIgnoreCase)
                    || entry.Canonical.Equals("Event/EventFlow/CC_HO_Deck.bfevfl", StringComparison.OrdinalIgnoreCase)) {
                    return true;
                }
            }
        }
        return false;
    }

    private static List<CompiledLead> DiscoverLeads(
        List<(TkProfileMod ProfileMod, List<(TkChangelog Changelog, TkModOption? Option)> ActiveEntries)> enabledMods,
        string primaryLocale,
        List<string> overrideFolders,
        List<string> sidecarFolders,
        Services.ModReviewStateStore? reviewState)
    {
        List<(ManifestEntry Entry, List<TkChangelog> Changelogs, string SourceLabel, bool IsFresh)> discovered = [];
        HashSet<string> seenIds = new(StringComparer.Ordinal);
        HashSet<(Ulid ModId, Ulid? OptionId)> embeddedOwners = [];
        bool reviewStateDirty = false;

        bool ResolveLeadFreshness(TkProfileMod pm, TkModOption? opt, ManifestEntry entry)
        {
            if (reviewState is null) {
                return true;
            }

            bool parentPlayed = opt is not null
                ? reviewState.IsOptionPlayed(pm.Mod, opt)
                : (Services.ModReviewStateStore.HasRootPayload(pm.Mod)
                    ? reviewState.IsModPlayed(pm.Mod)
                    : !reviewState.IsModUnplayedForPinwick(pm));

            var fp = ComputeLeadFingerprint(entry);
            bool fresh = reviewState.ResolvePinwickLeadIsFresh(pm.Mod, opt, entry.Id, fp, parentPlayed, out var changed);
            if (changed) {
                reviewStateDirty = true;
            }
            return fresh;
        }

        void CollectExternalManifests(List<string> folders, bool isFallbackSidecar)
        {
            foreach (var folderPath in folders) {
                if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) {
                    continue;
                }
                var manifestFiles = Directory.EnumerateFiles(folderPath, "*.json")
                    .OrderBy(static p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase);

                foreach (var sf in manifestFiles) {
                    try {
                        var rawText = File.ReadAllText(sf, Encoding.UTF8);
                        foreach (var entry in ParseManifestPayload(rawText, Path.GetFileName(sf))) {
                            if (seenIds.Contains(entry.Id)) {
                                continue;
                            }

                            var matched = MatchSidecarToEnabledMod(entry, enabledMods);
                            if (matched is null) {
                                continue;
                            }

                            var (pm, changelogs, matchedOpt) = matched.Value;
                            if (isFallbackSidecar && (
                                embeddedOwners.Contains((pm.Mod.Id, matchedOpt?.Id))
                                || (matchedOpt is null && embeddedOwners.Contains((pm.Mod.Id, null))))) {
                                continue;
                            }

                            bool isFresh = ResolveLeadFreshness(pm, matchedOpt, entry);
                            seenIds.Add(entry.Id);
                            discovered.Add((entry, changelogs, pm.Mod.Name, isFresh));
                        }
                    }
                    catch (Exception ex) {
                        TkLog.Instance.LogWarning(ex, "[Pinwick] Invalid manifest '{File}'; skipping.", Path.GetFileName(sf));
                    }
                }
            }
        }

        // 1. Explicit user overrides first (pinwick/overrides/*.json — empty by default, never shipped by releases).
        CollectExternalManifests(overrideFolders, isFallbackSidecar: false);

        // 2. Native embedded manifests next: extras/pinwick.json inside enabled mods and selected options.
        //    These always match the exact installed mod version and take priority over bundled fallback sidecars.
        foreach (var (pm, activeEntries) in enabledMods) {
            var allModChangelogs = activeEntries.Select(static e => e.Changelog).ToList();
            foreach (var (cl, opt) in activeEntries) {
                var src = cl.Source;
                if (src is null || !src.Exists("extras/pinwick.json")) {
                    continue;
                }

                try {
                    using var stream = src.OpenRead("extras/pinwick.json");
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    var rawText = reader.ReadToEnd();
                    var parsed = ParseManifestPayload(rawText, $"{pm.Mod.Name}::extras/pinwick.json");
                    if (parsed.Count > 0) {
                        embeddedOwners.Add((pm.Mod.Id, opt?.Id));
                    }
                    foreach (var entry in parsed) {
                        if (seenIds.Add(entry.Id)) {
                            bool isFresh = ResolveLeadFreshness(pm, opt, entry);
                            discovered.Add((entry, allModChangelogs, pm.Mod.Name, isFresh));
                        }
                    }
                }
                catch (Exception ex) {
                    TkLog.Instance.LogWarning(ex, "[Pinwick] Invalid manifest in '{Mod}'; skipping.", pm.Mod.Name);
                }
            }
        }

        // 3. Fallback sidecars last (pinwick/sidecars/*.json and legacy pinwick-sidecars/*.json):
        //    used only for older mods/options that do not embed their own extras/pinwick.json.
        CollectExternalManifests(sidecarFolders, isFallbackSidecar: true);
        reviewState?.SaveIfDirty(reviewStateDirty);

        List<CompiledLead> leads = [];
        foreach (var (entry, changelogs, sourceLabel, isFresh) in discovered) {
            string? resolvedTitle = entry.Title;
            string? challengeLayerHint = null;
            uint? stepEnumHash = null;
            List<(float X, float Y, float Z)> resolvedPins = entry.Pins;

            if (!string.IsNullOrEmpty(entry.ChallengeId)) {
                var (modTitle, modLayer, hasStepEnum, challengePins) = InspectChangelogsForChallenge(changelogs, entry.ChallengeId, primaryLocale);
                if (!string.IsNullOrWhiteSpace(modTitle)) {
                    resolvedTitle = modTitle;
                }
                challengeLayerHint = modLayer;
                if (hasStepEnum) {
                    stepEnumHash = MurmurHash3_32($"Step_{entry.ChallengeId}");
                }

                if ((string.Equals(entry.PinSource, "challenge", StringComparison.OrdinalIgnoreCase) || resolvedPins.Count == 0)
                    && challengePins.Count > 0) {
                    resolvedPins = challengePins;
                }
                else if (resolvedPins.Count > 0 && challengePins.Count > 0 && !entry.HasPinAnchors) {
                    // Runtime drift safeguard: warn if explicit manifest pins sit far from the mod's own Challenge destinations
                    float minDist = float.MaxValue;
                    foreach (var ep in resolvedPins) {
                        foreach (var cp in challengePins) {
                            float dx = ep.X - cp.X;
                            float dz = ep.Z - cp.Z;
                            float d2 = MathF.Sqrt(dx * dx + dz * dz);
                            if (d2 < minDist) minDist = d2;
                        }
                    }
                    if (minDist > 50f) {
                        TkLog.Instance.LogWarning(
                            "[Pinwick] Lead '{Id}' manifest pin is {Dist:F1}m away from '{Mod}' Challenge '{Ch}' destination; verify coordinates.",
                            entry.Id, minDist, sourceLabel, entry.ChallengeId);
                    }
                }
            }

            if (resolvedPins.Count == 0) {
                TkLog.Instance.LogWarning(
                    "[Pinwick] Lead '{Id}' from '{Mod}' has no pins and no Challenge DestinationPoint; skipping.",
                    entry.Id, sourceLabel);
                continue;
            }

            string? rawLogTitle = entry.LeadTitle ?? resolvedTitle;
            if (string.IsNullOrWhiteSpace(rawLogTitle)) {
                TkLog.Instance.LogWarning(
                    "[Pinwick] Lead '{Id}' from '{Mod}' has no resolved title (challenge_id='{Ch}'); skipping.",
                    entry.Id, sourceLabel, entry.ChallengeId);
                continue;
            }

            if (!IsDiegetic(rawLogTitle, out var badWord)) {
                TkLog.Instance.LogWarning(
                    "[Pinwick] Lead '{Id}' title '{Title}' contains non-diegetic word '{Word}'; skipping.",
                    entry.Id, rawLogTitle, badWord);
                continue;
            }

            string displayTitle = rawLogTitle.StartsWith("Lead:", StringComparison.OrdinalIgnoreCase)
                ? rawLogTitle
                : $"Lead: {rawLogTitle}";

            var layer = entry.LayerOverride ?? challengeLayerHint ?? DeriveLayerFromCoords(resolvedPins);
            leads.Add(new CompiledLead {
                Key = entry.Id,
                Kind = entry.Kind,
                Tags = entry.Tags,
                Pins = resolvedPins,
                Label = entry.Label,
                Note = entry.Note,
                Crumb = entry.Crumb,
                Journal = entry.Journal,
                Layer = layer,
                Title = displayTitle,
                ChallengeId = entry.ChallengeId,
                StepEnumHash = stepEnumHash,
                ClearFlags = entry.ClearFlags,
                ClearRequireAll = entry.ClearRequireAll,
                KeepOpen = entry.KeepOpen,
                DebugFlags = entry.DebugFlags,
                IsFresh = isFresh,
                SourceChangelogs = changelogs
            });
        }

        return leads;
    }

    private static (TkProfileMod ProfileMod, List<TkChangelog> Changelogs, TkModOption? MatchedOption)? MatchSidecarToEnabledMod(
        ManifestEntry entry,
        List<(TkProfileMod ProfileMod, List<(TkChangelog Changelog, TkModOption? Option)> ActiveEntries)> enabledMods)
    {
        // Primary match for quests: exact Challenge row inside the enabled mod's (or specific option's) Challenge changelog
        if (!string.IsNullOrEmpty(entry.ChallengeId)) {
            var targetRowId = $"Work/Challenge/{entry.ChallengeId}.game__challenge__Challenge.gyml";
            foreach (var item in enabledMods) {
                foreach (var (cl, opt) in item.ActiveEntries) {
                    if (ChangelogsHaveChallengeRow([cl], targetRowId)) {
                        return (item.ProfileMod, item.ActiveEntries.Select(static e => e.Changelog).ToList(), opt);
                    }
                }
            }
        }

        // Secondary match: explicit match_mod or normalized mod_zip prefix against enabled mod name
        string? needle = !string.IsNullOrWhiteSpace(entry.MatchMod)
            ? entry.MatchMod.Trim()
            : DeriveMatchNeedleFromModZip(entry.ModZip);

        if (!string.IsNullOrWhiteSpace(needle)) {
            foreach (var item in enabledMods) {
                if (item.ProfileMod.Mod.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)) {
                    return (item.ProfileMod, item.ActiveEntries.Select(static e => e.Changelog).ToList(), null);
                }
            }
            foreach (var item in enabledMods) {
                foreach (var (_, opt) in item.ActiveEntries) {
                    if (opt is not null && opt.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)) {
                        return (item.ProfileMod, item.ActiveEntries.Select(static e => e.Changelog).ToList(), opt);
                    }
                }
            }
        }

        return null;
    }

    private static string? DeriveMatchNeedleFromModZip(string? modZip)
    {
        if (string.IsNullOrWhiteSpace(modZip)) {
            return null;
        }

        var stem = Path.GetFileNameWithoutExtension(modZip).Trim();
        var stripped = ModVersionSuffixRegex().Replace(stem, string.Empty).Trim();
        return string.IsNullOrWhiteSpace(stripped) ? stem : stripped;
    }

    private static IEnumerable<byte[]> ReadCanonicalEntryBytes(List<TkChangelog> changelogs, string canonical)
    {
        foreach (var cl in changelogs) {
            if (cl.Source is null) continue;
            foreach (var entry in cl.ChangelogFiles) {
                if (!entry.Canonical.Equals(canonical, StringComparison.OrdinalIgnoreCase)) continue;
                if (entry.Type == ChangelogEntryType.Placeholder) continue;

                IEnumerable<string> paths = entry.Versions.Count == 0
                    ? [$"romfs/{entry.Canonical}"]
                    : entry.Versions.OrderByDescending(static v => v).Select(v => $"romfs/{entry.Canonical}{v}");

                foreach (var p in paths) {
                    if (!cl.Source.Exists(p)) continue;
                    byte[] bytes;
                    using (var s = cl.Source.OpenRead(p))
                    using (var ms = new MemoryStream()) {
                        s.CopyTo(ms);
                        bytes = ms.ToArray();
                    }
                    yield return bytes;
                    break;
                }
            }
        }
    }

    private static bool ChangelogsHaveChallengeRow(List<TkChangelog> changelogs, string targetRowId)
    {
        foreach (var raw in ReadCanonicalEntryBytes(changelogs, "RSDB/Challenge.Product.rstbl.byml")) {
            try {
                var byml = Byml.FromBinary(raw);
                if (byml.Value is IDictionary<string, Byml> map && map.ContainsKey(targetRowId)) {
                    return true;
                }
                if (byml.Value is IList<Byml> arr && arr.Any(r => r.Value is IDictionary<string, Byml> row
                    && row.TryGetValue("__RowId", out var rid)
                    && string.Equals(rid.GetString(), targetRowId, StringComparison.Ordinal))) {
                    return true;
                }
            }
            catch {
                // Ignore malformed files in unrelated mods
            }
        }

        return false;
    }

    private static (string? Title, string? LayerHint, bool HasStepEnum, List<(float X, float Y, float Z)> ChallengePins) InspectChangelogsForChallenge(
        List<TkChangelog> changelogs, string challengeId, string primaryLocale)
    {
        string? title = null;
        string? layerHint = null;
        bool hasStepEnum = false;
        List<(float X, float Y, float Z)> challengePins = [];

        // 1. Canonical title from ChallengeMsg/Info_<challengeId>.msbt in the mod's Mals SARC
        var targetMsbt = $"ChallengeMsg/Info_{challengeId}.msbt";
        foreach (var cl in changelogs) {
            if (cl.Source is null || cl.MalsFiles.Count == 0) continue;

            var orderedMals = cl.MalsFiles
                .OrderByDescending(m => m.Contains(primaryLocale, StringComparison.OrdinalIgnoreCase) ? 2 : m.Contains("USen", StringComparison.OrdinalIgnoreCase) ? 1 : 0);

            foreach (var malsFile in orderedMals) {
                var relPath = $"romfs/{malsFile}";
                if (!cl.Source.Exists(relPath)) continue;
                try {
                    using var s = cl.Source.OpenRead(relPath);
                    using var ms = new MemoryStream();
                    s.CopyTo(ms);
                    var sarc = Sarc.FromBinary(ms.ToArray());
                    if (sarc.TryGetValue(targetMsbt, out var msbtBytes)) {
                        var msbt = Msbt.FromBinary(msbtBytes);
                        if (msbt.TryGetValue("Name", out var nameEntry) && !string.IsNullOrWhiteSpace(nameEntry.Text)) {
                            title = nameEntry.Text.Trim();
                            break;
                        }
                    }
                }
                catch {
                    // Try next locale
                }
            }
            if (title is not null) break;
        }

        // 2. MapType layer hint from RSDB/Challenge.Product.rstbl.byml
        var targetRowId = $"Work/Challenge/{challengeId}.game__challenge__Challenge.gyml";
        foreach (var raw in ReadCanonicalEntryBytes(changelogs, "RSDB/Challenge.Product.rstbl.byml")) {
            try {
                var byml = Byml.FromBinary(raw);
                IDictionary<string, Byml>? row = null;
                if (byml.Value is IDictionary<string, Byml> map && map.TryGetValue(targetRowId, out var rowByml)) {
                    row = rowByml.Value as IDictionary<string, Byml>;
                }
                else if (byml.Value is IList<Byml> arr) {
                    row = arr.Select(static x => x.Value as IDictionary<string, Byml>)
                        .FirstOrDefault(r => r is not null
                            && r.TryGetValue("__RowId", out var rid)
                            && string.Equals(rid.GetString(), targetRowId, StringComparison.Ordinal));
                }

                if (row is not null) {
                    if (row.TryGetValue("MapType", out var mt)) {
                        layerHint = mt.GetString() switch {
                            "MinusField" => "depths",
                            "Sky" => "sky",
                            "MainField" => "surface",
                            _ => null
                        };
                    }
                    if (challengePins.Count == 0 && row.TryGetValue("Steps", out var stepsByml) && stepsByml.Value is IList<Byml> stepsList) {
                        foreach (var stByml in stepsList) {
                            if (stByml.Value is not IDictionary<string, Byml> stMap) continue;
                            if (!stMap.TryGetValue("DestinationPoint", out var dpByml) || dpByml.Value is not IList<Byml> dpList) continue;
                            foreach (var ptByml in dpList) {
                                if (ptByml.Value is not IDictionary<string, Byml> ptMap) continue;
                                if (!ptMap.TryGetValue("Pos", out var posByml) || posByml.Value is not IDictionary<string, Byml> posMap) continue;
                                if (posMap.TryGetValue("X", out var xB) && posMap.TryGetValue("Y", out var yB) && posMap.TryGetValue("Z", out var zB)) {
                                    var pt = (xB.GetFloat(), yB.GetFloat(), zB.GetFloat());
                                    if (!challengePins.Contains(pt)) {
                                        challengePins.Add(pt);
                                    }
                                }
                            }
                            if (challengePins.Count > 0) break; // Opening step destinations first
                        }
                    }
                    if (layerHint is not null && challengePins.Count > 0) break;
                }
            }
            catch {
                // Fall back to coordinate heuristic
            }
        }

        // 3. Step_<challengeId> Enum presence in GameData/GameDataList.Product.byml
        var stepHash = MurmurHash3_32($"Step_{challengeId}");
        foreach (var raw in ReadCanonicalEntryBytes(changelogs, "GameData/GameDataList.Product.byml")) {
            try {
                var gd = Byml.FromBinary(raw);
                if (gd.Value is IDictionary<string, Byml> root) {
                    IDictionary<string, Byml> tables = root.TryGetValue("Data", out var dataByml)
                        && dataByml.Value is IDictionary<string, Byml> dataMap
                        ? dataMap
                        : root;

                    if (tables.TryGetValue("Enum", out var enumByml)) {
                        if (enumByml.Value is IDictionary<uint, Byml> hashMap && hashMap.ContainsKey(stepHash)) {
                            hasStepEnum = true;
                            break;
                        }
                        if (enumByml.Value is IList<Byml> enumArr && enumArr.Any(e => e.Value is IDictionary<string, Byml> em
                            && em.TryGetValue("Hash", out var h)
                            && h.Value is uint hu && hu == stepHash)) {
                            hasStepEnum = true;
                            break;
                        }
                    }
                }
            }
            catch {
                // Skip BoolExp auto-skip if GameData changelog can't be read
            }
        }

        return (title, layerHint, hasStepEnum, challengePins);
    }

    private static List<ManifestEntry> ParseManifestPayload(string rawJson, string source)
    {
        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) {
            throw new InvalidDataException($"{source}: manifest must be a JSON object");
        }

        if (root.TryGetProperty("leads", out var leadsEl)) {
            if (!root.TryGetProperty("schema", out var topSchema) || topSchema.GetInt32() != SchemaVersion) {
                throw new InvalidDataException($"{source}: expected top-level schema={SchemaVersion}");
            }
            if (leadsEl.ValueKind != JsonValueKind.Array || leadsEl.GetArrayLength() == 0) {
                throw new InvalidDataException($"{source}: leads must be a non-empty array");
            }

            List<ManifestEntry> result = [];
            int idx = 0;
            foreach (var item in leadsEl.EnumerateArray()) {
                result.Add(ValidateManifestEntry(item, $"{source}[{idx++}]", defaultSchema: SchemaVersion));
            }
            return result;
        }

        return [ValidateManifestEntry(root, source)];
    }

    private static ManifestEntry ValidateManifestEntry(JsonElement el, string source, int? defaultSchema = null)
    {
        if (el.ValueKind != JsonValueKind.Object) {
            throw new InvalidDataException($"{source}: manifest entry must be a JSON object");
        }

        int schema = el.TryGetProperty("schema", out var schemaEl) ? schemaEl.GetInt32() : (defaultSchema ?? -1);
        if (schema != SchemaVersion) {
            throw new InvalidDataException($"{source}: expected schema={SchemaVersion}, got {schema}");
        }

        foreach (var prop in el.EnumerateObject()) {
            if (ForbiddenRoutingKeys.Contains(prop.Name)) {
                throw new InvalidDataException(
                    $"{source}: forbidden presentation-routing key '{prop.Name}' in manifest; " +
                    "store intrinsic content metadata only (kind, tags, pins) and let TKMM group leads.");
            }
        }

        var id = GetRequiredString(el, "id", source);
        if (!LeadIdRegex().IsMatch(id)) {
            throw new InvalidDataException($"{source}: invalid id '{id}'");
        }

        var kind = GetRequiredString(el, "kind", source);
        if (!AllowedKinds.Contains(kind)) {
            throw new InvalidDataException($"{source} ({id}): invalid kind '{kind}'");
        }

        List<string> tags = [];
        if (el.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind != JsonValueKind.Null) {
            if (tagsEl.ValueKind != JsonValueKind.Array) {
                throw new InvalidDataException($"{source} ({id}): tags must be an array");
            }
            foreach (var t in tagsEl.EnumerateArray()) {
                var s = t.GetString()?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(s)) {
                    throw new InvalidDataException($"{source} ({id}): empty tag");
                }
                tags.Add(s);
            }
        }

        string? layerOverride = GetOptionalString(el, "layer");
        if (layerOverride is not null && !AllowedLayers.Contains(layerOverride)) {
            throw new InvalidDataException($"{source} ({id}): invalid layer override '{layerOverride}'");
        }

        var pinSource = GetOptionalString(el, "pin_source");
        bool hasPinAnchors = el.TryGetProperty("pin_anchors", out var paEl) && paEl.ValueKind == JsonValueKind.Array && paEl.GetArrayLength() > 0;

        List<(float X, float Y, float Z)> pins = [];
        if (el.TryGetProperty("pins", out var pinsEl) && pinsEl.ValueKind != JsonValueKind.Null) {
            if (pinsEl.ValueKind != JsonValueKind.Array) {
                throw new InvalidDataException($"{source} ({id}): pins must be an array of [x, y, z]");
            }
            foreach (var pt in pinsEl.EnumerateArray()) {
                if (pt.ValueKind != JsonValueKind.Array || pt.GetArrayLength() != 3) {
                    throw new InvalidDataException($"{source} ({id}): each pin must be [x, y, z]");
                }
                pins.Add((pt[0].GetSingle(), pt[1].GetSingle(), pt[2].GetSingle()));
            }
        }
        if (pins.Count == 0 && !string.Equals(pinSource, "challenge", StringComparison.OrdinalIgnoreCase)) {
            throw new InvalidDataException($"{source} ({id}): pins must be a non-empty array of [x, y, z] (or set pin_source='challenge')");
        }

        var label = GetRequiredString(el, "label", source);
        if (label.Length > ChoiceMax) {
            throw new InvalidDataException($"{source} ({id}): label exceeds {ChoiceMax} chars");
        }
        EnsureDiegetic(label, $"{source}:{id}:label");

        // Single standalone spoken line per lead: prefer "spoken", else "note", else legacy "crumb".
        // Using the same standalone line for both Tell me everything and Let me choose prevents
        // continuation-pronoun bugs where a second line assumes the first was already spoken.
        // If a legacy manifest has a truncated "note" (missing terminal punctuation, e.g. BAT_BENCH)
        // alongside a complete standalone "crumb", fall back to the complete "crumb" instead of
        // cutting off mid-sentence.
        string[]? spoken = TryGetOptionalStringArray(el, "spoken", $"{source}:{id}:spoken");
        string[]? noteRaw = TryGetOptionalStringArray(el, "note", $"{source}:{id}:note");
        string[]? crumbRaw = TryGetOptionalStringArray(el, "crumb", $"{source}:{id}:crumb");
        string[] spokenLines;
        if (spoken is not null) {
            spokenLines = spoken;
        }
        else if (noteRaw is not null) {
            spokenLines = (!EndsWithSentencePunctuation(noteRaw)
                && crumbRaw is not null
                && EndsWithSentencePunctuation(crumbRaw)
                && !StartsWithDanglingContinuation(crumbRaw))
                ? crumbRaw
                : noteRaw;
        }
        else if (crumbRaw is not null) {
            spokenLines = crumbRaw;
        }
        else {
            throw new InvalidDataException($"{source}:{id}: 'spoken' (or 'note') must be a non-empty array of strings");
        }
        ValidateBoxLines(spokenLines, $"{source}:{id}:spoken");

        var journal = GetRequiredString(el, "journal", source);
        ValidateJournal(journal, $"{source}:{id}:journal");

        var challengeId = GetOptionalString(el, "challenge_id");
        var title = GetOptionalString(el, "title");
        var leadTitle = GetOptionalString(el, "lead_title");
        var leadVersion = GetOptionalStringOrNumber(el, "lead_version");
        if (challengeId is null && title is null && leadTitle is null) {
            throw new InvalidDataException($"{source} ({id}): title or lead_title is required when challenge_id is absent");
        }
        if (title is not null) {
            EnsureDiegetic(title, $"{source}:{id}:title");
        }
        if (leadTitle is not null) {
            EnsureDiegetic(leadTitle, $"{source}:{id}:lead_title");
        }

        List<string> clearFlags = [];
        AddStringOrArray(el, "clear_flag", clearFlags, prefix: null);
        AddStringOrArray(el, "clear_flags", clearFlags, prefix: null);
        AddStringOrArray(el, "clear_item", clearFlags, prefix: "IsGet.");
        AddStringOrArray(el, "clear_items", clearFlags, prefix: "IsGet.");

        var clearMode = GetOptionalString(el, "clear_mode");
        bool clearRequireAll = string.Equals(clearMode, "all", StringComparison.OrdinalIgnoreCase);

        var closeMode = GetOptionalString(el, "close_mode");
        bool keepOpen = string.Equals(closeMode, "keep_open", StringComparison.OrdinalIgnoreCase)
            || string.Equals(closeMode, "perpetual", StringComparison.OrdinalIgnoreCase);

        var debugFlags = ParseDebugFlags(el, $"{source}:{id}:debug_flags");

        return new ManifestEntry {
            Id = id,
            Kind = kind,
            Tags = tags,
            Pins = pins,
            PinSource = pinSource,
            HasPinAnchors = hasPinAnchors,
            LayerOverride = layerOverride,
            Label = label,
            Note = spokenLines,
            Crumb = spokenLines,
            Journal = journal,
            ChallengeId = challengeId,
            Title = title,
            LeadTitle = leadTitle,
            LeadVersion = leadVersion,
            ClearFlags = clearFlags,
            ClearRequireAll = clearRequireAll,
            KeepOpen = keepOpen,
            DebugFlags = debugFlags,
            MatchMod = GetOptionalString(el, "match_mod"),
            ModZip = GetOptionalString(el, "mod_zip")
        };
    }

    private static string ComputeLeadFingerprint(ManifestEntry entry)
    {
        var sb = new StringBuilder();
        sb.Append(entry.Id).Append('|');
        sb.Append(entry.LeadTitle ?? entry.Title ?? entry.ChallengeId ?? string.Empty).Append('|');
        sb.Append(entry.LeadVersion ?? string.Empty).Append('|');
        foreach (var line in entry.Note) {
            sb.Append(line.Trim()).Append('\n');
        }
        sb.Append('|');
        foreach (var (x, y, z) in entry.Pins) {
            sb.Append(MathF.Round(x, 1).ToString("F1", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
              .Append(MathF.Round(y, 1).ToString("F1", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
              .Append(MathF.Round(z, 1).ToString("F1", System.Globalization.CultureInfo.InvariantCulture)).Append(';');
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    public static IReadOnlyList<(string LeadId, string Fingerprint)> CollectLeadFingerprints(TkChangelog? changelog)
    {
        if (changelog?.Source is not { } src || !src.Exists("extras/pinwick.json")) {
            return [];
        }

        try {
            using var stream = src.OpenRead("extras/pinwick.json");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var rawText = reader.ReadToEnd();
            var parsed = ParseManifestPayload(rawText, "extras/pinwick.json");
            List<(string, string)> result = new(parsed.Count);
            foreach (var entry in parsed) {
                result.Add((entry.Id, ComputeLeadFingerprint(entry)));
            }
            return result;
        }
        catch {
            return [];
        }
    }

    private static List<DebugFlagSpec> ParseDebugFlags(JsonElement el, string where)
    {
        List<DebugFlagSpec> result = [];
        if (!el.TryGetProperty("debug_flags", out var arrEl) || arrEl.ValueKind != JsonValueKind.Array) {
            return result;
        }

        int idx = 0;
        foreach (var item in arrEl.EnumerateArray()) {
            idx++;
            if (item.ValueKind != JsonValueKind.Object) {
                continue;
            }

            var lbl = GetOptionalString(item, "label")?
                .Replace("*", string.Empty)
                .Replace("{", string.Empty)
                .Replace("}", string.Empty)
                .Trim();
            if (string.IsNullOrEmpty(lbl)) {
                continue;
            }
            if (lbl.Length > ChoiceMax) {
                lbl = lbl[..ChoiceMax].TrimEnd();
            }

            List<(string Flag, bool? Value)> ops = [];
            if (item.TryGetProperty("flags", out var multiEl) && multiEl.ValueKind == JsonValueKind.Array) {
                foreach (var fItem in multiEl.EnumerateArray()) {
                    if (fItem.ValueKind == JsonValueKind.String) {
                        var fn = fItem.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(fn)) ops.Add((fn, true));
                    }
                    else if (fItem.ValueKind == JsonValueKind.Object) {
                        var fn = GetOptionalString(fItem, "flag")?.Trim();
                        if (string.IsNullOrEmpty(fn)) continue;
                        bool? val = fItem.TryGetProperty("value", out var vEl) && (vEl.ValueKind == JsonValueKind.True || vEl.ValueKind == JsonValueKind.False)
                            ? vEl.GetBoolean()
                            : true;
                        ops.Add((fn, val));
                    }
                }
            }
            else {
                var singleFlag = GetOptionalString(item, "flag")?.Trim();
                if (!string.IsNullOrEmpty(singleFlag)) {
                    bool? val = item.TryGetProperty("value", out var vEl) && (vEl.ValueKind == JsonValueKind.True || vEl.ValueKind == JsonValueKind.False)
                        ? vEl.GetBoolean()
                        : null; // null => interactive ON/OFF toggle
                    ops.Add((singleFlag, val));
                }
            }

            if (ops.Count > 0) {
                result.Add(new DebugFlagSpec { Label = lbl, Flags = ops });
            }
        }

        return result;
    }

    private static void AddStringOrArray(JsonElement el, string prop, List<string> dest, string? prefix)
    {
        if (!el.TryGetProperty(prop, out var v) || v.ValueKind == JsonValueKind.Null) {
            return;
        }

        static void AppendOne(string? raw, List<string> target, string? pfx)
        {
            var s = raw?.Trim();
            if (string.IsNullOrEmpty(s)) return;
            if (!string.IsNullOrEmpty(pfx) && !s.StartsWith(pfx, StringComparison.Ordinal)) {
                s = pfx + s;
            }
            if (!target.Contains(s)) {
                target.Add(s);
            }
        }

        if (v.ValueKind == JsonValueKind.String) {
            AppendOne(v.GetString(), dest, prefix);
        }
        else if (v.ValueKind == JsonValueKind.Array) {
            foreach (var item in v.EnumerateArray()) {
                if (item.ValueKind == JsonValueKind.String) {
                    AppendOne(item.GetString(), dest, prefix);
                }
            }
        }
    }

    private static string GetRequiredString(JsonElement el, string prop, string source)
    {
        if (!el.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(v.GetString())) {
            throw new InvalidDataException($"{source}: '{prop}' must be a non-empty string");
        }
        return v.GetString()!;
    }

    private static string? GetOptionalString(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v) || v.ValueKind == JsonValueKind.Null) {
            return null;
        }
        var s = v.GetString();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static bool EndsWithSentencePunctuation(string[] lines)
    {
        for (int i = lines.Length - 1; i >= 0; i--) {
            var cleaned = MarkupStripRegex().Replace(lines[i], string.Empty).Trim();
            cleaned = cleaned.TrimEnd('"', '\'', '\u201d', '\u2019', ')', ']').TrimEnd();
            if (cleaned.Length == 0) {
                continue;
            }
            char last = cleaned[^1];
            return last is '.' or '!' or '?' or '\u2026';
        }
        return false;
    }

    private static bool StartsWithDanglingContinuation(string[] lines)
    {
        foreach (var line in lines) {
            var cleaned = MarkupStripRegex().Replace(line, string.Empty).TrimStart(' ', '\t', '"', '\'', '\u201c', '\u2018');
            if (cleaned.Length == 0) {
                continue;
            }
            if (IdiomaticRumorOpenerRegex().IsMatch(cleaned)) {
                return false;
            }
            return DanglingContinuationRegex().IsMatch(cleaned);
        }
        return false;
    }

    [GeneratedRegex(@"\{[^}]*\}|\*")]
    private static partial Regex MarkupStripRegex();

    [GeneratedRegex(@"^(?:they\s+(?:say|tell|claim|swear|whisper|call)\b|it(?:'s|\s+is)\s+(?:said|rumored|rumoured)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex IdiomaticRumorOpenerRegex();

    [GeneratedRegex(@"^(?:(?:it|it's|its|they|they're|their|he|he's|she|she's|his|her|him|them)\b|(?:this|that)\s+one\b|(?:follow|check|find|see|ask|tell|meet|join|help|watch|track|bring|take|give|show)\s+(?:it|them|their|his|her|its|him)\b)", RegexOptions.IgnoreCase)]
    private static partial Regex DanglingContinuationRegex();

    private static string? GetOptionalStringOrNumber(JsonElement el, string prop)
    {
        if (!el.TryGetProperty(prop, out var v) || v.ValueKind == JsonValueKind.Null) {
            return null;
        }
        if (v.ValueKind == JsonValueKind.String) {
            var s = v.GetString()?.Trim();
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }
        if (v.ValueKind == JsonValueKind.Number) {
            return v.GetRawText();
        }
        return null;
    }

    private static string[]? TryGetOptionalStringArray(JsonElement el, string prop, string where)
    {
        if (!el.TryGetProperty(prop, out var v) || v.ValueKind == JsonValueKind.Null) {
            return null;
        }
        if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() == 0) {
            throw new InvalidDataException($"{where}: must be a non-empty array of strings");
        }
        var arr = new string[v.GetArrayLength()];
        int i = 0;
        foreach (var item in v.EnumerateArray()) {
            if (item.ValueKind != JsonValueKind.String) {
                throw new InvalidDataException($"{where}[{i}]: must be a string");
            }
            arr[i++] = item.GetString()!;
        }
        return arr;
    }

    private static string[] GetRequiredStringArray(JsonElement el, string prop, string where)
    {
        if (!el.TryGetProperty(prop, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() == 0) {
            throw new InvalidDataException($"{where}: must be a non-empty array of strings");
        }
        var arr = new string[v.GetArrayLength()];
        int i = 0;
        foreach (var item in v.EnumerateArray()) {
            if (item.ValueKind != JsonValueKind.String) {
                throw new InvalidDataException($"{where}[{i}]: must be a string");
            }
            arr[i++] = item.GetString()!;
        }
        return arr;
    }

    private static string DeriveLayerFromCoords(List<(float X, float Y, float Z)> pins)
    {
        float y = pins[0].Y;
        if (y < -100f) return "depths";
        if (y > 600f) return "sky";
        return "surface";
    }

    private static bool IsDiegetic(string text, out string? offending)
    {
        foreach (var w in BannedWords) {
            if (Regex.IsMatch(text, $@"\b{Regex.Escape(w)}\b", RegexOptions.IgnoreCase)) {
                offending = w;
                return false;
            }
        }
        offending = null;
        return true;
    }

    private static void EnsureDiegetic(string text, string where)
    {
        if (!IsDiegetic(text, out var bad)) {
            throw new InvalidDataException($"Non-diegetic word '{bad}' in {where}: '{text}'");
        }
    }

    private static string VisibleText(string line) => MarkupRegex().Replace(line, string.Empty).Replace("*", string.Empty);

    private static void ValidateBoxLines(string[] lines, string where)
    {
        if (lines.Length is < 1 or > 3) {
            throw new InvalidDataException($"{where}: box must have 1..3 lines (got {lines.Length})");
        }

        string[] vis = new string[lines.Length];
        for (int i = 0; i < lines.Length; i++) {
            EnsureDiegetic(lines[i], where);
            var stripped = MarkupRegex().Replace(lines[i], string.Empty);
            if (stripped.Contains('{')) {
                throw new InvalidDataException($"{where}: unrecognized markup brace in '{lines[i]}'");
            }
            vis[i] = stripped.Replace("*", string.Empty);
            if (vis[i].Length > LineMax) {
                throw new InvalidDataException($"{where}: line exceeds {LineMax} visible chars: '{vis[i]}'");
            }
        }

        if (vis.Length > 1) {
            var lastWords = vis[^1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (lastWords.Length < 3) {
                throw new InvalidDataException($"{where}: multi-line box ends with fewer than 3 words: '{vis[^1]}'");
            }
        }
    }

    private static void ValidateJournal(string text, string where)
    {
        EnsureDiegetic(text, where);
        foreach (var line in text.Split('\n')) {
            if (line.Length > JournalMax) {
                throw new InvalidDataException($"{where}: journal line exceeds {JournalMax} chars: '{line}'");
            }
        }
    }

    private static string RenderMarkupLine(string line)
    {
        const string pauseTag = "\u000e\u0005\u0000\u0000";
        const string redOn = "\u000e\u0000\u0003\u0002\u0000";
        const string redOff = "\u000e\u0000\u0003\u0002\uffff";

        string replaced = MarkupRegex().Replace(line, m => {
            if (m.Value == "{p}") {
                return pauseTag;
            }

            bool silent = m.Groups[1].Value == "~";
            string emo = m.Groups[2].Value;
            string voice = m.Groups[3].Value;

            int emoIdx = Array.IndexOf(Emotions, emo);
            if (emoIdx < 0) {
                throw new InvalidDataException($"Unknown emotion tag '{emo}'");
            }

            var sb = new StringBuilder();
            sb.Append("\u000e\u0003\u0000\u0002");
            sb.Append((char)(emoIdx | (silent ? 0x100 : 0)));

            if (!string.IsNullOrEmpty(voice)) {
                if (!SafeVoices.Contains(voice)) {
                    throw new InvalidDataException($"Unsafe voice tag '{voice}'");
                }
                sb.Append("\u000e\u0004\u0000");
                sb.Append((char)(2 + 2 * voice.Length));
                sb.Append((char)(2 * voice.Length));
                sb.Append(voice);
            }

            return sb.ToString();
        });

        var parts = replaced.Split('*');
        if (parts.Length % 2 == 0) {
            throw new InvalidDataException($"Unbalanced '*' emphasis in '{line}'");
        }

        if (parts.Length == 1) {
            return replaced;
        }

        var finalSb = new StringBuilder();
        for (int i = 0; i < parts.Length; i++) {
            if (i % 2 == 0) {
                finalSb.Append(parts[i]);
            }
            else {
                finalSb.Append(redOn).Append(parts[i]).Append(redOff);
            }
        }
        return finalSb.ToString();
    }

    private static string RenderBoxText(string[] lines)
    {
        var padded = new string[3];
        for (int i = 0; i < 3; i++) {
            padded[i] = i < lines.Length ? RenderMarkupLine(lines[i]) : string.Empty;
        }
        return (string.Join('\n', padded) + "\n").TrimEnd('\n');
    }

    private static List<SheetGroup> GroupLeads(List<CompiledLead> leads, DialogueOverrides? dialogue = null)
    {
        (string ChoiceLabel, string[] Intro) ResolveSheet(string key)
        {
            var (defLbl, defIntro) = SheetSpecs[key];
            if (dialogue is not null && dialogue.Sheets.TryGetValue(key, out var ov)) {
                return (ov.Label ?? defLbl, ov.Intro ?? defIntro);
            }
            return (defLbl, defIntro);
        }

        static List<CompiledLead> OrderFreshFirst(List<CompiledLead> list)
            => [.. list.Where(static l => l.IsFresh), .. list.Where(static l => !l.IsFresh)];

        // Flat group-free deck: fresh/unplayed leads first before the break, then older leads.
        var (lbl, intro) = ResolveSheet("All");
        return [new SheetGroup("All", lbl, intro, OrderFreshFirst(leads))];
    }

    private static List<List<CompiledLead>> Paginate(List<CompiledLead> items)
    {
        List<List<CompiledLead>> pages = [];
        int pos = 0;
        while (items.Count - pos > 3) {
            pages.Add([items[pos], items[pos + 1]]);
            pos += 2;
        }
        pages.Add(items.GetRange(pos, items.Count - pos));
        return pages;
    }

    private static string Cid(string key) => $"CC_HO_{key}";
    private static string MarkedFlag(string key) => $"CC_HO.Marked.{key}";
    private static string ExpName(string key) => $"CC_HO_{key}_Pin0_Begun_Exp";

    private sealed class DeckFlowBuilder
    {
        private readonly Flowchart _fc;
        private readonly Dictionary<string, string[]> _msgs;
        private readonly Dictionary<int, string> _choices;
        public HashSet<string> UsedMsgs { get; } = new(StringComparer.Ordinal);
        public HashSet<int> UsedChoices { get; } = [];

        private const short ActorStarter = 0;
        private const short ActorGameData = 1;
        private const short ActorGameSystem = 2;
        private const short ActorEventSystem = 3;
        private const short ActorChallenge = 4;

        private const short ActTalk = 0;
        private const short ActSetAdditionalChoice = 0;
        private const short ActSetBool = 0;
        private const short ActWait = 0;
        private const short ActProgress = 0;
        private const short ActRollback = 1;

        private const short QryBool = 0;
        private const short QryBoolExp = 1;
        private const short QryChoice2 = 0;
        private const short QryChoice3 = 1;
        private const short QryChoice4 = 2;
        private const short QryChoice8 = 3;

        public readonly record struct AskNode(short EntryIdx, short TalkIdx);

        public DeckFlowBuilder(Dictionary<string, string[]> msgs, Dictionary<int, string> choices)
        {
            _msgs = msgs;
            _choices = choices;
            _fc = new Flowchart("CC_HO_Deck");

            _fc.Actors.Add(CreateBfevActor("Npc_EventStarter", ["EventTalk"], ["EventQueryIsOnRecentTalkFlag"], exceptionalBindType: 1));
            _fc.Actors.Add(CreateBfevActor("GameDataActor", ["EventTriggerSetGameDataBool"], ["EventQueryIsGameDataBool", "EventQueryIsGameDataBoolExp"]));
            _fc.Actors.Add(CreateBfevActor("GameSystemActor", ["EventTriggerSetMessageAdditionalChoice"], ["EventQueryTalkChoice2", "EventQueryTalkChoice3", "EventQueryTalkChoice4", "EventQueryTalkChoice8"]));
            _fc.Actors.Add(CreateBfevActor("EventSystemActor", ["EventWait"], []));
            _fc.Actors.Add(CreateBfevActor("ChallengeSystemActor", ["EventTriggerProgressChallengeStep", "EventTriggerRollbackChallengeStep"], []));
        }

        private short AddEvent(Event ev)
        {
            short idx = (short)_fc.Events.Count;
            _fc.Events.Add(ev);
            return idx;
        }

        private string NextName() => $"Event{_fc.Events.Count}";

        private static Container BuildTalkParams(string label, int[]? choiceLabels, int choiceCancelNo = 0)
        {
            int count = choiceLabels?.Length ?? 0;
            var p = new Container();
            p["ASName"] = new ContainerItem { String = "" };
            p["ChangeMstxtForActor"] = new ContainerItem { Bool = false };
            // Runtime matrix: ChoiceCancelNo = 0 renders B on the final choice and routes physical B to it;
            // -1 disables B-cancel when the final choice should not be triggered by B.
            p["ChoiceCancelNo"] = new ContainerItem { Int = choiceCancelNo };
            p["ChoiceDefaultNo"] = new ContainerItem { Int = 0 };
            p["ChoiceLabel1"] = new ContainerItem { Int = count >= 1 ? choiceLabels![0] : 0 };
            p["ChoiceLabel2"] = new ContainerItem { Int = count >= 2 ? choiceLabels![1] : 0 };
            p["ChoiceLabel3"] = new ContainerItem { Int = count >= 3 ? choiceLabels![2] : 0 };
            p["ChoiceLabel4"] = new ContainerItem { Int = count >= 4 ? choiceLabels![3] : 0 };
            p["ChoiceNumber"] = new ContainerItem { Int = count };
            p["EndDialogOption"] = new ContainerItem { Int = 0 };
            p["IsAnimeDriven"] = new ContainerItem { Bool = false };
            p["IsAnonymous"] = new ContainerItem { Bool = false };
            p["IsCloseDialog"] = new ContainerItem { Bool = true };
            p["IsNotBecomeSpeaker"] = new ContainerItem { Bool = false };
            p["IsNotOpenIfSkipedMostRecent"] = new ContainerItem { Bool = false };
            p["IsOverrideStyle"] = new ContainerItem { Bool = false };
            p["IsPlayASAllSlot"] = new ContainerItem { Bool = false };
            p["IsWaitEnd"] = new ContainerItem { Bool = true };
            p["MessageId"] = new ContainerItem { String = $"EventFlowMsg/CC_HO_Deck:{label}" };
            p["NotPlayLipSyncAnim"] = new ContainerItem { Bool = false };
            p["OverrideStyle"] = new ContainerItem { Int = 0 };
            return p;
        }

        public short Talk(string label, short nextIdx = -1)
        {
            UsedMsgs.Add(label);
            return AddEvent(new ActionEvent(NextName()) {
                ActorIndex = ActorStarter,
                ActorActionIndex = ActTalk,
                Parameters = BuildTalkParams(label, null),
                NextEventIndex = nextIdx
            });
        }

        public short Ask(string label, int[] choiceIds, int choiceCancelNo = 0)
        {
            if (choiceIds.Length is < 2 or > 4) {
                throw new InvalidOperationException($"Use AskChoice for 5-6 choice menus (got {choiceIds.Length})");
            }
            return AskChoice(label, choiceIds, choiceCancelNo).EntryIdx;
        }

        public AskNode AskChoice(string label, int[] choiceIds, int choiceCancelNo = 0, short nextIdx = -1)
        {
            if (choiceIds.Length is < 2 or > 6) {
                throw new InvalidOperationException($"Unsupported choice count {choiceIds.Length}");
            }

            UsedMsgs.Add(label);
            foreach (var c in choiceIds) UsedChoices.Add(c);

            short talkIdx = AddEvent(new ActionEvent(NextName()) {
                ActorIndex = ActorStarter,
                ActorActionIndex = ActTalk,
                Parameters = BuildTalkParams(label, choiceIds, choiceCancelNo),
                NextEventIndex = nextIdx
            });

            if (choiceIds.Length <= 4) {
                return new AskNode(talkIdx, talkIdx);
            }

            // Vanilla 5- and 6-choice pattern (DmF_SY_StatueVenus): declare extra choice slots 5..6 immediately before EventTalk.
            var addParams = new Container();
            addParams["ChoiceLabel5"] = new ContainerItem { Int = choiceIds[4] };
            addParams["ChoiceLabel6"] = new ContainerItem { Int = choiceIds.Length >= 6 ? choiceIds[5] : 0 };
            short addIdx = AddEvent(new ActionEvent(NextName()) {
                ActorIndex = ActorGameSystem,
                ActorActionIndex = ActSetAdditionalChoice,
                Parameters = addParams,
                NextEventIndex = talkIdx
            });

            return new AskNode(addIdx, talkIdx);
        }

        public short ReserveChoiceSwitch(int choiceCount, short attachTalkIdx = -1)
        {
            short qIdx = choiceCount switch {
                2 => QryChoice2,
                3 => QryChoice3,
                4 => QryChoice4,
                5 or 6 => QryChoice8,
                _ => throw new InvalidOperationException($"Unsupported choice count {choiceCount}")
            };

            var sw = new SwitchEvent(NextName()) {
                ActorIndex = ActorGameSystem,
                ActorQueryIndex = qIdx,
                Parameters = new Container()
            };
            short swIdx = AddEvent(sw);
            if (attachTalkIdx >= 0) {
                ((ActionEvent)_fc.Events[attachTalkIdx]).NextEventIndex = swIdx;
            }
            return swIdx;
        }

        public void PopulateChoiceSwitch(short swIdx, short[] targets)
        {
            var sw = (SwitchEvent)_fc.Events[swIdx];
            for (int i = 0; i < targets.Length; i++) {
                sw.SwitchCases.Add(new SwitchEvent.SwitchCase(i, (ushort)targets[i]));
            }
            if (sw.ActorQueryIndex == QryChoice8) {
                // Route unused cases (5..7 or 6..7) to the final exit/cancel target, matching vanilla DmF_SY_StatueVenus.
                ushort cancelTarget = (ushort)targets[^1];
                for (int i = targets.Length; i < 8; i++) {
                    sw.SwitchCases.Add(new SwitchEvent.SwitchCase(i, cancelTarget));
                }
            }
        }

        public short Menu(AskNode ask, short[] targets)
        {
            short swIdx = ReserveChoiceSwitch(targets.Length, ask.TalkIdx);
            PopulateChoiceSwitch(swIdx, targets);
            return swIdx;
        }

        public short Menu(short askIdx, short[] targets) => Menu(new AskNode(askIdx, askIdx), targets);

        public short Wait(int frames, short nextIdx = -1)
        {
            var p = new Container();
            p["Frames"] = new ContainerItem { Int = frames };
            p["IsWaitEnd"] = new ContainerItem { Bool = true };
            return AddEvent(new ActionEvent(NextName()) {
                ActorIndex = ActorEventSystem,
                ActorActionIndex = ActWait,
                Parameters = p,
                NextEventIndex = nextIdx
            });
        }

        public short SetBool(string name, bool value, short nextIdx = -1)
        {
            var p = new Container();
            p["GameDataName"] = new ContainerItem { String = name };
            p["Index"] = new ContainerItem { Int = -1 };
            p["Value"] = new ContainerItem { Bool = value };
            return AddEvent(new ActionEvent(NextName()) {
                ActorIndex = ActorGameData,
                ActorActionIndex = ActSetBool,
                Parameters = p,
                NextEventIndex = nextIdx
            });
        }

        public short QueryBool(string name, short onTrue, short onFalse)
        {
            var p = new Container();
            p["GameDataName"] = new ContainerItem { String = name };
            p["Index"] = new ContainerItem { Int = -1 };
            var sw = new SwitchEvent(NextName()) {
                ActorIndex = ActorGameData,
                ActorQueryIndex = QryBool,
                Parameters = p
            };
            sw.SwitchCases.Add(new SwitchEvent.SwitchCase(0, (ushort)onTrue));
            sw.SwitchCases.Add(new SwitchEvent.SwitchCase(1, (ushort)onFalse));
            return AddEvent(sw);
        }

        public short QueryBoolExp(string name, short onTrue, short onFalse)
        {
            var p = new Container();
            p["GameDataName"] = new ContainerItem { String = name };
            var sw = new SwitchEvent(NextName()) {
                ActorIndex = ActorGameData,
                ActorQueryIndex = QryBoolExp,
                Parameters = p
            };
            sw.SwitchCases.Add(new SwitchEvent.SwitchCase(0, (ushort)onTrue));
            sw.SwitchCases.Add(new SwitchEvent.SwitchCase(1, (ushort)onFalse));
            return AddEvent(sw);
        }

        public short Progress(string key, string step, short nextIdx = -1, bool showUi = true)
        {
            var p = new Container();
            p["ChallengeName"] = new ContainerItem { String = Cid(key) };
            p["IsIgnoreChallengeProgressUI"] = new ContainerItem { Bool = !showUi };
            p["IsIgnoreCompletedChallenge"] = new ContainerItem { Bool = false };
            p["StepName"] = new ContainerItem { String = step };
            return AddEvent(new ActionEvent(NextName()) {
                ActorIndex = ActorChallenge,
                ActorActionIndex = ActProgress,
                Parameters = p,
                NextEventIndex = nextIdx
            });
        }

        public short RollbackToReady(string key, short nextIdx = -1)
        {
            var p = new Container();
            p["ChallengeName"] = new ContainerItem { String = Cid(key) };
            p["ChallengeStep"] = new ContainerItem { String = "Ready" };
            p["IsIgnoreChallengeProgressUI"] = new ContainerItem { Bool = true };
            p["IsIgnoreCompletedChallenge"] = new ContainerItem { Bool = true };
            return AddEvent(new ActionEvent(NextName()) {
                ActorIndex = ActorChallenge,
                ActorActionIndex = ActRollback,
                Parameters = p,
                NextEventIndex = nextIdx
            });
        }

        // Silently scrubs a marked lead from the Adventure Log and map pins with zero banner/toast.
        public short SilentScrub(string key, short nextIdx)
        {
            short rbIdx = RollbackToReady(key, nextIdx);
            return SetBool(MarkedFlag(key), false, rbIdx);
        }

        // Quiet add on "Got it!" (Pinwick v10): show Crumb_<key> FIRST with zero log mutation or HUD banner.
        //   0 (default, A): "Got it!"       -> sets Marked flag and quietly adds lead to Side Quests (showUi: false), then advances
        //   1 (optional):   "DEBUG"         -> opens this lead's flag menu and returns to this clue without adding it yet
        //   last (B):       "Not this one." -> skips straight to nextIdx (zero log write, zero rollback, zero popup)
        public short MarkWithCrumbChoices(string key, short nextIdx, Func<short, short>? buildDebugSubmenu = null)
        {
            short progIdx = Progress(key, "Lead", nextIdx, showUi: false);
            short quietAddIdx = SetBool(MarkedFlag(key), true, progIdx);
            short askIdx;
            if (buildDebugSubmenu is not null) {
                askIdx = Ask($"Crumb_{key}", [910, 911, 913], choiceCancelNo: 0);
                short dbgIdx = buildDebugSubmenu(askIdx);
                Menu(askIdx, [quietAddIdx, dbgIdx, nextIdx]);
            }
            else {
                askIdx = Ask($"Crumb_{key}", [910, 913], choiceCancelNo: 0);
                Menu(askIdx, [quietAddIdx, nextIdx]);
            }
            return askIdx;
        }

        // Single-pick confirmation: avoids repeating Note_<key> after the player just read it.
        public short MarkSingle(string key, short nextIdx)
        {
            short talkIdx = Talk("Marked", nextIdx);
            short progIdx = Progress(key, "Lead", talkIdx, showUi: true);
            return SetBool(MarkedFlag(key), true, progIdx);
        }

        public byte[] BuildBinary(short entryIdx, short? debugEntryIdx = null)
        {
            _fc.EntryPoints.Add("Menu", new EntryPoint {
                EventIndex = entryIdx,
                SubFlowEventIndices = []
            });
            if (debugEntryIdx.HasValue) {
                _fc.EntryPoints.Add("Debug", new EntryPoint {
                    EventIndex = debugEntryIdx.Value,
                    SubFlowEventIndices = []
                });
            }

            var bfev = new BfevFile {
                FileName = "CC_HO_Deck",
                Version = "0.3.0.0"
            };
            bfev.Flowcharts.Add("CC_HO_Deck", _fc);
            return bfev.ToBinary();
        }
    }

    private static (byte[] DeckFlowBytes, byte[] DeckMsbtBytes, bool HasAnyDebug) BuildDeckFlowAndMsbt(
        List<CompiledLead> leads, List<SheetGroup> sheets, DialogueOverrides? dialogue = null, bool enableDebug = false)
    {
        var msgs = new Dictionary<string, string[]>(StringComparer.Ordinal) {
            ["Deck_Root"] = ["{Normal}Want the full rundown, or a group?"],
            ["Deck_Top"] = ["{Normal}Which group would you like to see?"],
            ["Pick"] = ["{~Normal}Which note caught your eye?"],
            ["All"] = ["{Normal:Understand_00}I'll mark each one as we go."],
            ["AllAlreadyHave"] = ["{Normal:Ease_00}You already have all of my leads on", "your map. Nothing new to ink today."],
            ["GroupAlreadyHave"] = ["{Normal:Ease_00}You already have every lead in that", "bunch on your map."],
            ["AllDone"] = ["{Normal:Ease_00}That's everything in my notes."],
            ["Marked"] = ["{Normal:Understand_00}Marked on your map."],
            ["AlreadyBegun"] = ["{Normal:Notice}Looks like you're already onto that.", "No need for my ink there."],
            ["AlreadyMarked"] = ["{Normal}That one's already on your map."],
            ["OlderLeadsBreak"] = ["{Normal:Chat_00}Those are the latest reports. My scouts", "haven't chased down the older ones.", "Care to lend them a hand?"],
            ["Debug_PickLead"] = ["{~Normal}[DEBUG] Pick a lead for flags."],
            ["Debug_PickFlag"] = ["{~Normal}[DEBUG] Toggle or set a flag."],
        };

        var choices = new Dictionary<int, string> {
            [280] = "Tell me everything.",
            [281] = "Tell me about...",
            [291] = "Leave.",
            [300] = "Mark all of these.",
            [301] = "Let me choose.",
            [302] = "Back.",
            [320] = "Mark this one.",
            [900] = "Turn the page.",
            [901] = "Back.",
            [910] = "Got it!",
            [911] = "DEBUG",
            [912] = "Done.",
            [913] = "Not this one.",
            [914] = "Let's hear the old ones.",
            [915] = "That's enough for now.",
            [916] = "Next page...",
            [917] = "Next flags...",
            [918] = "Back.",
            [919] = "Exit.",
        };

        if (dialogue is not null) {
            foreach (var (k, v) in dialogue.Messages) msgs[k] = v;
            foreach (var (k, v) in dialogue.Choices) choices[k] = v;
        }

        bool singleSheet = sheets.Count == 1;
        for (int si = 0; si < sheets.Count; si++) {
            choices[200 + si] = sheets[si].ChoiceLabel;
            msgs[$"Deck_{sheets[si].Key}"] = sheets[si].Intro;
        }

        var leadIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < leads.Count; i++) {
            leadIndex[leads[i].Key] = i;
            choices[1000 + i] = leads[i].Label;
            msgs[$"Note_{leads[i].Key}"] = leads[i].Note;
            msgs[$"Crumb_{leads[i].Key}"] = leads[i].Crumb;
        }

        // Sort unplayed and started debug leads first, matching Pinwick's lead order.
        var debugLeads = enableDebug
            ? leads.Where(static l => l.DebugFlags.Count > 0)
                .OrderByDescending(static l => l.IsFresh)
                .ToList()
            : [];
        bool hasAnyDebug = debugLeads.Count > 0;

        // Pre-allocate choice IDs and confirmation messages for every debug flag
        var debugFlagChoiceIds = new Dictionary<(string LeadKey, int FlagIdx), int>();
        int nextDebugChoiceId = 2000;
        if (hasAnyDebug) {
            foreach (var lead in debugLeads) {
                for (int fi = 0; fi < lead.DebugFlags.Count; fi++) {
                    var df = lead.DebugFlags[fi];
                    int cid = nextDebugChoiceId++;
                    debugFlagChoiceIds[(lead.Key, fi)] = cid;
                    choices[cid] = df.Label;

                    var shortLbl = df.Label.Length <= 22 ? df.Label : df.Label[..22].TrimEnd();
                    msgs[$"DbgOn_{lead.Key}_{fi}"] = [$"{{Normal}}[DEBUG] {shortLbl}: ON."];
                    msgs[$"DbgOff_{lead.Key}_{fi}"] = [$"{{Normal}}[DEBUG] {shortLbl}: OFF."];
                    msgs[$"DbgSet_{lead.Key}_{fi}"] = [$"{{Normal}}[DEBUG] Applied {shortLbl}."];
                }
            }
        }

        var ctx = new DeckFlowBuilder(msgs, choices);
        short leave = ctx.Wait(3, -1);

        static List<List<T>> PaginateForward<T>(List<T> items, int nonLastMax, int lastMax)
        {
            List<List<T>> pages = [];
            int pos = 0;
            while (items.Count - pos > lastMax) {
                pages.Add(items.GetRange(pos, nonLastMax));
                pos += nonLastMax;
            }
            pages.Add(items.GetRange(pos, items.Count - pos));
            return pages;
        }

        // Builds a 6-slot forward-only DEBUG flag menu for one lead:
        // - Earlier pages: up to 4 flags + "Next flags..." + "Exit." [B -> leave]
        // - Last/single page: up to 4 flags + optional return row ("Other mods." / "Done.") + "Exit." [B -> leave]
        //   (or up to 5 flags + "Exit." [B -> leave] when no return row is needed, e.g. single debug mod)
        // - Toggling or applying a flag fuses the "[DEBUG] ...: ON/OFF." line directly onto the reopened menu
        //   choices (sharing the page's EventQueryTalkChoice switch) so the next press can toggle again or exit.
        short BuildLeadDebugSubmenu(CompiledLead lead, short? returnTarget, int? returnChoiceId)
        {
            bool hasReturn = returnTarget.HasValue && returnChoiceId.HasValue;
            var flagItems = lead.DebugFlags.Select((df, fi) => (Spec: df, Idx: fi)).ToList();
            var pages = PaginateForward(flagItems, nonLastMax: 4, lastMax: hasReturn ? 4 : 5);
            var pageChoiceIds = new int[pages.Count][];
            var pageAsks = new DeckFlowBuilder.AskNode[pages.Count];
            var pageSwitches = new short[pages.Count];

            for (int pi = 0; pi < pages.Count; pi++) {
                bool isLast = pi == pages.Count - 1;
                List<int> cids = [.. pages[pi].Select(x => debugFlagChoiceIds[(lead.Key, x.Idx)])];
                if (!isLast) {
                    cids.Add(917); // Next flags...
                }
                else if (hasReturn) {
                    cids.Add(returnChoiceId!.Value); // Other mods. (918) or Done. (912)
                }
                cids.Add(919); // Exit. [B]

                int[] cidsArr = [.. cids];
                pageChoiceIds[pi] = cidsArr;
                pageAsks[pi] = ctx.AskChoice("Debug_PickFlag", cidsArr, choiceCancelNo: 0);
                pageSwitches[pi] = ctx.ReserveChoiceSwitch(cidsArr.Length, pageAsks[pi].TalkIdx);
            }

            for (int pi = 0; pi < pages.Count; pi++) {
                bool isLast = pi == pages.Count - 1;
                int[] cidsArr = pageChoiceIds[pi];
                short swIdx = pageSwitches[pi];
                List<short> targets = [];

                foreach (var (spec, fi) in pages[pi]) {
                    short actionIdx;
                    if (spec.Flags.Count == 1 && spec.Flags[0].Value is null) {
                        // Interactive toggle: query current bool, flip it, and show ON/OFF fused onto this page's menu.
                        string flagName = spec.Flags[0].Flag;
                        var offAsk = ctx.AskChoice($"DbgOff_{lead.Key}_{fi}", cidsArr, choiceCancelNo: 0, nextIdx: swIdx);
                        short setFalse = ctx.SetBool(flagName, false, offAsk.EntryIdx);
                        var onAsk = ctx.AskChoice($"DbgOn_{lead.Key}_{fi}", cidsArr, choiceCancelNo: 0, nextIdx: swIdx);
                        short setTrue = ctx.SetBool(flagName, true, onAsk.EntryIdx);
                        actionIdx = ctx.QueryBool(flagName, setFalse, setTrue);
                    }
                    else {
                        // Explicit single-value or multi-flag preset, fused onto this page's menu.
                        string msgKey = spec.Flags.Count == 1
                            ? (spec.Flags[0].Value == true ? $"DbgOn_{lead.Key}_{fi}" : $"DbgOff_{lead.Key}_{fi}")
                            : $"DbgSet_{lead.Key}_{fi}";
                        var presetAsk = ctx.AskChoice(msgKey, cidsArr, choiceCancelNo: 0, nextIdx: swIdx);
                        short cur = presetAsk.EntryIdx;
                        for (int k = spec.Flags.Count - 1; k >= 0; k--) {
                            cur = ctx.SetBool(spec.Flags[k].Flag, spec.Flags[k].Value ?? true, cur);
                        }
                        actionIdx = cur;
                    }
                    targets.Add(actionIdx);
                }

                if (!isLast) {
                    targets.Add(pageAsks[pi + 1].EntryIdx);
                }
                else if (hasReturn) {
                    targets.Add(returnTarget!.Value);
                }
                targets.Add(leave); // Exit. [B] always exits Pinwick immediately.

                ctx.PopulateChoiceSwitch(swIdx, [.. targets]);
            }

            return pageAsks[0].EntryIdx;
        }

        short AddIfOpen(CompiledLead lead, short nextIdx)
        {
            short mark = enableDebug && lead.DebugFlags.Count > 0
                ? ctx.MarkWithCrumbChoices(lead.Key, nextIdx, returnTarget => BuildLeadDebugSubmenu(lead, returnTarget, returnChoiceId: 912))
                : ctx.MarkWithCrumbChoices(lead.Key, nextIdx);

            var checkMarked = ctx.QueryBool(MarkedFlag(lead.Key), nextIdx, mark);
            return lead.HasBoolExp
                ? ctx.QueryBoolExp(ExpName(lead.Key), nextIdx, checkMarked)
                : checkMarked;
        }

        // Branch cleanly when all leads in a set are already marked or begun (avoids "I'll mark each one" -> "all on your map")
        short BranchIfAnyOpen(List<CompiledLead> subset, short onAnyOpen, short onNoneOpen)
        {
            short cur = onNoneOpen;
            for (int i = subset.Count - 1; i >= 0; i--) {
                var lead = subset[i];
                short checkMarked = ctx.QueryBool(MarkedFlag(lead.Key), cur, onAnyOpen);
                cur = lead.HasBoolExp
                    ? ctx.QueryBoolExp(ExpName(lead.Key), cur, checkMarked)
                    : checkMarked;
            }
            return cur;
        }

        short BuildBulkWithBreak(List<CompiledLead> subset, short alreadyHaveTarget)
        {
            var fresh = subset.Where(static l => l.IsFresh).ToList();
            var older = subset.Where(static l => !l.IsFresh).ToList();

            short allDone = ctx.Talk("AllDone", leave);
            if (fresh.Count == 0 || older.Count == 0) {
                short bulk = allDone;
                for (int i = subset.Count - 1; i >= 0; i--) {
                    bulk = AddIfOpen(subset[i], bulk);
                }
                short body = ctx.Talk("All", bulk);
                return BranchIfAnyOpen(subset, body, alreadyHaveTarget);
            }

            short olderChain = allDone;
            for (int i = older.Count - 1; i >= 0; i--) {
                olderChain = AddIfOpen(older[i], olderChain);
            }

            short breakAsk = ctx.Ask("OlderLeadsBreak", [914, 915], choiceCancelNo: 0);
            ctx.Menu(breakAsk, [olderChain, leave]);

            short afterFresh = BranchIfAnyOpen(older, breakAsk, allDone);
            short freshChain = afterFresh;
            for (int i = fresh.Count - 1; i >= 0; i--) {
                freshChain = AddIfOpen(fresh[i], freshChain);
            }

            short startFresh = ctx.Talk("All", freshChain);
            short startOlderOnly = ctx.Talk("All", olderChain);
            short entryBody = BranchIfAnyOpen(fresh, startFresh, startOlderOnly);
            return BranchIfAnyOpen(subset, entryBody, alreadyHaveTarget);
        }

        // Full data dump across all sheets ("Tell me everything."): fresh leads across all sheets first, then older.
        var allOrderedLeads = sheets.SelectMany(static s => s.Leads)
            .OrderByDescending(static l => l.IsFresh)
            .ToList();
        short alreadyHaveAll = hasAnyDebug
            ? ctx.Ask("AllAlreadyHave", [911, 291], choiceCancelNo: 0)
            : ctx.Talk("AllAlreadyHave", leave);
        short markEverything = BuildBulkWithBreak(allOrderedLeads, alreadyHaveAll);

        short rootAsk = singleSheet
            ? (short)-1
            : ctx.Ask("Deck_Root", hasAnyDebug ? [280, 281, 911, 291] : [280, 281, 291]);

        short topAsk = singleSheet
            ? (short)-1
            : ctx.Ask("Deck_Top", [.. Enumerable.Range(0, sheets.Count).Select(static i => 200 + i), 302]);

        short BuildDebugMenuForLeads(List<CompiledLead> subset)
        {
            if (subset.Count == 1) {
                return BuildLeadDebugSubmenu(subset[0], returnTarget: null, returnChoiceId: null);
            }

            var pages = PaginateForward(subset, nonLastMax: 4, lastMax: 5);
            var pageAsks = new DeckFlowBuilder.AskNode[pages.Count];
            for (int pi = 0; pi < pages.Count; pi++) {
                bool isLast = pi == pages.Count - 1;
                List<int> cids = [.. pages[pi].Select(l => 1000 + leadIndex[l.Key])];
                if (!isLast) cids.Add(916); // Next page...
                cids.Add(919); // Exit. [B]
                pageAsks[pi] = ctx.AskChoice("Debug_PickLead", [.. cids], choiceCancelNo: 0);
            }

            for (int pi = 0; pi < pages.Count; pi++) {
                bool isLast = pi == pages.Count - 1;
                List<short> targets = [];
                foreach (var lead in pages[pi]) {
                    // "Other mods." on the last flag page returns to Mod Picker Page 1 so every mod stays reachable without Back paging.
                    targets.Add(BuildLeadDebugSubmenu(lead, returnTarget: pageAsks[0].EntryIdx, returnChoiceId: 918));
                }
                if (!isLast) targets.Add(pageAsks[pi + 1].EntryIdx);
                targets.Add(leave);
                ctx.Menu(pageAsks[pi], [.. targets]);
            }

            return pageAsks[0].EntryIdx;
        }

        List<short> deckEntries = [];
        List<(short AskIdx, short ReturnTarget)> deferredTopDebugAsks = [];
        short? debugEntryIdx = null;
        foreach (var sheet in sheets) {
            short deckAsk = singleSheet
                ? ctx.Ask($"Deck_{sheet.Key}", hasAnyDebug ? [280, 301, 911, 291] : [280, 301, 291])
                : ctx.Ask($"Deck_{sheet.Key}", [300, 301, 302]);

            short markAll = -1;
            if (!singleSheet) {
                var groupDebugLeads = enableDebug
                    ? sheet.Leads.Where(static l => l.DebugFlags.Count > 0).ToList()
                    : [];
                short alreadyHaveGroup;
                if (groupDebugLeads.Count > 0) {
                    alreadyHaveGroup = ctx.Ask("GroupAlreadyHave", [911, 302], choiceCancelNo: 0);
                    short groupDbg = BuildDebugMenuForLeads(groupDebugLeads);
                    ctx.Menu(alreadyHaveGroup, [groupDbg, deckAsk]);
                }
                else if (hasAnyDebug) {
                    alreadyHaveGroup = ctx.Ask("GroupAlreadyHave", [911, 302], choiceCancelNo: 0);
                    deferredTopDebugAsks.Add((alreadyHaveGroup, deckAsk));
                }
                else {
                    alreadyHaveGroup = ctx.Talk("GroupAlreadyHave", leave);
                }
                markAll = BuildBulkWithBreak(sheet.Leads, alreadyHaveGroup);
            }

            var pages = PaginateForward(sheet.Leads, nonLastMax: 4, lastMax: 5);
            var pageAsks = new DeckFlowBuilder.AskNode[pages.Count];
            for (int pi = 0; pi < pages.Count; pi++) {
                List<int> cids = [.. pages[pi].Select(l => 1000 + leadIndex[l.Key])];
                if (pi < pages.Count - 1) cids.Add(900);
                cids.Add(901);
                pageAsks[pi] = ctx.AskChoice("Pick", [.. cids], choiceCancelNo: 0);
            }

            for (int pi = 0; pi < pages.Count; pi++) {
                List<short> targets = [];
                foreach (var lead in pages[pi]) {
                    bool leadHasDebug = enableDebug && lead.DebugFlags.Count > 0;
                    short markOne = ctx.MarkSingle(lead.Key, leave);
                    short noteAsk;
                    if (leadHasDebug) {
                        noteAsk = ctx.Ask($"Note_{lead.Key}", [320, 911, 901]);
                        short singleDbg = BuildLeadDebugSubmenu(lead, noteAsk, returnChoiceId: 912);
                        ctx.Menu(noteAsk, [markOne, singleDbg, pageAsks[pi].EntryIdx]);
                    }
                    else {
                        noteAsk = ctx.Ask($"Note_{lead.Key}", [320, 901]);
                        ctx.Menu(noteAsk, [markOne, pageAsks[pi].EntryIdx]);
                    }

                    short scrubSingle = ctx.SilentScrub(lead.Key, pageAsks[pi].EntryIdx);
                    short alreadyMarked;
                    if (leadHasDebug) {
                        alreadyMarked = ctx.Ask("AlreadyMarked", [910, 911, 913], choiceCancelNo: 0);
                        short markedDbg = BuildLeadDebugSubmenu(lead, alreadyMarked, returnChoiceId: 912);
                        ctx.Menu(alreadyMarked, [pageAsks[pi].EntryIdx, markedDbg, scrubSingle]);
                    }
                    else {
                        alreadyMarked = ctx.Ask("AlreadyMarked", [910, 913], choiceCancelNo: 0);
                        ctx.Menu(alreadyMarked, [pageAsks[pi].EntryIdx, scrubSingle]);
                    }

                    short entry = ctx.QueryBool(MarkedFlag(lead.Key), alreadyMarked, noteAsk);
                    if (lead.HasBoolExp) {
                        short alreadyBegun;
                        if (leadHasDebug) {
                            alreadyBegun = ctx.Ask("AlreadyBegun", [911, 901], choiceCancelNo: 0);
                            short begunDbg = BuildLeadDebugSubmenu(lead, pageAsks[pi].EntryIdx, returnChoiceId: 912);
                            ctx.Menu(alreadyBegun, [begunDbg, pageAsks[pi].EntryIdx]);
                        }
                        else {
                            alreadyBegun = ctx.Talk("AlreadyBegun", pageAsks[pi].EntryIdx);
                        }
                        entry = ctx.QueryBoolExp(ExpName(lead.Key), alreadyBegun, entry);
                    }
                    targets.Add(entry);
                }
                if (pi < pages.Count - 1) targets.Add(pageAsks[pi + 1].EntryIdx);
                targets.Add(pi > 0 ? pageAsks[pi - 1].EntryIdx : deckAsk);
                ctx.Menu(pageAsks[pi], [.. targets]);
            }

            if (singleSheet && hasAnyDebug) {
                short topDebug = BuildDebugMenuForLeads(debugLeads);
                debugEntryIdx = topDebug;
                ctx.Menu(deckAsk, [markEverything, pageAsks[0].EntryIdx, topDebug, leave]);
                ctx.Menu(alreadyHaveAll, [topDebug, leave]);
            }
            else {
                ctx.Menu(deckAsk, [singleSheet ? markEverything : markAll, pageAsks[0].EntryIdx, singleSheet ? leave : topAsk]);
            }
            deckEntries.Add(deckAsk);
        }

        short menuEntry;
        if (singleSheet) {
            menuEntry = deckEntries[0];
        }
        else {
            ctx.Menu(topAsk, [.. deckEntries, rootAsk]);
            if (hasAnyDebug) {
                short topDebug = BuildDebugMenuForLeads(debugLeads);
                debugEntryIdx = topDebug;
                ctx.Menu(rootAsk, [markEverything, topAsk, topDebug, leave]);
                ctx.Menu(alreadyHaveAll, [topDebug, leave]);
                foreach (var (askIdx, returnTarget) in deferredTopDebugAsks) {
                    ctx.Menu(askIdx, [topDebug, returnTarget]);
                }
            }
            else {
                ctx.Menu(rootAsk, [markEverything, topAsk, leave]);
            }
            menuEntry = rootAsk;
        }

        // Silent 0-frame sweep on opening Pinwick's menu: roll any already-started or shelved leads
        // back to Ready so they disappear cleanly from the Adventure Log (also cleans up older saves).
        short rootEntry = menuEntry;
        for (int i = leads.Count - 1; i >= 0; i--) {
            var lead = leads[i];
            if (!lead.HasBoolExp) continue;
            var rb = ctx.RollbackToReady(lead.Key, rootEntry);
            var unset = ctx.SetBool(MarkedFlag(lead.Key), false, rb);
            rootEntry = ctx.QueryBoolExp(ExpName(lead.Key), unset, rootEntry);
        }

        byte[] flowBytes = ctx.BuildBinary(rootEntry, debugEntryIdx);

        var deckMsbt = new Msbt();
        foreach (var k in ctx.UsedMsgs.OrderBy(static x => x, StringComparer.Ordinal)) {
            deckMsbt[k] = new MsbtEntry { Text = RenderBoxText(msgs[k]) };
        }
        foreach (var n in ctx.UsedChoices.OrderBy(static x => x)) {
            deckMsbt[$"{n:0000}"] = new MsbtEntry { Text = choices[n] };
        }
        using var msbtStream = new MemoryStream();
        deckMsbt.WriteBinary(msbtStream);

        return (flowBytes, msbtStream.ToArray(), hasAnyDebug);
    }

    private static byte[] BuildChallengeChangelogByml(List<CompiledLead> leads)
    {
        var map = new BymlMap();
        for (int idx = 0; idx < leads.Count; idx++) {
            var lead = leads[idx];
            string rowId = $"Work/Challenge/{Cid(lead.Key)}.game__challenge__Challenge.gyml";
            string bo = lead.HasBoolExp ? ExpName(lead.Key) : "";

            var destPts = new BymlArray();
            foreach (var (x, y, z) in lead.Pins) {
                destPts.Add(new Byml(new BymlMap {
                    ["$type"] = new Byml("game__challenge__DestinationPos"),
                    ["BlackOutFlag"] = new Byml(bo),
                    ["Pos"] = new Byml(new BymlMap {
                        ["X"] = new Byml(x),
                        ["Y"] = new Byml(y),
                        ["Z"] = new Byml(z),
                    })
                }));
            }

            // Ready -> Lead -> Shelved (intermediate non-Complete step).
            // TOTK 1.2.1 refuses RollbackChallengeStep once a Challenge enters Complete, so advancing
            // Lead -> Shelved shows the compact side-of-screen Updated toast (never the giant Complete
            // banner) and allows RollbackChallengeStep("Ready") to remove the lead cleanly from both
            // Active and Completed tabs.
            var steps = new BymlArray {
                new Byml(new BymlMap {
                    ["DestinationPoint"] = new Byml(new BymlArray()),
                    ["ForceProgressGameData"] = new Byml(""),
                    ["IsMiniGame"] = new Byml(false),
                    ["IsNotChangeAdventureLog"] = new Byml(true),
                    ["Name"] = new Byml("Ready"),
                    ["Participants"] = new Byml(new BymlArray()),
                    ["SheikahCameraTarget"] = new Byml(new BymlArray()),
                }),
                new Byml(new BymlMap {
                    ["DestinationPoint"] = new Byml(destPts),
                    ["ForceProgressGameData"] = new Byml(lead.UseForceProgress ? ExpName(lead.Key) : ""),
                    ["IsMiniGame"] = new Byml(false),
                    ["IsNotChangeAdventureLog"] = new Byml(false),
                    ["Name"] = new Byml("Lead"),
                    ["Participants"] = new Byml(new BymlArray()),
                    ["SheikahCameraTarget"] = new Byml(new BymlArray()),
                }),
                new Byml(new BymlMap {
                    ["DestinationPoint"] = new Byml(new BymlArray()),
                    ["ForceProgressGameData"] = new Byml(""),
                    ["IsMiniGame"] = new Byml(false),
                    ["IsNotChangeAdventureLog"] = new Byml(false),
                    ["Name"] = new Byml("Shelved"),
                    ["Participants"] = new Byml(new BymlArray()),
                    ["SheikahCameraTarget"] = new Byml(new BymlArray()),
                })
            };

            map[rowId] = new Byml(new BymlMap {
                ["__RowId"] = new Byml(rowId),
                ["RequestActor"] = new Byml("Work/Actor/Npc_CC_HO_Cartographer.engine__actor__ActorParam.gyml"),
                ["RequestLocation"] = new Byml("Work/Location/City_BaseCamp.game__location__Location.gyml"),
                ["SortIndex"] = new Byml(SortBase + idx),
                ["Steps"] = new Byml(steps)
            });
        }

        using var ms = new MemoryStream();
        new Byml(map).WriteBinary(ms, Endianness.Little, 7);
        return ms.ToArray();
    }

    private static byte[] BuildGameDataChangelogByml(List<CompiledLead> leads)
    {
        var bools = new BymlHashMap32 {
            [HashPinwickMet] = new Byml(new BymlMap {
                ["DefaultValue"] = new Byml(false),
                ["Hash"] = new Byml(HashPinwickMet),
                ["ResetTypeValue"] = new Byml(16),
                ["SaveFileIndex"] = new Byml(0)
            })
        };

        var enums = new BymlHashMap32();
        var boolExps = new BymlHashMap32();

        foreach (var lead in leads) {
            uint mh = MurmurHash3_32(MarkedFlag(lead.Key));
            bools[mh] = new Byml(new BymlMap {
                ["DefaultValue"] = new Byml(false),
                ["Hash"] = new Byml(mh),
                ["ResetTypeValue"] = new Byml(16),
                ["SaveFileIndex"] = new Byml(0)
            });

            uint sh = MurmurHash3_32($"Step_{Cid(lead.Key)}");
            enums[sh] = new Byml(new BymlMap {
                ["DefaultValue"] = new Byml(HashNotReady),
                ["Hash"] = new Byml(sh),
                ["RawValues"] = new Byml(new BymlArray {
                    new Byml("NotReady"), new Byml("Ready"), new Byml("Lead"), new Byml("Shelved"), new Byml("Complete")
                }),
                ["ResetTypeValue"] = new Byml(16),
                ["SaveFileIndex"] = new Byml(0),
                ["Values"] = new Byml(new BymlArray {
                    new Byml(HashNotReady), new Byml(HashReady), new Byml(HashLead), new Byml(HashShelved), new Byml(HashComplete)
                })
            });

            if (lead.HasBoolExp) {
                uint eh = MurmurHash3_32(ExpName(lead.Key));
                var ops = new BymlArray();
                bool pushedStepExpr = false;

                if (lead.StepEnumHash is { } qh) {
                    ops.Add(new Byml(new BymlArray { new Byml(1UL), new Byml((ulong)qh) }));
                    ops.Add(new Byml(new BymlArray { new Byml(2UL), new Byml((ulong)HashNotReady) }));
                    ops.Add(new Byml(new BymlArray { new Byml(5UL) }));
                    ops.Add(new Byml(new BymlArray { new Byml(1UL), new Byml((ulong)qh) }));
                    ops.Add(new Byml(new BymlArray { new Byml(2UL), new Byml((ulong)HashReady) }));
                    ops.Add(new Byml(new BymlArray { new Byml(5UL) }));
                    ops.Add(new Byml(new BymlArray { new Byml(3UL) }));
                    pushedStepExpr = true;
                }

                if (lead.ClearFlags.Count > 0) {
                    foreach (var flagName in lead.ClearFlags) {
                        uint fh = MurmurHash3_32(flagName);
                        ops.Add(new Byml(new BymlArray { new Byml(0UL), new Byml((ulong)fh) }));
                    }
                    ulong combineOp = lead.ClearRequireAll ? 3UL : 4UL; // 3=AND, 4=OR (vanilla TreasureOfLambda_FierceDeity)
                    for (int k = 1; k < lead.ClearFlags.Count; k++) {
                        ops.Add(new Byml(new BymlArray { new Byml(combineOp) }));
                    }
                    if (pushedStepExpr) {
                        ops.Add(new Byml(new BymlArray { new Byml(4UL) })); // OR quest started with clear flags
                    }
                }

                boolExps[eh] = new Byml(new BymlMap {
                    ["Hash"] = new Byml(eh),
                    ["ResetTypeValue"] = new Byml(0),
                    ["SaveFileIndex"] = new Byml(-1),
                    ["Values"] = new Byml(ops)
                });
            }
        }

        var root = new BymlMap {
            ["Bool"] = new Byml(bools),
            ["Enum"] = new Byml(enums),
        };
        if (boolExps.Count > 0) {
            root["BoolExp"] = new Byml(boolExps);
        }

        using var ms = new MemoryStream();
        new Byml(root).WriteBinary(ms, Endianness.Little, 7);
        return ms.ToArray();
    }

    private static DialogueOverrides? LoadDialogueOverrides(string? pinwickRootDir)
    {
        if (string.IsNullOrWhiteSpace(pinwickRootDir)) return null;
        var path = Path.Combine(pinwickRootDir, "dialogue.json");
        if (!File.Exists(path)) return null;

        try {
            using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            var ov = new DialogueOverrides {
                NpcName = GetOptionalString(root, "npc_name"),
                JournalReady = GetOptionalString(root, "journal_ready")
            };

            if (root.TryGetProperty("greeting", out var gEl) && gEl.ValueKind == JsonValueKind.Object) {
                foreach (var prop in gEl.EnumerateObject()) {
                    if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { } s) {
                        ov.GreetingPlain[prop.Name] = s;
                    }
                    else if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() is >= 1 and <= 3) {
                        ov.GreetingBoxes[prop.Name] = [.. prop.Value.EnumerateArray().Select(static x => x.GetString() ?? "")];
                    }
                }
            }

            if (root.TryGetProperty("messages", out var mEl) && mEl.ValueKind == JsonValueKind.Object) {
                foreach (var prop in mEl.EnumerateObject()) {
                    if (prop.Value.ValueKind == JsonValueKind.Array && prop.Value.GetArrayLength() is >= 1 and <= 3) {
                        ov.Messages[prop.Name] = [.. prop.Value.EnumerateArray().Select(static x => x.GetString() ?? "")];
                    }
                }
            }

            if (root.TryGetProperty("choices", out var cEl) && cEl.ValueKind == JsonValueKind.Object) {
                foreach (var prop in cEl.EnumerateObject()) {
                    if (int.TryParse(prop.Name, out var cid) && prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString() is { } s) {
                        ov.Choices[cid] = s;
                    }
                }
            }

            if (root.TryGetProperty("sheets", out var sEl) && sEl.ValueKind == JsonValueKind.Object) {
                foreach (var prop in sEl.EnumerateObject()) {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    string? lbl = GetOptionalString(prop.Value, "label");
                    string[]? intro = null;
                    if (prop.Value.TryGetProperty("intro", out var iEl) && iEl.ValueKind == JsonValueKind.Array && iEl.GetArrayLength() is >= 1 and <= 3) {
                        intro = [.. iEl.EnumerateArray().Select(static x => x.GetString() ?? "")];
                    }
                    ov.Sheets[prop.Name] = (lbl, intro);
                }
            }

            TkLog.Instance.LogInformation("[Pinwick] Loaded live dialogue overrides from '{Path}'.", path);
            return ov;
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "[Pinwick] Failed to parse '{Path}'; falling back to built-in dialogue.", path);
            return null;
        }
    }

    private static (TkChangelog Changelog, Dictionary<string, byte[]> Files) LoadStaticShell(
        string? pinwickRootDir, ITkRom tkRom)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        // 1. Prefer live editable <TKMM>/pinwick/romfs/ folder (auto-cached by file mtime+size fingerprint)
        if (!string.IsNullOrWhiteSpace(pinwickRootDir)) {
            var romfsDir = Path.Combine(pinwickRootDir, "romfs");
            if (Directory.Exists(romfsDir) && Directory.EnumerateFiles(romfsDir, "*", SearchOption.AllDirectories).Any()) {
                try {
                    return LoadExternalStaticShell(pinwickRootDir, romfsDir, tkRom);
                }
                catch (Exception ex) {
                    TkLog.Instance.LogWarning(ex, "[Pinwick] Failed to build live pinwick/romfs shell; falling back to embedded shell.");
                }
            }
        }

        // 2. Fallback to embedded PinwickShell.zip
        byte[]? shellTkclBytes = null;
        var asm = Assembly.GetExecutingAssembly();
        var resName = asm.GetManifestResourceNames()
            .FirstOrDefault(static n => n.EndsWith("PinwickShell.zip", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("Embedded resource PinwickShell.zip not found in Tkmm.Core.");

        using (var resStream = asm.GetManifestResourceStream(resName)!)
        using (var zip = new ZipArchive(resStream, ZipArchiveMode.Read)) {
            foreach (var entry in zip.Entries) {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                using var es = entry.Open();
                using var ms = new MemoryStream();
                es.CopyTo(ms);
                var norm = entry.FullName.Replace('\\', '/');
                if (norm.Equals("changelog.tkcl", StringComparison.OrdinalIgnoreCase)) {
                    shellTkclBytes = ms.ToArray();
                }
                else {
                    files[norm] = ms.ToArray();
                }
            }
        }

        if (shellTkclBytes is null) {
            throw new InvalidOperationException("PinwickShell.zip is missing changelog.tkcl.");
        }

        var memSource = new MemorySystemSource(files);
        using var clMs = new MemoryStream(shellTkclBytes);
        return (TkChangelogReader.Read(clMs, memSource), files);
    }

    private static (TkChangelog Changelog, Dictionary<string, byte[]> Files) LoadExternalStaticShell(
        string pinwickRootDir, string romfsDir, ITkRom tkRom)
    {
        var romfsFiles = Directory.EnumerateFiles(romfsDir, "*", SearchOption.AllDirectories)
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var fpBuilder = new StringBuilder();
        fpBuilder.Append("v=").Append(tkRom.GameVersion).Append('\n');
        foreach (var f in romfsFiles) {
            var fi = new FileInfo(f);
            var rel = Path.GetRelativePath(pinwickRootDir, f).Replace('\\', '/');
            fpBuilder.Append(rel).Append('|').Append(fi.Length).Append('|').Append(fi.LastWriteTimeUtc.Ticks).Append('\n');
        }
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fpBuilder.ToString())));

        var cacheDir = Path.Combine(Path.GetDirectoryName(pinwickRootDir) ?? pinwickRootDir, ".pinwick-shell-cache");
        var fpFile = Path.Combine(cacheDir, "fingerprint.txt");
        var tkclFile = Path.Combine(cacheDir, "changelog.tkcl");

        bool cacheHit = File.Exists(fpFile)
            && File.Exists(tkclFile)
            && string.Equals(File.ReadAllText(fpFile).Trim(), fingerprint, StringComparison.Ordinal);

        if (!cacheHit) {
            TkLog.Instance.LogInformation("[Pinwick] Rebuilding Pinwick static shell from editable '{Dir}' ({Count} files)...", romfsDir, romfsFiles.Count);
            if (Directory.Exists(cacheDir)) {
                Directory.Delete(cacheDir, recursive: true);
            }
            Directory.CreateDirectory(cacheDir);

            var modSource = new PinwickRomfsSource(pinwickRootDir, romfsFiles);
            var writer = new FolderModWriter(cacheDir);
            var builder = new TkChangelogBuilder(modSource, writer, tkRom, null);
            var built = builder.Build();
            using (var clOut = File.Create(tkclFile)) {
                TkChangelogWriter.Write(clOut, built);
            }
            File.WriteAllText(fpFile, fingerprint);
        }
        else {
            TkLog.Instance.LogInformation("[Pinwick] Using cached shell for editable '{Dir}'.", romfsDir);
        }

        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Directory.EnumerateFiles(cacheDir, "*", SearchOption.AllDirectories)) {
            var rel = Path.GetRelativePath(cacheDir, f).Replace('\\', '/');
            if (rel.Equals("changelog.tkcl", StringComparison.OrdinalIgnoreCase)
                || rel.Equals("fingerprint.txt", StringComparison.OrdinalIgnoreCase)) {
                continue;
            }
            files[rel] = File.ReadAllBytes(f);
        }

        var memSource = new MemorySystemSource(files);
        using var clIn = File.OpenRead(tkclFile);
        return (TkChangelogReader.Read(clIn, memSource), files);
    }

    private sealed class PinwickRomfsSource(string rootDir, List<string> romfsFiles) : TkModSourceBase<string>(rootDir)
    {
        protected override IEnumerable<string> Files => romfsFiles;
        protected override Stream OpenRead(string file) => File.OpenRead(file);
        protected override string GetFileName(string input) => input;
    }

    private static byte[] PatchGreetingFlowWithDebug(byte[] rawOrCompressedFlow, ITkRom tkRom)
    {
        int dictId = 1;
        bool wasCompressed = TkZstd.IsCompressed(rawOrCompressedFlow);
        byte[] raw;
        if (wasCompressed) {
            raw = tkRom.Zstd.Decompress(rawOrCompressedFlow, out dictId);
            if (dictId <= 0) {
                dictId = 1;
            }
        }
        else {
            raw = rawOrCompressedFlow;
        }

        var bfev = BfevFile.FromBinary(raw);
        var fc = bfev.Flowchart ?? throw new InvalidOperationException("Npc_CC_HO_Cartographer.bfevfl missing flowchart.");

        int gsIdx = FindActorIndex(fc, "GameSystemActor");
        if (gsIdx < 0) {
            throw new InvalidOperationException("Npc_CC_HO_Cartographer.bfevfl missing GameSystemActor.");
        }
        var gsActor = fc.Actors[gsIdx];
        int qry4Idx = gsActor.Queries.IndexOf("EventQueryTalkChoice4");
        if (qry4Idx < 0) {
            qry4Idx = gsActor.Queries.Count;
            gsActor.Queries.Add("EventQueryTalkChoice4");
        }

        short debugSubflowIdx = (short)fc.Events.Count;
        fc.Events.Add(new SubflowEvent("CC_HO_Deck_Debug") {
            FlowchartName = "CC_HO_Deck",
            EntryPointName = "Debug",
            Parameters = new Container(),
            NextEventIndex = -1
        });
        if (fc.EntryPoints.TryGetValue("Talk", out var talkEp) && !talkEp.SubFlowEventIndices.Contains(debugSubflowIdx)) {
            talkEp.SubFlowEventIndices.Add(debugSubflowIdx);
        }

        HashSet<string> greetingMsgIds = new(StringComparer.Ordinal) {
            "EventFlowMsg/Npc_CC_HO_Cartographer:Talk_Recent",
            "EventFlowMsg/Npc_CC_HO_Cartographer:Talk_Again",
            "EventFlowMsg/Npc_CC_HO_Cartographer:Talk_Hello",
            "EventFlowMsg/Npc_CC_HO_Cartographer:Talk_MainFirst"
        };

        int patched = 0;
        for (int i = 0; i < debugSubflowIdx; i++) {
            if (fc.Events[i] is not ActionEvent talkEv || talkEv.Parameters is null) continue;
            if (!talkEv.Parameters.TryGetValue("MessageId", out var mid) || !greetingMsgIds.Contains(mid.String ?? string.Empty)) continue;
            if (talkEv.NextEventIndex < 0 || talkEv.NextEventIndex >= debugSubflowIdx) continue;
            if (fc.Events[talkEv.NextEventIndex] is not SwitchEvent swEv) continue;
            if (swEv.SwitchCases.Count != 3) continue;

            // Expand opening menu from 3 choices (Notes / Who / Never mind) to 4 choices (Notes / Who / DEBUG / Never mind [B])
            talkEv.Parameters["ChoiceNumber"] = new ContainerItem { Int = 4 };
            talkEv.Parameters["ChoiceLabel1"] = new ContainerItem { Int = 100 };
            talkEv.Parameters["ChoiceLabel2"] = new ContainerItem { Int = 101 };
            talkEv.Parameters["ChoiceLabel3"] = new ContainerItem { Int = 103 };
            talkEv.Parameters["ChoiceLabel4"] = new ContainerItem { Int = 102 };
            talkEv.Parameters["ChoiceCancelNo"] = new ContainerItem { Int = 0 };

            ushort notesTarget = swEv.SwitchCases[0].EventIndex;
            ushort whoTarget = swEv.SwitchCases[1].EventIndex;
            ushort byeTarget = swEv.SwitchCases[2].EventIndex;
            swEv.ActorIndex = (short)gsIdx;
            swEv.ActorQueryIndex = (short)qry4Idx;
            swEv.SwitchCases.Clear();
            swEv.SwitchCases.Add(new SwitchEvent.SwitchCase(0, notesTarget));
            swEv.SwitchCases.Add(new SwitchEvent.SwitchCase(1, whoTarget));
            swEv.SwitchCases.Add(new SwitchEvent.SwitchCase(2, (ushort)debugSubflowIdx));
            swEv.SwitchCases.Add(new SwitchEvent.SwitchCase(3, byeTarget));
            patched++;
        }

        if (patched == 0) {
            TkLog.Instance.LogWarning("[Pinwick] Greeting flow did not match expected 3-choice template; leaving unchanged.");
            return rawOrCompressedFlow;
        }

        byte[] updatedBin = bfev.ToBinary();
        if (!wasCompressed) {
            return updatedBin;
        }
        using var compressed = tkRom.Zstd.Compress(updatedBin, zsDictionaryId: dictId);
        return compressed.Span.ToArray();
    }

    private static TkChangelog BuildPinwickChangelog(List<CompiledLead> leads, string[] locales, ITkRom tkRom, string? pinwickRootDir = null, bool enableDebug = false)
    {
        var dialogue = LoadDialogueOverrides(pinwickRootDir);
        var (changelog, files) = LoadStaticShell(pinwickRootDir, tkRom);

        // 1. Dynamic EventFlow: CC_HO_Deck.bfevfl (compressed with TOTK zs.zsdic = dict 1)
        var sheets = GroupLeads(leads, dialogue);
        var (deckFlowRaw, deckMsbtBytes, hasAnyDebug) = BuildDeckFlowAndMsbt(leads, sheets, dialogue, enableDebug);
        using (var compressedDeck = tkRom.Zstd.Compress(deckFlowRaw, zsDictionaryId: 1)) {
            files["romfs/Event/EventFlow/CC_HO_Deck.bfevfl"] = compressedDeck.Span.ToArray();
        }
        changelog.ChangelogFiles.Add(new TkChangelogEntry(
            "Event/EventFlow/CC_HO_Deck.bfevfl",
            ChangelogEntryType.Copy,
            TkFileAttributes.HasZsExtension,
            zsDictionaryId: -1));

        // 1b. When Debug is enabled and at least one active lead has debug flags, offer DEBUG directly in Pinwick's first menu.
        //     Works for both embedded PinwickShell.zip and live pinwick/romfs/ copies (PatchGreetingFlowWithDebug only patches
        //     the stock 3-choice greeting template and leaves custom greeting flows untouched).
        if (hasAnyDebug
            && files.TryGetValue("romfs/Event/EventFlow/Npc_CC_HO_Cartographer.bfevfl", out var greetFlowBytes)) {
            files["romfs/Event/EventFlow/Npc_CC_HO_Cartographer.bfevfl"] = PatchGreetingFlowWithDebug(greetFlowBytes, tkRom);
        }

        // 2. Dynamic Mals: start from static shell Mals (ActorMsg/Npc.msbt + Npc_CC_HO_Cartographer.msbt),
        //    apply any live dialogue.json npc_name/greeting overrides, then add Deck + ChallengeMsg
        var baseMalsRel = changelog.MalsFiles.FirstOrDefault() ?? "Mals/USen.Product.sarc";
        var baseMalsKey = $"romfs/{baseMalsRel}";
        var baseMalsSarc = files.TryGetValue(baseMalsKey, out var baseMalsBytes)
            ? Sarc.FromBinary(baseMalsBytes)
            : new Sarc();

        if (dialogue is not null && !string.IsNullOrWhiteSpace(dialogue.NpcName)) {
            var npcMsbt = baseMalsSarc.TryGetValue("ActorMsg/Npc.msbt", out var npcBytes)
                ? Msbt.FromBinary(npcBytes)
                : new Msbt();
            npcMsbt["Npc_CC_HO_Cartographer_Name"] = new MsbtEntry { Text = dialogue.NpcName };
            using var nms = new MemoryStream();
            npcMsbt.WriteBinary(nms);
            baseMalsSarc["ActorMsg/Npc.msbt"] = nms.ToArray();
        }

        if (hasAnyDebug || (dialogue is not null && (dialogue.GreetingPlain.Count > 0 || dialogue.GreetingBoxes.Count > 0))) {
            var greetMsbt = baseMalsSarc.TryGetValue("EventFlowMsg/Npc_CC_HO_Cartographer.msbt", out var greetBytes)
                ? Msbt.FromBinary(greetBytes)
                : new Msbt();
            if (hasAnyDebug) {
                greetMsbt["0103"] = new MsbtEntry { Text = "DEBUG" };
            }
            if (dialogue is not null) {
                foreach (var (k, v) in dialogue.GreetingPlain) {
                    greetMsbt[k] = new MsbtEntry { Text = v };
                }
                foreach (var (k, lines) in dialogue.GreetingBoxes) {
                    greetMsbt[k] = new MsbtEntry { Text = RenderBoxText(lines) };
                }
            }
            using var gms = new MemoryStream();
            greetMsbt.WriteBinary(gms);
            baseMalsSarc["EventFlowMsg/Npc_CC_HO_Cartographer.msbt"] = gms.ToArray();
        }

        baseMalsSarc["EventFlowMsg/CC_HO_Deck.msbt"] = deckMsbtBytes;
        var readyText = dialogue?.JournalReady ?? "Pinwick keeps his field notes by the map\nin the shelter under Lookout Landing.";
        foreach (var lead in leads) {
            var infoMsbt = new Msbt {
                ["Name"] = new MsbtEntry { Text = lead.Title },
                ["Ready"] = new MsbtEntry { Text = readyText },
                ["Lead"] = new MsbtEntry { Text = lead.Journal },
                ["Shelved"] = new MsbtEntry { Text = "Pinwick has drawn a line through this entry\nin his field notes." },
            };
            using var ims = new MemoryStream();
            infoMsbt.WriteBinary(ims);
            baseMalsSarc[$"ChallengeMsg/Info_{Cid(lead.Key)}.msbt"] = ims.ToArray();
        }

        using var malsOut = new MemoryStream();
        baseMalsSarc.Write(malsOut);
        var finalMalsBytes = malsOut.ToArray();

        foreach (var oldMals in changelog.MalsFiles) {
            files.Remove($"romfs/{oldMals}");
        }
        changelog.MalsFiles.Clear();
        foreach (var loc in locales.Distinct(StringComparer.Ordinal)) {
            var malsRel = $"Mals/{loc}.Product.sarc";
            files[$"romfs/{malsRel}"] = finalMalsBytes;
            changelog.MalsFiles.Add(malsRel);
        }

        // 3. Dynamic Challenge RSDB delta
        files["romfs/RSDB/Challenge.Product.rstbl.byml"] = BuildChallengeChangelogByml(leads);
        changelog.ChangelogFiles.Add(new TkChangelogEntry(
            "RSDB/Challenge.Product.rstbl.byml",
            ChangelogEntryType.Changelog,
            TkFileAttributes.HasZsExtension | TkFileAttributes.IsProductFile,
            zsDictionaryId: 1));

        // 4. Dynamic GameDataList delta
        files["romfs/GameData/GameDataList.Product.byml"] = BuildGameDataChangelogByml(leads);
        changelog.ChangelogFiles.Add(new TkChangelogEntry(
            "GameData/GameDataList.Product.byml",
            ChangelogEntryType.Changelog,
            TkFileAttributes.HasZsExtension | TkFileAttributes.IsProductFile,
            zsDictionaryId: 1));

        // 5. Auto-splice silent Pinwick lead rollback (ChallengeStep="Ready") into each enabled quest mod's
        //    EventFlows right after EventTriggerProgressChallengeStep / EventExecuteProgressChallengeStep
        //    for that mod's challenge_id, so Pinwick's lead disappears from the Adventure Log the moment the
        //    real quest starts (zero Resident Actors, zero Completed log clutter).
        SpliceQuestStartRollbacks(leads, files, changelog, tkRom);

        return changelog;
    }

    private static void SpliceQuestStartRollbacks(
        List<CompiledLead> leads,
        Dictionary<string, byte[]> outFiles,
        TkChangelog outChangelog,
        ITkRom tkRom)
    {
        var splicedCanonicals = new Dictionary<string, (BfevFile File, int DictId, TkChangelogEntry OrigEntry)>(StringComparer.OrdinalIgnoreCase);

        foreach (var lead in leads) {
            if (lead.KeepOpen || string.IsNullOrEmpty(lead.ChallengeId) || lead.SourceChangelogs.Count == 0) {
                continue;
            }

            foreach (var srcCl in lead.SourceChangelogs) {
                if (srcCl.Source is null) continue;
                foreach (var entry in srcCl.ChangelogFiles) {
                    if (entry.Type == ChangelogEntryType.Placeholder) continue;
                    if (!entry.Canonical.StartsWith("Event/EventFlow/", StringComparison.OrdinalIgnoreCase)
                        || !entry.Canonical.EndsWith(".bfevfl", StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }
                    if (entry.Canonical.Equals("Event/EventFlow/CC_HO_Deck.bfevfl", StringComparison.OrdinalIgnoreCase)
                        || entry.Canonical.Equals("Event/EventFlow/Npc_CC_HO_Cartographer.bfevfl", StringComparison.OrdinalIgnoreCase)) {
                        continue;
                    }

                    try {
                        BfevFile bfev;
                        int dictId;
                        TkChangelogEntry origEntry;

                        if (splicedCanonicals.TryGetValue(entry.Canonical, out var existing)) {
                            bfev = existing.File;
                            dictId = existing.DictId;
                            origEntry = existing.OrigEntry;
                        }
                        else {
                            byte[]? rawEntryBytes = ReadEntryBytes(srcCl, entry);
                            if (rawEntryBytes is null || rawEntryBytes.Length == 0) continue;

                            byte[] decompressed;
                            if (TkZstd.IsCompressed(rawEntryBytes)) {
                                decompressed = tkRom.Zstd.Decompress(rawEntryBytes, out dictId);
                                if (dictId <= 0) dictId = 1;
                            }
                            else {
                                decompressed = rawEntryBytes;
                                dictId = 1;
                            }

                            // Fast pre-check before full BfevLibrary parse
                            if (!ContainsAscii(decompressed, lead.ChallengeId)) {
                                continue;
                            }

                            bfev = BfevFile.FromBinary(decompressed);
                            origEntry = entry;
                        }

                        if (TrySpliceLeadRollback(bfev, lead.Key, lead.ChallengeId) > 0) {
                            splicedCanonicals[entry.Canonical] = (bfev, dictId, origEntry);
                        }
                    }
                    catch (Exception ex) {
                        TkLog.Instance.LogWarning(
                            ex,
                            "[Pinwick] Could not splice auto-clear rollback into '{Canonical}' for lead '{Lead}'; skipping splice.",
                            entry.Canonical, lead.Key);
                    }
                }
            }
        }

        foreach (var (canonical, (bfev, dictId, origEntry)) in splicedCanonicals) {
            byte[] bin = bfev.ToBinary();
            using var compressed = tkRom.Zstd.Compress(bin, zsDictionaryId: dictId);
            outFiles[$"romfs/{canonical}"] = compressed.Span.ToArray();
            outChangelog.ChangelogFiles.Add(new TkChangelogEntry(
                canonical,
                ChangelogEntryType.Copy,
                origEntry.Attributes | TkFileAttributes.HasZsExtension,
                zsDictionaryId: -1));
        }

        if (splicedCanonicals.Count > 0) {
            TkLog.Instance.LogInformation(
                "[Pinwick] Spliced silent Adventure Log auto-clear into {Count} quest EventFlow(s).",
                splicedCanonicals.Count);
        }
    }

    private static byte[]? ReadEntryBytes(TkChangelog cl, TkChangelogEntry entry)
    {
        if (cl.Source is null) return null;
        IEnumerable<string> paths = entry.Versions.Count == 0
            ? [$"romfs/{entry.Canonical}"]
            : entry.Versions.OrderByDescending(static v => v).Select(v => $"romfs/{entry.Canonical}{v}");

        foreach (var p in paths) {
            if (!cl.Source.Exists(p)) continue;
            using var s = cl.Source.OpenRead(p);
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        return null;
    }

    private static bool ContainsAscii(byte[] haystack, string needle)
    {
        var needleBytes = Encoding.ASCII.GetBytes(needle);
        return haystack.AsSpan().IndexOf(needleBytes) >= 0;
    }

    private static Actor CreateBfevActor(string name, List<string> actions, List<string> queries, int? exceptionalBindType = null)
    {
        var p = new Container();
        p["EventMemberCreateMethod"] = new ContainerItem { Int = 0 };
        if (exceptionalBindType.HasValue) {
            p["ExceptionalBindType"] = new ContainerItem { Int = exceptionalBindType.Value };
        }
        p["IsBindNearestActor"] = new ContainerItem { Bool = false };
        p["IsGrounding"] = new ContainerItem { Bool = false };
        p["IsWorld"] = new ContainerItem { Bool = false };
        p["UseEventAS"] = new ContainerItem { String = "" };
        p["UseEventModelAnime"] = new ContainerItem { String = "" };

        return new Actor {
            Name = name,
            SecondaryName = "",
            ArgumentName = "",
            EntryPointIndex = -1,
            CutNumber = 1,
            Actions = actions,
            Queries = queries,
            Parameters = p
        };
    }

    private static int FindActorIndex(Flowchart fc, string actorName)
    {
        for (int i = 0; i < fc.Actors.Count; i++) {
            if (fc.Actors[i].Name.Equals(actorName, StringComparison.Ordinal)) {
                return i;
            }
        }
        return -1;
    }

    private static int TrySpliceLeadRollback(BfevFile bfev, string leadKey, string challengeId)
    {
        var fc = bfev.Flowchart;
        if (fc is null) return 0;

        int originalCount = fc.Events.Count;
        int spliced = 0;

        for (int i = 0; i < originalCount; i++) {
            if (fc.Events[i] is not ActionEvent actEv) continue;
            if (actEv.ActorIndex < 0 || actEv.ActorIndex >= fc.Actors.Count) continue;
            var actor = fc.Actors[actEv.ActorIndex];
            if (!actor.Name.Equals("ChallengeSystemActor", StringComparison.Ordinal)) continue;
            if (actEv.ActorActionIndex < 0 || actEv.ActorActionIndex >= actor.Actions.Count) continue;
            var actionName = actor.Actions[actEv.ActorActionIndex];
            if (!actionName.Equals("EventTriggerProgressChallengeStep", StringComparison.Ordinal)
                && !actionName.Equals("EventExecuteProgressChallengeStep", StringComparison.Ordinal)) {
                continue;
            }

            if (actEv.Parameters is null
                || !actEv.Parameters.TryGetValue("ChallengeName", out var chItem)
                || !string.Equals(chItem.String, challengeId, StringComparison.Ordinal)) {
                continue;
            }

            int rbIdx = actor.Actions.IndexOf("EventTriggerRollbackChallengeStep");
            if (rbIdx < 0) {
                rbIdx = actor.Actions.Count;
                actor.Actions.Add("EventTriggerRollbackChallengeStep");
            }
            int progIdx = actor.Actions.IndexOf("EventTriggerProgressChallengeStep");
            if (progIdx < 0) {
                progIdx = actor.Actions.Count;
                actor.Actions.Add("EventTriggerProgressChallengeStep");
            }

            int gdActorIdx = FindActorIndex(fc, "GameDataActor");
            if (gdActorIdx < 0) {
                gdActorIdx = fc.Actors.Count;
                fc.Actors.Add(CreateBfevActor("GameDataActor", ["EventTriggerSetGameDataBool"], ["EventQueryIsGameDataBool"]));
            }
            var gdActor = fc.Actors[gdActorIdx];
            int gdSetIdx = gdActor.Actions.IndexOf("EventTriggerSetGameDataBool");
            if (gdSetIdx < 0) { gdSetIdx = gdActor.Actions.Count; gdActor.Actions.Add("EventTriggerSetGameDataBool"); }
            int gdQryIdx = gdActor.Queries.IndexOf("EventQueryIsGameDataBool");
            if (gdQryIdx < 0) { gdQryIdx = gdActor.Queries.Count; gdActor.Queries.Add("EventQueryIsGameDataBool"); }

            int esActorIdx = FindActorIndex(fc, "EventSystemActor");
            if (esActorIdx < 0) {
                esActorIdx = fc.Actors.Count;
                fc.Actors.Add(CreateBfevActor("EventSystemActor", ["EventWait"], []));
            }
            var esActor = fc.Actors[esActorIdx];
            int esWaitIdx = esActor.Actions.IndexOf("EventWait");
            if (esWaitIdx < 0) { esWaitIdx = esActor.Actions.Count; esActor.Actions.Add("EventWait"); }

            short origNext = actEv.NextEventIndex;

            // 1. Silent rollback Shelved -> Ready (ARM64-proven to remove lead cleanly from Active and Completed)
            var rbParams = new Container();
            rbParams["ChallengeName"] = new ContainerItem { String = Cid(leadKey) };
            rbParams["ChallengeStep"] = new ContainerItem { String = "Ready" };
            rbParams["IsIgnoreChallengeProgressUI"] = new ContainerItem { Bool = true };
            rbParams["IsIgnoreCompletedChallenge"] = new ContainerItem { Bool = true };
            short rbEvIdx = (short)fc.Events.Count;
            fc.Events.Add(new ActionEvent($"CC_HO_Clear_{leadKey}_{spliced}") {
                ActorIndex = actEv.ActorIndex,
                ActorActionIndex = (short)rbIdx,
                Parameters = rbParams,
                NextEventIndex = origNext
            });

            // 2. Unset Marked flag -> silent rollback
            var unsetParams = new Container();
            unsetParams["GameDataName"] = new ContainerItem { String = MarkedFlag(leadKey) };
            unsetParams["Index"] = new ContainerItem { Int = -1 };
            unsetParams["Value"] = new ContainerItem { Bool = false };
            short unsetEvIdx = (short)fc.Events.Count;
            fc.Events.Add(new ActionEvent($"CC_HO_Unmark_{leadKey}_{spliced}") {
                ActorIndex = (short)gdActorIdx,
                ActorActionIndex = (short)gdSetIdx,
                Parameters = unsetParams,
                NextEventIndex = rbEvIdx
            });

            // 3. Short 5-frame wait so the Challenge manager commits Shelved and enqueues its side toast before rollback
            var postWaitParams = new Container();
            postWaitParams["Frames"] = new ContainerItem { Int = 5 };
            postWaitParams["IsWaitEnd"] = new ContainerItem { Bool = true };
            short postWaitEvIdx = (short)fc.Events.Count;
            fc.Events.Add(new ActionEvent($"CC_HO_PostWait_{leadKey}_{spliced}") {
                ActorIndex = (short)esActorIdx,
                ActorActionIndex = (short)esWaitIdx,
                Parameters = postWaitParams,
                NextEventIndex = unsetEvIdx
            });

            // 4. Advance Lead -> Shelved (intermediate step: shows compact side-of-screen Updated toast after
            //    the primary quest's Start banner in TOTK's sequential HUD queue, never entering Complete)
            var shelveParams = new Container();
            shelveParams["ChallengeName"] = new ContainerItem { String = Cid(leadKey) };
            shelveParams["StepName"] = new ContainerItem { String = "Shelved" };
            shelveParams["IsIgnoreChallengeProgressUI"] = new ContainerItem { Bool = false };
            shelveParams["IsIgnoreCompletedChallenge"] = new ContainerItem { Bool = true };
            short shelveEvIdx = (short)fc.Events.Count;
            fc.Events.Add(new ActionEvent($"CC_HO_UpdateBanner_{leadKey}_{spliced}") {
                ActorIndex = actEv.ActorIndex,
                ActorActionIndex = (short)progIdx,
                Parameters = shelveParams,
                NextEventIndex = postWaitEvIdx
            });

            // 5. Short 10-frame wait so the primary quest's Start banner enters the HUD queue ahead of Pinwick's side toast
            var preWaitParams = new Container();
            preWaitParams["Frames"] = new ContainerItem { Int = 10 };
            preWaitParams["IsWaitEnd"] = new ContainerItem { Bool = true };
            short preWaitEvIdx = (short)fc.Events.Count;
            fc.Events.Add(new ActionEvent($"CC_HO_PreWait_{leadKey}_{spliced}") {
                ActorIndex = (short)esActorIdx,
                ActorActionIndex = (short)esWaitIdx,
                Parameters = preWaitParams,
                NextEventIndex = shelveEvIdx
            });

            // 6. Gate side toast on MarkedFlag == True so players who found the quest without Pinwick get no stray toast
            var qryParams = new Container();
            qryParams["GameDataName"] = new ContainerItem { String = MarkedFlag(leadKey) };
            qryParams["Index"] = new ContainerItem { Int = -1 };
            short qryEvIdx = (short)fc.Events.Count;
            var swEv = new SwitchEvent($"CC_HO_WasMarked_{leadKey}_{spliced}") {
                ActorIndex = (short)gdActorIdx,
                ActorQueryIndex = (short)gdQryIdx,
                Parameters = qryParams
            };
            swEv.SwitchCases.Add(new SwitchEvent.SwitchCase(0, (ushort)preWaitEvIdx)); // True -> preWait -> Shelved side toast -> postWait -> unmark -> Ready
            swEv.SwitchCases.Add(new SwitchEvent.SwitchCase(1, (ushort)rbEvIdx));      // False -> silent rollback only
            fc.Events.Add(swEv);

            actEv.NextEventIndex = qryEvIdx;
            spliced++;
        }

        return spliced;
    }

    public static uint MurmurHash3_32(string text, uint seed = 0)
    {
        var data = Encoding.UTF8.GetBytes(text);
        const uint c1 = 0xcc9e2d51;
        const uint c2 = 0x1b873593;
        int len = data.Length;
        int nblocks = len / 4;
        uint h1 = seed;

        for (int i = 0; i < nblocks; i++) {
            int offset = i * 4;
            uint k1 = (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));
            k1 *= c1;
            k1 = (k1 << 15) | (k1 >> 17);
            k1 *= c2;
            h1 ^= k1;
            h1 = (h1 << 13) | (h1 >> 19);
            h1 = h1 * 5 + 0xe6546b64;
        }

        uint tail = 0;
        int rem = len & 3;
        int tailStart = nblocks * 4;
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

    private sealed class MemorySystemSource(Dictionary<string, byte[]> files) : ITkSystemSource
    {
        private static string Normalize(string path) => path.Replace('\\', '/').TrimStart('/');

        public Stream OpenRead(string path)
        {
            var key = Normalize(path);
            if (!files.TryGetValue(key, out var data)) {
                throw new FileNotFoundException($"Pinwick in-memory file not found: '{key}'");
            }
            return new MemoryStream(data, writable: false);
        }

        public bool Exists(string path) => files.ContainsKey(Normalize(path));

        public ITkSystemSource GetRelative(string _) => this;
    }
}
