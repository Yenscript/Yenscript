# YenForge

YenForge is the optimizing pipeline of Yenscript. The current implementation is
the first IR-level backend; it is intentionally a staged migration toward a
typed SSA optimizer rather than a rewrite of the language frontend.

## Public entry points

`Yenscript.Core.YenForge` exposes:

- `OptimizationLevel`: `O0`, `O1`, `O2`, `O3`;
- `ForgeOptions`;
- `optimizeFunction`;
- `optimizeFunctionWithMetrics`;
- `formatTrace`.

The compiler currently runs `YenForge.defaultOptions` (`O2`).

## Current phases

| Phase | Purpose | Level |
| --- | --- | --- |
| `structured-cse` | value-numbering of repeated pure numeric operations on locals/constants, propagated through structured branches and loop bodies | O1/O2/O3 |
| `peephole` | local stack-machine simplifications | O1/O2/O3 |
| `dead-write-elimination` | remove unused local writes and tee results | O1/O2/O3 |

`O0` bypasses the optimizer. `O1` runs CSE and peephole. `O2` adds dead-write
elimination. `O3` currently shares the O2 phase set and is reserved for more
aggressive loop and code-size passes.

Every phase returns `OptimizationPhaseMetrics` with instruction counts before
and after it. `YenForge.formatTrace` renders the phase trace; the same data is
available structurally through `WasmOptimizer.OptimizationResult`.

## Planned SSA pipeline

The next backend phase is a separate typed SSA IR with basic blocks, PHI nodes,
dominance frontiers and def-use chains. On that representation YenForge will
run:

1. canonicalization and SSA construction;
2. dominator/loop/range/purity/escape analyses;
3. global user-value numbering and CSE;
4. inlining and inter-module LTO using a call graph and SCC analysis;
5. loop optimizations and bounds-check elimination;
6. ownership-aware release/retain cleanup;
7. late code-size passes and granular helper outlining.

DAOP contracts and owned values are explicit optimization barriers/effects:
inlining, release elimination and allocation checks must preserve them.

## First SSA-foundation step: `ForgeCfg`

`ForgeCfg.fs` now builds a control-flow graph from the structured Wasm IR:

- structured `IfBlock`/`IfValue` instructions become decision blocks and a
  merge block;
- `WhileBlock` and `ForBlock` become loop headers, body/step blocks, and exit
  blocks;
- function returns terminate their block;
- every block records its successors, and `reachableBlocks` plus
  `computeDominators` provide the first CFG analyses.

This stage intentionally keeps stack values in the existing Wasm instructions;
PHI construction and value numbering will be added on top of these blocks.

## Second SSA-foundation step: `ForgeUseDef`

`ForgeUseDef.fs` adds a reaching-definition dataflow over `ForgeCfg`:

- parameters receive implicit definition ids at function entry;
- every `LocalSet`/`LocalTee` gets a definition id tied to its block and
  instruction position;
- block entry/exit definition maps are solved by fixed-point iteration over
  the CFG;
- every `LocalGet` records the set of local definitions that may reach it;
- `usesForLocal` and `definitionsForLocal` expose the resulting chains.

This is still a local-variable use-def layer rather than full SSA: value ids for
stack results and PHI nodes for merge blocks are the next step.

## Third SSA-foundation step: `ForgeSsa`

`ForgeSsa.fs` builds a minimal local-variable SSA on top of the use-def result:

- parameters and local writes become `Definition`s with `ValueId`;
- merge blocks where each predecessor reaches a local with exactly one
  definition receive a `Phi` definition with incoming `(predecessor, value)`
  pairs;
- matching `LocalGet` uses are rewritten to the PHI value;
- unresolved uses (for example ambiguous loop back-edges) are counted and kept
  with their original reaching-definition sets for the next SSA iteration.

This is intentionally an incremental SSA layer: stack values are not yet
numbered as SSA values, and loop PHI resolution/nested SSA values remain future
work.

## Fourth SSA-foundation step: `ForgeValues`

`ForgeValues.fs` symbolically executes the operand stack inside each CFG block
and builds the first explicit value graph:

- `Constant`, `LocalGet`, `Numeric`, `Reinterpret`, calls and comparisons get
  stable `ValueId`s;
- every value records its operand value ids (`Operands`);
- consuming operations without a result (local writes, stores, drops) are
  recorded in `Consumed`;
- missing cross-block stack operands are counted as `UnresolvedOperands`, and
  unsupported instructions as `UnsupportedInstructions`.

The graph currently resolves values within a single CFG block; merging stack
values across branches/loops and replacing CSE with value numbering are the
next steps.

`ForgeValues.analyzeWithSsa function ssa` additionally attaches
`SsaValue: int option` to every `LocalRead`, linking it to the matching
`ForgeSsa` definition or PHI value for its block/instruction position.

## Value numbering: `ForgeValueNumbering`

`ForgeValueNumbering.number values` groups equivalent pure values from the
explicit graph across CFG blocks:

- constants;
- SSA-linked local reads (`SsaKey`);
- numeric operations with already-numbered operands;
- reinterpret casts;
- calls, memory operations and unknown values stay unique because their
  effects are not modeled as pure.

The result contains a value number per `ValueId`, `FirstValue` for a redundant
value, and the `Redundant` count. This is the value-numbering foundation that
can replace the current structured CSE with SSA-based elimination.

`YenForge.analyzeFunction` / `analyzeFunctions` now expose the SSA pipeline
metrics through the public optimizer entry point: value/definition/PHI counts,
redundant value numbers, unresolved uses/operands and unsupported instructions.
`formatAnalysisTrace` renders a compact per-function report; actual value-number
based instruction elimination is the next pipeline phase.

## Elimination candidates

`ForgeValueNumbering.eliminationCandidates function values numbered` filters
redundant values to those that are safe to consider for the first real GVN
transformation:

- both values are `i32` numeric operations;
- the first value's block dominates the duplicate's block;
- the duplicate's operands are immediately preceding simple `LocalGet` /
  `Constant` instructions with matching value ids.

The result carries the first/duplicate value ids, duplicate block/instruction
position and operand count, ready for scratch-local materialization.

## First real GVN transformation: `ForgeGvn`

`ForgeGvn.eliminate function` applies conservative value-number candidates:

- allocates a fresh scratch `i32` local;
- inserts `LocalTee scratch` after the first dominating computation;
- replaces the duplicate operand/instruction sequence with `LocalGet scratch`;
- works through the block's original structured instruction-list path, so
  nested `if` branches remain structured in the resulting Wasm IR;
- iterates while safe candidates remain (bounded to 64 transformations).

The function returns the transformed `WasmFunction` and the number of applied
changes. `YenForge` now exposes it as the `ssa-value-numbering` phase at `O3`;
`O2` remains the conservative default so the new transform can be validated
separately against the execution suite.
