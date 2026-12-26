namespace Yenscript.Core

/// Minimal local-variable SSA construction on top of ForgeUseDef.
/// It inserts PHI nodes at merge blocks when every predecessor reaches the
/// merge with a single definition, and rewrites matching LocalGet uses to the
/// PHI value. Ambiguous loop uses remain unresolved for the next iteration.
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

    let private setKey localIndex definitions =
        string localIndex + ":"
        + (definitions |> List.sort |> List.map string |> String.concat ",")

    let build (analysis: ForgeUseDef.Analysis) =
        let definitions = ResizeArray<Definition>()

        for definition in analysis.Definitions do
            definitions.Add(
                { ValueId = definition.Id
                  LocalIndex = definition.LocalIndex
                  Kind =
                    if definition.IsParameter then
                        Parameter
                    else
                        LocalWrite
                  BlockId = definition.BlockId
                  InstructionIndex = definition.InstructionIndex
                  Incoming = None }
            )

        let predecessors =
            analysis.Cfg.Blocks
            |> List.fold (fun current block ->
                block.Successors
                |> List.fold (fun preds successor ->
                    let existing =
                        match Map.tryFind successor preds with
                        | Some values -> values
                        | None -> Set.empty

                    Map.add successor (Set.add block.Id existing) preds) current) Map.empty

        let mutable nextValueId = definitions.Count
        let phis = ResizeArray<Definition>()
        let phiByDefinitionSet = System.Collections.Generic.Dictionary<string, int>()

        for block in analysis.Cfg.Blocks do
            match Map.tryFind block.Id analysis.EntryDefinitions with
            | Some entryDefinitions ->
                for KeyValue(localIndex, reachingDefinitions) in entryDefinitions do
                    if reachingDefinitions.Count > 1 then
                        let predecessorIds =
                            match Map.tryFind block.Id predecessors with
                            | Some values -> Set.toList values
                            | None -> []

                        let incoming =
                            predecessorIds
                            |> List.map (fun predecessorId ->
                                let definitionsAtExit =
                                    analysis.ExitDefinitions
                                    |> Map.tryFind predecessorId
                                    |> Option.bind (Map.tryFind localIndex)
                                    |> Option.defaultValue Set.empty

                                if definitionsAtExit.Count = 1 then
                                    Some(predecessorId, Set.minElement definitionsAtExit)
                                else
                                    None)

                        if
                            not predecessorIds.IsEmpty
                            && incoming |> List.forall Option.isSome
                        then
                            let resolvedIncoming = incoming |> List.choose id
                            let valueId = nextValueId
                            nextValueId <- nextValueId + 1

                            let phi =
                                { ValueId = valueId
                                  LocalIndex = localIndex
                                  Kind = Phi
                                  BlockId = Some block.Id
                                  InstructionIndex = None
                                  Incoming = Some resolvedIncoming }

                            definitions.Add phi
                            phis.Add phi

                            phiByDefinitionSet.[setKey localIndex (Set.toList reachingDefinitions)] <-
                                valueId
            | None -> ()

        let uses =
            analysis.Uses
            |> List.map (fun localUse ->
                let reaching = List.sort localUse.ReachingDefinitions

                let value =
                    match reaching with
                    | [ single ] -> Some single
                    | _ ->
                        match
                            phiByDefinitionSet.TryGetValue(setKey localUse.LocalIndex reaching)
                        with
                        | true, phiValue -> Some phiValue
                        | _ -> None

                { LocalIndex = localUse.LocalIndex
                  BlockId = localUse.BlockId
                  InstructionIndex = localUse.InstructionIndex
                  Value = value
                  ReachingDefinitions = reaching })

        { Definitions = List.ofSeq definitions
          Phis = List.ofSeq phis
          Uses = uses
          UnresolvedUses = uses |> List.filter (fun localUse -> localUse.Value.IsNone) |> List.length }
