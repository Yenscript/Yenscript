# Packages and native APIs

`.ysp` files are manifests, native host declarations, and optionally Yenscript
function implementations compiled into the importing module. They are not executable
plugins: `system`, `math`, `json`, `encoding`, `text`, `collections`, `testing`, `csv`, `config`, and `operating_system` are embedded, and other packages come from files
or host-supplied text. Built-in package APIs are documented in
[Built-in packages](builtin-packages.md).

Ordinary `.ys` source modules are a separate mechanism from `.ysp` package
manifests. They are imported with `using module "path.ys" as alias;` and can expose
functions, records, and top-level constants; see
[Modules](language.md#modules). Module paths also resolve relative to the importing
source file.

## Resolution

```yenscript
using package system;
using package local as l;
using package "../packages/custom.ysp" as custom;
using package "C:/Users/Me/Documents/host.ysp" as host;
from system import *;
from custom import *;
fn main() { console:print("ready"); }
```

Named `local` resolves to `local.ysp` beside the source. Explicit relative paths
resolve against the source directory. Dependencies resolve against the declaring
package's directory, not the process working directory. Absolute paths are supported.
Use forward slashes on Windows or escape backslashes inside quoted strings.

`using` registers a package; `from` exposes declarations from an already registered
package. The wildcard form `from pkg import *;` exposes all declarations; the named
form `from pkg import sqrt, factorial;` exposes only the selected top-level
functions, objects, types, enums, or module constants. An alias replaces the
package's source-visible name. `from` must follow its `using`. Bindings are per
source file and do not leak.

The same `using package ...;` / `from ... import ...;` declarations are accepted
inside `.ysp` manifests before the package declarations. This lets package
implementations reuse other packages instead of duplicating helpers. For
example, the embedded `operating_system` package imports `convert` and `strings`
from `system` and calls them as `convert:intToString(...)` and
`strings:byteAt(...)`.

```text
package uses_system;
version "1.0.0";
using package system;
from system import convert;

fn show(value: int): string { return convert:intToString(value); }
```

The CLI loads packages referenced by manifest imports using the same built-in
or file resolution rules as source imports. Keep a `requires "file.ysp" version
"...";` declaration when an exact version dependency is needed; a plain import
does not add version validation by itself.

The CLI resolves each package reference to a canonical package identity: a normalized
absolute file path for a file package (or the built-in name for an embedded package).
The same file may be reached through different reference strings such as `custom.ysp`
and `./custom.ysp`; both resolve to one identity and one package. A reference that
resolves to two different files is rejected as ambiguous.

The editor-facing source still uses reference strings (and aliases), but validation,
cycle detection, same-name checks, and diagnostics use canonical identities. Embedders
can pass a reference-to-identity map explicitly with
`compileWithPackageIdentitiesAndModules`; the older `compileWithPackages` API keeps the
reference itself as the canonical identity for compatibility.

The resolver rejects cycles, missing files, conflicting references, and invalid
manifests. The core validates missing/cyclic dependencies and exact version matches
also for embedding callers. Version constraints are **exact strings**, not semver
ranges or a package manager. A dependency is loaded for type checking/linking, not
automatically wildcard-imported into source scope. Files sharing a manifest name
must have identical declarations and version (ignoring their reference/identity);
conflicting definitions are rejected.

Package dependency diagnostics are structured: the `Diagnostic` carries the canonical
`File`, the `requires` span as `Position`/`EndPosition`, and the CLI renders it against
the package source rather than the main source. Missing files (`E205`), version
mismatches, cycles, and manifest conflicts (`E212`) follow this path. Hosts can also
inspect `WasmPackage.Identity` for canonical-identity-aware tooling.

## Embedded packages

`system`, `math`, `json`, `encoding`, `text`, `collections`, `testing`, `csv`, `config`, and `operating_system` are built in. Their `.ysp` texts are embedded resources
of the `Yenscript.Core` assembly (`Wasm/system.ysp`, `Wasm/math.ysp`,
`Wasm/json.ysp`, `Wasm/encoding.ysp`, `Wasm/text.ysp`, `Wasm/collections.ysp`, `Wasm/testing.ysp`, `Wasm/csv.ysp`, `Wasm/config.ysp`, `Wasm/operating_system.ysp`, with logical names `Yenscript.Core.Wasm.<name>.ysp`).
`WasmPackages.loadBuiltin` reads one through `GetManifestResourceStream`,
`WasmPackages.loadSystem` is the `system` shortcut, and `WasmPackages.loadBuiltins`
returns all embedded packages. The published compiler embeds `Yenscript.Core` (and therefore
these resources) inside `yenscriptc.exe` through Native AOT.

The CLI resolver skips built-in references instead of looking for files, and the
compiler core knows all embedded packages before validation. A
host-supplied source map containing a `system`, `math`, `json`, `encoding`, `text`, `collections`, `testing`, `csv`, `config`, or `operating_system` key is rejected
with `E212` ("The built-in ... package cannot be replaced"). User packages cannot
declare one of those package names or use the reserved `__yenscript` host module.

Built-in native declarations target either the host-facing `env` module (`console`)
or the internal `__yenscript` module. The latter resolves to portable runtime
functions emitted by the compiler (`WasmBuiltins.fs` and `WasmJson.fs`) and adds no
external imports. Built-in packages are known to the compiler, but only code
reachable from `main` and exported functions is emitted: functions, string data,
and host imports of unused packages or unused package functions are pruned. The
minimal `fn main() {}` module has no `env` imports. Other packages still require
explicit `using package` declarations.

Built-in package API names are matched case-insensitively (`math:Factorial`,
`convert:IntToString`, `doc:isnull()`). Package aliases and references, identifiers in
source, and declarations in custom `.ysp` packages remain case-sensitive.

For each compilation the compiler loads only the built-in packages referenced by
the main source, user packages, and module texts, plus their transitive built-in
dependencies. Parsed package definitions are cached per built-in reference, so
unrelated built-in libraries do not add frontend work even though their emitted
code is always subject to the normal reachability/DCE pass.

## Manifest and host declarations

```text
package custom;
version "1.0.0";
requires "base.ysp" version "1.0.0";

native function add(left: int, right: int): int @host "host" "add";
native object output {
    method write(message: string): void @host "host" "write";
}
native enum Mode { First; Second; }
native type ManagedHandle @managed { }
native type Counter {
    property Value: int @get "host" "counter_get" @set "host" "counter_set";
    method Add(amount: int): int @host "host" "counter_add";
    static Default: Counter @host "host" "counter_default";
}
native function create(): Counter @host "host" "counter_create";
```

- Package header and version are required; dependencies precede declarations.
- `@host "module" "name"` identifies a WASM import, not an F# implementation.
- Functions and objects use the listed parameters.
- Instance methods receive an implicit first i32 handle parameter.
- Property getters take the handle; setters take handle then value. Omit `@set`
  for read-only properties. Properties are backed by the host, not compiler memory fields.
- Static members are zero-argument host getters.
- Enum cases are distinct typed constants numbered from zero.
- String host arguments expand to `(ptr, len)`. String returns are a descriptor
  reference. Table/native values are i32 references/handles. See [ABI](embedding.md).
- Package manifests may declare records: `record Point { x: int; y: int; }`. They are
  imported like other package declarations; after importing `Point`, the type can
  be used as `Point` or `alias.Point` and record literals use
  `Point { x: ..., y: ... }`.
  Records and functions in package code may declare type parameters and are
  monomorphized like source declarations. Generic variants and enums are not
  supported. Opaque type declarations may have empty bodies; user-defined
  classes are not implemented. Built-in generic types are `table<T>`,
  `map<K, V>`, `set<T>`, `option<T>`, and `result<T, E>`.
- `@managed` marks a native type whose values are managed by the compiler in
  `@AutomaticOwnershipManagement` mode. The package must also declare
  `retain`, `release`, `adopt`, and `publish` native functions; in manual mode
  the type remains an ordinary opaque handle. Ordinary strings and tables are
  managed automatically in that mode without package declarations.
- `system`, `math`, `json`, `encoding`, `text`, `collections`, `testing`, `csv`, `config`, `operating_system`, and module namespace `__yenscript` are reserved.

At instantiation the embedder must provide the declared host imports, including
imports of resolved dependencies even when not called by the entry function.
Do not declare operating-system capabilities unless the host intends to grant them.

## Yenscript functions in packages

A `.ysp` file may contain ordinary `fn` declarations alongside `native` declarations.
Package functions are compiled into the importing module; they are not host imports.

```text
package helpers;
version "1.0.0";

native function add(a: int, b: int): int @host "host" "add";

fn square(value: int): int {
    return value * value;
}

fn addThenSquare(a: int, b: int): int {
    return square(add(a, b));
}
```

Main source imports package functions like native functions: `from alias import *;`
imports all names, `from alias import name;` imports only the selected names, and
imported names are callable unqualified or qualified (`alias:name(...)`). `using`
alone exposes nothing. Native and Yenscript declarations share the package namespace,
so duplicate names are rejected
(`E211`). `export fn` is not allowed in packages (`E210`).

Package functions may call each other and themselves recursively, call native functions
and object methods declared in the same package, and use the package's native
types/enums. They may also import another package's functions, objects, types, and
enums with `using package`/`from ... import ...`; strict import visibility applies
inside package implementations too. Statement-level source markers are not emitted
for package bodies, so
`meta.json` describes the main source only. Errors inside package functions name the
package and its line/column in the diagnostic message; the diagnostic position is
reported at `1:1` of the main source.

## Machine signatures

Native declarations are resolved to typed internal and external `FuncSig` values:
`float` is f32; int/bool/enums/handles/tables are i32. An internal string argument is
still one i32 descriptor reference; its external host import still receives two i32
values (ptr/len). Explicit string-parameter metadata preserves this adaptation without
storing source-type strings in WASM IR.

`float` is a valid `.ysp` type and maps to `f32` in both internal and external host
signatures. Package versions still match exactly, and there are no implicit numeric
conversions.

## Built-in packages

The built-in package APIs are documented in [Built-in packages](builtin-packages.md):

- `system` - `console`, `strings`, and `convert`;
- `math` - integer and float math functions;
- `json` - `Json` handles, parsing, serialization, accessors, and builders;
- `encoding` - hex, base64, UTF-8 conversion, and byte buffers.
- `text` - high-level byte/UTF-8 string operations.
- `collections` - typed stacks and an int queue.
- `testing` - assertions, typed equality helpers, and explicit failure without a test runner.
- `csv` - CSV parsing/stringifying, headers, row accessors, and filesystem helpers.
- `config` - `.env`, INI, TOML, and YAML configuration parsing over `operating_system` filesystem helpers.
- `operating_system` - host-backed args/env/cwd/time/sleep/exit (use `as os`).

`table<T>` is a built-in type constructor, not a package; it is also documented in
[Built-in packages](builtin-packages.md).

## Extending the host

The built-in packages expose filesystem, date/time, environment, and process-exit
helpers through `operating_system`, plus PRNG helpers through `math`. They do not
provide network, thread, or general process-spawning capability. Declare such APIs
in an external `.ysp` and link them in an embedding application. A package file
alone does not implement its functions.

Filesystem access is already available in `operating_system`; it is not a
separate future package. Network capability is planned for v0.4, while crypto and
regex libraries are deferred to v0.5 or later. Future libraries remain explicit
host capabilities rather than implicit compiler/runtime features.
