using System.Buffers.Binary;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.HighPerformance;
using Microsoft.Extensions.Logging;
using Tkmm.Core.Helpers;
using TkSharp;
using TkSharp.Core;
using TkSharp.Core.IO.Serialization;
using TkSharp.Core.IO.Serialization.Models;
using TkSharp.Core.Models;

namespace Tkmm.Core.Services;

/// <summary>
/// Replaces upstream TkModManager's synchronous 100 MB copy+rewrite on every TkProfile.StateChanged
/// with a debounced, background, atomic state.db writer that splices only the tiny (~4 KB) profiles
/// tail whenever the installed Mods table has not changed. Produces byte-for-byte identical state.db
/// and state.db.bak files with zero format changes.
/// </summary>
public sealed class ModManagerStateSaver : IDisposable
{
    public const uint MAGIC = 0x4D4D4B54;
    public const uint VERSION = 0x10100000;

    private const int SaveDebounceMs = 300;
    private const int DiskBufferBytes = 1024 * 1024;

    public static ModManagerStateSaver Shared { get; private set; } = null!;

    /// <summary>
    /// Optional UI-thread dispatcher wired by the desktop shell so debounced saves capture
    /// snapshots safely on the UI thread before writing to disk on a background worker.
    /// When null (CLI / tests), scheduled saves execute synchronously.
    /// </summary>
    public static Action<Action>? UiThreadInvoker { get; set; }

    private readonly TkModManager _manager;
    private readonly object _scheduleGate = new();
    private readonly object _diskWriteGate = new();
    private Timer? _debounceTimer;
    private bool _pendingScheduledSave;
    private int _queuedUiCaptures;
    private SaveSnapshot? _queuedBackgroundSnapshot;
    private bool _backgroundWriterRunning;
    private bool _disposed;

    private long _modsGeneration;
    private long _cachedModsGeneration = -1;
    private long _cachedModsPrefixEndOffset = -1;
    private long _diskWrittenDbLength = -1;
    private int _lastFullPayloadSize;

    private sealed record SaveSnapshot(
        bool IsTailOnly,
        byte[] Buffer,
        int Length,
        long PrefixEndOffset,
        long ModsGeneration,
        double CaptureMs);

    public ModManagerStateSaver(TkModManager manager, bool setAsShared = false)
    {
        _manager = manager;

        // Detach upstream TkModManager.Save from TkProfile.StateChanged so rapid clicks,
        // checkbox toggles, and drag-and-drop moves never block the UI thread rewriting 100 MB.
        TkProfile.StateChanged -= _manager.Save;
        _manager.Mods.CollectionChanged += OnModsCollectionChanged;
        _manager.PropertyChanging += OnManagerPropertyChanging;
        _manager.PropertyChanged += OnManagerPropertyChanged;
        TkProfile.StateChanged += OnProfileStateChanged;

        if (setAsShared) {
            Shared = this;
        }
    }

    private void OnManagerPropertyChanging(object? sender, PropertyChangingEventArgs e)
    {
        if (!_disposed && e.PropertyName == nameof(TkModManager.CurrentProfile)) {
            FlushPendingSave();
        }
    }

    private void OnManagerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!_disposed && e.PropertyName == nameof(TkModManager.CurrentProfile)) {
            OnExternalDirectSaveCompleted();
        }
    }

    public static ModManagerStateSaver AttachShared(TkModManager manager)
    {
        return new ModManagerStateSaver(manager, setAsShared: true);
    }

    private void OnModsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        MarkModsDirty();
    }

    private void OnProfileStateChanged()
    {
        if (_disposed || ProfileModOrderHelper.IsBatching) {
            return;
        }

        ScheduleSave();
    }

    public void MarkModsDirty()
    {
        Interlocked.Increment(ref _modsGeneration);
    }

    /// <summary>
    /// Call right after an upstream method (such as <see cref="TkModManager.Import"/> or
    /// <see cref="TkModManager.Uninstall"/>) wrote state.db directly via upstream <see cref="TkModManager.Save"/>.
    /// Cancels any redundant queued save and forces the next profile edit to refresh the prefix offset.
    /// </summary>
    public void OnExternalDirectSaveCompleted()
    {
        lock (_scheduleGate) {
            _pendingScheduledSave = false;
            _queuedBackgroundSnapshot = null;
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        Interlocked.Increment(ref _modsGeneration);
        Volatile.Write(ref _cachedModsGeneration, -1);
    }

    public void ScheduleSave()
    {
        if (_disposed) {
            return;
        }

        if (UiThreadInvoker is null) {
            SaveNow();
            return;
        }

        lock (_scheduleGate) {
            if (_disposed) {
                return;
            }

            _pendingScheduledSave = true;
            if (_debounceTimer is null) {
                _debounceTimer = new Timer(OnDebounceTimerElapsed, null, SaveDebounceMs, Timeout.Infinite);
            }
            else {
                _debounceTimer.Change(SaveDebounceMs, Timeout.Infinite);
            }
        }
    }

    /// <summary>
    /// Guarantees any debounced or in-flight background save is completely committed to disk
    /// before Merge, Import, Uninstall, update, or app exit.
    /// </summary>
    public void FlushPendingSave()
    {
        if (_disposed) {
            return;
        }

        bool needsImmediateSave;
        lock (_scheduleGate) {
            needsImmediateSave = _pendingScheduledSave || Volatile.Read(ref _queuedUiCaptures) > 0;
            _pendingScheduledSave = false;
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        if (needsImmediateSave) {
            SaveNow();
            return;
        }

        // Wait for any in-flight background writer to finish.
        while (true) {
            bool busy;
            lock (_scheduleGate) {
                busy = _backgroundWriterRunning || _queuedBackgroundSnapshot is not null;
            }
            if (!busy) {
                break;
            }

            lock (_diskWriteGate) {
                // Acquiring and releasing _diskWriteGate waits for the current write to complete.
            }
            Thread.Yield();
        }
    }

    public void SaveNow()
    {
        if (_disposed) {
            return;
        }

        lock (_scheduleGate) {
            _pendingScheduledSave = false;
            _queuedBackgroundSnapshot = null;
            _debounceTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        SaveSnapshot snapshot;
        try {
            snapshot = CaptureSnapshotUnsafe(allowTailOnly: true);
        }
        catch (Exception ex) {
            TkLog.Instance.LogError(ex, "Failed to serialize mod manager state.");
            return;
        }

        if (!WriteSnapshotToDisk(snapshot) && snapshot.IsTailOnly) {
            MarkModsDirty();
            try {
                var fullSnapshot = CaptureSnapshotUnsafe(allowTailOnly: false);
                WriteSnapshotToDisk(fullSnapshot);
            }
            catch (Exception ex) {
                TkLog.Instance.LogError(ex, "Failed to save full mod manager state.");
            }
        }
    }

    private void OnDebounceTimerElapsed(object? _)
    {
        bool shouldDispatch;
        lock (_scheduleGate) {
            shouldDispatch = _pendingScheduledSave && !_disposed;
            _pendingScheduledSave = false;
        }

        if (!shouldDispatch) {
            return;
        }

        if (UiThreadInvoker is { } invoker) {
            Interlocked.Increment(ref _queuedUiCaptures);
            invoker(() => {
                try {
                    DispatchBackgroundSaveOnUiThread();
                }
                finally {
                    Interlocked.Decrement(ref _queuedUiCaptures);
                }
            });
        }
        else {
            SaveNow();
        }
    }

    private void DispatchBackgroundSaveOnUiThread()
    {
        if (_disposed) {
            return;
        }

        SaveSnapshot snapshot;
        try {
            snapshot = CaptureSnapshotUnsafe(allowTailOnly: true);
        }
        catch (Exception ex) {
            TkLog.Instance.LogError(ex, "Failed to capture mod manager state snapshot.");
            return;
        }

        bool startWorker = false;
        lock (_scheduleGate) {
            if (_queuedBackgroundSnapshot is { IsTailOnly: false } && snapshot.IsTailOnly) {
                snapshot = CaptureSnapshotUnsafe(allowTailOnly: false);
            }
            _queuedBackgroundSnapshot = snapshot;
            if (!_backgroundWriterRunning) {
                _backgroundWriterRunning = true;
                startWorker = true;
            }
        }

        if (startWorker) {
            _ = Task.Run(RunBackgroundWriterLoop);
        }
    }

    private void RunBackgroundWriterLoop()
    {
        while (true) {
            SaveSnapshot? next;
            lock (_scheduleGate) {
                next = _queuedBackgroundSnapshot;
                _queuedBackgroundSnapshot = null;
                if (next is null) {
                    _backgroundWriterRunning = false;
                    return;
                }
            }

            if (!WriteSnapshotToDisk(next) && next.IsTailOnly) {
                MarkModsDirty();
                ScheduleSave();
            }
        }
    }

    private SaveSnapshot CaptureSnapshotUnsafe(bool allowTailOnly)
    {
        var t0 = Stopwatch.GetTimestamp();
        long currentModsGen = Volatile.Read(ref _modsGeneration);
        long cachedModsGen = Volatile.Read(ref _cachedModsGeneration);
        long cachedPrefixEnd = Volatile.Read(ref _cachedModsPrefixEndOffset);

        if (allowTailOnly
            && currentModsGen == cachedModsGen
            && cachedPrefixEnd >= 12) {
            try {
                using MemoryStream tailStream = new(16 * 1024);
                WriteProfilesTail(tailStream, _manager);
                var tailBytes = tailStream.ToArray();
                var captureMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                return new SaveSnapshot(
                    IsTailOnly: true,
                    Buffer: tailBytes,
                    Length: tailBytes.Length,
                    PrefixEndOffset: cachedPrefixEnd,
                    ModsGeneration: currentModsGen,
                    CaptureMs: captureMs);
            }
            catch (Exception ex) {
                TkLog.Instance.LogWarning(ex, "Fast profile-tail snapshot fell back to full state serialization.");
                MarkModsDirty();
                currentModsGen = Volatile.Read(ref _modsGeneration);
            }
        }

        int initialCapacity = _lastFullPayloadSize > 0
            ? _lastFullPayloadSize + 65536
            : EstimateInitialCapacity();

        for (int attempt = 0; attempt < 3; attempt++) {
            using MemoryStream ms = new(initialCapacity);
            WriteFull(ms, _manager, out long modsSectionEndOffset);

            byte[] buffer;
            int length = (int)ms.Length;
            if (ms.TryGetBuffer(out ArraySegment<byte> seg) && seg.Offset == 0 && seg.Array is not null) {
                buffer = seg.Array;
            }
            else {
                buffer = ms.ToArray();
            }

            if (length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(0, 4)) == MAGIC) {
                var fullCaptureMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                return new SaveSnapshot(
                    IsTailOnly: false,
                    Buffer: buffer,
                    Length: length,
                    PrefixEndOffset: modsSectionEndOffset,
                    ModsGeneration: currentModsGen,
                    CaptureMs: fullCaptureMs);
            }

            TkLog.Instance.LogError("Mod manager state became corrupted in memory and was not saved. Retrying...");
        }

        throw new InvalidDataException("Mod manager state serialization failed magic header verification.");
    }

    private int EstimateInitialCapacity()
    {
        try {
            var dbFile = Path.Combine(_manager.DataFolderPath, "state.db");
            if (File.Exists(dbFile)) {
                long len = new FileInfo(dbFile).Length;
                if (len > 0 && len < int.MaxValue - 65536) {
                    return (int)len + 65536;
                }
            }
        }
        catch {
            // Best-effort hint only
        }

        return 64 * 1024;
    }

    private bool WriteSnapshotToDisk(SaveSnapshot snapshot)
    {
        lock (_diskWriteGate) {
            var t0 = Stopwatch.GetTimestamp();
            Directory.CreateDirectory(_manager.DataFolderPath);

            var currentDbFile = Path.Combine(_manager.DataFolderPath, "state.db");
            var backupDbFile = Path.Combine(_manager.DataFolderPath, "state.db.bak");
            var tempDbFile = Path.Combine(_manager.DataFolderPath, $"state.db.{Environment.ProcessId}.tmp");

            try {
                long finalLength;
                if (snapshot.IsTailOnly) {
                    if (snapshot.ModsGeneration != Volatile.Read(ref _cachedModsGeneration)
                        || !File.Exists(currentDbFile)) {
                        return false;
                    }

                    using (var src = new FileStream(currentDbFile, FileMode.Open, FileAccess.Read, FileShare.Read, DiskBufferBytes)) {
                        if (src.Length < snapshot.PrefixEndOffset) {
                            return false;
                        }

                        if (_diskWrittenDbLength > 0 && src.Length != _diskWrittenDbLength) {
                            return false;
                        }

                        Span<byte> header = stackalloc byte[4];
                        if (src.Read(header) != 4
                            || BinaryPrimitives.ReadUInt32LittleEndian(header) != MAGIC) {
                            return false;
                        }

                        src.Position = 0;

                        using var dst = new FileStream(tempDbFile, FileMode.Create, FileAccess.Write, FileShare.None, DiskBufferBytes);
                        CopyExactBytes(src, dst, snapshot.PrefixEndOffset);
                        dst.Write(snapshot.Buffer, 0, snapshot.Length);
                        finalLength = dst.Length;
                    }
                }
                else {
                    using (var dst = new FileStream(tempDbFile, FileMode.Create, FileAccess.Write, FileShare.None, DiskBufferBytes)) {
                        dst.Write(snapshot.Buffer, 0, snapshot.Length);
                        finalLength = dst.Length;
                    }
                }

                CommitTempDbAtomic(tempDbFile, currentDbFile, backupDbFile);

                _diskWrittenDbLength = finalLength;
                _lastFullPayloadSize = (int)Math.Min(finalLength, int.MaxValue - 65536);
                if (!snapshot.IsTailOnly) {
                    Volatile.Write(ref _cachedModsPrefixEndOffset, snapshot.PrefixEndOffset);
                    Volatile.Write(ref _cachedModsGeneration, snapshot.ModsGeneration);
                }

                var diskMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
                if (snapshot.CaptureMs + diskMs >= 50) {
                    TkLog.Instance.LogInformation(
                        "[Perf] ModManagerStateSaver.Save({Mode}): capture={CaptureMs:F1}ms, disk={DiskMs:F0}ms, size={SizeMb:F1}MB",
                        snapshot.IsTailOnly ? "tail-splice" : "full",
                        snapshot.CaptureMs,
                        diskMs,
                        finalLength / (1024.0 * 1024.0));
                }

                return true;
            }
            catch (IOException ex) {
                TkLog.Instance.LogWarning(ex, "State save failed with an IO exception (likely concurrent saving).");
                TryDeleteTempFile(tempDbFile);
                return false;
            }
            catch (Exception ex) {
                TkLog.Instance.LogError(ex, "Failed to save mod manager state.");
                TryDeleteTempFile(tempDbFile);
                return false;
            }
        }
    }

    public static void WriteFull(Stream output, TkModManager manager, out long modsSectionEndOffset)
    {
        output.Write(MAGIC);
        output.Write(VERSION);

        TkLookupContext lookup = new();

        output.Write(manager.Mods.Count);
        for (var i = 0; i < manager.Mods.Count; i++) {
            var mod = manager.Mods[i];
            TkBinaryWriter.WriteTkMod(output, mod, lookup);
            lookup.Mods[mod] = i;
        }

        modsSectionEndOffset = output.Position;
        WriteProfilesSection(output, manager, lookup);
    }

    public static void WriteProfilesTail(Stream output, TkModManager manager)
    {
        TkLookupContext lookup = new();
        for (var i = 0; i < manager.Mods.Count; i++) {
            var mod = manager.Mods[i];
            for (var g = 0; g < mod.OptionGroups.Count; g++) {
                var optionGroup = mod.OptionGroups[g];
                for (var o = 0; o < optionGroup.Options.Count; o++) {
                    lookup.Options[optionGroup.Options[o]] = o;
                }
                lookup.Groups[optionGroup] = g;
            }
            lookup.Mods[mod] = i;
        }

        WriteProfilesSection(output, manager, lookup);
    }

    private static void WriteProfilesSection(Stream output, TkModManager manager, TkLookupContext lookup)
    {
        output.Write(manager.Profiles.Count);
        foreach (var profile in manager.Profiles) {
            TkBinaryWriter.WriteTkProfile(output, profile, lookup);
        }

        output.Write(manager.Selected is not null
            ? lookup.Mods[manager.Selected]
            : -1);

        output.Write(manager.CurrentProfile is not null
            ? manager.Profiles.IndexOf(manager.CurrentProfile)
            : -1);
    }

    private static void CopyExactBytes(Stream src, Stream dst, long byteCount)
    {
        byte[] copyBuf = new byte[DiskBufferBytes];
        long remaining = byteCount;
        while (remaining > 0) {
            int toRead = (int)Math.Min(copyBuf.Length, remaining);
            int read = src.Read(copyBuf, 0, toRead);
            if (read <= 0) {
                throw new EndOfStreamException("Unexpected end of state.db while copying mods prefix.");
            }
            dst.Write(copyBuf, 0, read);
            remaining -= read;
        }
    }

    private static void CommitTempDbAtomic(string tempDbFile, string currentDbFile, string backupDbFile)
    {
        if (!File.Exists(currentDbFile)) {
            File.Move(tempDbFile, currentDbFile, overwrite: true);
            return;
        }

        try {
            File.Replace(tempDbFile, currentDbFile, backupDbFile, ignoreMetadataErrors: true);
        }
        catch (Exception) {
            File.Move(currentDbFile, backupDbFile, overwrite: true);
            File.Move(tempDbFile, currentDbFile, overwrite: true);
        }
    }

    private static void TryDeleteTempFile(string path)
    {
        try {
            if (File.Exists(path)) {
                File.Delete(path);
            }
        }
        catch {
            // Best-effort cleanup
        }
    }

    public void Dispose()
    {
        lock (_scheduleGate) {
            _disposed = true;
            _pendingScheduledSave = false;
            _queuedBackgroundSnapshot = null;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
        }

        _manager.Mods.CollectionChanged -= OnModsCollectionChanged;
        _manager.PropertyChanging -= OnManagerPropertyChanging;
        _manager.PropertyChanged -= OnManagerPropertyChanged;
        TkProfile.StateChanged -= OnProfileStateChanged;
    }
}
