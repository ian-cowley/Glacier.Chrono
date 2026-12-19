namespace Glacier.Chrono.Tests;

using System;
using System.IO;
using Glacier.Chrono.Compression;
using Glacier.Chrono.Query;
using Glacier.Chrono.Storage;
using Xunit;

public sealed class Wave1bHardeningTests : IDisposable
{
    private readonly string _tempDir;

    public Wave1bHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "glacier_chrono_wave1b_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void CompactorBuffers_AndQueryBuffers_RejectOversizedBatchSize()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new CompactorBuffers(int.MaxValue / 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => new QueryBuffers(int.MaxValue / 2));
    }

    [Fact]
    public void ColdChunkArchiveCodec_RestoreChunkFile_EnforcesMaxRestoredBytes()
    {
        byte[] payload = new byte[4096];
        Array.Fill(payload, (byte)'X');
        byte[] archived = new byte[ColdChunkArchiveCodec.GetMaxArchivedSize(payload.Length)];
        int written = ColdChunkArchiveCodec.ArchiveChunk(payload, archived);

        string archivePath = Path.Combine(_tempDir, "chunk.glca");
        string restoredPath = Path.Combine(_tempDir, "chunk.glacier");
        File.WriteAllBytes(archivePath, archived.AsSpan(0, written).ToArray());

        Assert.Throws<InvalidDataException>(() => ColdChunkArchiveCodec.RestoreChunkFile(archivePath, restoredPath, maxRestoredBytes: 64));
        Assert.False(File.Exists(restoredPath));

        ColdChunkArchiveCodec.RestoreChunkFile(archivePath, restoredPath, maxRestoredBytes: 8192);
        Assert.Equal(payload, File.ReadAllBytes(restoredPath));
    }

    [Fact]
    public void Compactor_AllNaNChunk_WritesNaNZoneMapInsteadOfMaxMinValue()
    {
        var rb = new HotRingBuffer<TelemetryRow>(16);
        for (int i = 0; i < 4; i++)
        {
            rb.Write(new TelemetryRow
            {
                Timestamp = 1000 + i,
                CpuUsage = float.NaN,
                MemUsage = float.NaN,
                EntityId = 1
            });
        }

        long seq = 0;
        var buffers = new CompactorBuffers(4);
        Assert.True(Compactor.CompactBatch(rb, ref seq, 4, _tempDir, buffers));

        string file = Directory.GetFiles(_tempDir, "*.glacier")[0];
        byte[] header = new byte[Compactor.HeaderSize];
        using (var fs = File.OpenRead(file))
        {
            fs.ReadExactly(header);
        }
        double minCpu = System.Buffers.Binary.BinaryPrimitives.ReadDoubleLittleEndian(header.AsSpan(76, 8));
        double maxCpu = System.Buffers.Binary.BinaryPrimitives.ReadDoubleLittleEndian(header.AsSpan(84, 8));
        double minMem = System.Buffers.Binary.BinaryPrimitives.ReadDoubleLittleEndian(header.AsSpan(92, 8));
        double maxMem = System.Buffers.Binary.BinaryPrimitives.ReadDoubleLittleEndian(header.AsSpan(100, 8));
        Assert.True(double.IsNaN(minCpu));
        Assert.True(double.IsNaN(maxCpu));
        Assert.True(double.IsNaN(minMem));
        Assert.True(double.IsNaN(maxMem));
    }
}
