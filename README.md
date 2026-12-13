![Glacier.Chrono Banner](assets/banner.jpg)

# Glacier.Chrono

[![License: MIT](https://img.shields.io/badge/License-MIT-0891b2.svg)](LICENSE)
[![.NET 10+](https://img.shields.io/badge/.NET-10%2B-512bd4.svg)](https://dotnet.microsoft.com/)
[![Native AOT](https://img.shields.io/badge/Native%20AOT-Ready-brightgreen.svg)](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)
[![NuGet Version](https://img.shields.io/nuget/v/Glacier.Chrono.svg)](https://www.nuget.org/packages/Glacier.Chrono/)
[![NuGet Downloads](https://img.shields.io/nuget/dt/Glacier.Chrono.svg)](https://www.nuget.org/packages/Glacier.Chrono/)
[![Website](https://img.shields.io/badge/Website-glaciersoftware.dev-06b6d4.svg)](https://glaciersoftware.dev/)
[![Glacier Ecosystem](https://img.shields.io/badge/Glacier-Ecosystem-0891b2.svg)](https://github.com/ian-cowley/Glacier.Ecosystem)

`Glacier.Chrono` is an embedded time-series storage and query engine for .NET 10+ that runs inside your application process with no external time-series server or ORM overhead. Annotate an unmanaged C# `struct` with `[ChronoTable]`, write telemetry rows concurrently from worker threads, and query compressed `.glacier` chunk files directly from memory-mapped spans.

At compile time, `Glacier.Chrono.Generator` emits zero-reflection compactors and SIMD query engines tailored to your struct. At runtime, `HotRingBuffer<T>` isolates producer and consumer cursors across 128-byte cache-line boundaries, while Delta-of-Delta timestamps, Gorilla XOR or ALP floats, RLE categories, and `stackalloc` zone-map headers prune out-of-range chunks in `O(1)`.

![Glacier.Chrono Overview](assets/overview.jpg)

## Quick Start

Install from NuGet (bundles `Glacier.Chrono.Generator` automatically under `analyzers/dotnet/cs`):

```bash
dotnet add package Glacier.Chrono
```

Define a `[ChronoTable]` struct, ingest rows into `HotRingBuffer<T>`, compact to a `.glacier` chunk, and run a pruned query:

```csharp
using System;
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

var ringBuffer = new HotRingBuffer<SystemMetric>(capacity: 16_384);
long baseTicks = DateTime.UtcNow.Date.Ticks;

for (int i = 0; i < 1_000; i++)
{
    var row = new SystemMetric { Time = baseTicks + (i * TimeSpan.TicksPerSecond), CpuTemp = 45.0f + (i % 10) * 0.1f, ServerId = i % 4 };
    ringBuffer.Write(in row);
}

long nextSequence = 0;
var compBuffers = new SystemMetricCompactorBuffers(maxBatchSize: 1_000);
SystemMetricCompactor.CompactBatch(ringBuffer, ref nextSequence, 1_000, "./glacier_data", compBuffers);

var queryBuffers = new SystemMetricQueryBuffers(maxBatchSize: 1_000);
double avg = SystemMetricQueryEngine.GetAverageCpuTempForServerId("./glacier_data/chunk_0.glacier", targetServerId: 1, queryBuffers);
```

## Key Capabilities

| Area | What It Does | Implementation Details |
| :--- | :--- | :--- |
| **Lock-Free Ingest** | Concurrent multi-producer `HotRingBuffer<T>` with timeouts and batch claims | `PaddedCursor` (128B) + `PaddedSequence` (64B) prevent false sharing |
| **Source-Generated Schemas** | `[ChronoTable]` over any unmanaged `struct` (`[Timestamp]`, `[Metric]`, `[Category]`) | Zero-reflection Roslyn incremental generator (`Glacier.Chrono.Generator`) |
| **Columnar Compression** | Delta-of-Delta timestamps, Gorilla XOR, ALP / `ALP_RD` floats, RLE categories | Delegates to `Glacier.Storage.Encoding.AlpCompressor` when paired |
| **Zone-Map SIMD Scans** | `O(1)` chunk skipping via `[MinTimestamp, MaxTimestamp]` headers | `RandomAccess.Read` into `stackalloc` + `Vector<double>` accumulators |

## Benchmarks

Measured in `Release` on Windows 11 with `.NET 10.0.15` and an AMD Ryzen AI 9 HX 370 (`Glacier.Chrono.Benchmarks` console suite):

| Workload | Measured Time | Notes |
| :--- | :--- | :--- |
| `HotRingBuffer<TelemetryRow>` ingest (`8` threads, `4,000,000` rows) | `445.20 ms` | `8.98 M rows/sec` (`111.3 ns/row`) |
| `HotRingBuffer<TelemetryRow>` ingest (`1` thread, `1,000,000` rows) | `44.60 ms` | `22.42 M rows/sec` |
| `TimestampCompressor` DoD compress / decompress (`100k` values) | `0.109 ms` / `0.198 ms` | 64-bit timestamps |
| `GorillaCompressor` / `AlpCompressor` (`100k` / `65,535` floats) | `0.608 ms` / `0.797 ms` | ALP hits `0.270 ms` decompress (`75.0%` size) |
| `QueryEngine.GetAverageCpuUsageForEntity` (`100k` rows) | `1.155 ms` | `.glacier` v3 MMF + SIMD scan |

See [Benchmark Report](docs/benchmarks.md) for machine specs and BenchmarkDotNet reproduction commands.

## Go Deeper

- [Tutorial 01: Getting Started](docs/tutorials/01_getting_started.md) — build a telemetry recorder, compact chunks, and query time ranges
- [User Manual](docs/manual.md) — schema attributes, ring buffer APIs, compaction, codecs, and querying
- [Architecture](docs/architecture.md) — `.glacier` v3 binary header layout, lock-free slot state machine, and SIMD scan pipeline
- [Benchmarks](docs/benchmarks.md) and [Changelog](CHANGELOG.md) — Release timings and version notes
- [Demo App](samples/Glacier.Chrono.Demo/Glacier.Chrono.Demo.csproj) — runnable sample application

## Part of the Glacier Ecosystem

`Glacier.Chrono` sits in Pillar 1 of the [Glacier Ecosystem](https://github.com/ian-cowley/Glacier.Ecosystem) for high-frequency telemetry and time-series workloads:

- [Glacier.Storage](https://github.com/ian-cowley/Glacier.Storage) — provides the shared `AlpCompressor` codec when compiled together
- [Glacier.Formats](https://github.com/ian-cowley/Glacier.Formats) — Parquet v1, Snappy, and Arrow IPC codecs for archival export
- [Glacier.Polaris](https://github.com/ian-cowley/Glacier.Polaris) — columnar DataFrames for ad-hoc joins and rolling analytics
- [Glacier.Plot](https://github.com/ian-cowley/Glacier.Plot) — GPU/SIMD 2D plotting engine for high-density time-series traces

## Credits & Support

Created by **Ian Cowley** — **[Glacier Software](https://glaciersoftware.dev/)** · MIT License ([LICENSE](LICENSE))  
Developed with Antigravity (Google DeepMind) and Claude.

- **Website & Docs:** [glaciersoftware.dev](https://glaciersoftware.dev/)
- **All Repositories:** [github.com/ian-cowley](https://github.com/ian-cowley)
- **GitHub Sponsors:** [github.com/sponsors/ian-cowley](https://github.com/sponsors/ian-cowley)
- **Buy Me a Coffee:** [buymeacoffee.com/glaciersoftware](https://buymeacoffee.com/glaciersoftware)
