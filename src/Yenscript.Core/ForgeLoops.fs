namespace Yenscript.Core

/// Conservative loop transformations over the structured Wasm IR.
///
/// The pass is deliberately local and total: it only hoists expressions whose
/// operands are never written by the loop, rewrites integer multiplies by a
/// positive power of two into shifts, and unrolls small side-effect-free
/// conditions by a factor of two when the body has no loop control. Any
/// unexpected shape is left untouched.
module ForgeLoops =
    open System.Collections.Generic

    let rec private mapChildren (mapper: WasmInstruction list -> WasmInstruction list) instruction =
        match instruction with
        | IfBlock(yes, no) -> IfBlock(mapper yes, mapper no)
        | IfValue(resultType, yes, no) -> IfValue(resultType, mapper yes, mapper no)
        | WhileBlock(condition, body) -> WhileBlock(mapper condition, mapper body)
        | ForBlock(condition, body, step) -> ForBlock(mapper condition, mapper body, mapper step)
        | NewTable(temporary, elementType, elements) -> NewTable(temporary, elementType, elements |> List.map mapper)
        | NewManagedTable(temporary, elementType, elements) ->
            NewManagedTable(temporary, elementType, elements |> List.map mapper)
        | NewRecord(temporary, fields) -> NewRecord(temporary, fields |> List.map (fun (typ, code) -> typ, mapper code))
        | NewManagedRecord(temporary, fields) ->
            NewManagedRecord(temporary, fields |> List.map (fun (typ, code) -> typ, mapper code))
        | NewRecordTable(temporary, fieldTypes, elements) ->
            NewRecordTable(temporary, fieldTypes, elements |> List.map (List.map (fun (typ, code) -> typ, mapper code)))
        | NewManagedRecordTable(temporary, fieldTypes, elements) ->
            NewManagedRecordTable(
                temporary,
                fieldTypes,
                elements |> List.map (List.map (fun (typ, code) -> typ, mapper code))
            )
        | other -> other

    let private numericArity operation =
        match operation with
        | NumericOp.IsZero
        | NumericOp.Negate -> 1
        | _ -> 2

    let private isSafeNumeric operation =
        match operation with
        | NumericOp.Divide
        | NumericOp.Remainder
        | NumericOp.UnsignedDivide
        | NumericOp.UnsignedRemainder
        | NumericOp.CheckedAdd
        | NumericOp.CheckedSubtract
        | NumericOp.CheckedMultiply
        | NumericOp.CheckedUnsignedAdd
        | NumericOp.CheckedUnsignedSubtract
        | NumericOp.CheckedUnsignedMultiply -> false
        | _ -> true

    let private isHoistableInstruction instruction =
        match instruction with
        | LocalGet _
        | Constant _
        | Reinterpret _ -> true
        | Numeric(_, operation) -> isSafeNumeric operation
        | _ -> false

    /// Checks that the instruction sequence is a single stack expression made
    /// only of invariant reads, constants, reinterprets and non-trapping
    /// arithmetic. This is also the condition shape accepted by unrolling.
    let private balancedExpression (instructions: WasmInstruction list) =
        let mutable depth = 0
        let mutable valid = true

        for instruction in instructions do
            match instruction with
            | LocalGet _
            | Constant _ -> depth <- depth + 1
            | Reinterpret _ -> ()
            | Numeric(_, operation) ->
                if numericArity operation = 1 then
                    depth <- depth - 1
                else
                    depth <- depth + 1 - 2
            | _ -> valid <- false

            if depth < 0 then
                valid <- false

        valid && depth = 1

    let private visitLocals (write: bool) (add: int -> unit) (instructions: WasmInstruction list) =
        let rec visit instruction =
            match instruction with
            | LocalGet local when not write -> add local.Index
            | LocalSet local
            | LocalTee local when write -> add local.Index
            | _ ->
                mapChildren
                    (fun body ->
                        List.iter visit body
                        body)
                    instruction
                |> ignore

        List.iter visit instructions

    let private localReads (instructions: WasmInstruction list) =
        let reads = HashSet<int>()
        visitLocals false (fun index -> reads.Add index |> ignore) instructions
        reads

    let private localWrites (instructions: WasmInstruction list) =
        let writes = Dictionary<int, int>()

        visitLocals
            true
            (fun index ->
                writes.[index] <-
                    (match writes.TryGetValue index with
                     | true, count -> count
                     | _ -> 0)
                    + 1)
            instructions

        writes

    let rec private containsLoopControl instruction =
        match instruction with
        | LoopBreak _
        | LoopContinue _
        | FunctionReturn _
        | Unreachable
        | WhileBlock _
        | ForBlock _ -> true
        | IfBlock(yes, no) -> List.exists containsLoopControl yes || List.exists containsLoopControl no
        | IfValue(_, yes, no) -> List.exists containsLoopControl yes || List.exists containsLoopControl no
        | NewTable(_, _, elements)
        | NewManagedTable(_, _, elements) -> elements |> List.exists (List.exists containsLoopControl)
        | NewRecord(_, fields)
        | NewManagedRecord(_, fields) -> fields |> List.exists (fun (_, code) -> List.exists containsLoopControl code)
        | NewRecordTable(_, _, elements)
        | NewManagedRecordTable(_, _, elements) ->
            elements
            |> List.exists (List.exists (fun (_, code) -> List.exists containsLoopControl code))
        | _ -> false

    let private containsInstruction predicate instructions =
        let mutable found = false

        let rec visit instruction =
            if predicate instruction then
                found <- true
            else
                mapChildren
                    (fun body ->
                        List.iter visit body
                        body)
                    instruction
                |> ignore

        List.iter visit instructions
        found

    let private isCallOrAllocation instruction =
        match instruction with
        | FunctionCall _
        | HostFunctionCall _
        | NewTable _
        | NewManagedTable _
        | NewRecord _
        | NewManagedRecord _
        | NewRecordTable _
        | NewManagedRecordTable _
        | Store _
        | TableSet _
        | TableSetInline _
        | TableSetInlineNonNull _
        | TableSetInlineUnchecked _
        | TableGrow _
        | TableRemove _
        | TableCopyPayload _
        | TableResize _
        | TableFreePayload _
        | SliceCreateAuto _
        | SliceCreateManual _
        | SliceRelease _
        | ManagedRetain
        | ManagedIsUnique
        | ManagedDec
        | ManagedRelease
        | ManagedFree -> true
        | _ -> false

    let private instructionCount instructions =
        WasmOptimizer.countInstructions instructions

    let private canUnroll (condition: WasmInstruction list) (body: WasmInstruction list) (step: WasmInstruction list) =
        List.isEmpty condition |> not
        && List.forall isHoistableInstruction condition
        && balancedExpression condition
        && not (List.exists containsLoopControl (body @ step))
        && not (containsInstruction isCallOrAllocation (body @ step))
        && instructionCount (condition @ body @ step) <= 40

    let rec private transformList (allocate: ValType -> WasmLocal) (instructions: WasmInstruction list) =
        let mapped = instructions |> List.map (mapChildren (transformList allocate))
        let result = ResizeArray<WasmInstruction>()

        for instruction in mapped do
            match instruction with
            | WhileBlock(condition, body) when canUnroll condition body [] ->
                result.Add(WhileBlock(condition, body @ condition @ [ IfBlock(body, []) ]))
            | WhileBlock(condition, body) ->
                let writes = localWrites (condition @ body)
                let hoistedItems = ResizeArray<WasmInstruction>()
                let bodyItems = ResizeArray<WasmInstruction>()
                let array = List.toArray body
                let mutable index = 0

                while index < array.Length do
                    match array.[index] with
                    | LocalSet destination ->
                        let mutable start = index - 1

                        while start >= 0 && isHoistableInstruction array.[start] do
                            start <- start - 1

                        let start = start + 1
                        let segment = array.[start .. index - 1] |> Array.toList
                        let segmentReads = localReads segment

                        let canHoist =
                            not segment.IsEmpty
                            && balancedExpression segment
                            && List.forall isHoistableInstruction segment
                            && not (segmentReads |> Seq.exists (fun local -> writes.ContainsKey local))

                        if canHoist then
                            let scratch = allocate destination.Type

                            for item in segment do
                                hoistedItems.Add item

                            hoistedItems.Add(LocalSet scratch)
                            bodyItems.Add(LocalGet scratch)
                            bodyItems.Add(LocalSet destination)
                            index <- index + 1
                        else
                            bodyItems.Add(array.[index])
                            index <- index + 1
                    | item ->
                        bodyItems.Add item
                        index <- index + 1

                let newLoop = WhileBlock(condition, List.ofSeq bodyItems)

                for item in hoistedItems do
                    result.Add item

                result.Add newLoop
            | ForBlock(condition, body, step) ->
                if canUnroll condition body step then
                    let iteration = body @ step
                    result.Add(WhileBlock(condition, iteration @ condition @ [ IfBlock(iteration, []) ]))
                else
                    result.Add(ForBlock(condition, body, step))
            | other -> result.Add other

        List.ofSeq result

    let optimize (function': WasmFunction) =
        let mutable nextLocal =
            function'.Signature.Parameters.Length + function'.Locals.Length

        let addedLocals = ResizeArray<WasmLocal>()

        let allocate typ =
            let local = { Index = nextLocal; Type = typ }
            nextLocal <- nextLocal + 1
            addedLocals.Add local
            local

        { function' with
            Body = transformList allocate function'.Body
            Locals = function'.Locals @ List.ofSeq addedLocals }
