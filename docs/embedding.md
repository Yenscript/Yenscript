# WebAssembly ABI and embedding

The output is core WebAssembly v1, not a component and not a WASI executable.
The compiler runs as a .NET library or CLI; it is not itself shipped as WASM.
WAT is assembled by WABT `wat2wasm`. The CLI embeds that tool; the pure compiler core
returns WAT and leaves assembly to its host. The emitter never writes binary opcodes.

## Module contract

Exports:

- `_start() -> ()`: calls the source `main`. The host invokes it once.
- `memory`: linear memory, initially large enough for static literals.
- `alloc(size: i32) -> i32`: returns an eight-byte-aligned allocation.
- `free(ptr: i32, size: i32)`: releases exactly that allocation.
- One export per source `export fn`, named after the function and carrying its machine
  signature (i32 slots, or f32 for `float`). These are ordinary module functions that may
  also be called from Yenscript code; parameters and results follow the value layout below.

There is no WASM start section. Instantiation does not execute source code.
The source `main` takes no arguments and returns void.

Imports are emitted only for functions reachable from `main` and exported
functions. When used, console imports include `env.console_print`,
`env.console_warning`, `env.console_error`, each `(i32 ptr, i32 byteLength) -> ()`,
plus `env.console_read(i32 ptr, i32 capacity) -> i32` for `console:read()`. The read
import writes at most `capacity` UTF-8 bytes of one input line into linear memory
and returns the number of bytes written. `env.console_beep(i32 milliseconds, i32 frequency) -> ()`
plays a tone for `console:beep(milliseconds, frequency)`. Reachable uses of
`random`/`randomInt` import `env.random_bits() -> i32`; `_start` calls it once to
seed the random generator before `main` runs. A module that does not use random
functions has no `random_bits` import.
Color properties use `env.console_get_background_color() -> i32`,
`env.console_set_background_color(i32) -> ()`,
`env.console_get_text_color() -> i32`, and
`env.console_set_text_color(i32) -> ()`, and `env.console_reset_color() -> ()`.
Native declarations in resolved packages are linked as imports, not executable plugins.
Yenscript functions declared in packages are compiled into the module instead.
Portable built-in math, JSON, string, and conversion routines do not import host
functions beyond `env.random_bits`, but the embedded `operating_system` package
adds host callbacks: `os_args_count`, `os_arg_length(i32)`, `os_arg_byte(i32,i32)`,
`os_env_length(ptr,len)`, `os_env_byte(ptr,len,position)`, `os_cwd_length`,
`os_cwd_byte(i32)`, `os_chdir(ptr,len)`, `os_now_seconds`, `os_monotonic_millis`,
`os_monotonic_micros`, `os_sleep_millis(i32)`, and `os_exit(i32)`. Filesystem callbacks are
`os_fs_exists(ptr,len)`, `os_fs_is_file(ptr,len)`, `os_fs_is_dir(ptr,len)`,
`os_fs_read_length(ptr,len) -> i32`, `os_fs_read_byte(ptr,len,position) -> i32`,
`os_fs_write(pathPtr,pathLen,dataPtr,dataLen)`, `os_fs_append(...)`,
`os_fs_mkdir(ptr,len)`, `os_fs_mkdir_all(ptr,len)`,
`os_fs_remove_file(ptr,len)`, `os_fs_remove_dir(ptr,len)`,
`os_fs_rename(oldPtr,oldLen,newPtr,newLen)`, `os_fs_list_count(ptr,len) -> i32`,
`os_fs_list_length(ptr,len,index) -> i32`, and
`os_fs_list_byte(ptr,len,index,position) -> i32`. Byte callbacks return UTF-8
bytes in `0..255`; hosts may terminate the process on `os_exit` and choose their
own filesystem permission policy.

## Value layout

All scalar slots and references are i32 except float, which is IEEE-754 f32; stored
little-endian.

| Value | ABI |
| --- | --- |
| int | signed i32 |
| float | IEEE-754 f32 |
| bool | i32 0/1; the host must return canonical values |
| string inside generated code | pointer to an eight-byte descriptor |
| string argument to external host | two arguments: payload ptr, byte length |
| string returned from host | one i32 pointer to a string descriptor |
| table | i32 pointer to a 16-byte descriptor with a payload pointer |
| native object | opaque i32 handle owned/validated by the host; 0 means null |
| enum | i32 ordinal; host must respect its declaration |

String descriptor: `[payloadPointer: u32, byteLength: u32]`. Literals and their
immutable bytes reside in data segments. A host returning a string uses `alloc`
to allocate descriptor + UTF-8 bytes, writes the descriptor and payload, and returns
the descriptor pointer. Never free a returned string while generated code can use it.
Strings are immutable by language convention, not protected memory regions.

Table descriptor (v2): `[elementCount: u32, capacity: u32, payloadPointer: u32,
reserved: u32]`. Normal tables store four-byte elements at `payloadPointer`: an
integer, boolean, enum ordinal, native handle, f32 float, or reference to a
string/nested table. Flat `table<record>` payloads store inline 4-byte record fields
with a compile-time element stride. A literal allocates its initial payload directly
after the 16-byte descriptor (`descriptor + 16`); `Append` and `Resize` may allocate a
separate payload and update the descriptor's pointer, so table aliases remain valid.
Tables are mutable; aliases share contents. `Get`/`Set` trap for null or invalid
indices. `Append`/`Resize` are compiler/runtime operations; their payload buffers use
the raw allocator and are freed with the descriptor in AOM mode.
Length of a string is its byte length.

## Portability and required features

The output is a core WebAssembly binary (format version 1) with no operating-system,
filesystem, or CPU-specific code. The same bytes run on any engine that implements the
required features, on any operating system and architecture.

Required features:

- WebAssembly MVP: i32 arithmetic, linear memory, `memory.grow`/`memory.size`,
  imports/exports, and traps.
- Bulk memory operations (`memory.copy`), used by string concatenation (`+`). This is a
  standardized post-MVP feature supported by Wasmtime, V8, SpiderMonkey, Wasmer, and
  WasmEdge. Engines limited to strict MVP will reject the module.

Not standardized and supplied by the host:

- `env.console_print`, `env.console_warning`, `env.console_error`,
  `env.console_read`, `env.console_beep`, `env.console_get_background_color`,
  `env.console_set_background_color`, `env.console_get_text_color`,
  `env.console_set_text_color`, `env.console_reset_color`, `env.random_bits`, the
  `env.os_*` imports, and any package
  imports declared by the module;
- fuel or time limits, memory ceilings, stack size, and trap/error reporting;
- the `alloc`/`free` ownership policy and the instance lifetime.

### Console control ABI

`env.console_control(command, argument) -> i32` uses these commands:

| Command | Meaning |
| --- | --- |
| `0`, `1` | Output width / height |
| `2` | Interactive TTY (`0`/`1`) |
| `3` | Read key with timeout in milliseconds |
| `4`, `5` | Poll key / read character |
| `6` | EOF (`0`/`1`) |
| `7`, `8` | Set raw mode / set echo |
| `9` | Flush |
| `10`, `11` | Enable VT processing / report ANSI support |
| `12`, `13` | Zero-based cursor x / y, or a negative value when unavailable |
| `14` | Capability bitmask: bit 0 cursor query, bit 1 mouse polling/capture |
| `15` | Poll one mouse event as a packed `i32` (`0` means none) |
| `16` | Enable/disable mouse capture from the argument |

Unknown commands and unsupported optional commands must return `0`. In particular,
a host without cursor or mouse support must report `0` for command 14; the standard
library then uses its fallback instead of assuming support. The packed mouse event
uses kind bits `0..2` (`1` move, `2` button down, `3` button up, `4` wheel), button
bits `3..5`, x bits `6..18`, and y bits `19..31`; coordinates are 13-bit values in
`0..8191`. The standard library's `console:pollMouse()` decodes this format and
returns `none()` for zero or unsupported hosts.

Consequences:

- A generic runner cannot execute the module by itself: `wasmtime run hello.wasm`
  fails without the `env` imports. Use an embedder or provide the imports yourself.
- `meta.json` offsets are binary offsets and are engine-independent; mapping them to
  a runtime stack frame depends on the engine's frame API (the examples use Wasmtime).
- The generated code is identical across build hosts: CI compares WAT/WASM hashes on
  Ubuntu and Windows. The compiler binary itself is platform-specific (Native AOT per
  RID) and embeds WABT `wat2wasm` for Windows/Linux x64.

Verified engines in CI: Wasmtime 38 (Python and Rust hosts) and Node 20/V8 for output,
trap, export, and allocator behavior. The Node harness has no fuel accounting or memory
ceiling hook, so budgeted execution stays covered by Wasmtime. Windows and Linux x64 are
exercised; other platforms are expected to work but are not yet covered by CI.

## Allocation and ownership

`alloc` grows memory as needed. A private 16-byte header precedes each returned
payload. A first-fit free list reuses freed blocks without splitting/coalescing.
Negative/overflowing sizes and failed memory growth trap. Zero-size allocation
still gets an aligned block. `free` checks alignment, recorded size and live state;
wrong sizes and double free trap. Pass the original requested size, not capacity.

The host may `alloc`, write bytes, read results, and `free` buffers it owns.
Do not free data-segment literals. Do not retain a pointer after free or free an
object still referenced by source code. Opaque handles belong to host-side storage,
not this allocator. Invalid native handles must be rejected by the host.

Yenscript has exactly two deterministic memory-management modes: **AOM**
(`AutomaticOwnershipManagement`) and **MOM** (`ManualOwnershipManagement`).
There is **no tracing garbage collector**: MOM dynamic strings/tables remain live
until freed by their owner or the instance is discarded. AOM adds deterministic
reference counting for acyclic values, described below. The `aom` and `mom`
namespaces are the host ABI for `@managed` handles (module `aom`), not a third
ownership mode.
Embeddings should still limit memory, fuel, and instance lifetime. No allocator
can make arbitrary host writes safe: a host can corrupt module memory.

In AOM (`@AutomaticOwnershipManagement;`), dynamic strings and tables allocated by
generated code carry a 16-byte managed header (marker, reference count, block
size) before their descriptor. The compiler inserts retain/release operations
for readers, copies, table element replacement, function parameters/returns, and
scope exits, so source-level allocations are reclaimed during execution without
a garbage collector. Values returned to the host are retained for host use and
are not reclaimed automatically; pointers returned by host calls without a
managed header are treated as borrowed. MOM (`@ManualOwnershipManagement;`) keeps
the original allocator/lifetime behavior.

## Instance lifetime and reclamation

The host owns the instance lifetime, not the module. In MOM
(`@ManualOwnershipManagement;`), generated code does not track roots, and the
host cannot reclaim source-allocated strings/tables directly: `free` requires
the exact requested size. Use bounded batches and a fresh instance when MOM
allocation pressure matters. In AOM (`@AutomaticOwnershipManagement;`),
compiler-inserted reference counting releases acyclic managed locals,
parameters, and container elements during execution; values returned to the
host stay retained. Reference cycles in managed records/variants are rejected
at compile time with `E028`, so AOM never creates one.

Plan around these lifetime rules:

- **One instance = one execution.** For MOM workloads with unbounded
  allocation, instantiate per request or job, invoke `_start` once, then drop
  the instance. AOM mode can reuse an instance while it stays within its
  memory budget, but host-held returns still accumulate.
- **Never rerun `_start`** in a partially executed instance; create a new one.
- **Pooling needs a retire policy.** If instantiation cost matters, keep a pool but
  retire an instance when `memory.size` growth or fuel consumption crosses a budget,
  or after a fixed number of executions. Do not reuse an instance whose `_start` trapped.
- **Observe pressure.** `memory` and fuel consumption are visible to the host; use
  them as the retirement signal. `scripts/run-wasm.py` accepts `--fuel` and
  `--max-memory-mib`.
- **Host buffers only.** Use `alloc`/`free` for memory the host itself writes and
  frees; do not guess the sizes of module-allocated objects.
- **Limits remain the backstop.** A memory cap and bounded fuel turn a leak into a
  contained trap instead of unbounded process growth.

There are no `heap_used`, allocation-counter, or reset exports. Adding them would be
an ABI change. Long-lived MOM instances that allocate dynamic strings in
loops need an explicit retirement policy; AOM mode removes acyclic
source-level allocations, and cyclic managed types are rejected at compile time
rather than left to a collector.

## Trap containment

Integer overflow, integer division, invalid table access, null dereference, invalid allocation,
stack exhaustion and fuel exhaustion may trap. Catch the runtime's trap/error at
the host boundary, log it, and decide whether to discard or reuse the instance.
A trap is not a process exit, but it also does not roll back preceding mutations.
Do not automatically rerun `_start` after a partially executed program.
`console:error` is only a message, not a trap.

`scripts/run-wasm.py` is an executable Python/Wasmtime example with bounded fuel,
checked UTF-8 ranges, no WASI filesystem/network grants, and source-map reporting.
`scripts/wasm-runtime-test.py` is the fixture assertion harness, not a general runner.

## Source metadata

`name.meta.json` is generated after successful WABT assembly and contains:

```json
{
  "version": 2,
  "source": "/absolute/path/main.ys",
  "sourceSha256": "...",
  "wasmSha256": "...",
  "offsetConvention": "absolute-byte-offset-and-function-body-relative-offset",
  "mappings": [
    { "functionIndex": 7, "offset": 400, "functionOffset": 8, "line": 2, "column": 5,
      "endLine": 2, "endColumn": 24, "file": "/absolute/path/main.ys" }
  ],
  "exports": [
    { "name": "add", "functionIndex": 30 }
  ],
  "functions": [
    { "functionIndex": 7, "name": "main", "file": "/absolute/path/main.ys",
      "line": 1, "column": 1, "endLine": 5, "endColumn": 2 }
  ],
  "variables": [
    { "functionIndex": 7, "name": "value", "kind": "variable", "localIndex": 0,
      "type": "int", "file": "/absolute/path/main.ys", "line": 2, "column": 5,
      "endLine": 2, "endColumn": 20 }
  ],
  "expressions": [
    { "functionIndex": 7, "kind": "binary", "file": "/absolute/path/main.ys",
      "line": 2, "column": 15, "endLine": 2, "endColumn": 22 }
  ]
}
```

`exports` is read from the assembled binary's export section and lists source
`export fn` records only; the generated ABI exports `_start`, `alloc`, and `free` are
omitted. `functionIndex` uses the binary function index space, which includes imported
functions and generated runtime helpers. Parameter and result types are not repeated
in metadata; the host knows them from the source or package declaration. The field is
additive within metadata version 2, so readers that ignore it remain compatible.

Offsets are read from the **actual assembled code section**. The compiler emits
non-optimizing nop markers for statement starts; WABT's ordinary assembly preserves
them. Each marker carries both ends of the statement span
(`nop ;; ys:startLine:startColumn:endLine:endColumn`), so mappings now include
`endLine` and `endColumn` alongside `line` and `column`. Metadata generation checks
marker counts and decodes instruction boundaries. Do not
strip/optimize/rewrite the binary without regenerating maps.

`functions`, `variables`, and `expressions` are additive debug records within
metadata version 2. `functions` includes each lowered, reachable function's name
and body span. `variables` lists parameters, local variables, constants, and loop
variables with their Wasm `localIndex`, resolved source type, and declaration span;
`kind` is one of `parameter`, `variable`, `constant`, or `loop`. Constants folded at
compile time have no runtime local and use `localIndex = -1`. `expressions` records
expression-level spans and kinds (such as `call`, `binary`, or `name`) for nested
expressions, with each entry referring to its containing debug function. All four
collections share the binary `functionIndex` space described above. `file` is
resolved to the main source path or an imported module path; debug entries are
filtered together with unreachable functions.

Mappings from imported `.ys` module bodies carry their own absolute `file` path;
main-file mappings also include `file`. Module statements are mapped even though
the compiler otherwise compiles module functions as part of the same Wasm module.
The `file` field is additive within metadata version 2.

The compiler also emits a Wasm function-name section (through
`wat2wasm --debug-names`) using labels such as `f0_main` and
`f202_m4transform`. Runtimes that read the standard name section show these names
in backtraces; the leading `f` plus index keeps labels unique across modules and
built-in packages.

`offset` is absolute from the start of the `.wasm` file; `functionOffset` is relative
to the beginning of the function body, including local declarations. Function index
includes imported functions. Match the conventions of your runtime's stack frames.
Use the binary SHA256 to reject stale metadata. `mappings` remains statement-level;
use `expressions` when an expression-level range is needed. Internal helper frames
have no source location: walk caller frames until a mapped instruction is found.
Source paths are local paths; do not publish metadata containing private paths
without considering disclosure.

## Typed compiler IR

`ValType` distinguishes I32 and F32 machine values. `WasmLocal` stores index and
type; `FuncSig` stores parameter/result types; function and host calls carry their
target signature. Constants, numeric operations, memory accesses, table operations,
value-producing branches, drops, and returns carry their machine types.
The emitter selects opcodes from those types rather than accepting raw opcode text.

`WasmCompiler.lower` and `lowerWithPackages` return typed `WasmModule` values
without invoking WABT or accessing files. Existing compile APIs still return WAT.
`compileWithPackagesProgress` and `lowerWithPackagesProgress` accept a stage
callback that receives `parse`, `resolve`, `lower`, and (for compilation) `emit`
as those phases start; the CLI uses it to print bytecode-compilation-style stages.
Source `float` values lower to F32 storage; strings, tables, native handles, enums,
and bools remain i32 references/values. The metadata reader recognizes the f32
instructions the emitter can produce (`f32.const`, loads/stores, comparisons,
arithmetic, and numeric conversions).

ABI and metadata are **version 2**. The table descriptor changed from v1's inline
`[elementCount, stride=4, elements...]` layout to the capacity-aware descriptor above;
`Append`/`Resize` can move the payload while keeping the descriptor pointer stable.
String layout, allocation headers, exports, imports, WASI, and start-section behavior
are unchanged. The fixture baseline pins WABT 1.0.42 and records WAT/WASM checksums and source-marker counts in
`tests/Yenscript.Core.Tests/Fixtures/Wasm/ir-baseline.json`. Runtime tests assert
that actual nop instruction boundaries retain their exact one-based source positions.
An intentional later ABI/layout change requires updating metadata version and tests;
do not silently regenerate this baseline to conceal a regression.

## Default host (Yenrun)

[Yenrun](https://github.com/Yenscript/Yenrun) is the default host for running
Yenscript modules. It is a separate MIT repository (F# core on Wasmtime .NET and a
C# CLI):

- `yenrun run program.wasm` links the console imports used by the module
  (`console_print`, `console_warning`, `console_error`, `console_read`,
  `console_write`, `console_control`, `console_beep`, and the color
  getters/setters), `env.random_bits` when random functions are reachable, and
  the `env.os_*` imports used by `operating_system`; it applies `--fuel` and
  `--max-memory-mib`, invokes `_start`
  once, and exits with code 1 on a trap or out-of-fuel condition;
- `yenrun pack program.wasm -o program.exe` appends the module to a self-contained
  single-file host so the result is one executable; `--fuel N` and `--max-memory-mib N`
  bake resource defaults into the executable (payload format v2). Packed programs read
  `YENRUN_FUEL` and `YENRUN_MAX_MEMORY_MIB`, which override the baked values, which
  override the built-in defaults (1000000 fuel, 64 MiB).

Yenrun supplies the console imports and `env.random_bits`. Modules whose connected
packages declare
additional imports (`external` and `objects` fixtures) need an embedder that links
those functions; the Python and Rust examples in this document remain the reference
for that. Yenrun is a test host: it has no source mapping, no WASI, and no garbage
collector, and it runs one instance per process. CI has default-host jobs on
Linux and Windows; both build the integration fixtures, run the console-compatible
fixtures, verify expected traps, and pack/run a module.

### Default-host compatibility pin

The CI default-host jobs check out Yenrun at commit
`d21bf32e3032856f41fdb334a8d089fc7e92a7d0`. This revision is the tested host ABI
baseline for the current compiler line: it includes the expanded
`env.console_write` / `env.console_control` imports and the existing console,
OS, and AOM imports, plus the `env.os_monotonic_micros` clock callback used by
sub-millisecond timing. Update the pin only together with host-import/ABI docs and
the default-host jobs; an older host fails to instantiate modules that use the
new console or clock APIs. `yenrun --version` reports the assembly informational version,
including the source revision (for example `0.1.0+<commit>`), and the same build
metadata is embedded in packed host executables, so old and new `0.1.0` host
builds can be distinguished. The commit pin remains the authoritative tested ABI
baseline.

Cursor and mouse additions are backward-compatible extensions of the existing
`console_control` import (commands 12–16). Older hosts may return `0` for the
capability query and unsupported commands; the standard library then reports
`supportsCursor() == false` / `supportsMouse() == false`, returns the documented
fallbacks, and continues to instantiate without new imports. Updating the pin is
needed only for a host to provide live cursor/mouse support.

## .NET embedding

Reference `Yenscript.Core` and call `Core.compile` or `Core.compileWithPackages`.
Both return `Result<string, Diagnostic list>` containing WAT, not a pretend binary.
The host resolves dependency files, supplies package text keyed by exact reference,
assembles the WAT (for example with the WABT `wat2wasm` binary embedded in the CLI or
with its own copy), and instantiates WASM with a runtime of its choice.
`WasmPackages.parse` exposes the manifest parser without file I/O.
`WasmPackages.loadBuiltin`/`loadBuiltins` read the embedded `system`, `math`,
`json`, `encoding`, `text`, `collections`, `testing`, `csv`, `config`, and `operating_system` package texts from `Yenscript.Core` resources; the compiler core adds those
packages automatically and rejects host-supplied sources using the same references
with `E212`. A Native AOT publication carries the resources inside the compiler
executable.
No new runtime NuGet dependency is forced on embedding applications.

Frontend limits and cancellation are host-configurable through `CompileBudgets`.
The default budgets are 4 MiB of main source, 16 MiB across packages/modules, and
512 generated generic specializations. Override them by record update and attach a
cancellation token:

```fsharp
let budgets =
    { CompileBudgets.Default with
        MaxSourceBytes = 128 * 1024
        MaxGenericSpecializations = 64 }
        .WithCancellation(cancellationToken)

match WasmCompiler.compileWithBudgets budgets source with
| Ok wat -> // assemble and run
| Error diagnostics -> // E206 for an exceeded budget
```

`compileWithBudgets` is the convenience entry point; the
`compileWithPackageIdentitiesAndModulesProgressWithWarningsAndDebug` API also returns
the `WasmDebugInfo` used to build metadata. Cancellation is checked at stage
boundaries, while rewriting generics, and while lowering functions; a cancelled
operation throws `OperationCanceledException` rather than returning diagnostics.
The CLI exposes `--max-source-bytes`, `--max-package-bytes`, and
`--max-generic-specializations` on `build` and `check`; budget failures render as
`E206`, and cancellation renders as `E205 Compilation cancelled` with a failure exit
code.

## Rust / Wasmtime example

The runnable host is `tests/hosts/wasmtime-rust`; it uses pinned Wasmtime 38 and a
supplied Cargo.lock. CI compiles it and runs the existing console-compatible
fixtures, including caught traps followed by another host call. The compiler
remains F#/C#; this Rust executable is embedding-test infrastructure.

```sh
cargo build --locked --manifest-path tests/hosts/wasmtime-rust/Cargo.toml --target-dir artifacts/rust-host-target
python -I scripts/rust-host-test.py artifacts/rust-host-target/debug/yenscript-wasmtime-test-host artifacts/wasm-integration
```

On Windows the executable has an `.exe` suffix. The shorter example below shows
Wasmtime's typed API; the runnable host also applies a 64 MiB store memory limit
and reports whether execution trapped. No WASI permissions are linked.

```toml
[dependencies]
anyhow = "1"
wasmtime = "38"
```

```rust
use std::io::{BufRead, Write};
use wasmtime::{Caller, Config, Engine, Linker, Module, Store};

fn main() -> anyhow::Result<()> {
    let mut config = Config::new();
    config.consume_fuel(true);
    let engine = Engine::new(&config)?;
    let module = Module::from_file(&engine, "hello.wasm")?;
    let mut linker = Linker::new(&engine);
    for name in ["console_print", "console_warning", "console_error"] {
        linker.func_wrap("env", name,
            move |mut caller: Caller<'_, ()>, ptr: i32, len: i32| -> anyhow::Result<()> {
                let memory = caller.get_export("memory")
                    .and_then(|e| e.into_memory())
                    .ok_or_else(|| anyhow::anyhow!("missing memory"))?;
                let start = usize::try_from(ptr)?;
                let length = usize::try_from(len)?;
                let end = start.checked_add(length)
                    .ok_or_else(|| anyhow::anyhow!("invalid range"))?;
                let bytes = memory.data(&caller).get(start..end)
                    .ok_or_else(|| anyhow::anyhow!("out-of-bounds string"))?;
                println!("{name}: {}", std::str::from_utf8(bytes)?);
                Ok(())
        })?;
    }
    linker.func_wrap(
        "env",
        "console_read",
        move |mut caller: Caller<'_, ()>, ptr: i32, capacity: i32| -> anyhow::Result<i32> {
            let memory = caller.get_export("memory")
                .and_then(|e| e.into_memory())
                .ok_or_else(|| anyhow::anyhow!("missing memory"))?;
            let start = usize::try_from(ptr)?;
            let capacity = usize::try_from(capacity)?;
            if start
                .checked_add(capacity)
                .map_or(true, |end| end > memory.data(&caller).len())
            {
                anyhow::bail!("input buffer outside linear memory");
            }
            let mut line = String::new();
            std::io::stdin().read_line(&mut line)?;
            let bytes = line.trim_end_matches(['\r', '\n']).as_bytes();
            let count = bytes.len().min(capacity);
            memory.data_mut(&mut caller)[start..start + count]
                .copy_from_slice(&bytes[..count]);
            Ok(count as i32)
        },
    )?;
    linker.func_wrap(
        "env",
        "console_beep",
        move |duration: i32, frequency: i32| -> anyhow::Result<()> {
            if duration < 0 || !(37..=32767).contains(&frequency) {
                anyhow::bail!("invalid console beep parameters");
            }
            if duration > 0 {
                print!("\x07");
                std::io::stdout().flush()?;
            }
            Ok(())
        },
    )?;
    // Minimal color support; a real host maps 0..15 to its console/ANSI colors.
    linker.func_wrap("env", "console_get_background_color", || -> i32 { 0 })?;
    linker.func_wrap("env", "console_get_text_color", || -> i32 { 7 })?;
    linker.func_wrap("env", "console_set_background_color", |_value: i32| -> anyhow::Result<()> { Ok(()) })?;
    linker.func_wrap("env", "console_set_text_color", |_value: i32| -> anyhow::Result<()> { Ok(()) })?;
    linker.func_wrap("env", "console_reset_color", || -> anyhow::Result<()> { Ok(()) })?;
    let mut store = Store::new(&engine, ());
    store.set_fuel(1_000_000)?;
    let instance = linker.instantiate(&mut store, &module)?;
    let start = instance.get_typed_func::<(), ()>(&mut store, "_start")?;
    if let Err(trap) = start.call(&mut store, ()) {
        eprintln!("execution trapped: {trap:#}");
    }
    Ok(())
}
```

The Python runtime suite exercises all fixtures, including additional custom host
packages. The Rust host suite executes the existing console-compatible fixtures
and verifies their output and trap containment; it intentionally does not grant
or auto-implement arbitrary external host APIs.
