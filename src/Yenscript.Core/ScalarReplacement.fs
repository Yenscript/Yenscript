namespace Yenscript.Core

open System
open System.Collections.Generic

/// Finds local option/result values whose only reads are tag/payload method
/// calls. Those locals can keep their tag and payload in Wasm locals instead of
/// allocating a temporary managed record.
module ScalarReplacement =
    let private ignoreCaseEquals (left: string) (right: string) =
        String.Equals(left, right, StringComparison.OrdinalIgnoreCase)

    let private allowedMethod (sliceMode: bool) (name: string) =
        if sliceMode then
            ignoreCaseEquals name "Get"
            || ignoreCaseEquals name "GetView"
            || ignoreCaseEquals name "Set"
        else
            ignoreCaseEquals name "IsSome"
            || ignoreCaseEquals name "IsNone"
            || ignoreCaseEquals name "IsOk"
            || ignoreCaseEquals name "IsErr"
            || ignoreCaseEquals name "Unwrap"
            || ignoreCaseEquals name "UnwrapErr"

    let private increment (counts: Dictionary<string, int>) (name: string) =
        match counts.TryGetValue name with
        | true, count -> counts.[name] <- count + 1
        | _ -> counts.[name] <- 1

    /// Names that are declared exactly once and are referenced only as the
    /// receiver of an option/result method call. The lowering still verifies
    /// the declaration type and the direct constructor initializer.
    let private candidateNamesFor (sliceMode: bool) (functionDecl: FunctionDeclaration) =
        let declared = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        let totalRefs = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        let allowedRefs = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)

        let rec walkBlock (statements: Statement list) =
            for statement in statements do
                walkStatement statement

        and walkStatement (statement: Statement) =
            match statement.Kind with
            | Variable(name, _, initial) ->
                increment declared name
                initial |> Option.iter walkExpr
            | StatementKind.Constant(name, _, initial) ->
                increment declared name
                walkExpr initial
            | Assignment(target, value) ->
                walkExpr target
                walkExpr value
            | CompoundAssignment(target, _, value) ->
                walkExpr target
                walkExpr value
            | ExpressionStatement expr -> walkExpr expr
            | Defer body -> walkBlock body
            | Return value -> value |> Option.iter walkExpr
            | If(condition, yes, no) ->
                walkExpr condition
                walkBlock yes
                walkBlock no
            | While(condition, body) ->
                walkExpr condition
                walkBlock body
            | For(initial, condition, increment, body) ->
                walkStatement initial
                walkExpr condition
                walkStatement increment
                walkBlock body
            | ForIn(itemName, _, collection, body) ->
                increment declared itemName
                walkExpr collection
                walkBlock body
            | ForRange(itemName, startValue, finishValue, _, body) ->
                increment declared itemName
                walkExpr startValue
                walkExpr finishValue
                walkBlock body
            | DaoWrapped(_, _, inner) -> walkStatement inner
            | Switch(discriminant, cases, defaultBody) ->
                walkExpr discriminant

                for case in cases do
                    case.Values |> List.iter walkExpr
                    walkBlock case.Arm

                defaultBody |> Option.iter walkBlock
            | Break
            | Continue -> ()
            | BreakLabel(_, value) -> value |> Option.iter walkExpr
            | ContinueLabel _ -> ()
            | Labeled(_, inner) -> walkStatement inner

        and walkExpr (expr: Expr) =
            match expr.Kind with
            | Integer _
            | UnsignedInteger _
            | Float _
            | Text _
            | Boolean _
            | Null -> ()
            | Name name -> increment totalRefs name
            | TypeApplication(target, _) -> walkExpr target
            | Member({ Kind = Name name }, fieldName) when sliceMode && ignoreCaseEquals fieldName "Length" ->
                increment allowedRefs name
            | Member(receiver, _) -> walkExpr receiver
            | Call(callee, arguments) ->
                walkExpr callee
                arguments |> List.iter walkExpr
            | ColonCall(receiver, methodName, arguments) ->
                match receiver.Kind with
                | Name name when allowedMethod sliceMode methodName ->
                    increment allowedRefs name
                    arguments |> List.iter walkExpr
                | _ ->
                    walkExpr receiver
                    arguments |> List.iter walkExpr
            | OptionalMember(receiver, _) ->
                match receiver.Kind with
                | Name name when not sliceMode -> increment allowedRefs name
                | _ -> walkExpr receiver
            | OptionalColonCall(receiver, _, arguments) ->
                match receiver.Kind with
                | Name name when not sliceMode ->
                    increment allowedRefs name
                    arguments |> List.iter walkExpr
                | _ ->
                    walkExpr receiver
                    arguments |> List.iter walkExpr
            | RangeSlice(receiver, startIndex, endIndex, _) ->
                walkExpr receiver
                startIndex |> Option.iter walkExpr
                endIndex |> Option.iter walkExpr
            | Table elements -> elements |> List.iter walkExpr
            | Binary(_, left, right) ->
                walkExpr left
                walkExpr right
            | Unary(_, operand) -> walkExpr operand
            | Interpolated parts ->
                for part in parts do
                    match part with
                    | LiteralPart _ -> ()
                    | HolePart hole -> walkExpr hole
            | IfExpression(condition, thenValue, elseValue) ->
                walkExpr condition
                walkExpr thenValue
                walkExpr elseValue
            | SwitchExpression(discriminant, cases, defaultArm) ->
                walkExpr discriminant

                for case in cases do
                    case.Values |> List.iter walkExpr
                    walkExpr case.Arm

                defaultArm |> Option.iter walkExpr
            | RecordLiteral(_, fields) -> fields |> List.iter (fun (_, value) -> walkExpr value)
            | Lambda(parameters, body) ->
                for (name, _) in parameters do
                    increment declared name

                walkExpr body
            | Intrinsic _ -> ()
            | PipeVariant _ -> ()
            | DaoReset(receiver, _) -> walkExpr receiver
            | ErrorPropagation({ Kind = Name name }) when not sliceMode -> increment allowedRefs name
            | ErrorPropagation(inner) -> walkExpr inner
            | Coalesce({ Kind = Name name }, fallback) when not sliceMode ->
                increment allowedRefs name
                walkExpr fallback
            | Coalesce(left, fallback) ->
                walkExpr left
                walkExpr fallback
            | OrElseControl({ Kind = Name name }, body) when not sliceMode ->
                increment allowedRefs name
                walkBlock body
            | OrElseControl(left, body) ->
                walkExpr left
                walkBlock body
            | LabeledBlock(_, body) -> walkBlock body

        for parameter in functionDecl.Parameters do
            increment declared parameter.Name

        walkBlock functionDecl.Body

        let candidates = HashSet<string>(StringComparer.OrdinalIgnoreCase)

        for KeyValue(name, declarationCount) in declared do
            if declarationCount = 1 then
                let refs =
                    match totalRefs.TryGetValue name with
                    | true, value -> value
                    | _ -> 0

                let allowed =
                    match allowedRefs.TryGetValue name with
                    | true, value -> value
                    | _ -> 0

                if allowed > 0 && refs = 0 then
                    candidates.Add name |> ignore

        candidates

    /// Names whose only uses are slice methods and `.Length`.
    let sliceCandidateNames (functionDecl: FunctionDeclaration) = candidateNamesFor true functionDecl

    /// Names whose only uses are option/result tag and payload methods.
    let candidateNames (functionDecl: FunctionDeclaration) = candidateNamesFor false functionDecl

    /// Names whose only uses are field reads or simple field writes of a local
    /// record literal. The compiler still checks that the declaration is a
    /// primitive record and that the initializer is a matching record literal
    /// before scalarizing.
    let recordCandidateNames (functionDecl: FunctionDeclaration) =
        let declared = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        let totalRefs = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        let allowedRefs = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)

        let rec walkBlock (statements: Statement list) =
            for statement in statements do
                walkStatement statement

        and walkStatement (statement: Statement) =
            match statement.Kind with
            | Variable(name, _, initial) ->
                increment declared name
                initial |> Option.iter walkExpr
            | StatementKind.Constant(name, _, initial) ->
                increment declared name
                walkExpr initial
            | Assignment(target, value) ->
                walkTarget true target
                walkExpr value
            | CompoundAssignment(target, _, value) ->
                walkTarget false target
                walkExpr value
            | ExpressionStatement expr -> walkExpr expr
            | Defer body -> walkBlock body
            | Return value -> value |> Option.iter walkExpr
            | If(condition, yes, no) ->
                walkExpr condition
                walkBlock yes
                walkBlock no
            | While(condition, body) ->
                walkExpr condition
                walkBlock body
            | For(initial, condition, increment, body) ->
                walkStatement initial
                walkExpr condition
                walkStatement increment
                walkBlock body
            | ForIn(itemName, _, collection, body) ->
                increment declared itemName
                walkExpr collection
                walkBlock body
            | ForRange(itemName, startValue, finishValue, _, body) ->
                increment declared itemName
                walkExpr startValue
                walkExpr finishValue
                walkBlock body
            | DaoWrapped(_, _, inner) -> walkStatement inner
            | Switch(discriminant, cases, defaultBody) ->
                walkExpr discriminant

                for case in cases do
                    case.Values |> List.iter walkExpr
                    walkBlock case.Arm

                defaultBody |> Option.iter walkBlock
            | Break
            | Continue -> ()
            | BreakLabel(_, value) -> value |> Option.iter walkExpr
            | ContinueLabel _ -> ()
            | Labeled(_, inner) -> walkStatement inner

        and walkTarget (allowFieldWrite: bool) (expr: Expr) =
            match expr.Kind with
            | Name name -> increment totalRefs name
            | Member({ Kind = Name name }, _) when allowFieldWrite -> increment allowedRefs name
            | TypeApplication(target, _) -> walkTarget false target
            | Member(receiver, _)
            | OptionalMember(receiver, _) -> walkTarget false receiver
            | _ -> walkExpr expr

        and walkExpr (expr: Expr) =
            match expr.Kind with
            | Integer _
            | UnsignedInteger _
            | Float _
            | Text _
            | Boolean _
            | Null -> ()
            | Name name -> increment totalRefs name
            | TypeApplication(target, _) -> walkExpr target
            | Member({ Kind = Name name }, _) -> increment allowedRefs name
            | Member(receiver, _) -> walkExpr receiver
            | Call(callee, arguments) ->
                walkExpr callee
                arguments |> List.iter walkExpr
            | ColonCall(receiver, _, arguments) ->
                walkExpr receiver
                arguments |> List.iter walkExpr
            | OptionalMember(receiver, _) -> walkExpr receiver
            | OptionalColonCall(receiver, _, arguments) ->
                walkExpr receiver
                arguments |> List.iter walkExpr
            | RangeSlice(receiver, startIndex, endIndex, _) ->
                walkExpr receiver
                startIndex |> Option.iter walkExpr
                endIndex |> Option.iter walkExpr
            | Table elements -> elements |> List.iter walkExpr
            | Binary(_, left, right) ->
                walkExpr left
                walkExpr right
            | Unary(_, operand) -> walkExpr operand
            | Interpolated parts ->
                for part in parts do
                    match part with
                    | LiteralPart _ -> ()
                    | HolePart hole -> walkExpr hole
            | IfExpression(condition, thenValue, elseValue) ->
                walkExpr condition
                walkExpr thenValue
                walkExpr elseValue
            | SwitchExpression(discriminant, cases, defaultArm) ->
                walkExpr discriminant

                for case in cases do
                    case.Values |> List.iter walkExpr
                    walkExpr case.Arm

                defaultArm |> Option.iter walkExpr
            | RecordLiteral(_, fields) -> fields |> List.iter (fun (_, value) -> walkExpr value)
            | Lambda(parameters, body) ->
                for (name, _) in parameters do
                    increment declared name

                walkExpr body
            | Intrinsic _ -> ()
            | PipeVariant _ -> ()
            | DaoReset(receiver, _) -> walkExpr receiver
            | ErrorPropagation(inner) -> walkExpr inner
            | Coalesce(left, fallback) ->
                walkExpr left
                walkExpr fallback
            | OrElseControl(left, body) ->
                walkExpr left
                walkBlock body
            | LabeledBlock(_, body) -> walkBlock body

        for parameter in functionDecl.Parameters do
            increment declared parameter.Name

        walkBlock functionDecl.Body

        let candidates = HashSet<string>(StringComparer.OrdinalIgnoreCase)

        for KeyValue(name, declarationCount) in declared do
            if declarationCount = 1 then
                let refs =
                    match totalRefs.TryGetValue name with
                    | true, value -> value
                    | _ -> 0

                let allowed =
                    match allowedRefs.TryGetValue name with
                    | true, value -> value
                    | _ -> 0

                if allowed > 0 && refs = 0 then
                    candidates.Add name |> ignore

        candidates

    /// Local tables whose source descriptor cannot change while a slice over
    /// them lives in the same function: only read-style accesses or element
    /// writes are allowed; the table is never passed, aliased, resized, or
    /// appended to.
    let stableTableNames (functionDecl: FunctionDeclaration) =
        let declared = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        let unsafeRefs = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        let allowedRefs = Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)

        let safeMethod (name: string) =
            ignoreCaseEquals name "Get"
            || ignoreCaseEquals name "GetView"
            || ignoreCaseEquals name "Set"
            || ignoreCaseEquals name "__FilterBy"

        let rec walkBlock (statements: Statement list) =
            for statement in statements do
                walkStatement statement

        and walkStatement (statement: Statement) =
            match statement.Kind with
            | Variable(name, _, initial) ->
                increment declared name
                initial |> Option.iter walkExpr
            | StatementKind.Constant(name, _, initial) ->
                increment declared name
                walkExpr initial
            | Assignment(target, value) ->
                walkExpr target
                walkExpr value
            | CompoundAssignment(target, _, value) ->
                walkExpr target
                walkExpr value
            | ExpressionStatement expr -> walkExpr expr
            | Defer body -> walkBlock body
            | Return value -> value |> Option.iter walkExpr
            | If(condition, yes, no) ->
                walkExpr condition
                walkBlock yes
                walkBlock no
            | While(condition, body) ->
                walkExpr condition
                walkBlock body
            | For(initial, condition, increment, body) ->
                walkStatement initial
                walkExpr condition
                walkStatement increment
                walkBlock body
            | ForIn(itemName, _, collection, body) ->
                increment declared itemName
                walkExpr collection
                walkBlock body
            | ForRange(itemName, startValue, finishValue, _, body) ->
                increment declared itemName
                walkExpr startValue
                walkExpr finishValue
                walkBlock body
            | DaoWrapped(_, _, inner) -> walkStatement inner
            | Switch(discriminant, cases, defaultBody) ->
                walkExpr discriminant

                for case in cases do
                    case.Values |> List.iter walkExpr
                    walkBlock case.Arm

                defaultBody |> Option.iter walkBlock
            | Break
            | Continue -> ()
            | BreakLabel(_, value) -> value |> Option.iter walkExpr
            | ContinueLabel _ -> ()
            | Labeled(_, inner) -> walkStatement inner

        and walkExpr (expr: Expr) =
            match expr.Kind with
            | Integer _
            | UnsignedInteger _
            | Float _
            | Text _
            | Boolean _
            | Null -> ()
            | Name name -> increment unsafeRefs name
            | TypeApplication(target, _) -> walkExpr target
            | Member({ Kind = Name name }, fieldName) when ignoreCaseEquals fieldName "Length" ->
                increment allowedRefs name
            | Member(receiver, _) -> walkExpr receiver
            | Call(callee, arguments) ->
                walkExpr callee
                arguments |> List.iter walkExpr
            | ColonCall(receiver, methodName, arguments) ->
                match receiver.Kind with
                | Name name when safeMethod methodName ->
                    increment allowedRefs name
                    arguments |> List.iter walkExpr
                | _ ->
                    walkExpr receiver
                    arguments |> List.iter walkExpr
            | OptionalMember(receiver, _) -> walkExpr receiver
            | OptionalColonCall(receiver, _, arguments) ->
                walkExpr receiver
                arguments |> List.iter walkExpr
            | RangeSlice(receiver, startIndex, endIndex, _) ->
                match receiver.Kind with
                | Name name ->
                    increment allowedRefs name
                    startIndex |> Option.iter walkExpr
                    endIndex |> Option.iter walkExpr
                | _ ->
                    walkExpr receiver
                    startIndex |> Option.iter walkExpr
                    endIndex |> Option.iter walkExpr
            | Table elements -> elements |> List.iter walkExpr
            | Binary(_, left, right) ->
                walkExpr left
                walkExpr right
            | Unary(_, operand) -> walkExpr operand
            | Interpolated parts ->
                for part in parts do
                    match part with
                    | LiteralPart _ -> ()
                    | HolePart hole -> walkExpr hole
            | IfExpression(condition, thenValue, elseValue) ->
                walkExpr condition
                walkExpr thenValue
                walkExpr elseValue
            | SwitchExpression(discriminant, cases, defaultArm) ->
                walkExpr discriminant

                for case in cases do
                    case.Values |> List.iter walkExpr
                    walkExpr case.Arm

                defaultArm |> Option.iter walkExpr
            | RecordLiteral(_, fields) -> fields |> List.iter (fun (_, value) -> walkExpr value)
            | Lambda(parameters, body) ->
                for (name, _) in parameters do
                    increment declared name

                walkExpr body
            | Intrinsic _ -> ()
            | PipeVariant _ -> ()
            | DaoReset(receiver, _) -> walkExpr receiver
            | ErrorPropagation(inner) -> walkExpr inner
            | Coalesce(left, fallback) ->
                walkExpr left
                walkExpr fallback
            | OrElseControl(left, body) ->
                walkExpr left
                walkBlock body
            | LabeledBlock(_, body) -> walkBlock body

        for parameter in functionDecl.Parameters do
            increment declared parameter.Name

        walkBlock functionDecl.Body

        let stable = HashSet<string>(StringComparer.OrdinalIgnoreCase)

        for KeyValue(name, declarationCount) in declared do
            if declarationCount = 1 then
                let unsafeCount =
                    match unsafeRefs.TryGetValue name with
                    | true, value -> value
                    | _ -> 0

                let allowedCount =
                    match allowedRefs.TryGetValue name with
                    | true, value -> value
                    | _ -> 0

                if allowedCount > 0 && unsafeCount = 0 then
                    stable.Add name |> ignore

        stable
