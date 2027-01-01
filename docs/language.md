# Yenscript language reference

## Units and dimensions

`unit` declares a nominal primitive wrapper with optional derived dimensions:

```yenscript
unit PlayerId = int;
unit Quantity = uint;
unit Meter = float;
unit Second = float;
unit Velocity = Meter / Second;
unit Acceleration = Meter / (Second * Second);
```

Construction and explicit unwrap are zero-cost no-ops in Wasm IR:

```yenscript
const id: PlayerId = PlayerId(10);
const speed: Velocity = Meter(10.0) / Second(2.0);
const meters: int = int(id);
```

Nominal wrappers are not implicitly interchangeable with bare `int`/`uint`/`float`
or other units. Unit bases may be `int`, `uint`, or `float`; `uint`-based units
use unsigned arithmetic and comparisons. `+`/`-` require equal units; `*`/`/` combine normalized dimension
maps, and empty dimensions collapse back to the base primitive. Cyclic unit
declarations and cyclic managed references under AOM report
`E028`. Units have the same `i32`/`f32` machine
representation as their base primitive and emit no wrapper instructions.
Units declared in `.ys` modules and `.ysp` packages can be imported with
`from alias import *;` or `from alias import Name;`; imported constructors and
explicit unwraps remain zero-cost.

## Tagged unions (`variant`)

`variant` declares a compile-time tagged union in addition to `enum`; unlike
`enum`, each case may declare its own named fields:

```yenscript
variant EntityState {
    Idle,
    Moving { speed: float; direction: float; },
    Dead
}

const entityState: EntityState = Moving { speed: 1.5, direction: 2.0 };
```

Values use a flat compile-time layout (tag + payload slots); there is no runtime
type metadata or dynamic dispatch. Switch exhaustiveness knows every case.
Fields may have any non-void type, including units, strings, tables, records,
custom errors, and other variants. Value semantics, managed retains/releases,
and record copies apply to those fields like ordinary record fields. Switch
lowering loads a variant tag once per switch and, for an exhaustive switch
without `else`, uses the final remaining case without another comparison.
Inside a `switch` arm introduced with `|> Case`, the discriminant is narrowed to
that case and only its fields may be read:

```yenscript
switch (entityState) {
    |> Moving => { const speed: float = entityState.speed; },
    |> Idle => { },
    |> Dead => { }
}
```

Reading a field not present in the selected case is rejected statically, as is
accessing fields on an unnarrowed variant value.
Variant declarations are importable across modules and packages like other
top-level types, and imported cases participate in switch narrowing and
exhaustiveness checks.

Yenscript is a statically typed language that compiles to core WebAssembly through WAT
and WABT. This document describes the source language. See also:

- [Built-in packages](builtin-packages.md) for `system`, `math`, `json`, `encoding`, `text`, `collections`, `testing`, `csv`, `config`, `operating_system`, and `table<T>`;
- [Packages](packages.md) for `.ysp` manifests, package resolution, and package code;
- [Embedding](embedding.md) for the WebAssembly ABI, metadata, and hosts.

## A first program

```yenscript
using package system;
from system import *;

fn twice(value: int): int {
    return value * 2;
}

fn main() {
    var value: int = twice(21);
    console:print(convert:intToString(value));
}
```

## Program structure

A source file is a compilation unit containing package imports, top-level records,
error declarations, compile-time constants, module state declarations, and
top-level function declarations. Top-level items may appear in any order, except
that a package must be
registered with `using package` before a `from ... import *;` for it.

- Exactly one `fn main()` is required. It takes no arguments and returns `void`;
  `: void` may be written explicitly or omitted.
- Executable statements are not allowed at top level (`E200`); top-level `const`
  declarations are the exception. They declare compile-time constants of type `int`,
  `uint`, `float`, `bool`, or `string`, must use a compile-time constant expression, and may
  reference other top-level constants in any declaration order. They are visible in
  every function and cannot be assigned (`E218`).
- Functions may call functions declared later in the file; mutual recursion and direct
  recursion are supported.

## Modules

Ordinary `.ys` files can be imported as modules. Paths are resolved relative to the
importing file, in the same way as package paths:

```yenscript
using module "lib/geometry.ys" as geometry;
from geometry import *;

fn main() {
    const p: Point = Point { x: 3, y: 4 };
    console:print(convert:intToString(geometry:pointSum(p)));
    console:print(convert:intToString(pointSum(p)));
}
```

`using module` only registers the alias. `from <alias> import name;` imports just
that function, record, enum, variant, unit, or constant; `from <alias> import *;` imports all
declarations. Imported names work both unqualified and qualified
(`geometry:pointSum(...)`); `using` alone exposes no names. A module declares
functions, records, enums, variants, units, top-level constants, and module-local
state, and may itself use packages and other modules. It does not need a `main` function;
the executing file must still provide the single `fn main()` entry point. Module
files may not contain executable top-level statements.
- Each call has fresh local variables. There are no nested functions, closures,
  lambdas, function values, or overloads.
- By default the module exports `_start`, `memory`, `alloc`, and `free`. `_start` invokes
  `main`; the host invokes it once. There is no WebAssembly start section.
- `export fn` additionally exposes a function to the host under its own name.
- A file with package imports is self-contained; imports do not leak into other files.

## Module state

A `.ys` source file may declare mutable scalar state at top level. The state is
private to that module and is read or assigned only by functions in the same file:

```yenscript
state calls: int = 0;
state ready: bool = true;

fn next(): int {
    calls = calls + 1;
    return calls;
}
```

`state name: Type = constant;` has these restrictions:

- It is legal only at top level in a `.ys` source file. It is rejected inside
  functions and in `.ysp` packages.
- Only `int`, `uint`, `bool`, and `float` are supported. Strings, records, tables,
  options, results, maps, and sets are rejected with `E105`.
- The initializer must be a compile-time constant compatible with the declared
  type. It may reference top-level `const` names, but not functions or other
  `state` names.
- State is private to its owning module and cannot be exported or imported.
  `export state` is a syntax error (`E020`), and an importing unit that uses the
  module's state name reports `E100`. An imported module and the main compilation
  unit keep independent storage even when their state names are identical.
- Only direct assignment (`name = expression;`) is supported. Compound
  assignment, `++`, and `--` report `E105`.
- State names share the top-level namespace with functions and constants; duplicate
  or conflicting names report `E112`.

There is no package state, and module state cannot hold managed values.

## Ownership directives (AOM and MOM)

Yenscript has exactly two deterministic memory-management modes:

- **AOM — AutomaticOwnershipManagement** (`@AutomaticOwnershipManagement;`):
  the compiler manages ordinary strings, tables, and `@managed` native handles
  with deterministic reference counting and no garbage collector.
- **MOM — ManualOwnershipManagement** (`@ManualOwnershipManagement;`): the default
  when no directive is present; ownership is explicit and programmer-controlled,
  and records/table allocations are not reclaimed automatically.

No other ownership modes exist. The former `Managment` spellings are accepted
only as compatibility aliases for these same two modes. Historical labels such
as "Legacy", "MAOM", and "AAOM" do not add modes: Legacy is implicit MOM, MAOM
is explicit MOM, and AAOM is AOM. The built-in `aom`/`mom` handle namespaces
(and Yenrun's host-side `aom` object manager) are a separate host ABI for
`@managed` native handles and host objects, not a third Yenscript ownership
mode. DAOP is an
orthogonal compile-time aspect mechanism, also not a memory-management mode.

An optional directive at the very beginning of a source file selects the ownership
mode for that compilation unit. It must appear before package imports and any
declarations.
Imported modules without their own directive inherit the ownership mode of the
executing program; an explicit directive in a module overrides that inheritance.

```yenscript
@AutomaticOwnershipManagement;
```

- MOM (`@ManualOwnershipManagement;`) is the default: ownership uses the current
  explicit model. Strings and tables remain in linear memory, and AOM handles are ordinary
  native values whose lifetime the program/host controls. Record values and
  temporaries are copied onto the heap as needed and are not reclaimed
  automatically in MOM mode; long-running allocation-heavy loops should use
  AOM instead.
- AOM (`@AutomaticOwnershipManagement;`) makes the compiler manage ordinary strings and
  tables automatically, plus native values whose package type is declared with
  `@managed`. The compiler inserts ownership operations and deterministic
  reference counting under the hood; there is no garbage collector and no
  special AOM package or API in normal program source.

In AOM mode, ordinary `string` and `table<T>` values use managed
linear-memory descriptors with reference-counted headers. The compiler inserts
retain/release operations for reads, copies, assignments, function parameters
and returns, table element reads/writes, and scope exits. Table literals and
dynamic string operations allocate through the managed allocator; string
literals and host-owned pointers remain immortal/borrowed.

A `@managed` native type is optional and must be supplied by a package that also
declares these host operations:

```text
native function retain(value: Handle): Handle @host "aom" "retain";
native function release(value: Handle): void @host "aom" "release";
native function adopt(value: Handle): Handle @host "aom" "adopt";
native function publish(value: Handle): Handle @host "aom" "publish";
```

The host object-manager ABI is available through built-in namespaces without a
package or `using` declaration: MOM uses `mom` (for example `mom:newObject()`
returns an integer handle), while AOM uses `aom` (returns `AomHandle` and the
compiler inserts `retain`/`release`/`adopt`/`publish`). The corresponding built-in
packages are `mom.ysp` and `aom.ysp`. Both compile to host imports in module
`aom`; the compiler emits them only when a compilation unit or module uses a
handle namespace. A host other than Yenrun must still provide those host imports
if a module uses them.

The compiler-generated behavior is:

- managed function parameters are borrowed, then retained for the function body;
- local managed variables own one reference and are released when their scope
  exits, including `break`, `continue`, and `return` paths;
- copies/reads retain, reassignment releases the previous value;
- managed results of calls are adopted into the caller's ownership;
- returned managed values are published for the caller or host to receive;
- Handle `0` is a no-op for internal ownership operations.

Reference cycles between managed records or variants—directly or through
options, results, tables, maps, sets, or fields—are rejected with `E028`
whenever AOM is active anywhere in the compilation. MOM does not
reference-count record values and therefore still permits such cycles.

Tables may contain strings, nested tables, and `@managed` native handles in
AOM mode. Managed native elements are retained and released through the
package ownership operations. Values returned to the host are retained for the
host and are not automatically reclaimed by the module; host-owned
strings/tables without managed headers are treated as borrowed. The complete
AOM host ABI for explicit `@managed` native handles is in the Yenrun AOM
documentation.

## Lexical rules

- Names are case-sensitive, except built-in package API names (see
  [Packages and imports](#packages-and-imports)). An identifier starts with a letter or `_`, then letters,
  digits, or `_`. Cyrillic characters are not allowed in variable or parameter names (`E213`).
- Reserved words cannot be used as names: `using`, `package`, `as`, `from`, `import`,
  `var`, `state`, `fn`, `export`, `return`, `true`, `false`, `null`, `if`, `else`,
  `while`, `for`,
  `break`, `continue`, `enum`, `class`, `interface`, and `within`.
  `in` is recognized only in `for` headers (`for (x in range)` and
  `for (const item: T in collection)`) and is not an expression operator.
  `null` is reserved but is no longer a literal; absence and failure use `option`/`result`.
- `//` starts a line comment. `/* ... */` is a block comment.
- Statements end with `;`. Blocks and function bodies use `{ ... }` and need no trailing
  semicolon after the closing brace.
- Whitespace (spaces, tabs, newlines, and Unicode whitespace accepted by the lexer) is
  insignificant outside literals.

### Literals

| Literal | Syntax | Notes |
| --- | --- | --- |
| int | `0`, `42`, `-17`, `-2147483648` | Signed 32-bit decimal; values outside i32 but inside u32 are `uint` literals. No hex, binary, separators, or suffix. |
| uint | `0`, `42`, `2147483648`, `4294967295` | Unsigned 32-bit decimal; values above `2147483647` are typed as `uint` (`u32` is an alias). |
| float | `1.5`, `2e-3`, `-2.5`, `1E3` | IEEE-754 f32. A decimal point and/or exponent is required to make it a float; `1` is an int. |
| string | `"text"` | UTF-8. Escapes: `\"`, `\\`, `\n`, `\r`, `\t`. Raw newlines and carriage returns are rejected. |
| bool | `true`, `false` | |

Float literals are rounded to f32. `-` immediately before digits is parsed as part of a
numeric literal; prefix `-` in front of a variable or parenthesized expression is unary
negation.

## Types and values

| Type | Representation | Initialization |
| --- | --- | --- |
| `int` | signed i32 | explicit initializer required |
| `uint` (`u32`) | unsigned i32; `+`, `-`, `*` are checked by default | explicit initializer required |
| `float` | IEEE-754 f32 | explicit initializer required |
| `bool` | i32, canonical `0`/`1` | explicit initializer required |
| `string` | immutable UTF-8 descriptor reference | explicit initializer required |
| `void` | no value | not valid for variables, parameters, or table elements |
| `table<T>` | mutable reference to a table descriptor | created by a table literal/expression |
| native package type | opaque i32 handle | returned by the package; no null state |
| package enum | distinct nominal i32 type; ordinals follow declaration order | first case as a zero default in aggregate storage |
| user enum | distinct nominal i32 type; declaration case order defines ordinals | first case as a zero default in aggregate storage |
| `map<K,V>` | mutable keyed container reference | `map:new()` or a copy |
| `set<K>` | mutable keyed container reference | `set:new()` or a copy |
| `option<T>` | tagged built-in option value | `some(value)` or `none()` |
| `result<T,E>` | tagged built-in result value | `ok(value)` or `err(error)` |

```yenscript
fn main() {
    var n: int = 2;
    const message: string = "hello";
    var values: table<int> = {1, 2, 3};
    var nested: table<table<int>> = {{1}, {2, 3}};
}
```

Type annotations are mandatory: `var n = 2;` is invalid. Types are nominal for package
types and enums: two native types or two enums from different packages are not
interchangeable, even when both are represented as i32.

`uint` and `u32` are two spellings of the same unsigned 32-bit type. `int` and
`uint` never convert implicitly, including negative literals, arithmetic,
comparisons, arguments, return values, table elements, and record fields.
Use `uint(value)` to reinterpret a signed value as `uint` modulo 2^32 and
`int(value)` to reinterpret the bits back as signed. For example,
`const n: uint = uint(9);` and `const all: uint = uint(-1);` are valid, while
`const n: uint = 9;` and mixing an `int` with a `uint` in an expression report
`E105`. `convert:uintToFloat(value)` and `convert:floatToUint(value)` convert
between unsigned values and f32 (the latter truncates toward zero and traps on
NaN or an out-of-range value). `uint` is a numeric type, distinct from `unit`
measurement types.

There are no implicit conversions between `int`, `uint`, `float`, `bool`, and
`string`.
There is no `null` literal: references and handles are non-null values, and absence or
failure is represented explicitly with `option<T>` or `result<T, E>`. An empty table
literal gets its element type from its expected type.

A native package type may be marked `@managed` by its package. In AOM the
compiler manages values of that type; in MOM it is
an ordinary opaque handle.

`void` is valid only as a function result (explicitly or by omitting the result type) and
is rejected for variables, parameters, table elements, and host parameters (`E104`).

## Variables and assignment

```yenscript
fn main() {
    var count: int = 0;
    const label: string = "ready";
    count = 3;
    count += 2;
    count++;
    ++count;
    const total: int = count + 1;
}
```

- Every local variable declaration requires an initializer:
  `var name: Type = expression;`. Uninitialized declarations are rejected (`E219`).
  The initializer must be compatible with the declared type.
- `const name: Type = expression;` declares an immutable binding with a required
  initializer. Assigning, compound-assigning, or `++`/`--` on a const is rejected
  (`E218`). Const binds the name, not the value's contents: table elements and object
  properties reachable through a const can still be mutated.
- A top-level `const` has the same syntax but is a module-wide compile-time constant;
  table/record/native values and runtime-only initializers are not supported for
  top-level constants yet.
- A `var` that is never reassigned anywhere in its function is rejected (`E217`):
  declare it `const` instead. Loop counters and accumulators that are assigned stay
  `var`.
- Constant expressions are folded at compile time: literals, arithmetic/comparison/
  logical operators on constants, and references to folded consts produce no runtime
  code or locals. `if`/`while` with constant conditions eliminate the dead branch
  (its statements keep source markers for diagnostics). Expressions that would trap
  (checked `int`/`uint` overflow, division by zero, `-(-2147483648)`) are never
  folded — they still trap at runtime. Wrapping and saturating operators never
  trap and therefore fold safely. Float folding follows IEEE-754 f32,
  including NaN/Infinity.
- An omitted initializer uses the default in the table above.
- Blocks introduce lexical scopes. An inner block may shadow an outer variable;
  duplicate declarations in the same block, duplicate parameters, and a body-level
  variable reusing a parameter name are rejected (`E112`).
- Assignment has the form `target = expression;`. The target is a variable or a chain
  of property accesses (`object.Property`). The value must be compatible with the
  target type.
- For `int` variables and properties, `+=`, `-=`, `*=`, `/=`, `%=`, `&=`,
  `|=`, `^=`, `<<=`, `>>=`, and `>>>=` are supported; the right-hand side must be an
  `int`. The wrapping forms `+%=`, `-%=`, `*%=` and the saturating forms `+|=`,
  `-|=`, `*|=` are also supported with the semantics described under arithmetic
  operators.
- For `uint` variables and properties, the same compound operators are supported.
  The right-hand side must be `uint`; mixing an `int` reports `E105`. `+=`, `-=`,
  and `*=` are checked and trap on overflow unless `@UncheckedArithmetic;` is
  active, in which case they wrap modulo 2^32; `/=` and `%=` use unsigned division
  and remainder; `>>=` and `>>>=` both perform a logical right shift. The
  per-expression `+%=`, `-%=`, `*%=` and `+|=`, `-|=`, `*|=` forms are also
  available.
- For `float` variables and properties, `+=`, `-=`, `*=`, and `/=` are
  supported with a `float` right-hand side. `%=` and bitwise compound
  assignments are not supported for `float`.
- For `unit` variables and properties, `+=`, `-=`, `*=`, and `/=` use the same
  unit rules as the corresponding binary operators. `+=` and `-=` require an
  identical unit; `*=` and `/=` must produce a result unit compatible with the
  target, otherwise `E105` is reported. `+%=`, `-%=`, `*%=` and `+|=`, `-|=`,
  `*|=` are also available for `int`/`uint`-based units; float-based units report
  `E105`. Unit construction and explicit unwraps
  remain zero-cost. A property getter and setter are each invoked once for a
  compound assignment.
- `++` and `--` are statement-level shorthand for adding or subtracting `1` from an
  `int` variable or property. Prefix and postfix forms have the same effect. They are not
  expressions and cannot be nested inside another expression.
- The only expression statements are calls (`fn(...)`, `package:fn(...)`, and
  `receiver:method(...)`). An arbitrary value expression cannot stand alone as a
  statement. A non-void call result used as a statement is dropped.
- Assignment and `++`/`--` are statements, not expressions; there is no chained
  assignment.

Properties are resolved against native package types. Assigning to a read-only property
is rejected (`E111`).

## Expressions and operators

Precedence from low to high:

| Level | Operators | Associativity |
| --- | --- | --- |
| 0 | `orelse` fallback | lowest |
| 1 | `\|>` | left |
| 2 | `??` | right |
| 3 | `\|\|` | left |
| 4 | `&&` | left |
| 5 | `\|` | left |
| 6 | `^` | left |
| 7 | `&` | left |
| 8 | `==`, `!=` | left |
| 9 | `<`, `>`, `<=`, `>=`, `within`, `!within` | left |
| 10 | `<<`, `>>`, `>>>`, `..`, `..=` | left |
| 11 | `+`, `-`, `+%`, `-%`, `+|`, `-|` | left |
| 12 | `*`, `/`, `%`, `*%`, `*|` | left |
| 13 | unary `!`, `-`, `~` | prefix |
| 14 | calls, `:` method calls, `.` member access, `.?` optional field, `:?` optional method | postfix |

Parentheses group expressions. `&&` and `||` require `bool` operands and short-circuit:
the right operand is not evaluated when the result is already known (`false && ...`,
`true || ...`).

- `value within target` and `value !within target` test membership and return a
  `bool`; `!within` is the logical negation of `within`. They are left-associative
  at the same precedence as ordering comparisons.
- With a range right operand, `value within start..end` checks
  `value >= start && value < end`, and `value within start..=end` checks
  `value >= start && value <= end`. `value`, `start`, and `end` are evaluated
  once each, in that order, and the range is not materialized as an object.
  All three operands must have the same type: `int`, `uint`, or a unit based on
  `int`/`uint` (`E105` otherwise). Comparisons are signed for `int`/int-based
  units and unsigned for `uint`/uint-based units. The inclusive form uses `<=`
  for the upper bound and does not overflow at `2147483647` or `4294967295`.
  Range construction (`..`/`..=`) is left-associative at level 10, tighter than
  `within` and comparisons but looser than arithmetic. Bounds may contain
  arithmetic operators and any parenthesized expression.
- With a collection right operand, `within` supports `set<T>`, `map<K, V>`,
  `table<T>`, and `slice<T>`. The left value must be compatible with `T` (or `K`
  for a map), otherwise `E105`. `within` lowers to `set:Contains`,
  `map:ContainsKey`, `table:Find(value) != -1`, and a linear equality scan for
  `slice<T>`. Under AOM, temporary managed left values are
  released immediately after the check. Any other right-operand type is rejected
  with `E105`.

- `+`, `-`, `*`, `/` require numeric operands of the same type. `int`, `uint`,
  and `float` do not mix (`E105`); use an explicit conversion.
- `%` requires `int` or `uint` operands. `%` on floats is rejected.
- Wrapping `+%`, `-%`, `*%` and saturating `+|`, `-|`, `*|` are available for
  `int`, `uint`, and `int`/`uint`-based units; they follow the same unit dimension
  rules as `+`, `-`, and `*` and report `E105` for float/string/bool operands,
  float-based units, mixed `int`/`uint`, or incompatible unit dimensions.
  `+%`, `-%`, and `*%` always wrap modulo 2^32 and lower to raw Wasm `i32`
  arithmetic. `+|`, `-|`, and `*|` clamp to the signed range
  `[-2147483648, 2147483647]` or the unsigned range `[0, 4294967295]` and never
  trap; multiplication is clamped after a widened product. These operators are
  independent of `@UncheckedArithmetic;`. For example, `2147483647 +% 1` is
  `-2147483648`, `2147483647 +| 1` is `2147483647`, and
  `4294967295 +% uint(1)` is `uint(0)`. Compound forms `+%=`, `-%=`, `*%=`,
  `+|=`, `-|=`, and `*|=` use the same per-expression semantics.
- Unary `-` accepts `int`, `uint`, or `float`. Unsigned negation is checked and
  traps for nonzero values unless `@UncheckedArithmetic;` is active, in which
  case it wraps modulo 2^32. Unary `!` accepts `bool`. Unary `~` accepts `int`
  or `uint`.
- `&`, `|`, and `^` are 32-bit bitwise AND, OR, and XOR on `int` or `uint` operands.
  They do not short-circuit, and they do not accept `bool`, `float`, units,
  enums, or strings; use `&&`/`||` for boolean short-circuit logic and explicit
  conversions for units.
- `<<`, `>>`, and `>>>` require both operands to have the same type, `int` or
  `uint` (`E105` for a mismatch). `<<` shifts left and discards high bits. For
  `int`, `>>` is an arithmetic, sign-propagating right shift and `>>>` is
  logical. For `uint`, both `>>` and `>>>` are logical and fill high bits with
  zero. The shift count must be in `0..31`; any other count, including a
  negative count or `x << 32`, traps at runtime rather than being masked. For
  example, `(-1) >>> 24` is `255` and `(-8) >>> 1` is `2147483644`, while
  `(-8) >> 1` is `-4`; `uint(2147483648) >> uint(31)` is `1`. Bitwise
  operators and left shifts do not trap on value overflow; only an out-of-range
  shift count traps.
- Bitwise operators follow C-style precedence: `&` binds tighter than `^`, which
  binds tighter than `|`; all three bind looser than comparisons. Shifts bind
  tighter than comparisons and looser than `+`/`-`. Parenthesize before a
  comparison, for example `(flags & mask) != 0`.
- `int` `+`, `-`, `*` and unary `-` trap on signed 32-bit overflow. `int` `/`
  truncates toward zero and traps on division by zero or signed overflow
  (`-2147483648 / -1`). `int` `%` traps when the divisor is zero. `math:abs`,
  `math:pow`, and `math:factorial` returns `result<int, InvalidFactorial>` for
  negative input or integer overflow instead of trapping.
- `uint` `+`, `-`, `*`, and unary `-` are checked by default and trap on overflow.
  `uint` `/` and `%` use unsigned division/remainder and trap only when the
  divisor is zero.
- A top-level `@UncheckedArithmetic;` directive opts a compilation unit into
  two's-complement wrapping for `int` and `uint` `+`, `-`, `*`, unary `-`, compound
  assignment, and constant arithmetic. Division/remainder by zero still traps,
  and shift counts are still range-checked. The explicit wrapping/saturating
  operators are independent of this directive. Use it only when the program has
  independently established that overflow cannot occur or wrapping is intended;
  the default checked mode remains recommended.
- Float arithmetic is IEEE-754 f32: division by zero yields infinity or NaN and NaN
  compares unequal to everything, including itself. There is no `%` operator for float.
- Ordering comparisons (`<`, `>`, `<=`, `>=`) accept two `int`, two `uint`, or two
  `float` operands; mixing `int` and `uint` reports `E105`. They do not accept
  strings, enums, native handles, or tables.
- Equality (`==`, `!=`) accepts matching numeric types (including `uint`), two bools, two strings, two
  values of the same enum type, or two values of the same native type. Strings compare
  UTF-8 bytes (same semantics as `strings:equals`). Tables, maps, and sets have no
  equality operator.
- Enum and native equality compares i32 values after static type checking. Host-produced
  bool values must be canonical `0` or `1`.
- There are no string ordering operators and no `?:` operator. Use `+` for string
  concatenation, `int(value)`/`uint(value)` for int/uint reinterpretation, and
  the built-in `convert` functions for other numeric conversions and printing.
- Calls, method calls, and member access bind tighter than unary operators; `f(x).Name`
  and `object:Method()` are valid expression forms.

## Control flow and scopes

```yenscript
fn main() {
    var total: int = 0;

    for (var i: int = 0; i < 5; i++) {
        var doubled: int = i * 2;
        total = total + doubled;
    }

    while (total > 0) {
        total = total - 1;
    }

    if (total == 0) {
        var ready: bool = true;
    } else if (total < 0) {
        var negative: bool = true;
    } else {
        var fallback: bool = false;
    }
}
```

- Conditions are parenthesized expressions of type `bool`. Conditions of other types
  are rejected (`E105`).
- Bodies of `if`, `else`, `while`, and `for` are braced statement blocks. An `else if`
  is accepted as shorthand for an `else` containing one nested `if`.
- `while (condition) { ... }` re-evaluates the condition before each iteration.
- `for (initializer; condition; increment) { ... }` requires all three header parts:
  an initializer (`var ...` or an assignment/compound-assignment/`++`/`--`/call
  statement), a `bool` condition expression, and an increment statement of the same
  statement forms. Optional/omitted clauses are not implemented.
- A variable declared in the `for` initializer is visible in the condition, body, and
  increment, and is not visible after the loop.
- `break;` exits the innermost enclosing `while` or `for`. `continue;` starts the next
  iteration; in a `for` loop it still runs the increment before the condition is checked.
  Both are rejected outside a loop (`E208`). There are no labels or `goto`.
- `if`/`else` may contain `var` declarations; those variables are scoped to the branch
  block. An `if`/`else` that declares a variable in both branches does not leak either
  variable afterwards.
- Loops can be infinite at runtime; the embedding host is responsible for fuel or time
  limits.

### If expressions

In expression position, `if (cond) expr else expr` produces a value (Zig-style):

```yenscript
var x: int = if (total > 0) 10 else 20;
var label: string = if (x == 10) "ten" else if (x == 20) "twenty" else "other";
return if (ready) "ok" else "fail";
```

- Both branches are expressions (calls, interpolation, nested if expressions, etc.),
  not statement blocks; `else` is required. Chains read as `else if (...) ... else ...`.
- The condition must be `bool` (E105 otherwise). Branch types must be compatible
  (E107 otherwise); `void` branches are rejected (E105).
- The statement form `if (cond) { ... }` is unchanged; a bare if expression is not a
  statement — use it in an initializer, assignment, argument, or `return`.
- In AOM mode the produced value is owned: branch values from local
  variables are retained, temporaries are adopted, and the caller releases the result.

### Switch

Zig-style `switch` exists as a statement and as an expression:

```yenscript
switch (x) {
    1 => { console:print("one"); }
    2, 3 => { console:print("few"); }
    else => { console:print("many"); }
}

var label: string = switch (x) {
    1 => "one",
    2, 3 => "few",
    else => "many"
};
```

- The discriminant is a parenthesized expression of type `int`, `uint`, `bool`, `string`, or an
  enum (package or user-defined); other types are rejected (E105). It is evaluated
  exactly once.
- Case values are constants: int/uint literals (including negatives for `int`), `true`/`false`, string
  literals, and enum cases (`Color.Red`). Several values per arm are comma-separated.
  Non-constant cases are rejected (E216); case types must match the discriminant (E105);
  duplicate cases are rejected (E215).
- Statement arms are braced blocks; expression arms are expressions. Commas between arms
  are optional (a trailing comma is allowed). There is no fallthrough; `break` inside a
  statement arm targets the enclosing loop, not the switch.
- `else` must appear once, last, and is required unless the switch is exhaustive:
  all enum cases covered, or both `true` and `false` for a bool (E214 otherwise).
- Expression arms must have compatible types (E107) and cannot be void (E105); the
  result participates in AOM like an if expression.
- String discriminants compare bytewise; int/bool/enum compare by value.

### Deferred execution (`defer`)

`defer` registers a block (or a single expression) to run when the current lexical
block exits:

```yenscript
fn main() {
    defer { console:print("second"); }
    defer console:print("first");
    console:print("body");
}
```

- The scope is the current braced block: a function body, `if`/`else` branch, loop
  body, `switch` arm, or labeled value block. It is not tied to the whole function.
- Multiple deferred blocks in one scope run in strict LIFO order (last registered
  first). Deferred blocks attached to nested scopes run before those of enclosing
  scopes.
- Deferred blocks run on normal fallthrough, before `return`, and before `break` or
  `continue` leaves the scope. For `return expr;`, the expression is evaluated and
  saved first, then active deferred blocks run from inner to outer scopes, and only
  then is the saved value returned.
- `return`, `break`, and `continue` are rejected inside a deferred block (`E253`),
  including nested blocks inside it.
- Lowering is a static AST/IR transformation: deferred blocks are inserted at their
  exit points as ordinary instructions. No closure, heap allocation, or
  `call_indirect` table is created.
- Empty deferred blocks are elided entirely instead of being registered as
  no-op cleanup entries.
- A WASM trap stops execution immediately; deferred blocks do not run during a trap.
  Defers are local to the executing task and introduce no synchronization.
- In AOM mode, local releases are emitted after the deferred blocks,
  so managed variables used by a defer remain alive until it finishes.

## Functions

```yenscript
fn factorial(n: int): int {
    if (n <= 1) {
        return 1;
    } else {
        return n * factorial(n - 1);
    }
}
```

- A function declaration has the form `fn name(param: Type, ...): ResultType { ... }`.
  The result type may be omitted, in which case it is `void`.
- Parameters are passed by position; there are no defaults, named arguments, varargs,
  or overloads. Parameter names must be unique and cannot be declared again directly in
  the function body's top-level block (`E112`).
- Arguments are passed by value. `int`, `uint`, `float`, `bool`, and enum values are copied;
  strings are immutable references; tables and native handles are references/handles, so
  mutations through one alias are visible through another.
- A `void` function may finish at the closing brace or use `return;` (a bare return).
  A non-void function must return a value using `return expr;`; a bare return in a
  non-void function and a value return in a void function are rejected (`E113`).
- The return-expression type must match the declared result type (`E105`).
- Every path of a non-void function must return. The analysis recognizes a top-level
  `return` and an `if`/`else` whose branches themselves satisfy the rule; it does not
  prove termination of loops or treat loop bodies as guaranteed returns (`E114`).
- Function names must be unique in a compilation unit (`E112`). Duplicate parameter
  names and duplicate function names are rejected.

### Exported functions

A top-level function may be prefixed with `export`:

```yenscript
export fn add(left: int, right: int): int {
    return left + right;
}
```

An exported function is still an ordinary function for Yenscript calls and is also
visible to the host as a WebAssembly export with the same name. `main` remains required
and is still reached through `_start`; exporting `main` adds a second, direct export.
Export names share the module export namespace with the generated ABI entries, so
`_start`, `memory`, `alloc`, and `free` are rejected as source export names (`E207`).
A package file cannot declare `export fn` (`E210`).

Exported functions use machine signatures: `int`, `bool`, enum values, table
references, and native handles are single i32 values; `float` parameters and results are
f32. A `string` parameter or result is one i32 descriptor pointer, not a `(ptr, len)`
pair. A host calling an exported function must supply valid values and respect the
handle/descriptor ownership rules in the [ABI documentation](embedding.md). `void`
parameters are rejected; a `void` result is allowed.

## Tables

```yenscript
fn main() {
    const data: table<int> = {1, 2, 3};
    data:Set(1, 42);
    const second: int = data:Get(1);
    const count: int = data.Length;
}
```

- `table<T>` is a built-in generic type constructor, not a package type. `T` may be any
  non-void type, including `float`, `string`, native handles, enums, and nested tables.
- A table literal uses braces: `{1, 2, 3}`. Elements are comma-separated; trailing commas
  and keyed entries are not supported. Empty literals need an expected element type.
- A literal's elements must all be compatible with its element type; empty literals are
  compatible with any expected `table<T>` (`E107` covers incompatible mixed elements).
- The declared type of a table variable is required, and it must be initialized with a
  table value. There is no null table state.
- `values.Length` is the element count. `values:Get(index)` and
  `values:Set(index, value)` use zero-based indices. Negative or out-of-range indices
  trap.
- `values:GetUnchecked(index)` / `values:SetUnchecked(index, value)` are explicit
  fast paths that skip null and bounds validation. The compiler requires a
  dominating proof that `0 <= index < values.Length`, otherwise it reports
  `E227`; an unproven index can corrupt linear memory. Canonical `for` loops
  over `0 .. values.Length` and `if`/`while` conditions such as
  `i >= 0 && i < values.Length` (including the reversed comparison forms)
  establish this proof. Writes to the index invalidate it within the guarded
  branch. `SetUnchecked` does not accept managed elements. Prefer safe
  `Get`/`Set` unless the bounds are already proven.
- A top-level `@UncheckedTables;` directive opts a compilation unit into
  unchecked `Get`/`Set` for ordinary tables, removing per-access null and bounds
  checks and allowing `GetUnchecked`/`SetUnchecked` without a compiler proof.
  Use it only when every index is independently guaranteed to be in range;
  an out-of-range access can corrupt linear memory. The default checked mode
  and the proof-based methods remain recommended outside tight, proven kernels.
- `values:Append(value)` adds one element at the end, growing the backing storage
  geometrically when needed. `values:Resize(newLength)` changes the element count:
  it keeps the existing prefix, grows capacity when needed, and initializes new
  elements with their type's default value. Negative lengths trap.
- Growing initializes new slots as zero values (`0`, `0.0`, `false`, enum ordinal
  `0`), empty strings, and fresh empty maps/sets; record fields receive the same
  defaults, including fresh empty map/set fields. Shrinking preserves the prefix.
  In AOM mode, shrinking releases removed managed elements.
- `values:Remove(index)` removes one element, shifts the following elements left
  without reallocating, decrements the length, and bumps the slice generation.
  Negative/out-of-range indices trap; under AOM the removed
  record/scalar fields are released.
- `values:Copy()` returns an independent table containing a shallow element copy.
  Under AOM, managed fields/elements are retained for the copy.
- `values:Find(value)` performs a linear search using the language equality rules
  and returns the first zero-based index, or `-1` when absent. For record tables
  equality is field-wise, matching record `==`.
- Tables are mutable and shared by reference: assigning a table or passing it to a
  function copies the reference, not the elements. Strings inside tables are immutable.
- `table<Record>` uses the same `Append`/`Resize` operations with flat, inline record
  slots; record arguments are copied by value. The same `Remove`/`Copy`/`Find`
  operations are available; there is no keyed-table API. The storage is not garbage-collected; see allocation
  ownership in the
  [ABI documentation](embedding.md).

## Maps and sets

`map<K, V>` and `set<K>` are built-in language types, not packages. They use the
same method-call syntax as `table<T>`:

```yenscript
const index: map<string, int> = map:new();
index:Set("player", 0);
const found: option<int> = index:TryGet("player");
if (found:IsSome()) {
    const id: int = found:Unwrap();
}
index:Remove("player");

const seen: set<string> = set:new();
seen:Add("player");
const present: bool = seen:Contains("player");
```

- Keys must be `int`, `uint`, `string`, `bool`, or an enum (package or user-defined). Other key types are
  rejected (`E105`); `float` and user records are not hashable keys yet.
- Map values may be any non-void type, including `float`, strings, records, tables,
  native handles, and nested maps/sets. There is no null value; use `option<V>` when
  a missing or absent value is meaningful.
- `map` methods: `Length`, `Set(key, value)` (returns `void`), `Get(key)`,
  `TryGet(key)` (returns `option<V>`), `ContainsKey(key)` (alias `Contains`),
  `Remove(key)` (returns `bool`), `Clear()`, `Keys()` (`table<K>`), and `Values()`
  (`table<V>`). `Get` traps when the key is absent; use `TryGet` or `ContainsKey`
  when absence is possible.
- `set` methods: `Length`, `Add(value)` (returns `true` if inserted), `Contains(value)`,
  `Remove(value)` (returns `bool`), `Clear()`, and `Items()` / `Values()` (`table<K>`).
- Maps and sets are non-null reference values. Create empty containers with
  `map:new()` and `set:new()`; the expected declaration/field type supplies `K` and
  `V`. `map:new(capacity)` / `set:new(capacity)` reserve an initial power-of-two
  capacity (at least 8, at most 16,777,216) to avoid growth when the expected
  size is known. There is no map/set literal syntax, and every local variable
  must be initialized.
- `table:Resize` creates fresh empty maps/sets for new map/set elements and for
  map/set fields of record-table elements. Record literals must provide their
  fields explicitly (using `map:new()`/`set:new()` when needed).
- Under AOM, containers retain managed keys/values and release
  their storage and entries when the last reference is released. MOM
  leaves allocation lifetime to the caller/instance, as with tables and records.

Iteration over the returned tables uses `for-in`:

```yenscript
for (const key: string in index:Keys()) {
    console:print(key);
}
for (const value: int in index:Values()) {
    console:print(convert:intToString(value));
}
```

`for (const item: T in tableExpression) { ... }` iterates a `table<T>` in index
order. `break` and `continue` work as in ordinary loops. To iterate a map direct by
keys or values, use `Keys()`/`Values()`; to iterate a set, use `Items()`.

Integer ranges can be iterated directly with `for (i in start..end)` (half-open)
and `for (i in start..=end)` (inclusive). Both bounds must have the same type:
`int` or a compatible `unit` based on `int`; otherwise the compiler reports
`E105`. The loop variable is implicitly immutable and has the bounds' type, so
assigning to it is `E218` and shadowing it is `E220`. Both bounds are evaluated
once before the loop, and the loop lowers directly to a structured Wasm loop
with no heap allocation. Inclusive ranges stop safely at `2147483647` without
incrementing past `int` range. `break`, `continue`, named labels, `defer`, and
AOM cleanup work as in other loops.

## Options and results

`option<T>` and `result<T, E>` are built-in tagged value types. They replace `null`
and trap-only absence/error APIs:

```yenscript
const maybe: option<int> = some(42);
if (maybe:IsSome()) { console:print(convert:intToString(maybe:Unwrap())); }
const missing: option<int> = none();
const present: bool = missing:IsNone();

const good: result<int, string> = ok(7);
const bad: result<int, string> = err("failed");
if (bad:IsErr()) { console:print(bad:UnwrapErr()); }
```

- Option constructors: `some(value)` and `none()`. Methods: `IsSome()`, `IsNone()`,
  and `Unwrap()`; `Unwrap` traps on `none()`.
- Result constructors: `ok(value)` and `err(error)`. Methods: `IsOk()`, `IsErr()`,
  `Unwrap()` (traps on `err`), and `UnwrapErr()` (traps on `ok`).
- A result may use `void` as its success type; use `ok()` (or `ok(voidExpression)`)
  to construct its success value. `result<void, E>` values still integrate with
  `err`/`IsOk`/`IsErr` and can be checked with `expr?;`.
- Constructor names are case-insensitive. `none()`/`err(error)` may use the expected
  surrounding type to supply an as-yet-unknown type parameter.
- The postfix `?` operator propagates `err`/`none` from an expression:
  `expr?` has type `T` when `expr` has type `result<T, E>`, and `T` when `expr`
  has type `option<T>`. On `ok(v)`/`some(v)` it evaluates to `v`. On `err(e)` it
  returns `err(e)` from the current function, and on `none` it returns `none`.
  The current function must therefore return a compatible `result<_, E>` or
  `option<_>`; otherwise compilation fails with `E105`. Applying `?` to any
  other type is also `E105`.
- `?` is a high-precedence postfix operator, so chains such as
  `step1()? |> step2()` and `a()? + b()?` work without parentheses. A member or
  method access on the unwrapped value requires an explicit wrapping:
  `(getUser(id)?).balance` and `(values?):Get(0)`; the old unparenthesized
  `getUser(id)?.balance` and `values?:Get(0)` spellings are syntax errors
  (`E020`). An early exit through `?` runs active `defer` blocks from the
  innermost scope outward and releases managed locals under AOM,
  just like an explicit `return`. A `result<void, E>` expression used as
  `expr?;` is considered inspected and satisfies the mandatory-result rule
  (`E225`).
- `expr ?? fallback` is an option-only fallback: it supplies `fallback` only when
  `option<T>` is `none`. The left operand is evaluated once; on `some(v)` the
  result is `v` and `fallback` is not evaluated. The fallback must be compatible
  with `T`, and the whole expression has type `T`. Using `??` on a `result<T, E>`
  is rejected with `E225` because it would silently discard the typed error;
  inspect `IsErr`, use `?`, or handle the error explicitly. `??` is
  right-associative and binds less tightly than comparisons/arithmetic and
  `||`, but more tightly than `|>`.
- `expr orelse { ... }` and `expr orelse return/break/continue` are fallback
  control-flow operators. They require an `option<T>` or `result<T, E>` on the
  left and expand to `T` on the success path. The `orelse` branch runs only for
  `none`/`err` and must transfer control with `return`, `break`, or `continue`
  (including `break #label` and `continue #label`); a branch that can fall
  through is rejected with `E105`. The fallback body may use `??`, `return`,
  `break`, `continue`, and `defer`. Leaving through `orelse` runs active
  `defer` blocks and AOM cleanup just like the corresponding
  direct control-flow statement.
- A fallback consisting of a single `return expr` participates in named-function
  inlining when the containing function otherwise meets the inliner criteria.
  The inlined early return uses the existing structured inline-return target,
  so no closure or heap allocation is introduced.
- `orelse` has the lowest expression precedence. The postfix `?` binds more
  tightly than both `??` and `orelse`, so `fetchNested()? ?? defaultVal` and
  `fetchNested()? orelse return err(...)` are unambiguous. Using either
  operator inspects its left `result`/`option` value, so such an expression
  satisfies the mandatory-result rule (`E225`).
- `expr.?field` and `expr:?Method(args)` are postfix optional-chaining
  operators for `option<T>` receivers (`E105` for non-`option` receivers,
  including `result`). The field must exist on the unwrapped type (`E106`
  otherwise), and the method must exist with a matching signature. Calling a
  `void` method through `:?` is rejected with `E105`.
  The receiver is evaluated once. If it is `none`, the field is not accessed,
  method arguments are not evaluated, and the result is `none`; this is a
  short-circuit, not an early `return` from the current function.
  The result is an option: `.?field` yields `option<F>` for a field of type
  `F`, and `:?Method` yields `option<R>` for a method result `R`. If `F`/`R`
  is already `option<U>`, the result is flattened to `option<U>` rather than
  `option<option<U>>`, so chains such as `user.?address.?city` compose
  without nested option wrappers.

  ```yenscript
  const city: option<string> = user.?address.?city;
  const cityText: string = user.?address.?city ?? "GUEST";
  ```

  `.?` and `:?` bind at the same postfix precedence as `.` and `:`. They are
  distinct from the old `expr?.field` / `expr?:Method()` spelling, which is now
  rejected with `E020`; write `(expr?).field` / `(expr?):Method()` when a
  parenthesized propagation must be followed by a member or method access. Chains lower
  to flat tag checks and extracted payload locals without intermediate heap
  `option` records; `??`, `orelse`, `?`, and local `const` scalarization
  consume this flat form directly. A `const` option local initialized from a
  chain is kept in tag/payload locals even for managed payload types. Only a
  chain result that escapes
  materializes one final option record. Under AOM, managed
  extracted values are retained and temporary parent options are released.
- Option/result values are always non-null; there is no way to write a language
  `null` literal. Under AOM, their managed payloads are retained
  and released with the value.
- As a scalar-replacement optimization, a `const` option/result local with an
  `int`, `bool`, `float`, enum, user-enum, or integer/float unit payload,
  initialized directly with a constructor and read only through its tag/payload
  methods, keeps the tag and payload in Wasm locals. No
  temporary tagged record is allocated; values that escape or use other
  operations keep the normal representation. In MOM and AOM
  mode, the same lowering also scalarizes a supported result-returning package
  call whose body is a simple `return if ... err(...) else ok(...)` expression,
  so hot calls such as `collections:popInt`/`peekInt` avoid allocating a
  temporary result record when the result is consumed only through its methods.
  Built-in validation APIs are thin wrappers around private helpers so their
  success and error branches can participate in this lowering.
- Literal constructors with statically known tags are folded through `?`,
  `orelse`, and—for `option` only—`??`: successful `some`/`ok` payload paths
  become the payload without materializing a temporary tagged record,
  `none`/`err` paths can skip the left wrapper before the fallback, and
  known-success `?` expressions do not require an early-exit frame. `err`
  payloads in a discarded `orelse` left operand are still evaluated and released
  under AOM. Fallback types and the required control transfer
  of `orelse` are still checked; applying `??` to a `result` is rejected with
  `E225`.
- Zero-field records and custom errors are represented without a heap
  allocation; copying them is free, and an empty error payload does not
  allocate.

## Custom errors (`error`)

`error` declares a nominal named error type with typed fields. Fields may be
separated by `;` or `,`; an error may also have no fields:

```yenscript
error InsufficientBalance {
    available: int;
    required: int;
}

error EmptyError { }
```

Errors are constructed with named fields and integrated with `result<T, E>`:

```yenscript
fn withdraw(balance: int, amount: int): result<int, InsufficientBalance> {
    if (balance < amount) {
        return err(InsufficientBalance { available: balance, required: amount });
    }
    return ok(balance - amount);
}

const outcome: result<int, InsufficientBalance> = withdraw(5, 10);
if (outcome:IsErr()) {
    const detail: InsufficientBalance = outcome:UnwrapErr();
    const required: int = detail.required;
}
```

- Error types are nominal: two different `error` declarations are incompatible,
  and an `error` is not interchangeable with an ordinary `record` (or vice versa),
  even when their fields have identical names and types.
- Duplicate fields are rejected (`E026`); missing or extra fields in an error
  literal are rejected (`E219`); unknown field access is rejected (`E106`).
- `error` values work with `ok`, `err`, `IsOk`, `IsErr`, `Unwrap`, and `UnwrapErr`;
  ignoring a `result` value is still rejected (`E225`).
- Use `expr?` to return an error value from the current function:

  ```yenscript
  fn withdraw(balance: int, amount: int): result<int, InsufficientBalance> {
      if (balance < amount) {
          return err(InsufficientBalance { available: balance, required: amount });
      }
      return ok(balance - amount);
  }

  fn pay(balance: int, amount: int): result<int, InsufficientBalance> {
      const remaining: int = withdraw(balance, amount)?;
      return ok(remaining);
  }
  ```

  The propagated error type must be compatible with the function's declared
  error type; custom `error` types are checked nominally.
- Custom errors also work with `?` and `orelse`:

  ```yenscript
  fn amountOrZero(balance: int, amount: int): int {
      const value: int = withdraw(balance, amount) orelse return 0;
      return value;
  }

  fn requireWithdraw(balance: int, amount: int): result<int, InsufficientBalance> {
      const remaining: int = withdraw(balance, amount) orelse {
          return err(InsufficientBalance { available: balance, required: amount });
      };
      return ok(remaining);
  }
  ```

  `orelse` executes its control branch only on `err`; the branch must leave the
  current path through `return`, `break`, or `continue`. `??` is option-only;
  using it on a `result` with a custom error is rejected with `E225`.
- Error declarations can be imported from `.ys` modules and `.ysp` packages with
  `from alias import *;` or `from alias import InsufficientBalance;`.
- Lowering uses the same flat record-shaped payload as records, with no runtime
  type metadata, exceptions, or extra wrapper instructions. Under AOM,
  managed fields such as `string` are retained and released with the
  containing error/result value.

## Enums

User source files can declare enums with either semicolons or commas between cases:

```yenscript
enum Mode { Idle; Running; Paused; }

fn describe(mode: Mode): string {
    return switch (mode) {
        Mode.Idle => "idle",
        Mode.Running => "running",
        Mode.Paused => "paused"
    };
}
```

Enum values are distinct nominal i32 values; the declaration order defines their
ordinals. Cases are accessed as `Mode.Running` (and through a module alias when the
enum comes from an imported module). Enums can be compared with `==`/`!=`, stored in
tables/maps (as values), used as map/set keys, passed to functions, and returned.
`switch` checks user enums exactly like package enums: all cases may be listed to
make an exhaustive switch without `else`, duplicate cases are rejected, and case
types must match. Arithmetic and ordering comparisons are not supported on enum
values. Enums can also be declared in `.ys` modules; importing the module makes its
named enum types available through the module alias.

## Records

```yenscript
record Vec2 { x: float; y: float; }
record Particle { pos: Vec2; vel: Vec2; alive: bool; }

fn main() {
    const a: Vec2 = Vec2 { x: 1.0, y: 2.0 };
    const b: Vec2 = a;      // deep copy: b is independent of a
    b.x = 9.0;              // field mutation through a const binding is allowed
    const t: table<Vec2> = { Vec2 { x: 0.0, y: 0.0 }, a };
    const v: Vec2 = t:Get(0);   // copies the element out
    t:Set(1, v);                // copies the value in
}
```

- `record Name { field: Type; ... }` declares a flat product type at top level. Fields
  may be any non-void type; nested records are stored as references in the payload but
  copied deeply on value transfer.
- Under `@AutomaticOwnershipManagement`, `table<Record>` element reads/writes use
  copy-on-write for leaf nested records: records shared between a local value and
  a table are cloned before the first field mutation, preserving value semantics.
- A primitive field can be written through a `Get` path:
  `table:Get(i).pos.x = value` updates that table element directly. Intermediate
  shared nested records are copy-on-write cloned. Whole-record `Get` still copies
  the element; use `Set` to replace an entire element.
- `table:GetView(i)` returns a borrowed record view into the element without a
  copy in both ownership modes. It can be bound to a `const`
  local (`const p: Particle = table:GetView(i)`) or used through a field path
  (`table:GetView(i).pos.x = value`). Field access through the view mutates the
  table element. In MOM the program is responsible for avoiding
  stale views and other lifetime mistakes. Do not keep a view across `Resize`/`Append` or after the table
  is released; the compiler rejects using a view after `Append` or `Resize` on
  its source table with `E224`. Ordinary record assignment/copying still
  produces independent values.
- `record` declarations may also appear in `.ysp` package manifests; importing the
  package makes the record type available. Record construction still uses the record
  name, e.g. `Vec2 { x: 1.0, y: 2.0 }`, after a wildcard import.
- Records have **value semantics**: declaration initialization (`const` and `var`),
  assignment, return values, argument passing, record literal fields, table literal
  elements, `table:Get`, and `table:Set` copy the record (nested records deeply).
  Mutating a copy never affects the source. `string`/`table` fields keep the language's
  reference semantics (the reference is copied/retained, not the contents).
- Construction uses named fields: `Vec2 { x: 1.0, y: 2.0 }`. Every field must be
  initialized exactly once (E219); field order is free.
- Field access `v.x` reads; `v.x = e` writes (E106 for unknown fields). A `const`
  record binding forbids rebinding (E218) but allows field mutation, like const tables.
- `table<Record>` is **flat**: elements are stored inline (no per-element descriptors),
  cache-friendly for iteration. `Get` copies an element out; `Set` copies in;
  out-of-range indices trap.
- `==`/`!=` compare records field-wise (nested records recursively; string/table fields
  by reference). Null compares do not exist. Other operators are not supported on records.
- Records are non-null references created by record literals; every field must be
  initialized. In AOM mode records are managed: copies retain managed
  fields, releases walk them.
- ECS-style data-oriented code falls out naturally: entities as `table<int>`, components
  as parallel `table<Component>`, systems as functions iterating indices (see the
  `records` and `records-auto` fixtures). Records are source-level values; exported
  record signatures are not yet a stable host ABI.

## Generics

User-defined generic functions and records are monomorphized during
compilation. Generic declarations introduce type parameters in angle brackets;
inside the declaration those names are ordinary type references.

```yenscript
record Box<T> { value: T; }
record Pair<A, B> { first: A; second: B; }
record Node<T> { value: T; next: option<Node<T>>; }

fn identity<T>(value: T): T { return value; }
fn makeBox<T>(value: T): Box<T> { return Box<T> { value: value }; }
fn get<T>(box: Box<T>): T { return box.value; }
```

Type arguments are explicit. A generic type is written `Box<int>` and a generic
record is constructed with `Box<int> { value: 7 }`. A generic function call uses
the turbofish form `identity::<int>(7)`; a package-qualified call is
`pkg:identity::<int>(7)`. Type arguments are substituted into parameter, return,
local, field, table/option/result, and lambda types before ordinary type
checking.

Each distinct concrete instantiation becomes an ordinary, separately named
function or record with no runtime type metadata, boxing, or generic Wasm ABI.
Recursive instantiations reuse the same specialization. Generic declarations
may appear in source files, `.ys` modules, and `.ysp` package code; generated
specializations are emitted into the defining module/package and can be called
through normal imports. Import the generic base name (`identity`, `Box`) before
using `identity::<int>` or `Box<int>`; generated specializations count as usage
of that imported name, and package-qualified calls such as
`pkg:identity::<int>(...)` require the same explicit import. The total number of
specializations is bounded (`E206`), and a wrong type-argument count is `E110`.

Generic variants and enums are not supported and report `E204`. Exported
generic functions are rejected (`E207`); export a concrete non-generic wrapper
instead. Type arguments are not inferred: calls must use `::<...>`, and generic
types must be written with concrete arguments.

## Strings

- Strings are immutable UTF-8 byte sequences, represented as descriptor references.
  They are not null-terminated and their length is counted in bytes.
- String literals support `\"`, `\\`, `\n`, `\r`, `\t`, `\xHH`, and `\uHHHH`.
  `\xHH` inserts the Unicode scalar `U+00HH` (for example `\x1b` is ESC);
  `\uHHHH` inserts one BMP code unit, with a valid `\uD800..\uDBFF` +
  `\uDC00..\uDFFF` pair forming one supplementary scalar. Unpaired surrogates and
  incomplete escapes are rejected by the lexer. Other characters are stored as
  their UTF-8 bytes, and raw line breaks are rejected.
- Every string variable requires an initializer. String values are never null.
- `value.Length` is the UTF-8 byte length; `strings:byteLength(value)` returns the same
  count. Equality is bytewise (`==`/`!=`/`strings:equals`).
- There is no indexing, slicing, iteration, or comparison ordering syntax on strings
  yet. Low-level byte access is available through `strings:byteAt`,
  `strings:sliceBytes`, and `strings:fromBytes`.
- `left + right` concatenates two `string` operands and builds a new string; `+=`
  updates a string variable. Both operands must be strings; there is no implicit
  conversion from int/uint/bool/float. `-`, `*`, `/`, `%` and ordering are not defined for
  strings. `convert:intToString`, `convert:uintToString`,
  `convert:boolToString`, and `convert:floatToString` produce strings;
  `convert:stringToInt`, `convert:stringToFloat`, and `convert:stringToBool` parse
  strings strictly and trap on invalid input.
- Under `@AutomaticOwnershipManagement`, self-assignment forms `s = s + value` and
  `s += value` reuse a uniquely referenced managed string's spare capacity. A string
  with other aliases is copied first, preserving value semantics; repeated appends
  therefore grow geometrically instead of copying the whole string every time.
- Chained `+` expressions and interpolation also reuse owned temporary strings
  after the first concatenation; named string locals are never mutated by those
  temporary append paths.

### Interpolation

A `$` before a string literal interpolates expressions in `{...}` holes:

```yenscript
var text: string = "Строка";
console:print($"Это {text}");            // Это Строка
var age: int = 20;
console:print($"Мне {age} лет");         // Мне 20 лет
console:print($"{1 + 2} {true} {1.5}");  // 3 true 1.5
```

- Holes accept any expression of type `string`, `int`, `uint`, `bool`, or `float`; scalars are
  stringified with the matching `convert` function. Other types are a compile error
  (E105). No imports are required — interpolation lowers to the built-in runtime.
- `{{` and `}}` produce literal `{` and `}`; a lone `}` in literal text is a parse error.
- The same escapes as ordinary strings apply (`\"`, `\\`, `\n`, `\r`, `\t`, `\xHH`,
  `\uHHHH`); raw line breaks are rejected in literal parts. Holes may contain nested
  interpolated strings.
- `$""` is the empty string; interpolation allocates a new string like `+`
  and participates in AOM when enabled.

## Packages and imports

```yenscript
using package system;
using package math;
using package json;
using package tools as t;
using package "../packages/host.ysp" as host;

from system import *;
from math import *;
from json import *;
from host import *;
```

- `using package <name-or-path> [as alias];` registers a package. A bare name resolves to
  `<name>.ysp` beside the source; quoted relative paths resolve against the source
  directory (dependencies against the declaring package's directory); absolute paths are
  allowed.
- `from alias import *;` imports all unqualified declarations from an already registered
  package. `from alias import name1, name2;` imports only the named top-level
  functions, objects, types, enums, variants, units, or module constants. Bindings are per source file
  and do not leak.
- `using` alone exposes no names. After `from math import sqrt;`, only `sqrt` is
  available, both unqualified (`sqrt(9.0)`) and through the alias
  (`math:sqrt(9.0)`). After `from math import *;`, all declarations are available.
  Unqualified names that resolve in more than one imported package are ambiguous
  (`E103`).
- The built-in packages are `system`, `math`, `json`, `encoding`, `text`, `collections`, `testing`, `csv`, `config`, and `operating_system` (usually aliased as `os`). They are embedded in the
  compiler and require no files (see [Built-in packages](builtin-packages.md) and
  [Packages](packages.md)).
- Built-in package API names are case-insensitive: `convert:IntToString`,
  `CONVERT:INTTOSTRING`, `math:Factorial`, `math:PoW`, `json:Parse`, `doc:isnull()`,
  and `doc.length` resolve to the same declarations as their canonical casing. This
  applies to built-in functions, object/native-type methods, properties, statics,
  object/type/enum names, enum cases, and built-in `Length`/`Get`/`Set` members.
  Package aliases and references, primitive type names (`int`, `uint`, `u32`, `float`, `bool`,
  `string`, `void`), and every name declared in source or custom `.ysp` packages
  remain case-sensitive. User-defined functions such as `helper` and `Helper` are
  distinct functions.
- A `.ysp` package may declare native host APIs and may also contain ordinary `fn`
  implementations compiled into the importing module. Native and Yenscript declarations
  share the package namespace. Detailed package syntax and resolution rules are in the
  [package documentation](packages.md).

### Calling package APIs

```yenscript
using package system;
using package math;
using package json;
from system import *;
from math import *;
from json import *;

fn main() {
console:print("answer=" + convert:intToString(42));                // string operator
    var root: float = math:sqrt(9.0);                                  // package function
    var value: Json = json:parse("{\"ok\":true}");                     // package function + type
    if (value:Get("ok"):AsBool()) {
        console:print(json:stringify(value));                          // chained calls/methods
    }
}
```

The expression forms are:

- `alias:function(args)` and, with a wildcard import, `function(args)`;
- `object:method(args)` after importing the package object, or `alias.object:method(args)`;
- `receiver:method(args)` on a native handle or table;
- `receiver.Property` for a string/table length or a native handle property;
- `Type.Static`, `alias.Type.Static`, `Enum.Case`, and `alias.Enum.Case` for package
  types/enums and user enums.

Native declarations describe host imports; they are not dynamically loaded code. The
host must link the declared imports and validate opaque handles. See
[Packages](packages.md) and [Embedding](embedding.md).

## New syntax and abstractions

These forms are lowered to ordinary calls, branches, and Wasm instructions. They do
not add a runtime, a closure object, or a type descriptor.

### Pipeline `|>`

`left |> stage` places the value of `left` as the first argument of `stage`, so
`value |> f(a, b)` is equivalent to `f(value, a, b)`. A bare function name and a
lambda are also accepted as stages. Pipelines are left-associative and have the
lowest precedence. They do not implicitly unwrap `option`/`result` and do not
skip stages on a value: the returned type of one stage is simply the argument
type checked by the next stage. Order of evaluation is left-to-right because the
desugared call evaluates its arguments in source order.

### Short lambdas and table transforms

`\x: int => x * x` and `\x: int, y: int => x + y` are inline lambdas. Parameter
types are compulsory (there is no parameter inference). The body is an expression;
it may read captured locals from the surrounding function, but lambdas are not
first-class values: a lambda can be called immediately or passed to the table
transforms `map` and `filter`. A bare lambda value is rejected with `E105`.

- `map(table<T>, \x: T => expression)` returns a new `table<R>` with the mapped
  values. The table is traversed and appended without a closure/function object.
  `R` may be a record; the result then uses the flat record-table layout and
  copies each result record into the new table. Under AOM,
  managed fields are retained or copied with the usual record rules.
- `filter(table<T>, \x: T => bool)` returns a new `table<T>` containing matching
  elements. Managed elements are retained in the result; record elements are
  copied into the result table.
- The transforms apply only when no user function named `map`/`filter` shadows
  them. A lambda call and both transforms are inlined into loops/expressions; no
  function value or dynamic dispatch is created.

### Compile-time type queries

The compiler evaluates these expressions during lowering and emits only their
result constants. Type arguments use ordinary `typeRef` syntax; name arguments can
be quoted strings or identifiers, and an intrinsic may accept multiple name
arguments. The queries use compile-time type information only: they emit no runtime
type tags, reflection calls, or host imports.

| Intrinsic | Result |
| --- | --- |
| `#sizeof(T)` | `int`: flat storage size; a record is `4 × fieldCount`, other non-void types are 4 |
| `#alignof(T)` | `int`: 4 |
| `#fields(T)` | `string`: comma-separated record field names |
| `#fieldCount(T)` | `int`: record field count |
| `#hasField(T, name)` | `bool`; false when `T` is not a record |
| `#fieldType(T, name)` | `string`: canonical formatted field type |
| `#isManaged(T)` | `bool`: whether the current ownership mode manages `T` |
| `#isRecord(T)` | `bool`: true for record-backed record/error types; false for variants |
| `#isPrimitive(T)` | `bool`: true for `int`, `uint`, `bool`, and `float` |
| `#isEnum(T)` | `bool` |
| `#variants(T)` | `string`: comma-separated enum case names |
| `#variantCount(T)` | `int` |
| `#hasVariant(T, name)` | `bool`; false when `T` is not an enum |
| `#isVariant(T)` | `bool`: true when `T` is a declared `variant` type |
| `#variantCases(T)` | `string`: comma-separated variant case names; requires a variant type |
| `#variantFields(T, case)` | `string`: comma-separated declared field names of one variant case; requires a variant type |
| `#variantFieldCount(T, case)` | `int`: declared field count of one variant case |
| `#hasVariantField(T, case, field)` | `bool`; false when `T` is not a variant or the case/field is absent |
| `#variantFieldType(T, case, field)` | `string`: formatted type of one variant-case field; unknown cases and fields are errors |
| `#isUnit(T)` | `bool`: true when `T` is a unit type, including anonymous unit expressions |
| `#unitBase(T)` | `string`: `"int"`, `"uint"`, or `"float"`; requires a unit type |
| `#unitDimensions(T)` | `string`: canonical dimensions such as `Meter^1,Second^-1`; requires a unit type |
| `#typeName(T)` | `string`: source-facing type spelling for primitives, containers, records, variants, errors, enums, natives, and units |
| `#typeKind(T)` | `string`: `primitive`, `string`, `void`, `table`, `map`, `set`, `option`, `slice`, `result`, `native`, `enum`, `variant`, `error`, `record`, `unit`, `unknown`, or `null` |

The record field queries (`#fields`, `#fieldCount`, `#hasField`, and `#fieldType`)
target record-backed record/error types; `variant` declarations use the `#variant*`
queries instead.

Unknown intrinsic names and unknown fields are compile errors (`E106`); record,
enum, variant, and unit type requirements report `E105`, and missing name
arguments report `E110`.
`#typeName` uses the declaration name for named records, variants, errors, enums,
and units, and recursively formatted source spellings for containers and anonymous
units. `#typeKind` classifies `int`, `uint`, `bool`, and `float` as `primitive`.
There are deliberately **no**
`#target()`, `#architecture()`, `#platform()`, `#debug()`, or `#release()`
queries: the compiler does not expose build-host information to source programs.

### Labeled loops and value blocks

`#name: for (...) { ... }` and `#name: while (...) { ... }` (and `for-in`) name a
loop. `break #name;` exits that loop, `continue #name;` jumps to its next
iteration. Labels are resolved statically; an unknown label is `E208`.
Duplicate labels in the same lexical nesting are rejected (`E112`).

`#name: { ... }` is an expression block. `break #name expr;` exits it with `expr`.
The result type is determined by the first value-carrying `break`: it may be any
non-void type, including `float`, records, managed values, options/results, and
tables. Every matching `break #name expr` must have a compatible type, and the
value is copied or retained according to normal assignment rules. A missing
value, a `void` value, an unlabeled break inside a value block, and `continue`
targeting a value block are rejected. A value block must terminate through a
matching labeled break. Labels compile to ordinary Wasm `br` targets; there are
no label objects.

### Indexing, slices, and table selection

`values[i]` is shorthand for `values:Get(i)` and requires an `int` index. For a
record-table element the existing value-copy semantics of `Get` apply.
`values[i] = value` is shorthand for `values:Set(i, value)`. Compound assignments
through `[]` are supported for table elements with the same type rules as
variables and properties: `int` supports arithmetic, bitwise, and shift
compounds; `float` supports `+=`, `-=`, `*=`, and `/=`; units follow unit
dimension rules; `string` supports `+=`. The table expression and index are
evaluated once, the old element is read before the right-hand side, and the
result is stored back. Record elements have no compound assignment operators and
report `E105`.

`values[start..end]` creates a `slice<T>` for a half-open range
`[start, end)`. A slice is a 16-byte descriptor containing the source table, a
resolved data pointer, the length, and the source generation. Creating it checks
`0 <= start <= end <= length` with unsigned range checks.
Access checks the slice bounds and compares the source generation; a reallocation
(growth) changes the generation and invalidates old slices, and any table length
change also bumps the generation, so stale
access traps instead of reading freed memory. Element writes
that do not reallocate are visible through the slice. Under AOM
the slice retains its source table and releases it when the slice is released;
in MOM mode the source lifetime remains the programmer's responsibility.

`values[start..=end]` is the inclusive variant: its effective length is
`end - start + 1`. The implementation computes `end + 1` with an overflow trap,
then uses the same slice bounds as the half-open form, so
`values[0..=values.Length - 1]` covers the whole table while an out-of-range
`end` causes the normal controlled Wasm trap. The open-start shorthand
`values[..=end]` uses zero as `start`; `values[..end]` is the corresponding
half-open shorthand. A missing end bound means the current table length:
`values[start..]` slices from `start` to the end, and `values[..]` covers the
whole table. An inclusive bound with a compile-time-known value below
`2147483647` omits the runtime overflow check.

As with `option`/`result`, a non-escaping local `const` slice initialized directly
from `table[start..end]` or `table[start..=end]` and used only through
`Get`/`GetView`/`Set`/`Length` is
scalarized into Wasm locals: no descriptor object or managed allocation is
created. The source table is still retained/released under AOM.
Slice-typed function parameters whose uses are limited to the same methods read
their descriptor fields once into locals at function entry; the descriptor itself
remains in the ABI for callers.
When the compiler can prove that a local table is never passed, aliased, appended
to, or resized in the function, a local slice over it omits the generation compare
and keeps only the bounds check; source length changes still bump generation for
all other slices.

`slice:Get(i)` copies an element value (records use the existing record-copy rules);
`slice:GetView(i)` returns a borrowed record view; `slice:Set(i, value)` stores any
  compatible element. Record elements are copied field-by-field; under AOM
  new managed fields are retained/copied and replaced managed fields are
released. Managed scalar elements such as `string` are retained/copied and their
previous values released. `slice.Length` is the fixed slice length.

`table[|> condition]` is a selection, distinct from a slice and from the pipeline
operator. For a `table<Record>`, unqualified field names in `condition` refer to
the current element (for example `enemies[|> hp > 0]`); outer locals with the same
name as a field are shadowed by that field. The condition must be `bool`. The
result is a new `table<int>` of matching zero-based indices, so no elements are
copied. If element identity is needed, use those indices or use `filter` for a
value table.

### Switch variant shorthand

Inside a switch arm, `|> Case` is shorthand for the case of the enum type of the
switch discriminant. It works only for enum discriminants, is checked for
duplicate cases (`E215`) and exhaustiveness (`E214`), and does not change the
existing explicit `Mode.Case` syntax. `|> Case` in ordinary expressions is
rejected; it is not a pipeline stage.

## DAOP: data-aspect-oriented programming

DAOP is a table-only, compile-time mechanism. An aspect is a named collection of
advice rules, and a contract is the same declaration used in a parameter binding.
Aspect advice is not attached to functions globally: it is woven only into
operations on the exact `table<T>` parameter that carries a `!:` binding. Other
tables, aliases, and functions are unaffected.

### Declaration grammar

```text
aspectDecl  := "aspect" Ident ["for" typeRef] "{" advice* "}"
advice      := ("before" | "after" | "afterReturning" | "afterThrowing" | "around")
               "table" "." Operation "{" statement* "}"
Operation   := "Read" | "Write" | "Append" | "Resize" | "Iterate" | "ForEach"
             | "Filter" | "Slice" | "Remove" | "Find" | "Copy"

parameter   := Ident ":" typeRef ["!:" daoExpr]
daoExpr     := daoAtom daoPostfix*
daoAtom     := Ident
             | "[" Ident ("," Ident)* "]"
             | Ident ("!!" | "!~") "{" (Ident "." Operation ";")+ "}"
daoPostfix  := "!?" condition
             | "!+" Ident
             | "!-" Ident
             | "!^" Ident
condition   := "true" | "false" | Ident | "(" expression ")"
```

`daoPostfix` parts are left-associative and apply to the accumulated expression
on their left. `!?` requires a `bool` expression: a compile-time constant is
folded and removes or keeps the accumulated binding immediately; any other
expression is evaluated once at the operation point, and a false result passes
control to the same operation without that aspect layer. It is not a dynamic
registry: the aspect list and its order are still fully static. A non-bool
condition is `E236`. The selector target in `!!`/`!~`, and the target of `!^`,
must be the name of the parameter
carrying the binding. Selector entries and `!^` targets name that same parameter;
there is no top-level global binding form.

An optional `for table<T>` clause declares the element schema the aspect is
written for. Binding such an aspect to a table with a different element type is
`E230`; an aspect without `for` is schema-generic.

Aspects declared in ordinary `.ys` module files are exported with the module's
other declarations and can be brought into scope with the existing
`from alias import AspectName` or `from alias import *` forms; qualified
`alias.Aspect` names are not part of DAOP syntax. Module-local aspects used only
by importers are not reported as dead inside the module, while an imported
aspect still unused in the importing compilation unit is `E230`. An imported
aspect's advice is compiled in the importing function, so any helper functions
it calls must also be imported/visible there.

Examples:

```yenscript
aspect Profiler {
    before table.Iterate { startTimer(); }
    after table.Iterate { stopTimer(); }
}

aspect Logger {
    before table.Write { logWrite(); }
    afterReturning table.Write { logReturn(); }
    around table.Append { proceed(); }
}

fn update(
    enemies: table<Enemy> !: Profiler !+ Logger
) {
    // ordinary table code; no DAOP calls here
}

fn onlyWrites(
    enemies: table<Enemy> !: Profiler !! {
        enemies.Write;
        enemies.Append;
    }
) { }

fn selected(
    enemies: table<Enemy> !: Profiler !~ { enemies.Read; enemies.Write; }
) { }

fn unioned(
    enemies: table<Enemy> !: [Profiler, Logger] !^ enemies
) { }

fn conditionally(
    enemies: table<Enemy> !: Profiler !? DebugMode !+ Logger
) { }

fn withoutLogger(
    enemies: table<Enemy> !: DefaultContract !- Logger
) { }
```

Operator meanings:

* `!:` binds a contract expression to that one `table<T>` parameter.
* `!!` is the group form: it applies an aspect only to the explicitly listed
  operations of the bound table.
* `!~` is the selection form: it selects the listed operations of that aspect.
  Both forms produce the same explicit operation filter; entries not listed do
  not run. This keeps the two requested spellings deterministic and free of a
  hidden global selector.
* `!^` combines an aspect list into a set for the named target table. Order is
  preserved left-to-right; the target must match the parameter.
* `!?` keeps or drops the accumulated binding. A compile-time false condition
  removes no later `!+` additions; a runtime condition skips only the layers
  accumulated on its left and leaves later additions unconditional.
* `!+` appends an aspect to the set; it never replaces earlier entries and may
  intentionally contain the same aspect more than once.
* `!-` removes every occurrence of the named aspect from the current set.
  Removing an aspect that is not present is `E237`.

At an expression boundary, `tableValue !- Aspect` explicitly resets that aspect
from a contracted table parameter. It evaluates to the underlying table value;
operations on that reset value no longer trigger the removed contract. This is
primarily used at call sites to acknowledge deliberate contract stripping:
`helper(enemies !- Profiler)`. Resetting an aspect absent from the parameter's
contract gives `E237`; using `!-` on a non-contracted/non-table value gives
`E234`.

Aspect and contract names live in one top-level aspect namespace. Unknown names
are `E231`; duplicate names in a group selector are `E235`; a selector target
that is not the bound parameter is `E234`.

### Woven table operations

Only real Yenscript table operations are mapped:

| DAOP operation | Existing operation |
| --- | --- |
| `Read` | `table:Get(i)`, `table:GetView(i)`, `table:GetUnchecked(i)`, and the optimized record-field read over `Get`/`GetView` |
| `Write` | `table:Set(i, value)`, `table:SetUnchecked(i, value)`, and direct/compound assignment to a table record field |
| `Append` | `table:Append(value)` |
| `Remove` | `table:Remove(index)` |
| `Resize` | `table:Resize(length)` |
| `Iterate`, `ForEach` | `for (const item: T in table)` |
| `Filter` | `table[|> condition]` and the compiler-provided `filter(table, lambda)` transform |
| `Find` | `table:Find(value)` |
| `Slice` | `table[start..end]` |
| `Copy` | `table:Copy()` |

`Read` applies to explicit reads, not to the implicit per-element fetch inside a
`for-in`; that whole loop is the `Iterate` join point. `ForEach` is an alias for
that loop operation. `map`, sets, records as standalone targets, ordinary
variables, and arbitrary functions are never DAOP targets. Unknown operation
names in aspect declarations are still diagnosed as `E232`.

`GetUnchecked` and `SetUnchecked` are not a DAOP escape hatch: they are woven as
`Read` and `Write` like their checked counterparts. Because they deliberately
skip bounds validation, `afterThrowing` advice cannot be pre-checked for them
and is rejected with `E238`; use checked `Get`/`Set` when `afterThrowing` is
required. To bypass weaving deliberately, remove the aspect explicitly with
`!-` at the table-value boundary.

### Advice semantics and order

Bindings are ordered left-to-right and become nested layers: the first aspect is
outermost. For an operation, each aspect runs its `before` advice in declaration
order, then its `around` chain, then `afterReturning`, then `after`. Multiple
advice rules of the same kind keep their source order. `before` and
`afterReturning`/`after` of the first aspect wrap those of later aspects:
`before` runs outer-to-inner, while `afterReturning`/`after` run inner-to-outer.
The order is fixed at compile time and has no platform/runtime lookup.

`after` runs after a successful operation. `afterReturning` runs at the same
success boundary before `after`; the language does not expose the returned value
to advice because advice bodies take no parameters. Advice bodies cannot read
the enclosing function's local variables; they may call top-level functions and
read top-level constants. `return` inside advice is `E234`.

Advice wraps the operation as a whole expression, including evaluation of its
index/value arguments: `before` runs before argument evaluation, and an `around`
that does not call `proceed()` skips that evaluation as well. This is the
deterministic evaluation contract; there is no hidden thunk object.

`around` receives a special compile-time `proceed()` expression. Calling it runs
the wrapped operation (including inner aspects). A void operation may skip
`proceed()` to suppress the operation; calling it several times runs the inner
chain several times. For a value-returning operation, the around result is the
value from the last `proceed()` and at least one `proceed()` must execute; an
executed path that never proceeds traps deterministically. Around itself adds
only ordinary Wasm locals and branches, never a function object or closure.

`afterThrowing` is woven for direct table operations whose failure can be
pre-checked without evaluating complex arguments: `Read`, `Write`, `Resize`,
`Remove`, and `Slice` with simple `int` indices/lengths. When the pre-check
fails, the applicable after-throwing advice bodies run inner-to-outer and then
the operation traps. Operations without a sound pre-check (for example
`Iterate`, `Copy`, filtered loops, or table field targets) are rejected with
`E238` instead of silently accepting advice that could never run. This is still
a bounded implementation: it does not catch arbitrary traps in helper calls or
user loop bodies, because Wasm traps are otherwise non-recoverable.

`GetUnchecked`/`SetUnchecked` are deliberately not pre-checked, so
`afterThrowing` advice on those join points is rejected with `E238` rather than
silently omitted.

### Compilation, memory, and overhead

The compiler resolves the contract, inlines the selected advice bodies at the
join point, and emits ordinary Wasm statements. There is no runtime aspect
registry, proxy, dynamic contract lookup, or virtual dispatch. An unused aspect
is rejected by `E230` instead of remaining dead code; a compile-time false `!?`
  binding emits no code. AOM ownership scopes are preserved around advice
  blocks, and the existing table,
slice, and AOM lifetime rules are not changed. For a managed around result,
`proceed()` keeps a separate retained reference while the advice body uses its
own value, so storing or dropping that value cannot invalidate the returned
record/string. A non-trivial advice body (for
example logging or calling `tick()`) has its own ordinary cost.

Additional DAOP safety checks:

* `E021`: an aspect or advice body must not be empty.
* `E116`: an aspect declared `for table<T>` may not bind to a different table
  element type.
* `E230`: every declared aspect must be referenced by at least one `!:` contract.
* `E239`: passing a contracted table parameter to a helper requires either an
  explicit `!:` contract on the helper parameter or an explicit `!-` reset in
  the call argument.
* `E240`: a `table.Write`/`table.Append` advice body may not perform another
  direct write/append (recursive weaving).
* `E241`: advice for `table.Iterate`/`table.Slice` may not call `Append`/`Resize`
  on a table during iteration/slicing.
* `E242`: a constant-false `!?` condition must be a named debug flag; a
  compound dead condition such as `1 > 2` is rejected.
* `E243`: for a value-returning operation (`Read`, `Filter`, etc.), every path
  through `around` must call `proceed()`; an `if`/`else` is proven branch by
  branch, like `E114`. A runtime flag remains as a second safety net.
* `E245`: `!:` may only be attached to a `table<T>` parameter; binding to a
  non-table type is invalid.
* `E246`: an aspect name cannot be called as an ordinary function.
* `E247`: advice bodies are stateless — `var` declarations are rejected; use
  `const` locals and top-level pure functions.
* `E248`: in `@ManualOwnershipManagement`, advice on hot `Read`/`Write` operations
  must not contain direct allocation-producing constructs (`+` string
  concatenation, interpolation, table/record literals, `table:Append`,
  `table:Resize`, slice/filter transforms) or call user-defined helpers that
  transitively allocate. AOM mode allows them.

Additional static safety checks outside DAOP:

* `E115`: direct float `==`/`!=` is rejected (except an allowed `x != x` NaN
  check); use `math:approxEqual`.
* `E117`: equality of `option<T>`/`result<T, E>` wrappers is rejected; unwrap the
  payload first.
* `E118`: a `for` counter must be `int`, never `float`.
* `E028`: cyclic unit declarations and cyclic managed record/variant references
  under AOM are rejected.
* `E020`: legacy `expr?.field` and `expr?:Method()` spellings are syntax errors;
  use `.?`/`:?`, or parenthesize as `(expr?).field` / `(expr?):Method()`.
* `E225`: a `result<T, E>` cannot be discarded as an expression statement or
  through `??`; inspect `IsErr`, use `?`, or handle the error explicitly.
* `E226`: `Unwrap`/`UnwrapErr` requires a dominating `IsSome`/`IsOk`/`IsErr`
  branch check.
* `E227`: integer division/modulo by a variable requires a dominating
  `if (b != 0)` check (non-zero constants are accepted); `table:GetUnchecked` /
  `SetUnchecked` require a dominating `0 <= index < table.Length` proof.
* `E228`: an `else` arm on an exhaustive `enum`/`bool` switch is unreachable.
* `E229`: in MOM mode, loops reject direct string allocation and
  table `Append`/`Resize`, including calls to user-defined helpers that
  transitively perform them.
* `E251`: ignoring the result of known pure builtins (`sqrt`, `byteLength`,
  `vec2Add`) is rejected.
* `E252`: `while (true)` in a non-`main` function must contain a `break` or
  `return`.
* `E253`: `return`, `break`, or `continue` appears inside a `defer` block.
* `E250`: copying a whole record with `table:Get(i)` inside a loop when only
  fields are read is rejected; use `table:GetView(i)` or `table[i].field`.
* `E022`: parser-level `E022` covers `|> Variant` outside a switch, a dangling
  `|>` stage, and two `else` clauses in a row.

## Strict diagnostics

The compiler performs AST-level scope and lifetime checks before emitting Wasm:

- local `var`/`const` declarations cannot shadow a parameter or a declaration in an
  enclosing block (`E220`);
- statements after an unconditional `return`, `break`, `continue`, or an `if/else`
  whose branches both terminate are unreachable (`E223`);
- a `switch` whose arms and `else` all terminate also makes following statements
  unreachable;
- a variable holding `table:GetView(...)` cannot be used after an `Append` or
  `Resize` on its source table (`E224`); views may be used before the growth, or the
  table may grow before the view is created;
- a `result<T, E>` returned by a call cannot be discarded as an expression statement
  (`E225`); inspect it or explicitly bind it to `_`, for example
  `const _: result<int, string> = f();`;
- `??` accepts only `option<T>`; applying it to `result<T, E>` is rejected with
  `E225` so a typed error cannot be silently discarded;
- unused local variables/parameters (`E221`) and unused selective imports (`E222`)
  are warnings. Names starting with `_` suppress unused warnings; parameters should be
  renamed to `_name` when intentionally unused.

Unused diagnostics are non-fatal warnings, printed by the CLI on successful builds;
the remaining strictness diagnostics are errors and stop code generation.

## Diagnostics

Compiler diagnostics are errors with a stable code and a one-based source position.
The compiler accumulates independent errors: errors in different function bodies,
signatures, host declarations, duplicate declarations at a scope level, and package
manifests are reported together. Lowering stops at the first error inside a single
function body, and code generation does not start while any diagnostic is present.

| Code | Meaning |
| --- | --- |
| `E020` | Source syntax error |
| `E028` | Cyclic unit declaration or cyclic managed reference under AOM |
| `E100` | Unknown variable or function |
| `E101` | Unknown package alias or package source not supplied |
| `E102` | Unknown or invalid type |
| `E103` | Ambiguous imported name, static type, function, or native object |
| `E104` | `void` used where a value is required (variable, parameter, table element, host parameter) |
| `E105` | Type mismatch, invalid operand types, invalid condition, return type mismatch, or argument/assignment type error |
| `E106` | Unknown member, property, static member, enum case, or invalid native receiver |
| `E107` | Table literal elements have incompatible types |
| `E108` | Value is not callable, invalid receiver, or unknown package/native function |
| `E110` | Function or method argument count mismatch |
| `E111` | Assignment to a property without a setter |
| `E112` | Duplicate function, parameter, variable, or package binding |
| `E113` | Invalid return (bare return in a non-void function or a value return in a void function) |
| `E114` | Not all function paths return a value |
| `E200` | Executable statement outside a function |
| `E201` | Missing `fn main()` |
| `E202` | More than one `main` function |
| `E203` | `main` has parameters or a non-void result |
| `E204` | Unsupported operator or statement in the current backend |
| `E205` | CLI assembler/filesystem/metadata error, or compilation cancelled |
| `E206` | Source, package, or nesting resource limit exceeded |
| `E207` | Reserved or invalid export name |
| `E208` | `break` or `continue` outside a loop |
| `E210` | Package syntax error, including `export fn` in a package |
| `E211` | Duplicate package declaration or invalid package version |
| `E212` | Package dependency/manifest conflict, reserved built-in name, or reserved runtime module |
| `E213` | Cyrillic characters in a variable or parameter name |
| `E214` | Switch requires an else arm (not exhaustive) |
| `E215` | Duplicate switch case |
| `E216` | Switch case is not a constant |
| `E217` | A var is never reassigned; declare it const |
| `E218` | Assignment to a const binding |
| `E220` | A local declaration shadows an outer declaration or parameter |
| `E221` | Warning: unused local variable, parameter, or loop binding (use `_` prefix to ignore) |
| `E222` | Warning: unused selective import (use `_` prefix to ignore) |
| `E223` | Unreachable statements after a terminating control-flow statement |
| `E224` | A `GetView` reference is used after `Append`/`Resize` on its table |
| `E225` | An unused `result<T, E>` value is discarded, or `??` is applied to a `result<T, E>` |

Source positions are one-based. Instruction metadata maps runtime instructions to
statement spans rather than individual expressions; expression-level spans and local
variable/parameter/constant records are available in the additive debug metadata.
Native/runtime helper traps may have no direct mapping, in which case use the closest
mapped caller frame. Errors inside package functions name the package and its
line/column in the message; the diagnostic position is reported at `1:1` of the main
source.

## Limits and unsupported features

Nesting is limited to 256 levels in the parser; recursive lowering has a lower
guard of 32 because its frames are larger. Deeply nested parentheses, blocks, call
arguments, table literals, and `table<...>` types produce `E020`; an expression tree
that is deep without syntactically nested delimiters (for example a chain of
hundreds of `+` operators) produces `E206`. Default frontend budgets allow a 4 MiB
source file, 16 MiB of host-supplied package text in total, and 512 generated generic
specializations (`E206`). Hosts can configure these limits through `CompileBudgets`;
the CLI exposes them as build/check flags.

Not implemented in the language or current built-in packages:

- classes, closures, and exceptions;
- generic variant and enum declarations (generic functions and records are supported);
- type-argument inference for generic calls (use `name::<T>(...)`);
- general module globals beyond restricted scalar `state` (runtime initializers,
  managed values, and package state remain unsupported);
- `?:`;
- string indexing/slicing/iteration;
- network (planned for v0.4) or general process APIs beyond the explicit
  `operating_system` helpers; filesystem and date/time helpers live in `operating_system`
  (randomness seeds a PRNG from host entropy; `math:fixedRandomInt` is the
  deterministic variant);
- WASI, direct pointer operations, threads, async functions;
- garbage collection (AOM mode uses deterministic reference counting;
  MOM mode leaves allocations to the host/instance lifetime);
- JSON deletion/pretty-printing.

Limitations of the newer abstractions:

- lambdas are inline-only (not first-class values); `map`/`filter` are compiler
  transforms, with user functions of those names taking precedence;
- `filter` over record tables copies matching records; `table[|> condition]`
  returns an index list rather than element values;
- escaping slices retain bounds and generation checks; `slice:GetView` is the
  borrowed in-place record view, while `slice:Set` copies values into elements;
- no operating-system, architecture, build-mode, or target introspection
  intrinsics are exposed.

The roadmap records planned language and package work. The embedding host controls
memory, fuel, and execution time; Yenscript itself cannot interrupt a running function.
