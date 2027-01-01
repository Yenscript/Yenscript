# Yenscript

An embeddable, statically typed language that compiles `.ys` programs to **core WebAssembly**.
The compiler core uses F# / .NET 9; the CLI uses C# / .NET 9.

Pipeline: `.ys > Parser > type checking and lowering > WASM IR > YenForge optimizer > WAT > wat2wasm > .wasm + .meta.json`.
The core never reads the filesystem or starts processes; the CLI assembles WAT with the
WABT `wat2wasm` binary embedded in it.

Optimization is organized through the [YenForge](docs/yenforge.md) pipeline. `O3` is the
default (`structured-cse`, `peephole`, `dead-write-elimination`, and
`ssa-value-numbering` for functions up to 2048 instructions). `O2` is the conservative
fallback with a 512-instruction GVN budget. The SSA phase is built on `ForgeCfg`,
`ForgeUseDef`, `ForgeSsa`, `ForgeValues`, `ForgeValueNumbering` and `ForgeGvn`.
`O0` bypasses optimization. `WasmCompiler.lowerWithOptions` lets embedders choose a
`YenForge` level explicitly.

The current development line is **v0.2**. Remaining language, library, console,
tooling and release work is tracked in the
[v0.2 checklist](docs/v0.2-checklist.md); no v0.2.0 tag exists yet.

## Example

```yenscript
using package system;
from system import *;

fn factorial(n: int): int {
    if (n <= 1) { return 1; }
    else { return n * factorial(n - 1); }
}

fn main() {
    const result: int = factorial(5);
    console:print("result=" + convert:intToString(result));
    for (var i: int = 0; i < 3; i = i + 1) {
        console:warning("iteration");
    }
}
```

The required entry point is `fn main()`, with no parameters and a void return type.
Package/module imports, records, constants, and function declarations remain at
module scope; executable statements belong inside functions. The host explicitly
calls the `_start` export once; there is no WASM start section.

## Build the compiler

Use the .NET 9 SDK or a compatible newer SDK; `global.json` accepts both.
A newer SDK alone is not sufficient to run the projects: they target `net9.0` with a
pinned runtime version, so `dotnet test` and managed execution need a .NET 9 runtime
installed. On a machine that only has a newer runtime, install .NET 9 or set
`DOTNET_ROLL_FORWARD=Major` for local verification. Native AOT binaries published by
`scripts/publish.sh` are self-contained and do not need a runtime.

```sh
dotnet restore Yenscript.sln
dotnet build Yenscript.sln -c Release -warnaserror
dotnet test Yenscript.sln
dotnet tool restore
dotnet fantomas src/Yenscript.Core --check
dotnet fantomas tests/Yenscript.Core.Tests --check
```

## Compile a program

The CLI embeds WABT `wat2wasm` 1.0.42 for Windows and Linux x64, so `build` works
without installing WABT or passing `--wat2wasm`. Generated WASM modules do not require
WABT or .NET at runtime. The optional `--wat2wasm <path>` flag overrides the embedded
tool with an external executable.

```sh
dotnet run --project src/Yenscript.Cli -- build examples/hello.ys -o artifacts/hello.wasm
dotnet run --project src/Yenscript.Cli -- check examples/hello.ys
```

`build` and `check` print their compilation stages to stderr:

```text
[1/8] read source
[2/8] load packages
[3/8] parse source
[4/8] resolve packages, signatures and exports
[5/8] lower functions
[6/8] emit WebAssembly text
[7/8] assemble WebAssembly
[8/8] write artifacts
```

After Native AOT publishing:

```sh
yenscriptc build examples/hello.ys -o hello.wasm
yenscriptc build examples/hello.ys -o hello.wasm --wat2wasm /path/to/wat2wasm # optional override
yenscriptc check examples/hello.ys
```

Outputs: `hello.wasm`, `hello.wat`, and `hello.meta.json`.
`check` writes no files and does not invoke `wat2wasm`. Diagnostics include a code and source position.
Exit codes: 0 for success, 1 for failure. Previous outputs are not replaced until assembly
and metadata generation succeed. The three output files are not a single atomic transaction.
`build` and `check` also accept `--max-source-bytes`, `--max-package-bytes`, and
`--max-generic-specializations`; exceeding a budget reports `E206`, and a cancelled
host compilation reports `E205 Compilation cancelled`.
The embedded binary is extracted to a unique temporary directory for the build and removed
afterwards. `yenscriptc` invokes no other external tools; `wasm-tools` and additional WABT
utilities are used only by repository tests and CI. See `scripts/install-wabt.py` and the
[WABT license](src/Yenscript.Cli/Tools/WABT-LICENSE.txt).

## Packages

`system`, `math`, `json`, `encoding`, `text`, `collections`, `testing`, `csv`, `config`, and `operating_system` are embedded packages. For example, `console` is an
object in `system`, while `math`, `json`, `encoding`, `text`, `collections`, `testing`, `csv`, `config`, and `operating_system` are separate packages
(`using package math; from math import *;` and
`using package json; from json import *;`). Other `.ysp` files are loaded by the CLI
or embedding application:

```yenscript
using package custom as c;
using package "../packages/tools.ysp" as tools;
using package "C:/Users/Me/Documents/host.ysp" as host;
from tools import *;
```

Importing a package only exposes its declarations. The JSON parser/stringifier
runtime is linked into WAT only when the program actually uses a JSON host
function; importing `system` alone does not include the JSON runtime. Optional
table/slice helpers are likewise emitted per operation.

A named package is located beside the `.ys` file as `custom.ysp`. Relative paths are
resolved against the source file; dependencies are resolved against the package file.
Absolute paths are allowed. Restrict resolver access in the host when handling untrusted input.
A package declares a host API through native declarations (the host links their WASM
imports) and may also contain Yenscript functions, which are compiled into the module
that imports the package.

## Modules

An ordinary `.ys` file can be imported as a module. Module paths are resolved relative
to the importing source file, in the same way as package paths:

```yenscript
using module "lib/geometry.ys" as geometry;
from geometry import *;

fn main() {
    const p: Point = Point { x: 3.0, y: 4.0 };
    console:print(convert:floatToString(geometry:length(p)));
    console:print(convert:floatToString(length(p)));
}
```

`using module` only registers the alias. `from <alias> import name;` imports just that
function, record, or constant; `from <alias> import *;` imports all declarations.
Imported names work both unqualified and qualified (`geometry:length(...)`,
`geometry.Point`); nothing is accessible through `using` alone. Modules can
themselves use packages and other modules, and may carry their
own ownership directive. Only the executing file needs the single `fn main()` entry
point.

## Ownership modes: AOM and MOM

Yenscript has exactly two deterministic memory-management modes:

- **AOM — AutomaticOwnershipManagement** (`@AutomaticOwnershipManagement;`):
  the compiler manages ordinary strings, tables, and `@managed` native handles
  with deterministic reference counting and no garbage collector.
- **MOM — ManualOwnershipManagement** (`@ManualOwnershipManagement;`): the default
  when no directive is present; ownership is explicit and programmer-controlled,
  and records/table allocations are not reclaimed automatically.

The old `Managment` spellings are accepted only as compatibility aliases for
these same two modes. Historical labels such as "Legacy", "MAOM", and "AAOM" do
not add modes: Legacy is implicit MOM, MAOM is explicit MOM, and AAOM is AOM.
The built-in handle namespaces (`aom` in AOM mode and `mom` in MOM mode) and
Yenrun's host-side `aom` object manager are a separate host ABI for `@managed`
objects, not a third ownership mode.

An optional directive at the very beginning of a file selects the mode:

```yenscript
@AutomaticOwnershipManagement;
```

In MOM (`@ManualOwnershipManagement;`, the default explicit model), ownership
uses the manual allocator/lifetime model. In AOM (`@AutomaticOwnershipManagement;`),
the compiler manages ordinary strings and tables with deterministic reference
counting and inserts the same ownership operations for native package types
marked `@managed`. It does not use GC, and ordinary code does not import AOM.
The host object-manager ABI needs no package import: in MOM the built-in
namespace is `mom` (integer handles), and in AOM it is `aom` (`AomHandle` with
compiler-managed ownership; built-in packages `mom.ysp` and `aom.ysp`
respectively). Both call host imports in module `aom`; the compiler emits those
imports only when a handle namespace is used.
Imported modules without their own ownership directive inherit the program's
mode; MOM does not automatically reclaim record allocations.
See [Language reference](docs/language.md) and [Packages](docs/packages.md).

## Execution and embedding

Modules export `memory`, `alloc(i32)->i32`, `free(i32,i32)`, and `_start()`.
Each source `export fn` adds one named export with the function's machine signature
(i32 slots, or f32 for `float`).
The `env` functions a module can import include `console_print`, `console_warning`,
`console_error` (each accepting UTF-8 `(ptr, len)`), `console_read(ptr, capacity) -> written`,
`console_write(ptr, len)` for newline-free output, `console_control(command, argument) -> i32`
for terminal/TUI queries and controls,
`console_beep(milliseconds, frequency) -> ()`,
`console_get_background_color() -> color`, `console_set_background_color(color) -> ()`,
`console_get_text_color() -> color`, `console_set_text_color(color) -> ()`,
`console_reset_color() -> ()`, and `random_bits() -> i32`.
The embedded `operating_system` package additionally uses `os_args_count`,
`os_arg_length`, `os_arg_byte`, `os_env_length`, `os_env_byte`, `os_cwd_length`,
`os_cwd_byte`, `os_chdir`, `os_now_seconds`, `os_monotonic_millis`, `os_monotonic_micros`,
`os_sleep_millis`, and `os_exit`. Only host imports reachable from `main` and
exported functions are emitted; a minimal module has no `env` imports, and hosts
only need to implement the imports actually declared by the module. `console:error`
does not terminate the program.

`wasmtime run hello.wasm` alone is insufficient: the standard CLI does not supply
our `env.console_*` imports. The default host is
[Yenrun](https://github.com/Yenscript/Yenrun) (MIT, F# core + C# CLI), developed
alongside the compiler. From a checkout of that repository:

```sh
dotnet publish src/Yenrun.Cli/Yenrun.Cli.csproj -c Release -r win-x64 \
  --self-contained true -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true -o artifacts/publish/win-x64

artifacts/publish/win-x64/yenrun.exe run hello.wasm
artifacts/publish/win-x64/yenrun.exe pack hello.wasm -o hello.exe
./hello.exe
```

Yenrun provides the `env.console_*` imports, a fuel budget (`--fuel`), a
memory ceiling (`--max-memory-mib`), exit code 1 for traps, and one instance per
execution. `pack` bakes the host and module into one executable that runs without
a separate `.wasm` file or .NET runtime. It does not implement package-specific
imports, so modules that use them need an embedder that links those functions.

A Python reference host is included for fixtures with custom host packages
(`external`, `objects`) and demonstrates `.meta.json` trap mapping:

```sh
python -I -m pip install wasmtime==38.0.0
python -I scripts/run-wasm.py hello.wasm
```

The Python host limits fuel, does not link WASI, catches traps, and uses `.meta.json` to
report source positions. A Rust/Wasmtime example is included in [Embedding](docs/embedding.md).
The application is responsible for linking additional native functions.

Pure .NET API:

```fsharp
Core.compile source // Result<string, Diagnostic list>: WAT
Core.compileWithPackages (Map.ofList ["../packages/host.ysp", packageText]) source
```

The second API does not read files. Keys are exact references from source/dependency declarations.
The public API returns WAT text, not binary WASM disguised as a string.

## Documentation

- [Language reference](docs/language.md)
- [Built-in packages](docs/builtin-packages.md)
- [Packages](docs/packages.md)
- [ABI, source maps, and embedding](docs/embedding.md)
- [Roadmap](roadmap.md)
- [v0.2 checklist](docs/v0.2-checklist.md)
- [v0.1 checklist (legacy)](docs/v0.1-checklist.md)
- [Changelog](CHANGELOG.md)
- [Dependencies](DEPENDENCIES.md)
- [Zed extension](https://github.com/Yenscript/zed-extension)

## Verification

Unit tests cover parsing, type checking, IR/emission, manifests, resolution, and metadata.
End-to-end fixtures are assembled by real WABT and executed by Wasmtime with bounded fuel:
conditions/loops, short-circuiting, recursion, strings, tables, floats, built-in math and
JSON, native objects, external packages, the built-in packages, source-mapped traps, and
host-callable exports. The same modules are executed under Node/V8 (no fuel accounting) as a second-engine check. CI
also builds the default host Yenrun and runs the console-compatible fixtures and a
packed executable with it.

The [benchmark suite](benchmarks/README.md) compares eight matching Yenscript
and C# workloads, validates their checksums, and records end-to-end wall-clock
results.

The separate [cross-language benchmark repository](https://github.com/Yenscript/benchmark)
also compares Yenscript with C#, F#, Java, Kotlin, Lua, Python, Ruby,
JavaScript, PHP, VBScript, and PowerShell across the base and newer
enum/result/map/set/record workloads, plus sort, prime-sieve, and matrix
workloads.

```sh
python -I -m pip install wasmtime==38.0.0
bash scripts/wasm-integration.sh
node scripts/node-wasm-test.mjs artifacts/wasm-integration   # Node 20+ / V8
bash scripts/publish.sh win-x64   # Windows with C++ Build Tools
bash scripts/publish.sh linux-x64 # Linux with clang and zlib1g-dev
```

The compiler is published with Native AOT for Windows/Linux x64. WABT `wat2wasm` 1.0.42
(Windows/Linux x64) is embedded in the CLI, so no external assembler is required. The
WASM backend uses i32, f32, UTF-8, and linear memory. AOM releases
acyclic managed values by deterministic reference counting; cyclic-reference
collection is not implemented. Detailed limitations are documented in the ABI
reference. This backend is incompatible with earlier versions.

## License

[MIT License](LICENSE). Copyright (c) 2026 CopperIron8.
WABT, Wasmtime, and NuGet dependencies retain their respective licenses. The embedded
WABT `wat2wasm` binaries are Apache-2.0; see
[src/Yenscript.Cli/Tools/WABT-LICENSE.txt](src/Yenscript.Cli/Tools/WABT-LICENSE.txt).
