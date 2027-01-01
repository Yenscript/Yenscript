namespace Yenscript.Core.Tests

open System.Threading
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

    [<Fact>]
    let ``host source budget is enforced and can be raised`` () =
        let source = "fn main() {}" + String.replicate 64 " "

        let small =
            { CompileBudgets.Default with
                MaxSourceBytes = 16 }

        let large =
            { CompileBudgets.Default with
                MaxSourceBytes = 4096 }

        match WasmCompiler.compileWithBudgets small source with
        | Error [ diagnostic ] ->
            Assert.Equal("E206", diagnostic.Code)
            Assert.Contains("limit of 16", diagnostic.Message)
        | Error diagnostics -> failwithf "Expected one diagnostic, got %A" diagnostics
        | Ok _ -> failwith "Expected the source budget to reject the input"

        match WasmCompiler.compileWithBudgets large source with
        | Ok _ -> ()
        | Error diagnostics -> failwithf "%A" diagnostics

    [<Fact>]
    let ``host package budget is enforced`` () =
        let package = "package p; version \"1.0.0\"; fn value(): int { return 1; }"

        let source =
            "using package p; from p import value; fn main() { const x: int = value(); }"

        let budgets =
            { CompileBudgets.Default with
                MaxPackageBytes = 16 }

        match
            WasmCompiler.compileWithPackageIdentitiesAndModulesProgressWithWarningsAndDebug
                budgets
                (Map.ofList [ "p", package ])
                Map.empty
                Map.empty
                source
                ignore
        with
        | Error [ diagnostic ] ->
            Assert.Equal("E206", diagnostic.Code)
            Assert.Contains("limit of 16", diagnostic.Message)
        | Error diagnostics -> failwithf "Expected one diagnostic, got %A" diagnostics
        | Ok _ -> failwith "Expected the package budget to reject the input"

    [<Fact>]
    let ``host generic-specialization budget is enforced`` () =
        let source =
            "fn identity<T>(value: T): T { return value; } fn main() { const a: int = identity::<int>(1); const b: string = identity::<string>(\"x\"); }"

        let budgets =
            { CompileBudgets.Default with
                MaxGenericSpecializations = 1 }

        match WasmCompiler.compileWithBudgets budgets source with
        | Error [ diagnostic ] ->
            Assert.Equal("E206", diagnostic.Code)
            Assert.Contains("limit of 1", diagnostic.Message)
        | Error diagnostics -> failwithf "Expected one diagnostic, got %A" diagnostics
        | Ok _ -> failwith "Expected the generic budget to reject the input"

    [<Fact>]
    let ``pre-cancelled host token aborts the frontend`` () =
        use cancellation = new CancellationTokenSource()
        cancellation.Cancel()
        let budgets = CompileBudgets.Default.WithCancellation(cancellation.Token)

        Assert.Throws<System.OperationCanceledException>(fun () ->
            WasmCompiler.compileWithBudgets budgets "fn main() {}" |> ignore)

    [<Fact>]
    let ``cancellation during a reported stage aborts lowering`` () =
        use cancellation = new CancellationTokenSource()
        let budgets = CompileBudgets.Default.WithCancellation(cancellation.Token)

        Assert.Throws<System.OperationCanceledException>(fun () ->
            WasmCompiler.compileWithPackageIdentitiesAndModulesProgressWithWarningsAndDebug
                budgets
                Map.empty
                Map.empty
                Map.empty
                "fn main() {}"
                (fun stage ->
                    if stage = "lower" then
                        cancellation.Cancel())
            |> ignore)
