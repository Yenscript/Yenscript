namespace Yenscript.Core.Tests

open Xunit
open Yenscript.Core

module LimitTests =
    let private compile source = WasmCompiler.compile source

    let private expectCode code source =
        match compile source with
        | Error [ d ] -> Assert.Equal(code, d.Code)
        | Error diagnostics -> failwithf "Expected one %s diagnostic, got %A" code diagnostics
        | Ok _ -> failwith "Expected compilation to fail"

    [<Theory>]
    [<InlineData(300)>]
    [<InlineData(2000)>]
    let ``deeply nested parentheses are rejected without crashing`` depth =
        let source =
            "fn main() { const x: int = "
            + String.replicate depth "("
            + "1"
            + String.replicate depth ")"
            + "; }"

        expectCode "E020" source

    [<Theory>]
    [<InlineData(300)>]
    [<InlineData(2000)>]
    let ``deeply nested statements are rejected without crashing`` depth =
        let source =
            "fn main() { "
            + String.replicate depth "if (true) { "
            + "const x: int = 1;"
            + String.replicate depth "} "
            + "}"

        expectCode "E020" source

    [<Theory>]
    [<InlineData(300)>]
    [<InlineData(2000)>]
    let ``deeply nested table types are rejected without crashing`` depth =
        let source =
            "fn main() { var x: "
            + String.replicate depth "table<"
            + "int"
            + String.replicate depth ">"
            + "; }"

        expectCode "E020" source

    [<Fact>]
    let ``long operator chains are rejected by the lowering guard`` () =
        let source = "fn main() { const x: int = 1" + String.replicate 5000 " + 1" + "; }"
        expectCode "E206" source

    [<Fact>]
    let ``deep operator chains are rejected before generic rewriting`` () =
        let source =
            "using package math; from math import *; fn main() { const x: int = 1"
            + String.replicate 5000 " + 1"
            + "; }"

        expectCode "E206" source

    [<Fact>]
    let ``oversized sources are rejected before parsing`` () =
        // 4 MiB of trailing whitespace exceeds the source-size limit.
        let source = "fn main() {}" + String.replicate (4 * 1024 * 1024) " "
        expectCode "E206" source

    [<Fact>]
    let ``nesting below the limit still compiles`` () =
        let source =
            "fn main() { const x: int = "
            + String.replicate 100 "("
            + "1"
            + String.replicate 100 ")"
            + "; }"

        match compile source with
        | Ok _ -> ()
        | Error diagnostics -> failwithf "%A" diagnostics

    [<Fact>]
    let ``parser state is isolated between compilations`` () =
        let deep =
            "fn main() { const x: int = "
            + String.replicate 2000 "("
            + "1"
            + String.replicate 2000 ")"
            + "; }"

        expectCode "E020" deep

        match compile "fn main() {}" with
        | Ok _ -> ()
        | Error diagnostics -> failwithf "%A" diagnostics
