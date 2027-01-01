namespace Yenscript.Core

/// Machine types are independent of source types and their reference layouts.
[<RequireQualifiedAccess>]
type ValType =
    | I32
    | F32

type WasmLocal = { Index: int; mutable Type: ValType }

type FuncSig =
    { Parameters: ValType list
      Results: ValType list }

type WasmCall = { Index: int; Signature: FuncSig }

[<RequireQualifiedAccess>]
type WasmConstant =
    | I32 of int
    | F32 of single

    member this.Type =
        match this with
        | I32 _ -> ValType.I32
        | F32 _ -> ValType.F32

/// Machine numeric semantics; the emitter selects the machine opcode by ValType.
[<RequireQualifiedAccess>]
type NumericOp =
    | Add
    | Subtract
    | Multiply
    | CheckedAdd
    | CheckedSubtract
    | CheckedMultiply
    | CheckedUnsignedAdd
    | CheckedUnsignedSubtract
    | CheckedUnsignedMultiply
    | SaturatingAddSigned
    | SaturatingSubtractSigned
    | SaturatingMultiplySigned
    | SaturatingAddUnsigned
    | SaturatingSubtractUnsigned
    | SaturatingMultiplyUnsigned
    | Divide
    | Remainder
    | UnsignedDivide
    | UnsignedRemainder
    | Equal
    | NotEqual
    | LessThan
    | GreaterThan
    | LessOrEqual
    | GreaterOrEqual
    | UnsignedLessThan
    | UnsignedLessOrEqual
    | UnsignedGreaterOrEqual
    | UnsignedGreaterThan
    | BitwiseOr
    | BitwiseAnd
    | BitwiseXor
    | ShiftLeft
    | ShiftRight
    | UnsignedShiftRight
    | IsZero
    | Negate

type WasmGlobal =
    { Index: int
      Name: string
      Type: ValType
      Initial: WasmConstant }

type WasmInstruction =
    | SourcePoint of SourceSpan
    /// Marks the source file for subsequent `SourcePoint` instructions in a function.
    | SourceFile of string
    | Constant of WasmConstant
    | LocalGet of WasmLocal
    | LocalSet of WasmLocal
    | LocalTee of WasmLocal
    | GlobalGet of WasmGlobal
    | GlobalSet of WasmGlobal
    | Numeric of operandType: ValType * operation: NumericOp
    /// Bit-preserving numeric conversion between i32 and f32.
    | Reinterpret of sourceType: ValType * targetType: ValType
    | Drop of ValType
    | FunctionCall of WasmCall
    | HostFunctionCall of WasmCall
    | FunctionReturn of ValType option
    | Unreachable
    /// Bytewise equality of two UTF-8 string descriptors; pushes i32 0/1.
    | StringEqual
    | NewTable of temporaryLocal: WasmLocal * elementType: ValType * elements: WasmInstruction list list
    | NewManagedTable of temporaryLocal: WasmLocal * elementType: ValType * elements: WasmInstruction list list
    /// Flat record payload: one 4-byte slot per field, no descriptor header.
    | NewRecord of temporaryLocal: WasmLocal * fields: (ValType * WasmInstruction list) list
    | NewManagedRecord of temporaryLocal: WasmLocal * fields: (ValType * WasmInstruction list) list
    /// Flat table of records: [length][inline element fields...].
    | NewRecordTable of
        temporaryLocal: WasmLocal *
        fieldTypes: ValType list *
        elements: (ValType * WasmInstruction list) list list
    | NewManagedRecordTable of
        temporaryLocal: WasmLocal *
        fieldTypes: ValType list *
        elements: (ValType * WasmInstruction list) list list
    | ManagedRetain
    | ManagedIsUnique
    | ManagedDec
    | ManagedRelease
    | ManagedFree
    | Load of valueType: ValType * byteOffset: int
    | LoadNonNull of valueType: ValType * byteOffset: int
    | Store of valueType: ValType * byteOffset: int
    | TableGet of elementType: ValType
    | TableSet of elementType: ValType
    /// Bounds-checked table read/write from already-materialized locals.
    | TableGetInline of tableLocal: WasmLocal * indexLocal: WasmLocal * elementType: ValType
    | TableSetInline of tableLocal: WasmLocal * indexLocal: WasmLocal * valueLocal: WasmLocal * elementType: ValType
    | TableGetInlineNonNull of tableLocal: WasmLocal * indexLocal: WasmLocal * elementType: ValType
    | TableSetInlineNonNull of
        tableLocal: WasmLocal *
        indexLocal: WasmLocal *
        valueLocal: WasmLocal *
        elementType: ValType
    | TableGetInlineUnchecked of tableLocal: WasmLocal * indexLocal: WasmLocal * elementType: ValType
    | TableSetInlineUnchecked of
        tableLocal: WasmLocal *
        indexLocal: WasmLocal *
        valueLocal: WasmLocal *
        elementType: ValType
    | TableGrow of elementSize: int
    | TableRemove of elementSize: int
    | TableCopyPayload of elementSize: int
    | SliceCreateAuto of elementSize: int
    | SliceCreateManual of elementSize: int
    | SliceRelease of elementSize: int
    | TableResize of elementSize: int
    | TableFreePayload of elementSize: int
    | IfBlock of WasmInstruction list * WasmInstruction list
    | IfValue of resultType: ValType * thenBody: WasmInstruction list * elseBody: WasmInstruction list
    | WhileBlock of condition: WasmInstruction list * body: WasmInstruction list
    /// Relative branch depth to the enclosing loop's break/continue target.
    | LoopBreak of depth: int
    | LoopContinue of depth: int
    /// A `for` loop; the step runs after the body even when the body continues.
    | ForBlock of condition: WasmInstruction list * body: WasmInstruction list * step: WasmInstruction list

type WasmData = { Offset: int; Bytes: byte array }

/// A source `export fn`, exposed to the host by name. Indices count imported
/// functions first, like the WASM function index space.
type WasmExport = { Name: string; FunctionIndex: int }

type WasmFunction =
    { Index: int
      Name: string
      Signature: FuncSig
      Body: WasmInstruction list
      Locals: WasmLocal list }

type WasmHostImport =
    {
        Index: int
        Module: string
        Name: string
        /// Signature called by generated code (string descriptors remain references).
        Signature: FuncSig
        /// Actual external import signature (UTF-8 arguments expand to ptr/len).
        ImportSignature: FuncSig
        StringParameters: Set<int>
    }

type WasmModule =
    { Hosts: WasmHostImport list
      Functions: WasmFunction list
      EntryPoint: int
      Exports: WasmExport list
      Data: WasmData list
      Globals: WasmGlobal list
      MemoryPages: int
      AutomaticOwnership: bool
      Warnings: Diagnostic list
      Debug: WasmDebugInfo }
