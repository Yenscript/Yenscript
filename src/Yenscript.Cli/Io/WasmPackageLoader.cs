using Microsoft.FSharp.Collections;
using Yenscript.Core;

namespace Yenscript.Cli.Io;

/// A package manifest or module source failed to parse. Carries the path and
/// text so the CLI can render diagnostics against the loaded file.
public sealed class PackageLoadException : IOException
{
    public PackageLoadException(string path, string text, IReadOnlyList<Diagnostic> diagnostics)
        : base($"Invalid package {path}: {diagnostics.FirstOrDefault()?.Message}")
    {
        PackagePath = path;
        PackageText = text;
        Diagnostics = diagnostics;
    }

    public string PackagePath { get; }
    public string PackageText { get; }
    public IReadOnlyList<Diagnostic> Diagnostics { get; }
}

/// Package manifests and ordinary `.ys` modules collected for one build.
public sealed class WasmSourceSet
{
    public WasmSourceSet(FSharpMap<string, string> packages, FSharpMap<string, string> modules)
    {
        Packages = packages;
        Modules = modules;
    }

    public FSharpMap<string, string> Packages { get; }
    public FSharpMap<string, string> Modules { get; }
}

/// File resolution belongs to the host, never to the compiler core.
public static class WasmPackageLoader
{
    public static FSharpMap<string, string> Load(string sourcePath, string source)
    {
        return LoadWithModules(sourcePath, source).Packages;
    }

    public static WasmSourceSet LoadWithModules(string sourcePath, string source)
    {
        var syntax = Parser.parse(source);
        var packages = new Dictionary<string, string>(StringComparer.Ordinal);
        var modules = new Dictionary<string, string>(StringComparer.Ordinal);
        if (syntax.IsError)
        {
            return new WasmSourceSet(
                MapModule.OfSeq(packages.Select(p => Tuple.Create(p.Key, p.Value))),
                MapModule.OfSeq(modules.Select(p => Tuple.Create(p.Key, p.Value))));
        }

        var active = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var visited = new HashSet<string>(active.Comparer);
        var referencesByPath = new Dictionary<string, string>(active.Comparer);
        var baseDirectory = Path.GetDirectoryName(Path.GetFullPath(sourcePath))!;

        string ResolvePath(string reference, string directory, string extension)
        {
            var filename = Path.HasExtension(reference) ? reference : reference + extension;
            if (!string.Equals(Path.GetExtension(filename), extension, StringComparison.OrdinalIgnoreCase))
                throw new IOException(
                    extension == ".ys"
                        ? "Modules must use the .ys extension"
                        : "External packages must use the .ysp extension");
            return Path.GetFullPath(Path.Combine(directory, filename));
        }

        string TakeSource(string sourceKind, string reference, string path)
        {
            if (referencesByPath.TryGetValue(path, out var previousReference)
                && !string.Equals(previousReference, reference, StringComparison.Ordinal))
                throw new IOException(
                    $"{sourceKind} {path} is referenced as both \"{previousReference}\" and \"{reference}\"; use one consistent reference");
            referencesByPath[path] = reference;

            if (active.Contains(path))
                throw new IOException($"{sourceKind} dependency cycle at {path}");

            var text = File.ReadAllText(path);
            var sources = sourceKind == "Module" ? modules : packages;
            if (sources.TryGetValue(reference, out var existing) && existing != text)
                throw new IOException($"Conflicting {sourceKind.ToLowerInvariant()} reference: {reference}");
            sources[reference] = text;
            return text;
        }

        void VisitPackage(string reference, string directory)
        {
            if (WasmPackages.isBuiltin(reference)) return;
            if (active.Count >= 128 || packages.Count >= 1024)
                throw new IOException("Package dependency graph exceeds resolver limits");

            var path = ResolvePath(reference, directory, ".ysp");
            var text = TakeSource("Package", reference, path);
            if (visited.Contains(path)) return;

            var package = WasmPackages.parse(text);
            if (package.IsError)
                throw new PackageLoadException(path, text, package.ErrorValue.ToList());

            active.Add(path);
            foreach (var dependency in package.ResultValue.Dependencies)
                VisitPackage(dependency.Item1, Path.GetDirectoryName(path)!);
            active.Remove(path);
            visited.Add(path);
        }

        void VisitModule(string reference, string directory)
        {
            if (WasmPackages.isBuiltin(reference))
                throw new IOException($"A module cannot replace the built-in package '{reference}'");
            if (active.Count >= 128 || modules.Count >= 1024)
                throw new IOException("Module dependency graph exceeds resolver limits");

            var path = ResolvePath(reference, directory, ".ys");
            var text = TakeSource("Module", reference, path);
            if (visited.Contains(path)) return;

            var parsed = Parser.parse(text);
            if (parsed.IsError)
                throw new PackageLoadException(path, text, parsed.ErrorValue.ToList());

            active.Add(path);
            foreach (var member in parsed.ResultValue.Members)
            {
                switch (member)
                {
                    case TopLevel.UsingPackage package:
                        VisitPackage(package.packageName, Path.GetDirectoryName(path)!);
                        break;
                    case TopLevel.UsingModule moduleDecl:
                        VisitModule(moduleDecl.moduleName, Path.GetDirectoryName(path)!);
                        break;
                }
            }
            active.Remove(path);
            visited.Add(path);
        }

        foreach (var member in syntax.ResultValue.Members)
        {
            switch (member)
            {
                case TopLevel.UsingPackage package:
                    VisitPackage(package.packageName, baseDirectory);
                    break;
                case TopLevel.UsingModule moduleDecl:
                    VisitModule(moduleDecl.moduleName, baseDirectory);
                    break;
            }
        }

        return new WasmSourceSet(
            MapModule.OfSeq(packages.Select(p => Tuple.Create(p.Key, p.Value))),
            MapModule.OfSeq(modules.Select(p => Tuple.Create(p.Key, p.Value))));
    }
}
