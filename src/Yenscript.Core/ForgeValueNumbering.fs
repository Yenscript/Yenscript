namespace Yenscript.Core

/// Value numbering over the explicit value graph. It groups equivalent pure
/// expressions (constants, SSA local reads, reinterpret and numeric operations)
/// even when they appear in different CFG blocks. Calls and memory operations
/// remain unique because their effects are not modeled as pure here.
module ForgeValueNumbering =
    type ExprKey =
        | ConstantKey of WasmConstant
        | SsaKey of int
        | NumericKey of ValType * NumericOp * int list
        | ReinterpretKey of ValType * ValType * int
        | StringEqualKey of int * int
        | UniqueKey of int

    type Number =
        { ValueId: int
          Number: int
          Key: ExprKey
          FirstValue: int option }

    type Result =
        { Numbers: Number list; Redundant: int }

    type EliminationCandidate =
        { FirstValueId: int
          DuplicateValueId: int
          Number: int
          BlockId: int
          InstructionIndex: int
          OperandCount: int
          OperandTypes: ValType list
          RemoveOperands: bool }

    let number (values: ForgeValues.Result) =
        let valueNumbers = System.Collections.Generic.Dictionary<int, int>()
        let seen = System.Collections.Generic.Dictionary<ExprKey, int>()
        let numbers = ResizeArray<Number>()
        let mutable nextNumber = 0
        let mutable redundant = 0

        let getNumber (valueId: int) =
            let number = nextNumber
            nextNumber <- nextNumber + 1
            valueNumbers.[valueId] <- number
            number

        for value in values.Values do
            let key =
                match value.Kind with
                | ForgeValues.Constant constant -> ConstantKey constant
                | ForgeValues.LocalRead _ ->
                    match value.SsaValue with
                    | Some ssaValue -> SsaKey ssaValue
                    | None -> UniqueKey value.Id
                | ForgeValues.Numeric(numericType, numericOp) ->
                    let operands =
                        value.Operands
                        |> List.choose (fun operand ->
                            match operand with
                            | Some operandId ->
                                match valueNumbers.TryGetValue operandId with
                                | true, number -> Some number
                                | _ -> None
                            | None -> None)

                    if operands.Length = value.Operands.Length && not value.Operands.IsEmpty then
                        NumericKey(numericType, numericOp, operands)
                    else
                        UniqueKey value.Id
                | ForgeValues.ReinterpretValue(sourceType, targetType) ->
                    value.Operands
                    |> List.tryPick (fun operand ->
                        match operand with
                        | Some operandId ->
                            match valueNumbers.TryGetValue operandId with
                            | true, number -> Some(ReinterpretKey(sourceType, targetType, number))
                            | _ -> None
                        | None -> None)
                    |> Option.defaultValue (UniqueKey value.Id)
                | ForgeValues.StringEqualResult ->
                    let operands =
                        value.Operands
                        |> List.choose (fun operand ->
                            match operand with
                            | Some operandId ->
                                match valueNumbers.TryGetValue operandId with
                                | true, number -> Some number
                                | _ -> None
                            | None -> None)

                    if operands.Length = 2 then
                        StringEqualKey(operands.[0], operands.[1])
                    else
                        UniqueKey value.Id
                | ForgeValues.CallResult
                | ForgeValues.HostCallResult
                | ForgeValues.StackPhi
                | ForgeValues.UnknownValue -> UniqueKey value.Id

            match seen.TryGetValue key with
            | true, firstValue ->
                let number = valueNumbers.[firstValue]
                valueNumbers.[value.Id] <- number
                redundant <- redundant + 1

                numbers.Add(
                    { ValueId = value.Id
                      Number = number
                      Key = key
                      FirstValue = Some firstValue }
                )
            | _ ->
                let number = getNumber value.Id
                seen.[key] <- value.Id

                numbers.Add(
                    { ValueId = value.Id
                      Number = number
                      Key = key
                      FirstValue = None }
                )

        { Numbers = List.ofSeq numbers
          Redundant = redundant }

    let eliminationCandidates (function': WasmFunction) (values: ForgeValues.Result) (numbered: Result) =
        let cfg = ForgeCfg.build function'
        let blocks = cfg.Blocks |> List.map (fun block -> block.Id, block) |> Map.ofList
        let dominators = ForgeCfg.computeDominators cfg

        let valueById =
            values.Values |> List.map (fun value -> value.Id, value) |> Map.ofList

        let valueAtSite =
            values.Values
            |> List.map (fun value -> struct (value.BlockId, value.InstructionIndex), value.Id)
            |> Map.ofList

        let pureOperation (kind: ForgeValues.ValueKind) =
            match kind with
            | ForgeValues.Numeric(numericType, numericOp) when numericType = ValType.I32 || numericType = ValType.F32 ->
                let operandCount =
                    match numericOp with
                    | NumericOp.IsZero
                    | NumericOp.Negate -> 1
                    | _ -> 2

                Some(numericType, operandCount, List.replicate operandCount numericType)
            | ForgeValues.ReinterpretValue(sourceType, targetType) when
                sourceType = ValType.I32 || sourceType = ValType.F32
                ->
                Some(targetType, 1, [ sourceType ])
            | ForgeValues.StringEqualResult -> Some(ValType.I32, 2, [ ValType.I32; ValType.I32 ])
            | _ -> None

        let candidates = ResizeArray<EliminationCandidate>()

        for number in numbered.Numbers do
            match number.FirstValue with
            | None -> ()
            | Some firstValueId ->
                match Map.tryFind firstValueId valueById, Map.tryFind number.ValueId valueById with
                | Some firstValue, Some duplicateValue ->
                    match pureOperation firstValue.Kind, pureOperation duplicateValue.Kind with
                    | Some(firstType, firstArity, firstTypes), Some(duplicateType, duplicateArity, duplicateTypes) when
                        firstType = duplicateType
                        && firstArity = duplicateArity
                        && firstTypes = duplicateTypes
                        && firstValue.Operands.Length = firstArity
                        && duplicateValue.Operands.Length = duplicateArity
                        && duplicateValue.Operands |> List.forall Option.isSome
                        && firstValue.Operands |> List.forall Option.isSome
                        && (dominators.[duplicateValue.BlockId] |> Set.contains firstValue.BlockId)
                        ->
                        match Map.tryFind duplicateValue.BlockId blocks with
                        | Some duplicateBlock ->
                            let operands = duplicateValue.Operands |> List.choose id
                            let mutable immediateOperands = true

                            for operandIndex in 0 .. operands.Length - 1 do
                                let instructionIndex = duplicateValue.InstructionIndex - 1 - operandIndex

                                if instructionIndex < 0 || instructionIndex >= duplicateBlock.Instructions.Length then
                                    immediateOperands <- false
                                else
                                    match duplicateBlock.Instructions.[instructionIndex] with
                                    | LocalGet _
                                    | Constant _ ->
                                        match
                                            Map.tryFind (struct (duplicateValue.BlockId, instructionIndex)) valueAtSite
                                        with
                                        | Some valueId when valueId = operands.[operandIndex] -> ()
                                        | _ -> immediateOperands <- false
                                    | _ -> immediateOperands <- false

                            candidates.Add(
                                { FirstValueId = firstValueId
                                  DuplicateValueId = duplicateValue.Id
                                  Number = number.Number
                                  BlockId = duplicateValue.BlockId
                                  InstructionIndex = duplicateValue.InstructionIndex
                                  OperandCount = operands.Length
                                  OperandTypes = duplicateTypes
                                  RemoveOperands = immediateOperands }
                            )
                        | None -> ()
                    | _ -> ()
                | _ -> ()

        List.ofSeq candidates
