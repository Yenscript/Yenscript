namespace Yenscript.Core

/// Small, semantics-preserving IR optimizations used before emission.
module WasmOptimizer =
    let rec private mapChildren
        (mapper: WasmInstruction list -> WasmInstruction list)
        (instruction: WasmInstruction)
        =
        match instruction with
        | IfBlock(yes, no) -> IfBlock(mapper yes, mapper no)
        | IfValue(resultType, yes, no) -> IfValue(resultType, mapper yes, mapper no)
        | WhileBlock(condition, body) -> WhileBlock(mapper condition, mapper body)
        | ForBlock(condition, body, step) ->
            ForBlock(mapper condition, mapper body, mapper step)
        | NewTable(temporary, elementType, elements) ->
            NewTable(temporary, elementType, elements |> List.map mapper)
        | NewManagedTable(temporary, elementType, elements) ->
            NewManagedTable(temporary, elementType, elements |> List.map mapper)
        | NewRecord(temporary, fields) ->
            NewRecord(temporary, fields |> List.map (fun (typ, body) -> typ, mapper body))
        | NewManagedRecord(temporary, fields) ->
            NewManagedRecord(temporary, fields |> List.map (fun (typ, body) -> typ, mapper body))
        | NewRecordTable(temporary, fieldTypes, elements) ->
            NewRecordTable(
                temporary,
                fieldTypes,
                elements
                |> List.map (List.map (fun (typ, body) -> typ, mapper body))
            )
        | NewManagedRecordTable(temporary, fieldTypes, elements) ->
            NewManagedRecordTable(
                temporary,
                fieldTypes,
                elements
                |> List.map (List.map (fun (typ, body) -> typ, mapper body))
            )
        | other -> other

    let rec private optimizeList (instructions: WasmInstruction list) =
        let mapped = ResizeArray<WasmInstruction>()

        for instruction in instructions do
            mapped.Add(mapChildren optimizeList instruction)

        peephole (List.ofSeq mapped)

    and private peephole (instructions: WasmInstruction list) =
        let rec loop accumulated remaining =
            match remaining with
            | LocalSet first :: LocalGet second :: rest when first.Index = second.Index ->
                loop (LocalTee first :: accumulated) rest
            | LocalGet first :: LocalSet second :: LocalGet third :: rest when
                second.Index = third.Index
                ->
                loop (LocalTee second :: LocalGet first :: accumulated) rest
            | LocalGet first :: LocalSet second :: rest when first.Index = second.Index ->
                loop accumulated rest
            | Constant constant :: LocalSet first :: LocalGet second :: rest when
                first.Index = second.Index
                ->
                loop (LocalTee first :: Constant constant :: accumulated) rest
            | LocalGet local :: Drop typ :: rest when local.Type = typ -> loop accumulated rest
            | Constant _ :: Drop _ :: rest -> loop accumulated rest
            | instruction :: rest -> loop (instruction :: accumulated) rest
            | [] -> List.rev accumulated

        loop [] instructions

    let rec private collectReads
        (reads: Set<int>)
        (instructions: WasmInstruction list)
        =
        instructions
        |> List.fold
            (fun state instruction ->
                let addLocal (local: WasmLocal) state = Set.add local.Index state

                match instruction with
                | LocalGet local -> Set.add local.Index state
                | IfBlock(yes, no) -> collectReads (collectReads state yes) no
                | IfValue(_, yes, no) -> collectReads (collectReads state yes) no
                | WhileBlock(condition, body) ->
                    collectReads (collectReads state condition) body
                | ForBlock(condition, body, step) ->
                    collectReads (collectReads (collectReads state condition) body) step
                | NewTable(temporary, _, elements)
                | NewManagedTable(temporary, _, elements) ->
                    elements
                    |> List.fold collectReads state
                    |> addLocal temporary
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
                            element
                            |> List.fold
                                (fun inner (_, body) -> collectReads inner body)
                                current)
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

    let rec private removeDeadWrites
        (reads: Set<int>)
        (instructions: WasmInstruction list)
        =
        let result = ResizeArray<WasmInstruction>()

        for instruction in instructions do
            let mapped = mapChildren (removeDeadWrites reads) instruction

            match mapped with
            | LocalSet local when not (Set.contains local.Index reads) ->
                result.Add(Drop local.Type)
            | LocalTee local when not (Set.contains local.Index reads) -> ()
            | _ -> result.Add(mapped)

        List.ofSeq result

    let optimizeFunction (function': WasmFunction) =
        let body = optimizeList function'.Body
        let reads = collectReads Set.empty body
        { function' with Body = removeDeadWrites reads body }
