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
  instruction count, call count, and allocation count (72 instructions, 15 calls,
  0 allocations). Measured time is within the 1 ms clock noise. This is
  instruction-level evidence that the pipeline desugars to the same call tree.
- **Lambdas:** the inline lambda removes one user call and three Wasm instructions
  (63 vs 66 instructions, 13 vs 14 calls) versus a named helper with the same
  body; no function object or allocation is generated.
- **`map` / `filter`:** result tables are resized once to their known output capacity
  instead of growing on every match. The operator forms now use fewer calls
  (map 36 vs 37; filter 36 vs 37) and fewer instructions for map (248 vs 264) and
  filter (260 vs 270), still with the same two allocations and no closure. The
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
- **Slices:** the common non-escaping local slice is scalarized into Wasm locals
  (source, resolved data pointer, length, generation); no descriptor object is
  allocated. Bounds and generation checks are merged into one unsigned-compare
  branch, and scalar reads use null-check-free loads. This cuts the slice loop
  from 309 to 237 user instructions, 46 to 35 calls and 2 to 1 allocations.
  Its runtime is now 2 ms vs 2 ms for direct `table:Get` (both at the clock floor);
  the scalar path still contains more safety logic than an unchecked direct read.
  The descriptor path for parameters/escaping values also stores a resolved data
  pointer and avoids repeated source-length checks: the source generation is
  bumped on any length change or reallocation, so stale slices trap. Record slices
  can use `slice:GetView` for a borrowed data view without copying elements.
  Slice-typed function parameters cache the descriptor fields in locals once at
  function entry, so the loop no longer re-reads the descriptor on every access.
  On the parameterized descriptor benchmark that path uses 337 instructions vs
  230, 53 calls vs 37 and 2 allocations vs 1; measured runtime is 2 ms vs 2 ms
  median. It has the same time on this workload, but is still not
  instruction-for-instruction zero-cost.
- **Checked vs unchecked pipeline:** checked arithmetic adds 71 instructions to
  both the direct and operator variants (143 vs 72); within each pair the operator
  and procedural forms remain identical. Timer noise hides the runtime difference
  in this particularly arithmetic-light loop.
