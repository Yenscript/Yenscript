namespace Yenscript.Core

open System
open System.Collections.Generic

/// Source-level monomorphization for user-defined generics.
///
/// Generic functions and records are specialized before the normal type checker
/// and lowering stages run. Specializations are ordinary declarations with
/// generated names, so there is no runtime type metadata and no generic Wasm
/// ABI. Type arguments are explicit:
///
///   fn identity<T>(value: T): T { ... }
///   identity::<int>(value)
///   record Box<T> { value: T; }
///   const box: Box<int> = Box<int> { value: 7 };
module Generics =
    [<Literal>]
    let GenericPrefix = "$g$"

    /// Returns the public base name of a generated specialization.
    let genericBaseName (name: string) =
        if name.StartsWith(GenericPrefix, StringComparison.Ordinal) then
            let rest = name.Substring(GenericPrefix.Length)

            match rest.IndexOf('$') with
            | -1 when rest.Length > 0 -> Some rest
            | index when index > 0 -> Some(rest.Substring(0, index))
            | _ -> None
        else
            None

    type private ImportSelection =
        | AllNames
        | SelectedNames of Set<string>

    type private ImportScope = Map<string, ImportSelection>

    type private RecordKind =
        | NormalRecord
        | ErrorRecord

    type private RecordTemplate =
        { BaseName: string
          Parameters: string list
          Declaration: RecordDeclaration
          Owner: string
          Kind: RecordKind }

    type private FunctionTemplate =
        { BaseName: string
          Parameters: string list
          Declaration: FunctionDeclaration
          Owner: string }

    type private UnitInfo =
        { Key: string
          ImportSyntax: CompilationUnit
          Aliases: Map<string, string>
          Imports: ImportScope
          LocalRecords: Map<string, RecordTemplate>
          LocalFunctions: Map<string, FunctionTemplate> }

    exception private GenericError of Diagnostic list

    exception private NoGenericDeclarations of Map<string, WasmPackage>

    let private error code message position =
        { Severity = Severity.Error
          Code = code
          Message = message
          Position = position
          EndPosition = None
          File = None }

    let private addImportName (imports: ImportScope) reference name =
        match Map.tryFind reference imports with
        | Some AllNames -> imports
        | Some(SelectedNames names) -> Map.add reference (SelectedNames(Set.add name names)) imports
        | None -> Map.add reference (SelectedNames(Set.singleton name)) imports

    let private importHasName (imports: ImportScope) reference name =
        match Map.tryFind reference imports with
        | Some AllNames -> true
        | Some(SelectedNames names) ->
            Set.contains name names
            || (WasmPackages.isBuiltin reference
                && names
                   |> Set.exists (fun candidate -> String.Equals(candidate, name, StringComparison.OrdinalIgnoreCase)))
        | None -> false

    let private defaultAlias (package: WasmPackage) =
        match package.Module with
        | Some moduleInfo -> moduleInfo.DefaultAlias
        | None -> package.Name

    let private hasGenericDeclarations (package: WasmPackage) =
        (package.UserFunctions
         |> List.exists (fun declaration -> not declaration.TypeParameters.IsEmpty))
        || (package.Records
            |> Map.exists (fun _ declaration -> not declaration.TypeParameters.IsEmpty))
        || (package.Errors
            |> Map.exists (fun _ declaration -> not declaration.TypeParameters.IsEmpty))
        || (package.Variants
            |> Map.exists (fun _ declaration -> not declaration.TypeParameters.IsEmpty))

    let private primitiveTypeParameterNames =
        Set.ofList
            [ "int"
              "uint"
              "u32"
              "float"
              "bool"
              "string"
              "void"
              "table"
              "map"
              "set"
              "option"
              "slice"
              "result"
              "unit" ]

    /// Specializes every generic function and record reachable from the source
    /// declarations. Declarations that are never instantiated are discarded.
    let private monomorphizeCore
        (budgets: CompileBudgets)
        (packages: Map<string, WasmPackage>)
        (mainSyntax: CompilationUnit)
        : Result<Map<string, WasmPackage> * CompilationUnit, Diagnostic list> =
        let mainKey = "@main"

        let checkCancellation () =
            budgets.CancellationToken.ThrowIfCancellationRequested()

        let fail code message position =
            raise (GenericError [ error code message position ])

        let validateParameters (name: string) (span: SourceSpan) (parameters: string list) =
            if List.distinct parameters |> List.length <> parameters.Length then
                fail "E112" ("Duplicate type parameter in generic declaration '" + name + "'") span.Start

            if parameters |> List.exists primitiveTypeParameterNames.Contains then
                fail
                    "E102"
                    ("Type parameter name in generic declaration '"
                     + name
                     + "' conflicts with a built-in type")
                    span.Start

        let buildContext (syntax: CompilationUnit) =
            let aliases =
                syntax.Members
                |> List.choose (function
                    | UsingPackage(reference, alias, _)
                    | UsingModule(reference, alias, _) ->
                        packages
                        |> Map.tryFind reference
                        |> Option.map (fun package -> defaultArg alias (defaultAlias package), reference)
                    | _ -> None)
                |> Map.ofList

            let imports =
                syntax.Members
                |> List.fold
                    (fun (imports: ImportScope) memberSyntax ->
                        match memberSyntax with
                        | ImportAll(name, _) ->
                            match Map.tryFind name aliases with
                            | Some reference -> Map.add reference AllNames imports
                            | None -> imports
                        | ImportNames(name, names, _) ->
                            match Map.tryFind name aliases with
                            | Some reference ->
                                names
                                |> List.fold
                                    (fun state (importedName, _) -> addImportName state reference importedName)
                                    imports
                            | None -> imports
                        | _ -> imports)
                    Map.empty

            aliases, imports

        let units = Dictionary<string, UnitInfo>(StringComparer.Ordinal)

        let makeUnit
            (key: string)
            (importSyntax: CompilationUnit)
            (aliases: Map<string, string>)
            (imports: ImportScope)
            =
            { Key = key
              ImportSyntax = importSyntax
              Aliases = aliases
              Imports = imports
              LocalRecords = Map.empty
              LocalFunctions = Map.empty }

        let collectSyntax
            (key: string)
            (syntax: CompilationUnit)
            (records: Map<string, RecordTemplate>)
            (functions: Map<string, FunctionTemplate>)
            =
            let records = ref records
            let functions = ref functions

            for memberSyntax in syntax.Members do
                match memberSyntax with
                | Function declaration ->
                    if not declaration.TypeParameters.IsEmpty then
                        validateParameters declaration.Name declaration.Span declaration.TypeParameters

                        if declaration.IsExported then
                            fail
                                "E207"
                                ("Generic function '"
                                 + declaration.Name
                                 + "' cannot be exported directly; wrap a concrete instantiation")
                                declaration.Span.Start

                        if declaration.Name = "main" then
                            fail "E203" "main cannot have type parameters" declaration.Span.Start

                        functions.Value <-
                            Map.add
                                declaration.Name
                                { BaseName = declaration.Name
                                  Parameters = declaration.TypeParameters
                                  Declaration = declaration
                                  Owner = key }
                                functions.Value
                | Record declaration when not declaration.TypeParameters.IsEmpty ->
                    validateParameters declaration.Name declaration.Span declaration.TypeParameters

                    records.Value <-
                        Map.add
                            declaration.Name
                            { BaseName = declaration.Name
                              Parameters = declaration.TypeParameters
                              Declaration = declaration
                              Owner = key
                              Kind = NormalRecord }
                            records.Value
                | ErrorDeclaration declaration when not declaration.TypeParameters.IsEmpty ->
                    validateParameters declaration.Name declaration.Span declaration.TypeParameters

                    records.Value <-
                        Map.add
                            declaration.Name
                            { BaseName = declaration.Name
                              Parameters = declaration.TypeParameters
                              Declaration = declaration
                              Owner = key
                              Kind = ErrorRecord }
                            records.Value
                | Enum declaration when not declaration.TypeParameters.IsEmpty ->
                    fail "E204" "Generic enum declarations are not supported yet" declaration.Span.Start
                | Variant declaration when not declaration.TypeParameters.IsEmpty ->
                    fail "E204" "Generic variant declarations are not supported yet" declaration.Span.Start
                | _ -> ()

            records.Value, functions.Value

        let addUnit key importSyntax aliases imports records functions =
            units.[key] <-
                { (makeUnit key importSyntax aliases imports) with
                    LocalRecords = records
                    LocalFunctions = functions }

        do
            let aliases, imports = buildContext mainSyntax
            let records, functions = collectSyntax mainKey mainSyntax Map.empty Map.empty
            addUnit mainKey mainSyntax aliases imports records functions

        let activeReferences =
            let active = HashSet<string>(StringComparer.Ordinal)
            let pending = Queue<string>()

            let enqueue reference =
                if active.Add reference then
                    pending.Enqueue reference

            let syntaxFor reference =
                if reference = mainKey then
                    mainSyntax
                else
                    let package = packages.[reference]

                    match package.Module with
                    | Some moduleInfo -> moduleInfo.Syntax
                    | None -> { Members = package.Imports }

            enqueue mainKey

            for KeyValue(reference, _) in packages do
                if not (WasmPackages.isBuiltin reference) then
                    enqueue reference

            while pending.Count > 0 do
                checkCancellation ()
                let aliases, imports = buildContext (syntaxFor (pending.Dequeue()))

                for KeyValue(reference, _) in imports do
                    if packages.ContainsKey reference then
                        enqueue reference

                for KeyValue(_, reference) in aliases do
                    if packages.ContainsKey reference then
                        enqueue reference

            active

        let activePackages =
            packages
            |> Map.toList
            |> List.filter (fun (reference, _) -> activeReferences.Contains reference)

        for reference, package in activePackages do
            checkCancellation ()

            match package.Module with
            | Some moduleInfo ->
                let aliases, imports = buildContext moduleInfo.Syntax
                let imports = Map.add reference AllNames imports

                let records, functions =
                    collectSyntax reference moduleInfo.Syntax Map.empty Map.empty

                addUnit reference moduleInfo.Syntax aliases imports records functions
            | None ->
                let importSyntax = { Members = package.Imports }
                let aliases0, imports0 = buildContext importSyntax
                let imports = Map.add reference AllNames imports0
                let aliases = Map.add package.Name reference aliases0
                let records = ref Map.empty
                let functions = ref Map.empty

                for declaration in package.UserFunctions do
                    if not declaration.TypeParameters.IsEmpty then
                        validateParameters declaration.Name declaration.Span declaration.TypeParameters

                        functions.Value <-
                            Map.add
                                declaration.Name
                                { BaseName = declaration.Name
                                  Parameters = declaration.TypeParameters
                                  Declaration = declaration
                                  Owner = reference }
                                functions.Value

                for KeyValue(_, declaration) in package.Records do
                    if not declaration.TypeParameters.IsEmpty then
                        validateParameters declaration.Name declaration.Span declaration.TypeParameters

                        records.Value <-
                            Map.add
                                declaration.Name
                                { BaseName = declaration.Name
                                  Parameters = declaration.TypeParameters
                                  Declaration = declaration
                                  Owner = reference
                                  Kind = NormalRecord }
                                records.Value

                for KeyValue(_, declaration) in package.Errors do
                    if not declaration.TypeParameters.IsEmpty then
                        validateParameters declaration.Name declaration.Span declaration.TypeParameters

                        records.Value <-
                            Map.add
                                declaration.Name
                                { BaseName = declaration.Name
                                  Parameters = declaration.TypeParameters
                                  Declaration = declaration
                                  Owner = reference
                                  Kind = ErrorRecord }
                                records.Value

                for KeyValue(_, declaration) in package.Variants do
                    if not declaration.TypeParameters.IsEmpty then
                        fail "E204" "Generic variant declarations are not supported yet" declaration.Span.Start

                addUnit reference importSyntax aliases imports records.Value functions.Value

        if
            not (
                units.Values
                |> Seq.exists (fun unit -> not unit.LocalRecords.IsEmpty || not unit.LocalFunctions.IsEmpty)
            )
        then
            let retainedPackages =
                packages
                |> Map.filter (fun reference package ->
                    not (
                        WasmPackages.isBuiltin reference
                        && hasGenericDeclarations package
                        && not (activeReferences.Contains reference)
                    ))

            raise (NoGenericDeclarations retainedPackages)

        let generated = Dictionary<string, ResizeArray<TopLevel>>(StringComparer.Ordinal)
        let recordSpecs = Dictionary<string, string>(StringComparer.Ordinal)
        let functionSpecs = Dictionary<string, string>(StringComparer.Ordinal)
        let mutable nextSpecialization = 1
        let mutable specializationCount = 0
        let maxSpecializations = max 0 budgets.MaxGenericSpecializations

        let addGenerated owner declaration =
            checkCancellation ()

            let list =
                match generated.TryGetValue owner with
                | true, list -> list
                | _ ->
                    let list = ResizeArray<TopLevel>()
                    generated.[owner] <- list
                    list

            list.Add declaration

        let freshName baseName =
            let name = GenericPrefix + baseName + "$" + string nextSpecialization
            nextSpecialization <- nextSpecialization + 1
            name

        let typeKeyCache = Dictionary<TypeRef, string>(HashIdentity.Structural)

        let rec typeKey (typeRef: TypeRef) =
            match typeKeyCache.TryGetValue typeRef with
            | true, key -> key
            | _ ->
                let key =
                    match typeRef with
                    | NamedType path -> String.concat "." path
                    | AppliedType(path, arguments) ->
                        String.concat "." path
                        + "<"
                        + (arguments |> List.map typeKey |> String.concat ",")
                        + ">"
                    | TableType element -> "table<" + typeKey element + ">"
                    | MapType(key, value) -> "map<" + typeKey key + "," + typeKey value + ">"
                    | SetType element -> "set<" + typeKey element + ">"
                    | OptionType element -> "option<" + typeKey element + ">"
                    | SliceType element -> "slice<" + typeKey element + ">"
                    | ResultType(ok, error) -> "result<" + typeKey ok + "," + typeKey error + ">"

                typeKeyCache.[typeRef] <- key
                key

        let unitOf key =
            match units.TryGetValue key with
            | true, unit -> unit
            | _ -> fail "E204" ("Unknown generic declaration owner: " + key) { Line = 1; Column = 1 }

        let resolveRecordTemplate (unit: UnitInfo) (path: string list) (position: Position) =
            let findLocal (candidate: UnitInfo) name = Map.tryFind name candidate.LocalRecords

            let candidates = ResizeArray<RecordTemplate>()

            match path with
            | [ name ] ->
                match findLocal unit name with
                | Some template -> candidates.Add template
                | None ->
                    for KeyValue(reference, _) in unit.Imports do
                        if reference <> unit.Key && importHasName unit.Imports reference name then
                            match units.TryGetValue reference with
                            | true, candidate ->
                                match findLocal candidate name with
                                | Some template -> candidates.Add template
                                | None -> ()
                            | _ -> ()
            | [ alias; name ] ->
                match Map.tryFind alias unit.Aliases with
                | Some reference ->
                    if not (importHasName unit.Imports reference name) then
                        fail "E102" ("Type is not imported from package '" + alias + "': " + name) position

                    match units.TryGetValue reference with
                    | true, candidate ->
                        match findLocal candidate name with
                        | Some template -> candidates.Add template
                        | None -> ()
                    | _ -> ()
                | None ->
                    // `PackageName.Type` is also accepted for package code.
                    let byName =
                        packages
                        |> Map.toList
                        |> List.tryFind (fun (_, package) -> package.Name = alias)

                    match byName with
                    | Some(reference, _) ->
                        match units.TryGetValue reference with
                        | true, candidate ->
                            match findLocal candidate name with
                            | Some template -> candidates.Add template
                            | None -> ()
                        | _ -> ()
                    | None -> fail "E101" ("Unknown package alias: " + alias) position
            | _ -> fail "E102" ("Invalid generic type reference: " + String.concat "." path) position

            match
                candidates
                |> Seq.distinctBy (fun template -> template.Owner, template.BaseName)
                |> Seq.toList
            with
            | [ template ] -> template
            | [] -> fail "E102" ("Unknown generic type: " + String.concat "." path) position
            | _ -> fail "E103" ("Ambiguous generic type: " + String.concat "." path) position

        let tryResolveFunctionTemplate (unit: UnitInfo) (name: string) =
            let findLocal (candidate: UnitInfo) =
                Map.tryFind name candidate.LocalFunctions

            let candidates = ResizeArray<FunctionTemplate>()

            match findLocal unit with
            | Some template -> candidates.Add template
            | None ->
                for KeyValue(reference, _) in unit.Imports do
                    if reference <> unit.Key && importHasName unit.Imports reference name then
                        match units.TryGetValue reference with
                        | true, candidate ->
                            match findLocal candidate with
                            | Some template -> candidates.Add template
                            | None -> ()
                        | _ -> ()

            match
                candidates
                |> Seq.distinctBy (fun template -> template.Owner, template.BaseName)
                |> Seq.toList
            with
            | [ template ] -> Some template
            | [] -> None
            | _ -> fail "E103" ("Ambiguous generic function: " + name) { Line = 1; Column = 1 }

        let resolveFunctionTemplate (unit: UnitInfo) (name: string) (position: Position) =
            tryResolveFunctionTemplate unit name
            |> Option.defaultWith (fun () -> fail "E106" ("Unknown generic function: " + name) position)

        let tryResolveQualifiedFunctionTemplate (unit: UnitInfo) (alias: string) (name: string) =
            let reference =
                match Map.tryFind alias unit.Aliases with
                | Some reference -> Some reference
                | None ->
                    packages
                    |> Map.toList
                    |> List.tryPick (fun (reference, package) -> if package.Name = alias then Some reference else None)

            reference
            |> Option.filter (fun reference -> importHasName unit.Imports reference name)
            |> Option.bind (fun reference ->
                match units.TryGetValue reference with
                | true, candidate -> Map.tryFind name candidate.LocalFunctions
                | _ -> None)

        let resolveQualifiedFunctionTemplate (unit: UnitInfo) (alias: string) (name: string) (position: Position) =
            let reference =
                match Map.tryFind alias unit.Aliases with
                | Some reference -> reference
                | None ->
                    packages
                    |> Map.toList
                    |> List.tryPick (fun (reference, package) -> if package.Name = alias then Some reference else None)
                    |> Option.defaultWith (fun () -> fail "E101" ("Unknown package alias: " + alias) position)

            if not (importHasName unit.Imports reference name) then
                fail "E108" ("Generic function is not imported: " + name) position

            match units.TryGetValue reference with
            | true, candidate ->
                match Map.tryFind name candidate.LocalFunctions with
                | Some template -> template
                | None -> fail "E106" ("Unknown generic function: " + name) position
            | _ -> fail "E106" ("Unknown generic function: " + name) position

        let rec rewriteTypeRef
            (substitutions: Map<string, TypeRef>)
            (unit: UnitInfo)
            (position: Position)
            (typeRef: TypeRef)
            =
            match typeRef with
            | NamedType [ name ] when Map.containsKey name substitutions -> Map.find name substitutions
            | NamedType _ -> typeRef
            | AppliedType(path, arguments) ->
                let arguments = arguments |> List.map (rewriteTypeRef substitutions unit position)
                let template = resolveRecordTemplate unit path position

                if arguments.Length <> template.Parameters.Length then
                    fail
                        "E110"
                        ("Generic type '"
                         + template.BaseName
                         + "' expects "
                         + string template.Parameters.Length
                         + " type argument(s), got "
                         + string arguments.Length)
                        position

                NamedType [ specializeRecord template arguments position ]
            | TableType element -> TableType(rewriteTypeRef substitutions unit position element)
            | MapType(key, value) ->
                MapType(
                    rewriteTypeRef substitutions unit position key,
                    rewriteTypeRef substitutions unit position value
                )
            | SetType element -> SetType(rewriteTypeRef substitutions unit position element)
            | OptionType element -> OptionType(rewriteTypeRef substitutions unit position element)
            | SliceType element -> SliceType(rewriteTypeRef substitutions unit position element)
            | ResultType(ok, error) ->
                ResultType(
                    rewriteTypeRef substitutions unit position ok,
                    rewriteTypeRef substitutions unit position error
                )

        and specializeRecord (template: RecordTemplate) (arguments: TypeRef list) (position: Position) =
            let argumentKey = arguments |> List.map typeKey |> String.concat "|"
            let key = "r|" + template.Owner + "|" + template.BaseName + "|" + argumentKey

            match recordSpecs.TryGetValue key with
            | true, name -> name
            | _ ->
                if specializationCount >= maxSpecializations then
                    fail
                        "E206"
                        ("Generic specialization limit of "
                         + string maxSpecializations
                         + " declarations was exceeded")
                        position

                specializationCount <- specializationCount + 1
                let name = freshName template.BaseName
                recordSpecs.[key] <- name
                let owner = unitOf template.Owner
                let substitutions = List.zip template.Parameters arguments |> Map.ofList

                let fields =
                    template.Declaration.Fields
                    |> List.map (fun (fieldName, fieldType) ->
                        fieldName, rewriteTypeRef substitutions owner template.Declaration.Span.Start fieldType)

                let declaration =
                    { template.Declaration with
                        Name = name
                        TypeParameters = []
                        Fields = fields }

                let generatedDeclaration =
                    match template.Kind with
                    | NormalRecord -> TopLevel.Record declaration
                    | ErrorRecord -> TopLevel.ErrorDeclaration declaration

                addGenerated template.Owner generatedDeclaration
                name

        and specializeFunction (template: FunctionTemplate) (arguments: TypeRef list) (position: Position) =
            let argumentKey = arguments |> List.map typeKey |> String.concat "|"
            let key = "f|" + template.Owner + "|" + template.BaseName + "|" + argumentKey

            match functionSpecs.TryGetValue key with
            | true, name -> name
            | _ ->
                if specializationCount >= maxSpecializations then
                    fail
                        "E206"
                        ("Generic specialization limit of "
                         + string maxSpecializations
                         + " declarations was exceeded")
                        position

                specializationCount <- specializationCount + 1
                let name = freshName template.BaseName
                functionSpecs.[key] <- name
                let owner = unitOf template.Owner
                let substitutions = List.zip template.Parameters arguments |> Map.ofList

                let declaration =
                    rewriteFunctionDeclaration
                        substitutions
                        owner
                        { template.Declaration with
                            Name = name
                            TypeParameters = []
                            IsExported = false }

                addGenerated template.Owner (TopLevel.Function declaration)
                name

        and rewriteDaoBinding (substitutions: Map<string, TypeRef>) (unit: UnitInfo) (binding: DaoBinding) =
            match binding with
            | DaoConditional(left, condition) ->
                DaoConditional(rewriteDaoBinding substitutions unit left, rewriteExpr substitutions unit condition)
            | DaoAdd(left, aspectName) -> DaoAdd(rewriteDaoBinding substitutions unit left, aspectName)
            | DaoRemove(left, aspectName) -> DaoRemove(rewriteDaoBinding substitutions unit left, aspectName)
            | DaoUnionTarget(left, target, span) ->
                DaoUnionTarget(rewriteDaoBinding substitutions unit left, target, span)
            | _ -> binding

        and rewriteFunctionDeclaration
            (substitutions: Map<string, TypeRef>)
            (unit: UnitInfo)
            (declaration: FunctionDeclaration)
            =
            { declaration with
                TypeParameters = []
                Parameters =
                    declaration.Parameters
                    |> List.map (fun parameter ->
                        { parameter with
                            Type = rewriteTypeRef substitutions unit parameter.Span.Start parameter.Type
                            Dao = parameter.Dao |> Option.map (rewriteDaoBinding substitutions unit) })
                ReturnType = rewriteTypeRef substitutions unit declaration.Span.Start declaration.ReturnType
                Body = declaration.Body |> List.map (rewriteStatement substitutions unit) }

        and rewriteRecordDeclaration
            (substitutions: Map<string, TypeRef>)
            (unit: UnitInfo)
            (declaration: RecordDeclaration)
            =
            { declaration with
                TypeParameters = []
                Fields =
                    declaration.Fields
                    |> List.map (fun (fieldName, fieldType) ->
                        fieldName, rewriteTypeRef substitutions unit declaration.Span.Start fieldType) }

        and rewriteVariantDeclaration
            (substitutions: Map<string, TypeRef>)
            (unit: UnitInfo)
            (declaration: VariantDeclaration)
            =
            { declaration with
                TypeParameters = []
                Cases =
                    declaration.Cases
                    |> List.map (fun variantCase ->
                        { variantCase with
                            Fields =
                                variantCase.Fields
                                |> List.map (fun (fieldName, fieldType) ->
                                    fieldName, rewriteTypeRef substitutions unit variantCase.Span.Start fieldType) }) }

        and rewriteStatement (substitutions: Map<string, TypeRef>) (unit: UnitInfo) (statement: Statement) =
            let rewrite = rewriteExpr substitutions unit

            match statement.Kind with
            | Variable(name, typeRef, initial) ->
                { statement with
                    Kind =
                        Variable(
                            name,
                            rewriteTypeRef substitutions unit statement.Span.Start typeRef,
                            initial |> Option.map rewrite
                        ) }
            | Constant(name, typeRef, initial) ->
                { statement with
                    Kind =
                        Constant(name, rewriteTypeRef substitutions unit statement.Span.Start typeRef, rewrite initial) }
            | Assignment(target, value) ->
                { statement with
                    Kind = Assignment(rewrite target, rewrite value) }
            | CompoundAssignment(target, operator, value) ->
                { statement with
                    Kind = CompoundAssignment(rewrite target, operator, rewrite value) }
            | ExpressionStatement expr ->
                { statement with
                    Kind = ExpressionStatement(rewrite expr) }
            | Defer body ->
                { statement with
                    Kind = Defer(body |> List.map (rewriteStatement substitutions unit)) }
            | Return value ->
                { statement with
                    Kind = Return(value |> Option.map rewrite) }
            | If(condition, yes, no) ->
                { statement with
                    Kind =
                        If(
                            rewrite condition,
                            yes |> List.map (rewriteStatement substitutions unit),
                            no |> List.map (rewriteStatement substitutions unit)
                        ) }
            | While(condition, body) ->
                { statement with
                    Kind = While(rewrite condition, body |> List.map (rewriteStatement substitutions unit)) }
            | For(initial, condition, increment, body) ->
                { statement with
                    Kind =
                        For(
                            rewriteStatement substitutions unit initial,
                            rewrite condition,
                            rewriteStatement substitutions unit increment,
                            body |> List.map (rewriteStatement substitutions unit)
                        ) }
            | ForRange(name, startValue, finishValue, inclusive, body) ->
                { statement with
                    Kind =
                        ForRange(
                            name,
                            rewrite startValue,
                            rewrite finishValue,
                            inclusive,
                            body |> List.map (rewriteStatement substitutions unit)
                        ) }
            | BreakLabel(label, value) ->
                { statement with
                    Kind = BreakLabel(label, value |> Option.map rewrite) }
            | Labeled(label, inner) ->
                { statement with
                    Kind = Labeled(label, rewriteStatement substitutions unit inner) }
            | ForIn(itemName, itemType, collection, body) ->
                { statement with
                    Kind =
                        ForIn(
                            itemName,
                            rewriteTypeRef substitutions unit statement.Span.Start itemType,
                            rewrite collection,
                            body |> List.map (rewriteStatement substitutions unit)
                        ) }
            | DaoWrapped(tableName, operation, inner) ->
                { statement with
                    Kind = DaoWrapped(tableName, operation, rewriteStatement substitutions unit inner) }
            | Switch(discriminant, cases, defaultBody) ->
                { statement with
                    Kind =
                        Switch(
                            rewrite discriminant,
                            cases
                            |> List.map (fun switchCase ->
                                { switchCase with
                                    Values = switchCase.Values |> List.map rewrite
                                    Arm = switchCase.Arm |> List.map (rewriteStatement substitutions unit) }),
                            defaultBody |> Option.map (List.map (rewriteStatement substitutions unit))
                        ) }
            | Break
            | Continue
            | ContinueLabel _ -> statement

        and rewriteExpr (substitutions: Map<string, TypeRef>) (unit: UnitInfo) (expr: Expr) =
            let rewrite = rewriteExpr substitutions unit

            match expr.Kind with
            | Call(callee, arguments) ->
                match callee.Kind with
                | TypeApplication(target, typeArguments) ->
                    let typeArguments =
                        typeArguments |> List.map (rewriteTypeRef substitutions unit expr.Span.Start)

                    let arguments = arguments |> List.map rewrite

                    match target.Kind with
                    | Name name ->
                        let template = resolveFunctionTemplate unit name expr.Span.Start

                        if typeArguments.Length <> template.Parameters.Length then
                            fail
                                "E110"
                                ("Generic function '"
                                 + template.BaseName
                                 + "' expects "
                                 + string template.Parameters.Length
                                 + " type argument(s), got "
                                 + string typeArguments.Length)
                                expr.Span.Start

                        let specialized = specializeFunction template typeArguments expr.Span.Start

                        { expr with
                            Kind =
                                Call(
                                    { Kind = Name specialized
                                      Span = target.Span },
                                    arguments
                                ) }
                    | ColonCall({ Kind = Name alias } as receiver, methodName, []) ->
                        let template =
                            resolveQualifiedFunctionTemplate unit alias methodName expr.Span.Start

                        if typeArguments.Length <> template.Parameters.Length then
                            fail
                                "E110"
                                ("Generic function '"
                                 + template.BaseName
                                 + "' expects "
                                 + string template.Parameters.Length
                                 + " type argument(s), got "
                                 + string typeArguments.Length)
                                expr.Span.Start

                        let specialized = specializeFunction template typeArguments expr.Span.Start

                        { expr with
                            Kind = ColonCall(receiver, specialized, arguments) }
                    | _ ->
                        fail
                            "E204"
                            "Generic type arguments are only supported on function calls and record construction"
                            expr.Span.Start
                | Name name when (tryResolveFunctionTemplate unit name).IsSome ->
                    fail
                        "E110"
                        ("Generic function '"
                         + name
                         + "' requires explicit type arguments; use "
                         + name
                         + "::<...>(...)")
                        expr.Span.Start
                | _ ->
                    { expr with
                        Kind = Call(rewrite callee, arguments |> List.map rewrite) }
            | TypeApplication(target, typeArguments) ->
                match target.Kind with
                | RecordLiteral(name, fields) ->
                    let typeArguments =
                        typeArguments |> List.map (rewriteTypeRef substitutions unit expr.Span.Start)

                    let template = resolveRecordTemplate unit [ name ] expr.Span.Start

                    if typeArguments.Length <> template.Parameters.Length then
                        fail
                            "E110"
                            ("Generic type '"
                             + template.BaseName
                             + "' expects "
                             + string template.Parameters.Length
                             + " type argument(s), got "
                             + string typeArguments.Length)
                            expr.Span.Start

                    let specialized = specializeRecord template typeArguments expr.Span.Start

                    { expr with
                        Kind =
                            RecordLiteral(
                                specialized,
                                fields |> List.map (fun (fieldName, value) -> fieldName, rewrite value)
                            ) }
                | _ ->
                    fail
                        "E204"
                        "Generic type arguments are only supported on record construction in expressions"
                        expr.Span.Start
            | ColonCall(receiver, methodName, arguments) ->
                match receiver.Kind with
                | Name alias when (tryResolveQualifiedFunctionTemplate unit alias methodName).IsSome ->
                    fail
                        "E110"
                        ("Generic function '"
                         + methodName
                         + "' requires explicit type arguments; use "
                         + alias
                         + ":"
                         + methodName
                         + "::<...>(...)")
                        expr.Span.Start
                | _ ->
                    { expr with
                        Kind = ColonCall(rewrite receiver, methodName, arguments |> List.map rewrite) }
            | OptionalColonCall(receiver, methodName, arguments) ->
                { expr with
                    Kind = OptionalColonCall(rewrite receiver, methodName, arguments |> List.map rewrite) }
            | Member(receiver, name) ->
                { expr with
                    Kind = Member(rewrite receiver, name) }
            | OptionalMember(receiver, name) ->
                { expr with
                    Kind = OptionalMember(rewrite receiver, name) }
            | ErrorPropagation(inner) ->
                { expr with
                    Kind = ErrorPropagation(rewrite inner) }
            | Coalesce(left, fallback) ->
                { expr with
                    Kind = Coalesce(rewrite left, rewrite fallback) }
            | OrElseControl(left, body) ->
                { expr with
                    Kind = OrElseControl(rewrite left, body |> List.map (rewriteStatement substitutions unit)) }
            | RangeSlice(receiver, startIndex, endIndex, inclusive) ->
                { expr with
                    Kind =
                        RangeSlice(
                            rewrite receiver,
                            startIndex |> Option.map rewrite,
                            endIndex |> Option.map rewrite,
                            inclusive
                        ) }
            | Table elements ->
                { expr with
                    Kind = Table(elements |> List.map rewrite) }
            | Binary(operator, left, right) ->
                { expr with
                    Kind = Binary(operator, rewrite left, rewrite right) }
            | Unary(operator, operand) ->
                { expr with
                    Kind = Unary(operator, rewrite operand) }
            | Interpolated parts ->
                { expr with
                    Kind =
                        Interpolated(
                            parts
                            |> List.map (function
                                | LiteralPart text -> LiteralPart text
                                | HolePart hole -> HolePart(rewrite hole))
                        ) }
            | IfExpression(condition, yes, no) ->
                { expr with
                    Kind = IfExpression(rewrite condition, rewrite yes, rewrite no) }
            | SwitchExpression(discriminant, cases, defaultArm) ->
                { expr with
                    Kind =
                        SwitchExpression(
                            rewrite discriminant,
                            cases
                            |> List.map (fun switchCase ->
                                { switchCase with
                                    Values = switchCase.Values |> List.map rewrite
                                    Arm = rewrite switchCase.Arm }),
                            defaultArm |> Option.map rewrite
                        ) }
            | RecordLiteral(name, fields) ->
                { expr with
                    Kind = RecordLiteral(name, fields |> List.map (fun (fieldName, value) -> fieldName, rewrite value)) }
            | Lambda(parameters, body) ->
                { expr with
                    Kind =
                        Lambda(
                            parameters
                            |> List.map (fun (parameterName, parameterType) ->
                                parameterName, rewriteTypeRef substitutions unit expr.Span.Start parameterType),
                            rewrite body
                        ) }
            | Intrinsic(name, typeArgument, nameArguments) ->
                { expr with
                    Kind =
                        Intrinsic(
                            name,
                            typeArgument |> Option.map (rewriteTypeRef substitutions unit expr.Span.Start),
                            nameArguments
                        ) }
            | LabeledBlock(label, body) ->
                { expr with
                    Kind = LabeledBlock(label, body |> List.map (rewriteStatement substitutions unit)) }
            | DaoReset(receiver, aspectName) ->
                { expr with
                    Kind = DaoReset(rewrite receiver, aspectName) }
            | Integer _
            | UnsignedInteger _
            | Float _
            | Text _
            | Boolean _
            | Null
            | Name _
            | PipeVariant _ -> expr

        let rewriteTopLevel (substitutions: Map<string, TypeRef>) (unit: UnitInfo) (memberSyntax: TopLevel) =
            match memberSyntax with
            | Function declaration ->
                if declaration.TypeParameters.IsEmpty then
                    Function(rewriteFunctionDeclaration substitutions unit declaration)
                else
                    fail "E204" ("Unspecialized generic function '" + declaration.Name + "'") declaration.Span.Start
            | Record declaration ->
                if declaration.TypeParameters.IsEmpty then
                    Record(rewriteRecordDeclaration substitutions unit declaration)
                else
                    fail "E204" ("Unspecialized generic record '" + declaration.Name + "'") declaration.Span.Start
            | ErrorDeclaration declaration ->
                if declaration.TypeParameters.IsEmpty then
                    ErrorDeclaration(rewriteRecordDeclaration substitutions unit declaration)
                else
                    fail "E204" ("Unspecialized generic error '" + declaration.Name + "'") declaration.Span.Start
            | Enum declaration -> TopLevel.Enum declaration
            | Variant declaration ->
                if declaration.TypeParameters.IsEmpty then
                    Variant(rewriteVariantDeclaration substitutions unit declaration)
                else
                    fail "E204" ("Unspecialized generic variant '" + declaration.Name + "'") declaration.Span.Start
            | Aspect aspect ->
                Aspect
                    { aspect with
                        TargetType =
                            aspect.TargetType
                            |> Option.map (rewriteTypeRef substitutions unit aspect.Span.Start)
                        Advices =
                            aspect.Advices
                            |> List.map (fun advice ->
                                { advice with
                                    Body = advice.Body |> List.map (rewriteStatement substitutions unit) }) }
            | Statement statement -> Statement(rewriteStatement substitutions unit statement)
            | _ -> memberSyntax

        let generatedFor key =
            match generated.TryGetValue key with
            | true, list -> List.ofSeq list
            | _ -> []

        let rewriteSyntax key (syntax: CompilationUnit) =
            checkCancellation ()
            let unit = unitOf key

            let members =
                syntax.Members
                |> List.choose (function
                    | Function declaration when not declaration.TypeParameters.IsEmpty -> None
                    | Record declaration when not declaration.TypeParameters.IsEmpty -> None
                    | ErrorDeclaration declaration when not declaration.TypeParameters.IsEmpty -> None
                    | Enum declaration when not declaration.TypeParameters.IsEmpty -> None
                    | Variant declaration when not declaration.TypeParameters.IsEmpty -> None
                    | memberSyntax -> Some(rewriteTopLevel Map.empty unit memberSyntax))

            { syntax with
                Members = members @ generatedFor key }

        let rewrittenMain = rewriteSyntax mainKey mainSyntax

        let rewrittenActivePackages =
            packages
            |> Map.filter (fun reference _ -> activeReferences.Contains reference)
            |> Map.map (fun reference package ->
                match package.Module with
                | Some moduleInfo ->
                    let syntax = rewriteSyntax reference moduleInfo.Syntax

                    { package with
                        Module = Some { moduleInfo with Syntax = syntax }
                        UserFunctions =
                            syntax.Members
                            |> List.choose (function
                                | Function declaration -> Some declaration
                                | _ -> None)
                        Records =
                            syntax.Members
                            |> List.choose (function
                                | Record declaration -> Some(declaration.Name, declaration)
                                | _ -> None)
                            |> Map.ofList
                        Errors =
                            syntax.Members
                            |> List.choose (function
                                | ErrorDeclaration declaration -> Some(declaration.Name, declaration)
                                | _ -> None)
                            |> Map.ofList
                        Enums =
                            syntax.Members
                            |> List.choose (function
                                | Enum declaration -> Some(declaration.Name, declaration.Cases)
                                | _ -> None)
                            |> Map.ofList
                        Variants =
                            syntax.Members
                            |> List.choose (function
                                | Variant declaration -> Some(declaration.Name, declaration)
                                | _ -> None)
                            |> Map.ofList }
                | None ->
                    let unit = unitOf reference

                    let functions =
                        package.UserFunctions
                        |> List.choose (function
                            | declaration when not declaration.TypeParameters.IsEmpty -> None
                            | declaration -> Some(rewriteFunctionDeclaration Map.empty unit declaration))

                    let generatedMembers = generatedFor reference

                    let generatedFunctions =
                        generatedMembers
                        |> List.choose (function
                            | Function declaration -> Some declaration
                            | _ -> None)

                    let records =
                        package.Records
                        |> Map.toList
                        |> List.choose (fun (_, declaration) ->
                            if declaration.TypeParameters.IsEmpty then
                                let rewritten = rewriteRecordDeclaration Map.empty unit declaration
                                Some(rewritten.Name, rewritten)
                            else
                                None)

                    let generatedRecords =
                        generatedMembers
                        |> List.choose (function
                            | Record declaration -> Some(declaration.Name, declaration)
                            | _ -> None)

                    let errors =
                        package.Errors
                        |> Map.toList
                        |> List.choose (fun (_, declaration) ->
                            if declaration.TypeParameters.IsEmpty then
                                let rewritten = rewriteRecordDeclaration Map.empty unit declaration
                                Some(rewritten.Name, rewritten)
                            else
                                None)

                    let generatedErrors =
                        generatedMembers
                        |> List.choose (function
                            | ErrorDeclaration declaration -> Some(declaration.Name, declaration)
                            | _ -> None)

                    let variants =
                        package.Variants
                        |> Map.toList
                        |> List.choose (fun (_, declaration) ->
                            if declaration.TypeParameters.IsEmpty then
                                let rewritten = rewriteVariantDeclaration Map.empty unit declaration
                                Some(rewritten.Name, rewritten)
                            else
                                None)

                    { package with
                        UserFunctions = functions @ generatedFunctions
                        Records = Map.ofList (records @ generatedRecords)
                        Errors = Map.ofList (errors @ generatedErrors)
                        Variants = Map.ofList variants })

        let rewrittenPackages =
            packages
            |> Map.filter (fun reference package ->
                not (
                    WasmPackages.isBuiltin reference
                    && hasGenericDeclarations package
                    && not (activeReferences.Contains reference)
                ))
            |> Map.map (fun reference package ->
                match Map.tryFind reference rewrittenActivePackages with
                | Some rewritten -> rewritten
                | None -> package)

        Ok(rewrittenPackages, rewrittenMain)

    let monomorphize
        (budgets: CompileBudgets)
        (packages: Map<string, WasmPackage>)
        (mainSyntax: CompilationUnit)
        : Result<Map<string, WasmPackage> * CompilationUnit, Diagnostic list> =
        try
            monomorphizeCore budgets packages mainSyntax
        with
        | GenericError diagnostics -> Error diagnostics
        | NoGenericDeclarations packages -> Ok(packages, mainSyntax)
