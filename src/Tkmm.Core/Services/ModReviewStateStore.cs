using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using TkSharp.Core;
using TkSharp.Core.Models;

namespace Tkmm.Core.Services;

public enum ModReviewStage
{
    Unplayed,
    Started,
    Played
}

public sealed record OptionDotStatus(
    Ulid OptionId,
    bool HasDot,
    bool IsStarted,
    bool IsChecked,
    string TooltipText);

public sealed record ModDotStatus(
    Ulid ModId,
    bool HasDot,
    bool IsStartedOnly,
    bool IsActive,
    int UnplayedCheckedOptionCount,
    int StartedCheckedOptionCount,
    bool IsRootUnplayed,
    bool IsRootStarted,
    string TooltipText);

public sealed class ReviewRunItemData
{
    public string ModId { get; set; } = string.Empty;
    public string? OptionId { get; set; }
    public string ModName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string VersionDisplay { get; set; } = string.Empty;
    public bool IsNewThisRun { get; set; }
}

public sealed class ActiveReviewRunData
{
    public bool IsOpen { get; set; }
    public DateTime MergedAtUtc { get; set; }
    public string ProfileName { get; set; } = string.Empty;
    public List<ReviewRunItemData> Items { get; set; } = [];
}

public sealed class ModReviewStateData
{
    public Dictionary<string, string> PlayedModVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> PlayedOptionVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> StartedModVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> StartedOptionVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ProvenWarningModVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ProvenWarningOptionVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> PlayedPinwickLeads { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public ActiveReviewRunData? ActiveReviewRun { get; set; }
}

[JsonSerializable(typeof(ModReviewStateData))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class ModReviewStateJsonContext : JsonSerializerContext;

/// <summary>
/// Persists manual, version-tied "seen/played" dot state and "proven working" warning sign-offs
/// in .data2/mod-review-state.json without touching TkSharp's state.db or merge dirty state.
/// Both marks stay cleared until the mod or submodule's visible version string changes.
/// </summary>
public sealed partial class ModReviewStateStore
{
    private static readonly Lock SyncLock = new();
    private static ModReviewStateStore? _shared;

    private readonly string _filePath;
    private ModReviewStateData _data;

    [GeneratedRegex(@"\((v\d+(?:\.\d+)*[a-z]?)\)|\b(v\d+(?:\.\d+)*[a-z]?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex OptionVersionRegex();

    [GeneratedRegex(@"^\s*\[[^\]]+\]\s*")]
    private static partial Regex LeadingSlotTagRegex();

    [GeneratedRegex(@"\s*(?:\[parked\s+(?:good|broken)\]|\(parked\s+(?:good|broken)\))\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingParkedTagRegex();

    public static ModReviewStateStore Shared => _shared ??= new ModReviewStateStore(
        Path.Combine(TKMM.BaseDirectory, ".data2", "mod-review-state.json"));

    public ModReviewStateStore(string filePath)
    {
        _filePath = filePath;
        _data = Load(filePath);
    }

    public static string NormalizeVersionKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) {
            return "unnamed";
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V')) {
            trimmed = trimmed[1..].Trim();
        }

        return trimmed.Length > 0 ? trimmed.ToLowerInvariant() : "unnamed";
    }

    public static string FormatVersionDisplay(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) {
            return "this version";
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V')) {
            trimmed = trimmed[1..].Trim();
        }

        return trimmed.Length > 0 ? $"v{trimmed}" : "this version";
    }

    public static string? ExtractOptionVersionTag(string? optionName)
    {
        if (string.IsNullOrWhiteSpace(optionName)) {
            return null;
        }

        Match? last = null;
        foreach (Match m in OptionVersionRegex().Matches(optionName)) {
            last = m;
        }

        if (last is null) {
            return null;
        }

        var val = last.Groups[1].Success ? last.Groups[1].Value : last.Groups[2].Value;
        return string.IsNullOrWhiteSpace(val) ? null : val.Trim();
    }

    public static string GetModVersionKey(TkMod mod) => NormalizeVersionKey(mod.Version);

    public static string GetModVersionDisplay(TkMod mod) => FormatVersionDisplay(mod.Version);

    public static string GetOptionVersionKey(TkMod mod, TkModOption option)
    {
        var tag = ExtractOptionVersionTag(option.Name);
        return tag is not null ? NormalizeVersionKey(tag) : GetModVersionKey(mod);
    }

    public static string GetOptionVersionKeyFromName(TkMod mod, string? optionName)
    {
        var tag = ExtractOptionVersionTag(optionName);
        return tag is not null ? NormalizeVersionKey(tag) : GetModVersionKey(mod);
    }

    public static string GetOptionVersionDisplay(TkMod mod, TkModOption option)
    {
        var tag = ExtractOptionVersionTag(option.Name);
        return tag is not null ? FormatVersionDisplay(tag) : GetModVersionDisplay(mod);
    }

    public static string CleanOptionDisplayName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) {
            return string.Empty;
        }

        var s = LeadingSlotTagRegex().Replace(name.Trim(), string.Empty);
        s = TrailingParkedTagRegex().Replace(s, string.Empty);
        return s.Trim();
    }

    public static bool HasRootPayload(TkMod mod)
    {
        if (mod.OptionGroups.Count == 0) {
            return true;
        }

        if (mod.Changelog is not { } cl) {
            return false;
        }

        return cl.ChangelogFiles.Count > 0
            || cl.MalsFiles.Count > 0
            || cl.ExeFiles.Count > 0
            || cl.SubSdkFiles.Count > 0
            || cl.PatchFiles.Count > 0
            || cl.CheatFiles.Count > 0;
    }

    public bool IsModPlayed(TkMod mod)
    {
        var key = mod.Id.ToString();
        var ver = GetModVersionKey(mod);
        lock (SyncLock) {
            return _data.PlayedModVersions.TryGetValue(key, out var saved)
                && string.Equals(saved, ver, StringComparison.OrdinalIgnoreCase);
        }
    }

    public bool IsOptionPlayed(TkMod mod, TkModOption option)
    {
        var key = option.Id.ToString();
        var ver = GetOptionVersionKey(mod, option);
        lock (SyncLock) {
            return _data.PlayedOptionVersions.TryGetValue(key, out var saved)
                && string.Equals(saved, ver, StringComparison.OrdinalIgnoreCase);
        }
    }

    public bool IsModStarted(TkMod mod)
    {
        var key = mod.Id.ToString();
        var ver = GetModVersionKey(mod);
        lock (SyncLock) {
            if (_data.PlayedModVersions.TryGetValue(key, out var playedVer)
                && string.Equals(playedVer, ver, StringComparison.OrdinalIgnoreCase)) {
                return false;
            }

            return _data.StartedModVersions.TryGetValue(key, out var saved)
                && string.Equals(saved, ver, StringComparison.OrdinalIgnoreCase);
        }
    }

    public bool IsOptionStarted(TkMod mod, TkModOption option)
    {
        var key = option.Id.ToString();
        var ver = GetOptionVersionKey(mod, option);
        lock (SyncLock) {
            if (_data.PlayedOptionVersions.TryGetValue(key, out var playedVer)
                && string.Equals(playedVer, ver, StringComparison.OrdinalIgnoreCase)) {
                return false;
            }

            return _data.StartedOptionVersions.TryGetValue(key, out var saved)
                && string.Equals(saved, ver, StringComparison.OrdinalIgnoreCase);
        }
    }

    public ModReviewStage GetModStage(TkMod mod)
        => IsModPlayed(mod)
            ? ModReviewStage.Played
            : IsModStarted(mod) ? ModReviewStage.Started : ModReviewStage.Unplayed;

    public ModReviewStage GetOptionStage(TkMod mod, TkModOption option)
        => IsOptionPlayed(mod, option)
            ? ModReviewStage.Played
            : IsOptionStarted(mod, option) ? ModReviewStage.Started : ModReviewStage.Unplayed;

    public void SetModPlayed(TkMod mod, bool played)
    {
        var key = mod.Id.ToString();
        var ver = GetModVersionKey(mod);
        lock (SyncLock) {
            if (played) {
                _data.PlayedModVersions[key] = ver;
                _data.StartedModVersions.Remove(key);
                RecordPlayedPinwickLeadsUnsafe(mod, option: null);
            }
            else {
                _data.PlayedModVersions.Remove(key);
                _data.StartedModVersions.Remove(key);
                ClearPlayedPinwickLeadsUnsafe(mod.Id, optionId: null);
            }
            SaveUnsafe();
        }
    }

    public void SetOptionPlayed(TkMod mod, TkModOption option, bool played)
    {
        var key = option.Id.ToString();
        var ver = GetOptionVersionKey(mod, option);
        lock (SyncLock) {
            if (played) {
                _data.PlayedOptionVersions[key] = ver;
                _data.StartedOptionVersions.Remove(key);
                RecordPlayedPinwickLeadsUnsafe(mod, option);
            }
            else {
                _data.PlayedOptionVersions.Remove(key);
                _data.StartedOptionVersions.Remove(key);
                ClearPlayedPinwickLeadsUnsafe(mod.Id, option.Id);
            }
            SaveUnsafe();
        }
    }

    public void SetModStarted(TkMod mod, bool started)
    {
        var key = mod.Id.ToString();
        var ver = GetModVersionKey(mod);
        lock (SyncLock) {
            if (started) {
                bool wasCurrentPlayed = _data.PlayedModVersions.TryGetValue(key, out var prevVer)
                    && string.Equals(prevVer, ver, StringComparison.OrdinalIgnoreCase);
                _data.StartedModVersions[key] = ver;
                _data.PlayedModVersions.Remove(key);
                if (wasCurrentPlayed) {
                    ClearPlayedPinwickLeadsUnsafe(mod.Id, optionId: null);
                }
            }
            else {
                _data.StartedModVersions.Remove(key);
            }
            SaveUnsafe();
        }
    }

    public void SetOptionStarted(TkMod mod, TkModOption option, bool started)
    {
        var key = option.Id.ToString();
        var ver = GetOptionVersionKey(mod, option);
        lock (SyncLock) {
            if (started) {
                bool wasCurrentPlayed = _data.PlayedOptionVersions.TryGetValue(key, out var prevVer)
                    && string.Equals(prevVer, ver, StringComparison.OrdinalIgnoreCase);
                _data.StartedOptionVersions[key] = ver;
                _data.PlayedOptionVersions.Remove(key);
                if (wasCurrentPlayed) {
                    ClearPlayedPinwickLeadsUnsafe(mod.Id, option.Id);
                }
            }
            else {
                _data.StartedOptionVersions.Remove(key);
            }
            SaveUnsafe();
        }
    }

    public void SetModAndCheckedOptionsPlayed(TkProfileMod profileMod, bool played)
    {
        var mod = profileMod.Mod;
        var modKey = mod.Id.ToString();
        var modVer = GetModVersionKey(mod);

        lock (SyncLock) {
            if (played) {
                _data.PlayedModVersions[modKey] = modVer;
                _data.StartedModVersions.Remove(modKey);
                RecordPlayedPinwickLeadsUnsafe(mod, option: null);
                foreach (var opt in EnumerateSelectedOptions(profileMod)) {
                    var optKey = opt.Id.ToString();
                    _data.PlayedOptionVersions[optKey] = GetOptionVersionKey(mod, opt);
                    _data.StartedOptionVersions.Remove(optKey);
                    RecordPlayedPinwickLeadsUnsafe(mod, opt);
                }
            }
            else {
                _data.PlayedModVersions.Remove(modKey);
                _data.StartedModVersions.Remove(modKey);
                ClearPlayedPinwickLeadsUnsafe(mod.Id, optionId: null);
                var selected = EnumerateSelectedOptions(profileMod).ToList();
                if (selected.Count > 0) {
                    foreach (var opt in selected) {
                        var optKey = opt.Id.ToString();
                        _data.PlayedOptionVersions.Remove(optKey);
                        _data.StartedOptionVersions.Remove(optKey);
                        ClearPlayedPinwickLeadsUnsafe(mod.Id, opt.Id);
                    }
                }
                else {
                    foreach (var group in mod.OptionGroups) {
                        foreach (var opt in group.Options) {
                            var optKey = opt.Id.ToString();
                            _data.PlayedOptionVersions.Remove(optKey);
                            _data.StartedOptionVersions.Remove(optKey);
                            ClearPlayedPinwickLeadsUnsafe(mod.Id, opt.Id);
                        }
                    }
                }
            }

            SaveUnsafe();
        }
    }

    public void SetModAndCheckedOptionsStarted(TkProfileMod profileMod, bool started)
    {
        var mod = profileMod.Mod;
        var modKey = mod.Id.ToString();
        var modVer = GetModVersionKey(mod);

        lock (SyncLock) {
            var selected = EnumerateSelectedOptions(profileMod).ToList();
            if (started) {
                if (HasRootPayload(mod)) {
                    bool wasCurrentModPlayed = _data.PlayedModVersions.TryGetValue(modKey, out var prevModVer)
                        && string.Equals(prevModVer, modVer, StringComparison.OrdinalIgnoreCase);
                    _data.StartedModVersions[modKey] = modVer;
                    _data.PlayedModVersions.Remove(modKey);
                    if (wasCurrentModPlayed) {
                        ClearPlayedPinwickLeadsUnsafe(mod.Id, optionId: null);
                    }
                }

                foreach (var opt in selected) {
                    var optKey = opt.Id.ToString();
                    var optVer = GetOptionVersionKey(mod, opt);
                    bool wasCurrentOptPlayed = _data.PlayedOptionVersions.TryGetValue(optKey, out var prevOptVer)
                        && string.Equals(prevOptVer, optVer, StringComparison.OrdinalIgnoreCase);
                    _data.StartedOptionVersions[optKey] = optVer;
                    _data.PlayedOptionVersions.Remove(optKey);
                    if (wasCurrentOptPlayed) {
                        ClearPlayedPinwickLeadsUnsafe(mod.Id, opt.Id);
                    }
                }
            }
            else {
                _data.StartedModVersions.Remove(modKey);
                foreach (var opt in selected) {
                    _data.StartedOptionVersions.Remove(opt.Id.ToString());
                }
            }

            SaveUnsafe();
        }
    }

    public static string GetPinwickLeadKey(Ulid modId, Ulid? optionId, string leadId)
        => $"{modId}|{(optionId.HasValue ? optionId.Value.ToString() : "root")}|{leadId}";

    /// <summary>
    /// Resolves whether a specific Pinwick lead should appear in Pinwick's "latest reports"
    /// or "older leads" bucket. Tracks freshness per lead fingerprint so updating one part of a
    /// mod/option does not pull already-signed-off sibling leads back to the top, while cleanly
    /// seeding already-played mods/options on first upgrade so existing seen leads do not flood.
    /// </summary>
    public bool ResolvePinwickLeadIsFresh(
        TkMod mod,
        TkModOption? option,
        string leadId,
        string leadFingerprint,
        bool parentPlayed,
        out bool stateChanged)
    {
        var key = GetPinwickLeadKey(mod.Id, option?.Id, leadId);
        lock (SyncLock) {
            if (_data.PlayedPinwickLeads.TryGetValue(key, out var savedFp)) {
                if (string.Equals(savedFp, leadFingerprint, StringComparison.OrdinalIgnoreCase)) {
                    stateChanged = false;
                    return false;
                }

                if (parentPlayed) {
                    _data.PlayedPinwickLeads[key] = leadFingerprint;
                    stateChanged = true;
                    return false;
                }

                stateChanged = false;
                return true;
            }

            if (parentPlayed) {
                // One-time migration for already-played mods/options: seed current lead fingerprint
                // silently so upgrading to per-lead tracking does not flood older leads back as new.
                _data.PlayedPinwickLeads[key] = leadFingerprint;
                stateChanged = true;
                return false;
            }

            stateChanged = false;
            return true;
        }
    }

    public void SaveIfDirty(bool dirty)
    {
        if (!dirty) {
            return;
        }

        lock (SyncLock) {
            SaveUnsafe();
        }
    }

    private void RecordPlayedPinwickLeadsUnsafe(TkMod mod, TkModOption? option)
    {
        var cl = option is not null ? option.Changelog : mod.Changelog;
        var leads = Providers.PinwickMergeProvider.CollectLeadFingerprints(cl);
        foreach (var (leadId, fp) in leads) {
            _data.PlayedPinwickLeads[GetPinwickLeadKey(mod.Id, option?.Id, leadId)] = fp;
        }
    }

    private void ClearPlayedPinwickLeadsUnsafe(Ulid modId, Ulid? optionId)
    {
        var prefix = $"{modId}|{(optionId.HasValue ? optionId.Value.ToString() : "root")}|";
        List<string>? toRemove = null;
        foreach (var k in _data.PlayedPinwickLeads.Keys) {
            if (k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
                toRemove ??= [];
                toRemove.Add(k);
            }
        }
        if (toRemove is not null) {
            foreach (var k in toRemove) {
                _data.PlayedPinwickLeads.Remove(k);
            }
        }
    }

    public bool IsModWarningProven(TkMod mod)
    {
        var key = mod.Id.ToString();
        var ver = GetModVersionKey(mod);
        lock (SyncLock) {
            return _data.ProvenWarningModVersions.TryGetValue(key, out var saved)
                && string.Equals(saved, ver, StringComparison.OrdinalIgnoreCase);
        }
    }

    public bool IsOptionWarningProven(TkMod mod, TkModOption option)
    {
        var key = option.Id.ToString();
        var ver = GetOptionVersionKey(mod, option);
        lock (SyncLock) {
            return _data.ProvenWarningOptionVersions.TryGetValue(key, out var saved)
                && string.Equals(saved, ver, StringComparison.OrdinalIgnoreCase);
        }
    }

    public void SetModWarningProven(TkMod mod, bool proven)
    {
        var key = mod.Id.ToString();
        var ver = GetModVersionKey(mod);
        lock (SyncLock) {
            if (proven) {
                _data.ProvenWarningModVersions[key] = ver;
            }
            else {
                _data.ProvenWarningModVersions.Remove(key);
            }
            SaveUnsafe();
        }
    }

    public void SetOptionWarningProven(TkMod mod, TkModOption option, bool proven)
    {
        var key = option.Id.ToString();
        var ver = GetOptionVersionKey(mod, option);
        lock (SyncLock) {
            if (proven) {
                _data.ProvenWarningOptionVersions[key] = ver;
            }
            else {
                _data.ProvenWarningOptionVersions.Remove(key);
            }
            SaveUnsafe();
        }
    }

    public void SetModAndCheckedWarningsProven(TkProfileMod profileMod, bool proven)
    {
        var mod = profileMod.Mod;
        var modKey = mod.Id.ToString();
        var modVer = GetModVersionKey(mod);

        lock (SyncLock) {
            if (proven) {
                if (ModWarningService.ExtractWarnings(mod.Description).Count > 0) {
                    _data.ProvenWarningModVersions[modKey] = modVer;
                }

                foreach (var opt in EnumerateSelectedOptions(profileMod)) {
                    if (ModWarningService.ExtractWarnings(opt.Description).Count > 0) {
                        _data.ProvenWarningOptionVersions[opt.Id.ToString()] = GetOptionVersionKey(mod, opt);
                    }
                }
            }
            else {
                _data.ProvenWarningModVersions.Remove(modKey);
                foreach (var group in mod.OptionGroups) {
                    foreach (var opt in group.Options) {
                        _data.ProvenWarningOptionVersions.Remove(opt.Id.ToString());
                    }
                }
            }

            SaveUnsafe();
        }
    }

    public bool HasAnyProvenWarning(TkProfileMod profileMod)
    {
        var mod = profileMod.Mod;
        if (ModWarningService.ExtractWarnings(mod.Description).Count > 0 && IsModWarningProven(mod)) {
            return true;
        }

        foreach (var group in mod.OptionGroups) {
            foreach (var opt in group.Options) {
                if (ModWarningService.ExtractWarnings(opt.Description).Count > 0 && IsOptionWarningProven(mod, opt)) {
                    return true;
                }
            }
        }

        return false;
    }

    public bool HasProvenWarning(TkMod mod, TkModOption option)
        => ModWarningService.ExtractWarnings(option.Description).Count > 0 && IsOptionWarningProven(mod, option);

    public IReadOnlyList<TkModOption> GetUnplayedCheckedOptions(TkProfileMod profileMod)
    {
        List<TkModOption> result = [];
        var mod = profileMod.Mod;
        foreach (var opt in EnumerateSelectedOptions(profileMod)) {
            if (!IsOptionPlayed(mod, opt)) {
                result.Add(opt);
            }
        }
        return result;
    }

    public OptionDotStatus GetOptionDotStatus(TkProfileMod? profileMod, TkModOption option)
    {
        if (profileMod is null) {
            return new OptionDotStatus(option.Id, HasDot: false, IsStarted: false, IsChecked: false, string.Empty);
        }

        bool isChecked = IsOptionSelected(profileMod, option);
        var stage = GetOptionStage(profileMod.Mod, option);
        if (stage == ModReviewStage.Played) {
            return new OptionDotStatus(option.Id, HasDot: false, IsStarted: false, IsChecked: isChecked, string.Empty);
        }

        bool isStarted = stage == ModReviewStage.Started;
        var ver = GetOptionVersionDisplay(profileMod.Mod, option);
        var notes = ModReleaseNotesService.ExtractNewInThisVersion(option.Description);
        var offSuffix = isChecked ? string.Empty : " (off)";

        string tooltip;
        if (isStarted) {
            tooltip = !string.IsNullOrWhiteSpace(notes)
                ? $"Started ({ver}{offSuffix}):\n{notes}\nClick dot to mark seen"
                : $"Started ({ver}{offSuffix})\nClick dot to mark seen";
        }
        else {
            tooltip = !string.IsNullOrWhiteSpace(notes)
                ? $"New in {ver}{offSuffix}:\n{notes}\nClick dot to mark seen"
                : $"Unplayed ({ver}{offSuffix})\nClick dot to mark seen";
        }

        return new OptionDotStatus(option.Id, HasDot: true, IsStarted: isStarted, IsChecked: isChecked, tooltip);
    }

    public ModDotStatus GetModDotStatus(TkProfileMod profileMod)
    {
        var mod = profileMod.Mod;
        var notPlayedChecked = GetUnplayedCheckedOptions(profileMod);
        int pureUnplayedCount = 0;
        int startedCount = 0;
        foreach (var opt in notPlayedChecked) {
            if (IsOptionStarted(mod, opt)) {
                startedCount++;
            }
            else {
                pureUnplayedCount++;
            }
        }

        bool hasRoot = HasRootPayload(mod);
        var rootStage = hasRoot ? GetModStage(mod) : ModReviewStage.Played;
        bool rootUnplayed = hasRoot && rootStage == ModReviewStage.Unplayed;
        bool rootStarted = hasRoot && rootStage == ModReviewStage.Started;
        bool hasDot = notPlayedChecked.Count > 0 || rootUnplayed || rootStarted;

        if (!hasDot) {
            return new ModDotStatus(
                mod.Id,
                HasDot: false,
                IsStartedOnly: false,
                IsActive: profileMod.IsEnabled,
                UnplayedCheckedOptionCount: 0,
                StartedCheckedOptionCount: 0,
                IsRootUnplayed: false,
                IsRootStarted: false,
                TooltipText: string.Empty);
        }

        bool isStartedOnly = pureUnplayedCount == 0 && !rootUnplayed && (startedCount > 0 || rootStarted);

        var sb = new StringBuilder();
        var ver = GetModVersionDisplay(mod);
        var modNotes = ModReleaseNotesService.ExtractNewInThisVersion(mod.Description);

        if (notPlayedChecked.Count > 0) {
            sb.Append(isStartedOnly ? "Started in " : "New in ").Append(mod.Name).Append(':');
            int shown = 0;
            foreach (var opt in notPlayedChecked) {
                if (shown >= 6) {
                    sb.Append('\n').Append($"• +{notPlayedChecked.Count - shown} more");
                    break;
                }
                shown++;
                var label = CleanOptionDisplayName(opt.Name);
                var optStarted = IsOptionStarted(mod, opt);
                var optNotes = SummarizeFirstLine(ModReleaseNotesService.ExtractNewInThisVersion(opt.Description));
                sb.Append('\n').Append("• ").Append(label);
                if (optStarted && !isStartedOnly) {
                    sb.Append(" (started)");
                }
                if (!string.IsNullOrEmpty(optNotes)) {
                    sb.Append(": ").Append(optNotes);
                }
            }

            if ((rootUnplayed || rootStarted) && !string.IsNullOrWhiteSpace(modNotes) && hasRoot && mod.OptionGroups.Count > 0) {
                var rootFirst = SummarizeFirstLine(modNotes);
                if (!string.IsNullOrEmpty(rootFirst)) {
                    var rootTag = rootStarted && !isStartedOnly ? " (started)" : string.Empty;
                    sb.Append('\n').Append("• Base (").Append(ver).Append(')').Append(rootTag).Append(": ").Append(rootFirst);
                }
            }
        }
        else {
            if (isStartedOnly) {
                if (!string.IsNullOrWhiteSpace(modNotes)) {
                    sb.Append("Started (").Append(ver).Append("):\n").Append(modNotes);
                }
                else {
                    sb.Append("Started (").Append(ver).Append(')');
                }
            }
            else if (!string.IsNullOrWhiteSpace(modNotes)) {
                sb.Append("New in ").Append(ver).Append(":\n").Append(modNotes);
            }
            else {
                sb.Append("Unplayed (").Append(ver).Append(')');
            }
        }

        if (!profileMod.IsEnabled) {
            sb.Append("\n(mod unchecked)");
        }

        sb.Append("\nClick dot to mark seen");
        return new ModDotStatus(
            mod.Id,
            HasDot: true,
            IsStartedOnly: isStartedOnly,
            IsActive: profileMod.IsEnabled,
            UnplayedCheckedOptionCount: pureUnplayedCount,
            StartedCheckedOptionCount: startedCount,
            IsRootUnplayed: rootUnplayed,
            IsRootStarted: rootStarted,
            TooltipText: sb.ToString());
    }

    public bool IsModUnplayedForPinwick(TkProfileMod profileMod)
        => GetModDotStatus(profileMod).HasDot;

    public bool CanMarkModStarted(TkProfileMod profileMod)
    {
        var mod = profileMod.Mod;
        var selected = EnumerateSelectedOptions(profileMod).ToList();
        bool hasRoot = HasRootPayload(mod);
        if (!hasRoot && selected.Count == 0) {
            return false;
        }

        if (hasRoot && !IsModStarted(mod)) {
            return true;
        }

        foreach (var opt in selected) {
            if (!IsOptionStarted(mod, opt)) {
                return true;
            }
        }

        return false;
    }

    public bool CanMarkModNew(TkProfileMod profileMod)
    {
        var mod = profileMod.Mod;
        var selected = EnumerateSelectedOptions(profileMod).ToList();
        if (HasRootPayload(mod) && GetModStage(mod) != ModReviewStage.Unplayed) {
            return true;
        }

        foreach (var opt in selected) {
            if (GetOptionStage(mod, opt) != ModReviewStage.Unplayed) {
                return true;
            }
        }

        return false;
    }

    public bool HasAnyModReviewMenuItem(TkProfileMod profileMod)
        => GetModDotStatus(profileMod).HasDot
           || CanMarkModStarted(profileMod)
           || CanMarkModNew(profileMod)
           || HasAnyProvenWarning(profileMod);

    public bool IsReviewScreenOpen {
        get {
            lock (SyncLock) {
                return _data.ActiveReviewRun is { IsOpen: true, Items.Count: > 0 };
            }
        }
    }

    public bool HasActiveReviewRun {
        get {
            lock (SyncLock) {
                return _data.ActiveReviewRun is { Items.Count: > 0 };
            }
        }
    }

    public ActiveReviewRunData? GetActiveReviewRunSnapshot()
    {
        lock (SyncLock) {
            if (_data.ActiveReviewRun is not { } run) {
                return null;
            }

            return new ActiveReviewRunData {
                IsOpen = run.IsOpen,
                MergedAtUtc = run.MergedAtUtc,
                ProfileName = run.ProfileName,
                Items = run.Items.Select(static i => new ReviewRunItemData {
                    ModId = i.ModId,
                    OptionId = i.OptionId,
                    ModName = i.ModName,
                    DisplayName = i.DisplayName,
                    VersionDisplay = i.VersionDisplay,
                    IsNewThisRun = i.IsNewThisRun
                }).ToList()
            };
        }
    }

    public void RecordMergedReviewRun(TkProfile profile, MergeRunDiffSummary diff, bool autoOpen)
    {
        var optimizerId = TkOptimizerService.GetStaticId();
        var items = new List<ReviewRunItemData>();
        bool hasAnyUnplayed = false;

        foreach (var pm in profile.Mods) {
            if (!pm.IsEnabled || pm.Mod.Id == optimizerId) {
                continue;
            }

            var mod = pm.Mod;
            var modKey = mod.Id.ToString();
            var selectedOpts = EnumerateSelectedOptions(pm).ToList();

            foreach (var opt in selectedOpts) {
                var optKey = opt.Id.ToString();
                bool isNew = !diff.HadPreviousMerge || diff.NewOrChangedOptionIds.Contains(optKey);
                var cleanName = CleanOptionDisplayName(opt.Name);
                var verDisp = GetOptionVersionDisplay(mod, opt);
                // Strip duplicate trailing "(vX)" from display name if it matches verDisp
                if (!string.IsNullOrWhiteSpace(verDisp)
                    && cleanName.EndsWith($"({verDisp})", StringComparison.OrdinalIgnoreCase)) {
                    cleanName = cleanName[..^($"({verDisp})".Length)].Trim();
                }

                items.Add(new ReviewRunItemData {
                    ModId = modKey,
                    OptionId = optKey,
                    ModName = (mod.Name ?? string.Empty).Trim(),
                    DisplayName = string.IsNullOrWhiteSpace(cleanName) ? (opt.Name ?? string.Empty).Trim() : cleanName,
                    VersionDisplay = verDisp,
                    IsNewThisRun = isNew
                });

                if (!IsOptionPlayed(mod, opt)) {
                    hasAnyUnplayed = true;
                }
            }

            if (HasRootPayload(mod)) {
                bool isNew = !diff.HadPreviousMerge || diff.NewOrChangedModIds.Contains(modKey);
                items.Add(new ReviewRunItemData {
                    ModId = modKey,
                    OptionId = null,
                    ModName = (mod.Name ?? string.Empty).Trim(),
                    DisplayName = (mod.Name ?? string.Empty).Trim(),
                    VersionDisplay = GetModVersionDisplay(mod),
                    IsNewThisRun = isNew
                });

                if (!IsModPlayed(mod)) {
                    hasAnyUnplayed = true;
                }
            }
        }

        lock (SyncLock) {
            _data.ActiveReviewRun = new ActiveReviewRunData {
                IsOpen = autoOpen && hasAnyUnplayed,
                MergedAtUtc = diff.MergedAtUtc,
                ProfileName = (profile.Name ?? string.Empty).Trim(),
                Items = items
            };
            SaveUnsafe();
        }
    }

    public void SetReviewScreenOpen(bool isOpen)
    {
        lock (SyncLock) {
            if (_data.ActiveReviewRun is null) {
                return;
            }
            if (_data.ActiveReviewRun.IsOpen == isOpen) {
                return;
            }
            _data.ActiveReviewRun.IsOpen = isOpen;
            SaveUnsafe();
        }
    }

    public static (string Summary, string FullTooltip) BuildCheckSummary(string? description)
    {
        var releaseNotes = ModReleaseNotesService.ExtractNewInThisVersion(description);
        if (!string.IsNullOrWhiteSpace(releaseNotes)) {
            return (SummarizeFirstLine(releaseNotes), releaseNotes);
        }

        var stripped = ModWarningService.StripWarningAndSourceBoilerplate(description);
        if (string.IsNullOrWhiteSpace(stripped)) {
            return (string.Empty, string.Empty);
        }

        // Remove invisible HTML comments like <!-- note: slug -->
        stripped = Regex.Replace(stripped, @"<!--.*?-->", string.Empty, RegexOptions.Singleline).Trim();
        var first = SummarizeFirstLine(stripped);
        return (first, stripped);
    }

    private static string SummarizeFirstLine(string? notes)
    {
        if (string.IsNullOrWhiteSpace(notes)) {
            return string.Empty;
        }

        var first = notes.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault() ?? string.Empty;
        if (first.StartsWith("• ", StringComparison.Ordinal)) {
            first = first[2..].Trim();
        }
        return first.Length > 110 ? first[..107].TrimEnd() + "..." : first;
    }

    private static IEnumerable<TkModOption> EnumerateSelectedOptions(TkProfileMod profileMod)
    {
        foreach (var group in profileMod.Mod.OptionGroups) {
            if (!profileMod.SelectedOptions.TryGetValue(group, out var selectedSet)) {
                continue;
            }
            foreach (var opt in group.Options) {
                if (selectedSet.Contains(opt)) {
                    yield return opt;
                }
            }
        }
    }

    private static bool IsOptionSelected(TkProfileMod profileMod, TkModOption option)
    {
        foreach (var (_, selectedSet) in profileMod.SelectedOptions) {
            if (selectedSet.Contains(option)) {
                return true;
            }
        }
        return false;
    }

    private static ModReviewStateData Load(string path)
    {
        try {
            if (!File.Exists(path)) {
                return new ModReviewStateData();
            }

            using var fs = File.OpenRead(path);
            return JsonSerializer.Deserialize(fs, ModReviewStateJsonContext.Default.ModReviewStateData)
                   ?? new ModReviewStateData();
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "Could not load mod review state from {Path}; starting fresh.", path);
            return new ModReviewStateData();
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
                JsonSerializer.Serialize(fs, _data, ModReviewStateJsonContext.Default.ModReviewStateData);
            }

            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "Could not save mod review state to {Path}.", _filePath);
        }
    }
}

public sealed partial class ModReviewTracker : ObservableObject
{
    public static ModReviewTracker Shared { get; } = new();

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

    public void SetModPlayed(TkMod mod, bool played)
    {
        ModReviewStateStore.Shared.SetModPlayed(mod, played);
        NotifyChanged();
    }

    public void SetOptionPlayed(TkMod mod, TkModOption option, bool played)
    {
        ModReviewStateStore.Shared.SetOptionPlayed(mod, option, played);
        NotifyChanged();
    }

    public void SetModAndCheckedOptionsPlayed(TkProfileMod profileMod, bool played)
    {
        ModReviewStateStore.Shared.SetModAndCheckedOptionsPlayed(profileMod, played);
        NotifyChanged();
    }

    public void SetModStarted(TkMod mod, bool started)
    {
        ModReviewStateStore.Shared.SetModStarted(mod, started);
        NotifyChanged();
    }

    public void SetOptionStarted(TkMod mod, TkModOption option, bool started)
    {
        ModReviewStateStore.Shared.SetOptionStarted(mod, option, started);
        NotifyChanged();
    }

    public void SetModAndCheckedOptionsStarted(TkProfileMod profileMod, bool started)
    {
        ModReviewStateStore.Shared.SetModAndCheckedOptionsStarted(profileMod, started);
        NotifyChanged();
    }

    public void SetModWarningProven(TkMod mod, bool proven)
    {
        ModReviewStateStore.Shared.SetModWarningProven(mod, proven);
        NotifyChanged();
    }

    public void SetOptionWarningProven(TkMod mod, TkModOption option, bool proven)
    {
        ModReviewStateStore.Shared.SetOptionWarningProven(mod, option, proven);
        NotifyChanged();
    }

    public void SetReviewScreenOpen(bool isOpen)
    {
        ModReviewStateStore.Shared.SetReviewScreenOpen(isOpen);
        NotifyChanged();
    }

    public void SetModAndCheckedWarningsProven(TkProfileMod profileMod, bool proven)
    {
        ModReviewStateStore.Shared.SetModAndCheckedWarningsProven(profileMod, proven);
        NotifyChanged();
    }
}
