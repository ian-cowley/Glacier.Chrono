# Changelog

## v1.3.0 (2026-12-09)

- **Cold-Tier `.glacier` Chunk Archival (`ColdChunkArchiveCodec`):** Added opt-in Native AOT `ColdChunkArchiveCodec` (`GLCA` v1 header + 64-bit BLAKE3 integrity tag + `Glacier.Codec 1.7.0` `AdaptiveRangeCodec` Order-1/Order-0) for immutable cold `.glacier` chunks and atomic archive file round-trips while keeping hot paths (`HotRingBuffer`, `Compactor`, Gorilla, RLE, ALP) untouched.

## v1.2.1

- Added `AlpCompressor` and `AlpCompressionCodec` (`AlpFloat`, `AlpDouble`, `AlpRdDouble`, and `Constant` modes with `'ALP1'` 48-byte headers and zone-map bounds) plus optional `useAlp` compaction in `Compactor.CompactBatch` and transparent `QueryEngine` decompression.
- Extended `.glacier` chunk headers to `FormatVersion = 3` (`128` bytes aligned) storing per-metric min/max bounds (`Compactor.TryReadMetricZoneMap`).

## v1.1.0

- **Poison-Free `HotRingBuffer<T>` Slot Coordination**: Verifies free ring capacity and prior-lap slot readiness before advancing `_writeCursor`, preventing sequence holes when `TryWrite` times out or is canceled.
- **Full 64-Bit Unaligned `BitWriter` / `BitReader` & Hardened Codecs**: Supports `1..64`-bit writes and reads across any `0..7` alignment, explicit `unchecked` modular DoD arithmetic, and `InvalidDataException` validation on corrupt Gorilla streams.
- **Dynamic Chunk Headers & Zone-Map Range Queries**: Added `[MinTimestamp, MaxTimestamp]` `O(1)` chunk pruning, full-containment timestamp decompression bypass, binary-search overlap slicing, and `Vector.Widen` double-precision SIMD accumulators.
- **Partial-Batch Compaction & Bundled Source Generator**: Supports arbitrary partial tail batches, 0-category and wide multi-column `[ChronoTable]` structs, Native AOT compatibility, and bundled `Glacier.Chrono.Generator.dll` packaging.

## v1.0.1

- Added 128-byte padded `PaddedCursor` isolation for `HotRingBuffer<T>` to eliminate false sharing across producer and consumer cache lines.
- Added bounded spin-wait backoff and stress tests.
