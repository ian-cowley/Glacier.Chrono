using System;
using System.Runtime.InteropServices;

namespace Glacier.Chrono.Storage;

/// <summary>
/// Built-in 20-byte packed telemetry record for <see cref="Compactor"/> and <see cref="Query.QueryEngine"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct TelemetryRow : IComparable<TelemetryRow>
{
    /// <summary>64-bit timestamp for ordering and time-window pruning.</summary>
    public long Timestamp; // 8 bytes

    /// <summary>Single-precision CPU utilization metric.</summary>
    public float CpuUsage; // 4 bytes

    /// <summary>Single-precision memory utilization metric.</summary>
    public float MemUsage; // 4 bytes

    /// <summary>32-bit integer entity identifier.</summary>
    public int EntityId;   // 4 bytes

    /// <summary>
    /// Compares this row to <paramref name="other"/> by <see cref="Timestamp"/> ascending.
    /// </summary>
    /// <param name="other">Another <see cref="TelemetryRow"/> to compare against.</param>
    /// <returns>Standard signed comparison result.</returns>
    public int CompareTo(TelemetryRow other)
    {
        return Timestamp.CompareTo(other.Timestamp);
    }
}
