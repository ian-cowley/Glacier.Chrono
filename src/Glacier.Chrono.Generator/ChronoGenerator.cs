using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Glacier.Chrono.Generator;

[Generator]
public sealed class ChronoGenerator : IIncrementalGenerator
{
    private const string ChronoTableAttributeMetadataName = "Glacier.Chrono.Storage.ChronoTableAttribute";
    private const string StorageAttributeNamespace = "Glacier.Chrono.Storage";

    private static readonly DiagnosticDescriptor UnsupportedMetricTypeRule = new(
        id: "CHRONO001",
        title: "Unsupported [Metric] field type",
        messageFormat: "Metric '{0}' on [ChronoTable] has unsupported type '{1}'; only 'float' and 'double' are supported",
        category: "Glacier.Chrono.Generator",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor MissingTimestampRule = new(
        id: "CHRONO002",
        title: "Missing [Timestamp] member on [ChronoTable]",
        messageFormat: "ChronoTable '{0}' must define a field or property annotated with [Timestamp]",
        category: "Glacier.Chrono.Generator",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor DuplicateTimestampRule = new(
        id: "CHRONO003",
        title: "Duplicate [Timestamp] members on [ChronoTable]",
        messageFormat: "ChronoTable '{0}' defines multiple [Timestamp] members ('{1}'); only one [Timestamp] member is allowed",
        category: "Glacier.Chrono.Generator",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnsupportedTimestampTypeRule = new(
        id: "CHRONO004",
        title: "Unsupported [Timestamp] member type",
        messageFormat: "Timestamp '{0}' on [ChronoTable] '{1}' has unsupported type '{2}'; only 'long' is supported",
        category: "Glacier.Chrono.Generator",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnsupportedCategoryTypeRule = new(
        id: "CHRONO005",
        title: "Unsupported [Category] member type",
        messageFormat: "Category '{0}' on [ChronoTable] '{1}' has unsupported type '{2}'; only 'int' is supported",
        category: "Glacier.Chrono.Generator",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor GenericOrInaccessibleStructRule = new(
        id: "CHRONO006",
        title: "Generic or inaccessible [ChronoTable] struct",
        messageFormat: "ChronoTable '{0}' must be non-generic and accessible from its namespace",
        category: "Glacier.Chrono.Generator",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<ChronoTableModel?> tableModels = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                fullyQualifiedMetadataName: ChronoTableAttributeMetadataName,
                predicate: static (node, _) => node is StructDeclarationSyntax,
                transform: static (ctx, _) => ExtractModel(ctx))
            .Where(static m => m is not null);

        context.RegisterSourceOutput(tableModels, static (spc, model) =>
        {
            if (model is not null)
            {
                GenerateCodeForStruct(model, spc);
            }
        });
    }

    private static ChronoTableModel? ExtractModel(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetSymbol is not INamedTypeSymbol structSymbol)
        {
            return null;
        }

        string structName = structSymbol.Name;
        string ns = structSymbol.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : structSymbol.ContainingNamespace.ToDisplayString();

        var diagnostics = ImmutableArray.CreateBuilder<DiagnosticModel>();
        bool isGenericOrInaccessible = false;
        bool isPublic = true;

        var typeChain = new List<INamedTypeSymbol>();
        for (INamedTypeSymbol? curr = structSymbol; curr is not null; curr = curr.ContainingType)
        {
            typeChain.Add(curr);
            if (curr.IsGenericType)
            {
                isGenericOrInaccessible = true;
            }

            switch (curr.DeclaredAccessibility)
            {
                case Accessibility.Public:
                    break;
                case Accessibility.Internal:
                case Accessibility.ProtectedOrInternal:
                    isPublic = false;
                    break;
                default:
                    isGenericOrInaccessible = true;
                    break;
            }
        }

        typeChain.Reverse();
        string rowTypeRef = string.Join(".", typeChain.Select(static t => t.Name));
        string generatedPrefix = string.Join("_", typeChain.Select(static t => t.Name));
        string hintPrefixRaw = string.IsNullOrEmpty(ns) ? $"global.{rowTypeRef}" : $"{ns}.{rowTypeRef}";
        string hintName = SanitizeHintName(hintPrefixRaw) + "_Generated.g.cs";

        if (isGenericOrInaccessible)
        {
            diagnostics.Add(new DiagnosticModel(
                "CHRONO006",
                structName,
                null,
                null,
                structSymbol.Locations.FirstOrDefault()));
        }

        string? timestampField = null;
        var metrics = ImmutableArray.CreateBuilder<MetricFieldModel>();
        var categories = ImmutableArray.CreateBuilder<string>();

        foreach (ISymbol member in structSymbol.GetMembers())
        {
            ITypeSymbol? memberType = member switch
            {
                IFieldSymbol f => f.Type,
                IPropertySymbol p => p.Type,
                _ => null
            };
            if (memberType is null)
            {
                continue;
            }

            foreach (AttributeData attr in member.GetAttributes())
            {
                INamedTypeSymbol? attrClass = attr.AttributeClass;
                if (attrClass is null ||
                    attrClass.ContainingNamespace.IsGlobalNamespace ||
                    attrClass.ContainingNamespace.ToDisplayString() != StorageAttributeNamespace)
                {
                    continue;
                }

                string attrName = attrClass.Name;
                if (attrName == "TimestampAttribute")
                {
                    if (timestampField is not null)
                    {
                        diagnostics.Add(new DiagnosticModel(
                            "CHRONO003",
                            structName,
                            member.Name,
                            null,
                            member.Locations.FirstOrDefault()));
                    }
                    else
                    {
                        timestampField = member.Name;
                        if (memberType.SpecialType != SpecialType.System_Int64)
                        {
                            diagnostics.Add(new DiagnosticModel(
                                "CHRONO004",
                                member.Name,
                                structName,
                                memberType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                                member.Locations.FirstOrDefault()));
                        }
                    }
                }
                else if (attrName == "MetricAttribute")
                {
                    if (memberType.SpecialType == SpecialType.System_Single)
                    {
                        metrics.Add(new MetricFieldModel(member.Name, isDouble: false));
                    }
                    else if (memberType.SpecialType == SpecialType.System_Double)
                    {
                        metrics.Add(new MetricFieldModel(member.Name, isDouble: true));
                    }
                    else
                    {
                        diagnostics.Add(new DiagnosticModel(
                            "CHRONO001",
                            member.Name,
                            memberType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                            null,
                            member.Locations.FirstOrDefault()));
                    }
                }
                else if (attrName == "CategoryAttribute")
                {
                    if (memberType.SpecialType == SpecialType.System_Int32)
                    {
                        categories.Add(member.Name);
                    }
                    else
                    {
                        diagnostics.Add(new DiagnosticModel(
                            "CHRONO005",
                            member.Name,
                            structName,
                            memberType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                            member.Locations.FirstOrDefault()));
                    }
                }
            }
        }

        if (timestampField is null)
        {
            diagnostics.Add(new DiagnosticModel(
                "CHRONO002",
                structName,
                null,
                null,
                structSymbol.Locations.FirstOrDefault()));
        }

        return new ChronoTableModel(
            rowTypeRef,
            generatedPrefix,
            hintName,
            ns,
            isPublic,
            timestampField ?? string.Empty,
            metrics.ToImmutable(),
            categories.ToImmutable(),
            diagnostics.ToImmutable());
    }

    private static string SanitizeHintName(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
        {
            sb.Append(ch switch
            {
                '<' or '>' or ':' or ',' or '?' or '*' or '|' or '/' or '\\' or '"' or ' ' => '_',
                _ => ch
            });
        }
        return sb.ToString();
    }

    private static void ReportDiagnostics(ImmutableArray<DiagnosticModel> diagnostics, SourceProductionContext context)
    {
        foreach (var d in diagnostics)
        {
            DiagnosticDescriptor descriptor = d.RuleId switch
            {
                "CHRONO001" => UnsupportedMetricTypeRule,
                "CHRONO002" => MissingTimestampRule,
                "CHRONO003" => DuplicateTimestampRule,
                "CHRONO004" => UnsupportedTimestampTypeRule,
                "CHRONO005" => UnsupportedCategoryTypeRule,
                "CHRONO006" => GenericOrInaccessibleStructRule,
                _ => UnsupportedMetricTypeRule
            };

            object?[] args = d.Arg2 is not null
                ? new object?[] { d.Arg0, d.Arg1, d.Arg2 }
                : d.Arg1 is not null
                    ? new object?[] { d.Arg0, d.Arg1 }
                    : new object?[] { d.Arg0 };

            context.ReportDiagnostic(Diagnostic.Create(descriptor, d.Location ?? Location.None, args));
        }
    }

    private static void GenerateCodeForStruct(ChronoTableModel model, SourceProductionContext context)
    {
        if (model.Diagnostics.Length > 0)
        {
            ReportDiagnostics(model.Diagnostics, context);
            return;
        }

        string rowType = model.RowTypeRef;
        string prefix = model.GeneratedPrefix;
        string vis = model.IsPublic ? "public" : "internal";
        string ns = model.Namespace;
        string timestampField = model.TimestampField;
        ImmutableArray<MetricFieldModel> metrics = model.Metrics;
        ImmutableArray<string> categories = model.Categories;
        bool hasFloatMetric = metrics.Any(static m => !m.IsDouble);
        bool hasDoubleMetric = metrics.Any(static m => m.IsDouble);

        // Dynamic 64-byte-aligned header:
        // Magic(4) + Version(4) + RowCount(4) + MinTs(8) + MaxTs(8) + Ts(12) + N * 12
        // FormatVersion 3 stores metric/category zone-map trailer immediately after the last column so HeaderSize stays identical.
        int rawHeaderBytes = 40 + (metrics.Length + categories.Length) * 12;
        int headerSize = (rawHeaderBytes + 63) & ~63;
        int zoneMapBytes = metrics.Length * 16 + categories.Length * 8;

        var sb = new StringBuilder(12288);
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("#pragma warning disable CS1591");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Buffers;");
        sb.AppendLine("using System.Buffers.Binary;");
        sb.AppendLine("using System.IO;");
        sb.AppendLine("using System.Numerics;");
        sb.AppendLine("using Glacier.Chrono.Compression;");
        sb.AppendLine("using Glacier.Chrono.Query;");
        sb.AppendLine("using Glacier.Chrono.Storage;");
        sb.AppendLine("using Microsoft.Win32.SafeHandles;");
        sb.AppendLine();
        if (!string.IsNullOrEmpty(ns))
        {
            sb.AppendLine($"namespace {ns};");
            sb.AppendLine();
        }

        // 1. CompactorBuffers
        sb.AppendLine($"{vis} sealed class {prefix}CompactorBuffers");
        sb.AppendLine("{");
        sb.AppendLine($"    public readonly {rowType}[] RowBuffer;");
        sb.AppendLine("    public readonly long[] Timestamps;");
        foreach (var m in metrics)
            sb.AppendLine($"    public readonly {m.ClrType}[] {m.Name}s;");
        foreach (string c in categories)
            sb.AppendLine($"    public readonly int[] {c}s;");
        sb.AppendLine();
        sb.AppendLine("    public readonly byte[] CompressedTimestamps;");
        foreach (var m in metrics)
            sb.AppendLine($"    public readonly byte[] Compressed{m.Name}s;");
        foreach (string c in categories)
            sb.AppendLine($"    public readonly byte[] Compressed{c}s;");
        sb.AppendLine();
        sb.AppendLine("    public readonly byte[] FileHeaderBuffer;");
        sb.AppendLine();
        sb.AppendLine($"    public {prefix}CompactorBuffers(int batchSize)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (batchSize <= 0) throw new ArgumentOutOfRangeException(nameof(batchSize), \"Batch size must be greater than zero.\");");
        sb.AppendLine($"        RowBuffer = new {rowType}[batchSize];");
        sb.AppendLine("        Timestamps = new long[batchSize];");
        foreach (var m in metrics)
            sb.AppendLine($"        {m.Name}s = new {m.ClrType}[batchSize];");
        foreach (string c in categories)
            sb.AppendLine($"        {c}s = new int[batchSize];");
        sb.AppendLine();
        sb.AppendLine("        CompressedTimestamps = new byte[checked(batchSize * 9 + 64)];");
        foreach (var m in metrics)
            sb.AppendLine($"        Compressed{m.Name}s = new byte[checked(batchSize * {m.CompressedStrideBytes} + 64)];");
        foreach (string c in categories)
            sb.AppendLine($"        Compressed{c}s = new byte[checked(batchSize * 5 + 64)];");
        sb.AppendLine();
        sb.AppendLine($"        FileHeaderBuffer = new byte[{headerSize}];");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();

        // 2. Compactor
        sb.AppendLine($"{vis} static class {prefix}Compactor");
        sb.AppendLine("{");
        sb.AppendLine("    public const uint Magic = 0x48434C47;");
        sb.AppendLine("    public const uint FormatVersion = 3;");
        sb.AppendLine($"    public const int HeaderSize = {headerSize};");
        sb.AppendLine($"    private const int ZoneMapTrailerBytes = {zoneMapBytes};");
        sb.AppendLine();
        sb.AppendLine($"    private readonly struct TimestampComparer : System.Collections.Generic.IComparer<{rowType}>");
        sb.AppendLine("    {");
        sb.AppendLine($"        public int Compare({rowType} x, {rowType} y) => x.{timestampField}.CompareTo(y.{timestampField});");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static bool CompactBatch(");
        sb.AppendLine($"        HotRingBuffer<{rowType}> ringBuffer,");
        sb.AppendLine("        ref long nextSequenceToRead,");
        sb.AppendLine("        int batchSize,");
        sb.AppendLine("        string outputDirectory,");
        sb.AppendLine($"        {prefix}CompactorBuffers buffers)");
        sb.AppendLine("    {");
        sb.AppendLine("        return CompactBatch(ringBuffer, ref nextSequenceToRead, batchSize, outputDirectory, buffers, useAlp: false);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static bool CompactBatch(");
        sb.AppendLine($"        HotRingBuffer<{rowType}> ringBuffer,");
        sb.AppendLine("        ref long nextSequenceToRead,");
        sb.AppendLine("        int batchSize,");
        sb.AppendLine("        string outputDirectory,");
        sb.AppendLine($"        {prefix}CompactorBuffers buffers,");
        sb.AppendLine("        bool useAlp)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(ringBuffer);");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(buffers);");
        sb.AppendLine("        if (batchSize <= 0 || batchSize > buffers.RowBuffer.Length)");
        sb.AppendLine("        {");
        sb.AppendLine("            throw new ArgumentOutOfRangeException(nameof(batchSize), \"Batch size must be between 1 and buffers capacity.\");");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine($"        Span<{rowType}> rowSpan = buffers.RowBuffer.AsSpan(0, batchSize);");
        sb.AppendLine("        if (!ringBuffer.TryReadBatch(nextSequenceToRead, rowSpan))");
        sb.AppendLine("        {");
        sb.AppendLine("            return false;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        MemoryExtensions.Sort(rowSpan, default(TimestampComparer));");
        sb.AppendLine();

        foreach (var m in metrics)
        {
            sb.AppendLine($"        double min{m.Name} = double.MaxValue;");
            sb.AppendLine($"        double max{m.Name} = double.MinValue;");
            sb.AppendLine($"        bool hasFinite{m.Name} = false;");
        }
        foreach (string c in categories)
        {
            sb.AppendLine($"        int min{c} = int.MaxValue;");
            sb.AppendLine($"        int max{c} = int.MinValue;");
        }

        sb.AppendLine("        for (int i = 0; i < batchSize; i++)");
        sb.AppendLine("        {");
        sb.AppendLine($"            buffers.Timestamps[i] = rowSpan[i].{timestampField};");
        foreach (var m in metrics)
        {
            sb.AppendLine($"            {m.ClrType} val{m.Name} = rowSpan[i].{m.Name};");
            sb.AppendLine($"            buffers.{m.Name}s[i] = val{m.Name};");
            sb.AppendLine($"            if (!double.IsNaN(val{m.Name}))");
            sb.AppendLine("            {");
            sb.AppendLine($"                if (!hasFinite{m.Name}) {{ min{m.Name} = max{m.Name} = val{m.Name}; hasFinite{m.Name} = true; }}");
            sb.AppendLine("                else");
            sb.AppendLine("                {");
            sb.AppendLine($"                    if (val{m.Name} < min{m.Name}) min{m.Name} = val{m.Name};");
            sb.AppendLine($"                    if (val{m.Name} > max{m.Name}) max{m.Name} = val{m.Name};");
            sb.AppendLine("                }");
            sb.AppendLine("            }");
        }
        foreach (string c in categories)
        {
            sb.AppendLine($"            int val{c} = rowSpan[i].{c};");
            sb.AppendLine($"            buffers.{c}s[i] = val{c};");
            sb.AppendLine($"            if (val{c} < min{c}) min{c} = val{c};");
            sb.AppendLine($"            if (val{c} > max{c}) max{c} = val{c};");
        }
        sb.AppendLine("        }");
        foreach (var m in metrics)
        {
            sb.AppendLine($"        if (!hasFinite{m.Name}) {{ min{m.Name} = double.NaN; max{m.Name} = double.NaN; }}");
        }
        sb.AppendLine();
        sb.AppendLine("        long minTimestamp = buffers.Timestamps[0];");
        sb.AppendLine("        long maxTimestamp = buffers.Timestamps[batchSize - 1];");
        sb.AppendLine();

        foreach (var m in metrics)
            sb.AppendLine($"        byte[]? rented{m.Name}Buffer = null;");
        if (zoneMapBytes > 1024)
            sb.AppendLine("        byte[]? rentedZoneMap = null;");

        sb.AppendLine("        try");
        sb.AppendLine("        {");
        sb.AppendLine("            int tsLen = TimestampCompressor.Compress(buffers.Timestamps.AsSpan(0, batchSize), buffers.CompressedTimestamps);");

        foreach (var m in metrics)
        {
            string elemSize = m.IsDouble ? "sizeof(double)" : "sizeof(float)";
            string alpMethod = m.IsDouble ? "CompressDouble" : "CompressFloat";
            sb.AppendLine($"            byte[] out{m.Name}Buffer = buffers.Compressed{m.Name}s;");
            sb.AppendLine($"            int {m.Name}Len;");
            sb.AppendLine("            if (useAlp && batchSize <= ushort.MaxValue)");
            sb.AppendLine("            {");
            sb.AppendLine($"                int maxAlpLen = AlpCompressor.GetMaxCompressedLength(batchSize, {elemSize});");
            sb.AppendLine($"                if (out{m.Name}Buffer.Length < maxAlpLen)");
            sb.AppendLine("                {");
            sb.AppendLine($"                    rented{m.Name}Buffer = ArrayPool<byte>.Shared.Rent(maxAlpLen);");
            sb.AppendLine($"                    out{m.Name}Buffer = rented{m.Name}Buffer;");
            sb.AppendLine("                }");
            sb.AppendLine($"                {m.Name}Len = AlpCompressor.{alpMethod}(buffers.{m.Name}s.AsSpan(0, batchSize), out{m.Name}Buffer);");
            sb.AppendLine("            }");
            sb.AppendLine("            else");
            sb.AppendLine("            {");
            sb.AppendLine($"                {m.Name}Len = GorillaCompressor.Compress(buffers.{m.Name}s.AsSpan(0, batchSize), out{m.Name}Buffer);");
            sb.AppendLine("            }");
        }

        foreach (string c in categories)
            sb.AppendLine($"            int {c}Len = IntegerRleCompressor.Compress(buffers.{c}s.AsSpan(0, batchSize), buffers.Compressed{c}s);");

        sb.AppendLine();
        sb.AppendLine($"            long tsOffset = {headerSize};");

        string prevOffset = "tsOffset";
        string prevLen = "tsLen";
        foreach (var m in metrics)
        {
            sb.AppendLine($"            long {m.Name}Offset = {prevOffset} + {prevLen};");
            prevOffset = $"{m.Name}Offset";
            prevLen = $"{m.Name}Len";
        }
        foreach (string c in categories)
        {
            sb.AppendLine($"            long {c}Offset = {prevOffset} + {prevLen};");
            prevOffset = $"{c}Offset";
            prevLen = $"{c}Len";
        }
        sb.AppendLine();
        sb.AppendLine("            Span<byte> header = buffers.FileHeaderBuffer.AsSpan(0, HeaderSize);");
        sb.AppendLine("            header.Clear();");
        sb.AppendLine("            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(0, 4), Magic);");
        sb.AppendLine("            BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(4, 4), FormatVersion);");
        sb.AppendLine("            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(8, 4), batchSize);");
        sb.AppendLine("            BinaryPrimitives.WriteInt64LittleEndian(header.Slice(12, 8), minTimestamp);");
        sb.AppendLine("            BinaryPrimitives.WriteInt64LittleEndian(header.Slice(20, 8), maxTimestamp);");
        sb.AppendLine("            BinaryPrimitives.WriteInt64LittleEndian(header.Slice(28, 8), tsOffset);");
        sb.AppendLine("            BinaryPrimitives.WriteInt32LittleEndian(header.Slice(36, 4), tsLen);");
        sb.AppendLine();

        int slot = 0;
        foreach (var m in metrics)
        {
            int offsetPos = 40 + slot * 12;
            int lenPos = offsetPos + 8;
            sb.AppendLine($"            BinaryPrimitives.WriteInt64LittleEndian(header.Slice({offsetPos}, 8), {m.Name}Offset);");
            sb.AppendLine($"            BinaryPrimitives.WriteInt32LittleEndian(header.Slice({lenPos}, 4), {m.Name}Len);");
            slot++;
        }
        foreach (string c in categories)
        {
            int offsetPos = 40 + slot * 12;
            int lenPos = offsetPos + 8;
            sb.AppendLine($"            BinaryPrimitives.WriteInt64LittleEndian(header.Slice({offsetPos}, 8), {c}Offset);");
            sb.AppendLine($"            BinaryPrimitives.WriteInt32LittleEndian(header.Slice({lenPos}, 4), {c}Len);");
            slot++;
        }

        if (zoneMapBytes > 0)
        {
            sb.AppendLine();
            if (zoneMapBytes <= 1024)
            {
                sb.AppendLine($"            Span<byte> zoneMapTrailer = stackalloc byte[{zoneMapBytes}];");
            }
            else
            {
                sb.AppendLine($"            rentedZoneMap = ArrayPool<byte>.Shared.Rent({zoneMapBytes});");
                sb.AppendLine($"            Span<byte> zoneMapTrailer = rentedZoneMap.AsSpan(0, {zoneMapBytes});");
            }

            int zmPos = 0;
            foreach (var m in metrics)
            {
                sb.AppendLine($"            BinaryPrimitives.WriteDoubleLittleEndian(zoneMapTrailer.Slice({zmPos}, 8), min{m.Name});");
                sb.AppendLine($"            BinaryPrimitives.WriteDoubleLittleEndian(zoneMapTrailer.Slice({zmPos + 8}, 8), max{m.Name});");
                zmPos += 16;
            }
            foreach (string c in categories)
            {
                sb.AppendLine($"            BinaryPrimitives.WriteInt32LittleEndian(zoneMapTrailer.Slice({zmPos}, 4), min{c});");
                sb.AppendLine($"            BinaryPrimitives.WriteInt32LittleEndian(zoneMapTrailer.Slice({zmPos + 4}, 4), max{c});");
                zmPos += 8;
            }
        }

        sb.AppendLine();
        sb.AppendLine("            Directory.CreateDirectory(outputDirectory);");
        sb.AppendLine("            string fileName = Path.Combine(outputDirectory, $\"chunk_{nextSequenceToRead}.glacier\");");
        sb.AppendLine("            string tempPath = $\"{fileName}.{Guid.NewGuid():N}.tmp\";");
        sb.AppendLine("            try");
        sb.AppendLine("            {");
        sb.AppendLine("                using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))");
        sb.AppendLine("                {");
        sb.AppendLine("                    fs.Write(header);");
        sb.AppendLine("                    fs.Write(buffers.CompressedTimestamps.AsSpan(0, tsLen));");
        foreach (var m in metrics)
            sb.AppendLine($"                    fs.Write(out{m.Name}Buffer.AsSpan(0, {m.Name}Len));");
        foreach (string c in categories)
            sb.AppendLine($"                    fs.Write(buffers.Compressed{c}s.AsSpan(0, {c}Len));");
        if (zoneMapBytes > 0)
            sb.AppendLine("                    fs.Write(zoneMapTrailer);");
        sb.AppendLine("                    fs.Flush(flushToDisk: true);");
        sb.AppendLine("                }");
        sb.AppendLine("                File.Move(tempPath, fileName, overwrite: true);");
        sb.AppendLine("            }");
        sb.AppendLine("            catch");
        sb.AppendLine("            {");
        sb.AppendLine("                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch (IOException) { } catch (UnauthorizedAccessException) { }");
        sb.AppendLine("                throw;");
        sb.AppendLine("            }");
        sb.AppendLine();
        sb.AppendLine("            long lastReadSequence = nextSequenceToRead + batchSize - 1;");
        sb.AppendLine("            ringBuffer.CommitReadProgress(lastReadSequence);");
        sb.AppendLine("            nextSequenceToRead += batchSize;");
        sb.AppendLine("            return true;");
        sb.AppendLine("        }");
        sb.AppendLine("        finally");
        sb.AppendLine("        {");
        foreach (var m in metrics)
            sb.AppendLine($"            if (rented{m.Name}Buffer is not null) ArrayPool<byte>.Shared.Return(rented{m.Name}Buffer);");
        if (zoneMapBytes > 1024)
            sb.AppendLine("            if (rentedZoneMap is not null) ArrayPool<byte>.Shared.Return(rentedZoneMap);");
        sb.AppendLine("        }");
        sb.AppendLine("    }");

        // Emit TryReadMetricZoneMap
        sb.AppendLine();
        sb.Append("    public static bool TryReadMetricZoneMap(string chunkFilePath");
        foreach (var m in metrics)
            sb.Append($", out double min{m.Name}, out double max{m.Name}");
        foreach (string c in categories)
            sb.Append($", out int min{c}, out int max{c}");
        sb.AppendLine(")");
        sb.AppendLine("    {");
        foreach (var m in metrics)
            sb.AppendLine($"        min{m.Name} = max{m.Name} = 0.0;");
        foreach (string c in categories)
            sb.AppendLine($"        min{c} = max{c} = 0;");
        sb.AppendLine("        using SafeFileHandle handle = File.OpenHandle(chunkFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);");
        sb.AppendLine("        Span<byte> header = stackalloc byte[HeaderSize];");
        sb.AppendLine("        int bytesRead = 0;");
        sb.AppendLine("        while (bytesRead < HeaderSize)");
        sb.AppendLine("        {");
        sb.AppendLine("            int read = RandomAccess.Read(handle, header.Slice(bytesRead), bytesRead);");
        sb.AppendLine("            if (read == 0) break;");
        sb.AppendLine("            bytesRead += read;");
        sb.AppendLine("        }");
        sb.AppendLine("        if (bytesRead < HeaderSize) return false;");
        sb.AppendLine("        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(0, 4));");
        sb.AppendLine("        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));");
        sb.AppendLine("        if (magic != Magic || version < 3) return false;");

        if (zoneMapBytes > 0)
        {
            int lastColDescPos = 40 + (metrics.Length + categories.Length - 1) * 12;
            sb.AppendLine($"        long lastColOffset = BinaryPrimitives.ReadInt64LittleEndian(header.Slice({lastColDescPos}, 8));");
            sb.AppendLine($"        int lastColLen = BinaryPrimitives.ReadInt32LittleEndian(header.Slice({lastColDescPos + 8}, 4));");
            sb.AppendLine("        if (lastColOffset < HeaderSize || lastColLen < 0) return false;");
            sb.AppendLine("        long fileLength = RandomAccess.GetLength(handle);");
            sb.AppendLine("        if (lastColOffset > fileLength || lastColLen > fileLength - lastColOffset) return false;");
            sb.AppendLine("        long zoneMapOffset = lastColOffset + lastColLen;");
            sb.AppendLine("        if (ZoneMapTrailerBytes > fileLength - zoneMapOffset) return false;");
            if (zoneMapBytes <= 1024)
            {
                sb.AppendLine("        Span<byte> trailer = stackalloc byte[ZoneMapTrailerBytes];");
            }
            else
            {
                sb.AppendLine("        byte[] trailerArr = ArrayPool<byte>.Shared.Rent(ZoneMapTrailerBytes);");
                sb.AppendLine("        try");
                sb.AppendLine("        {");
                sb.AppendLine("        Span<byte> trailer = trailerArr.AsSpan(0, ZoneMapTrailerBytes);");
            }
            sb.AppendLine("        int trailerRead = 0;");
            sb.AppendLine("        while (trailerRead < ZoneMapTrailerBytes)");
            sb.AppendLine("        {");
            sb.AppendLine("            int read = RandomAccess.Read(handle, trailer.Slice(trailerRead), zoneMapOffset + trailerRead);");
            sb.AppendLine("            if (read == 0) break;");
            sb.AppendLine("            trailerRead += read;");
            sb.AppendLine("        }");
            sb.AppendLine("        if (trailerRead < ZoneMapTrailerBytes) return false;");

            int readZmPos = 0;
            foreach (var m in metrics)
            {
                sb.AppendLine($"        min{m.Name} = BinaryPrimitives.ReadDoubleLittleEndian(trailer.Slice({readZmPos}, 8));");
                sb.AppendLine($"        max{m.Name} = BinaryPrimitives.ReadDoubleLittleEndian(trailer.Slice({readZmPos + 8}, 8));");
                readZmPos += 16;
            }
            foreach (string c in categories)
            {
                sb.AppendLine($"        min{c} = BinaryPrimitives.ReadInt32LittleEndian(trailer.Slice({readZmPos}, 4));");
                sb.AppendLine($"        max{c} = BinaryPrimitives.ReadInt32LittleEndian(trailer.Slice({readZmPos + 4}, 4));");
                readZmPos += 8;
            }
            if (zoneMapBytes > 1024)
            {
                sb.AppendLine("        }");
                sb.AppendLine("        finally { ArrayPool<byte>.Shared.Return(trailerArr); }");
            }
        }
        sb.AppendLine("        return true;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();

        // 3. QueryBuffers
        sb.AppendLine($"{vis} sealed class {prefix}QueryBuffers");
        sb.AppendLine("{");
        sb.AppendLine("    public readonly long[] Timestamps;");
        foreach (var m in metrics)
            sb.AppendLine($"    public readonly {m.ClrType}[] {m.Name}s;");
        foreach (string c in categories)
            sb.AppendLine($"    public readonly int[] {c}s;");
        sb.AppendLine("    public readonly byte[] CompressedTimestampBuffer;");
        foreach (var m in metrics)
            sb.AppendLine($"    public readonly byte[] Compressed{m.Name}Buffer;");
        foreach (string c in categories)
            sb.AppendLine($"    public readonly byte[] Compressed{c}Buffer;");
        sb.AppendLine();
        sb.AppendLine($"    public {prefix}QueryBuffers(int maxBatchSize)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (maxBatchSize <= 0) throw new ArgumentOutOfRangeException(nameof(maxBatchSize), \"Max batch size must be greater than zero.\");");
        sb.AppendLine("        Timestamps = new long[maxBatchSize];");
        foreach (var m in metrics)
            sb.AppendLine($"        {m.Name}s = new {m.ClrType}[maxBatchSize];");
        foreach (string c in categories)
            sb.AppendLine($"        {c}s = new int[maxBatchSize];");
        sb.AppendLine("        CompressedTimestampBuffer = new byte[checked(maxBatchSize * 9 + 64)];");
        foreach (var m in metrics)
            sb.AppendLine($"        Compressed{m.Name}Buffer = new byte[checked(maxBatchSize * {m.CompressedStrideBytes} + 64)];");
        foreach (string c in categories)
            sb.AppendLine($"        Compressed{c}Buffer = new byte[checked(maxBatchSize * 5 + 64)];");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();

        // 4. QueryEngine
        sb.AppendLine($"{vis} static class {prefix}QueryEngine");
        sb.AppendLine("{");
        sb.AppendLine($"    public const int HeaderSize = {headerSize};");
        sb.AppendLine();
        sb.AppendLine("    public static (int RowCount, long MinTimestamp, long MaxTimestamp) ReadChunkZoneMap(string chunkFilePath)");
        sb.AppendLine("    {");
        sb.AppendLine("        using SafeFileHandle handle = File.OpenHandle(chunkFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);");
        sb.AppendLine("        Span<byte> header = stackalloc byte[HeaderSize];");
        sb.AppendLine("        ValidateAndReadHeader(handle, header, out int rowCount, out long minTimestamp, out long maxTimestamp);");
        sb.AppendLine("        return (rowCount, minTimestamp, maxTimestamp);");
        sb.AppendLine("    }");

        for (int mIdx = 0; mIdx < metrics.Length; mIdx++)
        {
            var m = metrics[mIdx];
            string mName = m.Name;
            string unfilteredHelper = m.IsDouble ? "ScanChunkUnfilteredDouble" : "ScanChunkUnfiltered";
            string filteredHelper = m.IsDouble ? "ScanChunkFilteredDouble" : "ScanChunkFiltered";
            int mOffsetPos = 40 + mIdx * 12;

            sb.AppendLine();
            sb.AppendLine($"    public static double GetAverage{mName}(string chunkFilePath, {prefix}QueryBuffers buffers)");
            sb.AppendLine("    {");
            sb.AppendLine($"        return GetAverage{mName}(chunkFilePath, long.MinValue, long.MaxValue, buffers);");
            sb.AppendLine("    }");

            sb.AppendLine();
            sb.AppendLine($"    public static double GetAverage{mName}(string chunkFilePath, long startTimestamp, long endTimestamp, {prefix}QueryBuffers buffers)");
            sb.AppendLine("    {");
            sb.AppendLine("        ArgumentNullException.ThrowIfNull(buffers);");
            sb.AppendLine($"        var (sum, count) = {unfilteredHelper}(chunkFilePath, {mOffsetPos}, buffers.{mName}s, buffers, startTimestamp, endTimestamp);");
            sb.AppendLine("        return count == 0 ? 0.0 : sum / count;");
            sb.AppendLine("    }");

            sb.AppendLine();
            sb.AppendLine($"    public static double GetAverage{mName}InDirectory(string chunksDirectory, long startTimestamp, long endTimestamp, {prefix}QueryBuffers buffers)");
            sb.AppendLine("    {");
            sb.AppendLine("        ArgumentNullException.ThrowIfNull(buffers);");
            sb.AppendLine("        double totalSum = 0.0;");
            sb.AppendLine("        long totalCount = 0;");
            sb.AppendLine("        foreach (string chunkFile in Directory.EnumerateFiles(chunksDirectory, \"*.glacier\"))");
            sb.AppendLine("        {");
            sb.AppendLine($"            var (sum, count) = {unfilteredHelper}(chunkFile, {mOffsetPos}, buffers.{mName}s, buffers, startTimestamp, endTimestamp);");
            sb.AppendLine("            totalSum += sum;");
            sb.AppendLine("            totalCount += count;");
            sb.AppendLine("        }");
            sb.AppendLine("        return totalCount == 0 ? 0.0 : totalSum / totalCount;");
            sb.AppendLine("    }");

            for (int cIdx = 0; cIdx < categories.Length; cIdx++)
            {
                string c = categories[cIdx];
                int cOffsetPos = 40 + (metrics.Length + cIdx) * 12;

                sb.AppendLine();
                sb.AppendLine($"    public static double GetAverage{mName}For{c}(string chunkFilePath, int target{c}, {prefix}QueryBuffers buffers)");
                sb.AppendLine("    {");
                sb.AppendLine($"        return GetAverage{mName}For{c}(chunkFilePath, target{c}, long.MinValue, long.MaxValue, buffers);");
                sb.AppendLine("    }");

                sb.AppendLine();
                sb.AppendLine($"    public static double GetAverage{mName}For{c}(string chunkFilePath, int target{c}, long startTimestamp, long endTimestamp, {prefix}QueryBuffers buffers)");
                sb.AppendLine("    {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(buffers);");
                sb.AppendLine($"        var (sum, count) = {filteredHelper}(chunkFilePath, {mOffsetPos}, buffers.{mName}s, {cOffsetPos}, buffers.{c}s, target{c}, buffers, startTimestamp, endTimestamp);");
                sb.AppendLine("        return count == 0 ? 0.0 : sum / count;");
                sb.AppendLine("    }");

                sb.AppendLine();
                sb.AppendLine($"    public static double GetAverage{mName}For{c}InDirectory(string chunksDirectory, int target{c}, long startTimestamp, long endTimestamp, {prefix}QueryBuffers buffers)");
                sb.AppendLine("    {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(buffers);");
                sb.AppendLine("        double totalSum = 0.0;");
                sb.AppendLine("        long totalCount = 0;");
                sb.AppendLine("        foreach (string chunkFile in Directory.EnumerateFiles(chunksDirectory, \"*.glacier\"))");
                sb.AppendLine("        {");
                sb.AppendLine($"            var (sum, count) = {filteredHelper}(chunkFile, {mOffsetPos}, buffers.{mName}s, {cOffsetPos}, buffers.{c}s, target{c}, buffers, startTimestamp, endTimestamp);");
                sb.AppendLine("            totalSum += sum;");
                sb.AppendLine("            totalCount += count;");
                sb.AppendLine("        }");
                sb.AppendLine("        return totalCount == 0 ? 0.0 : totalSum / totalCount;");
                sb.AppendLine("    }");
            }
        }

        // Emit ValidateAndReadHeader (supports v2 and v3)
        sb.AppendLine();
        sb.AppendLine("    private static void ValidateAndReadHeader(SafeFileHandle handle, Span<byte> header, out int rowCount, out long minTimestamp, out long maxTimestamp)");
        sb.AppendLine("    {");
        sb.AppendLine("        int bytesRead = 0;");
        sb.AppendLine("        while (bytesRead < header.Length)");
        sb.AppendLine("        {");
        sb.AppendLine("            int read = RandomAccess.Read(handle, header.Slice(bytesRead), bytesRead);");
        sb.AppendLine("            if (read == 0) break;");
        sb.AppendLine("            bytesRead += read;");
        sb.AppendLine("        }");
        sb.AppendLine("        if (bytesRead < 12) throw new InvalidDataException(\"Invalid file format: Truncated header.\");");
        sb.AppendLine("        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(0, 4));");
        sb.AppendLine($"        if (magic != {prefix}Compactor.Magic) throw new InvalidDataException(\"Invalid file format: Magic bytes mismatch.\");");
        sb.AppendLine("        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));");
        sb.AppendLine("        if ((version != 2 && version != 3) || bytesRead < HeaderSize) throw new InvalidDataException($\"Unsupported or truncated .glacier header version: {version}.\");");
        sb.AppendLine("        rowCount = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(8, 4));");
        sb.AppendLine("        minTimestamp = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(12, 8));");
        sb.AppendLine("        maxTimestamp = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(20, 8));");
        sb.AppendLine("    }");

        if (metrics.Length > 0)
        {
            if (hasFloatMetric)
            {
                AppendUnfilteredScanner(sb, prefix, isDouble: false);
                if (categories.Length > 0)
                    AppendFilteredScanner(sb, prefix, isDouble: false);
            }
            if (hasDoubleMetric)
            {
                AppendUnfilteredScanner(sb, prefix, isDouble: true);
                if (categories.Length > 0)
                    AppendFilteredScanner(sb, prefix, isDouble: true);
            }

            sb.AppendLine();
            sb.AppendLine("    private static int LowerBound(ReadOnlySpan<long> span, long value)");
            sb.AppendLine("    {");
            sb.AppendLine("        int lo = 0, hi = span.Length;");
            sb.AppendLine("        while (lo < hi)");
            sb.AppendLine("        {");
            sb.AppendLine("            int mid = lo + ((hi - lo) >> 1);");
            sb.AppendLine("            if (span[mid] < value) lo = mid + 1; else hi = mid;");
            sb.AppendLine("        }");
            sb.AppendLine("        return lo;");
            sb.AppendLine("    }");
            sb.AppendLine();
            sb.AppendLine("    private static int UpperBound(ReadOnlySpan<long> span, long value)");
            sb.AppendLine("    {");
            sb.AppendLine("        int lo = 0, hi = span.Length;");
            sb.AppendLine("        while (lo < hi)");
            sb.AppendLine("        {");
            sb.AppendLine("            int mid = lo + ((hi - lo) >> 1);");
            sb.AppendLine("            if (span[mid] <= value) lo = mid + 1; else hi = mid;");
            sb.AppendLine("        }");
            sb.AppendLine("        return lo;");
            sb.AppendLine("    }");
        }

        sb.AppendLine("}");

        context.AddSource(model.HintName, SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static void AppendUnfilteredScanner(StringBuilder sb, string prefix, bool isDouble)
    {
        string clrType = isDouble ? "double" : "float";
        string methodSuffix = isDouble ? "Double" : string.Empty;
        string alpDecompressMethod = isDouble ? "DecompressDouble" : "DecompressFloat";

        sb.AppendLine();
        sb.AppendLine($"    private static (double Sum, long Count) ScanChunkUnfiltered{methodSuffix}(");
        sb.AppendLine("        string chunkFilePath,");
        sb.AppendLine("        int metricDescriptorPos,");
        sb.AppendLine($"        {clrType}[] metricArray,");
        sb.AppendLine($"        {prefix}QueryBuffers buffers,");
        sb.AppendLine("        long startTimestamp,");
        sb.AppendLine("        long endTimestamp)");
        sb.AppendLine("    {");
        sb.AppendLine("        using SafeFileHandle handle = File.OpenHandle(chunkFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);");
        sb.AppendLine("        Span<byte> header = stackalloc byte[HeaderSize];");
        sb.AppendLine("        ValidateAndReadHeader(handle, header, out int rowCount, out long minTimestamp, out long maxTimestamp);");
        sb.AppendLine("        if (rowCount <= 0 || startTimestamp > endTimestamp) return (0.0, 0);");
        sb.AppendLine("        if (maxTimestamp < startTimestamp || minTimestamp > endTimestamp) return (0.0, 0);");
        sb.AppendLine("        if (rowCount > metricArray.Length || rowCount > buffers.Timestamps.Length)");
        sb.AppendLine("        {");
        sb.AppendLine("            throw new ArgumentException(\"Buffers size is smaller than the row count in chunk file.\", nameof(buffers));");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        long tsOffset = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(28, 8));");
        sb.AppendLine("        int tsLen = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(36, 4));");
        sb.AppendLine("        long metricOffset = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(metricDescriptorPos, 8));");
        sb.AppendLine("        int metricLen = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(metricDescriptorPos + 8, 4));");
        sb.AppendLine();
        sb.AppendLine("        long fileLength = RandomAccess.GetLength(handle);");
        sb.AppendLine("        using var region = new MappedFileRegion(handle, fileLength, HeaderSize);");
        sb.AppendLine("        int startIndex = 0;");
        sb.AppendLine("        int endIndex = rowCount;");
        sb.AppendLine("        if (!(minTimestamp >= startTimestamp && maxTimestamp <= endTimestamp))");
        sb.AppendLine("        {");
        sb.AppendLine("            ReadOnlySpan<byte> tsSlice = region.GetSlice(tsOffset, tsLen);");
        sb.AppendLine("            Span<long> timestamps = buffers.Timestamps.AsSpan(0, rowCount);");
        sb.AppendLine("            TimestampCompressor.Decompress(tsSlice, timestamps);");
        sb.AppendLine("            startIndex = LowerBound(timestamps, startTimestamp);");
        sb.AppendLine("            endIndex = UpperBound(timestamps, endTimestamp);");
        sb.AppendLine("            if (endIndex <= startIndex) return (0.0, 0);");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        ReadOnlySpan<byte> compressedMetricSlice = region.GetSlice(metricOffset, metricLen);");
        sb.AppendLine($"        Span<{clrType}> metricSpan = metricArray.AsSpan(0, rowCount);");
        sb.AppendLine("        if (metricLen >= AlpCompressor.HeaderSize &&");
        sb.AppendLine("            BinaryPrimitives.ReadUInt32LittleEndian(compressedMetricSlice.Slice(0, 4)) == AlpCompressor.Magic)");
        sb.AppendLine("        {");
        sb.AppendLine($"            AlpCompressor.{alpDecompressMethod}(compressedMetricSlice, metricSpan);");
        sb.AppendLine("        }");
        sb.AppendLine("        else");
        sb.AppendLine("        {");
        sb.AppendLine("            GorillaCompressor.Decompress(compressedMetricSlice, metricSpan);");
        sb.AppendLine("        }");
        sb.AppendLine($"        return AggregateUnfilteredSimd{methodSuffix}(metricSpan.Slice(startIndex, endIndex - startIndex));");
        sb.AppendLine("    }");

        sb.AppendLine();
        sb.AppendLine($"    private static (double Sum, long Count) AggregateUnfilteredSimd{methodSuffix}(ReadOnlySpan<{clrType}> metricSlice)");
        sb.AppendLine("    {");
        sb.AppendLine("        int len = metricSlice.Length;");
        sb.AppendLine("        if (len == 0) return (0.0, 0);");
        sb.AppendLine("        double sum = 0.0;");
        sb.AppendLine($"        int simdLength = Vector<{clrType}>.Count;");
        sb.AppendLine("        int i = 0;");
        sb.AppendLine("        if (Vector.IsHardwareAccelerated && len >= simdLength)");
        sb.AppendLine("        {");
        if (isDouble)
        {
            sb.AppendLine("            var sumVec = Vector<double>.Zero;");
            sb.AppendLine("            for (; i <= len - simdLength; i += simdLength)");
            sb.AppendLine("            {");
            sb.AppendLine("                sumVec += new Vector<double>(metricSlice.Slice(i, simdLength));");
            sb.AppendLine("            }");
            sb.AppendLine("            sum += Vector.Sum(sumVec);");
        }
        else
        {
            sb.AppendLine("            var sumLow = Vector<double>.Zero;");
            sb.AppendLine("            var sumHigh = Vector<double>.Zero;");
            sb.AppendLine("            for (; i <= len - simdLength; i += simdLength)");
            sb.AppendLine("            {");
            sb.AppendLine("                var metricVec = new Vector<float>(metricSlice.Slice(i, simdLength));");
            sb.AppendLine("                Vector.Widen(metricVec, out Vector<double> low, out Vector<double> high);");
            sb.AppendLine("                sumLow += low;");
            sb.AppendLine("                sumHigh += high;");
            sb.AppendLine("            }");
            sb.AppendLine("            sum += Vector.Sum(sumLow) + Vector.Sum(sumHigh);");
        }
        sb.AppendLine("        }");
        sb.AppendLine("        for (; i < len; i++) sum += metricSlice[i];");
        sb.AppendLine("        return (sum, len);");
        sb.AppendLine("    }");
    }

    private static void AppendFilteredScanner(StringBuilder sb, string prefix, bool isDouble)
    {
        string clrType = isDouble ? "double" : "float";
        string methodSuffix = isDouble ? "Double" : string.Empty;
        string alpDecompressMethod = isDouble ? "DecompressDouble" : "DecompressFloat";

        sb.AppendLine();
        sb.AppendLine($"    private static (double Sum, long Count) ScanChunkFiltered{methodSuffix}(");
        sb.AppendLine("        string chunkFilePath,");
        sb.AppendLine("        int metricDescriptorPos,");
        sb.AppendLine($"        {clrType}[] metricArray,");
        sb.AppendLine("        int catDescriptorPos,");
        sb.AppendLine("        int[] catArray,");
        sb.AppendLine("        int targetCategory,");
        sb.AppendLine($"        {prefix}QueryBuffers buffers,");
        sb.AppendLine("        long startTimestamp,");
        sb.AppendLine("        long endTimestamp)");
        sb.AppendLine("    {");
        sb.AppendLine("        using SafeFileHandle handle = File.OpenHandle(chunkFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);");
        sb.AppendLine("        Span<byte> header = stackalloc byte[HeaderSize];");
        sb.AppendLine("        ValidateAndReadHeader(handle, header, out int rowCount, out long minTimestamp, out long maxTimestamp);");
        sb.AppendLine("        if (rowCount <= 0 || startTimestamp > endTimestamp) return (0.0, 0);");
        sb.AppendLine("        if (maxTimestamp < startTimestamp || minTimestamp > endTimestamp) return (0.0, 0);");
        sb.AppendLine("        if (rowCount > metricArray.Length || rowCount > catArray.Length || rowCount > buffers.Timestamps.Length)");
        sb.AppendLine("        {");
        sb.AppendLine("            throw new ArgumentException(\"Buffers size is smaller than the row count in chunk file.\", nameof(buffers));");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        long tsOffset = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(28, 8));");
        sb.AppendLine("        int tsLen = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(36, 4));");
        sb.AppendLine("        long metricOffset = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(metricDescriptorPos, 8));");
        sb.AppendLine("        int metricLen = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(metricDescriptorPos + 8, 4));");
        sb.AppendLine("        long catOffset = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(catDescriptorPos, 8));");
        sb.AppendLine("        int catLen = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(catDescriptorPos + 8, 4));");
        sb.AppendLine();
        sb.AppendLine("        long fileLength = RandomAccess.GetLength(handle);");
        sb.AppendLine("        using var region = new MappedFileRegion(handle, fileLength, HeaderSize);");
        sb.AppendLine("        int startIndex = 0;");
        sb.AppendLine("        int endIndex = rowCount;");
        sb.AppendLine("        if (!(minTimestamp >= startTimestamp && maxTimestamp <= endTimestamp))");
        sb.AppendLine("        {");
        sb.AppendLine("            ReadOnlySpan<byte> tsSlice = region.GetSlice(tsOffset, tsLen);");
        sb.AppendLine("            Span<long> timestamps = buffers.Timestamps.AsSpan(0, rowCount);");
        sb.AppendLine("            TimestampCompressor.Decompress(tsSlice, timestamps);");
        sb.AppendLine("            startIndex = LowerBound(timestamps, startTimestamp);");
        sb.AppendLine("            endIndex = UpperBound(timestamps, endTimestamp);");
        sb.AppendLine("            if (endIndex <= startIndex) return (0.0, 0);");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        ReadOnlySpan<byte> compressedMetricSlice = region.GetSlice(metricOffset, metricLen);");
        sb.AppendLine("        ReadOnlySpan<byte> compressedCatSlice = region.GetSlice(catOffset, catLen);");
        sb.AppendLine();
        sb.AppendLine($"        Span<{clrType}> metricSpan = metricArray.AsSpan(0, rowCount);");
        sb.AppendLine("        Span<int> catSpan = catArray.AsSpan(0, rowCount);");
        sb.AppendLine("        if (metricLen >= AlpCompressor.HeaderSize &&");
        sb.AppendLine("            BinaryPrimitives.ReadUInt32LittleEndian(compressedMetricSlice.Slice(0, 4)) == AlpCompressor.Magic)");
        sb.AppendLine("        {");
        sb.AppendLine($"            AlpCompressor.{alpDecompressMethod}(compressedMetricSlice, metricSpan);");
        sb.AppendLine("        }");
        sb.AppendLine("        else");
        sb.AppendLine("        {");
        sb.AppendLine("            GorillaCompressor.Decompress(compressedMetricSlice, metricSpan);");
        sb.AppendLine("        }");
        sb.AppendLine("        IntegerRleCompressor.Decompress(compressedCatSlice, catSpan);");
        sb.AppendLine();
        sb.AppendLine("        int sliceLen = endIndex - startIndex;");
        sb.AppendLine($"        return AggregateFilteredSimd{methodSuffix}(metricSpan.Slice(startIndex, sliceLen), catSpan.Slice(startIndex, sliceLen), targetCategory);");
        sb.AppendLine("    }");

        sb.AppendLine();
        sb.AppendLine($"    private static (double Sum, long Count) AggregateFilteredSimd{methodSuffix}(ReadOnlySpan<{clrType}> metricSlice, ReadOnlySpan<int> catSlice, int targetCategory)");
        sb.AppendLine("    {");
        sb.AppendLine("        int len = metricSlice.Length;");
        sb.AppendLine("        if (len == 0) return (0.0, 0);");
        sb.AppendLine("        double sum = 0.0;");
        sb.AppendLine("        long count = 0;");
        if (isDouble)
        {
            sb.AppendLine("        int simdIntCount = Vector<int>.Count;");
            sb.AppendLine("        int simdDoubleCount = Vector<double>.Count;");
            sb.AppendLine("        int i = 0;");
            sb.AppendLine("        if (Vector.IsHardwareAccelerated && simdIntCount == simdDoubleCount * 2 && len >= simdIntCount)");
            sb.AppendLine("        {");
            sb.AppendLine("            var targetVec = new Vector<int>(targetCategory);");
            sb.AppendLine("            var zeroDoubleVec = Vector<double>.Zero;");
            sb.AppendLine("            var oneIntVec = Vector<int>.One;");
            sb.AppendLine("            var zeroIntVec = Vector<int>.Zero;");
            sb.AppendLine("            var sumLow = Vector<double>.Zero;");
            sb.AppendLine("            var sumHigh = Vector<double>.Zero;");
            sb.AppendLine("            var countAccumulator = Vector<int>.Zero;");
            sb.AppendLine("            for (; i <= len - simdIntCount; i += simdIntCount)");
            sb.AppendLine("            {");
            sb.AppendLine("                var catVec = new Vector<int>(catSlice.Slice(i, simdIntCount));");
            sb.AppendLine("                Vector<int> maskInt = Vector.Equals(catVec, targetVec);");
            sb.AppendLine("                Vector.Widen(maskInt, out Vector<long> maskLowLong, out Vector<long> maskHighLong);");
            sb.AppendLine("                var lowMetric = new Vector<double>(metricSlice.Slice(i, simdDoubleCount));");
            sb.AppendLine("                var highMetric = new Vector<double>(metricSlice.Slice(i + simdDoubleCount, simdDoubleCount));");
            sb.AppendLine("                sumLow += Vector.ConditionalSelect(Vector.AsVectorDouble(maskLowLong), lowMetric, zeroDoubleVec);");
            sb.AppendLine("                sumHigh += Vector.ConditionalSelect(Vector.AsVectorDouble(maskHighLong), highMetric, zeroDoubleVec);");
            sb.AppendLine("                countAccumulator += Vector.ConditionalSelect(maskInt, oneIntVec, zeroIntVec);");
            sb.AppendLine("            }");
            sb.AppendLine("            sum += Vector.Sum(sumLow) + Vector.Sum(sumHigh);");
            sb.AppendLine("            count += Vector.Sum(countAccumulator);");
            sb.AppendLine("        }");
            sb.AppendLine("        for (; i < len; i++)");
            sb.AppendLine("        {");
            sb.AppendLine("            if (catSlice[i] == targetCategory)");
            sb.AppendLine("            {");
            sb.AppendLine("                sum += metricSlice[i];");
            sb.AppendLine("                count++;");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
        }
        else
        {
            sb.AppendLine("        int simdLength = Vector<float>.Count;");
            sb.AppendLine("        int i = 0;");
            sb.AppendLine("        if (Vector.IsHardwareAccelerated && len >= simdLength)");
            sb.AppendLine("        {");
            sb.AppendLine("            var targetVec = new Vector<int>(targetCategory);");
            sb.AppendLine("            var zeroVec = Vector<float>.Zero;");
            sb.AppendLine("            var oneIntVec = Vector<int>.One;");
            sb.AppendLine("            var zeroIntVec = Vector<int>.Zero;");
            sb.AppendLine("            var sumLow = Vector<double>.Zero;");
            sb.AppendLine("            var sumHigh = Vector<double>.Zero;");
            sb.AppendLine("            var countAccumulator = Vector<int>.Zero;");
            sb.AppendLine("            for (; i <= len - simdLength; i += simdLength)");
            sb.AppendLine("            {");
            sb.AppendLine("                var catVec = new Vector<int>(catSlice.Slice(i, simdLength));");
            sb.AppendLine("                var metricVec = new Vector<float>(metricSlice.Slice(i, simdLength));");
            sb.AppendLine("                Vector<int> maskInt = Vector.Equals(catVec, targetVec);");
            sb.AppendLine("                Vector<float> maskFloat = Vector.AsVectorSingle(maskInt);");
            sb.AppendLine("                Vector<float> selectedMetric = Vector.ConditionalSelect(maskFloat, metricVec, zeroVec);");
            sb.AppendLine("                Vector.Widen(selectedMetric, out Vector<double> low, out Vector<double> high);");
            sb.AppendLine("                sumLow += low;");
            sb.AppendLine("                sumHigh += high;");
            sb.AppendLine("                countAccumulator += Vector.ConditionalSelect(maskInt, oneIntVec, zeroIntVec);");
            sb.AppendLine("            }");
            sb.AppendLine("            sum += Vector.Sum(sumLow) + Vector.Sum(sumHigh);");
            sb.AppendLine("            count += Vector.Sum(countAccumulator);");
            sb.AppendLine("        }");
            sb.AppendLine("        for (; i < len; i++)");
            sb.AppendLine("        {");
            sb.AppendLine("            if (catSlice[i] == targetCategory)");
            sb.AppendLine("            {");
            sb.AppendLine("                sum += metricSlice[i];");
            sb.AppendLine("                count++;");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
        }
        sb.AppendLine("        return (sum, count);");
        sb.AppendLine("    }");
    }

    private sealed class MetricFieldModel : IEquatable<MetricFieldModel>
    {
        public string Name { get; }
        public bool IsDouble { get; }
        public string ClrType => IsDouble ? "double" : "float";
        public int CompressedStrideBytes => IsDouble ? 10 : 6;

        public MetricFieldModel(string name, bool isDouble)
        {
            Name = name;
            IsDouble = isDouble;
        }

        public bool Equals(MetricFieldModel? other) =>
            other is not null && Name == other.Name && IsDouble == other.IsDouble;

        public override bool Equals(object? obj) => Equals(obj as MetricFieldModel);

        public override int GetHashCode() => unchecked(Name.GetHashCode() * 31 + (IsDouble ? 1 : 0));
    }

    private sealed class DiagnosticModel : IEquatable<DiagnosticModel>
    {
        public string RuleId { get; }
        public string? Arg0 { get; }
        public string? Arg1 { get; }
        public string? Arg2 { get; }
        public Location? Location { get; }

        public DiagnosticModel(string ruleId, string? arg0, string? arg1, string? arg2, Location? location)
        {
            RuleId = ruleId;
            Arg0 = arg0;
            Arg1 = arg1;
            Arg2 = arg2;
            Location = location;
        }

        public bool Equals(DiagnosticModel? other) =>
            other is not null &&
            RuleId == other.RuleId &&
            Arg0 == other.Arg0 &&
            Arg1 == other.Arg1 &&
            Arg2 == other.Arg2;

        public override bool Equals(object? obj) => Equals(obj as DiagnosticModel);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = RuleId.GetHashCode();
                hash = hash * 31 + (Arg0?.GetHashCode() ?? 0);
                hash = hash * 31 + (Arg1?.GetHashCode() ?? 0);
                hash = hash * 31 + (Arg2?.GetHashCode() ?? 0);
                return hash;
            }
        }
    }

    private sealed class ChronoTableModel : IEquatable<ChronoTableModel>
    {
        public string RowTypeRef { get; }
        public string GeneratedPrefix { get; }
        public string HintName { get; }
        public string Namespace { get; }
        public bool IsPublic { get; }
        public string TimestampField { get; }
        public ImmutableArray<MetricFieldModel> Metrics { get; }
        public ImmutableArray<string> Categories { get; }
        public ImmutableArray<DiagnosticModel> Diagnostics { get; }

        public ChronoTableModel(
            string rowTypeRef,
            string generatedPrefix,
            string hintName,
            string ns,
            bool isPublic,
            string timestampField,
            ImmutableArray<MetricFieldModel> metrics,
            ImmutableArray<string> categories,
            ImmutableArray<DiagnosticModel> diagnostics)
        {
            RowTypeRef = rowTypeRef;
            GeneratedPrefix = generatedPrefix;
            HintName = hintName;
            Namespace = ns;
            IsPublic = isPublic;
            TimestampField = timestampField;
            Metrics = metrics;
            Categories = categories;
            Diagnostics = diagnostics;
        }

        public bool Equals(ChronoTableModel? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;

            return RowTypeRef == other.RowTypeRef &&
                   GeneratedPrefix == other.GeneratedPrefix &&
                   HintName == other.HintName &&
                   Namespace == other.Namespace &&
                   IsPublic == other.IsPublic &&
                   TimestampField == other.TimestampField &&
                   Metrics.SequenceEqual(other.Metrics) &&
                   Categories.SequenceEqual(other.Categories) &&
                   Diagnostics.SequenceEqual(other.Diagnostics);
        }

        public override bool Equals(object? obj) => Equals(obj as ChronoTableModel);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + RowTypeRef.GetHashCode();
                hash = hash * 31 + GeneratedPrefix.GetHashCode();
                hash = hash * 31 + HintName.GetHashCode();
                hash = hash * 31 + Namespace.GetHashCode();
                hash = hash * 31 + (IsPublic ? 1 : 0);
                hash = hash * 31 + TimestampField.GetHashCode();
                foreach (var m in Metrics) hash = hash * 31 + m.GetHashCode();
                foreach (string c in Categories) hash = hash * 31 + c.GetHashCode();
                foreach (var d in Diagnostics) hash = hash * 31 + d.GetHashCode();
                return hash;
            }
        }
    }
}
