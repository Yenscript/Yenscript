using System.Diagnostics;
using Yenscript.Cli.Rendering;
using Yenscript.Core;

namespace Yenscript.Cli.Commands;

public static class WasmBuildCommand
{
    private static void ReportCoreStage(StageProgress progress, string stage)
    {
        progress.Start(stage switch
        {
            "parse" => "parse source",
            "resolve" => "resolve packages, signatures and exports",
            "lower" => "lower functions",
            "emit" => "emit WebAssembly text",
            _ => stage
        });
    }

    private static void RenderDiagnostics(
        TextWriter stderr,
        string path,
        string source,
        IEnumerable<Diagnostic> diagnostics,
        bool showCascades,
        Io.WasmSourceSet? sources = null)
    {
        var resolved = diagnostics.Select(diagnostic => ResolveFile(diagnostic, sources)).ToList();
        var firstGroup = true;

        foreach (var group in resolved.GroupBy(diagnostic => diagnostic.File?.Value ?? path))
        {
            var groupPath = group.Key;
            var groupSource = source;

            if (!string.Equals(groupPath, path, StringComparison.OrdinalIgnoreCase) && File.Exists(groupPath))
                groupSource = File.ReadAllText(groupPath);

            if (!firstGroup)
                stderr.WriteLine();

            firstGroup = false;
            var tree = DiagnosticTree.buildFromSeq(groupSource, group);
            DiagnosticRenderer.RenderTree(stderr, groupPath, groupSource, tree, showCascades);
        }
    }

    private static Diagnostic ResolveFile(Diagnostic diagnostic, Io.WasmSourceSet? sources)
    {
        var file = diagnostic.File?.Value;
        if (file is null || sources is null)
            return diagnostic;

        string? mapped = null;
        if (sources.ModuleIdentities.TryGetValue(file, out var modulePath))
            mapped = modulePath;
        else if (sources.PackageIdentities.TryGetValue(file, out var packagePath))
            mapped = packagePath;

        if (mapped is null || string.Equals(mapped, file, StringComparison.Ordinal))
            return diagnostic;

        return new Diagnostic(
            diagnostic.Severity,
            diagnostic.Code,
            diagnostic.Message,
            diagnostic.Position,
            diagnostic.EndPosition,
            mapped);
    }

    public static int Check(
        string source,
        TextWriter stderr,
        TextWriter? progress = null,
        bool showCascades = true,
        CancellationToken cancellationToken = default,
        CompileBudgets? budgets = null)
    {
        var stages = new StageProgress(progress, 6);
        try
        {
            if (!string.Equals(Path.GetExtension(source), ".ys", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Source file must have the .ys extension");
            stages.Start("read source");
            var text = File.ReadAllText(source);
            stages.Start("load packages");
            var sources = Io.WasmPackageLoader.LoadWithModules(source, text);
            var report = Microsoft.FSharp.Core.FuncConvert.ToFSharpFunc<string>(
                stage => ReportCoreStage(stages, stage));
            var limits = (budgets ?? CompileBudgets.Default).WithCancellation(cancellationToken);
            var compiled =
                Core.WasmCompiler.compileWithPackageIdentitiesAndModulesProgressWithWarningsAndDebug(
                    limits, sources.Packages, sources.Modules, sources.PackageIdentities, text, report);
            if (!compiled.IsError)
            {
                foreach (var diagnostic in compiled.ResultValue.Item2)
                    DiagnosticRenderer.Render(stderr, source, text, ResolveFile(diagnostic, sources));
                return ExitCodes.Success;
            }
            RenderDiagnostics(stderr, source, text, compiled.ErrorValue, showCascades, sources);
        }
        catch (Io.PackageLoadException error)
        {
            RenderDiagnostics(stderr, error.PackagePath, error.PackageText, error.Diagnostics, showCascades);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            stderr.WriteLine("error[E205]: Compilation cancelled");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            stderr.WriteLine("error[E205]: " + error.Message);
        }
        return ExitCodes.Failure;
    }

    public static async Task<int> RunAsync(string source, string output, string? assembler,
        TextWriter stderr, CancellationToken cancellationToken, TextWriter? progress = null,
        bool showCascades = true, CompileBudgets? budgets = null)
    {
        var stages = new StageProgress(progress, 8);
        string? temporary = null;
        string? embeddedTools = null;
        try
        {
            if (!string.Equals(Path.GetExtension(source), ".ys", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Source file must have the .ys extension");
            if (!string.Equals(Path.GetExtension(output), ".wasm", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Output file must have the .wasm extension");
            stages.Start("read source");
            var text = await File.ReadAllTextAsync(source, cancellationToken);
            stages.Start("load packages");
            var sources = Io.WasmPackageLoader.LoadWithModules(source, text);
            var report = Microsoft.FSharp.Core.FuncConvert.ToFSharpFunc<string>(
                stage => ReportCoreStage(stages, stage));
            var limits = (budgets ?? CompileBudgets.Default).WithCancellation(cancellationToken);
            var compiled =
                Core.WasmCompiler.compileWithPackageIdentitiesAndModulesProgressWithWarningsAndDebug(
                    limits, sources.Packages, sources.Modules, sources.PackageIdentities, text, report);
            if (compiled.IsError)
            {
                RenderDiagnostics(stderr, source, text, compiled.ErrorValue, showCascades, sources);
                return ExitCodes.Failure;
            }
            foreach (var diagnostic in compiled.ResultValue.Item2)
                DiagnosticRenderer.Render(stderr, source, text, ResolveFile(diagnostic, sources));
            stages.Start("assemble WebAssembly");
            var destination = Path.GetFullPath(output);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            temporary = Path.Combine(Path.GetDirectoryName(destination)!, ".yenscript-" + Guid.NewGuid().ToString("N"));
            await File.WriteAllTextAsync(temporary + ".wat", compiled.ResultValue.Item1, cancellationToken);
            var executable = assembler;
            if (string.IsNullOrWhiteSpace(executable))
                executable = Io.EmbeddedTools.ExtractWat2Wasm(out embeddedTools);
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            start.ArgumentList.Add(temporary + ".wat");
            start.ArgumentList.Add("--debug-names");
            start.ArgumentList.Add("-o");
            start.ArgumentList.Add(temporary + ".wasm");
            using var process = Process.Start(start) ?? throw new IOException("Cannot start wat2wasm");
            var errors = process.StandardError.ReadToEndAsync(cancellationToken);
            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            try { await process.WaitForExitAsync(cancellationToken); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                throw;
            }
            var message = await errors;
            await stdout;
            if (process.ExitCode != 0)
            {
                await stderr.WriteLineAsync("error[E205]: wat2wasm failed: " + message);
                return ExitCodes.Failure;
            }
            var bytes = await File.ReadAllBytesAsync(temporary + ".wasm", cancellationToken);
            stages.Start("write artifacts");
            var moduleIdentities = sources.ModuleIdentities.ToDictionary(pair => pair.Key, pair => pair.Value);
            var metadata = Io.WasmMetadata.Create(bytes, compiled.ResultValue.Item1, source, text, moduleIdentities,
                compiled.ResultValue.Item3);
            await File.WriteAllTextAsync(temporary + ".meta.json", metadata, cancellationToken);
            // Assemble and validate metadata before touching any previous output.
            File.Move(temporary + ".wasm", destination, overwrite: true);
            File.Move(temporary + ".wat", Path.ChangeExtension(destination, ".wat"), overwrite: true);
            File.Move(temporary + ".meta.json", Path.ChangeExtension(destination, ".meta.json"), overwrite: true);
            return ExitCodes.Success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await stderr.WriteLineAsync("error[E205]: Compilation cancelled");
            return ExitCodes.Failure;
        }
        catch (Io.PackageLoadException error)
        {
            RenderDiagnostics(stderr, error.PackagePath, error.PackageText, error.Diagnostics, showCascades);
            return ExitCodes.Failure;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException or OverflowException)
        {
            await stderr.WriteLineAsync("error[E205]: " + error.Message);
            return ExitCodes.Failure;
        }
        finally
        {
            if (temporary is not null)
                foreach (var extension in new[] { ".wat", ".wasm", ".meta.json" })
                    if (File.Exists(temporary + extension)) File.Delete(temporary + extension);
            if (embeddedTools is not null)
                try { Directory.Delete(embeddedTools, true); }
                catch { }
        }
    }
}
