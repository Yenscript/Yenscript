namespace Yenscript.Core.Tests

open Xunit
open Yenscript.Core

/// Pins diagnostic text, not only codes: type formatting is part of the
/// compiler's observable behaviour and must not drift silently.
module DiagnosticsTests =
    let private objectsPackage =
        """package objects;
version "1.0.0";
native enum Mode { First; Second; }
native type Counter {
    property Value: int @get "host" "counter_get" @set "host" "counter_set";
    method Add(amount: int): int @host "host" "counter_add";
}
native function create(): Counter @host "host" "counter_create";
"""

    let private packages = Map.ofList [ "objects.ysp", objectsPackage ]

    let private expectDiagnostic (packageSources: Map<string, string>) source code message =
        match WasmCompiler.compileWithPackages packageSources source with
        | Error [ diagnostic ] ->
            Assert.Equal(code, diagnostic.Code)
            Assert.Equal(message, diagnostic.Message)
        | Error diagnostics -> failwithf "Expected one %s diagnostic, got %A" code diagnostics
        | Ok _ -> failwith "Expected compilation to fail"

    [<Theory>]
    [<InlineData("fn main() { const x: int = true; }", "E105", "Expected int, got bool")>]
    [<InlineData("fn main() { const s: string = 1; }", "E105", "Expected string, got int")>]
    [<InlineData("fn main() { const x: int = -(true); }", "E105", "Expected int or float, got bool")>]
    [<InlineData("fn f(x: int) {} fn main() { f(true); }", "E105", "Expected int, got bool")>]
    [<InlineData("fn main() { const a: table<int> = {1,true}; }", "E107", "Table elements must have compatible types")>]
    [<InlineData("fn main() { var a: table<void>; }", "E104", "table<void> is invalid")>]
    [<InlineData("fn main() { const a: table<int> = {1}; a:Set(0,true); }",
                 "E105",
                 "Use table:Get(int) or table:Set(int, element)")>]
    let ``primitive and table diagnostics keep their exact text`` source code message =
        expectDiagnostic Map.empty source code message

    [<Fact>]
    let ``native type names are fully qualified in diagnostics`` () =
        let source =
            "using package \"objects.ysp\" as o; from o import *; fn main() { const c: Counter = 1; }"

        expectDiagnostic packages source "E105" "Expected native:objects.Counter, got int"

    [<Fact>]
    let ``enum type names are fully qualified in diagnostics`` () =
        let source =
            "using package \"objects.ysp\" as o; from o import *; fn main() { const m: Mode = 1; }"

        expectDiagnostic packages source "E105" "Expected enum:objects.Mode, got int"

    [<Fact>]
    let ``nesting diagnostics keep their exact text`` () =
        let source =
            "fn main() { const x: int = "
            + String.replicate 300 "("
            + "1"
            + String.replicate 300 ")"
            + "; }"

        expectDiagnostic Map.empty source "E020" "Nesting depth exceeds the supported limit of 256"

    [<Theory>]
    [<InlineData("fn main() { break; }", "break is only valid inside a loop")>]
    [<InlineData("fn main() { continue; }", "continue is only valid inside a loop")>]
    let ``loop control diagnostics keep their exact text`` source message =
        expectDiagnostic Map.empty source "E208" message

    [<Fact>]
    let ``bare return in a non-void function is rejected`` () =
        expectDiagnostic
            Map.empty
            "fn f(): int { return; } fn main() {}"
            "E113"
            "A non-void function must return a value"

    [<Fact>]
    let ``compound assignment works on native properties`` () =
        let source =
            "using package \"objects.ysp\" as o; from o import *; fn main() { const c: Counter = create(); c.Value += 2; c.Value++; }"

        match WasmCompiler.compileWithPackages packages source with
        | Ok _ -> ()
        | Error diagnostics -> failwithf "%A" diagnostics

    [<Theory>]
    [<InlineData("fn main() { const x: float = 1; }", "E105", "Expected float, got int")>]
    [<InlineData("fn main() { const x: int = 1.5; }", "E105", "Expected int, got float")>]
    [<InlineData("fn main() { const x: float = 1.0 % 2.0; }", "E105", "Remainder requires int operands")>]
    [<InlineData("fn main() { const x: float = -true; }", "E105", "Expected int or float, got bool")>]
    let ``float diagnostics keep their exact text`` source code message =
        expectDiagnostic Map.empty source code message
