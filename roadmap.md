# Yenscript roadmap

The current development line is an embeddable core WebAssembly language.
This is a breaking migration. Previous published tags are not rewritten.
Checkboxes describe development capabilities, not published release availability.

## WASM migration

- [x] F# compiler core, C# CLI, pure source/package-text embedding API.
- [x] Mandatory `fn main()` with explicit `_start` host invocation.
- [x] WAT generation from separate WASM IR and external WABT assembly.
- [x] Typed int/bool/string/table/native values and enum declarations.
- [x] Arithmetic, comparisons, unary operators, short-circuit boolean expressions.
- [x] If/else, while, for, and lexical scopes; variable shadowing is rejected
      with `E220`.
- [x] Runtime functions, parameters, returns, recursion and return-path validation.
- [x] UTF-8 literals/descriptors, table headers/elements and nested references.
- [x] Exported memory, aligned allocation and reusable free-list blocks.
- [x] Bounds/null checks for tables and host-side trap containment examples.
- [x] Package manifests, exact dependency versions, cycles and conflict diagnostics.
- [x] Package resolution by name, relative path and absolute path in the CLI.
- [x] Host functions/objects, opaque types, methods, properties, static members and enums.
- [x] Embedded system console, integer math, string concatenation and conversions.
- [x] Binary instruction offsets and statement-level source metadata with checksums.
- [x] Runtime fixtures for flow, recursion, strings, tables, packages, objects and traps.
- [x] Language/package/embedding documentation and new CLI examples.
- [x] Yenscript function bodies inside `.ysp` packages, compiled into the importing module.
- [x] Built-in `math` float helpers on core f32 ops and a portable `json` runtime
      (parse/stringify/accessors/builders), shipped as separate embedded `.ysp`
      packages (`using package math;` and `using package json;`).
- [x] Optional automatic ownership directive for ordinary strings/tables and
      `@managed` native handles, with compiler-generated ownership and no GC.
- [x] Ordinary `.ys` modules with `using module`, wildcard/selective imports,
      user-defined enums, and nested module/package dependencies.
- [x] Built-in `map<K,V>` and `set<K>`, `option<T>`/`result<T,E>`, `for-in`,
      no `null` literal, mandatory initialization, and must-use results.
- [x] User-defined enum declarations with static cases and exhaustive `switch`.
- [x] Strict diagnostics for shadowing, unreachable code, `GetView` escape, and
      must-use results; unused locals/imports are warnings.
- [x] Embedded `config` and `operating_system` filesystem/date-time helpers,
      plus an end-to-end Yenscript-vs-C# benchmark suite.

## YenForge optimizer (implemented, O3 default)

The YenForge pipeline is implemented and enabled by default. The unchecked
bullets below are follow-up optimization work, not missing YenForge
infrastructure.

- [x] Explicit optimizer entry point with `O0`-`O3` levels and per-phase
      instruction metrics/trace output.
- [x] Phases `structured-cse`, `peephole`, `dead-write-elimination`.
- [x] Conditional helper emission: table `Remove`/`Copy`, slice helpers and
      JSON runtime are included only when their operations are referenced.
- [x] Range-based bounds/generation-check elision for the recognized counted
      `for (var i = 0; i < length; i += 1)` loop pattern.
- [x] CFG foundation with dominators (`ForgeCfg`), reaching-definition local
      use-def (`ForgeUseDef`), minimal local SSA/PHI (`ForgeSsa`), explicit
      value graph (`ForgeValues`) and cross-block value numbering
      (`ForgeValueNumbering`).
- [x] First conservative GVN transformation (`ForgeGvn`) and `ssa-value-numbering`
      enabled in the default `O3` path (up to 8192 instructions / 64 changes per
      function), with `WasmCompiler.lowerWithOptions` for explicit levels; `O2`
      remains a conservative 2048-instruction / 16-change fallback.
- [x] Lift the GVN size budget and cover `i32`/`f32` numeric values, including
      same-block duplicates.

### Follow-up optimization work

- [x] Expand GVN from numeric values to all eligible pure computed stack values
      (`reinterpret`, string equality, and nested pure expressions). Calls and
      memory operations remain effect barriers.
- [x] Full stack-value SSA across CFG boundaries and loop PHI resolution, with a
      conservative block-local fallback when a stack shape cannot be modeled.
- [x] Global SSA CSE/value numbering over all stack values: constants, SSA local
      reads, numeric operations, reinterprets, string equality and stack PHIs.
- [x] Broader LTO for local, imported module, and context-independent primitive
      package functions, including loop/early-return bodies, recursion-aware
      call graph/SCC handling, and ownership/unchecked-context guards.
- [x] General range analysis beyond the recognized counted-loop pattern:
      affine comparisons prove table/slice bounds and allow non-zero
      non-negative loop starts.
- [x] Range-based raw `+= 1` lowering inside counted loops when an affine strict
      upper bound is proven.
- [x] Structured-IR interval analysis (`ForgeCheckedArithmetic`) with branch
      refinement, loop fixpoints/widening, and elimination of checked arithmetic
      whose operands provably stay in range.
- [x] Range-based table bounds/null-check elimination, including constant table
      lengths tracked through local copies and Resize; proven accesses lower to
      `TableGetInlineUnchecked`/`TableSetInlineUnchecked`.
- [x] Unreachable-branch elimination and post-range peephole cleanup of dead
      comparison/drop scaffolding.
- [x] Inlining heuristics recognize enum switch patterns and pure compile-time
      enum member expressions, covering small user helpers such as `nextMode`
      and `weigh` while retaining recursion/context safety checks.

### Further optimization work

- [x] Package-scoped inlining through calls between primitive package
      functions; recursive package functions stay as calls.
- [ ] Whole-program LTO for functions with package-specific types, plus a
      dedicated dead-code pass beyond reachability pruning.
- [x] Local effect-aware memory optimization: unchecked table accesses become
      explicit operations, repeated non-null loads are deduplicated, and
      matching store-to-load forwarding is applied within a conservative local
      region.
- [x] Loop-invariant pure-expression hoisting and factor-two unrolling for small
      loops without loop control, calls or allocations.
- [ ] General strength reduction, loop idiom recognition and tail-call
      elimination.
- [x] Scalarization of local `const` records whose primitive fields have field
      read and simple field-write uses.
- [ ] General escape analysis for mutable, managed or escaping records,
      temporary string buffers, and cross-block alias analysis.
- [ ] Whole-function alias-aware GVN across calls and arbitrary effects.

## M1 - ordered milestones

Complete one milestone before starting the next. These items describe development
work, not a promise that unpublished changes are included in release binaries.

- [x] M1.0: typed WASM IR (I32/F32 machine types, locals, function/host signatures,
      typed operations and emission). Pure refactor: existing WAT/WASM and source
      metadata are unchanged; source float support is not enabled.
- [x] M1.1: source float (f32), explicit conversions, homogeneous numeric operations,
      IEEE division/NaN behavior, trapping truncation, and table<float> tests.
- [x] M1.2: export fn, ABI-checked exported signatures and metadata export records.
- [x] M1.3: break/continue with correct for-increment semantics, else-if desugaring,
      compound assignment, increments/decrements and bare void return.
- [x] M1.4: bytewise string equality and strings.equals.
- [x] M1.5: table Append/Resize and capacity-aware header v2; bump metadata for the ABI break.
- [x] M1.6: typed compile-time const declarations.
- [x] M1.7: math.pow traps on overflow instead of wrapping.

## v0.1 (closed)

The v0.1 line is closed. Its [checklist](docs/v0.1-checklist.md) is retained as a
legacy historical document. Active work is tracked by the
[v0.2 checklist](docs/v0.2-checklist.md). Post-v0.1 fixes already landed on
`main` include named imports, reachability pruning, the expanded console API,
module ownership inheritance, module source maps, readable backtrace names,
`os:sleepMillis`, and the long-render regression.

## M2 - after all of M1

Already implemented ahead of v0.2: automatic ownership/reference counting,
records/value semantics, multi-source `.ys` modules, named imports, built-in
maps/sets, `option`/`result`, `for-in`, user-defined enums, strict diagnostics,
the embedded `config` package, and `operating_system` filesystem/date-time
helpers. The current line also includes user-defined generic functions and
records, strict `int`/`uint` safety checks, and the `within`/`!within` membership
operators.

Still planned for v0.2 (tracked in the
[v0.2 checklist](docs/v0.2-checklist.md)):
release engineering (version 0.2.0,
v0.2.0 release notes, hosted AOT/package verification, and the final tag).
Transcendental functions without core WASM opcodes require explicit host/software
implementations, not fictional intrinsic opcodes. Cyclic-reference collection and
weak references need separate design; automatic ownership currently rejects cyclic
managed record/variant types at compile time with `E028`.

## Post-v0.2 library plans

- **Filesystem** is already implemented in `operating_system` on the v0.2 line and
  is not a future package. It remains an explicit host capability; the compiler
  core never reads the filesystem implicitly.
- **Network** capability is planned for v0.4 as an explicit host-backed library,
  not as an implicit core or language feature.
- **Crypto** and **regex** libraries are deferred to v0.5 or later. They are not
  prerequisites for v0.2, v0.3, or v0.4.

## Further reliability work

- [x] Linear-time statement lowering and a large-function regression test.
- [x] Resolved source-type union (`Ty`) with pinned diagnostic formatting.
- [x] Staged lowering and multi-diagnostic reporting across functions, signatures, hosts, and package manifests.
- [x] Expression-level source spans and debugger-oriented variable metadata.
- [x] Stronger bounds for deeply nested syntax, source size, and very large dependency graphs.
- [x] Host-configurable compilation budgets and cancellation in the pure frontend.
- [x] Exhaustive malformed-binary fuzzing for metadata reader.
- [ ] Coalescing/splitting allocator blocks.
- [ ] Consider GC only with an explicit ownership and host interoperability design.
- [ ] More precise expected-type propagation for mixed nested empty table literals.
- [x] Package manifest syntax diagnostics rendered against the package file with position.
- [x] Reject a package file reached through inconsistent reference strings.
- [x] Canonical package identity API and structured dependency diagnostics with spans.
- [x] Second-engine (Node/V8) execution of the fixture suite in CI.
- [x] Runnable Rust/Wasmtime host, locked dependencies, fixture/trap checks and CI build/run steps (M1.0 test infrastructure).
- [ ] Stable AOT-compatible parser dependency and dependency security reviews.
- [ ] Publish this development line only after hosted Windows/Linux verification.

## Optional future language work

- [x] Floating-point values and explicit numeric conversions (M1.1).
- [x] Named imports and richer byte/UTF-8 string package helpers.
- [x] User-defined generic package signatures for records and functions.
- [ ] Optional for-header clauses for `for`, with tested scope semantics.
- [x] Separate export declarations for directly callable user functions (`export fn`).
- [ ] Additional standard capabilities supplied by explicit host packages.
- [ ] Additional platforms with native build and smoke-test coverage.

No filesystem/network capability is implicit. No web UI, plugin loader or language
server is required for embedding. Limits and intentional non-features are documented
in [language](docs/language.md), [packages](docs/packages.md), and [ABI](docs/embedding.md).

## Release policy

Use a new version for incompatible changes. Keep published tags immutable.
Build and test before publishing artifacts; include LICENSE and checksums.
Do not claim runtime verification based only on text snapshots or unit tests.
