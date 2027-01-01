namespace Yenscript.Core

/// Serializes typed WASM IR to WAT; never reads source AST or files.
module WasmEmitter =
    let private valueType =
        function
        | ValType.I32 -> "i32"
        | ValType.F32 -> "f32"

    let private opcode typ operation =
        match typ, operation with
        | ValType.I32, NumericOp.Add -> "i32.add"
        | ValType.I32, NumericOp.Subtract -> "i32.sub"
        | ValType.I32, NumericOp.Multiply -> "i32.mul"
        | ValType.I32, NumericOp.Divide -> "i32.div_s"
        | ValType.I32, NumericOp.Remainder -> "i32.rem_s"
        | ValType.I32, NumericOp.UnsignedDivide -> "i32.div_u"
        | ValType.I32, NumericOp.UnsignedRemainder -> "i32.rem_u"
        | ValType.I32, NumericOp.Equal -> "i32.eq"
        | ValType.I32, NumericOp.NotEqual -> "i32.ne"
        | ValType.I32, NumericOp.LessThan -> "i32.lt_s"
        | ValType.I32, NumericOp.GreaterThan -> "i32.gt_s"
        | ValType.I32, NumericOp.LessOrEqual -> "i32.le_s"
        | ValType.I32, NumericOp.GreaterOrEqual -> "i32.ge_s"
        | ValType.I32, NumericOp.UnsignedLessThan -> "i32.lt_u"
        | ValType.I32, NumericOp.UnsignedLessOrEqual -> "i32.le_u"
        | ValType.I32, NumericOp.UnsignedGreaterOrEqual -> "i32.ge_u"
        | ValType.I32, NumericOp.UnsignedGreaterThan -> "i32.gt_u"
        | ValType.I32, NumericOp.BitwiseOr -> "i32.or"
        | ValType.I32, NumericOp.BitwiseAnd -> "i32.and"
        | ValType.I32, NumericOp.BitwiseXor -> "i32.xor"
        | ValType.I32, NumericOp.ShiftLeft -> "i32.shl"
        | ValType.I32, NumericOp.ShiftRight -> "i32.shr_s"
        | ValType.I32, NumericOp.UnsignedShiftRight -> "i32.shr_u"
        | ValType.I32, NumericOp.IsZero -> "i32.eqz"
        | ValType.F32, NumericOp.Add -> "f32.add"
        | ValType.F32, NumericOp.Subtract -> "f32.sub"
        | ValType.F32, NumericOp.Multiply -> "f32.mul"
        | ValType.F32, NumericOp.Divide -> "f32.div"
        | ValType.F32, NumericOp.Equal -> "f32.eq"
        | ValType.F32, NumericOp.NotEqual -> "f32.ne"
        | ValType.F32, NumericOp.LessThan -> "f32.lt"
        | ValType.F32, NumericOp.GreaterThan -> "f32.gt"
        | ValType.F32, NumericOp.LessOrEqual -> "f32.le"
        | ValType.F32, NumericOp.GreaterOrEqual -> "f32.ge"
        | ValType.F32, NumericOp.Negate -> "f32.neg"
        | _ -> invalidArg "operation" "This numeric operation has no opcode for the selected machine type"

    let private constant =
        function
        | WasmConstant.I32 n -> "i32.const " + n.ToString(System.Globalization.CultureInfo.InvariantCulture)
        | WasmConstant.F32 n ->
            let text =
                if System.Single.IsNaN n then
                    "nan"
                elif System.Single.IsPositiveInfinity n then
                    "inf"
                elif System.Single.IsNegativeInfinity n then
                    "-inf"
                else
                    n.ToString("R", System.Globalization.CultureInfo.InvariantCulture)

            "f32.const " + text

    let private globalLabel (stateGlobal: WasmGlobal) = "$" + stateGlobal.Name

    let private parameters signature =
        signature.Parameters
        |> List.map (fun t -> " (param " + valueType t + ")")
        |> String.concat ""

    let private results signature =
        signature.Results
        |> List.map (fun t -> " (result " + valueType t + ")")
        |> String.concat ""

    let emit (ir: WasmModule) =
        let directBuiltinName hostIndex =
            ir.Hosts
            |> List.tryFind (fun host -> host.Index = hostIndex && host.Module = "__yenscript")
            |> Option.map (fun host ->
                if not ir.AutomaticOwnership && host.Name = "concat_append" then
                    "concat"
                else
                    host.Name)

        let rec usesF32TableSet instructions =
            instructions
            |> List.exists (function
                | TableSet ValType.F32 -> true
                | IfValue(_, yes, no)
                | IfBlock(yes, no) -> usesF32TableSet yes || usesF32TableSet no
                | WhileBlock(condition, body) -> usesF32TableSet condition || usesF32TableSet body
                | ForBlock(condition, body, step) ->
                    usesF32TableSet condition || usesF32TableSet body || usesF32TableSet step
                | NewTable(_, _, elements) -> elements |> List.exists usesF32TableSet
                | NewManagedTable(_, _, elements) -> elements |> List.exists usesF32TableSet
                | NewRecord(_, fields)
                | NewManagedRecord(_, fields) -> fields |> List.exists (fun (_, body) -> usesF32TableSet body)
                | NewRecordTable(_, _, elements)
                | NewManagedRecordTable(_, _, elements) ->
                    elements |> List.exists (List.exists (fun (_, body) -> usesF32TableSet body))
                | _ -> false)

        let needsF32TableSet = ir.Functions |> List.exists (fun f -> usesF32TableSet f.Body)

        let rec usesCheckedInt instructions =
            instructions
            |> List.exists (function
                | Numeric(ValType.I32, NumericOp.CheckedAdd)
                | Numeric(ValType.I32, NumericOp.CheckedSubtract)
                | Numeric(ValType.I32, NumericOp.CheckedMultiply)
                | Numeric(ValType.I32, NumericOp.CheckedUnsignedAdd)
                | Numeric(ValType.I32, NumericOp.CheckedUnsignedSubtract)
                | Numeric(ValType.I32, NumericOp.CheckedUnsignedMultiply) -> true
                | IfValue(_, yes, no)
                | IfBlock(yes, no) -> usesCheckedInt yes || usesCheckedInt no
                | WhileBlock(condition, body) -> usesCheckedInt condition || usesCheckedInt body
                | ForBlock(condition, body, step) ->
                    usesCheckedInt condition || usesCheckedInt body || usesCheckedInt step
                | NewTable(_, _, elements) -> elements |> List.exists usesCheckedInt
                | NewManagedTable(_, _, elements) -> elements |> List.exists usesCheckedInt
                | NewRecord(_, fields)
                | NewManagedRecord(_, fields) -> fields |> List.exists (fun (_, body) -> usesCheckedInt body)
                | NewRecordTable(_, _, elements)
                | NewManagedRecordTable(_, _, elements) ->
                    elements |> List.exists (List.exists (fun (_, body) -> usesCheckedInt body))
                | _ -> false)

        let needsCheckedInt = ir.Functions |> List.exists (fun f -> usesCheckedInt f.Body)

        let rec usesShift instructions =
            instructions
            |> List.exists (function
                | Numeric(ValType.I32, NumericOp.ShiftLeft)
                | Numeric(ValType.I32, NumericOp.ShiftRight)
                | Numeric(ValType.I32, NumericOp.UnsignedShiftRight) -> true
                | IfValue(_, yes, no)
                | IfBlock(yes, no) -> usesShift yes || usesShift no
                | WhileBlock(condition, body) -> usesShift condition || usesShift body
                | ForBlock(condition, body, step) -> usesShift condition || usesShift body || usesShift step
                | NewTable(_, _, elements) -> elements |> List.exists usesShift
                | NewManagedTable(_, _, elements) -> elements |> List.exists usesShift
                | NewRecord(_, fields)
                | NewManagedRecord(_, fields) -> fields |> List.exists (fun (_, body) -> usesShift body)
                | NewRecordTable(_, _, elements)
                | NewManagedRecordTable(_, _, elements) ->
                    elements |> List.exists (List.exists (fun (_, body) -> usesShift body))
                | _ -> false)

        let needsShiftRangeCheck = ir.Functions |> List.exists (fun f -> usesShift f.Body)

        let rec containsInstruction predicate instructions =
            instructions
            |> List.exists (function
                | instruction when predicate instruction -> true
                | IfValue(_, yes, no)
                | IfBlock(yes, no) -> containsInstruction predicate yes || containsInstruction predicate no
                | WhileBlock(condition, body) ->
                    containsInstruction predicate condition || containsInstruction predicate body
                | ForBlock(condition, body, step) ->
                    containsInstruction predicate condition
                    || containsInstruction predicate body
                    || containsInstruction predicate step
                | NewTable(_, _, elements)
                | NewManagedTable(_, _, elements) -> elements |> List.exists (containsInstruction predicate)
                | NewRecord(_, fields)
                | NewManagedRecord(_, fields) ->
                    fields |> List.exists (fun (_, body) -> containsInstruction predicate body)
                | NewRecordTable(_, _, elements)
                | NewManagedRecordTable(_, _, elements) ->
                    elements
                    |> List.exists (List.exists (fun (_, body) -> containsInstruction predicate body))
                | _ -> false)

        let usesInstruction predicate =
            ir.Functions |> List.exists (fun f -> containsInstruction predicate f.Body)

        let needsTableRemove =
            usesInstruction (function
                | TableRemove _ -> true
                | _ -> false)

        let needsTableCopy =
            usesInstruction (function
                | TableCopyPayload _ -> true
                | _ -> false)

        let needsSliceCreate =
            usesInstruction (function
                | SliceCreateAuto _
                | SliceCreateManual _ -> true
                | _ -> false)

        let needsSliceRelease =
            usesInstruction (function
                | SliceRelease _ -> true
                | _ -> false)

        let needsSaturatingArithmetic =
            usesInstruction (function
                | Numeric(ValType.I32, NumericOp.SaturatingAddSigned)
                | Numeric(ValType.I32, NumericOp.SaturatingSubtractSigned)
                | Numeric(ValType.I32, NumericOp.SaturatingMultiplySigned)
                | Numeric(ValType.I32, NumericOp.SaturatingAddUnsigned)
                | Numeric(ValType.I32, NumericOp.SaturatingSubtractUnsigned)
                | Numeric(ValType.I32, NumericOp.SaturatingMultiplyUnsigned) -> true
                | _ -> false)

        let saturatingHelpers =
            """
  (func $saturating_add_s (param $a i32) (param $b i32) (result i32)
    (local $r i64)
    (local.set $r (i64.add (i64.extend_i32_s (local.get $a)) (i64.extend_i32_s (local.get $b))))
    (local.set $r (select (i64.const 2147483647) (local.get $r)
      (i64.gt_s (local.get $r) (i64.const 2147483647))))
    (local.set $r (select (i64.const -2147483648) (local.get $r)
      (i64.lt_s (local.get $r) (i64.const -2147483648))))
    (i32.wrap_i64 (local.get $r)))
  (func $saturating_sub_s (param $a i32) (param $b i32) (result i32)
    (local $r i64)
    (local.set $r (i64.sub (i64.extend_i32_s (local.get $a)) (i64.extend_i32_s (local.get $b))))
    (local.set $r (select (i64.const 2147483647) (local.get $r)
      (i64.gt_s (local.get $r) (i64.const 2147483647))))
    (local.set $r (select (i64.const -2147483648) (local.get $r)
      (i64.lt_s (local.get $r) (i64.const -2147483648))))
    (i32.wrap_i64 (local.get $r)))
  (func $saturating_mul_s (param $a i32) (param $b i32) (result i32)
    (local $r i64)
    (local.set $r (i64.mul (i64.extend_i32_s (local.get $a)) (i64.extend_i32_s (local.get $b))))
    (local.set $r (select (i64.const 2147483647) (local.get $r)
      (i64.gt_s (local.get $r) (i64.const 2147483647))))
    (local.set $r (select (i64.const -2147483648) (local.get $r)
      (i64.lt_s (local.get $r) (i64.const -2147483648))))
    (i32.wrap_i64 (local.get $r)))
  (func $saturating_add_u (param $a i32) (param $b i32) (result i32)
    (local $r i64)
    (local.set $r (i64.add (i64.extend_i32_u (local.get $a)) (i64.extend_i32_u (local.get $b))))
    (local.set $r (select (i64.const 4294967295) (local.get $r)
      (i64.gt_u (local.get $r) (i64.const 4294967295))))
    (i32.wrap_i64 (local.get $r)))
  (func $saturating_sub_u (param $a i32) (param $b i32) (result i32)
    (local $r i64)
    (local.set $r (i64.sub (i64.extend_i32_u (local.get $a)) (i64.extend_i32_u (local.get $b))))
    (local.set $r (select (i64.const 0) (local.get $r)
      (i64.gt_u (local.get $r) (i64.const 4294967295))))
    (i32.wrap_i64 (local.get $r)))
  (func $saturating_mul_u (param $a i32) (param $b i32) (result i32)
    (local $r i64)
    (local.set $r (i64.mul (i64.extend_i32_u (local.get $a)) (i64.extend_i32_u (local.get $b))))
    (local.set $r (select (i64.const 4294967295) (local.get $r)
      (i64.gt_u (local.get $r) (i64.const 4294967295))))
    (i32.wrap_i64 (local.get $r)))
"""

        let checkedScratchBase = ref -1

        let debugName (name: string) =
            name
            |> Seq.map (fun character ->
                if System.Char.IsLetterOrDigit character || character = '_' then
                    character
                else
                    '_')
            |> Seq.toArray
            |> System.String

        let functionLabels =
            ir.Functions
            |> List.map (fun fn ->
                let name = debugName fn.Name
                let label = "$f" + string fn.Index + (if name = "" then "" else "_" + name)
                fn.Index, label)
            |> Map.ofList

        let functionLabel index =
            Map.tryFind index functionLabels |> Option.defaultValue ("$f" + string index)

        let rec render instructions =
            instructions
            |> List.map (function
                | SourcePoint span ->
                    "    nop ;; ys:"
                    + string span.Start.Line
                    + ":"
                    + string span.Start.Column
                    + ":"
                    + string span.End.Line
                    + ":"
                    + string span.End.Column
                | SourceFile reference ->
                    let encoded =
                        System.Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(reference))

                    "    nop ;; ysfile:" + encoded
                | Constant value -> "    " + constant value
                | LocalGet local -> "    local.get " + string local.Index
                | LocalSet local -> "    local.set " + string local.Index
                | LocalTee local -> "    local.tee " + string local.Index
                | GlobalGet stateGlobal -> "    global.get " + globalLabel stateGlobal
                | GlobalSet stateGlobal -> "    global.set " + globalLabel stateGlobal
                | Numeric(ValType.I32, NumericOp.CheckedAdd) when checkedScratchBase.Value >= 0 ->
                    let s1 = string checkedScratchBase.Value
                    let s2 = string (checkedScratchBase.Value + 1)
                    let s3 = string (checkedScratchBase.Value + 2)

                    "    local.set "
                    + s1
                    + "\n    local.set "
                    + s2
                    + "\n    local.get "
                    + s2
                    + "\n    local.get "
                    + s1
                    + "\n    i32.add\n    local.set "
                    + s3
                    + "\n    local.get "
                    + s2
                    + "\n    local.get "
                    + s3
                    + "\n    i32.xor\n    local.get "
                    + s1
                    + "\n    local.get "
                    + s3
                    + "\n    i32.xor\n    i32.and\n    i32.const 0\n    i32.lt_s\n    if\n      unreachable\n    end\n    local.get "
                    + s3
                | Numeric(ValType.I32, NumericOp.CheckedSubtract) when checkedScratchBase.Value >= 0 ->
                    let s1 = string checkedScratchBase.Value
                    let s2 = string (checkedScratchBase.Value + 1)
                    let s3 = string (checkedScratchBase.Value + 2)

                    "    local.set "
                    + s1
                    + "\n    local.set "
                    + s2
                    + "\n    local.get "
                    + s2
                    + "\n    local.get "
                    + s1
                    + "\n    i32.sub\n    local.set "
                    + s3
                    + "\n    local.get "
                    + s2
                    + "\n    local.get "
                    + s1
                    + "\n    i32.xor\n    local.get "
                    + s2
                    + "\n    local.get "
                    + s3
                    + "\n    i32.xor\n    i32.and\n    i32.const 0\n    i32.lt_s\n    if\n      unreachable\n    end\n    local.get "
                    + s3
                | Numeric(ValType.I32, NumericOp.CheckedMultiply) when checkedScratchBase.Value >= 0 ->
                    let s1 = string checkedScratchBase.Value
                    let s2 = string (checkedScratchBase.Value + 1)
                    let s3 = string (checkedScratchBase.Value + 2)

                    "    local.set "
                    + s1
                    + "\n    local.set "
                    + s2
                    + "\n    local.get "
                    + s2
                    + "\n    local.get "
                    + s1
                    + "\n    i32.mul\n    local.set "
                    + s3
                    + "\n    local.get "
                    + s2
                    + "\n    i64.extend_i32_s\n    local.get "
                    + s1
                    + "\n    i64.extend_i32_s\n    i64.mul\n    local.get "
                    + s3
                    + "\n    i64.extend_i32_s\n    i64.ne\n    if\n      unreachable\n    end\n    local.get "
                    + s3
                | Numeric(ValType.I32, NumericOp.CheckedAdd) -> "    call $checked_add"
                | Numeric(ValType.I32, NumericOp.CheckedSubtract) -> "    call $checked_sub"
                | Numeric(ValType.I32, NumericOp.CheckedMultiply) -> "    call $checked_mul"
                | Numeric(ValType.I32, NumericOp.CheckedUnsignedAdd) -> "    call $checked_uint_add"
                | Numeric(ValType.I32, NumericOp.CheckedUnsignedSubtract) -> "    call $checked_uint_sub"
                | Numeric(ValType.I32, NumericOp.CheckedUnsignedMultiply) -> "    call $checked_uint_mul"
                | Numeric(ValType.I32, NumericOp.SaturatingAddSigned) -> "    call $saturating_add_s"
                | Numeric(ValType.I32, NumericOp.SaturatingSubtractSigned) -> "    call $saturating_sub_s"
                | Numeric(ValType.I32, NumericOp.SaturatingMultiplySigned) -> "    call $saturating_mul_s"
                | Numeric(ValType.I32, NumericOp.SaturatingAddUnsigned) -> "    call $saturating_add_u"
                | Numeric(ValType.I32, NumericOp.SaturatingSubtractUnsigned) -> "    call $saturating_sub_u"
                | Numeric(ValType.I32, NumericOp.SaturatingMultiplyUnsigned) -> "    call $saturating_mul_u"
                | Numeric(ValType.I32, NumericOp.ShiftLeft) -> "    call $checked_shl"
                | Numeric(ValType.I32, NumericOp.ShiftRight) -> "    call $checked_shr_s"
                | Numeric(ValType.I32, NumericOp.UnsignedShiftRight) -> "    call $checked_shr_u"
                | Numeric(typ, operation) -> "    " + opcode typ operation
                | Reinterpret(sourceType, targetType) ->
                    match sourceType, targetType with
                    | ValType.I32, ValType.F32 -> "    f32.reinterpret_i32"
                    | ValType.F32, ValType.I32 -> "    i32.reinterpret_f32"
                    | _ -> "    nop"
                | Drop _ -> "    drop"
                | HostFunctionCall target ->
                    match directBuiltinName target.Index with
                    | Some name -> "    call $builtin_" + name
                    | None -> "    call $h" + string target.Index
                | FunctionCall target -> "    call " + functionLabel target.Index
                | FunctionReturn _ -> "    return"
                | Unreachable -> "    unreachable"
                | StringEqual -> "    call $builtin_string_equal"
                | TableGet ValType.I32 -> "    call $table_get"
                | TableGet ValType.F32 -> "    call $table_address\n    f32.load"
                | TableSet ValType.I32 -> "    call $table_set"
                | TableSet ValType.F32 -> "    call $table_set_f32"
                | TableGetInline(tableLocal, indexLocal, elementType) ->
                    let load =
                        match elementType with
                        | ValType.I32 -> "i32.load"
                        | ValType.F32 -> "f32.load"

                    "    local.get "
                    + string tableLocal.Index
                    + "\n    i32.eqz\n    if\n      unreachable\n    end\n    local.get "
                    + string indexLocal.Index
                    + "\n    local.get "
                    + string tableLocal.Index
                    + "\n    i32.load\n    i32.ge_u\n    if\n      unreachable\n    end\n    local.get "
                    + string tableLocal.Index
                    + "\n    i32.load offset=8\n    local.get "
                    + string indexLocal.Index
                    + "\n    i32.const 4\n    i32.mul\n    i32.add\n    "
                    + load
                | TableSetInline(tableLocal, indexLocal, valueLocal, elementType) ->
                    let store =
                        match elementType with
                        | ValType.I32 -> "i32.store"
                        | ValType.F32 -> "f32.store"

                    "    local.get "
                    + string tableLocal.Index
                    + "\n    i32.eqz\n    if\n      unreachable\n    end\n    local.get "
                    + string indexLocal.Index
                    + "\n    local.get "
                    + string tableLocal.Index
                    + "\n    i32.load\n    i32.ge_u\n    if\n      unreachable\n    end\n    local.get "
                    + string tableLocal.Index
                    + "\n    i32.load offset=8\n    local.get "
                    + string indexLocal.Index
                    + "\n    i32.const 4\n    i32.mul\n    i32.add\n    local.get "
                    + string valueLocal.Index
                    + "\n    "
                    + store
                | TableGetInlineNonNull(tableLocal, indexLocal, elementType) ->
                    let load =
                        match elementType with
                        | ValType.I32 -> "i32.load"
                        | ValType.F32 -> "f32.load"

                    "    local.get "
                    + string indexLocal.Index
                    + "\n    local.get "
                    + string tableLocal.Index
                    + "\n    i32.load\n    i32.ge_u\n    if\n      unreachable\n    end\n    local.get "
                    + string tableLocal.Index
                    + "\n    i32.load offset=8\n    local.get "
                    + string indexLocal.Index
                    + "\n    i32.const 4\n    i32.mul\n    i32.add\n    "
                    + load
                | TableSetInlineNonNull(tableLocal, indexLocal, valueLocal, elementType) ->
                    let store =
                        match elementType with
                        | ValType.I32 -> "i32.store"
                        | ValType.F32 -> "f32.store"

                    "    local.get "
                    + string indexLocal.Index
                    + "\n    local.get "
                    + string tableLocal.Index
                    + "\n    i32.load\n    i32.ge_u\n    if\n      unreachable\n    end\n    local.get "
                    + string tableLocal.Index
                    + "\n    i32.load offset=8\n    local.get "
                    + string indexLocal.Index
                    + "\n    i32.const 4\n    i32.mul\n    i32.add\n    local.get "
                    + string valueLocal.Index
                    + "\n    "
                    + store
                | TableGetInlineUnchecked(tableLocal, indexLocal, elementType) ->
                    let load =
                        match elementType with
                        | ValType.I32 -> "i32.load"
                        | ValType.F32 -> "f32.load"

                    "    local.get "
                    + string tableLocal.Index
                    + "\n    i32.load offset=8\n    local.get "
                    + string indexLocal.Index
                    + "\n    i32.const 4\n    i32.mul\n    i32.add\n    "
                    + load
                | TableSetInlineUnchecked(tableLocal, indexLocal, valueLocal, elementType) ->
                    let store =
                        match elementType with
                        | ValType.I32 -> "i32.store"
                        | ValType.F32 -> "f32.store"

                    "    local.get "
                    + string tableLocal.Index
                    + "\n    i32.load offset=8\n    local.get "
                    + string indexLocal.Index
                    + "\n    i32.const 4\n    i32.mul\n    i32.add\n    local.get "
                    + string valueLocal.Index
                    + "\n    "
                    + store
                | TableGrow elementSize -> "    i32.const " + string elementSize + "\n    call $table_grow"
                | TableRemove elementSize -> "    i32.const " + string elementSize + "\n    call $table_remove"
                | TableCopyPayload elementSize ->
                    "    i32.const " + string elementSize + "\n    call $table_copy_payload"
                | SliceCreateAuto elementSize -> "    i32.const " + string elementSize + "\n    call $slice_create_auto"
                | SliceCreateManual elementSize ->
                    "    i32.const " + string elementSize + "\n    call $slice_create_manual"
                | SliceRelease elementSize -> "    i32.const " + string elementSize + "\n    call $slice_release"
                | TableResize elementSize -> "    i32.const " + string elementSize + "\n    call $table_resize"
                | TableFreePayload elementSize ->
                    "    i32.const " + string elementSize + "\n    call $table_free_payload"
                | Load(typ, offset) -> "    call $nonnull\n    " + valueType typ + ".load offset=" + string offset
                | LoadNonNull(typ, offset) -> "    " + valueType typ + ".load offset=" + string offset
                | Store(typ, offset) -> "    " + valueType typ + ".store offset=" + string offset
                | NewTable(temp, elementType, elements) ->
                    if temp.Type <> ValType.I32 then
                        invalidArg "temporaryLocal" "Table addresses require an i32 local"

                    let prefix =
                        "    i32.const "
                        + string (16 + 4 * elements.Length)
                        + "\n    call $alloc\n    local.set "
                        + string temp.Index
                        + "\n    local.get "
                        + string temp.Index
                        + "\n    i32.const "
                        + string elements.Length
                        + "\n    i32.store\n    local.get "
                        + string temp.Index
                        + "\n    i32.const "
                        + string elements.Length
                        + "\n    i32.store offset=4\n"
                        + "    local.get "
                        + string temp.Index
                        + "\n    local.get "
                        + string temp.Index
                        + "\n    i32.const 16\n    i32.add\n    i32.store offset=8\n"
                        + "    local.get "
                        + string temp.Index
                        + "\n    i32.const 0\n    i32.store offset=12\n"

                    let stores =
                        elements
                        |> List.mapi (fun index value ->
                            "    local.get "
                            + string temp.Index
                            + "\n"
                            + render value
                            + "\n    "
                            + valueType elementType
                            + ".store offset="
                            + string (16 + index * 4))
                        |> String.concat "\n"

                    prefix + stores + "\n    local.get " + string temp.Index
                | NewManagedTable(temp, elementType, elements) ->
                    if temp.Type <> ValType.I32 then
                        invalidArg "temporaryLocal" "Table addresses require an i32 local"

                    let prefix =
                        "    i32.const "
                        + string (16 + 4 * elements.Length)
                        + "\n    call $managed_alloc\n    local.set "
                        + string temp.Index
                        + "\n    local.get "
                        + string temp.Index
                        + "\n    i32.const "
                        + string elements.Length
                        + "\n    i32.store\n    local.get "
                        + string temp.Index
                        + "\n    i32.const "
                        + string elements.Length
                        + "\n    i32.store offset=4\n"
                        + "    local.get "
                        + string temp.Index
                        + "\n    local.get "
                        + string temp.Index
                        + "\n    i32.const 16\n    i32.add\n    i32.store offset=8\n"
                        + "    local.get "
                        + string temp.Index
                        + "\n    i32.const 0\n    i32.store offset=12\n"

                    let stores =
                        elements
                        |> List.mapi (fun index value ->
                            "    local.get "
                            + string temp.Index
                            + "\n"
                            + render value
                            + "\n    "
                            + valueType elementType
                            + ".store offset="
                            + string (16 + index * 4))
                        |> String.concat "\n"

                    prefix + stores + "\n    local.get " + string temp.Index
                | NewRecord(temp, fields)
                | NewManagedRecord(temp, fields) ->
                    let allocator =
                        match ir.AutomaticOwnership with
                        | true -> "call $managed_alloc"
                        | false -> "call $alloc"

                    let prefix =
                        "    i32.const "
                        + string (4 * fields.Length)
                        + "\n    "
                        + allocator
                        + "\n    local.set "
                        + string temp.Index

                    let stores =
                        fields
                        |> List.mapi (fun index (typ, code) ->
                            "    local.get "
                            + string temp.Index
                            + "\n"
                            + render code
                            + "\n    "
                            + valueType typ
                            + ".store offset="
                            + string (index * 4))
                        |> String.concat "\n"

                    prefix + "\n" + stores + "\n    local.get " + string temp.Index
                | NewRecordTable(temp, fieldTypes, elements)
                | NewManagedRecordTable(temp, fieldTypes, elements) ->
                    let allocator =
                        match ir.AutomaticOwnership with
                        | true -> "call $managed_alloc"
                        | false -> "call $alloc"

                    let elementSize = 4 * fieldTypes.Length

                    let prefix =
                        "    i32.const "
                        + string (16 + elementSize * elements.Length)
                        + "\n    "
                        + allocator
                        + "\n    local.set "
                        + string temp.Index
                        + "\n    local.get "
                        + string temp.Index
                        + "\n    i32.const "
                        + string elements.Length
                        + "\n    i32.store\n    local.get "
                        + string temp.Index
                        + "\n    i32.const "
                        + string elements.Length
                        + "\n    i32.store offset=4\n"
                        + "    local.get "
                        + string temp.Index
                        + "\n    local.get "
                        + string temp.Index
                        + "\n    i32.const 16\n    i32.add\n    i32.store offset=8\n"
                        + "    local.get "
                        + string temp.Index
                        + "\n    i32.const 0\n    i32.store offset=12\n"

                    let stores =
                        elements
                        |> List.mapi (fun elementIndex fields ->
                            fields
                            |> List.mapi (fun fieldIndex (typ, code) ->
                                "    local.get "
                                + string temp.Index
                                + "\n"
                                + render code
                                + "\n    "
                                + valueType typ
                                + ".store offset="
                                + string (16 + elementIndex * elementSize + fieldIndex * 4))
                            |> String.concat "\n")
                        |> String.concat "\n"

                    prefix + "\n" + stores + "\n    local.get " + string temp.Index
                | ManagedRetain -> "    call $managed_retain"
                | ManagedIsUnique -> "    call $managed_is_unique"
                | ManagedDec -> "    call $managed_dec"
                | ManagedRelease -> "    call $managed_release"
                | ManagedFree -> "    call $managed_free"
                | IfValue(typ, yes, no) ->
                    "    if (result "
                    + valueType typ
                    + ")\n"
                    + render yes
                    + "\n    else\n"
                    + render no
                    + "\n    end"
                | IfBlock(yes, no) -> "    if\n" + render yes + "\n    else\n" + render no + "\n    end"
                | WhileBlock(condition, body) ->
                    "    block\n    loop\n"
                    + render condition
                    + "\n    i32.eqz\n    br_if 1\n"
                    + render body
                    + "\n    br 0\n    end\n    end"
                | LoopBreak depth
                | LoopContinue depth -> "    br " + string depth
                | ForBlock(condition, body, step) ->
                    "    block\n    loop\n"
                    + render condition
                    + "\n    i32.eqz\n    br_if 1\n    block\n"
                    + render body
                    + "\n    end\n"
                    + render step
                    + "\n    br 0\n    end\n    end")
            |> String.concat "\n"

        let segments =
            ir.Data
            |> List.map (fun data ->
                let escaped =
                    data.Bytes
                    |> Array.map (fun b -> "\\" + b.ToString("x2", System.Globalization.CultureInfo.InvariantCulture))
                    |> String.concat ""

                "  (data (i32.const " + string data.Offset + ") \"" + escaped + "\")")

        let functions =
            ir.Functions
            |> List.map (fun f ->
                let checkedBase =
                    if usesCheckedInt f.Body then
                        f.Signature.Parameters.Length + f.Locals.Length
                    else
                        -1

                checkedScratchBase.Value <- checkedBase

                let body =
                    let rendered = render f.Body
                    checkedScratchBase.Value <- -1
                    rendered

                let checkedLocals =
                    if checkedBase >= 0 then
                        "    (local i32)\n    (local i32)\n    (local i32)\n"
                    else
                        ""

                "  (func "
                + functionLabel f.Index
                + parameters f.Signature
                + results f.Signature
                + "\n"
                + (f.Locals
                   |> List.map (fun local -> "    (local " + valueType local.Type + ")\n")
                   |> String.concat "")
                + checkedLocals
                + body
                + "\n  )")
            |> String.concat "\n"

        let quote text =
            "\""
            + (System.Text.Encoding.UTF8.GetBytes(text: string)
               |> Array.map (fun b -> "\\" + b.ToString("x2"))
               |> String.concat "")
            + "\""

        let hostImports =
            ir.Hosts
            |> List.filter (fun h -> h.Module <> "__yenscript")
            |> List.map (fun h ->
                "  (import "
                + quote h.Module
                + " "
                + quote h.Name
                + " (func $host"
                + string h.Index
                + parameters h.ImportSignature
                + results h.ImportSignature
                + "))\n")
            |> String.concat ""

        let wrappers =
            ir.Hosts
            |> List.map (fun h ->
                let args =
                    h.Signature.Parameters
                    |> List.mapi (fun i _ ->
                        if Set.contains i h.StringParameters && h.Module <> "__yenscript" then
                            "    local.get "
                            + string i
                            + "\n    call $nonnull\n    i32.load\n    local.get "
                            + string i
                            + "\n    i32.load offset=4"
                        else
                            "    local.get " + string i)
                    |> String.concat "\n"

                "  (func $h"
                + string h.Index
                + parameters h.Signature
                + results h.Signature
                + "\n"
                + args
                + (if h.Module = "__yenscript" then
                       let builtinName =
                           if not ir.AutomaticOwnership && h.Name = "concat_append" then
                               "concat"
                           else
                               h.Name

                       "\n    call $builtin_" + builtinName
                   else
                       "\n    call $host" + string h.Index)
                + ")\n")
            |> String.concat ""

        let consoleReadHost =
            match ir.Hosts |> List.tryFind (fun h -> h.Module = "env" && h.Name = "console_read") with
            | Some host ->
                "  (func $console_read_host (param $ptr i32) (param $capacity i32) (result i32)\n"
                + "    local.get $ptr\n    local.get $capacity\n    call $h"
                + string host.Index
                + ")\n"
            | None ->
                "  (func $console_read_host (param $ptr i32) (param $capacity i32) (result i32)\n"
                + "    i32.const -1)\n"

        let extraHelpers =
            (if needsF32TableSet then
                 "  (func $table_set_f32 (param $p i32) (param $index i32) (param $value f32)\n    local.get $p\n    local.get $index\n    call $table_address\n    local.get $value\n    f32.store)\n"
             else
                 "")
            + (if needsCheckedInt then
                   "  (func $overflow\n    i32.const -2147483648\n    i32.const -1\n    i32.div_s\n    drop)\n"
                   + "  (func $checked_add (param $a i32) (param $b i32) (result i32)\n"
                   + "    (local $r i32)\n"
                   + "    local.get $a\n    local.get $b\n    i32.add\n    local.set $r\n"
                   + "    local.get $a\n    local.get $r\n    i32.xor\n"
                   + "    local.get $b\n    local.get $r\n    i32.xor\n"
                   + "    i32.and\n    i32.const 0\n    i32.lt_s\n"
                   + "    if\n      call $overflow\n    end\n    local.get $r)\n"
                   + "  (func $checked_sub (param $a i32) (param $b i32) (result i32)\n"
                   + "    (local $r i32)\n"
                   + "    local.get $a\n    local.get $b\n    i32.sub\n    local.set $r\n"
                   + "    local.get $a\n    local.get $b\n    i32.xor\n"
                   + "    local.get $a\n    local.get $r\n    i32.xor\n"
                   + "    i32.and\n    i32.const 0\n    i32.lt_s\n"
                   + "    if\n      call $overflow\n    end\n    local.get $r)\n"
                   + "  (func $checked_mul (param $a i32) (param $b i32) (result i32)\n"
                   + "    (local $r i32)\n"
                   + "    local.get $a\n    local.get $b\n    i32.mul\n    local.set $r\n"
                   + "    local.get $a\n    i64.extend_i32_s\n    local.get $b\n    i64.extend_i32_s\n    i64.mul\n"
                   + "    local.get $r\n    i64.extend_i32_s\n    i64.ne\n"
                   + "    if\n      call $overflow\n    end\n    local.get $r)\n"
                   + "  (func $checked_uint_add (param $a i32) (param $b i32) (result i32)\n"
                   + "    (local $r i32)\n"
                   + "    local.get $a\n    local.get $b\n    i32.add\n    local.set $r\n"
                   + "    local.get $r\n    local.get $a\n    i32.lt_u\n"
                   + "    if\n      call $overflow\n    end\n    local.get $r)\n"
                   + "  (func $checked_uint_sub (param $a i32) (param $b i32) (result i32)\n"
                   + "    (local $r i32)\n"
                   + "    local.get $a\n    local.get $b\n    i32.sub\n    local.set $r\n"
                   + "    local.get $a\n    local.get $b\n    i32.lt_u\n"
                   + "    if\n      call $overflow\n    end\n    local.get $r)\n"
                   + "  (func $checked_uint_mul (param $a i32) (param $b i32) (result i32)\n"
                   + "    (local $r i32)\n"
                   + "    local.get $a\n    local.get $b\n    i32.mul\n    local.set $r\n"
                   + "    local.get $a\n    i64.extend_i32_u\n    local.get $b\n    i64.extend_i32_u\n    i64.mul\n"
                   + "    local.get $r\n    i64.extend_i32_u\n    i64.ne\n"
                   + "    if\n      call $overflow\n    end\n    local.get $r)\n"
               else
                   "")
            + (if needsShiftRangeCheck && not needsCheckedInt then
                   "  (func $overflow\n    i32.const -2147483648\n    i32.const -1\n    i32.div_s\n    drop)\n"
               else
                   "")
            + (if needsShiftRangeCheck then
                   "  (func $checked_shl (param $a i32) (param $b i32) (result i32)\n"
                   + "    local.get $b\n    i32.const 0\n    i32.lt_s\n"
                   + "    local.get $b\n    i32.const 31\n    i32.gt_s\n"
                   + "    i32.or\n    if\n      call $overflow\n    end\n"
                   + "    local.get $a\n    local.get $b\n    i32.shl)\n"
                   + "  (func $checked_shr_s (param $a i32) (param $b i32) (result i32)\n"
                   + "    local.get $b\n    i32.const 0\n    i32.lt_s\n"
                   + "    local.get $b\n    i32.const 31\n    i32.gt_s\n"
                   + "    i32.or\n    if\n      call $overflow\n    end\n"
                   + "    local.get $a\n    local.get $b\n    i32.shr_s)\n"
                   + "  (func $checked_shr_u (param $a i32) (param $b i32) (result i32)\n"
                   + "    local.get $b\n    i32.const 0\n    i32.lt_s\n"
                   + "    local.get $b\n    i32.const 31\n    i32.gt_s\n"
                   + "    i32.or\n    if\n      call $overflow\n    end\n"
                   + "    local.get $a\n    local.get $b\n    i32.shr_u)\n"
               else
                   "")
            + (if needsSaturatingArithmetic then saturatingHelpers else "")

        let exportedFunctions =
            ir.Exports
            |> List.map (fun export ->
                "  (export \""
                + export.Name
                + "\" (func "
                + functionLabel export.FunctionIndex
                + "))\n")
            |> String.concat ""

        let heapStart =
            max
                1024
                (ir.Data
                 |> List.fold (fun offset data -> max offset (data.Offset + data.Bytes.Length)) 1024)
            |> fun n -> (n + 7) / 8 * 8

        let builtinFunctions =
            let baseFunctions =
                if ir.AutomaticOwnership then
                    (WasmBuiltins.functions + WasmBuiltins.appendFunction).Replace("call $alloc", "call $managed_alloc")
                else
                    WasmBuiltins.functions

            baseFunctions
            + (if needsTableRemove then
                   WasmBuiltins.tableRemoveFunction
               else
                   "")
            + (if needsTableCopy then
                   WasmBuiltins.tableCopyFunction
               else
                   "")
            + (if needsSliceCreate then
                   WasmBuiltins.sliceCreateFunctions
               else
                   "")
            + (if needsSliceRelease then
                   WasmBuiltins.sliceReleaseFunction
               else
                   "")

        let jsonFunctions =
            let usesJson =
                ir.Hosts
                |> List.exists (fun host -> host.Module = "__yenscript" && host.Name.StartsWith("json_"))

            if not usesJson then
                ""
            elif ir.AutomaticOwnership then
                WasmJson.functions.Replace("call $alloc", "call $managed_alloc")
            else
                WasmJson.functions

        let mapFunctions =
            if
                ir.Hosts
                |> List.exists (fun h -> h.Module = "__yenscript" && h.Name.StartsWith("map_"))
            then
                (if ir.AutomaticOwnership then
                     WasmMaps.managedPrelude
                 else
                     WasmMaps.manualPrelude)
                + WasmMaps.functions
            else
                ""

        let managedRuntime =
            if ir.AutomaticOwnership then
                WasmRuntime.managedRuntime heapStart
            else
                ""

        let randomSeedInit =
            match ir.Hosts |> List.tryFind (fun h -> h.Module = "env" && h.Name = "random_bits") with
            | Some host -> "call $host" + string host.Index + " call $builtin_seed_random "
            | None -> ""

        "(module\n"
        + hostImports
        + "  (memory (export \"memory\") "
        + string ir.MemoryPages
        + ")\n"
        + (ir.Globals
           |> List.map (fun stateGlobal ->
               "  (global "
               + globalLabel stateGlobal
               + " (mut "
               + valueType stateGlobal.Type
               + ") ("
               + constant stateGlobal.Initial
               + "))\n")
           |> String.concat "")
        + "  (func $nonnull (param $p i32) (result i32) local.get $p i32.eqz if unreachable end local.get $p)\n"
        + WasmRuntime.allocator heapStart
        + managedRuntime
        + builtinFunctions
        + jsonFunctions
        + mapFunctions
        + consoleReadHost
        + extraHelpers
        + wrappers
        + functions
        + "\n"
        + exportedFunctions
        + "  (func (export \"_start\") "
        + randomSeedInit
        + "call "
        + functionLabel ir.EntryPoint
        + ")\n"
        + String.concat "\n" segments
        + "\n)\n"

    /// Maps IR-local function indices to binary function indices. The binary
    /// index space starts with imported functions, followed by every defined
    /// function in emission order; only user functions carry `$f<index>` labels.
    let functionIndexRemap (wat: string) : Map<int, int> =
        let mutable imported = 0
        let mutable defined = 0
        let result = System.Collections.Generic.Dictionary<int, int>()
        let prefix = "  (func $f"

        for line in wat.Split('\n') do
            if line.StartsWith("  (import ", System.StringComparison.Ordinal) then
                imported <- imported + 1
            elif line.StartsWith("  (func ", System.StringComparison.Ordinal) then
                if line.StartsWith(prefix, System.StringComparison.Ordinal) then
                    let start = prefix.Length
                    let mutable finish = start

                    while finish < line.Length && System.Char.IsDigit line.[finish] do
                        finish <- finish + 1

                    if
                        finish > start
                        && (finish = line.Length
                            || line.[finish] = '_'
                            || line.[finish] = ' '
                            || line.[finish] = '(')
                    then
                        result.[int (line.Substring(start, finish - start))] <- imported + defined

                defined <- defined + 1

        result |> Seq.map (fun pair -> pair.Key, pair.Value) |> Map.ofSeq
