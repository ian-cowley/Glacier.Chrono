using System.Runtime.InteropServices;
using Glacier.Chrono.Storage;

namespace ChronoGenMultiNs.Alpha
{
    [ChronoTable]
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct SharedNameRow
    {
        [Timestamp] public long Ts;
        [Metric] public float Value;
    }
}

namespace ChronoGenMultiNs.Beta
{
    [ChronoTable]
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct SharedNameRow
    {
        [Timestamp] public long Ts;
        [Metric] public double Value;
    }
}
