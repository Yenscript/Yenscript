namespace Yenscript.Core.Tests

open Xunit
open Yenscript.Core

module DaoTests =
    let private compileOk source =
        match WasmCompiler.compile source with
        | Ok wat -> wat
        | Error diagnostics -> failwithf "%A" diagnostics

    let private expectCode code source =
        match WasmCompiler.compile source with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = code)
        | Ok _ -> failwith ("expected " + code)

    let private aspects =
        """
aspect A {
    before table.Read { marker(); }
    after table.Write { marker(); }
    around table.Append { proceed(); }
}
aspect B { before table.Read { marker(); } }
aspect C { before table.Read { marker(); } }
fn main() { }
"""

    [<Fact>]
    let ``DAOP contract binding and all seven operators parse and weave`` () =
        let wat =
            compileOk(
                aspects
                + """
const Enabled: bool = true;
fn marker() { }
fn bound(t: table<int> !: A !+ B !- B !? Enabled) { const x: int = t:Get(0); }
fn grouped(t: table<int> !: A !! { t.Read; t.Write; }) { t:Set(0, 2); }
fn selected(t: table<int> !: A !~ { t.Write; }) { t:Set(0, 2); }
fn unioned(t: table<int> !: [B, C] !^ t) { const x: int = t:Get(0); }
"""
            )

        Assert.DoesNotContain("$daop$", wat)

    [<Fact>]
    let ``unused aspect adds no code`` () =
        let plain = compileOk "fn marker() { } fn main() { }"

        let withAspect =
            compileOk
                "aspect Unused { before table.Read { marker(); } } fn marker() { } fn main() { }"

        Assert.Equal(plain, withAspect)

    [<Fact>]
    let ``contract binding requires a table parameter`` () =
        expectCode "E233" (aspects + "fn f(x: int !: A) { }")

    [<Fact>]
    let ``unknown aspect and unsupported operations are diagnosed`` () =
        expectCode "E231" (aspects + "fn f(t: table<int> !: Missing) { }")
        expectCode "E232" (aspects + "aspect Bad { before table.Find { marker(); } } fn f(t: table<int> !: Bad) { }")
        expectCode "E232" (aspects + "aspect Bad { before table.Remove { marker(); } } fn f(t: table<int> !: Bad) { }")

    [<Fact>]
    let ``group target and duplicate operation are checked`` () =
        expectCode "E234" (aspects + "fn f(t: table<int> !: A !! { other.Read; }) { }")
        expectCode "E235" (aspects + "fn f(t: table<int> !: A !! { t.Read; t.Read; }) { }")
        expectCode "E235" (aspects + "aspect A { }")

    [<Fact>]
    let ``conditional checks bool type and supports runtime conditions`` () =
        expectCode "E236" (aspects + "const NotBool: int = 1; fn f(t: table<int> !: A !? NotBool) { }")

        let wat =
            compileOk(
                aspects
                + "const Enabled: bool = false; fn f(t: table<int> !: A !? Enabled) { const x: int = t:Get(0); }"
            )

        Assert.DoesNotContain("$daop$", wat)

        let runtimeWat =
            compileOk(
                aspects
                + "fn marker() { } fn f(t: table<int> !: A !? (t.Length > 0)) { const x: int = t:Get(0); }"
            )

        Assert.DoesNotContain("$daop$", runtimeWat)

    [<Fact>]
    let ``excluding an absent aspect is diagnosed`` () =
        expectCode "E237" (aspects + "fn f(t: table<int> !: A !- B) { }")

    [<Fact>]
    let ``afterThrowing and return in advice are rejected explicitly`` () =
        expectCode
            "E238"
            "aspect A { afterThrowing table.Read { console:print(\"x\"); } } fn f(t: table<int> !: A) { } fn main() { }"

        expectCode
            "E234"
            "aspect A { before table.Read { return; } } fn f(t: table<int> !: A) { } fn main() { }"

    [<Fact>]
    let ``DAOP binding does not apply to unbound table parameters`` () =
        let wat =
            compileOk(
                aspects
                + "fn marker() { } fn f(a: table<int>, b: table<int> !: B) { const x: int = a:Get(0); const y: int = b:Get(0); }"
            )

        Assert.DoesNotContain("$daop$", wat)
