# Tutorial 01: Getting Started with Glacier.Chrono

This tutorial walks through defining a `[ChronoTable]` telemetry struct, writing rows concurrently to `HotRingBuffer<T>`, compacting a `.glacier` chunk, and running a zero-reflection SIMD query.

## Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download)

## Step 1: Create a Project and Install Glacier.Chrono

```bash
dotnet new console -n ChronoQuickstart
cd ChronoQuickstart
dotnet add package Glacier.Chrono
```

If developing inside a local repository clone, reference both the runtime library and analyzer:

```bash
dotnet add reference ../Glacier.Chrono/src/Glacier.Chrono/Glacier.Chrono.csproj
```

## Step 2: Annotate Your Telemetry Struct

`Glacier.Chrono.Generator` inspects `[ChronoTable]` structs at compile time and generates `SystemMetricCompactor`, `SystemMetricCompactorBuffers`, `SystemMetricQueryEngine`, and `SystemMetricQueryBuffers`:

```csharp
using System.Runtime.InteropServices;
using Glacier.Chrono.Storage;

[ChronoTable]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct SystemMetric
{
    [Timestamp] public long Time;
    [Metric] public float CpuTemp;
    [Category] public int ServerId;
}
```

## Step 3: Ingest, Compact, and Query

Write `1,000` samples into `HotRingBuffer<SystemMetric>`, compact them into `./chrono_data/chunk_0.glacier`, and compute the average temperature for `ServerId == 1`:

```csharp
var ringBuffer = new HotRingBuffer<SystemMetric>(capacity: 4_096);
long baseTicks = DateTime.UtcNow.Date.Ticks;

for (int i = 0; i < 1_000; i++)
{
    var sample = new SystemMetric
    {
        Time = baseTicks + (i * TimeSpan.TicksPerSecond),
        CpuTemp = 45.0f + (i % 10) * 0.25f,
        ServerId = i % 4
    };
    ringBuffer.Write(in sample);
}

long nextSeq = 0;
var compBuffers = new SystemMetricCompactorBuffers(maxBatchSize: 1_000);
SystemMetricCompactor.CompactBatch(ringBuffer, ref nextSeq, 1_000, "./chrono_data", compBuffers);

var queryBuffers = new SystemMetricQueryBuffers(maxBatchSize: 1_000);
double avg = SystemMetricQueryEngine.GetAverageCpuTempForServerId(
    "./chrono_data/chunk_0.glacier", targetServerId: 1, queryBuffers);

Console.WriteLine($"Average ServerId=1 CPU Temp: {avg:F2} C");
```

Run `dotnet run -c Release` or execute the bundled demo (`dotnet run --project samples/Glacier.Chrono.Demo/Glacier.Chrono.Demo.csproj -c Release`).

## Next Steps

- Read the [User Manual](../manual.md) for Gorilla vs. ALP metric codecs, multi-consumer ring buffers, and time-range queries.
- Inspect [Architecture](../architecture.md) for the `.glacier` v3 header layout and cache-line padding details.
- Check [Benchmarks](../benchmarks.md) for multi-threaded ingestion and codec throughput numbers.
