namespace Yenscript.Core

/// First explicit value graph over CFG blocks. It symbolically executes the
/// stack inside each block and assigns value ids to constants, local reads,
/// numeric operations, casts and call results. Cross-block stack values are
/// intentionally left as unresolved operands for the next SSA iteration.
module ForgeValues =
    type ValueKind =
        | Constant of WasmConstant
        | LocalRead of int
        | Numeric of ValType * NumericOp
        | ReinterpretValue
        | CallResult
        | HostCallResult
        | StringEqualResult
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

    let private analyzeCore
        (localSsa: Map<struct (int * int), int option>)
        (function': WasmFunction)
        =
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

            let popMany count =
                [ for _ in 1 .. count -> pop () ]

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
                        { values.[valueId] with SsaValue = ssaValue }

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
                            | None ->
                                push (newValue block.Id instructionIndex ValueKind.UnknownValue [])
                        | _ -> ()
                | WasmInstruction.Numeric(numericType, numericOp) ->
                    let operandCount =
                        match numericOp with
                        | NumericOp.IsZero
                        | NumericOp.Negate -> 1
                        | _ -> 2

                    let operands = popMany operandCount
                    push (newValue block.Id instructionIndex (ValueKind.Numeric(numericType, numericOp)) operands)
                | Reinterpret _ ->
                    let operands = popMany 1
                    push (newValue block.Id instructionIndex ValueKind.ReinterpretValue operands)
                | Drop _ ->
                    let operand = pop ()
                    consumed.Add(
                        { BlockId = block.Id
                          InstructionIndex = instructionIndex
                          Operands = [ operand ] }
                    )
                | FunctionCall call ->
                    let operands = popMany call.Signature.Parameters.Length
                    push (newValue block.Id instructionIndex ValueKind.CallResult operands)
                | HostFunctionCall call ->
                    let operands = popMany call.Signature.Parameters.Length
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
                | NewManagedRecordTable _ ->
                    push (newValue block.Id instructionIndex ValueKind.UnknownValue [])
                | _ ->
                    unsupported <- unsupported + 1
                    stack <- []

        { Values = List.ofSeq values
          Consumed = List.ofSeq consumed
          UnresolvedOperands = unresolved
          UnsupportedInstructions = unsupported }

    let analyze (function': WasmFunction) =
        analyzeCore Map.empty function'

    let analyzeWithSsa (function': WasmFunction) (ssa: ForgeSsa.Result) =
        let localSsa =
            ssa.Uses
            |> List.map (fun localUse ->
                struct (localUse.BlockId, localUse.InstructionIndex), localUse.Value)
            |> Map.ofList

        analyzeCore localSsa function'
