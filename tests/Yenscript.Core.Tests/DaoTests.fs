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
fn marker() { }
aspect A {
    before table.Read { marker(); }
    after table.Write { marker(); }
    around table.Append { proceed(); }
}
aspect B { before table.Read { marker(); } }
aspect C { before table.Read { marker(); } }
fn useA(t: table<int> !: A) { const x: int = t:Get(0); }
fn useB(t: table<int> !: B) { const x: int = t:Get(0); }
fn useC(t: table<int> !: C) { const x: int = t:Get(0); }
fn main() { }
"""

    [<Fact>]
    let ``DAOP contract binding and all seven operators parse and weave`` () =
        let wat =
            compileOk (
                aspects
                + """
const Enabled: bool = true;
fn bound(t: table<int> !: A !+ B !- B !? Enabled) { const x: int = t:Get(0); }
fn grouped(t: table<int> !: A !! { t.Read; t.Write; }) { t:Set(0, 2); }
fn selected(t: table<int> !: A !~ { t.Write; }) { t:Set(0, 2); }
fn unioned(t: table<int> !: [B, C] !^ t) { const x: int = t:Get(0); }
"""
            )

        Assert.DoesNotContain("$daop$", wat)

    [<Fact>]
    let ``unused aspect is rejected with E230`` () =
        expectCode "E230" "aspect Unused { before table.Read { console:print(\"unused\"); } } fn main() { }"

    [<Fact>]
    let ``contract binding requires a table parameter`` () =
        expectCode "E245" (aspects + "fn f(x: int !: A) { }")

    [<Fact>]
    let ``unknown aspect and unsupported operations are diagnosed`` () =
        expectCode "E231" (aspects + "fn f(t: table<int> !: Missing) { }")

        expectCode
            "E232"
            (aspects
             + "aspect Bad { before table.Nope { marker(); } } fn f(t: table<int> !: Bad) { }")

    [<Fact>]
    let ``group target and duplicate operation are checked`` () =
        expectCode "E234" (aspects + "fn f(t: table<int> !: A !! { other.Read; }) { }")
        expectCode "E235" (aspects + "fn f(t: table<int> !: A !! { t.Read; t.Read; }) { }")
        expectCode "E235" (aspects + "aspect A { }")

    [<Fact>]
    let ``conditional checks bool type and supports runtime conditions`` () =
        expectCode "E236" (aspects + "const NotBool: int = 1; fn f(t: table<int> !: A !? NotBool) { }")

        let wat =
            compileOk (
                aspects
                + "const Enabled: bool = false; fn f(t: table<int> !: A !? Enabled) { const x: int = t:Get(0); }"
            )

        Assert.DoesNotContain("$daop$", wat)

        let runtimeWat =
            compileOk (
                aspects
                + "fn f(t: table<int> !: A !? (t.Length > 0)) { const x: int = t:Get(0); }"
            )

        Assert.DoesNotContain("$daop$", runtimeWat)

    [<Fact>]
    let ``excluding an absent aspect is diagnosed`` () =
        expectCode "E237" (aspects + "fn f(t: table<int> !: A !- B) { }")

    [<Fact>]
    let ``afterThrowing is woven for checkable operations and return is rejected`` () =
        let header = "using package system; from system import *;\n"

        compileOk (
            header
            + "aspect A { afterThrowing table.Read { console:print(\"caught\"); } } fn f(t: table<int> !: A): int { const x: int = t:Get(0); return x; } fn main() { }"
        )
        |> ignore

        expectCode
            "E238"
            (header
             + "aspect A { afterThrowing table.Copy { console:print(\"x\"); } } fn f(t: table<int> !: A) { const c: table<int> = t:Copy(); } fn main() { }")

        expectCode "E234" "aspect A { before table.Read { return; } } fn f(t: table<int> !: A) { } fn main() { }"

    [<Fact>]
    let ``DAOP binding does not apply to unbound table parameters`` () =
        let wat =
            compileOk (
                aspects
                + "fn f(a: table<int>, b: table<int> !: B) { const x: int = a:Get(0); const y: int = b:Get(0); }"
            )

        Assert.DoesNotContain("$daop$", wat)

    [<Fact>]
    let ``E116 rejects an incompatible table element type`` () =
        let invalid =
            """
record Enemy { hp: int; }
record Player { hp: int; }
aspect EnemyAspect for table<Enemy> { before table.Read { const marker: int = 0; } }
fn use(t: table<Player> !: EnemyAspect) { const x: int = t:Get(0).hp; }
fn main() { }
"""

        expectCode "E116" invalid

        let valid =
            invalid.Replace(
                "fn use(t: table<Player> !: EnemyAspect) { const x: int = t:Get(0).hp; }",
                "fn use(t: table<Enemy> !: EnemyAspect) { const x: int = t:Get(0).hp; }"
            )

        compileOk valid |> ignore

    [<Fact>]
    let ``E240 rejects a recursive table write in Write advice`` () =
        expectCode
            "E240"
            "aspect R { before table.Write { t:Set(0, 1); } } fn f(t: table<int> !: R) { t:Set(0, 2); } fn main() { }"

    [<Fact>]
    let ``E247 rejects mutable state in aspect advice`` () =
        expectCode
            "E247"
            "aspect R { before table.Read { var x: int = 0; } } fn f(t: table<int> !: R) { } fn main() { }"

    [<Fact>]
    let ``E246 rejects calling an aspect as a function`` () =
        expectCode
            "E246"
            "aspect R { before table.Read { const marker: int = 0; } } fn f(t: table<int> !: R) { } fn main() { R(); }"

    [<Fact>]
    let ``E248 rejects allocations in manual hot Read and Write advice`` () =
        let body =
            """
aspect R { before table.Read { const s: string = "a" + "b"; } }
fn f(t: table<int> !: R) { const x: int = t:Get(0); }
fn main() { }
"""

        expectCode "E248" ("@ManualOwnershipManagement;\n" + body)
        compileOk ("@AutomaticOwnershipManagement;\n" + body) |> ignore

    [<Fact>]
    let ``E243 requires proceed on every around branch`` () =
        let bad =
            """
aspect R { around table.Read { if (true) { proceed(); } } }
fn f(t: table<int> !: R): int { return t:Get(0); }
fn main() { }
"""

        expectCode "E243" bad

        let good =
            """
aspect R { around table.Read { if (true) { proceed(); } else { proceed(); } } }
fn f(t: table<int> !: R): int { return t:Get(0); }
fn main() { }
"""

        compileOk good |> ignore

    [<Fact>]
    let ``E239 rejects silent contract stripping when forwarding a table`` () =
        let unboundHelper =
            """
aspect R { before table.Read { const marker: int = 0; } }
fn helper(t: table<int>) { }
fn f(t: table<int> !: R) { helper(t); }
fn main() { }
"""

        expectCode "E239" unboundHelper

        let boundHelper =
            """
aspect R { before table.Read { const marker: int = 0; } }
fn helper(t: table<int> !: R) { const x: int = t:Get(0); }
fn f(t: table<int> !: R) { helper(t); }
fn main() { }
"""

        compileOk boundHelper |> ignore

    [<Fact>]
    let ``explicit contract reset at a call site bypasses E239`` () =
        let source =
            """
aspect R { before table.Read { const marker: int = 0; } }
fn helper(t: table<int>) { const x: int = t:Get(0); }
fn f(t: table<int> !: R) { helper(t !- R); }
fn main() { }
"""

        compileOk source |> ignore

        let absent =
            """
aspect R { before table.Read { const marker: int = 0; } }
aspect S { before table.Read { const marker: int = 0; } }
fn helper(t: table<int>) { }
fn f(t: table<int> !: R) { helper(t !- S); }
fn g(s: table<int> !: S) { }
fn main() { }
"""

        expectCode "E237" absent

    [<Fact>]
    let ``module aspects can be imported through module imports`` () =
        let moduleSource = "aspect Guard { before table.Read { const marker: int = 0; } }"

        let source =
            "using module \"guards.ys\" as g; from g import Guard; fn f(t: table<int> !: Guard) { const x: int = t:Get(0); } fn main() { }"

        match
            WasmCompiler.compileWithPackagesAndModules Map.empty (Map.ofList [ "guards.ys", moduleSource ]) source
        with
        | Ok _ -> ()
        | Error diagnostics -> failwithf "%A" diagnostics

    [<Fact>]
    let ``unchecked table access is woven as Read and Write`` () =
        let source =
            """
using package system;
from system import *;
fn readMarker() { console:print("read"); }
fn writeMarker() { console:print("write"); }
aspect A {
    before table.Read { readMarker(); }
    before table.Write { writeMarker(); }
}
fn use(t: table<int> !: A) {
    for (var i: int = 0; i < t.Length; i += 1) {
        const x: int = t:GetUnchecked(i);
        t:SetUnchecked(i, x + 1);
    }
}
fn main() {
    const values: table<int> = {1};
    use(values);
}
"""

        let wat = compileOk source
        Assert.True(System.Text.RegularExpressions.Regex.IsMatch(wat, @"call \$f\d+_readMarker\b"))
        Assert.True(System.Text.RegularExpressions.Regex.IsMatch(wat, @"call \$f\d+_writeMarker\b"))

    [<Fact>]
    let ``afterThrowing rejects unchecked table access`` () =
        let header = "using package system; from system import *;\n"

        let readSource =
            header
            + """
aspect A { afterThrowing table.Read { console:print("caught"); } }
fn use(t: table<int> !: A) {
    for (var i: int = 0; i < t.Length; i += 1) {
        const x: int = t:GetUnchecked(i);
    }
}
fn main() { }
"""

        expectCode "E238" readSource

        let writeSource =
            header
            + """
aspect A { afterThrowing table.Write { console:print("caught"); } }
fn use(t: table<int> !: A) {
    for (var i: int = 0; i < t.Length; i += 1) {
        t:SetUnchecked(i, i);
    }
}
fn main() { }
"""

        expectCode "E238" writeSource
