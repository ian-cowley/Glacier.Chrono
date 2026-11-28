# Glacier.Chrono Architecture

`Glacier.Chrono` pairs a lock-free row-oriented ingestion ring (`HotRingBuffer<T>`) with columnar compaction (`Compactor` / source-generated compactors), bit-packed codecs, zone-map header pruning, and memory-mapped SIMD scans.

## End-to-End Pipeline

```
  Producer Threads ──► HotRingBuffer<T> (AoS, PaddedCursor/PaddedSequence)
                              │
                              ▼  Sort by [Timestamp] + AoS-to-SoA transpose
                       Columnar Spans (long[] Ts, float/double[] Metrics, int[] Categories)
                              │
         ┌────────────────────┼────────────────────┐
         ▼                    ▼                    ▼
  TimestampCompressor   Gorilla / ALP       IntegerRleCompressor
     (Delta-of-Delta)   (XOR / Decimal)           (RLE)
         │                    │                    │
         └────────────────────┼────────────────────┘
                              ▼
             Atomic chunk_<seq>.glacier (128B v3 Header)
                              │
                              ▼
       Stackalloc Header Zone-Map Check ──► Disjoint? Skip chunk in O(1)
                              │
                              ▼
       MemoryMappedFile (MappedFileRegion) + Vector.Widen<double> SIMD Scan
```

## 1. Lock-Free Ingestion (`HotRingBuffer<T>`)

`HotRingBuffer<T>` (`where T : unmanaged`) isolates producer and consumer state across CPU cache lines:

- **`PaddedCursor` (`Size = 128`, `[FieldOffset(64)]`)**: Separates `_writeCursor`, `_readProgress`, and `_consumeCursor` from managed object headers and adjacent fields across 64-byte and 128-byte spatial prefetcher boundaries.
- **`PaddedSequence` (`Size = 64`, `[FieldOffset(0)]`)**: Gives every ring slot its own 64-byte sequence counter so concurrent writers and consumers do not suffer false sharing.
- **Poison-Free Reservation (`TryWrite`)**: Before executing `Interlocked.CompareExchange` on `_writeCursor`, `TryWrite` checks both remaining buffer capacity (`currentWriteCursor - _capacity <= currentReadProgress`) and prior-lap slot publication (`Volatile.Read(ref _writeSequences[index].Value) == expectedSequence`). Timeouts and cancellations return before claiming a sequence, preventing orphaned sequence holes.
- **Consistent Batch Reads (`TryReadBatch` / `TryConsumeBatch`)**: Validates slot readiness across all target indices before copying payloads, re-verifies sequence numbers after a `Thread.MemoryBarrier()` to catch torn overwrites, and commits consumer progress either monotonically (`CommitReadProgress`) or out-of-order with contiguous advance (`CommitReadRange`).

## 2. `.glacier` v3 Chunk Layout

`Compactor.CompactBatch` produces atomic `.glacier` files by writing into a temporary file opened with `FileOptions.WriteThrough`, calling `fs.Flush(flushToDisk: true)`, and atomically renaming via `File.Move(..., overwrite: true)`.

For `TelemetryRow` (`FormatVersion = 3`), `HeaderSize = (40 + 3 * 12 + 63) & ~63 = 128` bytes (`stackalloc`-safe on every query):

| Byte Range | Type | Field | Description |
| :--- | :--- | :--- | :--- |
| `0..4` | `uint32` | `Magic` | `0x48434C47` (`'GLCH'` little-endian) |
| `4..8` | `uint32` | `FormatVersion` | `3` (dynamic generated tables align `(40 + 12K + 63) & ~63`) |
| `8..12` | `int32` | `RowCount` | Number of rows stored in the chunk |
| `12..20` | `int64` | `MinTimestamp` | Minimum timestamp in chunk (zone-map lower bound) |
| `20..28` | `int64` | `MaxTimestamp` | Maximum timestamp in chunk (zone-map upper bound) |
| `28..36` | `int64` | `TimestampOffset` | Byte offset of compressed timestamp column (`128` on v3) |
| `36..40` | `int32` | `TimestampLength` | Compressed byte length of timestamp column |
| `40..52` | `int64+int32` | `CpuOffset` / `CpuLen` | CPU column offset and length (`Gorilla` or `'ALP1'`) |
| `52..64` | `int64+int32` | `MemOffset` / `MemLen` | Memory column offset and length (`Gorilla` or `'ALP1'`) |
| `64..76` | `int64+int32` | `EntityOffset` / `EntityLen` | Entity ID RLE column offset and length |
| `76..116` | `double*4 + int32*2` | `MetricZoneMaps` | `MinCpu`, `MaxCpu`, `MinMem`, `MaxMem`, `MinEntity`, `MaxEntity` |
| `116..128` | `byte[12]` | `Padding` | Zeroed 64-byte alignment padding |

## 3. Compression Internals

- **`BitWriter` / `BitReader` (`ref struct`)**: 64-bit register accumulator supporting `0..64` bit widths at arbitrary `0..7` bit offsets, splitting cross-word writes cleanly without C# shift-mask wrap bugs (`x << 64`).
- **`TimestampCompressor` (Delta-of-Delta)**: Writes `t0` (64 bits) and `d0 = t1 - t0` (64 bits) with `unchecked` modular arithmetic, then encodes subsequent `dod` values using `'0'` (1 bit for `0`), `'10'` (9 bits), `'110'` (12 bits), `'1110'` (16 bits), or `'1111'` + 64 raw bits.
- **`GorillaCompressor` (IEEE-754 XOR)**: Writes raw 32-bit float bit patterns (`BitConverter.SingleToUInt32Bits`), reusing matching XOR leading/trailing zero windows when narrower than the prior window and validating window bounds during decompression (`InvalidDataException` on malformed streams).
- **`AlpCompressor` (ALP & ALP_RD)**: Writes a fixed 48-byte `'ALP1'` header (magic, mode `Raw`/`AlpFloat`/`AlpDouble`/`AlpRdDouble`/`Constant`, decimal exponent, bit-width, element count, exception count, frame-of-reference bases, and raw IEEE-754 zone-map min/max bits), searches optimal decimal exponents on up to 128 strided samples, packs delta integers, and appends verbatim exception indices and bit patterns. When `QueryEngine` reads a metric column, it checks for the `'ALP1'` magic header and dispatches transparently between `AlpCompressor` and `GorillaCompressor`.
- **`IntegerRleCompressor`**: Encodes 32-bit integer sequences as singletons (`0` + 32-bit value) and runs (`1` + 32-bit value + 32-bit run length).

## 4. Query Execution & Source Generator

- **Three-Stage Pruning (`QueryEngine.ScanChunk`)**:
  1. Reads `HeaderSize` bytes via `RandomAccess.Read` into a `stackalloc` span. Disjoint chunks (`maxTimestamp < startTimestamp || minTimestamp > endTimestamp`) return immediately without creating a memory mapping.
  2. Creates `MappedFileRegion` (read-only `MemoryMappedFile` view with bounds validation against `minOffset = HeaderSize`). If `minTimestamp >= startTimestamp && maxTimestamp <= endTimestamp`, timestamp decompression is skipped completely; otherwise `Timestamps` is binary-searched (`LowerBound`/`UpperBound`) to `[startIndex, endIndex)`.
  3. Aggregates projected `float` spans with `System.Numerics.Vector<float>` masked by `Vector.Equals` / `Vector.ConditionalSelect` and widened via `Vector.Widen` into `Vector<double>` accumulators (`sumLow`, `sumHigh`) so long scans keep full `double` precision.
- **Roslyn Incremental Generator (`Glacier.Chrono.Generator`)**: Registers `ForAttributeWithMetadataName("Glacier.Chrono.Storage.ChronoTableAttribute", ...)` targeting `StructDeclarationSyntax` with value-equatable models (`ChronoTableModel`) so builds only regenerate code when an annotated struct changes. Supports `0` or more `[Category]` columns and arbitrary `[Metric]` column counts (`float` and `double`).

### Credits

Developed by Ian Cowley, Antigravity (Google DeepMind) and Claude.
