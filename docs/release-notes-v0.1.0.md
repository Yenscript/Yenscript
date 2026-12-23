# Yenscript v0.1.0 release notes

This release is the first release of the embeddable core WebAssembly compiler
line. It is a breaking migration from the previous implementation line.

## Highlights

- F# compiler core and C# CLI with a typed WebAssembly IR, WAT emission, and
  embedded WABT `wat2wasm`.
- `int`, `bool`, `float`, `string`, `table<T>`, enums, native host types/objects,
  records with value semantics, and `table<Record>`.
- Automatic ownership/reference counting for strings, tables, records, and
  `@managed` native handles.
- Built-in AOM namespace for the Yenrun host ABI: no AOM package manifest or
  import is required, manual mode uses integer handles, and automatic mode uses
  `AomHandle` with compiler-managed ownership.
- Package manifests (`.ysp`) and ordinary `.ys` modules, with nested imports and
  canonical package identities.
- Selective named imports (`from math import sqrt;`) in addition to wildcard
  imports, and reachability pruning that removes unused built-in packages,
  functions, host imports, and string data from the emitted module.
- Strict import visibility: `using package` only registers an alias; declarations
  are accessible only after an explicit `from ... import ...` (named or `*`),
  unqualified or through the alias.
- Function-body diagnostics recover at statement granularity and report multiple
  errors from the same function body.
- The embedded `math` package now includes `Vec4`, `Mat4`, and `Quat` geometry
  types with interpolation/angle utilities, vector extras, 4×4 matrix helpers,
  and quaternion rotation/slerp operations.
- `operating_system` now includes date/time records, civil-calendar conversion,
  ISO formatting/parsing, arithmetic, and a typed argument parser for flags,
  options, and positionals.
- `collections` now includes int/float/string deques and an int max-priority
  queue in addition to stacks and the int queue.
- Package manifests can import declarations from other packages using
  `using package`/`from ... import ...`; `operating_system` reuses
  `system.convert` and `system.strings` instead of duplicating helpers.
- Built-in `map<K,V>` and `set<K>` types are available in the language with
  hashing, automatic ownership, constructors, `TryGet`, key/value extraction,
  and `for-in` iteration. The `null` literal was removed; `option<T>` and
  `result<T,E>` provide explicit absence/error values, and variables require
  initializers.
- `operating_system` now exposes filesystem helpers for UTF-8 text files,
  directories, rename, existence checks, and listing over explicit
  `env.os_fs_*` host callbacks.
- `config` loads `.env`, `.ini`, `.toml`, and `.yaml`/`.yml` configuration
  files over the filesystem helpers.
- Source files and modules can declare user-defined enums and use them in
  exhaustive `switch` statements/expressions.
- Strict scope/lifetime diagnostics: no variable shadowing or unreachable code,
  no using a `GetView` after table growth, and no discarded `result` values.
  Unused locals, parameters, and imports are reported as warnings; prefix names
  with `_` to acknowledge intentional disuse.
- Modules inherit the root program's ownership mode unless they declare their
  own; automatic ownership now covers records in imported modules. Source
  metadata maps module function bodies with per-mapping `file` paths, and Wasm
  function names are emitted for readable backtraces.
- `os:sleepMillis` exposes sub-second pacing over the existing
  `env.os_sleep_millis` host import.
- `switch` statements/expressions, `if` expressions, string interpolation,
  compile-time constants, `export fn`, and deterministic PRNG/OS helper packages.
- Cross-target Yenrun executable packing: a Windows, Linux, or macOS Yenrun
  bundle can append a wasm module to a host for any supported target
  (`win-x64`, `linux-x64`, `osx-x64`, `osx-arm64`).
- Expanded `system.console` terminal/TUI API in Yenscript: newline-free and raw
  output, flush, clear/region/scroll/alternate-screen operations, cursor and
  attribute control, 256/RGB colors, terminal size/TTY detection, key polling
  and EOF helpers. The high-level methods live in the `system` package over the
  new `env.console_write` and `env.console_control` host imports.

## Requirements and compatibility

- Build: .NET 9 SDK (a newer SDK may build; managed execution needs a .NET 9
  runtime, as described in the README).
- Published Native AOT compiler binaries are self-contained.
- Compiler archives are provided for `win-x64` (Native AOT) and self-contained
  single-file builds for `linux-x64`, `linux-arm64`, `osx-x64`, `osx-arm64`, and
  `win-arm64`.
- Official WABT 1.0.42 `wat2wasm` is embedded for Windows/Linux x64, Linux arm64,
  and macOS arm64; Windows arm64 and macOS x64 builds accept an explicit
  `--wat2wasm` tool.
- Generated modules export `memory`, `alloc`, `free`, and `_start`; individual
  source functions may add `export fn` exports.
- WebAssembly metadata uses version 2.

## Not included in v0.1

- Garbage collection and cyclic-reference handling.
- WASI, threads, async/await, and event-oriented runtime support.
- User-defined generics, closures, maps, and `result`/`option`.
- Filesystem/network/process APIs beyond explicit host packages.
- Compiler archives for 32-bit x86 or other unlisted runtime identifiers.

## Known release notes

- Native AOT compiler artifacts are built on matching native runners by the
  release workflow. Native AOT cross-OS compilation is not supported by .NET;
  the other compiler archives on the release page are self-contained single-file
  builds.
- The Windows default-host Yenrun CI verification is still separate from the
  Linux default-host job.
- Package security review results and accepted risks are recorded in
  `DEPENDENCIES.md`.
