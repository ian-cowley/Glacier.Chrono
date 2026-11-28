using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using Microsoft.Win32.SafeHandles;

namespace Glacier.Chrono.Query;

/// <summary>
/// Zero-copy read-only memory-mapped file region providing bounds-checked <see cref="ReadOnlySpan{T}"/> slices
/// without exposing unsafe pointer types to callers.
/// </summary>
public ref struct MappedFileRegion : IDisposable
{
    private MemoryMappedFile? _mmf;
    private MemoryMappedViewAccessor? _accessor;
    private nint _basePtr;
    private readonly long _length;
    private readonly long _minOffset;
    private bool _pointerAcquired;

    /// <summary>
    /// Maps the specified open <paramref name="handle"/> for zero-copy read-only slice access.
    /// </summary>
    /// <param name="handle">Open readable file handle (kept open when this region is disposed).</param>
    /// <param name="fileLength">Total length of the file in bytes.</param>
    /// <param name="minOffset">Minimum valid byte offset allowed by <see cref="GetSlice"/>.</param>
    public MappedFileRegion(SafeFileHandle handle, long fileLength, long minOffset = 0)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentOutOfRangeException.ThrowIfNegative(fileLength);
        ArgumentOutOfRangeException.ThrowIfNegative(minOffset);

        _length = fileLength;
        _minOffset = minOffset;
        _mmf = null;
        _accessor = null;
        _basePtr = 0;
        _pointerAcquired = false;

        if (fileLength == 0)
        {
            return;
        }

        try
        {
            _mmf = MemoryMappedFile.CreateFromFile(
                handle,
                mapName: null,
                capacity: 0,
                MemoryMappedFileAccess.Read,
                HandleInheritability.None,
                leaveOpen: true);

            _accessor = _mmf.CreateViewAccessor(0, fileLength, MemoryMappedFileAccess.Read);

            unsafe
            {
                byte* ptr = null;
                _accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);
                _pointerAcquired = true;
                if (ptr is null)
                {
                    throw new InvalidOperationException("Failed to acquire memory-mapped view pointer.");
                }

                _basePtr = (nint)(ptr + _accessor.PointerOffset);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Returns a zero-copy read-only byte span for the region <c>[offset, offset + length)</c>.
    /// </summary>
    /// <param name="offset">Byte offset within the mapped file.</param>
    /// <param name="length">Byte length of the slice.</param>
    /// <returns>A read-only span backed directly by the memory-mapped file.</returns>
    public ReadOnlySpan<byte> GetSlice(long offset, int length)
    {
        if (offset < _minOffset || length < 0 || offset > _length || length > _length - offset)
        {
            throw new InvalidDataException(
                $"Invalid chunk slice bounds: offset={offset}, length={length}, fileLength={_length}, minOffset={_minOffset}.");
        }

        if (length == 0)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        if (_basePtr == 0)
        {
            throw new ObjectDisposedException(nameof(MappedFileRegion));
        }

        unsafe
        {
            return new ReadOnlySpan<byte>((void*)(_basePtr + offset), length);
        }
    }

    /// <summary>
    /// Releases the acquired memory-mapped pointer and disposes the view accessor and mapping.
    /// </summary>
    public void Dispose()
    {
        if (_pointerAcquired && _accessor is not null)
        {
            _accessor.SafeMemoryMappedViewHandle.ReleasePointer();
            _pointerAcquired = false;
        }

        _basePtr = 0;

        _accessor?.Dispose();
        _accessor = null;

        _mmf?.Dispose();
        _mmf = null;
    }
}
