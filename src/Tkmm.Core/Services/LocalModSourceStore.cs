using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using TkSharp.Core;
using TkSharp.Core.Models;

namespace Tkmm.Core.Services;

public sealed class LocalModSourceRecord
{
    public string SourcePath { get; set; } = string.Empty;
    public string SourceDirectory { get; set; } = string.Empty;
    public string SourceFileName { get; set; } = string.Empty;
    public string ImportedVersion { get; set; } = string.Empty;
    public DateTime SourceLastWriteUtc { get; set; }
}

public sealed class LocalModSourceData
{
    public Dictionary<string, LocalModSourceRecord> Sources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> KnownFolders { get; set; } = [];
}

[JsonSerializable(typeof(LocalModSourceData))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class LocalModSourceJsonContext : JsonSerializerContext;

/// <summary>
/// Persists the original local file/folder path for imported mods in .data2/local-sources.json
/// without modifying TkSharp's state.db schema.
/// </summary>
public sealed class LocalModSourceStore
{
    private const int MaxKnownFolders = 24;
    private static readonly Lock SyncLock = new();
    private static LocalModSourceStore? _shared;

    private readonly string _filePath;
    private LocalModSourceData _data;

    public static LocalModSourceStore Shared => _shared ??= new LocalModSourceStore(
        Path.Combine(TKMM.BaseDirectory, ".data2", "local-sources.json"));

    public LocalModSourceStore(string filePath)
    {
        _filePath = filePath;
        _data = Load(filePath);
    }

    public LocalModSourceRecord? Get(Ulid modId)
    {
        lock (SyncLock) {
            return _data.Sources.TryGetValue(modId.ToString(), out var rec) ? rec : null;
        }
    }

    public IReadOnlyList<string> GetKnownFolders()
    {
        lock (SyncLock) {
            return [.. _data.KnownFolders];
        }
    }

    public void AddKnownFolder(string? folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) {
            return;
        }

        string full;
        try {
            full = Path.GetFullPath(folderPath.Trim());
        }
        catch {
            return;
        }

        if (!Directory.Exists(full)) {
            return;
        }

        lock (SyncLock) {
            AddKnownFolderUnsafe(full);
            SaveUnsafe();
        }
    }

    public void Record(TkMod mod, string? localPath)
    {
        if (string.IsNullOrWhiteSpace(localPath)) {
            return;
        }

        string fullPath;
        try {
            fullPath = Path.GetFullPath(localPath.Trim());
        }
        catch {
            return;
        }

        bool isFile = File.Exists(fullPath);
        bool isDir = !isFile && Directory.Exists(fullPath);
        if (!isFile && !isDir) {
            return;
        }

        string? directory = isFile ? Path.GetDirectoryName(fullPath) : Path.GetDirectoryName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string fileName = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        DateTime lastWriteUtc = isFile
            ? File.GetLastWriteTimeUtc(fullPath)
            : Directory.GetLastWriteTimeUtc(fullPath);

        lock (SyncLock) {
            _data.Sources[mod.Id.ToString()] = new LocalModSourceRecord {
                SourcePath = fullPath,
                SourceDirectory = directory ?? string.Empty,
                SourceFileName = fileName,
                ImportedVersion = mod.Version ?? string.Empty,
                SourceLastWriteUtc = lastWriteUtc
            };

            if (!string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory)) {
                AddKnownFolderUnsafe(directory);
            }

            SaveUnsafe();
        }
    }

    public void Remove(Ulid modId)
    {
        lock (SyncLock) {
            if (_data.Sources.Remove(modId.ToString())) {
                SaveUnsafe();
            }
        }
    }

    private void AddKnownFolderUnsafe(string fullDir)
    {
        _data.KnownFolders.RemoveAll(f => string.Equals(f, fullDir, StringComparison.OrdinalIgnoreCase));
        _data.KnownFolders.Insert(0, fullDir);
        if (_data.KnownFolders.Count > MaxKnownFolders) {
            _data.KnownFolders.RemoveRange(MaxKnownFolders, _data.KnownFolders.Count - MaxKnownFolders);
        }
    }

    private static LocalModSourceData Load(string path)
    {
        if (!File.Exists(path)) {
            return new LocalModSourceData();
        }

        try {
            using var fs = File.OpenRead(path);
            return JsonSerializer.Deserialize(fs, LocalModSourceJsonContext.Default.LocalModSourceData)
                   ?? new LocalModSourceData();
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "[LocalUpdate] Could not load '{Path}'; starting fresh.", path);
            return new LocalModSourceData();
        }
    }

    private void SaveUnsafe()
    {
        try {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrWhiteSpace(dir)) {
                Directory.CreateDirectory(dir);
            }

            var tmp = _filePath + ".tmp";
            using (var fs = File.Create(tmp)) {
                JsonSerializer.Serialize(fs, _data, LocalModSourceJsonContext.Default.LocalModSourceData);
            }
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "[LocalUpdate] Could not save '{Path}'.", _filePath);
        }
    }
}
