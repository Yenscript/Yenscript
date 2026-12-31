namespace Yenscript.Core.Tests

open Xunit
open Yenscript.Core

module StateTests =
    let private compileOk source =
        match WasmCompiler.compile source with
        | Ok wat -> wat
        | Error diagnostics -> failwithf "%A" diagnostics

    let private expectCode code source =
        match WasmCompiler.compile source with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = code)
        | Ok _ -> failwith ("expected " + code)

    let private expectParseCode code source =
        match Parser.parse source with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = code)
        | Ok _ -> failwith ("expected " + code)

    [<Fact>]
    let ``state declarations parse for scalar types`` () =
        let source =
            """
const BASE: int = 4;
state count: int = BASE + 1;
state total: uint = uint(4);
state ready: bool = true;
state ratio: float = 1.5;
fn main() { }
"""

        Assert.True(Parser.parse source |> Result.isOk)

    [<Theory>]
    [<InlineData("fn main() { state count: int = 0; }")>]
    [<InlineData("fn main() { const state: int = 0; }")>]
    [<InlineData("export state count: int = 0; fn main() { }")>]
    let ``state is a reserved top-level keyword`` source = expectParseCode "E020" source

    [<Fact>]
    let ``scalar state declarations emit mutable globals with constant initializers`` () =
        let wat =
            compileOk
                """
state count: int = BASE + 1;
state total: uint = uint(2) * uint(3);
state ready: bool = true;
state ratio: float = 1.5 + 0.25;
const BASE: int = 4;

fn update(): int {
    count = count + 1;
    total = total + uint(1);
    ready = !ready;
    ratio = ratio + 0.5;
    return count;
}

fn main() {
    update();
}
"""

        Assert.Contains("(global $ystate0 (mut i32) (i32.const 5))", wat)
        Assert.Contains("(global $ystate1 (mut i32) (i32.const 6))", wat)
        Assert.Contains("(global $ystate2 (mut i32) (i32.const 1))", wat)
        Assert.Contains("(global $ystate3 (mut f32) (f32.const 1.75))", wat)
        Assert.Contains("global.get $ystate0", wat)
        Assert.Contains("global.set $ystate0", wat)
        Assert.Contains("global.set $ystate3", wat)

    [<Fact>]
    let ``state rejects managed and non-scalar types`` () =
        let source =
            """record R { x: int; } state text: string = "x"; state values: table<int> = {}; state r: R = R { x: 1 }; state value: option<int> = some(1); state outcome: result<int, int> = ok(1); state keyed: map<int, int> = 0; state unique: set<int> = 0; fn main() { }"""

        match WasmCompiler.compile source with
        | Error diagnostics ->
            let unsupported =
                diagnostics
                |> List.filter (fun diagnostic ->
                    diagnostic.Code = "E105"
                    && diagnostic.Message.Contains "Module state supports only")

            Assert.Equal(7, unsupported.Length)
        | Ok _ -> failwith "expected all non-scalar state declarations to be rejected"

    [<Fact>]
    let ``state initializers must be compatible compile-time scalars`` () =
        let source =
            """fn value(): int { return 1; } state computed: int = value(); state ratio: float = 1; state total: uint = 1; state ready: bool = 1; fn main() { }"""

        match WasmCompiler.compile source with
        | Error diagnostics ->
            let initializerErrors =
                diagnostics
                |> List.filter (fun diagnostic ->
                    diagnostic.Code = "E105"
                    && diagnostic.Message.Contains "Module state initializer")

            Assert.Single(initializerErrors) |> ignore
            Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Message.Contains "Expected float, got int")
            Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Message.Contains "Expected uint, got int")
            Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Message.Contains "Expected bool, got int")
        | Ok _ -> failwith "expected invalid state initializers to be rejected"

    [<Fact>]
    let ``state names share the top-level namespace`` () =
        expectCode "E112" "state x: int = 0; state x: int = 1; fn main() { }"
        expectCode "E112" "state x: int = 0; fn x() { } fn main() { }"
        expectCode "E112" "state x: int = 0; const x: int = 1; fn main() { }"
        expectCode "E213" "state счёт: int = 0; fn main() { }"

    [<Fact>]
    let ``state supports only direct assignment`` () =
        expectCode "E105" "state count: int = 0; fn main() { count += 1; }"
        expectCode "E105" "state count: int = 0; fn main() { count++; }"
        expectCode "E105" "state count: int = 0; fn main() { count = false; }"
        compileOk "state count: int = 0; fn main() { count = count + 1; }" |> ignore

    [<Fact>]
    let ``state is private to its module`` () =
        let modules =
            Map.ofList
                [ "state_module.ys", "state count: int = 0; export fn next(): int { count = count + 1; return count; }" ]

        for importSource in [ "from m import *;"; "from m import count;" ] do
            match
                WasmCompiler.compileWithPackagesAndModules
                    Map.empty
                    modules
                    ("using module \"state_module.ys\" as m; "
                     + importSource
                     + " fn main() { const x: int = count; }")
            with
            | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E100")
            | Ok _ -> failwith "expected module state to be inaccessible"

        match WasmPackages.parse "package p; version \"1\"; state count: int = 0;" with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E210")
        | Ok _ -> failwith "expected package state to be rejected"

    [<Fact>]
    let ``state-bearing module functions stay separate and keep their own globals`` () =
        let modules =
            Map.ofList
                [ "state_module.ys", "state count: int = 0; export fn next(): int { count = count + 1; return count; }" ]

        let ir =
            WasmCompiler.lowerWithPackagesAndModules
                Map.empty
                modules
                ("using module \"state_module.ys\" as m; from m import next; state count: int = 10; "
                 + "fn main() { const value: int = next() + count; }")
            |> TestHelpers.unwrap

        Assert.Equal(2, ir.Globals.Length)
        Assert.Equal(2, ir.Functions.Length)

        Assert.Equal(
            2,
            ir.Globals
            |> List.map (fun stateGlobal -> stateGlobal.Index)
            |> List.distinct
            |> List.length
        )
