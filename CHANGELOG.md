# Changelog

All notable changes to this development line are documented here.
**No version of the current line has been released yet.** Entries below describe
unreleased work in the repository; there is no downloadable build, package, or
version tag for the WebAssembly line.

Local tags `v0.1.0` and `v0.1.1` belong to the previous implementation line and
are kept unchanged. They are not part of this line and are not republished.
The current line is a breaking migration to an embeddable core WebAssembly
compiler; see [roadmap.md](roadmap.md).

## Unreleased

### Fixed

- Missing-delimiter diagnostics now point to the end of the previous token, so
  a missing `;` is reported on the line that needs it even when a comment or
  blank line follows.
- Package and module parser/lowering diagnostics now keep their original
  position and source file. The CLI resolves module/package references to
  resolved paths and renders each file against its own source instead of
  pointing module errors at the main file.
- Comments containing division operators remain ignored; a regression test
  covers both line and block comments.
- Pinned `FSharp.Core` explicitly for the F# projects so locked package restore
  no longer depends on which compatible .NET SDK is selected. SDK-bundled
  package sources are disabled so the locked content hash is the same on every
  platform. Also made the module-alias stem handling nullness-safe, fixing the
  fatal `FS3261` warning under .NET SDK 9.
- A pre-lowering syntax-depth check now runs before recursive analyses, so a long
  operator chain reports `E206` instead of overflowing the process stack. The
  documented lowering guard now matches the actual limit of 32.
- Fixed local-function inlining so parameter and local names correctly shadow
  global constants during constant folding. Inline return targets now use a
  zero value of the result's actual type, preventing invalid WAT for
  float-returning helpers.
- Package functions whose bodies use equality are no longer inlined into the
  main-function E115 scope, and functions containing division fall back to O1
  instead of running the SSA value-numbering phase. This avoids invalid stack
  code in loop-heavy numeric helpers such as the `math` series functions.
- Refreshed the pinned WAT/WASM baseline and updated the affected integration
  fixtures for strict float equality, record-copy rules, and the current trap
  source mapping.
- Restored the remaining integration tooling: the Rust host test now keeps its
  trap checks inside `run`, and default-host fixture runs use a 50M fuel budget
  so the YAML configuration fixture completes.
- Native AOT publishing no longer fails on FParsec's unrelated `IL2091` trim
  warning for its generic comparer.
- Enforced strict `int`/`uint` typing: implicit `int`→`uint` conversions and
  mixed `int`/`uint` operands now report `E105`. Use explicit `uint(value)` /
  `int(value)` conversions.
- `uint` `+`, `-`, `*`, unary `-`, and compound assignments are checked by
  default and trap on overflow; `@UncheckedArithmetic;` restores modulo-2^32
  wrapping.
- Shift counts are range-checked to `0..31`; out-of-range counts now trap
  instead of being masked to the low five bits.
- `??` is option-only. Applying it to a `result` now reports `E225` instead of
  silently discarding the typed error.
- The legacy `expr?.field` / `expr?:Method()` spelling is rejected with `E020`;
  use `.?`/`:?`, or parenthesize propagation as `(expr?).field` /
  `(expr?):Method()`.
- `table:GetUnchecked` / `SetUnchecked` require a dominating bounds proof and
  otherwise report `E227`. Writes to the index and control-flow branches
  invalidate stale proofs.
- Automatic ownership rejects cyclic managed record/variant references with
  `E028`; manual ownership still permits them.
- Corrected block-depth accounting for statement-level `if`, `while`, `for`,
  and `switch` nesting so inline returns and error propagation inside those
  constructs target the enclosing inline frame.
- Corrected the ownership directive spelling to `Management` in
  documentation, examples, tests, and benchmarks. The former `Managment`
  spelling remains accepted by the parser for compatibility.
- DAOP now weaves direct `table:GetUnchecked` / `table:SetUnchecked` calls as
  `Read` / `Write`; `afterThrowing` on these deliberately precheck-free join
  points is rejected with `E238`.
- Yenrun now applies console raw mode and echo through Unix termios / Windows
  Console API, enables VT processing on Windows console output, and restores
  terminal modes on normal exit, traps, and Ctrl+C.
- `yenrun --version` now reports the assembly informational version including
  the source revision (for example `0.1.0+<commit>`), and packed host
  executables embed the same metadata, so old and new `0.1.0` hosts can be
  distinguished.
- GVN scratch locals now use `i32` for numeric comparisons instead of the
  operand type, so cached `float != float` results remain valid boolean values
  and no longer produce an assembled-WAT type mismatch.
- Date/time arithmetic (`addSeconds`, `addDays`, `addDuration`, and offset
  conversion) now uses split day/second fields and works beyond 2038; the
  i32-epoch APIs remain explicitly bounded and the negative-day epoch
  calculation no longer overflows its intermediate multiplication.
- Imported generic functions/records and qualified `alias:function` calls now
  count as used for `E222`, so generic imports from modules and packages no
  longer produce false unused-import warnings.

### Added

- Added `ForgeCheckedArithmetic`: a conservative structured-IR interval analysis
  with branch refinement, loop fixpoints/widening, and post-range peephole
  cleanup. Checked `int`/`uint` arithmetic is lowered to raw operations only when
  overflow is provably impossible; proven table accesses with known constant
  lengths lower to unchecked variants. Table-length tracking now keeps
  lower/upper bounds from `Resize` as well as exact constructor lengths.
  `O3` now uses a 16384-instruction / 128-change GVN budget (`O2`: 4096 / 32),
  and `O1` also runs the range pass.
- Added `ForgeMemory`: unchecked table accesses are expanded to explicit
  descriptor and payload operations, repeated loads from the same base/offset
  are deduplicated with scratch locals, and matching loads are
  forwarded from preceding stores. Stores to a known base invalidate only
  overlapping offset ranges, so independent fields keep their cached loads and
  forwarded values; calls and unknown effects still clear the local cache.
- Added `ForgeLoops`: loop-invariant pure expressions are hoisted out of
  loops into scratch locals, and small loops with a pure condition and no loop
  control, calls or allocations are unrolled by a factor of two.
- Scalarized slice bound checks are now eliminated for affine branch guards
  such as `i >= 0 && i < part.Length`, not only for `for` loops. The generation
  check remains when the slice source can be resized.
- Local `const` record values with primitive fields are scalarized into Wasm
  locals when their uses are field reads and simple field writes. Escaping
  records, compound field writes and records with managed fields keep their
  normal allocation.
- Added a post-GVN peephole cleanup and copy-elimination patterns for
  `LocalTee`/`Drop` and redundant local copies.
- Optimized hot map/set/string runtime helpers: chunked string hashing and
  comparison, specialized string-key map paths without value-retain branches,
  and a one-check byte access path.
- Inlined the managed header/range/unique checks in the `concat_append` reuse
  fast path and removed the redundant header check after fresh allocation.
- Extended the `string + convert:intToString(expr)` fusion from simple names and
  integer literals to arbitrary integer expressions, avoiding the intermediate
  temporary string allocation.
- Package functions with primitive bodies may now inline through calls to known
  package functions; recursive package functions remain ordinary calls.
- Benchmark throughput mode now uses Yenrun's `--no-fuel --signals-traps` path by
  default instead of a 100-billion-fuel budget, matching the documented
  measurement mode.
- Inlining eligibility now accepts compile-time enum switch values and
  type-qualified enum cases, allowing small user helpers with enum switches to
  inline while keeping the existing recursion, ownership and context guards.
- Added a reproducible config conformance harness
  (`scripts/config-conformance.py`) pinned to official `toml-test` and
  `yaml-test-suite` revisions, with a checked-in selected case matrix and a
  runner that exercises the embedded `config` package. The selected matrix
  covers all 208 official TOML 1.0 valid cases, 285 invalid TOML cases, and 178
  YAML suite cases; full-suite reporting and documented dialect limits remain
  explicit, with no claim of complete YAML 1.2 or TOML 1.0 support.
- Added the embedded `csv` package: strict RFC 4180-style parsing with quoted
  fields, doubled-quote escapes, embedded CR/LF, configurable one-byte delimiters,
  optional headers, rectangular-row validation, UTF-8 BOM handling, row/cell/header
  accessors, one-based line/column diagnostics, quoting-aware `stringify`, and
  file load/save helpers using the `operating_system` filesystem capability
  imported as `fs`. Header-name lookup is exact and cells remain strings.
- Built-in packages are now loaded lazily: each compilation loads only the
  built-ins referenced by its source/package texts and their transitive built-in
  dependencies, with per-package parse caching. This avoids parsing and analyzing
  unrelated built-ins (including the expanded `config` library) while preserving
  emitted-code DCE.
- Expanded the embedded `config` package into a lossless document model:
  `ConfigDocument`, `ConfigFormat`, document roots/count, error line/column/message,
  text-preserving 64-bit integers and float64 values, temporal kinds, and
  `asInt64`/`asFloat64`/`asDate`/`asTime`/`asDateTime`. Added fallible
  `parseEnvDocument`/`parseIniDocument`/`parseTomlDocument`/`parseYamlDocument`,
  `parseDocument`, `loadDocument`, `loadDocumentAs`, extension detection, explicit
  `.config` rejection, `ConfigDuplicatePolicy`, env/INI interpolation and multiline
  values, TOML arrays of tables/multiline strings/dates/duplicate-key diagnostics,
  YAML anchors/aliases/tags/merge keys/multi-document streams, limits, and
  serialization for env/INI/TOML/YAML. Existing `parse*`/`load` entry points remain
  compatible wrappers; unused format parsers are still pruned by DCE.
- One embedded `testing` package with typed equality/inequality helpers
  (`equalInt`/`notEqualInt`, `equalUint`/`notEqualUint`, `equalFloat`/
  `notEqualFloat`, `equalBool`/`notEqualBool`, `equalString`/`notEqualString`),
  boolean and equality assertions that report their message to stderr before
  trapping (`assert`, `assertTrue`, `assertFalse`, typed `assertEqual*`/
  `assertNotEqual*`), and explicit `fail(message)`. It deliberately contains no
  test runner, discovery, fixtures, or reporting; pure equality helpers remain
  available without importing `console`.
- Expression-level source spans and debugger variable metadata. Source markers now
  carry start and end positions, metadata mappings include `endLine`/`endColumn`,
  and metadata version 2 adds additive `functions`, `variables`, and `expressions`
  records with binary function indices, Wasm local indices, resolved types, and
  resolved source files. Compile-time folded constants use `localIndex = -1`, and
  debug records are pruned with unreachable functions.
- Host-configurable frontend budgets and cancellation through `CompileBudgets`
  (source bytes, package/module bytes, generic specializations, and a cancellation
  token). The CLI exposes the three limits on `build` and `check`; budget failures
  report `E206` and a cancelled compilation reports `E205 Compilation cancelled`.
  The pure frontend throws `OperationCanceledException` when a token is cancelled.
- Deterministic malformed-binary tests for the metadata reader: 5,000 byte-mutation
  and 1,000 random-noise WASM inputs must either succeed or return `IOException`,
  never leak another exception type.
- Module-local mutable state: a top-level `.ys` declaration
  `state name: Type = constant;` supports `int`, `uint`, `bool`, and `float`,
  requires a compile-time constant initializer, is private to its module, and
  allows only direct assignment (`name = value`). There is no managed or `.ysp`
  package state. `state` is now a reserved keyword and cannot be used as an
  identifier; top-level names still share one namespace.
- Byte/codepoint string APIs in `text` and `encoding`: codepoint counts,
  tables, encoding/decoding, byte offsets, codepoint slicing, UTF-8 validation,
  reversal, ASCII checks, and Unicode whitespace classification/trimming.
  Codepoint encoding rejects surrogate values and values above `U+10FFFF`.
- `math` now includes 3x3 matrices (`Mat3` plus identity, multiplication,
  transpose, vector transform, scale, axis rotations, `Mat4` conversion, and
  determinant), `fneg`, and a number-theory API: `gcd`, `lcm`, `isPrime`,
  `nextPrime`, `factorize`, `primeFactors`, `divisors`, `totient`, and `modPow`,
  with `PrimeFactor` records and structured `NumberTheoryError` variants.
- Generic functions and records declared in embedded `.ysp` packages now
  participate in monomorphization instead of being skipped, so built-in package
  generics such as the number-theory prime-factor helper compile when imported.
- Compile-time type introspection now includes variant queries (`#isVariant`,
  `#variantCases`, `#variantFields`, `#variantFieldCount`, `#hasVariantField`,
  `#variantFieldType`), unit queries (`#isUnit`, `#unitBase`, `#unitDimensions`),
  and `#typeName` / `#typeKind`. Intrinsics may accept multiple name arguments;
  all queries still lower to constants with no runtime type metadata or host
  imports. `#isRecord` and the record field queries now reject `variant` types.
- String literals and interpolated strings now support `\xHH` and `\uHHHH`
  escapes, including valid UTF-16 surrogate pairs for supplementary scalars and
  rejection of incomplete or unpaired escapes.
- The `system` console API now includes `capabilities`, `supportsCursor`,
  `supportsMouse`, `getCursor`, `enableMouse`, `disableMouse`, and `pollMouse`,
  with `ConsoleCursor`, `ConsoleMouseEvent`, and `MouseEventKind` declarations.
  Cursor and mouse support uses optional `console_control` commands; hosts that
  do not advertise the capabilities return safe fallbacks, and older hosts keep
  working without new imports.
- Targeted standard-library gaps are filled without adding packages:
  `text` gains `removePrefix`, `removeSuffix`, `countOccurrences`, and
  `splitLines`; `encoding` gains base64url and RFC 3986 percent/URL codecs;
  `math` gains `isNaN`, `isInf`, `isFinite`, `signBit`, `fract`, and `tau`.
- Per-expression wrapping (`+%`, `-%`, `*%`) and saturating (`+|`, `-|`, `*|`)
  integer arithmetic for `int`, `uint`, and `int`/`uint`-based units, including
  compound assignments `+%=`, `-%=`, `*%=`, `+|=`, `-|=`, `*|=`. Wrapping lowers
  to raw Wasm arithmetic; saturating operations clamp with widened `i64`
  calculations and do not trap. Both forms constant-fold and are independent of
  `@UncheckedArithmetic;`.
- YenForge now models stack values across CFG boundaries with merge and
  loop-header PHIs, resolves local loop-carried PHIs, and expands GVN to
  `reinterpret`, string-equality, and nested pure computations while keeping
  calls and memory operations as effect barriers.
- Added affine range analysis for table/slice bounds proofs, including
  `index + 1 <= table.Length`, `2 * index < table.Length`, and counted loops
  starting at a non-zero non-negative constant. Proven affine loop bounds now
  also select raw `+= 1` increment code instead of checked arithmetic.
- Named-function inlining now accepts loop and early-return bodies for local,
  imported module, and context-independent primitive package functions; it skips
  direct and mutually recursive SCCs and checks ownership/checked-arithmetic
  context before inlining.
- Inlined module code emits source-file markers and restores the caller file, so
  generated debug metadata retains mappings for inlined module sources.
- CLI diagnostics now draw cascading errors as a connected tree with `├─`/`╰─`
  branches, align gutters for multi-digit line numbers, and colorize severity,
  error codes, locations and carets in interactive terminals (with `NO_COLOR`
  and redirection support).
- YenForge GVN now covers `i32` and `f32` numeric operations, including
  same-block duplicates. The default `O3` budget rises to 2048 instructions /
  16 changes; conservative `O2` uses 512 instructions / 8 changes.
- Generic specialization memoizes type-key strings per compilation, reducing
  repeated key construction in generic-heavy code; monomorphization still emits
  ordinary declarations with no runtime generic metadata or dispatch.
- Integer map/set hashing computes its multiplicative mix once per operation.
  The `map_string` benchmark now uses automatic ownership so the complete
  benchmark suite can run on the current compiler.
- The cross-language benchmark suite now includes Java and Kotlin and adds
  `sort`, `primes`, and `matrix` workloads with shared checksums. The refreshed
  Yenscript-vs-C# and cross-language results are recorded in their respective
  benchmark reports.
- Added `os:monotonicMicros()` and the `os_monotonic_micros` host callback for
  sub-millisecond benchmark and application timing; Yenrun, the Python and Node
  test hosts, the Rust conformance host, and the host ABI docs provide it.
- Added `@UncheckedTables;` for compilation units whose table indices are
  independently proven. `map:new(capacity)` / `set:new(capacity)` now reserve
  initial power-of-two capacity and avoid repeated rehashing.
- The linear-memory allocator uses size-class free lists, the string-key map
  hashes in unrolled blocks, and `"prefix" + convert:intToString(value)` uses a
  single fused allocation; these reduce overhead in collection-heavy code.
- Pipeline operator `|>` (left-associative, lowest precedence) that forwards
  its left operand as the first argument of the next stage.
- Inline short lambdas (`\x: int => expression`) with mandatory parameter
  types, lexical capture, immediate invocation, and compiler-inlined
  `map`/`filter` table transforms. No closure or function objects are allocated.
- Compile-time type introspection: `#sizeof`, `#alignof`, `#fields`,
  `#fieldCount`, `#hasField`, `#fieldType`, `#isManaged`, `#isRecord`,
  `#isPrimitive`, `#isEnum`, `#variants`, `#variantCount`, and `#hasVariant`.
  System/environment queries (`#target`, `#architecture`, `#platform`, `#debug`,
  `#release`) are intentionally not part of the language.
- Named loops and value blocks: `#name: for/while`, `break #name`,
  `continue #name`, and `#name: { ... break #name value; }`.
- User-defined generic functions and records, including generic declarations in
  `.ys` modules and `.ysp` packages. Instantiations are monomorphized into
  ordinary declarations with explicit type arguments (`Box<int>`,
  `identity::<int>(value)`, `pkg:identity::<int>(value)`) and no runtime type
  metadata. Nested and recursive generic records are supported; generic
  variants/enums and type-argument inference are rejected with explicit
  diagnostics.
- Unsigned 32-bit `uint` (`u32`) type. Integer literals that fit signed i32
  remain `int`; larger u32 literals are typed as `uint`, while `int` and `uint`
  require explicit `uint()`/`int()` conversions. Arithmetic is checked by
  default (use `@UncheckedArithmetic;` for wrapping), `/` and `%` are unsigned,
  `>>` is logical for `uint`, comparisons use unsigned ordering, and `uint`
  works in tables, records, options, switches, and map/set keys.
  `convert:uintToString`, `convert:uintToFloat`, and `convert:floatToUint` cover
  conversion and printing; interpolation stringifies `uint` automatically.
- `unit` bases now also accept `uint`/`u32`; uint-based units use unsigned
  arithmetic and comparisons.
- Range and collection membership operators `within` and `!within` at comparison
  precedence. Integer/uint/unit ranges lower to direct lower/upper-bound
  comparisons with each operand evaluated once and no range object; `set`, `map`,
  `table`, and `slice` membership reuse `Contains`, `ContainsKey`, `Find`, and a
  linear slice scan. Missing or unsupported operand types report `E105`.
- Table indexing `table[i]` and indexed assignment, non-copying `slice<T>`
  ranges `table[start..end]`, and lightweight index-selection
  `table[|> field condition]`.
- Integer bitwise operators `&`, `|`, `^`, unary `~`, and shifts
  `<<`/`>>`/`>>>`, plus compound assignments `&=`, `|=`, `^=`, `<<=`, `>>=`,
  and `>>>=`. They use Wasm `i32.and`/`i32.or`/`i32.xor`/`i32.shl`/`i32.shr_s`/
  `i32.shr_u`; `>>` is arithmetic, `>>>` is logical, and shift counts are
  range-checked to `0..31` with a trap on out-of-range counts.
- The newer abstractions no longer stop at their earlier placeholder limits:
  `map` can return record tables using the flat record layout; named value
  blocks accept any non-void result type with checked `break` types; `slice:Set`
  copies record elements and replaces managed scalar elements under automatic
  ownership; and `table[i]` supports the same arithmetic, bitwise, shift, unit,
  float, and string compound assignments as variables while evaluating the
  table and index once.
- Optional-chaining postfix operators `.?field` and `:?Method(args)` for
  `option<T>` receivers. They short-circuit on `none` (including lazy method
  arguments), flatten nested optional field/method results, and lower chains
  through scalarized tag/payload locals without intermediate heap `option`
  records. `??`, `orelse`, `?`, and `const` option scalarization consume the
  flat result directly; automatic ownership retains managed extracted values
  and releases temporary parent options.
- Compound assignment now also covers `float` and `unit` variables and
  properties with `+=`, `-=`, `*=`, and `/=`. Float operations use `f32`
  instructions; unit operations follow the existing dimension rules and
  compatibility checks.
- `|> Case` shorthand for enum cases inside switch arms, with the existing
  duplicate and exhaustiveness checks.
- Table API `Remove(index)`, `Copy()`, and `Find(value)` for scalar and record
  tables, with ownership-aware removal/copy and DAOP operation support.
- Explicit DAOP contract reset `value !- Aspect` at expression/call boundaries,
  allowing intentional contract stripping without bypassing `E239` silently.
- DAOP aspects are exported from ordinary `.ys` modules and imported through
  `from alias import Aspect` / `import *`; E248 and E229 also follow
  user-defined helper calls transitively for allocation detection.
- DAOP (data-aspect-oriented programming) for table parameters: top-level
  `aspect` declarations, `table<T> !: Contract` bindings, compile-time woven
  `before`/`after`/`afterReturning`/`around` advice with `proceed()`, and the
  `!:` `!!` `!~` `!^` `!?` `!+` `!-` operator family. Contracts are restricted to
  explicit table parameters; dead aspects are rejected (`E230`), schema-targeted
  aspects use `for table<T>` (`E116`), `!?` supports folded compile-time constants
  and statically woven runtime bool conditions, and there is no runtime aspect
  registry. Add static safety diagnostics (`E021`, `E022`, `E115`, `E117`,
  `E118`, `E226`–`E229`, `E239`–`E248`, `E250`–`E252`), tests, and benchmarks.
  `afterThrowing` is woven with compile-time prechecks for simple direct
  `Read`/`Write`/`Resize`/`Remove`/`Slice` operations; operations without a
  sound precheck are rejected with `E238`.
- New-syntax unit tests, executable integration tests, and a feature-abstraction
  benchmark suite.
- Optimized the new abstractions: non-escaping local slices are scalarized into
  Wasm locals, slice parameters cache descriptor fields at function entry,
  descriptor slices store a resolved data pointer, bounds and
  generation checks are merged into one unsigned branch, table length changes bump
  the generation, local slices over provably non-resizing tables omit the
  generation check, and map/filter/selection/table-transform result buffers reserve
  capacity once and use direct indexed stores instead of growing or zero-filling
  on every element.
- Added a small named-function inline pass for straight-line single-return
  functions without calls; `Remove`/`Copy` runtime helpers are emitted only when
  the IR actually contains those operations; slice-parameter generation checks
  are omitted when the function has no other table parameters.
- Added a range-based proven-index pass for `for (var i = 0; i < table.Length; i += 1)`:
  scalar `table:Get(i)` uses its unchecked inline path and scalarized slice
  accesses omit bounds/generation checks.
- Slice descriptor materialization moved to optional `$slice_create_auto` /
  `$slice_create_manual` runtime helpers; user-function instruction count and
  caller descriptor code drop while preserving AOM ownership handling;
  primitive-element slices release through `$slice_release`.
- Optimizer phases are explicit (`structured-cse`, `peephole`,
  `dead-write-elimination`) and expose per-phase instruction metrics through
  `WasmOptimizer.optimizeFunctionWithMetrics` and `pipelinePhases`.
- Added the public `YenForge` optimizer entry point with `O0`-`O3` levels,
  per-function metrics/trace output, and an explicit phase list; the compiler
  now routes optimization through `YenForge.defaultOptions` (`O2`).
- Added `ForgeCfg`: the first YenForge SSA-backend stage builds a structured
  control-flow graph with reachable-block and dominator analyses.
- Added `ForgeUseDef`: reaching-definition dataflow over CFG blocks with
  parameter/local definition ids and per-`LocalGet` use chains.
- Added `ForgeSsa`: minimal local-variable SSA with PHI insertion on unambiguous
  merge blocks and rewritten `LocalGet` values.
- Added `ForgeValues`: explicit value ids and operand edges for constants,
  local reads, numeric operations, calls and memory values inside CFG blocks.
- Linked `ForgeValues.LocalRead` values to `ForgeSsa` definition/PHI ids
  through `analyzeWithSsa`.
- Added `ForgeValueNumbering`: cross-block value numbering for constants,
  SSA-linked local reads, numeric operations and reinterpret casts.
- Exposed `YenForge.analyzeFunction` / `analyzeFunctions` SSA metrics and
  `formatAnalysisTrace` for the value-numbering pipeline.
- Added `ForgeValueNumbering.eliminationCandidates` with dominance and
  instruction-shape checks, plus a fix making dominator predecessor sets ignore
  unreachable blocks.
- Added `ForgeGvn.eliminate`: materializes dominating duplicate values into
  scratch locals via `LocalTee` and replaces dominated duplicates with
  `LocalGet`, preserving structured Wasm IR paths.
- JSON runtime helpers are now emitted only when the IR actually references a
  JSON host symbol; importing `system` no longer links the JSON parser into WAT.
  `ssa-value-numbering` is now enabled at default `O3` with a 2048-instruction
  function budget and sixteen transformations per function; `O2` keeps the
  conservative 512-instruction / eight-change fallback. `WasmCompiler.lowerWithOptions`
  exposes explicit optimization levels.
- Refreshed the README, YenForge reference, roadmap, v0.2 checklist, language
  and package notes, and benchmark documentation for the current optimizer,
  helper emission, and slice metrics.
- Deduplicated shared built-in package helpers: `text`/`encoding` use
  `system.strings` byte bindings, and common trap/UTF-8 validation helpers are
  defined once in `system` and imported by `text`, `encoding`, `collections`,
  and `operating_system`.
- Improved `E020` diagnostics: comment expectations (`//`, `/*`) are filtered
  and missing delimiters/separators (`;`, `)`, `]`, `}`, `:`, `,`, `=`) are
  reported as the primary missing token.
- Added Error Dependency Tree diagnostics: unique `DiagnosticId`s,
  `RootCause`/`RootCause2`/`Cascading`/`Independent` classification, poisoned
  symbol propagation through declarations and `|>` expressions, indented CLI
  tree output, and `--hide-cascades` for root-only reporting.
- Added tagged-union `variant` declarations: case-specific named fields,
  compile-time construction (`Case { field: value }`), exhaustive switch
  narrowing with `|> Case`, static rejection of fields absent from the selected
  case, and a compile-time tag + flat payload layout without runtime type
  metadata.
- Added dedicated `E025` duplicate enum/variant case, `E026` duplicate
  record/variant field, and `E027` duplicate/conflicting directive diagnostics
  with source-span positions.
- Hardened `E227`: integer divisions/remainders in imported user modules now
  reject constant-zero and non-proven divisor expressions, closing the
  module-code bypass while preserving built-in trap helpers and intentional
  trap literals in the entry module.
- Added zero-cost `unit` declarations for nominal and dimensional types over
  `int`/`float`: constructors and explicit unwrap are stack no-ops, dimensions
  are normalized through `*`/`/`, nominal mismatches are rejected, and cyclic
  units report `E028`.
- `variant` and `unit` declarations are now exported and importable from `.ys`
  modules and `.ysp` packages, including constructors, variant cases, switch
  narrowing, and exhaustiveness checks.
- Added zero-cost `defer` statements: they are lowered statically into LIFO cleanup
  code at normal block exit and before `return`/`break`/`continue`, including
  nested lexical scopes and automatic-ownership cleanup ordering. Control transfers
  inside a deferred block are rejected with `E253`.
- Added nominal user-declared `error` types with typed fields, named literals,
  flat zero-cost lowering, full `result<T, E>` integration, automatic ownership
  of managed fields, and module/package imports.
- Replaced built-in package division-by-zero trap helpers with custom errors and
  `result<T, E>` APIs in `math`, `text`, `encoding`, `collections`, `config`, and
  `operating_system`; `math:factorial` now reports `InvalidFactorial` and the
  byte/string/collection/config/date validation helpers return their package
  error types instead of opening intentional traps.
- Optimized result-returning package calls on hot paths: supported `return if ...
  err(...) else ok(...)` package functions are inlined into scalar
  tag/value/error locals in both manual and automatic ownership modes. All
  built-in result APIs (`math`, `text`, `encoding`, `collections`, `config`, and
  `operating_system`) are thin wrappers around private helpers so their
  success/error payloads avoid the temporary result record; zero-field records
  and errors are allocation-free, so empty error payloads do not allocate.
- Runtime helpers are emitted per operation: `table_remove`, `table_copy`,
  slice creation and slice release groups no longer pull each other into WAT.
- `E022` detection now ignores comments/strings, balances nested `else` blocks,
  and recognizes dangling pipelines before option-like closers.
- Added a CFG-aware IR common-subexpression pass for repeated pure numeric binary
  operations on unchanged locals/constants (propagated into structured branches
  with intersection and into loop bodies). Writes to a local that is an operand
  no longer populate the cache, fixing lost increments after repeated updates.
  Also extended simple single-return
  inlining to imported module functions (inter-module LTO for self-contained
  helpers, including straight-line local declarations, small call chains, and a
  bounded inline depth).
- Ordinary `.ys` modules with `using module "path.ys" as alias;` and
  `from alias import *;`. Modules can export functions, records, and top-level
  constants, use packages/modules of their own, and are resolved relative to the
  importing file just like package manifests.
- Documentation refresh: README and the language reference cover `.ys` modules;
  the v0.1 checklist and roadmap now record the already implemented records,
  ownership/reference counting, and modules as extras beyond the original v0.1
  minimum.
- Canonical package identities: the CLI resolves file references to normalized
  absolute paths, accepts different spellings of the same file as one package,
  and passes a reference-to-identity map to the compiler. Dependency validation
  now reports canonical file paths and the `requires` source span
  (`Diagnostic.File` / `Diagnostic.EndPosition`); same-name manifests are checked
  by declaration content. Added NuGet `packages.lock.json` files, locked-mode CI
  restore, and the recorded dependency vulnerability review.
- Diagnostics truncate source lines longer than 120 columns around the diagnostic
  column with ellipses, preserving caret positions; the full line is no longer
  printed.
- Built-in `aom` (AOM) and `mom` (MOM) handle namespaces for the Yenrun host
  ABI: no `aom.ysp`/`mom.ysp` package or `using` declaration is needed. MOM
  calls use integer handles; AOM exposes `AomHandle` and compiler-managed
  ownership. Host `aom.*` imports remain lazy and are emitted only when a
  handle namespace is used.
- Expanded `system.console` for terminal/TUI work: newline-free and raw output,
  flush, clear/region/scroll/alternate-screen operations, cursor control,
  256-color and RGB attributes, terminal size/TTY detection, non-blocking key
  input, raw/echo control, EOF reporting, and title/reset helpers. High-level
  methods are Yenscript functions in the `system` package over the
  `console_write`/`console_control` host imports.
- Package imports are now selective: `from pkg import name;` imports a named
  top-level declaration instead of requiring `*`. Unused packages, unreachable
  functions, unused host imports, and their string data are pruned from the
  emitted module; core string/conversion runtime operations no longer depend on
  the user-visible `system` package.
- Package import visibility is strict: `using package` only registers an alias
  and exposes no declarations. Only names imported with `from alias import ...`
  (named or `*`) are accessible, either unqualified or through the alias.
- Lowering now recovers from an error at statement granularity inside a function
  body and continues through later statements and nested blocks, reporting all
  collected diagnostics together instead of stopping at the first body error.
- CI has both Linux and Windows default-host jobs pinned to the same Yenrun
  revision and host/ABI expectations are documented.
- Expanded the embedded `math` package with `Vec4`, `Mat4`, and `Quat` records;
  scalar utilities (`lerp`, `inverseLerp`, `remap`, `smoothstep`, angle
  conversions, `moveTowards`, `approxEqual`); Vec2/Vec3 reflection, projection,
  component-wise and length-clamp helpers; Vec4 arithmetic; 4×4 matrix
  construction, transforms, projection/orthographic helpers; and quaternion
  construction, composition, rotation, slerp, and matrix conversion.
- Expanded `operating_system` with `Date`/`Time`/`DateTime`/`DateTimeOffset`/
  `Duration`, epoch/civil conversion, leap-year and month rules, ISO 8601
  formatting/parsing, calendar arithmetic, and explicit-offset local conversion.
  Added a small `parseArgs`/`flag`/`option`/`hasOption` argument parser.
- Expanded `collections` with int/float/string double-ended queues and an
  int-valued max-priority queue, while keeping the existing stacks and int queue
  APIs compatible.
- Package manifests can now use `using package ...;` and
  `from ... import ...;` declarations to reuse functions, objects, types, and
  enums from other packages. `operating_system` now imports `convert` and
  `strings` from `system` instead of duplicating string/number bridges.
- Added built-in `map<K,V>` and `set<K>` types with open-addressing hashing,
  int/string/bool/enum keys, owned managed values under automatic ownership,
  `Set`/`Get`/`TryGet`/`ContainsKey`/`Remove`/`Clear`, and
  `Add`/`Contains`/`Remove`/`Clear` for sets. Added `map:new()`/`set:new()`
  constructors, `Keys`/`Values`/`Items`, and table `for-in` iteration.
- Removed the `null` literal from the language. Added built-in `option<T>` and
  `result<T,E>` values with `some`/`none`/`ok`/`err` constructors and
  `IsSome`/`IsNone`/`Unwrap`/`IsOk`/`IsErr`/`UnwrapErr` methods. Every local
  variable declaration now requires an initializer (`E219`).
- Added the postfix error-propagation operator `?` for `result<T, E>` and
  `option<T>`. It lowers to tag checks and an early return through the same
  `defer`/managed-cleanup path as `return`, retains managed payloads under
  automatic ownership, and reuses scalarized result/option locals without
  adding result-record allocations. `result<void, E>` with `ok()` and
  `expr?;` as an inspected expression statement are supported. The
  named-function inliner keeps inlining functions containing `?` by giving
  each inlined call its own result exit target instead of returning from the
  caller.
- Added lazy coalescing and fallback-control operators for `option<T>` and
  `result<T, E>`: `expr ?? fallback` evaluates the fallback only for `none`/`err`,
  and `expr orelse { ... }` / `expr orelse return/break/continue` requires its
  control branch to exit. Both preserve scalarized result/option locals, run
  active `defer` scopes and automatic-ownership cleanup on control transfer, and
  count as inspected results for `E225`.
- Added inclusive range slices (`table[start..=end]`, `table[..=end]`) and direct
  range loops (`for (i in start..end)` / `for (i in start..=end)`). Inclusive
  slices check `end + 1` overflow and the existing slice bounds; range loops
  evaluate bounds once, support int/unit-over-int types, immutable loop
  variables, labels, `break`/`continue`, `defer`, and automatic ownership with
  no heap allocation, including a safe stop at `int.MaxValue`.
- Reworked slices around a real `RangeSlice` AST node (no `__Slice` helper
  methods) and added open-ended/full forms `table[start..]`, `table[..]`, and
  the half-open open-start form `table[..end]`. Inclusive bounds with a known
  constant end skip the runtime `end + 1` overflow check.
- Variant fields now accept every non-void type, including units, strings,
  tables, records, custom errors, and other variants, with value semantics and
  automatic-ownership retain/release. Exhaustive variant switches cache the tag
  once and omit the final comparison.
- Folded statically known `some`/`ok`/`none`/`err` tags through `??`, `orelse`,
  and `?`, avoiding temporary tagged-record allocation and, for known-success
  inlined `?`, an unnecessary early-exit loop. `option`/`result` scalarization
  now also covers integer/float units and user enums; functions with a
  single-return `orelse` fallback are inlined through the structured
  inline-return target; empty `defer` blocks are elided.
- Embedded filesystem functions in `operating_system`: text read/write/append,
  existence/type checks, directory creation and removal, file/directory rename,
  recursive directory creation, and sorted directory listing. Yenrun, Python,
  Node/V8, and Rust test hosts implement the new `env.os_fs_*` callbacks.
- Added the embedded `config` package on top of `operating_system` filesystem
  helpers: `.env`, INI, TOML, and YAML/`.yml` parsing into flat `ConfigValue`
  handles with typed scalar accessors and nested lookup. XML is intentionally
  not included.
- Added user-defined enum declarations (`enum Mode { Idle; Running; Paused; }`)
  for main sources and modules, with nominal i32 values, static case access,
  equality, map/set key support, and exhaustive `switch` handling.
- Added strict compiler diagnostics: variable-shadowing errors (E220), unused
  local/parameter/import warnings (E221/E222) with `_` opt-out, unreachable-code
  errors (E223), `GetView` escape/invalidation errors (E224), and must-use
  `result<T, E>` expression-statement errors (E225). CLI builds surface warnings.
- Optimized string/map runtime helpers: direct string descriptor/payload loads
  in map hashing and equality, pointer-equality fast paths, and `memory.fill`
  for map slot clearing. Added an end-to-end Yenscript-vs-C# benchmark suite
  in `benchmarks/` with eight workloads and repeatable JSON/Markdown reports.
- Optimized the integer `map` hot path with a cheaper multiplicative hash mix
  and inline integer key comparison in the probe loop.
- Added a direct-call path for runtime builtins, non-null table-access IR,
  stack-safe `local.tee`/dead-write peephole optimization, single-pass
  specialized integer map operations, and non-null table locals. Added
  `@UncheckedArithmetic;`, unsafe scalar `table:GetUnchecked`/`SetUnchecked`,
  and manual-ownership `GetView` borrows for performance-tuned code.
- Added scalar replacement for non-escaping local `option`/`result` constants
  with primitive payloads, keeping their tag and payload in Wasm locals.
- Refreshed README, language/package/embedding docs, roadmap, and checklists for
  the current enum, option/result, map/set, strict-diagnostic, filesystem/time,
  and benchmark features; added a link to the updated Zed extension.
- Fixed module ownership inheritance: imported modules without their own
  ownership directive now inherit the executing program's mode. Automatic
  ownership therefore applies to records allocated by imported modules, avoiding
  false memory-exhaustion traps in long render loops when only the main file
  declares the directive. Manual mode is documented as not reclaiming record
  temporaries.
- Added `os:sleepMillis` over the existing `env.os_sleep_millis` import.
- Source metadata now covers module bodies with per-mapping `file` paths, and
  emitted Wasm includes a function-name section for readable backtraces.
- Inline managed-header checks in `$managed_retain`, `$managed_dec`,
  `$managed_release`, and `$managed_is_unique`, removing `$managed_header_ok`
  call overhead from each reference-count operation.
- For-loop range optimization: when the condition is `i < n`, the step is
  `i += 1`, and the body does not assign `i`, the increment is emitted without
  the overflow check (the condition guarantees `i < INT_MAX` while entering
  the step).
- Inline integer checked-add/subtract/multiply emission: user functions now
  perform the overflow check directly, removing checked arithmetic call
  overhead in loops, recursive functions, and integer multiplication.
- Non-null record field loads: after an explicit null check, record field
  copies/releases and record assignment use unchecked loads, removing redundant
  `$nonnull` helper calls in managed record operations.
- Const record locals initialized from record literals, table `Get`, or
  `GetView` are tracked as known non-null; their first-level field accesses use
  unchecked loads as well.
- Borrowed record-table view access: `table:GetView(i)` returns a record view
  into the element without allocating a copy. Binding it to a `const` local or
  using it in a field path allows direct field reads/writes; normal value
  transfers still copy. Views must not outlive the table or survive
  `Resize`/`Append`. Covered by the `record-view` fixture.
- General string concatenation and interpolation reuse owned temporary strings
  through the append builtin, so chained `+` expressions and interpolation with
  several parts grow geometrically instead of repeatedly copying every prefix.
- Constant integer `+`/`-` specialization: expressions such as `x - 1` and
  `x + 2` use an inline range check instead of the generic checked-arithmetic
  helper. This reduces recursion cost in functions such as `fib` while keeping
  overflow traps intact.
- Inline checked `+= 1` / `-= 1` lowering for integer variables: loop
  increments avoid a generic checked-arithmetic helper call while preserving
  overflow traps.
- Faster table/array paths: generic `table<T>` `Get`/`Set` lower to inline
  bounds-checked operations when the receiver, index, and value are locals;
  the helper functions no longer call `$table_address`/`$nonnull`, and
  `Resize` zeroes new slots with `memory.fill`. The WAT metadata reader now
  supports `memory.fill`.
- Direct `table<Record>:Get(index).field` reads for primitive final fields
  compile to a bounds-checked table address followed by field loads instead of
  deep-copying the whole record. Nested paths such as `table:Get(i).pos.x` are
  supported; covered by the `record-field` fixture.
- Copy-on-write for automatic `table<Record>` element copies: leaf nested
  records are retained/shared on `Get`/`Set` and cloned before a field mutation
  when shared. Untracked nested records are no longer deep-copied on every
  record-table access; the `record-cow` fixture checks alias and copy semantics.
- Direct writes through a record-table field path, such as
  `table:Get(i).pos.x = value`, mutate the element in place instead of copying
  a record out and back. Shared intermediate records use the same copy-on-write
  check; covered by the `record-write` fixture.

- String self-append optimization: under `@AutomaticOwnershipManagement`,
  `s = s + value` and `s += value` reuse a uniquely referenced managed string's
  spare capacity, growing geometrically and preserving copy-on-alias semantics.
  Added the `string-append` fixture and an ownership lowering test.

- Embedded host-backed `operating_system` package (import as `os`): program arguments,
  environment lookup, current directory/chdir, epoch seconds, monotonic milliseconds,
  `wait(seconds)`, and process exit, with byte-indexed host callbacks and no host-side string
  allocation. Added the `os` fixture and updated the test hosts.

- Records in `.ysp` package manifests, including imported/qualified record types and
  package functions with record parameters/results. `math` now exports `Vec2`, `Vec3`,
  and geometry helpers (`vec2Add`/`Sub`/`Scale`/`Dot`/`Length`/`Normalize`/`Distance`/
  `Lerp`, `vec3Add`/`Sub`/`Scale`/`Dot`/`Cross`/`Length`/`Normalize`/`Distance`/`Lerp`),
  covered by the `math-geometry` fixture.

- Embedded `text` package with byte/UTF-8 string helpers (`trim`, `split`, `join`,
  `find`/`replace`, ASCII case conversion, slicing, repeat, `charCount`,
  `codePointAt`) and embedded `collections` package with int/float/string stacks
  and an int FIFO queue. Covered by `text`, `collections`, and
  `text-collections-auto` fixtures.

- Top-level compile-time `const` declarations, visible in every function and able to
  reference other top-level constants (including forward references). Constants are
  restricted to `int`, `float`, `bool`, and `string` values and fold into uses.
  Covered by the `globals` fixture.

- Low-level string byte operations in `system.strings`: `byteAt`, `sliceBytes`, and
  `fromBytes`. Add the embedded `encoding` package with hex, strict padded base64,
  UTF-8 validation, and `table<int>` byte-buffer helpers; covered by the `encoding`
  and `encoding-auto` fixtures.

- `table:Append(value)` and `table:Resize(newLength)` for primitive, nested-table,
  string, and flat `table<Record>` storage. Tables now use a capacity-aware v2
  descriptor with a movable payload; growing initializes defaults (empty strings),
  shrinking releases removed managed elements, and metadata is bumped to version 2.
  Covered by the `tables` and `tables-resize` runtime fixtures.

- Console colors: `console.color` enum (16 `ConsoleColor` values),
  `console.BackgroundColor`, and `console.TextColor` / `console.ForegroundColor`
  read/write properties plus `console:resetColor()`, with case-insensitive
  built-in names and host color imports.

- Full f32 transcendental functions in the embedded `math` package: `sin`, `cos`, `tan`,
  `asin`, `acos`, `atan`, `atan2`, `sinh`, `cosh`, `tanh`, `asinh`, `acosh`, `atanh`,
  `exp`, `log`, `log2`, `log10`, `fpow`, `hypot`, `cbrt`, `fsign`, and integer `sign`.
  Implemented as Yenscript functions compiled with the importing module (no new host
  imports); covered by the `math-extra` runtime fixture.

- Records (structs) with value semantics and flat typed tables: `record Vec2 { x: float;
  y: float; }`, named-field construction `Vec2 { x: 1.0, y: 2.0 }`, field get/set,
  deep copies on init/assignment/return/argument passing/record literals/table
  literals/`table:Get`/`table:Set` (nested records deeply; string/table fields by
  reference), null-safe field-wise `==`/`!=`, inline `table<Record>` storage without
  per-element descriptors, and automatic ownership for records and flat record tables.
  Enables ECS-style data-oriented programs (entities + parallel component tables). New
  diagnostics: E219 (record literal field mismatch); E102/E106/E112/E105/E218 reused.
  Covered by the `records` and `records-auto` runtime fixtures, including low-memory
  churn.

- Const-based compile-time optimizations: constant folding of literal/arithmetic/
  comparison/logical expressions and folded-const references (no locals or runtime
  code), constant propagation through const chains, dead-branch elimination for
  `if`/`while` with constant conditions and if-expressions (dead statements keep
  source markers), and short-circuit simplification of `&&`/`||` with a constant
  operand. Trapping expressions (overflow, division by zero) are never folded.
  Covered by the `const-fold` and `const-trap` runtime fixtures.

- `const name: Type = value;` immutable bindings (required initializer; assignment,
  compound assignment, and `++`/`--` on a const are rejected with E218). A `var` that
  is never reassigned in its function is now a compile error (E217) — declare it
  `const`. All fixtures, tests, examples, and built-in packages migrated accordingly.
  Const binds the name, not deep contents: table elements remain mutable.

- Zig-style `switch` as a statement and an expression: `switch (x) { 1 => arm, 2, 3 =>
  arm, else => arm }` with int/bool/string/enum discriminants, constant multi-value
  cases, no fallthrough, and exhaustiveness without `else` for enums and bool. New
  diagnostics: E214 (missing else), E215 (duplicate case), E216 (non-constant case).
  Expression arms unify types (E107) and participate in automatic ownership. Covered by
  the `switch` runtime fixture.

- If expressions: `if (cond) expr else expr` in expression position (Zig-style), with
  required `else`, `else if` chains, compatible-branch typing (E107), bool conditions
  (E105), and ownership-correct value production in automatic mode. The statement form
  is unchanged. Covered by the `if-expression` runtime fixture.

- String interpolation: `$"text {expression}"` with `{{`/`}}` escapes. Holes accept
  `string`, `int`, `bool`, and `float` expressions (scalars are stringified via the
  built-in `convert` functions); other types are rejected with E105. Lowers to
  internal concat-builtin chains, works without imports, and participates in automatic
  ownership. Covered by the `interpolation` runtime fixture.

- `math:random()`, `math:randomInt(min, max)`, `math:fixedRandomInt(min, max)`,
  `math:seedRandom(seed)`, and `math:randomBits()` backed by a splitmix64 generator in
  the portable WASM runtime. Every module imports `env.random_bits() -> i32`;
  `_start` seeds the generator from it, so `random`/`randomInt` produce a fresh sequence
  on every execution, while `seedRandom` restores reproducibility. `fixedRandomInt` draws
  from a separate fixed stream, identical across executions. `randomInt`/`fixedRandomInt`
  are inclusive and unbiased over the full int range and trap when `min > max`. Covered
  by the `random`, `random-trap`, and `fix-random-trap` runtime fixtures.

- `convert:stringToInt`, `convert:stringToFloat`, `convert:stringToBool`, and
  `convert:floatToString` in the built-in `system` package. Parsing is strict and
  traps on invalid input or out-of-range results; `floatToString` prints up to 9
  significant digits (plain or scientific) and round-trips through `stringToFloat`.
  Covered by the `convert` and `convert-trap` runtime fixtures on Wasmtime, Node/V8,
  and Yenrun.

- Typed WebAssembly machine IR (`ValType.I32`/`ValType.F32`, typed constants,
  locals, function and host signatures, typed numeric operations).
- `WasmCompiler.lower`/`lowerWithPackages` expose the typed `WasmModule`
  without invoking WABT or performing I/O.
- Emitter selects opcodes from machine types; it no longer accepts raw opcode
  text or untyped local/function indices.
- Pinned fixture baseline (`ir-baseline.json`) recording WABT 1.0.42 WAT/WASM
  hashes and source-marker counts for the M1.0 boundary.
- Runtime assertions that source-marker positions survive assembly and match
  the recorded baseline.
- Rust/Wasmtime embedding host and its fixture runner in CI.
- Repository-wide `global.json` that accepts the .NET 9 SDK or newer.
- Nesting limits for the parser and the lowering stage (256 levels), plus source
  and package size limits (4 MiB / 16 MiB total). Deeply nested input now yields
  `E020`/`E206` diagnostics instead of a process stack overflow.
- Regression tests for depth, size, and per-compilation parser-state isolation.
- Linear-time statement lowering: block chunks are concatenated once instead of
  copying the accumulated prefix for every statement. A 20k-statement function
  now lowers in well under a second instead of roughly forty seconds.
- Large-function tests that assert statement markers stay in source order and
  that lowering remains within a linear-time ceiling.
- Resolved source types (`Ty`) instead of string-encoded types: package types
  are nominal and qualified by package name, compatibility and table element
  checks operate on the union, and diagnostics format types explicitly.
- Golden diagnostic tests that pin exact message text, including fully qualified
  `native:` and `enum:` type names.
- Staged lowering: bindings, entry validation, function signatures, host
  interfaces, and function bodies are separate stages; bindings are resolved once
  per compilation unit instead of once per function.
- Multi-diagnostic reporting: independent errors from different function bodies,
  signatures, host declarations, and duplicate variables in a block are merged
  instead of aborting on the first one.
- Tests for accumulated diagnostics and for single-diagnostic cases.
- Package manifest syntax errors are rendered against the `.ysp` file with its own
  line and column instead of an `E205` message about the main source.
- A package file reached through two different reference strings is rejected with a
  clear error instead of being loaded twice.
- An explicit instance-lifetime contract in `docs/embedding.md`: one instance is one
  execution, pooling requires a retire policy, and module-allocated memory cannot be
  reclaimed from the host.
- `scripts/run-wasm.py` accepts `--fuel` and `--max-memory-mib`.
- `DEPENDENCIES.md` with the FParsec decision: stay on the newest published
  `2.0.0-beta2` (no stable 2.x exists), pinned and covered by parser tests.
- `export fn`: top-level functions can be exposed to the host as named WASM exports
  with their machine signatures (i32 slots, f32 for float). `main` remains the `_start`
  entry point, reserved names are rejected with `E207`, and metadata records source
  exports read from the assembled binary's export section.
- `exports` fixture that calls exported functions from Wasmtime, plus parser,
  compiler, and metadata tests for the export path.
- Portability contract in `docs/embedding.md`: required WebAssembly features (MVP plus
  bulk memory for `memory.copy`), the non-standard host-supplied pieces, and what a
  generic runner cannot do.
- Node/V8 fixture harness (`scripts/node-wasm-test.mjs`) running outputs, traps,
  metadata exports, and allocator behavior on a second engine; fixture expectations are
  shared with the Wasmtime harness in `tests/hosts/wasm-expectations.json`, and CI runs
  both engines.
- Yenrun ([Yenscript/Yenrun](https://github.com/Yenscript/Yenrun)) is the default
  host: README and ABI docs describe `run` and `pack`, and a CI job builds a pinned
  Yenrun, executes the console-compatible fixtures, and packs and runs a module.
- `docs/v0.1-checklist.md` lists the remaining release blockers; the roadmap links it
  from a "Towards v0.1" section.
- Yenscript `fn` implementations inside `.ysp` packages: package files may mix
  `native` declarations with ordinary functions. Package functions compile into the
  importing module, can call each other recursively and use the same package's native
  functions, objects, types, and enums; main source calls them qualified or through
  wildcard imports. `export fn` is rejected in packages, package functions share the
  package namespace, and their diagnostics name the package and package position.
  New `package-code` fixture.
- Built-in package API names are now case-insensitive for embedded `system`, `math`,
  and `json` functions/methods/properties/statics, object/type/enum names and enum
  cases; built-in table/string `Get`, `Set`, and `Length` members accept any case too.
  Package aliases/references, source identifiers, user-defined functions, and custom
  package declarations remain case-sensitive.
- `math.factorial` is implemented as an ordinary Yenscript package function in the
  embedded `math.ysp` (iterative loop, negative input traps, i32 overflow wraps), not
  as a native runtime import.
- Built-in functionality is split across separate embedded packages: `system` keeps `console`,
  `strings`, and `convert`, while `math` (integer and float helpers on core f32 ops)
  and `json` (`Json` handle plus parse/stringify/accessors/builders) are their own
  `.ysp` resources loaded with `using package math;` / `using package json;`.
  JSON numbers round-trip as raw tokens, strings support escapes and surrogate
  pairs, and objects preserve member order. New `math-float` and `json` fixtures.
- The CLI now embeds WABT `wat2wasm` 1.0.42 for Windows and Linux x64, so
  `yenscriptc build` works without an external assembler; `--wat2wasm` remains an
  optional override. The matching binary is extracted to a unique temporary directory
  per build and removed afterwards. The WABT Apache-2.0 notice is included under
  `src/Yenscript.Cli/Tools/`.
- Documentation: expanded language reference covering program structure, literals,
  types, operators, assignments, control flow, functions/exports, tables, strings,
  imports, diagnostics, and limits; new `docs/builtin-packages.md` for `system`, `math`,
  `json`, and `table<T>`; package docs now focus on manifests, resolution, embedded
  packages, and native API binding.
- M1.1 floats: source `float` (IEEE-754 f32) values, float literals, homogeneous
  `+`/`-`/`*`/`/`/comparisons and unary minus, infinity/NaN semantics, `table<float>`,
  and explicit `convert:intToFloat`/`convert:floatToInt` (trapping truncation).
  The metadata reader accepts f32 constants, loads/stores, arithmetic, and numeric
  conversions. New `floats` and `float-trap` fixtures.
- M1.3 control flow: `break`/`continue` (a `for` loop runs its increment after a
  `continue`), `else if`, `int` compound assignment (`+=`, `-=`, `*=`, `/=`, `%=`),
  statement-level `++`/`--`, and bare `return;` in void functions. New `ForBlock`,
  `LoopBreak`, and `LoopContinue` IR instructions; `E208` for loop control outside a
  loop; `E113` for bare `return;` in a non-void function. New `control-flow` fixture.
- String equality: `==` and `!=` compare UTF-8 bytes, and `strings.equals` exposes the
  same comparison from the system package. New `strings-eq` fixture covers operator and
  method paths under both Wasmtime and Node/V8; the pinned baseline was regenerated for
  the added builtin.
- This changelog.

### Changed

- Split the built-in host-handle packages into `aom.ysp` for AOM (`AomHandle`)
  and `mom.ysp` for MOM (integer handles); the former `aom-auto` package is
  removed. The built-in namespaces are `aom` in AOM mode and `mom` in MOM mode,
  and both emit host imports in module `aom`.
- Documentation now defines exactly two deterministic memory-management modes:
  AOM (`AutomaticOwnershipManagement`) and MOM (`ManualOwnershipManagement`).
  Historical labels such as Legacy/MAOM/AAOM are documented as aliases for those
  same two modes, and the built-in `aom`/`mom` handle namespaces are described
  as a host ABI rather than a third ownership mode.
- String concatenation is now the `+` operator for `string` operands (`+=` also works
  for variables). Mixed `string + int/bool/float` is a compile error; use `convert`.
  Interpolation continues to use the internal builtin and the new operator participates
  in automatic ownership.

- `Lexer.runDiagnostic` now takes a parser that uses `Lexer.ParserState`; the
  state is created per call, so concurrent compilations are isolated.
- `docs/language.md`, `docs/packages.md`, `docs/embedding.md` describe the
  M1.0 implementation boundary (source floats are not enabled).
- README states the runtime requirement precisely: a newer SDK is not enough
  to run or test the `net9.0` projects without a .NET 9 runtime.

### Removed

- The public `strings:concat` method; string concatenation is expressed with `+`.

- Unused CLI scaffolding that was never wired into a command: `Watch/`,
  `Io/SourceLoader.cs`, `Io/OutputWriter.cs`. It can be restored from history
  when watch mode is actually implemented.

## Previous line

- `v0.1.1` and `v0.1.0` are local tags of the superseded implementation. They
  are not rewritten, published, or used by this line.
