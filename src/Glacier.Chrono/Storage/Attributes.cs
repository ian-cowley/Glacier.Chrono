using System;

namespace Glacier.Chrono.Storage;

/// <summary>
/// Marks an unmanaged <see langword="struct"/> for compile-time generation of a strongly-typed
/// zero-allocation columnar compactor and SIMD query engine.
/// </summary>
[AttributeUsage(AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]
public sealed class ChronoTableAttribute : Attribute
{
}

/// <summary>
/// Marks the <see cref="long"/> timestamp field or property used for time-range sorting and zone-map pruning.
/// </summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = false, AllowMultiple = false)]
public sealed class TimestampAttribute : Attribute
{
}

/// <summary>
/// Marks a <see cref="float"/> or <see cref="double"/> metric field or property to be stored as a compressed column.
/// </summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = false, AllowMultiple = false)]
public sealed class MetricAttribute : Attribute
{
}

/// <summary>
/// Marks an <see cref="int"/> categorical identifier field or property used for SIMD-predicated filtering.
/// </summary>
[AttributeUsage(AttributeTargets.Field | AttributeTargets.Property, Inherited = false, AllowMultiple = false)]
public sealed class CategoryAttribute : Attribute
{
}
