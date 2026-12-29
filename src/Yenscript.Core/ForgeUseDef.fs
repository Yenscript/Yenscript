namespace Yenscript.Core

/// Local reaching-definition analysis on top of the ForgeCfg control-flow graph.
/// This is the first value/use-def layer of the future SSA construction: every
/// parameter and local write gets a definition id, and every LocalGet records
/// which definitions may reach it.
module ForgeUseDef =
    type LocalDefinition =
        { Id: int
          LocalIndex: int
          BlockId: int option
          InstructionIndex: int option
          IsParameter: bool }

    type LocalUse =
        { LocalIndex: int
          BlockId: int
          InstructionIndex: int
          ReachingDefinitions: int list }

    type Analysis =
        { Cfg: ForgeCfg.Cfg
          Definitions: LocalDefinition list
          Uses: LocalUse list
          EntryDefinitions: Map<int, Map<int, Set<int>>>
          ExitDefinitions: Map<int, Map<int, Set<int>>> }

    let private unionMaps first second =
        second
        |> Map.fold
            (fun state localIndex definitions ->
                let existing =
                    match Map.tryFind localIndex state with
                    | Some value -> value
                    | None -> Set.empty

                Map.add localIndex (Set.union existing definitions) state)
            first

    let analyze (function': WasmFunction) =
        let cfg = ForgeCfg.build function'
        let definitions = ResizeArray<LocalDefinition>()
        let parameterCount = function'.Signature.Parameters.Length

        for localIndex in 0 .. parameterCount - 1 do
            definitions.Add(
                { Id = localIndex
                  LocalIndex = localIndex
                  BlockId = None
                  InstructionIndex = None
                  IsParameter = true }
            )

        let definitionAt = System.Collections.Generic.Dictionary<struct (int * int), int>()
        let blockById = cfg.Blocks |> List.map (fun block -> block.Id, block) |> Map.ofList

        for block in cfg.Blocks do
            for instructionIndex, instruction in List.indexed block.Instructions do
                match instruction with
                | LocalSet local
                | LocalTee local ->
                    let id = definitions.Count

                    definitions.Add(
                        { Id = id
                          LocalIndex = local.Index
                          BlockId = Some block.Id
                          InstructionIndex = Some instructionIndex
                          IsParameter = false }
                    )

                    definitionAt.[struct (block.Id, instructionIndex)] <- id
                | _ -> ()

        let predecessors =
            cfg.Blocks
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

        let transfer (block: ForgeCfg.Block) entry =
            block.Instructions
            |> List.indexed
            |> List.fold
                (fun state (instructionIndex, instruction) ->
                    match instruction with
                    | LocalSet local
                    | LocalTee local ->
                        let definitionId = definitionAt.[struct (block.Id, instructionIndex)]
                        Map.add local.Index (Set.singleton definitionId) state
                    | _ -> state)
                entry

        let parameterDefinitions =
            Map.ofList [ for localIndex in 0 .. parameterCount - 1 -> localIndex, Set.singleton localIndex ]

        let initialEntries =
            cfg.Blocks
            |> List.map (fun block ->
                block.Id,
                (if block.Id = cfg.Entry then
                     parameterDefinitions
                 else
                     Map.empty))
            |> Map.ofList

        let initialExits =
            cfg.Blocks
            |> List.map (fun block -> block.Id, transfer block initialEntries.[block.Id])
            |> Map.ofList

        let mutable entries = initialEntries
        let mutable exits = initialExits
        let mutable changed = true

        while changed do
            changed <- false

            for block in cfg.Blocks do
                let incomingFromPredecessors =
                    match Map.tryFind block.Id predecessors with
                    | Some preds ->
                        preds
                        |> Set.toList
                        |> List.fold
                            (fun state predecessor ->
                                match Map.tryFind predecessor exits with
                                | Some exitState -> unionMaps state exitState
                                | None -> state)
                            Map.empty
                    | None -> Map.empty

                let incoming =
                    if block.Id = cfg.Entry then
                        unionMaps parameterDefinitions incomingFromPredecessors
                    else
                        incomingFromPredecessors

                if incoming <> entries.[block.Id] then
                    entries <- Map.add block.Id incoming entries
                    exits <- Map.add block.Id (transfer block incoming) exits
                    changed <- true

        let uses = ResizeArray<LocalUse>()

        for block in cfg.Blocks do
            let mutable current = entries.[block.Id]

            for instructionIndex, instruction in List.indexed block.Instructions do
                match instruction with
                | LocalGet local ->
                    let reaching =
                        match Map.tryFind local.Index current with
                        | Some values -> values
                        | None -> Set.empty

                    uses.Add(
                        { LocalIndex = local.Index
                          BlockId = block.Id
                          InstructionIndex = instructionIndex
                          ReachingDefinitions = Set.toList reaching }
                    )
                | LocalSet local
                | LocalTee local ->
                    let definitionId = definitionAt.[struct (block.Id, instructionIndex)]
                    current <- Map.add local.Index (Set.singleton definitionId) current
                | _ -> ()

        { Cfg = cfg
          Definitions = List.ofSeq definitions
          Uses = List.ofSeq uses
          EntryDefinitions = entries
          ExitDefinitions = exits }

    let usesForLocal (analysis: Analysis) localIndex =
        analysis.Uses |> List.filter (fun localUse -> localUse.LocalIndex = localIndex)

    let definitionsForLocal (analysis: Analysis) localIndex =
        analysis.Definitions
        |> List.filter (fun definition -> definition.LocalIndex = localIndex)
