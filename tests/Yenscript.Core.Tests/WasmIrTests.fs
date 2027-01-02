namespace Yenscript.Core.Tests

open System
open System.IO
open System.Text.RegularExpressions
open Xunit
open Yenscript.Core

module WasmIrTests =
    let rec private flatten instructions =
        instructions
        |> List.collect (fun instruction ->
            instruction
            :: (match instruction with
                | IfBlock(yes, no)
                | IfValue(_, yes, no) -> flatten yes @ flatten no
                | WhileBlock(condition, body) -> flatten condition @ flatten body
                | ForBlock(condition, body, step) -> flatten condition @ flatten body @ flatten step
                | NewTable(_, _, elements) -> elements |> List.collect flatten
                | NewManagedTable(_, _, elements) -> elements |> List.collect flatten
                | NewRecord(_, fields)
                | NewManagedRecord(_, fields) -> fields |> List.collect (fun (_, code) -> flatten code)
                | NewRecordTable(_, _, elements)
                | NewManagedRecordTable(_, _, elements) ->
                    elements
                    |> List.collect (fun fields -> fields |> List.collect (fun (_, code) -> flatten code))
                | _ -> []))

    let private checkFunction (ir: WasmModule) (fn: WasmFunction) =
        let parameters =
            fn.Signature.Parameters
            |> List.mapi (fun index typ -> { Index = index; Type = typ })

        let locals =
            parameters @ fn.Locals
            |> List.map (fun local -> local.Index, local.Type)
            |> Map.ofList

        Assert.Equal(List.length parameters + fn.Locals.Length, locals.Count)

        fn.Locals
        |> List.iteri (fun index local -> Assert.Equal(parameters.Length + index, local.Index))

        for instruction in flatten fn.Body do
            match instruction with
            | LocalGet local
            | LocalSet local
            | LocalTee local -> Assert.Equal(locals.[local.Index], local.Type)
            | GlobalGet stateGlobal
            | GlobalSet stateGlobal ->
                let defined =
                    ir.Globals |> List.find (fun candidate -> candidate.Index = stateGlobal.Index)

                Assert.Equal(defined.Type, stateGlobal.Type)
            | NewTable(temp, elementType, _)
            | NewManagedTable(temp, elementType, _) ->
                Assert.Equal(ValType.I32, temp.Type)
                Assert.Equal(locals.[temp.Index], temp.Type)
                Assert.True(elementType = ValType.I32 || elementType = ValType.F32)
            | NewRecord(temp, _)
            | NewManagedRecord(temp, _)
            | NewRecordTable(temp, _, _)
            | NewManagedRecordTable(temp, _, _) ->
                Assert.Equal(ValType.I32, temp.Type)
                Assert.Equal(locals.[temp.Index], temp.Type)
            | FunctionCall target ->
                let called = ir.Functions |> List.find (fun f -> f.Index = target.Index)
                Assert.Equal(called.Signature, target.Signature)
            | HostFunctionCall target ->
                let called = ir.Hosts |> List.find (fun h -> h.Index = target.Index)
                Assert.Equal(called.Signature, target.Signature)
            | FunctionReturn result -> Assert.Equal<ValType list>(fn.Signature.Results, Option.toList result)
            | TableGetInline(tableLocal, indexLocal, elementType)
            | TableGetInlineNonNull(tableLocal, indexLocal, elementType)
            | TableGetInlineUnchecked(tableLocal, indexLocal, elementType) ->
                Assert.Equal(ValType.I32, locals.[tableLocal.Index])
                Assert.Equal(ValType.I32, locals.[indexLocal.Index])
                Assert.True(elementType = ValType.I32 || elementType = ValType.F32)
            | TableSetInline(tableLocal, indexLocal, valueLocal, elementType)
            | TableSetInlineNonNull(tableLocal, indexLocal, valueLocal, elementType)
            | TableSetInlineUnchecked(tableLocal, indexLocal, valueLocal, elementType) ->
                Assert.Equal(ValType.I32, locals.[tableLocal.Index])
                Assert.Equal(ValType.I32, locals.[indexLocal.Index])
                Assert.Equal(elementType, locals.[valueLocal.Index])
                Assert.True(elementType = ValType.I32 || elementType = ValType.F32)
            | Numeric(typ, _)
            | Load(typ, _)
            | LoadNonNull(typ, _)
            | Store(typ, _)
            | Drop typ
            | TableGet typ
            | TableSet typ
            | IfValue(typ, _, _) -> Assert.True(typ = ValType.I32 || typ = ValType.F32)
            | Reinterpret(sourceType, targetType) ->
                Assert.True(
                    (sourceType = ValType.I32 && targetType = ValType.F32)
                    || (sourceType = ValType.F32 && targetType = ValType.I32)
                )
            | WasmInstruction.Constant value -> Assert.True(value.Type = ValType.I32 || value.Type = ValType.F32)
            | SourcePoint _
            | SourceFile _
            | StringEqual
            | ManagedRetain
            | ManagedIsUnique
            | ManagedDec
            | ManagedRelease
            | ManagedFree
            | TableGrow _
            | TableRemove _
            | TableCopyPayload _
            | SliceCreateAuto _
            | SliceCreateManual _
            | SliceRelease _
            | TableResize _
            | TableFreePayload _
            | IfBlock _
            | WhileBlock _
            | ForBlock _
            | LoopBreak _
            | LoopContinue _
            | Unreachable -> ()

    let rec private sourceMarkerCount (statement: Statement) =
        1
        + (match statement.Kind with
           | If(_, yes, no) -> List.sumBy sourceMarkerCount yes + List.sumBy sourceMarkerCount no
           | While(_, body) -> List.sumBy sourceMarkerCount body
           | For(initial, _, increment, body) ->
               sourceMarkerCount initial
               + sourceMarkerCount increment
               + List.sumBy sourceMarkerCount body
           | ForIn(_, _, _, body) -> 6 + List.sumBy sourceMarkerCount body
           | _ -> 0)

    [<Theory>]
    [<InlineData("control")>]
    [<InlineData("scopes")>]
    [<InlineData("control-flow")>]
    [<InlineData("functions")>]
    [<InlineData("strings")>]
    [<InlineData("strings-eq")>]
    [<InlineData("floats")>]
    [<InlineData("tables")>]
    [<InlineData("testing")>]
    [<InlineData("config")>]
    [<InlineData("config-rich")>]
    [<InlineData("csv")>]
    [<InlineData("maps")>]
    [<InlineData("stdlib")>]
    [<InlineData("trap")>]
    [<InlineData("bounds")>]
    [<InlineData("float-trap")>]
    [<InlineData("external")>]
    [<InlineData("objects")>]
    [<InlineData("math-float")>]
    [<InlineData("json")>]
    [<InlineData("package-code")>]
    [<InlineData("exports")>]
    let ``lowering produces typed signatures locals calls and stable marker counts`` name =
        let source =
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Wasm", name + ".ys"))

        let readPackage name =
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Wasm", "packages", name))

        let packages =
            match name with
            | "external" ->
                Map.ofList
                    [ "packages/extmath.ysp", readPackage "extmath.ysp"
                      "base.ysp", readPackage "base.ysp" ]
            | "objects" -> Map.ofList [ "packages/objects.ysp", readPackage "objects.ysp" ]
            | "package-code" -> Map.ofList [ "packages/yslib.ysp", readPackage "yslib.ysp" ]
            | _ -> Map.empty

        let ir = WasmCompiler.lowerWithPackages packages source |> TestHelpers.unwrap
        let syntax = Parser.parse source |> TestHelpers.unwrap

        let emittedFunctionNames =
            ir.Functions |> List.map (fun function' -> function'.Name) |> Set.ofList

        let expected =
            syntax.Members
            |> List.sumBy (function
                | Function fn when emittedFunctionNames.Contains fn.Name -> List.sumBy sourceMarkerCount fn.Body
                | _ -> 0)

        let instructions = ir.Functions |> List.collect (fun f -> flatten f.Body)

        let markers =
            instructions
            |> List.choose (function
                | SourcePoint p -> Some p
                | _ -> None)

        Assert.True(
            markers.Length >= expected,
            "markers=" + string markers.Length + ", expected at least " + string expected
        )

        for p in markers do
            Assert.True(p.Start.Line > 0 && p.Start.Column > 0)

        for fn in ir.Functions do
            checkFunction ir fn

        let wat = WasmEmitter.emit ir
        let watMarkers = Regex.Matches(wat, @"nop ;; ys:\d+:\d+").Count

        Assert.True(
            watMarkers >= expected,
            "wat markers=" + string watMarkers + ", expected at least " + string expected
        )

        Assert.Equal(WasmCompiler.compileWithPackages packages source |> TestHelpers.unwrap, wat)

    [<Fact>]
    let ``host signatures distinguish internal descriptors and external ptr len`` () =
        let ir =
            WasmCompiler.lower
                "using package system; from system import *; fn wrap(v: string): string { return v; } fn main() { console:print(wrap(\"a\") + \"b\"); }"
            |> TestHelpers.unwrap

        let console = ir.Hosts |> List.find (fun h -> h.Name = "console_print")
        Assert.Equal<ValType list>([ ValType.I32 ], console.Signature.Parameters)
        Assert.Equal<ValType list>([ ValType.I32; ValType.I32 ], console.ImportSignature.Parameters)
        Assert.Empty(console.Signature.Results)
        Assert.Equal<Set<int>>(Set.singleton 0, console.StringParameters)
        let concat = ir.Hosts |> List.find (fun h -> h.Name = "concat")
        Assert.Equal(concat.Signature, concat.ImportSignature)
        Assert.Equal<ValType list>([ ValType.I32 ], concat.Signature.Results)

    let private emitBody parameters results locals body =
        let entry =
            { Index = 0
              Name = ""
              Signature = { Parameters = []; Results = [] }
              Locals = []
              Body = [] }

        let tested =
            { Index = 1
              Name = ""
              Signature =
                { Parameters = parameters
                  Results = results }
              Locals = locals
              Body = body }

        WasmEmitter.emit
            { Hosts = []
              Functions = [ entry; tested ]
              EntryPoint = 0
              Exports = []
              Data = []
              Globals = []
              MemoryPages = 1
              AutomaticOwnership = false
              Warnings = []
              Debug = DebugInfo.empty }

    [<Theory>]
    [<InlineData("add", "i32.add", "f32.add")>]
    [<InlineData("subtract", "i32.sub", "f32.sub")>]
    [<InlineData("multiply", "i32.mul", "f32.mul")>]
    [<InlineData("divide", "i32.div_s", "f32.div")>]
    [<InlineData("equal", "i32.eq", "f32.eq")>]
    [<InlineData("notEqual", "i32.ne", "f32.ne")>]
    [<InlineData("less", "i32.lt_s", "f32.lt")>]
    [<InlineData("greater", "i32.gt_s", "f32.gt")>]
    [<InlineData("lessEqual", "i32.le_s", "f32.le")>]
    [<InlineData("greaterEqual", "i32.ge_s", "f32.ge")>]
    let ``emitter chooses numeric opcode from machine type`` name integerOpcode floatOpcode =
        let op, comparison =
            match name with
            | "add" -> NumericOp.Add, false
            | "subtract" -> NumericOp.Subtract, false
            | "multiply" -> NumericOp.Multiply, false
            | "divide" -> NumericOp.Divide, false
            | "equal" -> NumericOp.Equal, true
            | "notEqual" -> NumericOp.NotEqual, true
            | "less" -> NumericOp.LessThan, true
            | "greater" -> NumericOp.GreaterThan, true
            | "lessEqual" -> NumericOp.LessOrEqual, true
            | _ -> NumericOp.GreaterOrEqual, true

        for typ, expected in [ ValType.I32, integerOpcode; ValType.F32, floatOpcode ] do
            let parameters = [ { Index = 0; Type = typ }; { Index = 1; Type = typ } ]
            let result = if comparison then ValType.I32 else typ

            let wat =
                emitBody
                    [ typ; typ ]
                    [ result ]
                    []
                    [ LocalGet parameters.[0]; LocalGet parameters.[1]; Numeric(typ, op) ]

            Assert.Contains("    " + expected, wat)
            Assert.Contains("(param " + (if typ = ValType.I32 then "i32" else "f32") + ")", wat)

    [<Fact>]
    let ``f32 exists in IR and source float lowers to it`` () =
        let local = { Index = 0; Type = ValType.F32 }

        let wat =
            emitBody
                []
                [ ValType.F32 ]
                [ local ]
                [ WasmInstruction.Constant(WasmConstant.F32 1.5f)
                  LocalSet local
                  LocalGet local
                  Numeric(ValType.F32, NumericOp.Negate)
                  FunctionReturn(Some ValType.F32) ]

        Assert.Contains("(result f32)", wat)
        Assert.Contains("(local f32)", wat)
        Assert.Contains("f32.const 1.5", wat)
        Assert.Contains("f32.neg", wat)

        match WasmCompiler.compile "fn main() { var x: float = 1.0; x = 2.0; }" with
        | Ok wat -> Assert.Contains("(local f32)", wat)
        | Error diagnostics -> failwithf "%A" diagnostics

    [<Theory>]
    [<InlineData("i32")>]
    [<InlineData("f32")>]
    let ``memory opcodes use the value type`` name =
        let typ = if name = "i32" then ValType.I32 else ValType.F32

        let value =
            if typ = ValType.I32 then
                WasmConstant.I32 7
            else
                WasmConstant.F32 7.0f

        let wat =
            emitBody
                []
                [ typ ]
                []
                [ WasmInstruction.Constant(WasmConstant.I32 1024)
                  WasmInstruction.Constant value
                  Store(typ, 0)
                  WasmInstruction.Constant(WasmConstant.I32 1024)
                  Load(typ, 0) ]

        Assert.Contains(name + ".store offset=0", wat)
        Assert.Contains(name + ".load offset=0", wat)

    [<Fact>]
    let ``host wrappers preserve f32 machine signatures without ptr len expansion`` () =
        let signature =
            { Parameters = [ ValType.F32 ]
              Results = [ ValType.F32 ] }

        let host =
            { Index = 0
              Module = "host"
              Name = "scale"
              Signature = signature
              ImportSignature = signature
              StringParameters = Set.empty }

        let entry =
            { Index = 0
              Name = ""
              Signature = { Parameters = []; Results = [] }
              Locals = []
              Body = [] }

        let body =
            { Index = 1
              Name = ""
              Signature = signature
              Locals = []
              Body =
                [ LocalGet { Index = 0; Type = ValType.F32 }
                  HostFunctionCall { Index = 0; Signature = signature } ] }

        let wat =
            WasmEmitter.emit
                { Hosts = [ host ]
                  Functions = [ entry; body ]
                  EntryPoint = 0
                  Exports = []
                  Data = []
                  Globals = []
                  MemoryPages = 1
                  AutomaticOwnership = false
                  Warnings = []
                  Debug = DebugInfo.empty }

        Assert.Contains("(func $host0 (param f32) (result f32))", wat)
        Assert.Contains("(func $h0 (param f32) (result f32)", wat)
        Assert.DoesNotContain("i32.load offset=4", wat.Substring(wat.IndexOf("(func $h0", StringComparison.Ordinal)))

    [<Fact>]
    let ``typed value branches and table stores select f32 without changing reference type`` () =
        let temp = { Index = 0; Type = ValType.I32 }

        let wat =
            emitBody
                []
                [ ValType.F32 ]
                [ temp ]
                [ NewTable(temp, ValType.F32, [ [ WasmInstruction.Constant(WasmConstant.F32 1.0f) ] ])
                  Drop ValType.I32
                  WasmInstruction.Constant(WasmConstant.I32 1)
                  IfValue(
                      ValType.F32,
                      [ WasmInstruction.Constant(WasmConstant.F32 2.0f) ],
                      [ WasmInstruction.Constant(WasmConstant.F32 3.0f) ]
                  ) ]

        Assert.Contains("f32.store offset=16", wat)
        Assert.Contains("if (result f32)", wat)
        Assert.Contains("(local i32)", wat)

    [<Fact>]
    let ``invalid machine operations are rejected instead of falling back to integer`` () =
        Assert.Throws<ArgumentException>(fun () ->
            emitBody [] [] [] [ Numeric(ValType.F32, NumericOp.Remainder) ] |> ignore)
        |> ignore

    [<Fact>]
    let ``optimizer exposes explicit phased metrics`` () =
        let ir =
            WasmCompiler.lower "fn main() { const x: int = 1 + 2; const y: int = 1 + 2; }"
            |> TestHelpers.unwrap

        let result = WasmOptimizer.optimizeFunctionWithMetrics ir.Functions.Head

        Assert.True(result.Metrics |> List.map (fun metric -> metric.Name) = WasmOptimizer.pipelinePhases)

        for metric in result.Metrics do
            Assert.True(metric.InstructionsAfter <= metric.InstructionsBefore)

    [<Fact>]
    let ``YenForge exposes optimization levels and trace output`` () =
        let ir =
            WasmCompiler.lower "fn main() { const x: int = 1 + 2; const y: int = 1 + 2; }"
            |> TestHelpers.unwrap

        let function' = ir.Functions.Head

        let o0 =
            YenForge.optimizeFunctionWithMetrics
                { YenForge.defaultOptions with
                    Level = YenForge.OptimizationLevel.O0 }
                function'

        Assert.Empty(o0.Metrics)
        Assert.True(o0.Function.Body = function'.Body)

        let o2 = YenForge.optimizeFunctionWithMetrics YenForge.defaultOptions function'
        Assert.True(o2.Metrics.Length = (YenForge.phasesForLevel YenForge.OptimizationLevel.O2).Length)
        Assert.Contains("structured-cse:", YenForge.formatTrace o2)

        let ir3 =
            WasmCompiler.lowerWithOptions
                { YenForge.defaultOptions with
                    Level = YenForge.OptimizationLevel.O1 }
                "@UncheckedArithmetic; export fn calc(a: int, b: int, flag: bool): int { const base: int = a + b; if (flag) { return a + b; } return base; } fn main() { }"
            |> TestHelpers.unwrap

        let calc = ir3.Functions |> List.find (fun function' -> function'.Name = "calc")

        let o3 =
            YenForge.optimizeFunctionWithMetrics
                { YenForge.defaultOptions with
                    Level = YenForge.OptimizationLevel.O3 }
                calc

        let gvnMetric =
            o3.Metrics |> List.find (fun metric -> metric.Name = "ssa-value-numbering")

        Assert.True(
            gvnMetric.InstructionsAfter <= gvnMetric.InstructionsBefore,
            "gvn="
            + string gvnMetric.InstructionsBefore
            + "->"
            + string gvnMetric.InstructionsAfter
        )

    [<Fact>]
    let ``range analysis removes checked multiplication for a bounded loop counter`` () =
        let ir =
            WasmCompiler.lowerWithOptions
                { YenForge.defaultOptions with
                    Level = YenForge.OptimizationLevel.O0 }
                "fn main() { var sum: int = 0; for (var i: int = 0; i < 1000; i += 1) { sum = sum + i * 3; } }"
            |> TestHelpers.unwrap

        let main = ir.Functions |> List.find (fun function' -> function'.Name = "main")
        let optimized, changes = ForgeCheckedArithmetic.eliminate main

        Assert.True(changes > 0)

        let operations = flatten optimized.Body

        Assert.DoesNotContain(
            operations,
            function
            | Numeric(ValType.I32, NumericOp.CheckedMultiply) -> true
            | _ -> false
        )

    [<Fact>]
    let ``range analysis keeps checked arithmetic for unbounded parameters`` () =
        let ir =
            WasmCompiler.lowerWithOptions
                { YenForge.defaultOptions with
                    Level = YenForge.OptimizationLevel.O0 }
                "export fn add(a: int, b: int): int { return a + b; } fn main() { }"
            |> TestHelpers.unwrap

        let add = ir.Functions |> List.find (fun function' -> function'.Name = "add")
        let optimized, _ = ForgeCheckedArithmetic.eliminate add

        Assert.Contains(
            flatten optimized.Body,
            function
            | Numeric(ValType.I32, NumericOp.CheckedAdd) -> true
            | _ -> false
        )

    [<Fact>]
    let ``range analysis removes table bounds checks for a constant-sized resized table`` () =
        let ir =
            WasmCompiler.lowerWithOptions
                { YenForge.defaultOptions with
                    Level = YenForge.OptimizationLevel.O0 }
                "fn main() { const values: table<int> = {}; values:Resize(16); for (var i: int = 0; i < 16; i += 1) { values:Set(i, i); const x: int = values:Get(i); } }"
            |> TestHelpers.unwrap

        let main = ir.Functions |> List.find (fun function' -> function'.Name = "main")
        let optimized, _ = ForgeCheckedArithmetic.eliminate main
        let instructions = flatten optimized.Body

        Assert.DoesNotContain(
            instructions,
            function
            | TableGetInline _
            | TableGetInlineNonNull _
            | TableSetInline _
            | TableSetInlineNonNull _ -> true
            | _ -> false
        )

        Assert.Contains(
            instructions,
            function
            | TableGetInlineUnchecked _ -> true
            | _ -> false
        )

        Assert.Contains(
            instructions,
            function
            | TableSetInlineUnchecked _ -> true
            | _ -> false
        )

    [<Fact>]
    let ``YenForge GVN covers f32 values and same-block duplicates`` () =
        let ir =
            WasmCompiler.lowerWithOptions
                { YenForge.defaultOptions with
                    Level = YenForge.OptimizationLevel.O0 }
                "export fn calc(a: float, b: float): float { const x: float = a + b; const y: float = a + b; return x + y; } fn main() { }"
            |> TestHelpers.unwrap

        let calc = ir.Functions |> List.find (fun function' -> function'.Name = "calc")
        let ssa = calc |> ForgeUseDef.analyze |> ForgeSsa.build
        let values = ForgeValues.analyzeWithSsa calc ssa
        let numbered = ForgeValueNumbering.number values

        Assert.True(numbered.Redundant >= 1)

        Assert.True(
            ForgeValueNumbering.eliminationCandidates calc values numbered
            |> List.isEmpty
            |> not
        )

        let transformed, changes = ForgeGvn.eliminateWithLimit 4 calc
        Assert.True(changes >= 1)
        Assert.True(transformed.Locals |> List.exists (fun local -> local.Type = ValType.F32))

    [<Fact>]
    let ``YenForge GVN covers reinterpret and string equality values`` () =
        let local index valueType = { Index = index; Type = valueType }

        let reinterpretFunction =
            { Index = 0
              Name = "reinterpret_duplicate"
              Signature =
                { Parameters = [ ValType.I32 ]
                  Results = [ ValType.I32 ] }
              Body =
                [ LocalGet(local 0 ValType.I32)
                  Reinterpret(ValType.I32, ValType.F32)
                  Drop ValType.F32
                  LocalGet(local 0 ValType.I32)
                  Reinterpret(ValType.I32, ValType.F32)
                  Drop ValType.F32
                  LocalGet(local 0 ValType.I32)
                  FunctionReturn(Some ValType.I32) ]
              Locals = [] }

        let transformedReinterpret, reinterpretChanges =
            ForgeGvn.eliminate reinterpretFunction

        Assert.True(reinterpretChanges >= 1)

        Assert.True(
            transformedReinterpret.Locals
            |> List.exists (fun local -> local.Type = ValType.F32)
        )

        let stringEqualFunction =
            { Index = 0
              Name = "string_equal_duplicate"
              Signature =
                { Parameters = [ ValType.I32; ValType.I32 ]
                  Results = [ ValType.I32 ] }
              Body =
                [ LocalGet(local 0 ValType.I32)
                  LocalGet(local 1 ValType.I32)
                  StringEqual
                  Drop ValType.I32
                  LocalGet(local 0 ValType.I32)
                  LocalGet(local 1 ValType.I32)
                  StringEqual
                  Drop ValType.I32
                  LocalGet(local 0 ValType.I32)
                  FunctionReturn(Some ValType.I32) ]
              Locals = [] }

        let transformedString, stringChanges = ForgeGvn.eliminate stringEqualFunction
        Assert.True(stringChanges >= 1)
        Assert.True(transformedString.Locals |> List.exists (fun local -> local.Type = ValType.I32))

    [<Fact>]
    let ``ForgeSsa resolves loop-carried PHIs and ForgeValues models CFG stacks`` () =
        let ir =
            WasmCompiler.lower
                "export fn sum(n: int): int { var total: int = 0; var i: int = 0; while (i < n) { if (i % 2 == 0) { total += i; } else { total += i + 1; } i += 1; } return total; } fn main() { }"
            |> TestHelpers.unwrap

        let function' = ir.Functions |> List.find (fun function' -> function'.Name = "sum")
        let ssa = function' |> ForgeUseDef.analyze |> ForgeSsa.build

        Assert.Equal(0, ssa.UnresolvedUses)

        Assert.True(
            ssa.Phis
            |> List.exists (fun phi ->
                match phi.Incoming with
                | Some incoming -> incoming.Length >= 2
                | None -> false)
        )

        let values = ForgeValues.analyzeWithSsa function' ssa
        Assert.Equal(0, values.UnresolvedOperands)
        Assert.Equal(0, values.UnsupportedInstructions)

    [<Fact>]
    let ``ForgeValues creates stack PHIs at IfValue merges`` () =
        let function' =
            { Index = 0
              Name = "if_value"
              Signature =
                { Parameters = []
                  Results = [ ValType.I32 ] }
              Body =
                [ WasmInstruction.Constant(WasmConstant.I32 0)
                  IfValue(
                      ValType.I32,
                      [ WasmInstruction.Constant(WasmConstant.I32 1) ],
                      [ WasmInstruction.Constant(WasmConstant.I32 2) ]
                  )
                  FunctionReturn(Some ValType.I32) ]
              Locals = [] }

        let ssa = function' |> ForgeUseDef.analyze |> ForgeSsa.build
        let values = ForgeValues.analyzeWithSsa function' ssa

        let stackPhis =
            values.Values
            |> List.filter (fun value ->
                match value.Kind with
                | ForgeValues.StackPhi -> true
                | _ -> false)

        Assert.True(stackPhis.Length >= 1)
        Assert.Equal(0, values.UnresolvedOperands)
        Assert.Equal(0, values.UnsupportedInstructions)

        for phi in stackPhis do
            Assert.True(phi.Operands.Length >= 2)
            Assert.True(phi.Operands |> List.forall Option.isSome)

    [<Fact>]
    let ``range analysis removes checked loop increments for affine bounds`` () =
        let ir =
            WasmCompiler.lower
                "fn main() { const t: table<int> = {1, 2}; for (var k: int = 0; k + 1 <= t.Length; k += 1) { } }"
            |> TestHelpers.unwrap

        let forBlock =
            flatten ir.Functions.Head.Body
            |> List.tryPick (function
                | ForBlock(condition, body, step) -> Some(condition, body, step)
                | _ -> None)

        match forBlock with
        | Some(_, _, step) ->
            Assert.True(
                step
                |> List.exists (function
                    | Numeric(ValType.I32, NumericOp.Add) -> true
                    | _ -> false)
            )

            Assert.False(
                step
                |> List.exists (function
                    | Numeric(ValType.I32, NumericOp.CheckedAdd) -> true
                    | _ -> false)
            )
        | None -> failwith "Expected a for loop"

    [<Fact>]
    let ``ForgeCfg builds blocks and dominators for structured control flow`` () =
        let ir =
            WasmCompiler.lower
                "fn main() { var total: int = 0; for (var i: int = 0; i < 3; i += 1) { if (i > 0) { total += i; } } }"
            |> TestHelpers.unwrap

        let cfg = ForgeCfg.build ir.Functions.Head
        Assert.True(cfg.Blocks.Length >= 5)

        let reachable = ForgeCfg.reachableBlocks cfg
        Assert.True(Set.contains cfg.Entry reachable)

        let dominators = ForgeCfg.computeDominators cfg

        for block in reachable do
            Assert.True(Set.contains cfg.Entry dominators.[block])

    [<Fact>]
    let ``ForgeUseDef tracks reaching local definitions across branches`` () =
        let ir =
            WasmCompiler.lowerWithOptions
                { YenForge.defaultOptions with
                    Level = YenForge.OptimizationLevel.O0 }
                "export fn choose(flag: bool) { var x: int = 1; if (flag) { x = 2; } const y: int = x; } fn main() { }"
            |> TestHelpers.unwrap

        let choose = ir.Functions |> List.find (fun function' -> function'.Name = "choose")

        let analysis = ForgeUseDef.analyze choose
        let xDefinitions = ForgeUseDef.definitionsForLocal analysis 1
        let xUses = ForgeUseDef.usesForLocal analysis 1

        Assert.True(xDefinitions.Length >= 2)
        Assert.True(xUses.Length >= 1)

        let lastUse = List.last xUses
        Assert.True(lastUse.ReachingDefinitions.Length >= 2)

        let ssa = ForgeSsa.build analysis
        Assert.True(ssa.Phis.Length >= 1)

        Assert.True(
            ssa.Phis
            |> List.exists (fun phi ->
                ssa.Uses
                |> List.exists (fun localUse -> localUse.LocalIndex = 1 && localUse.Value = Some phi.ValueId))
        )

    [<Fact>]
    let ``ForgeValues assigns explicit value ids and operand edges`` () =
        let ir =
            WasmCompiler.lower "export fn calc(a: int, b: int): int { return a + b * 2; } fn main() { }"
            |> TestHelpers.unwrap

        let calc = ir.Functions |> List.find (fun function' -> function'.Name = "calc")

        let result = ForgeValues.analyze calc

        let numericValues =
            result.Values
            |> List.filter (fun value ->
                match value.Kind with
                | ForgeValues.Numeric _ -> true
                | _ -> false)

        Assert.True(numericValues.Length >= 2)

        for value in numericValues do
            Assert.True(value.Operands.Length = 2)
            Assert.True(value.Operands |> List.forall Option.isSome)

        Assert.True(result.UnresolvedOperands = 0)

    [<Fact>]
    let ``ForgeValues links local reads to ForgeSsa values`` () =
        let ir =
            WasmCompiler.lowerWithOptions
                { YenForge.defaultOptions with
                    Level = YenForge.OptimizationLevel.O0 }
                "export fn choose(flag: bool) { var x: int = 1; if (flag) { x = 2; } const y: int = x; } fn main() { }"
            |> TestHelpers.unwrap

        let choose = ir.Functions |> List.find (fun function' -> function'.Name = "choose")

        let ssa = choose |> ForgeUseDef.analyze |> ForgeSsa.build
        let values = ForgeValues.analyzeWithSsa choose ssa

        let localReadsOfX =
            values.Values
            |> List.filter (fun value ->
                match value.Kind with
                | ForgeValues.LocalRead 1 -> true
                | _ -> false)

        Assert.True(
            localReadsOfX
            |> List.exists (fun value ->
                match value.SsaValue with
                | Some valueId -> ssa.Phis |> List.exists (fun phi -> phi.ValueId = valueId)
                | None -> false)
        )

    [<Fact>]
    let ``ForgeValueNumbering finds equivalent values across branches`` () =
        let ir =
            WasmCompiler.lower
                "export fn calc(a: int, b: int, flag: bool): int { if (flag) { return a + b; } return a + b; } fn main() { }"
            |> TestHelpers.unwrap

        let calc = ir.Functions |> List.find (fun function' -> function'.Name = "calc")

        let ssa = calc |> ForgeUseDef.analyze |> ForgeSsa.build
        let values = ForgeValues.analyzeWithSsa calc ssa
        let numbered = ForgeValueNumbering.number values

        Assert.True(numbered.Redundant >= 1)
        Assert.True(numbered.Numbers |> List.exists (fun number -> number.FirstValue.IsSome))

    [<Fact>]
    let ``YenForge exposes value-numbering analysis metrics`` () =
        let ir =
            WasmCompiler.lower
                "export fn calc(a: int, b: int, flag: bool): int { if (flag) { return a + b; } return a + b; } fn main() { }"
            |> TestHelpers.unwrap

        let analysis = YenForge.analyzeFunctions ir.Functions

        Assert.True(analysis.Totals.Values > 0)
        Assert.True(analysis.Totals.RedundantValueNumbers >= 1)
        Assert.Contains("calc:", YenForge.formatAnalysisTrace analysis)

    [<Fact>]
    let ``ForgeValueNumbering finds safe dominator elimination candidates`` () =
        let ir =
            WasmCompiler.lowerWithOptions
                { YenForge.defaultOptions with
                    Level = YenForge.OptimizationLevel.O1 }
                "@UncheckedArithmetic; export fn calc(a: int, b: int, flag: bool): int { const base: int = a + b; if (flag) { return a + b; } return base; } fn main() { }"
            |> TestHelpers.unwrap

        let calc = ir.Functions |> List.find (fun function' -> function'.Name = "calc")

        let ssa = calc |> ForgeUseDef.analyze |> ForgeSsa.build
        let values = ForgeValues.analyzeWithSsa calc ssa
        let numbered = ForgeValueNumbering.number values
        let candidates = ForgeValueNumbering.eliminationCandidates calc values numbered

        Assert.True(
            candidates.Length >= 1,
            "candidates="
            + string candidates.Length
            + ", redundant="
            + string numbered.Redundant
        )

        Assert.True(candidates.Head.FirstValueId <> candidates.Head.DuplicateValueId)
        Assert.True(candidates.Head.OperandCount = 2)

    [<Fact>]
    let ``ForgeGvn materializes a dominated duplicate with a scratch local`` () =
        let ir =
            WasmCompiler.lowerWithOptions
                { YenForge.defaultOptions with
                    Level = YenForge.OptimizationLevel.O1 }
                "@UncheckedArithmetic; export fn calc(a: int, b: int, flag: bool): int { const base: int = a + b; if (flag) { return a + b; } return base; } fn main() { }"
            |> TestHelpers.unwrap

        let calc = ir.Functions |> List.find (fun function' -> function'.Name = "calc")

        let transformed, changes = ForgeGvn.eliminate calc

        Assert.True(changes >= 1)
        Assert.True(transformed.Locals.Length > calc.Locals.Length)

    [<Fact>]
    let ``ForgeMemory expands and deduplicates unchecked table accesses`` () =
        let ir =
            WasmCompiler.lowerWithOptions
                { YenForge.defaultOptions with
                    Level = YenForge.OptimizationLevel.O0 }
                "@UncheckedTables; fn main() { const items: table<int> = {1, 2, 3}; const first: int = items:Get(0); const second: int = items:Get(0); }"
            |> TestHelpers.unwrap

        let main = ir.Functions |> List.find (fun function' -> function'.Name = "main")
        let optimized, changes = ForgeMemory.optimize main
        let operations = flatten optimized.Body

        Assert.True(changes > 0)

        Assert.DoesNotContain(
            operations,
            function
            | TableGetInlineUnchecked _ -> true
            | _ -> false
        )

    [<Fact>]
    let ``ForgeMemory keeps load CSE across non-overlapping stores to the same base`` () =
        let baseLocal = { Index = 0; Type = ValType.I32 }

        let function' =
            { Index = 0
              Name = "memory"
              Signature =
                { Parameters = [ ValType.I32; ValType.I32 ]
                  Results = [] }
              Body =
                [ LocalGet baseLocal
                  WasmInstruction.Constant(WasmConstant.I32 1)
                  Store(ValType.I32, 8)
                  LocalGet baseLocal
                  LoadNonNull(ValType.I32, 4)
                  LocalGet baseLocal
                  LoadNonNull(ValType.I32, 4) ]
              Locals = [] }

        let optimized, changes = ForgeMemory.optimize function'

        let loads =
            flatten optimized.Body
            |> List.filter (function
                | LoadNonNull _ -> true
                | _ -> false)

        Assert.True(changes > 0)
        Assert.Equal(1, loads.Length)
        Assert.Equal(1, optimized.Locals.Length)

    [<Fact>]
    let ``ForgeMemory invalidates overlapping loads and forwards the later store`` () =
        let baseLocal = { Index = 0; Type = ValType.I32 }
        let valueLocal = { Index = 1; Type = ValType.I32 }

        let function' =
            { Index = 0
              Name = "memory"
              Signature =
                { Parameters = [ ValType.I32; ValType.I32 ]
                  Results = [] }
              Body =
                [ LocalGet baseLocal
                  LocalGet valueLocal
                  Store(ValType.I32, 4)
                  LocalGet baseLocal
                  LoadNonNull(ValType.I32, 4) ]
              Locals = [] }

        let optimized, changes = ForgeMemory.optimize function'

        Assert.True(changes > 0)
        Assert.Empty(optimized.Locals)

        Assert.DoesNotContain(
            flatten optimized.Body,
            function
            | LoadNonNull _ -> true
            | _ -> false
        )

    [<Fact>]
    let ``ForgeLoops unrolls a small loop without loop control`` () =
        let ir =
            WasmCompiler.lowerWithOptions
                { YenForge.defaultOptions with
                    Level = YenForge.OptimizationLevel.O0 }
                "fn main() { var sum: int = 0; for (var i: int = 0; i < 100; i += 1) { sum = sum + i; } }"
            |> TestHelpers.unwrap

        let main = ir.Functions |> List.find (fun function' -> function'.Name = "main")
        let optimized = ForgeLoops.optimize main

        let unrolled =
            flatten optimized.Body
            |> List.exists (function
                | WhileBlock(_, body) ->
                    flatten body
                    |> List.exists (function
                        | IfBlock _ -> true
                        | _ -> false)
                | _ -> false)

        Assert.True(unrolled)
