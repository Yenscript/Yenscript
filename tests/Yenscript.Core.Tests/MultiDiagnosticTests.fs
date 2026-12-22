namespace Yenscript.Core.Tests

open Xunit
open Yenscript.Core

/// Independent errors are reported together; a failure in one function must not
/// hide diagnostics from the others.
module MultiDiagnosticTests =
    let private codes (result: Result<WasmModule, Diagnostic list>) =
        match result with
        | Error diagnostics -> diagnostics |> List.map (fun diagnostic -> diagnostic.Code)
        | Ok _ -> failwith "Expected compilation to fail"

    [<Fact>]
    let ``body errors from several functions are all reported`` () =
        let source =
            "fn first() { const x: int = true; } fn second() { const y: bool = 1; } fn main() {}"

        Assert.Equal<string list>([ "E105"; "E105" ], WasmCompiler.lower source |> codes)

    [<Fact>]
    let ``all duplicate variables in a block are reported`` () =
        let source = "fn main() { var a: int; var a: bool; var b: int; var b: bool; }"

        Assert.Equal<string list>([ "E112"; "E112" ], WasmCompiler.lower source |> codes)

    [<Fact>]
    let ``all invalid parameter types in function signatures are reported`` () =
        let source = "fn first(x: table<void>) {} fn second(y: table<void>) {} fn main() {}"
        Assert.Equal<string list>([ "E104"; "E104" ], WasmCompiler.lower source |> codes)

    [<Fact>]
    let ``host signature errors are accumulated`` () =
        let package =
            """package bad;
version "1.0.0";
native function first(x: void): int @host "h" "first";
native function second(y: void): int @host "h" "second";
"""

        let source = "using package \"bad.ysp\" as b; fn main() {}"

        let result =
            WasmCompiler.lowerWithPackages (Map.ofList [ "bad.ysp", package ]) source

        Assert.Equal<string list>([ "E104"; "E104" ], codes result)

    [<Fact>]
    let ``a single independent error still yields one diagnostic`` () =
        let source = "fn first() { const x: int = true; } fn main() {}"
        Assert.Equal<string list>([ "E105" ], WasmCompiler.lower source |> codes)

    [<Fact>]
    let ``multiple errors inside one function body are all reported`` () =
        let source =
            "fn main() { const first: int = true; const second: bool = 1; const third: string = 2; }"

        Assert.Equal<string list>([ "E105"; "E105"; "E105" ], WasmCompiler.lower source |> codes)
