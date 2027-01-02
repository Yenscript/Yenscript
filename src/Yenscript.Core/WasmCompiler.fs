namespace Yenscript.Core

open System.Text

/// Pure typed frontend/lowering pipeline. File access and WABT invocation belong to the host.
module WasmCompiler =
    /// Lowering rejects deeper expressions with E206; syntax pre-passes use the
    /// same limit so malformed inputs cannot exhaust the process stack first.
    let private MaxLoweringNesting = 32

    let private diagnostic code message position : Diagnostic =
        { Severity = Severity.Error
          Code = code
          Message = message
          Position = position
          EndPosition = None
          File = None }

    let private failure code message position =
        Error [ diagnostic code message position ]

    /// Carries every diagnostic produced by one compilation stage; stages merge
    /// these lists instead of reporting only the first independent error.
    exception private CompilationErrors of Diagnostic list

    let private abort code message pos =
        raise (CompilationErrors [ diagnostic code message pos ])

    let private abortAll (diagnostics: Diagnostic list) =
        if not diagnostics.IsEmpty then
            raise (CompilationErrors diagnostics)

    /// Compile-time value of a folded constant expression.
    type private ConstValue =
        | CVInt of int
        | CVUInt of uint32
        | CVBool of bool
        | CVFloat of single
        | CVString of string

    let private tryUnsignedPair (left: ConstValue) (right: ConstValue) =
        match left, right with
        | CVUInt x, CVUInt y -> Some(x, y)
        | _ -> None

    let private evalUnsignedBinary unchecked op (x: uint32) (y: uint32) =
        match op with
        | "+" ->
            if unchecked then
                Some(CVUInt(x + y))
            else
                let result = uint64 x + uint64 y

                if result <= uint64 System.UInt32.MaxValue then
                    Some(CVUInt(uint32 result))
                else
                    None
        | "-" ->
            if unchecked then Some(CVUInt(x - y))
            elif x >= y then Some(CVUInt(x - y))
            else None
        | "*" ->
            if unchecked then
                Some(CVUInt(x * y))
            else
                let result = uint64 x * uint64 y

                if result <= uint64 System.UInt32.MaxValue then
                    Some(CVUInt(uint32 result))
                else
                    None
        | "+%" -> Some(CVUInt(x + y))
        | "-%" -> Some(CVUInt(x - y))
        | "*%" -> Some(CVUInt(x * y))
        | "+|" ->
            let result = uint64 x + uint64 y

            if result > uint64 System.UInt32.MaxValue then
                Some(CVUInt System.UInt32.MaxValue)
            else
                Some(CVUInt(uint32 result))
        | "-|" -> if x < y then Some(CVUInt 0u) else Some(CVUInt(x - y))
        | "*|" ->
            let result = uint64 x * uint64 y

            if result > uint64 System.UInt32.MaxValue then
                Some(CVUInt System.UInt32.MaxValue)
            else
                Some(CVUInt(uint32 result))
        | "/" -> if y = 0u then None else Some(CVUInt(x / y))
        | "%" -> if y = 0u then None else Some(CVUInt(x % y))
        | "&" -> Some(CVUInt(x &&& y))
        | "|" -> Some(CVUInt(x ||| y))
        | "^" -> Some(CVUInt(x ^^^ y))
        | "<<" -> if y <= 31u then Some(CVUInt(x <<< int y)) else None
        | ">>" -> if y <= 31u then Some(CVUInt(x >>> int y)) else None
        | ">>>" -> if y <= 31u then Some(CVUInt(x >>> int y)) else None
        | "==" -> Some(CVBool(x = y))
        | "!=" -> Some(CVBool(x <> y))
        | "<" -> Some(CVBool(x < y))
        | ">" -> Some(CVBool(x > y))
        | "<=" -> Some(CVBool(x <= y))
        | ">=" -> Some(CVBool(x >= y))
        | _ -> None

    let private wrappingIntBinary op (x: int) (y: int) =
        match op with
        | "+%" -> Some(CVInt(int (uint32 x + uint32 y)))
        | "-%" -> Some(CVInt(int (uint32 x - uint32 y)))
        | "*%" -> Some(CVInt(int (uint32 x * uint32 y)))
        | _ -> None

    let private saturatingIntBinary op (x: int) (y: int) =
        let clamp (value: int64) =
            if value > int64 System.Int32.MaxValue then
                System.Int32.MaxValue
            elif value < int64 System.Int32.MinValue then
                System.Int32.MinValue
            else
                int value

        match op with
        | "+|" -> Some(CVInt(clamp (int64 x + int64 y)))
        | "-|" -> Some(CVInt(clamp (int64 x - int64 y)))
        | "*|" -> Some(CVInt(clamp (int64 x * int64 y)))
        | _ -> None

    /// A local option/result whose tag and payload live in Wasm locals instead
    /// of a temporary heap record. Only primitive payloads are scalarized.
    type private ScalarizedValue =
        { TagLocal: WasmLocal
          ValueLocal: WasmLocal
          ErrorLocal: WasmLocal option
          SuccessType: Ty
          ErrorType: Ty option }

    type private ScalarizedSlice =
        { SourceLocal: WasmLocal
          DataLocal: WasmLocal
          LengthLocal: WasmLocal
          GenerationLocal: WasmLocal
          ElementType: Ty
          CheckGeneration: bool }

    /// Primitive fields of a local record whose allocation was removed.
    type private ScalarizedRecord = { Fields: Map<string, WasmLocal * Ty> }

    /// A scalarized optional-chain result: tag and payload live in Wasm locals
    /// until a consumer transfers them into its own result or materializes the
    /// final option value.
    type private OptionalChainValue =
        {
            TagLocal: WasmLocal
            ValueLocal: WasmLocal
            PayloadType: Ty
            /// True when `ValueLocal` owns a managed payload reference for the
            /// `some` path and must transfer or release it.
            ValueOwned: bool
            SetupCode: WasmInstruction list
        }

    type private DaoResolvedEntry =
        { Aspect: DaoAspect
          OperationFilter: Set<DaoOperation> option
          Conditions: Expr list }

    type private DaoParameterBinding = { Entries: DaoResolvedEntry list }

    type private DaoProceedContext =
        { ResultType: Ty
          Code: WasmInstruction list
          ResultLocal: WasmLocal option
          FlagLocal: WasmLocal option }

    type private LoopTarget =
        { Label: string option
          BreakDepth: int
          ContinueDepth: int option
          CleanupDepth: int
          DeferDepth: int
          BlockResult: (WasmLocal * WasmLocal * Ty option ref) option }

    type private InlineReturnTarget =
        { ResultLocal: WasmLocal
          FlagLocal: WasmLocal
          ReturnType: Ty
          BaseBlockDepth: int }

    /// Cyrillic identifiers are rejected in variable and parameter names.
    let private containsCyrillic (name: string) =
        let isCyrillic (rune: Rune) =
            let value = rune.Value

            (value >= 0x0400 && value <= 0x052F)
            || (value >= 0x1C80 && value <= 0x1C8F)
            || (value >= 0x2DE0 && value <= 0x2DFF)
            || (value >= 0xA640 && value <= 0xA69F)
            || (value >= 0x1E030 && value <= 0x1E08F)

        let mutable found = false

        for rune in name.EnumerateRunes() do
            if isCyrillic rune then
                found <- true

        found

    let private i32 value = Constant(WasmConstant.I32 value)

    // Source reference/handle values are i32; float values are IEEE f32.
    let rec private storageType (ty: Ty) =
        match ty with
        | Ty.Float -> ValType.F32
        | Ty.Unit(_, baseType, _) -> storageType baseType
        | _ -> ValType.I32

    let private zeroValue (ty: Ty) =
        match storageType ty with
        | ValType.F32 -> [ Constant(WasmConstant.F32 0.0f) ]
        | ValType.I32 -> [ i32 0 ]

    let private format = Ty.format
    let private compatible = Ty.compatible
    let private runtimeReference = "__runtime"

    let private ignoreCaseEquals (left: string) (right: string) =
        System.String.Equals(left, right, System.StringComparison.OrdinalIgnoreCase)

    let private isOptionalChainExpr (expr: Expr) =
        match expr.Kind with
        | OptionalMember _
        | OptionalColonCall _ -> true
        | _ -> false

    /// Finds a package signature by exact name, falling back to a case-insensitive
    /// match for embedded built-in packages. User package declarations stay exact.
    let private findSignature (signatures: Map<string * string, 'a>) reference name =
        match Map.tryFind (reference, name) signatures with
        | Some value -> Some value
        | None when WasmPackages.isBuiltin reference ->
            signatures
            |> Map.toSeq
            |> Seq.tryPick (fun ((candidateReference, candidateName), value) ->
                if candidateReference = reference && ignoreCaseEquals candidateName name then
                    Some value
                else
                    None)
        | None -> None

    /// Returns the declared spelling of a name. Only embedded built-in packages
    /// accept case-insensitive matches; user packages and all other identifiers
    /// remain case-sensitive.
    let private canonicalName reference (candidates: string seq) name =
        let candidates = Seq.toList candidates

        if List.contains name candidates then
            Some name
        elif WasmPackages.isBuiltin reference then
            candidates |> List.tryFind (fun candidate -> ignoreCaseEquals candidate name)
        else
            None

    type private ImportSelection =
        | AllNames
        | SelectedNames of Set<string>

    type private ImportScope = Map<string, ImportSelection>

    let private importHasName (imports: ImportScope) reference name =
        match Map.tryFind reference imports with
        | Some AllNames -> true
        | Some(SelectedNames names) ->
            Set.contains name names
            || (match Generics.genericBaseName name with
                | Some baseName -> Set.contains baseName names
                | None -> false)
            || (WasmPackages.isBuiltin reference
                && names |> Set.exists (fun candidate -> ignoreCaseEquals candidate name))
        | None -> false

    let private addImportName (imports: ImportScope) reference name =
        match Map.tryFind reference imports with
        | Some AllNames -> imports
        | Some(SelectedNames names) -> Map.add reference (SelectedNames(Set.add name names)) imports
        | None -> Map.add reference (SelectedNames(Set.singleton name)) imports

    let private machineSignature (parameters: Ty list) (result: Ty) : FuncSig =
        { Parameters = parameters |> List.map storageType
          Results = if result = Ty.Void then [] else [ storageType result ] }

    let private compoundNumericOp (uncheckedArithmetic: bool) (operator: string) =
        match operator with
        | "+" ->
            Some(
                if uncheckedArithmetic then
                    NumericOp.Add
                else
                    NumericOp.CheckedAdd
            )
        | "-" ->
            Some(
                if uncheckedArithmetic then
                    NumericOp.Subtract
                else
                    NumericOp.CheckedSubtract
            )
        | "*" ->
            Some(
                if uncheckedArithmetic then
                    NumericOp.Multiply
                else
                    NumericOp.CheckedMultiply
            )
        | "+%" -> Some NumericOp.Add
        | "-%" -> Some NumericOp.Subtract
        | "*%" -> Some NumericOp.Multiply
        | "+|" -> Some NumericOp.SaturatingAddSigned
        | "-|" -> Some NumericOp.SaturatingSubtractSigned
        | "*|" -> Some NumericOp.SaturatingMultiplySigned
        | "/" -> Some NumericOp.Divide
        | "%" -> Some NumericOp.Remainder
        | "&" -> Some NumericOp.BitwiseAnd
        | "|" -> Some NumericOp.BitwiseOr
        | "^" -> Some NumericOp.BitwiseXor
        | "<<" -> Some NumericOp.ShiftLeft
        | ">>" -> Some NumericOp.ShiftRight
        | ">>>" -> Some NumericOp.UnsignedShiftRight
        | _ -> None

    let private ownershipMode (syntax: CompilationUnit) =
        syntax.Members
        |> List.tryPick (function
            | OwnershipDirective(mode, _) -> Some mode
            | _ -> None)
        |> Option.defaultValue ManualOwnership

    let private uncheckedArithmetic (syntax: CompilationUnit) =
        syntax.Members
        |> List.exists (function
            | UncheckedArithmeticDirective _ -> true
            | _ -> false)

    let private hasUncheckedArithmeticDirective syntax = uncheckedArithmetic syntax

    let private uncheckedTables (syntax: CompilationUnit) =
        syntax.Members
        |> List.exists (function
            | UncheckedTablesDirective _ -> true
            | _ -> false)

    let private hasUncheckedTablesDirective syntax = uncheckedTables syntax

    let private importDefaultAlias (package: WasmPackage) =
        match package.Module with
        | Some moduleInfo -> moduleInfo.DefaultAlias
        | None -> package.Name

    let private defaultOwnershipAlias (syntax: CompilationUnit) =
        match ownershipMode syntax with
        | AutomaticOwnership -> "aom"
        | ManualOwnership -> "mom"

    let private defaultOwnershipReference packages (syntax: CompilationUnit) =
        let preferred = defaultOwnershipAlias syntax

        if Map.containsKey preferred packages then
            Some preferred
        else
            None

    let private typeBindings packages (syntax: CompilationUnit) =
        let aliases =
            syntax.Members
            |> List.choose (function
                | UsingPackage(reference, alias, _)
                | UsingModule(reference, alias, _) ->
                    Map.tryFind reference packages
                    |> Option.map (fun (p: WasmPackage) -> defaultArg alias (importDefaultAlias p), reference)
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

        let alias = defaultOwnershipAlias syntax

        if Map.containsKey alias aliases then
            aliases, imports
        else
            match defaultOwnershipReference packages syntax with
            | Some reference -> Map.add alias reference aliases, Map.add reference AllNames imports
            | None -> aliases, imports

    let rec private resolveType
        (packages: Map<string, WasmPackage>)
        (syntax: CompilationUnit)
        (owner: string option)
        pos
        typeRef
        : Ty =
        let unitDeclarations =
            syntax.Members
            |> List.choose (function
                | Unit unit -> Some unit
                | _ -> None)
            |> fun localUnits ->
                localUnits
                @ (packages
                   |> Map.toList
                   |> List.collect (fun (_, package) -> package.Units |> Map.toList |> List.map snd))

        let rec resolveUnit (visiting: Set<string>) (unitExpr: UnitExpr) =
            let combine multiply left right =
                let leftBase, leftDims =
                    match left with
                    | Ty.Unit(_, b, d) -> b, d
                    | _ -> Ty.Float, Map.empty

                let rightBase, rightDims =
                    match right with
                    | Ty.Unit(_, b, d) -> b, d
                    | _ -> Ty.Float, Map.empty

                let dims =
                    if multiply then
                        (leftDims, rightDims)
                        ||> Map.fold (fun state key value ->
                            Map.add key ((defaultArg (Map.tryFind key state) 0) + value) state)
                    else
                        (leftDims, rightDims)
                        ||> Map.fold (fun state key value ->
                            Map.add key ((defaultArg (Map.tryFind key state) 0) - value) state)

                let normalized = dims |> Map.filter (fun _ value -> value <> 0)

                if normalized.IsEmpty then
                    leftBase
                else
                    let name =
                        unitDeclarations
                        |> List.tryFind (fun unit ->
                            if visiting.Contains unit.Name then
                                false
                            else
                                match resolveUnit (Set.add unit.Name visiting) unit.Definition with
                                | Ty.Unit(_, baseType, dimensions) -> baseType = leftBase && dimensions = normalized
                                | _ -> false)
                        |> Option.map (fun unit -> unit.Name)
                        |> Option.defaultValue ""

                    Ty.Unit(name, leftBase, normalized)

            match unitExpr with
            | UnitBase "int" -> Ty.Int
            | UnitBase "uint"
            | UnitBase "u32" -> Ty.UInt
            | UnitBase "float" -> Ty.Float
            | UnitBase name -> abort "E102" ("Unknown unit base type: " + name) pos
            | UnitReference name ->
                match unitDeclarations |> List.tryFind (fun unit -> unit.Name = name) with
                | None -> abort "E102" ("Unknown unit: " + name) pos
                | Some unit ->
                    if visiting.Contains name then
                        abort "E028" ("Cyclic unit declaration: " + name) unit.Span.Start
                    else
                        match resolveUnit (Set.add name visiting) unit.Definition with
                        | Ty.Unit(_, baseType, dimensions) -> Ty.Unit(name, baseType, dimensions)
                        | primitive -> Ty.Unit(name, primitive, Map.ofList [ name, 1 ])
            | UnitMultiply(left, right) -> combine true (resolveUnit visiting left) (resolveUnit visiting right)
            | UnitDivide(left, right) -> combine false (resolveUnit visiting left) (resolveUnit visiting right)

        let aliases, imports = typeBindings packages syntax

        let tryNative reference name : Ty option =
            let p = packages.[reference]

            match canonicalName reference (Map.keys p.Types) name with
            | Some typeName -> Some(Ty.Native(p.Name, typeName))
            | None ->
                canonicalName reference (Map.keys p.Enums) name
                |> Option.map (fun enumName -> Ty.Enum(p.Name, enumName))

        let native reference name =
            tryNative reference name
            |> Option.defaultWith (fun () -> abort "E102" ("Unknown package type: " + name) pos)

        let tryPackageRecord reference name =
            let p = packages.[reference]

            match canonicalName reference (Map.keys p.Records) name with
            | Some recordName -> Some(Ty.Record recordName)
            | None ->
                canonicalName reference (Map.keys p.Errors) name
                |> Option.map (fun errorName -> Ty.Record(ErrorEncoding.layoutName errorName))

        match typeRef with
        | TableType element ->
            let t = resolveType packages syntax owner pos element

            if t = Ty.Void then
                abort "E104" "table<void> is invalid" pos

            Ty.Table t
        | MapType(keyType, valueType) ->
            let key = resolveType packages syntax owner pos keyType
            let value = resolveType packages syntax owner pos valueType

            match key with
            | Ty.Int
            | Ty.UInt
            | Ty.String
            | Ty.Bool
            | Ty.Enum _
            | Ty.UserEnum _ -> ()
            | _ -> abort "E105" "map key type must be int, uint, string, bool, or enum" pos

            if value = Ty.Void then
                abort "E104" "map value cannot be void" pos

            Ty.Map(key, value)
        | SetType element ->
            let t = resolveType packages syntax owner pos element

            match t with
            | Ty.Int
            | Ty.UInt
            | Ty.String
            | Ty.Bool
            | Ty.Enum _
            | Ty.UserEnum _ -> ()
            | _ -> abort "E105" "set element type must be int, uint, string, bool, or enum" pos

            Ty.Set t
        | OptionType element ->
            let t = resolveType packages syntax owner pos element

            if t = Ty.Void then
                abort "E104" "option<void> is invalid" pos

            Ty.Option t
        | SliceType element ->
            let t = resolveType packages syntax owner pos element

            if t = Ty.Void then
                abort "E104" "slice<void> is invalid" pos

            Ty.Slice t
        | ResultType(okType, errorType) ->
            let ok = resolveType packages syntax owner pos okType
            let error = resolveType packages syntax owner pos errorType

            if error = Ty.Void then
                abort "E104" "result error cannot be void" pos

            Ty.Result(ok, error)
        | NamedType [ t ] when List.contains t [ "int"; "uint"; "u32"; "bool"; "float"; "string"; "void" ] ->
            match t with
            | "int" -> Ty.Int
            | "uint"
            | "u32" -> Ty.UInt
            | "bool" -> Ty.Bool
            | "float" -> Ty.Float
            | "string" -> Ty.String
            | _ -> Ty.Void
        | NamedType [ name ] when
            owner.IsNone
            && (syntax.Members
                |> List.exists (function
                    | Enum e -> e.Name = name
                    | _ -> false))
            ->
            Ty.UserEnum name
        | NamedType [ name ] when unitDeclarations |> List.exists (fun unit -> unit.Name = name) ->
            let unit = unitDeclarations |> List.find (fun unit -> unit.Name = name)

            match resolveUnit (Set.singleton name) unit.Definition with
            | Ty.Unit(_, baseType, dimensions) -> Ty.Unit(name, baseType, dimensions)
            | primitive -> Ty.Unit(name, primitive, Map.ofList [ name, 1 ])
        | NamedType [ name ] when
            syntax.Members
            |> List.exists (function
                | TopLevel.ErrorDeclaration e -> e.Name = name
                | _ -> false)
            || packages
               |> Map.toList
               |> List.exists (fun (_, package) -> Map.containsKey name package.Errors)
            ->
            Ty.Record(ErrorEncoding.layoutName name)
        | NamedType [ name ] when
            syntax.Members
            |> List.exists (function
                | Variant v -> v.Name = name
                | _ -> false)
            || packages
               |> Map.toList
               |> List.exists (fun (_, package) -> Map.containsKey name package.Variants)
            ->
            Ty.Record(VariantEncoding.layoutName name)
        | NamedType [ name ] when
            syntax.Members
            |> List.exists (function
                | Record r -> r.Name = name
                | _ -> false)
            ->
            Ty.Record name
        | NamedType [ name ] ->
            match owner with
            | Some reference ->
                match tryPackageRecord reference name with
                | Some recordType -> recordType
                | None ->
                    let importedReferences =
                        imports
                        |> Map.toList
                        |> List.choose (fun (reference, _) ->
                            if importHasName imports reference name then
                                Some reference
                            else
                                None)

                    let recordCandidates =
                        importedReferences
                        |> List.choose (fun r -> tryPackageRecord r name |> Option.map (fun t -> r, t))

                    match recordCandidates with
                    | [ _, recordType ] -> recordType
                    | _ :: _ -> abort "E103" ("Ambiguous type: " + name) pos
                    | [] ->
                        match tryNative reference name with
                        | Some nativeType -> nativeType
                        | None ->
                            let candidates =
                                importedReferences |> List.filter (fun r -> (tryNative r name).IsSome)

                            match candidates with
                            | [ r ] -> native r name
                            | [] -> abort "E102" ("Unknown type: " + name) pos
                            | _ -> abort "E103" ("Ambiguous type: " + name) pos
            | None ->
                let importedReferences =
                    imports
                    |> Map.toList
                    |> List.choose (fun (reference, _) ->
                        if importHasName imports reference name then
                            Some reference
                        else
                            None)

                let recordCandidates =
                    importedReferences
                    |> List.choose (fun r -> tryPackageRecord r name |> Option.map (fun t -> r, t))

                match recordCandidates with
                | [ _, recordType ] -> recordType
                | _ :: _ -> abort "E103" ("Ambiguous type: " + name) pos
                | [] ->
                    let candidates =
                        importedReferences |> List.filter (fun r -> (tryNative r name).IsSome)

                    match candidates with
                    | [ reference ] -> native reference name
                    | [] -> abort "E102" ("Unknown type: " + name) pos
                    | _ -> abort "E103" ("Ambiguous type: " + name) pos
        | NamedType [ alias; name ] ->
            let reference =
                Map.tryFind alias aliases
                |> Option.orElseWith (fun () ->
                    if owner.IsSome then
                        packages
                        |> Map.toList
                        |> List.tryPick (fun (r, p) -> if p.Name = alias then Some r else None)
                    else
                        None)

            match reference with
            | Some r when not (importHasName imports r name) ->
                abort "E102" ("Type is not imported from package '" + alias + "': " + name) pos
            | Some r ->
                match tryPackageRecord r name with
                | Some recordType -> recordType
                | None -> native r name
            | None -> abort "E101" ("Unknown package alias: " + alias) pos
        | _ -> abort "E102" "Invalid type reference" pos

    let private nativeInfo (packages: Map<string, WasmPackage>) (typ: Ty) pos =
        match typ with
        | Ty.Native(packageName, name) ->
            packages
            |> Map.toList
            |> List.tryPick (fun (reference, package) ->
                if package.Name = packageName then
                    canonicalName reference (Map.keys package.Types) name
                    |> Option.map (fun typeName -> reference, typeName, package.Types.[typeName])
                else
                    None)
            |> Option.defaultWith (fun () -> abort "E106" "Receiver is not a native object" pos)
        | _ -> abort "E106" "Receiver is not a native object" pos

    /// Resolves `using`/`from` declarations once per compilation unit; every
    /// function in the unit shares the resulting bindings.
    let private resolveBindings (packages: Map<string, WasmPackage>) (syntax: CompilationUnit) =
        syntax.Members
        |> List.fold
            (fun state memberSyntax ->
                Result.bind
                    (fun (aliases, imported: ImportScope) ->
                        match memberSyntax with
                        | UsingPackage(reference, alias, span)
                        | UsingModule(reference, alias, span) ->
                            match Map.tryFind reference packages with
                            | None -> failure "E101" ("Package source not supplied: " + reference) span.Start
                            | Some package ->
                                let name = defaultArg alias (importDefaultAlias package)

                                if Map.containsKey name aliases then
                                    failure "E112" "Duplicate package binding" span.Start
                                else
                                    Ok(Map.add name reference aliases, imported)
                        | ImportAll(name, span) ->
                            if Map.containsKey name aliases then
                                Ok(aliases, Map.add aliases.[name] AllNames imported)
                            else
                                failure
                                    "E101"
                                    "Add the system package before importing it; use its declared alias"
                                    span.Start
                        | ImportNames(name, names, span) ->
                            if Map.containsKey name aliases then
                                let reference = aliases.[name]

                                let updated =
                                    names
                                    |> List.fold
                                        (fun state (importedName, _) -> addImportName state reference importedName)
                                        imported

                                Ok(aliases, updated)
                            else
                                failure
                                    "E101"
                                    "Add the package before importing names from it; use its declared alias"
                                    span.Start
                        | Function _ -> Ok(aliases, imported)
                        | Record _ -> Ok(aliases, imported)
                        | ErrorDeclaration _ -> Ok(aliases, imported)
                        | Enum _ -> Ok(aliases, imported)
                        | Variant _ -> Ok(aliases, imported)
                        | Unit _ -> Ok(aliases, imported)
                        | Aspect _ -> Ok(aliases, imported)
                        | OwnershipDirective _ -> Ok(aliases, imported)
                        | UncheckedArithmeticDirective _ -> Ok(aliases, imported)
                        | UncheckedTablesDirective _ -> Ok(aliases, imported)
                        | State _ -> Ok(aliases, imported)
                        | Statement { Kind = StatementKind.Constant _ } -> Ok(aliases, imported)
                        | Statement s -> failure "E200" "Executable statements must be inside fn main()" s.Span.Start)
                    state)
            (Ok(Map.empty, (Map.empty: ImportScope)))
        |> Result.map (fun (aliases, imported) ->
            let alias = defaultOwnershipAlias syntax

            if Map.containsKey alias aliases then
                aliases, imported
            else
                match defaultOwnershipReference packages syntax with
                | Some reference -> Map.add alias reference aliases, Map.add reference AllNames imported
                | None -> aliases, imported)

    let private globalConstType cv =
        match cv with
        | CVInt _ -> Ty.Int
        | CVUInt _ -> Ty.UInt
        | CVBool _ -> Ty.Bool
        | CVFloat _ -> Ty.Float
        | CVString _ -> Ty.String

    type private StateGlobalInfo = { Global: WasmGlobal; Ty: Ty }

    let rec private evalGlobalConstAt
        unchecked
        (lookup: string -> ConstValue option)
        depth
        (expr: Expr)
        : ConstValue option =
        if depth > 32 then
            None
        else
            match expr.Kind with
            | Integer n -> Some(CVInt n)
            | UnsignedInteger n -> Some(CVUInt n)
            | Boolean b -> Some(CVBool b)
            | Float f -> Some(CVFloat f)
            | Text s -> Some(CVString s)
            | Name n -> lookup n
            | Unary("-", operand) ->
                evalGlobalConstAt unchecked lookup (depth + 1) operand
                |> Option.bind (function
                    | CVInt n when n <> System.Int32.MinValue -> Some(CVInt(-n))
                    | CVUInt n when unchecked -> Some(CVUInt(0u - n))
                    | CVUInt n when n = 0u -> Some(CVUInt 0u)
                    | CVFloat f -> Some(CVFloat(-f))
                    | _ -> None)
            | Unary("!", operand) ->
                evalGlobalConstAt unchecked lookup (depth + 1) operand
                |> Option.bind (function
                    | CVBool b -> Some(CVBool(not b))
                    | _ -> None)
            | Unary("~", operand) ->
                evalGlobalConstAt unchecked lookup (depth + 1) operand
                |> Option.bind (function
                    | CVInt n -> Some(CVInt(~~~n))
                    | CVUInt n -> Some(CVUInt(~~~n))
                    | _ -> None)
            | Call({ Kind = Name name }, [ argument ]) when ignoreCaseEquals name "uint" || ignoreCaseEquals name "u32" ->
                evalGlobalConstAt unchecked lookup (depth + 1) argument
                |> Option.bind (function
                    | CVInt n -> Some(CVUInt(uint32 n))
                    | CVUInt n -> Some(CVUInt n)
                    | _ -> None)
            | Call({ Kind = Name name }, [ argument ]) when ignoreCaseEquals name "int" ->
                evalGlobalConstAt unchecked lookup (depth + 1) argument
                |> Option.bind (function
                    | CVInt n -> Some(CVInt n)
                    | CVUInt n -> Some(CVInt(int n))
                    | _ -> None)
            | Binary(op, left, right) ->
                match
                    evalGlobalConstAt unchecked lookup (depth + 1) left,
                    evalGlobalConstAt unchecked lookup (depth + 1) right
                with
                | Some a, Some b -> evalGlobalConstBinary unchecked op a b
                | _ -> None
            | _ -> None

    and private evalGlobalConstBinary unchecked op a b =
        let checkedInt (result: int64) =
            if result > int64 System.Int32.MaxValue || result < int64 System.Int32.MinValue then
                None
            else
                Some(CVInt(int result))

        match tryUnsignedPair a b with
        | Some(x, y) -> evalUnsignedBinary unchecked op x y
        | None ->
            match a, b with
            | CVInt x, CVInt y ->
                match op with
                | "+" -> checkedInt (int64 x + int64 y)
                | "-" -> checkedInt (int64 x - int64 y)
                | "*" -> checkedInt (int64 x * int64 y)
                | "+%"
                | "-%"
                | "*%" -> wrappingIntBinary op x y
                | "+|"
                | "-|"
                | "*|" -> saturatingIntBinary op x y
                | "/" ->
                    if y = 0 || (x = System.Int32.MinValue && y = -1) then
                        None
                    else
                        Some(CVInt(x / y))
                | "%" -> if y = 0 then None else Some(CVInt(x % y))
                | "&" -> Some(CVInt(x &&& y))
                | "|" -> Some(CVInt(x ||| y))
                | "^" -> Some(CVInt(x ^^^ y))
                | "<<" -> if y >= 0 && y <= 31 then Some(CVInt(x <<< y)) else None
                | ">>" -> if y >= 0 && y <= 31 then Some(CVInt(x >>> y)) else None
                | ">>>" ->
                    if y >= 0 && y <= 31 then
                        Some(CVInt(int (uint32 x >>> y)))
                    else
                        None
                | "==" -> Some(CVBool(x = y))
                | "!=" -> Some(CVBool(x <> y))
                | "<" -> Some(CVBool(x < y))
                | ">" -> Some(CVBool(x > y))
                | "<=" -> Some(CVBool(x <= y))
                | ">=" -> Some(CVBool(x >= y))
                | _ -> None
            | CVFloat x, CVFloat y ->
                match op with
                | "+" -> Some(CVFloat(x + y))
                | "-" -> Some(CVFloat(x - y))
                | "*" -> Some(CVFloat(x * y))
                | "/" -> Some(CVFloat(x / y))
                | "==" -> Some(CVBool(x = y))
                | "!=" -> Some(CVBool(x <> y))
                | "<" -> Some(CVBool(x < y))
                | ">" -> Some(CVBool(x > y))
                | "<=" -> Some(CVBool(x <= y))
                | ">=" -> Some(CVBool(x >= y))
                | _ -> None
            | CVBool x, CVBool y ->
                match op with
                | "&&" -> Some(CVBool(x && y))
                | "||" -> Some(CVBool(x || y))
                | "==" -> Some(CVBool(x = y))
                | "!=" -> Some(CVBool(x <> y))
                | _ -> None
            | CVString x, CVString y ->
                match op with
                | "+" -> Some(CVString(x + y))
                | "==" -> Some(CVBool(x = y))
                | "!=" -> Some(CVBool(x <> y))
                | _ -> None
            | _ -> None

    let private resolveGlobalConstants (packages: Map<string, WasmPackage>) (syntax: CompilationUnit) =
        let declarations =
            syntax.Members
            |> List.choose (function
                | Statement({ Kind = StatementKind.Constant(name, typeRef, initial)
                              Span = span }) -> Some(name, typeRef, initial, span)
                | _ -> None)

        let diagnostics = ResizeArray<Diagnostic>()

        let otherTopLevelNames =
            syntax.Members
            |> List.choose (function
                | Function f -> Some f.Name
                | Record r -> Some r.Name
                | Enum e -> Some e.Name
                | State stateDecl -> Some stateDecl.Name
                | _ -> None)
            |> Set.ofList

        declarations
        |> List.groupBy (fun (name, _, _, _) -> name)
        |> List.iter (fun (name, items) ->
            if items.Length > 1 then
                let _, _, _, span = items.[1]
                diagnostics.Add(diagnostic "E112" ("Duplicate constant: " + name) span.Start))

        declarations
        |> List.iter (fun (name, _, _, span) ->
            if containsCyrillic name then
                diagnostics.Add(
                    diagnostic "E213" ("Cyrillic characters are not allowed in constant names: " + name) span.Start
                )

            if otherTopLevelNames.Contains name then
                diagnostics.Add(diagnostic "E112" ("Duplicate top-level name: " + name) span.Start))

        if diagnostics.Count > 0 then
            Error(List.ofSeq diagnostics)
        else
            let typed =
                declarations
                |> List.choose (fun (name, typeRef, initial, span) ->
                    try
                        let t = resolveType packages syntax None span.Start typeRef

                        if t = Ty.Void then
                            diagnostics.Add(diagnostic "E104" "A constant cannot have type void" span.Start)
                            None
                        elif t <> Ty.Int && t <> Ty.UInt && t <> Ty.Float && t <> Ty.Bool && t <> Ty.String then
                            diagnostics.Add(
                                diagnostic
                                    "E105"
                                    "Global constants support only int, uint, float, bool, and string types"
                                    span.Start
                            )

                            None
                        else
                            Some(name, t, initial, span)
                    with CompilationErrors errors ->
                        diagnostics.AddRange errors
                        None)

            if diagnostics.Count > 0 then
                Error(List.ofSeq diagnostics)
            else
                let mutable resolved = Map.empty<string, ConstValue>
                let mutable pending = typed
                let mutable progressed = true
                let mutable rounds = 0

                while progressed && not pending.IsEmpty && rounds <= typed.Length do
                    progressed <- false
                    let remaining = ResizeArray()

                    for name, t, initial, span in pending do
                        match
                            evalGlobalConstAt (uncheckedArithmetic syntax) (fun n -> Map.tryFind n resolved) 0 initial
                        with
                        | Some cv ->
                            if not (compatible t (globalConstType cv)) then
                                diagnostics.Add(
                                    diagnostic
                                        "E105"
                                        ("Expected " + format t + ", got " + format (globalConstType cv))
                                        span.Start
                                )
                            else
                                resolved <- Map.add name cv resolved
                                progressed <- true
                        | None -> remaining.Add(name, t, initial, span)

                    pending <- List.ofSeq remaining
                    rounds <- rounds + 1

                for name, _, _, span in pending do
                    diagnostics.Add(
                        diagnostic
                            "E105"
                            ("Global const '" + name + "' initializer is not a compile-time constant")
                            span.Start
                    )

                if diagnostics.Count > 0 then
                    Error(List.ofSeq diagnostics)
                else
                    Ok resolved

    let private resolveStateGlobals
        (packages: Map<string, WasmPackage>)
        (syntax: CompilationUnit)
        (globalConsts: Map<string, ConstValue>)
        (nextGlobalIndex: int ref)
        (globals: ResizeArray<WasmGlobal>)
        : Result<Map<string, StateGlobalInfo>, Diagnostic list> =
        let declarations =
            syntax.Members
            |> List.choose (function
                | State stateDecl -> Some stateDecl
                | _ -> None)

        let diagnostics = ResizeArray<Diagnostic>()

        let otherTopLevelNames =
            syntax.Members
            |> List.choose (function
                | Function f -> Some f.Name
                | Record r -> Some r.Name
                | ErrorDeclaration e -> Some e.Name
                | Enum e -> Some e.Name
                | Variant v -> Some v.Name
                | Unit u -> Some u.Name
                | Statement { Kind = StatementKind.Constant(name, _, _) } -> Some name
                | _ -> None)
            |> Set.ofList

        for name, group in declarations |> List.groupBy (fun stateDecl -> stateDecl.Name) do
            if group.Length > 1 then
                diagnostics.Add(diagnostic "E112" ("Duplicate module state: " + name) group.[1].Span.Start)

        for stateDecl in declarations do
            if containsCyrillic stateDecl.Name then
                diagnostics.Add(
                    diagnostic
                        "E213"
                        ("Cyrillic characters are not allowed in module state names: " + stateDecl.Name)
                        stateDecl.Span.Start
                )

            if otherTopLevelNames.Contains stateDecl.Name then
                diagnostics.Add(diagnostic "E112" ("Duplicate top-level name: " + stateDecl.Name) stateDecl.Span.Start)

        if diagnostics.Count > 0 then
            Error(List.ofSeq diagnostics)
        else
            let typed = ResizeArray<string * Ty * ConstValue * SourceSpan>()

            for stateDecl in declarations do
                try
                    let stateType = resolveType packages syntax None stateDecl.Span.Start stateDecl.Type

                    let supported =
                        match stateType with
                        | Ty.Int
                        | Ty.UInt
                        | Ty.Bool
                        | Ty.Float -> true
                        | _ -> false

                    if not supported then
                        diagnostics.Add(
                            diagnostic
                                "E105"
                                "Module state supports only int, uint, bool, and float types"
                                stateDecl.Span.Start
                        )
                    else
                        match
                            evalGlobalConstAt
                                (uncheckedArithmetic syntax)
                                (fun name -> Map.tryFind name globalConsts)
                                0
                                stateDecl.Initial
                        with
                        | None ->
                            diagnostics.Add(
                                diagnostic
                                    "E105"
                                    "Module state initializer is not a compile-time constant"
                                    stateDecl.Span.Start
                            )
                        | Some constant ->
                            if not (compatible stateType (globalConstType constant)) then
                                diagnostics.Add(
                                    diagnostic
                                        "E105"
                                        ("Expected " + format stateType + ", got " + format (globalConstType constant))
                                        stateDecl.Span.Start
                                )
                            else
                                typed.Add(stateDecl.Name, stateType, constant, stateDecl.Span)
                with CompilationErrors errors ->
                    diagnostics.AddRange errors

            if diagnostics.Count > 0 then
                Error(List.ofSeq diagnostics)
            else
                let resolved = ResizeArray<string * StateGlobalInfo>()

                for name, stateType, constant, _ in typed do
                    let storageType, initial =
                        match constant with
                        | CVInt n -> ValType.I32, WasmConstant.I32 n
                        | CVUInt n -> ValType.I32, WasmConstant.I32(int n)
                        | CVBool b -> ValType.I32, WasmConstant.I32(if b then 1 else 0)
                        | CVFloat f -> ValType.F32, WasmConstant.F32 f
                        | CVString _ -> failwith "Module state validation admitted a string"

                    let index = nextGlobalIndex.Value
                    nextGlobalIndex.Value <- index + 1

                    let stateGlobal =
                        { Index = index
                          Name = "ystate" + string index
                          Type = storageType
                          Initial = initial }

                    globals.Add stateGlobal
                    resolved.Add(name, { Global = stateGlobal; Ty = stateType })

                Ok(resolved |> Seq.map (fun (name, info) -> name, info) |> Map.ofSeq)

    /// Validates record declarations: unique names/fields, no Cyrillic.
    let private validateRecords (syntax: CompilationUnit) : Result<unit, Diagnostic list> =
        let records =
            syntax.Members
            |> List.choose (function
                | Record r -> Some r
                | _ -> None)

        let errors =
            [ for name, group in records |> List.groupBy (fun r -> r.Name) do
                  if group.Length > 1 then
                      yield diagnostic "E112" ("Duplicate record: " + name) group.[1].Span.Start
              for errorDecl in
                  syntax.Members
                  |> List.choose (function
                      | TopLevel.ErrorDeclaration e -> Some e
                      | _ -> None) do
                  if containsCyrillic errorDecl.Name then
                      yield
                          diagnostic
                              "E213"
                              ("Cyrillic characters are not allowed in error names: " + errorDecl.Name)
                              errorDecl.Span.Start

                  for fieldName, _ in errorDecl.Fields do
                      if containsCyrillic fieldName then
                          yield
                              diagnostic
                                  "E213"
                                  ("Cyrillic characters are not allowed in error field names: " + fieldName)
                                  errorDecl.Span.Start

                  for fieldName, group in errorDecl.Fields |> List.groupBy fst do
                      if group.Length > 1 then
                          yield diagnostic "E026" ("Duplicate error field: " + fieldName) errorDecl.Span.Start
              for name, group in
                  syntax.Members
                  |> List.choose (function
                      | TopLevel.ErrorDeclaration e -> Some e
                      | _ -> None)
                  |> List.groupBy (fun e -> e.Name) do
                  if group.Length > 1 then
                      yield diagnostic "E112" ("Duplicate error: " + name) group.[1].Span.Start
              for r in records do
                  if containsCyrillic r.Name then
                      yield
                          diagnostic
                              "E213"
                              ("Cyrillic characters are not allowed in record names: " + r.Name)
                              r.Span.Start

                  for fieldName, _ in r.Fields do
                      if containsCyrillic fieldName then
                          yield
                              diagnostic
                                  "E213"
                                  ("Cyrillic characters are not allowed in record field names: " + fieldName)
                                  r.Span.Start

                  for fieldName, group in r.Fields |> List.groupBy fst do
                      if group.Length > 1 then
                          yield diagnostic "E026" ("Duplicate record field: " + fieldName) r.Span.Start
              for variant in
                  syntax.Members
                  |> List.choose (function
                      | Variant v -> Some v
                      | _ -> None) do
                  for caseName, group in variant.Cases |> List.groupBy (fun c -> c.Name) do
                      if group.Length > 1 then
                          yield diagnostic "E025" ("Duplicate variant case: " + caseName) group.[1].Span.Start

                  for case in variant.Cases do
                      for fieldName, group in case.Fields |> List.groupBy fst do
                          if group.Length > 1 then
                              yield diagnostic "E026" ("Duplicate variant field: " + fieldName) case.Span.Start ]

        if errors.IsEmpty then Ok() else Error errors

    let private validateEnums (syntax: CompilationUnit) : Result<unit, Diagnostic list> =
        let enums =
            syntax.Members
            |> List.choose (function
                | Enum e -> Some e
                | _ -> None)

        let errors =
            [ for name, group in enums |> List.groupBy (fun e -> e.Name) do
                  if group.Length > 1 then
                      yield diagnostic "E112" ("Duplicate enum: " + name) group.[1].Span.Start
              for e in enums do
                  if containsCyrillic e.Name then
                      yield
                          diagnostic
                              "E213"
                              ("Cyrillic characters are not allowed in enum names: " + e.Name)
                              e.Span.Start

                  if e.Cases.IsEmpty then
                      yield diagnostic "E105" ("Enum must have at least one case: " + e.Name) e.Span.Start

                  for caseName, group in e.Cases |> List.groupBy id do
                      if group.Length > 1 then
                          yield diagnostic "E025" ("Duplicate enum case: " + caseName + " in " + e.Name) e.Span.Start

                  for caseName in e.Cases do
                      if containsCyrillic caseName then
                          yield
                              diagnostic
                                  "E213"
                                  ("Cyrillic characters are not allowed in enum case names: " + caseName)
                                  e.Span.Start ]

        let units =
            syntax.Members
            |> List.choose (function
                | Unit unit -> Some unit
                | _ -> None)

        let rec references (visiting: Set<string>) (unitExpr: UnitExpr) =
            match unitExpr with
            | UnitBase _ -> false
            | UnitReference name -> visiting.Contains name
            | UnitMultiply(left, right)
            | UnitDivide(left, right) -> references visiting left || references visiting right

        let unitErrors =
            [ for unit in units do
                  if references (Set.singleton unit.Name) unit.Definition then
                      yield diagnostic "E028" ("Cyclic unit declaration: " + unit.Name) unit.Span.Start ]

        let errors = errors @ unitErrors

        if errors.IsEmpty then Ok() else Error errors

    /// Reference cycles in managed record/variant values cannot be collected by
    /// deterministic reference counting. Reject them when automatic ownership
    /// is active anywhere in the compilation.
    let private validateManagedReferenceCycles
        (packages: Map<string, WasmPackage>)
        (syntax: CompilationUnit)
        (automatic: bool)
        =
        if not automatic then
            Ok()
        else
            let declarations =
                System.Collections.Generic.Dictionary<string, SourceSpan>(System.StringComparer.Ordinal)

            let fields =
                System.Collections.Generic.Dictionary<string, ResizeArray<TypeRef>>(System.StringComparer.Ordinal)

            let add name span fieldTypes =
                if not (declarations.ContainsKey name) then
                    declarations.[name] <- span

                if not (fields.ContainsKey name) then
                    fields.[name] <- ResizeArray<TypeRef>()

                fields.[name].AddRange fieldTypes

            let addRecord (declaration: RecordDeclaration) =
                add declaration.Name declaration.Span (declaration.Fields |> List.map snd)

            let addVariant (declaration: VariantDeclaration) =
                add
                    declaration.Name
                    declaration.Span
                    (declaration.Cases
                     |> List.collect (fun variantCase -> variantCase.Fields |> List.map snd))

            for memberSyntax in syntax.Members do
                match memberSyntax with
                | Record declaration when declaration.TypeParameters.IsEmpty -> addRecord declaration
                | ErrorDeclaration declaration when declaration.TypeParameters.IsEmpty -> addRecord declaration
                | Variant declaration when declaration.TypeParameters.IsEmpty -> addVariant declaration
                | _ -> ()

            for KeyValue(_, package) in packages do
                for KeyValue(_, declaration) in package.Records do
                    if declaration.TypeParameters.IsEmpty then
                        addRecord declaration

                for KeyValue(_, declaration) in package.Errors do
                    if declaration.TypeParameters.IsEmpty then
                        addRecord declaration

                for KeyValue(_, declaration) in package.Variants do
                    if declaration.TypeParameters.IsEmpty then
                        addVariant declaration

            let rec referencedNames (typeRef: TypeRef) =
                seq {
                    match typeRef with
                    | NamedType path ->
                        match List.tryLast path with
                        | Some name -> yield name
                        | None -> ()
                    | AppliedType(path, arguments) ->
                        match List.tryLast path with
                        | Some name -> yield name
                        | None -> ()

                        for argument in arguments do
                            yield! referencedNames argument
                    | TableType element -> yield! referencedNames element
                    | MapType(key, value) ->
                        yield! referencedNames key
                        yield! referencedNames value
                    | SetType element -> yield! referencedNames element
                    | OptionType element -> yield! referencedNames element
                    | SliceType element -> yield! referencedNames element
                    | ResultType(ok, error) ->
                        yield! referencedNames ok
                        yield! referencedNames error
                }

            let edges =
                System.Collections.Generic.Dictionary<string, string list>(System.StringComparer.Ordinal)

            for KeyValue(name, typeRefs) in fields do
                edges.[name] <-
                    typeRefs
                    |> Seq.collect referencedNames
                    |> Seq.filter declarations.ContainsKey
                    |> Seq.distinct
                    |> Seq.toList

            let colors =
                System.Collections.Generic.Dictionary<string, int>(System.StringComparer.Ordinal)

            let mutable cycle = None

            let rec visit name =
                colors.[name] <- 1

                for target in edges.[name] do
                    if cycle.IsNone then
                        match colors.TryGetValue target with
                        | true, 1 -> cycle <- Some target
                        | true, 2 -> ()
                        | _ -> visit target

                colors.[name] <- 2

            for KeyValue(name, _) in declarations do
                if cycle.IsNone && not (colors.ContainsKey name) then
                    visit name

            match cycle with
            | None -> Ok()
            | Some name ->
                Error
                    [ diagnostic
                          "E028"
                          ("Cyclic managed reference involving '"
                           + name
                           + "' is not allowed under automatic ownership")
                          declarations.[name].Start ]

    /// Validates program structure and returns every function plus the entry.
    let private findEntry (syntax: CompilationUnit) =
        let functions =
            syntax.Members
            |> List.choose (function
                | Function f -> Some f
                | _ -> None)

        match
            syntax.Members
            |> List.tryPick (function
                | Statement { Kind = StatementKind.Constant _ } -> None
                | Statement s -> Some s
                | _ -> None)
        with
        | Some s -> failure "E200" "Executable statements must be inside fn main()" s.Span.Start
        | None ->
            match functions |> List.filter (fun f -> f.Name = "main") with
            | [] -> failure "E201" "A fn main(): void entry point is required" { Line = 1; Column = 1 }
            | _ :: _ :: _ -> failure "E202" "Only one main function is allowed" { Line = 1; Column = 1 }
            | [ main ] when not main.Parameters.IsEmpty || main.ReturnType <> NamedType [ "void" ] ->
                failure "E203" "main must have no parameters and return void" main.Span.Start
            | [ main ] -> Ok(functions, main)

    /// Resolves all function signatures into typed machine signatures, merging
    /// diagnostics from every function instead of stopping at the first one.
    let private resolveFunctionSignatures packages (syntax: CompilationUnit) (functions: FunctionDeclaration list) =
        let resolve position typ =
            resolveType packages syntax None position typ

        let resolved =
            functions
            |> List.mapi (fun index f ->
                try
                    let parameters =
                        f.Parameters
                        |> List.map (fun p ->
                            let t = resolve p.Span.Start p.Type

                            if t = Ty.Void then
                                abort "E104" "A parameter cannot be void" p.Span.Start

                            t)

                    let result = resolve f.Span.Start f.ReturnType

                    let target: WasmCall =
                        { Index = index
                          Signature = machineSignature parameters result }

                    Ok(f.Name, (target, parameters, result))
                with CompilationErrors diagnostics ->
                    Error diagnostics)

        let diagnostics =
            resolved
            |> List.collect (function
                | Error errors -> errors
                | Ok _ -> [])

        if not diagnostics.IsEmpty then
            Error diagnostics
        else
            let signatures =
                resolved
                |> List.choose (function
                    | Ok signature -> Some signature
                    | _ -> None)

            let duplicate =
                signatures
                |> List.map fst
                |> List.countBy id
                |> List.tryFind (fun (_, count) -> count > 1)

            match duplicate with
            | Some(name, _) ->
                let span =
                    functions
                    |> List.tryFind (fun f -> f.Name = name)
                    |> Option.map (fun f -> f.Span.Start)
                    |> Option.defaultValue { Line = 1; Column = 1 }

                failure "E112" "Duplicate function name" span
            | None -> Ok(Map.ofList signatures)

    /// Flattens package declarations into WASM imports with resolved Ty
    /// signatures. Type errors from independent declarations are accumulated.
    let private resolveHosts packages (syntax: CompilationUnit) position =
        let runtimeHostEntries =
            [ for name, import, parameters in
                  [ "strings._concat", "concat", [ "left", "string"; "right", "string" ]
                    "strings._concat_int", "concat_int", [ "left", "string"; "value", "int" ]
                    "strings._append", "concat_append", [ "left", "string"; "right", "string" ]
                    "convert.intToString", "int_to_string", [ "value", "int" ]
                    "convert.uintToString", "uint_to_string", [ "value", "uint" ]
                    "convert.boolToString", "bool_to_string", [ "value", "bool" ]
                    "convert.floatToString", "float_to_string", [ "value", "float" ] ] ->
                  let signature: HostSignature =
                      { Name = name
                        Parameters = parameters |> List.map (fun (parameter, typ) -> parameter, NamedType [ typ ])
                        ReturnType = NamedType [ "string" ]
                        Module = "__yenscript"
                        Import = import }

                  runtimeReference, signature ]

        let mapRuntimeHostEntries =
            [ for name, import, parameters, result in
                  [ "map.create", "map_create", [], "int"
                    "map.create.capacity", "map_create_capacity", [ "capacity", "int" ], "int"
                    "map.destroy", "map_destroy", [ "value", "int" ], "void"
                    "map.clear", "map_clear", [ "value", "int" ], "void"
                    "map.set.int", "map_set_int", [ "map", "int"; "key", "int"; "value", "int"; "retain", "int" ], "int"
                    "map.set.string",
                    "map_set_string",
                    [ "map", "int"; "key", "string"; "value", "int"; "retain", "int" ],
                    "int"
                    "map.set.string.plain",
                    "map_set_string_plain",
                    [ "map", "int"; "key", "string"; "value", "int" ],
                    "int"
                    "map.get.int", "map_get_int", [ "map", "int"; "key", "int" ], "int"
                    "map.get.string", "map_get_string", [ "map", "int"; "key", "string" ], "int"
                    "map.try_get.int", "map_try_get_int", [ "map", "int"; "key", "int" ], "int"
                    "map.try_get.string", "map_try_get_string", [ "map", "int"; "key", "string" ], "int"
                    "map.contains.int", "map_contains_int", [ "map", "int"; "key", "int" ], "int"
                    "map.contains.string", "map_contains_string", [ "map", "int"; "key", "string" ], "int"
                    "map.remove.int", "map_remove_int", [ "map", "int"; "key", "int" ], "int"
                    "map.remove.string", "map_remove_string", [ "map", "int"; "key", "string" ], "int"
                    "map.keys", "map_keys", [ "map", "int" ], "int"
                    "map.values", "map_values", [ "map", "int" ], "int" ] ->
                  let signature: HostSignature =
                      { Name = name
                        Parameters = parameters |> List.map (fun (parameter, typ) -> parameter, NamedType [ typ ])
                        ReturnType = NamedType [ result ]
                        Module = "__yenscript"
                        Import = import }

                  runtimeReference, signature ]

        let hostEntries =
            runtimeHostEntries
            @ mapRuntimeHostEntries
            @ (packages
               |> Map.toList
               |> List.collect (fun (reference, package) ->
                   let methods =
                       package.Objects
                       |> Map.toList
                       |> List.collect (fun (name, methods) ->
                           methods
                           |> List.map (fun method ->
                               { method with
                                   Name = name + "." + method.Name }))

                   let typed =
                       package.Types
                       |> Map.toList
                       |> List.collect (fun (name, typ) ->
                           let self = "self", NamedType [ name ]

                           let methods =
                               typ.Methods
                               |> List.map (fun m ->
                                   { m with
                                       Name = name + "." + m.Name
                                       Parameters = self :: m.Parameters })

                           let statics =
                               typ.Statics
                               |> List.map (fun m ->
                                   { m with
                                       Name = name + ".static." + m.Name })

                           let properties =
                               typ.Properties
                               |> List.collect (fun p ->
                                   let gm, gn = p.Getter

                                   let getter =
                                       { Name = name + ".get." + p.Name
                                         Parameters = [ self ]
                                         ReturnType = p.Type
                                         Module = gm
                                         Import = gn }

                                   let setter =
                                       p.Setter
                                       |> Option.map (fun (sm, sn) ->
                                           { Name = name + ".set." + p.Name
                                             Parameters = [ self; "value", p.Type ]
                                             ReturnType = NamedType [ "void" ]
                                             Module = sm
                                             Import = sn })

                                   getter :: Option.toList setter)

                           methods @ statics @ properties)

                   (package.Functions @ methods @ typed)
                   |> List.map (fun signature -> reference, signature)))

        if
            hostEntries
            |> List.exists (fun (reference, signature) ->
                not (WasmPackages.isBuiltin reference)
                && reference <> runtimeReference
                && signature.Module = "__yenscript")
        then
            failure "E212" "Reserved runtime host module" position
        else
            let resolved =
                hostEntries
                |> List.map (fun (reference, signature) ->
                    try
                        let types =
                            signature.Parameters
                            |> List.map (fun (_, t) ->
                                let resolved = resolveType packages syntax (Some reference) position t

                                if resolved = Ty.Void then
                                    abort "E104" "Host parameter cannot be void" position

                                resolved)

                        let result =
                            resolveType packages syntax (Some reference) position signature.ReturnType

                        Ok(reference, signature, types, result)
                    with CompilationErrors diagnostics ->
                        Error diagnostics)

            let diagnostics =
                resolved
                |> List.collect (function
                    | Error errors -> errors
                    | Ok _ -> [])

            if not diagnostics.IsEmpty then
                Error diagnostics
            else
                let hostDefinitions =
                    resolved
                    |> List.choose (function
                        | Ok definition -> Some definition
                        | _ -> None)

                let hosts =
                    hostDefinitions
                    |> List.mapi (fun index (_, signature, types, result) ->
                        let machine = machineSignature types result

                        let externalParameters =
                            types
                            |> List.collect (fun t ->
                                if t = Ty.String && signature.Module <> "__yenscript" then
                                    [ ValType.I32; ValType.I32 ]
                                else
                                    [ storageType t ])

                        { Index = index
                          Module = signature.Module
                          Name = signature.Import
                          Signature = machine
                          ImportSignature =
                            { machine with
                                Parameters = externalParameters }
                          StringParameters =
                            types
                            |> List.mapi (fun i t -> i, t)
                            |> List.choose (fun (i, t) -> if t = Ty.String then Some i else None)
                            |> Set.ofList })

                let hostMap =
                    List.zip hostDefinitions hosts
                    |> List.map (fun ((reference, signature, types, result), host) ->
                        let target: WasmCall =
                            { Index = host.Index
                              Signature = host.Signature }

                        (reference, signature.Name), (target, types, result))
                    |> Map.ofList

                Ok(hosts, hostMap)

    /// Validates source-declared exports. Export names share the module export
    /// namespace with the generated ABI entries (`_start`, `alloc`, `free`).
    let private resolveExports (functions: FunctionDeclaration list) : Result<WasmExport list, Diagnostic list> =
        let reserved = [ "_start"; "memory"; "alloc"; "free" ]

        let diagnostics =
            functions
            |> List.choose (fun f ->
                if f.IsExported && List.contains f.Name reserved then
                    Some(diagnostic "E207" ("Reserved export name: " + f.Name) f.Span.Start)
                else
                    None)

        if not diagnostics.IsEmpty then
            Error diagnostics
        else
            Ok(
                functions
                |> List.mapi (fun index f -> index, f)
                |> List.choose (fun (index, f) ->
                    if f.IsExported then
                        Some { Name = f.Name; FunctionIndex = index }
                    else
                        None)
            )

    /// Resolves signatures of Yenscript functions declared inside packages.
    /// Package functions are compiled into the module after the main functions.
    let private resolvePackageSignatures
        (packages: Map<string, WasmPackage>)
        (syntax: CompilationUnit)
        (startIndex: int)
        =
        let entries =
            packages
            |> Map.toList
            |> List.collect (fun (reference, package) -> package.UserFunctions |> List.map (fun f -> reference, f))

        let resolved =
            entries
            |> List.mapi (fun offset (reference, f) ->
                let functionSyntax =
                    match packages.[reference].Module with
                    | Some moduleInfo -> moduleInfo.Syntax
                    | None -> { Members = packages.[reference].Imports }

                try
                    let parameters =
                        f.Parameters
                        |> List.map (fun p ->
                            let t = resolveType packages functionSyntax (Some reference) p.Span.Start p.Type

                            if t = Ty.Void then
                                abort "E104" "A parameter cannot be void" p.Span.Start

                            t)

                    let result =
                        resolveType packages functionSyntax (Some reference) f.Span.Start f.ReturnType

                    let target: WasmCall =
                        { Index = startIndex + offset
                          Signature = machineSignature parameters result }

                    Ok((reference, f.Name), (target, parameters, result))
                with CompilationErrors diagnostics ->
                    let diagnostics =
                        diagnostics
                        |> List.map (fun diagnostic ->
                            let ownerLabel =
                                match Map.tryFind reference packages with
                                | Some package when package.Module.IsSome -> "Module "
                                | _ -> "Package "

                            { diagnostic with
                                Message =
                                    ownerLabel
                                    + reference
                                    + " ("
                                    + string diagnostic.Position.Line
                                    + ":"
                                    + string diagnostic.Position.Column
                                    + "): "
                                    + diagnostic.Message
                                Position = diagnostic.Position
                                EndPosition = diagnostic.EndPosition
                                File = diagnostic.File |> Option.orElse (Some reference) })

                    Error diagnostics)

        let diagnostics =
            resolved
            |> List.collect (function
                | Error errors -> errors
                | Ok _ -> [])

        if not diagnostics.IsEmpty then
            Error diagnostics
        else
            Ok(
                resolved
                |> List.choose (function
                    | Ok signature -> Some signature
                    | _ -> None)
                |> Map.ofList
            )

    let private lowerFunction
        (packages: Map<string, WasmPackage>)
        hostSignatures
        packageSignatures
        signatures
        bindings
        globalConsts
        stateGlobals
        owner
        ownershipMode
        programOwnershipMode
        uncheckedArithmetic
        emitSourcePoints
        functionIndex
        startOffset
        (budgets: CompileBudgets)
        (syntax: CompilationUnit)
        (main: FunctionDeclaration)
        =
        (Ok bindings)
        |> Result.bind (fun (aliases, imported) ->
            let automatic = ownershipMode = AutomaticOwnership
            let tableChecksDisabled = hasUncheckedTablesDirective syntax
            let scalarCandidateNames = ScalarReplacement.candidateNames main
            let sliceCandidateNames = ScalarReplacement.sliceCandidateNames main
            let recordCandidateNames = ScalarReplacement.recordCandidateNames main
            let stableTableNames = ScalarReplacement.stableTableNames main
            let scalarizedValues = System.Collections.Generic.Dictionary<int, ScalarizedValue>()
            let scalarizedSlices = System.Collections.Generic.Dictionary<int, ScalarizedSlice>()

            let scalarizedRecords =
                System.Collections.Generic.Dictionary<int, ScalarizedRecord>()

            let inlineReturnTargets = ref (List.empty<InlineReturnTarget>)
            let inlineReturnTypes = ref (List.empty<Ty>)
            let expressionBlockDepth = ref 0
            let currentLoopContext: (LoopTarget list * int * int) ref = ref ([], 0, 0)

            let withExpressionBlockDepth count action =
                expressionBlockDepth.Value <- expressionBlockDepth.Value + count

                try
                    action ()
                finally
                    expressionBlockDepth.Value <- expressionBlockDepth.Value - count

            let emptyRecordNames =
                let names = ResizeArray<string>()

                for memberSyntax in syntax.Members do
                    match memberSyntax with
                    | Record recordDecl when recordDecl.Fields.IsEmpty -> names.Add recordDecl.Name
                    | TopLevel.ErrorDeclaration errorDecl when errorDecl.Fields.IsEmpty ->
                        names.Add(ErrorEncoding.layoutName errorDecl.Name)
                    | _ -> ()

                for KeyValue(_, package) in packages do
                    for KeyValue(name, recordDecl) in package.Records do
                        if recordDecl.Fields.IsEmpty then
                            names.Add name

                    for KeyValue(name, errorDecl) in package.Errors do
                        if errorDecl.Fields.IsEmpty then
                            names.Add(ErrorEncoding.layoutName name)

                Set.ofSeq names

            let isManagedNative (ty: Ty) =
                match ty with
                | Ty.Native(packageName, typeName) ->
                    packages
                    |> Map.exists (fun _ package ->
                        package.Name = packageName
                        && (match package.Types.TryFind typeName with
                            | Some info -> info.Managed
                            | None -> false))
                | _ -> false

            let isManaged (ty: Ty) =
                isManagedNative ty
                || (automatic
                    && (match ty with
                        | Ty.String
                        | Ty.Table _
                        | Ty.Map _
                        | Ty.Set _
                        | Ty.Option _
                        | Ty.Result _
                        | Ty.Slice _ -> true
                        | Ty.Record name -> not (emptyRecordNames.Contains name)
                        | _ -> false))

            let primitive position typeRef =
                resolveType packages syntax owner position typeRef

            let packageReferenceFor (packageName: string) =
                packages
                |> Map.toList
                |> List.tryPick (fun (reference, package) ->
                    if package.Name = packageName then Some reference else None)

            let managedCall (ty: Ty) (operation: string) (position: Position) : WasmCall =
                match ty with
                | Ty.Native(packageName, _) ->
                    let reference =
                        packageReferenceFor packageName
                        |> Option.defaultWith (fun () ->
                            abort "E204" ("Managed package is not loaded: " + packageName) position)

                    match findSignature hostSignatures reference operation with
                    | Some(call, _, _) -> call
                    | None ->
                        abort
                            "E204"
                            ("Managed type requires host operation '"
                             + operation
                             + "' in package "
                             + reference)
                            position
                | _ -> abort "E204" "Managed operation applied to a non-managed value" position

            let runtimeCall (name: string) (position: Position) : WasmCall =
                match findSignature hostSignatures runtimeReference name with
                | Some(call, _, _) -> call
                | None -> abort "E204" ("Missing runtime helper: " + name) position

            let importedCallable name pos =
                let hostMatches =
                    imported
                    |> Map.toList
                    |> List.choose (fun (reference, _) ->
                        if importHasName imported reference name then
                            findSignature hostSignatures reference name
                            |> Option.map (fun (call, parameters, result) ->
                                HostFunctionCall call, parameters, result)
                        else
                            None)

                let packageMatches =
                    imported
                    |> Map.toList
                    |> List.choose (fun (reference, _) ->
                        if importHasName imported reference name then
                            findSignature packageSignatures reference name
                            |> Option.map (fun (call, parameters, result) -> FunctionCall call, parameters, result)
                        else
                            None)

                match hostMatches @ packageMatches with
                | [ signature ] -> Some signature
                | [] -> None
                | _ -> abort "E103" ("Ambiguous imported function: " + name) pos

            let nextLocal = ref main.Parameters.Length
            let constNames = ResizeArray<string>()

            let knownConsts =
                main.Parameters
                |> List.fold
                    (fun (constants: Map<string, ConstValue>) parameter -> Map.remove parameter.Name constants)
                    globalConsts
                |> ref

            let globalConstNames: Set<string> = globalConsts |> Map.keys |> Set.ofSeq

            let allocatedLocals = ResizeArray<WasmLocal>()
            let debugFile = owner |> Option.defaultValue DebugInfo.mainFileReference
            let debugVariables = ResizeArray<DebugVariableInfo>()

            let addDebugVariable (name: string) (kind: string) (localIndex: int) (ty: Ty) (span: SourceSpan) =
                debugVariables.Add(
                    { DebugFunctionIndex = functionIndex
                      DebugName = name
                      DebugKind = kind
                      DebugLocalIndex = localIndex
                      DebugType = format ty
                      DebugSpan = DebugInfo.spanOf debugFile span }
                )

            // Bounds the recursive lowering stages. The parser already rejects
            // over-deep syntax; this also covers ASTs that are deep without
            // being syntactically nested, such as long left-associative chains.
            let nestDepth = ref 0

            let enter position =
                budgets.CancellationToken.ThrowIfCancellationRequested()
                nestDepth.Value <- nestDepth.Value + 1

                // Lowering frames are larger than parser frames; the effective
                // recursion ceiling is below the parser's nesting limit so the
                // guard fires before the process stack is exhausted.
                if nestDepth.Value > MaxLoweringNesting then
                    abort "E206" ("Nesting depth exceeds the supported limit of " + string MaxLoweringNesting) position

            let leave () = nestDepth.Value <- nestDepth.Value - 1

            let allocateLocal typ =
                let local = { Index = nextLocal.Value; Type = typ }
                nextLocal.Value <- nextLocal.Value + 1
                allocatedLocals.Add local
                local

            let variantDeclarations =
                syntax.Members
                |> List.choose (function
                    | Variant v -> Some v
                    | _ -> None)
                |> fun localVariants ->
                    localVariants
                    @ (packages
                       |> Map.toList
                       |> List.collect (fun (_, package) -> package.Variants |> Map.toList |> List.map snd))
                |> List.groupBy (fun variant -> variant.Name)
                |> List.map (fun (_, group) -> group.Head)

            let variantFields (variant: VariantDeclaration) =
                variant.Cases
                |> List.collect (fun case -> case.Fields)
                |> List.fold
                    (fun (seen: (string * Ty) list) (fieldName, fieldType) ->
                        let t = primitive variant.Span.Start fieldType

                        match t with
                        | Ty.Void -> abort "E104" "A variant field cannot have type void" variant.Span.Start
                        | _ -> ()

                        match seen |> List.tryFind (fun (name, _) -> name = fieldName) with
                        | Some(_, oldType) when oldType <> t ->
                            abort
                                "E105"
                                ("Variant field '" + fieldName + "' has inconsistent types")
                                variant.Span.Start
                        | Some _ -> seen
                        | None -> seen @ [ fieldName, t ])
                    []

            let tryVariantCase (caseName: string) =
                let candidates =
                    variantDeclarations
                    |> List.collect (fun variant ->
                        variant.Cases
                        |> List.mapi (fun index case -> variant, case, index)
                        |> List.filter (fun (_, case, _) -> case.Name = caseName))

                match candidates with
                | [ candidate ] -> Some candidate
                | [] -> None
                | _ -> abort "E103" ("Ambiguous variant case: " + caseName) { Line = 1; Column = 1 }

            let makeRecordField index (fieldName: string, fieldType: Ty) =
                {| Name = fieldName
                   Ty = fieldType
                   Offset = index * 4
                   Storage = storageType fieldType |}

            let recordFields (name: string) (pos: Position) =
                match VariantEncoding.caseParts name with
                | Some(variantName, caseName) ->
                    let variant =
                        variantDeclarations
                        |> List.tryFind (fun v -> v.Name = variantName)
                        |> Option.defaultWith (fun () -> abort "E102" ("Unknown variant: " + variantName) pos)

                    let case =
                        variant.Cases
                        |> List.tryFind (fun c -> c.Name = caseName)
                        |> Option.defaultWith (fun () -> abort "E106" ("Unknown variant case: " + caseName) pos)

                    let slots = variantFields variant

                    (([ "__tag", Ty.Int ])
                     @ (slots
                        |> List.mapi (fun index (slotName, slotType) ->
                            match case.Fields |> List.tryFind (fun (fieldName, _) -> fieldName = slotName) with
                            | Some(fieldName, fieldType) -> fieldName, primitive pos fieldType
                            | None -> "__slot" + string index, Ty.Int)))
                    |> List.mapi (fun index field -> makeRecordField index field)
                | None ->
                    match VariantEncoding.layoutVariant name with
                    | Some variantName ->
                        let variant =
                            variantDeclarations
                            |> List.tryFind (fun v -> v.Name = variantName)
                            |> Option.defaultWith (fun () -> abort "E102" ("Unknown variant: " + variantName) pos)

                        (([ "__tag", Ty.Int ]) @ variantFields variant)
                        |> List.mapi (fun index field -> makeRecordField index field)
                    | None ->
                        match ErrorEncoding.typeName name with
                        | Some errorName ->
                            (syntax.Members
                             |> List.tryPick (function
                                 | TopLevel.ErrorDeclaration e when e.Name = errorName -> Some e
                                 | _ -> None))
                            |> Option.orElseWith (fun () ->
                                packages
                                |> Map.toList
                                |> List.tryPick (fun (_, package) -> Map.tryFind errorName package.Errors))
                            |> Option.defaultWith (fun () -> abort "E102" ("Unknown error: " + errorName) pos)
                            |> fun r ->
                                r.Fields
                                |> List.mapi (fun index (fieldName, fieldType) ->
                                    let t = primitive pos fieldType

                                    if t = Ty.Void then
                                        abort "E104" "An error field cannot have type void" pos

                                    makeRecordField index (fieldName, t))
                        | None ->
                            (syntax.Members
                             |> List.tryPick (function
                                 | Record r when r.Name = name -> Some r
                                 | _ -> None))
                            |> Option.orElseWith (fun () ->
                                packages
                                |> Map.toList
                                |> List.tryPick (fun (_, package) -> Map.tryFind name package.Records))
                            |> Option.defaultWith (fun () -> abort "E102" ("Unknown record: " + name) pos)
                            |> fun r ->
                                r.Fields
                                |> List.mapi (fun index (fieldName, fieldType) ->
                                    let t = primitive pos fieldType

                                    if t = Ty.Void then
                                        abort "E104" "A record field cannot have type void" pos

                                    makeRecordField index (fieldName, t))

            let tryErrorLayoutName (name: string) =
                if
                    syntax.Members
                    |> List.exists (function
                        | TopLevel.ErrorDeclaration e -> e.Name = name
                        | _ -> false)
                then
                    Some(ErrorEncoding.layoutName name)
                elif
                    (match owner with
                     | Some reference ->
                         packages
                         |> Map.tryFind reference
                         |> Option.exists (fun package -> package.Errors.ContainsKey name)
                     | None -> false)
                then
                    Some(ErrorEncoding.layoutName name)
                else
                    packages
                    |> Map.toList
                    |> List.tryPick (fun (reference, package) ->
                        if Map.containsKey name package.Errors && importHasName imported reference name then
                            Some(ErrorEncoding.layoutName name)
                        else
                            None)

            let recordField (name: string) (fieldName: string) (pos: Position) =
                recordFields name pos
                |> List.tryFind (fun f -> f.Name = fieldName)
                |> Option.defaultWith (fun () -> abort "E106" ("Unknown record field: " + fieldName) pos)

            let managedScopes = ResizeArray<ResizeArray<WasmLocal * Ty>>()

            let deferScopes =
                ResizeArray<ResizeArray<Statement list * Map<string, WasmLocal * Ty>>>()

            let recoveredDiagnostics = ResizeArray<Diagnostic>()

            let pushManagedScope () =
                managedScopes.Add(ResizeArray<WasmLocal * Ty>())

            let popManagedScope () =
                let scope = managedScopes.[managedScopes.Count - 1]
                managedScopes.RemoveAt(managedScopes.Count - 1)
                scope

            let addManagedLocal index typ =
                if managedScopes.Count = 0 then
                    abort "E204" "Managed local declared outside a managed scope" { Line = 1; Column = 1 }

                managedScopes.[managedScopes.Count - 1].Add(index, typ)

            let rec managedRetainCode (ty: Ty) (position: Position) =
                match ty with
                | Ty.Native _ -> [ HostFunctionCall(managedCall ty "retain" position) ]
                | Ty.String
                | Ty.Table _
                | Ty.Map _
                | Ty.Set _
                | Ty.Option _
                | Ty.Result _
                | Ty.Slice _ -> [ ManagedRetain ]
                | Ty.Record name when emptyRecordNames.Contains name -> []
                | Ty.Record name ->
                    let tmp = allocateLocal ValType.I32

                    let fieldRetains =
                        recordFields name position
                        |> List.collect (fun f ->
                            if isManaged f.Ty then
                                [ LocalGet tmp; LoadNonNull(f.Storage, f.Offset) ]
                                @ managedRetainCode f.Ty position
                                @ [ Drop f.Storage ]
                            else
                                [])

                    [ ManagedRetain; LocalSet tmp; LocalGet tmp ]
                    @ [ IfBlock(fieldRetains, []) ]
                    @ [ LocalGet tmp ]
                | _ -> []

            let managedAdoptCode (ty: Ty) (position: Position) =
                match ty with
                | Ty.Native _ -> [ HostFunctionCall(managedCall ty "adopt" position) ]
                | Ty.String
                | Ty.Table _
                | Ty.Slice _ -> []
                | _ -> []

            let managedPublishCode (ty: Ty) (position: Position) =
                match ty with
                | Ty.Native _ -> [ HostFunctionCall(managedCall ty "publish" position) ]
                | Ty.String
                | Ty.Table _
                | Ty.Slice _ -> []
                | _ -> []

            let rec managedReleaseCode (ty: Ty) (position: Position) : WasmInstruction list =
                match ty with
                | Ty.Native _ -> [ HostFunctionCall(managedCall ty "release" position) ]
                | Ty.Record name when emptyRecordNames.Contains name -> []
                | Ty.Record name ->
                    let ptr = allocateLocal ValType.I32

                    let fieldReleases =
                        recordFields name position
                        |> List.collect (fun f ->
                            if isManaged f.Ty then
                                [ LocalGet ptr; LoadNonNull(f.Storage, f.Offset) ]
                                @ managedReleaseCode f.Ty position
                            else
                                [])

                    [ LocalSet ptr; LocalGet ptr ]
                    @ [ IfBlock(fieldReleases, []) ]
                    @ [ LocalGet ptr; ManagedRelease ]
                | Ty.String ->
                    let ptr = allocateLocal ValType.I32
                    [ LocalSet ptr; LocalGet ptr; ManagedRelease ]
                | Ty.Slice element when not (isManaged element) ->
                    let ptr = allocateLocal ValType.I32

                    let elementSize =
                        match element with
                        | Ty.Record rname -> 4 * (recordFields rname position).Length
                        | _ -> 4

                    [ LocalSet ptr; LocalGet ptr; SliceRelease elementSize ]
                | Ty.Slice element ->
                    let ptr = allocateLocal ValType.I32
                    let count = allocateLocal ValType.I32
                    let source = allocateLocal ValType.I32

                    [ LocalSet ptr
                      LocalGet ptr
                      ManagedDec
                      LocalSet count
                      LocalGet count
                      IfBlock(
                          [ LocalGet ptr; Load(ValType.I32, 0); LocalSet source; LocalGet source ]
                          @ managedReleaseCode (Ty.Table element) position
                          @ [ LocalGet ptr; ManagedFree ],
                          []
                      ) ]
                | Ty.Table(Ty.Record rname) ->
                    let ptr = allocateLocal ValType.I32
                    let count = allocateLocal ValType.I32
                    let fields = recordFields rname position
                    let elementSize = 4 * fields.Length

                    let releaseChildren =
                        if fields |> List.exists (fun f -> isManaged f.Ty) then
                            let length = allocateLocal ValType.I32
                            let index = allocateLocal ValType.I32
                            let address = allocateLocal ValType.I32

                            let fieldReleases =
                                fields
                                |> List.collect (fun f ->
                                    if isManaged f.Ty then
                                        [ LocalGet address; LoadNonNull(f.Storage, f.Offset) ]
                                        @ managedReleaseCode f.Ty position
                                    else
                                        [])

                            [ LocalGet ptr
                              Load(ValType.I32, 0)
                              LocalSet length
                              i32 0
                              LocalSet index
                              WhileBlock(
                                  [ LocalGet index; LocalGet length; Numeric(ValType.I32, NumericOp.LessThan) ],
                                  [ LocalGet ptr
                                    Load(ValType.I32, 8)
                                    LocalGet index
                                    i32 elementSize
                                    Numeric(ValType.I32, NumericOp.Multiply)
                                    Numeric(ValType.I32, NumericOp.Add)
                                    LocalSet address ]
                                  @ fieldReleases
                                  @ [ LocalGet index; i32 1; Numeric(ValType.I32, NumericOp.Add); LocalSet index ]
                              ) ]
                        else
                            []

                    [ LocalSet ptr
                      LocalGet ptr
                      ManagedDec
                      LocalSet count
                      LocalGet count
                      IfBlock(
                          releaseChildren
                          @ [ LocalGet ptr; TableFreePayload elementSize; LocalGet ptr; ManagedFree ],
                          []
                      ) ]
                | Ty.Table element ->
                    let ptr = allocateLocal ValType.I32
                    let count = allocateLocal ValType.I32

                    let releaseChildren =
                        if isManaged element then
                            let length = allocateLocal ValType.I32
                            let index = allocateLocal ValType.I32
                            let elementLocal = allocateLocal ValType.I32
                            let childRelease = [ LocalGet elementLocal ] @ managedReleaseCode element position

                            [ LocalGet ptr
                              Load(ValType.I32, 0)
                              LocalSet length
                              i32 0
                              LocalSet index
                              WhileBlock(
                                  [ LocalGet index; LocalGet length; Numeric(ValType.I32, NumericOp.LessThan) ],
                                  [ LocalGet ptr; LocalGet index; TableGet ValType.I32; LocalSet elementLocal ]
                                  @ childRelease
                                  @ [ LocalGet index; i32 1; Numeric(ValType.I32, NumericOp.Add); LocalSet index ]
                              ) ]
                        else
                            []

                    [ LocalSet ptr
                      LocalGet ptr
                      ManagedDec
                      LocalSet count
                      LocalGet count
                      IfBlock(
                          releaseChildren
                          @ [ LocalGet ptr; TableFreePayload 4; LocalGet ptr; ManagedFree ],
                          []
                      ) ]
                | Ty.Option payload ->
                    let ptr = allocateLocal ValType.I32
                    let count = allocateLocal ValType.I32

                    let releasePayload =
                        if isManaged payload then
                            [ LocalGet ptr; Load(storageType payload, 4) ]
                            @ managedReleaseCode payload position
                        else
                            []

                    [ LocalSet ptr
                      LocalGet ptr
                      ManagedDec
                      LocalSet count
                      LocalGet count
                      IfBlock(releasePayload @ [ LocalGet ptr; ManagedFree ], []) ]
                | Ty.Result(okType, errorType) ->
                    let ptr = allocateLocal ValType.I32
                    let count = allocateLocal ValType.I32

                    let releasePayload =
                        if isManaged okType || isManaged errorType then
                            let okRelease =
                                if isManaged okType then
                                    [ LocalGet ptr; Load(storageType okType, 4) ]
                                    @ managedReleaseCode okType position
                                else
                                    []

                            let errorRelease =
                                if isManaged errorType then
                                    [ LocalGet ptr; Load(storageType errorType, 4) ]
                                    @ managedReleaseCode errorType position
                                else
                                    []

                            [ LocalGet ptr; Load(ValType.I32, 0); IfBlock(okRelease, errorRelease) ]
                        else
                            []

                    [ LocalSet ptr
                      LocalGet ptr
                      ManagedDec
                      LocalSet count
                      LocalGet count
                      IfBlock(releasePayload @ [ LocalGet ptr; ManagedFree ], []) ]
                | Ty.Map _
                | Ty.Set _ ->
                    let ptr = allocateLocal ValType.I32
                    let count = allocateLocal ValType.I32

                    [ LocalSet ptr
                      LocalGet ptr
                      ManagedDec
                      LocalSet count
                      LocalGet count
                      IfBlock(
                          [ LocalGet ptr
                            HostFunctionCall(runtimeCall "map.destroy" position)
                            LocalGet ptr
                            ManagedFree ],
                          []
                      ) ]
                | _ -> []

            let releaseLocalsCode (entries: seq<WasmLocal * Ty>) (position: Position) =
                entries
                |> Seq.collect (fun (index, typ) -> [ LocalGet index ] @ managedReleaseCode typ position)
                |> Seq.toList

            let releaseScopesFrom (depth: int) (position: Position) =
                managedScopes
                |> Seq.skip depth
                |> Seq.rev
                |> Seq.collect id
                |> fun entries -> releaseLocalsCode entries position

            let releaseAllManaged (position: Position) = releaseScopesFrom 0 position

            let returnType = primitive main.Span.Start main.ReturnType
            let stringOffset = ref startOffset
            let stringData = ResizeArray<WasmData>()

            let stringLiteral (text: string) =
                let bytes = Encoding.UTF8.GetBytes text
                let address = stringOffset.Value
                let payload = address + 8

                let word n =
                    [| byte (n &&& 255)
                       byte ((n >>> 8) &&& 255)
                       byte ((n >>> 16) &&& 255)
                       byte ((n >>> 24) &&& 255) |]

                let packed = Array.concat [ word payload; word bytes.Length; bytes ]
                stringData.Add { Offset = address; Bytes = packed }
                stringOffset.Value <- address + packed.Length
                address

            let staticType locals (receiver: Expr) =
                let typeName reference name =
                    let package = packages.[reference]

                    canonicalName reference (Map.keys package.Types) name
                    |> Option.orElseWith (fun () -> canonicalName reference (Map.keys package.Enums) name)

                match receiver.Kind with
                | Member({ Kind = Name alias }, name) when not (Map.containsKey alias locals) ->
                    Map.tryFind alias aliases
                    |> Option.filter (fun reference -> importHasName imported reference name)
                    |> Option.map (fun r -> r, defaultArg (typeName r name) name)
                | Name name when not (Map.containsKey name locals) ->
                    let matches =
                        imported
                        |> Map.toList
                        |> List.choose (fun (reference, _) ->
                            if importHasName imported reference name then
                                typeName reference name |> Option.map (fun canonical -> reference, canonical)
                            else
                                None)

                    match matches with
                    | [ match' ] -> Some match'
                    | [] -> None
                    | _ -> abort "E103" "Ambiguous static type" receiver.Span.Start
                | _ -> None

            let tryUserEnumCase locals (receiver: Expr) caseName =
                if owner.IsSome then
                    None
                else
                    match receiver.Kind with
                    | Name enumName when not (Map.containsKey enumName locals) ->
                        syntax.Members
                        |> List.tryPick (function
                            | Enum e when e.Name = enumName -> Some e
                            | _ -> None)
                        |> Option.bind (fun e ->
                            e.Cases
                            |> List.tryFindIndex ((=) caseName)
                            |> Option.map (fun index -> Ty.UserEnum enumName, [ i32 index ]))
                    | _ -> None

            let rec canBorrowTableChain locals (expr: Expr) =
                match expr.Kind with
                | Name n -> Map.containsKey n locals
                | ColonCall(receiver, name, args) when ignoreCaseEquals name "Get" && args.Length = 1 ->
                    canBorrowTableChain locals receiver
                | _ -> false

            let mutable suppressManagedTableGetOwnership = false

            let consoleObjectReference locals (receiver: Expr) =
                let matches reference literal =
                    packages
                    |> Map.tryFind reference
                    |> Option.bind (fun package ->
                        canonicalName reference (Map.keys package.Objects) literal
                        |> Option.filter (fun canonical -> ignoreCaseEquals canonical "console")
                        |> Option.map (fun _ -> reference))

                match receiver.Kind with
                | Name n when not (Map.containsKey n locals) ->
                    imported
                    |> Map.toList
                    |> List.tryPick (fun (reference, _) ->
                        if importHasName imported reference n then
                            matches reference n
                        else
                            None)
                | Member({ Kind = Name alias }, n) when
                    Map.containsKey alias aliases && not (Map.containsKey alias locals)
                    ->
                    if importHasName imported aliases.[alias] n then
                        matches aliases.[alias] n
                    else
                        None
                | _ -> None

            let consoleColorCase reference colorName =
                packages
                |> Map.tryFind reference
                |> Option.bind (fun package ->
                    canonicalName reference (Map.keys package.Enums) "color"
                    |> Option.bind (fun enumName ->
                        let cases = package.Enums.[enumName]

                        canonicalName reference cases colorName
                        |> Option.map (fun caseName ->
                            Ty.Enum(package.Name, enumName), List.findIndex ((=) caseName) cases)))

            let tryConsoleColorMember locals (receiver: Expr) name =
                match consoleObjectReference locals receiver with
                | Some reference ->
                    let getter =
                        if ignoreCaseEquals name "BackgroundColor" then
                            Some "console._getBackgroundColor"
                        elif ignoreCaseEquals name "TextColor" || ignoreCaseEquals name "ForegroundColor" then
                            Some "console._getTextColor"
                        else
                            None

                    getter
                    |> Option.bind (fun getterName ->
                        findSignature hostSignatures reference getterName
                        |> Option.map (fun (call, _, ret) -> ret, [ HostFunctionCall call ]))
                | None ->
                    match receiver.Kind with
                    | Member(inner, colorName) when ignoreCaseEquals colorName "color" ->
                        match consoleObjectReference locals inner with
                        | Some reference ->
                            match consoleColorCase reference name with
                            | Some(enumType, index) -> Some(enumType, [ i32 index ])
                            | None -> abort "E106" ("Unknown console color: " + name) receiver.Span.Start
                        | None -> None
                    | _ -> None

            let tryConsoleColorSetter locals (receiver: Expr) name =
                match consoleObjectReference locals receiver with
                | Some reference ->
                    let setter =
                        if ignoreCaseEquals name "BackgroundColor" then
                            Some "console._setBackgroundColor"
                        elif ignoreCaseEquals name "TextColor" || ignoreCaseEquals name "ForegroundColor" then
                            Some "console._setTextColor"
                        else
                            None

                    setter
                    |> Option.bind (fun setterName ->
                        findSignature hostSignatures reference setterName
                        |> Option.bind (fun (call, parameters, _) ->
                            match parameters with
                            | [ expected ] -> Some(call, expected)
                            | _ -> None))
                | None -> None

            let recordFieldReads =
                System.Collections.Generic.HashSet<Expr>(HashIdentity.Reference)

            let ownedRecordFieldReads =
                System.Collections.Generic.HashSet<Expr>(HashIdentity.Reference)

            let isBorrowedManagedExpr locals (expr: Expr) =
                match expr.Kind with
                | Name n when Map.containsKey n locals -> true
                | ColonCall(_, methodName, [ _ ]) when ignoreCaseEquals methodName "GetView" -> true
                | Text _
                | Null -> true
                | _ -> recordFieldReads.Contains expr && not (ownedRecordFieldReads.Contains expr)

            let recordIsLeaf (name: string) (pos: Position) =
                recordFields name pos
                |> List.forall (fun f ->
                    match f.Ty with
                    | Ty.Record _ -> false
                    | _ -> true)

            let rec copyRecordWith
                (shallowLeafRecords: bool)
                (name: string)
                (srcCode: WasmInstruction list)
                (pos: Position)
                =
                let fields = recordFields name pos
                let src = allocateLocal ValType.I32
                let dst = allocateLocal ValType.I32

                let fieldCodes =
                    fields
                    |> List.map (fun f ->
                        let load = [ LocalGet src; LoadNonNull(f.Storage, f.Offset) ]

                        f.Storage,
                        (match f.Ty with
                         | Ty.Record sub when shallowLeafRecords && automatic && recordIsLeaf sub pos ->
                             load @ managedRetainCode f.Ty pos
                         | Ty.Record sub -> copyRecordWith false sub load pos
                         | _ ->
                             if automatic && isManaged f.Ty then
                                 load @ managedRetainCode f.Ty pos
                             else
                                 load))

                let copy =
                    [ (if automatic then
                           NewManagedRecord(dst, fieldCodes)
                       else
                           NewRecord(dst, fieldCodes)) ]

                if fields.IsEmpty then
                    srcCode
                else
                    srcCode
                    @ [ LocalSet src; LocalGet src ]
                    @ [ IfValue(ValType.I32, copy, [ i32 0 ]) ]

            let copyRecord name srcCode pos = copyRecordWith false name srcCode pos

            let copyRecordShallow name srcCode pos = copyRecordWith true name srcCode pos

            let isFreshRecordExpr (expr: Expr) =
                match expr.Kind with
                | RecordLiteral _ -> true
                | ColonCall(_, methodName, [ _ ]) when ignoreCaseEquals methodName "Get" -> true
                | _ -> false

            let copyRecordValue
                locals
                (expr: Expr)
                (expected: Ty)
                (actual: Ty)
                (code: WasmInstruction list)
                (pos: Position)
                =
                if actual = Ty.Null then
                    code
                else
                    match expected with
                    | Ty.Record rname ->
                        if automatic && isFreshRecordExpr expr then
                            code
                        elif automatic && not (isBorrowedManagedExpr locals expr) then
                            let src = allocateLocal ValType.I32
                            let dst = allocateLocal ValType.I32

                            code
                            @ [ LocalSet src ]
                            @ copyRecord rname [ LocalGet src ] pos
                            @ [ LocalSet dst ]
                            @ [ LocalGet src ]
                            @ managedReleaseCode (Ty.Record rname) pos
                            @ [ LocalGet dst ]
                        else
                            copyRecord rname code pos
                    | _ -> code

            let rec recordEqualCode
                (name: string)
                (left: WasmLocal)
                (right: WasmLocal)
                (pos: Position)
                : WasmInstruction list =
                let comparisons =
                    recordFields name pos
                    |> List.map (fun f ->
                        match f.Ty with
                        | Ty.Record sub ->
                            let lp = allocateLocal ValType.I32
                            let rp = allocateLocal ValType.I32

                            [ LocalGet left
                              Load(f.Storage, f.Offset)
                              LocalSet lp
                              LocalGet right
                              Load(f.Storage, f.Offset)
                              LocalSet rp
                              LocalGet lp
                              LocalGet rp
                              Numeric(ValType.I32, NumericOp.Equal) ]
                            @ [ IfValue(
                                    ValType.I32,
                                    [ i32 1 ],
                                    [ LocalGet lp; i32 0; Numeric(ValType.I32, NumericOp.Equal) ]
                                    @ [ IfValue(
                                            ValType.I32,
                                            [ i32 0 ],
                                            [ LocalGet rp; i32 0; Numeric(ValType.I32, NumericOp.Equal) ]
                                            @ [ IfValue(ValType.I32, [ i32 0 ], recordEqualCode sub lp rp pos) ]
                                        ) ]
                                ) ]
                        | _ ->
                            [ LocalGet left
                              Load(f.Storage, f.Offset)
                              LocalGet right
                              Load(f.Storage, f.Offset)
                              Numeric(f.Storage, NumericOp.Equal) ])

                match comparisons with
                | [] -> [ i32 1 ]
                | first :: rest ->
                    first
                    @ (rest |> List.collect (fun c -> c @ [ Numeric(ValType.I32, NumericOp.Multiply) ]))

            let intrinsicUnitDimensions (dimensions: Map<string, int>) =
                dimensions
                |> Map.toList
                |> List.map (fun (name, exponent) -> name + "^" + string exponent)
                |> String.concat ","

            let rec intrinsicTypeName (ty: Ty) =
                match ty with
                | Ty.Int -> "int"
                | Ty.UInt -> "uint"
                | Ty.Bool -> "bool"
                | Ty.Float -> "float"
                | Ty.String -> "string"
                | Ty.Void -> "void"
                | Ty.Table element -> "table<" + intrinsicTypeName element + ">"
                | Ty.Map(key, value) -> "map<" + intrinsicTypeName key + ", " + intrinsicTypeName value + ">"
                | Ty.Set element -> "set<" + intrinsicTypeName element + ">"
                | Ty.Option element -> "option<" + intrinsicTypeName element + ">"
                | Ty.Slice element -> "slice<" + intrinsicTypeName element + ">"
                | Ty.Result(okType, errorType) ->
                    "result<" + intrinsicTypeName okType + ", " + intrinsicTypeName errorType + ">"
                | Ty.Native(_, name) -> name
                | Ty.Enum(_, name) -> name
                | Ty.UserEnum name -> name
                | Ty.Record name when VariantEncoding.isLayoutName name ->
                    VariantEncoding.layoutVariant name |> Option.defaultValue name
                | Ty.Record name when VariantEncoding.isCaseName name ->
                    match VariantEncoding.caseParts name with
                    | Some(variantName, caseName) -> variantName + "." + caseName
                    | None -> name
                | Ty.Record name when ErrorEncoding.isErrorName name ->
                    ErrorEncoding.typeName name |> Option.defaultValue name
                | Ty.Record name -> Generics.genericBaseName name |> Option.defaultValue name
                | Ty.Unit(name, _, _) when name <> "" -> name
                | Ty.Unit(_, baseType, dimensions) ->
                    "unit<"
                    + intrinsicTypeName baseType
                    + (if dimensions.IsEmpty then
                           ""
                       else
                           ";" + intrinsicUnitDimensions dimensions)
                    + ">"
                | Ty.Unknown -> "?"
                | Ty.Null -> "null"

            let intrinsicTypeKind (ty: Ty) =
                match ty with
                | Ty.Int
                | Ty.UInt
                | Ty.Bool
                | Ty.Float -> "primitive"
                | Ty.String -> "string"
                | Ty.Void -> "void"
                | Ty.Table _ -> "table"
                | Ty.Map _ -> "map"
                | Ty.Set _ -> "set"
                | Ty.Option _ -> "option"
                | Ty.Slice _ -> "slice"
                | Ty.Result _ -> "result"
                | Ty.Native _ -> "native"
                | Ty.Enum _
                | Ty.UserEnum _ -> "enum"
                | Ty.Record name when VariantEncoding.isLayoutName name -> "variant"
                | Ty.Record name when VariantEncoding.isCaseName name -> "variant"
                | Ty.Record name when ErrorEncoding.isErrorName name -> "error"
                | Ty.Record _ -> "record"
                | Ty.Unit _ -> "unit"
                | Ty.Unknown -> "unknown"
                | Ty.Null -> "null"

            let intrinsicUnitBaseName (baseType: Ty) =
                match baseType with
                | Ty.Int -> "int"
                | Ty.UInt -> "uint"
                | Ty.Float -> "float"
                | other -> intrinsicTypeName other

            let evaluateIntrinsic
                (expr: Expr)
                (name: string)
                (typeArgument: TypeRef option)
                (nameArguments: string list)
                : ConstValue =
                let enumCases (ty: Ty) =
                    match ty with
                    | Ty.UserEnum enumName ->
                        syntax.Members
                        |> List.tryPick (function
                            | Enum e when e.Name = enumName -> Some e.Cases
                            | _ -> None)
                    | Ty.Enum(packageName, typeName) ->
                        packageReferenceFor packageName
                        |> Option.bind (fun reference -> packages.[reference].Enums.TryFind typeName)
                    | _ -> None

                let known =
                    [ "sizeof"
                      "alignof"
                      "fields"
                      "fieldCount"
                      "hasField"
                      "fieldType"
                      "isManaged"
                      "isRecord"
                      "isPrimitive"
                      "isEnum"
                      "variants"
                      "variantCount"
                      "hasVariant"
                      "isVariant"
                      "variantCases"
                      "variantFields"
                      "variantFieldCount"
                      "hasVariantField"
                      "variantFieldType"
                      "isUnit"
                      "unitBase"
                      "unitDimensions"
                      "typeName"
                      "typeKind" ]

                if not (known |> List.exists (ignoreCaseEquals name)) then
                    abort "E106" ("Unknown compile-time intrinsic: #" + name) expr.Span.Start

                let ty =
                    typeArgument
                    |> Option.defaultWith (fun () ->
                        abort "E110" ("Compile-time intrinsic #" + name + " requires a type argument") expr.Span.Start)
                    |> primitive expr.Span.Start

                if ty = Ty.Void then
                    abort "E104" "Compile-time type queries cannot use void" expr.Span.Start

                let requireName index =
                    if index < nameArguments.Length then
                        nameArguments.[index]
                    else
                        let count = index + 1

                        let requirement =
                            if count = 1 then
                                "a name argument"
                            else
                                string count + " name arguments"

                        abort "E110" ("Compile-time intrinsic #" + name + " requires " + requirement) expr.Span.Start

                let variantDeclaration (ty: Ty) =
                    match ty with
                    | Ty.Record layoutName when VariantEncoding.isLayoutName layoutName ->
                        VariantEncoding.layoutVariant layoutName
                        |> Option.bind (fun variantName ->
                            variantDeclarations |> List.tryFind (fun variant -> variant.Name = variantName))
                    | _ -> None

                let requireVariant () =
                    variantDeclaration ty
                    |> Option.defaultWith (fun () ->
                        abort "E105" ("#" + name + " requires a variant type") expr.Span.Start)

                let requireVariantCase (variant: VariantDeclaration) =
                    let caseName = requireName 0

                    variant.Cases
                    |> List.tryFind (fun variantCase -> variantCase.Name = caseName)
                    |> Option.defaultWith (fun () ->
                        abort "E106" ("Unknown variant case '" + caseName + "'") expr.Span.Start)

                if ignoreCaseEquals name "sizeof" then
                    match ty with
                    | Ty.Record rname -> CVInt(4 * (recordFields rname expr.Span.Start).Length)
                    | _ -> CVInt 4
                elif ignoreCaseEquals name "alignof" then
                    CVInt 4
                elif ignoreCaseEquals name "fields" then
                    match ty with
                    | Ty.Record rname when not (VariantEncoding.isLayoutName rname) ->
                        recordFields rname expr.Span.Start
                        |> List.map (fun field -> field.Name)
                        |> String.concat ","
                        |> CVString
                    | _ -> abort "E105" "#fields requires a record type" expr.Span.Start
                elif ignoreCaseEquals name "fieldCount" then
                    match ty with
                    | Ty.Record rname when not (VariantEncoding.isLayoutName rname) ->
                        CVInt((recordFields rname expr.Span.Start).Length)
                    | _ -> abort "E105" "#fieldCount requires a record type" expr.Span.Start
                elif ignoreCaseEquals name "hasField" then
                    match ty with
                    | Ty.Record rname when not (VariantEncoding.isLayoutName rname) ->
                        let fieldName = requireName 0

                        (recordFields rname expr.Span.Start)
                        |> List.exists (fun field -> field.Name = fieldName)
                        |> CVBool
                    | _ -> CVBool false
                elif ignoreCaseEquals name "fieldType" then
                    match ty with
                    | Ty.Record rname when not (VariantEncoding.isLayoutName rname) ->
                        let fieldName = requireName 0

                        match
                            (recordFields rname expr.Span.Start)
                            |> List.tryFind (fun field -> field.Name = fieldName)
                        with
                        | Some field -> CVString(format field.Ty)
                        | None -> abort "E106" ("Unknown field '" + fieldName + "'") expr.Span.Start
                    | _ -> abort "E105" "#fieldType requires a record type" expr.Span.Start
                elif ignoreCaseEquals name "isManaged" then
                    CVBool(isManaged ty)
                elif ignoreCaseEquals name "isRecord" then
                    CVBool(
                        match ty with
                        | Ty.Record name when not (VariantEncoding.isLayoutName name) -> true
                        | _ -> false
                    )
                elif ignoreCaseEquals name "isPrimitive" then
                    CVBool(
                        match ty with
                        | Ty.Int
                        | Ty.UInt
                        | Ty.Bool
                        | Ty.Float -> true
                        | _ -> false
                    )
                elif ignoreCaseEquals name "isEnum" then
                    CVBool(
                        match ty with
                        | Ty.Enum _
                        | Ty.UserEnum _ -> true
                        | _ -> false
                    )
                elif ignoreCaseEquals name "variants" then
                    match enumCases ty with
                    | Some cases -> CVString(String.concat "," cases)
                    | None -> abort "E105" "#variants requires an enum type" expr.Span.Start
                elif ignoreCaseEquals name "variantCount" then
                    match enumCases ty with
                    | Some cases -> CVInt cases.Length
                    | None -> abort "E105" "#variantCount requires an enum type" expr.Span.Start
                elif ignoreCaseEquals name "hasVariant" then
                    match enumCases ty with
                    | Some cases -> CVBool(List.contains (requireName 0) cases)
                    | None -> CVBool false
                elif ignoreCaseEquals name "isVariant" then
                    CVBool(
                        match ty with
                        | Ty.Record layoutName when VariantEncoding.isLayoutName layoutName -> true
                        | _ -> false
                    )
                elif ignoreCaseEquals name "variantCases" then
                    let variant = requireVariant ()

                    variant.Cases
                    |> List.map (fun variantCase -> variantCase.Name)
                    |> String.concat ","
                    |> CVString
                elif ignoreCaseEquals name "variantFields" then
                    let variant = requireVariant ()
                    let variantCase = requireVariantCase variant

                    variantCase.Fields |> List.map fst |> String.concat "," |> CVString
                elif ignoreCaseEquals name "variantFieldCount" then
                    let variant = requireVariant ()
                    let variantCase = requireVariantCase variant
                    CVInt variantCase.Fields.Length
                elif ignoreCaseEquals name "hasVariantField" then
                    match variantDeclaration ty with
                    | None -> CVBool false
                    | Some variant ->
                        let caseName = requireName 0

                        match variant.Cases |> List.tryFind (fun variantCase -> variantCase.Name = caseName) with
                        | None -> CVBool false
                        | Some variantCase ->
                            let fieldName = requireName 1

                            variantCase.Fields |> List.exists (fun (name, _) -> name = fieldName) |> CVBool
                elif ignoreCaseEquals name "variantFieldType" then
                    let variant = requireVariant ()
                    let variantCase = requireVariantCase variant
                    let fieldName = requireName 1

                    match variantCase.Fields |> List.tryFind (fun (name, _) -> name = fieldName) with
                    | Some(_, fieldType) -> CVString(format (primitive expr.Span.Start fieldType))
                    | None -> abort "E106" ("Unknown variant field '" + fieldName + "'") expr.Span.Start
                elif ignoreCaseEquals name "isUnit" then
                    CVBool(
                        match ty with
                        | Ty.Unit _ -> true
                        | _ -> false
                    )
                elif ignoreCaseEquals name "unitBase" then
                    match ty with
                    | Ty.Unit(_, baseType, _) -> CVString(intrinsicUnitBaseName baseType)
                    | _ -> abort "E105" "#unitBase requires a unit type" expr.Span.Start
                elif ignoreCaseEquals name "unitDimensions" then
                    match ty with
                    | Ty.Unit(_, _, dimensions) -> CVString(intrinsicUnitDimensions dimensions)
                    | _ -> abort "E105" "#unitDimensions requires a unit type" expr.Span.Start
                elif ignoreCaseEquals name "typeName" then
                    CVString(intrinsicTypeName ty)
                elif ignoreCaseEquals name "typeKind" then
                    CVString(intrinsicTypeKind ty)
                else
                    abort "E106" ("Unknown compile-time intrinsic: #" + name) expr.Span.Start

            let rec tryConstEvalAt depth (expr: Expr) : ConstValue option =
                if depth > 32 then
                    None
                else
                    match expr.Kind with
                    | Integer n -> Some(CVInt n)
                    | UnsignedInteger n -> Some(CVUInt n)
                    | Boolean b -> Some(CVBool b)
                    | Float f -> Some(CVFloat f)
                    | Text s -> Some(CVString s)
                    | Name n -> Map.tryFind n knownConsts.Value
                    | Unary("-", operand) ->
                        tryConstEvalAt (depth + 1) operand
                        |> Option.bind (function
                            | CVInt n when n <> System.Int32.MinValue -> Some(CVInt(-n))
                            | CVUInt n when uncheckedArithmetic -> Some(CVUInt(0u - n))
                            | CVUInt n when n = 0u -> Some(CVUInt 0u)
                            | CVFloat f -> Some(CVFloat(-f))
                            | _ -> None)
                    | Unary("!", operand) ->
                        tryConstEvalAt (depth + 1) operand
                        |> Option.bind (function
                            | CVBool b -> Some(CVBool(not b))
                            | _ -> None)
                    | Unary("~", operand) ->
                        tryConstEvalAt (depth + 1) operand
                        |> Option.bind (function
                            | CVInt n -> Some(CVInt(~~~n))
                            | CVUInt n -> Some(CVUInt(~~~n))
                            | _ -> None)
                    | Call({ Kind = Name name }, [ argument ]) when
                        ignoreCaseEquals name "uint" || ignoreCaseEquals name "u32"
                        ->
                        tryConstEvalAt (depth + 1) argument
                        |> Option.bind (function
                            | CVInt n -> Some(CVUInt(uint32 n))
                            | CVUInt n -> Some(CVUInt n)
                            | _ -> None)
                    | Call({ Kind = Name name }, [ argument ]) when ignoreCaseEquals name "int" ->
                        tryConstEvalAt (depth + 1) argument
                        |> Option.bind (function
                            | CVInt n -> Some(CVInt n)
                            | CVUInt n -> Some(CVInt(int n))
                            | _ -> None)
                    | Binary(op, left, right) ->
                        match tryConstEvalAt (depth + 1) left, tryConstEvalAt (depth + 1) right with
                        | Some a, Some b -> evalConstBinary op a b
                        | _ -> None
                    | Intrinsic(name, typeArgument, nameArguments) ->
                        evaluateIntrinsic expr name typeArgument nameArguments |> Some
                    | _ -> None

            and tryConstEval expr = tryConstEvalAt 0 expr

            and evalConstBinary op a b =
                let checkedInt (result: int64) =
                    if result > int64 System.Int32.MaxValue || result < int64 System.Int32.MinValue then
                        None
                    else
                        Some(CVInt(int result))

                match tryUnsignedPair a b with
                | Some(x, y) -> evalUnsignedBinary uncheckedArithmetic op x y
                | None ->
                    match a, b with
                    | CVInt x, CVInt y ->
                        match op with
                        | "+" -> checkedInt (int64 x + int64 y)
                        | "-" -> checkedInt (int64 x - int64 y)
                        | "*" -> checkedInt (int64 x * int64 y)
                        | "+%"
                        | "-%"
                        | "*%" -> wrappingIntBinary op x y
                        | "+|"
                        | "-|"
                        | "*|" -> saturatingIntBinary op x y
                        | "/" ->
                            if y = 0 || (x = System.Int32.MinValue && y = -1) then
                                None
                            else
                                Some(CVInt(x / y))
                        | "%" -> if y = 0 then None else Some(CVInt(x % y))
                        | "&" -> Some(CVInt(x &&& y))
                        | "|" -> Some(CVInt(x ||| y))
                        | "^" -> Some(CVInt(x ^^^ y))
                        | "<<" -> if y >= 0 && y <= 31 then Some(CVInt(x <<< y)) else None
                        | ">>" -> if y >= 0 && y <= 31 then Some(CVInt(x >>> y)) else None
                        | ">>>" ->
                            if y >= 0 && y <= 31 then
                                Some(CVInt(int (uint32 x >>> y)))
                            else
                                None
                        | "==" -> Some(CVBool(x = y))
                        | "!=" -> Some(CVBool(x <> y))
                        | "<" -> Some(CVBool(x < y))
                        | ">" -> Some(CVBool(x > y))
                        | "<=" -> Some(CVBool(x <= y))
                        | ">=" -> Some(CVBool(x >= y))
                        | _ -> None
                    | CVFloat x, CVFloat y ->
                        match op with
                        | "+" -> Some(CVFloat(x + y))
                        | "-" -> Some(CVFloat(x - y))
                        | "*" -> Some(CVFloat(x * y))
                        | "/" -> Some(CVFloat(x / y))
                        // Keep float equality out of constant folding so the
                        // E115 direct-comparison check still sees the expression.
                        | "=="
                        | "!=" -> None
                        | "<" -> Some(CVBool(x < y))
                        | ">" -> Some(CVBool(x > y))
                        | "<=" -> Some(CVBool(x <= y))
                        | ">=" -> Some(CVBool(x >= y))
                        | _ -> None
                    | CVBool x, CVBool y ->
                        match op with
                        | "&&" -> Some(CVBool(x && y))
                        | "||" -> Some(CVBool(x || y))
                        | "==" -> Some(CVBool(x = y))
                        | "!=" -> Some(CVBool(x <> y))
                        | _ -> None
                    | CVString x, CVString y ->
                        match op with
                        | "+" -> Some(CVString(x + y))
                        | "==" -> Some(CVBool(x = y))
                        | "!=" -> Some(CVBool(x <> y))
                        | _ -> None
                    | _ -> None

            let constOutput cv =
                match cv with
                | CVInt n -> Ty.Int, [ i32 n ]
                | CVUInt n -> Ty.UInt, [ i32 (int n) ]
                | CVBool b -> Ty.Bool, [ i32 (if b then 1 else 0) ]
                | CVFloat f -> Ty.Float, [ Constant(WasmConstant.F32 f) ]
                | CVString s -> Ty.String, [ i32 (stringLiteral s) ]

            let constValueType cv =
                match cv with
                | CVInt _ -> Ty.Int
                | CVUInt _ -> Ty.UInt
                | CVBool _ -> Ty.Bool
                | CVFloat _ -> Ty.Float
                | CVString _ -> Ty.String

            // Dead-branch elimination keeps source markers so every statement
            // stays mapped; only the executable instructions are dropped.
            let markersOf code =
                code
                |> List.filter (function
                    | SourcePoint _
                    | SourceFile _ -> true
                    | _ -> false)

            let nonNullLocals: System.Collections.Generic.HashSet<int> =
                System.Collections.Generic.HashSet<int>()

            let pendingLoopLabel: string option ref = ref None

            let optionSafeNames =
                System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)

            let divisorSafeNames =
                System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)

            let safeSliceBounds = System.Collections.Generic.HashSet<int * string>()
            let safeTableBounds = System.Collections.Generic.HashSet<int * string>()

            let invalidateTableBoundsForStatement (statement: Statement) =
                match statement.Kind with
                | Assignment({ Kind = Name name }, _)
                | CompoundAssignment({ Kind = Name name }, _, _)
                | Variable(name, _, _)
                | StatementKind.Constant(name, _, _) ->
                    safeTableBounds.RemoveWhere(fun (_, indexName) -> indexName = name) |> ignore
                | _ -> ()

            let provenTableBounds (locals: Map<string, WasmLocal * Ty>) (condition: Expr) =
                ForgeRanges.tableBounds condition
                |> List.choose (fun (indexName, tableName) ->
                    match Map.tryFind indexName locals, Map.tryFind tableName locals with
                    | Some(_, Ty.Int), Some(tableLocal, Ty.Table _) -> Some(tableLocal.Index, indexName)
                    | _ -> None)

            let provenSliceBounds (locals: Map<string, WasmLocal * Ty>) (condition: Expr) =
                ForgeRanges.tableBounds condition
                |> List.choose (fun (indexName, sliceName) ->
                    match Map.tryFind indexName locals, Map.tryFind sliceName locals with
                    | Some(_, Ty.Int), Some((sliceLocal: WasmLocal), Ty.Slice _) when
                        scalarizedSlices.ContainsKey sliceLocal.Index
                        ->
                        Some(sliceLocal.Index, indexName)
                    | _ -> None)

            let mutable inlineDepth = 0

            let daoAspectList =
                syntax.Members
                |> List.choose (function
                    | Aspect aspect -> Some(aspect.Name, aspect)
                    | _ -> None)

            for (_, group) in daoAspectList |> List.groupBy fst do
                if group.Length > 1 then
                    abort "E235" ("Duplicate DAOP aspect or contract: " + fst group.[1]) (snd group.[1]).Span.Start

            let daoAspects = daoAspectList |> Map.ofList

            let functionDeclarations =
                syntax.Members
                |> List.choose (function
                    | Function functionDecl -> Some(functionDecl.Name, functionDecl)
                    | _ -> None)
                |> Map.ofList

            let moduleFunctionDeclarations =
                packages
                |> Map.toList
                |> List.collect (fun (reference, package) ->
                    match package.Module with
                    | Some moduleInfo ->
                        moduleInfo.Syntax.Members
                        |> List.choose (function
                            | Function functionDecl when importHasName imported reference functionDecl.Name ->
                                Some(functionDecl.Name, functionDecl)
                            | _ -> None)
                    | None -> [])
                |> List.groupBy fst
                |> List.choose (fun (name, group) ->
                    if group.Length = 1 then
                        Some(name, snd group.Head)
                    else
                        None)
                |> Map.ofList

            let moduleFunctionReferences =
                packages
                |> Map.toList
                |> List.collect (fun (reference, package) ->
                    match package.Module with
                    | Some moduleInfo ->
                        moduleInfo.Syntax.Members
                        |> List.choose (function
                            | Function functionDecl when importHasName imported reference functionDecl.Name ->
                                Some(functionDecl.Name, reference)
                            | _ -> None)
                    | None -> [])
                |> List.groupBy fst
                |> List.choose (fun (name, group) ->
                    if group.Length = 1 then
                        Some(name, snd group.Head)
                    else
                        None)
                |> Map.ofList

            let moduleFunctionContexts =
                moduleFunctionReferences
                |> Map.map (fun _ reference ->
                    match packages.[reference].Module with
                    | Some moduleInfo ->
                        defaultArg moduleInfo.Ownership programOwnershipMode,
                        hasUncheckedArithmeticDirective moduleInfo.Syntax,
                        hasUncheckedTablesDirective moduleInfo.Syntax,
                        (moduleInfo.Syntax.Members
                         |> List.exists (function
                             | State _ -> true
                             | _ -> false))
                    | None -> programOwnershipMode, false, false, false)

            let allModuleFunctionDeclarations =
                packages
                |> Map.toList
                |> List.collect (fun (_, package) ->
                    match package.Module with
                    | Some moduleInfo ->
                        moduleInfo.Syntax.Members
                        |> List.choose (function
                            | Function functionDecl -> Some(functionDecl.Name, functionDecl)
                            | _ -> None)
                    | None -> [])
                |> List.groupBy fst
                |> List.choose (fun (name, group) ->
                    if group.Length = 1 then
                        Some(name, snd group.Head)
                    else
                        None)
                |> Map.ofList

            let packageFunctionDeclarations =
                packages
                |> Map.toList
                |> List.collect (fun (reference, package) ->
                    if package.Module.IsNone then
                        package.UserFunctions
                        |> List.choose (fun functionDecl ->
                            if importHasName imported reference functionDecl.Name then
                                Some(functionDecl.Name, (reference, functionDecl))
                            else
                                None)
                    else
                        [])
                |> List.groupBy fst
                |> List.choose (fun (name, group) ->
                    if group.Length = 1 then
                        Some(name, snd group.Head)
                    else
                        None)
                |> Map.ofList

            let packageFunctionContexts =
                packageFunctionDeclarations
                |> Map.map (fun _ (reference, _) ->
                    let package = packages.[reference]

                    let mode =
                        package.Module
                        |> Option.bind (fun moduleInfo -> moduleInfo.Ownership)
                        |> Option.defaultValue programOwnershipMode

                    let unchecked =
                        match package.Module with
                        | Some moduleInfo -> hasUncheckedArithmeticDirective moduleInfo.Syntax
                        | None -> hasUncheckedArithmeticDirective { Members = package.Imports }

                    let tables =
                        match package.Module with
                        | Some moduleInfo -> hasUncheckedTablesDirective moduleInfo.Syntax
                        | None -> hasUncheckedTablesDirective { Members = package.Imports }

                    let hasState =
                        match package.Module with
                        | Some moduleInfo ->
                            moduleInfo.Syntax.Members
                            |> List.exists (function
                                | State _ -> true
                                | _ -> false)
                        | None -> false

                    mode, unchecked, tables, hasState)

            let allPackageFunctionDeclarations =
                packages
                |> Map.toList
                |> List.collect (fun (reference, package) ->
                    package.UserFunctions
                    |> List.map (fun functionDecl -> functionDecl.Name, (reference, functionDecl)))
                |> List.groupBy fst
                |> List.choose (fun (name, group) ->
                    if group.Length = 1 then
                        Some(name, snd group.Head)
                    else
                        None)
                |> Map.ofList

            let isIgnoredPureBuiltin (expr: Expr) =
                let pureName (name: string) =
                    let lowered = name.ToLowerInvariant()
                    lowered = "sqrt" || lowered = "bytelength" || lowered = "vec2add"

                match expr.Kind with
                | Call({ Kind = Name name }, _) when pureName name && not (Map.containsKey name signatures) -> true
                | ColonCall({ Kind = Name _ }, name, _) when pureName name -> true
                | _ -> false

            let rec loopBreaksOut (statements: Statement list) =
                statements
                |> List.exists (fun statement ->
                    match statement.Kind with
                    | Break
                    | BreakLabel _ -> true
                    | Variable(_, _, initial) -> initial |> Option.exists (expressionBreaksOut)
                    | StatementKind.Constant(_, _, initial) -> expressionBreaksOut initial
                    | Assignment(target, value)
                    | CompoundAssignment(target, _, value) -> expressionBreaksOut target || expressionBreaksOut value
                    | ExpressionStatement expr -> expressionBreaksOut expr
                    | Return(Some expr) -> expressionBreaksOut expr
                    | Return None -> false
                    | If(condition, yes, no) -> expressionBreaksOut condition || loopBreaksOut yes || loopBreaksOut no
                    | Switch(discriminant, cases, defaultBody) ->
                        expressionBreaksOut discriminant
                        || (cases |> List.exists (fun case -> loopBreaksOut case.Arm))
                        || (defaultBody |> Option.exists loopBreaksOut)
                    | Labeled(_, inner) -> loopBreaksOut [ inner ]
                    | DaoWrapped(_, _, inner) -> loopBreaksOut [ inner ]
                    | Defer body -> loopBreaksOut body
                    | While _
                    | For _
                    | ForIn _
                    | ForRange _ -> false
                    | _ -> false)

            and expressionBreaksOut (expr: Expr) =
                let any = List.exists expressionBreaksOut

                match expr.Kind with
                | Coalesce(left, fallback) -> expressionBreaksOut left || expressionBreaksOut fallback
                | OrElseControl(left, body) -> expressionBreaksOut left || loopBreaksOut body
                | ErrorPropagation(inner) -> expressionBreaksOut inner
                | RangeSlice(receiver, startIndex, endIndex, _) ->
                    expressionBreaksOut receiver
                    || (startIndex |> Option.exists expressionBreaksOut)
                    || (endIndex |> Option.exists expressionBreaksOut)
                | Member(receiver, _) -> expressionBreaksOut receiver
                | OptionalMember(receiver, _) -> expressionBreaksOut receiver
                | TypeApplication(target, _) -> expressionBreaksOut target
                | Call(callee, arguments) -> expressionBreaksOut callee || any arguments
                | ColonCall(receiver, _, arguments) -> expressionBreaksOut receiver || any arguments
                | OptionalColonCall(receiver, _, arguments) -> expressionBreaksOut receiver || any arguments
                | Table elements -> any elements
                | Binary(_, left, right) -> expressionBreaksOut left || expressionBreaksOut right
                | Unary(_, operand) -> expressionBreaksOut operand
                | Interpolated parts ->
                    parts
                    |> List.exists (function
                        | HolePart hole -> expressionBreaksOut hole
                        | LiteralPart _ -> false)
                | IfExpression(condition, yes, no) -> any [ condition; yes; no ]
                | SwitchExpression(discriminant, cases, defaultArm) ->
                    expressionBreaksOut discriminant
                    || (cases
                        |> List.exists (fun case -> any case.Values || expressionBreaksOut case.Arm))
                    || (defaultArm |> Option.exists expressionBreaksOut)
                | RecordLiteral(_, fields) -> fields |> List.exists (snd >> expressionBreaksOut)
                | Lambda(_, body) -> expressionBreaksOut body
                | LabeledBlock(_, body) -> loopBreaksOut body
                | DaoReset(receiver, _) -> expressionBreaksOut receiver
                | Integer _
                | UnsignedInteger _
                | Float _
                | Text _
                | Boolean _
                | Null
                | Name _
                | Intrinsic _
                | PipeVariant _ -> false

            let rec loopAllocationPosition (statements: Statement list) =
                let rec isStringish (expr: Expr) =
                    match expr.Kind with
                    | Text _ -> true
                    | Interpolated _ -> true
                    | Binary("+", left, right) -> isStringish left || isStringish right
                    | _ -> false

                let rec expr (value: Expr) =
                    match value.Kind with
                    | Interpolated _ -> Some value.Span.Start
                    | Binary("+", left, right) when isStringish left || isStringish right -> Some value.Span.Start
                    | ColonCall(receiver, methodName, args) when
                        ignoreCaseEquals methodName "Append" || ignoreCaseEquals methodName "Resize"
                        ->
                        Some value.Span.Start
                    | Member(receiver, _) -> expr receiver
                    | OptionalMember(receiver, _) -> expr receiver
                    | Call(callee, args) -> expr callee |> Option.orElseWith (fun () -> args |> List.tryPick expr)
                    | ColonCall(receiver, _, args) ->
                        expr receiver |> Option.orElseWith (fun () -> args |> List.tryPick expr)
                    | OptionalColonCall(receiver, _, args) ->
                        expr receiver |> Option.orElseWith (fun () -> args |> List.tryPick expr)
                    | Table elements -> elements |> List.tryPick expr
                    | Binary(_, left, right) -> expr left |> Option.orElseWith (fun () -> expr right)
                    | Unary(_, operand) -> expr operand
                    | IfExpression(condition, yes, no) ->
                        expr condition
                        |> Option.orElseWith (fun () -> expr yes)
                        |> Option.orElseWith (fun () -> expr no)
                    | SwitchExpression(discriminant, cases, defaultArm) ->
                        expr discriminant
                        |> Option.orElseWith (fun () ->
                            cases
                            |> List.tryPick (fun case ->
                                case.Values |> List.tryPick expr |> Option.orElseWith (fun () -> expr case.Arm)))
                        |> Option.orElseWith (fun () -> defaultArm |> Option.bind expr)
                    | RecordLiteral(_, fields) -> fields |> List.tryPick (fun (_, fieldValue) -> expr fieldValue)
                    | Lambda(_, body) -> expr body
                    | Coalesce(left, fallback) -> expr left |> Option.orElseWith (fun () -> expr fallback)
                    | OrElseControl(left, body) -> expr left |> Option.orElseWith (fun () -> statements' body)
                    | ErrorPropagation(inner) -> expr inner
                    | RangeSlice(receiver, startIndex, endIndex, _) ->
                        expr receiver
                        |> Option.orElseWith (fun () -> startIndex |> Option.bind expr)
                        |> Option.orElseWith (fun () -> endIndex |> Option.bind expr)
                    | LabeledBlock(_, body) -> statements' body
                    | _ -> None

                and statement (item: Statement) =
                    match item.Kind with
                    | Variable(_, _, initial) -> initial |> Option.bind expr
                    | StatementKind.Constant(_, _, initial) -> expr initial
                    | Assignment(target, value)
                    | CompoundAssignment(target, _, value) -> expr target |> Option.orElseWith (fun () -> expr value)
                    | ExpressionStatement value -> expr value
                    | Return value -> value |> Option.bind expr
                    | If(condition, yes, no) ->
                        expr condition
                        |> Option.orElseWith (fun () -> statements' yes)
                        |> Option.orElseWith (fun () -> statements' no)
                    | While(condition, body) -> expr condition |> Option.orElseWith (fun () -> statements' body)
                    | For(initial, condition, increment, body) ->
                        statement initial
                        |> Option.orElseWith (fun () -> expr condition)
                        |> Option.orElseWith (fun () -> statement increment)
                        |> Option.orElseWith (fun () -> statements' body)
                    | ForIn(_, _, collection, body) ->
                        expr collection |> Option.orElseWith (fun () -> statements' body)
                    | ForRange(_, startValue, finishValue, _, body) ->
                        expr startValue
                        |> Option.orElseWith (fun () -> expr finishValue)
                        |> Option.orElseWith (fun () -> statements' body)
                    | DaoWrapped(_, _, inner) -> statement inner
                    | Switch(discriminant, cases, defaultBody) ->
                        expr discriminant
                        |> Option.orElseWith (fun () ->
                            cases
                            |> List.tryPick (fun case ->
                                case.Values
                                |> List.tryPick expr
                                |> Option.orElseWith (fun () -> statements' case.Arm)))
                        |> Option.orElseWith (fun () -> defaultBody |> Option.bind statements')
                    | Labeled(_, inner) -> statement inner
                    | BreakLabel(_, value) -> value |> Option.bind expr
                    | Defer body -> statements' body
                    | _ -> None

                and statements' (items: Statement list) = items |> List.tryPick statement

                statements' statements

            let loopRecordCopyPosition (statements: Statement list) =
                let candidates = ResizeArray<string * Position>()

                let rec collect (items: Statement list) =
                    for item in items do
                        match item.Kind with
                        | Variable(name, typeRef, Some initial)
                        | StatementKind.Constant(name, typeRef, initial) ->
                            (match initial.Kind, primitive item.Span.Start typeRef with
                             | ColonCall({ Kind = Name _ }, methodName, [ _ ]), Ty.Record _ when
                                 ignoreCaseEquals methodName "Get"
                                 ->
                                 candidates.Add(name, item.Span.Start)
                             | _ -> ())
                        | _ -> ()

                        match item.Kind with
                        | If(_, yes, no) ->
                            collect yes
                            collect no
                        | While(_, body)
                        | ForIn(_, _, _, body) -> collect body
                        | ForRange(_, _, _, _, body) -> collect body
                        | For(initial, _, increment, body) ->
                            collect [ initial ]
                            collect [ increment ]
                            collect body
                        | Switch(_, cases, defaultBody) ->
                            for case in cases do
                                collect case.Arm

                            defaultBody |> Option.iter collect
                        | Labeled(_, inner)
                        | DaoWrapped(_, _, inner) -> collect [ inner ]
                        | Defer body -> collect body
                        | _ -> ()

                let rec usesName (target: string) (expr: Expr) =
                    match expr.Kind with
                    | Name name -> name = target
                    | Member(receiver, _) -> usesName target receiver
                    | OptionalMember(receiver, _) -> usesName target receiver
                    | Call(callee, args) -> usesName target callee || args |> List.exists (usesName target)
                    | ColonCall(receiver, _, args) -> usesName target receiver || args |> List.exists (usesName target)
                    | OptionalColonCall(receiver, _, args) ->
                        usesName target receiver || args |> List.exists (usesName target)
                    | Table elements -> elements |> List.exists (usesName target)
                    | Binary(_, left, right) -> usesName target left || usesName target right
                    | Unary(_, operand) -> usesName target operand
                    | Interpolated parts ->
                        parts
                        |> List.exists (function
                            | HolePart hole -> usesName target hole
                            | LiteralPart _ -> false)
                    | IfExpression(condition, yes, no) ->
                        usesName target condition || usesName target yes || usesName target no
                    | SwitchExpression(discriminant, cases, defaultArm) ->
                        usesName target discriminant
                        || cases
                           |> List.exists (fun case ->
                               List.exists (usesName target) case.Values || usesName target case.Arm)
                        || defaultArm |> Option.exists (usesName target)
                    | RecordLiteral(_, fields) -> fields |> List.exists (snd >> usesName target)
                    | Lambda(_, body) -> usesName target body
                    | Coalesce(left, fallback) -> usesName target left || usesName target fallback
                    | OrElseControl(left, body) -> usesName target left || statementsUseName target body
                    | ErrorPropagation(inner) -> usesName target inner
                    | RangeSlice(receiver, startIndex, endIndex, _) ->
                        usesName target receiver
                        || (startIndex |> Option.exists (usesName target))
                        || (endIndex |> Option.exists (usesName target))
                    | LabeledBlock(_, body) -> statementsUseName target body
                    | _ -> false

                and exprOnlyFieldReads (target: string) (expr: Expr) =
                    match expr.Kind with
                    | Member({ Kind = Name name }, _) when name = target -> true
                    | Name name -> name <> target
                    | Member(receiver, _) -> exprOnlyFieldReads target receiver
                    | OptionalMember(receiver, _) -> exprOnlyFieldReads target receiver
                    | Call(callee, args) ->
                        exprOnlyFieldReads target callee
                        && args |> List.forall (exprOnlyFieldReads target)
                    | ColonCall(receiver, _, args) ->
                        exprOnlyFieldReads target receiver
                        && args |> List.forall (exprOnlyFieldReads target)
                    | OptionalColonCall(receiver, _, args) ->
                        exprOnlyFieldReads target receiver
                        && args |> List.forall (exprOnlyFieldReads target)
                    | Table elements -> elements |> List.forall (exprOnlyFieldReads target)
                    | Binary(_, left, right) -> exprOnlyFieldReads target left && exprOnlyFieldReads target right
                    | Unary(_, operand) -> exprOnlyFieldReads target operand
                    | Interpolated parts ->
                        parts
                        |> List.forall (function
                            | HolePart hole -> exprOnlyFieldReads target hole
                            | LiteralPart _ -> true)
                    | IfExpression(condition, yes, no) ->
                        exprOnlyFieldReads target condition
                        && exprOnlyFieldReads target yes
                        && exprOnlyFieldReads target no
                    | SwitchExpression(discriminant, cases, defaultArm) ->
                        exprOnlyFieldReads target discriminant
                        && (cases
                            |> List.forall (fun case ->
                                List.forall (exprOnlyFieldReads target) case.Values
                                && exprOnlyFieldReads target case.Arm))
                        && (defaultArm |> Option.forall (exprOnlyFieldReads target))
                    | RecordLiteral(_, fields) -> fields |> List.forall (snd >> exprOnlyFieldReads target)
                    | Lambda(_, body) -> exprOnlyFieldReads target body
                    | Coalesce(left, fallback) -> exprOnlyFieldReads target left && exprOnlyFieldReads target fallback
                    | OrElseControl(left, body) ->
                        exprOnlyFieldReads target left && statementsOnlyFieldReads target body
                    | ErrorPropagation(inner) -> exprOnlyFieldReads target inner
                    | RangeSlice(receiver, startIndex, endIndex, _) ->
                        exprOnlyFieldReads target receiver
                        && (startIndex |> Option.forall (exprOnlyFieldReads target))
                        && (endIndex |> Option.forall (exprOnlyFieldReads target))
                    | LabeledBlock(_, body) -> statementsOnlyFieldReads target body
                    | _ -> true

                and statementOnlyFieldReads (target: string) (item: Statement) =
                    match item.Kind with
                    | Variable(name, _, initial) ->
                        if name = target then
                            true
                        else
                            initial |> Option.forall (exprOnlyFieldReads target)
                    | StatementKind.Constant(name, _, initial) ->
                        if name = target then
                            true
                        else
                            exprOnlyFieldReads target initial
                    | Assignment(targetExpr, value)
                    | CompoundAssignment(targetExpr, _, value) ->
                        not (usesName target targetExpr)
                        && exprOnlyFieldReads target targetExpr
                        && exprOnlyFieldReads target value
                    | ExpressionStatement expr -> exprOnlyFieldReads target expr
                    | Return value -> value |> Option.forall (exprOnlyFieldReads target)
                    | If(condition, yes, no) ->
                        exprOnlyFieldReads target condition
                        && statementsOnlyFieldReads target yes
                        && statementsOnlyFieldReads target no
                    | While(condition, body) ->
                        exprOnlyFieldReads target condition && statementsOnlyFieldReads target body
                    | For(initial, condition, increment, body) ->
                        statementOnlyFieldReads target initial
                        && exprOnlyFieldReads target condition
                        && statementOnlyFieldReads target increment
                        && statementsOnlyFieldReads target body
                    | ForIn(_, _, collection, body) ->
                        exprOnlyFieldReads target collection && statementsOnlyFieldReads target body
                    | ForRange(_, startValue, finishValue, _, body) ->
                        exprOnlyFieldReads target startValue
                        && exprOnlyFieldReads target finishValue
                        && statementsOnlyFieldReads target body
                    | DaoWrapped(_, _, inner) -> statementOnlyFieldReads target inner
                    | Switch(discriminant, cases, defaultBody) ->
                        exprOnlyFieldReads target discriminant
                        && (cases
                            |> List.forall (fun case ->
                                List.forall (exprOnlyFieldReads target) case.Values
                                && statementsOnlyFieldReads target case.Arm))
                        && (defaultBody |> Option.forall (statementsOnlyFieldReads target))
                    | Labeled(_, inner) -> statementOnlyFieldReads target inner
                    | BreakLabel(_, value) -> value |> Option.forall (exprOnlyFieldReads target)
                    | Defer body -> statementsOnlyFieldReads target body
                    | Break
                    | Continue
                    | ContinueLabel _ -> true

                and statementsOnlyFieldReads (target: string) (items: Statement list) =
                    items |> List.forall (statementOnlyFieldReads target)

                and statementsUseName (target: string) (items: Statement list) =
                    items
                    |> List.exists (fun item ->
                        match item.Kind with
                        | Variable(name, _, initial) -> name = target || (initial |> Option.exists (usesName target))
                        | StatementKind.Constant(name, _, initial) -> name = target || usesName target initial
                        | Assignment(t, v)
                        | CompoundAssignment(t, _, v) -> usesName target t || usesName target v
                        | ExpressionStatement e -> usesName target e
                        | Return(Some e) -> usesName target e
                        | Return None -> false
                        | If(cond, y, n) ->
                            usesName target cond || statementsUseName target y || statementsUseName target n
                        | While(cond, b) -> usesName target cond || statementsUseName target b
                        | For(i, c, inc, b) ->
                            statementsUseName target [ i ]
                            || usesName target c
                            || statementsUseName target [ inc ]
                            || statementsUseName target b
                        | ForIn(_, _, c, b) -> usesName target c || statementsUseName target b
                        | ForRange(_, startValue, finishValue, _, b) ->
                            usesName target startValue
                            || usesName target finishValue
                            || statementsUseName target b
                        | Switch(d, cases, def) ->
                            usesName target d
                            || cases
                               |> List.exists (fun case ->
                                   List.exists (usesName target) case.Values || statementsUseName target case.Arm)
                            || def |> Option.exists (statementsUseName target)
                        | Labeled(_, inner)
                        | DaoWrapped(_, _, inner) -> statementsUseName target [ inner ]
                        | Defer body -> statementsUseName target body
                        | BreakLabel(_, Some v) -> usesName target v
                        | _ -> false)

                collect statements

                candidates
                |> Seq.tryPick (fun (name, position) ->
                    if statementsOnlyFieldReads name statements then
                        Some position
                    else
                        None)

            let validateLoopRecordCopy (body: Statement list) =
                if owner.IsNone then
                    match loopRecordCopyPosition body with
                    | Some position ->
                        abort
                            "E250"
                            "Avoid copying a whole record inside a loop when only fields are read; use GetView or table[i].field"
                            position
                    | None -> ()

            let usedDaoAspectNames =
                System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)

            let rec collectDaoBindingNames (binding: DaoBinding) =
                match binding with
                | DaoAspectName name
                | DaoAspectList [ name ] -> usedDaoAspectNames.Add name |> ignore
                | DaoAspectList names -> names |> List.iter (fun name -> usedDaoAspectNames.Add name |> ignore)
                | DaoGroup(aspectName, _, _) -> usedDaoAspectNames.Add aspectName |> ignore
                | DaoAdd(left, aspectName) ->
                    collectDaoBindingNames left
                    usedDaoAspectNames.Add aspectName |> ignore
                | DaoRemove(left, _)
                | DaoConditional(left, _)
                | DaoUnionTarget(left, _, _) -> collectDaoBindingNames left

            for memberSyntax in syntax.Members do
                match memberSyntax with
                | Function functionDecl ->
                    for parameter in functionDecl.Parameters do
                        parameter.Dao |> Option.iter collectDaoBindingNames
                | _ -> ()

            for KeyValue(name, aspect) in daoAspects do
                if aspect.Advices.IsEmpty then
                    abort "E021" "A DAOP aspect must contain at least one advice block" aspect.Span.Start

                match aspect.Advices |> List.tryFind (fun advice -> advice.Body.IsEmpty) with
                | Some emptyAdvice -> abort "E021" "A DAOP advice block must not be empty" emptyAdvice.Span.Start
                | None -> ()

                if Map.containsKey name signatures then
                    abort "E235" ("DAOP aspect name conflicts with function: " + name) aspect.Span.Start

                if owner.IsNone && not (usedDaoAspectNames.Contains name) then
                    abort "E230" ("DAOP aspect '" + name + "' is never applied by a !: contract") aspect.Span.Start

            let daoBindings =
                System.Collections.Generic.Dictionary<string, DaoParameterBinding>(System.StringComparer.Ordinal)

            let mutable daoProceed: DaoProceedContext option = None

            let mutable weaveDaoForward
                : (Map<string, WasmLocal * Ty> *
                  Position *
                  string *
                  DaoOperation *
                  Ty *
                  WasmInstruction list *
                  WasmInstruction list option)
                      -> Ty * WasmInstruction list =
                fun _ -> abort "E234" "DAOP weaving was not initialized" { Line = 1; Column = 1 }

            let daoMarkerInfo (name: string) =
                if not (name.StartsWith("$daop$", System.StringComparison.Ordinal)) then
                    None
                else
                    let rest = name.Substring("$daop$".Length)
                    let separator = rest.IndexOf('$')

                    if separator <= 0 || separator >= rest.Length - 1 then
                        None
                    else
                        let operationName = rest.Substring(0, separator)
                        let tableName = rest.Substring(separator + 1)

                        let operation =
                            match operationName with
                            | "Read" -> Some Read
                            | "Write" -> Some Write
                            | "Append" -> Some Append
                            | "Resize" -> Some Resize
                            | "Iterate" -> Some Iterate
                            | "Remove" -> Some Remove
                            | "Find" -> Some Find
                            | "Copy" -> Some Copy
                            | "Filter" -> Some Filter
                            | "Slice" -> Some Slice
                            | _ -> None

                        operation |> Option.map (fun operation -> operation, tableName)

            let daoOperationName (operation: DaoOperation) =
                match operation with
                | Read -> "Read"
                | Write -> "Write"
                | Append -> "Append"
                | Remove -> "Remove"
                | Resize -> "Resize"
                | Iterate -> "Iterate"
                | ForEach -> "ForEach"
                | Filter -> "Filter"
                | Find -> "Find"
                | Slice -> "Slice"
                | Copy -> "Copy"
                | UnknownOperation name -> name

            let daoOperationSupported (operation: DaoOperation) =
                match operation with
                | Read
                | Write
                | Append
                | Remove
                | Resize
                | Iterate
                | ForEach
                | Find
                | Copy
                | Filter
                | Slice -> true
                | UnknownOperation _ -> false

            let rec daoContainsReturn (statements: Statement list) =
                let rec expressionHasReturn (expr: Expr) =
                    match expr.Kind with
                    | Call(callee, args) -> expressionHasReturn callee || List.exists expressionHasReturn args
                    | ColonCall(receiver, _, args) ->
                        expressionHasReturn receiver || List.exists expressionHasReturn args
                    | Member(receiver, _) -> expressionHasReturn receiver
                    | OptionalMember(receiver, _) -> expressionHasReturn receiver
                    | OptionalColonCall(receiver, _, args) ->
                        expressionHasReturn receiver || List.exists expressionHasReturn args
                    | Table elements -> List.exists expressionHasReturn elements
                    | Binary(_, left, right) -> expressionHasReturn left || expressionHasReturn right
                    | Unary(_, operand) -> expressionHasReturn operand
                    | Interpolated parts ->
                        parts
                        |> List.exists (function
                            | HolePart hole -> expressionHasReturn hole
                            | LiteralPart _ -> false)
                    | IfExpression(condition, yes, no) ->
                        expressionHasReturn condition
                        || expressionHasReturn yes
                        || expressionHasReturn no
                    | SwitchExpression(discriminant, cases, defaultArm) ->
                        expressionHasReturn discriminant
                        || cases
                           |> List.exists (fun case ->
                               List.exists expressionHasReturn case.Values || expressionHasReturn case.Arm)
                        || defaultArm |> Option.exists expressionHasReturn
                    | RecordLiteral(_, fields) -> fields |> List.exists (snd >> expressionHasReturn)
                    | Lambda(_, body) -> expressionHasReturn body
                    | Coalesce(left, fallback) -> expressionHasReturn left || expressionHasReturn fallback
                    | OrElseControl(left, body) -> expressionHasReturn left || statementsHaveReturn body
                    | ErrorPropagation _ -> true
                    | RangeSlice(receiver, startIndex, endIndex, _) ->
                        expressionHasReturn receiver
                        || (startIndex |> Option.exists expressionHasReturn)
                        || (endIndex |> Option.exists expressionHasReturn)
                    | LabeledBlock(_, body) -> statementsHaveReturn body
                    | _ -> false

                and statementsHaveReturn statements' =
                    statements'
                    |> List.exists (fun statement ->
                        match statement.Kind with
                        | Return _ -> true
                        | Variable(_, _, initial) -> initial |> Option.exists expressionHasReturn
                        | StatementKind.Constant(_, _, initial) -> expressionHasReturn initial
                        | Assignment(target, value)
                        | CompoundAssignment(target, _, value) ->
                            expressionHasReturn target || expressionHasReturn value
                        | ExpressionStatement expr -> expressionHasReturn expr
                        | If(condition, yes, no) ->
                            expressionHasReturn condition
                            || statementsHaveReturn yes
                            || statementsHaveReturn no
                        | While(condition, body) -> expressionHasReturn condition || statementsHaveReturn body
                        | For(initial, condition, increment, body) ->
                            statementsHaveReturn [ initial ]
                            || expressionHasReturn condition
                            || statementsHaveReturn [ increment ]
                            || statementsHaveReturn body
                        | ForIn(_, _, collection, body) -> expressionHasReturn collection || statementsHaveReturn body
                        | ForRange(_, startValue, finishValue, _, body) ->
                            expressionHasReturn startValue
                            || expressionHasReturn finishValue
                            || statementsHaveReturn body
                        | DaoWrapped(_, _, inner) -> statementsHaveReturn [ inner ]
                        | Switch(discriminant, cases, defaultBody) ->
                            expressionHasReturn discriminant
                            || cases
                               |> List.exists (fun case ->
                                   List.exists expressionHasReturn case.Values || statementsHaveReturn case.Arm)
                            || defaultBody |> Option.exists statementsHaveReturn
                        | Labeled(_, inner) -> statementsHaveReturn [ inner ]
                        | Defer body -> statementsHaveReturn body
                        | BreakLabel(_, value) -> value |> Option.exists expressionHasReturn
                        | Break
                        | Continue
                        | ContinueLabel _ -> false)

                statementsHaveReturn statements

            let daoFindStateOrAllocation (statements: Statement list) =
                let mutable variablePosition: Position option = None
                let mutable allocationPosition: Position option = None
                let mutable writePosition: Position option = None
                let mutable resizePosition: Position option = None

                let markAllocation (position: Position) =
                    if allocationPosition.IsNone then
                        allocationPosition <- Some position

                let rec walkExpression (expr: Expr) =
                    match expr.Kind with
                    | Call(callee, args) ->
                        (match callee.Kind with
                         | Name name when ignoreCaseEquals name "map" || ignoreCaseEquals name "filter" ->
                             markAllocation expr.Span.Start
                         | _ -> ())

                        walkExpression callee
                        args |> List.iter walkExpression
                    | ColonCall(receiver, methodName, args) ->
                        if ignoreCaseEquals methodName "Set" || ignoreCaseEquals methodName "Append" then
                            if writePosition.IsNone then
                                writePosition <- Some expr.Span.Start

                        if ignoreCaseEquals methodName "Append" || ignoreCaseEquals methodName "Resize" then
                            if resizePosition.IsNone then
                                resizePosition <- Some expr.Span.Start

                        if
                            ignoreCaseEquals methodName "Append"
                            || ignoreCaseEquals methodName "Resize"
                            || ignoreCaseEquals methodName "__FilterBy"
                        then
                            markAllocation expr.Span.Start

                        walkExpression receiver
                        args |> List.iter walkExpression
                    | Member(receiver, _) -> walkExpression receiver
                    | OptionalMember(receiver, _) -> walkExpression receiver
                    | OptionalColonCall(receiver, _, args) ->
                        walkExpression receiver
                        args |> List.iter walkExpression
                    | Table elements ->
                        markAllocation expr.Span.Start
                        elements |> List.iter walkExpression
                    | Binary("+", left, right) ->
                        markAllocation expr.Span.Start
                        walkExpression left
                        walkExpression right
                    | Binary(_, left, right) ->
                        walkExpression left
                        walkExpression right
                    | Unary(_, operand) -> walkExpression operand
                    | Interpolated parts ->
                        markAllocation expr.Span.Start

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
                            case.Values |> List.iter walkExpression
                            walkExpression case.Arm

                        defaultArm |> Option.iter walkExpression
                    | RecordLiteral(_, fields) ->
                        markAllocation expr.Span.Start
                        fields |> List.iter (fun (_, value) -> walkExpression value)
                    | Lambda(_, body) -> walkExpression body
                    | Coalesce(left, fallback) ->
                        walkExpression left
                        walkExpression fallback
                    | OrElseControl(left, body) ->
                        walkExpression left
                        walkStatements body
                    | ErrorPropagation(inner) -> walkExpression inner
                    | RangeSlice(receiver, startIndex, endIndex, _) ->
                        markAllocation expr.Span.Start
                        walkExpression receiver
                        startIndex |> Option.iter walkExpression
                        endIndex |> Option.iter walkExpression
                    | LabeledBlock(_, body) -> walkStatements body
                    | _ -> ()

                and walkStatement (statement: Statement) =
                    match statement.Kind with
                    | Variable(_, _, initial) ->
                        if variablePosition.IsNone then
                            variablePosition <- Some statement.Span.Start

                        initial |> Option.iter walkExpression
                    | StatementKind.Constant(_, _, initial) -> walkExpression initial
                    | Assignment(target, value)
                    | CompoundAssignment(target, _, value) ->
                        if writePosition.IsNone then
                            writePosition <- Some statement.Span.Start

                        walkExpression target
                        walkExpression value
                    | ExpressionStatement expr -> walkExpression expr
                    | Return value -> value |> Option.iter walkExpression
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
                    | ForIn(_, _, collection, body) ->
                        walkExpression collection
                        walkStatements body
                    | ForRange(_, startValue, finishValue, _, body) ->
                        walkExpression startValue
                        walkExpression finishValue
                        walkStatements body
                    | DaoWrapped(_, _, inner) -> walkStatement inner
                    | Switch(discriminant, cases, defaultBody) ->
                        walkExpression discriminant

                        for case in cases do
                            case.Values |> List.iter walkExpression
                            walkStatements case.Arm

                        defaultBody |> Option.iter walkStatements
                    | Labeled(_, inner) -> walkStatement inner
                    | Defer body -> walkStatements body
                    | BreakLabel(_, value) -> value |> Option.iter walkExpression
                    | Break
                    | Continue
                    | ContinueLabel _ -> ()

                and walkStatements (items: Statement list) =
                    for item in items do
                        walkStatement item

                walkStatements statements
                variablePosition, allocationPosition, writePosition, resizePosition

            let collectFunctionCalls (statements: Statement list) =
                let calls =
                    System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)

                let rec expr (value: Expr) =
                    match value.Kind with
                    | Call({ Kind = Name name }, args) ->
                        calls.Add name |> ignore
                        args |> List.iter expr
                    | Call(callee, args) ->
                        expr callee
                        args |> List.iter expr
                    | ColonCall(receiver, _, args) ->
                        expr receiver
                        args |> List.iter expr
                    | Member(receiver, _) -> expr receiver
                    | OptionalMember(receiver, _) -> expr receiver
                    | OptionalColonCall(receiver, _, args) ->
                        expr receiver
                        args |> List.iter expr
                    | Table elements -> elements |> List.iter expr
                    | Binary(_, left, right) ->
                        expr left
                        expr right
                    | Unary(_, operand) -> expr operand
                    | Interpolated parts ->
                        for part in parts do
                            match part with
                            | HolePart hole -> expr hole
                            | LiteralPart _ -> ()
                    | IfExpression(condition, yes, no) ->
                        expr condition
                        expr yes
                        expr no
                    | SwitchExpression(discriminant, cases, defaultArm) ->
                        expr discriminant

                        for case in cases do
                            case.Values |> List.iter expr
                            expr case.Arm

                        defaultArm |> Option.iter expr
                    | RecordLiteral(_, fields) -> fields |> List.iter (fun (_, fieldValue) -> expr fieldValue)
                    | Lambda(_, body) -> expr body
                    | Coalesce(left, fallback) ->
                        expr left
                        expr fallback
                    | OrElseControl(left, body) ->
                        expr left
                        statements' body
                    | ErrorPropagation(inner) -> expr inner
                    | RangeSlice(receiver, startIndex, endIndex, _) ->
                        expr receiver
                        startIndex |> Option.iter expr
                        endIndex |> Option.iter expr
                    | LabeledBlock(_, body) -> statements' body
                    | DaoReset(receiver, _) -> expr receiver
                    | _ -> ()

                and statement (item: Statement) =
                    match item.Kind with
                    | Variable(_, _, initial) -> initial |> Option.iter expr
                    | StatementKind.Constant(_, _, initial) -> expr initial
                    | Assignment(target, value)
                    | CompoundAssignment(target, _, value) ->
                        expr target
                        expr value
                    | ExpressionStatement value -> expr value
                    | Return value -> value |> Option.iter expr
                    | If(condition, yes, no) ->
                        expr condition
                        statements' yes
                        statements' no
                    | While(condition, body) ->
                        expr condition
                        statements' body
                    | For(initial, condition, increment, body) ->
                        statement initial
                        expr condition
                        statement increment
                        statements' body
                    | ForIn(_, _, collection, body) ->
                        expr collection
                        statements' body
                    | ForRange(_, startValue, finishValue, _, body) ->
                        expr startValue
                        expr finishValue
                        statements' body
                    | DaoWrapped(_, _, inner) -> statement inner
                    | Switch(discriminant, cases, defaultBody) ->
                        expr discriminant

                        for case in cases do
                            case.Values |> List.iter expr
                            statements' case.Arm

                        defaultBody |> Option.iter statements'
                    | Labeled(_, inner) -> statement inner
                    | Defer body -> statements' body
                    | BreakLabel(_, value) -> value |> Option.iter expr
                    | _ -> ()

                and statements' (items: Statement list) =
                    for item in items do
                        statement item

                statements' statements
                calls |> Seq.toList

            let recursiveFunctionNames (declarations: Map<string, FunctionDeclaration>) =
                let callsByName =
                    declarations
                    |> Map.map (fun _ declaration -> collectFunctionCalls declaration.Body)

                let declaredNames = declarations |> Map.keys |> Set.ofSeq

                let reaches itself start =
                    let visited =
                        System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)

                    let pending = System.Collections.Generic.Stack<string>()

                    for callee in callsByName.[start] do
                        if declaredNames.Contains callee then
                            pending.Push callee

                    let mutable found = false

                    while pending.Count > 0 && not found do
                        let current = pending.Pop()

                        if current = itself then
                            found <- true
                        elif visited.Add current then
                            for callee in callsByName.[current] do
                                if declaredNames.Contains callee && not (visited.Contains callee) then
                                    pending.Push callee

                    found

                declarations
                |> Map.toList
                |> List.choose (fun (name, _) -> if reaches name name then Some name else None)
                |> Set.ofList

            let localRecursiveNames = recursiveFunctionNames functionDeclarations

            let moduleRecursiveNames = recursiveFunctionNames allModuleFunctionDeclarations

            let packageRecursiveNames =
                allPackageFunctionDeclarations
                |> Map.map (fun _ (_, declaration) -> declaration)
                |> recursiveFunctionNames

            let inlineContextMatches (name: string) =
                if Map.containsKey name functionDeclarations then
                    true
                elif Map.containsKey name moduleFunctionDeclarations then
                    match Map.tryFind name moduleFunctionContexts with
                    | Some(mode, unchecked, uncheckedTables, hasState) ->
                        mode = ownershipMode
                        && unchecked = uncheckedArithmetic
                        && uncheckedTables = tableChecksDisabled
                        && not hasState
                    | None -> false
                elif Map.containsKey name packageFunctionDeclarations then
                    match Map.tryFind name packageFunctionContexts with
                    | Some(mode, unchecked, uncheckedTables, hasState) ->
                        mode = ownershipMode
                        && unchecked = uncheckedArithmetic
                        && uncheckedTables = tableChecksDisabled
                        && not hasState
                    | None -> false
                else
                    false

            let packageFunctionInlineSafe (declaration: FunctionDeclaration) =
                let packageCallableNames =
                    allPackageFunctionDeclarations |> Map.toSeq |> Seq.map fst |> Set.ofSeq

                let primitiveType (typeRef: TypeRef) =
                    match primitive declaration.Span.Start typeRef with
                    | Ty.Int
                    | Ty.UInt
                    | Ty.Float
                    | Ty.Bool -> true
                    | _ -> false

                let rec expressionSafe (expr: Expr) =
                    match expr.Kind with
                    | Integer _
                    | UnsignedInteger _
                    | Float _
                    | Boolean _
                    | Name _ -> true
                    // E115 applies to the inlining owner, so package functions
                    // with equality must stay as ordinary calls.
                    | Binary(("==" | "!="), _, _) -> false
                    | Binary(_, left, right) -> expressionSafe left && expressionSafe right
                    | Call({ Kind = Name callee }, arguments) when packageCallableNames.Contains callee ->
                        arguments |> List.forall expressionSafe
                    | Unary(_, operand) -> expressionSafe operand
                    | IfExpression(condition, yes, no) ->
                        expressionSafe condition && expressionSafe yes && expressionSafe no
                    | SwitchExpression(discriminant, cases, defaultArm) ->
                        expressionSafe discriminant
                        && (cases
                            |> List.forall (fun case ->
                                case.Values |> List.forall expressionSafe && expressionSafe case.Arm))
                        && (defaultArm |> Option.forall expressionSafe)
                    | _ -> false

                and statementSafe (statement: Statement) =
                    match statement.Kind with
                    | Variable(_, typeRef, initial) ->
                        primitiveType typeRef && (initial |> Option.forall expressionSafe)
                    | StatementKind.Constant(_, typeRef, initial) -> primitiveType typeRef && expressionSafe initial
                    | Assignment(target, value)
                    | CompoundAssignment(target, _, value) -> expressionSafe target && expressionSafe value
                    | ExpressionStatement _ -> false
                    | Return(Some value) -> expressionSafe value
                    | Return None -> false
                    | If(condition, yes, no) ->
                        expressionSafe condition
                        && List.forall statementSafe yes
                        && List.forall statementSafe no
                    | While(condition, body) -> expressionSafe condition && List.forall statementSafe body
                    | For(initial, condition, increment, body) ->
                        statementSafe initial
                        && expressionSafe condition
                        && statementSafe increment
                        && List.forall statementSafe body
                    | ForRange(_, startValue, finishValue, _, body) ->
                        expressionSafe startValue
                        && expressionSafe finishValue
                        && List.forall statementSafe body
                    | Switch(discriminant, cases, defaultBody) ->
                        expressionSafe discriminant
                        && (cases
                            |> List.forall (fun case ->
                                case.Values |> List.forall expressionSafe && List.forall statementSafe case.Arm))
                        && (defaultBody |> Option.forall (List.forall statementSafe))
                    | Labeled(_, inner) -> statementSafe inner
                    | Break
                    | Continue
                    | ContinueLabel _ -> true
                    | BreakLabel(_, value) -> value |> Option.forall expressionSafe
                    | Defer _
                    | ForIn _
                    | DaoWrapped _ -> false

                not (packageRecursiveNames.Contains declaration.Name)
                && declaration.TypeParameters.IsEmpty
                && (declaration.Parameters
                    |> List.forall (fun parameter -> parameter.Dao.IsNone && primitiveType parameter.Type))
                && primitiveType declaration.ReturnType
                && List.forall statementSafe declaration.Body

            let userEnumNames =
                syntax.Members
                |> List.choose (function
                    | Enum e -> Some e.Name
                    | _ -> None)
                |> Set.ofList

            let expressionUsesOnlyParameters allowErrorPropagation (parameterNames: Set<string>) (expr: Expr) =
                let rec check allowPropagation (value: Expr) =
                    match value.Kind with
                    | Name name -> parameterNames.Contains name
                    | Integer _
                    | UnsignedInteger _
                    | Float _
                    | Text _
                    | Boolean _
                    | Null
                    | Intrinsic _
                    | PipeVariant _ -> true
                    | TypeApplication(target, _) -> check allowPropagation target
                    | Member({ Kind = Name enumName }, _) when
                        userEnumNames.Contains enumName && not (parameterNames.Contains enumName)
                        ->
                        true
                    | Member(receiver, _) -> check allowPropagation receiver
                    | OptionalMember(receiver, _) -> check allowPropagation receiver
                    | Call({ Kind = Name _ }, args) -> args |> List.forall (check allowPropagation)
                    | Call(callee, args) ->
                        check allowPropagation callee && (args |> List.forall (check allowPropagation))
                    | ColonCall(receiver, methodName, args) ->
                        check allowPropagation receiver
                        && (let argumentPropagation =
                                allowPropagation && not (ignoreCaseEquals methodName "__FilterBy")

                            args |> List.forall (check argumentPropagation))
                    | OptionalColonCall(receiver, _, args) ->
                        check allowPropagation receiver
                        && (args |> List.forall (check allowPropagation))
                    | Table elements -> elements |> List.forall (check allowPropagation)
                    | Binary(_, left, right) -> check allowPropagation left && check allowPropagation right
                    | Unary(_, operand) -> check allowPropagation operand
                    | Interpolated parts ->
                        parts
                        |> List.forall (function
                            | HolePart hole -> check allowPropagation hole
                            | LiteralPart _ -> true)
                    | IfExpression(condition, yes, no) ->
                        check allowPropagation condition
                        && check allowPropagation yes
                        && check allowPropagation no
                    | SwitchExpression(discriminant, cases, defaultArm) ->
                        check allowPropagation discriminant
                        && (cases
                            |> List.forall (fun case ->
                                List.forall
                                    (fun (value: Expr) ->
                                        // Pattern values such as `Mode.Running` are
                                        // compile-time constants, not variable reads.
                                        match value.Kind with
                                        | Member({ Kind = Name _ }, _) -> true
                                        | _ -> check allowPropagation value)
                                    case.Values
                                && check allowPropagation case.Arm))
                        && (defaultArm |> Option.forall (check allowPropagation))
                    | RecordLiteral(_, fields) -> fields |> List.forall (snd >> check allowPropagation)
                    | Lambda(_, body) -> check false body
                    | DaoReset(receiver, _) -> check allowPropagation receiver
                    | Coalesce(left, fallback) -> check allowPropagation left && check allowPropagation fallback
                    | OrElseControl(left, body) ->
                        allowPropagation
                        && check allowPropagation left
                        && (match body with
                            | [ { Kind = Return(Some value) } ] -> check allowPropagation value
                            | _ -> false)
                    | ErrorPropagation inner -> allowPropagation && check allowPropagation inner
                    | RangeSlice(receiver, startIndex, endIndex, _) ->
                        check allowPropagation receiver
                        && (startIndex |> Option.forall (check allowPropagation))
                        && (endIndex |> Option.forall (check allowPropagation))
                    | LabeledBlock _ -> false

                check allowErrorPropagation expr

            let rec expressionContainsErrorPropagation (expr: Expr) =
                let any = List.exists expressionContainsErrorPropagation

                match expr.Kind with
                | ErrorPropagation _ -> true
                | TypeApplication(target, _) -> expressionContainsErrorPropagation target
                | Member(receiver, _) -> expressionContainsErrorPropagation receiver
                | OptionalMember(receiver, _) -> expressionContainsErrorPropagation receiver
                | Call(callee, arguments) -> expressionContainsErrorPropagation callee || any arguments
                | ColonCall(receiver, _, arguments) -> expressionContainsErrorPropagation receiver || any arguments
                | OptionalColonCall(receiver, _, arguments) ->
                    expressionContainsErrorPropagation receiver || any arguments
                | Table elements -> any elements
                | Binary(_, left, right) ->
                    expressionContainsErrorPropagation left
                    || expressionContainsErrorPropagation right
                | Unary(_, operand) -> expressionContainsErrorPropagation operand
                | Interpolated parts ->
                    parts
                    |> List.exists (function
                        | HolePart hole -> expressionContainsErrorPropagation hole
                        | LiteralPart _ -> false)
                | IfExpression(condition, yes, no) ->
                    expressionContainsErrorPropagation condition
                    || expressionContainsErrorPropagation yes
                    || expressionContainsErrorPropagation no
                | SwitchExpression(discriminant, cases, defaultArm) ->
                    expressionContainsErrorPropagation discriminant
                    || cases
                       |> List.exists (fun case -> any case.Values || expressionContainsErrorPropagation case.Arm)
                    || defaultArm |> Option.exists expressionContainsErrorPropagation
                | RecordLiteral(_, fields) -> fields |> List.exists (snd >> expressionContainsErrorPropagation)
                | Lambda(_, body) -> expressionContainsErrorPropagation body
                | DaoReset(receiver, _) -> expressionContainsErrorPropagation receiver
                | Coalesce(left, fallback) ->
                    expressionContainsErrorPropagation left
                    || expressionContainsErrorPropagation fallback
                | OrElseControl(left, body) ->
                    expressionContainsErrorPropagation left
                    || List.exists statementContainsErrorPropagation body
                | RangeSlice(receiver, startIndex, endIndex, _) ->
                    expressionContainsErrorPropagation receiver
                    || (startIndex |> Option.exists expressionContainsErrorPropagation)
                    || (endIndex |> Option.exists expressionContainsErrorPropagation)
                | LabeledBlock(_, body) -> List.exists statementContainsErrorPropagation body
                | Integer _
                | UnsignedInteger _
                | Float _
                | Text _
                | Boolean _
                | Null
                | Name _
                | Intrinsic _
                | PipeVariant _ -> false

            and statementContainsErrorPropagation (statement: Statement) =
                match statement.Kind with
                | Variable(_, _, initial) -> initial |> Option.exists expressionContainsErrorPropagation
                | StatementKind.Constant(_, _, initial) -> expressionContainsErrorPropagation initial
                | Assignment(target, value)
                | CompoundAssignment(target, _, value) ->
                    expressionContainsErrorPropagation target
                    || expressionContainsErrorPropagation value
                | ExpressionStatement expr -> expressionContainsErrorPropagation expr
                | Defer body -> List.exists statementContainsErrorPropagation body
                | Return value -> value |> Option.exists expressionContainsErrorPropagation
                | If(condition, yes, no) ->
                    expressionContainsErrorPropagation condition
                    || List.exists statementContainsErrorPropagation yes
                    || List.exists statementContainsErrorPropagation no
                | While(condition, body) ->
                    expressionContainsErrorPropagation condition
                    || List.exists statementContainsErrorPropagation body
                | For(initial, condition, increment, body) ->
                    statementContainsErrorPropagation initial
                    || expressionContainsErrorPropagation condition
                    || statementContainsErrorPropagation increment
                    || List.exists statementContainsErrorPropagation body
                | ForIn(_, _, collection, body) ->
                    expressionContainsErrorPropagation collection
                    || List.exists statementContainsErrorPropagation body
                | ForRange(_, startValue, finishValue, _, body) ->
                    expressionContainsErrorPropagation startValue
                    || expressionContainsErrorPropagation finishValue
                    || List.exists statementContainsErrorPropagation body
                | Switch(discriminant, cases, defaultBody) ->
                    expressionContainsErrorPropagation discriminant
                    || cases
                       |> List.exists (fun case ->
                           List.exists expressionContainsErrorPropagation case.Values
                           || List.exists statementContainsErrorPropagation case.Arm)
                    || defaultBody |> Option.exists (List.exists statementContainsErrorPropagation)
                | BreakLabel(_, value) -> value |> Option.exists expressionContainsErrorPropagation
                | DaoWrapped(_, _, inner)
                | Labeled(_, inner) -> statementContainsErrorPropagation inner
                | Break
                | Continue
                | ContinueLabel _ -> false

            and expressionRequiresInlineControlTarget (expr: Expr) =
                let any = List.exists expressionRequiresInlineControlTarget

                match expr.Kind with
                | ErrorPropagation({ Kind = Call({ Kind = Name ctor }, arguments) }) when
                    ignoreCaseEquals ctor "some" || ignoreCaseEquals ctor "ok"
                    ->
                    arguments |> List.exists expressionRequiresInlineControlTarget
                | ErrorPropagation _ -> true
                | TypeApplication(target, _) -> expressionRequiresInlineControlTarget target
                | Member(receiver, _) -> expressionRequiresInlineControlTarget receiver
                | OptionalMember(receiver, _) -> expressionRequiresInlineControlTarget receiver
                | Call(callee, arguments) -> expressionRequiresInlineControlTarget callee || any arguments
                | ColonCall(receiver, _, arguments) -> expressionRequiresInlineControlTarget receiver || any arguments
                | OptionalColonCall(receiver, _, arguments) ->
                    expressionRequiresInlineControlTarget receiver || any arguments
                | Table elements -> any elements
                | Binary(_, left, right) ->
                    expressionRequiresInlineControlTarget left
                    || expressionRequiresInlineControlTarget right
                | Unary(_, operand) -> expressionRequiresInlineControlTarget operand
                | Interpolated parts ->
                    parts
                    |> List.exists (function
                        | HolePart hole -> expressionRequiresInlineControlTarget hole
                        | LiteralPart _ -> false)
                | IfExpression(condition, yes, no) ->
                    expressionRequiresInlineControlTarget condition
                    || expressionRequiresInlineControlTarget yes
                    || expressionRequiresInlineControlTarget no
                | SwitchExpression(discriminant, cases, defaultArm) ->
                    expressionRequiresInlineControlTarget discriminant
                    || cases
                       |> List.exists (fun case -> any case.Values || expressionRequiresInlineControlTarget case.Arm)
                    || defaultArm |> Option.exists expressionRequiresInlineControlTarget
                | RecordLiteral(_, fields) -> fields |> List.exists (snd >> expressionRequiresInlineControlTarget)
                | Lambda(_, body) -> expressionRequiresInlineControlTarget body
                | DaoReset(receiver, _) -> expressionRequiresInlineControlTarget receiver
                | Coalesce(left, fallback) ->
                    expressionRequiresInlineControlTarget left
                    || expressionRequiresInlineControlTarget fallback
                // An inlined `orelse return` still needs the inline-return frame even
                // when every `?` in the function is statically known to succeed.
                | OrElseControl _ -> true
                | RangeSlice(receiver, startIndex, endIndex, _) ->
                    expressionRequiresInlineControlTarget receiver
                    || (startIndex |> Option.exists expressionRequiresInlineControlTarget)
                    || (endIndex |> Option.exists expressionRequiresInlineControlTarget)
                | LabeledBlock(_, body) -> List.exists statementRequiresInlineControlTarget body
                | Integer _
                | UnsignedInteger _
                | Float _
                | Text _
                | Boolean _
                | Null
                | Name _
                | Intrinsic _
                | PipeVariant _ -> false

            and statementRequiresInlineControlTarget (statement: Statement) =
                match statement.Kind with
                | Variable(_, _, initial) -> initial |> Option.exists expressionRequiresInlineControlTarget
                | StatementKind.Constant(_, _, initial) -> expressionRequiresInlineControlTarget initial
                | Assignment(target, value)
                | CompoundAssignment(target, _, value) ->
                    expressionRequiresInlineControlTarget target
                    || expressionRequiresInlineControlTarget value
                | ExpressionStatement expr -> expressionRequiresInlineControlTarget expr
                | Defer body -> List.exists statementRequiresInlineControlTarget body
                | Return value -> value |> Option.exists expressionRequiresInlineControlTarget
                | If(condition, yes, no) ->
                    expressionRequiresInlineControlTarget condition
                    || List.exists statementRequiresInlineControlTarget yes
                    || List.exists statementRequiresInlineControlTarget no
                | While(condition, body) ->
                    expressionRequiresInlineControlTarget condition
                    || List.exists statementRequiresInlineControlTarget body
                | For(initial, condition, increment, body) ->
                    statementRequiresInlineControlTarget initial
                    || expressionRequiresInlineControlTarget condition
                    || statementRequiresInlineControlTarget increment
                    || List.exists statementRequiresInlineControlTarget body
                | ForIn(_, _, collection, body) ->
                    expressionRequiresInlineControlTarget collection
                    || List.exists statementRequiresInlineControlTarget body
                | ForRange(_, startValue, finishValue, _, body) ->
                    expressionRequiresInlineControlTarget startValue
                    || expressionRequiresInlineControlTarget finishValue
                    || List.exists statementRequiresInlineControlTarget body
                | Switch(discriminant, cases, defaultBody) ->
                    expressionRequiresInlineControlTarget discriminant
                    || cases
                       |> List.exists (fun case ->
                           List.exists expressionRequiresInlineControlTarget case.Values
                           || List.exists statementRequiresInlineControlTarget case.Arm)
                    || defaultBody |> Option.exists (List.exists statementRequiresInlineControlTarget)
                | BreakLabel(_, value) -> value |> Option.exists expressionRequiresInlineControlTarget
                | DaoWrapped(_, _, inner)
                | Labeled(_, inner) -> statementRequiresInlineControlTarget inner
                | Break
                | Continue
                | ContinueLabel _ -> false

            let transitiveAllocationMap (directAllocation: FunctionDeclaration -> bool) =
                let mutable allocation =
                    functionDeclarations
                    |> Map.map (fun _ declaration -> directAllocation declaration)

                let calls =
                    functionDeclarations
                    |> Map.map (fun _ declaration -> collectFunctionCalls declaration.Body)

                let mutable changed = true

                while changed do
                    changed <- false

                    for KeyValue(name, current) in allocation do
                        if not current then
                            let allocates =
                                calls.[name]
                                |> List.exists (fun callee ->
                                    match Map.tryFind callee allocation with
                                    | Some value -> value
                                    | None -> false)

                            if allocates then
                                allocation <- Map.add name true allocation
                                changed <- true

                allocation

            let adviceAllocationMap =
                lazy
                    (transitiveAllocationMap (fun declaration ->
                        let _, allocation, _, _ = daoFindStateOrAllocation declaration.Body
                        allocation.IsSome))

            let loopAllocationMap =
                lazy (transitiveAllocationMap (fun declaration -> (loopAllocationPosition declaration.Body).IsSome))

            let validateLoopAllocation (body: Statement list) =
                if not automatic && owner.IsNone then
                    match loopAllocationPosition body with
                    | Some position ->
                        abort
                            "E229"
                            "A loop in manual ownership mode must not perform string or table allocation"
                            position
                    | None ->
                        let allocatesViaCall =
                            collectFunctionCalls body
                            |> List.exists (fun callee ->
                                match Map.tryFind callee loopAllocationMap.Value with
                                | Some value -> value
                                | None -> false)

                        if allocatesViaCall then
                            let position =
                                body
                                |> List.tryHead
                                |> Option.map (fun item -> item.Span.Start)
                                |> Option.defaultValue { Line = 1; Column = 1 }

                            abort "E229" "A loop calls a helper that may allocate in manual ownership mode" position

            let rec daoGuaranteedProceedExpression (expr: Expr) =
                match expr.Kind with
                | Call({ Kind = Name name }, []) when ignoreCaseEquals name "proceed" -> true
                | Call(callee, args) ->
                    daoGuaranteedProceedExpression callee
                    || args |> List.exists daoGuaranteedProceedExpression
                | ColonCall(receiver, _, args) ->
                    daoGuaranteedProceedExpression receiver
                    || args |> List.exists daoGuaranteedProceedExpression
                | Member(receiver, _) -> daoGuaranteedProceedExpression receiver
                | OptionalMember(receiver, _) -> daoGuaranteedProceedExpression receiver
                | OptionalColonCall(receiver, _, args) ->
                    daoGuaranteedProceedExpression receiver
                    || args |> List.exists daoGuaranteedProceedExpression
                | Table elements -> elements |> List.exists daoGuaranteedProceedExpression
                | Binary(_, left, right) -> daoGuaranteedProceedExpression left || daoGuaranteedProceedExpression right
                | Unary(_, operand) -> daoGuaranteedProceedExpression operand
                | Interpolated parts ->
                    parts
                    |> List.exists (function
                        | HolePart hole -> daoGuaranteedProceedExpression hole
                        | LiteralPart _ -> false)
                | IfExpression(condition, yes, no) ->
                    daoGuaranteedProceedExpression condition
                    || (daoGuaranteedProceedExpression yes && daoGuaranteedProceedExpression no)
                | SwitchExpression(discriminant, cases, defaultArm) ->
                    daoGuaranteedProceedExpression discriminant
                    || (defaultArm.IsSome
                        && (cases
                            |> List.forall (fun case ->
                                List.exists daoGuaranteedProceedExpression case.Values
                                || daoGuaranteedProceedExpression case.Arm)))
                | RecordLiteral(_, fields) ->
                    fields |> List.exists (fun (_, value) -> daoGuaranteedProceedExpression value)
                | Coalesce(left, _)
                | OrElseControl(left, _) -> daoGuaranteedProceedExpression left
                | ErrorPropagation(inner) -> daoGuaranteedProceedExpression inner
                | RangeSlice(receiver, startIndex, endIndex, _) ->
                    daoGuaranteedProceedExpression receiver
                    || (startIndex |> Option.exists daoGuaranteedProceedExpression)
                    || (endIndex |> Option.exists daoGuaranteedProceedExpression)
                | LabeledBlock(_, body) -> daoGuaranteedProceedStatements body
                | _ -> false

            and daoGuaranteedProceedStatement (statement: Statement) =
                match statement.Kind with
                | Variable(_, _, initial) -> initial |> Option.exists daoGuaranteedProceedExpression
                | StatementKind.Constant(_, _, initial) -> daoGuaranteedProceedExpression initial
                | Assignment(target, value)
                | CompoundAssignment(target, _, value) ->
                    daoGuaranteedProceedExpression target || daoGuaranteedProceedExpression value
                | ExpressionStatement expr -> daoGuaranteedProceedExpression expr
                | If(condition, yes, no) ->
                    daoGuaranteedProceedExpression condition
                    || (daoGuaranteedProceedStatements yes && daoGuaranteedProceedStatements no)
                | While(condition, _) -> daoGuaranteedProceedExpression condition
                | For(initial, condition, _, _) ->
                    daoGuaranteedProceedStatement initial
                    || daoGuaranteedProceedExpression condition
                | ForIn(_, _, collection, _) -> daoGuaranteedProceedExpression collection
                | ForRange(_, startValue, finishValue, _, _) ->
                    daoGuaranteedProceedExpression startValue
                    || daoGuaranteedProceedExpression finishValue
                | Switch(discriminant, cases, defaultBody) ->
                    daoGuaranteedProceedExpression discriminant
                    || (defaultBody.IsSome
                        && (cases
                            |> List.forall (fun case ->
                                case.Values |> List.exists daoGuaranteedProceedExpression
                                || daoGuaranteedProceedStatements case.Arm)))
                | DaoWrapped(_, _, inner) -> daoGuaranteedProceedStatement inner
                | Labeled(_, inner) -> daoGuaranteedProceedStatement inner
                | Defer body -> daoGuaranteedProceedStatements body
                | BreakLabel(_, value) -> value |> Option.exists daoGuaranteedProceedExpression
                | Return _
                | Break
                | Continue
                | ContinueLabel _ -> false

            and daoGuaranteedProceedStatements (statements: Statement list) =
                statements |> List.exists daoGuaranteedProceedStatement

            for KeyValue(_, aspect) in daoAspects do
                match aspect.TargetType with
                | Some targetType ->
                    match primitive aspect.Span.Start targetType with
                    | Ty.Table _ -> ()
                    | _ -> abort "E116" "A DAOP aspect target must be table<T>" aspect.Span.Start
                | None -> ()

                for advice in aspect.Advices do
                    if not (daoOperationSupported advice.Operation) then
                        abort
                            "E232"
                            ("DAOP operation table."
                             + daoOperationName advice.Operation
                             + " is not available in Yenscript")
                            advice.Span.Start

                    let mutableVariable, _, writePosition, resizePosition =
                        daoFindStateOrAllocation advice.Body

                    if mutableVariable.IsSome then
                        abort "E247" "DAOP aspect advice must be stateless: use const, not var" mutableVariable.Value

                    if
                        writePosition.IsSome
                        && (aspect.Advices
                            |> List.exists (fun item -> item.Operation = Write || item.Operation = Append))
                    then
                        abort "E240" "DAOP Write advice must not write to a table recursively" writePosition.Value

                    if
                        resizePosition.IsSome
                        && (aspect.Advices
                            |> List.exists (fun item ->
                                item.Operation = Iterate || item.Operation = ForEach || item.Operation = Slice))
                    then
                        abort
                            "E241"
                            "Aspect advice for Iterate or Slice must not Append/Resize a table"
                            resizePosition.Value

                    if daoContainsReturn advice.Body then
                        abort "E234" "return is not allowed inside DAOP aspect advice" advice.Span.Start

            let rec resolveDaoBinding
                (parameterName: string)
                (parameterType: Ty)
                (span: SourceSpan)
                (binding: DaoBinding)
                =
                let getAspect (name: string) (pos: Position) =
                    match Map.tryFind name daoAspects with
                    | Some aspect ->
                        match aspect.TargetType, parameterType with
                        | Some targetTypeRef, Ty.Table parameterElement ->
                            match primitive aspect.Span.Start targetTypeRef with
                            | Ty.Table targetElement when targetElement = parameterElement -> aspect
                            | Ty.Table targetElement ->
                                abort
                                    "E116"
                                    ("DAOP aspect target table<"
                                     + format targetElement
                                     + "> is incompatible with table<"
                                     + format parameterElement
                                     + ">")
                                    pos
                            | _ -> abort "E116" "A DAOP aspect target must be table<T>" aspect.Span.Start
                        | _ -> aspect
                    | None -> abort "E231" ("Unknown DAOP aspect or contract: " + name) pos

                match binding with
                | DaoAspectName name ->
                    let aspect = getAspect name span.Start

                    [ { Aspect = aspect
                        OperationFilter = None
                        Conditions = [] } ]
                | DaoAspectList names ->
                    names
                    |> List.map (fun name ->
                        { Aspect = getAspect name span.Start
                          OperationFilter = None
                          Conditions = [] })
                | DaoGroup(aspectName, operations, _) ->
                    let aspect = getAspect aspectName span.Start
                    let seen = System.Collections.Generic.HashSet<DaoOperation>()

                    for (tableName, operation, operationSpan) in operations do
                        if tableName <> parameterName then
                            abort
                                "E234"
                                ("DAOP group target must be the bound table parameter '" + parameterName + "'")
                                operationSpan.Start

                        if not (daoOperationSupported operation) then
                            abort
                                "E232"
                                ("DAOP operation table."
                                 + daoOperationName operation
                                 + " is not available in Yenscript")
                                operationSpan.Start

                        if not (seen.Add operation) then
                            abort
                                "E235"
                                ("Duplicate DAOP group operation: table." + daoOperationName operation)
                                operationSpan.Start

                    [ { Aspect = aspect
                        OperationFilter = Some(seen |> Seq.toList |> Set.ofList)
                        Conditions = [] } ]
                | DaoUnionTarget(left, target, targetSpan) ->
                    if target <> parameterName then
                        abort
                            "E234"
                            ("DAOP union target must be the bound table parameter '" + parameterName + "'")
                            targetSpan.Start

                    resolveDaoBinding parameterName parameterType span left
                | DaoAdd(left, aspectName) ->
                    let aspect = getAspect aspectName span.Start
                    let entries = resolveDaoBinding parameterName parameterType span left

                    entries
                    @ [ { Aspect = aspect
                          OperationFilter = None
                          Conditions = [] } ]
                | DaoRemove(left, aspectName) ->
                    let aspect = getAspect aspectName span.Start
                    let entries = resolveDaoBinding parameterName parameterType span left

                    let remaining =
                        entries |> List.filter (fun entry -> entry.Aspect.Name <> aspect.Name)

                    if remaining.Length = entries.Length then
                        abort "E237" ("Cannot exclude absent DAOP aspect '" + aspect.Name + "'") span.Start

                    remaining
                | DaoConditional(left, condition) ->
                    let entries = resolveDaoBinding parameterName parameterType span left

                    match tryConstEval condition with
                    | Some(CVBool true) -> entries
                    | Some(CVBool false) ->
                        match condition.Kind with
                        | Name _ -> []
                        | Unary("!", { Kind = Name _ }) -> []
                        | _ ->
                            abort
                                "E242"
                                "A constant-false DAOP !? condition must be a named debug flag, not a compound dead expression"
                                condition.Span.Start
                    | Some _ -> abort "E236" "DAOP !? condition must be bool" condition.Span.Start
                    | None ->
                        entries
                        |> List.map (fun entry ->
                            { entry with
                                Conditions = entry.Conditions @ [ condition ] })

            let mutable compileLabeledBlock: Map<string, WasmLocal * Ty> -> Expr -> Ty * WasmInstruction list =
                fun _ expr -> abort "E204" "Labeled block lowering was not initialized" expr.Span.Start

            let makeTaggedRecord (tag: int) (payloadType: Ty) (payloadCode: WasmInstruction list) =
                let temp = allocateLocal ValType.I32
                let fields = [ ValType.I32, [ i32 tag ]; storageType payloadType, payloadCode ]

                [ (if automatic then
                       NewManagedRecord(temp, fields)
                   else
                       NewRecord(temp, fields)) ]

            let mutable emitErrorPropagationReturn
                : Map<string, WasmLocal * Ty> -> WasmInstruction list -> Position -> WasmInstruction list =
                fun _ _ position -> abort "E204" "Error propagation lowering was not initialized" position

            let mutable compileOrElseFallback
                : Map<string, WasmLocal * Ty> -> Statement list -> Position -> WasmInstruction list =
                fun _ _ position -> abort "E204" "orelse fallback lowering was not initialized" position

            let rec blockTerminates (statements: Statement list) =
                statements |> List.exists statementTerminates

            and statementTerminates (statement: Statement) =
                match statement.Kind with
                | Return _
                | Break
                | Continue
                | BreakLabel _
                | ContinueLabel _ -> true
                | If(_, yes, no) -> blockTerminates yes && blockTerminates no
                | Switch(_, cases, Some defaultBody) ->
                    not cases.IsEmpty
                    && (cases |> List.forall (fun case -> blockTerminates case.Arm))
                    && blockTerminates defaultBody
                | DaoWrapped(_, _, inner)
                | Labeled(_, inner) -> statementTerminates inner
                | _ -> false

            let rec expression locals (expr: Expr) =
                enter expr.Span.Start

                let result =
                    if nestDepth.Value > 8 then
                        expressionCore locals expr
                    else
                        match tryConstEval expr with
                        | Some cv -> constOutput cv
                        | None -> expressionCore locals expr

                leave ()
                result

            and expressionCore locals (expr: Expr) =
                let require (wanted: Ty) (actual: Ty) =
                    if not (compatible wanted actual) then
                        abort "E105" ("Expected " + format wanted + ", got " + format actual) expr.Span.Start

                let tryRecordTableFieldRead (memberExpr: Expr) =
                    let rec fieldPath (current: Expr) =
                        match current.Kind with
                        | Member(inner, fieldName) ->
                            fieldPath inner
                            |> Option.map (fun (tableExpr, indexExpr, fields) ->
                                tableExpr, indexExpr, fields @ [ fieldName ])
                        | ColonCall(tableExpr, methodName, [ indexExpr ]) when
                            ignoreCaseEquals methodName "Get" || ignoreCaseEquals methodName "GetView"
                            ->
                            Some(tableExpr, indexExpr, [])
                        | _ -> None

                    match fieldPath memberExpr with
                    | Some(tableExpr, indexExpr, fieldNames) when not fieldNames.IsEmpty ->
                        match tableExpr.Kind with
                        | Name tableName when Map.containsKey tableName locals ->
                            let tableType, tableCode = expression locals tableExpr

                            match tableType with
                            | Ty.Table(Ty.Record rname) ->
                                let fields = recordFields rname memberExpr.Span.Start

                                let rec resolve current recordFieldNames =
                                    match recordFieldNames with
                                    | [] -> None
                                    | [ fieldName ] ->
                                        let f = recordField current fieldName memberExpr.Span.Start

                                        match f.Ty with
                                        | Ty.Int
                                        | Ty.UInt
                                        | Ty.Bool
                                        | Ty.Float
                                        | Ty.Enum _
                                        | Ty.UserEnum _ -> Some(f.Ty, [ f ])
                                        | _ -> None
                                    | fieldName :: rest ->
                                        let f = recordField current fieldName memberExpr.Span.Start

                                        match f.Ty with
                                        | Ty.Record sub ->
                                            resolve sub rest |> Option.map (fun (ty, fields) -> ty, f :: fields)
                                        | _ -> None

                                match resolve rname fieldNames with
                                | Some(resultType, fieldPath) ->
                                    let indexType, indexCode = expression locals indexExpr

                                    if indexType <> Ty.Int then
                                        abort
                                            "E105"
                                            "Use table:Get(int) or table:Set(int, element)"
                                            memberExpr.Span.Start

                                    let tableLocal = allocateLocal ValType.I32
                                    let indexLocal = allocateLocal ValType.I32
                                    let addrLocal = allocateLocal ValType.I32
                                    let lenLocal = allocateLocal ValType.I32
                                    let elementSize = 4 * fields.Length

                                    let boundsAndAddress =
                                        [ LocalGet tableLocal; Load(ValType.I32, 0); LocalSet lenLocal ]
                                        @ [ LocalGet indexLocal
                                            LocalGet lenLocal
                                            Numeric(ValType.I32, NumericOp.GreaterOrEqual) ]
                                        @ [ IfBlock([ Unreachable ], []) ]
                                        @ [ LocalGet indexLocal; i32 0; Numeric(ValType.I32, NumericOp.LessThan) ]
                                        @ [ IfBlock([ Unreachable ], []) ]
                                        @ [ LocalGet tableLocal
                                            Load(ValType.I32, 8)
                                            LocalGet indexLocal
                                            i32 elementSize
                                            Numeric(ValType.I32, NumericOp.Multiply)
                                            Numeric(ValType.I32, NumericOp.Add)
                                            LocalSet addrLocal ]

                                    let fieldLoads = fieldPath |> List.collect (fun f -> [ Load(f.Storage, f.Offset) ])

                                    Some(
                                        resultType,
                                        tableCode
                                        @ [ LocalSet tableLocal ]
                                        @ indexCode
                                        @ [ LocalSet indexLocal ]
                                        @ boundsAndAddress
                                        @ [ LocalGet addrLocal ]
                                        @ fieldLoads
                                    )
                                | None -> None
                            | _ -> None
                        | _ -> None
                    | _ -> None

                match expr.Kind with
                | Call({ Kind = Name marker }, [ inner ]) when (daoMarkerInfo marker).IsSome ->
                    let operation, tableName = daoMarkerInfo marker |> Option.get
                    let tableLocal, _ = Map.find tableName locals

                    let simpleInt (value: Expr) =
                        match value.Kind with
                        | Name _
                        | Integer _
                        | UnsignedInteger _ -> Some value
                        | _ -> None

                    let integerCode (value: Expr) =
                        let valueType, valueCode = expression locals value

                        if valueType <> Ty.Int then
                            abort "E105" "DAOP precheck requires an int index or length" value.Span.Start

                        valueCode

                    let indexFailure (indexExpr: Expr) =
                        match simpleInt indexExpr with
                        | Some value ->
                            Some(
                                integerCode value
                                @ [ LocalGet tableLocal
                                    Load(ValType.I32, 0)
                                    Numeric(ValType.I32, NumericOp.UnsignedGreaterOrEqual) ]
                            )
                        | None -> None

                    let rec readRoot (value: Expr) =
                        match value.Kind with
                        | Member(receiver, _) -> readRoot receiver
                        | ColonCall({ Kind = Name receiverName }, methodName, [ indexExpr ]) when
                            receiverName = tableName
                            && (ignoreCaseEquals methodName "Get" || ignoreCaseEquals methodName "GetView")
                            ->
                            Some indexExpr
                        | _ -> None

                    let precheck =
                        match operation, inner.Kind with
                        | Read, _ -> readRoot inner |> Option.bind indexFailure
                        | Write, ColonCall({ Kind = Name receiverName }, methodName, [ indexExpr; _ ]) when
                            receiverName = tableName && ignoreCaseEquals methodName "Set"
                            ->
                            indexFailure indexExpr
                        | Remove, ColonCall({ Kind = Name receiverName }, methodName, [ indexExpr ]) when
                            receiverName = tableName && ignoreCaseEquals methodName "Remove"
                            ->
                            indexFailure indexExpr
                        | Resize, ColonCall({ Kind = Name receiverName }, methodName, [ lengthExpr ]) when
                            receiverName = tableName && ignoreCaseEquals methodName "Resize"
                            ->
                            match simpleInt lengthExpr with
                            | Some value ->
                                Some(integerCode value @ [ i32 0; Numeric(ValType.I32, NumericOp.LessThan) ])
                            | None -> None
                        | Slice, RangeSlice({ Kind = Name receiverName }, Some startExpr, Some endExpr, inclusive) when
                            receiverName = tableName
                            ->
                            match simpleInt startExpr, simpleInt endExpr with
                            | Some startValue, Some endValue ->
                                let checks =
                                    integerCode startValue
                                    @ [ LocalGet tableLocal
                                        Load(ValType.I32, 0)
                                        Numeric(ValType.I32, NumericOp.UnsignedGreaterThan) ]
                                    @ integerCode endValue
                                    @ [ LocalGet tableLocal
                                        Load(ValType.I32, 0)
                                        Numeric(
                                            ValType.I32,
                                            (if inclusive then
                                                 NumericOp.UnsignedGreaterOrEqual
                                             else
                                                 NumericOp.UnsignedGreaterThan)
                                        )
                                        Numeric(ValType.I32, NumericOp.BitwiseOr) ]
                                    @ integerCode endValue
                                    @ integerCode startValue
                                    @ [ Numeric(ValType.I32, NumericOp.LessThan)
                                        Numeric(ValType.I32, NumericOp.BitwiseOr) ]

                                Some checks
                            | _ -> None
                        | _ -> None

                    let actual, rawCode = expression locals inner
                    weaveDaoForward (locals, expr.Span.Start, tableName, operation, actual, rawCode, precheck)
                | Call({ Kind = Name name }, []) when ignoreCaseEquals name "proceed" && daoProceed.IsSome ->
                    let context = daoProceed.Value

                    match context.ResultLocal, context.FlagLocal with
                    | Some resultLocal, Some flagLocal when context.ResultType <> Ty.Void ->
                        if automatic && isManaged context.ResultType then
                            let temp = allocateLocal (storageType context.ResultType)

                            let releasePrevious =
                                [ LocalGet flagLocal
                                  IfBlock(
                                      [ LocalGet resultLocal ] @ managedReleaseCode context.ResultType expr.Span.Start,
                                      []
                                  ) ]

                            let retainedResult =
                                [ LocalGet temp ]
                                @ managedRetainCode context.ResultType expr.Span.Start
                                @ [ LocalSet resultLocal; i32 1; LocalSet flagLocal; LocalGet temp ]

                            context.ResultType, context.Code @ [ LocalSet temp ] @ releasePrevious @ retainedResult
                        else
                            context.ResultType,
                            context.Code
                            @ [ LocalSet resultLocal; i32 1; LocalSet flagLocal; LocalGet resultLocal ]
                    | Some resultLocal, None when context.ResultType <> Ty.Void ->
                        context.ResultType, context.Code @ [ LocalSet resultLocal; LocalGet resultLocal ]
                    | _ -> context.ResultType, context.Code
                | ErrorPropagation _ -> compileErrorPropagation locals expr
                | Coalesce _ -> compileCoalesce locals expr
                | OrElseControl _ -> compileOrElseControl locals expr
                | RangeSlice _ -> compileRangeSlice locals expr
                | OptionalMember _
                | OptionalColonCall _ -> compileOptionalChainMaterialized locals expr

                | Null -> Ty.Null, [ i32 0 ]
                | Text text -> Ty.String, [ i32 (stringLiteral text) ]
                | RecordLiteral(name, fields) when (tryVariantCase name).IsSome ->
                    let variant, case, index = (tryVariantCase name).Value
                    let given = fields |> List.map fst

                    if List.distinct given |> List.length <> given.Length then
                        abort "E219" ("Duplicate field in variant case: " + name) expr.Span.Start

                    let expected = case.Fields |> List.map fst
                    let missing = expected |> List.filter (fun field -> not (List.contains field given))
                    let extra = given |> List.filter (fun field -> not (List.contains field expected))

                    if not missing.IsEmpty || not extra.IsEmpty then
                        abort "E219" ("Variant case " + name + " requires exactly its declared fields") expr.Span.Start

                    let caseRecordName = VariantEncoding.caseRecordName variant.Name case.Name
                    let def = recordFields caseRecordName expr.Span.Start

                    let fakeFields =
                        def
                        |> List.map (fun field ->
                            let value =
                                if field.Name = "__tag" then
                                    { expr with Kind = Integer index }
                                else
                                    match fields |> List.tryFind (fun (fieldName, _) -> fieldName = field.Name) with
                                    | Some(_, value) -> value
                                    | None -> { expr with Kind = Integer 0 }

                            field.Name, value)

                    let _, code =
                        expression
                            locals
                            { expr with
                                Kind = RecordLiteral(caseRecordName, fakeFields) }

                    Ty.Record(VariantEncoding.layoutName variant.Name), code
                | RecordLiteral(name, fields) ->
                    let layoutName = defaultArg (tryErrorLayoutName name) name
                    let def = recordFields layoutName expr.Span.Start
                    let given = fields |> List.map fst

                    if List.distinct given |> List.length <> given.Length then
                        abort "E219" ("Duplicate field in record literal: " + name) expr.Span.Start

                    let missing = def |> List.filter (fun f -> not (List.contains f.Name given))

                    let extra =
                        given |> List.filter (fun g -> not (def |> List.exists (fun f -> f.Name = g)))

                    if not missing.IsEmpty || not extra.IsEmpty then
                        abort "E219" ("Record " + name + " requires every field exactly once") expr.Span.Start

                    let fieldCodes =
                        def
                        |> List.map (fun f ->
                            let valueExpr = fields |> List.find (fun (n, _) -> n = f.Name) |> snd

                            let actual, code = expression locals valueExpr

                            if not (compatible f.Ty actual) then
                                abort
                                    "E105"
                                    ("Expected " + format f.Ty + ", got " + format actual)
                                    valueExpr.Span.Start

                            let owned =
                                match f.Ty with
                                | Ty.Record _ ->
                                    copyRecordValue locals valueExpr f.Ty actual code valueExpr.Span.Start
                                | _ when automatic && isManaged f.Ty -> managedValueCode locals valueExpr actual code
                                | _ -> code

                            f.Storage, owned)

                    if def.IsEmpty then
                        Ty.Record layoutName, [ i32 0 ]
                    else
                        let temp = allocateLocal ValType.I32

                        Ty.Record layoutName,
                        [ (if automatic then
                               NewManagedRecord(temp, fieldCodes)
                           else
                               NewRecord(temp, fieldCodes)) ]
                | Interpolated parts ->
                    let builtinCall name =
                        findSignature hostSignatures runtimeReference name
                        |> Option.map (fun (call, _, _) -> call)
                        |> Option.defaultWith (fun () ->
                            abort "E204" ("Missing built-in function: " + name) expr.Span.Start)

                    let concatCall = builtinCall "strings._concat"
                    let appendCall = builtinCall "strings._append"

                    let partValue part =
                        match part with
                        | LiteralPart text -> [ i32 (stringLiteral text) ], false
                        | HolePart hole ->
                            let ty, code = expression locals hole

                            let converted =
                                match ty with
                                | Ty.String -> code
                                | Ty.Int -> code @ [ HostFunctionCall(builtinCall "convert.intToString") ]
                                | Ty.UInt -> code @ [ HostFunctionCall(builtinCall "convert.uintToString") ]
                                | Ty.Bool -> code @ [ HostFunctionCall(builtinCall "convert.boolToString") ]
                                | Ty.Float -> code @ [ HostFunctionCall(builtinCall "convert.floatToString") ]
                                | _ ->
                                    abort
                                        "E105"
                                        ("Cannot interpolate " + format ty + "; expected string, int, bool, or float")
                                        hole.Span.Start

                            let borrowed =
                                match hole.Kind with
                                | Name n when ty = Ty.String && Map.containsKey n locals -> true
                                | _ -> false

                            converted, not borrowed

                    let values = parts |> List.map partValue

                    let releaseTemp temp =
                        [ LocalGet temp ] @ managedReleaseCode Ty.String expr.Span.Start

                    let rec join acc accOwned remaining =
                        match remaining with
                        | [] -> acc, accOwned
                        | (nextCode, nextOwned) :: rest ->
                            let leftTemp =
                                if automatic && accOwned then
                                    Some(allocateLocal ValType.I32)
                                else
                                    None

                            let rightTemp =
                                if automatic && nextOwned then
                                    Some(allocateLocal ValType.I32)
                                else
                                    None

                            let stage code temp =
                                match temp with
                                | Some t -> code @ [ LocalSet t; LocalGet t ]
                                | None -> code

                            let cleanup =
                                (match rightTemp with
                                 | Some t -> releaseTemp t
                                 | None -> [])
                                @ (match leftTemp with
                                   | Some t -> releaseTemp t
                                   | None -> [])

                            let call = if automatic && accOwned then appendCall else concatCall

                            join
                                (stage acc leftTemp
                                 @ stage nextCode rightTemp
                                 @ [ HostFunctionCall call ]
                                 @ cleanup)
                                true
                                rest

                    match values with
                    | [] -> Ty.String, [ i32 (stringLiteral "") ]
                    | (firstCode, firstOwned) :: rest ->
                        let code, _ = join firstCode firstOwned rest
                        Ty.String, code
                | IfExpression(condition, thenValue, elseValue) ->
                    let conditionType, conditionCode = expression locals condition

                    if not (compatible Ty.Bool conditionType) then
                        abort "E105" ("Expected bool, got " + format conditionType) condition.Span.Start

                    let chosenBranch =
                        match tryConstEval condition with
                        | Some(CVBool b) -> Some b
                        | _ -> None

                    let thenType, thenCode =
                        if chosenBranch = Some true then
                            expression locals thenValue
                        else
                            withExpressionBlockDepth 1 (fun () -> expression locals thenValue)

                    let elseType, elseCode =
                        if chosenBranch = Some false then
                            expression locals elseValue
                        else
                            withExpressionBlockDepth 1 (fun () -> expression locals elseValue)

                    if thenType = Ty.Void || elseType = Ty.Void then
                        abort "E105" "if-expression branches cannot be void" expr.Span.Start

                    let mergeType left right =
                        let mergeOne a b =
                            if a = Ty.Unknown then Some b
                            elif b = Ty.Unknown then Some a
                            elif compatible a b then Some a
                            elif compatible b a then Some b
                            else None

                        match left, right with
                        | Ty.Result(okLeft, errorLeft), Ty.Result(okRight, errorRight) ->
                            match mergeOne okLeft okRight, mergeOne errorLeft errorRight with
                            | Some ok, Some error -> Some(Ty.Result(ok, error))
                            | _ -> None
                        | Ty.Option leftValue, Ty.Option rightValue ->
                            mergeOne leftValue rightValue |> Option.map Ty.Option
                        | _ -> mergeOne left right

                    let resultType =
                        match mergeType thenType elseType with
                        | Some merged -> merged
                        | None -> abort "E107" "if-expression branches must have compatible types" expr.Span.Start

                    let temp = allocateLocal (storageType resultType)

                    let branchCode branchExpr branchType code =
                        managedValueCode locals branchExpr branchType code
                        @ [ LocalSet temp; LocalGet temp ]

                    resultType,
                    (match chosenBranch with
                     | Some true -> branchCode thenValue thenType thenCode
                     | Some false -> branchCode elseValue elseType elseCode
                     | None ->
                         conditionCode
                         @ [ IfValue(
                                 storageType resultType,
                                 branchCode thenValue thenType thenCode,
                                 branchCode elseValue elseType elseCode
                             ) ])
                | SwitchExpression(discriminant, cases, defaultArm) ->
                    let discType, discTemp, discCode, matchCodes, exhaustive, variantTagLocal =
                        switchPrep
                            locals
                            discriminant
                            (cases |> List.map (fun case -> case.Values))
                            defaultArm.IsSome
                            expr.Span.Start

                    let omitLastMatch = exhaustive && defaultArm.IsNone && not cases.IsEmpty

                    let typedArms =
                        List.zip matchCodes cases
                        |> List.mapi (fun index (matchCode, case) ->
                            let arm =
                                let depth =
                                    if omitLastMatch && index = cases.Length - 1 then
                                        index
                                    else
                                        index + 1

                                withExpressionBlockDepth depth (fun () -> expression locals case.Arm)

                            matchCode, case.Arm, arm)

                    let defaultTyped =
                        defaultArm
                        |> Option.map (fun arm ->
                            arm, withExpressionBlockDepth cases.Length (fun () -> expression locals arm))

                    let armTypes =
                        (typedArms |> List.map (fun (_, _, (t, _)) -> t))
                        @ (defaultTyped |> Option.map (fun (_, (t, _)) -> t) |> Option.toList)

                    if armTypes |> List.exists ((=) Ty.Void) then
                        abort "E105" "switch arms cannot be void" expr.Span.Start

                    let resultType =
                        armTypes
                        |> List.tryFind (fun candidate ->
                            armTypes |> List.forall (fun actual -> compatible candidate actual))
                        |> Option.defaultWith (fun () ->
                            abort "E107" "switch arms must have compatible types" expr.Span.Start)

                    let temp = allocateLocal (storageType resultType)

                    let armValue armExpr (t, code) =
                        managedValueCode locals armExpr t code @ [ LocalSet temp; LocalGet temp ]

                    let rec chain arms =
                        match arms with
                        | [] ->
                            match defaultTyped with
                            | Some(armExpr, typed) -> armValue armExpr typed
                            | None -> [ Unreachable ]
                        | [ _, armExpr, typed ] when omitLastMatch -> armValue armExpr typed
                        | (matchCode, armExpr, typed) :: rest ->
                            matchCode
                            @ [ IfValue(storageType resultType, armValue armExpr typed, chain rest) ]

                    let discCleanup =
                        if isManaged discType then
                            [ LocalGet discTemp ] @ managedReleaseCode discType expr.Span.Start
                        else
                            []

                    let tagInitialization =
                        match variantTagLocal with
                        | Some tagLocal -> [ LocalGet discTemp; LoadNonNull(ValType.I32, 0); LocalSet tagLocal ]
                        | None -> []

                    resultType,
                    discCode
                    @ [ LocalSet discTemp ]
                    @ tagInitialization
                    @ chain typedArms
                    @ discCleanup
                | Table elements ->
                    let values = elements |> List.map (expression locals)

                    if values |> List.exists (fun (t, _) -> t = Ty.Void) then
                        abort "E104" "A table cannot contain void" expr.Span.Start

                    let elementType =
                        match values with
                        | [] -> Ty.Unknown
                        | _ ->
                            values
                            |> List.map fst
                            |> List.tryFind (fun candidate ->
                                values |> List.forall (fun (actual, _) -> compatible candidate actual))
                            |> Option.defaultWith (fun () ->
                                abort "E107" "Table elements must have compatible types" expr.Span.Start)

                    let temp = allocateLocal ValType.I32

                    match elementType with
                    | Ty.Record rname ->
                        if values |> List.exists (fun (t, _) -> t = Ty.Null) then
                            abort "E105" "table<record> cannot contain null elements" expr.Span.Start

                        let fields = recordFields rname expr.Span.Start

                        let prepared =
                            List.zip elements values
                            |> List.map (fun (elementExpr, (actual, code)) ->
                                let src = allocateLocal ValType.I32

                                let borrowable = isBorrowedManagedExpr locals elementExpr

                                let fieldCodes =
                                    fields
                                    |> List.map (fun f ->
                                        let load = [ LocalGet src; Load(f.Storage, f.Offset) ]

                                        let valueCode =
                                            match f.Ty with
                                            | Ty.Record sub -> copyRecord sub load expr.Span.Start
                                            | _ when automatic && isManaged f.Ty ->
                                                load @ managedRetainCode f.Ty expr.Span.Start
                                            | _ -> load

                                        f.Storage, valueCode)

                                let release =
                                    if automatic && not borrowable then
                                        [ LocalGet src ] @ managedReleaseCode actual expr.Span.Start
                                    else
                                        []

                                code @ [ LocalSet src ], fieldCodes, release)

                        let setup = prepared |> List.collect (fun (s, _, _) -> s)
                        let elementFields = prepared |> List.map (fun (_, f, _) -> f)

                        let cleanup =
                            prepared
                            |> List.map (fun (_, _, release) -> release)
                            |> List.rev
                            |> List.collect id

                        let fieldTypes = fields |> List.map (fun f -> f.Storage)

                        Ty.Table elementType,
                        setup
                        @ [ (if automatic then
                                 NewManagedRecordTable(temp, fieldTypes, elementFields)
                             else
                                 NewRecordTable(temp, fieldTypes, elementFields)) ]
                        @ cleanup
                    | _ ->
                        let valueCodes =
                            if automatic && isManaged elementType then
                                List.zip elements values
                                |> List.map (fun (element, (actual, code)) ->
                                    managedValueCode locals element actual code)
                            else
                                values |> List.map snd

                        if automatic then
                            Ty.Table elementType, [ NewManagedTable(temp, storageType elementType, valueCodes) ]
                        else
                            Ty.Table elementType, [ NewTable(temp, storageType elementType, valueCodes) ]
                | Member(receiver, name) when (tryConsoleColorMember locals receiver name |> Option.isSome) ->
                    tryConsoleColorMember locals receiver name |> Option.get
                | Member(receiver, name) when (tryUserEnumCase locals receiver name |> Option.isSome) ->
                    tryUserEnumCase locals receiver name |> Option.get
                | Member(receiver, name) when staticType locals receiver |> Option.isSome ->
                    let reference, typ = staticType locals receiver |> Option.get

                    match Map.tryFind typ packages.[reference].Enums with
                    | Some cases ->
                        match canonicalName reference cases name with
                        | Some caseName ->
                            let index = List.findIndex ((=) caseName) cases
                            Ty.Enum(packages.[reference].Name, typ), [ i32 index ]
                        | None -> abort "E106" ("Unknown enum case: " + name) expr.Span.Start
                    | None ->
                        match findSignature hostSignatures reference (typ + ".static." + name) with
                        | Some(index, _, ret) -> ret, [ HostFunctionCall index ]
                        | _ -> abort "E106" ("Unknown static member: " + name) expr.Span.Start
                | Member({ Kind = Name n }, fieldName) when
                    (match Map.tryFind n locals with
                     | Some((local: WasmLocal), Ty.Record _) -> scalarizedRecords.ContainsKey local.Index
                     | _ -> false)
                    ->
                    let (placeholderLocal: WasmLocal), recordType = Map.find n locals

                    match recordType with
                    | Ty.Record recordName ->
                        let field = recordField recordName fieldName expr.Span.Start
                        let info = scalarizedRecords.[placeholderLocal.Index]

                        match Map.tryFind field.Name info.Fields with
                        | Some(fieldLocal, fieldType) -> fieldType, [ LocalGet fieldLocal ]
                        | None -> abort "E106" ("Unknown scalarized record field: " + fieldName) expr.Span.Start
                    | _ -> abort "E106" ("Unknown scalarized record field: " + fieldName) expr.Span.Start
                | Member({ Kind = Name n }, name) when
                    ignoreCaseEquals name "Length"
                    && (match Map.tryFind n locals with
                        | Some((local: WasmLocal), _) -> scalarizedSlices.ContainsKey local.Index
                        | None -> false)
                    ->
                    let (placeholderLocal: WasmLocal), _ = Map.find n locals
                    let info = scalarizedSlices.[placeholderLocal.Index]
                    Ty.Int, [ LocalGet info.LengthLocal ]
                | Member(receiver, name) when ignoreCaseEquals name "Length" ->
                    let t, code = expression locals receiver

                    let receiverIsBorrowable =
                        match receiver.Kind with
                        | Name n when Map.containsKey n locals -> true
                        | Text _
                        | Null -> true
                        | _ -> false

                    match t with
                    | Ty.String when automatic && not receiverIsBorrowable ->
                        let temp = allocateLocal ValType.I32
                        let result = allocateLocal ValType.I32
                        let actual, owned = managedExpression locals receiver
                        let load = Load(ValType.I32, 4)

                        Ty.Int,
                        owned
                        @ [ LocalSet temp; LocalGet temp; load; LocalSet result ]
                        @ [ LocalGet temp ]
                        @ managedReleaseCode actual receiver.Span.Start
                        @ [ LocalGet result ]
                    | Ty.Table _ when automatic && not receiverIsBorrowable ->
                        let temp = allocateLocal ValType.I32
                        let result = allocateLocal ValType.I32
                        let actual, owned = managedExpression locals receiver
                        let load = Load(ValType.I32, 0)

                        Ty.Int,
                        owned
                        @ [ LocalSet temp; LocalGet temp; load; LocalSet result ]
                        @ [ LocalGet temp ]
                        @ managedReleaseCode actual receiver.Span.Start
                        @ [ LocalGet result ]
                    | Ty.Slice _ when automatic && not receiverIsBorrowable ->
                        let temp = allocateLocal ValType.I32
                        let result = allocateLocal ValType.I32
                        let actual, owned = managedExpression locals receiver
                        let load = Load(ValType.I32, 8)

                        Ty.Int,
                        owned
                        @ [ LocalSet temp; LocalGet temp; load; LocalSet result ]
                        @ [ LocalGet temp ]
                        @ managedReleaseCode actual receiver.Span.Start
                        @ [ LocalGet result ]
                    | Ty.Map _
                    | Ty.Set _ when automatic && not receiverIsBorrowable ->
                        let temp = allocateLocal ValType.I32
                        let result = allocateLocal ValType.I32
                        let actual, owned = managedExpression locals receiver
                        let load = Load(ValType.I32, 0)

                        Ty.Int,
                        owned
                        @ [ LocalSet temp; LocalGet temp; load; LocalSet result ]
                        @ [ LocalGet temp ]
                        @ managedReleaseCode actual receiver.Span.Start
                        @ [ LocalGet result ]
                    | Ty.String -> Ty.Int, code @ [ Load(ValType.I32, 4) ]
                    | Ty.Table _ -> Ty.Int, code @ [ Load(ValType.I32, 0) ]
                    | Ty.Slice _ -> Ty.Int, code @ [ Load(ValType.I32, 8) ]
                    | Ty.Map _
                    | Ty.Set _ -> Ty.Int, code @ [ Load(ValType.I32, 0) ]
                    | _ ->
                        let reference, native, _ = nativeInfo packages t receiver.Span.Start

                        match findSignature hostSignatures reference (native + ".get.Length") with
                        | Some(index, _, ret) -> ret, code @ [ HostFunctionCall index ]
                        | None ->
                            match findSignature hostSignatures reference (native + ".get." + name) with
                            | Some(index, _, ret) -> ret, code @ [ HostFunctionCall index ]
                            | None -> abort "E106" "Unknown Length property" expr.Span.Start
                | Member(receiver, name) ->
                    match tryRecordTableFieldRead expr with
                    | Some result -> result
                    | None ->
                        let typ, value = expression locals receiver

                        let receiverKnownNonNull =
                            match receiver.Kind with
                            | Name n when Map.containsKey n locals ->
                                let (local: WasmLocal), _ = Map.find n locals
                                nonNullLocals.Contains local.Index
                            | _ -> false

                        match typ with
                        | Ty.Record rname when VariantEncoding.isLayoutName rname ->
                            abort
                                "E105"
                                ("Variant field access requires a switch arm narrowing: " + format typ)
                                expr.Span.Start
                        | Ty.Record rname ->
                            let f = recordField rname name receiver.Span.Start

                            let fieldLoad =
                                if receiverKnownNonNull then
                                    LoadNonNull(f.Storage, f.Offset)
                                else
                                    Load(f.Storage, f.Offset)

                            recordFieldReads.Add expr |> ignore

                            if automatic && not (isBorrowedManagedExpr locals receiver) then
                                let recv = allocateLocal ValType.I32
                                let result = allocateLocal f.Storage

                                let field =
                                    [ LocalGet recv; fieldLoad ]
                                    @ (if isManaged f.Ty then
                                           managedRetainCode f.Ty expr.Span.Start
                                       else
                                           [])
                                    @ [ LocalSet result; LocalGet recv ]
                                    @ managedReleaseCode typ receiver.Span.Start
                                    @ [ LocalGet result ]

                                if isManaged f.Ty then
                                    ownedRecordFieldReads.Add expr |> ignore

                                f.Ty, value @ [ LocalSet recv ] @ field
                            else
                                f.Ty, value @ [ fieldLoad ]
                        | _ ->
                            let reference, native, _ = nativeInfo packages typ receiver.Span.Start

                            match findSignature hostSignatures reference (native + ".get." + name) with
                            | Some(index, _, ret) -> ret, value @ [ HostFunctionCall index ]
                            | _ -> abort "E106" ("Unknown property: " + name) expr.Span.Start
                | Intrinsic(name, typeArgument, nameArguments) ->
                    constOutput (evaluateIntrinsic expr name typeArgument nameArguments)
                | LabeledBlock _ -> compileLabeledBlock locals expr
                | DaoReset(receiver, aspectName) ->
                    (match receiver.Kind with
                     | Name tableName when daoBindings.ContainsKey tableName ->
                         match Map.tryFind aspectName daoAspects with
                         | None -> abort "E231" ("Unknown DAOP aspect: " + aspectName) expr.Span.Start
                         | Some _ ->
                             let present =
                                 daoBindings.[tableName].Entries
                                 |> List.exists (fun entry -> entry.Aspect.Name = aspectName)

                             if not present then
                                 abort
                                     "E237"
                                     ("Cannot reset absent DAOP aspect '" + aspectName + "' from '" + tableName + "'")
                                     expr.Span.Start

                             expression locals receiver
                     | _ ->
                         abort
                             "E234"
                             "Explicit DAOP contract reset requires a bound table parameter on the left of !-"
                             expr.Span.Start)
                | PipeVariant _ -> abort "E022" "|> Variant shorthand is only valid in a switch case" expr.Span.Start
                | Lambda _ -> abort "E105" "A lambda must be called directly or passed to map/filter" expr.Span.Start
                | Integer n -> Ty.Int, [ i32 n ]
                | UnsignedInteger n -> Ty.UInt, [ i32 (int n) ]
                | Float value -> Ty.Float, [ Constant(WasmConstant.F32 value) ]
                | Boolean b -> Ty.Bool, [ i32 (if b then 1 else 0) ]
                | Call({ Kind = Lambda(parameters, body) }, args) ->
                    if parameters.Length <> args.Length then
                        abort "E110" "Lambda argument count mismatch" expr.Span.Start

                    let parts =
                        List.zip parameters args
                        |> List.map (fun ((parameterName, typeRef), argument) ->
                            let expected = primitive expr.Span.Start typeRef
                            let actual, argumentCode, cleanup = managedArgument locals argument expected

                            if not (compatible expected actual) then
                                abort
                                    "E105"
                                    ("Expected " + format expected + ", got " + format actual)
                                    argument.Span.Start

                            let local = allocateLocal (storageType expected)
                            parameterName, (local, expected), argumentCode @ [ LocalSet local ], cleanup)

                    let lambdaLocals =
                        parts
                        |> List.fold
                            (fun current (parameterName, binding, _, _) -> Map.add parameterName binding current)
                            locals

                    let bodyType, rawBodyCode = expression lambdaLocals body

                    let bodyCode =
                        if automatic && isManaged bodyType then
                            managedValueCode lambdaLocals body bodyType rawBodyCode
                        else
                            rawBodyCode

                    let cleanup = parts |> List.collect (fun (_, _, _, c) -> c) |> List.rev
                    let argumentCode = parts |> List.collect (fun (_, _, code, _) -> code)

                    if bodyType = Ty.Void then
                        Ty.Void, argumentCode @ bodyCode @ cleanup
                    elif cleanup.IsEmpty then
                        bodyType, argumentCode @ bodyCode
                    else
                        let resultLocal = allocateLocal (storageType bodyType)

                        bodyType,
                        argumentCode
                        @ bodyCode
                        @ [ LocalSet resultLocal ]
                        @ cleanup
                        @ [ LocalGet resultLocal ]
                | Call({ Kind = Name name }, [ collection; { Kind = Lambda(parameters, body) } ]) when
                    (ignoreCaseEquals name "map" || ignoreCaseEquals name "filter")
                    && parameters.Length = 1
                    && not (Map.containsKey name signatures)
                    ->
                    let parameterName, parameterTypeRef = parameters.[0]
                    let parameterType = primitive expr.Span.Start parameterTypeRef
                    let collectionType, collectionRawCode = expression locals collection

                    let element =
                        match collectionType with
                        | Ty.Table(element) ->
                            if element <> Ty.Unknown && not (compatible element parameterType) then
                                abort
                                    "E105"
                                    ("Lambda parameter has type "
                                     + format parameterType
                                     + " but table element is "
                                     + format element)
                                    expr.Span.Start

                            if element = Ty.Unknown then parameterType else element
                        | _ -> abort "E105" ("Expected table<T>, got " + format collectionType) collection.Span.Start

                    let collectionLocal = allocateLocal ValType.I32

                    let isSimpleCollection =
                        match collection.Kind with
                        | Name n when Map.containsKey n locals -> true
                        | _ -> false

                    let collectionCleanup =
                        if automatic && not isSimpleCollection then
                            [ LocalGet collectionLocal ]
                            @ managedReleaseCode (Ty.Table element) collection.Span.Start
                        else
                            []

                    let itemLocal = allocateLocal (storageType element)
                    let indexLocal = allocateLocal ValType.I32

                    let readItem =
                        match element with
                        | Ty.Record rname ->
                            let elementSize = 4 * (recordFields rname collection.Span.Start).Length
                            let addrLocal = allocateLocal ValType.I32

                            [ LocalGet collectionLocal
                              Load(ValType.I32, 8)
                              LocalGet indexLocal
                              i32 elementSize
                              Numeric(ValType.I32, NumericOp.Multiply)
                              Numeric(ValType.I32, NumericOp.Add)
                              LocalSet addrLocal
                              LocalGet addrLocal
                              LocalSet itemLocal ]
                        | _ ->
                            [ LocalGet collectionLocal
                              LocalGet indexLocal
                              TableGet(storageType element)
                              LocalSet itemLocal ]

                    let lambdaLocals = Map.add parameterName (itemLocal, parameterType) locals

                    if ignoreCaseEquals name "filter" then
                        let conditionType, conditionCode = expression lambdaLocals body

                        if conditionType <> Ty.Bool then
                            abort "E105" "filter predicate must return bool" body.Span.Start

                        let resultTable = allocateLocal ValType.I32
                        let resultTableTemp = allocateLocal ValType.I32
                        let sourceLength = allocateLocal ValType.I32
                        let resultLength = allocateLocal ValType.I32
                        let conditionLocal = allocateLocal ValType.I32

                        let resultElementSize =
                            match element with
                            | Ty.Record rname -> 4 * (recordFields rname expr.Span.Start).Length
                            | _ -> 4

                        let appendSelected =
                            match element with
                            | Ty.Record rname ->
                                let addressLocal = allocateLocal ValType.I32

                                let fieldOps =
                                    recordFields rname expr.Span.Start
                                    |> List.collect (fun field ->
                                        let tmp = allocateLocal field.Storage
                                        let load = [ LocalGet itemLocal; Load(field.Storage, field.Offset) ]

                                        let copied =
                                            match field.Ty with
                                            | Ty.Record sub -> copyRecord sub load expr.Span.Start
                                            | _ when automatic && isManaged field.Ty ->
                                                load @ managedRetainCode field.Ty expr.Span.Start
                                            | _ -> load

                                        copied
                                        @ [ LocalSet tmp
                                            LocalGet addressLocal
                                            LocalGet tmp
                                            Store(field.Storage, field.Offset) ])

                                [ LocalGet resultTable
                                  LoadNonNull(ValType.I32, 8)
                                  LocalGet resultLength
                                  i32 resultElementSize
                                  Numeric(ValType.I32, NumericOp.Multiply)
                                  Numeric(ValType.I32, NumericOp.Add)
                                  LocalSet addressLocal ]
                                @ fieldOps
                                @ [ LocalGet resultLength
                                    i32 1
                                    Numeric(ValType.I32, NumericOp.Add)
                                    LocalSet resultLength ]
                            | _ ->
                                let valueLocal = allocateLocal (storageType element)

                                [ LocalGet itemLocal ]
                                @ (if automatic && isManaged element then
                                       managedRetainCode element expr.Span.Start
                                   else
                                       [])
                                @ [ LocalSet valueLocal
                                    LocalGet resultTable
                                    LoadNonNull(ValType.I32, 8)
                                    LocalGet resultLength
                                    i32 4
                                    Numeric(ValType.I32, NumericOp.Multiply)
                                    Numeric(ValType.I32, NumericOp.Add)
                                    LocalGet valueLocal
                                    Store(storageType element, 0)
                                    LocalGet resultLength
                                    i32 1
                                    Numeric(ValType.I32, NumericOp.Add)
                                    LocalSet resultLength ]

                        let appendSelectedFull = appendSelected

                        let loopBody =
                            readItem
                            @ conditionCode
                            @ [ LocalSet conditionLocal
                                LocalGet conditionLocal
                                IfBlock(appendSelectedFull, []) ]

                        Ty.Table element,
                        collectionRawCode
                        @ [ LocalSet collectionLocal
                            LocalGet collectionLocal
                            Load(ValType.I32, 0)
                            LocalSet sourceLength
                            (if automatic then
                                 NewManagedTable(resultTableTemp, storageType element, [])
                             else
                                 NewTable(resultTableTemp, storageType element, []))
                            LocalSet resultTable
                            LocalGet resultTable
                            LocalGet sourceLength
                            TableGrow resultElementSize
                            i32 0
                            LocalSet resultLength
                            i32 0
                            LocalSet indexLocal
                            WhileBlock(
                                [ LocalGet indexLocal
                                  LocalGet sourceLength
                                  Numeric(ValType.I32, NumericOp.LessThan) ],
                                loopBody
                                @ [ LocalGet indexLocal
                                    i32 1
                                    Numeric(ValType.I32, NumericOp.Add)
                                    LocalSet indexLocal ]
                            )
                            LocalGet resultTable
                            LocalGet resultLength
                            Store(ValType.I32, 0)
                            LocalGet resultTable ]
                        @ collectionCleanup
                    else
                        let resultType, bodyCode = expression lambdaLocals body

                        if resultType = Ty.Void then
                            abort "E104" "map lambda cannot return void" body.Span.Start

                        match resultType with
                        | Ty.Record rname ->
                            let fields = recordFields rname body.Span.Start
                            let elementSize = 4 * fields.Length
                            let resultTable = allocateLocal ValType.I32
                            let resultTableTemp = allocateLocal ValType.I32
                            let sourceLength = allocateLocal ValType.I32
                            let sourceRecordLocal = allocateLocal ValType.I32
                            let resultAddress = allocateLocal ValType.I32

                            let ownedBodyCode =
                                copyRecordValue lambdaLocals body resultType resultType bodyCode body.Span.Start

                            let fieldOps =
                                fields
                                |> List.collect (fun field ->
                                    let tmp = allocateLocal field.Storage
                                    let load = [ LocalGet sourceRecordLocal; Load(field.Storage, field.Offset) ]

                                    let copied =
                                        match field.Ty with
                                        | Ty.Record sub when automatic && recordIsLeaf sub body.Span.Start ->
                                            load @ managedRetainCode field.Ty body.Span.Start
                                        | Ty.Record sub -> copyRecord sub load body.Span.Start
                                        | _ when automatic && isManaged field.Ty ->
                                            load @ managedRetainCode field.Ty body.Span.Start
                                        | _ -> load

                                    copied
                                    @ [ LocalSet tmp
                                        LocalGet resultAddress
                                        LocalGet tmp
                                        Store(field.Storage, field.Offset) ])

                            let sourceRelease =
                                if automatic then
                                    [ LocalGet sourceRecordLocal ] @ managedReleaseCode resultType body.Span.Start
                                else
                                    []

                            let loopBody =
                                readItem
                                @ ownedBodyCode
                                @ [ LocalSet sourceRecordLocal
                                    LocalGet resultTable
                                    LoadNonNull(ValType.I32, 8)
                                    LocalGet indexLocal
                                    i32 elementSize
                                    Numeric(ValType.I32, NumericOp.Multiply)
                                    Numeric(ValType.I32, NumericOp.Add)
                                    LocalSet resultAddress ]
                                @ fieldOps
                                @ sourceRelease

                            Ty.Table resultType,
                            collectionRawCode
                            @ [ LocalSet collectionLocal
                                LocalGet collectionLocal
                                Load(ValType.I32, 0)
                                LocalSet sourceLength
                                (if automatic then
                                     NewManagedTable(resultTableTemp, storageType resultType, [])
                                 else
                                     NewTable(resultTableTemp, storageType resultType, []))
                                LocalSet resultTable
                                LocalGet resultTable
                                LocalGet sourceLength
                                TableGrow elementSize
                                i32 0
                                LocalSet indexLocal
                                WhileBlock(
                                    [ LocalGet indexLocal
                                      LocalGet sourceLength
                                      Numeric(ValType.I32, NumericOp.LessThan) ],
                                    loopBody
                                    @ [ LocalGet indexLocal
                                        i32 1
                                        Numeric(ValType.I32, NumericOp.Add)
                                        LocalSet indexLocal ]
                                )
                                LocalGet resultTable
                                LocalGet sourceLength
                                Store(ValType.I32, 0)
                                LocalGet resultTable ]
                            @ collectionCleanup
                        | _ ->
                            let ownedBodyCode, bodyCleanup =
                                if automatic && isManaged resultType then
                                    let owned = managedValueCode lambdaLocals body resultType bodyCode
                                    owned, []
                                else
                                    bodyCode, []

                            let resultTable = allocateLocal ValType.I32
                            let resultTableTemp = allocateLocal ValType.I32
                            let sourceLength = allocateLocal ValType.I32
                            let valueLocal = allocateLocal (storageType resultType)

                            let loopBody =
                                readItem
                                @ ownedBodyCode
                                @ [ LocalSet valueLocal
                                    LocalGet resultTable
                                    LoadNonNull(ValType.I32, 8)
                                    LocalGet indexLocal
                                    i32 4
                                    Numeric(ValType.I32, NumericOp.Multiply)
                                    Numeric(ValType.I32, NumericOp.Add)
                                    LocalGet valueLocal
                                    Store(storageType resultType, 0) ]
                                @ bodyCleanup

                            Ty.Table resultType,
                            collectionRawCode
                            @ [ LocalSet collectionLocal
                                LocalGet collectionLocal
                                Load(ValType.I32, 0)
                                LocalSet sourceLength
                                (if automatic then
                                     NewManagedTable(resultTableTemp, storageType resultType, [])
                                 else
                                     NewTable(resultTableTemp, storageType resultType, []))
                                LocalSet resultTable
                                LocalGet resultTable
                                LocalGet sourceLength
                                TableGrow 4
                                i32 0
                                LocalSet indexLocal
                                WhileBlock(
                                    [ LocalGet indexLocal
                                      LocalGet sourceLength
                                      Numeric(ValType.I32, NumericOp.LessThan) ],
                                    loopBody
                                    @ [ LocalGet indexLocal
                                        i32 1
                                        Numeric(ValType.I32, NumericOp.Add)
                                        LocalSet indexLocal ]
                                )
                                LocalGet resultTable
                                LocalGet sourceLength
                                Store(ValType.I32, 0)
                                LocalGet resultTable ]
                            @ collectionCleanup
                | Call({ Kind = Name name }, [ argument ]) when
                    (syntax.Members
                     |> List.exists (function
                         | Unit unit -> unit.Name = name
                         | _ -> false))
                    || (packages
                        |> Map.toList
                        |> List.exists (fun (_, package) -> package.Units.ContainsKey name))
                    ->
                    let unitType = primitive expr.Span.Start (NamedType [ name ])
                    let actualType, code = expression locals argument

                    match unitType with
                    | Ty.Unit(_, baseType, _) when actualType = baseType -> unitType, code
                    | _ ->
                        abort
                            "E105"
                            ("Unit constructor " + name + " expects its primitive base type")
                            argument.Span.Start
                | Call({ Kind = Name name }, [ argument ]) when
                    ignoreCaseEquals name "int"
                    || ignoreCaseEquals name "float"
                    || ignoreCaseEquals name "uint"
                    || ignoreCaseEquals name "u32"
                    ->
                    let target =
                        if ignoreCaseEquals name "int" then Ty.Int
                        elif ignoreCaseEquals name "float" then Ty.Float
                        else Ty.UInt

                    let actualType, code = expression locals argument

                    match target, actualType with
                    | Ty.Int, Ty.Int
                    | Ty.UInt, Ty.UInt
                    | Ty.Float, Ty.Float
                    | Ty.UInt, Ty.Int
                    | Ty.Int, Ty.UInt -> target, code
                    | Ty.Int, Ty.Unit(_, Ty.Int, _)
                    | Ty.Int, Ty.Unit(_, Ty.UInt, _)
                    | Ty.UInt, Ty.Unit(_, Ty.Int, _)
                    | Ty.UInt, Ty.Unit(_, Ty.UInt, _)
                    | Ty.Float, Ty.Unit(_, Ty.Float, _) -> target, code
                    | _ ->
                        abort
                            "E105"
                            ("Explicit conversion to "
                             + format target
                             + " does not accept "
                             + format actualType)
                            expr.Span.Start
                | Call({ Kind = Name name }, args) ->
                    if Map.containsKey name locals then
                        abort "E108" "A local value is not callable" expr.Span.Start

                    if daoAspects.ContainsKey name then
                        abort
                            "E246"
                            ("DAOP aspect '" + name + "' cannot be called as a function; bind it with !:")
                            expr.Span.Start

                    let makeTagged (tag: int) (payloadType: Ty) (payloadCode: WasmInstruction list) =
                        let temp = allocateLocal ValType.I32
                        let fields = [ ValType.I32, [ i32 tag ]; storageType payloadType, payloadCode ]

                        if automatic then
                            NewManagedRecord(temp, fields)
                        else
                            NewRecord(temp, fields)

                    let constructorResult =
                        match name, args with
                        | name, [ arg ] when ignoreCaseEquals name "some" ->
                            let actual, code =
                                let actual, code = expression locals arg

                                if automatic && isManaged actual then
                                    actual, managedExpression locals arg |> snd
                                else
                                    actual, code

                            Some(Ty.Option actual, [ makeTagged 1 actual code ])
                        | name, [] when ignoreCaseEquals name "none" ->
                            Some(Ty.Option Ty.Unknown, [ makeTagged 0 Ty.Int [ i32 0 ] ])
                        | name, [] when ignoreCaseEquals name "ok" ->
                            Some(Ty.Result(Ty.Void, Ty.Unknown), [ makeTagged 1 Ty.Void [ i32 0 ] ])
                        | name, [ arg ] when ignoreCaseEquals name "ok" ->
                            let actual, rawCode = expression locals arg

                            let actual, code =
                                if actual = Ty.Void then
                                    actual, rawCode @ [ i32 0 ]
                                elif automatic && isManaged actual then
                                    actual, managedExpression locals arg |> snd
                                else
                                    actual, rawCode

                            Some(Ty.Result(actual, Ty.Unknown), [ makeTagged 1 actual code ])
                        | name, [ arg ] when ignoreCaseEquals name "err" ->
                            let actual, code =
                                let actual, code = expression locals arg

                                if automatic && isManaged actual then
                                    actual, managedExpression locals arg |> snd
                                else
                                    actual, code

                            Some(Ty.Result(Ty.Unknown, actual), [ makeTagged 0 actual code ])
                        | _ -> None

                    match constructorResult with
                    | Some(resultType, code) -> resultType, code
                    | None ->
                        let target =
                            match Map.tryFind name signatures with
                            | Some(call, parameters, result) -> Some(FunctionCall call, parameters, result)
                            | None ->
                                match importedCallable name expr.Span.Start with
                                | Some importedTarget -> Some importedTarget
                                | None when inlineDepth > 0 ->
                                    Map.tryFind name allPackageFunctionDeclarations
                                    |> Option.bind (fun (reference, declaration) ->
                                        findSignature packageSignatures reference declaration.Name
                                        |> Option.map (fun (call, parameters, result) ->
                                            FunctionCall call, parameters, result))
                                | None -> None

                        match target with
                        | None -> abort "E100" ("Unknown function '" + name + "'") expr.Span.Start
                        | Some(instruction, parameters, ret) ->
                            if List.length args <> List.length parameters then
                                abort "E110" "Function argument count mismatch" expr.Span.Start

                            let helperDecl = Map.tryFind name functionDeclarations

                            args
                            |> List.iteri (fun index arg ->
                                match arg.Kind with
                                | Name argumentName when daoBindings.ContainsKey argumentName ->
                                    let destinationHasContract =
                                        match helperDecl with
                                        | Some declaration when index < declaration.Parameters.Length ->
                                            declaration.Parameters.[index].Dao.IsSome
                                        | _ -> false

                                    if not destinationHasContract then
                                        abort
                                            "E239"
                                            ("DAOP contract on '"
                                             + argumentName
                                             + "' would be stripped when calling '"
                                             + name
                                             + "'")
                                            arg.Span.Start
                                | DaoReset({ Kind = Name argumentName }, _) when daoBindings.ContainsKey argumentName ->
                                    ()
                                | _ -> ())

                            let inlineCandidate, allowControlFlowInlining =
                                match Map.tryFind name functionDeclarations with
                                | Some declaration -> Some declaration, true
                                | None ->
                                    match Map.tryFind name moduleFunctionDeclarations with
                                    | Some declaration ->
                                        if inlineContextMatches name then
                                            Some declaration, true
                                        else
                                            None, false
                                    | None ->
                                        match Map.tryFind name packageFunctionDeclarations with
                                        | Some(_, declaration) when
                                            inlineContextMatches name && packageFunctionInlineSafe declaration
                                            ->
                                            Some declaration, true
                                        | _ -> None, false

                            let inlineSelection =
                                match inlineCandidate with
                                | Some declaration ->
                                    let parameterNames =
                                        declaration.Parameters
                                        |> List.map (fun parameter -> parameter.Name)
                                        |> Set.ofList

                                    let declaredName (statement: Statement) =
                                        match statement.Kind with
                                        | Variable(name, _, _)
                                        | StatementKind.Constant(name, _, _) -> Some name
                                        | _ -> None

                                    let rec statementUsesAllowed allowed (statement: Statement) =
                                        let expressionOk (value: Expr) =
                                            expressionUsesOnlyParameters true allowed value

                                        let statementsOk environment (items: Statement list) =
                                            items |> List.forall (statementUsesAllowed environment)

                                        match statement.Kind with
                                        | Variable(_, typeRef, initial) ->
                                            (initial |> Option.forall expressionOk)
                                            && not (isManaged (primitive statement.Span.Start typeRef))
                                        | StatementKind.Constant(_, typeRef, initial) ->
                                            expressionOk initial
                                            && not (isManaged (primitive statement.Span.Start typeRef))
                                        | Assignment(target, value)
                                        | CompoundAssignment(target, _, value) ->
                                            expressionOk target && expressionOk value
                                        | ExpressionStatement value -> expressionOk value
                                        | Return(Some value) -> expressionOk value
                                        | Return None -> false
                                        | If(condition, yes, no) ->
                                            expressionOk condition
                                            && statementsOk allowed yes
                                            && statementsOk allowed no
                                        | While(condition, body) -> expressionOk condition && statementsOk allowed body
                                        | For(initial, condition, increment, body) ->
                                            let loopEnvironment =
                                                match declaredName initial with
                                                | Some name -> Set.add name allowed
                                                | None -> allowed

                                            statementUsesAllowed allowed initial
                                            && expressionUsesOnlyParameters true loopEnvironment condition
                                            && statementUsesAllowed loopEnvironment increment
                                            && statementsOk loopEnvironment body
                                        | ForIn(itemName, itemType, collection, body) ->
                                            expressionOk collection
                                            && not (isManaged (primitive statement.Span.Start itemType))
                                            && statementsOk (Set.add itemName allowed) body
                                        | ForRange(name, startValue, finishValue, _, body) ->
                                            expressionOk startValue
                                            && expressionOk finishValue
                                            && statementsOk (Set.add name allowed) body
                                        | Switch(discriminant, cases, defaultBody) ->
                                            expressionOk discriminant
                                            && (cases
                                                |> List.forall (fun case ->
                                                    List.forall expressionOk case.Values
                                                    && statementsOk allowed case.Arm))
                                            && (defaultBody |> Option.forall (statementsOk allowed))
                                        | Labeled(_, inner)
                                        | DaoWrapped(_, _, inner) -> statementUsesAllowed allowed inner
                                        | BreakLabel(_, value) -> value |> Option.forall expressionOk
                                        | Break
                                        | Continue
                                        | ContinueLabel _ -> true
                                        | Defer _ -> false

                                    let rec selectStatements allowed statements =
                                        match statements with
                                        | [ { Kind = Return(Some body) } ] when
                                            expressionUsesOnlyParameters true allowed body
                                            ->
                                            Some(statements, body)
                                        | { Kind = Variable(name, typeRef, Some initial) } as statement :: rest when
                                            expressionUsesOnlyParameters true allowed initial
                                            && not (isManaged (primitive expr.Span.Start typeRef))
                                            ->
                                            selectStatements (Set.add name allowed) rest
                                            |> Option.map (fun (remaining, body) -> statement :: remaining, body)
                                        | { Kind = StatementKind.Constant(name, typeRef, initial) } as statement :: rest when
                                            expressionUsesOnlyParameters true allowed initial
                                            && not (isManaged (primitive expr.Span.Start typeRef))
                                            ->
                                            selectStatements (Set.add name allowed) rest
                                            |> Option.map (fun (remaining, body) -> statement :: remaining, body)
                                        | statement :: rest when
                                            allowControlFlowInlining && statementUsesAllowed allowed statement
                                            ->
                                            selectStatements allowed rest
                                            |> Option.map (fun (remaining, body) -> statement :: remaining, body)
                                        | _ -> None

                                    let rec selectControlExpression statements =
                                        match statements with
                                        | [ { Kind = Return(Some body) } ] -> Some body
                                        | { Kind = If(condition, yes, no) } :: rest ->
                                            let elseExpression =
                                                if no.IsEmpty then
                                                    selectControlExpression rest
                                                else
                                                    selectControlExpression no

                                            match selectControlExpression yes, elseExpression with
                                            | Some yesBody, Some noBody ->
                                                Some
                                                    { expr with
                                                        Kind = IfExpression(condition, yesBody, noBody) }
                                            | _ -> None
                                        | _ -> None

                                    let recursive =
                                        if Map.containsKey name functionDeclarations then
                                            localRecursiveNames.Contains name
                                        elif Map.containsKey name moduleFunctionDeclarations then
                                            moduleRecursiveNames.Contains name
                                        elif Map.containsKey name allPackageFunctionDeclarations then
                                            packageRecursiveNames.Contains name
                                        else
                                            false

                                    if
                                        inlineDepth < 4
                                        && not (
                                            declaration.Parameters
                                            |> List.exists (fun parameter -> parameter.Dao.IsSome)
                                        )
                                        && not recursive
                                    then
                                        match
                                            (if Map.containsKey name functionDeclarations then
                                                 None
                                             else
                                                 selectControlExpression declaration.Body)
                                        with
                                        | Some body when expressionUsesOnlyParameters true parameterNames body ->
                                            Some(
                                                declaration,
                                                [ { declaration.Body.Head with
                                                      Kind = Return(Some body) } ],
                                                body
                                            )
                                        | _ ->
                                            selectStatements parameterNames declaration.Body
                                            |> Option.map (fun (statements, body) -> declaration, statements, body)
                                    else
                                        None
                                | None -> None

                            match inlineSelection with
                            | Some(declaration, statements, body) ->
                                let inlineScalarCandidateNames = ScalarReplacement.candidateNames declaration

                                let parts =
                                    List.zip (List.zip declaration.Parameters args) parameters
                                    |> List.map (fun (((parameter: FunctionParameter), argument), expected) ->
                                        let actual, argumentCode, cleanup = managedArgument locals argument expected

                                        if not (compatible expected actual) then
                                            abort
                                                "E105"
                                                ("Expected " + format expected + ", got " + format actual)
                                                argument.Span.Start

                                        let local = allocateLocal (storageType expected)
                                        parameter.Name, (local, expected), argumentCode @ [ LocalSet local ], cleanup)

                                let mutable inlineLocals =
                                    parts
                                    |> List.fold
                                        (fun current (parameterName, binding, _, _) ->
                                            Map.add parameterName binding current)
                                        locals

                                let earlyReturn =
                                    statements.Length > 1
                                    && daoContainsReturn (statements |> List.take (statements.Length - 1))

                                let inlineResultTarget =
                                    if List.exists statementRequiresInlineControlTarget statements || earlyReturn then
                                        let resultLocal = allocateLocal (storageType ret)
                                        let flagLocal = allocateLocal ValType.I32

                                        Some
                                            { ResultLocal = resultLocal
                                              FlagLocal = flagLocal
                                              ReturnType = ret
                                              BaseBlockDepth = expressionBlockDepth.Value }
                                    else
                                        None

                                let declarationCode = ResizeArray<WasmInstruction>()
                                let mutable bodyType = Ty.Void
                                let mutable rawBodyCode: WasmInstruction list = []
                                let savedInlineConsts = knownConsts.Value

                                knownConsts.Value <-
                                    declaration.Parameters
                                    |> List.fold
                                        (fun (constants: Map<string, ConstValue>) parameter ->
                                            Map.remove parameter.Name constants)
                                        savedInlineConsts

                                inlineDepth <- inlineDepth + 1

                                match inlineResultTarget with
                                | Some target -> inlineReturnTargets.Value <- target :: inlineReturnTargets.Value
                                | None -> ()

                                inlineReturnTypes.Value <- ret :: inlineReturnTypes.Value

                                try
                                    for statement in statements |> List.take (statements.Length - 1) do
                                        match statement.Kind with
                                        | Variable(name, typeRef, Some initial) ->
                                            let declared = primitive expr.Span.Start typeRef
                                            let actual, initialCode = expression inlineLocals initial

                                            if not (compatible declared actual) then
                                                abort
                                                    "E105"
                                                    ("Expected " + format declared + ", got " + format actual)
                                                    statement.Span.Start

                                            let local = allocateLocal (storageType declared)
                                            declarationCode.AddRange(initialCode @ [ LocalSet local ])
                                            inlineLocals <- Map.add name (local, declared) inlineLocals
                                        | StatementKind.Constant(name, typeRef, initial) ->
                                            let declared = primitive expr.Span.Start typeRef

                                            let scalarized =
                                                if inlineScalarCandidateNames.Contains name then
                                                    tryScalarizeResultConstant inlineLocals name declared initial
                                                else
                                                    None

                                            match scalarized with
                                            | Some(nextLocals, valueCode) ->
                                                declarationCode.AddRange(valueCode)
                                                inlineLocals <- nextLocals
                                            | None ->
                                                let actual, initialCode = expression inlineLocals initial

                                                if not (compatible declared actual) then
                                                    abort
                                                        "E105"
                                                        ("Expected " + format declared + ", got " + format actual)
                                                        statement.Span.Start

                                                let local = allocateLocal (storageType declared)
                                                declarationCode.AddRange(initialCode @ [ LocalSet local ])
                                                inlineLocals <- Map.add name (local, declared) inlineLocals
                                        | _ ->
                                            let compiledLocals, _, statementCode, _ =
                                                statementCompile (inlineLocals, 0, []) [] statement

                                            declarationCode.AddRange statementCode
                                            inlineLocals <- compiledLocals

                                    let compiledType, compiledCode = expression inlineLocals body
                                    bodyType <- compiledType
                                    rawBodyCode <- compiledCode
                                finally
                                    inlineDepth <- inlineDepth - 1
                                    inlineReturnTypes.Value <- List.tail inlineReturnTypes.Value
                                    knownConsts.Value <- savedInlineConsts

                                    match inlineResultTarget with
                                    | Some _ -> inlineReturnTargets.Value <- List.tail inlineReturnTargets.Value
                                    | None -> ()

                                if not (compatible ret bodyType) then
                                    abort
                                        "E105"
                                        ("Inlined function returned " + format bodyType + ", expected " + format ret)
                                        expr.Span.Start

                                let bodyCode =
                                    if automatic && isManaged ret then
                                        List.ofSeq declarationCode @ managedValueCode inlineLocals body ret rawBodyCode
                                    else
                                        List.ofSeq declarationCode @ rawBodyCode

                                let inlineSourceReference =
                                    if allowControlFlowInlining then
                                        Map.tryFind name moduleFunctionReferences
                                    else
                                        None

                                let bodyCode =
                                    match inlineSourceReference with
                                    | Some reference when emitSourcePoints && owner <> Some reference ->
                                        [ SourceFile reference ] @ bodyCode
                                    | _ -> bodyCode

                                let bodyCode =
                                    match inlineResultTarget with
                                    | Some target ->
                                        [ i32 1; LocalSet target.FlagLocal ]
                                        @ zeroValue target.ReturnType
                                        @ [ LocalSet target.ResultLocal ]
                                        @ [ WhileBlock(
                                                [ LocalGet target.FlagLocal ],
                                                bodyCode
                                                @ [ LocalSet target.ResultLocal; i32 0; LocalSet target.FlagLocal ]
                                            ) ]
                                        @ [ LocalGet target.ResultLocal ]
                                    | None -> bodyCode

                                let bodyCode =
                                    match inlineSourceReference with
                                    | Some reference when emitSourcePoints && owner <> Some reference ->
                                        let restoreSource =
                                            match owner with
                                            | Some ownerReference -> SourceFile ownerReference
                                            | None -> SourceFile "\u0000main"

                                        bodyCode @ [ restoreSource ]
                                    | _ -> bodyCode

                                let cleanup = parts |> List.map (fun (_, _, _, c) -> c) |> List.rev |> List.concat
                                let argumentCode = parts |> List.collect (fun (_, _, code, _) -> code)

                                if ret = Ty.Void then
                                    Ty.Void, argumentCode @ bodyCode @ cleanup
                                elif cleanup.IsEmpty then
                                    ret, argumentCode @ bodyCode
                                else
                                    let resultLocal = allocateLocal (storageType ret)

                                    ret,
                                    argumentCode
                                    @ bodyCode
                                    @ [ LocalSet resultLocal ]
                                    @ cleanup
                                    @ [ LocalGet resultLocal ]
                            | None ->
                                let arguments, cleanup = argumentsCode locals args parameters
                                ret, arguments @ [ instruction ] @ cleanup
                | ColonCall({ Kind = Name alias }, name, args) when
                    Map.containsKey alias aliases && not (Map.containsKey alias locals)
                    ->

                    let reference =
                        Map.tryFind alias aliases
                        |> Option.defaultWith (fun () ->
                            abort "E101" ("Unknown package alias: " + alias) expr.Span.Start)

                    if not (importHasName imported reference name) then
                        abort "E108" ("Package function is not imported: " + name) expr.Span.Start

                    let target =
                        match findSignature hostSignatures reference name with
                        | Some(call, parameters, result) -> Some(HostFunctionCall call, parameters, result)
                        | None ->
                            findSignature packageSignatures reference name
                            |> Option.map (fun (call, parameters, result) -> FunctionCall call, parameters, result)

                    match target with
                    | None -> abort "E108" ("Unknown package function: " + name) expr.Span.Start
                    | Some(instruction, parameters, ret) ->
                        if args.Length <> parameters.Length then
                            abort "E110" "Host argument count mismatch" expr.Span.Start

                        let arguments, cleanup = argumentsCode locals args parameters
                        ret, arguments @ [ instruction ] @ cleanup
                | ColonCall({ Kind = Name "map" }, methodName, []) when
                    ignoreCaseEquals methodName "new"
                    && not (Map.containsKey "map" locals)
                    && not (Map.containsKey "map" aliases)
                    ->
                    Ty.Map(Ty.Unknown, Ty.Unknown), [ HostFunctionCall(runtimeCall "map.create" expr.Span.Start) ]
                | ColonCall({ Kind = Name "map" }, methodName, [ capacityArg ]) when
                    ignoreCaseEquals methodName "new"
                    && not (Map.containsKey "map" locals)
                    && not (Map.containsKey "map" aliases)
                    ->
                    let capacityType, capacityCode = expression locals capacityArg

                    if capacityType <> Ty.Int then
                        abort "E105" "map:new(capacity) expects an int capacity" capacityArg.Span.Start

                    Ty.Map(Ty.Unknown, Ty.Unknown),
                    capacityCode
                    @ [ HostFunctionCall(runtimeCall "map.create.capacity" expr.Span.Start) ]
                | ColonCall({ Kind = Name "set" }, methodName, []) when
                    ignoreCaseEquals methodName "new"
                    && not (Map.containsKey "set" locals)
                    && not (Map.containsKey "set" aliases)
                    ->
                    Ty.Set Ty.Unknown, [ HostFunctionCall(runtimeCall "map.create" expr.Span.Start) ]
                | ColonCall({ Kind = Name "set" }, methodName, [ capacityArg ]) when
                    ignoreCaseEquals methodName "new"
                    && not (Map.containsKey "set" locals)
                    && not (Map.containsKey "set" aliases)
                    ->
                    let capacityType, capacityCode = expression locals capacityArg

                    if capacityType <> Ty.Int then
                        abort "E105" "set:new(capacity) expects an int capacity" capacityArg.Span.Start

                    Ty.Set Ty.Unknown,
                    capacityCode
                    @ [ HostFunctionCall(runtimeCall "map.create.capacity" expr.Span.Start) ]
                | ColonCall(receiver, methodName, [ condition ]) when ignoreCaseEquals methodName "__FilterBy" ->
                    let collectionType, collectionRawCode = expression locals receiver

                    let element =
                        match collectionType with
                        | Ty.Table element -> element
                        | _ ->
                            abort
                                "E105"
                                ("Table selection requires a table, got " + format collectionType)
                                receiver.Span.Start

                    let receiverIsSimple =
                        match receiver.Kind with
                        | Name n when Map.containsKey n locals -> true
                        | _ -> false

                    let tableLocal = allocateLocal ValType.I32

                    let collectionCleanup =
                        if automatic && not receiverIsSimple then
                            [ LocalGet tableLocal ]
                            @ managedReleaseCode (Ty.Table element) receiver.Span.Start
                        else
                            []

                    let itemName = "$filter_item"
                    let itemLocal = allocateLocal (storageType element)
                    let indexLocal = allocateLocal ValType.I32
                    let sourceLength = allocateLocal ValType.I32
                    let resultTable = allocateLocal ValType.I32
                    let resultTableTemp = allocateLocal ValType.I32
                    let resultLength = allocateLocal ValType.I32
                    let conditionLocal = allocateLocal ValType.I32
                    let addressLocal = allocateLocal ValType.I32

                    let rec rewriteFieldNames (value: Expr) =
                        let rewritten (kind: ExprKind) : Expr = { value with Kind = kind }

                        match value.Kind with
                        | Name name ->
                            match element with
                            | Ty.Record rname when
                                (recordFields rname value.Span.Start)
                                |> List.exists (fun field -> field.Name = name)
                                ->
                                ({ Kind =
                                    Member(
                                        { Kind = Name itemName
                                          Span = value.Span },
                                        name
                                    )
                                   Span = value.Span }
                                : Expr)
                            | _ -> value
                        | TypeApplication(target, typeArguments) ->
                            rewritten (TypeApplication(rewriteFieldNames target, typeArguments))
                        | Member(inner, field) -> rewritten (Member(rewriteFieldNames inner, field))
                        | Call(callee, arguments) ->
                            rewritten (Call(rewriteFieldNames callee, arguments |> List.map rewriteFieldNames))
                        | ColonCall(inner, methodName, arguments) ->
                            rewritten (
                                ColonCall(rewriteFieldNames inner, methodName, arguments |> List.map rewriteFieldNames)
                            )
                        | OptionalMember(inner, field) -> rewritten (OptionalMember(rewriteFieldNames inner, field))
                        | OptionalColonCall(inner, methodName, arguments) ->
                            rewritten (
                                OptionalColonCall(
                                    rewriteFieldNames inner,
                                    methodName,
                                    arguments |> List.map rewriteFieldNames
                                )
                            )
                        | Table elements -> rewritten (Table(elements |> List.map rewriteFieldNames))
                        | Binary(operator, left, right) ->
                            rewritten (Binary(operator, rewriteFieldNames left, rewriteFieldNames right))
                        | Unary(operator, operand) -> rewritten (Unary(operator, rewriteFieldNames operand))
                        | Interpolated parts ->
                            let mapPart part =
                                match part with
                                | LiteralPart _ -> part
                                | HolePart hole -> HolePart(rewriteFieldNames hole)

                            rewritten (Interpolated(parts |> List.map mapPart))
                        | IfExpression(condition, yes, no) ->
                            rewritten (
                                IfExpression(rewriteFieldNames condition, rewriteFieldNames yes, rewriteFieldNames no)
                            )
                        | SwitchExpression(discriminant, cases, defaultArm) ->
                            let mapCase (case: SwitchCase<Expr>) =
                                { case with
                                    Values = case.Values |> List.map rewriteFieldNames
                                    Arm = rewriteFieldNames case.Arm }

                            rewritten (
                                SwitchExpression(
                                    rewriteFieldNames discriminant,
                                    cases |> List.map mapCase,
                                    defaultArm |> Option.map rewriteFieldNames
                                )
                            )
                        | RecordLiteral(name, fields) ->
                            rewritten (
                                RecordLiteral(
                                    name,
                                    fields
                                    |> List.map (fun (fieldName, fieldValue) ->
                                        fieldName, rewriteFieldNames fieldValue)
                                )
                            )
                        | ErrorPropagation(inner) -> rewritten (ErrorPropagation(rewriteFieldNames inner))
                        | Coalesce(left, fallback) ->
                            rewritten (Coalesce(rewriteFieldNames left, rewriteFieldNames fallback))
                        | OrElseControl(inner, body) -> rewritten (OrElseControl(rewriteFieldNames inner, body))
                        | RangeSlice(receiver, startIndex, endIndex, inclusive) ->
                            rewritten (
                                RangeSlice(
                                    rewriteFieldNames receiver,
                                    startIndex |> Option.map rewriteFieldNames,
                                    endIndex |> Option.map rewriteFieldNames,
                                    inclusive
                                )
                            )
                        | Integer _
                        | UnsignedInteger _
                        | Float _
                        | Text _
                        | Boolean _
                        | Null
                        | Lambda _
                        | Intrinsic _
                        | PipeVariant _
                        | DaoReset _
                        | LabeledBlock _ -> value

                    let rewrittenCondition = rewriteFieldNames condition
                    let filterLocals = Map.add itemName (itemLocal, element) locals
                    let conditionType, conditionCode = expression filterLocals rewrittenCondition

                    if conditionType <> Ty.Bool then
                        abort "E105" "Table selection condition must be bool" condition.Span.Start

                    let readItem =
                        match element with
                        | Ty.Record rname ->
                            let elementSize = 4 * (recordFields rname receiver.Span.Start).Length

                            [ LocalGet tableLocal
                              Load(ValType.I32, 8)
                              LocalGet indexLocal
                              i32 elementSize
                              Numeric(ValType.I32, NumericOp.Multiply)
                              Numeric(ValType.I32, NumericOp.Add)
                              LocalSet addressLocal
                              LocalGet addressLocal
                              LocalSet itemLocal ]
                        | _ ->
                            [ LocalGet tableLocal
                              LocalGet indexLocal
                              TableGet(storageType element)
                              LocalSet itemLocal ]

                    let appendIndex =
                        [ LocalGet resultTable
                          LoadNonNull(ValType.I32, 8)
                          LocalGet resultLength
                          i32 4
                          Numeric(ValType.I32, NumericOp.Multiply)
                          Numeric(ValType.I32, NumericOp.Add)
                          LocalGet indexLocal
                          Store(ValType.I32, 0)
                          LocalGet resultLength
                          i32 1
                          Numeric(ValType.I32, NumericOp.Add)
                          LocalSet resultLength ]

                    Ty.Table Ty.Int,
                    collectionRawCode
                    @ [ LocalSet tableLocal
                        LocalGet tableLocal
                        Load(ValType.I32, 0)
                        LocalSet sourceLength
                        (if automatic then
                             NewManagedTable(resultTableTemp, ValType.I32, [])
                         else
                             NewTable(resultTableTemp, ValType.I32, []))
                        LocalSet resultTable
                        LocalGet resultTable
                        LocalGet sourceLength
                        TableGrow 4
                        i32 0
                        LocalSet resultLength
                        i32 0
                        LocalSet indexLocal
                        WhileBlock(
                            [ LocalGet indexLocal
                              LocalGet sourceLength
                              Numeric(ValType.I32, NumericOp.LessThan) ],
                            readItem
                            @ conditionCode
                            @ [ LocalSet conditionLocal
                                LocalGet conditionLocal
                                IfBlock(appendIndex, [])
                                LocalGet indexLocal
                                i32 1
                                Numeric(ValType.I32, NumericOp.Add)
                                LocalSet indexLocal ]
                        )
                        LocalGet resultTable
                        LocalGet resultLength
                        Store(ValType.I32, 0)
                        LocalGet resultTable ]
                    @ collectionCleanup
                | ColonCall({ Kind = Name n }, methodName, args) when
                    (match Map.tryFind n locals with
                     | Some((local: WasmLocal), _) -> scalarizedSlices.ContainsKey local.Index
                     | None -> false)
                    ->
                    let (placeholderLocal: WasmLocal), _ = Map.find n locals
                    let info = scalarizedSlices.[placeholderLocal.Index]
                    let indexLocal = allocateLocal ValType.I32
                    let addressLocal = allocateLocal ValType.I32

                    let elementSize =
                        match info.ElementType with
                        | Ty.Record rname -> 4 * (recordFields rname expr.Span.Start).Length
                        | _ -> 4

                    let prepare (indexArg: Expr) =
                        let actualIndex, indexCode = expression locals indexArg

                        if actualIndex <> Ty.Int then
                            abort "E105" "Use slice:Get(int)" expr.Span.Start

                        let boundsProven =
                            match indexArg.Kind with
                            | Name indexName -> safeSliceBounds.Contains((placeholderLocal.Index, indexName))
                            | _ -> false

                        let boundsCheck =
                            if boundsProven then
                                []
                            else
                                [ LocalGet indexLocal
                                  LocalGet info.LengthLocal
                                  Numeric(ValType.I32, NumericOp.UnsignedGreaterOrEqual) ]

                        let generationCheck =
                            if info.CheckGeneration then
                                [ LocalGet info.SourceLocal
                                  LoadNonNull(ValType.I32, 12)
                                  LocalGet info.GenerationLocal
                                  Numeric(ValType.I32, NumericOp.NotEqual) ]
                            else
                                []

                        let checks =
                            match boundsCheck, generationCheck with
                            | [], []
                            | [], _ -> generationCheck
                            | _, [] -> boundsCheck
                            | _ -> boundsCheck @ generationCheck @ [ Numeric(ValType.I32, NumericOp.BitwiseOr) ]

                        let validation =
                            if checks.IsEmpty then
                                []
                            else
                                checks @ [ IfBlock([ Unreachable ], []) ]

                        indexCode
                        @ [ LocalSet indexLocal ]
                        @ validation
                        @ [ LocalGet info.DataLocal
                            LocalGet indexLocal
                            i32 elementSize
                            Numeric(ValType.I32, NumericOp.Multiply)
                            Numeric(ValType.I32, NumericOp.Add) ]

                    match info.ElementType, args with
                    | Ty.Record rname, [ indexArg ] when ignoreCaseEquals methodName "Get" ->
                        Ty.Record rname,
                        prepare indexArg
                        @ [ LocalSet addressLocal ]
                        @ (if automatic then
                               copyRecordShallow rname [ LocalGet addressLocal ] expr.Span.Start
                           else
                               copyRecord rname [ LocalGet addressLocal ] expr.Span.Start)
                    | _, [ indexArg ] when ignoreCaseEquals methodName "Get" ->
                        let valueCode = prepare indexArg @ [ LoadNonNull(storageType info.ElementType, 0) ]

                        info.ElementType,
                        valueCode
                        @ (if automatic && isManaged info.ElementType then
                               managedRetainCode info.ElementType expr.Span.Start
                           else
                               [])
                    | Ty.Record rname, [ indexArg ] when ignoreCaseEquals methodName "GetView" ->
                        Ty.Record rname, prepare indexArg
                    | _, [ indexArg; valueArg ] when ignoreCaseEquals methodName "Set" ->
                        let actualValue, rawValueCode = expression locals valueArg

                        if not (compatible info.ElementType actualValue) then
                            abort
                                "E105"
                                ("Expected " + format info.ElementType + ", got " + format actualValue)
                                valueArg.Span.Start

                        match info.ElementType with
                        | Ty.Record rname ->
                            if actualValue = Ty.Null then
                                abort "E105" "slice<record> cannot contain null elements" valueArg.Span.Start

                            let fields = recordFields rname expr.Span.Start
                            let srcLocal = allocateLocal ValType.I32

                            let fieldOps =
                                fields
                                |> List.collect (fun field ->
                                    let tmp = allocateLocal field.Storage
                                    let load = [ LocalGet srcLocal; Load(field.Storage, field.Offset) ]

                                    let newValue =
                                        match field.Ty with
                                        | Ty.Record sub when automatic && recordIsLeaf sub expr.Span.Start ->
                                            load @ managedRetainCode field.Ty expr.Span.Start
                                        | Ty.Record sub -> copyRecord sub load expr.Span.Start
                                        | _ when automatic && isManaged field.Ty ->
                                            load @ managedRetainCode field.Ty expr.Span.Start
                                        | _ -> load

                                    let oldRelease =
                                        if automatic && isManaged field.Ty then
                                            [ LocalGet addressLocal; LoadNonNull(field.Storage, field.Offset) ]
                                            @ managedReleaseCode field.Ty expr.Span.Start
                                        else
                                            []

                                    newValue
                                    @ [ LocalSet tmp ]
                                    @ oldRelease
                                    @ [ LocalGet addressLocal; LocalGet tmp; Store(field.Storage, field.Offset) ])

                            let itemRelease =
                                if automatic then
                                    [ LocalGet srcLocal ] @ managedReleaseCode (Ty.Record rname) expr.Span.Start
                                else
                                    []

                            let valueCode =
                                copyRecordValue
                                    locals
                                    valueArg
                                    info.ElementType
                                    actualValue
                                    rawValueCode
                                    valueArg.Span.Start

                            Ty.Void,
                            prepare indexArg
                            @ [ LocalSet addressLocal ]
                            @ valueCode
                            @ [ LocalSet srcLocal ]
                            @ fieldOps
                            @ itemRelease
                        | _ ->
                            let valueLocal = allocateLocal (storageType info.ElementType)

                            let valueCode =
                                if automatic then
                                    managedValueCode locals valueArg info.ElementType rawValueCode
                                else
                                    rawValueCode

                            let releaseOld =
                                if automatic && isManaged info.ElementType then
                                    [ LocalGet addressLocal; LoadNonNull(storageType info.ElementType, 0) ]
                                    @ managedReleaseCode info.ElementType expr.Span.Start
                                else
                                    []

                            Ty.Void,
                            prepare indexArg
                            @ [ LocalSet addressLocal ]
                            @ valueCode
                            @ [ LocalSet valueLocal ]
                            @ releaseOld
                            @ [ LocalGet addressLocal
                                LocalGet valueLocal
                                Store(storageType info.ElementType, 0) ]
                    | _ ->
                        abort
                            "E105"
                            "Use slice:Get(index), slice:Set(index, value), or slice:GetView(index)"
                            expr.Span.Start
                | ColonCall({ Kind = Name n }, methodName, args) when
                    (match Map.tryFind n locals with
                     | Some(local, _) -> scalarizedValues.ContainsKey local.Index
                     | None -> false)
                    ->
                    if not args.IsEmpty then
                        abort "E110" "Scalarized option/result methods take no arguments" expr.Span.Start

                    let tagLocal, _ = Map.find n locals
                    let info = scalarizedValues.[tagLocal.Index]
                    let tag = [ LocalGet info.TagLocal ]

                    match info.ErrorType, methodName with
                    | None, name when ignoreCaseEquals name "IsSome" -> Ty.Bool, tag
                    | None, name when ignoreCaseEquals name "IsNone" ->
                        Ty.Bool, tag @ [ Numeric(ValType.I32, NumericOp.IsZero) ]
                    | None, name when ignoreCaseEquals name "Unwrap" ->
                        info.SuccessType,
                        tag
                        @ [ Numeric(ValType.I32, NumericOp.IsZero); IfBlock([ Unreachable ], []) ]
                        @ [ LocalGet info.ValueLocal ]
                        @ (if automatic && isManaged info.SuccessType then
                               managedRetainCode info.SuccessType expr.Span.Start
                           else
                               [])
                    | Some _, name when ignoreCaseEquals name "IsOk" -> Ty.Bool, tag
                    | Some _, name when ignoreCaseEquals name "IsErr" ->
                        Ty.Bool, tag @ [ Numeric(ValType.I32, NumericOp.IsZero) ]
                    | Some _, name when ignoreCaseEquals name "Unwrap" ->
                        info.SuccessType,
                        tag
                        @ [ Numeric(ValType.I32, NumericOp.IsZero); IfBlock([ Unreachable ], []) ]
                        @ [ LocalGet info.ValueLocal ]
                        @ (if automatic && isManaged info.SuccessType then
                               managedRetainCode info.SuccessType expr.Span.Start
                           else
                               [])
                    | Some errorType, name when ignoreCaseEquals name "UnwrapErr" ->
                        errorType,
                        tag
                        @ [ IfBlock([ Unreachable ], []) ]
                        @ [ LocalGet info.ErrorLocal.Value ]
                        @ (if automatic && isManaged errorType then
                               managedRetainCode errorType expr.Span.Start
                           else
                               [])
                    | _ -> abort "E105" "Use result:IsOk/IsErr/Unwrap/UnwrapErr" expr.Span.Start
                | ColonCall(receiver, name, args) ->
                    let objectName reference objectLiteral =
                        canonicalName reference (Map.keys packages.[reference].Objects) objectLiteral

                    let objectTarget =
                        match receiver.Kind with
                        | Name n when not (Map.containsKey n locals) ->
                            imported
                            |> Map.toList
                            |> List.choose (fun (reference, _) ->
                                if importHasName imported reference n then
                                    objectName reference n |> Option.map (fun canonical -> reference, canonical)
                                else
                                    None)
                        | Member({ Kind = Name alias }, n) when Map.containsKey alias aliases ->
                            let r = aliases.[alias]

                            if importHasName imported r n then
                                match objectName r n with
                                | Some canonical -> [ r, canonical ]
                                | None -> []
                            else
                                []
                        | _ -> []

                    let receiverIsSimple =
                        match receiver.Kind with
                        | Name n when Map.containsKey n locals -> true
                        | Null -> true
                        | _ -> false

                    let receiverBorrowedChain =
                        automatic && not receiverIsSimple && canBorrowTableChain locals receiver

                    let self =
                        if objectTarget.IsEmpty then
                            if receiverBorrowedChain then
                                suppressManagedTableGetOwnership <- true

                                try
                                    Some(expression locals receiver)
                                finally
                                    suppressManagedTableGetOwnership <- false
                            else
                                Some(expression locals receiver)
                        else
                            None

                    let receiverIsBorrowedRecordField =
                        recordFieldReads.Contains receiver
                        && not (ownedRecordFieldReads.Contains receiver)

                    match self with
                    | Some(Ty.Slice element, value) ->
                        let sliceLocal = allocateLocal ValType.I32
                        let indexLocal = allocateLocal ValType.I32
                        let sourceLocal = allocateLocal ValType.I32
                        let addressLocal = allocateLocal ValType.I32

                        let elementSize =
                            match element with
                            | Ty.Record rname -> 4 * (recordFields rname expr.Span.Start).Length
                            | _ -> 4

                        let receiverNeedsOwnership =
                            automatic
                            && not receiverIsSimple
                            && not receiverBorrowedChain
                            && not receiverIsBorrowedRecordField

                        let releaseReceiver () =
                            if receiverNeedsOwnership then
                                [ LocalGet sliceLocal ] @ managedReleaseCode (Ty.Slice element) expr.Span.Start
                            else
                                []

                        let boundsAndAddress =
                            [ LocalGet sliceLocal
                              LoadNonNull(ValType.I32, 0)
                              LocalSet sourceLocal
                              LocalGet indexLocal
                              LocalGet sliceLocal
                              LoadNonNull(ValType.I32, 8)
                              Numeric(ValType.I32, NumericOp.UnsignedGreaterOrEqual)
                              LocalGet sourceLocal
                              LoadNonNull(ValType.I32, 12)
                              LocalGet sliceLocal
                              LoadNonNull(ValType.I32, 12)
                              Numeric(ValType.I32, NumericOp.NotEqual)
                              Numeric(ValType.I32, NumericOp.BitwiseOr)
                              IfBlock([ Unreachable ], [])
                              LocalGet sliceLocal
                              LoadNonNull(ValType.I32, 4)
                              LocalGet indexLocal
                              i32 elementSize
                              Numeric(ValType.I32, NumericOp.Multiply)
                              Numeric(ValType.I32, NumericOp.Add)
                              LocalSet addressLocal ]

                        let prepare indexArg =
                            let actualIndex, index = expression locals indexArg

                            if actualIndex <> Ty.Int then
                                abort "E105" "Use slice:Get(int)" expr.Span.Start

                            value
                            @ [ LocalSet sliceLocal ]
                            @ index
                            @ [ LocalSet indexLocal ]
                            @ boundsAndAddress

                        match element, args with
                        | Ty.Record rname, [ indexArg ] when ignoreCaseEquals name "Get" ->
                            Ty.Record rname,
                            prepare indexArg
                            @ (if automatic then
                                   copyRecordShallow rname [ LocalGet addressLocal ] expr.Span.Start
                               else
                                   copyRecord rname [ LocalGet addressLocal ] expr.Span.Start)
                            @ releaseReceiver ()
                        | _, [ indexArg ] when ignoreCaseEquals name "Get" ->
                            let valueCode =
                                prepare indexArg
                                @ [ LocalGet addressLocal; LoadNonNull(storageType element, 0) ]

                            element,
                            valueCode
                            @ (if automatic && isManaged element then
                                   managedRetainCode element expr.Span.Start
                               else
                                   [])
                            @ releaseReceiver ()
                        | Ty.Record rname, [ indexArg ] when ignoreCaseEquals name "GetView" ->
                            if not receiverIsSimple then
                                abort "E204" "slice:GetView requires a local slice" expr.Span.Start

                            Ty.Record rname, prepare indexArg @ [ LocalGet addressLocal ]
                        | _, [ indexArg; valueArg ] when ignoreCaseEquals name "Set" ->
                            let valueType, rawValueCode = expression locals valueArg

                            if not (compatible element valueType) then
                                abort
                                    "E105"
                                    ("Expected " + format element + ", got " + format valueType)
                                    valueArg.Span.Start

                            match element with
                            | Ty.Record rname ->
                                if valueType = Ty.Null then
                                    abort "E105" "slice<record> cannot contain null elements" valueArg.Span.Start

                                let fields = recordFields rname expr.Span.Start
                                let srcLocal = allocateLocal ValType.I32

                                let fieldOps =
                                    fields
                                    |> List.collect (fun field ->
                                        let tmp = allocateLocal field.Storage
                                        let load = [ LocalGet srcLocal; Load(field.Storage, field.Offset) ]

                                        let newValue =
                                            match field.Ty with
                                            | Ty.Record sub when automatic && recordIsLeaf sub expr.Span.Start ->
                                                load @ managedRetainCode field.Ty expr.Span.Start
                                            | Ty.Record sub -> copyRecord sub load expr.Span.Start
                                            | _ when automatic && isManaged field.Ty ->
                                                load @ managedRetainCode field.Ty expr.Span.Start
                                            | _ -> load

                                        let oldRelease =
                                            if automatic && isManaged field.Ty then
                                                [ LocalGet addressLocal; LoadNonNull(field.Storage, field.Offset) ]
                                                @ managedReleaseCode field.Ty expr.Span.Start
                                            else
                                                []

                                        newValue
                                        @ [ LocalSet tmp ]
                                        @ oldRelease
                                        @ [ LocalGet addressLocal; LocalGet tmp; Store(field.Storage, field.Offset) ])

                                let itemRelease =
                                    if automatic then
                                        [ LocalGet srcLocal ] @ managedReleaseCode (Ty.Record rname) expr.Span.Start
                                    else
                                        []

                                let valueCode =
                                    copyRecordValue locals valueArg element valueType rawValueCode valueArg.Span.Start

                                Ty.Void,
                                prepare indexArg
                                @ valueCode
                                @ [ LocalSet srcLocal ]
                                @ fieldOps
                                @ itemRelease
                                @ releaseReceiver ()
                            | _ ->
                                let valueLocal = allocateLocal (storageType element)

                                let valueCode =
                                    if automatic then
                                        managedValueCode locals valueArg element rawValueCode
                                    else
                                        rawValueCode

                                let releaseOld =
                                    if automatic && isManaged element then
                                        [ LocalGet addressLocal; LoadNonNull(storageType element, 0) ]
                                        @ managedReleaseCode element expr.Span.Start
                                    else
                                        []

                                Ty.Void,
                                prepare indexArg
                                @ valueCode
                                @ [ LocalSet valueLocal ]
                                @ releaseOld
                                @ [ LocalGet addressLocal; LocalGet valueLocal; Store(storageType element, 0) ]
                                @ releaseReceiver ()
                        | _, [ itemArg ] when ignoreCaseEquals name "__Within" ->
                            let actualItem, itemCode, itemCleanup = managedArgument locals itemArg element

                            if not (compatible element actualItem) then
                                abort
                                    "E105"
                                    ("Expected " + format element + ", got " + format actualItem)
                                    itemArg.Span.Start

                            let itemLocal = allocateLocal (storageType element)
                            let lengthLocal = allocateLocal ValType.I32
                            let resultLocal = allocateLocal ValType.I32
                            let addressLocal = allocateLocal ValType.I32
                            let leftLocal = allocateLocal ValType.I32

                            let comparison =
                                match element with
                                | Ty.Record rname ->
                                    [ LocalGet addressLocal
                                      LocalSet leftLocal
                                      LocalGet leftLocal
                                      LocalGet itemLocal ]
                                    @ recordEqualCode rname leftLocal itemLocal expr.Span.Start
                                | Ty.String ->
                                    [ LocalGet addressLocal; Load(ValType.I32, 0); LocalGet itemLocal; StringEqual ]
                                | _ ->
                                    [ LocalGet addressLocal
                                      Load(storageType element, 0)
                                      LocalGet itemLocal
                                      Numeric(storageType element, NumericOp.Equal) ]

                            let loopBody =
                                [ LocalGet sliceLocal
                                  LoadNonNull(ValType.I32, 4)
                                  LocalGet indexLocal
                                  i32 elementSize
                                  Numeric(ValType.I32, NumericOp.Multiply)
                                  Numeric(ValType.I32, NumericOp.Add)
                                  LocalSet addressLocal ]
                                @ comparison
                                @ [ IfBlock(
                                        [ i32 1; LocalSet resultLocal; LocalGet lengthLocal; LocalSet indexLocal ],
                                        []
                                    )
                                    LocalGet indexLocal
                                    i32 1
                                    Numeric(ValType.I32, NumericOp.Add)
                                    LocalSet indexLocal ]

                            Ty.Bool,
                            value
                            @ [ LocalSet sliceLocal ]
                            @ itemCode
                            @ [ LocalSet itemLocal
                                LocalGet sliceLocal
                                LoadNonNull(ValType.I32, 0)
                                LocalSet sourceLocal
                                LocalGet sourceLocal
                                LoadNonNull(ValType.I32, 12)
                                LocalGet sliceLocal
                                LoadNonNull(ValType.I32, 12)
                                Numeric(ValType.I32, NumericOp.NotEqual)
                                IfBlock([ Unreachable ], [])
                                LocalGet sliceLocal
                                LoadNonNull(ValType.I32, 8)
                                LocalSet lengthLocal
                                i32 0
                                LocalSet resultLocal
                                i32 0
                                LocalSet indexLocal ]
                            @ [ WhileBlock(
                                    [ LocalGet indexLocal
                                      LocalGet lengthLocal
                                      Numeric(ValType.I32, NumericOp.LessThan) ],
                                    loopBody
                                ) ]
                            @ itemCleanup
                            @ releaseReceiver ()
                            @ [ LocalGet resultLocal ]
                        | _ ->
                            abort
                                "E105"
                                "Use slice:Get(index), slice:Set(index, value), or slice:GetView(index)"
                                expr.Span.Start
                    | Some(Ty.Table element, value) when
                        ignoreCaseEquals name "Remove"
                        || ignoreCaseEquals name "Copy"
                        || ignoreCaseEquals name "Find"
                        ->
                        let tableLocal = allocateLocal ValType.I32

                        let fields =
                            match element with
                            | Ty.Record rname -> recordFields rname expr.Span.Start
                            | _ -> []

                        let isRecord =
                            match element with
                            | Ty.Record _ -> true
                            | _ -> false

                        let elementSize = if isRecord then 4 * fields.Length else 4

                        let receiverNeedsOwnership =
                            automatic
                            && not receiverIsSimple
                            && not receiverBorrowedChain
                            && not receiverIsBorrowedRecordField

                        let releaseReceiver () =
                            if receiverNeedsOwnership then
                                [ LocalGet tableLocal ] @ managedReleaseCode (Ty.Table element) expr.Span.Start
                            else
                                []

                        match name, args with
                        | name, [ indexArg ] when ignoreCaseEquals name "Remove" ->
                            let actualIndex, index = expression locals indexArg

                            if actualIndex <> Ty.Int then
                                abort "E105" "Use table:Remove(int)" expr.Span.Start

                            let indexLocal = allocateLocal ValType.I32
                            let lenLocal = allocateLocal ValType.I32
                            let addressLocal = allocateLocal ValType.I32

                            let releaseRemoved =
                                if automatic && isRecord then
                                    fields
                                    |> List.collect (fun field ->
                                        if isManaged field.Ty then
                                            [ LocalGet addressLocal; LoadNonNull(field.Storage, field.Offset) ]
                                            @ managedReleaseCode field.Ty expr.Span.Start
                                        else
                                            [])
                                elif automatic && not isRecord && isManaged element then
                                    [ LocalGet addressLocal; LoadNonNull(storageType element, 0) ]
                                    @ managedReleaseCode element expr.Span.Start
                                else
                                    []

                            Ty.Void,
                            value
                            @ [ LocalSet tableLocal ]
                            @ index
                            @ [ LocalSet indexLocal
                                LocalGet tableLocal
                                Load(ValType.I32, 0)
                                LocalSet lenLocal
                                LocalGet indexLocal
                                LocalGet lenLocal
                                Numeric(ValType.I32, NumericOp.UnsignedGreaterOrEqual)
                                IfBlock([ Unreachable ], [])
                                LocalGet tableLocal
                                Load(ValType.I32, 8)
                                LocalGet indexLocal
                                i32 elementSize
                                Numeric(ValType.I32, NumericOp.Multiply)
                                Numeric(ValType.I32, NumericOp.Add)
                                LocalSet addressLocal ]
                            @ releaseRemoved
                            @ [ LocalGet tableLocal; LocalGet indexLocal; TableRemove elementSize ]
                            @ releaseReceiver ()
                        | name, [] when ignoreCaseEquals name "Copy" ->
                            let resultTable = allocateLocal ValType.I32
                            let lengthLocal = allocateLocal ValType.I32

                            let create =
                                if isRecord then
                                    let fieldTypes = fields |> List.map (fun field -> field.Storage)

                                    if automatic then
                                        [ NewManagedRecordTable(resultTable, fieldTypes, []) ]
                                    else
                                        [ NewRecordTable(resultTable, fieldTypes, []) ]
                                elif automatic then
                                    [ NewManagedTable(resultTable, storageType element, []) ]
                                else
                                    [ NewTable(resultTable, storageType element, []) ]

                            let retainCopied =
                                if automatic then
                                    let indexLocal = allocateLocal ValType.I32
                                    let addressLocal = allocateLocal ValType.I32

                                    let retainFields =
                                        if isRecord then
                                            fields
                                            |> List.collect (fun field ->
                                                if isManaged field.Ty then
                                                    [ LocalGet addressLocal
                                                      LoadNonNull(field.Storage, field.Offset) ]
                                                    @ managedRetainCode field.Ty expr.Span.Start
                                                    @ [ Drop(field.Storage) ]
                                                else
                                                    [])
                                        elif isManaged element then
                                            [ LocalGet addressLocal; LoadNonNull(storageType element, 0) ]
                                            @ managedRetainCode element expr.Span.Start
                                            @ [ Drop(storageType element) ]
                                        else
                                            []

                                    if retainFields.IsEmpty then
                                        []
                                    else
                                        [ i32 0
                                          LocalSet indexLocal
                                          WhileBlock(
                                              [ LocalGet indexLocal
                                                LocalGet lengthLocal
                                                Numeric(ValType.I32, NumericOp.LessThan) ],
                                              [ LocalGet resultTable
                                                Load(ValType.I32, 8)
                                                LocalGet indexLocal
                                                i32 elementSize
                                                Numeric(ValType.I32, NumericOp.Multiply)
                                                Numeric(ValType.I32, NumericOp.Add)
                                                LocalSet addressLocal ]
                                              @ retainFields
                                              @ [ LocalGet indexLocal
                                                  i32 1
                                                  Numeric(ValType.I32, NumericOp.Add)
                                                  LocalSet indexLocal ]
                                          ) ]
                                else
                                    []

                            Ty.Table element,
                            value
                            @ [ LocalSet tableLocal
                                LocalGet tableLocal
                                Load(ValType.I32, 0)
                                LocalSet lengthLocal ]
                            @ create
                            @ [ LocalSet resultTable
                                LocalGet resultTable
                                LocalGet lengthLocal
                                TableGrow elementSize
                                LocalGet resultTable
                                LocalGet lengthLocal
                                Store(ValType.I32, 0)
                                LocalGet resultTable
                                LocalGet tableLocal
                                TableCopyPayload elementSize ]
                            @ retainCopied
                            @ releaseReceiver ()
                            @ [ LocalGet resultTable ]
                        | name, [ itemArg ] when ignoreCaseEquals name "Find" ->
                            let actualItem, itemCode =
                                if automatic then
                                    managedExpression locals itemArg
                                else
                                    expression locals itemArg

                            if not (compatible element actualItem) then
                                abort
                                    "E105"
                                    ("Expected " + format element + ", got " + format actualItem)
                                    itemArg.Span.Start

                            let itemLocal = allocateLocal (storageType element)
                            let lenLocal = allocateLocal ValType.I32
                            let indexLocal = allocateLocal ValType.I32
                            let resultLocal = allocateLocal ValType.I32
                            let addressLocal = allocateLocal ValType.I32
                            let leftLocal = allocateLocal ValType.I32

                            let comparison =
                                match element with
                                | Ty.Record rname ->
                                    [ LocalGet addressLocal
                                      LocalSet leftLocal
                                      LocalGet leftLocal
                                      LocalGet itemLocal ]
                                    @ recordEqualCode rname leftLocal itemLocal expr.Span.Start
                                | Ty.String ->
                                    [ LocalGet addressLocal; Load(ValType.I32, 0); LocalGet itemLocal; StringEqual ]
                                | _ ->
                                    [ LocalGet addressLocal
                                      Load(storageType element, 0)
                                      LocalGet itemLocal
                                      Numeric(storageType element, NumericOp.Equal) ]

                            let releaseItem =
                                if automatic && isManaged element then
                                    [ LocalGet itemLocal ] @ managedReleaseCode element expr.Span.Start
                                else
                                    []

                            Ty.Int,
                            value
                            @ [ LocalSet tableLocal ]
                            @ itemCode
                            @ [ LocalSet itemLocal
                                LocalGet tableLocal
                                Load(ValType.I32, 0)
                                LocalSet lenLocal
                                i32 0
                                LocalSet indexLocal
                                i32 -1
                                LocalSet resultLocal ]
                            @ [ WhileBlock(
                                    [ LocalGet indexLocal
                                      LocalGet lenLocal
                                      Numeric(ValType.I32, NumericOp.LessThan) ],
                                    [ LocalGet tableLocal
                                      Load(ValType.I32, 8)
                                      LocalGet indexLocal
                                      i32 elementSize
                                      Numeric(ValType.I32, NumericOp.Multiply)
                                      Numeric(ValType.I32, NumericOp.Add)
                                      LocalSet addressLocal ]
                                    @ comparison
                                    @ [ IfBlock(
                                            [ LocalGet indexLocal
                                              LocalSet resultLocal
                                              LocalGet lenLocal
                                              LocalSet indexLocal ],
                                            []
                                        )
                                        LocalGet indexLocal
                                        i32 1
                                        Numeric(ValType.I32, NumericOp.Add)
                                        LocalSet indexLocal ]
                                ) ]
                            @ releaseItem
                            @ releaseReceiver ()
                            @ [ LocalGet resultLocal ]
                        | _ ->
                            abort "E105" "Use table:Remove(index), table:Find(value), or table:Copy()" expr.Span.Start
                    | Some(Ty.Table(Ty.Record rname), value) ->
                        let fields = recordFields rname expr.Span.Start
                        let elementSize = 4 * fields.Length
                        let tableLocal = allocateLocal ValType.I32
                        let indexLocal = allocateLocal ValType.I32
                        let addrLocal = allocateLocal ValType.I32
                        let lenLocal = allocateLocal ValType.I32

                        let receiverNeedsOwnership =
                            automatic
                            && not receiverIsSimple
                            && not receiverBorrowedChain
                            && not receiverIsBorrowedRecordField

                        let releaseReceiver () =
                            if receiverNeedsOwnership then
                                [ LocalGet tableLocal ]
                                @ managedReleaseCode (Ty.Table(Ty.Record rname)) expr.Span.Start
                            else
                                []

                        let boundsAndAddress =
                            [ LocalGet tableLocal; Load(ValType.I32, 0); LocalSet lenLocal ]
                            @ [ LocalGet indexLocal
                                LocalGet lenLocal
                                Numeric(ValType.I32, NumericOp.GreaterOrEqual) ]
                            @ [ IfBlock([ Unreachable ], []) ]
                            @ [ LocalGet indexLocal; i32 0; Numeric(ValType.I32, NumericOp.LessThan) ]
                            @ [ IfBlock([ Unreachable ], []) ]
                            @ [ LocalGet tableLocal
                                Load(ValType.I32, 8)
                                LocalGet indexLocal
                                i32 elementSize
                                Numeric(ValType.I32, NumericOp.Multiply)
                                Numeric(ValType.I32, NumericOp.Add)
                                LocalSet addrLocal ]

                        match args with
                        | [ indexArg ] when ignoreCaseEquals name "Get" ->
                            let actualIndex, index = expression locals indexArg

                            if actualIndex <> Ty.Int then
                                abort "E105" "Use table:Get(int) or table:Set(int, element)" expr.Span.Start

                            Ty.Record rname,
                            value
                            @ [ LocalSet tableLocal ]
                            @ index
                            @ [ LocalSet indexLocal ]
                            @ boundsAndAddress
                            @ (if automatic then
                                   copyRecordShallow rname [ LocalGet addrLocal ] expr.Span.Start
                               else
                                   copyRecord rname [ LocalGet addrLocal ] expr.Span.Start)
                            @ releaseReceiver ()
                        | [ indexArg ] when ignoreCaseEquals name "GetView" ->
                            if not receiverIsSimple then
                                abort "E204" "table:GetView requires a local table" expr.Span.Start

                            let actualIndex, index = expression locals indexArg

                            if actualIndex <> Ty.Int then
                                abort "E105" "Use table:GetView(int)" expr.Span.Start

                            Ty.Record rname,
                            value
                            @ [ LocalSet tableLocal ]
                            @ index
                            @ [ LocalSet indexLocal ]
                            @ boundsAndAddress
                            @ [ LocalGet addrLocal ]
                        | [ indexArg; itemArg ] when ignoreCaseEquals name "Set" ->
                            let actualIndex, index = expression locals indexArg

                            if actualIndex <> Ty.Int then
                                abort "E105" "Use table:Get(int) or table:Set(int, element)" expr.Span.Start

                            let actualItem, item =
                                if automatic then
                                    managedExpression locals itemArg
                                else
                                    expression locals itemArg

                            if not (compatible (Ty.Record rname) actualItem) then
                                abort "E105" "Use table:Get(int) or table:Set(int, element)" expr.Span.Start

                            if actualItem = Ty.Null then
                                abort "E105" "table<record> cannot contain null elements" expr.Span.Start

                            let srcLocal = allocateLocal ValType.I32

                            let fieldOps =
                                fields
                                |> List.collect (fun f ->
                                    let tmp = allocateLocal f.Storage

                                    let load = [ LocalGet srcLocal; Load(f.Storage, f.Offset) ]

                                    let newVal =
                                        match f.Ty with
                                        | Ty.Record sub when automatic && recordIsLeaf sub expr.Span.Start ->
                                            load @ managedRetainCode f.Ty expr.Span.Start
                                        | Ty.Record sub -> copyRecord sub load expr.Span.Start
                                        | _ when automatic && isManaged f.Ty ->
                                            load @ managedRetainCode f.Ty expr.Span.Start
                                        | _ -> load

                                    let oldRelease =
                                        if automatic && isManaged f.Ty then
                                            [ LocalGet addrLocal; LoadNonNull(f.Storage, f.Offset) ]
                                            @ managedReleaseCode f.Ty expr.Span.Start
                                        else
                                            []

                                    newVal
                                    @ [ LocalSet tmp ]
                                    @ oldRelease
                                    @ [ LocalGet addrLocal; LocalGet tmp; Store(f.Storage, f.Offset) ])

                            let itemRelease =
                                if automatic then
                                    [ LocalGet srcLocal ] @ managedReleaseCode (Ty.Record rname) expr.Span.Start
                                else
                                    []

                            Ty.Void,
                            value
                            @ [ LocalSet tableLocal ]
                            @ index
                            @ [ LocalSet indexLocal ]
                            @ item
                            @ [ LocalSet srcLocal ]
                            @ boundsAndAddress
                            @ fieldOps
                            @ itemRelease
                            @ releaseReceiver ()
                        | [ itemArg ] when ignoreCaseEquals name "Append" ->
                            let actualItem, item =
                                if automatic then
                                    managedExpression locals itemArg
                                else
                                    expression locals itemArg

                            if not (compatible (Ty.Record rname) actualItem) then
                                abort "E105" "Use table:Append(element) or table:Resize(length)" expr.Span.Start

                            if actualItem = Ty.Null then
                                abort "E105" "table<record> cannot contain null elements" expr.Span.Start

                            let srcLocal = allocateLocal ValType.I32
                            let oldLenLocal = allocateLocal ValType.I32
                            let addressLocal = allocateLocal ValType.I32

                            let fieldOps =
                                fields
                                |> List.collect (fun f ->
                                    let tmp = allocateLocal f.Storage
                                    let load = [ LocalGet srcLocal; Load(f.Storage, f.Offset) ]

                                    let newVal =
                                        match f.Ty with
                                        | Ty.Record sub -> copyRecord sub load expr.Span.Start
                                        | _ when automatic && isManaged f.Ty ->
                                            load @ managedRetainCode f.Ty expr.Span.Start
                                        | _ -> load

                                    newVal
                                    @ [ LocalSet tmp
                                        LocalGet addressLocal
                                        LocalGet tmp
                                        Store(f.Storage, f.Offset) ])

                            let itemRelease =
                                if automatic then
                                    [ LocalGet srcLocal ] @ managedReleaseCode (Ty.Record rname) expr.Span.Start
                                else
                                    []

                            Ty.Void,
                            value
                            @ [ LocalSet tableLocal ]
                            @ item
                            @ [ LocalSet srcLocal
                                LocalGet tableLocal
                                Load(ValType.I32, 0)
                                LocalSet oldLenLocal
                                LocalGet tableLocal
                                LocalGet oldLenLocal
                                i32 1
                                Numeric(ValType.I32, NumericOp.Add)
                                TableGrow elementSize
                                LocalGet tableLocal
                                Load(ValType.I32, 8)
                                LocalGet oldLenLocal
                                i32 elementSize
                                Numeric(ValType.I32, NumericOp.Multiply)
                                Numeric(ValType.I32, NumericOp.Add)
                                LocalSet addressLocal ]
                            @ fieldOps
                            @ [ LocalGet tableLocal
                                LocalGet oldLenLocal
                                i32 1
                                Numeric(ValType.I32, NumericOp.Add)
                                Store(ValType.I32, 0) ]
                            @ itemRelease
                            @ releaseReceiver ()
                        | [ lengthArg ] when ignoreCaseEquals name "Resize" ->
                            let actualLength, lengthCode = expression locals lengthArg

                            if actualLength <> Ty.Int then
                                abort "E105" "Use table:Append(element) or table:Resize(length)" expr.Span.Start

                            let newLenLocal = allocateLocal ValType.I32
                            let oldLenLocal = allocateLocal ValType.I32
                            let resizeIndex = allocateLocal ValType.I32
                            let resizeAddress = allocateLocal ValType.I32

                            let boundsCheck =
                                [ LocalGet newLenLocal; i32 0; Numeric(ValType.I32, NumericOp.LessThan) ]
                                @ [ IfBlock([ Unreachable ], []) ]

                            let releaseFields =
                                fields
                                |> List.collect (fun f ->
                                    if isManaged f.Ty then
                                        [ LocalGet resizeAddress; LoadNonNull(f.Storage, f.Offset) ]
                                        @ managedReleaseCode f.Ty expr.Span.Start
                                    else
                                        [])

                            let releaseRemoved =
                                if automatic && not releaseFields.IsEmpty then
                                    [ LocalGet newLenLocal
                                      LocalSet resizeIndex
                                      WhileBlock(
                                          [ LocalGet resizeIndex
                                            LocalGet oldLenLocal
                                            Numeric(ValType.I32, NumericOp.LessThan) ],
                                          [ LocalGet tableLocal
                                            Load(ValType.I32, 8)
                                            LocalGet resizeIndex
                                            i32 elementSize
                                            Numeric(ValType.I32, NumericOp.Multiply)
                                            Numeric(ValType.I32, NumericOp.Add)
                                            LocalSet resizeAddress ]
                                          @ releaseFields
                                          @ [ LocalGet resizeIndex
                                              i32 1
                                              Numeric(ValType.I32, NumericOp.Add)
                                              LocalSet resizeIndex ]
                                      ) ]
                                else
                                    []

                            let stringFields = fields |> List.filter (fun f -> f.Ty = Ty.String)

                            let initializeStrings =
                                if not stringFields.IsEmpty then
                                    let stringStores =
                                        stringFields
                                        |> List.collect (fun f ->
                                            [ LocalGet resizeAddress
                                              i32 (stringLiteral "")
                                              Store(f.Storage, f.Offset) ])

                                    [ LocalGet oldLenLocal
                                      LocalSet resizeIndex
                                      WhileBlock(
                                          [ LocalGet resizeIndex
                                            LocalGet newLenLocal
                                            Numeric(ValType.I32, NumericOp.LessThan) ],
                                          [ LocalGet tableLocal
                                            Load(ValType.I32, 8)
                                            LocalGet resizeIndex
                                            i32 elementSize
                                            Numeric(ValType.I32, NumericOp.Multiply)
                                            Numeric(ValType.I32, NumericOp.Add)
                                            LocalSet resizeAddress ]
                                          @ stringStores
                                          @ [ LocalGet resizeIndex
                                              i32 1
                                              Numeric(ValType.I32, NumericOp.Add)
                                              LocalSet resizeIndex ]
                                      ) ]
                                else
                                    []

                            let containerFields =
                                fields
                                |> List.filter (fun f ->
                                    match f.Ty with
                                    | Ty.Map _
                                    | Ty.Set _ -> true
                                    | _ -> false)

                            let initializeContainers =
                                if not containerFields.IsEmpty then
                                    let stores =
                                        containerFields
                                        |> List.collect (fun f ->
                                            [ LocalGet resizeAddress
                                              HostFunctionCall(runtimeCall "map.create" expr.Span.Start)
                                              Store(f.Storage, f.Offset) ])

                                    [ LocalGet oldLenLocal
                                      LocalSet resizeIndex
                                      WhileBlock(
                                          [ LocalGet resizeIndex
                                            LocalGet newLenLocal
                                            Numeric(ValType.I32, NumericOp.LessThan) ],
                                          [ LocalGet tableLocal
                                            Load(ValType.I32, 8)
                                            LocalGet resizeIndex
                                            i32 elementSize
                                            Numeric(ValType.I32, NumericOp.Multiply)
                                            Numeric(ValType.I32, NumericOp.Add)
                                            LocalSet resizeAddress ]
                                          @ stores
                                          @ [ LocalGet resizeIndex
                                              i32 1
                                              Numeric(ValType.I32, NumericOp.Add)
                                              LocalSet resizeIndex ]
                                      ) ]
                                else
                                    []

                            Ty.Void,
                            value
                            @ [ LocalSet tableLocal ]
                            @ lengthCode
                            @ [ LocalSet newLenLocal ]
                            @ boundsCheck
                            @ [ LocalGet tableLocal; Load(ValType.I32, 0); LocalSet oldLenLocal ]
                            @ releaseRemoved
                            @ [ LocalGet tableLocal; LocalGet newLenLocal; TableResize elementSize ]
                            @ initializeStrings
                            @ initializeContainers
                            @ releaseReceiver ()
                        | _ -> abort "E105" "Use table:Get(int) or table:Set(int, element)" expr.Span.Start
                    | Some(Ty.Table element, value) ->
                        let managedElement = automatic && isManaged element

                        let receiverNeedsOwnership =
                            automatic
                            && not receiverIsSimple
                            && not receiverBorrowedChain
                            && not receiverIsBorrowedRecordField

                        let tableLocal = allocateLocal ValType.I32
                        let indexLocal = allocateLocal ValType.I32
                        let itemLocal = allocateLocal (storageType element)
                        let oldLocal = allocateLocal ValType.I32
                        let resultLocal = allocateLocal ValType.I32

                        let prepareAccess (code: WasmInstruction list) (scratch: WasmLocal) =
                            match code with
                            | [ LocalGet local ] -> [], local
                            | _ -> code @ [ LocalSet scratch ], scratch

                        let releaseReceiver () =
                            if receiverNeedsOwnership then
                                [ LocalGet tableLocal ] @ managedReleaseCode (Ty.Table element) expr.Span.Start
                            else
                                []

                        match args with
                        | [ indexArg ] when ignoreCaseEquals name "Get" || ignoreCaseEquals name "GetUnchecked" ->
                            let unchecked = ignoreCaseEquals name "GetUnchecked"
                            let actualIndex, index = expression locals indexArg

                            if actualIndex <> Ty.Int then
                                abort "E105" "Use table:Get(int) or table:Set(int, element)" expr.Span.Start

                            let retainResult (code: WasmInstruction list) =
                                if managedElement && not suppressManagedTableGetOwnership then
                                    code
                                    @ managedRetainCode element expr.Span.Start
                                    @ (if isManagedNative element then
                                           managedPublishCode element expr.Span.Start
                                       else
                                           [])
                                else
                                    code

                            if not receiverNeedsOwnership then
                                let tableSetup, tableAccess = prepareAccess value tableLocal
                                let indexSetup, indexAccess = prepareAccess index indexLocal

                                let provenBounds =
                                    match indexArg.Kind with
                                    | Name indexName -> safeTableBounds.Contains((tableAccess.Index, indexName))
                                    | _ -> false

                                if unchecked && not provenBounds && not tableChecksDisabled then
                                    abort
                                        "E227"
                                        "table:GetUnchecked requires a proven 0 <= index < table.Length bound; use table:Get or prove the bound"
                                        expr.Span.Start

                                let getCode =
                                    tableSetup
                                    @ indexSetup
                                    @ [ (if unchecked || provenBounds || tableChecksDisabled then
                                             TableGetInlineUnchecked(tableAccess, indexAccess, storageType element)
                                         elif nonNullLocals.Contains tableAccess.Index then
                                             TableGetInlineNonNull(tableAccess, indexAccess, storageType element)
                                         else
                                             TableGetInline(tableAccess, indexAccess, storageType element)) ]

                                element, retainResult getCode
                            elif unchecked then
                                abort
                                    "E227"
                                    "table:GetUnchecked requires a proven 0 <= index < table.Length bound; use table:Get or prove the bound"
                                    expr.Span.Start
                            else
                                let getCode =
                                    value
                                    @ [ LocalSet tableLocal; LocalGet tableLocal ]
                                    @ index
                                    @ [ TableGet(storageType element) ]

                                element,
                                retainResult getCode
                                @ [ LocalSet resultLocal ]
                                @ releaseReceiver ()
                                @ [ LocalGet resultLocal ]
                        | [ indexArg; itemArg ] when
                            ignoreCaseEquals name "Set" || ignoreCaseEquals name "SetUnchecked"
                            ->
                            let unchecked = ignoreCaseEquals name "SetUnchecked"
                            let actualIndex, index = expression locals indexArg

                            if actualIndex <> Ty.Int then
                                abort "E105" "Use table:Get(int) or table:Set(int, element)" expr.Span.Start

                            if managedElement then
                                if unchecked then
                                    abort "E204" "table:SetUnchecked does not support managed elements" expr.Span.Start

                                let actualItem, item = managedExpression locals itemArg

                                if not (compatible element actualItem) then
                                    abort "E105" "Use table:Get(int) or table:Set(int, element)" expr.Span.Start

                                let code =
                                    value
                                    @ [ LocalSet tableLocal ]
                                    @ index
                                    @ [ LocalSet indexLocal ]
                                    @ item
                                    @ [ LocalSet itemLocal
                                        LocalGet tableLocal
                                        LocalGet indexLocal
                                        TableGet ValType.I32
                                        LocalSet oldLocal ]
                                    @ [ LocalGet oldLocal ]
                                    @ managedReleaseCode element expr.Span.Start
                                    @ [ LocalGet tableLocal
                                        LocalGet indexLocal
                                        LocalGet itemLocal
                                        TableSet(storageType element) ]
                                    @ releaseReceiver ()

                                Ty.Void, code
                            else
                                let actualItem, item = expression locals itemArg

                                if not (compatible element actualItem) then
                                    abort "E105" "Use table:Get(int) or table:Set(int, element)" expr.Span.Start

                                if not receiverNeedsOwnership then
                                    let tableSetup, tableAccess = prepareAccess value tableLocal
                                    let indexSetup, indexAccess = prepareAccess index indexLocal
                                    let itemSetup, itemAccess = prepareAccess item itemLocal

                                    let provenBounds =
                                        match indexArg.Kind with
                                        | Name indexName -> safeTableBounds.Contains((tableAccess.Index, indexName))
                                        | _ -> false

                                    if unchecked && not provenBounds && not tableChecksDisabled then
                                        abort
                                            "E227"
                                            "table:SetUnchecked requires a proven 0 <= index < table.Length bound; use table:Set or prove the bound"
                                            expr.Span.Start

                                    Ty.Void,
                                    tableSetup
                                    @ indexSetup
                                    @ itemSetup
                                    @ [ (if unchecked || tableChecksDisabled then
                                             TableSetInlineUnchecked(
                                                 tableAccess,
                                                 indexAccess,
                                                 itemAccess,
                                                 storageType element
                                             )
                                         elif nonNullLocals.Contains tableAccess.Index then
                                             TableSetInlineNonNull(
                                                 tableAccess,
                                                 indexAccess,
                                                 itemAccess,
                                                 storageType element
                                             )
                                         else
                                             TableSetInline(tableAccess, indexAccess, itemAccess, storageType element)) ]
                                elif unchecked then
                                    abort
                                        "E227"
                                        "table:SetUnchecked requires a proven 0 <= index < table.Length bound; use table:Set or prove the bound"
                                        expr.Span.Start
                                else
                                    Ty.Void,
                                    value
                                    @ [ LocalSet tableLocal; LocalGet tableLocal ]
                                    @ index
                                    @ item
                                    @ [ TableSet(storageType element) ]
                                    @ releaseReceiver ()
                        | [ itemArg ] when ignoreCaseEquals name "Append" ->
                            let actualItem, item =
                                if managedElement then
                                    managedExpression locals itemArg
                                else
                                    expression locals itemArg

                            if not (compatible element actualItem) then
                                abort "E105" "Use table:Append(element) or table:Resize(length)" expr.Span.Start

                            let oldLenLocal = allocateLocal ValType.I32

                            Ty.Void,
                            value
                            @ [ LocalSet tableLocal ]
                            @ item
                            @ [ LocalSet itemLocal
                                LocalGet tableLocal
                                Load(ValType.I32, 0)
                                LocalSet oldLenLocal
                                LocalGet tableLocal
                                LocalGet oldLenLocal
                                i32 1
                                Numeric(ValType.I32, NumericOp.Add)
                                TableGrow 4
                                LocalGet tableLocal
                                LocalGet oldLenLocal
                                i32 1
                                Numeric(ValType.I32, NumericOp.Add)
                                Store(ValType.I32, 0)
                                LocalGet tableLocal
                                LocalGet oldLenLocal
                                LocalGet itemLocal
                                TableSet(storageType element) ]
                            @ releaseReceiver ()
                        | [ lengthArg ] when ignoreCaseEquals name "Resize" ->
                            let actualLength, lengthCode = expression locals lengthArg

                            if actualLength <> Ty.Int then
                                abort "E105" "Use table:Append(element) or table:Resize(length)" expr.Span.Start

                            let newLenLocal = allocateLocal ValType.I32
                            let oldLenLocal = allocateLocal ValType.I32
                            let resizeIndex = allocateLocal ValType.I32

                            let boundsCheck =
                                [ LocalGet newLenLocal; i32 0; Numeric(ValType.I32, NumericOp.LessThan) ]
                                @ [ IfBlock([ Unreachable ], []) ]

                            let releaseRemoved =
                                if managedElement then
                                    [ LocalGet newLenLocal
                                      LocalSet resizeIndex
                                      WhileBlock(
                                          [ LocalGet resizeIndex
                                            LocalGet oldLenLocal
                                            Numeric(ValType.I32, NumericOp.LessThan) ],
                                          [ LocalGet tableLocal; LocalGet resizeIndex; TableGet ValType.I32 ]
                                          @ managedReleaseCode element expr.Span.Start
                                          @ [ LocalGet resizeIndex
                                              i32 1
                                              Numeric(ValType.I32, NumericOp.Add)
                                              LocalSet resizeIndex ]
                                      ) ]
                                else
                                    []

                            let initializeStrings =
                                if element = Ty.String then
                                    [ LocalGet oldLenLocal
                                      LocalSet resizeIndex
                                      WhileBlock(
                                          [ LocalGet resizeIndex
                                            LocalGet newLenLocal
                                            Numeric(ValType.I32, NumericOp.LessThan) ],
                                          [ LocalGet tableLocal
                                            LocalGet resizeIndex
                                            i32 (stringLiteral "")
                                            TableSet ValType.I32
                                            LocalGet resizeIndex
                                            i32 1
                                            Numeric(ValType.I32, NumericOp.Add)
                                            LocalSet resizeIndex ]
                                      ) ]
                                else
                                    []

                            let initializeContainers =
                                match element with
                                | Ty.Map _
                                | Ty.Set _ ->
                                    [ LocalGet oldLenLocal
                                      LocalSet resizeIndex
                                      WhileBlock(
                                          [ LocalGet resizeIndex
                                            LocalGet newLenLocal
                                            Numeric(ValType.I32, NumericOp.LessThan) ],
                                          [ LocalGet tableLocal
                                            LocalGet resizeIndex
                                            HostFunctionCall(runtimeCall "map.create" expr.Span.Start)
                                            TableSet ValType.I32
                                            LocalGet resizeIndex
                                            i32 1
                                            Numeric(ValType.I32, NumericOp.Add)
                                            LocalSet resizeIndex ]
                                      ) ]
                                | _ -> []

                            Ty.Void,
                            value
                            @ [ LocalSet tableLocal ]
                            @ lengthCode
                            @ [ LocalSet newLenLocal ]
                            @ boundsCheck
                            @ [ LocalGet tableLocal; Load(ValType.I32, 0); LocalSet oldLenLocal ]
                            @ releaseRemoved
                            @ [ LocalGet tableLocal; LocalGet newLenLocal; TableResize 4 ]
                            @ initializeStrings
                            @ initializeContainers
                            @ releaseReceiver ()
                        | _ -> abort "E105" "Use table:Get(int) or table:Set(int, element)" expr.Span.Start
                    | Some(Ty.Map(keyType, valueType), value) ->
                        let mapType = Ty.Map(keyType, valueType)
                        let keySuffix = if keyType = Ty.String then "string" else "int"
                        let mapLocal = allocateLocal ValType.I32

                        let resultLocal =
                            allocateLocal (if valueType = Ty.Float then ValType.F32 else ValType.I32)

                        let receiverNeedsOwnership =
                            automatic
                            && not receiverIsSimple
                            && not receiverBorrowedChain
                            && not receiverIsBorrowedRecordField

                        let releaseReceiver () =
                            if receiverNeedsOwnership then
                                [ LocalGet mapLocal ] @ managedReleaseCode mapType expr.Span.Start
                            else
                                []

                        let callRuntime name =
                            HostFunctionCall(runtimeCall name expr.Span.Start)

                        match name, args with
                        | name, [ keyArg ] when ignoreCaseEquals name "Get" ->
                            let actualKey, keyCode, keyCleanup = managedArgument locals keyArg keyType

                            if not (compatible keyType actualKey) then
                                abort "E105" "Map key type mismatch" expr.Span.Start

                            let resultCode =
                                if valueType = Ty.Float then
                                    [ Reinterpret(ValType.I32, ValType.F32) ]
                                else if automatic && isManaged valueType then
                                    managedRetainCode valueType expr.Span.Start
                                else
                                    []

                            valueType,
                            value
                            @ [ LocalSet mapLocal; LocalGet mapLocal ]
                            @ keyCode
                            @ [ callRuntime ("map.get." + keySuffix) ]
                            @ resultCode
                            @ [ LocalSet resultLocal ]
                            @ keyCleanup
                            @ releaseReceiver ()
                            @ [ LocalGet resultLocal ]
                        | name, [ keyArg ] when ignoreCaseEquals name "TryGet" ->
                            let actualKey, keyCode, keyCleanup = managedArgument locals keyArg keyType

                            if not (compatible keyType actualKey) then
                                abort "E105" "Map key type mismatch" expr.Span.Start

                            let optionLocal = allocateLocal ValType.I32

                            Ty.Option valueType,
                            value
                            @ [ LocalSet mapLocal; LocalGet mapLocal ]
                            @ keyCode
                            @ [ callRuntime ("map.try_get." + keySuffix) ]
                            @ [ LocalSet optionLocal ]
                            @ keyCleanup
                            @ releaseReceiver ()
                            @ [ LocalGet optionLocal ]
                        | name, [ keyArg ] when ignoreCaseEquals name "ContainsKey" || ignoreCaseEquals name "Contains" ->
                            let actualKey, keyCode, keyCleanup = managedArgument locals keyArg keyType

                            if not (compatible keyType actualKey) then
                                abort "E105" "Map key type mismatch" expr.Span.Start

                            Ty.Bool,
                            value
                            @ [ LocalSet mapLocal; LocalGet mapLocal ]
                            @ keyCode
                            @ [ callRuntime ("map.contains." + keySuffix) ]
                            @ [ LocalSet resultLocal ]
                            @ keyCleanup
                            @ releaseReceiver ()
                            @ [ LocalGet resultLocal ]
                        | name, [ keyArg ] when ignoreCaseEquals name "Remove" ->
                            let actualKey, keyCode, keyCleanup = managedArgument locals keyArg keyType

                            if not (compatible keyType actualKey) then
                                abort "E105" "Map key type mismatch" expr.Span.Start

                            Ty.Bool,
                            value
                            @ [ LocalSet mapLocal; LocalGet mapLocal ]
                            @ keyCode
                            @ [ callRuntime ("map.remove." + keySuffix) ]
                            @ [ LocalSet resultLocal ]
                            @ keyCleanup
                            @ releaseReceiver ()
                            @ [ LocalGet resultLocal ]
                        | name, [ keyArg; valueArg ] when ignoreCaseEquals name "Set" ->
                            let actualKey, keyCode, keyCleanup = managedArgument locals keyArg keyType
                            let actualValue, valueCode, valueCleanup = managedArgument locals valueArg valueType

                            if not (compatible keyType actualKey) then
                                abort "E105" "Map key type mismatch" expr.Span.Start

                            if not (compatible valueType actualValue) then
                                abort "E105" "Map value type mismatch" expr.Span.Start

                            let valueBits =
                                if valueType = Ty.Float then
                                    [ Reinterpret(ValType.F32, ValType.I32) ]
                                else
                                    []

                            let retainFlag = if automatic && isManaged valueType then 1 else 0

                            let setCall =
                                if keySuffix = "string" && retainFlag = 0 then
                                    [ callRuntime ("map.set." + keySuffix + ".plain"); Drop ValType.I32 ]
                                else
                                    [ i32 retainFlag; callRuntime ("map.set." + keySuffix); Drop ValType.I32 ]

                            Ty.Void,
                            value
                            @ [ LocalSet mapLocal; LocalGet mapLocal ]
                            @ keyCode
                            @ valueCode
                            @ valueBits
                            @ setCall
                            @ valueCleanup
                            @ keyCleanup
                            @ releaseReceiver ()
                        | name, [] when ignoreCaseEquals name "Clear" ->
                            Ty.Void,
                            value
                            @ [ LocalSet mapLocal; LocalGet mapLocal; callRuntime "map.clear" ]
                            @ releaseReceiver ()
                        | name, [] when ignoreCaseEquals name "Keys" ->
                            let tableResult = allocateLocal ValType.I32

                            Ty.Table keyType,
                            value
                            @ [ LocalSet mapLocal
                                LocalGet mapLocal
                                callRuntime "map.keys"
                                LocalSet tableResult ]
                            @ releaseReceiver ()
                            @ [ LocalGet tableResult ]
                        | name, [] when ignoreCaseEquals name "Values" ->
                            let tableResult = allocateLocal ValType.I32

                            Ty.Table valueType,
                            value
                            @ [ LocalSet mapLocal
                                LocalGet mapLocal
                                callRuntime "map.values"
                                LocalSet tableResult ]
                            @ releaseReceiver ()
                            @ [ LocalGet tableResult ]
                        | _ -> abort "E105" "Use map:Get/Set/ContainsKey/Remove/Clear" expr.Span.Start
                    | Some(Ty.Set(elementType), value) ->
                        let setType = Ty.Set elementType
                        let keySuffix = if elementType = Ty.String then "string" else "int"
                        let setLocal = allocateLocal ValType.I32
                        let resultLocal = allocateLocal ValType.I32

                        let receiverNeedsOwnership =
                            automatic
                            && not receiverIsSimple
                            && not receiverBorrowedChain
                            && not receiverIsBorrowedRecordField

                        let releaseReceiver () =
                            if receiverNeedsOwnership then
                                [ LocalGet setLocal ] @ managedReleaseCode setType expr.Span.Start
                            else
                                []

                        let callRuntime name =
                            HostFunctionCall(runtimeCall name expr.Span.Start)

                        match name, args with
                        | name, [ keyArg ] when ignoreCaseEquals name "Add" ->
                            let actualKey, keyCode, keyCleanup = managedArgument locals keyArg elementType

                            if not (compatible elementType actualKey) then
                                abort "E105" "Set element type mismatch" expr.Span.Start

                            Ty.Bool,
                            value
                            @ [ LocalSet setLocal; LocalGet setLocal ]
                            @ keyCode
                            @ (if keySuffix = "string" then
                                   [ i32 0; callRuntime ("map.set.string.plain"); LocalSet resultLocal ]
                               else
                                   [ i32 0; i32 0; callRuntime "map.set.int"; LocalSet resultLocal ])
                            @ keyCleanup
                            @ releaseReceiver ()
                            @ [ LocalGet resultLocal ]
                        | name, [ keyArg ] when ignoreCaseEquals name "Contains" ->
                            let actualKey, keyCode, keyCleanup = managedArgument locals keyArg elementType

                            if not (compatible elementType actualKey) then
                                abort "E105" "Set element type mismatch" expr.Span.Start

                            Ty.Bool,
                            value
                            @ [ LocalSet setLocal; LocalGet setLocal ]
                            @ keyCode
                            @ [ callRuntime ("map.contains." + keySuffix); LocalSet resultLocal ]
                            @ keyCleanup
                            @ releaseReceiver ()
                            @ [ LocalGet resultLocal ]
                        | name, [ keyArg ] when ignoreCaseEquals name "Remove" ->
                            let actualKey, keyCode, keyCleanup = managedArgument locals keyArg elementType

                            if not (compatible elementType actualKey) then
                                abort "E105" "Set element type mismatch" expr.Span.Start

                            Ty.Bool,
                            value
                            @ [ LocalSet setLocal; LocalGet setLocal ]
                            @ keyCode
                            @ [ callRuntime ("map.remove." + keySuffix); LocalSet resultLocal ]
                            @ keyCleanup
                            @ releaseReceiver ()
                            @ [ LocalGet resultLocal ]
                        | name, [] when ignoreCaseEquals name "Clear" ->
                            Ty.Void,
                            value
                            @ [ LocalSet setLocal; LocalGet setLocal; callRuntime "map.clear" ]
                            @ releaseReceiver ()
                        | name, [] when ignoreCaseEquals name "Items" || ignoreCaseEquals name "Values" ->
                            let tableResult = allocateLocal ValType.I32

                            Ty.Table elementType,
                            value
                            @ [ LocalSet setLocal
                                LocalGet setLocal
                                callRuntime "map.keys"
                                LocalSet tableResult ]
                            @ releaseReceiver ()
                            @ [ LocalGet tableResult ]
                        | _ -> abort "E105" "Use set:Add/Contains/Remove/Clear" expr.Span.Start
                    | Some(Ty.Option payload, value) ->
                        let optionType = Ty.Option payload
                        let optionLocal = allocateLocal ValType.I32
                        let resultLocal = allocateLocal (storageType payload)
                        let boolLocal = allocateLocal ValType.I32

                        let receiverNeedsOwnership =
                            automatic
                            && not receiverIsSimple
                            && not receiverBorrowedChain
                            && not receiverIsBorrowedRecordField

                        let releaseReceiver () =
                            if receiverNeedsOwnership then
                                [ LocalGet optionLocal ] @ managedReleaseCode optionType expr.Span.Start
                            else
                                []

                        let payloadRead () =
                            let load = [ LocalGet optionLocal; Load(storageType payload, 4) ]

                            if automatic && isManaged payload then
                                load @ managedRetainCode payload expr.Span.Start
                            else
                                load

                        match name, args with
                        | name, [] when ignoreCaseEquals name "IsSome" ->
                            Ty.Bool,
                            value
                            @ [ LocalSet optionLocal
                                LocalGet optionLocal
                                Load(ValType.I32, 0)
                                LocalSet boolLocal ]
                            @ releaseReceiver ()
                            @ [ LocalGet boolLocal ]
                        | name, [] when ignoreCaseEquals name "IsNone" ->
                            Ty.Bool,
                            value
                            @ [ LocalSet optionLocal
                                LocalGet optionLocal
                                Load(ValType.I32, 0)
                                Numeric(ValType.I32, NumericOp.IsZero)
                                LocalSet boolLocal ]
                            @ releaseReceiver ()
                            @ [ LocalGet boolLocal ]
                        | name, [] when ignoreCaseEquals name "Unwrap" ->
                            (match receiver.Kind with
                             | Name optionName when optionSafeNames.Contains optionName -> ()
                             | _ when owner.IsSome -> ()
                             | _ ->
                                 abort "E226" "option:Unwrap() requires a dominating x:IsSome() check" expr.Span.Start)

                            payload,
                            value
                            @ [ LocalSet optionLocal
                                LocalGet optionLocal
                                Load(ValType.I32, 0)
                                Numeric(ValType.I32, NumericOp.IsZero)
                                IfBlock([ Unreachable ], []) ]
                            @ payloadRead ()
                            @ [ LocalSet resultLocal ]
                            @ releaseReceiver ()
                            @ [ LocalGet resultLocal ]
                        | _ -> abort "E105" "Use option:IsSome/IsNone/Unwrap" expr.Span.Start
                    | Some(Ty.Result(okType, errorType), value) ->
                        let resultType = Ty.Result(okType, errorType)
                        let resultObjectLocal = allocateLocal ValType.I32
                        let resultLocal = allocateLocal (storageType okType)
                        let boolLocal = allocateLocal ValType.I32

                        let receiverNeedsOwnership =
                            automatic
                            && not receiverIsSimple
                            && not receiverBorrowedChain
                            && not receiverIsBorrowedRecordField

                        let releaseReceiver () =
                            if receiverNeedsOwnership then
                                [ LocalGet resultObjectLocal ] @ managedReleaseCode resultType expr.Span.Start
                            else
                                []

                        let payloadRead (payloadType: Ty) =
                            let load = [ LocalGet resultObjectLocal; Load(storageType payloadType, 4) ]

                            if automatic && isManaged payloadType then
                                load @ managedRetainCode payloadType expr.Span.Start
                            else
                                load

                        match name, args with
                        | name, [] when ignoreCaseEquals name "IsOk" ->
                            Ty.Bool,
                            value
                            @ [ LocalSet resultObjectLocal
                                LocalGet resultObjectLocal
                                Load(ValType.I32, 0)
                                LocalSet boolLocal ]
                            @ releaseReceiver ()
                            @ [ LocalGet boolLocal ]
                        | name, [] when ignoreCaseEquals name "IsErr" ->
                            Ty.Bool,
                            value
                            @ [ LocalSet resultObjectLocal
                                LocalGet resultObjectLocal
                                Load(ValType.I32, 0)
                                Numeric(ValType.I32, NumericOp.IsZero)
                                LocalSet boolLocal ]
                            @ releaseReceiver ()
                            @ [ LocalGet boolLocal ]
                        | name, [] when ignoreCaseEquals name "Unwrap" ->
                            (match receiver.Kind with
                             | Name resultName when optionSafeNames.Contains resultName -> ()
                             | _ when owner.IsSome -> ()
                             | _ -> abort "E226" "result:Unwrap() requires a dominating x:IsOk() check" expr.Span.Start)

                            okType,
                            value
                            @ [ LocalSet resultObjectLocal
                                LocalGet resultObjectLocal
                                Load(ValType.I32, 0)
                                Numeric(ValType.I32, NumericOp.IsZero)
                                IfBlock([ Unreachable ], []) ]
                            @ payloadRead okType
                            @ [ LocalSet resultLocal ]
                            @ releaseReceiver ()
                            @ [ LocalGet resultLocal ]
                        | name, [] when ignoreCaseEquals name "UnwrapErr" ->
                            (match receiver.Kind with
                             | Name resultName when optionSafeNames.Contains resultName -> ()
                             | _ when owner.IsSome -> ()
                             | _ ->
                                 abort
                                     "E226"
                                     "result:UnwrapErr() requires a dominating x:IsErr() check"
                                     expr.Span.Start)

                            let errorLocal = allocateLocal (storageType errorType)

                            errorType,
                            value
                            @ [ LocalSet resultObjectLocal
                                LocalGet resultObjectLocal
                                Load(ValType.I32, 0)
                                IfBlock([ Unreachable ], []) ]
                            @ payloadRead errorType
                            @ [ LocalSet errorLocal ]
                            @ releaseReceiver ()
                            @ [ LocalGet errorLocal ]
                        | _ -> abort "E105" "Use result:IsOk/IsErr/Unwrap/UnwrapErr" expr.Span.Start
                    | _ ->
                        let reference, memberName, receiverValues =
                            match objectTarget, self with
                            | [ r, n ], _ -> r, n + "." + name, []
                            | _ :: _ :: _, _ -> abort "E103" "Ambiguous native object" expr.Span.Start
                            | _, Some(typ, value) ->
                                let r, n, _ = nativeInfo packages typ receiver.Span.Start
                                r, n + "." + name, [ typ, value ]
                            | _ -> abort "E108" "Invalid receiver" expr.Span.Start

                        let target =
                            match findSignature hostSignatures reference memberName with
                            | Some(index, parameters, ret) -> Some(HostFunctionCall index, parameters, ret)
                            | None ->
                                findSignature packageSignatures reference (memberName.Replace(".", "_"))
                                |> Option.map (fun (call, parameters, ret) -> FunctionCall call, parameters, ret)

                        match target with
                        | None -> abort "E108" ("Unknown native method: " + name) expr.Span.Start
                        | Some(instruction, parameters, ret) ->
                            if receiverValues.Length + args.Length <> parameters.Length then
                                abort "E110" "Method argument count mismatch" expr.Span.Start

                            let expectedArgs = parameters |> List.skip receiverValues.Length

                            receiverValues
                            |> List.zip (parameters |> List.truncate receiverValues.Length)
                            |> List.iter (fun (expected, (actual, _)) ->
                                if not (compatible expected actual) then
                                    abort "E105" "Method argument type mismatch" expr.Span.Start)

                            let argCode, argCleanup = argumentsCode locals args expectedArgs

                            ret, (receiverValues |> List.collect snd) @ argCode @ [ instruction ] @ argCleanup
                | Name n ->
                    match Map.tryFind n locals with
                    | Some(index, t) -> t, [ LocalGet index ]
                    | None ->
                        match Map.tryFind n stateGlobals with
                        | Some stateInfo -> stateInfo.Ty, [ GlobalGet stateInfo.Global ]
                        | None ->
                            match tryVariantCase n with
                            | Some _ ->
                                expression
                                    locals
                                    { expr with
                                        Kind = RecordLiteral(n, []) }
                            | None -> abort "E100" ("Unknown variable '" + n + "'") expr.Span.Start
                | Unary("-", operand) ->
                    let t, code = expression locals operand

                    match t with
                    | Ty.Int ->
                        Ty.Int,
                        i32 0 :: code
                        @ [ Numeric(
                                ValType.I32,
                                if uncheckedArithmetic then
                                    NumericOp.Subtract
                                else
                                    NumericOp.CheckedSubtract
                            ) ]
                    | Ty.UInt ->
                        Ty.UInt,
                        i32 0 :: code
                        @ [ Numeric(
                                ValType.I32,
                                if uncheckedArithmetic then
                                    NumericOp.Subtract
                                else
                                    NumericOp.CheckedUnsignedSubtract
                            ) ]
                    | Ty.Float -> Ty.Float, code @ [ Numeric(ValType.F32, NumericOp.Negate) ]
                    | _ -> abort "E105" ("Expected int or float, got " + format t) expr.Span.Start
                | Unary("!", operand) ->
                    let t, code = expression locals operand
                    require Ty.Bool t
                    Ty.Bool, code @ [ Numeric(ValType.I32, NumericOp.IsZero) ]
                | Unary("~", operand) ->
                    let t, code = expression locals operand

                    match t with
                    | Ty.Int -> Ty.Int, code @ [ i32 (-1); Numeric(ValType.I32, NumericOp.BitwiseXor) ]
                    | Ty.UInt -> Ty.UInt, code @ [ i32 (-1); Numeric(ValType.I32, NumericOp.BitwiseXor) ]
                    | _ -> abort "E105" ("Expected int, got " + format t) expr.Span.Start
                | Binary(("&&" | "||" as op), left, right) ->
                    let lt, lc = expression locals left
                    let leftConstant = tryConstEval left

                    let rt, rc =
                        if leftConstant.IsNone then
                            withExpressionBlockDepth 1 (fun () -> expression locals right)
                        else
                            expression locals right

                    require Ty.Bool lt
                    require Ty.Bool rt

                    match leftConstant with
                    | Some(CVBool b) ->
                        let shortCircuit = (op = "&&" && not b) || (op = "||" && b)

                        if shortCircuit then
                            Ty.Bool, [ i32 (if b then 1 else 0) ]
                        else
                            Ty.Bool, rc
                    | _ ->
                        let branches =
                            if op = "&&" then
                                IfValue(ValType.I32, rc, [ i32 0 ])
                            else
                                IfValue(ValType.I32, [ i32 1 ], rc)

                        Ty.Bool, lc @ [ branches ]
                | Binary("within", value, target) ->
                    let prepareOperand (operand: Expr) =
                        let operandType, operandCode = expression locals operand

                        match operand.Kind with
                        | Name name when Map.containsKey name locals ->
                            let local, _ = Map.find name locals

                            let reference: Expr =
                                { Kind = Name name
                                  Span = operand.Span }

                            operandType, local, reference, [], [], Map.empty
                        | _ ->
                            let local = allocateLocal (storageType operandType)
                            let tempName = "$within_" + string local.Index

                            let setup =
                                if automatic && isManaged operandType then
                                    managedValueCode locals operand operandType operandCode @ [ LocalSet local ]
                                else
                                    operandCode @ [ LocalSet local ]

                            let cleanup =
                                if automatic && isManaged operandType then
                                    [ LocalGet local ] @ managedReleaseCode operandType expr.Span.Start
                                else
                                    []

                            let reference: Expr =
                                { Kind = Name tempName
                                  Span = operand.Span }

                            operandType,
                            local,
                            reference,
                            setup,
                            cleanup,
                            Map.ofList [ tempName, (local, operandType) ]

                    let mk (kind: ExprKind) : Expr = { Kind = kind; Span = expr.Span }

                    match target.Kind with
                    | Binary((".." | "..=" as rangeOp), start, finish) ->
                        let valueType, valueLocal, _, valueSetup, _, _ = prepareOperand value
                        let startType, startLocal, _, startSetup, _, _ = prepareOperand start
                        let finishType, finishLocal, _, finishSetup, _, _ = prepareOperand finish

                        let isRangeType =
                            match valueType with
                            | Ty.Int
                            | Ty.UInt
                            | Ty.Unit(_, Ty.Int, _)
                            | Ty.Unit(_, Ty.UInt, _) -> true
                            | _ -> false

                        if not isRangeType then
                            abort
                                "E105"
                                ("within range requires int, uint, or int/uint-based unit operands, got "
                                 + format valueType)
                                expr.Span.Start

                        if valueType <> startType || valueType <> finishType then
                            abort
                                "E105"
                                ("within range operands must have the same type, got "
                                 + format valueType
                                 + ", "
                                 + format startType
                                 + ", and "
                                 + format finishType)
                                expr.Span.Start

                        let unsigned =
                            match valueType with
                            | Ty.UInt
                            | Ty.Unit(_, Ty.UInt, _) -> true
                            | _ -> false

                        let lowerOp =
                            if unsigned then
                                NumericOp.UnsignedGreaterOrEqual
                            else
                                NumericOp.GreaterOrEqual

                        let upperOp =
                            if rangeOp = "..=" then
                                if unsigned then
                                    NumericOp.UnsignedLessOrEqual
                                else
                                    NumericOp.LessOrEqual
                            else if unsigned then
                                NumericOp.UnsignedLessThan
                            else
                                NumericOp.LessThan

                        Ty.Bool,
                        valueSetup
                        @ startSetup
                        @ finishSetup
                        @ [ LocalGet valueLocal
                            LocalGet startLocal
                            Numeric(storageType valueType, lowerOp)
                            LocalGet valueLocal
                            LocalGet finishLocal
                            Numeric(storageType valueType, upperOp)
                            Numeric(ValType.I32, NumericOp.BitwiseAnd) ]
                    | _ ->
                        let valueType, _, valueRef, valueSetup, valueCleanup, valueBindings =
                            prepareOperand value

                        let targetType, _, targetRef, targetSetup, targetCleanup, targetBindings =
                            prepareOperand target

                        let localMap =
                            (locals, valueBindings)
                            ||> Map.fold (fun state key value -> Map.add key value state)
                            |> fun state ->
                                (state, targetBindings)
                                ||> Map.fold (fun map key value -> Map.add key value map)

                        let elementInfo =
                            match targetType with
                            | Ty.Set element -> Some("set element", element)
                            | Ty.Map(key, _) -> Some("map key", key)
                            | Ty.Table element -> Some("table element", element)
                            | Ty.Slice element -> Some("slice element", element)
                            | _ -> None

                        match elementInfo with
                        | None ->
                            abort
                                "E105"
                                "within requires an integer/unit range or a set, map, table, or slice target"
                                expr.Span.Start
                        | Some(label, expectedType) ->
                            if not (compatible expectedType valueType) then
                                abort
                                    "E105"
                                    ("within "
                                     + label
                                     + " type mismatch: expected "
                                     + format expectedType
                                     + ", got "
                                     + format valueType)
                                    value.Span.Start

                            let checkExpression =
                                match targetType with
                                | Ty.Set _ -> mk (ColonCall(targetRef, "Contains", [ valueRef ]))
                                | Ty.Map _ -> mk (ColonCall(targetRef, "ContainsKey", [ valueRef ]))
                                | Ty.Table _ ->
                                    let find = mk (ColonCall(targetRef, "Find", [ valueRef ]))

                                    mk (Binary("!=", find, mk (Integer -1)))
                                | Ty.Slice _ -> mk (ColonCall(targetRef, "__Within", [ valueRef ]))
                                | _ ->
                                    abort
                                        "E105"
                                        "within requires an integer/unit range or a set, map, table, or slice target"
                                        expr.Span.Start

                            let resultType, checkCode = expression localMap checkExpression

                            if resultType <> Ty.Bool then
                                abort "E204" "within collection check did not produce bool" expr.Span.Start

                            let resultLocal = allocateLocal ValType.I32

                            Ty.Bool,
                            valueSetup
                            @ targetSetup
                            @ checkCode
                            @ [ LocalSet resultLocal ]
                            @ valueCleanup
                            @ targetCleanup
                            @ [ LocalGet resultLocal ]
                | Binary((".." | "..="), _, _) ->
                    abort "E105" "Range expressions are only valid as the right operand of within" expr.Span.Start
                | Binary(op, left, right) ->
                    let lt, lc = expression locals left
                    let rt, rc = expression locals right

                    if
                        not (
                            match lt, rt with
                            | Ty.Unit _, Ty.Unit _ when op = "*" || op = "/" || op = "*%" || op = "*|" -> true
                            | _ -> false
                        )
                    then
                        require lt rt

                    if owner.IsNone && (op = "==" || op = "!=") && lt = Ty.Float then
                        let isNaNCheck =
                            op = "!="
                            && (match left.Kind, right.Kind with
                                | Name a, Name b -> a = b
                                | _ -> false)

                        if not isNaNCheck then
                            abort
                                "E115"
                                "Direct float equality is forbidden; use math:approxEqual(a, b, eps), except for x != x NaN checks"
                                expr.Span.Start

                    if
                        owner.IsNone
                        && (op = "==" || op = "!=")
                        && (match lt with
                            | Ty.Option _
                            | Ty.Result _ -> true
                            | _ -> false)
                    then
                        abort
                            "E117"
                            "Compare option/result payloads only after unwrapping, not the wrappers"
                            expr.Span.Start

                    let isUserModule =
                        owner |> Option.exists (fun reference -> not (WasmPackages.isBuiltin reference))

                    if
                        (owner.IsNone || isUserModule)
                        && (op = "/" || op = "%")
                        && (lt = Ty.Int || lt = Ty.UInt)
                    then
                        let constantNonZero =
                            match tryConstEval right with
                            | Some(CVInt value) -> value <> 0
                            | Some(CVUInt value) -> value <> 0u
                            | _ -> false

                        if not constantNonZero then
                            match right.Kind with
                            | Name divisor when divisorSafeNames.Contains divisor -> ()
                            | Name _ ->
                                abort
                                    "E227"
                                    "Integer division requires an explicit prior check that the divisor is non-zero"
                                    right.Span.Start
                            | _ when isUserModule ->
                                abort
                                    "E227"
                                    "Integer division in imported code requires a statically non-zero divisor"
                                    right.Span.Start
                            | _ -> ()

                    if lt = Ty.String then
                        match op with
                        | "+" ->
                            let concatCall =
                                findSignature hostSignatures runtimeReference "strings._concat"
                                |> Option.map (fun (call, _, _) -> call)
                                |> Option.defaultWith (fun () ->
                                    abort "E204" "Missing built-in function: strings._concat" expr.Span.Start)

                            let appendCall =
                                findSignature hostSignatures runtimeReference "strings._append"
                                |> Option.map (fun (call, _, _) -> call)
                                |> Option.defaultWith (fun () ->
                                    abort "E204" "Missing built-in function: strings._append" expr.Span.Start)

                            let concatIntCall =
                                findSignature hostSignatures runtimeReference "strings._concat_int"
                                |> Option.map (fun (call, _, _) -> call)
                                |> Option.defaultWith (fun () ->
                                    abort "E204" "Missing built-in function: strings._concat_int" expr.Span.Start)

                            let borrowed (operand: Expr) =
                                match operand.Kind with
                                | Text _ -> true
                                | Name n when Map.containsKey n locals -> true
                                | _ -> false

                            let fusedInt =
                                match left.Kind, right.Kind with
                                | (Text _ | Name _), ColonCall({ Kind = Name "convert" }, "intToString", [ argument ]) when
                                    not (Map.containsKey "convert" locals)
                                    ->
                                    let argumentType, argumentCode = expression locals argument

                                    if argumentType = Ty.Int then Some argumentCode else None
                                | _ -> None

                            match fusedInt with
                            | Some argumentCode when borrowed left ->
                                Ty.String, lc @ argumentCode @ [ HostFunctionCall concatIntCall ]
                            | _ when automatic ->
                                let leftTemp =
                                    if borrowed left then
                                        None
                                    else
                                        Some(allocateLocal ValType.I32)

                                let rightTemp =
                                    if borrowed right then
                                        None
                                    else
                                        Some(allocateLocal ValType.I32)

                                let stage code temp =
                                    match temp with
                                    | Some t -> code @ [ LocalSet t; LocalGet t ]
                                    | None -> code

                                let releaseTemp temp =
                                    match temp with
                                    | Some t -> [ LocalGet t ] @ managedReleaseCode Ty.String expr.Span.Start
                                    | None -> []

                                let cleanup = releaseTemp rightTemp @ releaseTemp leftTemp
                                let call = if borrowed left then concatCall else appendCall

                                Ty.String, stage lc leftTemp @ stage rc rightTemp @ [ HostFunctionCall call ] @ cleanup
                            | _ -> Ty.String, lc @ rc @ [ HostFunctionCall concatCall ]
                        | ("==" | "!=") when automatic ->
                            let leftLocal = allocateLocal ValType.I32
                            let rightLocal = allocateLocal ValType.I32
                            let resultLocal = allocateLocal ValType.I32

                            let lowerOperand (operand: Expr) =
                                let borrowable =
                                    match operand.Kind with
                                    | Name n when Map.containsKey n locals -> true
                                    | Text _
                                    | Null -> true
                                    | _ -> false

                                if borrowable then
                                    let t, code = expression locals operand
                                    t, code, false
                                else
                                    let t, code = managedExpression locals operand
                                    t, code, isManaged t

                            let ltValue, leftCode, leftOwned = lowerOperand left
                            let rtValue, rightCode, rightOwned = lowerOperand right

                            let invert =
                                if op = "!=" then
                                    [ Numeric(ValType.I32, NumericOp.IsZero) ]
                                else
                                    []

                            let code =
                                leftCode
                                @ [ LocalSet leftLocal ]
                                @ rightCode
                                @ [ LocalSet rightLocal; LocalGet leftLocal; LocalGet rightLocal; StringEqual ]
                                @ invert
                                @ [ LocalSet resultLocal ]
                                @ (if leftOwned then
                                       [ LocalGet leftLocal ] @ managedReleaseCode ltValue left.Span.Start
                                   else
                                       [])
                                @ (if rightOwned then
                                       [ LocalGet rightLocal ] @ managedReleaseCode rtValue right.Span.Start
                                   else
                                       [])
                                @ [ LocalGet resultLocal ]

                            Ty.Bool, code
                        | "==" -> Ty.Bool, lc @ rc @ [ StringEqual ]
                        | "!=" -> Ty.Bool, lc @ rc @ [ StringEqual; Numeric(ValType.I32, NumericOp.IsZero) ]
                        | _ -> abort "E105" "Strings support only +, == and != (bytewise equality)" expr.Span.Start
                    elif
                        (match lt with
                         | Ty.Record _ -> true
                         | _ -> false)
                    then
                        match op with
                        | ("==" | "!=") ->
                            let invert =
                                if op = "!=" then
                                    [ Numeric(ValType.I32, NumericOp.IsZero) ]
                                else
                                    []

                            let name =
                                match lt with
                                | Ty.Record n -> n
                                | _ -> ""

                            let leftLocal = allocateLocal ValType.I32
                            let rightLocal = allocateLocal ValType.I32

                            let combined = recordEqualCode name leftLocal rightLocal expr.Span.Start

                            let nullShortCircuit =
                                [ LocalGet leftLocal; i32 0; Numeric(ValType.I32, NumericOp.Equal) ]
                                @ [ IfValue(
                                        ValType.I32,
                                        [ i32 0 ],
                                        [ LocalGet rightLocal; i32 0; Numeric(ValType.I32, NumericOp.Equal) ]
                                        @ [ IfValue(ValType.I32, [ i32 0 ], combined) ]
                                    ) ]

                            let guarded =
                                [ LocalGet leftLocal
                                  LocalGet rightLocal
                                  Numeric(ValType.I32, NumericOp.Equal) ]
                                @ [ IfValue(ValType.I32, [ i32 1 ], nullShortCircuit) ]

                            let owned (operand: Expr) =
                                automatic && isManaged lt && not (isBorrowedManagedExpr locals operand)

                            Ty.Bool,
                            lc
                            @ [ LocalSet leftLocal ]
                            @ rc
                            @ [ LocalSet rightLocal ]
                            @ guarded
                            @ invert
                            @ (if owned left then
                                   [ LocalGet leftLocal ] @ managedReleaseCode lt left.Span.Start
                               else
                                   [])
                            @ (if owned right then
                                   [ LocalGet rightLocal ] @ managedReleaseCode rt right.Span.Start
                               else
                                   [])
                        | _ -> abort "E105" "Records support only == and != (field-wise equality)" expr.Span.Start
                    else
                        match lt with
                        | Ty.Void
                        | Ty.Table _ ->
                            abort "E105" "This operator requires numeric or boolean operands" expr.Span.Start
                        | _ -> ()

                        let requireNumeric (result: Ty) (instruction: NumericOp) =
                            match lt with
                            | Ty.Int
                            | Ty.UInt
                            | Ty.Float -> result, instruction
                            | _ -> abort "E105" "Operator requires int or float operands" expr.Span.Start

                        let resultType, instruction =
                            match lt, rt with
                            | Ty.Unit _, Ty.Unit _ ->
                                let unsigned =
                                    match lt with
                                    | Ty.Unit(_, Ty.UInt, _) -> true
                                    | _ -> false

                                match op with
                                | "+"
                                | "-" ->
                                    match Ty.unitBinaryOperation op lt rt with
                                    | Some result ->
                                        let numeric =
                                            match lt with
                                            | Ty.Unit(_, Ty.Float, _) ->
                                                if op = "+" then NumericOp.Add else NumericOp.Subtract
                                            | _ when uncheckedArithmetic ->
                                                if op = "+" then NumericOp.Add else NumericOp.Subtract
                                            | _ when unsigned ->
                                                if op = "+" then
                                                    NumericOp.CheckedUnsignedAdd
                                                else
                                                    NumericOp.CheckedUnsignedSubtract
                                            | _ ->
                                                if op = "+" then
                                                    NumericOp.CheckedAdd
                                                else
                                                    NumericOp.CheckedSubtract

                                        result, numeric
                                    | None ->
                                        abort
                                            "E105"
                                            "Unit addition/subtraction requires identical units"
                                            expr.Span.Start
                                | "*"
                                | "/" ->
                                    match Ty.unitBinaryOperation op lt rt with
                                    | Some result ->
                                        let numeric =
                                            if op = "*" then
                                                if unsigned then
                                                    if uncheckedArithmetic then
                                                        NumericOp.Multiply
                                                    else
                                                        NumericOp.CheckedUnsignedMultiply
                                                else
                                                    NumericOp.Multiply
                                            elif unsigned then
                                                NumericOp.UnsignedDivide
                                            else
                                                NumericOp.Divide

                                        result, numeric
                                    | None ->
                                        abort
                                            "E105"
                                            "Unit multiplication/division requires compatible units"
                                            expr.Span.Start
                                | "+%"
                                | "-%"
                                | "*%" ->
                                    let baseOp =
                                        if op = "+%" then "+"
                                        elif op = "-%" then "-"
                                        else "*"

                                    match Ty.unitBinaryOperation baseOp lt rt with
                                    | Some result when
                                        match lt with
                                        | Ty.Unit(_, Ty.Int, _)
                                        | Ty.Unit(_, Ty.UInt, _) -> true
                                        | _ -> false
                                        ->
                                        let numeric =
                                            if baseOp = "+" then NumericOp.Add
                                            elif baseOp = "-" then NumericOp.Subtract
                                            else NumericOp.Multiply

                                        result, numeric
                                    | Some _ ->
                                        abort
                                            "E105"
                                            "Wrapping unit operators require an int or uint base"
                                            expr.Span.Start
                                    | None ->
                                        abort
                                            "E105"
                                            "Wrapping unit operators require identical units for +%/-% and compatible units for *%"
                                            expr.Span.Start
                                | "+|"
                                | "-|"
                                | "*|" ->
                                    let baseOp =
                                        if op = "+|" then "+"
                                        elif op = "-|" then "-"
                                        else "*"

                                    match Ty.unitBinaryOperation baseOp lt rt with
                                    | Some result when
                                        match lt with
                                        | Ty.Unit(_, Ty.Int, _)
                                        | Ty.Unit(_, Ty.UInt, _) -> true
                                        | _ -> false
                                        ->
                                        let numeric =
                                            if baseOp = "+" then
                                                if unsigned then
                                                    NumericOp.SaturatingAddUnsigned
                                                else
                                                    NumericOp.SaturatingAddSigned
                                            elif baseOp = "-" then
                                                if unsigned then
                                                    NumericOp.SaturatingSubtractUnsigned
                                                else
                                                    NumericOp.SaturatingSubtractSigned
                                            else if unsigned then
                                                NumericOp.SaturatingMultiplyUnsigned
                                            else
                                                NumericOp.SaturatingMultiplySigned

                                        result, numeric
                                    | Some _ ->
                                        abort
                                            "E105"
                                            "Saturating unit operators require an int or uint base"
                                            expr.Span.Start
                                    | None ->
                                        abort
                                            "E105"
                                            "Saturating unit operators require identical units for +|/-| and compatible units for *|"
                                            expr.Span.Start
                                | "=="
                                | "!=" ->
                                    if compatible lt rt then
                                        Ty.Bool, (if op = "==" then NumericOp.Equal else NumericOp.NotEqual)
                                    else
                                        abort "E105" "Unit comparison requires identical units" expr.Span.Start
                                | "<"
                                | ">"
                                | "<="
                                | ">=" when compatible lt rt ->
                                    Ty.Bool,
                                    (if unsigned then
                                         match op with
                                         | "<" -> NumericOp.UnsignedLessThan
                                         | ">" -> NumericOp.UnsignedGreaterThan
                                         | "<=" -> NumericOp.UnsignedLessOrEqual
                                         | _ -> NumericOp.UnsignedGreaterOrEqual
                                     else
                                         match op with
                                         | "<" -> NumericOp.LessThan
                                         | ">" -> NumericOp.GreaterThan
                                         | "<=" -> NumericOp.LessOrEqual
                                         | _ -> NumericOp.GreaterOrEqual)
                                | _ -> abort "E105" "Unsupported unit operator" expr.Span.Start
                            | Ty.Unit _, _
                            | _, Ty.Unit _ ->
                                abort
                                    "E105"
                                    "Units cannot be mixed with primitive values without an explicit conversion"
                                    expr.Span.Start
                            | _ ->
                                match op with
                                | "+%" when lt = Ty.UInt -> Ty.UInt, NumericOp.Add
                                | "-%" when lt = Ty.UInt -> Ty.UInt, NumericOp.Subtract
                                | "*%" when lt = Ty.UInt -> Ty.UInt, NumericOp.Multiply
                                | "+|" when lt = Ty.UInt -> Ty.UInt, NumericOp.SaturatingAddUnsigned
                                | "-|" when lt = Ty.UInt -> Ty.UInt, NumericOp.SaturatingSubtractUnsigned
                                | "*|" when lt = Ty.UInt -> Ty.UInt, NumericOp.SaturatingMultiplyUnsigned
                                | "+" when lt = Ty.UInt ->
                                    Ty.UInt,
                                    (if uncheckedArithmetic then
                                         NumericOp.Add
                                     else
                                         NumericOp.CheckedUnsignedAdd)
                                | "-" when lt = Ty.UInt ->
                                    Ty.UInt,
                                    (if uncheckedArithmetic then
                                         NumericOp.Subtract
                                     else
                                         NumericOp.CheckedUnsignedSubtract)
                                | "*" when lt = Ty.UInt ->
                                    Ty.UInt,
                                    (if uncheckedArithmetic then
                                         NumericOp.Multiply
                                     else
                                         NumericOp.CheckedUnsignedMultiply)
                                | "/" when lt = Ty.UInt -> Ty.UInt, NumericOp.UnsignedDivide
                                | "%" when lt = Ty.UInt -> Ty.UInt, NumericOp.UnsignedRemainder
                                | "&" when lt = Ty.UInt -> Ty.UInt, NumericOp.BitwiseAnd
                                | "|" when lt = Ty.UInt -> Ty.UInt, NumericOp.BitwiseOr
                                | "^" when lt = Ty.UInt -> Ty.UInt, NumericOp.BitwiseXor
                                | "<<" when lt = Ty.UInt -> Ty.UInt, NumericOp.ShiftLeft
                                | ">>" when lt = Ty.UInt -> Ty.UInt, NumericOp.UnsignedShiftRight
                                | ">>>" when lt = Ty.UInt -> Ty.UInt, NumericOp.UnsignedShiftRight
                                | "<" when lt = Ty.UInt -> Ty.Bool, NumericOp.UnsignedLessThan
                                | ">" when lt = Ty.UInt -> Ty.Bool, NumericOp.UnsignedGreaterThan
                                | "<=" when lt = Ty.UInt -> Ty.Bool, NumericOp.UnsignedLessOrEqual
                                | ">=" when lt = Ty.UInt -> Ty.Bool, NumericOp.UnsignedGreaterOrEqual
                                | "+%" when lt = Ty.Int -> Ty.Int, NumericOp.Add
                                | "-%" when lt = Ty.Int -> Ty.Int, NumericOp.Subtract
                                | "*%" when lt = Ty.Int -> Ty.Int, NumericOp.Multiply
                                | "+|" when lt = Ty.Int -> Ty.Int, NumericOp.SaturatingAddSigned
                                | "-|" when lt = Ty.Int -> Ty.Int, NumericOp.SaturatingSubtractSigned
                                | "*|" when lt = Ty.Int -> Ty.Int, NumericOp.SaturatingMultiplySigned
                                | "+" when lt = Ty.Int ->
                                    Ty.Int,
                                    if uncheckedArithmetic then
                                        NumericOp.Add
                                    else
                                        NumericOp.CheckedAdd
                                | "-" when lt = Ty.Int ->
                                    Ty.Int,
                                    if uncheckedArithmetic then
                                        NumericOp.Subtract
                                    else
                                        NumericOp.CheckedSubtract
                                | "*" when lt = Ty.Int ->
                                    Ty.Int,
                                    if uncheckedArithmetic then
                                        NumericOp.Multiply
                                    else
                                        NumericOp.CheckedMultiply
                                | "+" -> requireNumeric lt NumericOp.Add
                                | "-" -> requireNumeric lt NumericOp.Subtract
                                | "*" -> requireNumeric lt NumericOp.Multiply
                                | "/" -> requireNumeric lt NumericOp.Divide
                                | "%" ->
                                    if lt = Ty.Int then
                                        Ty.Int, NumericOp.Remainder
                                    else
                                        abort "E105" "Remainder requires int operands" expr.Span.Start
                                | "&" when lt = Ty.Int -> Ty.Int, NumericOp.BitwiseAnd
                                | "|" when lt = Ty.Int -> Ty.Int, NumericOp.BitwiseOr
                                | "^" when lt = Ty.Int -> Ty.Int, NumericOp.BitwiseXor
                                | "<<" when lt = Ty.Int -> Ty.Int, NumericOp.ShiftLeft
                                | ">>" when lt = Ty.Int -> Ty.Int, NumericOp.ShiftRight
                                | ">>>" when lt = Ty.Int -> Ty.Int, NumericOp.UnsignedShiftRight
                                | ("&" | "|" | "^" | "<<" | ">>" | ">>>") ->
                                    abort "E105" "Bitwise operators require int operands" expr.Span.Start
                                | "==" -> Ty.Bool, NumericOp.Equal
                                | "!=" -> Ty.Bool, NumericOp.NotEqual
                                | "<" -> requireNumeric Ty.Bool NumericOp.LessThan
                                | ">" -> requireNumeric Ty.Bool NumericOp.GreaterThan
                                | "<=" -> requireNumeric Ty.Bool NumericOp.LessOrEqual
                                | ">=" -> requireNumeric Ty.Bool NumericOp.GreaterOrEqual
                                | ("+%" | "-%" | "*%" | "+|" | "-|" | "*|") ->
                                    abort
                                        "E105"
                                        "Wrapping and saturating arithmetic requires int, uint, or int/uint-based unit operands"
                                        expr.Span.Start
                                | _ ->
                                    abort
                                        "E204"
                                        "This operator is not implemented by the WASM backend yet"
                                        expr.Span.Start

                        match lt, op, right.Kind with
                        | Ty.Int, ("+" | "-"), Integer k ->
                            let addend = if op = "+" then int64 k else -int64 k

                            if addend < int64 System.Int32.MinValue || addend > int64 System.Int32.MaxValue then
                                resultType, lc @ rc @ [ Numeric(storageType lt, instruction) ]
                            else
                                let temp = allocateLocal ValType.I32

                                let check =
                                    if uncheckedArithmetic then
                                        []
                                    elif addend > 0L then
                                        let bound = int (int64 System.Int32.MaxValue - addend)

                                        [ LocalGet temp
                                          i32 bound
                                          Numeric(ValType.I32, NumericOp.GreaterThan)
                                          IfBlock([ Unreachable ], []) ]
                                    elif addend < 0L then
                                        let bound = int (int64 System.Int32.MinValue - addend)

                                        [ LocalGet temp
                                          i32 bound
                                          Numeric(ValType.I32, NumericOp.LessThan)
                                          IfBlock([ Unreachable ], []) ]
                                    else
                                        []

                                Ty.Int,
                                lc
                                @ [ LocalSet temp ]
                                @ check
                                @ [ LocalGet temp; i32 (int addend); Numeric(ValType.I32, NumericOp.Add) ]
                        | _ -> resultType, lc @ rc @ [ Numeric(storageType lt, instruction) ]
                | _ -> abort "E204" "Unsupported WASM value expression" expr.Span.Start

            and compileErrorPropagation locals (expr: Expr) =
                let effectiveReturnType =
                    match inlineReturnTypes.Value with
                    | inlineType :: _ -> inlineType
                    | [] -> returnType

                let emitFailureValue (valueCode: WasmInstruction list) =
                    match inlineReturnTargets.Value with
                    | target :: _ ->
                        let depth = 2 + (expressionBlockDepth.Value - target.BaseBlockDepth)

                        valueCode
                        @ [ LocalSet target.ResultLocal
                            i32 0
                            LocalSet target.FlagLocal
                            LoopBreak depth ]
                    | [] -> emitErrorPropagationReturn locals valueCode expr.Span.Start

                let payloadCodeFor (arg: Expr) (actual: Ty) (rawCode: WasmInstruction list) =
                    if automatic && isManaged actual then
                        managedExpression locals arg |> snd
                    else
                        rawCode

                match expr.Kind with
                | ErrorPropagation(inner) when isOptionalChainExpr inner ->
                    match effectiveReturnType with
                    | Ty.Option _ -> ()
                    | _ ->
                        abort
                            "E105"
                            ("`?` on "
                             + format (Ty.Option Ty.Unknown)
                             + " requires an option-returning function, got "
                             + format effectiveReturnType)
                            expr.Span.Start

                    let chain = compileOptionalChainValue locals inner
                    let payloadType = chain.PayloadType
                    let resultLocal = allocateLocal (storageType payloadType)

                    let successBranch =
                        ownedOptionalPayload chain expr.Span.Start @ [ LocalSet resultLocal ]

                    let failureBranch = emitFailureValue (makeTaggedRecord 0 Ty.Int [ i32 0 ])

                    payloadType,
                    chain.SetupCode
                    @ [ LocalGet chain.TagLocal
                        Numeric(ValType.I32, NumericOp.IsZero)
                        IfBlock(failureBranch, successBranch) ]
                    @ [ LocalGet resultLocal ]
                | ErrorPropagation({ Kind = Call({ Kind = Name ctor }, [ arg ]) }) when
                    ignoreCaseEquals ctor "some" || ignoreCaseEquals ctor "ok"
                    ->
                    let actual, rawCode = expression locals arg

                    if actual = Ty.Void then
                        compileErrorPropagationGeneric locals expr
                    else
                        let innerType =
                            if ignoreCaseEquals ctor "some" then
                                Ty.Option actual
                            else
                                Ty.Result(actual, Ty.Unknown)

                        match innerType, effectiveReturnType with
                        | Ty.Option _, Ty.Option _ -> ()
                        | Ty.Option _, _ ->
                            abort
                                "E105"
                                ("`?` on "
                                 + format innerType
                                 + " requires an option-returning function, got "
                                 + format effectiveReturnType)
                                expr.Span.Start
                        | Ty.Result(_, errorType), Ty.Result(_, expectedError) when compatible expectedError errorType ->
                            ()
                        | Ty.Result(_, errorType), Ty.Result(_, expectedError) ->
                            abort
                                "E105"
                                ("`?` requires the function to return result<_, "
                                 + format errorType
                                 + ">, got "
                                 + format effectiveReturnType)
                                expr.Span.Start
                        | Ty.Result _, _ ->
                            abort
                                "E105"
                                ("`?` on "
                                 + format innerType
                                 + " requires a result-returning function, got "
                                 + format effectiveReturnType)
                                expr.Span.Start
                        | _ -> ()

                        actual, payloadCodeFor arg actual rawCode
                | ErrorPropagation({ Kind = Call({ Kind = Name ctor }, []) }) when ignoreCaseEquals ctor "none" ->
                    match effectiveReturnType with
                    | Ty.Option _ -> ()
                    | _ ->
                        abort
                            "E105"
                            ("`?` on option<?> requires an option-returning function, got "
                             + format effectiveReturnType)
                            expr.Span.Start

                    Ty.Unknown, emitFailureValue (makeTaggedRecord 0 Ty.Int [ i32 0 ])
                | ErrorPropagation({ Kind = Call({ Kind = Name ctor }, []) }) when ignoreCaseEquals ctor "ok" ->
                    match effectiveReturnType with
                    | Ty.Result _ -> ()
                    | _ ->
                        abort
                            "E105"
                            ("`?` on result<void, ?> requires a result-returning function, got "
                             + format effectiveReturnType)
                            expr.Span.Start

                    Ty.Void, []
                | ErrorPropagation({ Kind = Call({ Kind = Name ctor }, [ arg ]) }) when ignoreCaseEquals ctor "err" ->
                    let actual, rawCode = expression locals arg

                    if actual = Ty.Void then
                        compileErrorPropagationGeneric locals expr
                    else
                        match effectiveReturnType with
                        | Ty.Result(_, expectedError) when compatible expectedError actual -> ()
                        | Ty.Result(_, expectedError) ->
                            abort
                                "E105"
                                ("`?` requires the function to return result<_, "
                                 + format actual
                                 + ">, got "
                                 + format effectiveReturnType)
                                expr.Span.Start
                        | _ ->
                            abort
                                "E105"
                                ("`?` on "
                                 + format (Ty.Result(Ty.Unknown, actual))
                                 + " requires a result-returning function, got "
                                 + format effectiveReturnType)
                                expr.Span.Start

                        let payload = payloadCodeFor arg actual rawCode
                        Ty.Unknown, emitFailureValue (makeTaggedRecord 0 actual payload)
                | _ -> compileErrorPropagationGeneric locals expr

            and compileErrorPropagationGeneric locals (expr: Expr) =
                match expr.Kind with
                | ErrorPropagation(inner) ->
                    let scalarized =
                        match inner.Kind with
                        | Name n ->
                            match Map.tryFind n locals with
                            | Some(local, innerType) when scalarizedValues.ContainsKey local.Index ->
                                Some(innerType, scalarizedValues.[local.Index])
                            | _ -> None
                        | _ -> None

                    let innerType, scalarizedInfo, containerLocal, setupCode =
                        match scalarized with
                        | Some(innerType, info) -> innerType, Some info, None, []
                        | None ->
                            let innerType, innerCode =
                                if automatic then
                                    managedExpression locals inner
                                else
                                    expression locals inner

                            let container = allocateLocal ValType.I32
                            innerType, None, Some container, innerCode @ [ LocalSet container ]

                    let effectiveReturnType =
                        match inlineReturnTypes.Value with
                        | inlineType :: _ -> inlineType
                        | [] -> returnType

                    let okType, errorType =
                        match Ty.tryPropagate innerType with
                        | Some(okType, Some errorType) ->
                            match effectiveReturnType with
                            | Ty.Result(_, expectedError) when compatible expectedError errorType ->
                                okType, Some errorType
                            | Ty.Result(_, expectedError) ->
                                abort
                                    "E105"
                                    ("`?` requires the function to return result<_, "
                                     + format errorType
                                     + ">, got "
                                     + format effectiveReturnType)
                                    expr.Span.Start
                            | _ ->
                                abort
                                    "E105"
                                    ("`?` on "
                                     + format innerType
                                     + " requires a result-returning function, got "
                                     + format effectiveReturnType)
                                    expr.Span.Start
                        | Some(okType, None) ->
                            match effectiveReturnType with
                            | Ty.Option _ -> okType, None
                            | _ ->
                                abort
                                    "E105"
                                    ("`?` on "
                                     + format innerType
                                     + " requires an option-returning function, got "
                                     + format effectiveReturnType)
                                    expr.Span.Start
                        | None ->
                            abort
                                "E105"
                                ("`?` requires an option or result value, got " + format innerType)
                                inner.Span.Start

                    let resultLocal =
                        if okType = Ty.Void then
                            None
                        else
                            Some(allocateLocal (storageType okType))

                    let payloadCode, releaseContainerCode =
                        match scalarizedInfo, containerLocal with
                        | Some info, _ ->
                            (if okType = Ty.Void then
                                 []
                             else
                                 [ LocalGet info.ValueLocal ]
                                 @ (if automatic && isManaged okType then
                                        managedRetainCode okType expr.Span.Start
                                    else
                                        [])),
                            []
                        | None, Some container ->
                            (if okType = Ty.Void then
                                 []
                             else
                                 [ LocalGet container; Load(storageType okType, 4) ]
                                 @ (if automatic && isManaged okType then
                                        managedRetainCode okType expr.Span.Start
                                    else
                                        [])),
                            (if automatic then
                                 [ LocalGet container ] @ managedReleaseCode innerType expr.Span.Start
                             else
                                 [])
                        | None, None -> [], []

                    let successBranch =
                        (match resultLocal with
                         | Some local -> payloadCode @ [ LocalSet local ]
                         | None -> [])
                        @ releaseContainerCode

                    let failureValueCode =
                        match errorType, scalarizedInfo, containerLocal with
                        | Some errorType, Some info, _ ->
                            let ownedError =
                                [ LocalGet info.ErrorLocal.Value ]
                                @ (if automatic && isManaged errorType then
                                       managedRetainCode errorType expr.Span.Start
                                   else
                                       [])

                            makeTaggedRecord 0 errorType ownedError
                        | None, Some _, _ -> makeTaggedRecord 0 Ty.Int [ i32 0 ]
                        | _, None, Some container -> [ LocalGet container ]
                        | _ -> []

                    let tagCode =
                        match scalarizedInfo, containerLocal with
                        | Some info, _ -> [ LocalGet info.TagLocal ]
                        | None, Some container -> [ LocalGet container; Load(ValType.I32, 0) ]
                        | _ -> [ i32 1 ]

                    let failureBranch =
                        match inlineReturnTargets.Value with
                        | target :: _ ->
                            let depth = 2 + (expressionBlockDepth.Value - target.BaseBlockDepth)

                            failureValueCode
                            @ [ LocalSet target.ResultLocal
                                i32 0
                                LocalSet target.FlagLocal
                                LoopBreak depth ]
                        | [] -> emitErrorPropagationReturn locals failureValueCode expr.Span.Start

                    okType,
                    setupCode
                    @ tagCode
                    @ [ Numeric(ValType.I32, NumericOp.IsZero)
                        IfBlock(failureBranch, successBranch) ]
                    @ (match resultLocal with
                       | Some local -> [ LocalGet local ]
                       | None -> [])
                | _ -> abort "E204" "Error propagation lowering expects an ErrorPropagation expression" expr.Span.Start

            and compileCoalesce locals (expr: Expr) =
                let compileFallback (fallback: Expr) payloadType =
                    withExpressionBlockDepth 1 (fun () ->
                        if automatic && (isManaged payloadType || payloadType = Ty.Unknown) then
                            managedExpression locals fallback
                        else
                            expression locals fallback)

                match expr.Kind with
                | Coalesce(left, fallback) when isOptionalChainExpr left ->
                    let chain = compileOptionalChainValue locals left
                    let payloadType = chain.PayloadType
                    let fallbackType, fallbackCode = compileFallback fallback payloadType

                    if not (compatible payloadType fallbackType) then
                        abort
                            "E105"
                            ("`??` fallback must have type "
                             + format payloadType
                             + ", got "
                             + format fallbackType)
                            fallback.Span.Start

                    let resultLocal = allocateLocal (storageType payloadType)

                    let successBranch =
                        ownedOptionalPayload chain expr.Span.Start @ [ LocalSet resultLocal ]

                    let failureBranch = fallbackCode @ [ LocalSet resultLocal ]

                    payloadType,
                    chain.SetupCode
                    @ [ LocalGet chain.TagLocal
                        Numeric(ValType.I32, NumericOp.IsZero)
                        IfBlock(failureBranch, successBranch) ]
                    @ [ LocalGet resultLocal ]
                | Coalesce({ Kind = Call({ Kind = Name ctor }, [ _ ]) }, _) when ignoreCaseEquals ctor "ok" ->
                    abort
                        "E225"
                        "`??` cannot discard a typed result error; inspect IsErr, use ?, or handle the error explicitly"
                        expr.Span.Start
                | Coalesce({ Kind = Call({ Kind = Name ctor }, [ arg ]) }, fallback) when ignoreCaseEquals ctor "some" ->
                    let actual, rawCode = expression locals arg

                    if actual = Ty.Void then
                        compileCoalesceGeneric locals expr
                    else
                        let payloadCode =
                            if automatic && isManaged actual then
                                managedExpression locals arg |> snd
                            else
                                rawCode

                        let fallbackType, _ = compileFallback fallback actual

                        if not (compatible actual fallbackType) then
                            abort
                                "E105"
                                ("`??` fallback must have type " + format actual + ", got " + format fallbackType)
                                fallback.Span.Start

                        actual, payloadCode
                | Coalesce({ Kind = Call({ Kind = Name ctor }, []) }, fallback) when ignoreCaseEquals ctor "none" ->
                    let fallbackType, fallbackCode = compileFallback fallback Ty.Unknown
                    fallbackType, fallbackCode
                | Coalesce({ Kind = Call({ Kind = Name ctor }, [ _ ]) }, _) when ignoreCaseEquals ctor "err" ->
                    abort
                        "E225"
                        "`??` cannot discard a typed result error; inspect IsErr, use ?, or handle the error explicitly"
                        expr.Span.Start
                | _ -> compileCoalesceGeneric locals expr

            and compileCoalesceGeneric locals (expr: Expr) =
                match expr.Kind with
                | Coalesce(left, fallback) ->
                    let scalarized =
                        match left.Kind with
                        | Name n ->
                            match Map.tryFind n locals with
                            | Some(local, leftType) when scalarizedValues.ContainsKey local.Index ->
                                Some(leftType, scalarizedValues.[local.Index])
                            | _ -> None
                        | _ -> None

                    let innerType, scalarizedInfo, containerLocal, setupCode =
                        match scalarized with
                        | Some(innerType, info) -> innerType, Some info, None, []
                        | None ->
                            let innerType, innerCode =
                                if automatic then
                                    managedExpression locals left
                                else
                                    expression locals left

                            let container = allocateLocal ValType.I32
                            innerType, None, Some container, innerCode @ [ LocalSet container ]

                    let payloadType =
                        match Ty.tryPropagate innerType with
                        | Some(_, Some _) ->
                            abort
                                "E225"
                                "`??` cannot discard a typed result error; inspect IsErr, use ?, or handle the error explicitly"
                                left.Span.Start
                        | Some(payload, None) -> payload
                        | None ->
                            abort
                                "E105"
                                ("`??` requires an option or result value, got " + format innerType)
                                left.Span.Start

                    let fallbackType, fallbackCode =
                        withExpressionBlockDepth 1 (fun () ->
                            if automatic && (isManaged payloadType || payloadType = Ty.Unknown) then
                                managedExpression locals fallback
                            else
                                expression locals fallback)

                    let resultType =
                        if payloadType = Ty.Unknown then
                            fallbackType
                        elif compatible payloadType fallbackType then
                            payloadType
                        else
                            abort
                                "E105"
                                ("`??` fallback must have type "
                                 + format payloadType
                                 + ", got "
                                 + format fallbackType)
                                fallback.Span.Start

                    let resultLocal =
                        if resultType = Ty.Void then
                            None
                        else
                            Some(allocateLocal (storageType resultType))

                    let payloadCode, releaseContainerCode =
                        match scalarizedInfo, containerLocal with
                        | Some info, _ ->
                            (if resultType = Ty.Void then
                                 []
                             else
                                 [ LocalGet info.ValueLocal ]
                                 @ (if automatic && isManaged resultType then
                                        managedRetainCode resultType expr.Span.Start
                                    else
                                        [])),
                            []
                        | None, Some container ->
                            (if resultType = Ty.Void then
                                 []
                             else
                                 [ LocalGet container; Load(storageType resultType, 4) ]
                                 @ (if automatic && isManaged resultType then
                                        managedRetainCode resultType expr.Span.Start
                                    else
                                        [])),
                            (if automatic then
                                 [ LocalGet container ] @ managedReleaseCode innerType expr.Span.Start
                             else
                                 [])
                        | None, None -> [], []

                    let successBranch =
                        (match resultLocal with
                         | Some local -> payloadCode @ [ LocalSet local ]
                         | None -> [])
                        @ releaseContainerCode

                    let failureBranch =
                        (if automatic && containerLocal.IsSome then
                             [ LocalGet containerLocal.Value ] @ managedReleaseCode innerType expr.Span.Start
                         else
                             [])
                        @ (match resultLocal with
                           | Some local -> fallbackCode @ [ LocalSet local ]
                           | None -> fallbackCode)

                    let tagCode =
                        match scalarizedInfo, containerLocal with
                        | Some info, _ -> [ LocalGet info.TagLocal ]
                        | None, Some container -> [ LocalGet container; Load(ValType.I32, 0) ]
                        | _ -> [ i32 1 ]

                    resultType,
                    setupCode
                    @ tagCode
                    @ [ Numeric(ValType.I32, NumericOp.IsZero)
                        IfBlock(failureBranch, successBranch) ]
                    @ (match resultLocal with
                       | Some local -> [ LocalGet local ]
                       | None -> [])
                | _ -> abort "E204" "Coalesce lowering expects a Coalesce expression" expr.Span.Start

            and compileOrElseControl locals (expr: Expr) =
                let discardPayload (arg: Expr) =
                    let actual, rawCode = expression locals arg

                    let payloadCode =
                        if automatic && isManaged actual then
                            managedExpression locals arg |> snd
                        else
                            rawCode

                    let discardCode =
                        if automatic && isManaged actual then
                            let temp = allocateLocal (storageType actual)

                            payloadCode
                            @ [ LocalSet temp; LocalGet temp ]
                            @ managedReleaseCode actual expr.Span.Start
                        else
                            payloadCode @ [ Drop(storageType actual) ]

                    actual, discardCode

                match expr.Kind with
                | OrElseControl(left, body) when isOptionalChainExpr left ->
                    let chain = compileOptionalChainValue locals left
                    let payloadType = chain.PayloadType
                    let fallbackCode = compileOrElseFallback locals body expr.Span.Start
                    let resultLocal = allocateLocal (storageType payloadType)

                    let successBranch =
                        ownedOptionalPayload chain expr.Span.Start @ [ LocalSet resultLocal ]

                    payloadType,
                    chain.SetupCode
                    @ [ LocalGet chain.TagLocal
                        Numeric(ValType.I32, NumericOp.IsZero)
                        IfBlock(fallbackCode, successBranch) ]
                    @ [ LocalGet resultLocal ]
                | OrElseControl({ Kind = Call({ Kind = Name ctor }, [ arg ]) }, body) when
                    ignoreCaseEquals ctor "some" || ignoreCaseEquals ctor "ok"
                    ->
                    let actual, rawCode = expression locals arg

                    if actual = Ty.Void then
                        compileOrElseControlGeneric locals expr
                    else
                        let payloadCode =
                            if automatic && isManaged actual then
                                managedExpression locals arg |> snd
                            else
                                rawCode

                        compileOrElseFallback locals body expr.Span.Start |> ignore
                        actual, payloadCode
                | OrElseControl({ Kind = Call({ Kind = Name ctor }, [ arg ]) }, body) when ignoreCaseEquals ctor "err" ->
                    let actual, discardCode = discardPayload arg

                    if actual = Ty.Void then
                        compileOrElseControlGeneric locals expr
                    else
                        let fallbackCode = compileOrElseFallback locals body expr.Span.Start
                        Ty.Unknown, discardCode @ fallbackCode
                | OrElseControl({ Kind = Call({ Kind = Name ctor }, []) }, body) when ignoreCaseEquals ctor "none" ->
                    let fallbackCode = compileOrElseFallback locals body expr.Span.Start
                    Ty.Unknown, fallbackCode
                | OrElseControl({ Kind = Call({ Kind = Name ctor }, []) }, body) when ignoreCaseEquals ctor "ok" ->
                    compileOrElseFallback locals body expr.Span.Start |> ignore
                    Ty.Void, []
                | _ -> compileOrElseControlGeneric locals expr

            and compileOrElseControlGeneric locals (expr: Expr) =
                match expr.Kind with
                | OrElseControl(left, body) ->
                    let scalarized =
                        match left.Kind with
                        | Name n ->
                            match Map.tryFind n locals with
                            | Some(local, leftType) when scalarizedValues.ContainsKey local.Index ->
                                Some(leftType, scalarizedValues.[local.Index])
                            | _ -> None
                        | _ -> None

                    let innerType, scalarizedInfo, containerLocal, setupCode =
                        match scalarized with
                        | Some(innerType, info) -> innerType, Some info, None, []
                        | None ->
                            let innerType, innerCode =
                                if automatic then
                                    managedExpression locals left
                                else
                                    expression locals left

                            let container = allocateLocal ValType.I32
                            innerType, None, Some container, innerCode @ [ LocalSet container ]

                    let payloadType =
                        match Ty.tryPropagate innerType with
                        | Some(payload, _) -> payload
                        | None ->
                            abort
                                "E105"
                                ("`orelse` requires an option or result value, got " + format innerType)
                                left.Span.Start

                    let fallbackCode = compileOrElseFallback locals body expr.Span.Start

                    let resultLocal =
                        if payloadType = Ty.Void then
                            None
                        else
                            Some(allocateLocal (storageType payloadType))

                    let payloadCode, releaseContainerCode =
                        match scalarizedInfo, containerLocal with
                        | Some info, _ ->
                            (if payloadType = Ty.Void then
                                 []
                             else
                                 [ LocalGet info.ValueLocal ]
                                 @ (if automatic && isManaged payloadType then
                                        managedRetainCode payloadType expr.Span.Start
                                    else
                                        [])),
                            []
                        | None, Some container ->
                            (if payloadType = Ty.Void then
                                 []
                             else
                                 [ LocalGet container; Load(storageType payloadType, 4) ]
                                 @ (if automatic && isManaged payloadType then
                                        managedRetainCode payloadType expr.Span.Start
                                    else
                                        [])),
                            (if automatic then
                                 [ LocalGet container ] @ managedReleaseCode innerType expr.Span.Start
                             else
                                 [])
                        | None, None -> [], []

                    let successBranch =
                        (match resultLocal with
                         | Some local -> payloadCode @ [ LocalSet local ]
                         | None -> [])
                        @ releaseContainerCode

                    let failureBranch =
                        (if automatic && containerLocal.IsSome then
                             [ LocalGet containerLocal.Value ] @ managedReleaseCode innerType expr.Span.Start
                         else
                             [])
                        @ fallbackCode

                    let tagCode =
                        match scalarizedInfo, containerLocal with
                        | Some info, _ -> [ LocalGet info.TagLocal ]
                        | None, Some container -> [ LocalGet container; Load(ValType.I32, 0) ]
                        | _ -> [ i32 1 ]

                    payloadType,
                    setupCode
                    @ tagCode
                    @ [ Numeric(ValType.I32, NumericOp.IsZero)
                        IfBlock(failureBranch, successBranch) ]
                    @ (match resultLocal with
                       | Some local -> [ LocalGet local ]
                       | None -> [])
                | _ -> abort "E204" "OrElse lowering expects an OrElseControl expression" expr.Span.Start

            and compileRangeSlice locals (expr: Expr) =
                match expr.Kind with
                | RangeSlice(receiver, startIndex, endIndex, inclusive) ->
                    let collectionType, rawCollectionCode = expression locals receiver

                    let element =
                        match collectionType with
                        | Ty.Table element -> element
                        | _ ->
                            abort "E105" ("A slice requires a table, got " + format collectionType) receiver.Span.Start

                    let sourceLocal = allocateLocal ValType.I32

                    let startCode =
                        match startIndex with
                        | Some startArg ->
                            let startType, code = expression locals startArg

                            if startType <> Ty.Int then
                                abort "E105" "Slice bounds must be int" receiver.Span.Start

                            code
                        | None -> [ i32 0 ]

                    let endCode =
                        match endIndex with
                        | Some endArg ->
                            let endType, code = expression locals endArg

                            if endType <> Ty.Int then
                                abort "E105" "Slice bounds must be int" receiver.Span.Start

                            if inclusive then
                                let constantEnd =
                                    match tryConstEval endArg with
                                    | Some(CVInt value) when value < System.Int32.MaxValue -> Some value
                                    | _ -> None

                                match constantEnd with
                                | Some value -> [ i32 value; i32 1; Numeric(ValType.I32, NumericOp.Add) ]
                                | None ->
                                    let endLocal = allocateLocal ValType.I32

                                    code
                                    @ [ LocalSet endLocal
                                        LocalGet endLocal
                                        i32 System.Int32.MaxValue
                                        Numeric(ValType.I32, NumericOp.Equal)
                                        IfBlock([ Unreachable ], [])
                                        LocalGet endLocal
                                        i32 1
                                        Numeric(ValType.I32, NumericOp.Add) ]
                            else
                                code
                        | None -> [ LocalGet sourceLocal; Load(ValType.I32, 0) ]

                    let ownedSourceCode =
                        if automatic then
                            managedValueCode locals receiver collectionType rawCollectionCode
                        else
                            rawCollectionCode

                    let elementSize =
                        match element with
                        | Ty.Record rname -> 4 * (recordFields rname receiver.Span.Start).Length
                        | _ -> 4

                    Ty.Slice element,
                    ownedSourceCode
                    @ [ LocalSet sourceLocal; LocalGet sourceLocal ]
                    @ startCode
                    @ endCode
                    @ [ (if automatic then
                             SliceCreateAuto elementSize
                         else
                             SliceCreateManual elementSize) ]
                | _ -> abort "E204" "Range slice lowering expects a RangeSlice expression" expr.Span.Start

            and releaseOptionalChainInput (input: OptionalChainValue) (position: Position) =
                if input.ValueOwned && automatic && isManaged input.PayloadType then
                    [ LocalGet input.ValueLocal ] @ managedReleaseCode input.PayloadType position
                else
                    []

            and ownedOptionalPayload (chain: OptionalChainValue) (position: Position) =
                [ LocalGet chain.ValueLocal ]
                @ (if automatic && isManaged chain.PayloadType && not chain.ValueOwned then
                       managedRetainCode chain.PayloadType position
                   else
                       [])

            and compileOptionalChainValue locals (expr: Expr) : OptionalChainValue =
                match expr.Kind with
                | OptionalMember(receiver, fieldName) ->
                    compileOptionalFieldStep locals expr (compileOptionalChainValue locals receiver) fieldName
                | OptionalColonCall(receiver, methodName, arguments) ->
                    compileOptionalMethodStep
                        locals
                        expr
                        (compileOptionalChainValue locals receiver)
                        methodName
                        arguments
                | _ -> compileOptionalBaseValue locals expr

            and compileOptionalBaseValue locals (expr: Expr) : OptionalChainValue =
                match expr.Kind with
                | Name n when Map.containsKey n locals ->
                    let local, ty = Map.find n locals

                    match ty with
                    | Ty.Option payload when payload <> Ty.Unknown ->
                        match scalarizedValues.TryGetValue local.Index with
                        | true, info when info.ErrorType.IsNone && info.SuccessType = payload ->
                            { TagLocal = info.TagLocal
                              ValueLocal = info.ValueLocal
                              PayloadType = payload
                              ValueOwned = false
                              SetupCode = [] }
                        | _ ->
                            let tagLocal = allocateLocal ValType.I32
                            let valueLocal = allocateLocal (storageType payload)

                            { TagLocal = tagLocal
                              ValueLocal = valueLocal
                              PayloadType = payload
                              ValueOwned = false
                              SetupCode =
                                [ LocalGet local; Load(ValType.I32, 0); LocalSet tagLocal ]
                                @ [ LocalGet local; Load(storageType payload, 4); LocalSet valueLocal ] }
                    | Ty.Option _ ->
                        abort
                            "E105"
                            "Optional chaining requires a concrete option payload type; annotate the receiver"
                            expr.Span.Start
                    | _ ->
                        abort
                            "E105"
                            ("Optional chaining requires an option receiver, got " + format ty)
                            expr.Span.Start
                | Call({ Kind = Name ctor }, [ arg ]) when ignoreCaseEquals ctor "some" ->
                    let actual, rawCode = expression locals arg

                    if actual = Ty.Void then
                        abort "E104" "An option payload cannot have type void" arg.Span.Start

                    let payloadCode = managedValueCode locals arg actual rawCode
                    let tagLocal = allocateLocal ValType.I32
                    let valueLocal = allocateLocal (storageType actual)

                    { TagLocal = tagLocal
                      ValueLocal = valueLocal
                      PayloadType = actual
                      ValueOwned = automatic && isManaged actual
                      SetupCode = payloadCode @ [ LocalSet valueLocal; i32 1; LocalSet tagLocal ] }
                | Call({ Kind = Name ctor }, []) when ignoreCaseEquals ctor "none" ->
                    abort
                        "E105"
                        "Optional chaining requires a concrete option payload type; annotate the receiver"
                        expr.Span.Start
                | _ ->
                    let ty, code = expression locals expr

                    match ty with
                    | Ty.Option payload when payload <> Ty.Unknown ->
                        let receiverIsSimple =
                            match expr.Kind with
                            | Name n when Map.containsKey n locals -> true
                            | Null -> true
                            | _ -> false

                        let receiverBorrowedChain =
                            automatic && not receiverIsSimple && canBorrowTableChain locals expr

                        let receiverIsBorrowedRecordField =
                            recordFieldReads.Contains expr && not (ownedRecordFieldReads.Contains expr)

                        let receiverNeedsOwnership =
                            automatic
                            && not receiverIsSimple
                            && not receiverBorrowedChain
                            && not receiverIsBorrowedRecordField

                        let optionLocal = allocateLocal ValType.I32
                        let tagLocal = allocateLocal ValType.I32
                        let valueLocal = allocateLocal (storageType payload)
                        let payloadOwned = receiverNeedsOwnership && automatic && isManaged payload

                        let payloadCode =
                            [ LocalGet optionLocal; Load(storageType payload, 4) ]
                            @ (if payloadOwned then
                                   managedRetainCode payload expr.Span.Start
                               else
                                   [])
                            @ [ LocalSet valueLocal ]

                        let releaseCode =
                            if receiverNeedsOwnership then
                                [ LocalGet optionLocal ]
                                @ managedReleaseCode (Ty.Option payload) expr.Span.Start
                            else
                                []

                        { TagLocal = tagLocal
                          ValueLocal = valueLocal
                          PayloadType = payload
                          ValueOwned = payloadOwned
                          SetupCode =
                            code
                            @ [ LocalSet optionLocal
                                LocalGet optionLocal
                                Load(ValType.I32, 0)
                                LocalSet tagLocal ]
                            @ payloadCode
                            @ releaseCode }
                    | Ty.Option _ ->
                        abort
                            "E105"
                            "Optional chaining requires a concrete option payload type; annotate the receiver"
                            expr.Span.Start
                    | _ ->
                        abort
                            "E105"
                            ("Optional chaining requires an option receiver, got " + format ty)
                            expr.Span.Start

            and compileOptionalFieldStep
                locals
                (expr: Expr)
                (input: OptionalChainValue)
                (fieldName: string)
                : OptionalChainValue =
                if input.PayloadType = Ty.Unknown then
                    abort
                        "E105"
                        "Optional chaining requires a concrete option payload type; annotate the receiver"
                        expr.Span.Start

                let syntheticName = "$ys_optional_value"

                let syntheticExpr: Expr =
                    { Kind = Name syntheticName
                      Span = expr.Span }

                let fieldExpr: Expr =
                    { Kind = Member(syntheticExpr, fieldName)
                      Span = expr.Span }

                let syntheticLocals =
                    Map.add syntheticName (input.ValueLocal, input.PayloadType) locals

                let fieldType, fieldCode = expression syntheticLocals fieldExpr

                if fieldType = Ty.Void then
                    abort "E105" "Optional chaining cannot access a void field" expr.Span.Start

                let ownedFieldCode = managedValueCode syntheticLocals fieldExpr fieldType fieldCode
                let releaseInput = releaseOptionalChainInput input expr.Span.Start
                let outputTag = allocateLocal ValType.I32

                let resultPayload, valueLocal, someBranch, outputOwned =
                    match fieldType with
                    | Ty.Option inner when inner <> Ty.Unknown ->
                        let optionLocal = allocateLocal ValType.I32
                        let valueLocal = allocateLocal (storageType inner)

                        let branch =
                            ownedFieldCode
                            @ [ LocalSet optionLocal
                                LocalGet optionLocal
                                Load(ValType.I32, 0)
                                LocalSet outputTag ]
                            @ [ LocalGet optionLocal; Load(storageType inner, 4) ]
                            @ (if automatic && isManaged inner then
                                   managedRetainCode inner expr.Span.Start
                               else
                                   [])
                            @ [ LocalSet valueLocal ]
                            @ (if automatic then
                                   [ LocalGet optionLocal ] @ managedReleaseCode fieldType expr.Span.Start
                               else
                                   [])
                            @ releaseInput

                        inner, valueLocal, branch, automatic && isManaged inner
                    | Ty.Option _ -> abort "E105" "Optional chaining requires a concrete field type" expr.Span.Start
                    | _ ->
                        let valueLocal = allocateLocal (storageType fieldType)

                        let branch =
                            ownedFieldCode
                            @ [ LocalSet valueLocal; i32 1; LocalSet outputTag ]
                            @ releaseInput

                        fieldType, valueLocal, branch, automatic && isManaged fieldType

                let noneBranch =
                    [ i32 0; LocalSet outputTag ]
                    @ zeroValue resultPayload
                    @ [ LocalSet valueLocal ]

                { TagLocal = outputTag
                  ValueLocal = valueLocal
                  PayloadType = resultPayload
                  ValueOwned = outputOwned
                  SetupCode =
                    input.SetupCode
                    @ [ LocalGet input.TagLocal
                        Numeric(ValType.I32, NumericOp.IsZero)
                        IfBlock(noneBranch, someBranch) ] }

            and compileOptionalMethodStep
                locals
                (expr: Expr)
                (input: OptionalChainValue)
                (methodName: string)
                (arguments: Expr list)
                : OptionalChainValue =
                if input.PayloadType = Ty.Unknown then
                    abort
                        "E105"
                        "Optional chaining requires a concrete option payload type; annotate the receiver"
                        expr.Span.Start

                let syntheticName = "$ys_optional_value"

                let syntheticExpr: Expr =
                    { Kind = Name syntheticName
                      Span = expr.Span }

                let callExpr: Expr =
                    { Kind = ColonCall(syntheticExpr, methodName, arguments)
                      Span = expr.Span }

                let syntheticLocals =
                    Map.add syntheticName (input.ValueLocal, input.PayloadType) locals

                let retType, methodCode =
                    withExpressionBlockDepth 1 (fun () -> expression syntheticLocals callExpr)

                if retType = Ty.Void then
                    abort "E105" "Optional method chaining cannot call a void method" expr.Span.Start

                let ownedMethodCode =
                    match retType with
                    | Ty.Record _ when automatic && ignoreCaseEquals methodName "GetView" ->
                        copyRecordValue syntheticLocals callExpr retType retType methodCode expr.Span.Start
                    | _ -> managedValueCode syntheticLocals callExpr retType methodCode

                let releaseInput = releaseOptionalChainInput input expr.Span.Start
                let outputTag = allocateLocal ValType.I32

                let resultPayload, valueLocal, someBranch, outputOwned =
                    match retType with
                    | Ty.Option inner when inner <> Ty.Unknown ->
                        let optionLocal = allocateLocal ValType.I32
                        let valueLocal = allocateLocal (storageType inner)

                        let branch =
                            ownedMethodCode
                            @ [ LocalSet optionLocal
                                LocalGet optionLocal
                                Load(ValType.I32, 0)
                                LocalSet outputTag ]
                            @ [ LocalGet optionLocal; Load(storageType inner, 4) ]
                            @ (if automatic && isManaged inner then
                                   managedRetainCode inner expr.Span.Start
                               else
                                   [])
                            @ [ LocalSet valueLocal ]
                            @ (if automatic then
                                   [ LocalGet optionLocal ] @ managedReleaseCode retType expr.Span.Start
                               else
                                   [])
                            @ releaseInput

                        inner, valueLocal, branch, automatic && isManaged inner
                    | Ty.Option _ ->
                        abort "E105" "Optional chaining requires a concrete method result type" expr.Span.Start
                    | _ ->
                        let valueLocal = allocateLocal (storageType retType)

                        let branch =
                            ownedMethodCode
                            @ [ LocalSet valueLocal; i32 1; LocalSet outputTag ]
                            @ releaseInput

                        retType, valueLocal, branch, automatic && isManaged retType

                let noneBranch =
                    [ i32 0; LocalSet outputTag ]
                    @ zeroValue resultPayload
                    @ [ LocalSet valueLocal ]

                { TagLocal = outputTag
                  ValueLocal = valueLocal
                  PayloadType = resultPayload
                  ValueOwned = outputOwned
                  SetupCode =
                    input.SetupCode
                    @ [ LocalGet input.TagLocal
                        Numeric(ValType.I32, NumericOp.IsZero)
                        IfBlock(noneBranch, someBranch) ] }

            and compileOptionalChainMaterialized locals (expr: Expr) =
                let chain = compileOptionalChainValue locals expr
                let resultType = Ty.Option chain.PayloadType

                let payloadFieldCode =
                    [ LocalGet chain.ValueLocal ]
                    @ (if automatic && isManaged chain.PayloadType && not chain.ValueOwned then
                           managedRetainCode chain.PayloadType expr.Span.Start
                       else
                           [])

                let temp = allocateLocal ValType.I32

                let fields =
                    [ ValType.I32, [ LocalGet chain.TagLocal ]
                      storageType chain.PayloadType, payloadFieldCode ]

                let recordCode =
                    if automatic then
                        NewManagedRecord(temp, fields)
                    else
                        NewRecord(temp, fields)

                resultType, chain.SetupCode @ [ recordCode ]

            and managedValueCode locals (expr: Expr) (actual: Ty) (code: WasmInstruction list) =
                if automatic && isManaged actual then
                    let operation =
                        if ownedRecordFieldReads.Contains expr then
                            []
                        else
                            match expr.Kind with
                            | Name n when Map.containsKey n locals -> managedRetainCode actual expr.Span.Start
                            | _ when recordFieldReads.Contains expr -> managedRetainCode actual expr.Span.Start
                            | _ -> managedAdoptCode actual expr.Span.Start

                    code @ operation
                else
                    code

            and managedExpression locals (expr: Expr) =
                let actual, code = expression locals expr
                actual, managedValueCode locals expr actual code

            and managedArgument (locals) (arg: Expr) (expected: Ty) =
                let actual, code = expression locals arg

                if not (compatible expected actual) then
                    abort "E105" ("Expected " + format expected + ", got " + format actual) arg.Span.Start

                match expected with
                | Ty.Record _ when actual <> Ty.Null ->
                    let copied = copyRecordValue locals arg expected actual code arg.Span.Start

                    if automatic then
                        let temp = allocateLocal (storageType expected)

                        actual,
                        copied @ [ LocalSet temp; LocalGet temp ],
                        [ LocalGet temp ] @ managedReleaseCode expected arg.Span.Start
                    else
                        actual, copied, []
                | _ ->
                    if automatic && isManaged expected && actual <> Ty.Null then
                        match arg.Kind with
                        | Name n when Map.containsKey n locals -> actual, code, []
                        | _ ->
                            let _, ownedCode = managedExpression locals arg
                            let temp = allocateLocal (storageType expected)
                            let cleanup = [ LocalGet temp ] @ managedReleaseCode expected arg.Span.Start
                            actual, ownedCode @ [ LocalSet temp; LocalGet temp ], cleanup
                    else
                        actual, code, []

            and argumentsCode locals args parameters =
                let parts =
                    List.zip args parameters
                    |> List.map (fun (arg, expected) -> managedArgument locals arg expected)

                let arguments = parts |> List.map (fun (_, code, _) -> code) |> List.concat

                let cleanup =
                    parts |> List.map (fun (_, _, cleanup) -> cleanup) |> List.rev |> List.concat

                arguments, cleanup

            and switchPrep
                locals
                (discriminant: Expr)
                (caseValues: Expr list list)
                (hasDefault: bool)
                (position: Position)
                =
                let discType, discCode = expression locals discriminant

                match discType with
                | Ty.Int
                | Ty.UInt
                | Ty.Bool
                | Ty.String
                | Ty.Enum _
                | Ty.UserEnum _ -> ()
                | Ty.Record name when VariantEncoding.isLayoutName name -> ()
                | _ ->
                    abort "E105" ("Unsupported switch discriminant type: " + format discType) discriminant.Span.Start

                let variantLayout =
                    match discType with
                    | Ty.Record name -> VariantEncoding.layoutVariant name
                    | _ -> None

                let discOwnedCode = managedValueCode locals discriminant discType discCode
                let discTemp = allocateLocal (storageType discType)

                let variantTagLocal =
                    if variantLayout.IsSome then
                        Some(allocateLocal ValType.I32)
                    else
                        None

                let mutable seen = []
                let mutable covered = []

                let matches =
                    caseValues
                    |> List.map (fun values ->
                        let valueCodes =
                            values
                            |> List.map (fun value ->
                                let valueCode, key =
                                    match value.Kind with
                                    | PipeVariant variant ->
                                        let index =
                                            match discType with
                                            | Ty.UserEnum enumName ->
                                                syntax.Members
                                                |> List.tryPick (function
                                                    | Enum e when e.Name = enumName -> Some e.Cases
                                                    | _ -> None)
                                                |> Option.bind (List.tryFindIndex ((=) variant))
                                                |> Option.defaultWith (fun () ->
                                                    abort
                                                        "E106"
                                                        ("Unknown enum variant '" + variant + "'")
                                                        value.Span.Start)
                                            | Ty.Record layoutName when VariantEncoding.isLayoutName layoutName ->
                                                variantDeclarations
                                                |> List.tryFind (fun v ->
                                                    VariantEncoding.layoutName v.Name = layoutName)
                                                |> Option.bind (fun v ->
                                                    v.Cases |> List.tryFindIndex (fun c -> c.Name = variant))
                                                |> Option.defaultWith (fun () ->
                                                    abort
                                                        "E106"
                                                        ("Unknown variant case '" + variant + "'")
                                                        value.Span.Start)
                                            | Ty.Enum(packageName, typeName) ->
                                                packageReferenceFor packageName
                                                |> Option.bind (fun reference ->
                                                    packages.[reference].Enums.TryFind typeName)
                                                |> Option.bind (List.tryFindIndex ((=) variant))
                                                |> Option.defaultWith (fun () ->
                                                    abort
                                                        "E106"
                                                        ("Unknown enum variant '" + variant + "'")
                                                        value.Span.Start)
                                            | _ ->
                                                abort
                                                    "E105"
                                                    "|> Variant shorthand requires an enum switch discriminant"
                                                    value.Span.Start

                                        [ i32 index ], Some(box index)
                                    | _ ->
                                        match value.Kind with
                                        | Integer _
                                        | UnsignedInteger _
                                        | Boolean _
                                        | Text _
                                        | Unary("-", { Kind = Integer _ })
                                        | Member _ -> ()
                                        | _ -> abort "E216" "switch case must be a constant" value.Span.Start

                                        let valueType, valueCode = expression locals value

                                        if not (compatible discType valueType) then
                                            abort
                                                "E105"
                                                ("switch case type "
                                                 + format valueType
                                                 + " does not match discriminant "
                                                 + format discType)
                                                value.Span.Start

                                        let key =
                                            match value.Kind with
                                            | Integer n -> Some(box n)
                                            | Unary("-", { Kind = Integer n }) -> Some(box (-n))
                                            | Boolean b -> Some(box (if b then 1 else 0))
                                            | Text s -> Some(box s)
                                            | _ ->
                                                match valueCode with
                                                | [ Constant(WasmConstant.I32 n) ] -> Some(box n)
                                                | _ -> None

                                        valueCode, key

                                match key with
                                | Some k ->
                                    if List.contains k seen then
                                        abort "E215" "Duplicate switch case" value.Span.Start

                                    seen <- k :: seen

                                    match discType, k with
                                    | Ty.Enum _, (:? int as index) -> covered <- index :: covered
                                    | Ty.UserEnum _, (:? int as index) -> covered <- index :: covered
                                    | Ty.Record name, (:? int as index) when VariantEncoding.isLayoutName name ->
                                        covered <- index :: covered
                                    | _ -> ()
                                | None -> ()

                                valueCode)

                        let compare valueCode =
                            match discType, variantTagLocal with
                            | Ty.String, _ -> [ LocalGet discTemp ] @ valueCode @ [ StringEqual ]
                            | _, Some tagLocal ->
                                [ LocalGet tagLocal ] @ valueCode @ [ Numeric(ValType.I32, NumericOp.Equal) ]
                            | _ -> [ LocalGet discTemp ] @ valueCode @ [ Numeric(ValType.I32, NumericOp.Equal) ]

                        let rec orChain codes =
                            match codes with
                            | [] -> [ i32 0 ]
                            | [ last ] -> compare last
                            | first :: rest -> compare first @ [ IfValue(ValType.I32, [ i32 1 ], orChain rest) ]

                        orChain valueCodes)

                let exhaustive =
                    match discType with
                    | Ty.Bool -> List.contains (box 0) seen && List.contains (box 1) seen
                    | Ty.Enum(packageName, typeName) ->
                        match packageReferenceFor packageName with
                        | Some reference ->
                            match packages.[reference].Enums.TryFind typeName with
                            | Some enumCases -> enumCases.Length = (List.distinct covered).Length
                            | None -> false
                        | None -> false
                    | Ty.UserEnum enumName ->
                        syntax.Members
                        |> List.tryPick (function
                            | Enum e when e.Name = enumName -> Some e
                            | _ -> None)
                        |> Option.map (fun e -> e.Cases.Length = (List.distinct covered).Length)
                        |> Option.defaultValue false
                    | Ty.Record name when VariantEncoding.isLayoutName name ->
                        variantDeclarations
                        |> List.tryFind (fun v -> VariantEncoding.layoutName v.Name = name)
                        |> Option.map (fun v -> v.Cases.Length = (List.distinct covered).Length)
                        |> Option.defaultValue false
                    | _ -> false

                if not hasDefault && not exhaustive then
                    abort "E214" "switch requires an else arm" position

                if owner.IsNone && hasDefault && exhaustive then
                    abort "E228" "The else arm is unreachable because the switch is exhaustive" position

                discType, discTemp, discOwnedCode, matches, exhaustive, variantTagLocal

            and tryScalarizeRecordConstant (locals: Map<string, WasmLocal * Ty>) (n: string) (t: Ty) (initial: Expr) =
                let scalarFieldType (ty: Ty) =
                    match ty with
                    | Ty.Int
                    | Ty.UInt
                    | Ty.Bool
                    | Ty.Float
                    | Ty.Enum _
                    | Ty.UserEnum _ -> true
                    | _ -> false

                match t, initial.Kind with
                | Ty.Record recordName, RecordLiteral(literalName, fields) when
                    ignoreCaseEquals literalName recordName && (tryVariantCase literalName).IsNone
                    ->
                    let definition = recordFields recordName initial.Span.Start
                    let given = fields |> List.map fst

                    if List.distinct given |> List.length <> given.Length then
                        abort "E219" ("Duplicate field in record literal: " + literalName) initial.Span.Start

                    let missing =
                        definition |> List.filter (fun field -> not (List.contains field.Name given))

                    let extra =
                        given
                        |> List.filter (fun fieldName ->
                            not (definition |> List.exists (fun field -> field.Name = fieldName)))

                    if not missing.IsEmpty || not extra.IsEmpty then
                        abort
                            "E219"
                            ("Record " + literalName + " requires every field exactly once")
                            initial.Span.Start

                    if definition |> List.forall (fun field -> scalarFieldType field.Ty) then
                        let localsByField =
                            definition
                            |> List.map (fun field ->
                                let local = allocateLocal field.Storage
                                field.Name, (local, field.Ty))
                            |> Map.ofList

                        let fieldCode =
                            definition
                            |> List.collect (fun field ->
                                let valueExpr =
                                    fields |> List.find (fun (fieldName, _) -> fieldName = field.Name) |> snd

                                let actual, code = expression locals valueExpr

                                if not (compatible field.Ty actual) then
                                    abort
                                        "E105"
                                        ("Expected " + format field.Ty + ", got " + format actual)
                                        valueExpr.Span.Start

                                let local, _ = localsByField.[field.Name]
                                code @ [ LocalSet local ])

                        let placeholder = allocateLocal ValType.I32
                        scalarizedRecords.[placeholder.Index] <- { Fields = localsByField }
                        Some(Map.add n (placeholder, t) locals, fieldCode)
                    else
                        None
                | _ -> None

            and tryScalarizeResultConstant locals n t initial =
                let scalarPayloadType (ty: Ty) =
                    match ty with
                    | Ty.Int
                    | Ty.UInt
                    | Ty.Bool
                    | Ty.Float
                    | Ty.Enum _ -> true
                    | Ty.UserEnum _ -> true
                    | Ty.Unit(_, baseType, _) when baseType = Ty.Int || baseType = Ty.Float -> true
                    | Ty.Record name when emptyRecordNames.Contains name -> true
                    | _ -> false

                match t, initial.Kind with
                | Ty.Option payload, Call({ Kind = Name ctor }, args) when
                    scalarPayloadType payload
                    && (ignoreCaseEquals ctor "some" || ignoreCaseEquals ctor "none")
                    ->
                    let make () =
                        let tagLocal = allocateLocal ValType.I32
                        let valueLocal = allocateLocal (storageType payload)

                        scalarizedValues.[tagLocal.Index] <-
                            { TagLocal = tagLocal
                              ValueLocal = valueLocal
                              ErrorLocal = None
                              SuccessType = payload
                              ErrorType = None }

                        tagLocal, valueLocal

                    if ignoreCaseEquals ctor "none" && args.IsEmpty then
                        let tagLocal, _ = make ()
                        Some(Map.add n (tagLocal, t) locals, [ i32 0; LocalSet tagLocal ])
                    elif ignoreCaseEquals ctor "some" && args.Length = 1 then
                        let actual, argCode = expression locals args.[0]

                        if not (compatible payload actual) then
                            abort "E105" ("Expected " + format payload + ", got " + format actual) initial.Span.Start

                        let tagLocal, valueLocal = make ()

                        Some(
                            Map.add n (tagLocal, t) locals,
                            argCode @ [ LocalSet valueLocal; i32 1; LocalSet tagLocal ]
                        )
                    else
                        None
                | Ty.Result(okType, errorType), Call({ Kind = Name ctor }, args) when
                    scalarPayloadType okType
                    && scalarPayloadType errorType
                    && (ignoreCaseEquals ctor "ok" || ignoreCaseEquals ctor "err")
                    ->
                    let make () =
                        let tagLocal = allocateLocal ValType.I32
                        let valueLocal = allocateLocal (storageType okType)
                        let errorLocal = allocateLocal (storageType errorType)

                        scalarizedValues.[tagLocal.Index] <-
                            { TagLocal = tagLocal
                              ValueLocal = valueLocal
                              ErrorLocal = Some errorLocal
                              SuccessType = okType
                              ErrorType = Some errorType }

                        tagLocal, valueLocal, errorLocal

                    if ignoreCaseEquals ctor "ok" && args.Length = 1 then
                        let actual, argCode = expression locals args.[0]

                        if not (compatible okType actual) then
                            abort "E105" ("Expected " + format okType + ", got " + format actual) initial.Span.Start

                        let tagLocal, valueLocal, _ = make ()

                        Some(
                            Map.add n (tagLocal, t) locals,
                            argCode @ [ LocalSet valueLocal; i32 1; LocalSet tagLocal ]
                        )
                    elif ignoreCaseEquals ctor "err" && args.Length = 1 then
                        let actual, argCode = expression locals args.[0]

                        if not (compatible errorType actual) then
                            abort "E105" ("Expected " + format errorType + ", got " + format actual) initial.Span.Start

                        let tagLocal, _, errorLocal = make ()

                        Some(
                            Map.add n (tagLocal, t) locals,
                            argCode @ [ LocalSet errorLocal; i32 0; LocalSet tagLocal ]
                        )
                    else
                        None
                | Ty.Result(okType, errorType), Call({ Kind = Name callee }, args) when
                    not (Map.containsKey callee locals)
                    && not (Map.containsKey callee functionDeclarations)
                    && not (Map.containsKey callee moduleFunctionDeclarations)
                    ->
                    let inlineBody =
                        match Map.tryFind callee packageFunctionDeclarations with
                        | Some(reference, declaration) when
                            not (declaration.Parameters |> List.exists (fun parameter -> parameter.Dao.IsSome))
                            && inlineContextMatches callee
                            ->
                            let parameterNames =
                                declaration.Parameters
                                |> List.map (fun parameter -> parameter.Name)
                                |> Set.ofList

                            match
                                declaration.Body,
                                findSignature packageSignatures reference declaration.Name,
                                importedCallable callee initial.Span.Start
                            with
                            | [ { Kind = Return(Some body) } ],
                              Some(call, parameters, result),
                              Some(FunctionCall resolvedCall, _, _) when
                                parameters.Length = args.Length
                                && resolvedCall.Index = call.Index
                                && compatible t result
                                && okType <> Ty.Void
                                && expressionUsesOnlyParameters false parameterNames body
                                ->
                                Some(reference, declaration, parameters, result, body)
                            | _ -> None
                        | _ -> None

                    match inlineBody with
                    | Some(_, declaration, parameters, _, body) ->
                        match body.Kind with
                        | IfExpression(condition, yesExpr, noExpr) ->
                            let branchInfo (branch: Expr) =
                                match branch.Kind with
                                | Call({ Kind = Name ctor }, [ argument ]) when ignoreCaseEquals ctor "ok" ->
                                    Some(true, argument)
                                | Call({ Kind = Name ctor }, [ argument ]) when ignoreCaseEquals ctor "err" ->
                                    Some(false, argument)
                                | _ -> None

                            match branchInfo yesExpr, branchInfo noExpr with
                            | Some(yesIsOk, yesArgument), Some(noIsOk, noArgument) when yesIsOk <> noIsOk ->
                                let parts =
                                    List.zip (List.zip declaration.Parameters args) parameters
                                    |> List.map (fun (((parameter: FunctionParameter), argument), expected) ->
                                        let actual, argumentCode, cleanup = managedArgument locals argument expected

                                        if not (compatible expected actual) then
                                            abort
                                                "E105"
                                                ("Expected " + format expected + ", got " + format actual)
                                                argument.Span.Start

                                        let local = allocateLocal (storageType expected)

                                        parameter.Name, (local, expected), argumentCode @ [ LocalSet local ], cleanup)

                                let inlineLocals =
                                    parts
                                    |> List.fold
                                        (fun current (parameterName, binding, _, _) ->
                                            Map.add parameterName binding current)
                                        locals

                                inlineDepth <- inlineDepth + 1

                                try
                                    let conditionType, conditionCode = expression inlineLocals condition

                                    if conditionType <> Ty.Bool then
                                        abort "E105" "if condition must be bool" condition.Span.Start

                                    let tagLocal = allocateLocal ValType.I32
                                    let valueLocal = allocateLocal (storageType okType)
                                    let errorLocal = allocateLocal (storageType errorType)

                                    scalarizedValues.[tagLocal.Index] <-
                                        { TagLocal = tagLocal
                                          ValueLocal = valueLocal
                                          ErrorLocal = Some errorLocal
                                          SuccessType = okType
                                          ErrorType = Some errorType }

                                    if automatic then
                                        if isManaged okType then
                                            addManagedLocal valueLocal okType

                                        if isManaged errorType then
                                            addManagedLocal errorLocal errorType

                                    let zeroFor (ty: Ty) =
                                        match storageType ty with
                                        | ValType.F32 -> [ Constant(WasmConstant.F32 0.0f) ]
                                        | _ -> [ i32 0 ]

                                    let resetCode =
                                        zeroFor okType
                                        @ [ LocalSet valueLocal ]
                                        @ zeroFor errorType
                                        @ [ LocalSet errorLocal ]

                                    let branchCode (isOk: bool, argument: Expr) =
                                        let expected = if isOk then okType else errorType

                                        let actual, argumentCode =
                                            if automatic && isManaged expected then
                                                managedExpression inlineLocals argument
                                            else
                                                expression inlineLocals argument

                                        if not (compatible expected actual) then
                                            abort
                                                "E105"
                                                ("Expected " + format expected + ", got " + format actual)
                                                argument.Span.Start

                                        if isOk then
                                            argumentCode @ [ LocalSet valueLocal; i32 1; LocalSet tagLocal ]
                                        else
                                            argumentCode @ [ LocalSet errorLocal; i32 0; LocalSet tagLocal ]

                                    let yesCode = branchCode (yesIsOk, yesArgument)
                                    let noCode = branchCode (noIsOk, noArgument)

                                    Some(
                                        Map.add n (tagLocal, t) locals,
                                        (parts |> List.collect (fun (_, _, code, _) -> code))
                                        @ conditionCode
                                        @ resetCode
                                        @ [ IfBlock(yesCode, noCode) ]
                                        @ (parts |> List.collect (fun (_, _, _, cleanup) -> cleanup))
                                    )
                                finally
                                    inlineDepth <- inlineDepth - 1
                            | _ -> None
                        | _ -> None
                    | _ -> None
                | Ty.Option payload, (OptionalMember _ | OptionalColonCall _) ->
                    let chain = compileOptionalChainValue locals initial

                    if not (compatible payload chain.PayloadType) then
                        abort
                            "E105"
                            ("Expected " + format t + ", got " + format (Ty.Option chain.PayloadType))
                            initial.Span.Start

                    let tagLocal = allocateLocal ValType.I32
                    let valueLocal = allocateLocal (storageType payload)

                    scalarizedValues.[tagLocal.Index] <-
                        { TagLocal = tagLocal
                          ValueLocal = valueLocal
                          ErrorLocal = None
                          SuccessType = payload
                          ErrorType = None }

                    if automatic && isManaged payload then
                        addManagedLocal valueLocal payload

                    let setup =
                        chain.SetupCode
                        @ [ LocalGet chain.TagLocal; LocalSet tagLocal ]
                        @ ownedOptionalPayload chain initial.Span.Start
                        @ [ LocalSet valueLocal ]

                    Some(Map.add n (tagLocal, t) locals, setup)
                | _ -> None

            // Allocation is compilation-local; block scopes can reuse names, never indices.

            and checkDuplicates statements =
                let declarations =
                    statements
                    |> List.choose (fun s ->
                        match s.Kind with
                        | Variable(n, _, _) -> Some(n, s.Span.Start)
                        | StatementKind.Constant(n, _, _) -> Some(n, s.Span.Start)
                        | _ -> None)

                declarations
                |> List.groupBy fst
                |> List.choose (fun (name, values) ->
                    if values.Length > 1 then
                        Some(diagnostic "E112" ("Duplicate variable '" + name + "'") (snd values.[1]))
                    else
                        None)
                |> abortAll

            and isLocalString (locals: Map<string, WasmLocal * Ty>) name =
                match Map.tryFind name locals with
                | Some(_, Ty.String) -> true
                | _ -> false

            and stringAppendCall (position: Position) =
                findSignature hostSignatures runtimeReference "strings._append"
                |> Option.map (fun (call, _, _) -> call)
                |> Option.defaultWith (fun () -> abort "E204" "Missing built-in function: strings._append" position)

            and tryRecordTableFieldTarget (locals: Map<string, WasmLocal * Ty>) (target: Expr) =
                let rec fieldPath (current: Expr) =
                    match current.Kind with
                    | Member(inner, fieldName) ->
                        fieldPath inner
                        |> Option.map (fun (tableExpr, indexExpr, fields) ->
                            tableExpr, indexExpr, fields @ [ fieldName ])
                    | ColonCall(tableExpr, methodName, [ indexExpr ]) when
                        ignoreCaseEquals methodName "Get" || ignoreCaseEquals methodName "GetView"
                        ->
                        Some(tableExpr, indexExpr, [])
                    | _ -> None

                match target.Kind with
                | Member _ ->
                    match fieldPath target with
                    | Some(tableExpr, indexExpr, fieldNames) when not fieldNames.IsEmpty ->
                        match tableExpr.Kind with
                        | Name tableName when Map.containsKey tableName locals ->
                            match Map.find tableName locals with
                            | _, Ty.Table(Ty.Record rname) ->
                                let rec resolve current names =
                                    match names with
                                    | [] -> None
                                    | [ fieldName ] ->
                                        recordFields current target.Span.Start
                                        |> List.tryFind (fun f -> f.Name = fieldName)
                                        |> Option.bind (fun f ->
                                            match f.Ty with
                                            | Ty.Int
                                            | Ty.UInt
                                            | Ty.Bool
                                            | Ty.Float
                                            | Ty.Enum _
                                            | Ty.UserEnum _ -> Some(f.Ty, [ f ])
                                            | _ -> None)
                                    | fieldName :: rest ->
                                        recordFields current target.Span.Start
                                        |> List.tryFind (fun f -> f.Name = fieldName)
                                        |> Option.bind (fun f ->
                                            match f.Ty with
                                            | Ty.Record sub ->
                                                resolve sub rest |> Option.map (fun (ty, fields) -> ty, f :: fields)
                                            | _ -> None)

                                resolve rname fieldNames
                                |> Option.map (fun (resultType, fields) -> tableName, indexExpr, resultType, fields)
                            | _ -> None
                        | _ -> None
                    | _ -> None
                | _ -> None

            and statementWritesName (name: string) (statement: Statement) =
                let rec targetWrites (target: Expr) =
                    match target.Kind with
                    | Name n -> n = name
                    | Member(receiver, _) -> targetWrites receiver
                    | _ -> false

                match statement.Kind with
                | Assignment(target, value)
                | CompoundAssignment(target, _, value) -> targetWrites target || expressionWritesName name value
                | Variable(n, _, initial) -> n = name || initial |> Option.exists (expressionWritesName name)
                | StatementKind.Constant(n, _, initial) -> n = name || expressionWritesName name initial
                | ExpressionStatement expr -> expressionWritesName name expr
                | Return(Some expr) -> expressionWritesName name expr
                | Return None -> false
                | If(condition, thenBody, elseBody) ->
                    expressionWritesName name condition
                    || (thenBody |> List.exists (statementWritesName name))
                    || (elseBody |> List.exists (statementWritesName name))
                | While(condition, body) ->
                    expressionWritesName name condition
                    || body |> List.exists (statementWritesName name)
                | For(initial, condition, increment, body) ->
                    statementWritesName name initial
                    || expressionWritesName name condition
                    || statementWritesName name increment
                    || body |> List.exists (statementWritesName name)
                | ForIn(_, _, collection, body) ->
                    expressionWritesName name collection
                    || body |> List.exists (statementWritesName name)
                | ForRange(_, startValue, finishValue, _, body) ->
                    expressionWritesName name startValue
                    || expressionWritesName name finishValue
                    || body |> List.exists (statementWritesName name)
                | DaoWrapped(_, _, inner) -> statementWritesName name inner
                | Switch(discriminant, cases, defaultBody) ->
                    expressionWritesName name discriminant
                    || (cases
                        |> List.exists (fun case -> case.Arm |> List.exists (statementWritesName name)))
                    || (defaultBody |> Option.exists (List.exists (statementWritesName name)))
                | Labeled(_, inner) -> statementWritesName name inner
                | Defer body -> body |> List.exists (statementWritesName name)
                | BreakLabel(_, value) -> value |> Option.exists (expressionWritesName name)
                | Break
                | Continue
                | ContinueLabel _ -> false

            and expressionWritesName (name: string) (expr: Expr) =
                let any = List.exists (expressionWritesName name)

                match expr.Kind with
                | Name _ -> false
                | Coalesce(left, fallback) -> expressionWritesName name left || expressionWritesName name fallback
                | OrElseControl(left, body) ->
                    expressionWritesName name left || List.exists (statementWritesName name) body
                | ErrorPropagation(inner) -> expressionWritesName name inner
                | TypeApplication(target, _) -> expressionWritesName name target
                | RangeSlice(receiver, startIndex, endIndex, _) ->
                    expressionWritesName name receiver
                    || (startIndex |> Option.exists (expressionWritesName name))
                    || (endIndex |> Option.exists (expressionWritesName name))
                | Member(receiver, _) -> expressionWritesName name receiver
                | OptionalMember(receiver, _) -> expressionWritesName name receiver
                | Call(callee, arguments) -> expressionWritesName name callee || any arguments
                | ColonCall(receiver, _, arguments) -> expressionWritesName name receiver || any arguments
                | OptionalColonCall(receiver, _, arguments) -> expressionWritesName name receiver || any arguments
                | Table elements -> any elements
                | Binary(_, left, right) -> expressionWritesName name left || expressionWritesName name right
                | Unary(_, operand) -> expressionWritesName name operand
                | Interpolated parts ->
                    parts
                    |> List.exists (function
                        | HolePart hole -> expressionWritesName name hole
                        | LiteralPart _ -> false)
                | IfExpression(condition, yes, no) -> any [ condition; yes; no ]
                | SwitchExpression(discriminant, cases, defaultArm) ->
                    expressionWritesName name discriminant
                    || (cases
                        |> List.exists (fun case -> any case.Values || expressionWritesName name case.Arm))
                    || (defaultArm |> Option.exists (expressionWritesName name))
                | RecordLiteral(_, fields) -> fields |> List.exists (snd >> expressionWritesName name)
                | Lambda(_, body) -> expressionWritesName name body
                | LabeledBlock(_, body) -> List.exists (statementWritesName name) body
                | DaoReset(receiver, _) -> expressionWritesName name receiver
                | Integer _
                | UnsignedInteger _
                | Float _
                | Text _
                | Boolean _
                | Null
                | Intrinsic _
                | PipeVariant _ -> false

            and shiftLoopsBy amount (loops: LoopTarget list) =
                loops
                |> List.map (fun target ->
                    { target with
                        BreakDepth = target.BreakDepth + amount
                        ContinueDepth = target.ContinueDepth |> Option.map (fun depth -> depth + amount) })

            and shiftLoops loops = shiftLoopsBy 1 loops

            and findLoopTarget label (loops: LoopTarget list) =
                match label with
                | None -> List.tryHead loops
                | Some name -> loops |> List.tryFind (fun target -> target.Label = Some name)

            and forbiddenDeferExpression (expr: Expr) =
                match expr.Kind with
                | Integer _
                | UnsignedInteger _
                | Float _
                | Text _
                | Boolean _
                | Null
                | Name _
                | Intrinsic _
                | PipeVariant _ -> None
                | TypeApplication(target, _) -> forbiddenDeferExpression target
                | Member(receiver, _) -> forbiddenDeferExpression receiver
                | OptionalMember(receiver, _) -> forbiddenDeferExpression receiver
                | Call(callee, arguments) ->
                    forbiddenDeferExpression callee
                    |> Option.orElseWith (fun () -> arguments |> List.tryPick forbiddenDeferExpression)
                | ColonCall(receiver, _, arguments) ->
                    forbiddenDeferExpression receiver
                    |> Option.orElseWith (fun () -> arguments |> List.tryPick forbiddenDeferExpression)
                | OptionalColonCall(receiver, _, arguments) ->
                    forbiddenDeferExpression receiver
                    |> Option.orElseWith (fun () -> arguments |> List.tryPick forbiddenDeferExpression)
                | Table elements -> elements |> List.tryPick forbiddenDeferExpression
                | Binary(_, left, right) ->
                    forbiddenDeferExpression left
                    |> Option.orElseWith (fun () -> forbiddenDeferExpression right)
                | Unary(_, operand) -> forbiddenDeferExpression operand
                | Interpolated parts ->
                    parts
                    |> List.tryPick (function
                        | HolePart hole -> forbiddenDeferExpression hole
                        | LiteralPart _ -> None)
                | IfExpression(condition, yes, no) ->
                    forbiddenDeferExpression condition
                    |> Option.orElseWith (fun () -> forbiddenDeferExpression yes)
                    |> Option.orElseWith (fun () -> forbiddenDeferExpression no)
                | SwitchExpression(discriminant, cases, defaultArm) ->
                    forbiddenDeferExpression discriminant
                    |> Option.orElseWith (fun () ->
                        cases
                        |> List.tryPick (fun case ->
                            case.Values
                            |> List.tryPick forbiddenDeferExpression
                            |> Option.orElseWith (fun () -> forbiddenDeferExpression case.Arm)))
                    |> Option.orElseWith (fun () -> defaultArm |> Option.bind forbiddenDeferExpression)
                | RecordLiteral(_, fields) -> fields |> List.tryPick (fun (_, value) -> forbiddenDeferExpression value)
                | Lambda(_, body) -> forbiddenDeferExpression body
                | Coalesce(left, fallback) ->
                    forbiddenDeferExpression left
                    |> Option.orElseWith (fun () -> forbiddenDeferExpression fallback)
                | OrElseControl(left, body) ->
                    forbiddenDeferExpression left
                    |> Option.orElseWith (fun () -> forbiddenDeferStatementList body)
                | ErrorPropagation _ -> Some("error propagation", expr.Span.Start)
                | RangeSlice(receiver, startIndex, endIndex, _) ->
                    forbiddenDeferExpression receiver
                    |> Option.orElseWith (fun () -> startIndex |> Option.bind forbiddenDeferExpression)
                    |> Option.orElseWith (fun () -> endIndex |> Option.bind forbiddenDeferExpression)
                | LabeledBlock(_, body) -> forbiddenDeferStatementList body
                | DaoReset(receiver, _) -> forbiddenDeferExpression receiver

            and forbiddenDeferStatement (statement: Statement) =
                match statement.Kind with
                | Return _ -> Some("return", statement.Span.Start)
                | Break
                | BreakLabel _ -> Some("break", statement.Span.Start)
                | Continue
                | ContinueLabel _ -> Some("continue", statement.Span.Start)
                | Variable(_, _, initial) -> initial |> Option.bind forbiddenDeferExpression
                | StatementKind.Constant(_, _, initial) -> forbiddenDeferExpression initial
                | Assignment(target, value)
                | CompoundAssignment(target, _, value) ->
                    forbiddenDeferExpression target
                    |> Option.orElseWith (fun () -> forbiddenDeferExpression value)
                | ExpressionStatement expr -> forbiddenDeferExpression expr
                | Defer body -> forbiddenDeferStatementList body
                | If(condition, yes, no) ->
                    forbiddenDeferExpression condition
                    |> Option.orElseWith (fun () -> forbiddenDeferStatementList yes)
                    |> Option.orElseWith (fun () -> forbiddenDeferStatementList no)
                | While(condition, body) ->
                    forbiddenDeferExpression condition
                    |> Option.orElseWith (fun () -> forbiddenDeferStatementList body)
                | For(initial, condition, increment, body) ->
                    forbiddenDeferStatement initial
                    |> Option.orElseWith (fun () -> forbiddenDeferExpression condition)
                    |> Option.orElseWith (fun () -> forbiddenDeferStatement increment)
                    |> Option.orElseWith (fun () -> forbiddenDeferStatementList body)
                | ForIn(_, _, collection, body) ->
                    forbiddenDeferExpression collection
                    |> Option.orElseWith (fun () -> forbiddenDeferStatementList body)
                | ForRange(_, startValue, finishValue, _, body) ->
                    forbiddenDeferExpression startValue
                    |> Option.orElseWith (fun () -> forbiddenDeferExpression finishValue)
                    |> Option.orElseWith (fun () -> forbiddenDeferStatementList body)
                | DaoWrapped(_, _, inner) -> forbiddenDeferStatement inner
                | Switch(discriminant, cases, defaultBody) ->
                    forbiddenDeferExpression discriminant
                    |> Option.orElseWith (fun () ->
                        cases
                        |> List.tryPick (fun case ->
                            case.Values
                            |> List.tryPick forbiddenDeferExpression
                            |> Option.orElseWith (fun () -> forbiddenDeferStatementList case.Arm)))
                    |> Option.orElseWith (fun () -> defaultBody |> Option.bind forbiddenDeferStatementList)
                | Labeled(_, inner) -> forbiddenDeferStatement inner

            and forbiddenDeferStatementList (statements: Statement list) =
                statements |> List.tryPick forbiddenDeferStatement

            and resolveCompound (statement: Statement) (rhs: Expr) (targetType: Ty) (rhsType: Ty) =
                let operator =
                    match statement.Kind with
                    | CompoundAssignment(_, operator, _) -> operator
                    | _ -> "?"

                match targetType with
                | Ty.Int ->
                    if not (compatible Ty.Int rhsType) then
                        abort "E105" ("Expected int, got " + format rhsType) rhs.Span.Start

                    match compoundNumericOp uncheckedArithmetic operator with
                    | Some numeric -> Ty.Int, numeric
                    | None -> abort "E204" ("Unsupported compound assignment: " + operator) statement.Span.Start
                | Ty.UInt ->
                    if not (compatible Ty.UInt rhsType) then
                        abort "E105" ("Expected uint, got " + format rhsType) rhs.Span.Start

                    let numeric =
                        match operator with
                        | "+%" -> NumericOp.Add
                        | "-%" -> NumericOp.Subtract
                        | "*%" -> NumericOp.Multiply
                        | "+|" -> NumericOp.SaturatingAddUnsigned
                        | "-|" -> NumericOp.SaturatingSubtractUnsigned
                        | "*|" -> NumericOp.SaturatingMultiplyUnsigned
                        | "+" ->
                            if uncheckedArithmetic then
                                NumericOp.Add
                            else
                                NumericOp.CheckedUnsignedAdd
                        | "-" ->
                            if uncheckedArithmetic then
                                NumericOp.Subtract
                            else
                                NumericOp.CheckedUnsignedSubtract
                        | "*" ->
                            if uncheckedArithmetic then
                                NumericOp.Multiply
                            else
                                NumericOp.CheckedUnsignedMultiply
                        | "/" -> NumericOp.UnsignedDivide
                        | "%" -> NumericOp.UnsignedRemainder
                        | "&" -> NumericOp.BitwiseAnd
                        | "|" -> NumericOp.BitwiseOr
                        | "^" -> NumericOp.BitwiseXor
                        | "<<" -> NumericOp.ShiftLeft
                        | ">>"
                        | ">>>" -> NumericOp.UnsignedShiftRight
                        | _ -> abort "E204" ("Unsupported compound assignment: " + operator) statement.Span.Start

                    Ty.UInt, numeric
                | Ty.Float ->
                    if not (compatible Ty.Float rhsType) then
                        abort "E105" ("Expected float, got " + format rhsType) rhs.Span.Start

                    match operator with
                    | "+" -> Ty.Float, NumericOp.Add
                    | "-" -> Ty.Float, NumericOp.Subtract
                    | "*" -> Ty.Float, NumericOp.Multiply
                    | "/" -> Ty.Float, NumericOp.Divide
                    | _ ->
                        abort "E105" "Float compound assignment supports only +=, -=, *=, and /=" statement.Span.Start
                | Ty.Unit(_, baseType, _) ->
                    match operator with
                    | "+"
                    | "-"
                    | "*"
                    | "/" ->
                        match Ty.unitBinaryOperation operator targetType rhsType with
                        | Some resultType when compatible targetType resultType ->
                            let numeric =
                                match operator with
                                | "+" ->
                                    if baseType = Ty.Float || uncheckedArithmetic then
                                        NumericOp.Add
                                    elif baseType = Ty.UInt then
                                        NumericOp.CheckedUnsignedAdd
                                    else
                                        NumericOp.CheckedAdd
                                | "-" ->
                                    if baseType = Ty.Float || uncheckedArithmetic then
                                        NumericOp.Subtract
                                    elif baseType = Ty.UInt then
                                        NumericOp.CheckedUnsignedSubtract
                                    else
                                        NumericOp.CheckedSubtract
                                | "*" ->
                                    if baseType = Ty.UInt && not uncheckedArithmetic then
                                        NumericOp.CheckedUnsignedMultiply
                                    else
                                        NumericOp.Multiply
                                | _ ->
                                    if baseType = Ty.UInt then
                                        NumericOp.UnsignedDivide
                                    else
                                        NumericOp.Divide

                            resultType, numeric
                        | Some resultType ->
                            abort
                                "E105"
                                ("Compound assignment changes unit type from "
                                 + format targetType
                                 + " to "
                                 + format resultType)
                                statement.Span.Start
                        | None ->
                            abort
                                "E105"
                                ("Compound assignment requires compatible units for "
                                 + format targetType
                                 + ", got "
                                 + format rhsType)
                                statement.Span.Start
                    | "+%"
                    | "-%"
                    | "*%" ->
                        let baseOperator =
                            if operator = "+%" then "+"
                            elif operator = "-%" then "-"
                            else "*"

                        if baseType <> Ty.Int && baseType <> Ty.UInt then
                            abort
                                "E105"
                                "Wrapping unit compound assignment requires an int or uint base"
                                statement.Span.Start

                        match Ty.unitBinaryOperation baseOperator targetType rhsType with
                        | Some resultType when compatible targetType resultType ->
                            let numeric =
                                if baseOperator = "+" then NumericOp.Add
                                elif baseOperator = "-" then NumericOp.Subtract
                                else NumericOp.Multiply

                            resultType, numeric
                        | Some resultType ->
                            abort
                                "E105"
                                ("Compound assignment changes unit type from "
                                 + format targetType
                                 + " to "
                                 + format resultType)
                                statement.Span.Start
                        | None ->
                            abort
                                "E105"
                                ("Compound assignment requires compatible units for "
                                 + format targetType
                                 + ", got "
                                 + format rhsType)
                                statement.Span.Start
                    | "+|"
                    | "-|"
                    | "*|" ->
                        let baseOperator =
                            if operator = "+|" then "+"
                            elif operator = "-|" then "-"
                            else "*"

                        if baseType <> Ty.Int && baseType <> Ty.UInt then
                            abort
                                "E105"
                                "Saturating unit compound assignment requires an int or uint base"
                                statement.Span.Start

                        match Ty.unitBinaryOperation baseOperator targetType rhsType with
                        | Some resultType when compatible targetType resultType ->
                            let numeric =
                                if baseOperator = "+" then
                                    if baseType = Ty.UInt then
                                        NumericOp.SaturatingAddUnsigned
                                    else
                                        NumericOp.SaturatingAddSigned
                                elif baseOperator = "-" then
                                    if baseType = Ty.UInt then
                                        NumericOp.SaturatingSubtractUnsigned
                                    else
                                        NumericOp.SaturatingSubtractSigned
                                else if baseType = Ty.UInt then
                                    NumericOp.SaturatingMultiplyUnsigned
                                else
                                    NumericOp.SaturatingMultiplySigned

                            resultType, numeric
                        | Some resultType ->
                            abort
                                "E105"
                                ("Compound assignment changes unit type from "
                                 + format targetType
                                 + " to "
                                 + format resultType)
                                statement.Span.Start
                        | None ->
                            abort
                                "E105"
                                ("Compound assignment requires compatible units for "
                                 + format targetType
                                 + ", got "
                                 + format rhsType)
                                statement.Span.Start
                    | _ ->
                        abort "E105" "Unit compound assignment supports only +=, -=, *=, and /=" statement.Span.Start
                | _ ->
                    abort "E105" ("Compound assignment is not supported for " + format targetType) statement.Span.Start

            and statementCompile (locals, offset, data) loops (statement: Statement) =
                match statement.Kind with
                | Defer body ->
                    match forbiddenDeferStatementList body with
                    | Some(kind, position) -> abort "E253" (kind + " is not allowed inside a defer block") position
                    | None -> ()

                    if deferScopes.Count = 0 then
                        abort "E253" "defer is only valid inside a lexical block" statement.Span.Start

                    if not body.IsEmpty then
                        deferScopes.[deferScopes.Count - 1].Add(body, locals)

                    locals, offset, [], data
                | _ ->
                    enter statement.Span.Start

                    let marker =
                        if emitSourcePoints then
                            [ SourcePoint statement.Span ]
                        else
                            []

                    let savedLoopContext = currentLoopContext.Value

                    currentLoopContext.Value <- (loops, expressionBlockDepth.Value, inlineReturnTargets.Value.Length)

                    try
                        let result = statementCore (locals, offset, marker, data) loops statement

                        invalidateTableBoundsForStatement statement
                        leave ()
                        result
                    finally
                        currentLoopContext.Value <- savedLoopContext

            and statementCore (locals, offset, code, data) loops (statement: Statement) =
                match statement.Kind with
                | Return(Some expr) when not inlineReturnTargets.Value.IsEmpty ->
                    let target = inlineReturnTargets.Value.Head

                    if target.ReturnType = Ty.Void then
                        abort "E113" "A void function cannot return a value" statement.Span.Start

                    let managedReturn = automatic && isManaged target.ReturnType

                    let actual, value =
                        match target.ReturnType with
                        | Ty.Record _ -> expression locals expr
                        | _ when managedReturn -> managedExpression locals expr
                        | _ -> expression locals expr

                    if not (compatible target.ReturnType actual) then
                        abort
                            "E105"
                            ("Expected " + format target.ReturnType + ", got " + format actual)
                            expr.Span.Start

                    let value =
                        match target.ReturnType with
                        | Ty.Record _ -> copyRecordValue locals expr target.ReturnType actual value expr.Span.Start
                        | _ when managedReturn -> value @ managedPublishCode target.ReturnType expr.Span.Start
                        | _ -> value

                    // The fallback block is entered inside the orelse IfBlock; the
                    // inline target itself contributes the enclosing block/loop pair.
                    let depth = 1 + (expressionBlockDepth.Value - target.BaseBlockDepth)

                    locals,
                    offset,
                    code
                    @ value
                    @ [ LocalSet target.ResultLocal
                        i32 0
                        LocalSet target.FlagLocal
                        LoopBreak depth ],
                    data
                | Return None ->
                    if returnType <> Ty.Void then
                        abort "E113" "A non-void function must return a value" statement.Span.Start

                    let cleanup =
                        if automatic then
                            releaseAllManaged statement.Span.Start
                        else
                            []

                    let _, deferredOffset, deferredCode, deferredData =
                        emitDeferredScopes locals offset data loops 0

                    locals, deferredOffset, code @ deferredCode @ cleanup @ [ FunctionReturn None ], deferredData
                | Return(Some expr) ->
                    if returnType = Ty.Void then
                        abort "E113" "A void function cannot return a value" statement.Span.Start

                    let managedReturn = automatic && isManaged returnType

                    let actual, value =
                        match returnType with
                        | Ty.Record _ -> expression locals expr
                        | _ when managedReturn -> managedExpression locals expr
                        | _ -> expression locals expr

                    if not (compatible returnType actual) then
                        abort "E105" ("Expected " + format returnType + ", got " + format actual) expr.Span.Start

                    let value =
                        match returnType with
                        | Ty.Record _ -> copyRecordValue locals expr returnType actual value expr.Span.Start
                        | _ when managedReturn -> value @ managedPublishCode returnType expr.Span.Start
                        | _ -> value

                    let cleanup =
                        if automatic then
                            releaseAllManaged statement.Span.Start
                        else
                            []

                    if deferScopes |> Seq.exists (fun scope -> scope.Count > 0) then
                        let resultLocal = allocateLocal (storageType returnType)

                        let _, deferredOffset, deferredCode, deferredData =
                            emitDeferredScopes locals offset data loops 0

                        locals,
                        deferredOffset,
                        code
                        @ value
                        @ [ LocalSet resultLocal ]
                        @ deferredCode
                        @ cleanup
                        @ [ LocalGet resultLocal; FunctionReturn(Some(storageType returnType)) ],
                        deferredData
                    else
                        locals, offset, code @ value @ cleanup @ [ FunctionReturn(Some(storageType returnType)) ], data
                | ExpressionStatement({ Kind = Call _ } as expr) ->
                    if owner.IsNone && isIgnoredPureBuiltin expr then
                        abort
                            "E251"
                            "Result of a pure built-in function must be used or explicitly assigned"
                            expr.Span.Start

                    let actual, value =
                        if automatic then
                            managedExpression locals expr
                        else
                            expression locals expr

                    if
                        (match actual with
                         | Ty.Result _ -> true
                         | _ -> false)
                    then
                        abort "E225" "Unused result value; inspect it or explicitly assign it to '_'" expr.Span.Start

                    if automatic && isManaged actual then
                        let temp = allocateLocal (storageType actual)

                        locals,
                        offset,
                        code
                        @ value
                        @ [ LocalSet temp; LocalGet temp ]
                        @ managedReleaseCode actual expr.Span.Start,
                        data
                    else
                        locals,
                        offset,
                        code
                        @ value
                        @ (if actual = Ty.Void then
                               []
                           else
                               [ Drop(storageType actual) ]),
                        data
                | If(condition, yes, no) ->
                    let t, conditionCode =
                        withExpressionBlockDepth 2 (fun () -> expression locals condition)

                    if t <> Ty.Bool then
                        abort "E105" "if condition must be bool" condition.Span.Start

                    let constantCondition = tryConstEval condition
                    let nestedLoops = shiftLoops loops
                    let branchBlockDepth = if constantCondition.IsSome then 0 else 1

                    let yesLoops =
                        match constantCondition with
                        | Some(CVBool true) -> loops
                        | _ -> nestedLoops

                    let noLoops =
                        match constantCondition with
                        | Some(CVBool false) -> loops
                        | _ -> nestedLoops

                    let savedOptionNames = optionSafeNames |> Seq.toArray
                    let savedDivisorNames = divisorSafeNames |> Seq.toArray
                    let savedTableBounds = safeTableBounds |> Seq.toArray
                    let savedSliceBounds = safeSliceBounds |> Seq.toArray

                    let writesTableIndex indexName =
                        yes |> List.exists (statementWritesName indexName)

                    let noWritesTableIndex indexName =
                        no |> List.exists (statementWritesName indexName)

                    let restoreGuardNames () =
                        optionSafeNames.Clear()
                        optionSafeNames.UnionWith(savedOptionNames)
                        divisorSafeNames.Clear()
                        divisorSafeNames.UnionWith(savedDivisorNames)
                        safeTableBounds.Clear()
                        safeSliceBounds.Clear()

                        safeTableBounds.UnionWith(
                            savedTableBounds
                            |> Array.filter (fun (_, indexName) ->
                                not (writesTableIndex indexName || noWritesTableIndex indexName))
                        )

                        safeSliceBounds.UnionWith(
                            savedSliceBounds
                            |> Array.filter (fun (_, indexName) ->
                                not (writesTableIndex indexName || noWritesTableIndex indexName))
                        )

                    let addPositiveGuards () =
                        match condition.Kind with
                        | Binary("!=", { Kind = Name divisor }, { Kind = Integer 0 })
                        | Binary("!=", { Kind = Integer 0 }, { Kind = Name divisor }) ->
                            divisorSafeNames.Add divisor |> ignore
                        | ColonCall({ Kind = Name optionName }, methodName, []) when
                            ignoreCaseEquals methodName "IsSome"
                            || ignoreCaseEquals methodName "IsOk"
                            || ignoreCaseEquals methodName "IsErr"
                            ->
                            optionSafeNames.Add optionName |> ignore
                        | _ -> ()

                    addPositiveGuards ()

                    provenTableBounds locals condition
                    |> List.iter (fun (tableIndex, indexName) ->
                        safeTableBounds.Add((tableIndex, indexName)) |> ignore)

                    provenSliceBounds locals condition
                    |> List.iter (fun (sliceIndex, indexName) ->
                        safeSliceBounds.Add((sliceIndex, indexName)) |> ignore)

                    let yesResult =
                        try
                            withExpressionBlockDepth branchBlockDepth (fun () -> block locals offset data yesLoops yes)
                        finally
                            restoreGuardNames ()

                    let _, nextOffset, yesCode, yesData = yesResult

                    let _, finalOffset, noCode, finalData =
                        withExpressionBlockDepth branchBlockDepth (fun () ->
                            block locals nextOffset yesData noLoops no)

                    let branchCode =
                        match constantCondition with
                        | Some(CVBool true) -> yesCode @ markersOf noCode
                        | Some(CVBool false) -> noCode @ markersOf yesCode
                        | _ -> conditionCode @ [ IfBlock(yesCode, noCode) ]

                    locals, finalOffset, code @ branchCode, finalData
                | Switch(discriminant, cases, defaultBody) ->
                    let discType, discTemp, discCode, matchCodes, exhaustive, variantTagLocal =
                        switchPrep
                            locals
                            discriminant
                            (cases |> List.map (fun case -> case.Values))
                            defaultBody.IsSome
                            statement.Span.Start

                    let omitLastMatch = exhaustive && defaultBody.IsNone && not cases.IsEmpty

                    if automatic && isManaged discType then
                        addManagedLocal discTemp discType

                    let narrowVariantLocals (case: SwitchCase<Statement list>) =
                        match discType, discriminant.Kind, case.Values with
                        | Ty.Record layout, Name variable, [ { Kind = PipeVariant caseName } ] when
                            VariantEncoding.isLayoutName layout
                            ->
                            match Map.tryFind variable locals with
                            | Some(local, originalType) when originalType = discType ->
                                match VariantEncoding.layoutVariant layout with
                                | Some variantName ->
                                    Map.add
                                        variable
                                        (local, Ty.Record(VariantEncoding.caseRecordName variantName caseName))
                                        locals
                                | None -> locals
                            | _ -> locals
                        | _ -> locals

                    let rec chain loops offset data depth arms =
                        let inner = shiftLoops loops

                        match arms with
                        | [] ->
                            match defaultBody with
                            | Some body ->
                                let _, o, c, d =
                                    withExpressionBlockDepth depth (fun () -> block locals offset data inner body)

                                o, c, d
                            | None -> offset, [], data
                        | [ _, case, body ] when omitLastMatch ->
                            let _, bodyOffset, bodyCode, bodyData =
                                withExpressionBlockDepth depth (fun () ->
                                    block (narrowVariantLocals case) offset data loops body)

                            bodyOffset, bodyCode, bodyData
                        | (matchCode, case, body) :: rest ->
                            let _, yesOffset, yesCode, yesData =
                                withExpressionBlockDepth (depth + 1) (fun () ->
                                    block (narrowVariantLocals case) offset data inner body)

                            let noOffset, noCode, noData = chain inner yesOffset yesData (depth + 1) rest
                            noOffset, matchCode @ [ IfBlock(yesCode, noCode) ], noData

                    let arms =
                        List.zip matchCodes cases
                        |> List.map (fun (matchCode, case) -> matchCode, case, case.Arm)

                    let finalOffset, chainCode, finalData = chain loops offset data 0 arms

                    let tagInitialization =
                        match variantTagLocal with
                        | Some tagLocal -> [ LocalGet discTemp; LoadNonNull(ValType.I32, 0); LocalSet tagLocal ]
                        | None -> []

                    locals,
                    finalOffset,
                    code @ discCode @ [ LocalSet discTemp ] @ tagInitialization @ chainCode,
                    finalData
                | For(initial, condition, increment, body) ->
                    (match initial.Kind with
                     | Variable(_, counterType, _)
                     | StatementKind.Constant(_, counterType, _) ->
                         if owner.IsNone && primitive initial.Span.Start counterType = Ty.Float then
                             abort "E118" "A for-loop counter must be int, not float" initial.Span.Start
                     | _ -> ())

                    validateLoopAllocation body

                    let syntheticForInLoop =
                        match initial.Kind with
                        | Variable(name, _, _)
                        | StatementKind.Constant(name, _, _) ->
                            name.StartsWith("__ys_forin_index_", System.StringComparison.Ordinal)
                        | _ -> false

                    if not syntheticForInLoop then
                        validateLoopRecordCopy body

                    let label = pendingLoopLabel.Value
                    pendingLoopLabel.Value <- None

                    if
                        match label with
                        | Some name -> loops |> List.exists (fun target -> target.Label = Some name)
                        | None -> false
                    then
                        abort "E112" "Duplicate loop label in the same scope" statement.Span.Start

                    if automatic then
                        pushManagedScope ()

                    let loopLocals, initialOffset, initialCode, initialData =
                        statementCompile (locals, offset, data) loops initial

                    let t, conditionCode =
                        withExpressionBlockDepth 2 (fun () -> expression loopLocals condition)

                    if t <> Ty.Bool then
                        abort "E105" "for condition must be bool" condition.Span.Start

                    let cleanupDepth = managedScopes.Count

                    let forTarget =
                        { Label = label
                          BreakDepth = 2
                          ContinueDepth = Some 0
                          CleanupDepth = cleanupDepth
                          DeferDepth = deferScopes.Count
                          BlockResult = None }

                    let savedSafeSliceBounds = safeSliceBounds |> Seq.toArray
                    let savedSafeTableBounds = safeTableBounds |> Seq.toArray

                    let bodyWritesTableIndex indexName =
                        body |> List.exists (statementWritesName indexName)

                    let provenBoundsTarget =
                        match initial.Kind, increment.Kind with
                        | Variable(counter, _, Some startValue),
                          CompoundAssignment({ Kind = Name incrementCounter }, "+", { Kind = Integer 1 }) when
                            counter = incrementCounter
                            && not (constNames.Contains counter)
                            && not (body |> List.exists (statementWritesName counter))
                            ->
                            let startIsNonNegative =
                                match ForgeRanges.constantInt startValue with
                                | Some start -> start >= 0L && start <= int64 System.Int32.MaxValue
                                | None -> false

                            let counterIsInt =
                                match Map.tryFind counter loopLocals with
                                | Some(_, Ty.Int) -> true
                                | _ -> false

                            if startIsNonNegative && counterIsInt then
                                ForgeRanges.tableUpperBounds condition
                                |> List.filter (fun (indexName, _) -> indexName = counter)
                                |> List.tryPick (fun (_, tableName) ->
                                    match Map.tryFind tableName loopLocals with
                                    | Some((sliceLocal: WasmLocal), _) when
                                        scalarizedSlices.ContainsKey sliceLocal.Index
                                        ->
                                        Some(true, sliceLocal.Index, counter)
                                    | Some((tableLocal: WasmLocal), Ty.Table _) ->
                                        Some(false, tableLocal.Index, counter)
                                    | _ -> None)
                            else
                                None
                        | _ -> None

                    provenBoundsTarget
                    |> Option.iter (fun (isSlice, localIndex, counter) ->
                        if isSlice then
                            safeSliceBounds.Add((localIndex, counter)) |> ignore
                        else
                            safeTableBounds.Add((localIndex, counter)) |> ignore)

                    let _, bodyOffset, bodyCode, bodyData =
                        try
                            withExpressionBlockDepth 3 (fun () ->
                                block loopLocals initialOffset initialData (forTarget :: shiftLoopsBy 3 loops) body)
                        finally
                            safeSliceBounds.Clear()
                            safeSliceBounds.UnionWith(savedSafeSliceBounds)
                            safeTableBounds.Clear()

                            safeTableBounds.UnionWith(
                                savedSafeTableBounds
                                |> Array.filter (fun (_, indexName) -> not (bodyWritesTableIndex indexName))
                            )

                    let uncheckedIncrement =
                        match increment.Kind with
                        | CompoundAssignment({ Kind = Name incName }, "+", { Kind = Integer 1 }) when
                            not (constNames.Contains incName)
                            && not (body |> List.exists (statementWritesName incName))
                            ->
                            let hasStrictUpperBound =
                                match condition.Kind with
                                | Binary("<", { Kind = Name counter }, _) when counter = incName -> true
                                | _ ->
                                    ForgeRanges.tableUpperBounds condition
                                    |> List.exists (fun (indexName, _) -> indexName = incName)

                            if hasStrictUpperBound then
                                match Map.tryFind incName loopLocals with
                                | Some(index, Ty.Int) -> Some index
                                | _ -> None
                            else
                                None
                        | _ -> None

                    let finalOffset, stepCode, finalData =
                        match uncheckedIncrement with
                        | Some index ->
                            bodyOffset,
                            (if emitSourcePoints then
                                 [ SourcePoint increment.Span ]
                             else
                                 [])
                            @ [ LocalGet index; i32 1; Numeric(ValType.I32, NumericOp.Add); LocalSet index ],
                            bodyData
                        | None ->
                            let _, finalOffset, stepCode, finalData =
                                withExpressionBlockDepth 2 (fun () ->
                                    statementCompile (loopLocals, bodyOffset, bodyData) loops increment)

                            finalOffset, stepCode, finalData

                    let forCleanup =
                        if automatic then
                            let scope = popManagedScope ()
                            releaseLocalsCode scope statement.Span.Start
                        else
                            []

                    locals,
                    finalOffset,
                    code
                    @ initialCode
                    @ [ ForBlock(conditionCode, bodyCode, stepCode) ]
                    @ forCleanup,
                    finalData
                | ForRange(name, startValue, finishValue, inclusive, body) ->
                    if Map.containsKey name locals then
                        abort "E220" ("Variable '" + name + "' shadows an outer declaration") statement.Span.Start

                    validateLoopAllocation body
                    validateLoopRecordCopy body

                    let label = pendingLoopLabel.Value
                    pendingLoopLabel.Value <- None

                    if
                        match label with
                        | Some labelName -> loops |> List.exists (fun target -> target.Label = Some labelName)
                        | None -> false
                    then
                        abort "E112" "Duplicate loop label in the same scope" statement.Span.Start

                    let startType, startCode = expression locals startValue
                    let finishType, finishCode = expression locals finishValue

                    let isIntegerRangeType (ty: Ty) =
                        match ty with
                        | Ty.Int
                        | Ty.Unit(_, Ty.Int, _) -> true
                        | _ -> false

                    if
                        not (
                            isIntegerRangeType startType
                            && isIntegerRangeType finishType
                            && compatible startType finishType
                        )
                    then
                        abort
                            "E105"
                            ("Range bounds must have the same int-compatible type, got "
                             + format startType
                             + " and "
                             + format finishType)
                            statement.Span.Start

                    let counterLocal = allocateLocal ValType.I32
                    let endLocal = allocateLocal ValType.I32

                    addDebugVariable name "loop" counterLocal.Index startType statement.Span

                    let conditionCode =
                        [ LocalGet counterLocal
                          LocalGet endLocal
                          Numeric(
                              ValType.I32,
                              (if inclusive then
                                   NumericOp.LessOrEqual
                               else
                                   NumericOp.LessThan)
                          ) ]

                    let stepCode =
                        if inclusive then
                            [ LocalGet counterLocal
                              LocalGet endLocal
                              Numeric(ValType.I32, NumericOp.Equal)
                              IfBlock(
                                  [ LoopBreak 2 ],
                                  [ LocalGet counterLocal
                                    i32 1
                                    Numeric(ValType.I32, NumericOp.Add)
                                    LocalSet counterLocal ]
                              ) ]
                        else
                            [ LocalGet counterLocal
                              i32 1
                              Numeric(ValType.I32, NumericOp.Add)
                              LocalSet counterLocal ]

                    let cleanupDepth = managedScopes.Count

                    let rangeTarget =
                        { Label = label
                          BreakDepth = 2
                          ContinueDepth = Some 0
                          CleanupDepth = cleanupDepth
                          DeferDepth = deferScopes.Count
                          BlockResult = None }

                    let loopLocals = Map.add name (counterLocal, startType) locals
                    let savedConstCount = constNames.Count
                    constNames.Add name

                    let bodyCode, bodyOffset, bodyData =
                        try
                            let _, bodyOffset, bodyCode, bodyData =
                                withExpressionBlockDepth 3 (fun () ->
                                    block loopLocals offset data (rangeTarget :: shiftLoopsBy 3 loops) body)

                            bodyCode, bodyOffset, bodyData
                        finally
                            constNames.RemoveRange(savedConstCount, constNames.Count - savedConstCount)

                    locals,
                    bodyOffset,
                    code
                    @ startCode
                    @ [ LocalSet counterLocal ]
                    @ finishCode
                    @ [ LocalSet endLocal; ForBlock(conditionCode, bodyCode, stepCode) ],
                    bodyData
                | ForIn(itemName, itemType, collection, body) ->
                    validateLoopAllocation body

                    validateLoopRecordCopy body

                    let sp = statement.Span
                    let expr (kind: ExprKind) : Expr = { Kind = kind; Span = sp }
                    let stmt (kind: StatementKind) : Statement = { Kind = kind; Span = sp }

                    let tableName =
                        "__ys_forin_table_" + string sp.Start.Line + "_" + string sp.Start.Column

                    let indexName =
                        "__ys_forin_index_" + string sp.Start.Line + "_" + string sp.Start.Column

                    let tableRef = expr (Name tableName)

                    let tableDeclaration =
                        stmt (StatementKind.Constant(tableName, TableType itemType, collection))

                    let loop =
                        stmt (
                            StatementKind.For(
                                stmt (StatementKind.Variable(indexName, NamedType [ "int" ], Some(expr (Integer 0)))),
                                expr (Binary("<", expr (Name indexName), expr (Member(tableRef, "Length")))),
                                stmt (StatementKind.CompoundAssignment(expr (Name indexName), "+", expr (Integer 1))),
                                stmt (
                                    StatementKind.Constant(
                                        itemName,
                                        itemType,
                                        expr (ColonCall(tableRef, "Get", [ expr (Name indexName) ]))
                                    )
                                )
                                :: body
                            )
                        )

                    let synthetic: Statement =
                        { Kind = StatementKind.If(expr (Boolean true), [ tableDeclaration; loop ], [])
                          Span = statement.Span }

                    let synLocals, synOffset, synCode, synData =
                        statementCompile (locals, offset, data) loops synthetic

                    synLocals, synOffset, code @ synCode, synData
                | DaoWrapped(tableName, operation, inner) ->
                    let rawLocals, rawOffset, rawCode, rawData =
                        statementCore (locals, offset, [], data) loops inner

                    let _, wrapped =
                        weaveDao locals statement.Span.Start tableName operation Ty.Void rawCode None

                    rawLocals, rawOffset, code @ wrapped, rawData
                | While(condition, body) ->
                    let label = pendingLoopLabel.Value
                    pendingLoopLabel.Value <- None

                    if
                        match label with
                        | Some name -> loops |> List.exists (fun target -> target.Label = Some name)
                        | None -> false
                    then
                        abort "E112" "Duplicate loop label in the same scope" statement.Span.Start

                    let t, conditionCode = expression locals condition

                    if t <> Ty.Bool then
                        abort "E105" "while condition must be bool" condition.Span.Start

                    validateLoopAllocation body

                    validateLoopRecordCopy body

                    if
                        tryConstEval condition = Some(CVBool true)
                        && owner.IsNone
                        && main.Name <> "main"
                        && not (loopBreaksOut body || daoContainsReturn body)
                    then
                        abort
                            "E252"
                            "while (true) in a non-main function must contain a break or return"
                            statement.Span.Start

                    let cleanupDepth = managedScopes.Count

                    let whileTarget =
                        { Label = label
                          BreakDepth = 1
                          ContinueDepth = Some 0
                          CleanupDepth = cleanupDepth
                          DeferDepth = deferScopes.Count
                          BlockResult = None }

                    let savedTableBounds = safeTableBounds |> Seq.toArray

                    let bodyWritesTableIndex indexName =
                        body |> List.exists (statementWritesName indexName)

                    provenTableBounds locals condition
                    |> List.iter (fun (tableIndex, indexName) ->
                        safeTableBounds.Add((tableIndex, indexName)) |> ignore)

                    let _, nextOffset, bodyCode, nextData =
                        try
                            withExpressionBlockDepth 2 (fun () ->
                                block locals offset data (whileTarget :: shiftLoopsBy 2 loops) body)
                        finally
                            safeTableBounds.Clear()

                            safeTableBounds.UnionWith(
                                savedTableBounds
                                |> Array.filter (fun (_, indexName) -> not (bodyWritesTableIndex indexName))
                            )

                    match tryConstEval condition with
                    | Some(CVBool false) -> locals, nextOffset, code @ markersOf bodyCode, nextData
                    | _ -> locals, nextOffset, code @ [ WhileBlock(conditionCode, bodyCode) ], nextData
                | Break ->
                    match findLoopTarget None loops with
                    | None -> abort "E208" "break is only valid inside a loop" statement.Span.Start
                    | Some target when target.BlockResult.IsSome ->
                        abort "E105" "A value block must be exited with 'break #label value'" statement.Span.Start
                    | Some target ->
                        let _, deferredOffset, deferredCode, deferredData =
                            emitDeferredScopes locals offset data loops target.DeferDepth

                        let cleanup =
                            if automatic then
                                releaseScopesFrom target.CleanupDepth statement.Span.Start
                            else
                                []

                        locals,
                        deferredOffset,
                        code @ deferredCode @ cleanup @ [ LoopBreak target.BreakDepth ],
                        deferredData
                | Continue ->
                    match findLoopTarget None loops with
                    | None -> abort "E208" "continue is only valid inside a loop" statement.Span.Start
                    | Some target when target.ContinueDepth.IsNone ->
                        abort "E208" "continue is not valid in a value block" statement.Span.Start
                    | Some target ->
                        let _, deferredOffset, deferredCode, deferredData =
                            emitDeferredScopes locals offset data loops target.DeferDepth

                        let cleanup =
                            if automatic then
                                releaseScopesFrom target.CleanupDepth statement.Span.Start
                            else
                                []

                        locals,
                        deferredOffset,
                        code @ deferredCode @ cleanup @ [ LoopContinue target.ContinueDepth.Value ],
                        deferredData
                | BreakLabel(label, value) ->
                    match findLoopTarget (Some label) loops with
                    | None -> abort "E208" ("Unknown break label #" + label) statement.Span.Start
                    | Some target ->
                        let cleanup =
                            if automatic then
                                releaseScopesFrom target.CleanupDepth statement.Span.Start
                            else
                                []

                        match target.BlockResult, value with
                        | Some(resultLocal, flagLocal, resultTypeCell), Some valueExpr ->
                            let actual, valueCode = expression locals valueExpr

                            if actual = Ty.Void then
                                abort
                                    "E105"
                                    ("Value block break requires a non-void value, got " + format actual)
                                    valueExpr.Span.Start

                            let resultType =
                                match resultTypeCell.Value with
                                | Some expected ->
                                    if not (compatible expected actual) then
                                        abort
                                            "E105"
                                            ("Value block break must return "
                                             + format expected
                                             + ", got "
                                             + format actual)
                                            valueExpr.Span.Start

                                    expected
                                | None ->
                                    resultTypeCell.Value <- Some actual
                                    resultLocal.Type <- storageType actual
                                    actual

                            let ownedValueCode =
                                match resultType with
                                | Ty.Record _ ->
                                    copyRecordValue locals valueExpr resultType actual valueCode valueExpr.Span.Start
                                | _ when automatic && isManaged resultType ->
                                    managedValueCode locals valueExpr resultType valueCode
                                | _ -> valueCode

                            let _, deferredOffset, deferredCode, deferredData =
                                emitDeferredScopes locals offset data loops target.DeferDepth

                            locals,
                            deferredOffset,
                            code
                            @ ownedValueCode
                            @ [ LocalSet resultLocal; i32 0; LocalSet flagLocal ]
                            @ deferredCode
                            @ cleanup
                            @ [ LoopBreak target.BreakDepth ],
                            deferredData
                        | Some _, None ->
                            abort
                                "E105"
                                ("A break out of value block #" + label + " requires a value")
                                statement.Span.Start
                        | None, Some _ ->
                            abort
                                "E105"
                                "A value may only be supplied when breaking out of a value block"
                                statement.Span.Start
                        | None, None ->
                            let _, deferredOffset, deferredCode, deferredData =
                                emitDeferredScopes locals offset data loops target.DeferDepth

                            locals,
                            deferredOffset,
                            code @ deferredCode @ cleanup @ [ LoopBreak target.BreakDepth ],
                            deferredData
                | ContinueLabel label ->
                    match findLoopTarget (Some label) loops with
                    | None -> abort "E208" ("Unknown continue label #" + label) statement.Span.Start
                    | Some target when target.ContinueDepth.IsNone ->
                        abort "E208" "continue is not valid in a value block" statement.Span.Start
                    | Some target ->
                        let _, deferredOffset, deferredCode, deferredData =
                            emitDeferredScopes locals offset data loops target.DeferDepth

                        let cleanup =
                            if automatic then
                                releaseScopesFrom target.CleanupDepth statement.Span.Start
                            else
                                []

                        locals,
                        deferredOffset,
                        code @ deferredCode @ cleanup @ [ LoopContinue target.ContinueDepth.Value ],
                        deferredData
                | Labeled(label, inner) ->
                    let savedLabel = pendingLoopLabel.Value
                    pendingLoopLabel.Value <- Some label
                    let result = statementCore (locals, offset, code, data) loops inner
                    pendingLoopLabel.Value <- savedLabel
                    result
                | Variable(n, typeRef, initial) ->
                    if containsCyrillic n then
                        abort
                            "E213"
                            ("Cyrillic characters are not allowed in variable names: " + n)
                            statement.Span.Start

                    let t = primitive statement.Span.Start typeRef

                    if t = Ty.Void then
                        abort "E104" "A variable cannot have type void" statement.Span.Start

                    if Map.containsKey n locals then
                        abort "E220" ("Variable '" + n + "' shadows an outer declaration") statement.Span.Start

                    let actual, rawValue =
                        match initial with
                        | Some e when
                            (match t with
                             | Ty.Record _ -> true
                             | _ -> false)
                            ->
                            expression locals e
                        | Some e when automatic && isManaged t -> managedExpression locals e
                        | Some e -> expression locals e
                        | None -> abort "E219" "Variable must be initialized" statement.Span.Start

                    if not (compatible t actual) then
                        abort "E105" ("Expected " + format t + ", got " + format actual) statement.Span.Start

                    let value =
                        match t, initial with
                        | Ty.Record _, Some e -> copyRecordValue locals e t actual rawValue e.Span.Start
                        | _ -> rawValue

                    let index = allocateLocal (storageType t)

                    if not (n.StartsWith("__ys_", System.StringComparison.Ordinal)) then
                        addDebugVariable n "variable" index.Index t statement.Span

                    if automatic && isManaged t then
                        addManagedLocal index t

                    knownConsts.Value <- Map.remove n knownConsts.Value
                    Map.add n (index, t) locals, offset, code @ value @ [ LocalSet index ], data
                | StatementKind.Constant(n, typeRef, initial) ->
                    if containsCyrillic n then
                        abort
                            "E213"
                            ("Cyrillic characters are not allowed in constant names: " + n)
                            statement.Span.Start

                    let t = primitive statement.Span.Start typeRef

                    if t = Ty.Void then
                        abort "E104" "A constant cannot have type void" statement.Span.Start

                    if Map.containsKey n locals then
                        abort "E220" ("Variable '" + n + "' shadows an outer declaration") statement.Span.Start

                    let scalarizedCandidate =
                        if scalarCandidateNames.Contains n then
                            tryScalarizeResultConstant locals n t initial
                        elif sliceCandidateNames.Contains n then
                            match t, initial.Kind with
                            | Ty.Slice declaredElement, RangeSlice(receiver, startIndex, endIndex, inclusive) ->
                                let sourceType, sourceRawCode = expression locals receiver

                                let element =
                                    match sourceType with
                                    | Ty.Table sourceElement ->
                                        if
                                            sourceElement <> Ty.Unknown
                                            && not (compatible declaredElement sourceElement)
                                        then
                                            abort
                                                "E105"
                                                ("Expected table<"
                                                 + format declaredElement
                                                 + ">, got "
                                                 + format sourceType)
                                                initial.Span.Start

                                        sourceElement
                                    | _ ->
                                        abort
                                            "E105"
                                            ("A slice requires a table, got " + format sourceType)
                                            initial.Span.Start

                                let element = if element = Ty.Unknown then declaredElement else element

                                let sourceLocal = allocateLocal ValType.I32
                                let dataLocal = allocateLocal ValType.I32
                                let lengthLocal = allocateLocal ValType.I32
                                let generationLocal = allocateLocal ValType.I32
                                let startLocal = allocateLocal ValType.I32
                                let endLocal = allocateLocal ValType.I32
                                let sourceLengthLocal = allocateLocal ValType.I32

                                let startCode =
                                    match startIndex with
                                    | Some startArg ->
                                        let startType, code = expression locals startArg

                                        if startType <> Ty.Int then
                                            abort "E105" "Slice bounds must be int" initial.Span.Start

                                        code
                                    | None -> [ i32 0 ]

                                let endCode =
                                    match endIndex with
                                    | Some endArg ->
                                        let endType, code = expression locals endArg

                                        if endType <> Ty.Int then
                                            abort "E105" "Slice bounds must be int" initial.Span.Start

                                        if inclusive then
                                            let constantEnd =
                                                match tryConstEval endArg with
                                                | Some(CVInt value) when value < System.Int32.MaxValue -> Some value
                                                | _ -> None

                                            match constantEnd with
                                            | Some value -> [ i32 value; i32 1; Numeric(ValType.I32, NumericOp.Add) ]
                                            | None ->
                                                code
                                                @ [ LocalSet endLocal
                                                    LocalGet endLocal
                                                    i32 System.Int32.MaxValue
                                                    Numeric(ValType.I32, NumericOp.Equal)
                                                    IfBlock([ Unreachable ], [])
                                                    LocalGet endLocal
                                                    i32 1
                                                    Numeric(ValType.I32, NumericOp.Add) ]
                                        else
                                            code
                                    | None -> [ LocalGet sourceLengthLocal ]

                                let sourceCode =
                                    if automatic then
                                        managedValueCode locals receiver sourceType sourceRawCode
                                    else
                                        sourceRawCode

                                if automatic then
                                    addManagedLocal sourceLocal sourceType

                                let elementSize =
                                    match element with
                                    | Ty.Record rname -> 4 * (recordFields rname initial.Span.Start).Length
                                    | _ -> 4

                                let stableSource =
                                    match receiver.Kind with
                                    | Table _ -> true
                                    | Name sourceName -> stableTableNames.Contains sourceName
                                    | _ -> false

                                scalarizedSlices.[sourceLocal.Index] <-
                                    { SourceLocal = sourceLocal
                                      DataLocal = dataLocal
                                      LengthLocal = lengthLocal
                                      GenerationLocal = generationLocal
                                      ElementType = element
                                      CheckGeneration = not stableSource }

                                let valueCode =
                                    sourceCode
                                    @ [ LocalSet sourceLocal
                                        LocalGet sourceLocal
                                        Load(ValType.I32, 0)
                                        LocalSet sourceLengthLocal ]
                                    @ startCode
                                    @ [ LocalSet startLocal ]
                                    @ endCode
                                    @ [ LocalSet endLocal
                                        LocalGet startLocal
                                        LocalGet endLocal
                                        Numeric(ValType.I32, NumericOp.UnsignedGreaterThan)
                                        IfBlock([ Unreachable ], [])
                                        LocalGet endLocal
                                        LocalGet sourceLengthLocal
                                        Numeric(ValType.I32, NumericOp.UnsignedGreaterThan)
                                        IfBlock([ Unreachable ], [])
                                        LocalGet endLocal
                                        LocalGet startLocal
                                        Numeric(ValType.I32, NumericOp.Subtract)
                                        LocalSet lengthLocal
                                        LocalGet sourceLocal
                                        Load(ValType.I32, 8)
                                        LocalGet startLocal
                                        i32 elementSize
                                        Numeric(ValType.I32, NumericOp.Multiply)
                                        Numeric(ValType.I32, NumericOp.Add)
                                        LocalSet dataLocal
                                        LocalGet sourceLocal
                                        Load(ValType.I32, 12)
                                        LocalSet generationLocal ]

                                Some(Map.add n (sourceLocal, t) locals, valueCode)
                            | _ -> None
                        else
                            None

                    let scalarized =
                        match scalarizedCandidate with
                        | Some _ -> scalarizedCandidate
                        | None when recordCandidateNames.Contains n -> tryScalarizeRecordConstant locals n t initial
                        | None -> None

                    match scalarized with
                    | Some(nextLocals, valueCode) ->
                        if not (n.StartsWith("__ys_", System.StringComparison.Ordinal)) then
                            let local, _ = Map.find n nextLocals
                            addDebugVariable n "constant" local.Index t statement.Span

                        constNames.Add n
                        knownConsts.Value <- Map.remove n knownConsts.Value
                        nextLocals, offset, code @ valueCode, data
                    | None ->
                        match tryConstEval initial with
                        | Some cv ->
                            if not (compatible t (constValueType cv)) then
                                abort
                                    "E105"
                                    ("Expected " + format t + ", got " + format (constValueType cv))
                                    statement.Span.Start

                            constNames.Add n
                            knownConsts.Value <- Map.add n cv knownConsts.Value

                            if not (n.StartsWith("__ys_", System.StringComparison.Ordinal)) then
                                addDebugVariable n "constant" -1 t statement.Span

                            locals, offset, code, data
                        | None ->
                            let viewValue =
                                if true then
                                    match initial.Kind with
                                    | ColonCall({ Kind = Name tableName }, methodName, [ indexExpr ]) when
                                        ignoreCaseEquals methodName "GetView"
                                        ->
                                        match t, Map.tryFind tableName locals with
                                        | Ty.Record declaredName, Some(_, Ty.Table(Ty.Record rname)) when
                                            declaredName = rname
                                            ->
                                            let tableVar, _ = Map.find tableName locals
                                            let indexType, indexCode = expression locals indexExpr

                                            if indexType <> Ty.Int then
                                                abort "E105" "Use table:GetView(int)" initial.Span.Start

                                            let tableLocal = allocateLocal ValType.I32
                                            let indexLocal = allocateLocal ValType.I32
                                            let addrLocal = allocateLocal ValType.I32
                                            let lenLocal = allocateLocal ValType.I32
                                            let elementSize = 4 * (recordFields rname initial.Span.Start).Length

                                            let boundsAndAddress =
                                                [ LocalGet tableLocal; Load(ValType.I32, 0); LocalSet lenLocal ]
                                                @ [ LocalGet indexLocal
                                                    LocalGet lenLocal
                                                    Numeric(ValType.I32, NumericOp.GreaterOrEqual) ]
                                                @ [ IfBlock([ Unreachable ], []) ]
                                                @ [ LocalGet indexLocal
                                                    i32 0
                                                    Numeric(ValType.I32, NumericOp.LessThan) ]
                                                @ [ IfBlock([ Unreachable ], []) ]
                                                @ [ LocalGet tableLocal
                                                    Load(ValType.I32, 8)
                                                    LocalGet indexLocal
                                                    i32 elementSize
                                                    Numeric(ValType.I32, NumericOp.Multiply)
                                                    Numeric(ValType.I32, NumericOp.Add)
                                                    LocalSet addrLocal ]

                                            Some(
                                                Ty.Record rname,
                                                [ LocalGet tableVar ]
                                                @ [ LocalSet tableLocal ]
                                                @ indexCode
                                                @ [ LocalSet indexLocal ]
                                                @ boundsAndAddress
                                                @ [ LocalGet addrLocal ]
                                            )
                                        | _ -> None
                                    | _ -> None
                                else
                                    None

                            let actual, value =
                                match viewValue with
                                | Some(actual, value) -> actual, value
                                | None ->
                                    match t with
                                    | Ty.Record _ -> expression locals initial
                                    | _ ->
                                        if automatic && isManaged t then
                                            managedExpression locals initial
                                        else
                                            expression locals initial

                            if not (compatible t actual) then
                                abort "E105" ("Expected " + format t + ", got " + format actual) statement.Span.Start

                            let value =
                                match viewValue, t with
                                | Some _, _ -> value
                                | None, Ty.Record _ -> copyRecordValue locals initial t actual value initial.Span.Start
                                | None, _ -> value

                            let index = allocateLocal (storageType t)

                            let knownNonNullRecord =
                                (match t with
                                 | Ty.Record _ -> true
                                 | _ -> false)
                                && (viewValue.IsSome
                                    || match initial.Kind with
                                       | RecordLiteral _ -> true
                                       | ColonCall({ Kind = Name tableName }, methodName, [ _ ]) when
                                           ignoreCaseEquals methodName "Get" || ignoreCaseEquals methodName "GetView"
                                           ->
                                           match Map.tryFind tableName locals with
                                           | Some(_, Ty.Table(Ty.Record _)) -> true
                                           | _ -> false
                                       | _ -> false)

                            if
                                knownNonNullRecord
                                || (match t with
                                    | Ty.Table _ -> true
                                    | _ -> false)
                            then
                                nonNullLocals.Add index.Index |> ignore

                            if automatic && isManaged t && viewValue.IsNone then
                                addManagedLocal index t

                            constNames.Add n
                            knownConsts.Value <- Map.remove n knownConsts.Value

                            if not (n.StartsWith("__ys_", System.StringComparison.Ordinal)) then
                                addDebugVariable n "constant" index.Index t statement.Span

                            Map.add n (index, t) locals, offset, code @ value @ [ LocalSet index ], data
                | CompoundAssignment({ Kind = Name n }, "+", rhs) when
                    (match Map.tryFind n locals with
                     | Some(_, Ty.String) -> true
                     | _ -> false)
                    ->
                    if constNames.Contains n then
                        abort "E218" ("Cannot assign to const '" + n + "'") statement.Span.Start

                    let index, _ = Map.find n locals

                    let appendCall = stringAppendCall statement.Span.Start

                    let _, rhsCode, rhsCleanup = managedArgument locals rhs Ty.String
                    let newTemp = allocateLocal ValType.I32

                    let releaseOld =
                        if automatic then
                            [ LocalGet index ] @ managedReleaseCode Ty.String statement.Span.Start
                        else
                            []

                    locals,
                    offset,
                    code
                    @ [ LocalGet index ]
                    @ rhsCode
                    @ [ HostFunctionCall appendCall; LocalSet newTemp ]
                    @ releaseOld
                    @ [ LocalGet newTemp; LocalSet index ]
                    @ rhsCleanup,
                    data
                | CompoundAssignment({ Kind = ColonCall(receiver, methodName, [ indexArg ]) }, operator, rhs) when
                    ignoreCaseEquals methodName "Get"
                    ->
                    let receiverIsSimple =
                        match receiver.Kind with
                        | Name n when Map.containsKey n locals -> true
                        | Null -> true
                        | _ -> false

                    let receiverBorrowedChain =
                        automatic && not receiverIsSimple && canBorrowTableChain locals receiver

                    let receiverIsBorrowedRecordField =
                        recordFieldReads.Contains receiver
                        && not (ownedRecordFieldReads.Contains receiver)

                    let tableType, tableCode =
                        if receiverBorrowedChain then
                            suppressManagedTableGetOwnership <- true

                            try
                                expression locals receiver
                            finally
                                suppressManagedTableGetOwnership <- false
                        else
                            expression locals receiver

                    match tableType with
                    | Ty.Table element when element <> Ty.Unknown ->
                        let tableLocal = allocateLocal ValType.I32
                        let indexLocal = allocateLocal ValType.I32
                        let lenLocal = allocateLocal ValType.I32
                        let addressLocal = allocateLocal ValType.I32
                        let oldLocal = allocateLocal (storageType element)
                        let newLocal = allocateLocal (storageType element)

                        let receiverNeedsOwnership =
                            automatic
                            && not receiverIsSimple
                            && not receiverBorrowedChain
                            && not receiverIsBorrowedRecordField

                        let releaseReceiver () =
                            if receiverNeedsOwnership then
                                [ LocalGet tableLocal ]
                                @ managedReleaseCode (Ty.Table element) statement.Span.Start
                            else
                                []

                        let indexType, indexCode = expression locals indexArg

                        if indexType <> Ty.Int then
                            abort "E105" "Use table:Get(int) or table:Set(int, element)" indexArg.Span.Start

                        let boundsAndAddress =
                            [ LocalGet tableLocal
                              Load(ValType.I32, 0)
                              LocalSet lenLocal
                              LocalGet indexLocal
                              LocalGet lenLocal
                              Numeric(ValType.I32, NumericOp.UnsignedGreaterOrEqual)
                              IfBlock([ Unreachable ], [])
                              LocalGet tableLocal
                              Load(ValType.I32, 8)
                              LocalGet indexLocal
                              i32 4
                              Numeric(ValType.I32, NumericOp.Multiply)
                              Numeric(ValType.I32, NumericOp.Add)
                              LocalSet addressLocal
                              LocalGet addressLocal
                              Load(storageType element, 0)
                              LocalSet oldLocal ]

                        let setup =
                            tableCode
                            @ [ LocalSet tableLocal ]
                            @ indexCode
                            @ [ LocalSet indexLocal ]
                            @ boundsAndAddress

                        let code =
                            match element, operator with
                            | Ty.Record _, _ ->
                                abort
                                    "E105"
                                    "Compound assignment is not supported for record table elements"
                                    statement.Span.Start
                            | Ty.String, "+" ->
                                let _, rhsCode, rhsCleanup = managedArgument locals rhs Ty.String
                                let newStringLocal = allocateLocal ValType.I32
                                let appendCall = stringAppendCall statement.Span.Start

                                let releaseOld =
                                    if automatic then
                                        [ LocalGet oldLocal ] @ managedReleaseCode Ty.String statement.Span.Start
                                    else
                                        []

                                setup
                                @ [ LocalGet oldLocal ]
                                @ rhsCode
                                @ [ HostFunctionCall appendCall; LocalSet newStringLocal ]
                                @ releaseOld
                                @ [ LocalGet addressLocal; LocalGet newStringLocal; Store(ValType.I32, 0) ]
                                @ rhsCleanup
                            | Ty.String, _ ->
                                abort "E105" "String compound assignment supports only +=" statement.Span.Start
                            | _ ->
                                let actualRhs, rhsCode = expression locals rhs
                                let resultType, numeric = resolveCompound statement rhs element actualRhs

                                if resultType <> element then
                                    abort
                                        "E105"
                                        ("Compound assignment changes table element type from "
                                         + format element
                                         + " to "
                                         + format resultType)
                                        statement.Span.Start

                                setup
                                @ [ LocalGet oldLocal ]
                                @ rhsCode
                                @ [ Numeric(storageType element, numeric)
                                    LocalSet newLocal
                                    LocalGet addressLocal
                                    LocalGet newLocal
                                    Store(storageType element, 0) ]

                        locals, offset, code @ releaseReceiver (), data
                    | Ty.Table _ ->
                        abort
                            "E105"
                            "Compound assignment is not supported for table elements of unknown type"
                            receiver.Span.Start
                    | _ ->
                        abort
                            "E105"
                            ("Indexed compound assignment requires a table, got " + format tableType)
                            receiver.Span.Start
                | CompoundAssignment(target, operator, rhs) ->
                    match target.Kind with
                    | Name n ->
                        if constNames.Contains n then
                            abort "E218" ("Cannot assign to const '" + n + "'") statement.Span.Start

                        if not (Map.containsKey n locals) && globalConstNames.Contains n then
                            abort "E218" ("Cannot assign to const '" + n + "'") statement.Span.Start

                        if not (Map.containsKey n locals) && Map.containsKey n stateGlobals then
                            abort
                                "E105"
                                "Module state supports only direct assignment ('name = value'), not compound assignment"
                                statement.Span.Start

                        match Map.tryFind n locals with
                        | None -> abort "E100" ("Unknown variable '" + n + "'") statement.Span.Start
                        | Some(index, t) ->
                            let actual, value = expression locals rhs
                            let _, numeric = resolveCompound statement rhs t actual

                            match numeric, rhs.Kind, t with
                            | NumericOp.CheckedAdd, Integer 1, Ty.Int ->
                                locals,
                                offset,
                                code
                                @ [ LocalGet index
                                    i32 System.Int32.MaxValue
                                    Numeric(ValType.I32, NumericOp.Equal)
                                    IfBlock([ Unreachable ], [])
                                    LocalGet index
                                    i32 1
                                    Numeric(ValType.I32, NumericOp.Add)
                                    LocalSet index ],
                                data
                            | NumericOp.CheckedSubtract, Integer 1, Ty.Int ->
                                locals,
                                offset,
                                code
                                @ [ LocalGet index
                                    i32 System.Int32.MinValue
                                    Numeric(ValType.I32, NumericOp.Equal)
                                    IfBlock([ Unreachable ], [])
                                    LocalGet index
                                    i32 1
                                    Numeric(ValType.I32, NumericOp.Subtract)
                                    LocalSet index ],
                                data
                            | _ ->
                                locals,
                                offset,
                                code
                                @ [ LocalGet index ]
                                @ value
                                @ [ Numeric(storageType t, numeric); LocalSet index ],
                                data
                    | Member(receiver, name) ->
                        let typ, receiverCode = expression locals receiver
                        let reference, native, _ = nativeInfo packages typ receiver.Span.Start

                        match
                            findSignature hostSignatures reference (native + ".get." + name),
                            findSignature hostSignatures reference (native + ".set." + name)
                        with
                        | Some(getterIndex, _, getterType), Some(setterIndex, setterParameters, _) ->
                            if setterParameters.Length < 2 then
                                abort
                                    "E105"
                                    ("Property must accept a " + format getterType + " value")
                                    receiver.Span.Start

                            let actual, value = expression locals rhs
                            let resultType, numeric = resolveCompound statement rhs getterType actual

                            if not (compatible setterParameters.[1] resultType) then
                                abort
                                    "E105"
                                    ("Property must accept a " + format resultType + " value")
                                    receiver.Span.Start

                            let selfLocal = allocateLocal ValType.I32
                            let valueLocal = allocateLocal (storageType getterType)

                            locals,
                            offset,
                            code
                            @ receiverCode
                            @ [ LocalSet selfLocal; LocalGet selfLocal; HostFunctionCall getterIndex ]
                            @ value
                            @ [ Numeric(storageType getterType, numeric)
                                LocalSet valueLocal
                                LocalGet selfLocal
                                LocalGet valueLocal
                                HostFunctionCall setterIndex ],
                            data
                        | _ -> abort "E111" ("Property is not writable: " + name) statement.Span.Start
                    | _ -> abort "E204" "Compound assignment requires a variable or property" statement.Span.Start
                | Assignment({ Kind = Member(receiver, name) }, rhs) when
                    (tryConsoleColorSetter locals receiver name |> Option.isSome)
                    ->
                    let call, expected = tryConsoleColorSetter locals receiver name |> Option.get
                    let _, value, cleanup = managedArgument locals rhs expected
                    locals, offset, code @ value @ [ HostFunctionCall call ] @ cleanup, data
                | Assignment(target, rhs) when
                    automatic
                    && (match target.Kind with
                        | Member _ -> (tryRecordTableFieldTarget locals target).IsSome
                        | _ -> false)
                    ->
                    let tableName, indexExpr, resultType, fields =
                        tryRecordTableFieldTarget locals target |> Option.get

                    let tableVar, tableType = Map.find tableName locals

                    let rname =
                        match tableType with
                        | Ty.Table(Ty.Record rname) -> rname
                        | _ -> failwith "unreachable record table target"

                    let indexType, indexCode = expression locals indexExpr

                    if indexType <> Ty.Int then
                        abort "E105" "Use table:Get(int) or table:Set(int, element)" target.Span.Start

                    let tableLocal = allocateLocal ValType.I32
                    let indexLocal = allocateLocal ValType.I32
                    let addrLocal = allocateLocal ValType.I32
                    let lenLocal = allocateLocal ValType.I32
                    let parentLocal = allocateLocal ValType.I32
                    let elementSize = 4 * (recordFields rname target.Span.Start).Length

                    let boundsAndAddress =
                        [ LocalGet tableLocal; Load(ValType.I32, 0); LocalSet lenLocal ]
                        @ [ LocalGet indexLocal
                            LocalGet lenLocal
                            Numeric(ValType.I32, NumericOp.GreaterOrEqual) ]
                        @ [ IfBlock([ Unreachable ], []) ]
                        @ [ LocalGet indexLocal; i32 0; Numeric(ValType.I32, NumericOp.LessThan) ]
                        @ [ IfBlock([ Unreachable ], []) ]
                        @ [ LocalGet tableLocal
                            Load(ValType.I32, 8)
                            LocalGet indexLocal
                            i32 elementSize
                            Numeric(ValType.I32, NumericOp.Multiply)
                            Numeric(ValType.I32, NumericOp.Add)
                            LocalSet addrLocal ]

                    let mutable setup =
                        [ LocalGet tableVar ]
                        @ [ LocalSet tableLocal ]
                        @ indexCode
                        @ [ LocalSet indexLocal ]
                        @ boundsAndAddress
                        @ [ LocalGet addrLocal; LocalSet parentLocal ]

                    for f in List.take (fields.Length - 1) fields do
                        let sub =
                            match f.Ty with
                            | Ty.Record sub -> sub
                            | _ -> failwith "unreachable intermediate record field"

                        let childLocal = allocateLocal ValType.I32
                        let cloneLocal = allocateLocal ValType.I32

                        let cowCode =
                            copyRecord sub [ LocalGet childLocal ] target.Span.Start
                            @ [ LocalSet cloneLocal
                                LocalGet parentLocal
                                LocalGet cloneLocal
                                Store(f.Storage, f.Offset)
                                LocalGet childLocal ]
                            @ managedReleaseCode (Ty.Record sub) target.Span.Start
                            @ [ LocalGet cloneLocal; LocalSet childLocal; LocalGet childLocal ]

                        setup <-
                            setup
                            @ [ LocalGet parentLocal
                                Load(f.Storage, f.Offset)
                                LocalSet childLocal
                                LocalGet childLocal
                                ManagedIsUnique ]
                            @ [ IfValue(ValType.I32, [ LocalGet childLocal ], cowCode) ]
                            @ [ LocalSet childLocal; LocalGet childLocal; LocalSet parentLocal ]

                    let finalField = List.last fields
                    let actual, value = expression locals rhs

                    if not (compatible resultType actual) then
                        abort "E105" ("Expected " + format resultType + ", got " + format actual) rhs.Span.Start

                    let store =
                        [ LocalGet parentLocal ]
                        @ value
                        @ [ Store(finalField.Storage, finalField.Offset) ]

                    locals, offset, code @ setup @ store, data
                | Assignment({ Kind = Member({ Kind = Name n }, fieldName) }, rhs) when
                    (match Map.tryFind n locals with
                     | Some((local: WasmLocal), Ty.Record _) -> scalarizedRecords.ContainsKey local.Index
                     | _ -> false)
                    ->
                    let (placeholderLocal: WasmLocal), recordType = Map.find n locals

                    match recordType with
                    | Ty.Record recordName ->
                        let field = recordField recordName fieldName rhs.Span.Start
                        let info = scalarizedRecords.[placeholderLocal.Index]

                        match Map.tryFind field.Name info.Fields with
                        | Some(fieldLocal, fieldType) ->
                            let actual, valueCode = expression locals rhs

                            if not (compatible fieldType actual) then
                                abort "E105" ("Expected " + format fieldType + ", got " + format actual) rhs.Span.Start

                            locals, offset, code @ valueCode @ [ LocalSet fieldLocal ], data
                        | None -> abort "E106" ("Unknown scalarized record field: " + fieldName) rhs.Span.Start
                    | _ -> abort "E106" ("Unknown scalarized record field: " + fieldName) rhs.Span.Start
                | Assignment({ Kind = Member(receiver, name) }, rhs) ->
                    let typ, target =
                        if automatic then
                            match receiver.Kind with
                            | Member(parentExpr, nestedName) ->
                                match parentExpr.Kind with
                                | Name parentName when Map.containsKey parentName locals ->
                                    let parentType, parentCode = expression locals parentExpr

                                    match parentType with
                                    | Ty.Record parentRecord ->
                                        let nestedField = recordField parentRecord nestedName receiver.Span.Start

                                        match nestedField.Ty with
                                        | Ty.Record nestedRecord ->
                                            let parentLocal = allocateLocal ValType.I32
                                            let receiverLocal = allocateLocal ValType.I32
                                            let cloneLocal = allocateLocal ValType.I32
                                            recordFieldReads.Add receiver |> ignore

                                            let copyCode =
                                                copyRecord nestedRecord [ LocalGet receiverLocal ] receiver.Span.Start
                                                @ [ LocalSet cloneLocal
                                                    LocalGet parentLocal
                                                    LocalGet cloneLocal
                                                    Store(nestedField.Storage, nestedField.Offset)
                                                    LocalGet receiverLocal ]
                                                @ managedReleaseCode (Ty.Record nestedRecord) receiver.Span.Start
                                                @ [ LocalGet cloneLocal
                                                    LocalSet receiverLocal
                                                    LocalGet receiverLocal ]

                                            let targetCode =
                                                parentCode
                                                @ [ LocalSet parentLocal
                                                    LocalGet parentLocal
                                                    Load(nestedField.Storage, nestedField.Offset)
                                                    LocalSet receiverLocal
                                                    LocalGet receiverLocal
                                                    ManagedIsUnique ]
                                                @ [ IfValue(ValType.I32, [ LocalGet receiverLocal ], copyCode) ]
                                                @ [ LocalSet receiverLocal; LocalGet receiverLocal ]

                                            Ty.Record nestedRecord, targetCode
                                        | _ -> expression locals receiver
                                    | _ -> expression locals receiver
                                | _ -> expression locals receiver
                            | _ -> expression locals receiver
                        else
                            expression locals receiver

                    match typ with
                    | Ty.Record rname ->
                        let f = recordField rname name receiver.Span.Start

                        let actual, rawValue =
                            match f.Ty with
                            | Ty.Record _ -> expression locals rhs
                            | _ when automatic && isManaged f.Ty -> managedExpression locals rhs
                            | _ -> expression locals rhs

                        if not (compatible f.Ty actual) then
                            abort "E105" ("Expected " + format f.Ty + ", got " + format actual) statement.Span.Start

                        let value =
                            match f.Ty with
                            | Ty.Record _ -> copyRecordValue locals rhs f.Ty actual rawValue rhs.Span.Start
                            | _ -> rawValue

                        let ptr = allocateLocal ValType.I32
                        let nullCheck = [ LocalGet ptr; Load(ValType.I32, 0); Drop ValType.I32 ]

                        let receiverOwned =
                            automatic
                            && (match receiver.Kind with
                                | Name n when Map.containsKey n locals -> false
                                | Null -> false
                                | _ -> true)
                            && not (
                                recordFieldReads.Contains receiver
                                && not (ownedRecordFieldReads.Contains receiver)
                            )

                        let releaseReceiver =
                            if receiverOwned then
                                [ LocalGet ptr ] @ managedReleaseCode typ statement.Span.Start
                            else
                                []

                        if automatic && isManaged f.Ty then
                            let tmp = allocateLocal f.Storage

                            locals,
                            offset,
                            code
                            @ target
                            @ [ LocalSet ptr ]
                            @ nullCheck
                            @ value
                            @ [ LocalSet tmp ]
                            @ [ LocalGet ptr; LoadNonNull(f.Storage, f.Offset) ]
                            @ managedReleaseCode f.Ty statement.Span.Start
                            @ [ LocalGet ptr; LocalGet tmp; Store(f.Storage, f.Offset) ]
                            @ releaseReceiver,
                            data
                        else
                            locals,
                            offset,
                            code
                            @ target
                            @ [ LocalSet ptr ]
                            @ nullCheck
                            @ [ LocalGet ptr ]
                            @ value
                            @ [ Store(f.Storage, f.Offset) ]
                            @ releaseReceiver,
                            data
                    | _ ->
                        let reference, native, _ = nativeInfo packages typ receiver.Span.Start

                        match findSignature hostSignatures reference (native + ".set." + name) with
                        | None -> abort "E111" ("Property is not writable: " + name) statement.Span.Start
                        | Some(index, parameters, _) ->
                            let expected =
                                if parameters.Length > 1 then
                                    parameters.[1]
                                else
                                    abort "E105" "Invalid property setter" statement.Span.Start

                            let _, value, cleanup = managedArgument locals rhs expected
                            locals, offset, code @ target @ value @ [ HostFunctionCall index ] @ cleanup, data
                | Assignment({ Kind = Name n }, { Kind = Binary("+", { Kind = Name leftName }, right) }) when
                    automatic && leftName = n && isLocalString locals n
                    ->
                    if constNames.Contains n then
                        abort "E218" ("Cannot assign to const '" + n + "'") statement.Span.Start

                    if not (Map.containsKey n locals) && globalConstNames.Contains n then
                        abort "E218" ("Cannot assign to const '" + n + "'") statement.Span.Start

                    let index, _ = Map.find n locals
                    let appendCall = stringAppendCall statement.Span.Start
                    let _, rhsCode, rhsCleanup = managedArgument locals right Ty.String
                    let temp = allocateLocal ValType.I32

                    locals,
                    offset,
                    code
                    @ [ LocalGet index ]
                    @ rhsCode
                    @ [ HostFunctionCall appendCall; LocalSet temp ]
                    @ [ LocalGet index ]
                    @ managedReleaseCode Ty.String statement.Span.Start
                    @ [ LocalGet temp; LocalSet index ]
                    @ rhsCleanup,
                    data
                | Assignment({ Kind = Name n }, rhs) ->
                    if constNames.Contains n then
                        abort "E218" ("Cannot assign to const '" + n + "'") statement.Span.Start

                    if not (Map.containsKey n locals) && globalConstNames.Contains n then
                        abort "E218" ("Cannot assign to const '" + n + "'") statement.Span.Start

                    match Map.tryFind n locals with
                    | None ->
                        match Map.tryFind n stateGlobals with
                        | Some stateInfo ->
                            let actual, value = expression locals rhs

                            if not (compatible stateInfo.Ty actual) then
                                abort
                                    "E105"
                                    ("Expected " + format stateInfo.Ty + ", got " + format actual)
                                    rhs.Span.Start

                            locals, offset, code @ value @ [ GlobalSet stateInfo.Global ], data
                        | None -> abort "E100" ("Unknown variable '" + n + "'") statement.Span.Start
                    | Some(index, t) ->
                        let actual, value =
                            match t with
                            | Ty.Record _ -> expression locals rhs
                            | _ ->
                                if automatic && isManaged t then
                                    managedExpression locals rhs
                                else
                                    expression locals rhs

                        if not (compatible t actual) then
                            abort "E105" ("Expected " + format t + ", got " + format actual) rhs.Span.Start

                        let value =
                            match t with
                            | Ty.Record _ -> copyRecordValue locals rhs t actual value rhs.Span.Start
                            | _ -> value

                        if automatic && isManaged t then
                            let temp = allocateLocal (storageType t)

                            locals,
                            offset,
                            code
                            @ value
                            @ [ LocalSet temp; LocalGet index ]
                            @ managedReleaseCode t statement.Span.Start
                            @ [ LocalGet temp; LocalSet index ],
                            data
                        else
                            locals, offset, code @ value @ [ LocalSet index ], data
                | ExpressionStatement({ Kind = (ErrorPropagation _ | Coalesce _ | OrElseControl _) } as expr) ->
                    let actual, value =
                        if automatic then
                            managedExpression locals expr
                        else
                            expression locals expr

                    if
                        (match actual with
                         | Ty.Result _ -> true
                         | _ -> false)
                    then
                        abort "E225" "Unused result value; inspect it or explicitly assign it to '_'" expr.Span.Start

                    if automatic && isManaged actual then
                        let temp = allocateLocal (storageType actual)

                        locals,
                        offset,
                        code
                        @ value
                        @ [ LocalSet temp; LocalGet temp ]
                        @ managedReleaseCode actual expr.Span.Start,
                        data
                    else
                        locals,
                        offset,
                        code
                        @ value
                        @ (if actual = Ty.Void then
                               []
                           else
                               [ Drop(storageType actual) ]),
                        data
                | ExpressionStatement({ Kind = ColonCall _ } as expr) ->
                    if owner.IsNone && isIgnoredPureBuiltin expr then
                        abort
                            "E251"
                            "Result of a pure built-in function must be used or explicitly assigned"
                            expr.Span.Start

                    let actual, value =
                        if automatic then
                            managedExpression locals expr
                        else
                            expression locals expr

                    if
                        (match actual with
                         | Ty.Result _ -> true
                         | _ -> false)
                    then
                        abort "E225" "Unused result value; inspect it or explicitly assign it to '_'" expr.Span.Start

                    if automatic && isManaged actual then
                        let temp = allocateLocal (storageType actual)

                        locals,
                        offset,
                        code
                        @ value
                        @ [ LocalSet temp; LocalGet temp ]
                        @ managedReleaseCode actual expr.Span.Start,
                        data
                    else
                        locals,
                        offset,
                        code
                        @ value
                        @ (if actual = Ty.Void then
                               []
                           else
                               [ Drop(storageType actual) ]),
                        data
                | _ -> abort "E204" "Unsupported statement in the current WASM backend" statement.Span.Start

            and emitDeferredBodies
                (locals: Map<string, WasmLocal * Ty>)
                (offset: int)
                (data: WasmData list)
                (loops: LoopTarget list)
                (bodies: (Statement list * Map<string, WasmLocal * Ty>) list)
                =
                let mutable currentOffset = offset
                let mutable currentData = data
                let mutable chunks: WasmInstruction list list = []

                for body, bodyLocals in bodies do
                    let _, nextOffset, nextCode, nextData =
                        block bodyLocals currentOffset currentData loops body

                    currentOffset <- nextOffset
                    currentData <- nextData
                    chunks <- nextCode :: chunks

                locals, currentOffset, List.concat (List.rev chunks), currentData

            and emitDeferredScopes locals offset data loops depth =
                let bodies =
                    [ for scopeIndex in deferScopes.Count - 1 .. -1 .. depth do
                          for entry in Seq.rev deferScopes.[scopeIndex] do
                              yield entry ]

                emitDeferredBodies locals offset data loops bodies

            and block locals offset data loops statements =
                checkDuplicates statements

                let savedConsts = knownConsts.Value

                if automatic then
                    pushManagedScope ()

                deferScopes.Add(ResizeArray())

                // Chunks are accumulated in reverse and concatenated once, so a
                // function with N statements costs O(N), not O(N^2) list copies.
                let locals, offset, chunks, data =
                    statements
                    |> List.fold
                        (fun (locals, offset, chunks, data) statement ->
                            try
                                let locals, offset, code, data =
                                    statementCompile (locals, offset, data) loops statement

                                locals, offset, code :: chunks, data
                            with CompilationErrors errors ->
                                recoveredDiagnostics.AddRange errors
                                locals, offset, chunks, data)
                        (locals, offset, [], data)

                let deferredBodies =
                    let deferredScope = deferScopes.[deferScopes.Count - 1]
                    deferScopes.RemoveAt(deferScopes.Count - 1)
                    [ for entry in Seq.rev deferredScope -> entry ]

                let offset, deferredCode, data =
                    if blockTerminates statements then
                        offset, [], data
                    else
                        let _, nextOffset, code, nextData =
                            emitDeferredBodies locals offset data loops deferredBodies

                        nextOffset, code, nextData

                let cleanup =
                    if automatic then
                        let scope = popManagedScope ()

                        let position =
                            match statements with
                            | statement :: _ -> statement.Span.Start
                            | [] -> { Line = 1; Column = 1 }

                        releaseLocalsCode scope position
                    else
                        []

                knownConsts.Value <- savedConsts
                locals, offset, List.concat (List.rev chunks) @ deferredCode @ cleanup, data

            and weaveDao
                (locals: Map<string, WasmLocal * Ty>)
                (position: Position)
                (tableName: string)
                (operation: DaoOperation)
                (resultType: Ty)
                (rawCode: WasmInstruction list)
                (precheck: WasmInstruction list option)
                =
                match daoBindings.TryGetValue tableName with
                | false, _ -> resultType, rawCode
                | true, binding ->
                    let equivalent (left: DaoOperation) (right: DaoOperation) =
                        left = right
                        || (left = Iterate && right = ForEach)
                        || (left = ForEach && right = Iterate)

                    let operationAllowed (filter: Set<DaoOperation> option) =
                        match filter with
                        | None -> true
                        | Some operations ->
                            operations.Contains operation
                            || (operation = Iterate && operations.Contains ForEach)
                            || (operation = ForEach && operations.Contains Iterate)

                    let entries =
                        binding.Entries
                        |> List.filter (fun entry ->
                            operationAllowed entry.OperationFilter
                            && (entry.Aspect.Advices
                                |> List.exists (fun advice -> equivalent advice.Operation operation)))

                    if entries.IsEmpty then
                        resultType, rawCode
                    else
                        let compileAdviceBody (body: Statement list) =
                            let savedConsts = knownConsts.Value
                            let savedConstCount = constNames.Count
                            let savedProceed = daoProceed
                            knownConsts.Value <- globalConsts

                            try
                                let _, _, bodyCode, _ = block Map.empty 0 [] [] body
                                bodyCode
                            finally
                                knownConsts.Value <- savedConsts

                                if constNames.Count > savedConstCount then
                                    constNames.RemoveRange(savedConstCount, constNames.Count - savedConstCount)

                                daoProceed <- savedProceed

                        let compileRegular (body: Statement list) =
                            let savedProceed = daoProceed
                            daoProceed <- None

                            try
                                compileAdviceBody body
                            finally
                                daoProceed <- savedProceed

                        let failureAdvices =
                            entries
                            |> List.rev
                            |> List.collect (fun entry ->
                                entry.Aspect.Advices
                                |> List.filter (fun advice ->
                                    advice.AdviceKind = AfterThrowing && equivalent advice.Operation operation)
                                |> List.collect (fun advice -> compileRegular advice.Body))

                        let guardedRaw =
                            if failureAdvices.IsEmpty then
                                rawCode
                            else
                                match precheck with
                                | Some check -> check @ [ IfBlock(failureAdvices @ [ Unreachable ], []) ] @ rawCode
                                | None ->
                                    abort
                                        "E238"
                                        "afterThrowing requires a simple direct table operation that can be checked before execution"
                                        position

                        let compileAround (advice: DaoAdvice) (inner: WasmInstruction list) =
                            let resultLocal, flagLocal =
                                if resultType = Ty.Void then
                                    None, None
                                elif automatic && isManaged resultType then
                                    Some(allocateLocal (storageType resultType)), Some(allocateLocal ValType.I32)
                                else
                                    Some(allocateLocal (storageType resultType)), None

                            let savedProceed = daoProceed

                            daoProceed <-
                                Some
                                    { ResultType = resultType
                                      Code = inner
                                      ResultLocal = resultLocal
                                      FlagLocal = flagLocal }

                            let bodyCode =
                                try
                                    compileAdviceBody advice.Body
                                finally
                                    daoProceed <- savedProceed

                            let initialize =
                                match flagLocal with
                                | Some flag -> [ i32 0; LocalSet flag ]
                                | None -> []

                            let finish =
                                match resultLocal, flagLocal with
                                | Some result, Some flag ->
                                    [ LocalGet flag
                                      Numeric(ValType.I32, NumericOp.IsZero)
                                      IfBlock([ Unreachable ], [])
                                      LocalGet result ]
                                | Some result, None -> [ LocalGet result ]
                                | _ -> []

                            initialize @ bodyCode @ finish

                        let weaveAspect (entry: DaoResolvedEntry) (inner: WasmInstruction list) =
                            let applicable =
                                entry.Aspect.Advices
                                |> List.filter (fun advice -> equivalent advice.Operation operation)

                            let ofKind kind =
                                applicable |> List.filter (fun advice -> advice.AdviceKind = kind)

                            if not automatic && (operation = Read || operation = Write) then
                                for advice in applicable do
                                    let _, allocation, _, _ = daoFindStateOrAllocation advice.Body

                                    let allocatesViaCall =
                                        collectFunctionCalls advice.Body
                                        |> List.exists (fun callee ->
                                            match Map.tryFind callee adviceAllocationMap.Value with
                                            | Some value -> value
                                            | None -> false)

                                    if allocation.IsSome || allocatesViaCall then
                                        abort
                                            "E248"
                                            "DAOP advice for a hot Read/Write operation in manual ownership mode must not allocate"
                                            (if allocation.IsSome then
                                                 allocation.Value
                                             else
                                                 advice.Span.Start)

                            if resultType <> Ty.Void then
                                for advice in ofKind Around do
                                    if not (daoGuaranteedProceedStatements advice.Body) then
                                        abort
                                            "E243"
                                            "every around path for a value-returning DAOP operation must call proceed()"
                                            advice.Span.Start

                            let before =
                                ofKind Before |> List.collect (fun advice -> compileRegular advice.Body)

                            let arounds = ofKind Around

                            let afterReturning =
                                ofKind AfterReturning |> List.collect (fun advice -> compileRegular advice.Body)

                            let after = ofKind After |> List.collect (fun advice -> compileRegular advice.Body)

                            let withAround =
                                List.foldBack (fun advice current -> compileAround advice current) arounds inner

                            let layer = before @ withAround
                            let post = afterReturning @ after

                            let layered =
                                if post.IsEmpty then
                                    layer
                                elif resultType = Ty.Void then
                                    layer @ post
                                else
                                    let savedResult = allocateLocal (storageType resultType)
                                    layer @ [ LocalSet savedResult ] @ post @ [ LocalGet savedResult ]

                            if entry.Conditions.IsEmpty then
                                layered
                            else
                                let combined =
                                    entry.Conditions
                                    |> List.reduce (fun left right ->
                                        ({ Kind = Binary("&&", left, right)
                                           Span = left.Span }
                                        : Expr))

                                let conditionType, conditionCode = expression locals combined

                                if conditionType <> Ty.Bool then
                                    abort "E236" "DAOP !? condition must be bool" combined.Span.Start

                                if resultType = Ty.Void then
                                    conditionCode @ [ IfBlock(layered, inner) ]
                                else
                                    conditionCode @ [ IfValue(storageType resultType, layered, inner) ]

                        let mutable current = guardedRaw

                        for entry in List.rev entries do
                            current <- weaveAspect entry current

                        resultType, current

            weaveDaoForward <-
                fun (locals, position, tableName, operation, resultType, rawCode, precheck) ->
                    weaveDao locals position tableName operation resultType rawCode precheck

            compileLabeledBlock <-
                fun locals expr ->
                    match expr.Kind with
                    | LabeledBlock(label, body) ->
                        let resultTypeCell = ref None
                        let resultLocal = allocateLocal ValType.I32
                        let flagLocal = allocateLocal ValType.I32

                        let target =
                            { Label = Some label
                              BreakDepth = 1
                              ContinueDepth = None
                              CleanupDepth = managedScopes.Count
                              DeferDepth = deferScopes.Count
                              BlockResult = Some(resultLocal, flagLocal, resultTypeCell) }

                        let _, _, bodyCode, _ = block locals stringOffset.Value [] [ target ] body
                        let resultType = defaultArg resultTypeCell.Value Ty.Int

                        resultType,
                        [ i32 1; LocalSet flagLocal ]
                        @ zeroValue resultType
                        @ [ LocalSet resultLocal
                            WhileBlock([ LocalGet flagLocal ], bodyCode @ [ Unreachable ])
                            LocalGet resultLocal ]
                    | _ -> abort "E204" "Only labeled blocks can be lowered as value blocks" expr.Span.Start

            emitErrorPropagationReturn <-
                fun locals valueCode position ->
                    let cleanup = if automatic then releaseAllManaged position else []

                    if deferScopes |> Seq.exists (fun scope -> scope.Count > 0) then
                        let resultLocal = allocateLocal (storageType returnType)
                        let _, _, deferredCode, _ = emitDeferredScopes locals stringOffset.Value [] [] 0

                        valueCode
                        @ [ LocalSet resultLocal ]
                        @ deferredCode
                        @ cleanup
                        @ [ LocalGet resultLocal; FunctionReturn(Some(storageType returnType)) ]
                    else
                        valueCode @ cleanup @ [ FunctionReturn(Some(storageType returnType)) ]

            compileOrElseFallback <-
                fun locals statements position ->
                    if not (blockTerminates statements) then
                        abort "E105" "orelse fallback must exit with return, break, or continue" position

                    let loops, loopBase, inlineBase = currentLoopContext.Value

                    let extraFrames =
                        (expressionBlockDepth.Value - loopBase)
                        + 2 * (inlineReturnTargets.Value.Length - inlineBase)
                        + 1

                    let shiftedLoops = shiftLoopsBy extraFrames loops

                    withExpressionBlockDepth 1 (fun () ->
                        let _, _, code, _ = block locals stringOffset.Value [] shiftedLoops statements
                        code)

            try
                let parameterNames = main.Parameters |> List.map (fun p -> p.Name)

                for parameter in main.Parameters do
                    if containsCyrillic parameter.Name then
                        abort
                            "E213"
                            ("Cyrillic characters are not allowed in variable names: " + parameter.Name)
                            parameter.Span.Start

                if List.distinct parameterNames |> List.length <> parameterNames.Length then
                    abort "E112" "Duplicate parameter" main.Span.Start

                let parameters =
                    main.Parameters
                    |> List.mapi (fun index p ->
                        let typ = primitive p.Span.Start p.Type

                        p.Name,
                        ({ Index = index
                           Type = storageType typ },
                         typ))
                    |> Map.ofList

                for parameter in main.Parameters do
                    let local, typ = parameters.[parameter.Name]
                    addDebugVariable parameter.Name "parameter" local.Index typ parameter.Span

                for s in main.Body do
                    match s.Kind with
                    | Variable(n, _, _) when Map.containsKey n parameters ->
                        abort "E220" ("Variable '" + n + "' shadows an outer declaration") s.Span.Start
                    | StatementKind.Constant(n, _, _) when Map.containsKey n parameters ->
                        abort "E220" ("Variable '" + n + "' shadows an outer declaration") s.Span.Start
                    | _ -> ()

                let daoBoundParameters =
                    System.Collections.Generic.HashSet<string>(System.StringComparer.Ordinal)

                for parameter in main.Parameters do
                    match parameter.Dao with
                    | Some binding ->
                        let _, parameterType = parameters.[parameter.Name]

                        match parameterType with
                        | Ty.Table _ -> ()
                        | _ ->
                            abort
                                "E245"
                                "A DAOP contract can only be bound to a table<T> parameter"
                                parameter.Span.Start

                        let entries = resolveDaoBinding parameter.Name parameterType parameter.Span binding

                        if not entries.IsEmpty then
                            daoBindings.[parameter.Name] <- { Entries = entries }
                            daoBoundParameters.Add parameter.Name |> ignore
                    | None -> ()

                let rewrittenBody =
                    if daoBoundParameters.Count = 0 then
                        main.Body
                    else
                        DaoWeaver.rewriteBody
                            (daoBoundParameters |> Set.ofSeq)
                            (Map.containsKey "filter" signatures)
                            main.Body

                let prologue = ResizeArray<WasmInstruction>()

                let hasTableParameter =
                    main.Parameters
                    |> List.exists (fun parameter ->
                        match parameter.Type with
                        | TableType _ -> true
                        | _ -> false)

                for parameter in main.Parameters do
                    if sliceCandidateNames.Contains parameter.Name then
                        let parameterLocal, parameterType = parameters.[parameter.Name]

                        match parameterType with
                        | Ty.Slice element ->
                            let sourceLocal = allocateLocal ValType.I32
                            let dataLocal = allocateLocal ValType.I32
                            let lengthLocal = allocateLocal ValType.I32
                            let generationLocal = allocateLocal ValType.I32
                            let checkGeneration = hasTableParameter

                            scalarizedSlices.[parameterLocal.Index] <-
                                { SourceLocal = sourceLocal
                                  DataLocal = dataLocal
                                  LengthLocal = lengthLocal
                                  GenerationLocal = generationLocal
                                  ElementType = element
                                  CheckGeneration = checkGeneration }

                            prologue.AddRange(
                                [ LocalGet parameterLocal
                                  LoadNonNull(ValType.I32, 4)
                                  LocalSet dataLocal
                                  LocalGet parameterLocal
                                  LoadNonNull(ValType.I32, 8)
                                  LocalSet lengthLocal ]
                                @ (if checkGeneration then
                                       [ LocalGet parameterLocal
                                         LoadNonNull(ValType.I32, 0)
                                         LocalSet sourceLocal
                                         LocalGet parameterLocal
                                         LoadNonNull(ValType.I32, 12)
                                         LocalSet generationLocal ]
                                   else
                                       [])
                            )
                        | _ -> ()

                if automatic then
                    pushManagedScope ()

                    for parameter in main.Parameters do
                        let local, typ = parameters.[parameter.Name]

                        if isManaged typ then
                            prologue.AddRange(
                                [ LocalGet local ]
                                @ managedRetainCode typ parameter.Span.Start
                                @ [ LocalSet local ]
                            )

                            managedScopes.[0].Add(local, typ)

                let rec returns statements =
                    statements
                    |> List.exists (fun s ->
                        match s.Kind with
                        | Return _ -> true
                        | If(_, yes, no) -> returns yes && returns no
                        | _ -> false)

                if returnType <> Ty.Void && not (returns rewrittenBody) then
                    abort "E114" "Not all function paths return a value" main.Span.Start

                let _, offset, code, data = block parameters startOffset [] [] rewrittenBody

                if recoveredDiagnostics.Count > 0 then
                    abortAll (List.ofSeq recoveredDiagnostics)

                let rec assignedList statements =
                    statements
                    |> List.collect (fun s ->
                        match s.Kind with
                        | Assignment({ Kind = Name n }, value) -> n :: assignedInExpr value
                        | CompoundAssignment({ Kind = Name n }, _, value) -> n :: assignedInExpr value
                        | Variable(_, _, initial) -> initial |> Option.map assignedInExpr |> Option.defaultValue []
                        | StatementKind.Constant(_, _, initial) -> assignedInExpr initial
                        | ExpressionStatement expr -> assignedInExpr expr
                        | Return(Some expr) -> assignedInExpr expr
                        | If(condition, yes, no) -> assignedInExpr condition @ assignedList yes @ assignedList no
                        | While(condition, body) -> assignedInExpr condition @ assignedList body
                        | For(init, condition, incr, body) ->
                            assignedList [ init ]
                            @ assignedInExpr condition
                            @ assignedList [ incr ]
                            @ assignedList body
                        | ForIn(_, _, collection, body) -> assignedInExpr collection @ assignedList body
                        | ForRange(_, startValue, finishValue, _, body) ->
                            assignedInExpr startValue @ assignedInExpr finishValue @ assignedList body
                        | DaoWrapped(_, _, inner) -> assignedList [ inner ]
                        | Switch(discriminant, cases, defaultBody) ->
                            assignedInExpr discriminant
                            @ (cases |> List.collect (fun c -> assignedList c.Arm))
                            @ (defaultBody |> Option.map assignedList |> Option.defaultValue [])
                        | Labeled(_, inner) -> assignedList [ inner ]
                        | Defer body -> assignedList body
                        | BreakLabel(_, value) -> value |> Option.map assignedInExpr |> Option.defaultValue []
                        | _ -> [])

                and assignedInExpr (expr: Expr) =
                    let any = List.collect assignedInExpr

                    match expr.Kind with
                    | Coalesce(left, fallback) -> assignedInExpr left @ assignedInExpr fallback
                    | OrElseControl(left, body) -> assignedInExpr left @ assignedList body
                    | ErrorPropagation(inner) -> assignedInExpr inner
                    | TypeApplication(target, _) -> assignedInExpr target
                    | RangeSlice(receiver, startIndex, endIndex, _) ->
                        assignedInExpr receiver
                        @ (startIndex |> Option.map assignedInExpr |> Option.defaultValue [])
                        @ (endIndex |> Option.map assignedInExpr |> Option.defaultValue [])
                    | Member(receiver, _) -> assignedInExpr receiver
                    | OptionalMember(receiver, _) -> assignedInExpr receiver
                    | Call(callee, arguments) -> assignedInExpr callee @ any arguments
                    | ColonCall(receiver, _, arguments) -> assignedInExpr receiver @ any arguments
                    | OptionalColonCall(receiver, _, arguments) -> assignedInExpr receiver @ any arguments
                    | Table elements -> any elements
                    | Binary(_, left, right) -> assignedInExpr left @ assignedInExpr right
                    | Unary(_, operand) -> assignedInExpr operand
                    | Interpolated parts ->
                        parts
                        |> List.collect (function
                            | HolePart hole -> assignedInExpr hole
                            | LiteralPart _ -> [])
                    | IfExpression(condition, yes, no) -> any [ condition; yes; no ]
                    | SwitchExpression(discriminant, cases, defaultArm) ->
                        assignedInExpr discriminant
                        @ (cases |> List.collect (fun case -> any case.Values @ assignedInExpr case.Arm))
                        @ (defaultArm |> Option.map assignedInExpr |> Option.defaultValue [])
                    | RecordLiteral(_, fields) -> fields |> List.collect (snd >> assignedInExpr)
                    | Lambda(_, body) -> assignedInExpr body
                    | LabeledBlock(_, body) -> assignedList body
                    | DaoReset(receiver, _) -> assignedInExpr receiver
                    | Integer _
                    | UnsignedInteger _
                    | Float _
                    | Text _
                    | Boolean _
                    | Null
                    | Name _
                    | Intrinsic _
                    | PipeVariant _ -> []

                let rec unmodifiedVars statements assigned =
                    statements
                    |> List.collect (fun s ->
                        match s.Kind with
                        | Variable(n, typeRef, _) when
                            not (Set.contains n assigned)
                            && (match typeRef with
                                | MapType _
                                | SetType _ -> false
                                | _ -> true)
                            ->
                            [ diagnostic "E217" ("var '" + n + "' is never reassigned; use const") s.Span.Start ]
                        | If(_, yes, no) -> unmodifiedVars yes assigned @ unmodifiedVars no assigned
                        | While(_, body) -> unmodifiedVars body assigned
                        | For(init, _, incr, body) ->
                            unmodifiedVars [ init ] assigned
                            @ unmodifiedVars [ incr ] assigned
                            @ unmodifiedVars body assigned
                        | ForIn(_, _, _, body) -> unmodifiedVars body assigned
                        | ForRange(_, _, _, _, body) -> unmodifiedVars body assigned
                        | DaoWrapped(_, _, inner) -> unmodifiedVars [ inner ] assigned
                        | Switch(_, cases, defaultBody) ->
                            (cases |> List.collect (fun c -> unmodifiedVars c.Arm assigned))
                            @ (defaultBody
                               |> Option.map (fun body -> unmodifiedVars body assigned)
                               |> Option.defaultValue [])
                        | Labeled(_, inner) -> unmodifiedVars [ inner ] assigned
                        | Defer body -> unmodifiedVars body assigned
                        | _ -> [])

                let violations =
                    unmodifiedVars rewrittenBody (Set.ofList (assignedList rewrittenBody))

                if not violations.IsEmpty then
                    abortAll violations

                let functionCleanup =
                    if automatic then
                        let scope = popManagedScope ()
                        releaseLocalsCode scope main.Span.Start
                    else
                        []

                let sourceFile =
                    match owner with
                    | Some reference when emitSourcePoints -> [ SourceFile reference ]
                    | _ -> []

                let code = List.ofSeq prologue @ sourceFile @ code @ functionCleanup

                let body =
                    if returnType = Ty.Void then
                        code
                    else
                        code @ [ Unreachable ]

                let debugFunction =
                    { DebugFunctionIndex = functionIndex
                      DebugName = main.Name
                      DebugSpan = DebugInfo.spanOf debugFile main.Span
                      DebugVariables = debugVariables.ToArray()
                      DebugExpressions = DebugInfo.collectExpressions debugFile functionIndex main.Body }

                Ok(
                    { Index = functionIndex
                      Name = main.Name
                      Signature =
                        machineSignature
                            (main.Parameters |> List.map (fun p -> primitive p.Span.Start p.Type))
                            returnType
                      Body = body
                      Locals = List.ofSeq allocatedLocals },
                    max offset stringOffset.Value,
                    data @ List.ofSeq stringData,
                    debugFunction
                )
            with CompilationErrors diagnostics ->
                let diagnostics =
                    match owner with
                    | Some reference ->
                        let ownerLabel =
                            match Map.tryFind reference packages with
                            | Some package when package.Module.IsSome -> "Module "
                            | _ -> "Package "

                        diagnostics
                        |> List.map (fun diagnostic ->
                            { diagnostic with
                                Message =
                                    ownerLabel
                                    + reference
                                    + " ("
                                    + string diagnostic.Position.Line
                                    + ":"
                                    + string diagnostic.Position.Column
                                    + "): "
                                    + diagnostic.Message
                                Position = diagnostic.Position
                                EndPosition = diagnostic.EndPosition
                                File = diagnostic.File |> Option.orElse (Some reference) })
                    | None -> diagnostics

                Error diagnostics)

    /// Makes wildcard-imported module constants visible as ordinary top-level
    /// constants in the importing compilation unit.
    let private effectiveSyntaxWithModuleConstants packages (syntax: CompilationUnit) =
        let _, imports = typeBindings packages syntax

        let importedConstants =
            imports
            |> Map.toList
            |> List.collect (fun (reference, _) ->
                match Map.tryFind reference packages with
                | Some package ->
                    package.Module
                    |> Option.map (fun moduleInfo ->
                        moduleInfo.Syntax.Members
                        |> List.choose (function
                            | Statement({ Kind = StatementKind.Constant(name, _, _) } as constant) when
                                importHasName imports reference name
                                ->
                                Some(Statement constant)
                            | _ -> None))
                    |> Option.defaultValue []
                | None -> [])

        let importedAspects =
            imports
            |> Map.toList
            |> List.collect (fun (reference, _) ->
                match Map.tryFind reference packages with
                | Some package ->
                    package.Module
                    |> Option.map (fun moduleInfo ->
                        moduleInfo.Syntax.Members
                        |> List.choose (function
                            | Aspect aspect when importHasName imports reference aspect.Name -> Some(Aspect aspect)
                            | _ -> None))
                    |> Option.defaultValue []
                | None -> [])

        let importedTypes =
            imports
            |> Map.toList
            |> List.collect (fun (reference, _) ->
                match Map.tryFind reference packages with
                | Some package ->
                    package.Module
                    |> Option.map (fun moduleInfo ->
                        moduleInfo.Syntax.Members
                        |> List.choose (function
                            | Variant variant when importHasName imports reference variant.Name ->
                                Some(Variant variant)
                            | TopLevel.ErrorDeclaration errorDecl when importHasName imports reference errorDecl.Name ->
                                Some(TopLevel.ErrorDeclaration errorDecl)
                            | Unit unit when importHasName imports reference unit.Name -> Some(Unit unit)
                            | _ -> None))
                    |> Option.defaultValue []
                | None -> [])

        { syntax with
            Members = syntax.Members @ importedConstants @ importedAspects @ importedTypes }

    type private SyntaxNestingWork =
        | CheckExpression of expr: Expr * depth: int
        | CheckStatement of statement: Statement * depth: int

    /// Checks syntax depth with an explicit work list before recursive analyses.
    /// This keeps malformed deep ASTs from overflowing the process stack before
    /// lowering's own E206 guard is reached.
    let private syntaxNestingViolation (syntax: CompilationUnit) =
        let work = System.Collections.Generic.Stack<SyntaxNestingWork>()

        let pushExpression expr depth = work.Push(CheckExpression(expr, depth))

        let pushStatement statement depth =
            work.Push(CheckStatement(statement, depth))

        let pushStatements statements depth =
            for statement in statements do
                pushStatement statement depth

        for memberSyntax in syntax.Members do
            match memberSyntax with
            | Function functionDecl -> pushStatements functionDecl.Body 0
            | State stateDecl -> pushExpression stateDecl.Initial 0
            | Aspect aspect ->
                for advice in aspect.Advices do
                    pushStatements advice.Body 0
            | Statement statement -> pushStatement statement 0
            | _ -> ()

        let mutable violation: Position option = None

        while work.Count > 0 && violation.IsNone do
            match work.Pop() with
            | CheckExpression(expr, depth) ->
                if depth > MaxLoweringNesting then
                    violation <- Some expr.Span.Start
                else
                    let next = depth + 1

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
                    | TypeApplication(target, _) -> pushExpression target next
                    | Member(receiver, _)
                    | OptionalMember(receiver, _)
                    | Unary(_, receiver)
                    | DaoReset(receiver, _) -> pushExpression receiver next
                    | Call(callee, arguments)
                    | ColonCall(callee, _, arguments)
                    | OptionalColonCall(callee, _, arguments) ->
                        pushExpression callee next
                        arguments |> List.iter (fun argument -> pushExpression argument next)
                    | Table elements -> elements |> List.iter (fun element -> pushExpression element next)
                    | Binary(_, left, right)
                    | Coalesce(left, right) ->
                        pushExpression left next
                        pushExpression right next
                    | Interpolated parts ->
                        for part in parts do
                            match part with
                            | HolePart hole -> pushExpression hole next
                            | LiteralPart _ -> ()
                    | IfExpression(condition, thenValue, elseValue) ->
                        pushExpression condition next
                        pushExpression thenValue next
                        pushExpression elseValue next
                    | SwitchExpression(discriminant, cases, defaultArm) ->
                        pushExpression discriminant next

                        for case in cases do
                            case.Values |> List.iter (fun value -> pushExpression value next)
                            pushExpression case.Arm next

                        defaultArm |> Option.iter (fun arm -> pushExpression arm next)
                    | RecordLiteral(_, fields) ->
                        fields |> List.iter (fun (_, fieldValue) -> pushExpression fieldValue next)
                    | Lambda(_, body) -> pushExpression body next
                    | OrElseControl(left, body) ->
                        pushExpression left next
                        pushStatements body next
                    | ErrorPropagation(inner) -> pushExpression inner next
                    | RangeSlice(receiver, startIndex, endIndex, _) ->
                        pushExpression receiver next
                        startIndex |> Option.iter (fun value -> pushExpression value next)
                        endIndex |> Option.iter (fun value -> pushExpression value next)
                    | LabeledBlock(_, body) -> pushStatements body next

            | CheckStatement(statement, depth) ->
                if depth > MaxLoweringNesting then
                    violation <- Some statement.Span.Start
                else
                    let next = depth + 1

                    match statement.Kind with
                    | StatementKind.Variable(_, _, initial) ->
                        initial |> Option.iter (fun value -> pushExpression value next)
                    | StatementKind.Constant(_, _, initial) -> pushExpression initial next
                    | StatementKind.Assignment(target, value)
                    | StatementKind.CompoundAssignment(target, _, value) ->
                        pushExpression target next
                        pushExpression value next
                    | StatementKind.ExpressionStatement expr -> pushExpression expr next
                    | StatementKind.Defer body -> pushStatements body next
                    | StatementKind.Return(Some expr) -> pushExpression expr next
                    | StatementKind.Return None
                    | StatementKind.Break
                    | StatementKind.Continue
                    | StatementKind.ContinueLabel _ -> ()
                    | StatementKind.BreakLabel(_, value) -> value |> Option.iter (fun expr -> pushExpression expr next)
                    | StatementKind.Labeled(_, inner) -> pushStatement inner next
                    | StatementKind.If(condition, thenBody, elseBody) ->
                        pushExpression condition next
                        pushStatements thenBody next
                        pushStatements elseBody next
                    | StatementKind.While(condition, body) ->
                        pushExpression condition next
                        pushStatements body next
                    | StatementKind.For(initial, condition, increment, body) ->
                        pushStatement initial next
                        pushExpression condition next
                        pushStatement increment next
                        pushStatements body next
                    | StatementKind.ForIn(_, _, collection, body) ->
                        pushExpression collection next
                        pushStatements body next
                    | StatementKind.ForRange(_, startValue, finishValue, _, body) ->
                        pushExpression startValue next
                        pushExpression finishValue next
                        pushStatements body next
                    | StatementKind.DaoWrapped(_, _, inner) -> pushStatement inner next
                    | StatementKind.Switch(discriminant, cases, defaultBody) ->
                        pushExpression discriminant next

                        for case in cases do
                            case.Values |> List.iter (fun value -> pushExpression value next)
                            pushStatements case.Arm next

                        defaultBody |> Option.iter (fun body -> pushStatements body next)

        violation

    let rec private syntaxUsesAom (syntax: CompilationUnit) =
        let rec typeRef name =
            match name with
            | NamedType path ->
                List.contains "aom" path
                || List.contains "mom" path
                || List.contains "AomHandle" path
            | AppliedType(path, arguments) ->
                List.contains "aom" path
                || List.contains "mom" path
                || List.contains "AomHandle" path
                || List.exists typeRef arguments
            | TableType inner -> typeRef inner
            | MapType(key, value) -> typeRef key || typeRef value
            | SetType inner -> typeRef inner
            | OptionType inner -> typeRef inner
            | SliceType inner -> typeRef inner
            | ResultType(ok, error) -> typeRef ok || typeRef error

        let rec expression depth (expr: Expr) =
            if depth > MaxLoweringNesting then
                false
            else
                let check = expression (depth + 1)
                let checkStmt = checkStatement (depth + 1)

                match expr.Kind with
                | Name name -> name = "aom" || name = "mom" || name = "AomHandle"
                | Integer _
                | UnsignedInteger _
                | Float _
                | Text _
                | Boolean _
                | Null -> false
                | TypeApplication(target, _) -> check target
                | Member(receiver, _)
                | Unary(_, receiver) -> check receiver
                | OptionalMember(receiver, _) -> check receiver
                | Call(callee, arguments) -> check callee || List.exists check arguments
                | ColonCall(receiver, _, arguments) -> check receiver || List.exists check arguments
                | OptionalColonCall(receiver, _, arguments) -> check receiver || List.exists check arguments
                | Table elements -> List.exists check elements
                | Binary(_, left, right) -> check left || check right
                | Interpolated parts ->
                    parts
                    |> List.exists (function
                        | HolePart hole -> check hole
                        | LiteralPart _ -> false)
                | IfExpression(condition, thenValue, elseValue) -> check condition || check thenValue || check elseValue
                | SwitchExpression(discriminant, cases, defaultArm) ->
                    check discriminant
                    || (cases
                        |> List.exists (fun case -> List.exists check case.Values || check case.Arm))
                    || (defaultArm |> Option.exists check)
                | RecordLiteral(_, fields) -> fields |> List.exists (fun (_, value) -> check value)
                | Lambda(parameters, body) -> (parameters |> List.exists (snd >> typeRef)) || check body
                | Intrinsic(_, typeArgument, _) -> typeArgument |> Option.exists typeRef
                | PipeVariant _ -> false
                | DaoReset(receiver, _) -> check receiver
                | Coalesce(left, fallback) -> check left || check fallback
                | OrElseControl(left, body) -> check left || List.exists checkStmt body
                | ErrorPropagation(inner) -> check inner
                | RangeSlice(receiver, startIndex, endIndex, _) ->
                    check receiver
                    || (startIndex |> Option.exists check)
                    || (endIndex |> Option.exists check)
                | LabeledBlock(_, body) -> List.exists checkStmt body

        and checkStatement depth (s: Statement) =
            if depth > MaxLoweringNesting then
                false
            else
                let check = expression (depth + 1)
                let checkStmt = checkStatement (depth + 1)

                match s.Kind with
                | StatementKind.Variable(_, typ, initial) -> typeRef typ || (initial |> Option.exists check)
                | StatementKind.Constant(_, typ, initial) -> typeRef typ || check initial
                | StatementKind.Assignment(target, value)
                | StatementKind.CompoundAssignment(target, _, value) -> check target || check value
                | StatementKind.ExpressionStatement expr -> check expr
                | StatementKind.Defer body -> List.exists checkStmt body
                | StatementKind.Return(Some expr) -> check expr
                | StatementKind.Return None
                | StatementKind.Break
                | StatementKind.Continue -> false
                | StatementKind.BreakLabel(_, value) -> value |> Option.exists check
                | StatementKind.ContinueLabel _ -> false
                | StatementKind.Labeled(_, inner) -> checkStmt inner
                | StatementKind.If(condition, thenBody, elseBody) ->
                    check condition
                    || List.exists checkStmt thenBody
                    || List.exists checkStmt elseBody
                | StatementKind.While(condition, body) -> check condition || List.exists checkStmt body
                | StatementKind.For(initial, condition, increment, body) ->
                    checkStmt initial
                    || check condition
                    || checkStmt increment
                    || List.exists checkStmt body
                | StatementKind.ForIn(_, itemType, collection, body) ->
                    typeRef itemType || check collection || List.exists checkStmt body
                | StatementKind.ForRange(_, startValue, finishValue, _, body) ->
                    check startValue || check finishValue || List.exists checkStmt body
                | StatementKind.DaoWrapped(_, _, inner) -> checkStmt inner
                | StatementKind.Switch(discriminant, cases, defaultBody) ->
                    check discriminant
                    || (cases
                        |> List.exists (fun case -> List.exists check case.Values || List.exists checkStmt case.Arm))
                    || (defaultBody |> Option.exists (List.exists checkStmt))

        syntax.Members
        |> List.exists (function
            | Function f ->
                (f.Parameters |> List.exists (fun parameter -> typeRef parameter.Type))
                || typeRef f.ReturnType
                || List.exists (checkStatement 0) f.Body
            | Record r -> r.Fields |> List.exists (fun (_, typ) -> typeRef typ)
            | ErrorDeclaration r -> r.Fields |> List.exists (fun (_, typ) -> typeRef typ)
            | Enum _ -> false
            | Variant variant ->
                variant.Cases
                |> List.exists (fun case -> case.Fields |> List.exists (fun (_, typ) -> typeRef typ))
            | State stateDecl -> typeRef stateDecl.Type || expression 0 stateDecl.Initial
            | Unit _ -> false
            | Aspect aspect ->
                aspect.Advices
                |> List.exists (fun advice -> List.exists (checkStatement 0) advice.Body)
            | Statement s -> checkStatement 0 s
            | UsingPackage(reference, _, _)
            | UsingModule(reference, _, _) -> reference = "aom" || reference = "mom"
            | ImportAll(name, _) -> name = "aom" || name = "mom"
            | ImportNames(name, _, _) -> name = "aom" || name = "mom"
            | UncheckedArithmeticDirective _ -> false
            | UncheckedTablesDirective _ -> false
            | OwnershipDirective _ -> false)

    /// Collects the function, host and data references of one instruction tree.
    let private instructionUsage (instructions: WasmInstruction list) =
        let rec walk state items =
            match items with
            | [] -> state
            | instruction :: rest ->
                let calls, hosts, constants = state

                let walkFields state fields =
                    fields
                    |> List.fold (fun state (_, code: WasmInstruction list) -> walk state code) state

                let next =
                    match instruction with
                    | FunctionCall target -> Set.add target.Index calls, hosts, constants
                    | HostFunctionCall target -> calls, Set.add target.Index hosts, constants
                    | Constant(WasmConstant.I32 value) -> calls, hosts, Set.add value constants
                    | NewTable(_, _, elements)
                    | NewManagedTable(_, _, elements) ->
                        elements |> List.fold (fun state element -> walk state element) state
                    | NewRecord(_, fields)
                    | NewManagedRecord(_, fields) -> walkFields state fields
                    | NewRecordTable(_, _, elements)
                    | NewManagedRecordTable(_, _, elements) ->
                        elements
                        |> List.fold (fun state recordFields -> walkFields state recordFields) state
                    | IfBlock(thenBody, elseBody)
                    | IfValue(_, thenBody, elseBody) -> walk (walk state thenBody) elseBody
                    | WhileBlock(condition, body) -> walk (walk state condition) body
                    | ForBlock(condition, body, step) -> walk (walk (walk state condition) body) step
                    | _ -> state

                walk next rest

        walk (Set.empty, Set.empty, Set.empty) instructions

    /// Drops functions, host imports, and string data unreachable from `main`
    /// and exported functions. Function labels stay stable, so calls remain valid
    /// after pruning.
    let rec private containsGlobalAccess (instructions: WasmInstruction list) =
        instructions
        |> List.exists (function
            | GlobalGet _
            | GlobalSet _ -> true
            | IfBlock(yes, no)
            | IfValue(_, yes, no) -> containsGlobalAccess yes || containsGlobalAccess no
            | WhileBlock(condition, body) -> containsGlobalAccess condition || containsGlobalAccess body
            | ForBlock(condition, body, step) ->
                containsGlobalAccess condition
                || containsGlobalAccess body
                || containsGlobalAccess step
            | NewTable(_, _, elements)
            | NewManagedTable(_, _, elements) -> elements |> List.exists containsGlobalAccess
            | NewRecord(_, fields)
            | NewManagedRecord(_, fields) -> fields |> List.exists (fun (_, body) -> containsGlobalAccess body)
            | NewRecordTable(_, _, elements)
            | NewManagedRecordTable(_, _, elements) ->
                elements
                |> List.exists (List.exists (fun (_, body) -> containsGlobalAccess body))
            | _ -> false)

    let rec private containsDivision (instructions: WasmInstruction list) =
        instructions
        |> List.exists (function
            | Numeric(_,
                      (NumericOp.Divide | NumericOp.UnsignedDivide | NumericOp.Remainder | NumericOp.UnsignedRemainder)) ->
                true
            | IfBlock(yes, no)
            | IfValue(_, yes, no) -> containsDivision yes || containsDivision no
            | WhileBlock(condition, body) -> containsDivision condition || containsDivision body
            | ForBlock(condition, body, step) ->
                containsDivision condition || containsDivision body || containsDivision step
            | NewTable(_, _, elements)
            | NewManagedTable(_, _, elements) -> elements |> List.exists containsDivision
            | NewRecord(_, fields)
            | NewManagedRecord(_, fields) -> fields |> List.exists (fun (_, body) -> containsDivision body)
            | NewRecordTable(_, _, elements)
            | NewManagedRecordTable(_, _, elements) ->
                elements |> List.exists (List.exists (fun (_, body) -> containsDivision body))
            | _ -> false)

    let private pruneUnreachable (moduleFile: WasmModule) =
        let byIndex =
            moduleFile.Functions |> List.map (fun fn -> fn.Index, fn) |> Map.ofList

        let rec reachable pending visited =
            match pending with
            | [] -> visited
            | index :: rest when Set.contains index visited -> reachable rest visited
            | index :: rest ->
                match Map.tryFind index byIndex with
                | None -> reachable rest (Set.add index visited)
                | Some fn ->
                    let calls, _, _ = instructionUsage fn.Body
                    let pending' = (calls |> Set.toList) @ rest
                    reachable pending' (Set.add index visited)

        let roots =
            moduleFile.EntryPoint
            :: (moduleFile.Exports |> List.map (fun export -> export.FunctionIndex))

        let liveFunctions = reachable roots Set.empty

        let functions =
            moduleFile.Functions
            |> List.filter (fun fn -> Set.contains fn.Index liveFunctions)

        let _, usedHosts, referencedConstants =
            functions
            |> List.fold
                (fun (calls, hosts, constants) fn ->
                    let functionCalls, functionHosts, functionConstants = instructionUsage fn.Body

                    Set.union calls functionCalls, Set.union hosts functionHosts, Set.union constants functionConstants)
                (Set.empty, Set.empty, Set.empty)

        let usesConsoleReadBridge =
            moduleFile.Hosts
            |> List.exists (fun host ->
                host.Module = "__yenscript"
                && host.Name = "console_read"
                && Set.contains host.Index usedHosts)

        let usesRandomRuntime =
            moduleFile.Hosts
            |> List.exists (fun host ->
                host.Module = "__yenscript"
                && Set.contains host.Index usedHosts
                && (host.Name = "random"
                    || host.Name = "random_int"
                    || host.Name = "random_bits"
                    || host.Name = "seed_random"))

        let hosts =
            moduleFile.Hosts
            |> List.filter (fun host ->
                Set.contains host.Index usedHosts
                || (usesConsoleReadBridge && host.Module = "env" && host.Name = "console_read")
                || (usesRandomRuntime && host.Module = "env" && host.Name = "random_bits"))

        let data =
            moduleFile.Data
            |> List.filter (fun data -> Set.contains data.Offset referencedConstants)

        { moduleFile with
            Hosts = hosts
            Functions = functions
            Data = data
            Debug =
                { Functions =
                    moduleFile.Debug.Functions
                    |> Array.filter (fun functionInfo -> Set.contains functionInfo.DebugFunctionIndex liveFunctions) } }

    /// Stage 4: lower every function body. Functions are lowered independently,
    /// so a type error in one body does not hide errors in the others.
    let private lowerPackages
        (budgets: CompileBudgets)
        (packages: Map<string, WasmPackage>)
        source
        (report: string -> unit)
        (optimization: YenForge.ForgeOptions)
        : Result<WasmModule, Diagnostic list> =
        let checkCancellation () =
            budgets.CancellationToken.ThrowIfCancellationRequested()

        checkCancellation ()

        let validateSyntaxNesting (syntax: CompilationUnit) =
            let syntaxes =
                syntax
                :: (packages
                    |> Map.toList
                    |> List.choose (fun (_, package) ->
                        package.Module |> Option.map (fun moduleInfo -> moduleInfo.Syntax)))

            match syntaxes |> List.tryPick syntaxNestingViolation with
            | Some position ->
                abort "E206" ("Nesting depth exceeds the supported limit of " + string MaxLoweringNesting) position
            | None -> ()

        report "parse"

        Parser.parse source
        |> Result.bind (fun syntax ->
            checkCancellation ()
            validateSyntaxNesting syntax

            match Generics.monomorphize budgets packages syntax with
            | Error diagnostics -> Error diagnostics
            | Ok(packages, syntax) ->
                checkCancellation ()
                let mode = ownershipMode syntax

                let moduleSyntaxes =
                    packages
                    |> Map.toList
                    |> List.choose (fun (_, package) ->
                        package.Module |> Option.map (fun moduleInfo -> moduleInfo.Syntax))

                let allSyntaxes = syntax :: moduleSyntaxes

                match allSyntaxes |> List.tryPick syntaxNestingViolation with
                | Some position ->
                    abort "E206" ("Nesting depth exceeds the supported limit of " + string MaxLoweringNesting) position
                | None -> ()

                let moduleModes =
                    packages
                    |> Map.toList
                    |> List.choose (fun (reference, package) ->
                        package.Module
                        |> Option.map (fun moduleInfo -> reference, defaultArg moduleInfo.Ownership mode))

                let allModes = mode :: (moduleModes |> List.map snd)

                let packages =
                    if List.exists syntaxUsesAom allSyntaxes then
                        packages
                    else
                        packages
                        |> Map.filter (fun reference _ -> reference <> "aom" && reference <> "mom")

                let effectiveSyntax = effectiveSyntaxWithModuleConstants packages syntax
                report "resolve"

                validateManagedReferenceCycles
                    packages
                    syntax
                    (allModes |> List.exists (fun mode -> mode = AutomaticOwnership))
                |> Result.bind (fun () -> validateRecords syntax)
                |> Result.bind (fun () -> validateEnums syntax)
                |> Result.bind (fun () -> findEntry syntax)
                |> Result.bind (fun (functions, main) ->
                    match
                        resolveBindings packages effectiveSyntax, resolveGlobalConstants packages effectiveSyntax
                    with
                    | Error diagnostics, _
                    | _, Error diagnostics -> Error diagnostics
                    | Ok bindings, Ok globalConsts ->
                        resolveFunctionSignatures packages effectiveSyntax functions
                        |> Result.bind (fun signatureMap ->
                            resolvePackageSignatures packages syntax functions.Length
                            |> Result.bind (fun packageSignatures ->
                                let moduleContexts =
                                    packages
                                    |> Map.toList
                                    |> List.choose (fun (reference, package) ->
                                        package.Module |> Option.map (fun moduleInfo -> reference, moduleInfo))
                                    |> List.fold
                                        (fun state (reference, moduleInfo) ->
                                            Result.bind
                                                (fun contexts ->
                                                    let moduleSyntax =
                                                        effectiveSyntaxWithModuleConstants
                                                            packages
                                                            moduleInfo.Syntax

                                                    match
                                                        resolveBindings packages moduleSyntax,
                                                        resolveGlobalConstants packages moduleSyntax
                                                    with
                                                    | Error diagnostics, _
                                                    | _, Error diagnostics -> Error diagnostics
                                                    | Ok moduleBindings, Ok moduleConsts ->
                                                        Ok(
                                                            Map.add
                                                                reference
                                                                (moduleBindings, moduleConsts)
                                                                contexts
                                                        ))
                                                state)
                                        (Ok Map.empty)

                                let packageImportContexts =
                                    packages
                                    |> Map.toList
                                    |> List.choose (fun (reference, package) ->
                                        if package.Module.IsNone && not package.Imports.IsEmpty then
                                            Some(reference, package)
                                        else
                                            None)
                                    |> List.fold
                                        (fun state (reference, package) ->
                                            Result.bind
                                                (fun contexts ->
                                                    match
                                                        resolveBindings packages { Members = package.Imports }
                                                    with
                                                    | Error diagnostics -> Error diagnostics
                                                    | Ok importBindings ->
                                                        Ok(Map.add reference importBindings contexts))
                                                state)
                                        (Ok Map.empty)

                                let resolvedContexts =
                                    match packageImportContexts with
                                    | Error diagnostics -> Error diagnostics
                                    | Ok packageImportContexts ->
                                        moduleContexts
                                        |> Result.map (fun moduleContexts -> packageImportContexts, moduleContexts)

                                resolvedContexts
                                |> Result.bind (fun (packageImportContexts, moduleContexts) ->
                                    let stateDiagnostics = ResizeArray<Diagnostic>()
                                    let nextStateGlobal = ref 0
                                    let stateGlobals = ResizeArray<WasmGlobal>()

                                    let resolveUnitStates unitSyntax unitConsts =
                                        match
                                            resolveStateGlobals
                                                packages
                                                unitSyntax
                                                unitConsts
                                                nextStateGlobal
                                                stateGlobals
                                        with
                                        | Ok states -> states
                                        | Error errors ->
                                            stateDiagnostics.AddRange errors
                                            Map.empty

                                    let mainStateGlobals = resolveUnitStates effectiveSyntax globalConsts

                                    let moduleStateGlobals =
                                        packages
                                        |> Map.toList
                                        |> List.choose (fun (reference, package) ->
                                            package.Module |> Option.map (fun moduleInfo -> reference, moduleInfo))
                                        |> List.map (fun (reference, moduleInfo) ->
                                            let _, moduleConsts = moduleContexts.[reference]

                                            let moduleSyntax =
                                                effectiveSyntaxWithModuleConstants packages moduleInfo.Syntax

                                            reference, resolveUnitStates moduleSyntax moduleConsts)
                                        |> Map.ofList

                                    resolveExports functions
                                    |> Result.bind (fun exports ->
                                        resolveHosts packages effectiveSyntax main.Span.Start
                                        |> Result.bind (fun (hosts, hostMap) ->
                                            report "lower"
                                            let entry, _, _ = signatureMap.["main"]
                                            let loweredFunctions = ResizeArray<WasmFunction>()
                                            let loweredDebug = ResizeArray<DebugFunctionInfo>()
                                            let loweredData = ResizeArray<WasmData>()
                                            let diagnostics = ResizeArray<Diagnostic>()
                                            stateDiagnostics |> Seq.iter diagnostics.Add
                                            let mutable offset = 1024

                                            functions
                                            |> List.iteri (fun index f ->
                                                checkCancellation ()

                                                try
                                                    match
                                                        lowerFunction
                                                            packages
                                                            hostMap
                                                            packageSignatures
                                                            signatureMap
                                                            bindings
                                                            globalConsts
                                                            mainStateGlobals
                                                            None
                                                            mode
                                                            mode
                                                            (uncheckedArithmetic syntax)
                                                            true
                                                            index
                                                            offset
                                                            budgets
                                                            effectiveSyntax
                                                            f
                                                    with
                                                    | Ok(fn, nextOffset, nextData, debugFunction) ->
                                                        loweredFunctions.Add fn
                                                        loweredDebug.Add debugFunction
                                                        loweredData.AddRange nextData
                                                        offset <- nextOffset
                                                    | Error errors -> diagnostics.AddRange errors
                                                with CompilationErrors errors ->
                                                    diagnostics.AddRange errors)

                                            packages
                                            |> Map.toList
                                            |> List.collect (fun (reference, package) ->
                                                package.UserFunctions |> List.map (fun f -> reference, f))
                                            |> List.iter (fun (reference, f) ->
                                                checkCancellation ()
                                                let call, _, _ = packageSignatures.[(reference, f.Name)]
                                                let package = packages.[reference]

                                                let (packageSyntax,
                                                     packageBindings,
                                                     packageGlobalConsts,
                                                     packageStateGlobals,
                                                     packageMode) =
                                                    match package.Module with
                                                    | Some moduleInfo ->
                                                        let moduleAliases, moduleImports, moduleConsts =
                                                            let bindingsForModule, moduleConsts =
                                                                moduleContexts.[reference]

                                                            let aliases, imports = bindingsForModule
                                                            aliases, imports, moduleConsts

                                                        effectiveSyntaxWithModuleConstants
                                                            packages
                                                            moduleInfo.Syntax,
                                                        (moduleAliases, Map.add reference AllNames moduleImports),
                                                        moduleConsts,
                                                        moduleStateGlobals.[reference],
                                                        defaultArg moduleInfo.Ownership mode
                                                    | None ->
                                                        let importAliases, importNames =
                                                            match
                                                                Map.tryFind reference packageImportContexts
                                                            with
                                                            | Some(aliases, imports) -> aliases, imports
                                                            | None -> Map.empty, Map.empty

                                                        { Members = package.Imports },
                                                        (importAliases, Map.add reference AllNames importNames),
                                                        Map.empty,
                                                        Map.empty,
                                                        mode

                                                try
                                                    match
                                                        lowerFunction
                                                            packages
                                                            hostMap
                                                            packageSignatures
                                                            Map.empty
                                                            packageBindings
                                                            packageGlobalConsts
                                                            packageStateGlobals
                                                            (Some reference)
                                                            packageMode
                                                            mode
                                                            (uncheckedArithmetic packageSyntax)
                                                            package.Module.IsSome
                                                            call.Index
                                                            offset
                                                            budgets
                                                            packageSyntax
                                                            f
                                                    with
                                                    | Ok(fn, nextOffset, nextData, debugFunction) ->
                                                        loweredFunctions.Add fn
                                                        loweredDebug.Add debugFunction
                                                        loweredData.AddRange nextData
                                                        offset <- nextOffset
                                                    | Error errors -> diagnostics.AddRange errors
                                                with CompilationErrors errors ->
                                                    diagnostics.AddRange errors)

                                            if diagnostics.Count > 0 then
                                                Error(List.ofSeq diagnostics)
                                            else
                                                let moduleFile =
                                                    { Hosts = hosts
                                                      Functions =
                                                        loweredFunctions
                                                        |> Seq.map (fun function' ->
                                                            if containsGlobalAccess function'.Body then
                                                                function'
                                                            else
                                                                let functionOptimization =
                                                                    match optimization.Level with
                                                                    | YenForge.OptimizationLevel.O2
                                                                    | YenForge.OptimizationLevel.O3 when
                                                                        containsDivision function'.Body
                                                                        ->
                                                                        { optimization with
                                                                            Level =
                                                                                YenForge.OptimizationLevel.O1 }
                                                                    | _ -> optimization

                                                                YenForge.optimizeFunction
                                                                    functionOptimization
                                                                    function')
                                                        |> List.ofSeq
                                                      EntryPoint = entry.Index
                                                      Exports = exports
                                                      Data = List.ofSeq loweredData
                                                      Globals = List.ofSeq stateGlobals
                                                      MemoryPages =
                                                        max 1 (int ((int64 offset + 65535L) / 65536L))
                                                      AutomaticOwnership =
                                                        allModes
                                                        |> List.exists (fun unitMode ->
                                                            unitMode = AutomaticOwnership)
                                                      Warnings = []
                                                      Debug = { Functions = loweredDebug.ToArray() } }

                                                let pruned = pruneUnreachable moduleFile

                                                let strictDiagnostics = StrictAnalysis.validate syntax

                                                let strictErrors =
                                                    strictDiagnostics
                                                    |> List.filter (fun diagnostic ->
                                                        diagnostic.Severity = Severity.Error)

                                                let strictWarnings =
                                                    strictDiagnostics
                                                    |> List.filter (fun diagnostic ->
                                                        diagnostic.Severity = Severity.Warning)

                                                if strictErrors.IsEmpty then
                                                    Ok
                                                        { pruned with
                                                            Warnings = strictWarnings }
                                                else
                                                    Error strictErrors)))))))

    /// Package sources are keyed by the exact source import reference.
    /// The host resolves paths and dependencies; the compiler validates their manifests.
    let private lowerUnchecked
        (budgets: CompileBudgets)
        (sources: Map<string, string>)
        (modules: Map<string, string>)
        (identities: Map<string, string>)
        source
        (report: string -> unit)
        (optimization: YenForge.ForgeOptions)
        =
        let parsed =
            sources
            |> Map.toList
            |> List.map (fun (reference, text) ->
                WasmPackages.parse text
                |> Result.map (fun package ->
                    let identity = Map.tryFind reference identities |> Option.defaultValue reference
                    reference, { package with Identity = identity })
                |> Result.mapError (
                    List.map (fun (diagnostic: Diagnostic) ->
                        { diagnostic with
                            File = diagnostic.File |> Option.orElse (Some reference) })
                ))

        let parsedModules =
            modules
            |> Map.toList
            |> List.map (fun (reference, text) ->
                Parser.parse text
                |> Result.bind (fun syntax -> WasmPackages.fromModule reference syntax)
                |> Result.map (fun package -> reference, { package with Identity = reference })
                |> Result.mapError (
                    List.map (fun (diagnostic: Diagnostic) ->
                        { diagnostic with
                            File = diagnostic.File |> Option.orElse (Some reference) })
                ))

        let errors =
            (parsed @ parsedModules)
            |> List.collect (function
                | Error e -> e
                | _ -> [])

        let overridden =
            WasmPackages.builtinReferences
            |> List.tryFind (fun name -> Map.containsKey name sources || Map.containsKey name modules)

        if not errors.IsEmpty then
            Error errors
        elif overridden.IsSome then
            let name = overridden.Value
            failure "E212" ("The built-in " + name + " package cannot be replaced") { Line = 1; Column = 1 }
        else
            let texts =
                source
                :: ((sources |> Map.values |> Seq.toList) @ (modules |> Map.values |> Seq.toList))

            let references =
                (sources |> Map.keys |> Seq.toList) @ (modules |> Map.keys |> Seq.toList)

            WasmPackages.loadBuiltinsFor texts references
            |> Result.bind (fun builtins ->
                let packages =
                    builtins
                    |> Map.fold
                        (fun acc reference package -> Map.add reference package acc)
                        ((parsed @ parsedModules)
                         |> List.choose (function
                             | Ok p -> Some p
                             | _ -> None)
                         |> Map.ofList)

                let userPackageNames =
                    (parsed @ parsedModules)
                    |> List.choose (function
                        | Ok(_, package) -> Some package.Name
                        | _ -> None)
                    |> Set.ofList

                let packages =
                    packages
                    |> Map.filter (fun reference package ->
                        match reference with
                        | "aom" -> not (Set.contains package.Name userPackageNames)
                        | "mom" -> not (Set.contains package.Name userPackageNames)
                        | _ -> true)

                let packageDiagnostic code message (file: string option) position endPosition =
                    { Severity = Severity.Error
                      Code = code
                      Message = message
                      Position = position
                      EndPosition = endPosition
                      File = file }

                let dependencyDiagnostics =
                    packages
                    |> Map.toList
                    |> List.collect (fun (_, package) ->
                        package.Dependencies
                        |> List.choose (fun dependency ->
                            match Map.tryFind dependency.Reference packages with
                            | None ->
                                Some(
                                    packageDiagnostic
                                        "E212"
                                        ("Missing dependency: " + dependency.Reference)
                                        (Some package.Identity)
                                        dependency.Span.Start
                                        (Some dependency.Span.End)
                                )
                            | Some target when target.Version <> dependency.Version ->
                                Some(
                                    packageDiagnostic
                                        "E212"
                                        ("Dependency version mismatch: "
                                         + dependency.Reference
                                         + " requires "
                                         + dependency.Version
                                         + ", found "
                                         + target.Version)
                                        (Some package.Identity)
                                        dependency.Span.Start
                                        (Some dependency.Span.End)
                                )
                            | _ -> None))
                    |> List.distinct

                let nameConflicts =
                    packages
                    |> Map.toList
                    |> List.map snd
                    |> List.groupBy (fun package -> package.Name)
                    |> List.choose (fun (name, group) ->
                        let distinct =
                            group
                            |> List.map (fun package -> { package with Identity = "" })
                            |> List.distinct

                        if distinct.Length > 1 then
                            let second = group.[1]

                            Some(
                                packageDiagnostic
                                    "E212"
                                    ("Conflicting package manifests with the same name: " + name)
                                    (Some second.Identity)
                                    { Line = 1; Column = 1 }
                                    None
                            )
                        else
                            None)

                let identityConflicts =
                    packages
                    |> Map.toList
                    |> List.groupBy (fun (_, package) -> package.Identity)
                    |> List.choose (fun (identity, group) ->
                        if (group |> List.map snd |> List.distinct |> List.length) > 1 then
                            Some(
                                packageDiagnostic
                                    "E212"
                                    ("Conflicting package sources for identity: " + identity)
                                    (Some identity)
                                    { Line = 1; Column = 1 }
                                    None
                            )
                        else
                            None)

                let reserved =
                    packages
                    |> Map.toList
                    |> List.tryPick (fun (reference, package) ->
                        let declarations =
                            package.Functions
                            @ (package.Objects |> Map.toList |> List.collect snd)
                            @ (package.Types
                               |> Map.toList
                               |> List.collect (fun (_, typ) -> typ.Methods @ typ.Statics))

                        if
                            not (WasmPackages.isBuiltin reference)
                            && (List.contains package.Name WasmPackages.builtinReferences
                                || (declarations |> List.exists (fun f -> f.Module = "__yenscript")))
                        then
                            Some(
                                packageDiagnostic
                                    "E212"
                                    "Reserved built-in namespace cannot be overridden"
                                    (Some package.Identity)
                                    { Line = 1; Column = 1 }
                                    None
                            )
                        else
                            None)

                let rec findCycle active (package: WasmPackage) =
                    package.Dependencies
                    |> List.tryPick (fun dependency ->
                        match Map.tryFind dependency.Reference packages with
                        | None -> None
                        | Some target when Set.contains target.Identity active -> Some(package, dependency, target)
                        | Some target -> findCycle (Set.add package.Identity active) target)

                let cycleDiagnostic =
                    packages
                    |> Map.toList
                    |> List.tryPick (fun (_, package) -> findCycle Set.empty package)
                    |> Option.map (fun (package, dependency, target) ->
                        packageDiagnostic
                            "E212"
                            ("Cyclic package dependency: " + package.Name + " -> " + target.Name)
                            (Some package.Identity)
                            dependency.Span.Start
                            (Some dependency.Span.End))

                let diagnostics =
                    dependencyDiagnostics
                    @ nameConflicts
                    @ identityConflicts
                    @ (reserved |> Option.toList)
                    @ (cycleDiagnostic |> Option.toList)

                if not diagnostics.IsEmpty then
                    Error diagnostics
                else
                    try
                        lowerPackages budgets packages source report optimization
                    with CompilationErrors diagnostics ->
                        Error diagnostics)

    let private lowerWithPackagesCore
        (budgets: CompileBudgets)
        (sources: Map<string, string>)
        (modules: Map<string, string>)
        (identities: Map<string, string>)
        source
        (report: string -> unit)
        (optimization: YenForge.ForgeOptions)
        =
        budgets.CancellationToken.ThrowIfCancellationRequested()
        let sourceBytes = Encoding.UTF8.GetByteCount(source: string)

        let packageBytes =
            (sources
             |> Map.fold (fun total _ (text: string) -> total + Encoding.UTF8.GetByteCount text) 0)
            + (modules
               |> Map.fold (fun total _ (text: string) -> total + Encoding.UTF8.GetByteCount text) 0)

        if sourceBytes > budgets.MaxSourceBytes then
            failure
                "E206"
                ("Source file exceeds the limit of "
                 + string budgets.MaxSourceBytes
                 + " UTF-8 bytes")
                { Line = 1; Column = 1 }
        elif packageBytes > budgets.MaxPackageBytes then
            failure
                "E206"
                ("Package and module sources exceed the limit of "
                 + string budgets.MaxPackageBytes
                 + " UTF-8 bytes in total")
                { Line = 1; Column = 1 }
        else
            lowerUnchecked budgets sources modules identities source report optimization

    let lowerWithPackages (sources: Map<string, string>) source =
        lowerWithPackagesCore CompileBudgets.Default sources Map.empty Map.empty source ignore YenForge.defaultOptions

    /// Same as lowerWithPackages, reporting the frontend stage names as they start.
    let lowerWithPackagesProgress (sources: Map<string, string>) source report =
        lowerWithPackagesCore CompileBudgets.Default sources Map.empty Map.empty source report YenForge.defaultOptions

    let lowerWithPackagesAndModules (sources: Map<string, string>) (modules: Map<string, string>) source =
        lowerWithPackagesCore CompileBudgets.Default sources modules Map.empty source ignore YenForge.defaultOptions

    let lowerWithPackagesAndModulesProgress
        (sources: Map<string, string>)
        (modules: Map<string, string>)
        source
        report
        =
        lowerWithPackagesCore CompileBudgets.Default sources modules Map.empty source report YenForge.defaultOptions

    let lowerWithPackageIdentities (sources: Map<string, string>) (identities: Map<string, string>) source =
        lowerWithPackagesCore CompileBudgets.Default sources Map.empty identities source ignore YenForge.defaultOptions

    let lowerWithPackageIdentitiesAndModules
        (sources: Map<string, string>)
        (modules: Map<string, string>)
        (identities: Map<string, string>)
        source
        =
        lowerWithPackagesCore CompileBudgets.Default sources modules identities source ignore YenForge.defaultOptions

    /// Exposes typed IR for tests and embedders without invoking tools or performing I/O.
    let lower source = lowerWithPackages Map.empty source

    /// Lowers typed IR with an explicit YenForge optimization level.
    let lowerWithOptions (options: YenForge.ForgeOptions) source =
        lowerWithPackagesCore CompileBudgets.Default Map.empty Map.empty Map.empty source ignore options

    let compileWithPackages sources source =
        lowerWithPackages sources source |> Result.map WasmEmitter.emit

    let compileWithPackagesAndModules (sources: Map<string, string>) (modules: Map<string, string>) source =
        lowerWithPackagesAndModules sources modules source
        |> Result.map WasmEmitter.emit

    let compileWithPackageIdentitiesAndModules
        (sources: Map<string, string>)
        (modules: Map<string, string>)
        (identities: Map<string, string>)
        source
        =
        lowerWithPackageIdentitiesAndModules sources modules identities source
        |> Result.map WasmEmitter.emit

    /// Compiles and reports frontend stages: parse, resolve, lower, emit.
    let compileWithPackagesProgress (sources: Map<string, string>) source (report: string -> unit) =
        lowerWithPackagesCore CompileBudgets.Default sources Map.empty Map.empty source report YenForge.defaultOptions
        |> Result.map (fun ir ->
            report "emit"
            WasmEmitter.emit ir)

    let compileWithPackagesAndModulesProgress
        (sources: Map<string, string>)
        (modules: Map<string, string>)
        source
        (report: string -> unit)
        =
        lowerWithPackagesCore CompileBudgets.Default sources modules Map.empty source report YenForge.defaultOptions
        |> Result.map (fun ir ->
            report "emit"
            WasmEmitter.emit ir)

    let compileWithPackageIdentitiesAndModulesProgress
        (sources: Map<string, string>)
        (modules: Map<string, string>)
        (identities: Map<string, string>)
        source
        (report: string -> unit)
        =
        lowerWithPackagesCore CompileBudgets.Default sources modules identities source report YenForge.defaultOptions
        |> Result.map (fun ir ->
            report "emit"
            WasmEmitter.emit ir)

    /// Compiles WAT and also returns non-fatal diagnostics (unused locals/imports).
    let compileWithPackageIdentitiesAndModulesProgressWithWarnings
        (sources: Map<string, string>)
        (modules: Map<string, string>)
        (identities: Map<string, string>)
        source
        (report: string -> unit)
        =
        lowerWithPackagesCore CompileBudgets.Default sources modules identities source report YenForge.defaultOptions
        |> Result.map (fun ir ->
            report "emit"
            WasmEmitter.emit ir, ir.Warnings)

    /// Compiles with host-supplied budgets/cancellation and returns debug metadata.
    let compileWithPackageIdentitiesAndModulesProgressWithWarningsAndDebug
        (budgets: CompileBudgets)
        (sources: Map<string, string>)
        (modules: Map<string, string>)
        (identities: Map<string, string>)
        source
        (report: string -> unit)
        =
        lowerWithPackagesCore budgets sources modules identities source report YenForge.defaultOptions
        |> Result.map (fun ir ->
            report "emit"
            let wat = WasmEmitter.emit ir
            let remap = WasmEmitter.functionIndexRemap wat
            wat, ir.Warnings, DebugInfo.remapFunctionIndices remap ir.Debug)

    /// Convenience entry point for embedders testing budgets and cancellation.
    let compileWithBudgets (budgets: CompileBudgets) source =
        lowerWithPackagesCore budgets Map.empty Map.empty Map.empty source ignore YenForge.defaultOptions
        |> Result.map WasmEmitter.emit

    let compile source = compileWithPackages Map.empty source
