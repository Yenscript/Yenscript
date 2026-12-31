namespace Yenscript.Core

open System
open System.Collections.Generic

/// AST-level strictness checks that need lexical-scope/read information:
/// shadowing, unused declarations/imports, unreachable code, GetView escape
/// analysis, and must-use result values.
module StrictAnalysis =
    type private DeclInfo =
        { Name: string
          Span: SourceSpan
          IsParameter: bool
          ReadCount: int ref }

    let private diagnosticWith severity code message (span: SourceSpan) : Diagnostic =
        { Severity = severity
          Code = code
          Message = message
          Position = span.Start
          EndPosition = Some span.End
          File = None }

    let private diagnostic code message (span: SourceSpan) : Diagnostic =
        diagnosticWith Severity.Error code message span

    let private warning code message (span: SourceSpan) : Diagnostic =
        diagnosticWith Severity.Warning code message span

    let private ignoreCaseEquals (left: string) (right: string) =
        String.Equals(left, right, StringComparison.OrdinalIgnoreCase)

    let private getViewTable (expr: Expr) =
        match expr.Kind with
        | ColonCall({ Kind = Name tableName }, methodName, [ _ ]) when ignoreCaseEquals methodName "GetView" ->
            Some tableName
        | _ -> None

    let private validateFunction (functionDecl: FunctionDeclaration) (diagnostics: ResizeArray<Diagnostic>) =
        let declarations = ResizeArray<DeclInfo>()
        let scopes = ResizeArray<ResizeArray<int * string>>()
        let views = Dictionary<int, string>()
        let invalidated = Dictionary<int, bool ref>()
        let reportedInvalid = HashSet<int>()

        let add code message (span: SourceSpan) =
            diagnostics.Add(diagnostic code message span)

        let pushScope () = scopes.Add(ResizeArray())
        let popScope () = scopes.RemoveAt(scopes.Count - 1)

        let findInScopes name =
            let mutable found = None

            for index in scopes.Count - 1 .. -1 .. 0 do
                if found.IsNone then
                    for (id, declaredName) in scopes.[index] do
                        if found.IsNone && declaredName = name then
                            found <- Some id

            found

        let hasOuterName name =
            let mutable found = false

            for index in 0 .. scopes.Count - 2 do
                for (_, declaredName) in scopes.[index] do
                    if declaredName = name then
                        found <- true

            found

        let declare name (span: SourceSpan) isParameter viewTable =
            if hasOuterName name then
                add "E220" ("Variable '" + name + "' shadows an outer declaration") span

            let id = declarations.Count

            declarations.Add(
                { Name = name
                  Span = span
                  IsParameter = isParameter
                  ReadCount = ref 0 }
            )

            scopes.[scopes.Count - 1].Add(id, name)

            match viewTable with
            | Some tableName ->
                views.[id] <- tableName
                invalidated.[id] <- ref false
            | None -> ()

            id

        let invalidateViews tableName =
            for scope in scopes do
                for (id, _) in scope do
                    match views.TryGetValue(id) with
                    | true, boundTable when boundTable = tableName -> invalidated.[id].Value <- true
                    | _ -> ()

        let readName name (span: SourceSpan) =
            match findInScopes name with
            | Some id ->
                declarations.[id].ReadCount.Value <- declarations.[id].ReadCount.Value + 1

                match invalidated.TryGetValue(id) with
                | true, flag when flag.Value && reportedInvalid.Add(id) ->
                    add "E224" ("View '" + name + "' is used after its table was resized or appended") span
                | _ -> ()
            | None -> ()

        let rec blockTerminates (statements: Statement list) =
            statements |> List.exists statementTerminates

        and statementTerminates (statement: Statement) =
            match statement.Kind with
            | Return _
            | Break
            | Continue -> true
            | If(_, yes, no) -> blockTerminates yes && blockTerminates no
            | Switch(_, cases, Some defaultBody) ->
                not cases.IsEmpty
                && (cases |> List.forall (fun case -> blockTerminates case.Arm))
                && blockTerminates defaultBody
            | _ -> false

        and walkBlock (statements: Statement list) =
            let mutable terminated = false
            let mutable reported = false

            for statement in statements do
                if terminated && not reported then
                    add "E223" "Unreachable code" statement.Span
                    reported <- true

                walkStatement statement

                if statementTerminates statement then
                    terminated <- true

        and walkTarget (target: Expr) =
            match target.Kind with
            | Name _ -> ()
            | _ -> walkExpr target

        and walkStatement (statement: Statement) =
            match statement.Kind with
            | Variable(name, _, initial) ->
                initial |> Option.iter walkExpr
                let viewTable = initial |> Option.bind getViewTable
                declare name statement.Span false viewTable |> ignore
            | StatementKind.Constant(name, _, initial) ->
                walkExpr initial
                let viewTable = getViewTable initial
                declare name statement.Span false viewTable |> ignore
            | Assignment(target, value) ->
                walkTarget target
                walkExpr value
            | CompoundAssignment(target, _, value) ->
                walkExpr target
                walkExpr value
            | ExpressionStatement expr -> walkExpr expr
            | Defer body ->
                pushScope ()
                walkBlock body
                popScope ()
            | Return value -> value |> Option.iter walkExpr
            | If(condition, yes, no) ->
                walkExpr condition
                pushScope ()
                walkBlock yes
                popScope ()
                pushScope ()
                walkBlock no
                popScope ()
            | While(condition, body) ->
                walkExpr condition
                pushScope ()
                walkBlock body
                popScope ()
            | For(initial, condition, increment, body) ->
                pushScope ()
                walkStatement initial
                walkExpr condition
                walkStatement increment
                pushScope ()
                walkBlock body
                popScope ()
                popScope ()
            | ForIn(itemName, _, collection, body) ->
                walkExpr collection
                pushScope ()
                declare itemName statement.Span false None |> ignore
                walkBlock body
                popScope ()
            | ForRange(itemName, startValue, finishValue, _, body) ->
                walkExpr startValue
                walkExpr finishValue
                pushScope ()
                declare itemName statement.Span false None |> ignore
                walkBlock body
                popScope ()
            | DaoWrapped(_, _, inner) -> walkStatement inner
            | Switch(discriminant, cases, defaultBody) ->
                walkExpr discriminant

                for case in cases do
                    case.Values |> List.iter walkExpr
                    pushScope ()
                    walkBlock case.Arm
                    popScope ()

                defaultBody
                |> Option.iter (fun body ->
                    pushScope ()
                    walkBlock body
                    popScope ())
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
            | Name name -> readName name expr.Span
            | TypeApplication(target, _) -> walkExpr target
            | Member(receiver, _) -> walkExpr receiver
            | Call(callee, arguments) ->
                walkExpr callee
                arguments |> List.iter walkExpr
            | ColonCall(receiver, methodName, arguments) ->
                walkExpr receiver
                arguments |> List.iter walkExpr

                match receiver.Kind with
                | Name tableName when ignoreCaseEquals methodName "Append" || ignoreCaseEquals methodName "Resize" ->
                    invalidateViews tableName
                | _ -> ()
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
                pushScope ()

                for (name, _) in parameters do
                    declare name expr.Span false None |> ignore

                walkExpr body
                popScope ()
            | Intrinsic _ -> ()
            | PipeVariant _ -> ()
            | DaoReset(receiver, _) -> walkExpr receiver
            | ErrorPropagation(inner) -> walkExpr inner
            | Coalesce(left, fallback) ->
                walkExpr left
                walkExpr fallback
            | OrElseControl(left, body) ->
                walkExpr left
                pushScope ()
                walkBlock body
                popScope ()
            | LabeledBlock(_, body) ->
                pushScope ()
                walkBlock body
                popScope ()

        pushScope ()

        for parameter in functionDecl.Parameters do
            declare parameter.Name parameter.Span true None |> ignore

        pushScope ()
        walkBlock functionDecl.Body
        popScope ()
        popScope ()

        for declaration in declarations do
            if declaration.ReadCount.Value = 0 && not (declaration.Name.StartsWith("_")) then
                if declaration.IsParameter then
                    diagnostics.Add(
                        warning
                            "E221"
                            ("Unused parameter '" + declaration.Name + "'; prefix it with '_' to ignore")
                            declaration.Span
                    )
                else
                    diagnostics.Add(warning "E221" ("Unused variable '" + declaration.Name + "'") declaration.Span)

    let private collectIdentifiers (syntax: CompilationUnit) =
        let identifiers = HashSet<string>(StringComparer.OrdinalIgnoreCase)

        let genericBaseName (name: string) =
            if name.StartsWith("$g$", StringComparison.Ordinal) then
                let rest = name.Substring(3)

                match rest.IndexOf('$') with
                | -1 when rest.Length > 0 -> Some rest
                | index when index > 0 -> Some(rest.Substring(0, index))
                | _ -> None
            else
                None

        let addIdentifier (name: string) =
            identifiers.Add(name) |> ignore

            match genericBaseName name with
            | Some baseName -> identifiers.Add(baseName) |> ignore
            | None -> ()

        let rec addTypeRef (typeRef: TypeRef) =
            match typeRef with
            | NamedType path -> path |> List.iter addIdentifier
            | AppliedType(path, arguments) ->
                path |> List.iter addIdentifier
                arguments |> List.iter addTypeRef
            | TableType element -> addTypeRef element
            | MapType(key, value) ->
                addTypeRef key
                addTypeRef value
            | SetType element -> addTypeRef element
            | OptionType element -> addTypeRef element
            | SliceType element -> addTypeRef element
            | ResultType(ok, error) ->
                addTypeRef ok
                addTypeRef error

        let rec addExpr (expr: Expr) =
            match expr.Kind with
            | Integer _
            | UnsignedInteger _
            | Float _
            | Text _
            | Boolean _
            | Null -> ()
            | Name name -> addIdentifier name
            | TypeApplication(target, _) -> addExpr target
            | Member(receiver, name) ->
                addExpr receiver
                identifiers.Add(name) |> ignore
            | Call(callee, arguments) ->
                addExpr callee
                arguments |> List.iter addExpr
            | ColonCall(receiver, name, arguments) ->
                addExpr receiver
                addIdentifier name
                arguments |> List.iter addExpr
            | OptionalMember(receiver, _) -> addExpr receiver
            | OptionalColonCall(receiver, _, arguments) ->
                addExpr receiver
                arguments |> List.iter addExpr
            | RangeSlice(receiver, startIndex, endIndex, _) ->
                addExpr receiver
                startIndex |> Option.iter addExpr
                endIndex |> Option.iter addExpr
            | Table elements -> elements |> List.iter addExpr
            | Binary(_, left, right) ->
                addExpr left
                addExpr right
            | Unary(_, operand) -> addExpr operand
            | Interpolated parts ->
                for part in parts do
                    match part with
                    | LiteralPart _ -> ()
                    | HolePart hole -> addExpr hole
            | IfExpression(condition, thenValue, elseValue) ->
                addExpr condition
                addExpr thenValue
                addExpr elseValue
            | SwitchExpression(discriminant, cases, defaultArm) ->
                addExpr discriminant

                for case in cases do
                    case.Values |> List.iter addExpr
                    addExpr case.Arm

                defaultArm |> Option.iter addExpr
            | RecordLiteral(name, fields) ->
                addIdentifier name
                fields |> List.iter (fun (_, value) -> addExpr value)
            | Lambda(parameters, body) ->
                for (name, typeRef) in parameters do
                    identifiers.Add(name) |> ignore
                    addTypeRef typeRef

                addExpr body
            | Intrinsic(_, typeArgument, _) -> typeArgument |> Option.iter addTypeRef
            | PipeVariant _ -> ()
            | DaoReset(receiver, _) -> addExpr receiver
            | ErrorPropagation(inner) -> addExpr inner
            | Coalesce(left, fallback) ->
                addExpr left
                addExpr fallback
            | OrElseControl(left, body) ->
                addExpr left
                body |> List.iter addStatement
            | LabeledBlock(_, body) -> body |> List.iter addStatement

        and addStatement (statement: Statement) =
            match statement.Kind with
            | Variable(_, typeRef, initial) ->
                addTypeRef typeRef
                initial |> Option.iter addExpr
            | StatementKind.Constant(_, typeRef, initial) ->
                addTypeRef typeRef
                addExpr initial
            | Assignment(target, value) ->
                addExpr target
                addExpr value
            | CompoundAssignment(target, _, value) ->
                addExpr target
                addExpr value
            | ExpressionStatement expr -> addExpr expr
            | Defer body -> body |> List.iter addStatement
            | Return value -> value |> Option.iter addExpr
            | If(condition, yes, no) ->
                addExpr condition
                yes |> List.iter addStatement
                no |> List.iter addStatement
            | While(condition, body) ->
                addExpr condition
                body |> List.iter addStatement
            | For(initial, condition, increment, body) ->
                addStatement initial
                addExpr condition
                addStatement increment
                body |> List.iter addStatement
            | ForIn(itemName, itemType, collection, body) ->
                addTypeRef itemType
                addExpr collection
                identifiers.Add(itemName) |> ignore
                body |> List.iter addStatement
            | ForRange(itemName, startValue, finishValue, _, body) ->
                addExpr startValue
                addExpr finishValue
                identifiers.Add(itemName) |> ignore
                body |> List.iter addStatement
            | DaoWrapped(_, _, inner) -> addStatement inner
            | Switch(discriminant, cases, defaultBody) ->
                addExpr discriminant

                for case in cases do
                    case.Values |> List.iter addExpr
                    case.Arm |> List.iter addStatement

                defaultBody |> Option.iter (List.iter addStatement)
            | Break
            | Continue -> ()
            | BreakLabel(_, value) -> value |> Option.iter addExpr
            | ContinueLabel _ -> ()
            | Labeled(_, inner) -> addStatement inner

        let rec addDaoBinding (binding: DaoBinding) =
            match binding with
            | DaoAspectName name -> identifiers.Add(name) |> ignore
            | DaoAspectList names -> names |> List.iter (fun name -> identifiers.Add(name) |> ignore)
            | DaoGroup(aspectName, operations, _) ->
                identifiers.Add(aspectName) |> ignore

                operations
                |> List.iter (fun (tableName, _, _) -> identifiers.Add(tableName) |> ignore)
            | DaoAdd(left, aspectName)
            | DaoRemove(left, aspectName) ->
                addDaoBinding left
                identifiers.Add(aspectName) |> ignore
            | DaoConditional(left, condition) ->
                addDaoBinding left
                addExpr condition
            | DaoUnionTarget(left, target, _) ->
                addDaoBinding left
                identifiers.Add(target) |> ignore

        for memberSyntax in syntax.Members do
            match memberSyntax with
            | Function functionDecl ->
                for parameter in functionDecl.Parameters do
                    addTypeRef parameter.Type
                    parameter.Dao |> Option.iter addDaoBinding

                addTypeRef functionDecl.ReturnType
                functionDecl.Body |> List.iter addStatement
            | State stateDecl ->
                identifiers.Add(stateDecl.Name) |> ignore
                addTypeRef stateDecl.Type
                addExpr stateDecl.Initial
            | Record record ->
                identifiers.Add(record.Name) |> ignore
                record.Fields |> List.iter (fun (_, typeRef) -> addTypeRef typeRef)
            | TopLevel.ErrorDeclaration errorDecl ->
                identifiers.Add(errorDecl.Name) |> ignore
                errorDecl.Fields |> List.iter (fun (_, typeRef) -> addTypeRef typeRef)
            | Enum enumDecl ->
                identifiers.Add(enumDecl.Name) |> ignore
                enumDecl.Cases |> List.iter (fun name -> identifiers.Add(name) |> ignore)
            | Variant variant ->
                identifiers.Add(variant.Name) |> ignore

                for case in variant.Cases do
                    identifiers.Add(case.Name) |> ignore

                    case.Fields
                    |> List.iter (fun (fieldName, typ) ->
                        identifiers.Add(fieldName) |> ignore
                        addTypeRef typ)
            | Unit unit -> identifiers.Add(unit.Name) |> ignore
            | Statement { Kind = StatementKind.Constant(_, typeRef, initial) } ->
                addTypeRef typeRef
                addExpr initial
            | Statement statement -> addStatement statement
            | Aspect aspect ->
                identifiers.Add(aspect.Name) |> ignore

                aspect.Advices
                |> List.iter (fun advice -> advice.Body |> List.iter addStatement)
            | OwnershipDirective _
            | UncheckedArithmeticDirective _
            | UncheckedTablesDirective _
            | UsingPackage _
            | UsingModule _
            | ImportAll _
            | ImportNames _ -> ()

        identifiers

    let validate (syntax: CompilationUnit) : Diagnostic list =
        let diagnostics = ResizeArray<Diagnostic>()

        syntax.Members
        |> List.choose (function
            | Function functionDecl -> Some functionDecl
            | _ -> None)
        |> List.iter (fun functionDecl -> validateFunction functionDecl diagnostics)

        let identifiers = collectIdentifiers syntax

        for memberSyntax in syntax.Members do
            match memberSyntax with
            | ImportNames(_, names, _) ->
                for (name, span) in names do
                    if not (name.StartsWith("_")) && not (identifiers.Contains(name)) then
                        diagnostics.Add(warning "E222" ("Unused import '" + name + "'") span)
            | _ -> ()

        List.ofSeq diagnostics
