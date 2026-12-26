# Feature-abstraction benchmarks

`run.py` generates procedural baselines and matching programs using the new
operators, compiles them with the Yenscript compiler, counts the generated WAT,
and executes each program through Yenrun.

Run from the repository root:

```sh
python benchmarks/feature-abstractions/run.py \
  --compiler src/Yenscript.Cli/bin/Release/net9.0/yenscriptc.dll \
  --yenrun ../Yenrun/src/Yenrun.Cli/bin/Release/net10.0/yenrun.dll \
  --runs 3
```

The generated files are [results/results.md](results/results.md) and
[results/results.json](results/results.json). Counts are taken only from user
functions (`$f...`), not from the embedded runtime builtins. Memory is the static
linear-memory declaration (all variants use one 64 KiB page); it is not a peak-RSS
measurement. Runtime is process-internal `monotonicMillis`, so values at 1–7 ms are
dominated by the 1 ms clock and scheduler noise. The checked/unchecked variants
compare the compiler's optional arithmetic-check removal; the other rows use the
benchmark suite's normal `@UncheckedArithmetic` setting.

## What the numbers show

- **Pipeline:** direct nested calls and `|>` generate identical WAT size,
  instruction count, call count, and allocation count (70 instructions, 13 calls,
  0 allocations). Measured time is within the 1 ms clock noise. This is
  instruction-level evidence that the pipeline desugars to the same call tree.
- **Lambdas:** named helpers and inline lambdas both compile to 63 user
  instructions and 13 calls after the conservative named-function inline pass;
  no function object or allocation is generated.
- **`map` / `filter`:** result tables are resized once to their known output capacity
  instead of growing on every match. The operator forms now use fewer calls
  (map 36 vs 37; filter 36 vs 37) and fewer instructions for map (248 vs 257) and
  filter (260 vs 263), still with the same two allocations and no closure. The
  larger 256-element workload measures 1 ms vs 4 ms for map and 1 ms vs 2 ms for
  filter at the clock floor.
- **Intrinsics:** after constant folding, `#sizeof`/`#fieldCount` programs are
  byte-for-byte equal in WAT instruction count (58) and allocation count to the
  equivalent hand-written literal constants.
- **Switch shorthand:** both spellings generate identical WAT metrics (99
  instructions, 13 calls, 0 allocations) and the same checksum.
- **Labeled break:** the labeled nested-loop search is about 5× faster than the
  flag-polling baseline (14 ms vs 64 ms median) and uses 9 fewer instructions,
  because it exits both loops directly rather than scanning the remaining grid.
- **Table selection:** `[|> hp > 0]` uses 272 instructions vs 294 for the manual
  index loop and 40 vs 43 calls; measured time is 1 ms vs 2 ms at the clock floor.
- **Slices:** non-escaping local slices are scalarized into Wasm locals;
  descriptor values use `$slice_create_auto` / `$slice_create_manual` and
  primitive-element slices release through `$slice_release`. Bounds and
  generation checks are merged/elided when the proven loop-index range allows
  it. Current static counts are: `slice_direct` 186 instructions, `slice_view`
  237; parameterized `slice_param_direct` 218 and `slice_param_view` 217 (35
  calls vs 37). The parameter-view variant now matches/beats the direct static
  count because descriptor work is outlined into optional runtime helpers; the
  actual runtime allocation and helper-call cost remains, and WAT includes the
  helpers only when slices need them.
- **Checked vs unchecked pipeline:** checked arithmetic adds 71 instructions to
  both the direct and operator variants (141 vs 70); within each pair the operator
  and procedural forms remain identical. Timer noise hides the runtime difference
  in this particularly arithmetic-light loop.
