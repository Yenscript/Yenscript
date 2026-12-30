namespace Yenscript.Core

/// Inserts compile-time DAOP operation markers into a function body. The
/// markers are ordinary AST calls with internal `$` names; the Wasm backend
/// replaces them with the original operation plus the woven advice.
module DaoWeaver =
    let private ignoreCaseEquals (left: string) (right: string) =
        System.String.Equals(left, right, System.StringComparison.OrdinalIgnoreCase)

    let private markerName (operation: DaoOperation) (tableName: string) =
        let operationName =
            match operation with
            | Read -> "Read"
            | Write -> "Write"
            | Append -> "Append"
            | Remove -> "Remove"
            | Resize -> "Resize"
            | Iterate -> "Iterate"
            | Find -> "Find"
            | Copy -> "Copy"
            | Filter -> "Filter"
            | Slice -> "Slice"
            | other -> failwith ("Unsupported DAOP marker operation: " + string other)

        "$daop$" + operationName + "$" + tableName

    let rewriteBody (boundParameters: Set<string>) (hasUserFilter: bool) (body: Statement list) : Statement list =
        let wrapExpr (operation: DaoOperation) (tableName: string) (inner: Expr) =
            let callee: Expr =
                { Kind = Name(markerName operation tableName)
                  Span = inner.Span }

            ({ Kind = Call(callee, [ inner ])
               Span = inner.Span }
            : Expr)

        let tableOperation (methodName: string) =
            if
                ignoreCaseEquals methodName "Get"
                || ignoreCaseEquals methodName "GetView"
                || ignoreCaseEquals methodName "GetUnchecked"
            then
                Some Read
            elif ignoreCaseEquals methodName "Set" || ignoreCaseEquals methodName "SetUnchecked" then
                Some Write
            elif ignoreCaseEquals methodName "Append" then
                Some Append
            elif ignoreCaseEquals methodName "Resize" then
                Some Resize
            elif ignoreCaseEquals methodName "Remove" then
                Some Remove
            elif ignoreCaseEquals methodName "Find" then
                Some Find
            elif ignoreCaseEquals methodName "Copy" then
                Some Copy
            elif ignoreCaseEquals methodName "__FilterBy" then
                Some Filter
            else
                None

        let rec rewriteExpression (bound: Set<string>) (expr: Expr) =
            let rewriteFieldChain (value: Expr) =
                let rec root (current: Expr) =
                    match current.Kind with
                    | Member(inner, fieldName) ->
                        root inner
                        |> Option.map (fun (operation: DaoOperation, tableName: string, rebuilt: Expr) ->
                            operation,
                            tableName,
                            { current with
                                Kind = Member(rebuilt, fieldName) })
                    | ColonCall({ Kind = Name tableName }, methodName, [ indexExpr ]) when
                        bound.Contains tableName
                        && (ignoreCaseEquals methodName "Get" || ignoreCaseEquals methodName "GetView")
                        ->
                        let rebuilt =
                            { current with
                                Kind =
                                    ColonCall(
                                        { Kind = Name tableName
                                          Span = current.Span },
                                        methodName,
                                        [ rewriteExpression bound indexExpr ]
                                    ) }

                        Some(Read, tableName, rebuilt)
                    | _ -> None

                (root value: (DaoOperation * string * Expr) option)

            match rewriteFieldChain expr with
            | Some(operation, tableName, rebuilt) -> wrapExpr operation tableName rebuilt
            | None ->
                match expr.Kind with
                | Name _
                | Integer _
                | UnsignedInteger _
                | Float _
                | Text _
                | Boolean _
                | Null
                | Intrinsic _
                | PipeVariant _ -> expr
                | TypeApplication(target, typeArguments) ->
                    { expr with
                        Kind = TypeApplication(rewriteExpression bound target, typeArguments) }
                | Member(receiver, name) ->
                    { expr with
                        Kind = Member(rewriteExpression bound receiver, name) }
                | Call({ Kind = Name name }, [ collection; { Kind = Lambda(parameters, lambdaBody) } ]) when
                    ignoreCaseEquals name "filter" && not hasUserFilter && parameters.Length = 1
                    ->
                    match collection.Kind with
                    | Name tableName when bound.Contains tableName ->
                        let inner =
                            { expr with
                                Kind =
                                    Call(
                                        { Kind = Name name; Span = expr.Span },
                                        [ rewriteExpression bound collection
                                          rewriteExpression
                                              bound
                                              { Kind = Lambda(parameters, rewriteExpression bound lambdaBody)
                                                Span = expr.Span } ]
                                    ) }

                        wrapExpr Filter tableName inner
                    | _ ->
                        { expr with
                            Kind =
                                Call(
                                    rewriteExpression bound { expr with Kind = Name name },
                                    [ rewriteExpression bound collection
                                      rewriteExpression
                                          bound
                                          { Kind = Lambda(parameters, rewriteExpression bound lambdaBody)
                                            Span = expr.Span } ]
                                ) }
                | Call(callee, arguments) ->
                    { expr with
                        Kind = Call(rewriteExpression bound callee, arguments |> List.map (rewriteExpression bound)) }
                | ColonCall({ Kind = Name tableName }, methodName, arguments) when bound.Contains tableName ->
                    match tableOperation methodName with
                    | Some operation ->
                        let rebuilt =
                            { expr with
                                Kind =
                                    ColonCall(
                                        { Kind = Name tableName
                                          Span = expr.Span },
                                        methodName,
                                        arguments |> List.map (rewriteExpression bound)
                                    ) }

                        wrapExpr operation tableName rebuilt
                    | None ->
                        { expr with
                            Kind =
                                ColonCall(
                                    rewriteExpression bound { expr with Kind = Name tableName },
                                    methodName,
                                    arguments |> List.map (rewriteExpression bound)
                                ) }
                | ColonCall(receiver, methodName, arguments) ->
                    { expr with
                        Kind =
                            ColonCall(
                                rewriteExpression bound receiver,
                                methodName,
                                arguments |> List.map (rewriteExpression bound)
                            ) }
                | OptionalMember(receiver, fieldName) ->
                    { expr with
                        Kind = OptionalMember(rewriteExpression bound receiver, fieldName) }
                | OptionalColonCall(receiver, methodName, arguments) ->
                    { expr with
                        Kind =
                            OptionalColonCall(
                                rewriteExpression bound receiver,
                                methodName,
                                arguments |> List.map (rewriteExpression bound)
                            ) }
                | RangeSlice({ Kind = Name tableName }, startIndex, endIndex, inclusive) when bound.Contains tableName ->
                    let rebuilt =
                        { expr with
                            Kind =
                                RangeSlice(
                                    { Kind = Name tableName
                                      Span = expr.Span },
                                    startIndex |> Option.map (rewriteExpression bound),
                                    endIndex |> Option.map (rewriteExpression bound),
                                    inclusive
                                ) }

                    wrapExpr Slice tableName rebuilt
                | RangeSlice(receiver, startIndex, endIndex, inclusive) ->
                    { expr with
                        Kind =
                            RangeSlice(
                                rewriteExpression bound receiver,
                                startIndex |> Option.map (rewriteExpression bound),
                                endIndex |> Option.map (rewriteExpression bound),
                                inclusive
                            ) }
                | Table elements ->
                    { expr with
                        Kind = Table(elements |> List.map (rewriteExpression bound)) }
                | Binary(operator, left, right) ->
                    { expr with
                        Kind = Binary(operator, rewriteExpression bound left, rewriteExpression bound right) }
                | Unary(operator, operand) ->
                    { expr with
                        Kind = Unary(operator, rewriteExpression bound operand) }
                | Interpolated parts ->
                    { expr with
                        Kind =
                            Interpolated(
                                parts
                                |> List.map (function
                                    | LiteralPart text -> LiteralPart text
                                    | HolePart hole -> HolePart(rewriteExpression bound hole))
                            ) }
                | IfExpression(condition, thenValue, elseValue) ->
                    { expr with
                        Kind =
                            IfExpression(
                                rewriteExpression bound condition,
                                rewriteExpression bound thenValue,
                                rewriteExpression bound elseValue
                            ) }
                | SwitchExpression(discriminant, cases, defaultArm) ->
                    { expr with
                        Kind =
                            SwitchExpression(
                                rewriteExpression bound discriminant,
                                cases
                                |> List.map (fun case ->
                                    { case with
                                        Values = case.Values |> List.map (rewriteExpression bound)
                                        Arm = rewriteExpression bound case.Arm }),
                                defaultArm |> Option.map (rewriteExpression bound)
                            ) }
                | RecordLiteral(name, fields) ->
                    { expr with
                        Kind =
                            RecordLiteral(
                                name,
                                fields |> List.map (fun (field, value) -> field, rewriteExpression bound value)
                            ) }
                | Lambda(parameters, lambdaBody) ->
                    let innerBound =
                        (bound, parameters) ||> List.fold (fun current (name, _) -> current.Remove name)

                    { expr with
                        Kind = Lambda(parameters, rewriteExpression innerBound lambdaBody) }
                | LabeledBlock(label, block) ->
                    { expr with
                        Kind = LabeledBlock(label, rewriteBlock bound block) }
                | DaoReset(receiver, aspectName) ->
                    { expr with
                        Kind = DaoReset(rewriteExpression bound receiver, aspectName) }
                | ErrorPropagation(inner) ->
                    { expr with
                        Kind = ErrorPropagation(rewriteExpression bound inner) }
                | Coalesce(left, fallback) ->
                    { expr with
                        Kind = Coalesce(rewriteExpression bound left, rewriteExpression bound fallback) }
                | OrElseControl(left, body) ->
                    { expr with
                        Kind = OrElseControl(rewriteExpression bound left, rewriteBlock bound body) }

        and rewriteStatement (bound: Set<string>) (statement: Statement) =
            let rewriteFieldWrite (target: Expr) =
                let rec root (current: Expr) =
                    match current.Kind with
                    | Member(inner, fieldName) ->
                        root inner
                        |> Option.map (fun (tableName: string, rebuilt: Expr) ->
                            tableName,
                            { current with
                                Kind = Member(rebuilt, fieldName) })
                    | ColonCall({ Kind = Name tableName }, methodName, [ indexExpr ]) when
                        bound.Contains tableName
                        && (ignoreCaseEquals methodName "Get" || ignoreCaseEquals methodName "GetView")
                        ->
                        Some(
                            tableName,
                            { current with
                                Kind =
                                    ColonCall(
                                        { Kind = Name tableName
                                          Span = current.Span },
                                        methodName,
                                        [ rewriteExpression bound indexExpr ]
                                    ) }
                        )
                    | _ -> None

                (root target: (string * Expr) option)

            match statement.Kind with
            | Variable(name, typ, initial) ->
                { statement with
                    Kind = Variable(name, typ, initial |> Option.map (rewriteExpression bound)) }
            | StatementKind.Constant(name, typ, initial) ->
                { statement with
                    Kind = StatementKind.Constant(name, typ, rewriteExpression bound initial) }
            | Assignment(target, value) ->
                match rewriteFieldWrite target with
                | Some(tableName, rebuiltTarget) ->
                    let inner =
                        { statement with
                            Kind = Assignment(rebuiltTarget, rewriteExpression bound value) }

                    { statement with
                        Kind = DaoWrapped(tableName, Write, inner) }
                | None ->
                    { statement with
                        Kind = Assignment(rewriteExpression bound target, rewriteExpression bound value) }
            | CompoundAssignment(target, operator, value) ->
                match rewriteFieldWrite target with
                | Some(tableName, rebuiltTarget) ->
                    let inner =
                        { statement with
                            Kind = CompoundAssignment(rebuiltTarget, operator, rewriteExpression bound value) }

                    { statement with
                        Kind = DaoWrapped(tableName, Write, inner) }
                | None ->
                    { statement with
                        Kind =
                            CompoundAssignment(rewriteExpression bound target, operator, rewriteExpression bound value) }
            | ExpressionStatement expr ->
                { statement with
                    Kind = ExpressionStatement(rewriteExpression bound expr) }
            | Defer body ->
                { statement with
                    Kind = Defer(rewriteBlock bound body) }
            | Return value ->
                { statement with
                    Kind = Return(value |> Option.map (rewriteExpression bound)) }
            | If(condition, yes, no) ->
                { statement with
                    Kind = If(rewriteExpression bound condition, rewriteBlock bound yes, rewriteBlock bound no) }
            | While(condition, body) ->
                { statement with
                    Kind = While(rewriteExpression bound condition, rewriteBlock bound body) }
            | For(initial, condition, increment, body) ->
                { statement with
                    Kind =
                        For(
                            rewriteStatement bound initial,
                            rewriteExpression bound condition,
                            rewriteStatement bound increment,
                            rewriteBlock bound body
                        ) }
            | ForRange(itemName, startValue, finishValue, inclusive, body) ->
                { statement with
                    Kind =
                        ForRange(
                            itemName,
                            rewriteExpression bound startValue,
                            rewriteExpression bound finishValue,
                            inclusive,
                            rewriteBlock bound body
                        ) }
            | ForIn(itemName, itemType, collection, body) ->
                let rebuiltCollection = rewriteExpression bound collection
                let rebuiltBody = rewriteBlock bound body

                match collection.Kind with
                | Name tableName when bound.Contains tableName ->
                    let inner =
                        { statement with
                            Kind = ForIn(itemName, itemType, rebuiltCollection, rebuiltBody) }

                    { statement with
                        Kind = DaoWrapped(tableName, Iterate, inner) }
                | _ ->
                    { statement with
                        Kind = ForIn(itemName, itemType, rebuiltCollection, rebuiltBody) }
            | DaoWrapped(tableName, operation, inner) ->
                { statement with
                    Kind = DaoWrapped(tableName, operation, rewriteStatement bound inner) }
            | Switch(discriminant, cases, defaultBody) ->
                { statement with
                    Kind =
                        Switch(
                            rewriteExpression bound discriminant,
                            cases
                            |> List.map (fun case ->
                                { case with
                                    Values = case.Values |> List.map (rewriteExpression bound)
                                    Arm = rewriteBlock bound case.Arm }),
                            defaultBody |> Option.map (rewriteBlock bound)
                        ) }
            | BreakLabel(label, value) ->
                { statement with
                    Kind = BreakLabel(label, value |> Option.map (rewriteExpression bound)) }
            | Break
            | Continue
            | ContinueLabel _ -> statement
            | Labeled(label, inner) ->
                { statement with
                    Kind = Labeled(label, rewriteStatement bound inner) }

        and rewriteBlock bound (statements: Statement list) =
            statements |> List.map (rewriteStatement bound)

        rewriteBlock boundParameters body
