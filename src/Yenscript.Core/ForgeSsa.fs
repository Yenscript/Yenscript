namespace Yenscript.Core

/// Local-variable SSA construction on top of ForgeUseDef. PHI nodes are placed
/// at every block/local pair whose entry reaching-definition set contains more
/// than one definition, including loop headers. Uses are then rewritten to the
/// block's incoming PHI or to its single reaching definition.
module ForgeSsa =
    type DefinitionKind =
        | Parameter
        | LocalWrite
        | Phi

    type Definition =
        { ValueId: int
          LocalIndex: int
          Kind: DefinitionKind
          BlockId: int option
          InstructionIndex: int option
          Incoming: (int * int) list option }

    type SsaUse =
        { LocalIndex: int
          BlockId: int
          InstructionIndex: int
          Value: int option
          ReachingDefinitions: int list }

    type Result =
        { Definitions: Definition list
          Phis: Definition list
          Uses: SsaUse list
          UnresolvedUses: int }

    let build (analysis: ForgeUseDef.Analysis) =
        let definitions = ResizeArray<Definition>()

        for definition in analysis.Definitions do
            definitions.Add(
                { ValueId = definition.Id
                  LocalIndex = definition.LocalIndex
                  Kind = if definition.IsParameter then Parameter else LocalWrite
                  BlockId = definition.BlockId
                  InstructionIndex = definition.InstructionIndex
                  Incoming = None }
            )

        let predecessors =
            analysis.Cfg.Blocks
            |> List.fold
                (fun current block ->
                    block.Successors
                    |> List.fold
                        (fun preds successor ->
                            let existing =
                                match Map.tryFind successor preds with
                                | Some values -> values
                                | None -> Set.empty

                            Map.add successor (Set.add block.Id existing) preds)
                        current)
                Map.empty

        let mutable nextValueId = definitions.Count
        let phis = ResizeArray<Definition>()

        let definitionAt =
            analysis.Definitions
            |> List.choose (fun definition ->
                match definition.BlockId, definition.InstructionIndex with
                | Some blockId, Some instructionIndex -> Some(struct (blockId, instructionIndex), definition.Id)
                | _ -> None)
            |> Map.ofList

        let phiAt = System.Collections.Generic.Dictionary<struct (int * int), int>()

        for block in analysis.Cfg.Blocks do
            match Map.tryFind block.Id analysis.EntryDefinitions with
            | Some entryDefinitions ->
                for KeyValue(localIndex, reachingDefinitions) in entryDefinitions do
                    if reachingDefinitions.Count > 1 then
                        let valueId = nextValueId
                        nextValueId <- nextValueId + 1

                        let phi =
                            { ValueId = valueId
                              LocalIndex = localIndex
                              Kind = Phi
                              BlockId = Some block.Id
                              InstructionIndex = None
                              Incoming = None }

                        definitions.Add phi
                        phis.Add phi
                        phiAt.[struct (block.Id, localIndex)] <- valueId
            | None -> ()

        let entryValuesByBlock =
            analysis.Cfg.Blocks
            |> List.map (fun block ->
                let entryDefinitions =
                    Map.tryFind block.Id analysis.EntryDefinitions |> Option.defaultValue Map.empty

                let values =
                    entryDefinitions
                    |> Map.map (fun localIndex reachingDefinitions ->
                        match phiAt.TryGetValue(struct (block.Id, localIndex)) with
                        | true, phiValue -> Some phiValue
                        | _ ->
                            if reachingDefinitions.Count = 1 then
                                Some(Set.minElement reachingDefinitions)
                            else
                                None)

                block.Id, values)
            |> Map.ofList

        let uses =
            System.Collections.Generic.Dictionary<struct (int * int * int), int option>()

        let exitValuesByBlock =
            analysis.Cfg.Blocks
            |> List.map (fun block ->
                let mutable current =
                    Map.tryFind block.Id entryValuesByBlock |> Option.defaultValue Map.empty

                for instructionIndex, instruction in List.indexed block.Instructions do
                    match instruction with
                    | LocalGet local ->
                        let value = Map.tryFind local.Index current |> Option.bind id

                        uses.[struct (local.Index, block.Id, instructionIndex)] <-
                            (match Map.tryFind local.Index current with
                             | Some value -> value
                             | None -> None)
                    | LocalSet local
                    | LocalTee local ->
                        let definitionId = definitionAt.[struct (block.Id, instructionIndex)]
                        current <- Map.add local.Index (Some definitionId) current
                    | _ -> ()

                block.Id, current)
            |> Map.ofList

        let resolvedPhis =
            phis
            |> Seq.map (fun phi ->
                let blockId = phi.BlockId.Value

                let predecessorIds =
                    match Map.tryFind blockId predecessors with
                    | Some values -> Set.toList values
                    | None -> []

                let incoming =
                    predecessorIds
                    |> List.choose (fun predecessorId ->
                        exitValuesByBlock
                        |> Map.tryFind predecessorId
                        |> Option.bind (Map.tryFind phi.LocalIndex)
                        |> Option.bind id
                        |> Option.map (fun value -> predecessorId, value))

                if not predecessorIds.IsEmpty && incoming.Length = predecessorIds.Length then
                    { phi with Incoming = Some incoming }
                else
                    phi)
            |> Seq.toList

        let replacement = System.Collections.Generic.Dictionary<int, int>()

        let resolveValue (value: int) =
            let mutable current = value
            let visited = System.Collections.Generic.HashSet<int>()

            while replacement.ContainsKey current && visited.Add current do
                current <- replacement.[current]

            current

        let mutable changed = true

        while changed do
            changed <- false

            for phi in resolvedPhis do
                match phi.Incoming, replacement.ContainsKey phi.ValueId with
                | Some incoming, false ->
                    let incomingValues =
                        incoming
                        |> List.map (snd >> resolveValue)
                        |> List.filter (fun value -> value <> phi.ValueId)
                        |> List.distinct

                    match incomingValues with
                    | [ target ] when resolveValue target <> phi.ValueId ->
                        replacement.[phi.ValueId] <- target
                        changed <- true
                    | _ -> ()
                | _ -> ()

        let finalPhis =
            resolvedPhis
            |> List.filter (fun phi -> not (replacement.ContainsKey phi.ValueId))
            |> List.map (fun phi ->
                { phi with
                    Incoming =
                        phi.Incoming
                        |> Option.map (List.map (fun (predecessorId, value) -> predecessorId, resolveValue value)) })

        let incompletePhis =
            finalPhis
            |> List.filter (fun phi -> phi.Incoming.IsNone)
            |> List.map (fun phi -> phi.ValueId)
            |> Set.ofList

        let uses =
            analysis.Uses
            |> List.map (fun localUse ->
                let reaching = List.sort localUse.ReachingDefinitions

                let value =
                    match
                        uses.TryGetValue(struct (localUse.LocalIndex, localUse.BlockId, localUse.InstructionIndex))
                    with
                    | true, value -> value
                    | _ -> None

                let value =
                    match value with
                    | Some valueId -> Some(resolveValue valueId)
                    | None -> None

                let value =
                    match value with
                    | Some valueId when Set.contains valueId incompletePhis -> None
                    | _ -> value

                { LocalIndex = localUse.LocalIndex
                  BlockId = localUse.BlockId
                  InstructionIndex = localUse.InstructionIndex
                  Value = value
                  ReachingDefinitions = reaching })

        let resolvedDefinitions =
            definitions
            |> Seq.choose (fun definition ->
                match definition.Kind with
                | Phi ->
                    if replacement.ContainsKey definition.ValueId then
                        None
                    else
                        finalPhis |> List.tryFind (fun phi -> phi.ValueId = definition.ValueId)
                | _ -> Some definition)
            |> Seq.toList

        { Definitions = resolvedDefinitions
          Phis = finalPhis
          Uses = uses
          UnresolvedUses = uses |> List.filter (fun localUse -> localUse.Value.IsNone) |> List.length }
