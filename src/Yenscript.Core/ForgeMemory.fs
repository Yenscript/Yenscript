namespace Yenscript.Core

/// Local, conservative memory optimizations over the structured Wasm IR:
///
/// - unchecked table accesses are expanded to explicit descriptor loads and
///   payload loads/stores so later passes can reason about them;
/// - repeated non-null loads from the same local base/offset/type are
///   deduplicated within an effect-free straight-line region;
/// - a load immediately following a matching store is forwarded from the
///   stored local or constant when no intervening effect invalidates it.
///
/// Memory operations are treated conservatively: stores, calls, table
/// resizing/growth and unknown instructions clear the local cache. This is
/// deliberately a local pass rather than a whole-function alias analysis.
module ForgeMemory =
    type private StoredValue =
        | StoredLocal of WasmLocal
        | StoredConstant of WasmConstant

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

    let private isPureInstruction instruction =
        match instruction with
        | SourcePoint _
        | SourceFile _
        | Constant _
        | Numeric _
        | Reinterpret _
        | Drop _
        | GlobalGet _
        | StringEqual -> true
        | _ -> false

    let private isLoad instruction =
        match instruction with
        | Load _
        | LoadNonNull _ -> true
        | _ -> false

    let private loadShape instruction =
        match instruction with
        | Load(typ, offset)
        | LoadNonNull(typ, offset) -> Some(typ, offset)
        | _ -> None

    let optimizeWithLimit (maxChanges: int) (function': WasmFunction) =
        let mutable nextLocal =
            function'.Signature.Parameters.Length + function'.Locals.Length

        let addedLocals = ResizeArray<WasmLocal>()
        let mutable changes = 0

        let newLocal typ =
            let local = { Index = nextLocal; Type = typ }
            nextLocal <- nextLocal + 1
            addedLocals.Add local
            local

        let typeSize typ =
            match typ with
            | ValType.I32
            | ValType.F32 -> 4

        let rangesOverlap firstOffset firstType secondOffset secondType =
            firstOffset < secondOffset + typeSize secondType
            && secondOffset < firstOffset + typeSize firstType

        let expandInstruction instruction =
            match instruction with
            | TableGetInlineUnchecked(tableLocal, indexLocal, elementType) when changes < maxChanges ->
                changes <- changes + 1

                [ LocalGet tableLocal
                  LoadNonNull(ValType.I32, 8)
                  LocalGet indexLocal
                  Constant(WasmConstant.I32 4)
                  Numeric(ValType.I32, NumericOp.Multiply)
                  Numeric(ValType.I32, NumericOp.Add)
                  LoadNonNull(elementType, 0) ]
            | TableSetInlineUnchecked(tableLocal, indexLocal, valueLocal, elementType) when changes < maxChanges ->
                changes <- changes + 1

                [ LocalGet tableLocal
                  LoadNonNull(ValType.I32, 8)
                  LocalGet indexLocal
                  Constant(WasmConstant.I32 4)
                  Numeric(ValType.I32, NumericOp.Multiply)
                  Numeric(ValType.I32, NumericOp.Add)
                  LocalGet valueLocal
                  Store(elementType, 0) ]
            | other -> [ other ]

        let clearLoadKeys (live: System.Collections.Generic.HashSet<struct (int * int * ValType)>) = live.Clear()

        let invalidateLoadLocal (live: System.Collections.Generic.HashSet<struct (int * int * ValType)>) index =
            let keys =
                live
                |> Seq.filter (fun (struct (addressLocal, _, _)) -> addressLocal = index)
                |> Seq.toList

            for key in keys do
                live.Remove key |> ignore

        let cseLoads (instructions: WasmInstruction list) =
            let live = System.Collections.Generic.HashSet<struct (int * int * ValType)>()
            let duplicates = System.Collections.Generic.HashSet<struct (int * int * ValType)>()

            let invalidateStore
                (keys: System.Collections.Generic.HashSet<struct (int * int * ValType)>)
                address
                typ
                offset
                =
                let removed =
                    keys
                    |> Seq.filter (fun (struct (addressLocal, loadOffset, loadType)) ->
                        addressLocal <> address || rangesOverlap loadOffset loadType offset typ)
                    |> Seq.toList

                for key in removed do
                    keys.Remove key |> ignore

            let rec scan items =
                match items with
                | LocalGet local :: (Load(typ, offset) | LoadNonNull(typ, offset)) :: rest ->
                    let key = struct (local.Index, offset, typ)

                    if not (live.Add key) then
                        duplicates.Add key |> ignore

                    scan rest
                | LocalGet address :: LocalGet _ :: Store(typ, offset) :: rest
                | LocalGet address :: Constant _ :: Store(typ, offset) :: rest ->
                    invalidateStore live address.Index typ offset
                    scan rest
                | LocalGet _ :: rest -> scan rest
                | (LocalSet local | LocalTee local) :: rest ->
                    invalidateLoadLocal live local.Index
                    scan rest
                | instruction :: rest when isPureInstruction instruction || isLoad instruction -> scan rest
                | _ :: rest ->
                    clearLoadKeys live
                    scan rest
                | [] -> ()

            scan instructions

            if duplicates.Count = 0 then
                instructions
            else
                let ordered =
                    duplicates
                    |> Seq.sortBy (fun (struct (addressLocal, offset, typ)) -> addressLocal, offset, string typ)
                    |> Seq.toList

                let scratchByKey =
                    System.Collections.Generic.Dictionary<struct (int * int * ValType), WasmLocal>()

                for key in ordered do
                    let struct (_, _, typ) = key
                    scratchByKey.[key] <- newLocal typ

                let liveScratch =
                    System.Collections.Generic.Dictionary<struct (int * int * ValType), WasmLocal>()

                let invalidateScratch index =
                    let keys =
                        liveScratch.Keys
                        |> Seq.filter (fun (struct (addressLocal, _, _)) -> addressLocal = index)
                        |> Seq.toList

                    for key in keys do
                        liveScratch.Remove key |> ignore

                let invalidateScratchStore address typ offset =
                    let keys =
                        liveScratch.Keys
                        |> Seq.filter (fun (struct (addressLocal, loadOffset, loadType)) ->
                            addressLocal <> address || rangesOverlap loadOffset loadType offset typ)
                        |> Seq.toList

                    for key in keys do
                        liveScratch.Remove key |> ignore

                let rec rewrite items =
                    match items with
                    | LocalGet local :: ((Load(typ, offset) | LoadNonNull(typ, offset)) as load) :: rest ->
                        let key = struct (local.Index, offset, typ)

                        match scratchByKey.TryGetValue key with
                        | true, scratch ->
                            if liveScratch.ContainsKey key then
                                changes <- changes + 1
                                LocalGet scratch :: rewrite rest
                            else
                                liveScratch.[key] <- scratch
                                LocalGet local :: load :: LocalTee scratch :: rewrite rest
                        | _ -> LocalGet local :: load :: rewrite rest
                    | LocalGet address :: LocalGet value :: Store(typ, offset) :: rest ->
                        invalidateScratchStore address.Index typ offset
                        LocalGet address :: LocalGet value :: Store(typ, offset) :: rewrite rest
                    | LocalGet address :: Constant constant :: Store(typ, offset) :: rest ->
                        invalidateScratchStore address.Index typ offset
                        LocalGet address :: Constant constant :: Store(typ, offset) :: rewrite rest
                    | (LocalSet local | LocalTee local) as instruction :: rest ->
                        invalidateScratch local.Index
                        instruction :: rewrite rest
                    | (LocalGet _ as instruction) :: rest -> instruction :: rewrite rest
                    | instruction :: rest when isPureInstruction instruction || isLoad instruction ->
                        instruction :: rewrite rest
                    | instruction :: rest ->
                        liveScratch.Clear()
                        instruction :: rewrite rest
                    | [] -> []

                rewrite instructions

        let forwardStores (instructions: WasmInstruction list) =
            let forwarded =
                System.Collections.Generic.Dictionary<struct (int * int * ValType), StoredValue>()

            let invalidateLocal index =
                let keys =
                    forwarded
                    |> Seq.choose (fun pair ->
                        let struct (addressLocal, _, _) = pair.Key

                        let isSource =
                            match pair.Value with
                            | StoredLocal local -> local.Index = index
                            | StoredConstant _ -> false

                        if addressLocal = index || isSource then
                            Some pair.Key
                        else
                            None)
                    |> Seq.toList

                for key in keys do
                    forwarded.Remove key |> ignore

            let invalidateStore address typ offset =
                let keys =
                    forwarded
                    |> Seq.choose (fun pair ->
                        let struct (addressLocal, loadOffset, loadType) = pair.Key

                        if addressLocal <> address || rangesOverlap loadOffset loadType offset typ then
                            Some pair.Key
                        else
                            None)
                    |> Seq.toList

                for key in keys do
                    forwarded.Remove key |> ignore

            let rec rewrite items =
                match items with
                | LocalGet address :: LocalGet value :: Store(typ, offset) :: rest ->
                    invalidateStore address.Index typ offset

                    if value.Type = typ then
                        forwarded.[struct (address.Index, offset, typ)] <- StoredLocal value

                    LocalGet address :: LocalGet value :: Store(typ, offset) :: rewrite rest
                | LocalGet address :: Constant constant :: Store(typ, offset) :: rest when constant.Type = typ ->
                    invalidateStore address.Index typ offset
                    forwarded.[struct (address.Index, offset, typ)] <- StoredConstant constant
                    LocalGet address :: Constant constant :: Store(typ, offset) :: rewrite rest
                | LocalGet address :: load :: rest when isLoad load ->
                    match loadShape load with
                    | Some(typ, offset) ->
                        let key = struct (address.Index, offset, typ)

                        match forwarded.TryGetValue key with
                        | true, StoredLocal value when value.Type = typ ->
                            changes <- changes + 1
                            LocalGet value :: rewrite rest
                        | true, StoredConstant constant ->
                            changes <- changes + 1
                            Constant constant :: rewrite rest
                        | _ -> LocalGet address :: load :: rewrite rest
                    | None -> LocalGet address :: load :: rewrite rest
                | (LocalSet local | LocalTee local) as instruction :: rest ->
                    invalidateLocal local.Index
                    instruction :: rewrite rest
                | (LocalGet _ as instruction) :: rest -> instruction :: rewrite rest
                | instruction :: rest when isPureInstruction instruction || isLoad instruction ->
                    instruction :: rewrite rest
                | instruction :: rest ->
                    forwarded.Clear()
                    instruction :: rewrite rest
                | [] -> []

            rewrite instructions

        let rec transformList (instructions: WasmInstruction list) =
            let mapped = instructions |> List.map (mapChildren transformList)

            let expanded =
                if changes < maxChanges then
                    mapped |> List.collect expandInstruction
                else
                    mapped

            if changes < maxChanges then
                expanded |> cseLoads |> forwardStores
            else
                expanded

        let body = transformList function'.Body

        let result =
            if addedLocals.Count = 0 then
                { function' with Body = body }
            else
                { function' with
                    Body = body
                    Locals = function'.Locals @ List.ofSeq addedLocals }

        result, changes

    let optimize (function': WasmFunction) =
        optimizeWithLimit System.Int32.MaxValue function'
