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

        string? timestampField = null;
        var metrics = ImmutableArray.CreateBuilder<MetricFieldModel>();
        var categories = ImmutableArray.CreateBuilder<string>();
        var invalidMetrics = ImmutableArray.CreateBuilder<InvalidMetricModel>();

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
                string? attrName = attr.AttributeClass?.Name;
                if (attrName == "TimestampAttribute")
                {
                    timestampField = member.Name;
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
                        invalidMetrics.Add(new InvalidMetricModel(
                            member.Name,
                            memberType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                            member.Locations.FirstOrDefault()));
                    }
                }
                else if (attrName == "CategoryAttribute")
                {
                    categories.Add(member.Name);
                }
            }
        }

        if (timestampField is null)
        {
            return null;
        }

        return new ChronoTableModel(
            structName,
            ns,
            timestampField,
            metrics.ToImmutable(),
            categories.ToImmutable(),
            invalidMetrics.ToImmutable());
    }

    private static readonly DiagnosticDescriptor UnsupportedMetricTypeRule = new(
        id: "CHRONO001",
        title: "Unsupported [Metric] field type",
        messageFormat: "Metric '{0}' on [ChronoTable] has unsupported type '{1}'; only 'float' and 'double' are supported",
        category: "Glacier.Chrono.Generator",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static void GenerateCodeForStruct(ChronoTableModel model, SourceProductionContext context)
    {
        if (model.InvalidMetrics.Length > 0)
        {
            foreach (var invalid in model.InvalidMetrics)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    UnsupportedMetricTypeRule,
                    invalid.Location ?? Location.None,
                    invalid.Name,
                    invalid.TypeName));
            }
            return;
        }

        string structName = model.StructName;
        string ns = model.Namespace;
        string timestampField = model.TimestampField;
        ImmutableArray<MetricFieldModel> metrics = model.Metrics;
        ImmutableArray<string> categories = model.Categories;
        bool hasFloatMetric = metrics.Any(static m => !m.IsDouble);
        bool hasDoubleMetric = metrics.Any(static m => m.IsDouble);

        // Dynamic 64-byte-aligned v2 header:
        // Magic(4) + Version(4) + RowCount(4) + MinTs(8) + MaxTs(8) + Ts(12) + N * 12
        int rawHeaderBytes = 40 + (metrics.Length + categories.Length) * 12;
        int headerSize = (rawHeaderBytes + 63) & ~63;

        var sb = new StringBuilder(8192);
        sb.AppendLine("// <auto-generated />");
        sb.AppendLine("#nullable enable");
        if (!string.IsNullOrEmpty(ns))
        {
            sb.AppendLine($"namespace {ns};");
            sb.AppendLine();
        }

        sb.AppendLine("using System;");
        sb.AppendLine("using System.Buffers.Binary;");
        sb.AppendLine("using System.IO;");
        sb.AppendLine("using System.IO.MemoryMappedFiles;");
        sb.AppendLine("using System.Numerics;");
        sb.AppendLine("using Glacier.Chrono.Compression;");
        sb.AppendLine("using Glacier.Chrono.Storage;");
        sb.AppendLine("using Microsoft.Win32.SafeHandles;");
        sb.AppendLine();

        // 1. CompactorBuffers
        sb.AppendLine($"public sealed class {structName}CompactorBuffers");
        sb.AppendLine("{");
        sb.AppendLine($"    public readonly {structName}[] RowBuffer;");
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
        sb.AppendLine($"    public {structName}CompactorBuffers(int batchSize)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (batchSize <= 0) throw new ArgumentOutOfRangeException(nameof(batchSize), \"Batch size must be greater than zero.\");");
        sb.AppendLine($"        RowBuffer = new {structName}[batchSize];");
        sb.AppendLine("        Timestamps = new long[batchSize];");
        foreach (var m in metrics)
            sb.AppendLine($"        {m.Name}s = new {m.ClrType}[batchSize];");
        foreach (string c in categories)
            sb.AppendLine($"        {c}s = new int[batchSize];");
        sb.AppendLine();
        sb.AppendLine("        CompressedTimestamps = new byte[batchSize * 9 + 64];");
        foreach (var m in metrics)
            sb.AppendLine($"        Compressed{m.Name}s = new byte[batchSize * {m.CompressedStrideBytes} + 64];");
        foreach (string c in categories)
            sb.AppendLine($"        Compressed{c}s = new byte[batchSize * 5 + 64];");
        sb.AppendLine();
        sb.AppendLine($"        FileHeaderBuffer = new byte[{headerSize}];");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();

        // 2. Compactor
        sb.AppendLine($"public static class {structName}Compactor");
        sb.AppendLine("{");
        sb.AppendLine("    public const uint Magic = 0x48434C47;");
        sb.AppendLine("    public const uint FormatVersion = 2;");
        sb.AppendLine($"    public const int HeaderSize = {headerSize};");
        sb.AppendLine();
        sb.AppendLine($"    private readonly struct TimestampComparer : System.Collections.Generic.IComparer<{structName}>");
        sb.AppendLine("    {");
        sb.AppendLine($"        public int Compare({structName} x, {structName} y) => x.{timestampField}.CompareTo(y.{timestampField});");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static bool CompactBatch(");
        sb.AppendLine($"        HotRingBuffer<{structName}> ringBuffer,");
        sb.AppendLine("        ref long nextSequenceToRead,");
        sb.AppendLine("        int batchSize,");
        sb.AppendLine("        string outputDirectory,");
        sb.AppendLine($"        {structName}CompactorBuffers buffers)");
        sb.AppendLine("    {");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(ringBuffer);");
        sb.AppendLine("        ArgumentNullException.ThrowIfNull(buffers);");
        sb.AppendLine("        if (batchSize <= 0 || batchSize > buffers.RowBuffer.Length)");
        sb.AppendLine("        {");
        sb.AppendLine("            throw new ArgumentOutOfRangeException(nameof(batchSize), \"Batch size must be between 1 and buffers capacity.\");");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine($"        Span<{structName}> rowSpan = buffers.RowBuffer.AsSpan(0, batchSize);");
        sb.AppendLine("        if (!ringBuffer.TryReadBatch(nextSequenceToRead, rowSpan))");
        sb.AppendLine("        {");
        sb.AppendLine("            return false;");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        MemoryExtensions.Sort(rowSpan, default(TimestampComparer));");
        sb.AppendLine();
        sb.AppendLine("        for (int i = 0; i < batchSize; i++)");
        sb.AppendLine("        {");
        sb.AppendLine($"            buffers.Timestamps[i] = rowSpan[i].{timestampField};");
        foreach (var m in metrics)
            sb.AppendLine($"            buffers.{m.Name}s[i] = rowSpan[i].{m.Name};");
        foreach (string c in categories)
            sb.AppendLine($"            buffers.{c}s[i] = rowSpan[i].{c};");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        long minTimestamp = buffers.Timestamps[0];");
        sb.AppendLine("        long maxTimestamp = buffers.Timestamps[batchSize - 1];");
        sb.AppendLine();
        sb.AppendLine("        int tsLen = TimestampCompressor.Compress(buffers.Timestamps.AsSpan(0, batchSize), buffers.CompressedTimestamps);");
        foreach (var m in metrics)
            sb.AppendLine($"        int {m.Name}Len = GorillaCompressor.Compress(buffers.{m.Name}s.AsSpan(0, batchSize), buffers.Compressed{m.Name}s);");
        foreach (string c in categories)
            sb.AppendLine($"        int {c}Len = IntegerRleCompressor.Compress(buffers.{c}s.AsSpan(0, batchSize), buffers.Compressed{c}s);");
        sb.AppendLine();
        sb.AppendLine($"        long tsOffset = {headerSize};");

        string prevOffset = "tsOffset";
        string prevLen = "tsLen";
        foreach (var m in metrics)
        {
            sb.AppendLine($"        long {m.Name}Offset = {prevOffset} + {prevLen};");
            prevOffset = $"{m.Name}Offset";
            prevLen = $"{m.Name}Len";
        }
        foreach (string c in categories)
        {
            sb.AppendLine($"        long {c}Offset = {prevOffset} + {prevLen};");
            prevOffset = $"{c}Offset";
            prevLen = $"{c}Len";
        }
        sb.AppendLine();
        sb.AppendLine("        Span<byte> header = buffers.FileHeaderBuffer.AsSpan(0, HeaderSize);");
        sb.AppendLine("        header.Clear();");
        sb.AppendLine("        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(0, 4), Magic);");
        sb.AppendLine("        BinaryPrimitives.WriteUInt32LittleEndian(header.Slice(4, 4), FormatVersion);");
        sb.AppendLine("        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(8, 4), batchSize);");
        sb.AppendLine("        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(12, 8), minTimestamp);");
        sb.AppendLine("        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(20, 8), maxTimestamp);");
        sb.AppendLine("        BinaryPrimitives.WriteInt64LittleEndian(header.Slice(28, 8), tsOffset);");
        sb.AppendLine("        BinaryPrimitives.WriteInt32LittleEndian(header.Slice(36, 4), tsLen);");
        sb.AppendLine();

        int slot = 0;
        foreach (var m in metrics)
        {
            int offsetPos = 40 + slot * 12;
            int lenPos = offsetPos + 8;
            sb.AppendLine($"        BinaryPrimitives.WriteInt64LittleEndian(header.Slice({offsetPos}, 8), {m.Name}Offset);");
            sb.AppendLine($"        BinaryPrimitives.WriteInt32LittleEndian(header.Slice({lenPos}, 4), {m.Name}Len);");
            slot++;
        }
        foreach (string c in categories)
        {
            int offsetPos = 40 + slot * 12;
            int lenPos = offsetPos + 8;
            sb.AppendLine($"        BinaryPrimitives.WriteInt64LittleEndian(header.Slice({offsetPos}, 8), {c}Offset);");
            sb.AppendLine($"        BinaryPrimitives.WriteInt32LittleEndian(header.Slice({lenPos}, 4), {c}Len);");
            slot++;
        }
        sb.AppendLine();
        sb.AppendLine("        Directory.CreateDirectory(outputDirectory);");
        sb.AppendLine("        string fileName = Path.Combine(outputDirectory, $\"chunk_{nextSequenceToRead}.glacier\");");
        sb.AppendLine();
        sb.AppendLine("        using (var fs = new FileStream(fileName, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))");
        sb.AppendLine("        {");
        sb.AppendLine("            fs.Write(header);");
        sb.AppendLine("            fs.Write(buffers.CompressedTimestamps.AsSpan(0, tsLen));");
        foreach (var m in metrics)
            sb.AppendLine($"            fs.Write(buffers.Compressed{m.Name}s.AsSpan(0, {m.Name}Len));");
        foreach (string c in categories)
            sb.AppendLine($"            fs.Write(buffers.Compressed{c}s.AsSpan(0, {c}Len));");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        long lastReadSequence = nextSequenceToRead + batchSize - 1;");
        sb.AppendLine("        ringBuffer.CommitReadProgress(lastReadSequence);");
        sb.AppendLine("        nextSequenceToRead += batchSize;");
        sb.AppendLine("        return true;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();

        // 3. QueryBuffers
        sb.AppendLine($"public sealed class {structName}QueryBuffers");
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
        sb.AppendLine($"    public {structName}QueryBuffers(int maxBatchSize)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (maxBatchSize <= 0) throw new ArgumentOutOfRangeException(nameof(maxBatchSize), \"Max batch size must be greater than zero.\");");
        sb.AppendLine("        Timestamps = new long[maxBatchSize];");
        foreach (var m in metrics)
            sb.AppendLine($"        {m.Name}s = new {m.ClrType}[maxBatchSize];");
        foreach (string c in categories)
            sb.AppendLine($"        {c}s = new int[maxBatchSize];");
        sb.AppendLine("        CompressedTimestampBuffer = new byte[maxBatchSize * 9 + 64];");
        foreach (var m in metrics)
            sb.AppendLine($"        Compressed{m.Name}Buffer = new byte[maxBatchSize * {m.CompressedStrideBytes} + 64];");
        foreach (string c in categories)
            sb.AppendLine($"        Compressed{c}Buffer = new byte[maxBatchSize * 5 + 64];");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();

        // 4. QueryEngine
        sb.AppendLine($"public static class {structName}QueryEngine");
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
            sb.AppendLine($"    public static double GetAverage{mName}(string chunkFilePath, {structName}QueryBuffers buffers)");
            sb.AppendLine("    {");
            sb.AppendLine($"        return GetAverage{mName}(chunkFilePath, long.MinValue, long.MaxValue, buffers);");
            sb.AppendLine("    }");

            sb.AppendLine();
            sb.AppendLine($"    public static double GetAverage{mName}(string chunkFilePath, long startTimestamp, long endTimestamp, {structName}QueryBuffers buffers)");
            sb.AppendLine("    {");
            sb.AppendLine("        ArgumentNullException.ThrowIfNull(buffers);");
            sb.AppendLine($"        var (sum, count) = {unfilteredHelper}(chunkFilePath, {mOffsetPos}, buffers.{mName}s, buffers.Compressed{mName}Buffer, buffers, startTimestamp, endTimestamp);");
            sb.AppendLine("        return count == 0 ? 0.0 : sum / count;");
            sb.AppendLine("    }");

            sb.AppendLine();
            sb.AppendLine($"    public static double GetAverage{mName}InDirectory(string chunksDirectory, long startTimestamp, long endTimestamp, {structName}QueryBuffers buffers)");
            sb.AppendLine("    {");
            sb.AppendLine("        ArgumentNullException.ThrowIfNull(buffers);");
            sb.AppendLine("        double totalSum = 0.0;");
            sb.AppendLine("        long totalCount = 0;");
            sb.AppendLine("        foreach (string chunkFile in Directory.EnumerateFiles(chunksDirectory, \"*.glacier\"))");
            sb.AppendLine("        {");
            sb.AppendLine($"            var (sum, count) = {unfilteredHelper}(chunkFile, {mOffsetPos}, buffers.{mName}s, buffers.Compressed{mName}Buffer, buffers, startTimestamp, endTimestamp);");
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
                sb.AppendLine($"    public static double GetAverage{mName}For{c}(string chunkFilePath, int target{c}, {structName}QueryBuffers buffers)");
                sb.AppendLine("    {");
                sb.AppendLine($"        return GetAverage{mName}For{c}(chunkFilePath, target{c}, long.MinValue, long.MaxValue, buffers);");
                sb.AppendLine("    }");

                sb.AppendLine();
                sb.AppendLine($"    public static double GetAverage{mName}For{c}(string chunkFilePath, int target{c}, long startTimestamp, long endTimestamp, {structName}QueryBuffers buffers)");
                sb.AppendLine("    {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(buffers);");
                sb.AppendLine($"        var (sum, count) = {filteredHelper}(chunkFilePath, {mOffsetPos}, buffers.{mName}s, buffers.Compressed{mName}Buffer, {cOffsetPos}, buffers.{c}s, buffers.Compressed{c}Buffer, target{c}, buffers, startTimestamp, endTimestamp);");
                sb.AppendLine("        return count == 0 ? 0.0 : sum / count;");
                sb.AppendLine("    }");

                sb.AppendLine();
                sb.AppendLine($"    public static double GetAverage{mName}For{c}InDirectory(string chunksDirectory, int target{c}, long startTimestamp, long endTimestamp, {structName}QueryBuffers buffers)");
                sb.AppendLine("    {");
                sb.AppendLine("        ArgumentNullException.ThrowIfNull(buffers);");
                sb.AppendLine("        double totalSum = 0.0;");
                sb.AppendLine("        long totalCount = 0;");
                sb.AppendLine("        foreach (string chunkFile in Directory.EnumerateFiles(chunksDirectory, \"*.glacier\"))");
                sb.AppendLine("        {");
                sb.AppendLine($"            var (sum, count) = {filteredHelper}(chunkFile, {mOffsetPos}, buffers.{mName}s, buffers.Compressed{mName}Buffer, {cOffsetPos}, buffers.{c}s, buffers.Compressed{c}Buffer, target{c}, buffers, startTimestamp, endTimestamp);");
                sb.AppendLine("            totalSum += sum;");
                sb.AppendLine("            totalCount += count;");
                sb.AppendLine("        }");
                sb.AppendLine("        return totalCount == 0 ? 0.0 : totalSum / totalCount;");
                sb.AppendLine("    }");
            }
        }

        // Emit ValidateAndReadHeader
        sb.AppendLine();
        sb.AppendLine("    private static void ValidateAndReadHeader(SafeFileHandle handle, Span<byte> header, out int rowCount, out long minTimestamp, out long maxTimestamp)");
        sb.AppendLine("    {");
        sb.AppendLine("        int bytesRead = RandomAccess.Read(handle, header, 0);");
        sb.AppendLine("        if (bytesRead < 12) throw new InvalidDataException(\"Invalid file format: Truncated header.\");");
        sb.AppendLine("        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(0, 4));");
        sb.AppendLine($"        if (magic != {structName}Compactor.Magic) throw new InvalidDataException(\"Invalid file format: Magic bytes mismatch.\");");
        sb.AppendLine("        uint version = BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));");
        sb.AppendLine($"        if (version != {structName}Compactor.FormatVersion || bytesRead < HeaderSize) throw new InvalidDataException($\"Unsupported or truncated .glacier header version: {{version}}.\");");
        sb.AppendLine("        rowCount = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(8, 4));");
        sb.AppendLine("        minTimestamp = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(12, 8));");
        sb.AppendLine("        maxTimestamp = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(20, 8));");
        sb.AppendLine("    }");

        if (metrics.Length > 0)
        {
            if (hasFloatMetric)
            {
                AppendUnfilteredScanner(sb, structName, isDouble: false);
                if (categories.Length > 0)
                    AppendFilteredScanner(sb, structName, isDouble: false);
            }
            if (hasDoubleMetric)
            {
                AppendUnfilteredScanner(sb, structName, isDouble: true);
                if (categories.Length > 0)
                    AppendFilteredScanner(sb, structName, isDouble: true);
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

        context.AddSource($"{structName}_Generated.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static void AppendUnfilteredScanner(StringBuilder sb, string structName, bool isDouble)
    {
        string clrType = isDouble ? "double" : "float";
        string methodSuffix = isDouble ? "Double" : string.Empty;

        sb.AppendLine();
        sb.AppendLine($"    private static (double Sum, long Count) ScanChunkUnfiltered{methodSuffix}(");
        sb.AppendLine("        string chunkFilePath,");
        sb.AppendLine("        int metricDescriptorPos,");
        sb.AppendLine($"        {clrType}[] metricArray,");
        sb.AppendLine("        byte[] compressedMetricBuffer,");
        sb.AppendLine($"        {structName}QueryBuffers buffers,");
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
        sb.AppendLine("        using var mmf = MemoryMappedFile.CreateFromFile(handle, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);");
        sb.AppendLine("        int startIndex = 0;");
        sb.AppendLine("        int endIndex = rowCount;");
        sb.AppendLine("        if (!(minTimestamp >= startTimestamp && maxTimestamp <= endTimestamp))");
        sb.AppendLine("        {");
        sb.AppendLine("            if ((uint)tsLen > (uint)buffers.CompressedTimestampBuffer.Length) throw new InvalidDataException(\"Invalid compressed timestamp length.\");");
        sb.AppendLine("            using (var tsAccessor = mmf.CreateViewAccessor(tsOffset, tsLen, MemoryMappedFileAccess.Read))");
        sb.AppendLine("            {");
        sb.AppendLine("                tsAccessor.ReadArray(0, buffers.CompressedTimestampBuffer, 0, tsLen);");
        sb.AppendLine("            }");
        sb.AppendLine("            Span<long> timestamps = buffers.Timestamps.AsSpan(0, rowCount);");
        sb.AppendLine("            TimestampCompressor.Decompress(buffers.CompressedTimestampBuffer.AsSpan(0, tsLen), timestamps);");
        sb.AppendLine("            startIndex = LowerBound(timestamps, startTimestamp);");
        sb.AppendLine("            endIndex = UpperBound(timestamps, endTimestamp);");
        sb.AppendLine("            if (endIndex <= startIndex) return (0.0, 0);");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        if ((uint)metricLen > (uint)compressedMetricBuffer.Length) throw new InvalidDataException(\"Invalid compressed metric length.\");");
        sb.AppendLine("        using (var metricAccessor = mmf.CreateViewAccessor(metricOffset, metricLen, MemoryMappedFileAccess.Read))");
        sb.AppendLine("        {");
        sb.AppendLine("            metricAccessor.ReadArray(0, compressedMetricBuffer, 0, metricLen);");
        sb.AppendLine("        }");
        sb.AppendLine($"        Span<{clrType}> metricSpan = metricArray.AsSpan(0, rowCount);");
        sb.AppendLine("        GorillaCompressor.Decompress(compressedMetricBuffer.AsSpan(0, metricLen), metricSpan);");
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

    private static void AppendFilteredScanner(StringBuilder sb, string structName, bool isDouble)
    {
        string clrType = isDouble ? "double" : "float";
        string methodSuffix = isDouble ? "Double" : string.Empty;

        sb.AppendLine();
        sb.AppendLine($"    private static (double Sum, long Count) ScanChunkFiltered{methodSuffix}(");
        sb.AppendLine("        string chunkFilePath,");
        sb.AppendLine("        int metricDescriptorPos,");
        sb.AppendLine($"        {clrType}[] metricArray,");
        sb.AppendLine("        byte[] compressedMetricBuffer,");
        sb.AppendLine("        int catDescriptorPos,");
        sb.AppendLine("        int[] catArray,");
        sb.AppendLine("        byte[] compressedCatBuffer,");
        sb.AppendLine("        int targetCategory,");
        sb.AppendLine($"        {structName}QueryBuffers buffers,");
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
        sb.AppendLine("        using var mmf = MemoryMappedFile.CreateFromFile(handle, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);");
        sb.AppendLine("        int startIndex = 0;");
        sb.AppendLine("        int endIndex = rowCount;");
        sb.AppendLine("        if (!(minTimestamp >= startTimestamp && maxTimestamp <= endTimestamp))");
        sb.AppendLine("        {");
        sb.AppendLine("            if ((uint)tsLen > (uint)buffers.CompressedTimestampBuffer.Length) throw new InvalidDataException(\"Invalid compressed timestamp length.\");");
        sb.AppendLine("            using (var tsAccessor = mmf.CreateViewAccessor(tsOffset, tsLen, MemoryMappedFileAccess.Read))");
        sb.AppendLine("            {");
        sb.AppendLine("                tsAccessor.ReadArray(0, buffers.CompressedTimestampBuffer, 0, tsLen);");
        sb.AppendLine("            }");
        sb.AppendLine("            Span<long> timestamps = buffers.Timestamps.AsSpan(0, rowCount);");
        sb.AppendLine("            TimestampCompressor.Decompress(buffers.CompressedTimestampBuffer.AsSpan(0, tsLen), timestamps);");
        sb.AppendLine("            startIndex = LowerBound(timestamps, startTimestamp);");
        sb.AppendLine("            endIndex = UpperBound(timestamps, endTimestamp);");
        sb.AppendLine("            if (endIndex <= startIndex) return (0.0, 0);");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine("        if ((uint)metricLen > (uint)compressedMetricBuffer.Length) throw new InvalidDataException(\"Invalid compressed metric length.\");");
        sb.AppendLine("        using (var metricAccessor = mmf.CreateViewAccessor(metricOffset, metricLen, MemoryMappedFileAccess.Read))");
        sb.AppendLine("        {");
        sb.AppendLine("            metricAccessor.ReadArray(0, compressedMetricBuffer, 0, metricLen);");
        sb.AppendLine("        }");
        sb.AppendLine("        if ((uint)catLen > (uint)compressedCatBuffer.Length) throw new InvalidDataException(\"Invalid compressed category length.\");");
        sb.AppendLine("        using (var catAccessor = mmf.CreateViewAccessor(catOffset, catLen, MemoryMappedFileAccess.Read))");
        sb.AppendLine("        {");
        sb.AppendLine("            catAccessor.ReadArray(0, compressedCatBuffer, 0, catLen);");
        sb.AppendLine("        }");
        sb.AppendLine();
        sb.AppendLine($"        Span<{clrType}> metricSpan = metricArray.AsSpan(0, rowCount);");
        sb.AppendLine("        Span<int> catSpan = catArray.AsSpan(0, rowCount);");
        sb.AppendLine("        GorillaCompressor.Decompress(compressedMetricBuffer.AsSpan(0, metricLen), metricSpan);");
        sb.AppendLine("        IntegerRleCompressor.Decompress(compressedCatBuffer.AsSpan(0, catLen), catSpan);");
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

    private sealed class InvalidMetricModel : IEquatable<InvalidMetricModel>
    {
        public string Name { get; }
        public string TypeName { get; }
        public Location? Location { get; }

        public InvalidMetricModel(string name, string typeName, Location? location)
        {
            Name = name;
            TypeName = typeName;
            Location = location;
        }

        public bool Equals(InvalidMetricModel? other) =>
            other is not null && Name == other.Name && TypeName == other.TypeName;

        public override bool Equals(object? obj) => Equals(obj as InvalidMetricModel);

        public override int GetHashCode() => unchecked(Name.GetHashCode() * 31 + TypeName.GetHashCode());
    }

    private sealed class ChronoTableModel : IEquatable<ChronoTableModel>
    {
        public string StructName { get; }
        public string Namespace { get; }
        public string TimestampField { get; }
        public ImmutableArray<MetricFieldModel> Metrics { get; }
        public ImmutableArray<string> Categories { get; }
        public ImmutableArray<InvalidMetricModel> InvalidMetrics { get; }

        public ChronoTableModel(
            string structName,
            string ns,
            string timestampField,
            ImmutableArray<MetricFieldModel> metrics,
            ImmutableArray<string> categories,
            ImmutableArray<InvalidMetricModel> invalidMetrics)
        {
            StructName = structName;
            Namespace = ns;
            TimestampField = timestampField;
            Metrics = metrics;
            Categories = categories;
            InvalidMetrics = invalidMetrics;
        }

        public bool Equals(ChronoTableModel? other)
        {
            if (other is null) return false;
            if (ReferenceEquals(this, other)) return true;

            return StructName == other.StructName &&
                   Namespace == other.Namespace &&
                   TimestampField == other.TimestampField &&
                   Metrics.SequenceEqual(other.Metrics) &&
                   Categories.SequenceEqual(other.Categories) &&
                   InvalidMetrics.SequenceEqual(other.InvalidMetrics);
        }

        public override bool Equals(object? obj) => Equals(obj as ChronoTableModel);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + StructName.GetHashCode();
                hash = hash * 31 + Namespace.GetHashCode();
                hash = hash * 31 + TimestampField.GetHashCode();
                foreach (var m in Metrics) hash = hash * 31 + m.GetHashCode();
                foreach (string c in Categories) hash = hash * 31 + c.GetHashCode();
                foreach (var inv in InvalidMetrics) hash = hash * 31 + inv.GetHashCode();
                return hash;
            }
        }
    }
}
