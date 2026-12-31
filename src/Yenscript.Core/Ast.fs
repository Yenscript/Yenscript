namespace Yenscript.Core

/// End is exclusive; positions are one-based.
type SourceSpan = { Start: Position; End: Position }

type TypeRef =
    | NamedType of path: string list
    /// `Box<int>`: explicit type arguments for a user generic type.
    | AppliedType of path: string list * arguments: TypeRef list
    | TableType of elementType: TypeRef
    | MapType of keyType: TypeRef * valueType: TypeRef
    | SetType of elementType: TypeRef
    | OptionType of elementType: TypeRef
    | ResultType of okType: TypeRef * errorType: TypeRef
    | SliceType of elementType: TypeRef

type DaoOperation =
    | Read
    | Write
    | Append
    | Remove
    | Resize
    | Iterate
    | ForEach
    | Filter
    | Find
    | Slice
    | Copy
    | UnknownOperation of string

type DaoAdviceKind =
    | Before
    | After
    | AfterReturning
    | AfterThrowing
    | Around

type Expr = { Kind: ExprKind; Span: SourceSpan }

and ExprKind =
    | Integer of int
    /// An integer literal that does not fit signed 32-bit `int` but fits `uint`.
    | UnsignedInteger of uint32
    | Float of single
    | Text of string
    | Boolean of bool
    | Null
    | Name of string
    | Member of receiver: Expr * name: string
    /// `expr.?field`: optional field/property access on `option<T>`.
    | OptionalMember of receiver: Expr * name: string
    | Call of callee: Expr * arguments: Expr list
    /// `callee::<T>(args)` or `Type<...> { ... }` before monomorphization.
    | TypeApplication of target: Expr * typeArguments: TypeRef list
    | ColonCall of receiver: Expr * name: string * arguments: Expr list
    /// `expr:?Method(args)`: optional method call on `option<T>`.
    | OptionalColonCall of receiver: Expr * name: string * arguments: Expr list
    /// `table[start..end]`, `table[start..=end]`, `table[..end]`, `table[..=end]`,
    /// `table[start..]`, and `table[..]`. A missing bound means the table edge.
    | RangeSlice of receiver: Expr * startIndex: Expr option * endIndex: Expr option * inclusive: bool
    | Table of elements: Expr list
    | Binary of operator: string * left: Expr * right: Expr
    | Unary of operator: string * operand: Expr
    /// `$"text {expression}"`; scalar holes are stringified via `convert`.
    | Interpolated of parts: InterpolationPart list
    /// `if (cond) expr else expr`; both branches are expressions and `else` is required.
    | IfExpression of condition: Expr * thenValue: Expr * elseValue: Expr
    /// `switch (x) { 1 => expr, else => expr }`; `else` is required unless an enum is exhaustive.
    | SwitchExpression of discriminant: Expr * cases: SwitchCase<Expr> list * defaultArm: Expr option
    /// `Vec2 { x: 1.0, y: 2.0 }` — record construction with named fields.
    | RecordLiteral of name: string * fields: (string * Expr) list
    /// `\x: int, y: int => expression`; parameter types are mandatory.
    | Lambda of parameters: (string * TypeRef) list * body: Expr
    /// Compile-time intrinsic such as `#sizeof(T)` or `#hasField(T, "x")`.
    | Intrinsic of name: string * typeArgument: TypeRef option * nameArgument: string option
    /// `|> Variant` shorthand inside a switch arm.
    | PipeVariant of name: string
    /// `#label: { statements }`; `break #label value` supplies its value.
    | LabeledBlock of label: string * body: Statement list
    /// Explicit DAOP contract reset at an expression/call boundary.
    | DaoReset of table: Expr * aspectName: string
    /// Postfix error propagation: `expr?` unwraps `ok`/`some` and returns
    /// `err`/`none` from the current function.
    | ErrorPropagation of expression: Expr
    /// `expr ?? fallback`: use the payload on `some`/`ok` and evaluate the
    /// fallback only for `none`/`err`.
    | Coalesce of left: Expr * fallback: Expr
    /// `expr orelse { ... }`: execute the fallback control body only for
    /// `none`/`err`; the body must transfer execution via return/break/continue.
    | OrElseControl of left: Expr * fallbackBody: Statement list

and SwitchCase<'arm> =
    { Values: Expr list
      Arm: 'arm
      Span: SourceSpan }

and InterpolationPart =
    | LiteralPart of string
    | HolePart of Expr

and Statement =
    { Kind: StatementKind
      Span: SourceSpan }

and StatementKind =
    | Variable of name: string * variableType: TypeRef * initialValue: Expr option
    /// `const name: type = value;` — immutable binding; the initializer is required.
    | Constant of name: string * variableType: TypeRef * initialValue: Expr
    | Assignment of target: Expr * value: Expr
    /// `target op= value`; arithmetic is int-only.
    | CompoundAssignment of target: Expr * operator: string * value: Expr
    | ExpressionStatement of Expr
    /// `defer { ... }` — lowered at every lexical exit of the enclosing block.
    | Defer of Statement list
    | Return of Expr option
    | If of condition: Expr * thenBody: Statement list * elseBody: Statement list
    | While of condition: Expr * body: Statement list
    | For of initializer: Statement * condition: Expr * increment: Statement * body: Statement list
    /// `for (name in start..end)` / `for (name in start..=end)`; the loop
    /// variable is an immutable binding over the range's integer/unit type.
    | ForRange of name: string * startValue: Expr * finishValue: Expr * inclusive: bool * body: Statement list
    | Break
    | Continue
    /// `break #label [value]`; value is required when the label names a block.
    | BreakLabel of label: string * value: Expr option
    /// `continue #label`.
    | ContinueLabel of label: string
    /// `#label: for/while ...`; labels a loop without adding another AST node.
    | Labeled of label: string * statement: Statement
    /// `for (const item: T in collection) { ... }`; retained as an AST node so
    /// DAOP can weave the Iterate operation around the whole loop.
    | ForIn of itemName: string * itemType: TypeRef * collection: Expr * body: Statement list
    /// Internal DAOP node inserted by the compiler immediately before lowering.
    | DaoWrapped of tableName: string * operation: DaoOperation * statement: Statement
    /// `switch (x) { 1 => { ... }, else => { ... } }`; arms are statement blocks.
    | Switch of discriminant: Expr * cases: SwitchCase<Statement list> list * defaultBody: Statement list option

type FunctionParameter =
    { Name: string
      Type: TypeRef
      Dao: DaoBinding option
      Span: SourceSpan }

and DaoBinding =
    | DaoAspectName of name: string
    | DaoAspectList of names: string list
    | DaoGroup of aspectName: string * operations: (string * DaoOperation * SourceSpan) list * selection: bool
    | DaoAdd of left: DaoBinding * aspectName: string
    | DaoRemove of left: DaoBinding * aspectName: string
    | DaoConditional of left: DaoBinding * condition: Expr
    | DaoUnionTarget of left: DaoBinding * target: string * span: SourceSpan

and DaoAdvice =
    { AdviceKind: DaoAdviceKind
      Operation: DaoOperation
      Body: Statement list
      Span: SourceSpan }

and DaoAspect =
    { Name: string
      TargetType: TypeRef option
      Advices: DaoAdvice list
      Span: SourceSpan }

type FunctionDeclaration =
    {
        Name: string
        TypeParameters: string list
        /// `export fn` exposes the function to the host as a WASM export.
        IsExported: bool
        Parameters: FunctionParameter list
        ReturnType: TypeRef
        Body: Statement list
        Span: SourceSpan
    }

type OwnershipMode =
    | ManualOwnership
    | AutomaticOwnership

type TopLevel =
    | OwnershipDirective of mode: OwnershipMode * span: SourceSpan
    | UncheckedArithmeticDirective of span: SourceSpan
    | UncheckedTablesDirective of span: SourceSpan
    | State of StateDeclaration
    | UsingPackage of packageName: string * alias: string option * span: SourceSpan
    | UsingModule of moduleName: string * alias: string option * span: SourceSpan
    | ImportAll of packageName: string * span: SourceSpan
    | ImportNames of packageName: string * names: (string * SourceSpan) list * span: SourceSpan
    | Function of FunctionDeclaration
    | Statement of Statement
    | Record of RecordDeclaration
    /// User-declared named error type; fields follow record layout rules.
    | ErrorDeclaration of RecordDeclaration
    | Enum of EnumDeclaration
    | Variant of VariantDeclaration
    | Unit of UnitDeclaration
    | Aspect of DaoAspect

and RecordDeclaration =
    { Name: string
      TypeParameters: string list
      Fields: (string * TypeRef) list
      Span: SourceSpan }

and StateDeclaration =
    { Name: string
      Type: TypeRef
      Initial: Expr
      Span: SourceSpan }

and EnumDeclaration =
    { Name: string
      TypeParameters: string list
      Cases: string list
      Span: SourceSpan }

and VariantCase =
    { Name: string
      Fields: (string * TypeRef) list
      Span: SourceSpan }

and VariantDeclaration =
    { Name: string
      TypeParameters: string list
      Cases: VariantCase list
      Span: SourceSpan }

and UnitExpr =
    | UnitBase of string
    | UnitReference of string
    | UnitMultiply of UnitExpr * UnitExpr
    | UnitDivide of UnitExpr * UnitExpr

and UnitDeclaration =
    { Name: string
      Definition: UnitExpr
      Span: SourceSpan }

type CompilationUnit = { Members: TopLevel list }
