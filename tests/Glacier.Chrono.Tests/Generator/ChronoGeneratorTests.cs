using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Glacier.Chrono.Compression;
using Glacier.Chrono.Query;
using Glacier.Chrono.Storage;
using Xunit;

namespace Glacier.Chrono.Tests.Generator;

[ChronoTable]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct CustomSensorMetric : IComparable<CustomSensorMetric>
{
    [Timestamp]
    public long RecordedAt;

    [Metric]
    public float Temperature;

    [Metric]
    public float Humidity;

    [Category]
    public int DeviceId;

    public int CompareTo(CustomSensorMetric other) => RecordedAt.CompareTo(other.RecordedAt);
}

/// <summary>
/// 7-column schema (1 Timestamp + 4 Metric + 2 Category) that previously overflowed the hardcoded 64-byte header.
/// </summary>
[ChronoTable]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct WideClusterTelemetry : IComparable<WideClusterTelemetry>
{
    [Timestamp]
    public long Timestamp;

    [Metric]
    public float CpuLoad;

    [Metric]
    public float MemoryUsed;

    [Metric]
    public float DiskIops;

    [Metric]
    public float NetworkMbps;

    [Category]
    public int NodeId;

    [Category]
    public int RegionId;

    public int CompareTo(WideClusterTelemetry other) => Timestamp.CompareTo(other.Timestamp);
}

/// <summary>
/// 9-column schema (1 Timestamp + 6 Metric + 2 Category -> 192-byte dynamic header).
/// </summary>
[ChronoTable]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct UltraWideTelemetry
{
    [Timestamp]
    public long Ts;

    [Metric] public float M1;
    [Metric] public float M2;
    [Metric] public float M3;
    [Metric] public float M4;
    [Metric] public float M5;
    [Metric] public float M6;

    [Category] public int C1;
    [Category] public int C2;
}

/// <summary>
/// 0-category schema (1 Timestamp + 2 Metric, 0 Category) verifying unfiltered query generation.
/// </summary>
[ChronoTable]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct PureGaugeSample
{
    [Timestamp]
    public long SampleTime;

    [Metric]
    public float Voltage;

    [Metric]
    public float CurrentAmps;
}

[ChronoTable]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct DoublePrecisionMetric
{
    [Timestamp]
    public long Ts;

    [Metric]
    public double LatencyMs;

    [Metric]
    public float Temperature;

    [Category]
    public int NodeId;
}

public static class OuterContainerA
{
    [ChronoTable]
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct NestedSensorRow
    {
        [Timestamp] public long Ts;
        [Metric] public float Reading;
        [Category] public int Zone;
    }
}

public static class OuterContainerB
{
    [ChronoTable]
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct NestedSensorRow
    {
        [Timestamp] public long Ts;
        [Metric] public double Reading;
        [Category] public int Zone;
    }
}

[ChronoTable]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct InternalTelemetryRow
{
    [Timestamp] public long Ts;
    [Metric] public float Load;
    [Category] public int HostId;
}

public class ChronoGeneratorTests : IDisposable
{
    private readonly string _testDir;

    public ChronoGeneratorTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), "GlacierGeneratorTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testDir))
            {
                Directory.Delete(_testDir, true);
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }

    [Fact]
    public void GeneratedCompactorAndQueryEngine_ExecutesEndToEnd()
    {
        const int count = 200;
        var ring = new HotRingBuffer<CustomSensorMetric>(count * 2);

        for (int i = 0; i < count; i++)
        {
            ring.Write(new CustomSensorMetric
            {
                RecordedAt = 1_000_000L + i,
                Temperature = 20.0f + (i * 0.05f),
                Humidity = 45.0f,
                DeviceId = i % 2
            });
        }

        var compBuffers = new CustomSensorMetricCompactorBuffers(count);
        long nextSeq = 0;
        bool success = CustomSensorMetricCompactor.CompactBatch(ring, ref nextSeq, count, _testDir, compBuffers);

        Assert.True(success);

        string chunkFile = Path.Combine(_testDir, "chunk_0.glacier");
        Assert.True(File.Exists(chunkFile));

        var queryBuffers = new CustomSensorMetricQueryBuffers(count);
        double avgTemp = CustomSensorMetricQueryEngine.GetAverageTemperatureForDeviceId(chunkFile, targetDeviceId: 0, queryBuffers);

        Assert.True(avgTemp > 20.0 && avgTemp < 35.0);

        // Verify buffer bounds check throws ArgumentException when queryBuffers is smaller than chunk rowCount
        var tinyBuffers = new CustomSensorMetricQueryBuffers(10);
        Assert.Throws<ArgumentException>(() =>
            CustomSensorMetricQueryEngine.GetAverageTemperatureForDeviceId(chunkFile, 0, tinyBuffers));
    }

    [Fact]
    public void Wide7ColumnAnd9ColumnTables_DynamicHeaderAndPartialBatchAndTimeRange_Succeed()
    {
        Assert.Equal(128, WideClusterTelemetryCompactor.HeaderSize);
        Assert.Equal(192, UltraWideTelemetryCompactor.HeaderSize);

        string wideDir = Path.Combine(_testDir, "wide7");
        const int bufferCapacity = 512;
        const int partialBatch = 175; // Partial batch < bufferCapacity!

        var ring = new HotRingBuffer<WideClusterTelemetry>(bufferCapacity);
        double expectedNetSum = 0.0;
        int expectedNetCount = 0;

        // Write in reverse timestamp order to verify sorting + partial-batch slicing
        for (int i = partialBatch - 1; i >= 0; i--)
        {
            long ts = 10_000L + i * 100L;
            float net = 250.0f + i * 1.25f;
            int region = i % 3;

            ring.Write(new WideClusterTelemetry
            {
                Timestamp = ts,
                CpuLoad = 40.0f + i * 0.1f,
                MemoryUsed = 16_384.0f + i,
                DiskIops = 1200.0f + i * 2f,
                NetworkMbps = net,
                NodeId = i % 5,
                RegionId = region
            });

            if (region == 2 && ts >= 12_000L && ts <= 20_000L)
            {
                expectedNetSum += net;
                expectedNetCount++;
            }
        }

        var compBuffers = new WideClusterTelemetryCompactorBuffers(bufferCapacity);
        // Pre-pollute trailing slots to ensure partial batch ignores indices >= partialBatch
        Array.Fill(compBuffers.NetworkMbpss, 999_999.0f);
        Array.Fill(compBuffers.RegionIds, 2);

        long nextSeq = 0;
        Assert.True(WideClusterTelemetryCompactor.CompactBatch(ring, ref nextSeq, partialBatch, wideDir, compBuffers));
        Assert.Equal(partialBatch, nextSeq);

        string chunkFile = Path.Combine(wideDir, "chunk_0.glacier");
        var zm = WideClusterTelemetryQueryEngine.ReadChunkZoneMap(chunkFile);
        Assert.Equal(partialBatch, zm.RowCount);
        Assert.Equal(10_000L, zm.MinTimestamp);
        Assert.Equal(10_000L + (partialBatch - 1) * 100L, zm.MaxTimestamp);

        var qBuffers = new WideClusterTelemetryQueryBuffers(bufferCapacity);
        double actualNetAvg = WideClusterTelemetryQueryEngine.GetAverageNetworkMbpsForRegionId(
            chunkFile,
            targetRegionId: 2,
            startTimestamp: 12_000L,
            endTimestamp: 20_000L,
            qBuffers);

        Assert.Equal(expectedNetSum / expectedNetCount, actualNetAvg, precision: 5);

        // Also verify 9-column table end-to-end
        string ultraDir = Path.Combine(_testDir, "wide9");
        var ultraRing = new HotRingBuffer<UltraWideTelemetry>(128);
        for (int i = 0; i < 64; i++)
        {
            ultraRing.Write(new UltraWideTelemetry
            {
                Ts = 1000L + i,
                M1 = 1f, M2 = 2f, M3 = 3f, M4 = 4f, M5 = 5f, M6 = 60.0f + i,
                C1 = 1, C2 = i % 2
            });
        }
        var ultraComp = new UltraWideTelemetryCompactorBuffers(64);
        long ultraSeq = 0;
        Assert.True(UltraWideTelemetryCompactor.CompactBatch(ultraRing, ref ultraSeq, 64, ultraDir, ultraComp));
        var ultraQuery = new UltraWideTelemetryQueryBuffers(64);
        double avgM6 = UltraWideTelemetryQueryEngine.GetAverageM6ForC2InDirectory(ultraDir, targetC2: 1, 1000L, 2000L, ultraQuery);
        Assert.Equal(92.0, avgM6, precision: 5);
    }

    [Fact]
    public void ZeroCategoryTable_EmitsUnfilteredAndTimeRangeQueries()
    {
        Assert.Equal(64, PureGaugeSampleCompactor.HeaderSize);

        string dir = Path.Combine(_testDir, "pure_gauge");
        const int count = 90;
        var ring = new HotRingBuffer<PureGaugeSample>(128);

        double expectedRangeSum = 0.0;
        int expectedRangeCount = 0;

        for (int i = 0; i < count; i++)
        {
            long ts = 5000L + i * 10L;
            float v = 12.0f + i * 0.02f;
            ring.Write(new PureGaugeSample { SampleTime = ts, Voltage = v, CurrentAmps = 2.5f });

            if (ts >= 5200L && ts <= 5600L)
            {
                expectedRangeSum += v;
                expectedRangeCount++;
            }
        }

        var comp = new PureGaugeSampleCompactorBuffers(128);
        long seq = 0;
        Assert.True(PureGaugeSampleCompactor.CompactBatch(ring, ref seq, count, dir, comp));

        string chunkFile = Path.Combine(dir, "chunk_0.glacier");
        var qBuf = new PureGaugeSampleQueryBuffers(128);

        double rangeAvg = PureGaugeSampleQueryEngine.GetAverageVoltage(chunkFile, 5200L, 5600L, qBuf);
        Assert.Equal(expectedRangeSum / expectedRangeCount, rangeAvg, precision: 5);

        double dirAvg = PureGaugeSampleQueryEngine.GetAverageCurrentAmpsInDirectory(dir, 5000L, 6000L, qBuf);
        Assert.Equal(2.5, dirAvg, precision: 5);
    }

    [Fact]
    public void DoublePrecisionMetricTable_CompactsAndQueriesExactDoubleValues()
    {
        string dir = Path.Combine(_testDir, "double_metric");
        const int count = 64;
        var ring = new HotRingBuffer<DoublePrecisionMetric>(128);

        double expectedNode1Sum = 0.0;
        int expectedNode1Count = 0;

        for (int i = 0; i < count; i++)
        {
            double latency = 1.000000123456789 + i * 0.125;
            int nodeId = i % 3;
            ring.Write(new DoublePrecisionMetric
            {
                Ts = 10_000L + i * 10L,
                LatencyMs = latency,
                Temperature = 42.5f + i * 0.1f,
                NodeId = nodeId
            });

            if (nodeId == 1 && i >= 10 && i <= 40)
            {
                expectedNode1Sum += latency;
                expectedNode1Count++;
            }
        }

        var compBuffers = new DoublePrecisionMetricCompactorBuffers(128);
        long seq = 0;
        Assert.True(DoublePrecisionMetricCompactor.CompactBatch(ring, ref seq, count, dir, compBuffers));

        string chunkFile = Path.Combine(dir, "chunk_0.glacier");
        var qBuffers = new DoublePrecisionMetricQueryBuffers(128);

        double filteredAvg = DoublePrecisionMetricQueryEngine.GetAverageLatencyMsForNodeId(
            chunkFile,
            targetNodeId: 1,
            startTimestamp: 10_000L + 10 * 10L,
            endTimestamp: 10_000L + 40 * 10L,
            qBuffers);

        Assert.Equal(expectedNode1Sum / expectedNode1Count, filteredAvg, precision: 12);

        double unfilteredAvg = DoublePrecisionMetricQueryEngine.GetAverageLatencyMs(chunkFile, qBuffers);
        Assert.True(unfilteredAvg > 1.0 && unfilteredAvg < 10.0);
    }

    [Fact]
    public void ChronoGenerator_UnsupportedDecimalMetric_EmitsCHRONO001Error()
    {
        string source = """
            using Glacier.Chrono.Storage;

            namespace TestNs;

            [ChronoTable]
            public struct BadMetricTable
            {
                [Timestamp]
                public long Ts;

                [Metric]
                public decimal BadVal;
            }
            """;

        var syntaxTree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source);
        var refs = new[]
        {
            Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(ChronoTableAttribute).Assembly.Location),
            Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(System.Runtime.AssemblyTargetedPatchBandAttribute).Assembly.Location),
        };
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "Chrono001TestAsm",
            new[] { syntaxTree },
            refs,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));

        var generator = new Glacier.Chrono.Generator.ChronoGenerator();
        Microsoft.CodeAnalysis.GeneratorDriver driver = Microsoft.CodeAnalysis.CSharp.CSharpGeneratorDriver.Create(generator);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics);

        var chrono001 = Assert.Single(diagnostics, d => d.Id == "CHRONO001");
        Assert.Equal(Microsoft.CodeAnalysis.DiagnosticSeverity.Error, chrono001.Severity);
        Assert.Contains("BadVal", chrono001.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("decimal", chrono001.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void ChronoGenerator_AllValidationDiagnostics_EmitChrono002ThroughChrono006()
    {
        string source = """
            using Glacier.Chrono.Storage;

            namespace DiagNs;

            [ChronoTable]
            public struct MissingTimestampTable
            {
                [Metric] public float Cpu;
            }

            [ChronoTable]
            public struct DuplicateTimestampTable
            {
                [Timestamp] public long Ts1;
                [Timestamp] public long Ts2;
                [Metric] public float Cpu;
            }

            [ChronoTable]
            public struct WrongTimestampTypeTable
            {
                [Timestamp] public double Ts;
                [Metric] public float Cpu;
            }

            [ChronoTable]
            public struct WrongCategoryTypeTable
            {
                [Timestamp] public long Ts;
                [Metric] public float Cpu;
                [Category] public string DeviceName;
            }

            [ChronoTable]
            public struct GenericTable<T>
            {
                [Timestamp] public long Ts;
                [Metric] public float Cpu;
            }

            public class Enclosing
            {
                [ChronoTable]
                private struct PrivateNestedTable
                {
                    [Timestamp] public long Ts;
                    [Metric] public float Cpu;
                }
            }
            """;

        var syntaxTree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source);
        var refs = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(a.Location))
            .ToArray();

        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "ChronoDiagTestAsm",
            new[] { syntaxTree },
            refs,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary,
                allowUnsafe: false));

        var generator = new Glacier.Chrono.Generator.ChronoGenerator();
        Microsoft.CodeAnalysis.GeneratorDriver driver = Microsoft.CodeAnalysis.CSharp.CSharpGeneratorDriver.Create(generator);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var genDiagnostics);

        Assert.Single(genDiagnostics, d => d.Id == "CHRONO002" && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Single(genDiagnostics, d => d.Id == "CHRONO003" && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Single(genDiagnostics, d => d.Id == "CHRONO004" && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Single(genDiagnostics, d => d.Id == "CHRONO005" && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Equal(2, genDiagnostics.Count(d => d.Id == "CHRONO006" && d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));

        // Verify valid compilation in AllowUnsafeBlocks=false assembly produces zero errors/warnings
        string validSource = """
            using Glacier.Chrono.Storage;

            namespace SafeNs
            {
                [ChronoTable]
                public struct SafeSensorRow
                {
                    [Timestamp] public long Ts;
                    [Metric] public float Temp;
                    [Category] public int Zone;
                }
            }
            """;
        var safeComp = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "SafeConsumerAsm",
            new[] { Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(validSource) },
            refs,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(
                Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary,
                allowUnsafe: false));

        Microsoft.CodeAnalysis.GeneratorDriver safeDriver = Microsoft.CodeAnalysis.CSharp.CSharpGeneratorDriver.Create(new Glacier.Chrono.Generator.ChronoGenerator());
        safeDriver.RunGeneratorsAndUpdateCompilation(safeComp, out var safeOutComp, out var safeGenDiags);
        Assert.Empty(safeGenDiags);

        using var peStream = new MemoryStream();
        var emitResult = safeOutComp.Emit(peStream);
        Assert.True(emitResult.Success, string.Join(Environment.NewLine, emitResult.Diagnostics.Select(d => d.ToString())));
    }

    [Fact]
    public void GeneratedTables_SameNameAcrossNamespacesNestedAndInternal_ExecuteEndToEnd()
    {
        // Multi-namespace same struct name
        string alphaDir = Path.Combine(_testDir, "alpha");
        var alphaRing = new HotRingBuffer<global::ChronoGenMultiNs.Alpha.SharedNameRow>(32);
        for (int i = 0; i < 16; i++) alphaRing.Write(new global::ChronoGenMultiNs.Alpha.SharedNameRow { Ts = 100L + i, Value = 10f + i });
        long alphaSeq = 0;
        Assert.True(global::ChronoGenMultiNs.Alpha.SharedNameRowCompactor.CompactBatch(alphaRing, ref alphaSeq, 16, alphaDir, new global::ChronoGenMultiNs.Alpha.SharedNameRowCompactorBuffers(16)));
        Assert.Equal(17.5, global::ChronoGenMultiNs.Alpha.SharedNameRowQueryEngine.GetAverageValue(Path.Combine(alphaDir, "chunk_0.glacier"), new global::ChronoGenMultiNs.Alpha.SharedNameRowQueryBuffers(16)), 5);

        string betaDir = Path.Combine(_testDir, "beta");
        var betaRing = new HotRingBuffer<global::ChronoGenMultiNs.Beta.SharedNameRow>(32);
        for (int i = 0; i < 16; i++) betaRing.Write(new global::ChronoGenMultiNs.Beta.SharedNameRow { Ts = 200L + i, Value = 100.0 + i * 2.0 });
        long betaSeq = 0;
        Assert.True(global::ChronoGenMultiNs.Beta.SharedNameRowCompactor.CompactBatch(betaRing, ref betaSeq, 16, betaDir, new global::ChronoGenMultiNs.Beta.SharedNameRowCompactorBuffers(16)));
        Assert.Equal(115.0, global::ChronoGenMultiNs.Beta.SharedNameRowQueryEngine.GetAverageValue(Path.Combine(betaDir, "chunk_0.glacier"), new global::ChronoGenMultiNs.Beta.SharedNameRowQueryBuffers(16)), 10);

        // Nested structs in OuterContainerA & OuterContainerB
        string nestedADir = Path.Combine(_testDir, "nestedA");
        var nestedARing = new HotRingBuffer<OuterContainerA.NestedSensorRow>(32);
        for (int i = 0; i < 16; i++) nestedARing.Write(new OuterContainerA.NestedSensorRow { Ts = 10L + i, Reading = 5.0f + i, Zone = i % 2 });
        long nASeq = 0;
        Assert.True(OuterContainerA_NestedSensorRowCompactor.CompactBatch(nestedARing, ref nASeq, 16, nestedADir, new OuterContainerA_NestedSensorRowCompactorBuffers(16)));
        Assert.Equal(12.0, OuterContainerA_NestedSensorRowQueryEngine.GetAverageReadingForZone(Path.Combine(nestedADir, "chunk_0.glacier"), 0, new OuterContainerA_NestedSensorRowQueryBuffers(16)), 5);

        string nestedBDir = Path.Combine(_testDir, "nestedB");
        var nestedBRing = new HotRingBuffer<OuterContainerB.NestedSensorRow>(32);
        for (int i = 0; i < 16; i++) nestedBRing.Write(new OuterContainerB.NestedSensorRow { Ts = 10L + i, Reading = 50.0 + i, Zone = i % 2 });
        long nBSeq = 0;
        Assert.True(OuterContainerB_NestedSensorRowCompactor.CompactBatch(nestedBRing, ref nBSeq, 16, nestedBDir, new OuterContainerB_NestedSensorRowCompactorBuffers(16)));
        Assert.Equal(58.0, OuterContainerB_NestedSensorRowQueryEngine.GetAverageReadingForZone(Path.Combine(nestedBDir, "chunk_0.glacier"), 1, new OuterContainerB_NestedSensorRowQueryBuffers(16)), 10);

        // Internal struct
        string intDir = Path.Combine(_testDir, "internal");
        var intRing = new HotRingBuffer<InternalTelemetryRow>(32);
        for (int i = 0; i < 8; i++) intRing.Write(new InternalTelemetryRow { Ts = 1000L + i, Load = 42.0f, HostId = 7 });
        long intSeq = 0;
        Assert.True(InternalTelemetryRowCompactor.CompactBatch(intRing, ref intSeq, 8, intDir, new InternalTelemetryRowCompactorBuffers(8)));
        Assert.Equal(42.0, InternalTelemetryRowQueryEngine.GetAverageLoadForHostId(Path.Combine(intDir, "chunk_0.glacier"), 7, new InternalTelemetryRowQueryBuffers(8)), 5);
    }

    [Fact]
    public void GeneratedCompactorAndQueryEngine_V3ZoneMap_AlpSupport_V2Compat_AndCorruptOffsets()
    {
        Assert.Equal(3u, DoublePrecisionMetricCompactor.FormatVersion);
        Assert.Equal(128, DoublePrecisionMetricCompactor.HeaderSize);

        string dir = Path.Combine(_testDir, "gen_v3_alp");
        const int count = 32;
        var ring = new HotRingBuffer<DoublePrecisionMetric>(64);
        double expectedLatSum = 0.0;
        double expectedTempSum = 0.0;
        int expectedNode0Count = 0;

        for (int i = 0; i < count; i++)
        {
            double lat = 1.25 + i * 0.5;
            float temp = 20.5f + i * 0.25f;
            int node = i % 2;
            ring.Write(new DoublePrecisionMetric { Ts = 5000L + i, LatencyMs = lat, Temperature = temp, NodeId = node });
            if (node == 0)
            {
                expectedLatSum += lat;
                expectedTempSum += temp;
                expectedNode0Count++;
            }
        }

        var compBuf = new DoublePrecisionMetricCompactorBuffers(count);
        long seq = 0;
        Assert.True(DoublePrecisionMetricCompactor.CompactBatch(ring, ref seq, count, dir, compBuf, useAlp: true));
        Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

        string chunkFile = Path.Combine(dir, "chunk_0.glacier");
        Assert.True(DoublePrecisionMetricCompactor.TryReadMetricZoneMap(
            chunkFile,
            out double minLat, out double maxLat,
            out double minTemp, out double maxTemp,
            out int minNode, out int maxNode));
        Assert.Equal(1.25, minLat, 12);
        Assert.Equal(1.25 + (count - 1) * 0.5, maxLat, 12);
        Assert.Equal(20.5, minTemp, 5);
        Assert.Equal(20.5 + (count - 1) * 0.25, maxTemp, 5);
        Assert.Equal(0, minNode);
        Assert.Equal(1, maxNode);

        // Verify ALP magic was actually written for float & double metrics
        byte[] raw = File.ReadAllBytes(chunkFile);
        long latOffset = BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(40, 8));
        long tempOffset = BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(52, 8));
        Assert.Equal(AlpCompressor.Magic, BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan((int)latOffset, 4)));
        Assert.Equal(AlpCompressor.Magic, BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan((int)tempOffset, 4)));

        // Stray .tmp file ignored by directory query
        File.WriteAllBytes(Path.Combine(dir, "chunk_0.glacier.stray.tmp"), new byte[] { 9, 9, 9 });

        var qBuf = new DoublePrecisionMetricQueryBuffers(count);
        Assert.Equal(expectedLatSum / expectedNode0Count,
            DoublePrecisionMetricQueryEngine.GetAverageLatencyMsForNodeIdInDirectory(dir, 0, 5000L, 6000L, qBuf), 12);
        Assert.Equal(expectedTempSum / expectedNode0Count,
            DoublePrecisionMetricQueryEngine.GetAverageTemperatureForNodeId(chunkFile, 0, qBuf), 5);

        // Legacy v2 compatibility: rewrite version field to 2 (v2 readers ignore trailing bytes)
        string v2Chunk = Path.Combine(_testDir, "legacy_v2.glacier");
        byte[] v2Bytes = (byte[])raw.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(v2Bytes.AsSpan(4, 4), 2u);
        File.WriteAllBytes(v2Chunk, v2Bytes);
        Assert.False(DoublePrecisionMetricCompactor.TryReadMetricZoneMap(v2Chunk, out _, out _, out _, out _, out _, out _));
        Assert.Equal(expectedLatSum / expectedNode0Count,
            DoublePrecisionMetricQueryEngine.GetAverageLatencyMsForNodeId(v2Chunk, 0, qBuf), 12);

        // Corrupt column offset/length -> InvalidDataException in generated QueryEngine
        string badOffsetChunk = Path.Combine(_testDir, "gen_bad_offset.glacier");
        byte[] badBytes = (byte[])raw.Clone();
        BinaryPrimitives.WriteInt32LittleEndian(badBytes.AsSpan(48, 4), raw.Length + 50);
        File.WriteAllBytes(badOffsetChunk, badBytes);
        Assert.Throws<InvalidDataException>(() => DoublePrecisionMetricQueryEngine.GetAverageLatencyMs(badOffsetChunk, qBuf));
    }
}
