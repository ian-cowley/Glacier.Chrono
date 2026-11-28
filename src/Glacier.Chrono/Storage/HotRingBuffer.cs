using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Glacier.Chrono.Storage;

/// <summary>
/// 64-byte cache-line padded sequence slot to eliminate false sharing across CPU cores.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 64)]
public struct PaddedSequence
{
    /// <summary>Sequence number stored in this padded slot.</summary>
    [FieldOffset(0)]
    public long Value;

    /// <summary>Initializes a new <see cref="PaddedSequence"/> with the given sequence value.</summary>
    /// <param name="value">Initial sequence number.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PaddedSequence(long value) => Value = value;
}

/// <summary>
/// 128-byte cache-line isolated cursor struct.
/// FieldOffset(64) guarantees that Value is isolated from object headers and preceding fields
/// by at least 64 bytes, and Size = 128 guarantees separation from subsequent fields.
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 128)]
public struct PaddedCursor
{
    /// <summary>Cursor position stored in this cache-line isolated slot.</summary>
    [FieldOffset(64)]
    public long Value;

    /// <summary>Initializes a new <see cref="PaddedCursor"/> with the given cursor position.</summary>
    /// <param name="value">Initial cursor position.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public PaddedCursor(long value) => Value = value;
}

/// <summary>
/// Lock-free, zero-allocation ring buffer for unmanaged telemetry records with cache-line isolation
/// and multi-producer / multi-consumer sequence tracking.
/// </summary>
/// <typeparam name="T">Unmanaged element type stored in the ring buffer.</typeparam>
public class HotRingBuffer<T> where T : unmanaged
{
    private readonly T[] _buffer;
    private readonly PaddedSequence[] _writeSequences;
    private readonly PaddedSequence[] _readSequences;
    private readonly int _capacity;
    private readonly int _mask;

    // Explicitly isolated cursor structs:
    private PaddedCursor _writeCursor;
    private PaddedCursor _readProgress;
    private PaddedCursor _consumeCursor;

    /// <summary>Gets the power-of-two capacity of the ring buffer.</summary>
    public int Capacity => _capacity;

    /// <summary>Gets the current monotonic write cursor (next sequence to be claimed by a writer).</summary>
    public long WriteCursor => Volatile.Read(ref _writeCursor.Value);

    /// <summary>Gets the highest contiguous committed read sequence (<c>-1</c> before any commit).</summary>
    public long ReadProgress => Volatile.Read(ref _readProgress.Value);

    /// <summary>
    /// Initializes a new <see cref="HotRingBuffer{T}"/> with capacity rounded up to the next power of two.
    /// </summary>
    /// <param name="capacity">Minimum requested element capacity (must be positive).</param>
    public HotRingBuffer(int capacity)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), "Capacity must be greater than zero.");

        _capacity = RoundToPowerOfTwo(capacity);
        _mask = _capacity - 1;
        _buffer = new T[_capacity];
        _writeSequences = new PaddedSequence[_capacity];
        _readSequences = new PaddedSequence[_capacity];

        _writeCursor.Value = 0;
        _readProgress.Value = -1L;
        _consumeCursor.Value = 0;

        for (int i = 0; i < _capacity; i++)
        {
            _writeSequences[i].Value = -1L;
            _readSequences[i].Value = -1L;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int RoundToPowerOfTwo(int value)
    {
        int power = 1;
        while (power < value)
        {
            power <<= 1;
            if (power < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "Requested capacity is too large.");
            }
        }
        return power;
    }

    /// <summary>
    /// Writes an item to the ring buffer in a lock-free, concurrent manner with bounded spin-wait.
    /// Throws TimeoutException if the buffer remains full beyond the timeout.
    /// </summary>
    public void Write(in T item)
    {
        if (!TryWrite(in item, TimeSpan.FromSeconds(10), CancellationToken.None))
        {
            throw new TimeoutException("Timed out waiting for free slot in HotRingBuffer.");
        }
    }

    /// <summary>
    /// Writes an item to the ring buffer with explicit timeout and cancellation token.
    /// Throws <see cref="TimeoutException"/> if the buffer remains full beyond <paramref name="timeout"/>,
    /// or <see cref="OperationCanceledException"/> if <paramref name="cancellationToken"/> is canceled.
    /// </summary>
    public void Write(in T item, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (!TryWrite(in item, timeout, cancellationToken))
        {
            throw new TimeoutException("Timed out waiting for free slot in HotRingBuffer.");
        }
    }

    /// <summary>
    /// Attempts to write an item to the ring buffer within the specified timeout.
    /// Employs bounded spin-wait and verifies both reader progress and slot readiness prior to advancing the write cursor,
    /// guaranteeing that neither timeout nor cancellation can orphan a sequence slot.
    /// Returns <see langword="true"/> if written successfully; <see langword="false"/> if timed out.
    /// Throws <see cref="OperationCanceledException"/> if <paramref name="cancellationToken"/> is canceled.
    /// </summary>
    /// <param name="item">Item to write into the ring buffer.</param>
    /// <param name="timeout">Maximum wait duration, <see cref="TimeSpan.Zero"/>, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    public bool TryWrite(in T item, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be non-negative or Timeout.InfiniteTimeSpan.");
        }

        bool isInfinite = timeout == Timeout.InfiniteTimeSpan;
        bool isZero = timeout == TimeSpan.Zero;
        long startTimestamp = (isInfinite || isZero) ? 0L : Stopwatch.GetTimestamp();

        SpinWait spinner = default;

        // Reserve sequence atomically ONLY when both free capacity and previous-cycle slot completion are confirmed.
        // Timeout and cancellation occur strictly before _writeCursor is incremented so no sequence is ever orphaned.
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            long currentWriteCursor = Volatile.Read(ref _writeCursor.Value);
            long currentReadProgress = Volatile.Read(ref _readProgress.Value);

            int index = (int)(currentWriteCursor & _mask);
            long expectedSequence = currentWriteCursor - _capacity;
            if (expectedSequence < 0) expectedSequence = -1L;

            // Wait if ring buffer is full OR previous-lap writer on this slot has not yet committed
            if (currentWriteCursor - _capacity > currentReadProgress ||
                Volatile.Read(ref _writeSequences[index].Value) != expectedSequence)
            {
                if (!isInfinite && (isZero || Stopwatch.GetElapsedTime(startTimestamp) >= timeout))
                {
                    return false;
                }
                spinner.SpinOnce();
                continue;
            }

            // Attempt CAS to claim sequence; upon winning, immediately write payload and publish sequence
            if (Interlocked.CompareExchange(ref _writeCursor.Value, currentWriteCursor + 1, currentWriteCursor) == currentWriteCursor)
            {
                _buffer[index] = item;
                Volatile.Write(ref _writeSequences[index].Value, currentWriteCursor);
                return true;
            }
        }
    }

    /// <summary>
    /// Tries to read a batch of items starting at <paramref name="startSequence"/> from the ring buffer.
    /// Returns <see langword="true"/> if all items in the requested sequence range are fully written and remain stable
    /// across the read pass; otherwise returns <see langword="false"/>.
    /// Throws <see cref="ArgumentOutOfRangeException"/> if <paramref name="startSequence"/> is negative
    /// or <paramref name="destination"/> length exceeds ring buffer capacity.
    /// </summary>
    /// <param name="startSequence">Non-negative starting sequence number.</param>
    /// <param name="destination">Destination span receiving the batch items.</param>
    public bool TryReadBatch(long startSequence, Span<T> destination)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startSequence);

        if (destination.Length > _capacity)
        {
            throw new ArgumentOutOfRangeException(nameof(destination), "Batch size cannot exceed ring buffer capacity.");
        }

        if (destination.IsEmpty) return true;

        int batchSize = destination.Length;

        // Pass 1: Verify all sequences in the batch are fully written
        for (int i = 0; i < batchSize; i++)
        {
            long targetSequence = startSequence + i;
            int index = (int)(targetSequence & _mask);
            if (Volatile.Read(ref _writeSequences[index].Value) != targetSequence)
            {
                return false;
            }
        }

        // Pass 2: Copy data from the ring buffer to the destination span
        for (int i = 0; i < batchSize; i++)
        {
            long targetSequence = startSequence + i;
            int index = (int)(targetSequence & _mask);
            destination[i] = _buffer[index];
        }

        // Pass 3: Re-verify slot sequences to detect torn reads from premature external CommitReadProgress calls
        Thread.MemoryBarrier();
        for (int i = 0; i < batchSize; i++)
        {
            long targetSequence = startSequence + i;
            int index = (int)(targetSequence & _mask);
            if (Volatile.Read(ref _writeSequences[index].Value) != targetSequence)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Tries to read a batch of items starting at <paramref name="startSequence"/> within the specified timeout,
    /// bounding spin-waits if a writer stalls.
    /// </summary>
    /// <param name="startSequence">Non-negative starting sequence number.</param>
    /// <param name="destination">Destination span receiving the batch items.</param>
    /// <param name="timeout">Maximum wait duration, <see cref="TimeSpan.Zero"/>, or <see cref="Timeout.InfiniteTimeSpan"/>.</param>
    /// <param name="cancellationToken">Optional cancellation token.</param>
    public bool TryReadBatch(long startSequence, Span<T> destination, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startSequence);

        if (destination.Length > _capacity)
        {
            throw new ArgumentOutOfRangeException(nameof(destination), "Batch size cannot exceed ring buffer capacity.");
        }

        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be non-negative or Timeout.InfiniteTimeSpan.");
        }

        if (destination.IsEmpty)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }

        bool isInfinite = timeout == Timeout.InfiniteTimeSpan;
        bool isZero = timeout == TimeSpan.Zero;
        long startTimestamp = (isInfinite || isZero) ? 0L : Stopwatch.GetTimestamp();
        SpinWait spinner = default;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (TryReadBatch(startSequence, destination))
            {
                return true;
            }

            if (!isInfinite && (isZero || Stopwatch.GetElapsedTime(startTimestamp) >= timeout))
            {
                return false;
            }

            spinner.SpinOnce();
        }
    }

    /// <summary>
    /// Lock-free multi-consumer batch claim: atomically claims the next contiguous <paramref name="destination"/>-sized
    /// batch if all slots are written, copies them into <paramref name="destination"/>, and returns the claimed
    /// <paramref name="startSequence"/>. Callers must call <see cref="CommitReadRange"/> after finishing with the slots.
    /// </summary>
    /// <param name="destination">Destination span sized to the desired batch length.</param>
    /// <param name="startSequence">Receives the starting sequence number of the claimed batch.</param>
    public bool TryConsumeBatch(Span<T> destination, out long startSequence)
    {
        if (destination.Length > _capacity)
        {
            throw new ArgumentOutOfRangeException(nameof(destination), "Batch size cannot exceed ring buffer capacity.");
        }

        if (destination.IsEmpty)
        {
            startSequence = Volatile.Read(ref _consumeCursor.Value);
            return true;
        }

        int batchSize = destination.Length;
        while (true)
        {
            long currentConsume = Volatile.Read(ref _consumeCursor.Value);

            bool allReady = true;
            for (int i = 0; i < batchSize; i++)
            {
                long targetSequence = currentConsume + i;
                int index = (int)(targetSequence & _mask);
                if (Volatile.Read(ref _writeSequences[index].Value) != targetSequence)
                {
                    allReady = false;
                    break;
                }
            }

            if (!allReady)
            {
                startSequence = 0;
                return false;
            }

            if (Interlocked.CompareExchange(ref _consumeCursor.Value, currentConsume + batchSize, currentConsume) == currentConsume)
            {
                for (int i = 0; i < batchSize; i++)
                {
                    long targetSequence = currentConsume + i;
                    int index = (int)(targetSequence & _mask);
                    destination[i] = _buffer[index];
                }

                Thread.MemoryBarrier();

                for (int i = 0; i < batchSize; i++)
                {
                    long targetSequence = currentConsume + i;
                    int index = (int)(targetSequence & _mask);
                    if (Volatile.Read(ref _writeSequences[index].Value) != targetSequence)
                    {
                        throw new InvalidOperationException("Ring buffer slot was overwritten while consuming batch.");
                    }
                }

                startSequence = currentConsume;
                return true;
            }
        }
    }

    /// <summary>
    /// Commits the read progress to the specified sequence, allowing slots up to this sequence to be overwritten.
    /// </summary>
    /// <param name="sequence">Highest sequence number that has been consumed.</param>
    public void CommitReadProgress(long sequence)
    {
        // Only advance the read progress monotonically
        long current = Volatile.Read(ref _readProgress.Value);
        while (sequence > current)
        {
            long original = Interlocked.CompareExchange(ref _readProgress.Value, sequence, current);
            if (original == current)
            {
                break;
            }
            current = original;
        }
    }

    /// <summary>
    /// Records completion of a consumed range <c>[startSequence, startSequence + count - 1]</c> and advances
    /// <see cref="ReadProgress"/> strictly across contiguous completed slots without skipping earlier unread ranges.
    /// </summary>
    /// <param name="startSequence">Non-negative starting sequence of the completed batch.</param>
    /// <param name="count">Number of consecutive sequences completed (between 0 and <see cref="Capacity"/>).</param>
    public void CommitReadRange(long startSequence, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(startSequence);
        ArgumentOutOfRangeException.ThrowIfNegative(count);

        if (count > _capacity)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Count cannot exceed ring buffer capacity.");
        }

        if (count == 0)
        {
            return;
        }

        for (int i = 0; i < count; i++)
        {
            long seq = startSequence + i;
            int index = (int)(seq & _mask);
            Volatile.Write(ref _readSequences[index].Value, seq);
        }

        // Advance _readProgress strictly across contiguous committed slots
        while (true)
        {
            long current = Volatile.Read(ref _readProgress.Value);
            long next = current + 1;
            if (Volatile.Read(ref _readSequences[(int)(next & _mask)].Value) != next)
            {
                break;
            }

            long target = next;
            for (int step = 1; step < _capacity; step++)
            {
                long candidate = next + step;
                if (Volatile.Read(ref _readSequences[(int)(candidate & _mask)].Value) != candidate)
                {
                    break;
                }
                target = candidate;
            }

            Interlocked.CompareExchange(ref _readProgress.Value, target, current);
        }
    }
}
