namespace Glacier.Chrono.Tests;

using System;
using System.IO;
using System.Text;
using Glacier.Chrono.Compression;
using Glacier.Chrono.Storage;
using Glacier.Codec.Compression.Entropy;
using Xunit;

public sealed class ColdChunkArchiveCodecTests
{
    [Fact]
    public void ColdChunkArchiveCodec_RealGlacierChunkFile_BitExactRoundTripAndIntegrityCheck()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"glacier_chrono_cold_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Produce a real .glacier chunk via the untouched HotRingBuffer + Compactor hot path
            var ring = new HotRingBuffer<TelemetryRow>(1024);
            long baseTs = 1_750_000_000_000_000L;
            for (int i = 0; i < 256; i++)
            {
                var row = new TelemetryRow
                {
                    Timestamp = baseTs + i * 1_000_000L,
                    CpuUsage = 12.5f + (i % 7) * 0.25f,
                    MemUsage = 512.0f + (i % 5) * 1.5f,
                    EntityId = 100 + (i % 4)
                };
                Assert.True(ring.TryWrite(in row, TimeSpan.FromSeconds(1)));
            }

            long seq = 0;
            var buffers = new CompactorBuffers(256);
            bool compacted = Compactor.CompactBatch(ring, ref seq, 256, tempDir, buffers);
            Assert.True(compacted);

            string[] glacierFiles = Directory.GetFiles(tempDir, "*.glacier");
            Assert.Single(glacierFiles);
            string origPath = glacierFiles[0];
            byte[] origBytes = File.ReadAllBytes(origPath);

            // Archive and restore via ColdChunkArchiveCodec
            string archivePath = origPath + ".glca";
            string restoredPath = Path.Combine(tempDir, "restored.glacier");

            ColdChunkArchiveCodec.ArchiveChunkFile(origPath, archivePath, AdaptiveByteOrder.Order1);
            ColdChunkArchiveCodec.RestoreChunkFile(archivePath, restoredPath);

            byte[] restoredBytes = File.ReadAllBytes(restoredPath);
            Assert.Equal(origBytes, restoredBytes);

            // Corrupt payload byte -> BLAKE3 integrity verification must throw
            byte[] corruptedPayload = File.ReadAllBytes(archivePath);
            corruptedPayload[ColdChunkArchiveCodec.ArchiveHeaderSize + 10] ^= 0xFF;
            byte[] scratch = new byte[origBytes.Length];
            Assert.Throws<InvalidDataException>(() => ColdChunkArchiveCodec.RestoreChunk(corruptedPayload, scratch));

            // Corrupt BLAKE3 header tag -> must throw
            byte[] corruptedTag = File.ReadAllBytes(archivePath);
            corruptedTag[12] ^= 0x01;
            Assert.Throws<InvalidDataException>(() => ColdChunkArchiveCodec.RestoreChunk(corruptedTag, scratch));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ColdChunkArchiveCodec_ColdJsonTelemetryPayload_AchievesHighCompressionRatio()
    {
        var sb = new StringBuilder(32_768);
        for (int i = 0; i < 240; i++)
        {
            sb.Append("{\"ts\":1750000000,\"node\":\"helsinki-01\",\"cpu\":4.25,\"mem\":512.5,\"status\":\"COLD_TIER\",\"seq\":");
            sb.Append(i);
            sb.Append("}\n");
        }
        byte[] raw = Encoding.UTF8.GetBytes(sb.ToString());

        byte[] archived = new byte[ColdChunkArchiveCodec.GetMaxArchivedSize(raw.Length)];
        int archivedLen = ColdChunkArchiveCodec.ArchiveChunk(raw, archived, AdaptiveByteOrder.Order1);

        byte[] restored = new byte[ColdChunkArchiveCodec.GetRestoredLength(archived.AsSpan(0, archivedLen))];
        int restoredLen = ColdChunkArchiveCodec.RestoreChunk(archived.AsSpan(0, archivedLen), restored);

        Assert.Equal(raw.Length, restoredLen);
        Assert.Equal(raw, restored);

        double ratio = (double)raw.Length / archivedLen;
        Assert.True(ratio >= 3.0, $"Expected Order-1 cold telemetry archive ratio >= 3.0x, got {ratio:F2}x.");
    }
}
