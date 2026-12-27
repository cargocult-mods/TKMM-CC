using Microsoft.Extensions.Logging;
using SharpCompress.Archives;
using SharpCompress.Archives.SevenZip;
using TkSharp.Core;
using TkSharp.Core.Models;
using TkSharp.IO.Readers;

namespace Tkmm.Core.IO.Readers;

/// <summary>
/// Wraps TkSharp's built-in Folder, Archive (.zip/.rar), and SevenZip (.7z) readers so
/// newly imported mods re-parse exefs/*.ips and exefs/*.pchtxt through ExefsPatchParser
/// (recovering >4-byte IPS records, RLE records, @flag offset_shift, and multi-word pchtxt lines)
/// without modifying the upstream lib/TkSharp submodule.
/// </summary>
public sealed class PatchRepairFolderModReader(
    ITkSystemProvider systemProvider,
    ITkRomProvider romProvider) : ITkModReader
{
    private readonly FolderModReader _inner = new(systemProvider, romProvider);

    public bool IsKnownInput(object? input) => _inner.IsKnownInput(input);

    public async ValueTask<TkMod?> ReadMod(TkModContext context, CancellationToken ct = default)
    {
        var mod = await _inner.ReadMod(context, ct).ConfigureAwait(false);
        if (mod is not null && context.Input is string directory && Directory.Exists(directory)) {
            ExefsPatchParser.RepairChangelogFromFolder(mod.Changelog, directory);
        }

        return mod;
    }
}

public sealed class PatchRepairArchiveModReader(
    ITkSystemProvider systemProvider,
    ITkRomProvider romProvider,
    ITkModReaderProvider readerProvider) : ITkModReader
{
    private readonly ArchiveModReader _inner = new(systemProvider, romProvider, readerProvider);

    public bool IsKnownInput(object? input) => _inner.IsKnownInput(input);

    public async ValueTask<TkMod?> ReadMod(TkModContext context, CancellationToken ct = default)
    {
        var originalStream = context.Stream;
        long? initialPos = originalStream is { CanSeek: true } ? originalStream.Position : null;
        NonClosingStream? nonClosing = originalStream is { CanSeek: true }
            ? new NonClosingStream(originalStream)
            : null;

        if (nonClosing is not null) {
            context.Stream = nonClosing;
        }

        TkMod? mod;
        try {
            mod = await _inner.ReadMod(context, ct).ConfigureAwait(false);
        }
        finally {
            if (nonClosing is not null) {
                context.Stream = originalStream;
            }
        }

        if (mod is null || context.IsEmbeddedTkcl) {
            return mod;
        }

        TryRepairArchiveMod(mod, context, originalStream, initialPos, isSevenZip: false);
        return mod;
    }

    internal static void TryRepairArchiveMod(
        TkMod mod,
        TkModContext context,
        Stream? originalStream,
        long? initialPos,
        bool isSevenZip)
    {
        try {
            if (context.Input is string filePath && File.Exists(filePath)) {
                using var fs = File.OpenRead(filePath);
                using IArchive archive = isSevenZip
                    ? SevenZipArchive.OpenArchive(fs)
                    : ArchiveFactory.OpenArchive(fs);
                ExefsPatchParser.RepairModFromArchive(mod, archive);
                return;
            }

            if (originalStream is { CanRead: true, CanSeek: true }) {
                originalStream.Position = initialPos ?? 0;
                using var guard = new NonClosingStream(originalStream);
                using IArchive archive = isSevenZip
                    ? SevenZipArchive.OpenArchive(guard)
                    : ArchiveFactory.OpenArchive(guard);
                ExefsPatchParser.RepairModFromArchive(mod, archive);
            }
        }
        catch (Exception ex) {
            TkLog.Instance.LogWarning(ex, "[CodePatch] Could not run post-import archive patch repair for '{Mod}'.", mod.Name);
        }
    }
}

public sealed class PatchRepairSevenZipModReader(
    ITkSystemProvider systemProvider,
    ITkRomProvider romProvider,
    ITkModReaderProvider readerProvider) : ITkModReader
{
    private readonly SevenZipModReader _inner = new(systemProvider, romProvider, readerProvider);

    public bool IsKnownInput(object? input) => _inner.IsKnownInput(input);

    public async ValueTask<TkMod?> ReadMod(TkModContext context, CancellationToken ct = default)
    {
        var originalStream = context.Stream;
        long? initialPos = originalStream is { CanSeek: true } ? originalStream.Position : null;
        NonClosingStream? nonClosing = originalStream is { CanSeek: true }
            ? new NonClosingStream(originalStream)
            : null;

        if (nonClosing is not null) {
            context.Stream = nonClosing;
        }

        TkMod? mod;
        try {
            mod = await _inner.ReadMod(context, ct).ConfigureAwait(false);
        }
        finally {
            if (nonClosing is not null) {
                context.Stream = originalStream;
            }
        }

        if (mod is null || context.IsEmbeddedTkcl) {
            return mod;
        }

        PatchRepairArchiveModReader.TryRepairArchiveMod(mod, context, originalStream, initialPos, isSevenZip: true);
        return mod;
    }
}

internal sealed class NonClosingStream(Stream inner) : Stream
{
    public override bool CanRead => inner.CanRead;
    public override bool CanSeek => inner.CanSeek;
    public override bool CanWrite => inner.CanWrite;
    public override long Length => inner.Length;
    public override long Position {
        get => inner.Position;
        set => inner.Position = value;
    }

    public override void Flush() => inner.Flush();
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => inner.Read(buffer);
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
    public override void SetLength(long value) => inner.SetLength(value);
    public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    public override void Write(ReadOnlySpan<byte> buffer) => inner.Write(buffer);

    protected override void Dispose(bool disposing)
    {
        // Intentionally leave the underlying stream open for the caller.
    }
}
