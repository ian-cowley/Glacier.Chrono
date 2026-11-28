# Glacier.Chrono Benchmarks

All measurements below were collected in Release configuration on this workstation using the `Glacier.Chrono.Benchmarks` suite.

## Test Environment

| Component | Specification |
| :--- | :--- |
| CPU | AMD Ryzen AI 9 HX 370 (12C/24T Zen 5, AVX-512) |
| Discrete GPU | NVIDIA GeForce RTX 4060 Laptop GPU (8 GB GDDR6, `sm_89`) |
| Integrated GPU | AMD Radeon 890M Graphics (16 CUs, RDNA 3.5 `gfx1150`) |
| Memory | 31 GB |
| Operating System | Windows 11 (`10.0.26300.0`) |
| .NET Runtime | .NET 10.0.15 (`.NET SDK 11.0.100`, Release x64) |

## Reproducing Locally

Run the default Release console benchmark suite:

```bash
dotnet run --project samples/Glacier.Chrono.Benchmarks/Glacier.Chrono.Benchmarks.csproj -c Release
```

Run BenchmarkDotNet microbenchmarks (`ChronoBenchmarks` with `[MemoryDiagnoser]`):

```bash
dotnet run --project samples/Glacier.Chrono.Benchmarks/Glacier.Chrono.Benchmarks.csproj -c Release -- --bdn --filter *
```

## Executed Release Results (Console Suite)

### 1. Lock-Free `HotRingBuffer<TelemetryRow>` Ingest

| Scenario | Rows | Total Time | Throughput | Latency |
| :--- | :--- | :--- | :--- | :--- |
| Multi-threaded ingest (`8` producer threads) | `4,000,000` | `445.20 ms` | `8.98 M rows/sec` | `111.3 ns/row` |
| Single-threaded ingest (`1` producer thread) | `1,000,000` | `44.60 ms` | `22.42 M rows/sec` | `44.6 ns/row` |

### 2. Columnar Codecs & SIMD Query Scan (`50`-iteration average after warmup)

| Operation | Element Count | Mean Time | Notes |
| :--- | :--- | :--- | :--- |
| `GorillaCompressor.Compress` (float) | `100,000` | `0.608 ms` | `45.0f + 5 * sin(0.05i)` signal |
| `GorillaCompressor.Decompress` (float) | `100,000` | `0.721 ms` | IEEE-754 exact round-trip |
| `TimestampCompressor.Compress` (DoD) | `100,000` | `0.109 ms` | 1-second tick intervals |
| `TimestampCompressor.Decompress` (DoD) | `100,000` | `0.198 ms` | Exact 64-bit reconstruction |
| `IntegerRleCompressor.Compress` (RLE) | `100,000` | `0.344 ms` | `i % 4` category IDs |
| `IntegerRleCompressor.Decompress` (RLE) | `100,000` | `0.438 ms` | Exact `int32` reconstruction |
| `AlpCompressor.CompressFloat` | `65,535` | `0.797 ms` | `196,653 B` (`75.0%` of raw `float[65,535]`) |
| `AlpCompressor.DecompressFloat` | `65,535` | `0.270 ms` | Lossless float decoding |
| `QueryEngine.GetAverageCpuUsageForEntity` | `100,000` | `1.155 ms` | `.glacier` v3 MMF scan with entity `1` filter |

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
