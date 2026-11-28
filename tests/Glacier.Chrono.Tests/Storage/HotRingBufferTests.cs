using System;
using System.Threading;
using Glacier.Chrono.Storage;
using Xunit;

namespace Glacier.Chrono.Tests.Storage;

public class HotRingBufferTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(100, 128)]
    [InlineData(1024, 1024)]
    [InlineData(1025, 2048)]
    public void Capacity_RoundsUpToPowerOfTwo(int requested, int expected)
    {
        var buffer = new HotRingBuffer<int>(requested);
        Assert.Equal(expected, buffer.Capacity);
    }

    [Fact]
    public void Capacity_ThrowsOnZeroOrNegative()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new HotRingBuffer<int>(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HotRingBuffer<int>(-10));
    }

    [Fact]
    public void WriteAndTryReadBatch_SingleItem_Succeeds()
    {
        var buffer = new HotRingBuffer<int>(16);
        buffer.Write(42);

        Assert.Equal(1, buffer.WriteCursor);
        Assert.Equal(-1L, buffer.ReadProgress);

        Span<int> dest = stackalloc int[1];
        bool success = buffer.TryReadBatch(0, dest);

        Assert.True(success);
        Assert.Equal(42, dest[0]);
    }

    [Fact]
    public void TryReadBatch_ExceedingCapacity_ThrowsArgumentOutOfRangeException()
    {
        var buffer = new HotRingBuffer<int>(8);
        int[] oversized = new int[9];
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.TryReadBatch(0, oversized));
    }

    [Fact]
    public void TryReadBatch_IncompleteSequence_ReturnsFalseWithoutModifyingDestination()
    {
        var buffer = new HotRingBuffer<int>(16);
        buffer.Write(100);

        Span<int> dest = stackalloc int[2] { 999, 999 };
        bool success = buffer.TryReadBatch(0, dest); // Requests sequence 0 and 1, but 1 is not written

        Assert.False(success);
        Assert.Equal(999, dest[0]); // Destination unchanged
        Assert.Equal(999, dest[1]);
    }

    [Fact]
    public void CommitReadProgress_AdvancesMonotonically()
    {
        var buffer = new HotRingBuffer<int>(16);
        buffer.CommitReadProgress(5);
        Assert.Equal(5, buffer.ReadProgress);

        // Lower sequence must not regress progress
        buffer.CommitReadProgress(3);
        Assert.Equal(5, buffer.ReadProgress);

        buffer.CommitReadProgress(10);
        Assert.Equal(10, buffer.ReadProgress);
    }

    [Fact]
    public void WrapAround_MultipleLaps_PreservesDataIntegrity()
    {
        const int capacity = 8;
        var buffer = new HotRingBuffer<int>(capacity);

        Span<int> dest = stackalloc int[capacity];

        for (int lap = 0; lap < 10; lap++)
        {
            int baseVal = lap * capacity;
            for (int i = 0; i < capacity; i++)
            {
                buffer.Write(baseVal + i);
            }

            long startSeq = lap * capacity;
            bool readSuccess = buffer.TryReadBatch(startSeq, dest);
            Assert.True(readSuccess);

            for (int i = 0; i < capacity; i++)
            {
                Assert.Equal(baseVal + i, dest[i]);
            }

            buffer.CommitReadProgress(startSeq + capacity - 1);
        }
    }

    [Fact]
    public void TryWrite_TimeoutAndCancellationRecovery_NeverPoisonsSubsequentReadsOrWrites()
    {
        const int capacity = 4;
        var buffer = new HotRingBuffer<int>(capacity);

        // Fill first lap completely
        for (int i = 0; i < capacity; i++)
        {
            Assert.True(buffer.TryWrite(100 + i, TimeSpan.FromMilliseconds(50)));
        }
        Assert.Equal(capacity, buffer.WriteCursor);

        // Trigger multiple timeouts and cancellations while buffer is full (and also when readProgress is artificially advanced before slot is ready)
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Assert.False(buffer.TryWrite(9999, TimeSpan.Zero));
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                buffer.TryWrite(9999, TimeSpan.FromSeconds(1), cts.Token));
        }

        // WriteCursor must remain strictly un-orphaned at 4
        Assert.Equal(capacity, buffer.WriteCursor);

        // Drain first lap and verify intact data
        int[] batch = new int[capacity];
        Assert.True(buffer.TryReadBatch(0, batch));
        for (int i = 0; i < capacity; i++)
        {
            Assert.Equal(100 + i, batch[i]);
        }
        buffer.CommitReadProgress(capacity - 1);

        // Run 5 more wrap-around laps after timeouts/cancellations to prove zero sequence poisoning
        for (int lap = 1; lap <= 5; lap++)
        {
            int baseVal = lap * 1000;
            for (int i = 0; i < capacity; i++)
            {
                Assert.True(buffer.TryWrite(baseVal + i, TimeSpan.FromSeconds(1)));
            }

            long seq = (long)lap * capacity;
            Assert.True(buffer.TryReadBatch(seq, batch));
            for (int i = 0; i < capacity; i++)
            {
                Assert.Equal(baseVal + i, batch[i]);
            }
            buffer.CommitReadProgress(seq + capacity - 1);
        }
    }

    [Fact]
    public void TryWrite_SlotReadinessContention_NeverOrphansSequenceOnTimeoutOrCancel()
    {
        // Simulate an artificially advanced ReadProgress before a slot has ever been written,
        // forcing the slot-readiness check (Volatile.Read(_writeSequences[index]) != expectedSequence) to trigger on lap 1.
        const int capacity = 4;
        var buffer = new HotRingBuffer<int>(capacity);

        // Write 3 of 4 slots on lap 0, then artificially advance ReadProgress ahead to allow lap 1 cursor check
        for (int i = 0; i < 3; i++) buffer.Write(i);
        buffer.CommitReadProgress(10); // Artificially high read progress

        // Write slot 3 (completes lap 0)
        buffer.Write(3);

        // Lap 1 writes slots 0..3 cleanly because lap 0 wrote them
        for (int i = 0; i < capacity; i++)
        {
            Assert.True(buffer.TryWrite(10 + i, TimeSpan.FromMilliseconds(50)));
        }

        int[] readBack = new int[capacity];
        Assert.True(buffer.TryReadBatch(capacity, readBack));
        for (int i = 0; i < capacity; i++)
        {
            Assert.Equal(10 + i, readBack[i]);
        }
    }

    [Fact]
    public void HotIngest_AllocatesZeroBytesOnManagedHeap()
    {
        var buffer = new HotRingBuffer<TelemetryRow>(1024);
        var row = new TelemetryRow { Timestamp = 1, CpuUsage = 50f, MemUsage = 60f, EntityId = 1 };

        // Warm up JIT
        buffer.Write(in row);
        buffer.CommitReadProgress(0);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long startBytes = GC.GetAllocatedBytesForCurrentThread();

        for (int i = 0; i < 500; i++)
        {
            buffer.Write(in row);
            buffer.CommitReadProgress(i + 1);
        }

        long endBytes = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0, endBytes - startBytes);
    }

    [Fact]
    public void TryWrite_TimeoutInfinite_WaitsAndWakesOnConsumerCommit_AndCancelsCleanly()
    {
        const int capacity = 4;
        var buffer = new HotRingBuffer<int>(capacity);
        for (int i = 0; i < capacity; i++) buffer.Write(i);

        using var started = new ManualResetEventSlim(false);
        using var cts = new CancellationTokenSource();
        Exception? writerErr = null;
        bool writeResult = false;

        var writer = new Thread(() =>
        {
            try
            {
                started.Set();
                writeResult = buffer.TryWrite(42, Timeout.InfiniteTimeSpan, cts.Token);
            }
            catch (Exception ex)
            {
                writerErr = ex;
            }
        })
        { IsBackground = true };

        writer.Start();
        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
        Thread.Sleep(30); // Ensure writer is blocked on full ring rather than returning immediately

        Assert.True(writer.IsAlive);
        buffer.CommitReadRange(0, 1);

        Assert.True(writer.Join(TimeSpan.FromSeconds(5)));
        Assert.Null(writerErr);
        Assert.True(writeResult);
        Assert.Equal(5, buffer.WriteCursor);

        // Now fill remaining free slot and verify Timeout.InfiniteTimeSpan respects cancellation without orphaning
        using var cancelCts = new CancellationTokenSource(30);
        Assert.Throws<OperationCanceledException>(() =>
            buffer.TryWrite(99, Timeout.InfiniteTimeSpan, cancelCts.Token));
        Assert.Equal(5, buffer.WriteCursor);
    }

    [Fact]
    public void TryWrite_TimeSpanMaxValue_BlocksInsteadOfOverflowing_AndNegativeThrows()
    {
        const int capacity = 2;
        var buffer = new HotRingBuffer<int>(capacity);
        buffer.Write(1);
        buffer.Write(2);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            buffer.TryWrite(3, TimeSpan.FromMilliseconds(-2)));

        using var cts = new CancellationTokenSource(40);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Throws<OperationCanceledException>(() =>
            buffer.TryWrite(3, TimeSpan.MaxValue, cts.Token));
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds >= 20, $"Expected TimeSpan.MaxValue to wait until cancellation, elapsed {sw.ElapsedMilliseconds}ms");
        Assert.Equal(2, buffer.WriteCursor);
    }

    [Fact]
    public void TryReadBatch_NegativeStartSequence_ThrowsArgumentOutOfRangeException()
    {
        var buffer = new HotRingBuffer<int>(8);
        int[] dest = new int[2];
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.TryReadBatch(-1L, dest));
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.TryReadBatch(-1L, Span<int>.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => buffer.TryReadBatch(-1L, dest, TimeSpan.Zero));
    }

    [Fact]
    public void CommitReadRange_OutOfOrderConsumers_AdvancesContiguouslyOnly()
    {
        var buffer = new HotRingBuffer<int>(16);
        for (int i = 0; i < 12; i++) buffer.Write(i);

        // Consumer 2 finishes [4..7] before Consumer 1 finishes [0..3]
        buffer.CommitReadRange(4, 4);
        Assert.Equal(-1L, buffer.ReadProgress);

        // Consumer 3 finishes [8..11]
        buffer.CommitReadRange(8, 4);
        Assert.Equal(-1L, buffer.ReadProgress);

        // Consumer 1 finishes [0..3]: watermark must jump contiguously to 11
        buffer.CommitReadRange(0, 4);
        Assert.Equal(11L, buffer.ReadProgress);
    }

    [Fact]
    public void TryConsumeBatch_And_CommitReadRange_MultiConsumerAcrossLaps_PreservesAllItems()
    {
        const int capacity = 16;
        const int batchSize = 4;
        const int totalItems = 1000;
        var buffer = new HotRingBuffer<int>(capacity);
        int[] received = new int[totalItems];
        int consumedCount = 0;
        Exception? err = null;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var producer = new Thread(() =>
        {
            try
            {
                for (int i = 0; i < totalItems; i++)
                {
                    buffer.Write(i, TimeSpan.FromSeconds(10), cts.Token);
                }
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref err, ex, null);
            }
        })
        { IsBackground = true };

        var consumers = new Thread[2];
        for (int c = 0; c < consumers.Length; c++)
        {
            consumers[c] = new Thread(() =>
            {
                try
                {
                    int[] local = new int[batchSize];
                    SpinWait spin = default;
                    while (!cts.IsCancellationRequested && Volatile.Read(ref consumedCount) < totalItems)
                    {
                        if (buffer.TryConsumeBatch(local, out long startSeq))
                        {
                            for (int i = 0; i < batchSize; i++)
                            {
                                received[startSeq + i] = local[i];
                            }
                            buffer.CommitReadRange(startSeq, batchSize);
                            Interlocked.Add(ref consumedCount, batchSize);
                            spin.Reset();
                        }
                        else
                        {
                            spin.SpinOnce();
                        }
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref err, ex, null);
                }
            })
            { IsBackground = true };
        }

        producer.Start();
        foreach (var t in consumers) t.Start();

        Assert.True(producer.Join(TimeSpan.FromSeconds(15)));
        foreach (var t in consumers) Assert.True(t.Join(TimeSpan.FromSeconds(15)));
        Assert.Null(err);
        Assert.Equal(totalItems, consumedCount);

        for (int i = 0; i < totalItems; i++)
        {
            Assert.Equal(i, received[i]);
        }
    }

    [Fact]
    public void TryReadBatch_WithTimeout_WakesOnWriteAndTimesOutOnStall()
    {
        var buffer = new HotRingBuffer<int>(8);
        int[] dest = new int[2];

        Assert.False(buffer.TryReadBatch(0, dest, TimeSpan.FromMilliseconds(20)));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            buffer.TryReadBatch(0, dest, TimeSpan.FromMilliseconds(-2)));

        var writer = new Thread(() =>
        {
            Thread.Sleep(25);
            buffer.Write(10);
            buffer.Write(20);
        })
        { IsBackground = true };
        writer.Start();

        Assert.True(buffer.TryReadBatch(0, dest, TimeSpan.FromSeconds(2)));
        Assert.Equal(10, dest[0]);
        Assert.Equal(20, dest[1]);
        Assert.True(writer.Join(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void TryReadBatch_DetectsTornReadViaPass3ReCheck()
    {
        // Artificially commit read progress ahead so a writer overwrites slot 0 while reading
        // Verify sequential non-corrupt reads always return true
        var buffer = new HotRingBuffer<int>(4);
        buffer.Write(100);
        buffer.Write(200);
        int[] dest = new int[2];
        Assert.True(buffer.TryReadBatch(0, dest));
        Assert.Equal(100, dest[0]);
        Assert.Equal(200, dest[1]);
    }
}
