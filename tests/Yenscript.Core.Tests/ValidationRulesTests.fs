namespace Yenscript.Core.Tests

open Xunit
open Yenscript.Core

module ValidationRulesTests =
    let private compileOk source =
        match WasmCompiler.compile source with
        | Ok wat -> wat
        | Error diagnostics -> failwithf "%A" diagnostics

    let private expectCode code source =
        match WasmCompiler.compile source with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = code)
        | Ok _ -> failwith ("expected " + code)

    [<Fact>]
    let ``E021 rejects empty aspects and advice bodies`` () =
        expectCode "E021" "aspect Empty { } fn main() { }"
        expectCode "E021" "aspect Empty { before table.Read { } } fn main() { }"

    [<Fact>]
    let ``E115 rejects direct float equality and permits NaN self comparison`` () =
        expectCode "E115" "fn main() { const x: float = 1.0; const y: float = 1.0; const z: bool = x == y; }"

        compileOk "fn main() { const x: float = 1.0; const z: bool = x != x; }"
        |> ignore

    [<Fact>]
    let ``E117 rejects option and result wrapper equality`` () =
        expectCode
            "E117"
            "fn main() { const a: option<int> = some(1); const b: option<int> = some(1); const z: bool = a == b; }"

        expectCode
            "E117"
            "fn main() { const a: result<int, int> = ok(1); const b: result<int, int> = ok(1); const z: bool = a != b; }"

    [<Fact>]
    let ``E118 rejects float for-loop counters`` () =
        expectCode "E118" "fn main() { for (var i: float = 0.0; i < 10.0; i += 1.0) { } }"

    [<Fact>]
    let ``E226 requires a dominating option or result check before unwrap`` () =
        expectCode "E226" "fn f(x: option<int>): int { return x:Unwrap(); } fn main() { }"

        compileOk "fn f(x: option<int>): int { if (x:IsSome()) { return x:Unwrap(); } return 0; } fn main() { }"
        |> ignore

    [<Fact>]
    let ``? requires a compatible result error or option return`` () =
        compileOk
            """
error Failure { code: int; }
fn make(flag: bool): result<int, Failure> {
    if (flag) { return ok(4); }
    return err(Failure { code: 7 });
}
fn propagate(flag: bool): result<int, Failure> {
    const value: int = make(flag)?;
    return ok(value);
}
fn main() { }
"""
        |> ignore

        expectCode "E105" "error Failure { code: int; } fn f(x: result<int, int>): int { return x?; } fn main() { }"

        expectCode
            "E105"
            "error Failure { code: int; } fn f(x: result<int, int>): result<int, string> { return ok(x?); } fn main() { }"

        expectCode "E105" "fn f(x: option<int>): result<int, int> { return ok(x?); } fn main() { }"
        expectCode "E105" "fn main() { const x: int = 5; const y: int = x?; }"

        compileOk "fn f(x: option<int>): option<int> { return some(x?); } fn main() { }"
        |> ignore

    [<Fact>]
    let ``? accepts result void expression statements`` () =
        compileOk
            """
error Failure { code: int; }
fn step(flag: bool): result<void, Failure> {
    if (flag) { return ok(); }
    return err(Failure { code: 1 });
}
fn run(flag: bool): result<void, Failure> {
    step(flag)?;
    return ok();
}
fn main() { }
"""
        |> ignore

    [<Fact>]
    let ``?? is option-only and requires a compatible fallback`` () =
        compileOk
            """
error Failure { code: int; }
fn maybe(flag: bool): option<int> {
    return if (flag) some(5) else none();
}
fn use(flag: bool): int {
    const a: int = maybe(flag) ?? 42;
    return a;
}
fn main() { }
"""
        |> ignore

        expectCode "E105" "fn main() { const x: int = 5 ?? 6; }"

        expectCode "E105" "fn main() { const o: option<int> = some(1); const x: string = o ?? \"s\"; }"

        compileOk "fn main() { const x: int = none() ?? 5; }" |> ignore

        expectCode
            "E225"
            """
error Failure { code: int; }
fn resultVal(flag: bool): result<int, Failure> {
    return if (flag) ok(7) else err(Failure { code: 3 });
}
fn main() { const x: int = resultVal(true) ?? 9; }
"""

        expectCode "E225" "fn main() { const x: int = ok(5) ?? 9; }"
        expectCode "E225" "fn main() { const x: int = err(1) ?? 9; }"

        expectCode
            "E225"
            """
error Failure { code: int; }
fn identity<T>(value: T): T { return value; }
fn resultVal(flag: bool): result<int, Failure> {
    return if (flag) ok(7) else err(Failure { code: 3 });
}
fn main() { const x: int = identity::<result<int, Failure>>(resultVal(true)) ?? 9; }
"""

        compileOk
            """
error Failure { code: int; }
fn make(): result<int, Failure> { return ok(1); }
fn run(): result<void, Failure> {
    const value: int = make() orelse return err(Failure { code: 2 });
    return ok();
}
fn main() { }
"""
        |> ignore

    [<Fact>]
    let ``orelse requires an option or result left and a terminating fallback`` () =
        compileOk
            """
error Failure { code: int; }
fn maybe(flag: bool): option<int> {
    return if (flag) some(5) else none();
}
fn resultVal(flag: bool): result<int, Failure> {
    return if (flag) ok(7) else err(Failure { code: 3 });
}
fn withReturn(flag: bool): result<int, Failure> {
    const value: int = resultVal(flag) orelse return err(Failure { code: 99 });
    return ok(value);
}
fn withContinue(): int {
    var i: int = 0;
    while (i < 3) {
        const value: int = maybe(false) orelse {
            i += 1;
            continue;
        };
        return value;
    }
    return -1;
}
fn withLabeledBreak(): int {
    #outer: while (true) {
        const value: int = maybe(false) orelse break #outer;
        return value;
    }
    return 0;
}
fn main() { }
"""
        |> ignore

        expectCode "E105" "fn main() { const x: int = 5 orelse return; }"

        expectCode
            "E105"
            "fn f(o: option<int>): option<int> { const x: int = o orelse { const y: int = 1; }; return some(x); } fn main() { }"

        expectCode
            "E105"
            "error Failure { code: int; } fn f(o: option<int>): result<void, Failure> { const x: int = o orelse return 5; return ok(); } fn main() { }"

    [<Fact>]
    let ``inclusive slices require int bounds and accept an open start`` () =
        compileOk
            """
fn main() {
    const values: table<int> = {1, 2, 3, 4};
    const a: slice<int> = values[1..=3];
    const b: slice<int> = values[..=2];
    const c: slice<int> = values[0..=values.Length - 1];
    const x: int = a:Get(0);
}
"""
        |> ignore

        expectCode "E105" "fn main() { const values: table<int> = {1, 2}; const s: slice<int> = values[0..=\"x\"]; }"

    [<Fact>]
    let ``range-for loops require int-compatible bounds and immutable variables`` () =
        compileOk
            """
unit Count = int;
fn total(): int {
    var sum: int = 0;
    for (i in 1..=5) { sum += i; }
    for (j in 1..5) { sum += j; }
    const start: Count = Count(1);
    const finish: Count = Count(3);
    for (k in start..=finish) { sum += int(k); }
    return sum;
}
fn main() { }
"""
        |> ignore

        expectCode "E218" "fn main() { for (i in 0..=3) { i = 2; } }"
        expectCode "E218" "fn main() { for (i in 0..=3) { i += 1; } }"
        expectCode "E220" "fn main() { const i: int = 0; for (i in 0..=3) { } }"
        expectCode "E220" "fn main() { for (i in 0..=3) { var i: int = 1; } }"
        expectCode "E105" "fn main() { for (i in 0.0..=3.0) { } }"
        expectCode "E105" "fn main() { for (i in 1..=2.0) { } }"
        expectCode "E105" "fn main() { for (i in true..=false) { } }"

    [<Fact>]
    let ``bitwise operators and shifts require int operands and fold constants`` () =
        compileOk
            """
const BASE: int = (1 << 4) | 3;
const UNSIGNED_BASE: int = (-8) >>> 1;
fn main() {
    var value: int = (12 & 10) | (5 ^ 3) | (~0) | (1 << 3) | (-8 >> 1);
    value &= 7;
    value |= 1;
    value ^= 2;
    value <<= 1;
    value >>= 2;
    var logical: int = -1;
    logical >>>= 8;
    const shifted: int = 7 >>> 2;
    const comparison: bool = (5 ^ 3) == 6;
}
"""
        |> ignore

        expectCode "E105" "fn main() { const x: bool = true & false; }"
        expectCode "E105" "fn main() { const x: int = ~true; }"
        expectCode "E105" "fn main() { const x: int = 1.0 & 1; }"
        expectCode "E105" "fn main() { const x: int = 1 << 1.0; }"
        expectCode "E105" "fn main() { var x: float = 1.0; x &= 1; }"
        expectCode "E105" "fn main() { const x: int = 1.0 >>> 1; }"
        expectCode "E105" "fn main() { const x: int = true >>> 1; }"
        expectCode "E105" "fn main() { var x: float = 1.0; x >>>= 1; }"

    [<Fact>]
    let ``wrapping and saturating operators accept int, uint, and unit operands`` () =
        compileOk
            """
unit Meter = int;
unit UMeter = uint;
unit MeterSquared = Meter * Meter;

const WRAP_ADD: int = 2147483647 +% 1;
const SAT_ADD: int = 2147483647 +| 1;
const WRAP_MUL: uint = 4294967295 *% uint(2);
const SAT_SUB: uint = uint(0) -| uint(1);

fn main() {
    const m: Meter = Meter(5);
    const wrappedM: Meter = m +% Meter(3);
    const saturatedM: Meter = m -| Meter(3);
    const squared: MeterSquared = m *| Meter(2);
    const um: UMeter = UMeter(uint(5));
    const wrappedU: UMeter = um -% UMeter(uint(10));
    const saturatedU: UMeter = um +| UMeter(uint(10));

    var x: int = 2147483647;
    x +%= 1;
    x -|= 1;
    x *|= 2;
    var u: uint = uint(0);
    u +%= uint(1);
    u -|= uint(1);
    u *|= uint(2);
    var cm: Meter = Meter(1);
    cm +%= Meter(2);
    cm -|= Meter(2);
}
"""
        |> ignore

        compileOk "fn main() { const x: int = 2147483647 +% 1; const y: uint = 4294967295 *| uint(2); }"
        |> ignore

    [<Fact>]
    let ``wrapping and saturating operators reject unsupported and mixed types`` () =
        for op in [ "+%"; "-%"; "*%"; "+|"; "-|"; "*|" ] do
            expectCode "E105" ("fn main() { const x: float = 1.0 " + op + " 2.0; }")
            expectCode "E105" ("fn main() { const x: uint = uint(1) " + op + " 2; }")
            expectCode "E105" ("fn main() { const x: int = 1 " + op + " uint(2); }")

        expectCode "E105" "fn main() { const x: bool = true +% false; }"
        expectCode "E105" "fn main() { const x: string = \"a\" +| \"b\"; }"
        expectCode "E105" "fn main() { var x: float = 1.0; x +%= 1.0; }"
        expectCode "E105" "fn main() { var x: float = 1.0; x *|= 1.0; }"

        expectCode "E105" "unit F = float; fn main() { const x: F = F(1.0) +% F(2.0); }"

        expectCode "E105" "unit A = int; unit B = int; fn main() { const x: A = A(1) +% B(2); }"

    [<Fact>]
    let ``within ranges require matching int, uint, or unit operands`` () =
        compileOk
            """
unit Count = int;
unit UCount = uint;
fn main() {
    const x: int = 5;
    const a: bool = x within 1..10;
    const b: bool = x !within 1..=10;
    const u: uint = uint(5);
    const c: bool = u within uint(1)..uint(10);
    const d: bool = u within uint(1)..=4294967295;
    const count: Count = Count(5);
    const e: bool = count within Count(1)..=Count(5);
    const ucount: UCount = UCount(uint(5));
    const f: bool = ucount within UCount(uint(1))..=UCount(4294967295);
}
"""
        |> ignore

        expectCode "E105" "fn main() { const x: bool = 5 within 1..uint(3); }"
        expectCode "E105" "fn main() { const x: bool = 5 within 1..=3.0; }"
        expectCode "E105" "fn main() { const x: bool = 5.0 within 1..3; }"
        expectCode "E105" "fn main() { const u: uint = uint(5); const x: bool = u within 1..3; }"

        expectCode "E105" "unit A = int; unit B = int; fn main() { const x: bool = A(1) within B(1)..B(2); }"

    [<Fact>]
    let ``within collections require compatible element or key types`` () =
        compileOk
            """
fn main() {
    const s: set<int> = set:new();
    const a: bool = 2 within s;
    const m: map<string, int> = map:new();
    const b: bool = "key" within m;
    const t: table<int> = {1, 2};
    const c: bool = 2 within t;
    const sl: slice<int> = t[0..2];
    const d: bool = 2 within sl;
}
"""
        |> ignore

        expectCode "E105" "fn main() { const s: set<int> = set:new(); const x: bool = \"a\" within s; }"
        expectCode "E105" "fn main() { const m: map<string, int> = map:new(); const x: bool = 1 within m; }"
        expectCode "E105" "fn main() { const t: table<int> = {1, 2}; const x: bool = \"a\" within t; }"

        expectCode
            "E105"
            "fn main() { const t: table<int> = {1, 2}; const sl: slice<int> = t[0..2]; const x: bool = \"a\" within sl; }"

        expectCode "E105" "fn main() { const x: bool = 5 within 10; }"
        expectCode "E105" "fn main() { const x: bool = 5 within \"text\"; }"
        expectCode "E105" "fn main() { const x: bool = 5 within true; }"
        expectCode "E105" "fn main() { const x: bool = 5 within some(1); }"

        compileOk "fn main() { const s: set<int> = set:new(); const x: bool = 2 !within s; }"
        |> ignore

    [<Fact>]
    let ``uint follows unsigned arithmetic, comparison, and conversion rules`` () =
        compileOk
            """
@UncheckedArithmetic;
const MAX: uint = 4294967295;
const WRAPPED: uint = MAX + uint(1);

fn half(value: uint): uint {
    return value / uint(2);
}

fn main() {
    const small: uint = uint(9);
    const alias: u32 = uint(10);
    const mixed: uint = uint(1) + small;
    const allBits: uint = uint(-1);
    const cast: int = int(MAX);
    const back: uint = uint(-1);
    const flag: bool = MAX > uint(2147483647);
    const no: bool = alias < uint(2);
    const values: table<uint> = { uint(1), uint(2), uint(3) };
    const counters: table<uint> = { uint(1), uint(2) };
    const maybe: option<uint> = some(uint(7));
    const names: map<uint, string> = map:new();
    const seen: set<uint> = set:new();

    var x: uint = small + alias;
    x += uint(1);
    x -= uint(2);
    x *= uint(2);
    x /= uint(2);
    x %= uint(5);
    x &= uint(7);
    x |= uint(8);
    x ^= uint(1);
    x <<= uint(2);
    x >>= uint(1);
    x >>>= uint(1);
    counters[0] += uint(1);
    counters[1] >>= uint(1);
}
"""
        |> ignore

        expectCode "E105" "fn main() { const x: uint = 1.0; }"
        expectCode "E105" "fn main() { const x: uint = true; }"
        expectCode "E105" "fn main() { const x: int = 4294967295; }"
        expectCode "E105" "fn main() { const x: uint = \"9\"; }"
        expectCode "E105" "fn main() { const x: int = uint(1); }"
        expectCode "E105" "fn main() { const x: uint = -1; }"
        expectCode "E105" "fn main() { const x: uint = uint(1) + 1; }"
        expectCode "E105" "fn main() { const n: int = -1; const u: uint = uint(0); const b: bool = n < u; }"
        expectCode "E105" "fn main() { const n: int = 1; const u: uint = uint(2); const x: int = n + u; }"

    [<Fact>]
    let ``float and unit compound assignments follow numeric type rules`` () =
        compileOk
            """
unit Count = int;
unit Meter = float;
fn main() {
    var value: float = 1.0;
    value += 0.5;
    value -= 0.25;
    value *= 4.0;
    value /= 2.0;
    var count: Count = Count(5);
    count += Count(3);
    count -= Count(2);
    var distance: Meter = Meter(1.5);
    distance += Meter(2.5);
    distance -= Meter(0.5);
}
"""
        |> ignore

        expectCode "E105" "fn main() { var x: float = 1.0; x %= 2.0; }"
        expectCode "E105" "fn main() { var x: float = 1.0; x += 1; }"
        expectCode "E105" "fn main() { var x: bool = true; x &= false; }"

        expectCode
            "E105"
            "unit First = float; unit Second = float; fn main() { var x: First = First(1.0); x += Second(1.0); }"

        expectCode "E105" "unit Meter = float; fn main() { var x: Meter = Meter(1.0); x *= Meter(2.0); }"

        expectCode "E105" "unit Meter = float; fn main() { var x: Meter = Meter(1.0); x /= Meter(2.0); }"

    [<Fact>]
    let ``optional chaining requires option receivers and known fields`` () =
        compileOk
            """
record Address { city: string; zip: int; }
record User { name: string; address: option<Address>; }
fn main() {
    const address: Address = Address { city: "x"; zip: 1; };
    const maybeAddress: option<Address> = some(address);
    const maybeCity: option<string> = maybeAddress.?city;
    const zip: int = maybeAddress.?zip ?? 0;
    const user: option<User> = some(User { name: "u"; address: maybeAddress; });
    const city: option<string> = user.?address.?city;
    const values: table<int> = {1, 2};
    const maybeValues: option<table<int>> = some(values);
    const first: option<int> = maybeValues:?Get(0);
}
"""
        |> ignore

        expectCode "E105" "record R { x: int; } fn main() { const r: R = R { x: 1 }; const x: int = r.?x ?? 0; }"

        expectCode "E105" "fn main() { const r: result<int, string> = ok(1); const x: int = r.?Value ?? 0; }"

        expectCode "E106" "record R { x: int; } fn main() { const r: option<R> = none(); const x: int = r.?y ?? 0; }"

        expectCode
            "E105"
            "fn main() { const t: table<int> = {1}; const mt: option<table<int>> = some(t); const x: int = mt:?Set(0, 2) ?? 0; }"

        expectCode "E105" "fn main() { const t: table<int> = {1}; const x: int = t:?Get(0) ?? 0; }"

    [<Fact>]
    let ``E227 requires a prior non-zero divisor check`` () =
        expectCode "E227" "fn f(a: int, b: int): int { return a / b; } fn main() { }"

        compileOk "fn f(a: int, b: int): int { if (b != 0) { return a / b; } return 0; } fn main() { }"
        |> ignore

    [<Fact>]
    let ``E228 rejects a redundant else on an exhaustive switch`` () =
        let sourceWithoutElse =
            """
enum Mode { A; B; }
fn main() { const m: Mode = Mode.A; switch (m) { Mode.A => { } Mode.B => { } %s } }
"""

        expectCode "E228" (sourceWithoutElse.Replace("%s", "else => { }"))
        compileOk (sourceWithoutElse.Replace("%s", "")) |> ignore

    [<Fact>]
    let ``E229 rejects string allocation inside a manual ownership loop`` () =
        let source =
            """
fn main() {
    for (var i: int = 0; i < 10; i += 1) {
        const s: string = "a" + "b";
    }
}
"""

        expectCode "E229" ("@ManualOwnershipManagement;\n" + source)
        compileOk ("@AutomaticOwnershipManagement;\n" + source) |> ignore

    [<Fact>]
    let ``E242 rejects an unnamed constant-false !? condition`` () =
        let source =
            """
aspect A { before table.Read { const marker: int = 0; } }
fn f(t: table<int> !: A !? (1 > 2)) { }
fn main() { }
"""

        expectCode "E242" source

    [<Fact>]
    let ``E246 rejects aspect call as a function and E239 rejects contract stripping`` () =
        expectCode
            "E246"
            "aspect A { before table.Read { const marker: int = 0; } } fn f(t: table<int> !: A) { } fn main() { A(); }"

        expectCode
            "E239"
            "aspect A { before table.Read { const marker: int = 0; } } fn helper(t: table<int>) { } fn f(t: table<int> !: A) { helper(t); } fn main() { }"

    [<Fact>]
    let ``E251 rejects ignored pure builtin results`` () =
        expectCode "E251" "using package math; from math import *; fn main() { math:sqrt(4.0); }"

    [<Fact>]
    let ``E252 rejects a non-main while true without exit`` () =
        expectCode "E252" "fn helper() { while (true) { } } fn main() { }"

        compileOk "fn helper() { while (true) { break; } } fn main() { }" |> ignore

    [<Fact>]
    let ``E253 rejects control flow inside defer blocks`` () =
        expectCode "E253" "fn main() { defer { return; } }"
        expectCode "E253" "fn main() { defer { break; } }"
        expectCode "E253" "fn main() { while (true) { defer { continue; } break; } }"
        expectCode "E253" "fn main() { defer { if (true) { return; } } }"
        compileOk "fn main() { defer { } while (true) { defer { }; break; } }" |> ignore

    [<Fact>]
    let ``E250 rejects whole-record copy in a loop when only fields are read`` () =
        let source =
            """
record Big { hp: int; }
fn main() {
    const list: table<Big> = { Big { hp: 1 } };
    for (var i: int = 0; i < list.Length; i += 1) {
        const item: Big = list:Get(i);
        const hp: int = item.hp;
    }
}
"""

        expectCode "E250" source

        let valid =
            """
record Big { hp: int; }
fn main() {
    const list: table<Big> = { Big { hp: 1 } };
    for (var i: int = 0; i < list.Length; i += 1) {
        const item: Big = list:GetView(i);
        const hp: int = item.hp;
    }
}
"""

        compileOk valid |> ignore

    [<Fact>]
    let ``E022 reports dangling pipeline and duplicated else`` () =
        match Parser.parse "fn main() { const x: int = 1 |>; }" with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E022")
        | Ok _ -> failwith "expected E022"

        match Parser.parse "fn main() { if (true) { } else { } else { } }" with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E022")
        | Ok _ -> failwith "expected E022"

    [<Fact>]
    let ``E248 and E229 follow helper calls transitively`` () =
        let adviceAlloc =
            """
@ManualOwnershipManagement;
aspect R { before table.Read { helper(); } }
fn helper() { const s: string = "a" + "b"; }
fn f(t: table<int> !: R) { const x: int = t:Get(0); }
fn main() { }
"""

        expectCode "E248" adviceAlloc

        let loopAlloc =
            """
@ManualOwnershipManagement;
fn helper() { const s: string = "a" + "b"; }
fn main() {
    for (var i: int = 0; i < 3; i += 1) { helper(); }
}
"""

        expectCode "E229" loopAlloc

    [<Fact>]
    let ``E022 handles nested duplicate else and option-like closers`` () =
        match
            Parser.parse "fn main() { if (true) { if (true) { } else { } } else { if (true) { } else { } } else { } }"
        with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E022")
        | Ok _ -> failwith "expected E022"

        match Parser.parse "fn main() { if (true) { } else { /* } */ if (true) {} else {} } else { } }" with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E022")
        | Ok _ -> failwith "expected E022"

        match Parser.parse "fn main() { const x: int = (1 |>); }" with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E022")
        | Ok _ -> failwith "expected E022"

    [<Fact>]
    let ``optional table and slice helpers are emitted independently`` () =
        let copySource =
            "fn main() { const a: table<int> = {1}; const b: table<int> = a:Copy(); }"

        match WasmCompiler.compile copySource with
        | Ok wat ->
            Assert.Contains("$table_copy_payload", wat)
            Assert.DoesNotContain("$table_remove", wat)
            Assert.DoesNotContain("$slice_create_auto", wat)
            Assert.DoesNotContain("$slice_release", wat)
        | Error errors -> failwithf "%A" errors

        let sliceSource =
            "@AutomaticOwnershipManagement; fn pass(s: slice<int>): int { return s:Get(0); } fn main() { const a: table<int> = {1, 2}; const x: int = pass(a[0..2]); }"

        match WasmCompiler.compile sliceSource with
        | Ok wat ->
            Assert.Contains("$slice_create_auto", wat)
            Assert.Contains("$slice_release", wat)
            Assert.DoesNotContain("$table_remove", wat)
            Assert.DoesNotContain("$table_copy_payload", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``JSON runtime helpers are emitted only when JSON is used`` () =
        match WasmCompiler.compile "using package system; from system import *; fn main() { const x: int = 1; }" with
        | Ok wat ->
            Assert.DoesNotContain("$json_parse_value", wat)
            Assert.DoesNotContain("$builtin_json_parse", wat)
        | Error errors -> failwithf "%A" errors

        match
            WasmCompiler.compile
                "using package json; from json import *; fn main() { const value: Json = json:newNull(); }"
        with
        | Ok wat ->
            Assert.Contains("$json_parse_value", wat)
            Assert.Contains("$builtin_json_parse", wat)
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``variant construction and switch field access compile`` () =
        let source =
            """variant EntityState {
    Idle,
    Moving { speed: float; direction: float; },
    Dead
}

fn main() {
    const entityState: EntityState = Moving { speed: 1.5, direction: 2.0 };
    switch (entityState) {
        |> Moving => { const speed: float = entityState.speed; },
        |> Idle => { },
        |> Dead => { }
    }
    const idle: EntityState = Idle;
}
"""

        match WasmCompiler.compile source with
        | Ok _ -> ()
        | Error errors -> failwithf "%A" errors

    [<Fact>]
    let ``variant rejects fields absent from the selected case and non-exhaustive switch`` () =
        let badField =
            """variant EntityState { Idle, Moving { speed: float }, Dead }
fn main() {
    const entityState: EntityState = Idle;
    switch (entityState) {
        |> Idle => { const x: float = entityState.speed; },
        |> Moving => { },
        |> Dead => { }
    }
}"""

        match WasmCompiler.compile badField with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E106")
        | Ok _ -> failwith "Expected a missing variant field diagnostic"

        let nonExhaustive =
            """variant Choice { Left, Right }
fn main() {
    const value: Choice = Left;
    switch (value) { |> Left => { } }
}"""

        match WasmCompiler.compile nonExhaustive with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E214")
        | Ok _ -> failwith "Expected a non-exhaustive switch diagnostic"

    [<Fact>]
    let ``variant fields accept managed, record, unit, and error values`` () =
        compileOk
            """
@AutomaticOwnershipManagement;
unit Count = int;
error Failure { code: int; }
record Point { x: int; y: int; }
variant Payload {
    Empty,
    Text { label: string; },
    Pointed { point: Point; },
    Counted { amount: Count; },
    Failed { problem: Failure; }
}
fn describe(payload: Payload): int {
    switch (payload) {
        |> Empty => { return 0; }
        |> Text => { return payload.label.Length; }
        |> Pointed => { return payload.point.x + payload.point.y; }
        |> Counted => { return int(payload.amount); }
        |> Failed => { return payload.problem.code; }
    }
    return -1;
}
fn main() {
    const first: int = describe(Text { label: "hello" });
    const second: int = describe(Pointed { point: Point { x: 4; y: 5; } });
    const third: int = describe(Counted { amount: Count(7) });
    const fourth: int = describe(Failed { problem: Failure { code: 9; } });
}
"""
        |> ignore

        expectCode
            "E104"
            "variant Bad { Case { value: void; } } fn touch(): void { } fn main() { const x: Bad = Case { value: touch() }; }"

    [<Fact>]
    let ``duplicate declarations and conflicting directives have dedicated codes`` () =
        match Parser.parse "@AutomaticOwnershipManagement; @ManualOwnershipManagement; fn main() {}" with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E027")
        | Ok _ -> failwith "Expected E027"

        match WasmCompiler.compile "enum E { A, A } fn main() {}" with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E025")
        | Ok _ -> failwith "Expected E025"

        match WasmCompiler.compile "record R { x: int; x: int; } fn main() {}" with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E026")
        | Ok _ -> failwith "Expected E026"

    [<Fact>]
    let ``E227 rejects constant zero and expression divisors and covers user modules`` () =
        let expectE227 source modules =
            match WasmCompiler.compileWithPackagesAndModules Map.empty modules source with
            | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E227")
            | Ok _ -> failwith "Expected E227"

        match WasmCompiler.compile "fn main() { const x: int = 1 / 0; }" with
        | Ok _ -> ()
        | Error diagnostics -> failwithf "%A" diagnostics

        expectE227
            "using module \"divmod.ys\" as m; from m import *; fn main() { const x: int = divide(4, 2); }"
            (Map.ofList [ "divmod.ys", "fn divide(a: int, b: int): int { return a / b; }" ])

        expectE227
            "using module \"divconst.ys\" as m; from m import *; fn main() { const x: int = f(4); }"
            (Map.ofList [ "divconst.ys", "const ZERO: int = 0; fn f(a: int): int { return a / ZERO; }" ])

        match WasmCompiler.compile "fn main() { const d: int = 2; const x: int = 4 / d; }" with
        | Ok _ -> ()
        | Error diagnostics -> failwithf "%A" diagnostics

    [<Fact>]
    let ``unit constructors erase to primitives and dimensions are checked`` () =
        let valid =
            """unit Meter = float;
unit Second = float;
unit Velocity = Meter / Second;
fn main() {
    const speed: Velocity = Meter(10.0) / Second(2.0);
    const distance: Meter = Meter(1.0) + Meter(2.0);
}"""

        match WasmCompiler.compile valid with
        | Ok wat ->
            Assert.DoesNotContain("unit:", wat)
            Assert.Contains("f32.div", wat)
        | Error diagnostics -> failwithf "%A" diagnostics

        match
            WasmCompiler.compile
                "unit First = int; unit Second = int; fn main() { const a: First = First(1); const b: Second = a; }"
        with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E105")
        | Ok _ -> failwith "Expected nominal unit mismatch"

        match WasmCompiler.compile "unit Cycle = Cycle; fn main() {}" with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = "E028")
        | Ok _ -> failwith "Expected cyclic unit diagnostic"

    [<Fact>]
    let ``variant and unit declarations import from modules and packages`` () =
        let defs = "unit PlayerId = int; variant Choice { Left { x: int; }, Right }"

        let useSource =
            "fn main() { const id: PlayerId = PlayerId(4); const value: Choice = Left { x: int(id) }; switch (value) { |> Left => { const n: int = value.x; }, |> Right => { } } }"

        match
            WasmCompiler.compileWithPackagesAndModules
                Map.empty
                (Map.ofList [ "defs.ys", defs ])
                ("using module \"defs.ys\" as d; from d import *; " + useSource)
        with
        | Ok _ -> ()
        | Error diagnostics -> failwithf "%A" diagnostics

        let package = "package defs; version \"0.1.0\";\n" + defs

        match
            WasmCompiler.compileWithPackages
                (Map.ofList [ "defs.ysp", package ])
                ("using package \"defs.ysp\" as d; from d import *; " + useSource)
        with
        | Ok _ -> ()
        | Error diagnostics -> failwithf "%A" diagnostics

        match
            WasmCompiler.compileWithPackages
                (Map.ofList [ "defs.ysp", package ])
                ("using package \"defs.ysp\" as d; from d import PlayerId, Choice; " + useSource)
        with
        | Ok _ -> ()
        | Error diagnostics -> failwithf "%A" diagnostics

    [<Fact>]
    let ``custom errors are nominal and validate their fields`` () =
        let valid =
            """
error InsufficientBalance {
    available: int;
    required: int;
}
error EmptyError { }
fn withdraw(balance: int, amount: int): result<int, InsufficientBalance> {
    if (balance < amount) {
        return err(InsufficientBalance { available: balance, required: amount });
    }
    return ok(balance - amount);
}
fn main() {
    const outcome: result<int, InsufficientBalance> = withdraw(5, 10);
    if (outcome:IsErr()) {
        const detail: InsufficientBalance = outcome:UnwrapErr();
        const _: int = detail.required;
    }
    const _: EmptyError = EmptyError { };
}
"""

        compileOk valid |> ignore

        expectCode
            "E105"
            "error First { x: int; } error Second { x: int; } fn main() { const value: Second = First { x: 1 }; }"

        expectCode
            "E105"
            "error Failure { x: int; } record FailureRecord { x: int; } fn main() { const value: FailureRecord = Failure { x: 1 }; }"

        expectCode
            "E105"
            "error Failure { x: int; } record FailureRecord { x: int; } fn main() { const value: Failure = FailureRecord { x: 1 }; }"

        expectCode "E026" "error Invalid { x: int; x: int; } fn main() { }"
        expectCode "E219" "error Pair { x: int; y: int; } fn main() { const value: Pair = Pair { x: 1 }; }"
        expectCode "E219" "error Pair { x: int; } fn main() { const value: Pair = Pair { x: 1, y: 2 }; }"

        expectCode
            "E106"
            "error Pair { x: int; } fn main() { const value: Pair = Pair { x: 1 }; const y: int = value.y; }"

        expectCode
            "E225"
            "error Failure { x: int; } fn make(): result<int, Failure> { return ok(1); } fn main() { make(); }"

    [<Fact>]
    let ``error declarations and literals accept semicolon and comma fields`` () =
        let source =
            """
error Fields {
    first: int,
    second: int;
    third: int,
}
fn main() {
    const value: Fields = Fields { first: 1; second: 2, third: 3 };
    const _: int = value.third;
}
"""

        compileOk source |> ignore

    [<Fact>]
    let ``error declarations import from modules and packages`` () =
        let defs = "error InsufficientBalance { available: int; required: int; }"

        let useSource =
            "fn main() { const outcome: result<int, InsufficientBalance> = err(InsufficientBalance { available: 4, required: 10 }); if (outcome:IsErr()) { const detail: InsufficientBalance = outcome:UnwrapErr(); const _: int = detail.required; } }"

        for importSource in [ "from d import *;"; "from d import InsufficientBalance;" ] do
            match
                WasmCompiler.compileWithPackagesAndModules
                    Map.empty
                    (Map.ofList [ "defs.ys", defs ])
                    ("using module \"defs.ys\" as d; " + importSource + " " + useSource)
            with
            | Ok _ -> ()
            | Error diagnostics -> failwithf "%A" diagnostics

        let package = "package defs; version \"0.1.0\";\n" + defs

        for importSource in [ "from d import *;"; "from d import InsufficientBalance;" ] do
            match
                WasmCompiler.compileWithPackages
                    (Map.ofList [ "defs.ysp", package ])
                    ("using package \"defs.ysp\" as d; " + importSource + " " + useSource)
            with
            | Ok _ -> ()
            | Error diagnostics -> failwithf "%A" diagnostics
