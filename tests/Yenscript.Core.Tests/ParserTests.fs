namespace Yenscript.Core.Tests

open Xunit
open FsCheck.Xunit
open Yenscript.Core

module ParserTests =
    [<Theory>]
    [<InlineData("using package system; from system import *; fn main() {}")>]
    [<InlineData("using package \"../packages/host.ysp\" as h; fn main() { h:run(); }")>]
    [<InlineData("using package (\"C:/packages/host.ysp\") as h; fn main() {}")>]
    [<InlineData("fn twice(x: int): int { return x * 2; } fn main() { const x: int = twice(3); }")>]
    [<InlineData("fn main() { if (true) { var x: int; } else {} while (false) {} for (var i: int=0; i<3; i=i+1) {} }")>]
    [<InlineData("fn main() { const a: table<table<int>> = {{1}, {2}}; const x: string = \"hello\\n\"; }")>]
    let ``language syntax parses`` source =
        Assert.True(Parser.parse source |> Result.isOk)

    [<Theory>]
    [<InlineData("export fn add(a: int, b: int): int { return a + b; } fn main() {}")>]
    [<InlineData("export fn main() {}")>]
    let ``exported functions parse`` source =
        Assert.True(Parser.parse source |> Result.isOk)

    [<Theory>]
    [<InlineData("fn main() { const export: int = 1; }")>]
    let ``export is a reserved keyword`` source =
        match Parser.parse source with
        | Error [ d ] -> Assert.Equal("E020", d.Code)
        | _ -> failwith "Expected a syntax error"

    [<Theory>]
    [<InlineData("fn main() { var i: int = 0; while (true) { i++; if (i > 2) { break; } continue; } }")>]
    [<InlineData("fn main() { var i: int = 0; ++i; --i; i += 2; i -= 1; i *= 3; i /= 2; i %= 4; }")>]
    [<InlineData("fn main() { var x: int = 1; if (x == 1) { x = 2; } else if (x == 2) { x = 3; } else { x = 4; } }")>]
    [<InlineData("fn f() { return; } fn main() {}")>]
    let ``M1.3 control flow syntax parses`` source =
        Assert.True(Parser.parse source |> Result.isOk)

    [<Theory>]
    [<InlineData("fn main() { break }")>]
    [<InlineData("fn main() { const break: int = 1; }")>]
    [<InlineData("fn main() { var x: int = 1; x++ + 2; }")>]
    let ``invalid M1.3 syntax reports a diagnostic`` source =
        match Parser.parse source with
        | Error [ d ] -> Assert.Equal("E020", d.Code)
        | _ -> failwith "Expected a syntax error"

    [<Theory>]
    [<InlineData("fn main() { var x = 1; }")>]
    [<InlineData("fn main() { const x: int = 1 }")>]
    [<InlineData("from system import ;")>]
    [<InlineData("fn main() { while true {} }")>]
    [<InlineData("fn main() { const x: table<int> = {1,}; }")>]
    [<InlineData("/* unclosed")>]
    let ``invalid source reports syntax position`` source =
        match Parser.parse source with
        | Error [ d ] ->
            Assert.Equal("E020", d.Code)
            Assert.True(d.Position.Line > 0)
        | _ -> failwith "Expected syntax error"

    [<Fact>]
    let ``missing semicolon points to the end of the previous token`` () =
        let source =
            "fn main() {\n    const x: int = 1 // comment\n    const y: int = 2;\n}"

        match Parser.parse source with
        | Error [ diagnostic ] ->
            Assert.Equal("E020", diagnostic.Code)
            Assert.Equal(2, diagnostic.Position.Line)
            Assert.Equal(21, diagnostic.Position.Column)
        | _ -> failwith "Expected a syntax error"

    [<Fact>]
    let ``operators inside comments are ignored`` () =
        let source = "fn main() {\n    // 1 / 0\n    /* 1 / 0 */\n}"

        Assert.True(Parser.parse source |> Result.isOk)

    [<Property(MaxTest = 100)>]
    let ``integer literals retain exact values`` (n: int) =
        match Parser.parse (sprintf "var x: int = %d;" n) with
        | Ok { Members = [ Statement { Kind = Variable(_, _, Some { Kind = Integer actual }) } ] } -> actual = n
        | _ -> false

    [<Theory>]
    [<InlineData("fn main() { const x: float = 1.5; const y: float = 2e-3; const z: float = -2.5; }")>]
    [<InlineData("export fn twice(value: float): float { return value * 2.0; } fn main() {}")>]
    let ``float literals and types parse`` source =
        Assert.True(Parser.parse source |> Result.isOk)

    [<Theory>]
    [<InlineData("fn main() { const x: float = 1.; }")>]
    [<InlineData("fn main() { const x: float = 1.5f; }")>]
    let ``invalid float literals are rejected`` source =
        match Parser.parse source with
        | Error [ d ] -> Assert.Equal("E020", d.Code)
        | _ -> failwith "Expected a syntax error"

    [<Fact>]
    let ``within is reserved and range membership parses at comparison precedence`` () =
        let source =
            """
fn main() {
    const a: bool = 5 within 1..10;
    const b: bool = 5 !within 1..=10 && true;
    const c: bool = 5 within 1..10 == true;
}
"""

        Assert.True(Parser.parse source |> Result.isOk)

        match Parser.parse "fn main() { const within: int = 1; }" with
        | Error [ diagnostic ] -> Assert.Equal("E020", diagnostic.Code)
        | _ -> failwith "Expected within to be reserved"

    [<Fact>]
    let ``wrapping and saturating operators parse beside bitwise and pipeline tokens`` () =
        let source =
            """
fn twice(x: int): int { return x * 2; }
fn main() {
    const a: int = 5 +% 2 -% 1;
    const b: int = 5 +| 2 -| 1;
    const c: int = 5 *% 2 + 1;
    const d: int = 5 *| 2 + 1;
    const e: int = 5 % 2;
    const f: int = 5 | 2;
    const g: int = 5 |> twice();
    var x: int = 0;
    x +%= 1;
    x -%= 1;
    x *%= 2;
    x +|= 1;
    x -|= 1;
    x *|= 2;
    x %= 2;
    x |= 1;
}
"""

        Assert.True(Parser.parse source |> Result.isOk)

    [<Theory>]
    [<InlineData("record R { x: int; } fn main() { const r: option<R> = none(); const x: option<int> = r?.x; }")>]
    [<InlineData("fn main() { const t: table<int> = {1}; const mt: option<table<int>> = some(t); const x: option<int> = mt?:Get(0); }")>]
    let ``legacy optional chaining spelling is rejected`` source =
        match Parser.parse source with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E020")
        | Ok _ -> failwith "Expected an E020 syntax error"

    [<Fact>]
    let ``parenthesized propagation can still be followed by a member or method`` () =
        let source =
            """
record R { x: int; }
fn main() {
    const r: option<R> = none();
    const x: option<int> = (r?).x;
    const t: table<int> = {1};
    const mt: option<table<int>> = some(t);
    const y: option<int> = (mt?):Get(0);
}
"""

        Assert.True(Parser.parse source |> Result.isOk)

    [<Fact>]
    let ``unchecked tables directive parses and duplicates are rejected`` () =
        Assert.True(Parser.parse "@UncheckedTables; fn main() {}" |> Result.isOk)

        match Parser.parse "@UncheckedTables; @UncheckedTables; fn main() {}" with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E027")
        | Ok _ -> failwith "Expected a duplicate directive diagnostic"
