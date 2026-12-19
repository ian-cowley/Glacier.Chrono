namespace Glacier.Chrono.Compression;

using System;
using System.Buffers.Binary;
using System.IO;
using Glacier.Codec.Compression.Entropy;
using Glacier.Codec.Hashing.Blake3;

/// <summary>
/// Opt-in cold-tier archival codec for immutable <c>.glacier</c> chunks and cold telemetry/JSON payloads,
/// backed by <c>Glacier.Codec</c>'s <see cref="AdaptiveRangeCodec"/> (Order-1 default) with an embedded
/// 64-bit BLAKE3 integrity tag. Leaves hot-path <c>HotRingBuffer</c>, <c>Compactor</c>, Gorilla, RLE, and ALP untouched.
/// </summary>
public static class ColdChunkArchiveCodec
{
    /// <summary>Magic identifier for archived cold chunks (<c>'GLCA'</c> in little-endian).</summary>
    public const uint ArchiveMagic = 0x41434C47;

    /// <summary>Archive container format version.</summary>
    public const uint ArchiveVersion = 1;

    /// <summary>Archive header size in bytes: Magic(4) + Version(4) + OriginalLength(4) + Blake3Tag(8) = 20 bytes.</summary>
    public const int ArchiveHeaderSize = 20;

    /// <summary>Computes the worst-case archived size in bytes for a chunk of length <paramref name="sourceLength"/>.</summary>
    public static int GetMaxArchivedSize(int sourceLength)
    {
        if (sourceLength < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sourceLength));
        }

        return checked(ArchiveHeaderSize + AdaptiveRangeCodec.Default.GetMaxCompressedSize(sourceLength));
    }

    /// <summary>Reads the original uncompressed chunk length from an archived cold chunk header.</summary>
    public static int GetRestoredLength(ReadOnlySpan<byte> archivedChunk)
    {
        ValidateHeader(archivedChunk, out int originalLength, out _);
        return originalLength;
    }

    /// <summary>
    /// Archives a cold <c>.glacier</c> chunk or telemetry payload into <paramref name="destination"/>
    /// using <see cref="AdaptiveRangeCodec"/> and an embedded BLAKE3 integrity tag.
    /// </summary>
    /// <returns>Total archived bytes written.</returns>
    public static int ArchiveChunk(
        ReadOnlySpan<byte> sourceChunk,
        Span<byte> destination,
        AdaptiveByteOrder order = AdaptiveByteOrder.Order1)
    {
        int maxSize = GetMaxArchivedSize(sourceChunk.Length);
        if (destination.Length < maxSize)
        {
            throw new ArgumentException($"Destination buffer must have length >= {maxSize}.", nameof(destination));
        }

        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(0, 4), ArchiveMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(4, 4), ArchiveVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(destination.Slice(8, 4), (uint)sourceChunk.Length);

        Span<byte> fullHash = stackalloc byte[32];
        Blake3Hasher.Hash(sourceChunk, fullHash);
        fullHash.Slice(0, 8).CopyTo(destination.Slice(12, 8));

        AdaptiveRangeCodec codec = order == AdaptiveByteOrder.Order0
            ? AdaptiveRangeCodec.Order0
            : AdaptiveRangeCodec.Default;

        int payloadBytes = codec.CompressBlock(sourceChunk, destination.Slice(ArchiveHeaderSize));
        return ArchiveHeaderSize + payloadBytes;
    }

    /// <summary>
    /// Restores an archived cold chunk into <paramref name="destination"/> and verifies its BLAKE3 integrity tag.
    /// Throws <see cref="InvalidDataException"/> on header or checksum corruption.
    /// </summary>
    /// <returns>Number of restored bytes written.</returns>
    public static int RestoreChunk(ReadOnlySpan<byte> archivedChunk, Span<byte> destination)
    {
        ValidateHeader(archivedChunk, out int originalLength, out ulong expectedTag);
        if (destination.Length < originalLength)
        {
            throw new ArgumentException($"Destination buffer must have length >= {originalLength}.", nameof(destination));
        }

        int decoded = AdaptiveRangeCodec.Default.DecompressBlock(
            archivedChunk.Slice(ArchiveHeaderSize),
            destination.Slice(0, originalLength));

        if (decoded != originalLength)
        {
            throw new InvalidDataException($"Archived chunk length mismatch: expected {originalLength}, decoded {decoded}.");
        }

        Span<byte> actualHash = stackalloc byte[32];
        Blake3Hasher.Hash(destination.Slice(0, originalLength), actualHash);
        ulong actualTag = BinaryPrimitives.ReadUInt64LittleEndian(actualHash.Slice(0, 8));
        if (actualTag != expectedTag)
        {
            throw new InvalidDataException("Archived cold chunk failed BLAKE3 integrity verification.");
        }

        return originalLength;
    }

    /// <summary>
    /// Atomically archives an immutable <c>.glacier</c> chunk file to <paramref name="archiveFilePath"/>.
    /// </summary>
    public static void ArchiveChunkFile(
        string sourceGlacierFilePath,
        string archiveFilePath,
        AdaptiveByteOrder order = AdaptiveByteOrder.Order1)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceGlacierFilePath);
        ArgumentException.ThrowIfNullOrEmpty(archiveFilePath);

        byte[] sourceBytes = File.ReadAllBytes(sourceGlacierFilePath);
        byte[] archived = new byte[GetMaxArchivedSize(sourceBytes.Length)];
        int written = ArchiveChunk(sourceBytes, archived, order);

        string tempPath = archiveFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(archived, 0, written);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tempPath, archiveFilePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    /// <summary>Default maximum restored chunk size (256 MiB) for <see cref="RestoreChunkFile(string, string)"/>.</summary>
    public const int DefaultMaxRestoredChunkBytes = 256 * 1024 * 1024;

    /// <summary>
    /// Atomically restores an archived cold chunk file back to an exact <c>.glacier</c> chunk file,
    /// verifying its BLAKE3 integrity tag before committing the file rename.
    /// </summary>
    public static void RestoreChunkFile(string archiveFilePath, string restoredGlacierFilePath)
        => RestoreChunkFile(archiveFilePath, restoredGlacierFilePath, DefaultMaxRestoredChunkBytes);

    /// <summary>
    /// Atomically restores an archived cold chunk file back to an exact <c>.glacier</c> chunk file
    /// with an explicit restored-length cap.
    /// </summary>
    public static void RestoreChunkFile(string archiveFilePath, string restoredGlacierFilePath, int maxRestoredBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(archiveFilePath);
        ArgumentException.ThrowIfNullOrEmpty(restoredGlacierFilePath);
        ArgumentOutOfRangeException.ThrowIfNegative(maxRestoredBytes);

        byte[] archivedBytes = File.ReadAllBytes(archiveFilePath);
        int restoredLen = GetRestoredLength(archivedBytes);
        if (restoredLen < 0 || restoredLen > maxRestoredBytes)
        {
            throw new InvalidDataException($"Archived chunk restored length ({restoredLen}) exceeds limit ({maxRestoredBytes}).");
        }
        byte[] restored = new byte[restoredLen];
        RestoreChunk(archivedBytes, restored);

        string tempPath = restoredGlacierFilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(restored, 0, restoredLen);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tempPath, restoredGlacierFilePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    private static void ValidateHeader(ReadOnlySpan<byte> archivedChunk, out int originalLength, out ulong expectedTag)
    {
        if (archivedChunk.Length < ArchiveHeaderSize)
        {
            throw new InvalidDataException("Archived chunk is shorter than the 20-byte GLCA header.");
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(archivedChunk.Slice(0, 4));
        if (magic != ArchiveMagic)
        {
            throw new InvalidDataException($"Invalid ColdChunkArchiveCodec magic: 0x{magic:X8}.");
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(archivedChunk.Slice(4, 4));
        if (version != ArchiveVersion)
        {
            throw new InvalidDataException($"Unsupported ColdChunkArchiveCodec version: {version}.");
        }

        uint len = BinaryPrimitives.ReadUInt32LittleEndian(archivedChunk.Slice(8, 4));
        if (len > int.MaxValue)
        {
            throw new InvalidDataException("Archived chunk length exceeds Int32.MaxValue.");
        }

        originalLength = (int)len;
        expectedTag = BinaryPrimitives.ReadUInt64LittleEndian(archivedChunk.Slice(12, 8));
    }
}
