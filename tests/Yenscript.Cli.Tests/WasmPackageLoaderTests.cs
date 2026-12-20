using Xunit;
using Yenscript.Core;
using Yenscript.Cli.Io;

namespace Yenscript.Cli.Tests;

public sealed class WasmPackageLoaderTests
{
    [Fact]
    public void RelativePackagesResolveDependenciesBesidePackage()
    {
        using var dir = new TestDirectory();
        dir.Write("packages/base.ysp", "package base; version \"1\";");
        dir.Write("packages/custom.ysp", "package custom; version \"1\"; requires \"base.ysp\" version \"1\";");
        var source = "using package \"packages/custom.ysp\" as c; fn main() {}";
        var file = dir.Write("main.ys", source);
        var packages = WasmPackageLoader.Load(file, source);
        Assert.True(packages.ContainsKey("packages/custom.ysp"));
        Assert.True(packages.ContainsKey("base.ysp"));
    }

    [Fact]
    public void NamedPackagesResolveBesideSource()
    {
        using var dir = new TestDirectory();
        dir.Write("custom.ysp", "package custom; version \"1\";");
        var source = "using package custom as c; fn main() {}";
        Assert.True(WasmPackageLoader.Load(dir.Write("main.ys", source), source).ContainsKey("custom"));
    }

    [Fact]
    public void AbsolutePathsAreSupported()
    {
        using var dir = new TestDirectory();
        var package = dir.Write("custom.ysp", "package custom; version \"1\";").Replace('\\', '/');
        var source = "using package \"" + package + "\" as c; fn main() {}";
        Assert.True(WasmPackageLoader.Load(dir.Write("main.ys", source), source).ContainsKey(package));
    }

    [Fact]
    public void InvalidManifestThrowsStructuredDiagnostics()
    {
        using var dir = new TestDirectory();
        dir.Write("broken.ysp",
            "package broken; version \"1\";\nnative function f(x: int): int @host \"h\" \"f\"\n");
        var source = "using package \"broken.ysp\" as b; fn main() {}";
        var file = dir.Write("main.ys", source);
        var error = Assert.Throws<PackageLoadException>(() => WasmPackageLoader.Load(file, source));
        Assert.NotEmpty(error.Diagnostics);
        Assert.Contains("broken.ysp", error.PackagePath);
        Assert.Contains("native function", error.PackageText);
    }

    [Fact]
    public void SameFileThroughDifferentReferencesSharesCanonicalIdentity()
    {
        using var dir = new TestDirectory();
        dir.Write("custom.ysp", "package custom; version \"1\";");
        var source = "using package \"custom.ysp\" as a; using package \"./custom.ysp\" as b; fn main() {}";
        var file = dir.Write("main.ys", source);
        var sources = WasmPackageLoader.LoadWithModules(file, source);
        Assert.True(sources.Packages.ContainsKey("custom.ysp"));
        Assert.True(sources.Packages.ContainsKey("./custom.ysp"));
        Assert.Equal(sources.PackageIdentities["custom.ysp"], sources.PackageIdentities["./custom.ysp"]);
    }

    [Fact]
    public void DependencyCyclesAreRejected()
    {
        using var dir = new TestDirectory();
        dir.Write("a.ysp", "package a; version \"1\"; requires \"b.ysp\" version \"1\";");
        dir.Write("b.ysp", "package b; version \"1\"; requires \"a.ysp\" version \"1\";");
        var source = "using package a; fn main() {}";
        var file = dir.Write("main.ys", source);
        var sources = WasmPackageLoader.LoadWithModules(file, source);
        var compiled = WasmCompiler.compileWithPackageIdentitiesAndModules(
            sources.Packages, sources.Modules, sources.PackageIdentities, source);
        var diagnostic = Assert.Single(compiled.ErrorValue);
        Assert.Equal("E212", diagnostic.Code);
        Assert.NotNull(diagnostic.File);
        Assert.NotNull(diagnostic.EndPosition);
    }

    [Fact]
    public void MissingDependencyReportsRequesterPathAndSpan()
    {
        using var dir = new TestDirectory();
        dir.Write("a.ysp", "package a; version \"1\";\nrequires \"missing.ysp\" version \"1\";");
        var source = "using package a; fn main() {}";
        var file = dir.Write("main.ys", source);
        var error = Assert.Throws<PackageLoadException>(() => WasmPackageLoader.LoadWithModules(file, source));
        Assert.Contains("a.ysp", error.PackagePath);
        var diagnostic = Assert.Single(error.Diagnostics);
        Assert.Equal("E205", diagnostic.Code);
        Assert.Equal(2, diagnostic.Position.Line);
        Assert.NotNull(diagnostic.File);
        Assert.NotNull(diagnostic.EndPosition);
    }

    [Fact]
    public void ModulesResolveRelativeDependenciesBesideSource()
    {
        using var dir = new TestDirectory();
        dir.Write("lib/base.ys", "fn twice(x: int): int { return x * 2; }");
        var moduleSource =
            "using module \"base.ys\" as b; from b import *; fn run(x: int): int { return twice(x); }";
        dir.Write("lib/geo.ys", moduleSource);
        var source = "using module \"lib/geo.ys\" as g; from g import *; fn main() {}";
        var sources = WasmPackageLoader.LoadWithModules(dir.Write("main.ys", source), source);
        Assert.True(sources.Modules.ContainsKey("lib/geo.ys"));
        Assert.True(sources.Modules.ContainsKey("base.ys"));
        Assert.Equal(0, sources.Packages.Count);
    }
}
