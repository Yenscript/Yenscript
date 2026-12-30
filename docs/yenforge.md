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

`ForgeSsa.fs` builds a minimal local-variable SSA:

- parameters and local writes become `Definition`s;
- merge blocks with a single definition per predecessor receive a `Phi` with
  incoming `(predecessor, valueId)` pairs;
- matching `LocalGet` uses are rewritten to the PHI value;
- unresolved ambiguous uses (for example loop back-edges) are counted in
  `UnresolvedUses`.

This is a local-variable SSA layer, not yet full stack-value SSA.

### `ForgeValues`

`ForgeValues.fs` symbolically executes the stack inside each CFG block:

- constants, local reads, numeric operations, reinterpret casts, calls and
  comparisons receive stable `ValueId`s;
- values record operand value ids and `Consumed` records consuming operations
  without a result;
- `analyzeWithSsa` links every `LocalRead` to a `ForgeSsa` definition/PHI via
  `SsaValue`;
- missing cross-block stack operands are counted in `UnresolvedOperands`;
  unsupported instructions are counted in `UnsupportedInstructions`.

### `ForgeValueNumbering`

`ForgeValueNumbering.number` groups equivalent pure values across CFG blocks:
constants, SSA-linked local reads, numeric operations with already-numbered
operands and reinterpret casts. Calls, memory operations and unknown values
stay unique because their effects are not modeled as pure. The result contains
`FirstValue` and the `Redundant` count.

`eliminationCandidates function values numbered` filters redundant values to
safe candidates:

- both values are `i32` numeric operations;
- the first block dominates the duplicate block;
- operand instructions are immediately preceding simple `LocalGet` / `Constant`
  instructions with matching value ids;
- candidates are limited to one or two operands.

### `ForgeGvn`

`ForgeGvn.eliminate function` is the first real value-numbering transform:

- allocates a fresh `i32` scratch local;
- inserts `LocalTee scratch` after the first dominating computation;
- replaces the duplicate operand/instruction sequence with `LocalGet scratch`;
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

- CSE/GVN covers `i32` and `f32` numeric operations, including duplicates in the
  same block, and is not yet global SSA GVN
  over all values.
- Stack values are resolved inside a single CFG block; cross-block stack values
  and loop PHIs are not fully modeled.
- The SSA GVN phase is enabled in default `O3` (2048 instructions / 16 changes)
  and conservative `O2` (512 instructions / 8 changes); larger functions are
  skipped by this first budget-based GVN.
- Full inter-module LTO with loops/recursion is not present; the compiler has
  conservative function inlining and reachability pruning.
- Range-based bounds-check elision covers the recognized
  `for (var i = 0; i < length; i += 1)` pattern, not arbitrary range analysis.

DAOP contracts and owned values are optimization barriers/effects: inlining,
release elimination and allocation checks must preserve them.

## Planned backend

The next stages are full stack-value SSA with cross-block PHI construction,
value-numbering-based replacement of structured CSE in the default pipeline,
loop/range/escape analyses, and broader inter-module LTO.
