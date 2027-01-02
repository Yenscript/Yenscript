namespace Yenscript.Core

/// Small, semantics-preserving IR optimizations used before emission.
module WasmOptimizer =
    let rec private cseListWith
        (cache: System.Collections.Generic.Dictionary<string, int * int list>)
        (instructions: WasmInstruction list)
        =

        let encodeType typ =
            match typ with
            | ValType.I32 -> "i"
            | ValType.F32 -> "f"

        let encodeConstant constant =
            match constant with
            | WasmConstant.I32 value -> "i" + string value
            | WasmConstant.F32 value -> "f" + string (System.BitConverter.SingleToInt32Bits value)

        let encodeOp operation =
            match operation with
            | NumericOp.Add -> "add"
            | NumericOp.Subtract -> "sub"
            | NumericOp.Multiply -> "mul"
            | NumericOp.CheckedAdd -> "cadd"
            | NumericOp.CheckedSubtract -> "csub"
            | NumericOp.CheckedMultiply -> "cmul"
            | NumericOp.CheckedUnsignedAdd -> "ucadd"
            | NumericOp.CheckedUnsignedSubtract -> "ucsub"
            | NumericOp.CheckedUnsignedMultiply -> "ucmul"
            | NumericOp.SaturatingAddSigned -> "satadds"
            | NumericOp.SaturatingSubtractSigned -> "satsubs"
            | NumericOp.SaturatingMultiplySigned -> "satmuls"
            | NumericOp.SaturatingAddUnsigned -> "sataddu"
            | NumericOp.SaturatingSubtractUnsigned -> "satsubu"
            | NumericOp.SaturatingMultiplyUnsigned -> "satmulu"
            | NumericOp.Divide -> "div"
            | NumericOp.Remainder -> "rem"
            | NumericOp.UnsignedDivide -> "udiv"
            | NumericOp.UnsignedRemainder -> "urem"
            | NumericOp.Equal -> "eq"
            | NumericOp.NotEqual -> "ne"
            | NumericOp.LessThan -> "lt"
            | NumericOp.GreaterThan -> "gt"
            | NumericOp.LessOrEqual -> "le"
            | NumericOp.GreaterOrEqual -> "ge"
            | NumericOp.UnsignedLessThan -> "ult"
            | NumericOp.UnsignedLessOrEqual -> "ule"
            | NumericOp.UnsignedGreaterOrEqual -> "uge"
            | NumericOp.UnsignedGreaterThan -> "ugt"
            | NumericOp.BitwiseOr -> "or"
            | NumericOp.BitwiseAnd -> "and"
            | NumericOp.BitwiseXor -> "xor"
            | NumericOp.ShiftLeft -> "shl"
            | NumericOp.ShiftRight -> "shr"
            | NumericOp.UnsignedShiftRight -> "shru"
            | NumericOp.IsZero -> "zero"
            | NumericOp.Negate -> "neg"

        let operand (instruction: WasmInstruction) =
            match instruction with
            | LocalGet local -> Some("L" + string local.Index, [ local.Index ])
            | Constant constant -> Some("C" + encodeConstant constant, [])
            | _ -> None

        let invalidateLocal index =
            let remove =
                cache
                |> Seq.choose (fun entry ->
                    let destination, operands = entry.Value

                    if destination = index || List.contains index operands then
                        Some entry.Key
                    else
                        None)
                |> Seq.toList

            for key in remove do
                cache.Remove key |> ignore

        let rec loop accumulated remaining =
            match remaining with
            | first :: second :: Numeric(numericType, numericOp) :: LocalSet destination :: rest ->
                match operand first, operand second with
                | Some(firstKey, firstOperands), Some(secondKey, secondOperands) ->
                    let key =
                        firstKey
                        + "|"
                        + secondKey
                        + "|"
                        + encodeType numericType
                        + "|"
                        + encodeOp numericOp

                    match cache.TryGetValue key with
                    | true, (cachedLocal, _) ->
                        invalidateLocal destination.Index

                        loop
                            (LocalGet
                                { Index = cachedLocal
                                  Type = destination.Type }
                             :: accumulated)
                            rest
                    | _ ->
                        invalidateLocal destination.Index

                        let operands = firstOperands @ secondOperands

                        if not (List.contains destination.Index operands) then
                            cache.[key] <- destination.Index, operands

                        loop
                            (LocalSet destination
                             :: Numeric(numericType, numericOp)
                             :: second
                             :: first
                             :: accumulated)
                            rest
                | _ ->
                    loop
                        (first :: accumulated)
                        (second :: Numeric(numericType, numericOp) :: LocalSet destination :: rest)
            | LocalSet local :: rest
            | LocalTee local :: rest ->
                invalidateLocal local.Index
                loop (List.head remaining :: accumulated) rest
            | LocalGet _ :: rest
            | Constant _ :: rest
            | Numeric _ :: rest -> loop (List.head remaining :: accumulated) rest
            | IfBlock(yes, no) :: rest ->
                let yesCache = System.Collections.Generic.Dictionary<string, int * int list>(cache)

                let noCache = System.Collections.Generic.Dictionary<string, int * int list>(cache)

                let yesCode = cseListWith yesCache yes
                let noCode = cseListWith noCache no

                cache.Clear()

                for KeyValue(key, value) in yesCache do
                    match noCache.TryGetValue key with
                    | true, other when other = value -> cache.[key] <- value
                    | _ -> ()

                loop (IfBlock(yesCode, noCode) :: accumulated) rest
            | IfValue(resultType, yes, no) :: rest ->
                let yesCache = System.Collections.Generic.Dictionary<string, int * int list>(cache)

                let noCache = System.Collections.Generic.Dictionary<string, int * int list>(cache)

                let yesCode = cseListWith yesCache yes
                let noCode = cseListWith noCache no

                cache.Clear()

                for KeyValue(key, value) in yesCache do
                    match noCache.TryGetValue key with
                    | true, other when other = value -> cache.[key] <- value
                    | _ -> ()

                loop (IfValue(resultType, yesCode, noCode) :: accumulated) rest
            | WhileBlock(condition, body) :: rest ->
                let conditionCode =
                    cseListWith (System.Collections.Generic.Dictionary<string, int * int list>(cache)) condition

                let bodyCode =
                    cseListWith (System.Collections.Generic.Dictionary<string, int * int list>(cache)) body

                cache.Clear()
                loop (WhileBlock(conditionCode, bodyCode) :: accumulated) rest
            | ForBlock(condition, body, step) :: rest ->
                let conditionCode =
                    cseListWith (System.Collections.Generic.Dictionary<string, int * int list>(cache)) condition

                let bodyCode =
                    cseListWith (System.Collections.Generic.Dictionary<string, int * int list>(cache)) body

                let stepCode =
                    cseListWith (System.Collections.Generic.Dictionary<string, int * int list>(cache)) step

                cache.Clear()
                loop (ForBlock(conditionCode, bodyCode, stepCode) :: accumulated) rest
            | ((IfBlock _ | IfValue _ | WhileBlock _ | ForBlock _ | NewTable _ | NewManagedTable _ | NewRecord _ | NewManagedRecord _ | NewRecordTable _ | NewManagedRecordTable _) as instruction) :: rest ->
                cache.Clear()
                loop (instruction :: accumulated) rest
            | instruction :: rest -> loop (instruction :: accumulated) rest
            | [] -> List.rev accumulated

        loop [] instructions

    let rec private mapChildren (mapper: WasmInstruction list -> WasmInstruction list) (instruction: WasmInstruction) =
        match instruction with
        | IfBlock(yes, no) -> IfBlock(mapper yes, mapper no)
        | IfValue(resultType, yes, no) -> IfValue(resultType, mapper yes, mapper no)
        | WhileBlock(condition, body) -> WhileBlock(mapper condition, mapper body)
        | ForBlock(condition, body, step) -> ForBlock(mapper condition, mapper body, mapper step)
        | NewTable(temporary, elementType, elements) -> NewTable(temporary, elementType, elements |> List.map mapper)
        | NewManagedTable(temporary, elementType, elements) ->
            NewManagedTable(temporary, elementType, elements |> List.map mapper)
        | NewRecord(temporary, fields) -> NewRecord(temporary, fields |> List.map (fun (typ, body) -> typ, mapper body))
        | NewManagedRecord(temporary, fields) ->
            NewManagedRecord(temporary, fields |> List.map (fun (typ, body) -> typ, mapper body))
        | NewRecordTable(temporary, fieldTypes, elements) ->
            NewRecordTable(temporary, fieldTypes, elements |> List.map (List.map (fun (typ, body) -> typ, mapper body)))
        | NewManagedRecordTable(temporary, fieldTypes, elements) ->
            NewManagedRecordTable(
                temporary,
                fieldTypes,
                elements |> List.map (List.map (fun (typ, body) -> typ, mapper body))
            )
        | other -> other

    let rec private csePass (instructions: WasmInstruction list) =
        let mapped = ResizeArray<WasmInstruction>()

        for instruction in instructions do
            mapped.Add(mapChildren csePass instruction)

        cseListWith (System.Collections.Generic.Dictionary<string, int * int list>()) (List.ofSeq mapped)

    and private peephole (instructions: WasmInstruction list) =
        let pureBooleanOperation operation =
            match operation with
            | NumericOp.Equal
            | NumericOp.NotEqual
            | NumericOp.LessThan
            | NumericOp.GreaterThan
            | NumericOp.LessOrEqual
            | NumericOp.GreaterOrEqual
            | NumericOp.UnsignedLessThan
            | NumericOp.UnsignedLessOrEqual
            | NumericOp.UnsignedGreaterThan
            | NumericOp.UnsignedGreaterOrEqual
            | NumericOp.IsZero -> true
            | _ -> false

        let rec loop accumulated remaining =
            match remaining with
            | LocalTee local :: Constant _ :: Numeric(ValType.I32, operation) :: Drop _ :: LocalGet next :: rest when
                pureBooleanOperation operation && next.Index = local.Index
                ->
                loop (LocalTee local :: accumulated) rest
            | LocalTee local :: Constant _ :: Numeric(ValType.I32, operation) :: Drop _ :: rest when
                pureBooleanOperation operation
                ->
                loop (LocalSet local :: accumulated) rest
            | LocalGet _ :: Constant _ :: Numeric(ValType.I32, operation) :: Drop _ :: rest when
                pureBooleanOperation operation
                ->
                loop accumulated rest
            | LocalGet _ :: LocalGet _ :: Numeric(ValType.I32, operation) :: Drop _ :: rest when
                pureBooleanOperation operation
                ->
                loop accumulated rest
            | LocalTee local :: Numeric(ValType.I32, NumericOp.IsZero) :: Drop _ :: LocalGet next :: rest when
                next.Index = local.Index
                ->
                loop (LocalTee local :: accumulated) rest
            | LocalTee local :: Numeric(ValType.I32, NumericOp.IsZero) :: Drop _ :: rest ->
                loop (LocalSet local :: accumulated) rest
            | LocalGet _ :: Numeric(ValType.I32, NumericOp.IsZero) :: Drop _ :: rest -> loop accumulated rest
            | LocalSet first :: LocalGet second :: rest when first.Index = second.Index ->
                loop (LocalTee first :: accumulated) rest
            | LocalGet first :: LocalSet second :: LocalGet third :: rest when second.Index = third.Index ->
                loop (LocalTee second :: LocalGet first :: accumulated) rest
            | LocalTee local :: Drop typ :: rest when local.Type = typ -> loop (LocalSet local :: accumulated) rest
            | LocalGet first :: LocalTee second :: LocalSet third :: rest when first.Index = third.Index ->
                loop (LocalGet first :: LocalSet second :: accumulated) rest
            | LocalGet first :: LocalSet second :: rest when first.Index = second.Index -> loop accumulated rest
            | Constant constant :: LocalSet first :: LocalGet second :: rest when first.Index = second.Index ->
                loop (LocalTee first :: Constant constant :: accumulated) rest
            | LocalGet local :: Drop typ :: rest when local.Type = typ -> loop accumulated rest
            | Constant _ :: Drop _ :: rest -> loop accumulated rest
            | instruction :: rest -> loop (instruction :: accumulated) rest
            | [] -> List.rev accumulated

        loop [] instructions

    let rec private peepholePass (instructions: WasmInstruction list) =
        instructions |> List.map (mapChildren peepholePass) |> peephole

    let rec private collectReads (reads: Set<int>) (instructions: WasmInstruction list) =
        instructions
        |> List.fold
            (fun state instruction ->
                let addLocal (local: WasmLocal) state = Set.add local.Index state

                match instruction with
                | LocalGet local -> Set.add local.Index state
                | IfBlock(yes, no) -> collectReads (collectReads state yes) no
                | IfValue(_, yes, no) -> collectReads (collectReads state yes) no
                | WhileBlock(condition, body) -> collectReads (collectReads state condition) body
                | ForBlock(condition, body, step) ->
                    collectReads (collectReads (collectReads state condition) body) step
                | NewTable(temporary, _, elements)
                | NewManagedTable(temporary, _, elements) ->
                    elements |> List.fold collectReads state |> addLocal temporary
                | NewRecord(temporary, fields)
                | NewManagedRecord(temporary, fields) ->
                    fields
                    |> List.fold (fun current (_, body) -> collectReads current body) state
                    |> addLocal temporary
                | NewRecordTable(temporary, _, elements)
                | NewManagedRecordTable(temporary, _, elements) ->
                    elements
                    |> List.fold
                        (fun current element ->
                            element |> List.fold (fun inner (_, body) -> collectReads inner body) current)
                        state
                    |> addLocal temporary
                | TableGetInline(tableLocal, indexLocal, _)
                | TableGetInlineNonNull(tableLocal, indexLocal, _)
                | TableGetInlineUnchecked(tableLocal, indexLocal, _) ->
                    state |> addLocal tableLocal |> addLocal indexLocal
                | TableSetInline(tableLocal, indexLocal, valueLocal, _)
                | TableSetInlineNonNull(tableLocal, indexLocal, valueLocal, _)
                | TableSetInlineUnchecked(tableLocal, indexLocal, valueLocal, _) ->
                    state |> addLocal tableLocal |> addLocal indexLocal |> addLocal valueLocal
                | _ -> state)
            reads

    let rec private removeDeadWrites (reads: Set<int>) (instructions: WasmInstruction list) =
        let result = ResizeArray<WasmInstruction>()

        for instruction in instructions do
            let mapped = mapChildren (removeDeadWrites reads) instruction

            match mapped with
            | LocalSet local when not (Set.contains local.Index reads) -> result.Add(Drop local.Type)
            | LocalTee local when not (Set.contains local.Index reads) -> ()
            | _ -> result.Add(mapped)

        List.ofSeq result

    type OptimizationPhaseMetrics =
        { Name: string
          InstructionsBefore: int
          InstructionsAfter: int }

    type OptimizationResult =
        { Function: WasmFunction
          Metrics: OptimizationPhaseMetrics list }

    let pipelinePhases = [ "structured-cse"; "peephole"; "dead-write-elimination" ]

    let rec countInstructions (instructions: WasmInstruction list) =
        instructions
        |> List.sumBy (fun instruction ->
            let children =
                match instruction with
                | IfBlock(yes, no)
                | IfValue(_, yes, no) -> [ yes; no ]
                | WhileBlock(condition, body) -> [ condition; body ]
                | ForBlock(condition, body, step) -> [ condition; body; step ]
                | NewTable(_, _, elements)
                | NewManagedTable(_, _, elements) -> elements
                | NewRecord(_, fields)
                | NewManagedRecord(_, fields) -> fields |> List.map snd
                | NewRecordTable(_, _, elements)
                | NewManagedRecordTable(_, _, elements) -> elements |> List.collect (List.map snd)
                | _ -> []

            1 + (children |> List.sumBy countInstructions))

    let runOptimizationPhase (name: string) (function': WasmFunction) =
        match name with
        | "structured-cse" ->
            { function' with
                Body = csePass function'.Body }
        | "peephole" ->
            { function' with
                Body = peepholePass function'.Body }
        | "dead-write-elimination" ->
            let reads = collectReads Set.empty function'.Body

            { function' with
                Body = removeDeadWrites reads function'.Body }
        | _ -> invalidArg "name" ("Unknown optimizer phase: " + name)

    let optimizeFunctionWithPhases (phases: string list) (function': WasmFunction) =
        let mutable current = function'
        let metrics = ResizeArray<OptimizationPhaseMetrics>()

        for phase in phases do
            let before = countInstructions current.Body
            current <- runOptimizationPhase phase current

            metrics.Add(
                { Name = phase
                  InstructionsBefore = before
                  InstructionsAfter = countInstructions current.Body }
            )

        { Function = current
          Metrics = List.ofSeq metrics }

    let optimizeFunctionWithMetrics (function': WasmFunction) =
        optimizeFunctionWithPhases pipelinePhases function'

    let optimizeFunction (function': WasmFunction) =
        (optimizeFunctionWithMetrics function').Function
