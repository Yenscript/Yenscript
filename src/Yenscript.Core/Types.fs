namespace Yenscript.Core

/// A resolved source type. Unlike `TypeRef` (syntax), package types are nominal
/// and qualified by the package's declared name, not by the file it came from.
[<RequireQualifiedAccess>]
type Ty =
    | Int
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
    /// Element type of an empty table literal. Never valid in a declaration.
    | Unknown
    /// Type of the null literal. Never valid in a declaration.
    | Null

module Ty =
    /// Diagnostic rendering is kept identical to the previous string encoding.
    let rec format (ty: Ty) =
        match ty with
        | Ty.Int -> "int"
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
        | Ty.Record name -> "record:" + name
        | Ty.Unknown -> "?"
        | Ty.Null -> "null"

    /// Assignment/call compatibility. `Unknown` is only produced for the element
    /// type of an empty table literal, and only as the actual type; `Null` is
    /// only compatible with tables and opaque native handles.
    let rec compatible (expected: Ty) (actual: Ty) =
        expected = actual
        || actual = Ty.Unknown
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
