namespace Yenscript.Core

/// Explicit value graph over CFG blocks. The graph symbolically executes the
/// Wasm operand stack across block boundaries: merge points receive stack PHI
/// values, loop headers merge stack values from their preheader and backedge,
/// and instruction values carry operand edges to the stack SSA values they
/// consume. Functions whose stack heights cannot be modeled consistently fall
/// back to block-local analysis.
module ForgeValues =
    type ValueKind =
        | Constant of WasmConstant
        | LocalRead of int
        | Numeric of ValType * NumericOp
        | ReinterpretValue of sourceType: ValType * targetType: ValType
        | CallResult
        | HostCallResult
        | StringEqualResult
        | StackPhi
        | UnknownValue

    type Value =
        { Id: int
          BlockId: int
          InstructionIndex: int
          Kind: ValueKind
          Operands: int option list
          SsaValue: int option }

    type Consumed =
        { BlockId: int
          InstructionIndex: int
          Operands: int option list }

    type Result =
        { Values: Value list
          Consumed: Consumed list
          UnresolvedOperands: int
          UnsupportedInstructions: int }

    let private analyzeBlockLocal (localSsa: Map<struct (int * int), int option>) (function': WasmFunction) =
        let cfg = ForgeCfg.build function'
        let values = ResizeArray<Value>()
        let consumed = ResizeArray<Consumed>()
        let mutable unresolved = 0
        let mutable unsupported = 0
        let mutable nextId = 0

        let newValue blockId instructionIndex kind operands =
            let id = nextId
            nextId <- nextId + 1

            values.Add(
                { Id = id
                  BlockId = blockId
                  InstructionIndex = instructionIndex
                  Kind = kind
                  Operands = operands
                  SsaValue = None }
            )

            id

        for block in cfg.Blocks do
            let mutable stack: int option list = []

            let pop () =
                match stack with
                | top :: rest ->
                    stack <- rest
                    top
                | [] ->
                    unresolved <- unresolved + 1
                    None

            let popMany count = [ for _ in 1..count -> pop () ]

            let push value = stack <- Some value :: stack

            for instructionIndex, instruction in List.indexed block.Instructions do
                match instruction with
                | SourcePoint _
                | SourceFile _ -> ()
                | WasmInstruction.Constant constant ->
                    push (newValue block.Id instructionIndex (ValueKind.Constant constant) [])
                | LocalGet local ->
                    let valueId =
                        newValue block.Id instructionIndex (ValueKind.LocalRead local.Index) []

                    let ssaValue =
                        match Map.tryFind (struct (block.Id, instructionIndex)) localSsa with
                        | Some value -> value
                        | None -> None

                    values.[valueId] <-
                        { values.[valueId] with
                            SsaValue = ssaValue }

                    push valueId
                | LocalSet _
                | LocalTee _ ->
                    let operand = pop ()

                    consumed.Add(
                        { BlockId = block.Id
                          InstructionIndex = instructionIndex
                          Operands = [ operand ] }
                    )

                    if instructionIndex >= 0 then
                        match instruction with
                        | LocalTee _ ->
                            match operand with
                            | Some value -> push value
                            | None -> push (newValue block.Id instructionIndex ValueKind.UnknownValue [])
                        | _ -> ()
                | WasmInstruction.Numeric(numericType, numericOp) ->
                    let operandCount =
                        match numericOp with
                        | NumericOp.IsZero
                        | NumericOp.Negate -> 1
                        | _ -> 2

                    let operands = popMany operandCount
                    push (newValue block.Id instructionIndex (ValueKind.Numeric(numericType, numericOp)) operands)
                | Reinterpret(sourceType, targetType) ->
                    let operands = popMany 1

                    push (
                        newValue block.Id instructionIndex (ValueKind.ReinterpretValue(sourceType, targetType)) operands
                    )
                | Drop _ ->
                    let operand = pop ()

                    consumed.Add(
                        { BlockId = block.Id
                          InstructionIndex = instructionIndex
                          Operands = [ operand ] }
                    )
                | FunctionCall call ->
                    let operands = popMany call.Signature.Parameters.Length
                    let resultCount = call.Signature.Results.Length

                    for _ in 1..resultCount do
                        push (newValue block.Id instructionIndex ValueKind.CallResult operands)
                | HostFunctionCall call ->
                    let operands = popMany call.Signature.Parameters.Length
                    let resultCount = call.Signature.Results.Length

                    for _ in 1..resultCount do
                        push (newValue block.Id instructionIndex ValueKind.HostCallResult operands)
                | StringEqual ->
                    let operands = popMany 2
                    push (newValue block.Id instructionIndex ValueKind.StringEqualResult operands)
                | Load _
                | LoadNonNull _ ->
                    let operands = popMany 1
                    push (newValue block.Id instructionIndex ValueKind.UnknownValue operands)
                | Store _ ->
                    let operands = popMany 2

                    consumed.Add(
                        { BlockId = block.Id
                          InstructionIndex = instructionIndex
                          Operands = operands }
                    )
                | NewTable _
                | NewManagedTable _
                | NewRecord _
                | NewManagedRecord _
                | NewRecordTable _
                | NewManagedRecordTable _ -> push (newValue block.Id instructionIndex ValueKind.UnknownValue [])
                | _ ->
                    unsupported <- unsupported + 1
                    stack <- []

        { Values = List.ofSeq values
          Consumed = List.ofSeq consumed
          UnresolvedOperands = unresolved
          UnsupportedInstructions = unsupported }

    let private numericOperandCount numericOp =
        match numericOp with
        | NumericOp.IsZero
        | NumericOp.Negate -> 1
        | _ -> 2

    let private tryAnalyzeStack
        (localSsa: Map<struct (int * int), int option>)
        (function': WasmFunction)
        : Result option =
        let cfg = ForgeCfg.build function'
        let reachable = ForgeCfg.reachableBlocks cfg
        let blockById = cfg.Blocks |> List.map (fun block -> block.Id, block) |> Map.ofList

        let valuesById = System.Collections.Generic.Dictionary<int, Value>()
        let mutable nextId = 0
        let mutable unresolved = 0

        let allocate blockId instructionIndex kind =
            let id = nextId
            nextId <- nextId + 1

            valuesById.[id] <-
                { Id = id
                  BlockId = blockId
                  InstructionIndex = instructionIndex
                  Kind = kind
                  Operands = []
                  SsaValue = None }

            id

        let mutable failed = false

        let siteValues =
            System.Collections.Generic.Dictionary<struct (int * int), int list>()

        let ensureSite blockId instructionIndex kind resultCount =
            let key = struct (blockId, instructionIndex)

            match siteValues.TryGetValue key with
            | true, ids -> ids
            | _ ->
                let ids = [ for _ in 1..resultCount -> allocate blockId instructionIndex kind ]
                siteValues.[key] <- ids
                ids

        let setOperands (ids: int list) operands =
            for id in ids do
                let value = valuesById.[id]

                valuesById.[id] <- { value with Operands = operands }

        let phiAt = System.Collections.Generic.Dictionary<struct (int * int), int>()

        let ensurePhi blockId slot =
            let key = struct (blockId, slot)

            match phiAt.TryGetValue key with
            | true, id -> id
            | _ ->
                let id = allocate blockId -1 (ValueKind.StackPhi)

                phiAt.[key] <- id
                id

        let entryStacks = System.Collections.Generic.Dictionary<int, int list>()

        let incomingStacks =
            System.Collections.Generic.Dictionary<int, System.Collections.Generic.Dictionary<int, int list>>()

        let enqueueQueue = System.Collections.Generic.Queue<int>()

        let inQueue = System.Collections.Generic.HashSet<int>()

        let enqueue blockId =
            if inQueue.Add blockId then
                enqueueQueue.Enqueue blockId

        let consumedByBlock = System.Collections.Generic.Dictionary<int, Consumed list>()

        let transferBlock (block: ForgeCfg.Block) (entryStack: int list) =
            let mutable stack = entryStack
            let consumed = ResizeArray<Consumed>()
            let mutable terminated = false

            let pop () =
                match stack with
                | top :: rest ->
                    stack <- rest
                    Some top
                | [] ->
                    unresolved <- unresolved + 1
                    failed <- true
                    None

            let popMany count =
                let rec collect remaining acc =
                    if remaining = 0 then
                        Some(List.rev acc)
                    else
                        match pop () with
                        | Some value -> collect (remaining - 1) (value :: acc)
                        | None -> None

                collect count []

            let push value = stack <- value :: stack

            let pushResults ids =
                for id in ids do
                    push id

            let recordConsumed instructionIndex operands =
                consumed.Add(
                    { BlockId = block.Id
                      InstructionIndex = instructionIndex
                      Operands = operands }
                )

            let rec run instructionIndex instructions =
                if not terminated then
                    match instructions with
                    | [] -> ()
                    | instruction :: rest ->
                        let next () = run (instructionIndex + 1) rest

                        match instruction with
                        | SourcePoint _
                        | SourceFile _ -> next ()
                        | WasmInstruction.Constant constant ->
                            let id =
                                ensureSite block.Id instructionIndex (ValueKind.Constant constant) 1
                                |> List.head

                            push id
                            next ()
                        | LocalGet local ->
                            let ids = ensureSite block.Id instructionIndex (ValueKind.LocalRead local.Index) 1

                            let ssaValue =
                                Map.tryFind (struct (block.Id, instructionIndex)) localSsa
                                |> Option.defaultValue None

                            let id = ids.Head
                            let value = valuesById.[id]

                            valuesById.[id] <- { value with SsaValue = ssaValue }

                            push id
                            next ()
                        | GlobalGet _ ->
                            let id = ensureSite block.Id instructionIndex ValueKind.UnknownValue 1 |> List.head
                            push id
                            next ()
                        | GlobalSet _ ->
                            match pop () with
                            | Some value ->
                                recordConsumed instructionIndex [ Some value ]
                                next ()
                            | None -> ()
                        | LocalSet _
                        | LocalTee _ ->
                            match pop () with
                            | Some value ->
                                recordConsumed instructionIndex [ Some value ]

                                match instruction with
                                | LocalTee _ -> push value
                                | _ -> ()

                                next ()
                            | None -> ()
                        | WasmInstruction.Numeric(numericType, numericOp) ->
                            let operandCount = numericOperandCount numericOp

                            match popMany operandCount with
                            | Some operands ->
                                let id =
                                    ensureSite block.Id instructionIndex (ValueKind.Numeric(numericType, numericOp)) 1
                                    |> List.head

                                setOperands [ id ] (List.map Some operands)
                                push id
                                next ()
                            | None -> ()
                        | Reinterpret(sourceType, targetType) ->
                            match popMany 1 with
                            | Some operands ->
                                let id =
                                    ensureSite
                                        block.Id
                                        instructionIndex
                                        (ValueKind.ReinterpretValue(sourceType, targetType))
                                        1
                                    |> List.head

                                setOperands [ id ] (List.map Some operands)
                                push id
                                next ()
                            | None -> ()
                        | Drop _ ->
                            match pop () with
                            | Some value ->
                                recordConsumed instructionIndex [ Some value ]
                                next ()
                            | None -> ()
                        | FunctionCall call
                        | HostFunctionCall call ->
                            let kind =
                                match instruction with
                                | FunctionCall _ -> ValueKind.CallResult
                                | _ -> ValueKind.HostCallResult

                            match popMany call.Signature.Parameters.Length with
                            | Some operands ->
                                let resultCount = call.Signature.Results.Length

                                if resultCount > 0 then
                                    let ids = ensureSite block.Id instructionIndex kind resultCount

                                    setOperands ids (List.map Some operands)
                                    pushResults ids

                                next ()
                            | None -> ()
                        | StringEqual ->
                            match popMany 2 with
                            | Some operands ->
                                let id =
                                    ensureSite block.Id instructionIndex ValueKind.StringEqualResult 1 |> List.head

                                setOperands [ id ] (List.map Some operands)
                                push id
                                next ()
                            | None -> ()
                        | Load _
                        | LoadNonNull _
                        | ManagedRetain
                        | ManagedIsUnique
                        | ManagedDec ->
                            match popMany 1 with
                            | Some operands ->
                                let id = ensureSite block.Id instructionIndex ValueKind.UnknownValue 1 |> List.head

                                setOperands [ id ] (List.map Some operands)
                                push id
                                next ()
                            | None -> ()
                        | Store _
                        | TableGrow _
                        | TableRemove _
                        | TableCopyPayload _
                        | TableResize _
                        | TableSet _ ->
                            let count =
                                match instruction with
                                | Store _ -> 2
                                | TableSet _ -> 3
                                | _ -> 2

                            match popMany count with
                            | Some operands ->
                                recordConsumed instructionIndex (List.map Some operands)
                                next ()
                            | None -> ()
                        | ManagedRelease
                        | ManagedFree
                        | SliceRelease _
                        | TableFreePayload _ ->
                            match popMany 1 with
                            | Some operands ->
                                recordConsumed instructionIndex (List.map Some operands)
                                next ()
                            | None -> ()
                        | TableGet _ ->
                            match popMany 2 with
                            | Some operands ->
                                let id = ensureSite block.Id instructionIndex ValueKind.UnknownValue 1 |> List.head

                                setOperands [ id ] (List.map Some operands)
                                push id
                                next ()
                            | None -> ()
                        | SliceCreateAuto _
                        | SliceCreateManual _ ->
                            match popMany 3 with
                            | Some operands ->
                                let id = ensureSite block.Id instructionIndex ValueKind.UnknownValue 1 |> List.head

                                setOperands [ id ] (List.map Some operands)
                                push id
                                next ()
                            | None -> ()
                        | NewTable _
                        | NewManagedTable _
                        | NewRecord _
                        | NewManagedRecord _
                        | NewRecordTable _
                        | NewManagedRecordTable _ ->
                            let id = ensureSite block.Id instructionIndex ValueKind.UnknownValue 1 |> List.head

                            push id
                            next ()
                        | TableGetInline _
                        | TableGetInlineNonNull _
                        | TableGetInlineUnchecked _ ->
                            let id = ensureSite block.Id instructionIndex ValueKind.UnknownValue 1 |> List.head

                            push id
                            next ()
                        | TableSetInline _
                        | TableSetInlineNonNull _
                        | TableSetInlineUnchecked _ -> next ()
                        | FunctionReturn valueType ->
                            match valueType with
                            | Some _ ->
                                match pop () with
                                | Some value -> recordConsumed instructionIndex [ Some value ]
                                | None -> ()
                            | None -> ()

                            terminated <- true
                        | Unreachable
                        | LoopBreak _
                        | LoopContinue _ -> terminated <- true
                        | IfBlock _
                        | IfValue _
                        | WhileBlock _
                        | ForBlock _ ->
                            failed <- true
                            terminated <- true

            run 0 block.Instructions

            consumedByBlock.[block.Id] <- List.ofSeq consumed
            stack, terminated

        entryStacks.[cfg.Entry] <- []
        enqueue cfg.Entry
        let mutable iterations = 0
        let iterationLimit = max 64 (cfg.Blocks.Length * 16)

        while enqueueQueue.Count > 0 && not failed && iterations < iterationLimit do
            iterations <- iterations + 1
            let blockId = enqueueQueue.Dequeue()
            inQueue.Remove blockId |> ignore

            match Map.tryFind blockId blockById, entryStacks.TryGetValue blockId with
            | Some block, (true, entryStack) ->
                let outgoingStack, terminated = transferBlock block entryStack

                if not terminated && not failed then
                    let branchConsumesCondition =
                        match block.Successors with
                        | _ :: _ :: _ -> block.Successors.Length >= 2
                        | _ -> false

                    let outgoing =
                        if branchConsumesCondition then
                            match outgoingStack with
                            | _ :: rest -> rest
                            | [] ->
                                failed <- true
                                []
                        else
                            outgoingStack

                    if not failed then
                        for successor in block.Successors do
                            if reachable |> Set.contains successor then
                                let perBlock =
                                    match incomingStacks.TryGetValue successor with
                                    | true, existing -> existing
                                    | _ ->
                                        let created = System.Collections.Generic.Dictionary<int, int list>()

                                        incomingStacks.[successor] <- created
                                        created

                                perBlock.[blockId] <- outgoing

                                let incoming = perBlock |> Seq.map (fun pair -> pair.Value) |> Seq.toList

                                if incoming |> List.exists (fun stack -> stack.Length <> outgoing.Length) then
                                    failed <- true
                                else
                                    let mutable merged = []
                                    let mutable slot = 0
                                    let mutable valid = true

                                    let rec mergeSlots remaining =
                                        match remaining with
                                        | [] -> ()
                                        | _ ->
                                            let values = incoming |> List.map (fun stack -> List.item slot stack)

                                            let distinct = List.distinct values

                                            let value =
                                                match phiAt.TryGetValue(struct (successor, slot)) with
                                                | true, phiId ->
                                                    let phi = valuesById.[phiId]

                                                    valuesById.[phiId] <-
                                                        { phi with
                                                            Operands = List.map Some values }

                                                    phiId
                                                | _ ->
                                                    if distinct.Length = 1 then
                                                        distinct.Head
                                                    else
                                                        let phiId = ensurePhi successor slot
                                                        let phi = valuesById.[phiId]

                                                        valuesById.[phiId] <-
                                                            { phi with
                                                                Operands = List.map Some values }

                                                        phiId

                                            merged <- value :: merged
                                            slot <- slot + 1
                                            mergeSlots (List.tail remaining)

                                    mergeSlots outgoing

                                    if valid then
                                        let merged = List.rev merged

                                        match entryStacks.TryGetValue successor with
                                        | true, previous when previous = merged -> ()
                                        | _ ->
                                            entryStacks.[successor] <- merged
                                            enqueue successor

                                    if failed then
                                        valid <- false
            | _ -> ()

        if failed || iterations >= iterationLimit then
            None
        else
            let consumed = consumedByBlock.Values |> Seq.collect id |> Seq.toList

            let phiValues =
                phiAt
                |> Seq.sortBy (fun pair -> pair.Key)
                |> Seq.map (fun pair -> valuesById.[pair.Value])
                |> Seq.toList

            let instructionValues =
                siteValues
                |> Seq.sortBy (fun pair -> pair.Key)
                |> Seq.collect (fun pair ->
                    pair.Value
                    |> List.sortBy (fun id -> valuesById.[id].InstructionIndex)
                    |> List.map (fun id -> valuesById.[id]))
                |> Seq.toList

            Some
                { Values = phiValues @ instructionValues
                  Consumed = consumed
                  UnresolvedOperands = unresolved
                  UnsupportedInstructions = 0 }

    let analyze (function': WasmFunction) = analyzeBlockLocal Map.empty function'

    let analyzeWithSsa (function': WasmFunction) (ssa: ForgeSsa.Result) =
        let localSsa =
            ssa.Uses
            |> List.map (fun localUse -> struct (localUse.BlockId, localUse.InstructionIndex), localUse.Value)
            |> Map.ofList

        match tryAnalyzeStack localSsa function' with
        | Some result -> result
        | None -> analyzeBlockLocal localSsa function'

    let numericResultType (operandType: ValType) (operation: NumericOp) =
        match operation with
        | NumericOp.Equal
        | NumericOp.NotEqual
        | NumericOp.LessThan
        | NumericOp.GreaterThan
        | NumericOp.LessOrEqual
        | NumericOp.GreaterOrEqual
        | NumericOp.UnsignedLessThan
        | NumericOp.UnsignedLessOrEqual
        | NumericOp.UnsignedGreaterOrEqual
        | NumericOp.UnsignedGreaterThan
        | NumericOp.IsZero -> ValType.I32
        | _ -> operandType
