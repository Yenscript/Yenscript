namespace Yenscript.Core.Tests

open System.Text.RegularExpressions
open Xunit
open Yenscript.Core

module WasmCompilerTests =
    let private compileWat source =
        match WasmCompiler.compile source with
        | Ok wat -> wat
        | Error errors -> failwithf "%A" errors

    let private compileWatWithModules modules source =
        match WasmCompiler.lowerWithPackagesAndModules Map.empty (Map.ofList modules) source with
        | Ok ir -> WasmEmitter.emit ir
        | Error errors -> failwithf "%A" errors

    let private normalizedWat (wat: string) =
        wat.Replace("\r\n", "\n")
        |> fun text -> Regex.Replace(text, @"(?m)^[ \t]*nop ;; ys:\d+:\d+(?::\d+:\d+)?[ \t]*\n?", "")
        |> fun text -> Regex.Replace(text, @";; ys:\d+:\d+(?::\d+:\d+)?", "")

    [<Theory>]
    [<InlineData("export fn add(left: int, right: int): int { return left + right; } fn main() {}")>]
    [<InlineData("export fn ping() {} fn main() {}")>]
    let ``export fn emits a host-visible module export`` source =
        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("(export \"_start\"", wat)
            Assert.Contains("(export \"", wat)
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("export fn _start() {} fn main() {}", "E207")>]
    [<InlineData("export fn alloc() {} fn main() {}", "E207")>]
    [<InlineData("export fn free() {} fn main() {}", "E207")>]
    [<InlineData("export fn memory() {} fn main() {}", "E207")>]
    let ``reserved export names are rejected`` source code =
        match WasmCompiler.compile source with
        | Error [ d ] -> Assert.Equal(code, d.Code)
        | other -> failwithf "%A" other

    [<Fact>]
    let ``compileWithPackagesProgress reports frontend stages in order`` () =
        let stages = ResizeArray<string>()

        let result =
            WasmCompiler.compileWithPackagesProgress Map.empty "fn main() {}" stages.Add

        match result with
        | Ok _ -> Assert.Equal<string list>([ "parse"; "resolve"; "lower"; "emit" ], List.ofSeq stages)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``exporting main is allowed and keeps the start export`` () =
        match WasmCompiler.compile "export fn main() {}" with
        | Ok wat ->
            Assert.Contains("(export \"main\"", wat)
            Assert.Contains("(export \"_start\"", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``string equality lowers to bytewise comparison`` () =
        let source = "export fn equal(a: string): bool { return a == \"x\"; } fn main() { }"

        match WasmCompiler.compile source with
        | Ok wat -> Assert.Contains("call $builtin_string_equal", wat)
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn main() { const b: bool = \"a\" < \"b\"; }")>]
    [<InlineData("fn main() { const b: bool = \"a\" + \"b\"; }")>]
    [<InlineData("fn main() { const b: bool = \"a\" * \"b\"; }")>]
    let ``string ordering and arithmetic are rejected`` source =
        match WasmCompiler.compile source with
        | Error [ d ] -> Assert.Equal("E105", d.Code)
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("using package system; from system import *; fn main() { const s: string = CONVERT:INTTOSTRING(5); }")>]
    [<InlineData("using package system; from system import *; fn main() { const s: string = convert:IntToString(5); console:PRINT(s); }")>]
    [<InlineData("using package math; from math import *; fn main() { const f: result<int, InvalidFactorial> = math:FACTORIAL(5); if (f:IsOk()) { const n: int = f:Unwrap(); } const p: int = math:PoW(2, 3); const r: float = math:SQRT(9.0); }")>]
    [<InlineData("using package json; from json import *; fn main() { const doc: JSON = json:PARSE(\"null\"); const ok: bool = doc:ISNULL(); const s: string = json:STRINGIFY(doc); }")>]
    [<InlineData("using package json; from json import *; fn main() { const doc: Json = json:NewObject(); const n: int = doc.LENGTH; const s: string = json:Stringify(doc); }")>]
    [<InlineData("fn main() { const a: table<int> = {1,2,3}; const x: int = a:GET(0); a:set(1,4); const n: int = a.length; const s: string = \"abc\"; const l: int = s.length; }")>]
    let ``built-in package functions and members are case-insensitive`` source =
        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``user-defined functions remain case-sensitive`` () =
        match WasmCompiler.compile "fn helper(): int { return 1; } fn main() { const x: int = Helper(); }" with
        | Error [ d ] -> Assert.Equal("E100", d.Code)
        | other -> failwithf "%A" other

    [<Fact>]
    let ``distinct user function casing is preserved`` () =
        match
            WasmCompiler.compile
                "fn helper(): int { return 1; } fn Helper(): int { return 2; } fn main() { const a: int = helper(); const b: int = Helper(); }"
        with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``strings equals is available from the system package`` () =
        let source =
            "using package system; from system import *; fn main() { const b: bool = strings:equals(\"a\", \"a\"); }"

        match WasmCompiler.compile source with
        | Ok wat -> Assert.Contains("call $builtin_string_equal", wat)
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn main() {}")>]
    [<InlineData("fn main(): void {}")>]
    let ``main generates explicit start export`` source =
        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("(export \"_start\")", wat)
            Assert.DoesNotContain("(start ", wat)
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("using package system; from system import *; fn main() { console:print(\"hello\"); }")>]
    [<InlineData("using package system as s; from s import console; fn main() { s.console:warning(\"hello\"); }")>]
    let ``system console is an object not a package`` source =
        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("(import ", wat)
            Assert.Contains("(data ", wat)
        | Error diagnostics -> failwithf "%A" diagnostics

    [<Fact>]
    let ``arithmetic precedence and control flow lower to WASM IR`` () =
        let source =
            "using package system; from system import *; fn main() { var x: int = 1 + 2 * 3; const ok: bool = x == 7; if (ok) { console:print(\"yes\"); } else { console:error(\"bad\"); } while (x > 0) { x = x - 1; } }"

        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("i32.mul", wat)
            Assert.Contains("i32.add", wat)
            Assert.Contains("br_if 1", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``integer arithmetic uses checked overflow helpers`` () =
        let source =
            "export fn calc(a: int, b: int): int { var x: int = a + b; const y: int = x - b; const z: int = -y; const m: int = a * b; x += m; x++; return x + z; } fn main() { }"

        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("i32.add", wat)
            Assert.Contains("i32.sub", wat)
            Assert.Contains("i64.mul", wat)
            Assert.Contains("(func $overflow", wat)
            Assert.Contains("(func $checked_add", wat)
            Assert.Contains("(func $checked_sub", wat)
            Assert.Contains("i32.div_s", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``float arithmetic keeps floating-point opcodes`` () =
        match
            WasmCompiler.compile "export fn calc(x: float, y: float): float { return x + y * 3.0; } fn main() { }"
        with
        | Ok wat ->
            Assert.Contains("f32.add", wat)
            Assert.Contains("f32.mul", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``math factorial uses checked integer multiplication`` () =
        let source =
            "using package math; from math import *; export fn calc(n: int): result<int, InvalidFactorial> { return factorial(n); } fn main() { }"

        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("i64.mul", wat)
            Assert.Contains("(func $checked_mul", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``cyrillic variable names are rejected`` () =
        match WasmCompiler.compile "fn main() { var n\u0438: int = 1; }" with
        | Error [ diagnostic ] ->
            Assert.Equal("E213", diagnostic.Code)
            Assert.Contains("Cyrillic", diagnostic.Message)
        | other -> failwithf "%A" other

    [<Fact>]
    let ``cyrillic parameter names are rejected`` () =
        match WasmCompiler.compile "fn f(n\u0438: int): int { return n\u0438; } fn main() { const x: int = f(1); }" with
        | Error [ diagnostic ] ->
            Assert.Equal("E213", diagnostic.Code)
            Assert.Contains("Cyrillic", diagnostic.Message)
        | other -> failwithf "%A" other

    [<Fact>]
    let ``cyrillic text and comments remain allowed`` () =
        let source = "// привет\nfn main() { const s: string = \"привет\"; }"

        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn main() { var x: int = 1; if (true) { var y: bool = false; y = true; } x = 2; }")>]
    [<InlineData("fn main() { for (var i: int = 0; i < 3; i = i + 1) { const j: int = i; } }")>]
    [<InlineData("fn main() { const b: bool = false && (1 / 0 == 0); const c: bool = true || (1 / 0 == 0); }")>]
    [<InlineData("fn main() { const x: int = 3; const y: int = -x * 2; const z: int = -(x + 2); }")>]
    [<InlineData("fn main() { const x: int = -2147483648; }")>]
    let ``scopes for loops and short circuit compile`` source =
        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn identity(s: string): string { return s; } fn main() { const s: string = identity(\"hello\"); }")>]
    [<InlineData("fn main() { const a: table<int> = {1,2,3}; const n: int = a.Length; }")>]
    [<InlineData("fn main() { const a: table<table<int>> = {{1},{2,3}}; }")>]
    [<InlineData("fn main() { const a: table<int> = {}; const s: string = \"x\"; }")>]
    [<InlineData("fn accept(a: table<int>) {} fn main() { accept({}); var a: table<int> = {1}; a = {}; }")>]
    [<InlineData("fn main() { const a: table<table<int>> = {{},{}}; }")>]
    [<InlineData("fn main() { const a: table<table<int>> = {{},{1}}; const b: table<int> = a:Get(1); b:Set(0,2); }")>]
    [<InlineData("fn main() { const a: string = \"a\"; const b: string = a + \"b\"; var c: string = b; c += \"c\"; }")>]
    [<InlineData("fn main() { const a: table<int> = {1,2}; a:APPEND(3); a:resize(5); a:Resize(1); }")>]
    [<InlineData("fn main() { const a: table<float> = {1.0}; a:Append(2.0); a:Resize(2); }")>]
    [<InlineData("record V { x: int; name: string; } fn main() { const t: table<V> = { V { x: 1, name: \"a\" } }; t:Append(V { x: 2, name: \"b\" }); t:Resize(3); }")>]
    let ``string and table values use linear memory`` source =
        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("(export \"alloc\")", wat)
            Assert.Contains("(export \"free\")", wat)
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn main() { const a: table<int> = {1,true}; }", "E107")>]
    [<InlineData("fn main() { const s: string = 1; }", "E105")>]
    [<InlineData("fn main() { var a: table<void>; }", "E104")>]
    [<InlineData("using package system; from system import *; fn main() { const x: string = strings:concat(\"a\", \"b\"); }",
                 "E108")>]
    [<InlineData("fn main() { const a: table<int> = {1}; a:Set(0,true); }", "E105")>]
    [<InlineData("fn main() { const a: table<int> = {1}; a:Append(true); }", "E105")>]
    [<InlineData("fn main() { const a: table<int> = {1}; a:Resize(true); }", "E105")>]
    [<InlineData("fn main() { const a: table<int> = {1}; const x: int = a:Get(false); }", "E105")>]
    let ``memory value type errors are diagnosed`` source code =
        match WasmCompiler.compile source with
        | Error [ d ] -> Assert.Equal(code, d.Code)
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("fn sum(a: int, b: int): int { return a + b; } fn main() { const x: int = sum(2,3); }")>]
    [<InlineData("fn main() { const x: int = fact(5); } fn fact(n: int): int { if (n <= 1) { return 1; } else { return n * fact(n - 1); } }")>]
    [<InlineData("fn helper() {} fn main() { helper(); }")>]
    let ``runtime functions parameters forward calls and recursion compile`` source =
        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn f(): int { if (true) { return 1; } } fn main() {}", "E114")>]
    [<InlineData("fn f(): int { return true; } fn main() {}", "E105")>]
    [<InlineData("fn f(x: int) {} fn main() { f(); }", "E110")>]
    [<InlineData("fn f(x: int) {} fn main() { f(true); }", "E105")>]
    [<InlineData("fn f(x: int,x: int) {} fn main() {}", "E112")>]
    [<InlineData("fn f() { return 1; } fn main() {}", "E113")>]
    [<InlineData("fn main() { if (true) { var x: int = 1; } x = 2; }", "E100")>]
    [<InlineData("fn main() { for (var i: int = 0; i < 2; i = i + 1) {} i = 0; }", "E100")>]
    [<InlineData("fn main() { var x: int; var x: bool; }", "E112")>]
    [<InlineData("fn main() { if (true) { var x: int; var x: int; } }", "E112")>]
    [<InlineData("fn main() { const b: bool = true && 1; }", "E105")>]
    [<InlineData("fn main() { for (var i: int = 0; 1; i = i + 1) {} }", "E105")>]
    [<InlineData("fn main() { if (1) {} }", "E105")>]
    [<InlineData("fn main() { while (1) {} }", "E105")>]
    [<InlineData("fn main() { const x: int = true + 1; }", "E105")>]
    [<InlineData("using package console; fn main() {}", "E101")>]
    [<InlineData("from system import *; fn main() {}", "E101")>]
    [<InlineData("fn main() { console:print(\"hello\"); }", "E100")>]
    [<InlineData("", "E201")>]
    [<InlineData("var x: int = 1;", "E200")>]
    [<InlineData("fn main(x: int) {}", "E203")>]
    [<InlineData("fn main(): int { return 1; }", "E203")>]
    [<InlineData("fn main() {} fn main() {}", "E202")>]
    [<InlineData("fn main() { const x: int = true; }", "E105")>]
    let ``unsupported programs are never silently discarded`` source code =
        match WasmCompiler.compile source with
        | Error [ d ] -> Assert.Equal(code, d.Code)
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("fn main() { var i: int = 0; while (i < 3) { i++; if (i == 1) { continue; } if (i == 2) { break; } } }")>]
    [<InlineData("fn main() { for (var i: int = 0; i < 3; i++) { if (i == 1) { continue; } if (i == 2) { break; } } }")>]
    [<InlineData("fn main() { var x: int = 1; if (x == 1) { x = 2; } else if (x == 2) { x = 3; } else { x = 4; } }")>]
    [<InlineData("fn main() { var x: int = 1; x += 2; x -= 1; x *= 3; x /= 2; x %= 2; x++; ++x; x--; --x; }")>]
    [<InlineData("fn f() { return; } fn main() { f(); }")>]
    let ``M1.3 control flow lowers`` source =
        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``break and continue use the enclosing loop depths`` () =
        let source =
            "fn main() { for (var i: int = 0; i < 3; i++) { if (i == 1) { continue; } if (i == 2) { break; } } }"

        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("    br 3", wat)
            Assert.Contains("    br 1", wat)
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn main() { break; }")>]
    [<InlineData("fn main() { continue; }")>]
    [<InlineData("fn main() { if (true) { break; } }")>]
    let ``break and continue require an enclosing loop`` source =
        match WasmCompiler.compile source with
        | Error [ d ] -> Assert.Equal("E208", d.Code)
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("fn f(): int { return; } fn main() {}", "E113")>]
    [<InlineData("fn f() { return 1; } fn main() {}", "E113")>]
    [<InlineData("fn main() { const x: string = \"x\" + 1; }", "E105")>]
    [<InlineData("fn main() { var b: bool = true; b += true; }", "E105")>]
    [<InlineData("fn main() { var b: bool = true; b++; }", "E105")>]
    let ``return and compound assignment types are checked`` source code =
        match WasmCompiler.compile source with
        | Error [ d ] -> Assert.Equal(code, d.Code)
        | other -> failwithf "%A" other

    [<Fact>]
    let ``float arithmetic lowers to f32 instructions`` () =
        let source =
            "fn calc(a: float): float { const y: float = a * 2.0 + 1.0; const less: bool = y < 4.0; const neg: float = -y; return neg; } fn main() { const x: float = calc(1.0); }"

        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("f32.mul", wat)
            Assert.Contains("f32.add", wat)
            Assert.Contains("f32.lt", wat)
            Assert.Contains("f32.neg", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``float functions and table<float> use f32 machine types`` () =
        let source =
            "export fn twice(value: float): float { return value * 2.0; } fn main() { const x: float = twice(1.25); const values: table<float> = {x, 2.0}; values:Set(1, 3.5); }"

        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("(param f32)", wat)
            Assert.Contains("(result f32)", wat)
            Assert.Contains("f32.store offset=16", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``float conversions compile through the system package`` () =
        let source =
            "using package system; from system import *; fn main() { const i: int = convert:floatToInt(1.75); const f: float = convert:intToFloat(i); }"

        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("f32.convert_i32_s", wat)
            Assert.Contains("i32.trunc_f32_s", wat)
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn main() { const x: float = 1 + 2.0; }", "E105")>]
    [<InlineData("fn main() { const x: int = 1.5; }", "E105")>]
    [<InlineData("fn main() { const x: float = 1.0 % 2.0; }", "E105")>]
    [<InlineData("fn main() { const x: float = -true; }", "E105")>]
    let ``float type errors are diagnosed`` source code =
        match WasmCompiler.compile source with
        | Error [ d ] -> Assert.Equal(code, d.Code)
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("fn main() { const n: int = convert:stringToInt(\"123\"); }")>]
    [<InlineData("fn main() { const f: float = convert:stringToFloat(\"1.5\"); }")>]
    [<InlineData("fn main() { const b: bool = convert:stringToBool(\"true\"); }")>]
    [<InlineData("fn main() { const s: string = convert:floatToString(1.5); }")>]
    let ``string and float conversions compile through the system package`` source =
        match WasmCompiler.compile ("using package system; from system import *; " + source) with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``string and float conversions call the portable runtime`` () =
        let source =
            "using package system; from system import *; fn main() { const n: int = convert:stringToInt(\"1\"); const f: float = convert:stringToFloat(\"1.0\"); const b: bool = convert:stringToBool(\"true\"); const s: string = convert:floatToString(f); }"

        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("call $builtin_string_to_int", wat)
            Assert.Contains("call $builtin_string_to_float", wat)
            Assert.Contains("call $builtin_string_to_bool", wat)
            Assert.Contains("call $builtin_float_to_string", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``string and float conversion names are case-insensitive`` () =
        let source =
            "using package system; from system import *; fn main() { const n: int = CONVERT:STRINGTOINT(\"1\"); const f: float = Convert:StringToFloat(\"1.0\"); const b: bool = convert:STRINGTOBOOL(\"true\"); const s: string = CONVERT:FloatToString(f); }"

        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn main() { const n: int = convert:stringToInt(5); }", "E105")>]
    [<InlineData("fn main() { const f: float = convert:stringToFloat(1.5); }", "E105")>]
    [<InlineData("fn main() { const b: bool = convert:stringToBool(true); }", "E105")>]
    [<InlineData("fn main() { const s: string = convert:floatToString(1); }", "E105")>]
    [<InlineData("fn main() { const n: int = convert:stringToBool(\"true\"); }", "E105")>]
    let ``string and float conversion types are checked`` source code =
        match WasmCompiler.compile ("using package system; from system import *; " + source) with
        | Error [ d ] -> Assert.Equal(code, d.Code)
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("fn main() { const x: float = random(); }")>]
    [<InlineData("fn main() { const n: int = randomInt(1, 6); }")>]
    [<InlineData("fn main() { seedRandom(42); }")>]
    let ``math random functions compile`` source =
        match WasmCompiler.compile ("using package math; from math import *; " + source) with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``math random calls the portable runtime`` () =
        let source =
            "using package math; from math import *; fn main() { seedRandom(1); const x: float = random(); const n: int = randomInt(0, 10); }"

        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("call $builtin_seed_random", wat)
            Assert.Contains("call $builtin_random", wat)
            Assert.Contains("call $builtin_random_int", wat)
            Assert.Contains("(global $rng_state (mut i64)", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``math random names are case-insensitive`` () =
        let source =
            "using package math; from math import *; fn main() { math:SEEDRANDOM(1); const x: float = Random(); const n: int = math:RandomInt(0, 10); }"

        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn main() { const x: int = random(); }", "E105")>]
    [<InlineData("fn main() { const n: int = randomInt(1.0, 6); }", "E105")>]
    [<InlineData("fn main() { seedRandom(\"x\"); }", "E105")>]
    [<InlineData("fn main() { const n: int = randomInt(1); }", "E110")>]
    [<InlineData("fn main() { const x: float = random(1); }", "E110")>]
    let ``math random types and arity are checked`` source code =
        match WasmCompiler.compile ("using package math; from math import *; " + source) with
        | Error [ d ] -> Assert.Equal(code, d.Code)
        | other -> failwithf "%A" other

    [<Fact>]
    let ``fixedRandomInt compiles and calls the fixed-stream runtime`` () =
        let source =
            "using package math; from math import *; fn main() { const n: int = fixedRandomInt(0, 10); const m: int = FIXEDRANDOMINT(-5, 5); }"

        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("call $builtin_fixed_random_int", wat)
            Assert.Contains("(global $fixed_rng_state (mut i64)", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``start seeds the random generator from host entropy`` () =
        let withMath =
            WasmCompiler.compile "using package math; from math import *; fn main() { const x: float = random(); }"

        let withoutMath = WasmCompiler.compile "fn main() { const x: int = 1; }"

        match withMath, withoutMath with
        | Ok watMath, Ok watPlain ->
            Assert.Contains("(func (export \"_start\") call $host", watMath)
            Assert.Contains("call $builtin_seed_random call $f", watMath)
            Assert.DoesNotContain("call $builtin_seed_random", watPlain)
            Assert.DoesNotContain("random_bits", watPlain)
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("fn main() { const n: int = fixedRandomInt(1.0, 6); }", "E105")>]
    [<InlineData("fn main() { const n: int = fixedRandomInt(1); }", "E110")>]
    [<InlineData("fn main() { const n: float = fixedRandomInt(1, 6); }", "E105")>]
    let ``fixedRandomInt types and arity are checked`` source code =
        match WasmCompiler.compile ("using package math; from math import *; " + source) with
        | Error [ d ] -> Assert.Equal(code, d.Code)
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("fn main() { const text: string = \"x\"; const s: string = $\"Это {text}\"; }")>]
    [<InlineData("fn main() { const n: int = 20; const s: string = $\"Мне {n} лет\"; }")>]
    [<InlineData("fn main() { const s: string = $\"{true} {1.5} {1 + 2}\"; }")>]
    [<InlineData("fn main() { const s: string = $\"\"; }")>]
    [<InlineData("fn main() { const s: string = $\"no holes\"; }")>]
    [<InlineData("fn main() { const s: string = $\"{{escaped}}\"; }")>]
    [<InlineData("fn main() { const n: int = 1; const s: string = $\"nested {$\"inner {n}\"} outer\"; }")>]
    [<InlineData("fn main() { const s: string = $\"no imports {5}\"; }")>]
    let ``string interpolation compiles`` source =
        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``string interpolation lowers to concat and convert calls`` () =
        let source =
            "fn main() { const n: int = 1; const b: bool = true; const f: float = 1.5; const t: string = \"x\"; const s: string = $\"{t}{n}{b}{f}\"; }"

        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("call $builtin_concat", wat)
            Assert.Contains("call $builtin_int_to_string", wat)
            Assert.Contains("call $builtin_bool_to_string", wat)
            Assert.Contains("call $builtin_float_to_string", wat)
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn main() { const t: table<int> = {1}; const s: string = $\"{t}\"; }", "E105")>]
    [<InlineData("fn main() { const s: string = $\"unterminated", "E020")>]
    [<InlineData("fn main() { const s: string = $\"bad } brace\"; }", "E020")>]
    [<InlineData("fn main() { const s: string = $\"empty {} hole\"; }", "E020")>]
    let ``string interpolation errors are diagnosed`` source code =
        match WasmCompiler.compile source with
        | Error [ d ] -> Assert.Equal(code, d.Code)
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("fn main() { const x: int = if (true) 1 else 2; }")>]
    [<InlineData("fn main() { const s: string = if (false) \"a\" else \"b\"; }")>]
    [<InlineData("fn main() { const x: int = if (true) 1 else if (false) 2 else 3; }")>]
    [<InlineData("fn main() { const f: float = if (true) 1.5 else 2.5; }")>]
    [<InlineData("fn main() { const b: bool = if (true) true else false; }")>]
    [<InlineData("fn main() { const x: int = 1; const y: int = if (x > 0) x * 2 else 0; }")>]
    [<InlineData("fn main() { const s: string = if (true) $\"v={1}\" else \"no\"; }")>]
    [<InlineData("fn f(): int { return if (true) 1 else 2; } fn main() {}")>]
    let ``if expressions compile`` source =
        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``if expressions lower to a typed if value`` () =
        match WasmCompiler.compile "fn main() { const x: int = if (true) 1 else 2; }" with
        | Ok wat -> Assert.Contains("if (result i32)", wat)
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn main() { const x: int = if (true) 1; }", "E020")>]
    [<InlineData("fn main() { const x: int = if (1) 1 else 2; }", "E105")>]
    [<InlineData("fn main() { const x: int = if (true) 1 else \"s\"; }", "E107")>]
    let ``if expression errors are diagnosed`` source code =
        match WasmCompiler.compile source with
        | Error [ d ] -> Assert.Equal(code, d.Code)
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("fn main() { const x: int = switch (1) { 1 => 10, else => 20 }; }")>]
    [<InlineData("fn main() { const x: int = switch (1) { 1, 2 => 10, else => 20 }; }")>]
    [<InlineData("fn main() { const x: int = switch (-5) { -5 => 50, else => 0 }; }")>]
    [<InlineData("fn main() { const s: string = switch (\"a\") { \"a\" => \"x\", else => \"y\" }; }")>]
    [<InlineData("fn main() { const s: string = switch (true) { true => \"y\", false => \"n\" }; }")>]
    [<InlineData("fn main() { switch (1) { 1 => { const x: int = 1; } else => { const y: int = 2; } } }")>]
    [<InlineData("fn main() { switch (1) { 1 => { const x: int = 1; } 2 => { const y: int = 2; } else => {} } }")>]
    [<InlineData("fn main() { const x: int = switch (1) { 1 => switch (2) { 2 => 5, else => 6 }, else => 7 }; }")>]
    [<InlineData("fn main() { const x: int = switch (1) { else => 20 }; }")>]
    [<InlineData("fn main() { const x: int = switch (1) { 1 => 10, else => 20, }; }")>]
    let ``switch forms compile`` source =
        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``enum switch can be exhaustive without else`` () =
        let package = "package p; version \"1\"; native enum Color { Red; Green; Blue; }"

        let source =
            "using package p; from p import *; fn main() { const c: Color = Color.Red; const n: int = switch (c) { Color.Red => 1, Color.Green => 2, Color.Blue => 3 }; }"

        match WasmCompiler.compileWithPackages (Map.ofList [ "p", package ]) source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn main() { const x: int = switch (1) { 1 => 10 }; }", "E214")>]
    [<InlineData("fn main() { const x: int = switch (1) { 1 => 10, 1 => 20, else => 0 }; }", "E215")>]
    [<InlineData("fn main() { const x: int = switch (1) { 1 => 10, 1 + 1 => 20, else => 0 }; }", "E216")>]
    [<InlineData("fn main() { const x: int = switch (1) { \"s\" => 10, else => 0 }; }", "E105")>]
    [<InlineData("fn main() { const x: int = switch (1) { 1 => \"s\", else => 0 }; }", "E107")>]
    [<InlineData("fn main() { const x: int = switch (1.5) { 1.5 => 1, else => 0 }; }", "E105")>]
    [<InlineData("fn main() { const x: int = switch (1) { else => 0, 1 => 10 }; }", "E020")>]
    let ``switch errors are diagnosed`` source code =
        match WasmCompiler.compile source with
        | Error [ d ] -> Assert.Equal(code, d.Code)
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("fn main() { const speed: int = 100; console:print(convert:intToString(speed)); }")>]
    [<InlineData("fn main() { const s: string = \"x\"; const t: table<int> = {1}; }")>]
    [<InlineData("fn main() { const x: int = 1; if (true) { const y: int = 2; } }")>]
    [<InlineData("fn f(): int { const base: int = 10; return base * 2; } fn main() {}")>]
    let ``const declarations compile`` source =
        match WasmCompiler.compile ("using package system; from system import *; " + source) with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn main() { const x: int = 1; x = 2; }", "E218")>]
    [<InlineData("fn main() { const x: int = 1; x += 1; }", "E218")>]
    [<InlineData("fn main() { const x: int = 1; x++; }", "E218")>]
    [<InlineData("fn main() { const x: int = 1; --x; }", "E218")>]
    [<InlineData("fn main() { var x: int = 1; }", "E217")>]
    [<InlineData("fn main() { var x: int = 1; if (true) { var y: int = 2; } }", "E217")>]
    let ``const immutability and unused var are diagnosed`` source code =
        match WasmCompiler.compile source with
        | Error errors -> Assert.Contains(code, errors |> List.map (fun d -> d.Code))
        | other -> failwithf "%A" other

    [<Fact>]
    let ``reassigned var stays valid`` () =
        match WasmCompiler.compile "fn main() { var x: int = 0; x = x + 1; x++; x += 2; }" with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``runtime declarations shadow folded constants`` () =
        let source =
            "using package system; from system import *; fn main() { const x: int = 9; var i: int = 0; while (i < 3) { const x: int = i * 2; if (x == 4) { console:print(\"hit\"); } i++; } if (x == 9) { console:print(\"outer\"); } }"

        match WasmCompiler.compile source with
        | Ok _ -> failwith "expected E220 for shadowing"
        | Error errors -> Assert.Contains(errors, fun error -> error.Code = "E220")

    [<Theory>]
    [<InlineData("record V { x: float; y: float; } fn main() { const a: V = V { x: 1.0, y: 2.0 }; }")>]
    [<InlineData("record V { x: int; } fn main() { const a: V = V { x: 1 }; const b: V = a; }")>]
    [<InlineData("record V { x: int; } fn f(v: V): int { return v.x; } fn main() { const n: int = f(V { x: 5 }); }")>]
    [<InlineData("record V { x: int; } fn main() { const t: table<V> = { V { x: 1 }, V { x: 2 } }; const a: V = t:Get(0); t:Set(1, a); }")>]
    [<InlineData("record Inner { x: int; } record Outer { inner: Inner; } fn main() { const o: Outer = Outer { inner: Inner { x: 1 } }; }")>]
    [<InlineData("record V { x: int; } fn main() { const a: V = V { x: 1 }; if (a == V { x: 1 }) {} }")>]
    [<InlineData("record V { s: string; } fn main() { const a: V = V { s: \"x\" }; }")>]
    let ``records compile`` source =
        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("record V { x: int; } fn main() { const a: V = V { }; }", "E219")>]
    [<InlineData("record V { x: int; y: int; } fn main() { const a: V = V { x: 1 }; }", "E219")>]
    [<InlineData("record V { x: int; } fn main() { const a: V = V { x: 1, x: 2 }; }", "E219")>]
    [<InlineData("record V { x: int; } fn main() { const a: V = V { x: 1, y: 2 }; }", "E219")>]
    [<InlineData("record V { x: int; } fn main() { const a: V = V { x: 1 }; const n: int = a.y; }", "E106")>]
    [<InlineData("fn main() { const a: Missing = Missing { x: 1 }; }", "E102")>]
    [<InlineData("record V { x: int; } record V { y: int; } fn main() {}", "E112")>]
    [<InlineData("record V { x: int; x: int; } fn main() {}", "E026")>]
    [<InlineData("record V { x: int; } fn main() { const a: V = V { x: 1 }; a = V { x: 2 }; }", "E218")>]
    let ``record errors are diagnosed`` source code =
        match WasmCompiler.compile source with
        | Error errors -> Assert.Contains(code, errors |> List.map (fun d -> d.Code))
        | other -> failwithf "%A" other

    [<Fact>]
    let ``folded constants emit no locals or stores in main`` () =
        let source =
            "using package system; from system import *; fn main() { const x: int = 2 * 3; console:print(convert:intToString(x)); }"

        match WasmCompiler.compile source with
        | Ok wat ->
            let start = wat.IndexOf("(func $f0")
            let finish = wat.IndexOf("(func", start + 1)
            let body = wat.Substring(start, finish - start)
            Assert.Contains("i32.const 6", body)
            Assert.DoesNotContain("local.set", body)
            Assert.DoesNotContain("i32.mul", body)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``global constants fold into functions`` () =
        let source =
            "using package system; from system import *; const LIMIT: int = 4; fn take(LIMIT: int): int { return LIMIT + 1; } fn main() { console:print(convert:intToString(LIMIT)); console:print(convert:intToString(take(10))); }"

        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("i32.const 4", wat)
            Assert.Contains("i32.const 10", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``global constants support forward references`` () =
        let source =
            "const A: int = B + 1; const B: int = C * 2; const C: int = 3; const FLAG: bool = A == 7; const TEXT: string = \"ok\"; fn main() { const n: int = A + B; if (FLAG && TEXT == \"ok\") {} }"

        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("const X: int = 1; fn main() { X = 2; }", "E218")>]
    [<InlineData("const X: int = 1; fn main() { X += 2; }", "E218")>]
    [<InlineData("const X: int = 1; const X: int = 2; fn main() {}", "E112")>]
    [<InlineData("const X: int = true; fn main() {}", "E105")>]
    [<InlineData("fn f(): int { return 1; } const X: int = f(); fn main() {}", "E105")>]
    [<InlineData("const X: int = Y + 1; const Y: int = X + 1; fn main() {}", "E105")>]
    [<InlineData("var X: int = 1; fn main() {}", "E200")>]
    [<InlineData("const X: table<int> = {1}; fn main() {}", "E105")>]
    let ``global constant errors are diagnosed`` source code =
        match WasmCompiler.compile source with
        | Error errors -> Assert.Contains(code, errors |> List.map (fun d -> d.Code))
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("fn main() { const x: int = if (true) 1 else \"s\"; }", "E107")>]
    [<InlineData("fn main() { if (true) { const x: int = 1; } else { const y: int = \"s\"; } }", "E105")>]
    [<InlineData("fn main() { while (false) { const x: int = \"s\"; } }", "E105")>]
    let ``dead branches still type-check`` source code =
        match WasmCompiler.compile source with
        | Error errors -> Assert.Contains(code, errors |> List.map (fun d -> d.Code))
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("fn main() { const big: int = 2147483647; const x: int = big + 1; }", "i32.add")>]
    [<InlineData("fn main() { const z: int = 0; const x: int = 1 / (z + 0); }", "i32.div_s")>]
    [<InlineData("fn main() { const x: int = -(-2147483648); }", "i32.sub")>]
    let ``trapping constant expressions stay runtime-evaluated`` source helper =
        match WasmCompiler.compile source with
        | Ok wat -> Assert.Contains(helper, wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``built-in map and set lower with runtime helpers`` () =
        let source =
            "fn main() { const m: map<string, int> = map:new(); m:Set(\"a\", 1); const x: int = m:Get(\"a\"); const b: bool = m:Remove(\"a\"); const s: set<string> = set:new(); s:Add(\"x\"); s:Clear(); }"

        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.Contains("$builtin_map_create", wat)
            Assert.Contains("$builtin_map_set_string", wat)
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn main() { var m: map<float, int>; }")>]
    [<InlineData("fn main() { var s: set<table<int>>; }")>]
    let ``map and set reject invalid nullability and key types`` source =
        match WasmCompiler.compile source with
        | Error [ d ] -> Assert.Equal("E105", d.Code)
        | other -> failwithf "%A" other

    [<Theory>]
    [<InlineData("fn main() { const x: int = 1; if (true) { const x: int = 2; } }")>]
    [<InlineData("fn f(x: int) { const x: int = 1; } fn main() { f(2); }")>]
    let ``variable shadowing is rejected with E220`` source =
        match WasmCompiler.compile source with
        | Error errors -> Assert.Contains(errors, fun error -> error.Code = "E220")
        | Ok _ -> failwith "expected E220 for shadowing"

    [<Fact>]
    let ``unused locals parameters and imports are warnings`` () =
        let source =
            "using package system; from system import *; using package math; from math import sin; fn f(x: int) { const local: int = 1; } fn main() { f(2); }"

        match WasmCompiler.lower source with
        | Ok ir ->
            let warningCodes = ir.Warnings |> List.map (fun warning -> warning.Code)
            Assert.Contains("E221", warningCodes)
            Assert.Contains("E222", warningCodes)

            Assert.Contains(ir.Warnings, fun warning -> warning.Message.Contains("Unused parameter 'x'"))
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``underscore names suppress unused warnings`` () =
        match WasmCompiler.lower "fn main() { const _x: int = 1; }" with
        | Ok ir -> Assert.Empty(ir.Warnings)
        | Error errors -> failwithf "%A" errors

    [<Theory>]
    [<InlineData("fn main() { return; const x: int = 1; }")>]
    [<InlineData("fn f(flag: bool): int { if (flag) { return 1; } else { return 2; } const x: int = 3; return x; } fn main() { f(true); }")>]
    let ``code after a terminating statement is unreachable`` source =
        match WasmCompiler.compile source with
        | Error errors -> Assert.Contains(errors, fun error -> error.Code = "E223")
        | Ok _ -> failwith "expected E223 for unreachable code"

    [<Fact>]
    let ``using a GetView after table growth is rejected`` () =
        let source =
            "@AutomaticOwnershipManagement; record R { x: int; } fn main() { const t: table<R> = { R { x: 1 } }; const v: R = t:GetView(0); t:Append(R { x: 2 }); const z: int = v.x; }"

        match WasmCompiler.compile source with
        | Error errors -> Assert.Contains(errors, fun error -> error.Code = "E224")
        | Ok _ -> failwith "expected E224 for an escaped view"

    [<Theory>]
    [<InlineData("fn f(): result<int, string> { return ok(1); } fn main() { f(); }")>]
    let ``result expression statements must be handled`` source =
        match WasmCompiler.compile source with
        | Error errors -> Assert.Contains(errors, fun error -> error.Code = "E225")
        | Ok _ -> failwith "expected E225 for an unused result"

    [<Fact>]
    let ``result can be explicitly assigned to underscore`` () =
        let source =
            "fn f(): result<int, string> { return ok(1); } fn main() { const _: result<int, string> = f(); }"

        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``unchecked arithmetic directive removes checked helpers`` () =
        let source =
            "@UncheckedArithmetic; fn add(a: int, b: int): int { return a + b; } fn main() { const x: int = add(2147483647, 1); }"

        match WasmCompiler.compile source with
        | Ok wat ->
            Assert.DoesNotContain("checked_add", wat)
            Assert.Contains("i32.add", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``unchecked table access requires a proven bound`` () =
        let source =
            "fn main() { const t: table<int> = {1, 2}; const x: int = t:GetUnchecked(0); t:SetUnchecked(0, x + 1); }"

        match WasmCompiler.compile source with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E227")
        | Ok _ -> failwith "Expected E227 for unchecked table access without a proof"

        let proven =
            """
fn main() {
    const t: table<int> = {1, 2};
    for (var i: int = 0; i < t.Length; i += 1) {
        const x: int = t:GetUnchecked(i);
        t:SetUnchecked(i, x + 1);
    }
}
"""

        match WasmCompiler.compile proven with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

        let provenInBranches =
            """
fn main() {
    const t: table<int> = {1, 2};
    var i: int = 0;
    if (i >= 0 && i < t.Length) {
        const x: int = t:GetUnchecked(i);
        t:SetUnchecked(i, x + 1);
    }
    i += 1;
    var j: int = 0;
    while (j >= 0 && j < t.Length) {
        const y: int = t:GetUnchecked(j);
        t:SetUnchecked(j, y + 1);
        j += 1;
    }
}
"""

        match WasmCompiler.compile provenInBranches with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

        let escapedBranch =
            """
fn main() {
    const t: table<int> = {1, 2};
    var i: int = 0;
    if (i >= 0 && i < t.Length) {
        const x: int = t:GetUnchecked(i);
    }
    i += 1;
    const y: int = t:GetUnchecked(i);
}
"""

        match WasmCompiler.compile escapedBranch with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E227")
        | Ok _ -> failwith "Expected E227 outside the proven branch"

    [<Fact>]
    let ``unchecked table proofs are invalidated by writes to the index`` () =
        let expectE227 source =
            match WasmCompiler.compile source with
            | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E227")
            | Ok _ -> failwith "Expected E227 after the index proof was invalidated"

        expectE227
            """
fn main() {
    const t: table<int> = {1, 2};
    var i: int = 0;
    if (i >= 0 && i < t.Length) {
        i = 1;
        const x: int = t:GetUnchecked(i);
    }
}
"""

        expectE227
            """
fn main() {
    const t: table<int> = {1, 2};
    var i: int = 0;
    if (i >= 0 && i < t.Length) {
        if (i == 0) { i = 1; }
        const x: int = t:GetUnchecked(i);
    }
}
"""

    [<Fact>]
    let ``named-function inliner handles loops and early returns`` () =
        let flowSource =
            """
fn find(n: int): int {
    var i: int = 0;
    while (i < n) {
        if (i == 5) { return i; }
        i += 1;
    }
    return -1;
}
"""

        let sumSource =
            """
fn sumTo(n: int): int {
    var total: int = 0;
    for (var i: int = 0; i < n; i += 1) { total += i; }
    return total;
}
"""

        let wat =
            compileWatWithModules
                [ "flow.ys", flowSource; "sums.ys", sumSource ]
                """
using module "flow.ys" as flow;
using module "sums.ys" as sums;
from flow import find;
from sums import sumTo;
export fn findCall(n: int): int { return find(n); }
export fn sumCall(n: int): int { return sumTo(n); }
fn main() { }
"""
            |> normalizedWat

        let findCall = Regex.Match(wat, @"(?s)\(func \$f\d+_findCall\b.*?\n  \)")
        Assert.True(findCall.Success)
        Assert.Contains("loop", findCall.Value)
        Assert.Contains("br ", findCall.Value)
        Assert.DoesNotContain("call $f", findCall.Value)

        let sumCall = Regex.Match(wat, @"(?s)\(func \$f\d+_sumCall\b.*?\n  \)")
        Assert.True(sumCall.Success)
        Assert.Contains("loop", sumCall.Value)
        Assert.DoesNotContain("call $f", sumCall.Value)

    [<Fact>]
    let ``local named-function inliner handles loops and early returns`` () =
        let wat =
            compileWat
                """
fn find(n: int): int {
    var i: int = 0;
    while (i < n) {
        if (i == 5) { return i; }
        i += 1;
    }
    return -1;
}
export fn findCall(n: int): int { return find(n); }
fn main() { }
"""
            |> normalizedWat

        let findCall = Regex.Match(wat, @"(?s)\(func \$f\d+_findCall\b.*?\n  \)")
        Assert.True(findCall.Success)
        Assert.Contains("loop", findCall.Value)
        Assert.Contains("br ", findCall.Value)
        Assert.DoesNotContain("call $f", findCall.Value)

    [<Fact>]
    let ``module inlining respects unchecked arithmetic context`` () =
        let moduleSource =
            """
@UncheckedArithmetic;
fn square(value: int): int { return value * value; }
"""

        let wat =
            compileWatWithModules
                [ "arithmetic.ys", moduleSource ]
                """
using module "arithmetic.ys" as arithmetic;
from arithmetic import square;
export fn calc(x: int): int { return square(x); }
fn main() { }
"""
            |> normalizedWat

        let calc = Regex.Match(wat, @"(?s)\(func \$f\d+_calc\b.*?\n  \)")
        Assert.True(calc.Success)
        Assert.Contains("_square", calc.Value)

    [<Fact>]
    let ``named-function inliner skips recursive SCCs`` () =
        let recursiveSource =
            """
fn fact(n: int): int {
    if (n <= 1) { return 1; }
    return n * fact(n - 1);
}
fn ping(n: int): int {
    if (n <= 0) { return 0; }
    return pong(n - 1);
}
fn pong(n: int): int { return ping(n); }
"""

        let wat =
            compileWatWithModules
                [ "recursive.ys", recursiveSource ]
                """
using module "recursive.ys" as recursive;
from recursive import fact;
from recursive import ping;
export fn factCall(n: int): int { return fact(n); }
export fn pingCall(n: int): int { return ping(n); }
fn main() { }
"""
            |> normalizedWat

        let factCall = Regex.Match(wat, @"(?s)\(func \$f\d+_factCall\b.*?\n  \)")
        Assert.True(factCall.Success)
        Assert.Matches(@"call \$f\d+_fact\b", factCall.Value)
        Assert.DoesNotContain("i32.const 1", factCall.Value)

        let pingCall = Regex.Match(wat, @"(?s)\(func \$f\d+_pingCall\b.*?\n  \)")
        Assert.True(pingCall.Success)
        Assert.Matches(@"call \$f\d+_ping\b", pingCall.Value)
        Assert.DoesNotContain("i32.const 0", pingCall.Value)

    [<Fact>]
    let ``range analysis proves affine table bounds and non-zero loop starts`` () =
        let proven =
            """
fn main() {
    const t: table<int> = {1, 2, 3};
    var i: int = 0;
    if (i >= 0 && i + 1 <= t.Length) { const a: int = t:GetUnchecked(i); }
    if (i > -1 && 2 * i < t.Length) { const b: int = t:GetUnchecked(i); }
    if (i >= 0 && i <= t.Length - 1) { const c: int = t:GetUnchecked(i); }
    i += 1;
    for (var j: int = 1; j < t.Length; j += 1) { const d: int = t:GetUnchecked(j); }
    for (var k: int = 0; k + 1 <= t.Length; k += 1) { const e: int = t:GetUnchecked(k); }
}
"""

        match WasmCompiler.compile proven with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

        let insufficient =
            """
fn main() {
    const t: table<int> = {1, 2, 3};
    var i: int = 0;
    if (i >= 0 && i <= t.Length) { const x: int = t:GetUnchecked(i); }
}
"""

        match WasmCompiler.compile insufficient with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E227")
        | Ok _ -> failwith "Expected E227 when the upper bound is not strict"

    [<Fact>]
    let ``manual ownership GetView is a borrow`` () =
        let source =
            "record R { x: int; } fn main() { const t: table<R> = { R { x: 1 } }; const v: R = t:GetView(0); v.x = 2; }"

        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``local option and result values are scalarized`` () =
        let source =
            "@AutomaticOwnershipManagement; fn main() { const r: result<int, int> = ok(7); if (r:IsOk()) { const x: int = r:Unwrap(); } const e: result<int, int> = err(3); if (e:IsErr()) { const y: int = e:UnwrapErr(); } const o: option<int> = some(9); if (o:IsSome()) { const z: int = o:Unwrap(); } const n: option<int> = none(); if (n:IsNone()) {} }"

        match WasmCompiler.compile source with
        | Ok wat ->
            let main = Regex.Match(wat, @"(?s)\(func \$f\d+_main\b.*?\n  \)")
            Assert.True(main.Success)
            Assert.DoesNotContain("managed_alloc", main.Value)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``non-escaping primitive record literals are scalarized`` () =
        let source =
            """
record Point { x: int; y: int; }
export fn sum(): int {
    const p: Point = Point { x: 1, y: 2 };
    return p.x + p.y;
}
export fn make(): Point {
    const p: Point = Point { x: 1, y: 2 };
    return p;
}
export fn mutate(): int {
    const p: Point = Point { x: 1, y: 2 };
    p.x = 5;
    return p.x + p.y;
}
fn main() {}
"""

        let wat = compileWat source

        let functionWat name =
            let matched = Regex.Match(wat, @"(?s)\(func \$f\d+_" + name + @"\b.*?\n  \)")
            Assert.True(matched.Success)
            matched.Value

        Assert.DoesNotContain("call $alloc", functionWat "sum")
        Assert.DoesNotContain("call $alloc", functionWat "mutate")
        Assert.Contains("call $alloc", functionWat "make")

    [<Fact>]
    let ``defer runs in LIFO order and matches manual cleanup WAT`` () =
        let deferred =
            """
using package system;
from system import *;
fn main() {
    defer { console:print("first"); }
    defer { console:print("second"); }
    console:print("body");
}
"""

        let manual =
            """
using package system;
from system import *;
fn main() {
    console:print("body");
    console:print("second");
    console:print("first");
}
"""

        Assert.Equal(normalizedWat (compileWat deferred), normalizedWat (compileWat manual))

    [<Fact>]
    let ``defer runs before return and preserves the returned expression`` () =
        let deferred =
            """
using package system;
from system import *;
fn compute(x: int): int {
    defer { console:print("cleanup"); }
    return x + 1;
}
fn main() {
    const value: int = compute(3);
    console:print(convert:intToString(value));
}
"""

        let manual =
            """
using package system;
from system import *;
fn compute(x: int): int {
    const result: int = x + 1;
    console:print("cleanup");
    return result;
}
fn main() {
    const value: int = compute(3);
    console:print(convert:intToString(value));
}
"""

        Assert.Equal(normalizedWat (compileWat deferred), normalizedWat (compileWat manual))

    [<Fact>]
    let ``defer runs on continue and break at loop-body scope`` () =
        let deferred =
            """
fn bump() { }
fn main() {
    for (var i: int = 0; i < 5; i++) {
        defer { bump(); }
        if (i == 1) { continue; }
        if (i == 3) { break; }
        bump();
    }
}
"""

        let manual =
            """
fn bump() { }
fn main() {
    for (var i: int = 0; i < 5; i++) {
        if (i == 1) { bump(); continue; }
        if (i == 3) { bump(); break; }
        bump();
        bump();
    }
}
"""

        Assert.Equal(normalizedWat (compileWat deferred), normalizedWat (compileWat manual))

    [<Fact>]
    let ``defer runs at the end of its own lexical block`` () =
        let deferred =
            """
fn bump() { }
fn main() {
    if (true) {
        defer { bump(); }
        bump();
    }
    bump();
}
"""

        let manual =
            """
fn bump() { }
fn main() {
    if (true) {
        bump();
        bump();
    }
    bump();
}
"""

        Assert.Equal(normalizedWat (compileWat deferred), normalizedWat (compileWat manual))

    [<Fact>]
    let ``defer accepts a single expression body`` () =
        let deferred =
            """
using package system;
from system import *;
fn main() {
    defer console:print("cleanup");
    console:print("body");
}
"""

        let manual =
            """
using package system;
from system import *;
fn main() {
    console:print("body");
    console:print("cleanup");
}
"""

        Assert.Equal(normalizedWat (compileWat deferred), normalizedWat (compileWat manual))

    [<Fact>]
    let ``custom error lowering matches record result WAT`` () =
        let errorSource =
            """
@AutomaticOwnershipManagement;
error Detailed {
    code: int;
    count: int;
}
fn make(value: int): result<int, Detailed> {
    return err(Detailed { code: value; count: 7 });
}
fn main() {
    const outcome: result<int, Detailed> = make(4);
    if (outcome:IsErr()) {
        const detail: Detailed = outcome:UnwrapErr();
        const _code: int = detail.code;
        const _count: int = detail.count;
    }
}
"""

        let recordSource = errorSource.Replace("error Detailed", "record Detailed")
        let errorWat = compileWat errorSource

        Assert.Equal(normalizedWat errorWat, normalizedWat (compileWat recordSource))
        Assert.DoesNotContain("Detailed", errorWat)
        Assert.DoesNotContain("call_indirect", errorWat)
        Assert.DoesNotContain("exception", errorWat)

    [<Fact>]
    let ``custom error managed string fields participate in automatic ownership`` () =
        let source =
            """
@AutomaticOwnershipManagement;
using package system;
from system import *;
error Detailed {
    message: string;
    code: int;
}
fn fail(): result<int, Detailed> {
    const message: string = "oops";
    return err(Detailed { message: message, code: 7 });
}
fn main() {
    const outcome: result<int, Detailed> = fail();
    if (outcome:IsErr()) {
        const detail: Detailed = outcome:UnwrapErr();
        console:print(detail.message);
        console:print(convert:intToString(detail.code));
    }
}
"""

        let wat = compileWat source
        Assert.Contains("managed_retain", wat)
        Assert.Contains("managed_release", wat)
        Assert.DoesNotContain("Detailed", wat)
        Assert.DoesNotContain("call_indirect", wat)

    [<Fact>]
    let ``built-in validation APIs return package custom errors`` () =
        let source =
            """
using package system;
from system import *;
using package math;
from math import *;
using package text;
from text import *;
using package encoding;
from encoding import *;
using package collections;
from collections import *;
using package config;
from config import *;
using package operating_system as os;
from os import *;
fn main() {
    const factorialResult: result<int, InvalidFactorial> = factorial(-1);
    if (factorialResult:IsErr()) {
        const _factorialError: InvalidFactorial = factorialResult:UnwrapErr();
    }
    const splitResult: result<table<string>, TextPatternError> = split("abc", "");
    if (splitResult:IsErr()) {
        const _splitError: TextPatternError = splitResult:UnwrapErr();
    }
    const decodeResult: result<string, EncodingError> = hexDecode("zz");
    if (decodeResult:IsErr()) {
        const _encodingError: EncodingError = decodeResult:UnwrapErr();
    }
    const popResult: result<int, EmptyCollection> = popInt({});
    if (popResult:IsErr()) {
        const _collectionError: EmptyCollection = popResult:UnwrapErr();
    }
    const loadResult: result<ConfigValue, ConfigError> = load("missing.toml");
    if (loadResult:IsErr()) {
        const _configError: ConfigError = loadResult:UnwrapErr();
    }
    const dateResult: result<DateTime, InvalidDateTime> = parseIso("bad");
    if (dateResult:IsErr()) {
        const _dateError: InvalidDateTime = dateResult:UnwrapErr();
    }
}
"""

        compileWat source |> ignore

    [<Fact>]
    let ``collections result calls are scalarized on hot paths`` () =
        let source =
            """
using package collections;
from collections import *;
export fn consume(stack: table<int>): int {
    const item: result<int, EmptyCollection> = popInt(stack);
    if (item:IsOk()) {
        return item:Unwrap();
    }
    return 0;
}
fn main() {
    const stack: table<int> = {1};
    const value: int = consume(stack);
}
"""

        let wat = compileWat source
        let consume = Regex.Match(wat, @"(?s)\(func \$f\d+_consume\b.*?\n  \)")
        Assert.True(consume.Success)
        Assert.False(Regex.IsMatch(consume.Value, @"call \$f\d+_popInt\b"))
        Assert.True(Regex.IsMatch(consume.Value, @"call \$f\d+__popIntValue\b"))
        Assert.Equal(0, Regex.Matches(consume.Value, @"call \$alloc\b").Count)

    let private complexResultSource =
        """
using package math;
from math import *;
using package text;
from text import *;
using package encoding;
from encoding import *;
using package config;
from config import *;
using package operating_system as os;
from os import *;
fn consumeAll(value: string): int {
    var total: int = 0;
    const fact: result<int, InvalidFactorial> = factorial(5);
    if (fact:IsOk()) { total += fact:Unwrap(); }
    const parts: result<table<string>, TextPatternError> = split(value, ",");
    if (parts:IsOk()) { total += parts:Unwrap().Length; }
    const replaced: result<string, TextPatternError> = replace(value, ",", ";");
    if (replaced:IsOk()) { total += replaced:Unwrap().Length; }
    const decoded: result<string, EncodingError> = hexDecode("59");
    if (decoded:IsOk()) { total += decoded:Unwrap().Length; }
    const cfg: ConfigValue = parseToml("n = 1\n");
    const number: result<int, ConfigError> = getInt(cfg, "n");
    if (number:IsOk()) { total += number:Unwrap(); }
    const iso: result<DateTime, InvalidDateTime> = parseIso("2024-02-29T12:00:00");
    if (iso:IsOk()) { total += iso:Unwrap().day; }
    return total;
}
fn main() {
    const value: int = consumeAll("a,b");
}
"""

    [<Fact>]
    let ``complex result wrappers are scalarized`` () =
        let wat = compileWat complexResultSource

        for name in [ "factorial"; "split"; "replace"; "hexDecode"; "getInt"; "parseIso" ] do
            Assert.False(Regex.IsMatch(wat, @"call \$f\d+_" + name + @"\b"), name)

        for name in
            [ "_splitValue"
              "_replaceValue"
              "_hexDecodeValue"
              "_configIntEntry"
              "_isoValue" ] do
            Assert.True(wat.Contains(name), name)

        Assert.False(Regex.IsMatch(wat, @"call \$f\d+__factorialValue\b"))

    [<Fact>]
    let ``complex result wrappers are scalarized under automatic ownership`` () =
        let wat = compileWat ("@AutomaticOwnershipManagement;\n" + complexResultSource)

        for name in [ "factorial"; "split"; "replace"; "hexDecode"; "getInt"; "parseIso" ] do
            Assert.False(Regex.IsMatch(wat, @"call \$f\d+_" + name + @"\b"), name)

        for name in
            [ "_splitValue"
              "_replaceValue"
              "_hexDecodeValue"
              "_configIntEntry"
              "_isoValue" ] do
            Assert.True(wat.Contains(name), name)

        Assert.False(Regex.IsMatch(wat, @"call \$f\d+__factorialValue\b"))

    [<Fact>]
    let ``cse keeps increments that target an operand local`` () =
        let local = { Index = 0; Type = ValType.I32 }

        let increment =
            [ LocalGet local
              WasmInstruction.Constant(WasmConstant.I32 1)
              Numeric(ValType.I32, NumericOp.Add)
              LocalSet local ]

        let function' =
            { Index = 0
              Name = "increment"
              Signature = { Parameters = []; Results = [] }
              Body = increment @ increment
              Locals = [ local ] }

        let optimized =
            WasmOptimizer.optimizeFunctionWithPhases [ "structured-cse" ] function'

        let adds =
            optimized.Function.Body
            |> List.filter (function
                | Numeric(_, NumericOp.Add) -> true
                | _ -> false)
            |> List.length

        Assert.Equal(2, adds)

    [<Fact>]
    let ``error propagation preserves scalarized package result locals`` () =
        let source =
            """
using package math;
from math import *;
fn run(flag: bool): result<int, InvalidFactorial> {
    const outcome: result<int, InvalidFactorial> = factorial(5);
    const value: int = outcome?;
    return ok(value + 1);
}
fn main() {
    const result: result<int, InvalidFactorial> = run(true);
    if (result:IsErr()) {
        const _: int = result:UnwrapErr().value;
    }
}
"""

        let wat = compileWat source
        Assert.False(Regex.IsMatch(wat, @"call \$f\d+_factorial\b"))
        Assert.False(Regex.IsMatch(wat, @"call \$f\d+__factorialValue\b"))

    [<Fact>]
    let ``error propagation runs defer blocks on early and normal exits`` () =
        let source =
            """
using package system;
from system import *;
error Failure { code: int; }
fn make(flag: bool): result<int, Failure> {
    if (flag) { return ok(4); }
    return err(Failure { code: 7 });
}
fn run(flag: bool): result<int, Failure> {
    defer { console:print("cleanup"); }
    const value: int = make(flag)?;
    return ok(value + 1);
}
fn main() {
    const result: result<int, Failure> = run(true);
    if (result:IsErr()) {
        const _: int = result:UnwrapErr().code;
    }
}
"""

        let wat = compileWat source
        let run = Regex.Match(wat, @"(?s)\(func \$f\d+_run\b.*?\n  \)")
        Assert.True(run.Success)
        Assert.Equal(2, Regex.Matches(run.Value, @"call \$h\d+\b").Count)
        Assert.True(Regex.Matches(run.Value, @"\breturn\b").Count >= 2)

    [<Fact>]
    let ``automatic ownership error propagation retains managed payloads`` () =
        let source =
            """
@AutomaticOwnershipManagement;
using package system;
from system import *;
error Failure { text: string; }
fn produce(flag: bool): result<string, Failure> {
    if (flag) { return ok("yes"); }
    return err(Failure { text: "no" });
}
fn run(flag: bool): result<string, Failure> {
    const value: string = produce(flag)?;
    return ok(value + "!");
}
fn main() {
    const result: result<string, Failure> = run(true);
    if (result:IsErr()) {
        const _: int = strings:byteLength(result:UnwrapErr().text);
    }
}
"""

        let wat = compileWat source
        let run = Regex.Match(wat, @"(?s)\(func \$f\d+_run\b.*?\n  \)")
        Assert.True(run.Success)
        Assert.True(run.Value.Contains("call $managed_retain"))
        Assert.True(run.Value.Contains("call $managed_release"))

    [<Fact>]
    let ``coalesce rejects typed result errors`` () =
        let source =
            """
using package math;
from math import *;
fn run(flag: bool): result<int, InvalidFactorial> {
    const outcome: result<int, InvalidFactorial> = factorial(5);
    const value: int = outcome ?? 0;
    return ok(value + 1);
}
fn main() {
    const result: result<int, InvalidFactorial> = run(true);
    if (result:IsErr()) {
        const _: int = result:UnwrapErr().value;
    }
}
"""

        match WasmCompiler.compile source with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E225")
        | Ok _ -> failwith "Expected E225 for result coalescing"

    [<Fact>]
    let ``orelse preserves scalarized package result locals`` () =
        let source =
            """
using package math;
from math import *;
using package system;
from system import *;
fn run(flag: bool): result<int, InvalidFactorial> {
    const outcome: result<int, InvalidFactorial> = factorial(5);
    const value: int = outcome orelse return err(InvalidFactorial { value: -1 });
    return ok(value + 1);
}
fn main() {
    const result: result<int, InvalidFactorial> = run(true);
    if (result:IsErr()) {
        const _: int = result:UnwrapErr().value;
    }
}
"""

        let wat = compileWat source
        Assert.False(Regex.IsMatch(wat, @"call \$f\d+_factorial\b"))
        Assert.False(Regex.IsMatch(wat, @"call \$f\d+__factorialValue\b"))

    [<Fact>]
    let ``orelse fallback runs defer blocks on early exit`` () =
        let source =
            """
using package system;
from system import *;
error Failure { code: int; }
fn make(flag: bool): result<int, Failure> {
    if (flag) { return ok(4); }
    return err(Failure { code: 7 });
}
fn run(flag: bool): result<int, Failure> {
    defer { console:print("cleanup"); }
    const value: int = make(flag) orelse {
        console:print("orelse");
        return err(Failure { code: 99 });
    };
    return ok(value + 1);
}
fn main() {
    const result: result<int, Failure> = run(true);
    if (result:IsErr()) {
        const _: int = result:UnwrapErr().code;
    }
}
"""

        let wat = compileWat source
        let run = Regex.Match(wat, @"(?s)\(func \$f\d+_run\b.*?\n  \)")
        Assert.True(run.Success)
        Assert.Equal(3, Regex.Matches(run.Value, @"call \$h\d+\b").Count)

    [<Fact>]
    let ``inclusive slices are scalarized without descriptor allocation`` () =
        let source =
            """
@AutomaticOwnershipManagement;
fn main() {
    const values: table<int> = {1, 2, 3};
    const part: slice<int> = values[0..=2];
    const open: slice<int> = values[..=1];
    const x: int = part:Get(0);
    const n: int = open.Length;
}
"""

        let wat = compileWat source
        let main = Regex.Match(wat, @"(?s)\(func \$f\d+_main\b.*?\n  \)")
        Assert.True(main.Success)
        Assert.Equal(1, Regex.Matches(main.Value, @"call \$managed_alloc\b").Count)

    [<Fact>]
    let ``range-for lowers to a structured loop without allocations`` () =
        let source =
            """
export fn sum(): int {
    var total: int = 0;
    for (i in 1..=5) { total += i; }
    return total;
}
export fn half(): int {
    var total: int = 0;
    for (i in 1..5) { total += i; }
    return total;
}
export fn maxBound(): int {
    var count: int = 0;
    for (i in 2147483646..=2147483647) { count += 1; }
    return count;
}
fn main() {
    const value: int = sum() + half() + maxBound();
}
"""

        let wat = compileWat source

        for name in [ "sum"; "half"; "maxBound" ] do
            let function' = Regex.Match(wat, @"(?s)\(func \$f\d+_" + name + @"\b.*?\n  \)")
            Assert.True(function'.Success, name)
            Assert.Contains("loop", function'.Value)
            Assert.Equal(0, Regex.Matches(function'.Value, @"call \$alloc\b").Count)
            Assert.Equal(0, Regex.Matches(function'.Value, @"call \$managed_alloc\b").Count)

    [<Fact>]
    let ``range-for supports labels and defer`` () =
        let source =
            """
using package system;
from system import *;
fn work(): int {
    var total: int = 0;
    #outer: for (i in 0..=10) {
        defer { console:print("cleanup"); }
        if (i == 2) { continue; }
        if (i == 5) { break #outer; }
        total += i;
    }
    return total;
}
fn main() {
    const value: int = work();
}
"""

        let wat = compileWat source
        let work = Regex.Match(wat, @"(?s)\(func \$f\d+_work\b.*?\n  \)")
        Assert.True(work.Success)
        Assert.Contains("loop", work.Value)
        Assert.True(Regex.IsMatch(work.Value, @"call \$h\d+\b"))
        Assert.Equal(0, Regex.Matches(work.Value, @"call \$alloc\b").Count)

    [<Fact>]
    let ``open-ended and full slices are scalarized without descriptors`` () =
        let source =
            """
@AutomaticOwnershipManagement;
fn main() {
    const values: table<int> = {1, 2, 3};
    const tail: slice<int> = values[1..];
    const head: slice<int> = values[..2];
    const all: slice<int> = values[..];
    const total: int = tail:Get(0) + head:Get(0) + all.Length;
}
"""

        let wat = compileWat source
        let main = Regex.Match(wat, @"(?s)\(func \$f\d+_main\b.*?\n  \)")
        Assert.True(main.Success)
        Assert.Equal(1, Regex.Matches(main.Value, @"call \$managed_alloc\b").Count)

    [<Fact>]
    let ``literal option and result constructors fold through new operators`` () =
        let source =
            """
@AutomaticOwnershipManagement;
unit Count = int;
error Failure { code: int; }
export fn choose(): int {
    const a: int = some(7) ?? 0;
    const b: int = none() ?? 8;
    const c: int = some(5) ?? 9;
    const d: int = some(3) orelse { return 99; };
    return a + b + c + d;
}
export fn pickr(): result<int, Failure> {
    const value: int = ok(5)?;
    return ok(value);
}
export fn unitOption(): int {
    const value: Count = Count(4);
    const maybe: option<Count> = some(value);
    if (maybe:IsSome()) {
        const unwrapped: Count = maybe:Unwrap();
        return int(unwrapped);
    }
    return 0;
}
fn main() {}
"""

        let wat = compileWat source
        let choose = Regex.Match(wat, @"(?s)\(func \$f\d+_choose\b.*?\n  \)")
        Assert.True(choose.Success)
        Assert.DoesNotContain("managed_alloc", choose.Value)
        Assert.DoesNotContain("loop", choose.Value)

        let pickr = Regex.Match(wat, @"(?s)\(func \$f\d+_pickr\b.*?\n  \)")
        Assert.True(pickr.Success)
        Assert.DoesNotContain("loop", pickr.Value)
        Assert.Equal(1, Regex.Matches(pickr.Value, @"call \$managed_alloc\b").Count)

        let unitOption = Regex.Match(wat, @"(?s)\(func \$f\d+_unitOption\b.*?\n  \)")
        Assert.True(unitOption.Success)
        Assert.DoesNotContain("managed_alloc", unitOption.Value)

    [<Fact>]
    let ``exhaustive variant switch loads the tag once and omits the final comparison`` () =
        let source =
            """
variant V { A { x: int; }, B { y: int; } }
export fn pickv(v: V): int {
    switch (v) {
        |> A => { return v.x; }
        |> B => { return v.y; }
    }
    return 0;
}
fn main() {}
"""

        let wat = compileWat source
        let pickv = Regex.Match(wat, @"(?s)\(func \$f\d+_pickv\b.*?\n  \)")
        Assert.True(pickv.Success)
        Assert.Equal(1, Regex.Matches(pickv.Value, @"i32\.load offset=0\b").Count)
        Assert.Equal(1, Regex.Matches(pickv.Value, @"\bif\b").Count)

    [<Fact>]
    let ``empty defer is elided`` () =
        let withDefer =
            """
using package system;
from system import *;
fn main() {
    console:print("body");
    defer { }
}
"""

        let withoutDefer =
            """
using package system;
from system import *;
fn main() {
    console:print("body");
}
"""

        Assert.Equal(normalizedWat (compileWat withoutDefer), normalizedWat (compileWat withDefer))

    [<Fact>]
    let ``bitwise operators and shifts lower to wasm integer instructions`` () =
        let source =
            """
export fn bits(a: int, b: int): int {
    return (a & b) | (a ^ b) | (a << 1) | (a >> 2) | (a >>> 3) | ~a;
}
export fn assign(a: int, b: int): int {
    var x: int = a;
    x &= b;
    x |= a;
    x ^= b;
    x <<= 1;
    x >>= 2;
    x >>>= 4;
    return x;
}
fn main() {}
"""

        let wat = compileWat source

        for name in [ "bits"; "assign" ] do
            let function' = Regex.Match(wat, @"(?s)\(func \$f\d+_" + name + @"\b.*?\n  \)")
            Assert.True(function'.Success, name)

            for opcode in
                [ "i32.and"
                  "i32.or"
                  "i32.xor"
                  "call $checked_shl"
                  "call $checked_shr_s"
                  "call $checked_shr_u" ] do
                Assert.Contains(opcode, function'.Value)

    [<Fact>]
    let ``within ranges lower to direct comparisons without allocation`` () =
        let source =
            """
export fn inRange(x: int): bool { return x within 1..10; }
export fn notInRange(x: uint): bool { return x !within uint(1)..=uint(10); }
fn main() {}
"""

        let wat = (compileWat source).Replace("\r\n", "\n")

        let inside = Regex.Match(wat, @"(?s)\(func \$f\d+_inRange\b.*?\n  \)")
        Assert.True(inside.Success)
        Assert.DoesNotContain("managed_alloc", inside.Value)
        Assert.Contains("i32.ge_s", inside.Value)
        Assert.Contains("i32.lt_s", inside.Value)

        let outside = Regex.Match(wat, @"(?s)\(func \$f\d+_notInRange\b.*?\n  \)")
        Assert.True(outside.Success)
        Assert.DoesNotContain("managed_alloc", outside.Value)
        Assert.Contains("i32.ge_u", outside.Value)
        Assert.Contains("i32.le_u", outside.Value)
        Assert.Contains("i32.eqz", outside.Value)

    [<Fact>]
    let ``wrapping and saturating arithmetic lower to raw and clamped wasm sequences`` () =
        let source =
            """
export fn wrapAdd(a: int, b: int): int { return a +% b; }
export fn satAdd(a: int, b: int): int { return a +| b; }
export fn satMulU(a: uint, b: uint): uint { return a *| b; }
fn main() {}
"""

        let wat = (compileWat source).Replace("\r\n", "\n")

        let wrapAdd = Regex.Match(wat, @"(?s)\(func \$f\d+_wrapAdd\b.*?\n  \)")
        Assert.True(wrapAdd.Success)
        Assert.Contains("i32.add", wrapAdd.Value)
        Assert.DoesNotContain("checked_add", wrapAdd.Value)

        Assert.Contains("call $saturating_add_s", wat)
        Assert.Contains("call $saturating_mul_u", wat)
        Assert.Contains("i64.extend_i32_s", wat)
        Assert.Contains("i64.extend_i32_u", wat)
        Assert.Contains("i64.gt_u", wat)
        Assert.Contains("select", wat)
        Assert.Contains("i32.wrap_i64", wat)

    [<Fact>]
    let ``uint operations lower to unsigned wasm instructions`` () =
        let source =
            """
export fn unsignedOps(a: uint, b: uint): uint {
    var x: uint = a + b;
    x = x - b;
    x = x * b;
    x = x / uint(2);
    x = x % uint(2);
    x = x & b;
    x = x | b;
    x = x ^ b;
    x = x << uint(1);
    x = x >> uint(1);
    x = x >>> uint(1);
    return x;
}
export fn unsignedCompare(a: uint, b: uint): bool {
    return a < b;
}
fn main() {}
"""

        let wat = compileWat source

        let operations = Regex.Match(wat, @"(?s)\(func \$f\d+_unsignedOps\b.*?\n  \)")

        Assert.True(operations.Success)

        for opcode in
            [ "call $checked_uint_add"
              "call $checked_uint_sub"
              "call $checked_uint_mul"
              "i32.div_u"
              "i32.rem_u"
              "i32.and"
              "i32.or"
              "i32.xor"
              "call $checked_shl"
              "call $checked_shr_u" ] do
            Assert.Contains(opcode, operations.Value)

        Assert.DoesNotContain("i32.shr_s", operations.Value)

        let comparison = Regex.Match(wat, @"(?s)\(func \$f\d+_unsignedCompare\b.*?\n  \)")

        Assert.True(comparison.Success)
        Assert.Contains("i32.lt_u", comparison.Value)

    [<Fact>]
    let ``float and unit compound assignments use their base machine operations`` () =
        let source =
            """
unit Count = int;
unit Meter = float;
export fn floats(a: float): float {
    var x: float = a;
    x += 1.0;
    x -= 0.5;
    x *= 2.0;
    x /= 4.0;
    return x;
}
export fn meters(a: Meter): Meter {
    var x: Meter = a;
    x += Meter(1.0);
    x -= Meter(0.5);
    return x;
}
export fn counts(a: Count): Count {
    var x: Count = a;
    x += Count(1);
    x -= Count(1);
    return x;
}
fn main() {}
"""

        let wat = compileWat source
        let floats = Regex.Match(wat, @"(?s)\(func \$f\d+_floats\b.*?\n  \)")
        Assert.True(floats.Success)

        for opcode in [ "f32.add"; "f32.sub"; "f32.mul"; "f32.div" ] do
            Assert.Contains(opcode, floats.Value)

        let meters = Regex.Match(wat, @"(?s)\(func \$f\d+_meters\b.*?\n  \)")
        Assert.True(meters.Success)
        Assert.Contains("f32.add", meters.Value)
        Assert.Contains("f32.sub", meters.Value)

        let counts = Regex.Match(wat, @"(?s)\(func \$f\d+_counts\b.*?\n  \)")
        Assert.True(counts.Success)
        Assert.Contains("i32.add", counts.Value)
        Assert.Contains("i32.sub", counts.Value)
        Assert.Contains("unreachable", counts.Value)

    [<Fact>]
    let ``functions with orelse-return fallbacks are inlined`` () =
        let source =
            """
@AutomaticOwnershipManagement;
error Failure { code: int; }
fn make(flag: bool): result<int, Failure> {
    if (flag) { return ok(4); }
    return err(Failure { code: 7 });
}
fn choose(flag: bool): result<int, Failure> {
    const value: int = make(flag) orelse return err(Failure { code: 99 });
    return ok(value);
}
fn main() {
    const a: result<int, Failure> = choose(true);
    const b: result<int, Failure> = choose(false);
}
"""

        let wat = compileWat source
        Assert.False(Regex.IsMatch(wat, @"call \$f\d+_choose\b"))

    [<Fact>]
    let ``optional chaining avoids intermediate option allocations`` () =
        let source =
            """
@AutomaticOwnershipManagement;
record Address { city: string; }
record User { address: option<Address>; }
export fn city(user: option<User>): int {
    return (user.?address.?city ?? "x").Length;
}
export fn cityLocal(user: option<User>): int {
    const city: option<string> = user.?address.?city;
    return (city ?? "x").Length;
}
export fn addressOnly(user: option<User>): option<Address> {
    return user.?address;
}
fn main() {}
"""

        let wat = compileWat source

        for name in [ "city"; "cityLocal" ] do
            let function' = Regex.Match(wat, @"(?s)\(func \$f\d+_" + name + @"\b.*?\n  \)")
            Assert.True(function'.Success, name)
            Assert.Equal(0, Regex.Matches(function'.Value, @"call \$managed_alloc\b").Count)

        let addressOnly = Regex.Match(wat, @"(?s)\(func \$f\d+_addressOnly\b.*?\n  \)")
        Assert.True(addressOnly.Success)
        Assert.Equal(1, Regex.Matches(addressOnly.Value, @"call \$managed_alloc\b").Count)

    [<Fact>]
    let ``functions containing error propagation are inlined`` () =
        let source =
            """
error Failure { code: int; }
fn first(flag: bool): result<int, Failure> {
    if (flag) { return ok(4); }
    return err(Failure { code: 7 });
}
fn choose(flag: bool): result<int, Failure> {
    return ok(if (flag) first(true)? else first(false)?);
}
fn both(flag: bool): result<bool, Failure> {
    return ok(first(true)? > 0 && first(flag)? > 0);
}
fn inner(flag: bool): result<int, Failure> {
    return ok(first(flag)?);
}
fn outer(flag: bool): result<int, Failure> {
    return ok(inner(flag)?);
}
fn main() {
    const a: result<int, Failure> = choose(true);
    if (a:IsErr()) { const _: int = a:UnwrapErr().code; }
    const b: result<bool, Failure> = both(false);
    if (b:IsErr()) { const _: int = b:UnwrapErr().code; }
    const c: result<int, Failure> = outer(true);
    if (c:IsErr()) { const _: int = c:UnwrapErr().code; }
}
"""

        let wat = compileWat source

        for name in [ "choose"; "both"; "inner"; "outer" ] do
            Assert.False(Regex.IsMatch(wat, @"\(func \$f\d+_" + name + @"\b"), name)
            Assert.False(Regex.IsMatch(wat, @"call \$f\d+_" + name + @"\b"), name)

    [<Fact>]
    let ``unchecked tables omits bounds traps`` () =
        let source = "export fn read(t: table<int>): int { return t:Get(0); } fn main() {}"

        let functionWat wat =
            let matched = Regex.Match(wat, @"(?s)\(func \$f\d+_read\b.*?\n  \)")
            Assert.True(matched.Success)
            matched.Value

        Assert.Contains("i32.ge_u", functionWat (compileWat source))
        Assert.DoesNotContain("i32.ge_u", functionWat (compileWat ("@UncheckedTables;\n" + source)))

    [<Fact>]
    let ``branch guards prove scalarized slice bounds`` () =
        let source =
            """
export fn check(i: int): int {
    const values: table<int> = {1, 2, 3};
    const part: slice<int> = values[0..3];
    if (i >= 0 && i < part.Length) {
        return part:Get(i);
    }
    return 0;
}
fn main() {}
"""

        let wat = compileWat source
        let matched = Regex.Match(wat, @"(?s)\(func \$f\d+_check\b.*?\n  \)")
        Assert.True(matched.Success)
        Assert.DoesNotContain("i32.ge_u", matched.Value)

    [<Fact>]
    let ``branch guards keep generation checks for unstable slice sources`` () =
        let source =
            """
export fn read(t: table<int>, s: slice<int>, i: int): int {
    if (i >= 0 && i < s.Length) {
        return s:Get(i);
    }
    return 0;
}
fn main() {}
"""

        let wat = compileWat source
        let matched = Regex.Match(wat, @"(?s)\(func \$f\d+_read\b.*?\n  \)")
        Assert.True(matched.Success)
        Assert.DoesNotContain("i32.ge_u", matched.Value)
        Assert.Contains("i32.ne", matched.Value)

    [<Fact>]
    let ``string literal plus intToString uses fused runtime helper`` () =
        let wat =
            compileWat
                """using package system; from system import *; fn main() { console:print("k" + convert:intToString(7)); }"""

        Assert.Contains("call $builtin_concat_int", wat)

    [<Fact>]
    let ``map and set constructors accept capacity hints`` () =
        let wat =
            compileWat
                """using package system; from system import *; fn main() { const m: map<string, int> = map:new(64); const s: set<int> = set:new(64); }"""

        Assert.True(Regex.Matches(wat, @"call \$builtin_map_create_capacity").Count >= 2)
