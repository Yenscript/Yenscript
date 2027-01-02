using System.Text.Json;
using Xunit;
using Yenscript.Cli.Commands;
using Yenscript.Cli.Io;
using Yenscript.Cli.Rendering;
using Yenscript.Core;

namespace Yenscript.Cli.Tests;

public sealed class WasmBuildCommandTests
{
    [Fact]
    public void CheckRequiresMainAndDoesNotWrite()
    {
        using var dir = new TestDirectory();
        var source = dir.Write("main.ys", "fn main() { const _x: int = 2 * 3; }");
        Assert.Equal(0, WasmBuildCommand.Check(source, TextWriter.Null));
        Assert.Empty(Directory.GetFiles(dir.Source, "*.wasm"));
        File.WriteAllText(source, "var x: int = 1;");
        var errors = new StringWriter();
        Assert.Equal(1, WasmBuildCommand.Check(source, errors));
        Assert.Contains("E200", errors.ToString());
    }

    [Fact]
    public void CheckReportsCompilationStages()
    {
        using var dir = new TestDirectory();
        var source = dir.Write("main.ys", "fn main() { const _x: int = 2 * 3; }");
        var progress = new StringWriter();

        Assert.Equal(0, WasmBuildCommand.Check(source, TextWriter.Null, progress));

        var text = progress.ToString();
        Assert.Contains("[1/6] read source", text);
        Assert.Contains("[3/6] parse source", text);
        Assert.Contains("[6/6] emit WebAssembly text", text);
        Assert.True(text.IndexOf("[1/6]", StringComparison.Ordinal) < text.IndexOf("[6/6]", StringComparison.Ordinal));
    }

    [Fact]
    public void LongSourceLinesAreTruncated()
    {
        using var dir = new TestDirectory();
        var longLine = "fn main() { const x: int = 1 + ; } // " + new string(' ', 300);
        var source = dir.Write("main.ys", longLine);
        var errors = new StringWriter();

        Assert.Equal(1, WasmBuildCommand.Check(source, errors));

        var text = errors.ToString();
        var renderedLine = text.Split('\n').First(line => line.Contains("const x", StringComparison.Ordinal));
        Assert.Contains("...", renderedLine);
        Assert.True(renderedLine.Length <= 140, renderedLine);
        Assert.DoesNotContain(longLine, text);
    }

    [Fact]
    public async Task BuildReportsCompilationStages()
    {
        using var dir = new TestDirectory();
        var source = dir.Write("main.ys", "fn main() { const _x: int = 2 * 3; }");
        var output = Path.Combine(dir.Root, "main.wasm");
        var progress = new StringWriter();
        var errors = new StringWriter();

        Assert.Equal(0, await WasmBuildCommand.RunAsync(source, output, null, errors, CancellationToken.None, progress));

        Assert.Empty(errors.ToString());
        var text = progress.ToString();
        Assert.Contains("[1/8] read source", text);
        Assert.Contains("[3/8] parse source", text);
        Assert.Contains("[7/8] assemble WebAssembly", text);
        Assert.Contains("[8/8] write artifacts", text);
        Assert.True(text.IndexOf("[1/8]", StringComparison.Ordinal) < text.IndexOf("[8/8]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BuildUsesEmbeddedWat2WasmByDefault()
    {
        using var dir = new TestDirectory();
        var source = dir.Write("main.ys", "fn main() { const _x: int = 2 * 3; }");
        var output = Path.Combine(dir.Root, "main.wasm");
        var errors = new StringWriter();
        Assert.Equal(0, await WasmBuildCommand.RunAsync(source, output, null, errors, CancellationToken.None));
        Assert.Empty(errors.ToString());
        Assert.True(File.Exists(output));
        Assert.True(File.Exists(Path.ChangeExtension(output, ".wat")));
        Assert.True(File.Exists(Path.ChangeExtension(output, ".meta.json")));
        Assert.Empty(Directory.GetFiles(dir.Root, ".yenscript-*"));
    }

    [Fact]
    public async Task BuildMapsModuleBodiesAndEmitsFunctionNames()
    {
        using var dir = new TestDirectory();
        dir.Write("geometry.ys", "fn add(left: int, right: int): int { while (left < 0) { return add(left + 1, right); } return left + right; }");
        var source = dir.Write(
            "main.ys",
            "using module \"geometry.ys\" as g; from g import add; fn main() { const _x: int = add(1, 2); }");
        var output = Path.Combine(dir.Root, "main.wasm");
        var errors = new StringWriter();

        Assert.Equal(0, await WasmBuildCommand.RunAsync(source, output, null, errors, CancellationToken.None));
        Assert.Empty(errors.ToString());

        using var metadata = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(output, ".meta.json")));
        var files = metadata.RootElement.GetProperty("mappings").EnumerateArray()
            .Select(mapping => mapping.GetProperty("file").GetString()!)
            .ToHashSet();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        Assert.Contains(files, file => string.Equals(file, Path.GetFullPath(source), comparison));
        Assert.Contains(files, file => string.Equals(file, Path.GetFullPath(Path.Combine(dir.Source, "geometry.ys")), comparison));

        Assert.Contains("_add", File.ReadAllText(Path.ChangeExtension(output, ".wat")));
        Assert.Contains("add", System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(output)));
    }

    [Fact]
    public async Task BuildMapsInlinedModuleBodies()
    {
        using var dir = new TestDirectory();
        dir.Write("geometry.ys", "fn add(left: int, right: int): int { while (left < 0) { return left; } return left + right; }");
        var source = dir.Write(
            "main.ys",
            "using module \"geometry.ys\" as g; from g import add; fn main() { const _x: int = add(1, 2); }");
        var output = Path.Combine(dir.Root, "main.wasm");
        var errors = new StringWriter();

        Assert.Equal(0, await WasmBuildCommand.RunAsync(source, output, null, errors, CancellationToken.None));
        Assert.Empty(errors.ToString());

        using var metadata = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(output, ".meta.json")));
        var files = metadata.RootElement.GetProperty("mappings").EnumerateArray()
            .Select(mapping => mapping.GetProperty("file").GetString()!)
            .ToHashSet();
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        Assert.Contains(files, file => string.Equals(file, Path.GetFullPath(Path.Combine(dir.Source, "geometry.ys")), comparison));
        Assert.Contains(files, file => string.Equals(file, Path.GetFullPath(source), comparison));
    }

    [Fact]
    public void EmbeddedWat2WasmResourceIsAvailable()
    {
        var executable = EmbeddedTools.ExtractWat2Wasm(out var directory);
        try
        {
            Assert.True(File.Exists(executable));
            Assert.True(new FileInfo(executable).Length > 0);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task MissingAssemblerPreservesPreviousOutput()
    {
        using var dir = new TestDirectory();
        var source = dir.Write("main.ys", "fn main() {}");
        var output = Path.Combine(dir.Root, "previous.wasm");
        File.WriteAllText(output, "previous");
        var errors = new StringWriter();
        Assert.Equal(1, await WasmBuildCommand.RunAsync(source, output,
            Path.Combine(dir.Root, "missing-assembler"), errors, CancellationToken.None));
        Assert.Equal("previous", File.ReadAllText(output));
        Assert.Contains("E205", errors.ToString());
        Assert.Empty(Directory.GetFiles(dir.Root, ".yenscript-*"));
    }

    [Fact]
    public void MetadataRejectsNonWasmAssemblerOutput()
    {
        Assert.Throws<IOException>(() => WasmMetadata.Create([1, 2, 3], "", "main.ys", ""));
    }

    [Fact]
    public void MetadataUsesActualBinaryInstructionOffsets()
    {
        // A complete core module with one type, one function, and nop/end code.
        byte[] binary = [0, 97, 115, 109, 1, 0, 0, 0, 1, 4, 1, 96, 0, 0, 3, 2, 1, 0, 10, 5, 1, 3, 0, 1, 11];
        using var metadata = JsonDocument.Parse(WasmMetadata.Create(binary, "nop ;; ys:4:7", "main.ys", "fn main() {}"));
        var mapping = metadata.RootElement.GetProperty("mappings")[0];
        Assert.Equal(23, mapping.GetProperty("offset").GetInt32());
        Assert.Equal(4, mapping.GetProperty("line").GetInt32());
        Assert.Equal(7, mapping.GetProperty("column").GetInt32());
    }

    [Fact]
    public void MetadataRejectsTruncatedImportWithoutUnhandledException()
    {
        byte[] binary = [0, 97, 115, 109, 1, 0, 0, 0, 2, 1, 1];
        Assert.Throws<IOException>(() => WasmMetadata.Create(binary, "", "main.ys", ""));
    }

    [Fact]
    public void PackageSyntaxErrorsAreReportedAgainstThePackageFile()
    {
        using var dir = new TestDirectory();
        dir.Write("broken.ysp",
            "package broken;\nversion \"1.0.0\";\nnative function f(x: int): int @host \"h\" \"f\"\n");
        var source = dir.Write("main.ys", "using package \"broken.ysp\" as b; fn main() {}");
        var errors = new StringWriter();
        Assert.Equal(1, WasmBuildCommand.Check(source, errors));
        var text = errors.ToString();
        Assert.Contains("E210", text);
        Assert.Contains("broken.ysp:3:45", text);
        Assert.Contains("Expected ';'", text);
    }

    [Fact]
    public void ModuleFunctionErrorsUseTheModuleFileAndLine()
    {
        using var dir = new TestDirectory();
        dir.Write("broken.ys",
            "fn helper(): int {\n    const a: int = 1;\n    const b: int = 2;\n    return true;\n}");
        var source = dir.Write("main.ys",
            "using module \"broken.ys\" as m; from m import helper; fn main() { const x: int = helper(); }");
        var errors = new StringWriter();
        Assert.Equal(1, WasmBuildCommand.Check(source, errors));
        var text = errors.ToString();
        Assert.Contains("E105", text);
        Assert.Contains("broken.ys:4:12", text);
        Assert.Contains("Module broken.ys (4:12)", text);
    }

    [Fact]
    public void MetadataRecordsSourceFunctionExports()
    {
        // Minimal module: magic plus one export section with a source function export.
        byte[] binary = [0, 97, 115, 109, 1, 0, 0, 0, 7, 7, 1, 3, 97, 100, 100, 0, 0];
        using var metadata = JsonDocument.Parse(WasmMetadata.Create(binary, "", "main.ys", ""));
        var exports = metadata.RootElement.GetProperty("exports");
        Assert.Equal("add", exports[0].GetProperty("name").GetString());
        Assert.Equal(0, exports[0].GetProperty("functionIndex").GetInt32());
    }

    [Fact]
    public void MetadataReadsF32Instructions()
    {
        // Minimal module whose only function body contains f32.const and drop.
        byte[] binary =
        [
            0, 97, 115, 109, 1, 0, 0, 0,
            1, 4, 1, 0x60, 0, 0,
            3, 2, 1, 0,
            10, 10, 1, 8, 0, 0x43, 0, 0, 0, 0, 0x1a, 0x0b
        ];
        using var metadata = JsonDocument.Parse(WasmMetadata.Create(binary, "", "main.ys", ""));
        Assert.Equal(2, metadata.RootElement.GetProperty("version").GetInt32());
    }

    [Fact]
    public async Task BuildDoesNotOverwriteSourceWithWrongOutputExtension()
    {
        using var dir = new TestDirectory();
        var source = dir.Write("main.ys", "fn main() {}");
        Assert.Equal(1, await WasmBuildCommand.RunAsync(source, source, "wat2wasm", TextWriter.Null, CancellationToken.None));
        Assert.Equal("fn main() {}", File.ReadAllText(source));
    }

    [Fact]
    public async Task CliRequiresOutputArgument()
    {
        Assert.NotEqual(0, await Program.Main(["build", "main.ys"]));
    }

    [Fact]
    public void DiagnosticTreeDrawsCascadesAndCanHideThem()
    {
        using var dir = new TestDirectory();
        var source = dir.Write("main.ys",
            "fn main() { const x: Missing = 1; const y: int = x |> addOne; }");
        var errors = new StringWriter();

        Assert.Equal(1, WasmBuildCommand.Check(source, errors));

        var lines = errors.ToString().Split('\n');
        Assert.Contains(lines, line => line.StartsWith("error[E102]", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Contains("╰─ error[E100]", StringComparison.Ordinal));

        var hidden = new StringWriter();
        Assert.Equal(1, WasmBuildCommand.Check(source, hidden, TextWriter.Null, showCascades: false));
        Assert.Contains("E102", hidden.ToString());
        Assert.DoesNotContain("Unknown function 'addOne'", hidden.ToString());
    }

    [Fact]
    public void DiagnosticRendererColorsErrors()
    {
        var diagnostic = new Diagnostic(
            Severity.Error,
            "E105",
            "Expected int",
            new Position(1, 1),
            null,
            null);
        var output = new StringWriter();

        DiagnosticRenderer.Render(output, "main.ys", "const x: int = true;", diagnostic, color: true);

        var rendered = output.ToString();
        Assert.Contains("\u001b[1;31merror\u001b[0m", rendered);
        Assert.Contains("\u001b[36m[E105]\u001b[0m", rendered);
    }

    [Fact]
    public void DiagnosticRendererKeepsGutterAlignedForThreeDigitLines()
    {
        var source = string.Join('\n', Enumerable.Repeat("", 119)) + "\n    bad";
        var diagnostic = new Diagnostic(
            Severity.Error,
            "E105",
            "Expected int",
            new Position(120, 5),
            null,
            null);
        var output = new StringWriter();

        DiagnosticRenderer.Render(output, "main.ys", source, diagnostic);

        var gutterLines = output.ToString()
            .Split('\n')
            .Where(line => line.Contains('|'))
            .ToList();
        Assert.NotEmpty(gutterLines);
        Assert.Single(gutterLines.Select(line => line.IndexOf('|')).Distinct());
    }

    [Fact]
    public async Task BuildEmitsExpressionAndVariableDebugMetadata()
    {
        using var dir = new TestDirectory();
        var source = dir.Write("main.ys",
            "fn add(a: int, b: int): int { return a + b; } fn main() { var value: int = add(2, 3); value = value + 1; }");
        var output = Path.Combine(dir.Root, "main.wasm");
        var errors = new StringWriter();

        Assert.Equal(0, await WasmBuildCommand.RunAsync(source, output, null, errors, CancellationToken.None));
        Assert.Empty(errors.ToString());

        using var metadata = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(output, ".meta.json")));
        var root = metadata.RootElement;
        Assert.True(root.GetProperty("functions").GetArrayLength() > 0);

        var variable = root.GetProperty("variables").EnumerateArray()
            .First(entry => entry.GetProperty("name").GetString() == "value");
        Assert.Equal("variable", variable.GetProperty("kind").GetString());
        Assert.True(variable.GetProperty("localIndex").GetInt32() >= 0);
        Assert.Equal("int", variable.GetProperty("type").GetString());
        Assert.True(variable.GetProperty("endColumn").GetInt32() >= variable.GetProperty("column").GetInt32());

        var expression = root.GetProperty("expressions").EnumerateArray()
            .First(entry => entry.GetProperty("kind").GetString() == "binary");
        Assert.True(expression.GetProperty("endColumn").GetInt32() > expression.GetProperty("column").GetInt32());

        var mapping = root.GetProperty("mappings")[0];
        Assert.True(mapping.TryGetProperty("endLine", out _));
        Assert.True(mapping.TryGetProperty("endColumn", out _));

        var mappingIndices = root.GetProperty("mappings").EnumerateArray()
            .Select(entry => entry.GetProperty("functionIndex").GetInt32()).ToHashSet();
        Assert.All(root.GetProperty("functions").EnumerateArray(),
            entry => Assert.Contains(entry.GetProperty("functionIndex").GetInt32(), mappingIndices));
        Assert.All(root.GetProperty("variables").EnumerateArray(),
            entry => Assert.Contains(entry.GetProperty("functionIndex").GetInt32(), mappingIndices));
        Assert.All(root.GetProperty("expressions").EnumerateArray(),
            entry => Assert.Contains(entry.GetProperty("functionIndex").GetInt32(), mappingIndices));
    }

    [Fact]
    public void MetadataReadsMarkerEndPositions()
    {
        byte[] binary = [0, 97, 115, 109, 1, 0, 0, 0, 1, 4, 1, 96, 0, 0, 3, 2, 1, 0, 10, 5, 1, 3, 0, 1, 11];
        using var metadata = JsonDocument.Parse(
            WasmMetadata.Create(binary, "nop ;; ys:4:7:5:9", "main.ys", "fn main() {}"));
        var mapping = metadata.RootElement.GetProperty("mappings")[0];
        Assert.Equal(4, mapping.GetProperty("line").GetInt32());
        Assert.Equal(7, mapping.GetProperty("column").GetInt32());
        Assert.Equal(5, mapping.GetProperty("endLine").GetInt32());
        Assert.Equal(9, mapping.GetProperty("endColumn").GetInt32());
    }

    [Fact]
    public async Task BuildReportsCancellation()
    {
        using var dir = new TestDirectory();
        var source = dir.Write("main.ys", "fn main() {}");
        var output = Path.Combine(dir.Root, "main.wasm");
        var errors = new StringWriter();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        Assert.Equal(1, await WasmBuildCommand.RunAsync(source, output, null, errors, cancellation.Token));
        Assert.Contains("Compilation cancelled", errors.ToString());
        Assert.False(File.Exists(output));
    }
}
