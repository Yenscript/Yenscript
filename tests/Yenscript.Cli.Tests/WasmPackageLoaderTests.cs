using Xunit;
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
    public void SameFileThroughDifferentReferencesIsRejected()
    {
        using var dir = new TestDirectory();
        dir.Write("custom.ysp", "package custom; version \"1\";");
        var source = "using package \"custom.ysp\" as a; using package \"./custom.ysp\" as b; fn main() {}";
        var file = dir.Write("main.ys", source);
        var error = Assert.Throws<IOException>(() => WasmPackageLoader.Load(file, source));
        Assert.Contains("referenced as both", error.Message);
    }

    [Fact]
    public void DependencyCyclesAreRejected()
    {
        using var dir = new TestDirectory();
        dir.Write("a.ysp", "package a; version \"1\"; requires \"b.ysp\" version \"1\";");
        dir.Write("b.ysp", "package b; version \"1\"; requires \"a.ysp\" version \"1\";");
        var source = "using package a; fn main() {}";
        Assert.Throws<IOException>(() => WasmPackageLoader.Load(dir.Write("main.ys", source), source));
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
