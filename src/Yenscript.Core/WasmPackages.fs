namespace Yenscript.Core

open FParsec
open Lexer

type HostSignature =
    { Name: string
      Parameters: (string * TypeRef) list
      ReturnType: TypeRef
      Module: string
      Import: string }

type NativeProperty =
    { Name: string
      Type: TypeRef
      Getter: string * string
      Setter: (string * string) option }

type NativeTypeInfo =
    { Methods: HostSignature list
      Properties: NativeProperty list
      Statics: HostSignature list
      Managed: bool }

type ModuleInfo =
    {
        Syntax: CompilationUnit
        /// None means inherit the ownership mode of the importing program.
        Ownership: OwnershipMode option
        DefaultAlias: string
    }

type PackageDependency =
    { Reference: string
      Version: string
      Span: SourceSpan }

type WasmPackage =
    {
        Identity: string
        Name: string
        Version: string
        Dependencies: PackageDependency list
        /// `using package` and `from ... import ...` declarations from the manifest.
        Imports: TopLevel list
        Functions: HostSignature list
        /// Yenscript functions implemented in the package and compiled with the module.
        UserFunctions: FunctionDeclaration list
        Objects: Map<string, HostSignature list>
        Types: Map<string, NativeTypeInfo>
        Enums: Map<string, string list>
        Records: Map<string, RecordDeclaration>
        Errors: Map<string, RecordDeclaration>
        Variants: Map<string, VariantDeclaration>
        Units: Map<string, UnitDeclaration>
        Module: ModuleInfo option
    }

module WasmPackages =
    let dependencyDiagnostic code message (file: string) (span: SourceSpan) : Diagnostic =
        { Severity = Severity.Error
          Code = code
          Message = message
          Position = span.Start
          EndPosition = Some span.End
          File = Some file }

    type private Declaration =
        | Func of HostSignature
        | Code of FunctionDeclaration
        | Object of string * HostSignature list
        | Native of string * NativeTypeInfo
        | Enum of string * string list
        | Record of RecordDeclaration
        | ErrorDecl of RecordDeclaration
        | Variant of VariantDeclaration
        | Unit of UnitDeclaration

    let private typ, private typImpl =
        createParserForwardedToRef<TypeRef, ParserState> ()

    do
        typImpl.Value <-
            (nested (
                (keyword "table" >>. between (symbol "<") (symbol ">") typ) |>> TableType
                <|> (keyword "map"
                     >>. between
                             (symbol "<")
                             (symbol ">")
                             (pipe2 typ (symbol "," >>. typ) (fun keyType valueType -> keyType, valueType))
                     |>> MapType)
                <|> (keyword "set" >>. between (symbol "<") (symbol ">") typ |>> SetType)
                <|> (keyword "option" >>. between (symbol "<") (symbol ">") typ |>> OptionType)
                <|> (keyword "slice" >>. between (symbol "<") (symbol ">") typ |>> SliceType)
                <|> (keyword "result"
                     >>. between
                             (symbol "<")
                             (symbol ">")
                             (pipe2 typ (symbol "," >>. typ) (fun okType errorType -> okType, errorType))
                     |>> ResultType)
            ))
            <|> (nested (
                pipe2
                    (sepBy1 identifier (symbol "."))
                    (opt (between (symbol "<") (symbol ">") (sepBy1 typ (symbol ","))))
                    (fun path arguments ->
                        match arguments with
                        | Some arguments -> AppliedType(path, arguments)
                        | None -> NamedType path)
            ))

    let private parameter = pipe2 (identifier .>> symbol ":") typ (fun n t -> n, t)

    let private binding name =
        symbol "@"
        >>. keyword name
        >>. pipe2 stringLiteral stringLiteral (fun m n -> m, n)

    let private signature =
        pipe4
            identifier
            (between (symbol "(") (symbol ")") (sepBy parameter (symbol ",")))
            (symbol ":" >>. typ)
            (binding "host")
            (fun n p t (m, i) ->
                { Name = n
                  Parameters = p
                  ReturnType = t
                  Module = m
                  Import = i })
        .>> symbol ";"

    let private property =
        keyword "property"
        >>. pipe4 (identifier .>> symbol ":") typ (binding "get") (opt (binding "set")) (fun n t g s ->
            { Name = n
              Type = t
              Getter = g
              Setter = s })
        .>> symbol ";"

    let private staticMember =
        keyword "static"
        >>. pipe3 (identifier .>> symbol ":") typ (binding "host") (fun n t (m, i) ->
            { Name = n
              Parameters = []
              ReturnType = t
              Module = m
              Import = i })
        .>> symbol ";"

    let private nativeMember =
        (keyword "method" >>. signature |>> Choice1Of3)
        <|> (property |>> Choice2Of3)
        <|> (staticMember |>> Choice3Of3)

    let private declaration =
        (keyword "native"
         >>. choice
                 [ keyword "function" >>. signature |>> Func
                   keyword "object"
                   >>. pipe2
                       identifier
                       (between (symbol "{") (symbol "}") (many (keyword "method" >>. signature)))
                       (fun n m -> Object(n, m))
                   keyword "type"
                   >>. pipe3
                       identifier
                       (opt (symbol "@" >>. keyword "managed" >>% true))
                       (between (symbol "{") (symbol "}") (many nativeMember))
                       (fun n managed members ->
                           Native(
                               n,
                               { Methods =
                                   members
                                   |> List.choose (function
                                       | Choice1Of3 m -> Some m
                                       | _ -> None)
                                 Properties =
                                   members
                                   |> List.choose (function
                                       | Choice2Of3 p -> Some p
                                       | _ -> None)
                                 Statics =
                                   members
                                   |> List.choose (function
                                       | Choice3Of3 s -> Some s
                                       | _ -> None)
                                 Managed = defaultArg managed false }
                           ))
                   keyword "enum"
                   >>. pipe2
                       identifier
                       (between (symbol "{") (symbol "}") (many1 (identifier .>> symbol ";")))
                       (fun n c -> Enum(n, c)) ])
        <|> (Parser.functionDeclaration
             >>= function
                 | Function f -> preturn (Code f)
                 | _ -> fail "expected a function declaration")
        <|> (Parser.recordDeclaration
             >>= function
                 | TopLevel.Record r -> preturn (Record r)
                 | _ -> fail "expected a record declaration")
        <|> (Parser.errorDeclaration
             >>= function
                 | TopLevel.ErrorDeclaration r -> preturn (ErrorDecl r)
                 | _ -> fail "expected an error declaration")
        <|> (Parser.variantDeclaration
             >>= function
                 | TopLevel.Variant v -> preturn (Variant v)
                 | _ -> fail "expected a variant declaration")
        <|> (Parser.unitDeclaration
             >>= function
                 | TopLevel.Unit u -> preturn (Unit u)
                 | _ -> fail "expected a unit declaration")

    let private dependency =
        pipe3
            getPosition
            (keyword "requires"
             >>. pipe2 stringLiteral (keyword "version" >>. stringLiteral .>> symbol ";") (fun p v -> p, v))
            getPosition
            (fun start (p, v) finish ->
                let toPosition (position: FParsec.Position) =
                    { Line = int position.Line
                      Column = int position.Column }

                { Reference = p
                  Version = v
                  Span =
                    { Start = toPosition start
                      End = toPosition finish } })

    let private parser =
        whitespace
        >>. keyword "package"
        >>. pipe4
            (identifier .>> symbol ";")
            (keyword "version" >>. stringLiteral .>> symbol ";")
            (many dependency)
            (pipe2 (many Parser.packageImport) (many declaration) (fun imports declarations -> imports, declarations))
            (fun n v deps (imports, declarations) -> n, v, deps, imports, declarations)
        .>> eof

    let parse source : Result<WasmPackage, Diagnostic list> =
        runDiagnostic "E210" parser source
        |> Result.bind (fun (n, v, deps, imports, decls) ->
            let unique names =
                List.length names = (List.distinct names).Length

            let names =
                decls
                |> List.map (function
                    | Func f -> f.Name
                    | Code f -> f.Name
                    | Object(n, _)
                    | Native(n, _)
                    | Enum(n, _) -> n
                    | Record r -> r.Name
                    | ErrorDecl r -> r.Name
                    | Variant v -> v.Name
                    | Unit u -> u.Name)

            let invalid =
                not (unique names)
                || System.String.IsNullOrWhiteSpace v
                || (decls
                    |> List.exists (function
                        | Object(_, methods) -> not (unique (methods |> List.map (fun m -> m.Name)))
                        | Native(_, t) ->
                            not (
                                unique (
                                    (t.Methods @ t.Statics |> List.map (fun m -> m.Name))
                                    @ (t.Properties |> List.map (fun p -> p.Name))
                                )
                            )
                        | Enum(_, cases) -> not (unique cases)
                        | Record r -> not (unique (r.Fields |> List.map fst))
                        | ErrorDecl r -> not (unique (r.Fields |> List.map fst))
                        | Variant v ->
                            not (
                                unique (v.Cases |> List.map (fun c -> c.Name))
                                && v.Cases |> List.forall (fun c -> unique (c.Fields |> List.map fst))
                            )
                        | Unit u -> System.String.IsNullOrWhiteSpace u.Name
                        | Func f -> not (unique (f.Parameters |> List.map fst))
                        | Code f -> not (unique (f.Parameters |> List.map (fun p -> p.Name)))))

            match
                decls
                |> List.tryPick (function
                    | Code f when f.IsExported -> Some f
                    | _ -> None)
            with
            | Some f ->
                Result.Error
                    [ { Severity = Severity.Error
                        Code = "E210"
                        Message = "export fn is not allowed in a package"
                        Position = f.Span.Start
                        EndPosition = Some f.Span.End
                        File = None } ]
            | None when invalid ->
                Result.Error
                    [ { Severity = Severity.Error
                        Code = "E211"
                        Message = "Duplicate declaration or invalid package version"
                        Position = { Line = 1; Column = 1 }
                        EndPosition = None
                        File = None } ]
            | None ->
                Result.Ok
                    { Identity = n
                      Name = n
                      Version = v
                      Dependencies = deps
                      Imports = imports
                      Functions =
                        decls
                        |> List.choose (function
                            | Func f -> Some f
                            | _ -> None)
                      UserFunctions =
                        decls
                        |> List.choose (function
                            | Code f -> Some f
                            | _ -> None)
                      Objects =
                        decls
                        |> List.choose (function
                            | Object(n, m) -> Some(n, m)
                            | _ -> None)
                        |> Map.ofList
                      Types =
                        decls
                        |> List.choose (function
                            | Native(n, t) -> Some(n, t)
                            | _ -> None)
                        |> Map.ofList
                      Enums =
                        decls
                        |> List.choose (function
                            | Enum(n, c) -> Some(n, c)
                            | _ -> None)
                        |> Map.ofList
                      Records =
                        decls
                        |> List.choose (function
                            | Record r -> Some(r.Name, r)
                            | _ -> None)
                        |> Map.ofList
                      Errors =
                        decls
                        |> List.choose (function
                            | ErrorDecl r -> Some(r.Name, r)
                            | _ -> None)
                        |> Map.ofList
                      Variants =
                        decls
                        |> List.choose (function
                            | Variant v -> Some(v.Name, v)
                            | _ -> None)
                        |> Map.ofList
                      Units =
                        decls
                        |> List.choose (function
                            | Unit u -> Some(u.Name, u)
                            | _ -> None)
                        |> Map.ofList
                      Module = None })

    /// Builds an importable package view of an ordinary `.ys` module.
    /// Module declarations are still compiled as functions of the main WASM
    /// module, sharing the same package signature/host tables.
    let fromModule (reference: string) (syntax: CompilationUnit) : Result<WasmPackage, Diagnostic list> =
        let functions =
            syntax.Members
            |> List.choose (function
                | TopLevel.Function f -> Some { f with IsExported = false }
                | _ -> None)

        let records =
            syntax.Members
            |> List.choose (function
                | TopLevel.Record r -> Some r
                | _ -> None)

        let errors =
            syntax.Members
            |> List.choose (function
                | TopLevel.ErrorDeclaration r -> Some r
                | _ -> None)

        let enums =
            syntax.Members
            |> List.choose (function
                | TopLevel.Enum e -> Some e
                | _ -> None)

        let diagnostics = ResizeArray<Diagnostic>()

        let addDiagnostic code message position =
            diagnostics.Add(
                { Severity = Severity.Error
                  Code = code
                  Message = message
                  Position = position
                  EndPosition = None
                  File = Some reference }
            )

        for name, group in functions |> List.groupBy (fun f -> f.Name) do
            if group.Length > 1 then
                addDiagnostic "E112" ("Duplicate module function: " + name) group.[1].Span.Start

        for name, group in records |> List.groupBy (fun r -> r.Name) do
            if group.Length > 1 then
                addDiagnostic "E112" ("Duplicate module record: " + name) group.[1].Span.Start

        for name, group in errors |> List.groupBy (fun r -> r.Name) do
            if group.Length > 1 then
                addDiagnostic "E112" ("Duplicate module error: " + name) group.[1].Span.Start

        for errorDecl in errors do
            for fieldName, group in errorDecl.Fields |> List.groupBy fst do
                if group.Length > 1 then
                    addDiagnostic "E026" ("Duplicate error field: " + fieldName) errorDecl.Span.Start

        for name, group in enums |> List.groupBy (fun e -> e.Name) do
            if group.Length > 1 then
                addDiagnostic "E112" ("Duplicate module enum: " + name) group.[1].Span.Start

        for memberSyntax in syntax.Members do
            match memberSyntax with
            | TopLevel.OwnershipDirective _
            | TopLevel.UncheckedArithmeticDirective _
            | TopLevel.UncheckedTablesDirective _
            | TopLevel.State _
            | TopLevel.UsingPackage _
            | TopLevel.Variant _
            | TopLevel.Unit _
            | TopLevel.ErrorDeclaration _
            | TopLevel.UsingModule _
            | TopLevel.ImportAll _
            | TopLevel.ImportNames _
            | TopLevel.Function _
            | TopLevel.Record _
            | TopLevel.Enum _
            | TopLevel.Aspect _ -> ()
            | TopLevel.Statement { Kind = StatementKind.Constant _ } -> ()
            | TopLevel.Statement s ->
                addDiagnostic "E200" "Module files may only contain declarations and constants" s.Span.Start

        if diagnostics.Count > 0 then
            Result.Error(List.ofSeq diagnostics)
        else
            let filename = System.IO.Path.GetFileName(reference)

            let stem: string | null = System.IO.Path.GetFileNameWithoutExtension(filename)

            let defaultAlias =
                match stem with
                | null -> reference
                | value when System.String.IsNullOrWhiteSpace value -> reference
                | value -> value

            let mode =
                syntax.Members
                |> List.tryPick (function
                    | TopLevel.OwnershipDirective(mode, _) -> Some mode
                    | _ -> None)

            Result.Ok
                { Identity = reference
                  Name = "\u0000module:" + reference
                  Version = "0.1.0"
                  Dependencies = []
                  Imports = []
                  Functions = []
                  UserFunctions = functions
                  Objects = Map.empty
                  Types = Map.empty
                  Enums = enums |> List.map (fun e -> e.Name, e.Cases) |> Map.ofList
                  Records = records |> List.map (fun r -> r.Name, r) |> Map.ofList
                  Errors = errors |> List.map (fun r -> r.Name, r) |> Map.ofList
                  Variants =
                    syntax.Members
                    |> List.choose (function
                        | TopLevel.Variant v -> Some(v.Name, v)
                        | _ -> None)
                    |> Map.ofList
                  Units =
                    syntax.Members
                    |> List.choose (function
                        | TopLevel.Unit u -> Some(u.Name, u)
                        | _ -> None)
                    |> Map.ofList
                  Module =
                    Some
                        { Syntax = syntax
                          Ownership = mode
                          DefaultAlias = defaultAlias } }

    /// Packages embedded in the compiler assembly. Their references never touch
    /// the filesystem and cannot be replaced by host-supplied sources.
    let builtinReferences =
        [ "system"
          "math"
          "json"
          "encoding"
          "text"
          "collections"
          "operating_system"
          "config"
          "testing"
          "csv"
          "aom"
          "aom-auto" ]

    let isBuiltin reference =
        List.contains reference builtinReferences

    let private parseBuiltin name =
        if not (isBuiltin name) then
            invalidArg "name" ("Unknown built-in package: " + name)

        use stream =
            typeof<WasmPackage>.Assembly.GetManifestResourceStream("Yenscript.Core.Wasm." + name + ".ysp")
            |> nonNull

        let bytes = Array.zeroCreate<byte> (int stream.Length)
        stream.ReadExactly bytes
        System.Text.Encoding.UTF8.GetString bytes |> parse

    let private builtinCache =
        builtinReferences
        |> List.map (fun name -> name, lazy (parseBuiltin name))
        |> Map.ofList

    let loadBuiltin name =
        if not (isBuiltin name) then
            invalidArg "name" ("Unknown built-in package: " + name)
        else
            builtinCache.[name].Value

    let loadSystem () = loadBuiltin "system"

    let loadBuiltins () : Result<Map<string, WasmPackage>, Diagnostic list> =
        let loaded = builtinReferences |> List.map (fun name -> name, loadBuiltin name)

        let errors =
            loaded
            |> List.collect (function
                | _, Result.Error e -> e
                | _ -> [])

        if not errors.IsEmpty then
            Result.Error errors
        else
            Result.Ok(
                loaded
                |> List.choose (function
                    | name, Result.Ok package -> Some(name, package)
                    | _ -> None)
                |> Map.ofList
            )

    /// Loads only built-ins referenced by the compilation texts and their
    /// transitive built-in dependencies. This keeps unrelated package sources
    /// out of parsing, signature resolution, and monomorphization work.
    let loadBuiltinsFor
        (texts: string list)
        (extraReferences: string list)
        : Result<Map<string, WasmPackage>, Diagnostic list> =
        let selected =
            System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)

        let pending = System.Collections.Generic.Queue<string>()

        let enqueue name =
            if isBuiltin name && selected.Add name then
                pending.Enqueue name

        for name in builtinReferences do
            if
                List.contains name extraReferences
                || texts
                   |> List.exists (fun text -> text.Contains(name, System.StringComparison.Ordinal))
            then
                enqueue name

        for text in texts do
            if text.Contains("AomHandle", System.StringComparison.Ordinal) then
                enqueue "aom"
                enqueue "aom-auto"

        let errors = ResizeArray<Diagnostic>()
        let packages = ResizeArray<string * WasmPackage>()

        while pending.Count > 0 do
            let name = pending.Dequeue()

            if name = "aom" || name = "aom-auto" then
                enqueue "aom"
                enqueue "aom-auto"

            match loadBuiltin name with
            | Result.Error diagnostics -> errors.AddRange diagnostics
            | Result.Ok package ->
                packages.Add(name, package)

                for memberSyntax in package.Imports do
                    match memberSyntax with
                    | UsingPackage(reference, _, _) when isBuiltin reference -> enqueue reference
                    | _ -> ()

        if errors.Count > 0 then
            Result.Error(List.ofSeq errors)
        else
            Result.Ok(packages |> Seq.map id |> Map.ofSeq)
