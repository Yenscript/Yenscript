namespace Yenscript.Core

/// Debug-only source ranges. `FileReference` uses the same references as WAT
/// source markers: `\u0000main` for the main source and module keys otherwise.
type DebugSourceSpan =
    { FileReference: string
      StartLine: int
      StartColumn: int
      EndLine: int
      EndColumn: int }

type DebugVariableInfo =
    { DebugFunctionIndex: int
      DebugName: string
      DebugKind: string
      DebugLocalIndex: int
      DebugType: string
      DebugSpan: DebugSourceSpan }

type DebugExpressionInfo =
    { DebugFunctionIndex: int
      DebugKind: string
      DebugSpan: DebugSourceSpan }

type DebugFunctionInfo =
    { DebugFunctionIndex: int
      DebugName: string
      DebugSpan: DebugSourceSpan
      DebugVariables: DebugVariableInfo array
      DebugExpressions: DebugExpressionInfo array }

type WasmDebugInfo = { Functions: DebugFunctionInfo array }

module DebugInfo =
    let mainFileReference = "\u0000main"

    let empty = { Functions = [||] }

    /// Rewrites IR-local function indices to the binary function indices used
    /// by the WebAssembly code section and instruction metadata.
    let remapFunctionIndices (remap: Map<int, int>) (debug: WasmDebugInfo) =
        let index value =
            Map.tryFind value remap |> Option.defaultValue value

        { Functions =
            debug.Functions
            |> Array.map (fun functionInfo ->
                { functionInfo with
                    DebugFunctionIndex = index functionInfo.DebugFunctionIndex
                    DebugVariables =
                        functionInfo.DebugVariables
                        |> Array.map (fun variable ->
                            { variable with
                                DebugFunctionIndex = index variable.DebugFunctionIndex })
                    DebugExpressions =
                        functionInfo.DebugExpressions
                        |> Array.map (fun expression ->
                            { expression with
                                DebugFunctionIndex = index expression.DebugFunctionIndex }) }) }

    let spanOf (fileReference: string) (span: SourceSpan) =
        { FileReference = fileReference
          StartLine = span.Start.Line
          StartColumn = span.Start.Column
          EndLine = span.End.Line
          EndColumn = span.End.Column }

    let private expressionKind (kind: ExprKind) =
        match kind with
        | Integer _
        | UnsignedInteger _ -> "integer"
        | Float _ -> "float"
        | Text _ -> "text"
        | Boolean _ -> "boolean"
        | Null -> "null"
        | Name _ -> "name"
        | Member _ -> "member"
        | OptionalMember _ -> "optional-member"
        | Call _ -> "call"
        | TypeApplication _ -> "type-application"
        | ColonCall _ -> "colon-call"
        | OptionalColonCall _ -> "optional-colon-call"
        | RangeSlice _ -> "range-slice"
        | Table _ -> "table"
        | Binary _ -> "binary"
        | Unary _ -> "unary"
        | Interpolated _ -> "interpolated"
        | IfExpression _ -> "if-expression"
        | SwitchExpression _ -> "switch-expression"
        | RecordLiteral _ -> "record-literal"
        | Lambda _ -> "lambda"
        | Intrinsic _ -> "intrinsic"
        | PipeVariant _ -> "pipe-variant"
        | LabeledBlock _ -> "labeled-block"
        | DaoReset _ -> "dao-reset"
        | ErrorPropagation _ -> "error-propagation"
        | Coalesce _ -> "coalesce"
        | OrElseControl _ -> "or-else-control"

    let collectExpressions
        (fileReference: string)
        (functionIndex: int)
        (body: Statement list)
        : DebugExpressionInfo array =
        let results = ResizeArray<DebugExpressionInfo>()

        let addExpression (expr: Expr) =
            results.Add(
                { DebugFunctionIndex = functionIndex
                  DebugKind = expressionKind expr.Kind
                  DebugSpan = spanOf fileReference expr.Span }
            )

        let rec walkStatements statements =
            for statement in statements do
                walkStatement statement

        and walkStatement (statement: Statement) =
            match statement.Kind with
            | Variable(_, _, Some initial) -> walkExpression initial
            | Variable(_, _, None)
            | Break
            | Continue
            | ContinueLabel _ -> ()
            | Constant(_, _, initial) -> walkExpression initial
            | Assignment(target, value) ->
                walkExpression target
                walkExpression value
            | CompoundAssignment(target, _, value) ->
                walkExpression target
                walkExpression value
            | ExpressionStatement expr -> walkExpression expr
            | Defer body -> walkStatements body
            | Return(Some value) -> walkExpression value
            | Return None -> ()
            | If(condition, yes, no) ->
                walkExpression condition
                walkStatements yes
                walkStatements no
            | While(condition, body) ->
                walkExpression condition
                walkStatements body
            | For(initial, condition, increment, body) ->
                walkStatement initial
                walkExpression condition
                walkStatement increment
                walkStatements body
            | ForRange(_, startValue, finishValue, _, body) ->
                walkExpression startValue
                walkExpression finishValue
                walkStatements body
            | ForIn(_, _, collection, body) ->
                walkExpression collection
                walkStatements body
            | BreakLabel(_, value) -> value |> Option.iter walkExpression
            | Labeled(_, inner) -> walkStatement inner
            | DaoWrapped(_, _, inner) -> walkStatement inner
            | Switch(discriminant, cases, defaultBody) ->
                walkExpression discriminant

                for case in cases do
                    for value in case.Values do
                        walkExpression value

                    walkStatements case.Arm

                defaultBody |> Option.iter walkStatements

        and walkExpression (expr: Expr) =
            addExpression expr

            match expr.Kind with
            | Name _
            | Integer _
            | UnsignedInteger _
            | Float _
            | Text _
            | Boolean _
            | Null
            | Intrinsic _
            | PipeVariant _ -> ()
            | Member(receiver, _)
            | OptionalMember(receiver, _)
            | Unary(_, receiver)
            | DaoReset(receiver, _)
            | TypeApplication(receiver, _)
            | ErrorPropagation(receiver) -> walkExpression receiver
            | Call(callee, arguments)
            | ColonCall(callee, _, arguments)
            | OptionalColonCall(callee, _, arguments) ->
                walkExpression callee
                arguments |> List.iter walkExpression
            | RangeSlice(receiver, startIndex, endIndex, _) ->
                walkExpression receiver
                startIndex |> Option.iter walkExpression
                endIndex |> Option.iter walkExpression
            | Table elements -> elements |> List.iter walkExpression
            | Binary(_, left, right)
            | Coalesce(left, right) ->
                walkExpression left
                walkExpression right
            | Interpolated parts ->
                for part in parts do
                    match part with
                    | LiteralPart _ -> ()
                    | HolePart hole -> walkExpression hole
            | IfExpression(condition, yes, no) ->
                walkExpression condition
                walkExpression yes
                walkExpression no
            | SwitchExpression(discriminant, cases, defaultArm) ->
                walkExpression discriminant

                for case in cases do
                    for value in case.Values do
                        walkExpression value

                    walkExpression case.Arm

                defaultArm |> Option.iter walkExpression
            | RecordLiteral(_, fields) ->
                for _, value in fields do
                    walkExpression value
            | Lambda(_, body) -> walkExpression body
            | LabeledBlock(_, body) -> walkStatements body
            | OrElseControl(left, body) ->
                walkExpression left
                walkStatements body

        walkStatements body
        results.ToArray()
