# YenForge

YenForge is the implemented optimizing pipeline of Yenscript. It wraps the typed
Wasm IR optimizer and is enabled by default as `O3`; follow-up work extends it
toward a full CFG/SSA backend rather than replacing the language frontend.

## Public entry points

`Yenscript.Core.YenForge` exposes:

- `OptimizationLevel`: `O0`, `O1`, `O2`, `O3`;
- `ForgeOptions` and `defaultOptions`;
- `phasesForLevel`;
- `optimizeFunction` and `optimizeFunctionWithMetrics`;
- `formatTrace`;
- `analyzeFunction`, `analyzeFunctions` and `formatAnalysisTrace`.

The compiler uses `YenForge.defaultOptions` (`O3`).

## Optimization levels and phases

| Phase | Purpose | O1 | O2 | O3 |
| --- | --- | --- | --- | --- |
| `structured-cse` | value-numbering of repeated pure numeric operations on locals/constants, propagated through structured branches and loop bodies | yes | yes | yes |
| `peephole` | local stack-machine simplifications | yes | yes | yes |
| `dead-write-elimination` | remove/neutralize unused local writes |  | yes | yes |
| `ssa-value-numbering` | apply safe GVN candidates with scratch-local materialization |  | yes | yes |

`O0` bypasses optimization. `O3` is the compiler default and runs the SSA GVN
phase for functions up to 2048 instructions with at most 16 transformations per
function. `O2` is the conservative fallback with a 512-instruction GVN budget
and at most 8 transformations per function. `O1` runs only CSE and peephole.

Every Wasm IR phase reports `OptimizationPhaseMetrics` with instruction counts
before and after. `WasmOptimizer.optimizeFunctionWithMetrics` and
`WasmOptimizer.pipelinePhases` remain available as the lower-level API. The
compiler also has value-level analyses with their own metrics described below.

## Optimization infrastructure

### `ForgeCfg`

`ForgeCfg.fs` builds a control-flow graph from the structured Wasm IR:

- `IfBlock` / `IfValue` become decision blocks and a merge block;
- `WhileBlock` and `ForBlock` become loop headers, body/step blocks and exits;
- `FunctionReturn` terminates a block;
- every block records successors, its `ListPath` in the original structured
  instruction tree and its `StartIndex`;
- `reachableBlocks` and `computeDominators` provide reachability and dominators
  (unreachable predecessor blocks are excluded).

### `ForgeUseDef`

`ForgeUseDef.fs` performs reaching-definition dataflow over the CFG:

- parameters get implicit definition ids at function entry;
- `LocalSet` / `LocalTee` get definitions tied to block and instruction
  position;
- block entry/exit definition maps are solved by fixed-point iteration;
- each `LocalGet` records all reaching definitions;
- `definitionsForLocal` and `usesForLocal` expose local chains.

### `ForgeSsa`

`ForgeSsa.fs` builds local-variable SSA:

- parameters and local writes become `Definition`s;
- every block/local pair whose entry reaching-definition set contains more than
  one definition receives a `Phi`, including loop headers and cascaded merge
  points;
- PHI incoming values are linked from predecessor exit SSA values, and a
  simplification pass removes PHIs whose only distinct incoming value is one
  non-self value (this collapses copy chains and unchanged loop-carried values);
- matching `LocalGet` uses are rewritten to the PHI value or the single reaching
  definition;
- unresolved uses are counted in `UnresolvedUses`.

### `ForgeRanges`

`ForgeRanges.fs` is the shared range analysis used by bounds proofs:

- integer expressions are normalized to linear forms over independent variables
  and `table.Length` atoms (`i`, `i + 1`, `2 * i`, `table.Length - 1`, ...);
- comparisons are normalized to non-negative linear forms and combined only
  when their conjunction proves both `index >= 0` and
  `index < table.Length`;
- `tableBounds`, `tableUpperBounds`, `nonNegativeVariables` and `constantInt`
  expose the facts to the compiler;
- disjunctions, effectful expressions and unsupported arithmetic are ignored
  rather than approximated unsafely.

### `ForgeValues`

`ForgeValues.fs` symbolically executes the stack across the CFG:

- block-entry stack values are propagated along CFG edges; merge points receive
  stack PHIs and loop headers merge preheader/backedge stack values;
- constants, local reads, numeric operations, reinterpret casts, string
  equality, calls, memory operations and managed helpers receive stable
  `ValueId`s with their real stack effects;
- values record operand value ids and `Consumed` records consuming operations
  without a result;
- `analyzeWithSsa` links every `LocalRead` to a `ForgeSsa` definition/PHI via
  `SsaValue`;
- if a stack shape cannot be established consistently (for example an
  unsupported instruction sequence or mismatched merge heights), the analysis
  falls back to the conservative block-local model; unresolved operands and
  unsupported instructions remain visible in the metrics.

### `ForgeValueNumbering`

`ForgeValueNumbering.number` groups equivalent pure values across CFG blocks:
constants, SSA-linked local reads, numeric operations with already-numbered
operands, reinterpret casts (including source/target types), string equality
and stack PHIs. Calls, memory operations and unknown effectful values stay
unique because their effects are not modeled as pure. The result contains
`FirstValue` and the `Redundant` count.

`eliminationCandidates function values numbered` filters redundant values to
safe candidates:

- both values are pure computed stack values: `i32`/`f32` numeric operations,
  reinterprets, or string equality;
- the first block dominates the duplicate block;
- all operands are resolved;
- adjacent `LocalGet`/`Constant` operand instructions can be folded into the
  duplicate edit; for non-adjacent operands the root instruction is replaced
  with `drop` operations plus the scratch-local read.

### `ForgeGvn`

`ForgeGvn.eliminate function` applies value-numbering transforms:

- allocates a scratch local with the value's result type;
- inserts `LocalTee scratch` after the first dominating computation;
- replaces the duplicate operand/instruction sequence with `LocalGet scratch`,
  or replaces the root with `drop` plus `LocalGet scratch` when operands are not
  adjacent leaf instructions;
- updates the original structured instruction tree through `ListPath`
  (nested paths are edited from deepest to shallowest so parent insertions do
  not shift child paths);
- iterates while safe candidates remain, bounded by the selected budget (8 for
  `O2`, 16 for `O3`);
- returns the transformed function and applied-change count.

### Analysis metrics

`YenForge.analyzeFunction` / `analyzeFunctions` run the SSA chain and expose
value/definition/PHI counts, redundant value numbers, unresolved uses/operands
and unsupported instructions. `formatAnalysisTrace` renders a compact
per-function report.

## Current optimizer limits and follow-up work

- GVN is a budgeted conservative transform: effectful calls and memory
  operations remain unique, and very large functions are skipped by the SSA GVN
  phase.
- Stack SSA models reachable CFG stacks, including merge and loop-header PHIs;
  unusual stack shapes fall back to block-local analysis and remain visible in
  the unresolved/unsupported metrics.
- The SSA GVN phase is enabled in default `O3` (2048 instructions / 16 changes)
  and conservative `O2` (512 instructions / 8 changes).
- Inlining is context-aware: local and imported module functions (including
  loop/early-return bodies and recursion-aware SCC skipping) and package
  functions with primitive, context-independent bodies are eligible. Ownership
  mode and `@UncheckedArithmetic;` context must match before a call is inlined.
  Package functions with package-specific calls or types keep their existing
  paths, and there is no whole-program LTO or dead-code pass beyond reachability
  pruning.
- Range analysis is linear and conservative; disjunctions and non-affine
  arithmetic are not used to prove bounds. Range facts feed table/slice bounds
  proofs and allow proven loop increments to use raw arithmetic; general
  redundant-check elimination remains future work.

DAOP contracts and owned values are optimization barriers/effects: inlining,
release elimination and allocation checks must preserve them.

## Planned backend

Remaining directions are package-scoped LTO for functions with package-specific
calls or types, escape analysis beyond the current scalarization/stable-table
patterns, general range-based elimination of redundant checked arithmetic, and
effect-aware GVN/memory analysis. The SSA value graph can also replace more of
the structured CSE in the default pipeline.
