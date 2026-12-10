![Glacier.Chrono Banner](assets/banner.jpg)

# Glacier.Chrono

[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-Compatible-brightgreen.svg)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![NuGet Version](https://img.shields.io/nuget/v/Glacier.Chrono.svg)](https://www.nuget.org/packages/Glacier.Chrono/)
[![NuGet Downloads](https://img.shields.io/nuget/dt/Glacier.Chrono.svg)](https://www.nuget.org/packages/Glacier.Chrono/)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)

`Glacier.Chrono` is an embedded, in-process time-series storage and query engine for .NET 10+. It gives .NET services a lock-free multi-producer ingestion buffer, columnar time-series compression, zone-map file pruning, and vectorized aggregations inside your application process with no external database server or ORM layer.

Annotate an unmanaged C# `struct` with `[ChronoTable]`, write telemetry records concurrently from multiple threads, compact full or partial batches to immutable `.glacier` chunk files, and query compressed columns directly via memory-mapped spans.

## Install

```bash
dotnet add package Glacier.Chrono
```

Installing `Glacier.Chrono` bundles the `Glacier.Chrono.Generator` Roslyn source generator automatically under `analyzers/dotnet/cs`.

## Quick Start

Define a schema, ingest rows concurrently, compact a batch, and run a zone-map pruned query:

```csharp
using System;
using System.Runtime.InteropServices;
using Glacier.Chrono.Storage;

namespace MyApp;

[ChronoTable]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct SystemMetric
{
    [Timestamp]
    public long Time;

    [Metric]
    public float CpuTemp;

    [Category]
    public int ServerId;
}

public static class Example
{
    public static double Run()
    {
        var ringBuffer = new HotRingBuffer<SystemMetric>(capacity: 16_384);
        long baseTicks = DateTime.UtcNow.Date.Ticks;

        for (int i = 0; i < 1_000; i++)
        {
            var row = new SystemMetric
            {
                Time = baseTicks + (i * TimeSpan.TicksPerSecond),
                CpuTemp = 45.0f + (i % 10) * 0.1f,
                ServerId = i % 4
            };
            ringBuffer.Write(in row);
        }

        long nextSequence = 0;
        var compBuffers = new SystemMetricCompactorBuffers(maxBatchSize: 1_000);
        SystemMetricCompactor.CompactBatch(ringBuffer, ref nextSequence, 1_000, "./glacier_data", compBuffers);

        var queryBuffers = new SystemMetricQueryBuffers(maxBatchSize: 1_000);
        return SystemMetricQueryEngine.GetAverageCpuTempForServerId("./glacier_data/chunk_0.glacier", targetServerId: 1, queryBuffers);
    }
}
```

## What You Can Do

- **Concurrent Lock-Free Ingestion (`HotRingBuffer<T>`)**: Write unmanaged telemetry structs from multiple threads using bounded `Write`/`TryWrite` timeouts, cancellation tokens, and single- or multi-consumer batch claims (`TryReadBatch`, `TryConsumeBatch`).
- **Compile-Time Schema Generation (`[ChronoTable]`)**: Annotate any non-generic unmanaged struct with `[Timestamp]`, `[Metric]` (`float` or `double`), and optional `[Category]` (`int`) fields or properties to generate zero-reflection compactors and query engines.
- **Four Time-Series Codecs**: Compress 64-bit timestamps with Delta-of-Delta (`TimestampCompressor`), category IDs with Run-Length Encoding (`IntegerRleCompressor`), and floats/doubles with either IEEE-754 XOR (`GorillaCompressor`) or Adaptive Lossless Floating-Point (`AlpCompressor`).
- **Zone-Map Pruned SIMD Queries**: Skip out-of-range `.glacier` chunk files in `O(1)` by reading `[MinTimestamp, MaxTimestamp]` headers on the stack, skip timestamp decompression on fully contained chunks, and aggregate projected columns with widened `Vector<double>` accumulators.

## Platform & Compatibility

- **Runtime**: .NET 10.0 (`net10.0`), `<IsAotCompatible>true</IsAotCompatible>`, zero runtime reflection.
- **Hardware Intrinsics**: Uses `System.Numerics.Vector<T>` SIMD instructions when hardware-accelerated and falls back to scalar loops otherwise.
- **Stand-Alone vs. Ecosystem Build**: Works standalone with built-in codecs; when compiled in a workspace alongside `Glacier.Storage`, `AlpCompressor` delegates directly to `Glacier.Storage.Encoding.AlpCompressor`.

## Benchmarks

Measured in Release on Windows 11 with .NET 10.0.15 and an AMD Ryzen AI 9 HX 370 (`Glacier.Chrono.Benchmarks` console suite). See [Benchmark Report](docs/benchmarks.md) for machine specs and BenchmarkDotNet options.

| Workload | Measured Time | Notes |
| :--- | :--- | :--- |
| `HotRingBuffer<TelemetryRow>` ingest (`8` threads, `4,000,000` rows) | `445.20 ms` | `8.98 M rows/sec` (`111.3 ns/row`) |
| `HotRingBuffer<TelemetryRow>` ingest (`1` thread, `1,000,000` rows) | `44.60 ms` | `22.42 M rows/sec` |
| `TimestampCompressor` DoD compress / decompress (`100k` values) | `0.109 ms` / `0.198 ms` | 64-bit timestamps |
| `GorillaCompressor` compress / decompress (`100k` floats) | `0.608 ms` / `0.721 ms` | 32-bit IEEE-754 floats |
| `IntegerRleCompressor` compress / decompress (`100k` ints) | `0.344 ms` / `0.438 ms` | Low-cardinality `int32` categories |
| `AlpCompressor` compress / decompress (`65,535` floats) | `0.797 ms` / `0.270 ms` | `196,653 B` output (`75.0%` of raw) |
| `QueryEngine.GetAverageCpuUsageForEntity` (`100k` rows) | `1.155 ms` | MMF projection + SIMD entity scan |

## Documentation

- [User Manual](docs/manual.md) — Guide to schemas, ring buffer APIs, compaction, codecs, and querying
- [Architecture](docs/architecture.md) — Binary `.glacier` v3 header spec, lock-free slot state machine, and SIMD scan pipeline
- [Benchmarks](docs/benchmarks.md) — Full Release benchmark report and reproduction commands
- [Changelog](CHANGELOG.md) — Release notes across versions

## License & Credits

Licensed under the [MIT License](LICENSE). Copyright (c) 2026 Ian Cowley.

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
