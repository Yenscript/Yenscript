using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Yenscript.Core;

namespace Yenscript.Cli.Io;

/// Reads the assembled binary; metadata offsets are never guessed from WAT lines.
public static class WasmMetadata
{
    public sealed record Mapping(int FunctionIndex, int Offset, int FunctionOffset, int Line, int Column, int EndLine, int EndColumn, string? File = null);
    public sealed record Export(string Name, int FunctionIndex);
    public sealed record DebugFunction(int FunctionIndex, string Name, string File, int Line, int Column, int EndLine, int EndColumn);
    public sealed record DebugVariable(int FunctionIndex, string Name, string Kind, int LocalIndex, string Type, string File, int Line, int Column, int EndLine, int EndColumn);
    public sealed record DebugExpression(int FunctionIndex, string Kind, string File, int Line, int Column, int EndLine, int EndColumn);
    public sealed record Document(int Version, string Source, string SourceSha256, string WasmSha256, string OffsetConvention, List<Mapping> Mappings, List<Export> Exports, List<DebugFunction> Functions, List<DebugVariable> Variables, List<DebugExpression> Expressions);
    private sealed record WatMarker(bool IsFile, string Value, int Line = 0, int Column = 0, int EndLine = 0, int EndColumn = 0);

    /// Exports owned by the generated ABI; source `export fn` names cannot use them.
    private static readonly HashSet<string> GeneratedExportNames = ["_start", "alloc", "free"];

    public static string Create(
        byte[] binary, string wat, string source, string sourceText,
        IReadOnlyDictionary<string, string>? moduleIdentities = null,
        WasmDebugInfo? debugInfo = null)
    {
        try { return CreateChecked(binary, wat, source, sourceText, moduleIdentities, debugInfo); }
        catch (Exception error) when (error is IndexOutOfRangeException or OverflowException or ArgumentOutOfRangeException)
        {
            throw new IOException("Malformed WebAssembly while reading instruction metadata", error);
        }
    }

    private static string CreateChecked(
        byte[] binary, string wat, string source, string sourceText,
        IReadOnlyDictionary<string, string>? moduleIdentities, WasmDebugInfo? debugInfo)
    {
        if (binary.Length < 8 || !binary.AsSpan(0, 8).SequenceEqual(new byte[] { 0, 97, 115, 109, 1, 0, 0, 0 }))
            throw new IOException("Assembler output is not a core WebAssembly v1 module");
        var markers = new List<WatMarker>();
        foreach (Match match in Regex.Matches(wat, @";; (ysfile|ys):([^\r\n]+)"))
        {
            var value = match.Groups[2].Value;
            if (match.Groups[1].Value == "ysfile")
            {
                markers.Add(new(true, value));
            }
            else
            {
                var parts = value.Split(':');
                if (parts.Length is not (2 or 4)
                    || !int.TryParse(parts[0], out var line)
                    || !int.TryParse(parts[1], out var column))
                    throw new IOException("Invalid source marker in WAT");
                if (parts.Length == 2)
                    markers.Add(new(false, value, line, column, line, column));
                else if (int.TryParse(parts[2], out var endLine) && int.TryParse(parts[3], out var endColumn))
                    markers.Add(new(false, value, line, column, endLine, endColumn));
                else
                    throw new IOException("Invalid source marker in WAT");
            }
        }

        var mainFile = Path.GetFullPath(source);
        var mainDirectory = Path.GetDirectoryName(mainFile)!;
        string ResolveFile(string reference) =>
            reference == "\u0000main"
                ? mainFile
                : moduleIdentities != null && moduleIdentities.TryGetValue(reference, out var identity)
                    ? Path.GetFullPath(identity)
                    : Path.IsPathRooted(reference)
                        ? Path.GetFullPath(reference)
                        : Path.GetFullPath(Path.Combine(mainDirectory, reference));
        var mappings = new List<Mapping>();
        var exports = new List<Export>();
        var cursor = 8;
        var importedFunctions = 0;
        var markerIndex = 0;
        int Uleb()
        {
            uint value = 0;
            var shift = 0;
            while (true)
            {
                if (cursor >= binary.Length || shift >= 35) throw new IOException("Invalid LEB128");
                var b = binary[cursor++];
                value |= (uint)(b & 127) << shift;
                if ((b & 128) == 0) break;
                shift += 7;
            }
            if (value > int.MaxValue) throw new IOException("WASM size exceeds supported metadata limits");
            return (int)value;
        }
        void SkipLeb(int maxBytes = 5)
        {
            for (var i = 0; i < maxBytes; i++)
            {
                if (cursor >= binary.Length) throw new IOException("Truncated LEB128");
                if ((binary[cursor++] & 128) == 0) return;
            }
            throw new IOException(maxBytes == 5 ? "Invalid i32 LEB128" : "Invalid i64 LEB128");
        }
        void SkipName()
        {
            var length = Uleb();
            cursor = checked(cursor + length);
            if (cursor > binary.Length) throw new IOException("Truncated WASM name");
        }
        while (cursor < binary.Length)
        {
            var section = binary[cursor++];
            var length = Uleb();
            var end = checked(cursor + length);
            if (end > binary.Length) throw new IOException("Truncated WASM section");
            if (section == 2)
            {
                var count = Uleb();
                for (var i = 0; i < count; i++)
                {
                    SkipName(); SkipName();
                    if (binary[cursor++] != 0) throw new IOException("Only function imports are supported");
                    Uleb(); importedFunctions++;
                }
            }
            if (section == 7)
            {
                var count = Uleb();
                for (var i = 0; i < count; i++)
                {
                    var nameLength = Uleb();
                    var nameStart = cursor;
                    cursor = checked(cursor + nameLength);
                    if (cursor > end) throw new IOException("Truncated WASM export name");
                    var name = System.Text.Encoding.UTF8.GetString(binary, nameStart, nameLength);
                    if (cursor >= end) throw new IOException("Truncated WASM export");
                    var kind = binary[cursor++];
                    var index = Uleb();
                    if (kind == 0 && !GeneratedExportNames.Contains(name))
                        exports.Add(new Export(name, index));
                }
                if (cursor > end) throw new IOException("Invalid export section boundary");
            }
            if (section == 10)
            {
                var count = Uleb();
                for (var f = 0; f < count; f++)
                {
                    var size = Uleb();
                    var bodyStart = cursor;
                    var bodyEnd = checked(cursor + size);
                    if (bodyEnd > end) throw new IOException("Truncated function body");
                    var locals = Uleb();
                    for (var i = 0; i < locals; i++) { Uleb(); cursor++; }
                    (int Line, int Column, int EndLine, int EndColumn)? active = null;
                    var activeFile = mainFile;
                    while (cursor < bodyEnd)
                    {
                        var offset = cursor;
                        var opcode = binary[cursor++];
                        if (opcode == 0x01)
                        {
                            if (markerIndex >= markers.Count) throw new IOException("Unexpected source marker in WASM");
                            var marker = markers[markerIndex++];

                            if (marker.IsFile)
                            {
                                var reference = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(marker.Value));
                                activeFile = ResolveFile(reference);
                            }
                            else
                            {
                                active = (marker.Line, marker.Column, marker.EndLine, marker.EndColumn);
                            }
                        }
                        if (active is { } position)
                            mappings.Add(new(f + importedFunctions, offset, offset - bodyStart, position.Line, position.Column, position.EndLine, position.EndColumn, activeFile));
                        switch (opcode)
                        {
                            case 0x02: case 0x03: case 0x04: SkipLeb(); break;
                            case 0x0c:
                            case 0x0d:
                            case 0x10:
                            case 0x20:
                            case 0x21:
                            case 0x22:
                            case 0x23:
                            case 0x24: Uleb(); break;
                            case >= 0x28 and <= 0x3e: Uleb(); Uleb(); break;
                            case 0xfc:
                                var bulk = Uleb();
                                if (bulk == 10)
                                {
                                    Uleb();
                                    Uleb();
                                }
                                else if (bulk == 11)
                                {
                                    Uleb();
                                }
                                else
                                {
                                    throw new IOException("Unsupported bulk-memory instruction");
                                }
                                break;
                            case 0x3f: case 0x40: Uleb(); break;
                            case 0x41: SkipLeb(); break;
                            case 0x42: SkipLeb(10); break;
                            case 0x43:
                                cursor = checked(cursor + 4);
                                if (cursor > bodyEnd) throw new IOException("Truncated f32 constant");
                                break;
                            case 0x44:
                                cursor = checked(cursor + 8);
                                if (cursor > bodyEnd) throw new IOException("Truncated f64 constant");
                                break;
                            case 0x00: case 0x01: case 0x05: case 0x0b: case 0x0f: case 0x1a: case 0x1b: break;
                            default:
                                if (opcode is < 0x45 or > 0xc4)
                                    throw new IOException($"Unsupported instruction 0x{opcode:x2} in metadata reader");
                                break;
                        }
                    }
                    if (cursor != bodyEnd) throw new IOException("Invalid function instruction boundary");
                }
            }
            cursor = end;
        }
        if (markerIndex != markers.Count) throw new IOException("WASM source markers do not match WAT");
        var debugFunctions = new List<DebugFunction>();
        var debugVariables = new List<DebugVariable>();
        var debugExpressions = new List<DebugExpression>();
        if (debugInfo is not null)
        {
            foreach (var functionInfo in debugInfo.Functions)
            {
                var file = ResolveFile(functionInfo.DebugSpan.FileReference);
                var span = functionInfo.DebugSpan;
                debugFunctions.Add(new(functionInfo.DebugFunctionIndex, functionInfo.DebugName, file,
                    span.StartLine, span.StartColumn, span.EndLine, span.EndColumn));
                foreach (var variable in functionInfo.DebugVariables)
                {
                    var variableSpan = variable.DebugSpan;
                    debugVariables.Add(new(variable.DebugFunctionIndex, variable.DebugName, variable.DebugKind,
                        variable.DebugLocalIndex, variable.DebugType, ResolveFile(variableSpan.FileReference),
                        variableSpan.StartLine, variableSpan.StartColumn, variableSpan.EndLine, variableSpan.EndColumn));
                }
                foreach (var expression in functionInfo.DebugExpressions)
                {
                    var expressionSpan = expression.DebugSpan;
                    debugExpressions.Add(new(expression.DebugFunctionIndex, expression.DebugKind,
                        ResolveFile(expressionSpan.FileReference), expressionSpan.StartLine, expressionSpan.StartColumn,
                        expressionSpan.EndLine, expressionSpan.EndColumn));
                }
            }
        }
        var document = new Document(2, mainFile,
            Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(sourceText))).ToLowerInvariant(),
            Convert.ToHexString(SHA256.HashData(binary)).ToLowerInvariant(),
            "absolute-byte-offset-and-function-body-relative-offset", mappings, exports,
            debugFunctions, debugVariables, debugExpressions);
        return JsonSerializer.Serialize(document, MetadataJsonContext.Default.Document);
    }
}
