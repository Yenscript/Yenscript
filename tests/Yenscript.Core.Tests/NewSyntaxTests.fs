namespace Yenscript.Core.Tests

open System.Text.RegularExpressions
open Xunit
open Yenscript.Core

module NewSyntaxTests =
    let private compileOk source =
        match WasmCompiler.compile source with
        | Ok wat -> wat
        | Error diagnostics -> failwithf "%A" diagnostics

    let private expectCode code source =
        match WasmCompiler.compile source with
        | Error diagnostics -> Assert.Contains(diagnostics, fun diagnostic -> diagnostic.Code = code)
        | Ok _ -> failwith ("expected " + code)

    [<Fact>]
    let ``pipeline forwards the previous result as first argument`` () =
        let wat =
            compileOk
                "fn add(a: int, b: int): int { return a + b; } fn twice(x: int): int { return x * 2; } fn main() { const value: int = 2 |> add(3) |> twice(); }"

        Assert.Contains("i32.add", wat)

    [<Fact>]
    let ``pipeline checks stage argument types`` () =
        expectCode
            "E105"
            "fn add(a: int, b: int): int { return a + b; } fn main() { const value: int = 2 |> add(\"bad\"); }"

    [<Fact>]
    let ``short lambdas are inline calls and can capture outer values`` () =
        let wat =
            compileOk
                "fn main() { const k: int = 5; const a: int = 2 |> (\\x: int => x * k); const b: int = (\\x: int, y: int => x + y)(2, 3); }"

        Assert.DoesNotContain("$lambda", wat)

    [<Fact>]
    let ``lambda parameters require explicit types`` () =
        expectCode "E020" "fn main() { const a: int = (\\x => x)(1); }"

    [<Fact>]
    let ``lambda must be consumed statically`` () =
        expectCode "E105" "fn main() { const f: int = \\x: int => x; }"

    [<Fact>]
    let ``map and filter compile through inline table loops`` () =
        let wat =
            compileOk
                "fn main() { const values: table<int> = {1, 2, 3}; const squares: table<int> = values |> map(\\x: int => x * x) |> filter(\\x: int => x > 2); }"

        Assert.DoesNotContain("$lambda", wat)

    [<Fact>]
    let ``map supports record results with record table layout`` () =
        let wat =
            compileOk
                """
record Row { name: string; score: int; }
record Named { label: string; value: int; }
fn main() {
    const rows: table<Row> = { Row { name: "a"; score: 1 }, Row { name: "b"; score: 2 } };
    const mapped: table<Named> =
        rows |> map(\row: Row => Named { label: row.name; value: row.score + 1 });
    const label: string = mapped[0].label;
    const value: int = mapped[1].value;
}
"""

        Assert.DoesNotContain("$lambda", wat)
        Assert.Contains("$f0_main", wat)

        expectCode
            "E105"
            "fn main() { const values: table<int> = {1}; const mapped: table<int> = map(values, \\x: int => 1.0); }"

    [<Fact>]
    let ``generic functions and records monomorphize`` () =
        compileOk
            """
record Box<T> { value: T; }
record Pair<A, B> { first: A; second: B; }
record Node<T> { value: T; next: option<Node<T>>; }

fn identity<T>(value: T): T { return value; }
fn makeBox<T>(value: T): Box<T> { return Box<T> { value: value }; }
fn get<T>(box: Box<T>): T { return box.value; }
fn wrap<T>(value: T): option<T> { return some(value); }
fn pairBox<T>(box: Box<T>): Pair<T, Box<T>> {
    return Pair<T, Box<T>> { first: get::<T>(box); second: box };
}

fn main() {
    const box: Box<int> = makeBox::<int>(7);
    const text: Box<string> = makeBox::<string>("text");
    const pair: Pair<string, Box<int>> =
        Pair<string, Box<int>> { first: identity::<string>(text.value); second: box };
    const maybe: option<int> = wrap::<int>(pair.second.value);
    const node: Node<int> = Node<int> { value: 1; next: none() };
    const boxes: table<Box<int>> = { box, makeBox::<int>(8) };
    const another: int = get::<int>(boxes[0]);
}
"""
        |> ignore

        expectCode "E110" "fn identity<T>(value: T): T { return value; } fn main() { const x: int = identity(7); }"

        expectCode
            "E110"
            "fn identity<T>(value: T): T { return value; } fn main() { const x: int = identity::<int, string>(7); }"

        expectCode
            "E110"
            "record Box<T> { value: T; } fn main() { const x: Box<int, string> = Box<int, string> { value: 1 }; }"

        expectCode "E112" "fn bad<T, T>(value: T): T { return value; } fn main() {}"

        expectCode "E207" "export fn identity<T>(value: T): T { return value; } fn main() {}"

        expectCode "E204" "enum Tag<T> { A; B; } fn main() {}"

        expectCode "E204" "variant Maybe<T> { None, Some { value: T; } } fn main() {}"

    [<Fact>]
    let ``filter predicate type is checked`` () =
        expectCode
            "E105"
            "fn main() { const values: table<int> = {1, 2, 3}; const bad: table<int> = values |> filter(\\x: int => x); }"

    [<Fact>]
    let ``compile-time type queries are constant expressions`` () =
        let wat =
            compileOk
                "record Enemy { hp: int; speed: int; } enum Mode { Idle; Run; } fn main() { const size: int = #sizeof(Enemy); const fields: int = #fieldCount(Enemy); const hasHp: bool = #hasField(Enemy, \"hp\"); const fieldType: string = #fieldType(Enemy, \"hp\"); const record: bool = #isRecord(Enemy); const primitive: bool = #isPrimitive(int); const enumType: bool = #isEnum(Mode); const count: int = #variantCount(Mode); const hasRun: bool = #hasVariant(Mode, \"Run\"); const names: string = #variants(Mode); }"

        Assert.Contains("i32.const 8", wat)
        Assert.DoesNotContain("#sizeof", wat)

    [<Fact>]
    let ``extended compile-time type queries are constant expressions`` () =
        let wat =
            compileOk
                "record Point { x: int; y: int; } variant Choice { None, SomeValue { value: int; label: string; } } unit Meter = float; unit Second = float; unit Velocity = Meter / Second; fn main() { const isVariantValue: bool = #isVariant(Choice); const cases: string = #variantCases(Choice); const fields: string = #variantFields(Choice, \"SomeValue\"); const count: int = #variantFieldCount(Choice, \"SomeValue\"); const hasLabel: bool = #hasVariantField(Choice, \"SomeValue\", \"label\"); const labelType: string = #variantFieldType(Choice, \"SomeValue\", \"label\"); const unitValue: bool = #isUnit(Velocity); const base: string = #unitBase(Velocity); const dimensions: string = #unitDimensions(Velocity); const typeName: string = #typeName(Point); const typeKind: string = #typeKind(Choice); }"

        Assert.DoesNotContain("#isVariant", wat)
        Assert.DoesNotContain("#variantCases", wat)
        Assert.DoesNotContain("#variantField", wat)
        Assert.DoesNotContain("#unit", wat)
        Assert.DoesNotContain("#typeName", wat)
        Assert.DoesNotContain("#typeKind", wat)

    [<Fact>]
    let ``type query rejects unknown fields and missing enum variants`` () =
        expectCode "E106" "record Enemy { hp: int; } fn main() { const x: string = #fieldType(Enemy, \"missing\"); }"

        expectCode "E105" "fn main() { const x: string = #variants(int); }"

        expectCode "E106" "fn main() { const x: int = #doesNotExist(int); }"

    [<Fact>]
    let ``extended type queries reject invalid types and missing variant fields`` () =
        expectCode "E105" "fn main() { const x: string = #variantCases(int); }"
        expectCode "E105" "fn main() { const x: string = #unitBase(int); }"

        expectCode
            "E105"
            "variant Choice { SomeValue { value: int; } } fn main() { const x: string = #fields(Choice); }"

        expectCode
            "E106"
            "variant Choice { SomeValue { value: int; } } fn main() { const x: string = #variantFields(Choice, \"Missing\"); }"

        expectCode
            "E106"
            "variant Choice { SomeValue { value: int; } } fn main() { const x: string = #variantFieldType(Choice, \"SomeValue\", \"missing\"); }"

        expectCode
            "E110"
            "variant Choice { SomeValue { value: int; } } fn main() { const x: string = #variantFieldType(Choice, \"SomeValue\"); }"

    [<Fact>]
    let ``system dependent intrinsics are not part of the language`` () =
        expectCode "E106" "fn main() { const x: string = #target(); }"
        expectCode "E106" "fn main() { const x: string = #architecture(); }"
        expectCode "E106" "fn main() { const x: string = #platform(); }"
        expectCode "E106" "fn main() { const x: bool = #debug(); }"
        expectCode "E106" "fn main() { const x: bool = #release(); }"

    [<Fact>]
    let ``labeled loops compile and unknown labels are rejected`` () =
        compileOk
            "fn main() { var total: int = 0; #outer: for (var i: int = 0; i < 10; i += 1) { for (var j: int = 0; j < 10; j += 1) { if (i + j == 7) { total = i; break #outer; } } } }"
        |> ignore

        expectCode "E208" "fn main() { for (var i: int = 0; i < 2; i += 1) { break #missing; } }"

        expectCode
            "E112"
            "fn main() { #same: for (var i: int = 0; i < 2; i += 1) { #same: while (true) { break #same; } } }"

    [<Fact>]
    let ``labeled value blocks preserve typed break values`` () =
        compileOk
            """
record ResultValue { name: string; score: int; }
fn main() {
    const number: int = #answer: { if (true) { break #answer 10; } break #answer -1; };
    const text: string = #word: { const candidate: string = "ok"; break #word candidate; };
    const real: float = #ratio: { break #ratio 1.5; };
    const recordValue: ResultValue =
        #make: { const value: ResultValue = ResultValue { name: "r"; score: 7 }; break #make value; };
}
"""
        |> ignore

        expectCode "E105" "fn main() { const value: int = #answer: { break #answer \"no\"; }; }"

        expectCode
            "E105"
            "fn main() { const value: int = #answer: { if (true) { break #answer 1; } break #answer \"no\"; }; }"

        expectCode "E105" "fn main() { const value: int = #answer: { break #answer; }; }"
        expectCode "E105" "fn main() { #loop: for (var i: int = 0; i < 2; i += 1) { break #loop 1; } }"
        expectCode "E208" "fn main() { const value: int = #answer: { continue #answer; }; }"

    [<Fact>]
    let ``table indexing and slices compile with static checks`` () =
        let wat =
            compileOk
                "record Enemy { hp: int; } fn main() { const enemies: table<Enemy> = { Enemy { hp: 10 } }; const enemy: Enemy = enemies[0]; const part: slice<Enemy> = enemies[0..1]; const hp: int = part[0].hp; const count: int = part.Length; enemies[0] = Enemy { hp: 3 }; }"

        Assert.Contains("$f0_main", wat)

        expectCode "E106" "fn main() { const value: int = 1[0]; }"
        expectCode "E105" "fn main() { const values: table<int> = {1}; const x: int = values[\"bad\"]; }"
        expectCode "E105" "fn main() { const x: slice<int> = 1[0..1]; }"

    [<Fact>]
    let ``table indexed compound assignments follow element type rules`` () =
        let wat =
            compileOk
                """
unit Count = int;
fn main() {
    const ints: table<int> = { 1, 2 };
    ints[0] += 3;
    ints[1] >>>= 1;
    const floats: table<float> = { 1.0, 2.0 };
    floats[0] *= 2.0;
    const counts: table<Count> = { Count(1) };
    counts[0] += Count(2);
    const texts: table<string> = { "a" };
    texts[0] += "b";
}
"""

        Assert.Contains("$f0_main", wat)

        expectCode "E105" "fn main() { const values: table<int> = {1}; values[0] += 1.0; }"

        expectCode "E105" "fn main() { const values: table<float> = {1.0}; values[0] >>>= 1; }"

        expectCode
            "E105"
            "record R { x: int; } fn main() { const values: table<R> = { R { x: 1 } }; values[0] += R { x: 2 }; }"

        expectCode "E105" "fn main() { const values: table<int> = {1}; values[\"bad\"] += 1; }"

        expectCode "E105" "fn main() { const values: table<bool> = {true}; values[0] += true; }"

    [<Fact>]
    let ``slice Set supports records and managed elements`` () =
        let wat =
            compileOk
                """
@AutomaticOwnershipManagement;
record Entry { text: string; count: int; }
fn main() {
    const entries: table<Entry> = { Entry { text: "a"; count: 1 }, Entry { text: "b"; count: 2 } };
    const part: slice<Entry> = entries[0..2];
    part:Set(0, Entry { text: "changed"; count: 3 });
    const texts: table<string> = { "x", "y" };
    const textPart: slice<string> = texts[0..2];
    textPart:Set(1, "changed");
}
"""

        Assert.Contains("$f0_main", wat)

    [<Fact>]
    let ``table selection requires a record field condition and yields indices`` () =
        let wat =
            compileOk
                "record Enemy { hp: int; } fn main() { const enemies: table<Enemy> = { Enemy { hp: 10 }, Enemy { hp: -1 } }; const selected: table<int> = enemies[|> hp > 0]; for (const index: int in selected) { const hp: int = enemies[index].hp; } }"

        Assert.Contains("$f0_main", wat)

        expectCode
            "E105"
            "record Enemy { hp: int; } fn main() { const enemies: table<Enemy> = { Enemy { hp: 1 } }; const x: table<int> = enemies[|> hp]; }"

    [<Fact>]
    let ``local slice is scalarized without descriptor allocation`` () =
        let wat =
            compileOk
                "@AutomaticOwnershipManagement; fn main() { const values: table<int> = {1, 2, 3}; const part: slice<int> = values[0..3]; const x: int = part:Get(0); const n: int = part.Length; }"

        let main = Regex.Match(wat, @"(?s)\(func \$f\d+_main\b.*?\n  \)")
        Assert.True(main.Success)
        Assert.Equal(1, Regex.Matches(main.Value, @"call \$managed_alloc").Count)

    [<Fact>]
    let ``switch variant shorthand keeps duplicate and exhaustiveness checks`` () =
        compileOk
            "enum Mode { Idle; Run; } fn f(mode: Mode): int { return switch (mode) { |> Idle => 1, |> Run => 2 }; } fn main() { const x: int = f(Mode.Run); }"
        |> ignore

        expectCode
            "E215"
            "enum Mode { Idle; Run; } fn f(mode: Mode): int { return switch (mode) { |> Idle => 1, |> Idle => 2 }; } fn main() {}"

        expectCode
            "E214"
            "enum Mode { Idle; Run; } fn f(mode: Mode): int { return switch (mode) { |> Idle => 1 }; } fn main() {}"

        expectCode "E105" "fn f(value: int): int { return switch (value) { |> Run => 1 }; } fn main() {}"

        expectCode
            "E106"
            "enum Mode { Idle; } fn f(mode: Mode): int { return switch (mode) { |> Missing => 1 }; } fn main() {}"
