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
          Kind: BlockKind
          ListPath: int list
          StartIndex: int }

    type Cfg =
        { Blocks: Block list
          Entry: int
          Exit: int }

    let build (function': WasmFunction) =
        let instructionLists = System.Collections.Generic.Dictionary<int, ResizeArray<WasmInstruction>>()
        let successorLists = System.Collections.Generic.Dictionary<int, ResizeArray<int>>()
        let kinds = System.Collections.Generic.Dictionary<int, BlockKind>()
        let paths = System.Collections.Generic.Dictionary<int, int list>()
        let startIndices = System.Collections.Generic.Dictionary<int, int>()
        let mutable nextId = 0

        let newBlock kind path =
            let id = nextId
            nextId <- nextId + 1
            instructionLists.[id] <- ResizeArray<WasmInstruction>()
            successorLists.[id] <- ResizeArray<int>()
            kinds.[id] <- kind
            paths.[id] <- path
            startIndices.[id] <- 0
            id

        let appendInstruction blockId originalIndex instruction =
            if instructionLists.[blockId].Count = 0 then
                startIndices.[blockId] <- originalIndex

            instructionLists.[blockId].Add instruction

        let addSuccessor source target =
            if not (successorLists.[source].Contains target) then
                successorLists.[source].Add target

        let rec emit (path: int list) (startIndex: int) (items: WasmInstruction list) (current: int) =
            match items with
            | [] -> current
            | (IfBlock(yes, no) | IfValue(_, yes, no)) :: rest ->
                let nodeIndex = startIndex
                let yesBlock = newBlock Plain (path @ [ nodeIndex; 0 ])
                let noBlock = newBlock Plain (path @ [ nodeIndex; 1 ])
                let mergeBlock = newBlock Plain path
                kinds.[current] <- Decision
                addSuccessor current yesBlock
                addSuccessor current noBlock
                let yesEnd = emit (path @ [ nodeIndex; 0 ]) 0 yes yesBlock
                addSuccessor yesEnd mergeBlock
                let noEnd = emit (path @ [ nodeIndex; 1 ]) 0 no noBlock
                addSuccessor noEnd mergeBlock
                emit path (nodeIndex + 1) rest mergeBlock
            | WhileBlock(condition, body) :: rest ->
                let nodeIndex = startIndex
                let conditionBlock = newBlock LoopHeader (path @ [ nodeIndex; 0 ])
                let bodyBlock = newBlock Plain (path @ [ nodeIndex; 1 ])
                let exitBlock = newBlock Plain path
                addSuccessor current conditionBlock
                let conditionEnd = emit (path @ [ nodeIndex; 0 ]) 0 condition conditionBlock
                addSuccessor conditionEnd bodyBlock
                addSuccessor conditionEnd exitBlock
                let bodyEnd = emit (path @ [ nodeIndex; 1 ]) 0 body bodyBlock
                addSuccessor bodyEnd conditionBlock
                emit path (nodeIndex + 1) rest exitBlock
            | ForBlock(condition, body, step) :: rest ->
                let nodeIndex = startIndex
                let conditionBlock = newBlock LoopHeader (path @ [ nodeIndex; 0 ])
                let bodyBlock = newBlock Plain (path @ [ nodeIndex; 1 ])
                let stepBlock = newBlock Plain (path @ [ nodeIndex; 2 ])
                let exitBlock = newBlock Plain path
                addSuccessor current conditionBlock
                let conditionEnd = emit (path @ [ nodeIndex; 0 ]) 0 condition conditionBlock
                addSuccessor conditionEnd bodyBlock
                addSuccessor conditionEnd exitBlock
                let bodyEnd = emit (path @ [ nodeIndex; 1 ]) 0 body bodyBlock
                addSuccessor bodyEnd stepBlock
                let stepEnd = emit (path @ [ nodeIndex; 2 ]) 0 step stepBlock
                addSuccessor stepEnd conditionBlock
                emit path (nodeIndex + 1) rest exitBlock
            | FunctionReturn _ :: rest ->
                appendInstruction current startIndex (List.head items)
                let unreachableBlock = newBlock Plain path
                emit path (startIndex + 1) rest unreachableBlock
            | instruction :: rest ->
                appendInstruction current startIndex instruction
                emit path (startIndex + 1) rest current

        let entry = newBlock Plain []
        let finalBlock = emit [] 0 function'.Body entry
        let exit = newBlock Plain []
        addSuccessor finalBlock exit

        let blocks =
            [ for id in 0 .. nextId - 1 do
                  { Id = id
                    Instructions = List.ofSeq instructionLists.[id]
                    Successors = List.ofSeq successorLists.[id]
                    Kind = kinds.[id]
                    ListPath = paths.[id]
                    StartIndex = startIndices.[id] } ]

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
