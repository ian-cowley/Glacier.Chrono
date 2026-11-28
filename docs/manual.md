# Glacier.Chrono User Manual

This manual documents every public feature in `Glacier.Chrono` across lock-free ingestion, Roslyn source-generated schemas, columnar compaction, compression codecs, and memory-mapped SIMD queries.

## Table of Contents

1. [Defining Schemas with `[ChronoTable]`](#1-defining-schemas-with-chronotable)
2. [Lock-Free Ingestion (`HotRingBuffer<T>`)](#2-lock-free-ingestion-hotringbuffert)
3. [Columnar Compaction (`Compactor` & Generated Compactors)](#3-columnar-compaction-compactor--generated-compactors)
4. [Compression Codecs (`Glacier.Chrono.Compression`)](#4-compression-codecs-glacierchronocompression)
5. [Zone-Map Pruning & SIMD Queries (`QueryEngine` & `MappedFileRegion`)](#5-zone-map-pruning--simd-queries-queryengine--mappedfileregion)

---

## 1. Defining Schemas with `[ChronoTable]`

`Glacier.Chrono.Generator` inspects any non-generic `struct` annotated with `[ChronoTable]` (`Glacier.Chrono.Storage`) and emits `{StructName}Compactor`, `{StructName}CompactorBuffers`, `{StructName}QueryEngine`, and `{StructName}QueryBuffers`.

Supported member attributes (fields or auto-properties):
- `[Timestamp]` (**required, exact count = 1**): Must be type `long`. Used to sort each compacted batch ascending and populate chunk `[MinTimestamp, MaxTimestamp]` zone-map headers.
- `[Metric]` (**1 or more**): Must be type `float` or `double`.
- `[Category]` (**0 or more**): Must be type `int`. Generates filtered per-category query methods alongside unfiltered aggregations.

```csharp
using System.Runtime.InteropServices;
using Glacier.Chrono.Storage;

[ChronoTable]
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct SensorReading
{
    [Timestamp]
    public long TimestampTicks { get; set; }

    [Metric]
    public double Voltage { get; set; }

    [Metric]
    public float TemperatureC { get; set; }

    [Category]
    public int RackId { get; set; }
}
```

> Compiler diagnostics (`CHRONO001`–`CHRONO006`) report invalid `[Metric]`, `[Timestamp]`, or `[Category]` types, missing or duplicate timestamps, and generic or inaccessible structs at compile time.

For fixed 4-column telemetry (`Timestamp`, `CpuUsage`, `MemUsage`, `EntityId`), `Glacier.Chrono` also ships the built-in `TelemetryRow` struct paired with `Compactor` and `QueryEngine`.

---

## 2. Lock-Free Ingestion (`HotRingBuffer<T>`)

`HotRingBuffer<T>` accepts any `unmanaged` struct and rounds the requested capacity up to the next power of two:

```csharp
var buffer = new HotRingBuffer<TelemetryRow>(capacity: 65_536);

// Blocking bounded write (default 10s timeout; throws TimeoutException if full)
buffer.Write(in row);

// Explicit timeout + cancellation token
bool written = buffer.TryWrite(in row, TimeSpan.FromMilliseconds(250), cancellationToken);
```

Timeouts and cancellations are checked strictly *before* reserving a write cursor, so a stalled or canceled writer never leaves an unpopulated sequence slot that blocks downstream readers.

### Consumer Patterns

- **Single-Consumer Batch Read**:
  ```csharp
  var scratch = new TelemetryRow[4096];
  if (buffer.TryReadBatch(nextSeq, scratch))
  {
      // Process scratch...
      buffer.CommitReadProgress(nextSeq + scratch.Length - 1);
      nextSeq += scratch.Length;
  }
  ```
  `TryReadBatch` also has a timeout/cancellation overload: `TryReadBatch(startSequence, destination, timeout, cancellationToken)`.
- **Multi-Consumer Claim**:
  ```csharp
  if (buffer.TryConsumeBatch(scratch, out long startSeq))
  {
      // Process claimed range independently across worker threads...
      buffer.CommitReadRange(startSeq, scratch.Length);
  }
  ```
  `CommitReadRange` advances `ReadProgress` strictly across contiguous completed slots even when parallel consumers finish out of order.

---

## 3. Columnar Compaction (`Compactor` & Generated Compactors)

`Compactor.CompactBatch` reads `[nextSequence, nextSequence + batchSize)`, sorts rows in place by timestamp, pivots Array-of-Structs (AoS) into typed columnar spans, compresses each column, writes a temporary file with `FileOptions.WriteThrough` + `Flush(true)`, atomically moves it to `chunk_<seq>.glacier`, and commits `ReadProgress`.

```csharp
var compBuffers = new CompactorBuffers(maxBatchSize: 10_000);
long nextSeq = 0;

// Compress metric floats using Gorilla XOR (default)
bool ok = Compactor.CompactBatch(buffer, ref nextSeq, batchSize: 10_000, "./chunks", compBuffers);

// Compress metric floats using ALP when batchSize <= 65,535
bool okAlp = Compactor.CompactBatch(buffer, ref nextSeq, batchSize: 10_000, "./chunks", compBuffers, useAlp: true);
```

You can pass any `batchSize` from `1` up to `compBuffers.RowBuffer.Length` to flush partial tail batches on shutdown or time boundaries.

For custom `[ChronoTable]` schemas, call `SystemMetricCompactor.CompactBatch(...)` with `SystemMetricCompactorBuffers(maxBatchSize)`.

### Reading Metric Zone Maps Without Decompressing

Version 3 `TelemetryRow` chunks record min/max bounds for CPU usage, memory usage, and entity ID directly in the 128-byte header:

```csharp
if (Compactor.TryReadMetricZoneMap(
    "./chunks/chunk_0.glacier",
    out double minCpu,
    out double maxCpu,
    out double minMem,
    out double maxMem,
    out int minEntity,
    out int maxEntity))
{
    Console.WriteLine($"CPU range: [{minCpu}, {maxCpu}]");
}
```

---

## 4. Compression Codecs (`Glacier.Chrono.Compression`)

All codecs operate over spans and write into caller-owned destination buffers:

### `TimestampCompressor` (Delta-of-Delta)

Encodes sorted or arbitrary 64-bit `long` timestamps into compact bit-packed runs:

```csharp
int compressedBytes = TimestampCompressor.Compress(timestampsSpan, destBytes);
int decodedCount = TimestampCompressor.Decompress(destBytes.AsSpan(0, compressedBytes), outTimestampsSpan);
```

### `GorillaCompressor` (IEEE-754 XOR)

Preserves 32-bit `float` bit patterns identically (including `-0.0f`, subnormals, infinities, and `NaN` payloads) and rejects corrupt bit windows with `InvalidDataException`:

```csharp
int compressedBytes = GorillaCompressor.Compress(floatsSpan, destBytes);
int decodedCount = GorillaCompressor.Decompress(destBytes.AsSpan(0, compressedBytes), outFloatsSpan);
```

### `IntegerRleCompressor` (Run-Length Encoding)

Encodes repeated 32-bit `int` category identifiers with flag-prefixed singleton and run packets:

```csharp
int compressedBytes = IntegerRleCompressor.Compress(entityIdsSpan, destBytes);
int decodedCount = IntegerRleCompressor.Decompress(destBytes.AsSpan(0, compressedBytes), outEntityIdsSpan);
```

### `AlpCompressor` & `AlpCompressionCodec` (Adaptive Lossless Floating-Point)

Losslessly compresses blocks of up to `65,535` single-precision (`float`) or double-precision (`double`, including `ALP_RD` split left/right decimal mode) IEEE-754 numbers:

```csharp
int maxBytes = AlpCompressor.GetMaxCompressedLength(values.Length, sizeof(float));
Span<byte> compressed = new byte[maxBytes];

int written = AlpCompressor.CompressFloat(values, compressed, out int exceptionCount);
int read = AlpCompressor.DecompressFloat(compressed.Slice(0, written), restoredValues);
```

For `double` blocks, use `AlpCompressor.CompressDouble` and `AlpCompressor.DecompressDouble`, or instantiate `new AlpCompressionCodec()` (`IAlpCompressionCodec`) to return sized `byte[]` / `float[]` / `double[]` arrays. Inspect the 48-byte ALP header (including `Constant` mode and per-block IEEE-754 zone-map bounds) via `AlpCompressor.ReadHeader(...)`.

---

## 5. Zone-Map Pruning & SIMD Queries (`QueryEngine` & `MappedFileRegion`)

`QueryEngine` (and generated `{Struct}QueryEngine` classes) reuse pre-allocated `QueryBuffers` to inspect headers on the stack and map only matching column slices into virtual memory:

```csharp
var queryBuffers = new QueryBuffers(maxBatchSize: 10_000);

// O(1) header metadata inspection without mapping column pages
var (rowCount, minTs, maxTs) = QueryEngine.ReadChunkZoneMap("./chunks/chunk_0.glacier");

// Single-chunk and directory-wide CPU & memory averages
double avgCpuEntity = QueryEngine.GetAverageCpuUsageForEntity("./chunks/chunk_0.glacier", targetEntityId: 1, queryBuffers);
double avgCpuRange = QueryEngine.GetAverageCpuUsageInDirectory("./chunks", startTicks, endTicks, queryBuffers);
double avgMemEntityRange = QueryEngine.GetAverageMemUsageForEntityInDirectory("./chunks", targetEntityId: 1, startTicks, endTicks, queryBuffers);
```

### Safe Memory-Mapped Slicing (`MappedFileRegion`)

You can also use `MappedFileRegion` directly over a `SafeFileHandle` when building custom readers:

```csharp
using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
using var region = new MappedFileRegion(handle, RandomAccess.GetLength(handle), minOffset: Compactor.HeaderSize);
ReadOnlySpan<byte> columnSlice = region.GetSlice(offset, length);
```

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
