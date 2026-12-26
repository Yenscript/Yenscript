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
        | ReinterpretKey of int
        | UniqueKey of int

    type Number =
        { ValueId: int
          Number: int
          Key: ExprKey
          FirstValue: int option }

    type Result =
        { Numbers: Number list
          Redundant: int }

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
                | ForgeValues.ReinterpretValue ->
                    value.Operands
                    |> List.tryPick (fun operand ->
                        match operand with
                        | Some operandId ->
                            match valueNumbers.TryGetValue operandId with
                            | true, number -> Some(ReinterpretKey number)
                            | _ -> None
                        | None -> None)
                    |> Option.defaultValue (UniqueKey value.Id)
                | ForgeValues.CallResult
                | ForgeValues.HostCallResult
                | ForgeValues.StringEqualResult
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
