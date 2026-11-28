; Unshipped analyzer releases
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|--------------------
CHRONO001 | Glacier.Chrono.Generator | Error | Unsupported [Metric] field type
CHRONO002 | Glacier.Chrono.Generator | Error | Missing [Timestamp] member on [ChronoTable]
CHRONO003 | Glacier.Chrono.Generator | Error | Duplicate [Timestamp] members on [ChronoTable]
CHRONO004 | Glacier.Chrono.Generator | Error | Unsupported [Timestamp] member type
CHRONO005 | Glacier.Chrono.Generator | Error | Unsupported [Category] member type
CHRONO006 | Glacier.Chrono.Generator | Error | Generic or inaccessible [ChronoTable] struct
