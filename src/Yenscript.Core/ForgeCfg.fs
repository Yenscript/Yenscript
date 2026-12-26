namespace Yenscript.Core

/// First stage of the YenForge SSA backend: a control-flow graph over the
/// structured Wasm IR plus a dominator analysis. Structured instructions are
/// expanded into blocks; stack values are still owned by the existing Wasm IR.
module ForgeCfg =
    type BlockKind =
        | Plain
        | Decision
        | LoopHeader

    type Block =
        { Id: int
          Instructions: WasmInstruction list
          Successors: int list
          Kind: BlockKind }

    type Cfg =
        { Blocks: Block list
          Entry: int
          Exit: int }

    let build (function': WasmFunction) =
        let instructionLists = System.Collections.Generic.Dictionary<int, ResizeArray<WasmInstruction>>()
        let successorLists = System.Collections.Generic.Dictionary<int, ResizeArray<int>>()
        let kinds = System.Collections.Generic.Dictionary<int, BlockKind>()
        let mutable nextId = 0

        let newBlock kind =
            let id = nextId
            nextId <- nextId + 1
            instructionLists.[id] <- ResizeArray<WasmInstruction>()
            successorLists.[id] <- ResizeArray<int>()
            kinds.[id] <- kind
            id

        let addSuccessor source target =
            if not (successorLists.[source].Contains target) then
                successorLists.[source].Add target

        let rec emit (items: WasmInstruction list) (current: int) =
            match items with
            | [] -> current
            | (IfBlock(yes, no) | IfValue(_, yes, no)) :: rest ->
                let yesBlock = newBlock Plain
                let noBlock = newBlock Plain
                let mergeBlock = newBlock Plain
                kinds.[current] <- Decision
                addSuccessor current yesBlock
                addSuccessor current noBlock
                let yesEnd = emit yes yesBlock
                addSuccessor yesEnd mergeBlock
                let noEnd = emit no noBlock
                addSuccessor noEnd mergeBlock
                emit rest mergeBlock
            | WhileBlock(condition, body) :: rest ->
                let conditionBlock = newBlock LoopHeader
                let bodyBlock = newBlock Plain
                let exitBlock = newBlock Plain
                addSuccessor current conditionBlock
                let conditionEnd = emit condition conditionBlock
                addSuccessor conditionEnd bodyBlock
                addSuccessor conditionEnd exitBlock
                let bodyEnd = emit body bodyBlock
                addSuccessor bodyEnd conditionBlock
                emit rest exitBlock
            | ForBlock(condition, body, step) :: rest ->
                let conditionBlock = newBlock LoopHeader
                let bodyBlock = newBlock Plain
                let stepBlock = newBlock Plain
                let exitBlock = newBlock Plain
                addSuccessor current conditionBlock
                let conditionEnd = emit condition conditionBlock
                addSuccessor conditionEnd bodyBlock
                addSuccessor conditionEnd exitBlock
                let bodyEnd = emit body bodyBlock
                addSuccessor bodyEnd stepBlock
                let stepEnd = emit step stepBlock
                addSuccessor stepEnd conditionBlock
                emit rest exitBlock
            | FunctionReturn _ :: rest ->
                instructionLists.[current].Add(List.head items)
                let unreachableBlock = newBlock Plain
                emit rest unreachableBlock
            | instruction :: rest ->
                instructionLists.[current].Add instruction
                emit rest current

        let entry = newBlock Plain
        let finalBlock = emit function'.Body entry
        let exit = newBlock Plain
        addSuccessor finalBlock exit

        let blocks =
            [ for id in 0 .. nextId - 1 do
                  { Id = id
                    Instructions = List.ofSeq instructionLists.[id]
                    Successors = List.ofSeq successorLists.[id]
                    Kind = kinds.[id] } ]

        { Blocks = blocks
          Entry = entry
          Exit = exit }

    let reachableBlocks (cfg: Cfg) =
        let byId = cfg.Blocks |> List.map (fun block -> block.Id, block) |> Map.ofList
        let visited = System.Collections.Generic.HashSet<int>()
        let pending = System.Collections.Generic.Stack<int>()
        pending.Push(cfg.Entry)

        while pending.Count > 0 do
            let id = pending.Pop()

            if visited.Add id then
                match Map.tryFind id byId with
                | Some block ->
                    for successor in block.Successors do
                        if not (visited.Contains successor) then
                            pending.Push successor
                | None -> ()

        visited |> Seq.toList |> Set.ofList

    let computeDominators (cfg: Cfg) =
        let reachable = reachableBlocks cfg
        let byId = cfg.Blocks |> List.map (fun block -> block.Id, block) |> Map.ofList

        let predecessors =
            cfg.Blocks
            |> List.filter (fun block -> Set.contains block.Id reachable)
            |> List.fold
                (fun current block ->
                    block.Successors
                    |> List.filter (fun successor -> Set.contains successor reachable)
                    |> List.fold
                        (fun preds successor ->
                            let existing =
                                match Map.tryFind successor preds with
                                | Some values -> values
                                | None -> Set.empty

                            Map.add successor (Set.add block.Id existing) preds)
                        current)
                Map.empty

        let mutable dominators =
            reachable
            |> Set.toList
            |> List.map (fun id ->
                id,
                (if id = cfg.Entry then
                     Set.singleton id
                 else
                     reachable))
            |> Map.ofList

        let mutable changed = true

        while changed do
            changed <- false

            for id in reachable do
                if id <> cfg.Entry then
                    let preds =
                        match Map.tryFind id predecessors with
                        | Some values when not values.IsEmpty -> Set.toList values
                        | _ -> []

                    let intersected =
                        match preds with
                        | [] -> Set.empty
                        | first :: rest ->
                            rest
                            |> List.fold (fun state predecessor -> Set.intersect state dominators.[predecessor]) dominators.[first]

                    let next = Set.add id intersected
                    let previous = dominators.[id]

                    if next <> previous then
                        dominators <- Map.add id next dominators
                        changed <- true

        dominators
