namespace Yenscript.Core

/// First real value-numbering transformation. It applies only the conservative
/// elimination candidates selected by ForgeValueNumbering: the first value is
/// materialized with a scratch local (LocalTee), and the dominated duplicate
/// instruction sequence is replaced with a LocalGet of that scratch local.
module ForgeGvn =
    let rec private replaceAtPath
        (path: int list)
        (transform: WasmInstruction list -> WasmInstruction list)
        (instructions: WasmInstruction list)
        =
        match path with
        | [] -> transform instructions
        | instructionIndex :: slot :: rest ->
            instructions
            |> List.mapi (fun index instruction ->
                if index <> instructionIndex then
                    instruction
                else
                    match slot, instruction with
                    | 0, IfBlock(yes, no) -> IfBlock(replaceAtPath rest transform yes, no)
                    | 1, IfBlock(yes, no) -> IfBlock(yes, replaceAtPath rest transform no)
                    | 0, IfValue(resultType, yes, no) -> IfValue(resultType, replaceAtPath rest transform yes, no)
                    | 1, IfValue(resultType, yes, no) -> IfValue(resultType, yes, replaceAtPath rest transform no)
                    | 0, WhileBlock(condition, body) -> WhileBlock(replaceAtPath rest transform condition, body)
                    | 1, WhileBlock(condition, body) -> WhileBlock(condition, replaceAtPath rest transform body)
                    | 0, ForBlock(condition, body, step) ->
                        ForBlock(replaceAtPath rest transform condition, body, step)
                    | 1, ForBlock(condition, body, step) ->
                        ForBlock(condition, replaceAtPath rest transform body, step)
                    | 2, ForBlock(condition, body, step) ->
                        ForBlock(condition, body, replaceAtPath rest transform step)
                    | _ -> instruction)
        | _ -> transform instructions

    let private applyEdits (instructions: WasmInstruction list) (edits: (int * int * WasmInstruction list) list) =
        edits
        |> List.sortByDescending (fun (position, _, _) -> position)
        |> List.fold
            (fun current (position, removeCount, replacement) ->
                let before = current |> List.truncate position
                let after = current |> List.skip (position + removeCount)
                before @ replacement @ after)
            instructions

    let private applyCandidate
        (function': WasmFunction)
        (cfg: ForgeCfg.Cfg)
        (values: ForgeValues.Result)
        (candidate: ForgeValueNumbering.EliminationCandidate)
        =
        let blockById = cfg.Blocks |> List.map (fun block -> block.Id, block) |> Map.ofList

        let valueById =
            values.Values |> List.map (fun value -> value.Id, value) |> Map.ofList

        match Map.tryFind candidate.FirstValueId valueById, Map.tryFind candidate.DuplicateValueId valueById with
        | Some firstValue, Some duplicateValue ->
            match Map.tryFind firstValue.BlockId blockById, Map.tryFind duplicateValue.BlockId blockById with
            | Some firstBlock, Some duplicateBlock ->
                let scratchIndex = function'.Signature.Parameters.Length + function'.Locals.Length

                let scratchType =
                    match firstValue.Kind with
                    | ForgeValues.Numeric(numericType, numericOperation) ->
                        ForgeValues.numericResultType numericType numericOperation
                    | ForgeValues.ReinterpretValue(_, targetType) -> targetType
                    | ForgeValues.StringEqualResult -> ValType.I32
                    | _ -> ValType.I32

                let scratchLocal =
                    { Index = scratchIndex
                      Type = scratchType }

                let edits =
                    System.Collections.Generic.Dictionary<int list, ResizeArray<int * int * WasmInstruction list>>()

                let addEdit path edit =
                    match edits.TryGetValue path with
                    | true, existing -> existing.Add edit
                    | _ ->
                        let created = ResizeArray<int * int * WasmInstruction list>()
                        created.Add edit
                        edits.[path] <- created

                addEdit
                    firstBlock.ListPath
                    (firstBlock.StartIndex + firstValue.InstructionIndex + 1, 0, [ LocalTee scratchLocal ])

                if candidate.RemoveOperands then
                    addEdit
                        duplicateBlock.ListPath
                        (duplicateBlock.StartIndex + duplicateValue.InstructionIndex
                         - candidate.OperandCount,
                         candidate.OperandCount + 1,
                         [ LocalGet scratchLocal ])
                else
                    addEdit
                        duplicateBlock.ListPath
                        (duplicateBlock.StartIndex + duplicateValue.InstructionIndex,
                         1,
                         [ for operandType in candidate.OperandTypes -> Drop operandType ]
                         @ [ LocalGet scratchLocal ])

                let mutable body = function'.Body

                for path in edits.Keys |> Seq.toList |> List.sortDescending do
                    let pathEdits = edits.[path]
                    body <- replaceAtPath path (fun instructions -> applyEdits instructions (List.ofSeq pathEdits)) body

                Some
                    { function' with
                        Body = body
                        Locals = function'.Locals @ [ scratchLocal ] }
            | _ -> None
        | _ -> None

    let eliminateWithLimit (maxChanges: int) (function': WasmFunction) =
        let mutable current = function'
        let mutable changes = 0
        let mutable keepGoing = true

        while keepGoing && changes < maxChanges do
            let cfg = ForgeCfg.build current
            let ssa = current |> ForgeUseDef.analyze |> ForgeSsa.build
            let values = ForgeValues.analyzeWithSsa current ssa
            let numbered = ForgeValueNumbering.number values

            match ForgeValueNumbering.eliminationCandidates current values numbered with
            | candidate :: _ ->
                match applyCandidate current cfg values candidate with
                | Some transformed ->
                    current <- transformed
                    changes <- changes + 1
                | None -> keepGoing <- false
            | [] -> keepGoing <- false

        current, changes

    let eliminate (function': WasmFunction) = eliminateWithLimit 4 function'
