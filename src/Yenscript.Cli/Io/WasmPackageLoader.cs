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
    public WasmSourceSet(
        FSharpMap<string, string> packages,
        FSharpMap<string, string> modules,
        FSharpMap<string, string> packageIdentities,
        FSharpMap<string, string> moduleIdentities)
    {
        Packages = packages;
        Modules = modules;
        PackageIdentities = packageIdentities;
        ModuleIdentities = moduleIdentities;
    }

    public FSharpMap<string, string> Packages { get; }
    public FSharpMap<string, string> Modules { get; }

    /// Maps every source-visible package reference to its canonical package identity.
    public FSharpMap<string, string> PackageIdentities { get; }
    /// Maps every source-visible module reference to its canonical file identity.
    public FSharpMap<string, string> ModuleIdentities { get; }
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
        var packageIdentities = new Dictionary<string, string>(StringComparer.Ordinal);
        var modules = new Dictionary<string, string>(StringComparer.Ordinal);

        if (syntax.IsError)
        {
            return EmptySourceSet(packages, modules, packageIdentities);
        }

        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var active = new HashSet<string>(pathComparer);
        var packageTextByIdentity = new Dictionary<string, string>(pathComparer);
        var moduleTextByIdentity = new Dictionary<string, string>(pathComparer);
        var packagePathsByReference = new Dictionary<string, string>(StringComparer.Ordinal);
        var modulePathsByReference = new Dictionary<string, string>(StringComparer.Ordinal);
        var moduleDisplayPathsByReference = new Dictionary<string, string>(StringComparer.Ordinal);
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

        string CanonicalIdentity(string path)
        {
            var full = Path.GetFullPath(path);
            // Same file reached through differently-cased Windows paths must
            // produce one canonical identity.
            return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
        }

        void RegisterPackageReference(string reference, string identity, string text)
        {
            if (packagePathsByReference.TryGetValue(reference, out var previous)
                && !string.Equals(previous, identity, StringComparison.Ordinal))
                throw new IOException(
                    $"Package reference \"{reference}\" resolves to both {previous} and {identity}; references must be unambiguous");

            packagePathsByReference[reference] = identity;
            packages[reference] = text;
            packageIdentities[reference] = identity;
        }

        void VisitPackage(
            string reference,
            string directory,
            string? requesterPath = null,
            string? requesterText = null,
            SourceSpan? requesterSpan = null)
        {
            if (WasmPackages.isBuiltin(reference)) return;
            if (active.Count >= 128 || packages.Count >= 1024)
                throw new IOException("Package dependency graph exceeds resolver limits");

            var path = ResolvePath(reference, directory, ".ysp");
            var identity = CanonicalIdentity(path);

            if (packagePathsByReference.TryGetValue(reference, out var previousIdentity)
                && !string.Equals(previousIdentity, identity, StringComparison.Ordinal))
                throw new IOException(
                    $"Package reference \"{reference}\" resolves to both {previousIdentity} and {identity}; references must be unambiguous");

            if (active.Contains(identity))
            {
                if (packageTextByIdentity.TryGetValue(identity, out var activeText))
                    RegisterPackageReference(reference, identity, activeText);
                return;
            }

            if (packageTextByIdentity.TryGetValue(identity, out var loadedText))
            {
                RegisterPackageReference(reference, identity, loadedText);
                return;
            }

            if (!File.Exists(path) && requesterPath is not null && requesterText is not null && requesterSpan is not null)
            {
                throw new PackageLoadException(
                    requesterPath,
                    requesterText,
                    new[]
                    {
                        WasmPackages.dependencyDiagnostic(
                            "E205",
                            "Missing dependency: " + reference,
                            requesterPath,
                            requesterSpan)
                    });
            }

            var text = File.ReadAllText(path);
            var package = WasmPackages.parse(text);
            if (package.IsError)
                throw new PackageLoadException(path, text, package.ErrorValue.ToList());

            active.Add(identity);
            packageTextByIdentity[identity] = text;
            RegisterPackageReference(reference, identity, text);

            foreach (var dependency in package.ResultValue.Dependencies)
                VisitPackage(
                    dependency.Reference,
                    Path.GetDirectoryName(path)!,
                    path,
                    text,
                    dependency.Span);

            foreach (var import in package.ResultValue.Imports)
            {
                if (import is TopLevel.UsingPackage packageImport)
                    VisitPackage(
                        packageImport.packageName,
                        Path.GetDirectoryName(path)!,
                        path,
                        text,
                        packageImport.span);
            }

            active.Remove(identity);
        }

        void VisitModule(string reference, string directory)
        {
            if (WasmPackages.isBuiltin(reference))
                throw new IOException($"A module cannot replace the built-in package '{reference}'");
            if (active.Count >= 128 || modules.Count >= 1024)
                throw new IOException("Module dependency graph exceeds resolver limits");

            var path = ResolvePath(reference, directory, ".ys");
            var identity = CanonicalIdentity(path);

            if (modulePathsByReference.TryGetValue(reference, out var previousIdentity)
                && !string.Equals(previousIdentity, identity, StringComparison.Ordinal))
                throw new IOException(
                    $"Module reference \"{reference}\" resolves to both {previousIdentity} and {identity}; references must be unambiguous");

            if (active.Contains(identity))
                throw new IOException($"Module dependency cycle at {path}");

            if (moduleTextByIdentity.TryGetValue(identity, out var loadedText))
            {
                modulePathsByReference[reference] = identity;
                moduleDisplayPathsByReference[reference] = path;
                modules[reference] = loadedText;
                return;
            }

            var text = File.ReadAllText(path);
            var parsed = Parser.parse(text);
            if (parsed.IsError)
                throw new PackageLoadException(path, text, parsed.ErrorValue.ToList());

            active.Add(identity);
            moduleTextByIdentity[identity] = text;
            modulePathsByReference[reference] = identity;
            moduleDisplayPathsByReference[reference] = path;
            modules[reference] = text;

            foreach (var member in parsed.ResultValue.Members)
            {
                switch (member)
                {
                    case TopLevel.UsingPackage package:
                        VisitPackage(
                            package.packageName,
                            Path.GetDirectoryName(path)!,
                            path,
                            text,
                            package.span);
                        break;
                    case TopLevel.UsingModule moduleDecl:
                        VisitModule(moduleDecl.moduleName, Path.GetDirectoryName(path)!);
                        break;
                }
            }

            active.Remove(identity);
        }

        foreach (var member in syntax.ResultValue.Members)
        {
            switch (member)
            {
                case TopLevel.UsingPackage package:
                    VisitPackage(package.packageName, baseDirectory, sourcePath, source, package.span);
                    break;
                case TopLevel.UsingModule moduleDecl:
                    VisitModule(moduleDecl.moduleName, baseDirectory);
                    break;
            }
        }

        return new WasmSourceSet(
            MapModule.OfSeq(packages.Select(p => Tuple.Create(p.Key, p.Value))),
            MapModule.OfSeq(modules.Select(p => Tuple.Create(p.Key, p.Value))),
            MapModule.OfSeq(packageIdentities.Select(p => Tuple.Create(p.Key, p.Value))),
            MapModule.OfSeq(moduleDisplayPathsByReference.Select(p => Tuple.Create(p.Key, p.Value))));
    }

    private static WasmSourceSet EmptySourceSet(
        Dictionary<string, string> packages,
        Dictionary<string, string> modules,
        Dictionary<string, string> packageIdentities,
        Dictionary<string, string>? moduleIdentities = null)
    {
        return new WasmSourceSet(
            MapModule.OfSeq(packages.Select(p => Tuple.Create(p.Key, p.Value))),
            MapModule.OfSeq(modules.Select(p => Tuple.Create(p.Key, p.Value))),
            MapModule.OfSeq(packageIdentities.Select(p => Tuple.Create(p.Key, p.Value))),
            MapModule.OfSeq((moduleIdentities ?? []).Select(p => Tuple.Create(p.Key, p.Value))));
    }
}
