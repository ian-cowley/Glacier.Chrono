using System;
using System.Buffers.Binary;

namespace Glacier.Chrono.Compression;

/// <summary>
/// Stack-allocated big-endian bit-stream writer operating over a caller-provided <see cref="Span{T}"/>.
/// </summary>
public ref struct BitWriter
{
    private readonly Span<byte> _destination;
    private int _byteIndex;
    private ulong _accumulator;
    private int _bitCount; // Number of bits in the accumulator (0 to 7)

    /// <summary>Gets the total number of bytes written (including any partially filled final byte).</summary>
    public int BytesWritten => _byteIndex + (_bitCount > 0 ? 1 : 0);

    /// <summary>Gets the total number of bits written so far.</summary>
    public int BitsWritten => _byteIndex * 8 + _bitCount;

    /// <summary>
    /// Initializes a new <see cref="BitWriter"/> targeting <paramref name="destination"/>.
    /// </summary>
    /// <param name="destination">Output byte span.</param>
    public BitWriter(Span<byte> destination)
    {
        _destination = destination;
        _byteIndex = 0;
        _accumulator = 0;
        _bitCount = 0;
    }

    /// <summary>Writes a single bit (the least-significant bit of <paramref name="bit"/>).</summary>
    /// <param name="bit">Bit value (0 or 1).</param>
    public void WriteBit(int bit)
    {
        WriteBits((ulong)(bit & 1), 1);
    }

    /// <summary>Writes the lowest <paramref name="count"/> bits of <paramref name="value"/>.</summary>
    /// <param name="value">Source integer containing the bits to write.</param>
    /// <param name="count">Number of bits to write (0 to 64).</param>
    public void WriteBits(ulong value, int count)
    {
        if ((uint)count > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Bit count must be between 0 and 64.");
        }

        if (count == 0) return;

        // Mask value to ensure no junk bits above the requested count
        ulong mask = count == 64 ? ulong.MaxValue : (1UL << count) - 1;
        value &= mask;

        if (count > 64 - _bitCount)
        {
            // Split cleanly across the 64-bit accumulator boundary (_bitCount is 1..7)
            int space = 64 - _bitCount;
            int rem = count - space;

            if (_byteIndex + 8 > _destination.Length)
            {
                throw new InvalidOperationException("Buffer overflow: Destination span is too small.");
            }

            _accumulator |= value >> rem;
            BinaryPrimitives.WriteUInt64BigEndian(_destination.Slice(_byteIndex, 8), _accumulator);
            _byteIndex += 8;
            _accumulator = (value & ((1UL << rem) - 1)) << (64 - rem);
            _bitCount = rem;
            return;
        }

        _accumulator |= value << (64 - _bitCount - count);
        _bitCount += count;

        while (_bitCount >= 8)
        {
            if (_byteIndex >= _destination.Length)
            {
                throw new InvalidOperationException("Buffer overflow: Destination span is too small.");
            }
            _destination[_byteIndex++] = (byte)(_accumulator >> 56);
            _accumulator <<= 8;
            _bitCount -= 8;
        }
    }

    /// <summary>Flushes any remaining buffered bits into the final output byte.</summary>
    public void Flush()
    {
        if (_bitCount > 0)
        {
            if (_byteIndex >= _destination.Length)
            {
                throw new InvalidOperationException("Buffer overflow: Destination span is too small during flush.");
            }
            _destination[_byteIndex++] = (byte)(_accumulator >> 56);
            _accumulator = 0;
            _bitCount = 0;
        }
    }
}

/// <summary>
/// Stack-allocated big-endian bit-stream reader operating over a <see cref="ReadOnlySpan{T}"/>.
/// </summary>
public ref struct BitReader
{
    private readonly ReadOnlySpan<byte> _source;
    private int _byteIndex;
    private ulong _accumulator;
    private int _bitsLeft; // Number of bits remaining in the accumulator

    /// <summary>Gets the total number of bits read from the stream so far.</summary>
    public int BitsRead => _byteIndex * 8 - _bitsLeft;

    /// <summary>
    /// Initializes a new <see cref="BitReader"/> reading from <paramref name="source"/>.
    /// </summary>
    /// <param name="source">Input compressed byte span.</param>
    public BitReader(ReadOnlySpan<byte> source)
    {
        _source = source;
        _byteIndex = 0;
        _accumulator = 0;
        _bitsLeft = 0;
    }

    private void Refill()
    {
        int bytesToLoad = Math.Min(8, _source.Length - _byteIndex);
        if (bytesToLoad == 0) return;

        ulong val = 0;
        for (int i = 0; i < bytesToLoad; i++)
        {
            val = (val << 8) | _source[_byteIndex + i];
        }
        _byteIndex += bytesToLoad;

        _accumulator = val << (64 - bytesToLoad * 8);
        _bitsLeft = bytesToLoad * 8;
    }

    /// <summary>Reads a single bit from the stream.</summary>
    /// <returns>The next bit (<c>0</c> or <c>1</c>).</returns>
    public int ReadBit()
    {
        return (int)ReadBits(1);
    }

    /// <summary>Reads <paramref name="count"/> bits (0 to 64) from the stream.</summary>
    /// <param name="count">Number of bits to read.</param>
    /// <returns>Unsigned integer holding the read bits in the least-significant positions.</returns>
    public ulong ReadBits(int count)
    {
        if ((uint)count > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Bit count must be between 0 and 64.");
        }

        if (count == 0) return 0;

        ulong result = 0;
        int remaining = count;

        while (remaining > 0)
        {
            if (_bitsLeft == 0)
            {
                Refill();
                if (_bitsLeft == 0)
                {
                    throw new InvalidOperationException("Read overflow: Attempted to read past the end of the source span.");
                }
            }

            int bitsToTake = Math.Min(remaining, _bitsLeft);

            // Extract the top 'bitsToTake' from the accumulator (guard against C# << 64 shift masking)
            ulong val = _accumulator >> (64 - bitsToTake);
            result = bitsToTake == 64 ? val : (result << bitsToTake) | val;

            _accumulator = bitsToTake == 64 ? 0UL : _accumulator << bitsToTake;
            _bitsLeft -= bitsToTake;
            remaining -= bitsToTake;
        }

        return result;
    }
}
