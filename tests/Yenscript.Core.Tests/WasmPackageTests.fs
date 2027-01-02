namespace Yenscript.Core.Tests

open System
open System.Text.RegularExpressions
open Xunit
open Yenscript.Core

module WasmPackageTests =
    let host =
        "package host; version \"1.0.0\"; native function add(a: int, b: int): int @host \"host\" \"add\";"

    [<Fact>]
    let ``system console is declared in embedded package data`` () =
        let package = WasmPackages.loadSystem () |> TestHelpers.unwrap
        Assert.Equal("system", package.Name)
        Assert.Equal(13, package.Objects.["console"].Length)
        Assert.Equal("console_print", package.Objects.["console"].Head.Import)

    [<Fact>]
    let ``system strings declares byte primitives`` () =
        let package = WasmPackages.loadSystem () |> TestHelpers.unwrap
        let names = package.Objects.["strings"] |> List.map (fun method -> method.Name)
        Assert.Contains("byteLength", names)
        Assert.Contains("byteAt", names)
        Assert.Contains("sliceBytes", names)
        Assert.Contains("fromBytes", names)

    [<Fact>]
    let ``system console wrappers are Yenscript package functions`` () =
        let system = WasmPackages.loadSystem () |> TestHelpers.unwrap
        let names = system.UserFunctions |> List.map (fun f -> f.Name)
        Assert.Contains("console_clear", names)
        Assert.Contains("console_write", names)
        Assert.Contains("console_writeAt", names)
        Assert.Contains("console_size", names)

        let source =
            "using package system; from system import *; fn main() { console:write(\"x\"); console:writeAt(1, 2, \"y\"); console:fgRgb(1, 2, 3); const size: ConsoleSize = console:size(); }"

        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``external declarations become typed host imports`` () =
        let source =
            "using package \"../host.ysp\" as h; from h import *; fn main() { const x: int = h:add(1,2); const y: int = add(x,3); }"

        let wat =
            WasmCompiler.compileWithPackages (Map.ofList [ "../host.ysp", host ]) source
            |> TestHelpers.unwrap

        Assert.Contains("call $host", wat)

    [<Theory>]
    [<InlineData("package p; version \"1\"; requires \"missing.ysp\" version \"1\";")>]
    [<InlineData("package p; version \"1\"; requires \"host.ysp\" version \"2\";")>]
    let ``missing and mismatched dependencies are rejected`` package =
        match WasmCompiler.compileWithPackages (Map.ofList [ "p", package; "host.ysp", host ]) "fn main() {}" with
        | Error [ d ] -> Assert.Equal("E212", d.Code)
        | other -> failwithf "%A" other

    [<Fact>]
    let ``custom package functions remain case-sensitive`` () =
        let package = "package helpers; version \"1.0.0\"; fn lower(): int { return 1; }"

        let source = "using package helpers as h; fn main() { const x: int = h:Lower(); }"

        match WasmCompiler.compileWithPackages (Map.ofList [ "helpers", package ]) source with
        | Error [ d ] -> Assert.Equal("E108", d.Code)
        | other -> failwithf "%A" other

    [<Fact>]
    let ``math factorial is a Yenscript package function`` () =
        let math = WasmPackages.loadBuiltin "math" |> TestHelpers.unwrap
        Assert.True(math.UserFunctions |> List.exists (fun f -> f.Name = "factorial"))
        Assert.False(math.Functions |> List.exists (fun f -> f.Name = "factorial"))

        let wat =
            WasmCompiler.compile
                "using package math; from math import *; fn main() { const r: result<int, InvalidFactorial> = factorial(5); if (r:IsOk()) { const n: int = r:Unwrap(); } }"
            |> TestHelpers.unwrap

        Assert.Contains("call $f", wat)

    [<Fact>]
    let ``math and json are separate embedded packages`` () =
        let math = WasmPackages.loadBuiltin "math" |> TestHelpers.unwrap
        let json = WasmPackages.loadBuiltin "json" |> TestHelpers.unwrap
        let system = WasmPackages.loadSystem () |> TestHelpers.unwrap
        Assert.Equal("math", math.Name)
        Assert.True(math.Functions |> List.exists (fun f -> f.Name = "sqrt"))
        Assert.Equal("json", json.Name)
        Assert.True(json.Functions |> List.exists (fun f -> f.Name = "parse"))
        Assert.True(json.Types.ContainsKey "Json")
        Assert.False(system.Objects.ContainsKey "math")
        Assert.False(system.Types.ContainsKey "Json")

    [<Fact>]
    let ``encoding is an embedded Yenscript package with internal byte bridges`` () =
        let encoding = WasmPackages.loadBuiltin "encoding" |> TestHelpers.unwrap
        Assert.Equal("encoding", encoding.Name)
        Assert.True(encoding.UserFunctions |> List.exists (fun f -> f.Name = "hexEncode"))
        Assert.True(encoding.UserFunctions |> List.exists (fun f -> f.Name = "base64Encode"))
        Assert.True(encoding.UserFunctions |> List.exists (fun f -> f.Name = "utf8Decode"))
        Assert.True(encoding.Functions |> List.forall (fun f -> f.Module = "__yenscript"))

    [<Fact>]
    let ``text and collections are embedded Yenscript packages`` () =
        let text = WasmPackages.loadBuiltin "text" |> TestHelpers.unwrap
        let collections = WasmPackages.loadBuiltin "collections" |> TestHelpers.unwrap
        Assert.Equal("text", text.Name)
        Assert.True(text.UserFunctions |> List.exists (fun f -> f.Name = "split"))
        Assert.True(text.UserFunctions |> List.exists (fun f -> f.Name = "replace"))
        Assert.True(text.Functions |> List.forall (fun f -> f.Module = "__yenscript"))
        Assert.Equal("collections", collections.Name)
        Assert.True(collections.UserFunctions |> List.exists (fun f -> f.Name = "popString"))
        Assert.True(collections.UserFunctions |> List.exists (fun f -> f.Name = "queuePop"))
        Assert.Empty(collections.Functions)

    [<Fact>]
    let ``operating_system is an embedded host-backed package`` () =
        let package = WasmPackages.loadBuiltin "operating_system" |> TestHelpers.unwrap
        Assert.Equal("operating_system", package.Name)
        Assert.True(package.UserFunctions |> List.exists (fun f -> f.Name = "args"))
        Assert.True(package.UserFunctions |> List.exists (fun f -> f.Name = "env"))
        Assert.True(package.UserFunctions |> List.exists (fun f -> f.Name = "wait"))
        Assert.True(package.Functions |> List.exists (fun f -> f.Import = "os_args_count"))

    [<Fact>]
    let ``testing is an embedded assertion package without a runner`` () =
        let package = WasmPackages.loadBuiltin "testing" |> TestHelpers.unwrap
        Assert.Equal("testing", package.Name)
        Assert.True(package.UserFunctions |> List.exists (fun f -> f.Name = "equalInt"))
        Assert.True(package.UserFunctions |> List.exists (fun f -> f.Name = "assertEqualString"))
        Assert.True(package.UserFunctions |> List.exists (fun f -> f.Name = "fail"))
        Assert.Empty(package.Functions)

    [<Fact>]
    let ``package records are exported and callable`` () =
        let package =
            "package shapes; version \"1.0.0\"; record Point { x: int; y: int; } fn sum(p: Point): int { return p.x + p.y; }"

        let source =
            "using package shapes as s; from s import *; fn main() { const p: Point = Point { x: 2, y: 3 }; const q: s.Point = Point { x: 4, y: 5 }; const n: int = sum(p) + q.x; }"

        match WasmCompiler.compileWithPackages (Map.ofList [ "shapes", package ]) source with
        | Ok wat -> Assert.Contains("call $f", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``math exposes geometry records and functions`` () =
        let math = WasmPackages.loadBuiltin "math" |> TestHelpers.unwrap
        Assert.True(math.Records.ContainsKey "Vec2")
        Assert.True(math.Records.ContainsKey "Vec3")
        Assert.True(math.UserFunctions |> List.exists (fun f -> f.Name = "vec2Length"))
        Assert.True(math.UserFunctions |> List.exists (fun f -> f.Name = "vec3Cross"))

    [<Theory>]
    [<InlineData("package p; version \"1\"; record R { x: int; } record R { y: int; }")>]
    [<InlineData("package p; version \"1\"; record R { x: int; x: int; }")>]
    let ``duplicate package records are rejected`` package =
        match WasmPackages.parse package with
        | Error [ d ] -> Assert.Equal("E211", d.Code)
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("system")>]
    [<InlineData("math")>]
    [<InlineData("json")>]
    [<InlineData("encoding")>]
    [<InlineData("text")>]
    [<InlineData("collections")>]
    [<InlineData("testing")>]
    [<InlineData("csv")>]
    [<InlineData("operating_system")>]
    let ``built-in packages cannot be replaced`` reference =
        match WasmCompiler.compileWithPackages (Map.ofList [ reference, host ]) "fn main() {}" with
        | Error [ d ] -> Assert.Equal("E212", d.Code)
        | other -> failwithf "%A" other

    [<Fact>]
    let ``dependency cycles are rejected by pure embedding API`` () =
        let a = "package a; version \"1\"; requires \"b\" version \"1\";"
        let b = "package b; version \"1\"; requires \"a\" version \"1\";"

        match WasmCompiler.compileWithPackages (Map.ofList [ "a", a; "b", b ]) "fn main() {}" with
        | Error [ d ] -> Assert.Equal("E212", d.Code)
        | _ -> failwith "Expected cycle diagnostic"

    [<Fact>]
    let ``native types enums and properties typecheck`` () =
        let package =
            "package objects; version \"1\"; native enum Mode { First; Second; } native type Box { property Value: int @get \"host\" \"get\" @set \"host\" \"set\"; method Add(n: int): int @host \"host\" \"add\"; static Default: Box @host \"host\" \"default\"; }"

        let source =
            "using package objects as o; from o import *; fn main() { const b: Box = Box.Default; b.Value = 2; const n: int = b:Add(1); const m: Mode = o.Mode.Second; }"

        Assert.True(
            WasmCompiler.compileWithPackages (Map.ofList [ "objects", package ]) source
            |> Result.isOk
        )

    [<Fact>]
    let ``native float and unit properties support compound assignment`` () =
        let package =
            "package helpers; version \"1.0.0\"; unit Meter = float; native type Box { property Weight: float @get \"host\" \"get_weight\" @set \"host\" \"set_weight\"; property Distance: Meter @get \"host\" \"get_distance\" @set \"host\" \"set_distance\"; } fn bump(b: Box): void { b.Weight *= 2.0; b.Distance += Meter(1.0); b.Distance -= Meter(0.5); }"

        let source = "using package helpers as h; from h import *; fn main() {}"

        match WasmCompiler.compileWithPackages (Map.ofList [ "helpers", package ]) source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``native properties and methods support optional chaining`` () =
        let package =
            "package helpers; version \"1.0.0\"; native type Box { method Maybe(): option<int> @host \"host\" \"maybe\"; method Touch(): void @host \"host\" \"touch\"; property Value: int @get \"host\" \"get_value\" @set \"host\" \"set_value\"; property MaybeValue: option<int> @get \"host\" \"get_maybe\" @set \"host\" \"set_maybe\"; }"

        let source =
            """
using package helpers as h;
from h import *;
fn read(b: option<Box>): option<int> { return b.?Value; }
fn readMaybe(b: option<Box>): option<int> { return b.?MaybeValue; }
fn maybe(b: option<Box>): option<int> { return b:?Maybe(); }
fn use(b: option<Box>): int { return b.?Value ?? 0; }
fn main() {}
"""

        match WasmCompiler.compileWithPackages (Map.ofList [ "helpers", package ]) source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

        let voidSource =
            "using package helpers as h; from h import *; fn bad(b: option<Box>): int { return b:?Touch() ?? 0; } fn main() {}"

        match WasmCompiler.compileWithPackages (Map.ofList [ "helpers", package ]) voidSource with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E105")
        | Ok _ -> failwith "Expected a void optional method diagnostic"

    [<Theory>]
    [<InlineData("package p; version \"1\"; native enum E { A; A; }")>]
    [<InlineData("package p; version \"1\"; native object x {} native object x {}")>]
    let ``duplicate package declarations are diagnosed`` source =
        match WasmPackages.parse source with
        | Error [ d ] -> Assert.Equal("E211", d.Code)
        | _ -> failwith "Expected duplicate"

    [<Fact>]
    let ``portable system library functions compile`` () =
        let source =
            "using package system; from system import *; using package math; from math import *; fn main() { const x: int = math:pow(2,3); console:print(\"x=\" + convert:intToString(x)); }"

        let wat = WasmCompiler.compile source |> TestHelpers.unwrap
        Assert.Contains("call $builtin_pow", wat)

    [<Fact>]
    let ``built-in math and json packages compile`` () =
        let source =
            "using package system; from system import *; using package math; from math import *; using package json; from json import *; fn main() { const x: float = math:sqrt(9.0); const doc: Json = json:newObject(); const s: string = json:stringify(doc); }"

        let wat = WasmCompiler.compile source |> TestHelpers.unwrap
        Assert.Contains("call $builtin_sqrt", wat)
        Assert.Contains("call $builtin_json_new_object", wat)
        Assert.Contains("call $builtin_json_stringify", wat)

    [<Fact>]
    let ``encoding package functions compile through system byte builtins`` () =
        let source =
            "using package system; from system import *; using package encoding; from encoding import *; fn main() { const s: string = hexEncode(\"Yen\"); const t: table<int> = utf8Encode(s); const r: result<string, EncodingError> = utf8Decode(t); if (r:IsOk()) { const d: string = r:Unwrap(); console:print(strings:sliceBytes(d, 0, 1)); } }"

        let wat = WasmCompiler.compile source |> TestHelpers.unwrap
        Assert.Contains("call $f", wat)
        Assert.Contains("call $builtin_byte_at", wat)
        Assert.Contains("call $builtin_from_bytes", wat)

    [<Fact>]
    let ``testing package compiles assertions and explicit failure`` () =
        let source =
            "using package testing; from testing import *; using package system; from system import *; fn main() { assertEqualInt(2 + 2, 4, \"int\"); assertNotEqualString(\"a\", \"b\", \"string\"); console:print(convert:boolToString(equalUint(uint(1), uint(1)))); }"

        let wat = WasmCompiler.compile source |> TestHelpers.unwrap
        Assert.Contains("call $f", wat)

        let failing =
            "using package testing; from testing import *; fn main() { fail(\"boom\"); }"

        let failingWat = WasmCompiler.compile failing |> TestHelpers.unwrap
        Assert.Contains("\\63\\6f\\6e\\73\\6f\\6c\\65\\5f\\65\\72\\72\\6f\\72", failingWat)
        Assert.Contains("unreachable", failingWat)

    [<Fact>]
    let ``config exposes lossless documents and prunes unused format parsers`` () =
        let package = WasmPackages.loadBuiltin "config" |> TestHelpers.unwrap
        Assert.True(package.UserFunctions |> List.exists (fun f -> f.Name = "parseTomlDocument"))
        Assert.True(package.UserFunctions |> List.exists (fun f -> f.Name = "parseYamlDocument"))
        Assert.True(package.UserFunctions |> List.exists (fun f -> f.Name = "serialize"))
        Assert.True(package.UserFunctions |> List.exists (fun f -> f.Name = "loadDocumentAs"))

        let source =
            "using package config; from config import *; fn main() { const d: result<ConfigDocument, ConfigError> = parseEnvDocument(\"A=1\\n\"); if (d:IsOk()) { const r: ConfigValue = documentRoot(d:Unwrap()); const n: int = length(r); } }"

        let wat = WasmCompiler.compile source |> TestHelpers.unwrap
        Assert.Contains("parseEnvDocument", wat)
        Assert.DoesNotContain("_parseTomlDocumentValue", wat)
        Assert.DoesNotContain("_parseYamlDocumentValue", wat)

    [<Fact>]
    let ``csv package parses and serializes rows with headers and file access`` () =
        let package = WasmPackages.loadBuiltin "csv" |> TestHelpers.unwrap
        Assert.True(package.UserFunctions |> List.exists (fun f -> f.Name = "parse"))
        Assert.True(package.UserFunctions |> List.exists (fun f -> f.Name = "stringify"))
        Assert.True(package.UserFunctions |> List.exists (fun f -> f.Name = "cellByHeader"))
        Assert.True(package.UserFunctions |> List.exists (fun f -> f.Name = "load"))
        Assert.True(package.UserFunctions |> List.exists (fun f -> f.Name = "save"))

        let source =
            "using package csv; from csv import *; fn main() { const t: result<CsvTable, CsvError> = parse(\"a,b\\n1,2\\n\", \",\", true); if (t:IsOk()) { const r: CsvTable = t:Unwrap(); const x: result<string, CsvError> = cellByHeader(r, 0, \"b\"); } }"

        let wat = WasmCompiler.compile source |> TestHelpers.unwrap
        Assert.Contains("cellByHeader", wat)

    [<Fact>]
    let ``host argument types are validated`` () =
        match
            WasmCompiler.compileWithPackages
                (Map.ofList [ "host", host ])
                "using package host as h; from h import add; fn main() { h:add(true,2); }"
        with
        | Error [ d ] -> Assert.Equal("E105", d.Code)
        | other -> failwithf "%A" other

    [<Fact>]
    let ``yenscript functions in packages compile and are callable`` () =
        let package =
            "package calc; version \"1.0.0\"; native function add(a: int, b: int): int @host \"host\" \"add\"; fn square(x: int): int { return x * x; } fn combine(a: int, b: int): int { return square(add(a, b)); }"

        let source =
            "using package calc as c; from c import *; fn main() { const x: int = c:combine(2, 3); const y: int = square(4); }"

        match WasmCompiler.compileWithPackages (Map.ofList [ "calc", package ]) source with
        | Ok wat ->
            Assert.Contains("call $f", wat)
            Assert.Contains("call $host", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``package functions can use package objects types and enums`` () =
        let package =
            "package helpers; version \"1.0.0\"; native object acc { method add(value: int): int @host \"host\" \"acc_add\"; } native enum Mode { First; Second; } native type Box { property Value: int @get \"host\" \"box_get\" @set \"host\" \"box_set\"; } fn bump(b: Box, m: Mode): int { b.Value += 1; if (m == Mode.Second) { return b.Value + acc:add(2); } else { return b.Value; } } fn modeValue(m: Mode): int { if (m == Mode.Second) { return acc:add(2); } else { return 0; } }"

        let source =
            "using package helpers as h; from h import *; fn main() { const m: Mode = Mode.Second; const n: int = h:modeValue(m); }"

        match WasmCompiler.compileWithPackages (Map.ofList [ "helpers", package ]) source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``package function errors are attributed to the package`` () =
        let package = "package bad; version \"1.0.0\"; fn wrong(): int { return true; }"

        match WasmCompiler.compileWithPackages (Map.ofList [ "bad", package ]) "fn main() {}" with
        | Error [ d ] ->
            Assert.Equal("E105", d.Code)
            Assert.StartsWith("Package bad (", d.Message)
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("package p; version \"1\"; native function f(): int @host \"h\" \"f\"; fn f(): int { return 1; }")>]
    let ``package functions share the declaration namespace`` source =
        match WasmPackages.parse source with
        | Error [ d ] -> Assert.Equal("E211", d.Code)
        | _ -> failwith "Expected a duplicate declaration"

    [<Fact>]
    let ``exported functions are rejected in packages`` () =
        match WasmPackages.parse "package p; version \"1\"; export fn f() {}" with
        | Error [ d ] ->
            Assert.Equal("E210", d.Code)
            Assert.Equal("export fn is not allowed in a package", d.Message)
        | _ -> failwith "Expected an export diagnostic"

    [<Fact>]
    let ``generic functions and records work across packages and modules`` () =
        let packageSource =
            """
package gen;
version "1.0.0";
record Box<T> { value: T; }
fn identity<T>(value: T): T { return value; }
fn make<T>(value: T): Box<T> { return Box<T> { value: value }; }
fn get<T>(box: Box<T>): T { return box.value; }
"""

        let source =
            """
using package gen as g;
from g import *;
fn main() {
    const intBox: Box<int> = make::<int>(7);
    const x: int = identity::<int>(get::<int>(intBox));
    const y: int = g:identity::<int>(x);
    const textBox: Box<string> = make::<string>("text");
    const s: string = get::<string>(textBox);
}
"""

        match WasmCompiler.compileWithPackages (Map.ofList [ "gen", packageSource ]) source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

        let moduleSource =
            """
record Box<T> { value: T; }
fn identity<T>(value: T): T { return value; }
fn make<T>(value: T): Box<T> { return Box<T> { value: value }; }
fn get<T>(box: Box<T>): T { return box.value; }
"""

        let moduleUser =
            """
using module "gen.ys" as g;
from g import *;
fn main() {
    const box: Box<int> = make::<int>(8);
    const x: int = g:identity::<int>(get::<int>(box));
}
"""

        match
            WasmCompiler.compileWithPackagesAndModules Map.empty (Map.ofList [ "gen.ys", moduleSource ]) moduleUser
        with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``modules expose functions records and constants`` () =
        let moduleSource =
            "record Point { x: int; y: int; } const OFFSET: int = 7; fn add(a: int, b: int): int { return a + b; } fn pointSum(p: Point): int { return p.x + p.y; } fn plusOffset(v: int): int { return v + OFFSET; }"

        let source =
            "using module \"geo.ys\" as g; from g import *; fn main() { const p: Point = Point { x: 1, y: 2 }; const a: int = g:add(2, 3); const b: int = pointSum(p); const c: int = plusOffset(OFFSET); }"

        match WasmCompiler.compileWithPackagesAndModules Map.empty (Map.ofList [ "geo.ys", moduleSource ]) source with
        | Ok wat -> Assert.Contains("call $f", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``module functions use their own imports`` () =
        let sub = "fn twice(x: int): int { return x * 2; }"

        let moduleSource =
            "using package system; from system import *; using module \"sub.ys\" as s; from s import *; fn run(x: int): int { console:print(convert:intToString(twice(x))); return s:twice(x) + 1; }"

        let source =
            "using module \"worker.ys\" as w; from w import *; fn main() { const x: int = run(4); }"

        match
            WasmCompiler.compileWithPackagesAndModules
                Map.empty
                (Map.ofList [ "worker.ys", moduleSource; "sub.ys", sub ])
                source
        with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``dependency diagnostics carry canonical identity and span`` () =
        let a = "package a; version \"1\";\nrequires \"b\" version \"2\";"
        let b = "package b; version \"1\";"
        let identities = Map.ofList [ "a", "file:///a.ysp"; "b", "file:///b.ysp" ]

        match
            WasmCompiler.compileWithPackageIdentitiesAndModules
                (Map.ofList [ "a", a; "b", b ])
                Map.empty
                identities
                "fn main() {}"
        with
        | Error [ diagnostic ] ->
            Assert.Equal("E212", diagnostic.Code)
            Assert.Equal(Some "file:///a.ysp", diagnostic.File)
            Assert.Equal(2, diagnostic.Position.Line)
            Assert.True(diagnostic.EndPosition.IsSome)
        | other -> failwithf "%A" other

    [<Fact>]
    let ``manifest conflicts are ignored for identical declarations`` () =
        let package = "package shared; version \"1\"; fn f(): int { return 1; }"

        match WasmCompiler.compileWithPackages (Map.ofList [ "a", package; "b", package ]) "fn main() {}" with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``different declarations under one manifest name are rejected`` () =
        let a = "package shared; version \"1\"; fn f(): int { return 1; }"
        let b = "package shared; version \"1\"; fn g(): int { return 2; }"

        match WasmCompiler.compileWithPackages (Map.ofList [ "a", a; "b", b ]) "fn main() {}" with
        | Error [ diagnostic ] -> Assert.Equal("E212", diagnostic.Code)
        | other -> failwithf "%A" other

    [<Fact>]
    let ``unused packages do not contribute functions or host imports`` () =
        let plain = WasmCompiler.lower "fn main() {}" |> TestHelpers.unwrap
        Assert.Empty(plain.Hosts)
        Assert.Single(plain.Functions) |> ignore

        let unused =
            WasmCompiler.lower "using package json; using package operating_system; fn main() {}"
            |> TestHelpers.unwrap

        Assert.Empty(unused.Hosts)
        Assert.Single(unused.Functions) |> ignore

    [<Fact>]
    let ``only used host imports survive package pruning`` () =
        let ir =
            WasmCompiler.lower "using package system; from system import *; fn main() { console:write(\"x\"); }"
            |> TestHelpers.unwrap

        let envHosts =
            ir.Hosts
            |> List.filter (fun host -> host.Module = "env")
            |> List.map (fun host -> host.Name)
            |> Set.ofList

        Assert.Equal<Set<string>>(Set.singleton "console_write", envHosts)

    [<Fact>]
    let ``named imports restrict unqualified names`` () =
        let ok =
            WasmCompiler.lower "using package math; from math import sqrt; fn main() { const x: float = sqrt(9.0); }"

        match ok with
        | Ok ir -> Assert.DoesNotContain(ir.Hosts, fun host -> host.Module = "env")
        | Error errors -> failwithf "%A" errors

        match
            WasmCompiler.lower "using package math; from math import sqrt; fn main() { const x: int = factorial(5); }"
        with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E100")
        | Ok _ -> failwith "factorial should not be visible through a named import"

    [<Fact>]
    let ``named imports can select objects and module functions`` () =
        let objectImport =
            WasmCompiler.lower "using package system; from system import console; fn main() { console:write(\"x\"); }"
            |> TestHelpers.unwrap

        Assert.Contains(objectImport.Hosts, fun host -> host.Name = "console_write")

        let moduleImport =
            WasmCompiler.lowerWithPackagesAndModules
                Map.empty
                (Map.ofList
                    [ "worker.ys", "fn twice(value: int): int { while (value < 0) { return 0; } return value * 2; }" ])
                "using module \"worker.ys\" as w; from w import twice; fn main() { const x: int = twice(4); }"

        match moduleImport with
        | Ok ir -> Assert.Equal(1, ir.Functions.Length)
        | Error errors -> failwithf "%A" errors

        let inlineImport =
            WasmCompiler.lowerWithPackagesAndModules
                Map.empty
                (Map.ofList
                    [ "worker.ys", "fn twice(value: int): int { const result: int = value * 2; return result; }" ])
                "using module \"worker.ys\" as w; from w import twice; fn main() { const x: int = twice(4); }"

        match inlineImport with
        | Ok ir -> Assert.Equal(1, ir.Functions.Length)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``modules without an ownership directive inherit the program mode`` () =
        let ir =
            WasmCompiler.lowerWithPackagesAndModules
                Map.empty
                (Map.ofList [ "worker.ys", "fn make(value: int): int { return value + 1; }" ])
                "@AutomaticOwnershipManagement; using module \"worker.ys\" as w; from w import make; fn main() { const x: int = make(1); }"
            |> TestHelpers.unwrap

        Assert.True(ir.AutomaticOwnership)

    [<Fact>]
    let ``os sleepMillis uses the existing host bridge`` () =
        let ir =
            WasmCompiler.lower "using package operating_system as os; from os import *; fn main() { sleepMillis(1); }"
            |> TestHelpers.unwrap

        Assert.Contains(ir.Hosts, fun host -> host.Module = "env" && host.Name = "os_sleep_millis")

    [<Fact>]
    let ``using a package alone does not expose its declarations`` () =
        match WasmCompiler.lower "using package math; fn main() { const x: float = math:sqrt(9.0); }" with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E108")
        | Ok _ -> failwith "A qualified call must require an explicit from-import"

        match
            WasmCompiler.lower
                "using package math; from math import sqrt; fn main() { const x: float = math:factorial(5); }"
        with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E108")
        | Ok _ -> failwith "Only explicitly imported names may be used through an alias"

        match
            WasmCompiler.lower
                "using package math; from math import sqrt; fn main() { const x: float = math:sqrt(9.0); }"
        with
        | Ok _
        | Error [] -> ()
        | Error diagnostics -> failwithf "%A" diagnostics

    [<Fact>]
    let ``package functions can import functions from another package`` () =
        let package =
            """
package uses_system;
version "1.0.0";
using package system;
from system import convert;
fn show(value: int): string { return convert:intToString(value); }
fn showU(value: uint): string { return convert:uintToString(value); }
"""

        let source =
            "using package uses_system as u; from u import show, showU; fn main() { const s: string = show(7); const t: string = showU(uint(7)); }"

        let ir =
            WasmCompiler.lowerWithPackages (Map.ofList [ "uses_system", package ]) source
            |> TestHelpers.unwrap

        Assert.Contains(ir.Hosts, fun host -> host.Module = "__yenscript" && host.Name = "int_to_string")
        Assert.Contains(ir.Hosts, fun host -> host.Module = "__yenscript" && host.Name = "uint_to_string")

    [<Fact>]
    let ``package-scoped LTO inlines context-independent helpers`` () =
        let package =
            """
package pure_lto;
version "1.0.0";
fn square(value: int): int {
    if (value < 0) { return -value; }
    return value * value;
}
fn viaSquare(value: int): int { return square(value) + 1; }
"""

        let source =
            "using package pure_lto as p; from p import square, viaSquare; export fn calc(x: int): int { return square(x) + viaSquare(x); } fn main() { }"

        let ir =
            WasmCompiler.lowerWithPackages (Map.ofList [ "pure_lto", package ]) source
            |> TestHelpers.unwrap

        let wat = WasmEmitter.emit ir
        let calc = Regex.Match(wat, @"(?s)\(func \$f\d+_calc\b.*?\n  \)")
        Assert.True(calc.Success)
        Assert.DoesNotContain("_square", calc.Value)
        Assert.DoesNotContain("_viaSquare", calc.Value)

    [<Fact>]
    let ``package-scoped LTO respects unchecked arithmetic context`` () =
        let package =
            """
package pure_lto;
version "1.0.0";
fn square(value: int): int { return value * value; }
"""

        let source =
            "@UncheckedArithmetic; using package pure_lto as p; from p import square; export fn calc(x: int): int { return square(x); } fn main() { }"

        let ir =
            WasmCompiler.lowerWithPackages (Map.ofList [ "pure_lto", package ]) source
            |> TestHelpers.unwrap

        let wat = WasmEmitter.emit ir
        let calc = Regex.Match(wat, @"(?s)\(func \$f\d+_calc\b.*?\n  \)")
        Assert.True(calc.Success)
        Assert.Contains("_square", calc.Value)

    [<Fact>]
    let ``generic functions and records can be imported from modules`` () =
        let moduleSource =
            """
record Box<T> { value: T; }
fn identity<T>(value: T): T { return value; }
fn makeBox<T>(value: T): Box<T> { return Box<T> { value: value }; }
"""

        let source =
            """
using module "generic.ys" as g;
from g import identity, makeBox, Box;
export fn test(): int {
    const first: int = identity::<int>(7);
    const second: int = g:identity::<int>(8);
    const box: Box<int> = makeBox::<int>(9);
    return first + second + box.value;
}
fn main() { }
"""

        let ir =
            WasmCompiler.lowerWithPackagesAndModules Map.empty (Map.ofList [ "generic.ys", moduleSource ]) source
            |> TestHelpers.unwrap

        Assert.DoesNotContain(ir.Warnings, fun diagnostic -> diagnostic.Code = "E222")
        Assert.Contains(ir.Functions, fun function' -> function'.Name = "test")

        Assert.Contains(ir.Functions, fun function' -> function'.Name.StartsWith("$g$", StringComparison.Ordinal))

    [<Fact>]
    let ``generic functions and records can be imported from packages`` () =
        let package =
            """
package genericpkg;
version "1.0.0";
record Box<T> { value: T; }
fn identity<T>(value: T): T { return value; }
fn makeBox<T>(value: T): Box<T> { return Box<T> { value: value }; }
"""

        let source =
            """
using package genericpkg as g;
from g import identity, makeBox, Box;
export fn test(): int {
    const first: int = identity::<int>(7);
    const second: int = g:identity::<int>(8);
    const box: Box<int> = makeBox::<int>(9);
    return first + second + box.value;
}
fn main() { }
"""

        let ir =
            WasmCompiler.lowerWithPackages (Map.ofList [ "genericpkg", package ]) source
            |> TestHelpers.unwrap

        Assert.DoesNotContain(ir.Warnings, fun diagnostic -> diagnostic.Code = "E222")
        Assert.Contains(ir.Functions, fun function' -> function'.Name = "test")

        Assert.Contains(ir.Functions, fun function' -> function'.Name.StartsWith("$g$", StringComparison.Ordinal))

    [<Fact>]
    let ``generic helper functions in built-in packages are monomorphized`` () =
        let source =
            """
using package math;
from math import *;
fn main() {
    const factors: result<table<int>, NumberTheoryError> = primeFactors(360);
    if (factors:IsOk()) {
        const values: table<int> = factors:Unwrap();
    }
}
"""

        let wat = WasmCompiler.compile source |> TestHelpers.unwrap
        Assert.Contains("__g__appendRepeated_", wat)

    [<Fact>]
    let ``compile-time type introspection works inside packages`` () =
        let packageSource =
            """
package metadata;
version "1.0.0";
record Point { x: int; y: int; }
variant Choice { None, SomeValue { value: int; label: string; } }
unit Meter = float;
unit Second = float;
unit Velocity = Meter / Second;
fn pointFields(): string { return #fields(Point); }
fn pointFieldCount(): int { return #fieldCount(Point); }
fn pointHasY(): bool { return #hasField(Point, "y"); }
fn pointYType(): string { return #fieldType(Point, "y"); }
fn pointIsRecord(): bool { return #isRecord(Point); }
fn pointSize(): int { return #sizeof(Point); }
fn pointIsManaged(): bool { return #isManaged(Point); }
fn intIsPrimitive(): bool { return #isPrimitive(int); }
fn pointTypeName(): string { return #typeName(Point); }
fn pointTypeKind(): string { return #typeKind(Point); }
fn choiceCases(): string { return #variantCases(Choice); }
fn choiceFields(): string { return #variantFields(Choice, "SomeValue"); }
fn choiceFieldCount(): int { return #variantFieldCount(Choice, "SomeValue"); }
fn choiceHasLabel(): bool { return #hasVariantField(Choice, "SomeValue", "label"); }
fn choiceLabelType(): string { return #variantFieldType(Choice, "SomeValue", "label"); }
fn choiceIsVariant(): bool { return #isVariant(Choice); }
fn velocityIsUnit(): bool { return #isUnit(Velocity); }
fn velocityBase(): string { return #unitBase(Velocity); }
fn velocityDimensions(): string { return #unitDimensions(Velocity); }
"""

        let source =
            """
using package metadata as metadata;
from metadata import *;
fn main() {
    const fields: string = pointFields();
    const count: int = pointFieldCount();
    const hasY: bool = pointHasY();
    const yType: string = pointYType();
    const record: bool = pointIsRecord();
    const size: int = pointSize();
    const managed: bool = pointIsManaged();
    const primitive: bool = intIsPrimitive();
    const typeName: string = pointTypeName();
    const typeKind: string = pointTypeKind();
    const cases: string = choiceCases();
    const caseFields: string = choiceFields();
    const fieldCount: int = choiceFieldCount();
    const hasLabel: bool = choiceHasLabel();
    const labelType: string = choiceLabelType();
    const isVariantValue: bool = choiceIsVariant();
    const unitValue: bool = velocityIsUnit();
    const base: string = velocityBase();
    const dimensions: string = velocityDimensions();
}
"""

        WasmCompiler.compileWithPackages (Map.ofList [ "metadata", packageSource ]) source
        |> TestHelpers.unwrap
        |> ignore

    [<Fact>]
    let ``compile-time type introspection works inside modules`` () =
        let moduleSource =
            """
record Point { x: int; y: int; }
enum Mode { Idle; Run; }
variant Choice { None, SomeValue { value: int; label: string; } }
unit Meter = float;
unit Second = float;
unit Velocity = Meter / Second;
fn pointFields(): string { return #fields(Point); }
fn pointFieldCount(): int { return #fieldCount(Point); }
fn pointHasY(): bool { return #hasField(Point, "y"); }
fn pointYType(): string { return #fieldType(Point, "y"); }
fn pointIsRecord(): bool { return #isRecord(Point); }
fn pointSize(): int { return #sizeof(Point); }
fn modeVariants(): string { return #variants(Mode); }
fn modeHasRun(): bool { return #hasVariant(Mode, "Run"); }
fn modeIsEnum(): bool { return #isEnum(Mode); }
fn pointTypeName(): string { return #typeName(Point); }
fn pointTypeKind(): string { return #typeKind(Point); }
fn choiceCases(): string { return #variantCases(Choice); }
fn choiceFields(): string { return #variantFields(Choice, "SomeValue"); }
fn choiceFieldCount(): int { return #variantFieldCount(Choice, "SomeValue"); }
fn choiceHasLabel(): bool { return #hasVariantField(Choice, "SomeValue", "label"); }
fn choiceLabelType(): string { return #variantFieldType(Choice, "SomeValue", "label"); }
fn choiceIsVariant(): bool { return #isVariant(Choice); }
fn velocityIsUnit(): bool { return #isUnit(Velocity); }
fn velocityBase(): string { return #unitBase(Velocity); }
fn velocityDimensions(): string { return #unitDimensions(Velocity); }
"""

        let source =
            """
using module "metadata.ys" as metadata;
from metadata import *;
fn main() {
    const fields: string = metadata:pointFields();
    const count: int = metadata:pointFieldCount();
    const hasY: bool = metadata:pointHasY();
    const yType: string = metadata:pointYType();
    const record: bool = metadata:pointIsRecord();
    const size: int = metadata:pointSize();
    const variants: string = metadata:modeVariants();
    const hasRun: bool = metadata:modeHasRun();
    const enumType: bool = metadata:modeIsEnum();
    const typeName: string = metadata:pointTypeName();
    const typeKind: string = metadata:pointTypeKind();
    const cases: string = metadata:choiceCases();
    const caseFields: string = metadata:choiceFields();
    const fieldCount: int = metadata:choiceFieldCount();
    const hasLabel: bool = metadata:choiceHasLabel();
    const labelType: string = metadata:choiceLabelType();
    const isVariantValue: bool = metadata:choiceIsVariant();
    const unitValue: bool = metadata:velocityIsUnit();
    const base: string = metadata:velocityBase();
    const dimensions: string = metadata:velocityDimensions();
}
"""

        WasmCompiler.compileWithPackagesAndModules Map.empty (Map.ofList [ "metadata.ys", moduleSource ]) source
        |> TestHelpers.unwrap
        |> ignore
