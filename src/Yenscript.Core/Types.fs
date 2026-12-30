namespace Yenscript.Core

/// Internal record-shaped encoding for compile-time tagged unions.
module VariantEncoding =
    [<Literal>]
    let LayoutPrefix = "$variant$"

    [<Literal>]
    let CasePrefix = "$variant_case$"

    let layoutName variantName = LayoutPrefix + variantName

    let caseRecordName variantName caseName =
        CasePrefix + variantName + "$" + caseName

    let isLayoutName (name: string) = name.StartsWith(LayoutPrefix)
    let isCaseName (name: string) = name.StartsWith(CasePrefix)

    let layoutVariant (name: string) =
        if isLayoutName name then
            Some(name.Substring(LayoutPrefix.Length))
        else
            None

    let caseParts (name: string) =
        if isCaseName name then
            let rest = name.Substring(CasePrefix.Length)

            match rest.Split('$') with
            | [| variantName; caseName |] -> Some(variantName, caseName)
            | _ -> None
        else
            None

/// Internal record-shaped encoding for user-declared error types.
module ErrorEncoding =
    [<Literal>]
    let LayoutPrefix = "$error$"

    let layoutName (errorName: string) = LayoutPrefix + errorName

    let isErrorName (name: string) = name.StartsWith(LayoutPrefix)

    let typeName (name: string) =
        if isErrorName name then
            Some(name.Substring(LayoutPrefix.Length))
        else
            None

/// A resolved source type. Unlike `TypeRef` (syntax), package types are nominal
/// and qualified by the package's declared name, not by the file it came from.
[<RequireQualifiedAccess>]
type Ty =
    | Int
    | UInt
    | Bool
    | Float
    | String
    | Void
    | Table of element: Ty
    | Map of key: Ty * value: Ty
    | Set of element: Ty
    | Option of element: Ty
    | Slice of element: Ty
    | Result of ok: Ty * error: Ty
    | Native of package: string * name: string
    | Enum of package: string * name: string
    | UserEnum of name: string
    /// User-declared record (struct); a reference to a flat field payload.
    | Record of name: string
    | Unit of name: string * baseType: Ty * dimensions: Map<string, int>
    /// Element type of an empty table literal. Never valid in a declaration.
    | Unknown
    /// Type of the null literal. Never valid in a declaration.
    | Null

module Ty =
    /// Optional chaining flattens an already-optional field/method result
    /// instead of producing nested `option<option<T>>` values.
    let flattenOption (ty: Ty) =
        match ty with
        | Ty.Option _ -> ty
        | _ -> Ty.Option ty

    let unitBinaryOperation (op: string) (left: Ty) (right: Ty) =
        match left, right with
        | Ty.Unit(leftName, leftBase, leftDimensions), Ty.Unit(_, rightBase, rightDimensions) when leftBase = rightBase ->
            match op with
            | "+"
            | "-" when leftDimensions = rightDimensions -> Some left
            | "*"
            | "/" ->
                let dimensions =
                    if op = "*" then
                        (leftDimensions, rightDimensions)
                        ||> Map.fold (fun state key value ->
                            Map.add key ((defaultArg (Map.tryFind key state) 0) + value) state)
                    else
                        (leftDimensions, rightDimensions)
                        ||> Map.fold (fun state key value ->
                            Map.add key ((defaultArg (Map.tryFind key state) 0) - value) state)

                let normalized = dimensions |> Map.filter (fun _ value -> value <> 0)

                if normalized.IsEmpty then
                    Some leftBase
                else
                    Some(Ty.Unit("", leftBase, normalized))
            | _ -> None
        | _ -> None

    /// Diagnostic rendering is kept identical to the previous string encoding.
    let rec format (ty: Ty) =
        match ty with
        | Ty.Int -> "int"
        | Ty.UInt -> "uint"
        | Ty.Bool -> "bool"
        | Ty.Float -> "float"
        | Ty.String -> "string"
        | Ty.Void -> "void"
        | Ty.Table element -> "table<" + format element + ">"
        | Ty.Map(key, value) -> "map<" + format key + ", " + format value + ">"
        | Ty.Set element -> "set<" + format element + ">"
        | Ty.Option element -> "option<" + format element + ">"
        | Ty.Slice element -> "slice<" + format element + ">"
        | Ty.Result(ok, error) -> "result<" + format ok + ", " + format error + ">"
        | Ty.Native(package, name) -> "native:" + package + "." + name
        | Ty.Enum(package, name) -> "enum:" + package + "." + name
        | Ty.UserEnum name -> "enum:" + name
        | Ty.Record name when VariantEncoding.isLayoutName name ->
            "variant:" + defaultArg (VariantEncoding.layoutVariant name) name
        | Ty.Record name when VariantEncoding.isCaseName name ->
            match VariantEncoding.caseParts name with
            | Some(variantName, caseName) -> "variant:" + variantName + "." + caseName
            | None -> "record:" + name
        | Ty.Record name when ErrorEncoding.isErrorName name -> "error:" + defaultArg (ErrorEncoding.typeName name) name
        | Ty.Record name -> "record:" + name
        | Ty.Unit(name, _, _) when name = "" -> "unit<anonymous>"
        | Ty.Unit(name, _, _) -> "unit:" + name
        | Ty.Unknown -> "?"
        | Ty.Null -> "null"

    /// Assignment/call compatibility. `Unknown` is only produced for the element
    /// type of an empty table literal, and only as the actual type; `Null` is
    /// only compatible with tables and opaque native handles.
    let rec compatible (expected: Ty) (actual: Ty) =
        expected = actual
        || actual = Ty.Unknown
        || (expected = Ty.UInt && actual = Ty.Int)
        || (match expected, actual with
            | Ty.Record expectedName, Ty.Record actualName ->
                match VariantEncoding.layoutVariant expectedName, VariantEncoding.caseParts actualName with
                | Some expectedVariant, Some(actualVariant, _) -> expectedVariant = actualVariant
                | _ -> false
            | _ -> false)
        || (match expected, actual with
            | Ty.Unit(_, expectedBase, expectedDimensions), Ty.Unit(_, actualBase, actualDimensions) ->
                expectedBase = actualBase && expectedDimensions = actualDimensions
            | _ -> false)
        || (actual = Ty.Null
            && (match expected with
                | Ty.Table _
                | Ty.Native _
                | Ty.Record _ -> true
                | _ -> false))
        || (match expected, actual with
            | Ty.Table(Ty.Record _), Ty.Table Ty.Null -> false
            | Ty.Table expectedElement, Ty.Table actualElement -> compatible expectedElement actualElement
            | Ty.Map(expectedKey, expectedValue), Ty.Map(actualKey, actualValue) ->
                compatible expectedKey actualKey && compatible expectedValue actualValue
            | Ty.Set expectedElement, Ty.Set actualElement -> compatible expectedElement actualElement
            | Ty.Option expectedElement, Ty.Option actualElement -> compatible expectedElement actualElement
            | Ty.Slice expectedElement, Ty.Slice actualElement -> compatible expectedElement actualElement
            | Ty.Result(expectedOk, expectedError), Ty.Result(actualOk, actualError) ->
                compatible expectedOk actualOk && compatible expectedError actualError
            | _ -> false)

    /// Splits the value carried through the postfix `?` operator. Result
    /// propagation also carries the error type; option propagation does not.
    let tryPropagate (ty: Ty) =
        match ty with
        | Ty.Result(ok, error) -> Some(ok, Some error)
        | Ty.Option payload -> Some(payload, None)
        | _ -> None
