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
- **`map` / `filter`:** the built-in looping forms generate fewer user instructions
  than the handwritten equivalents (map 253 vs 264; filter 259 vs 270), have the
  same two allocations (source/result table lifecycle), and generate no closure.
  Runtime is equal at the clock's resolution.
- **Intrinsics:** after constant folding, `#sizeof`/`#fieldCount` programs are
  byte-for-byte equal in WAT instruction count (58) and allocation count to the
  equivalent hand-written literal constants.
- **Switch shorthand:** both spellings generate identical WAT metrics (99
  instructions, 13 calls, 0 allocations) and the same checksum.
- **Labeled break:** the labeled nested-loop search is about 5× faster than the
  flag-polling baseline (10 ms vs 53 ms median) and uses 9 fewer instructions,
  because it exits both loops directly rather than scanning the remaining grid.
- **Table selection:** `[|> hp > 0]` uses 271 instructions vs 294 for the manual
  index loop and 42 vs 43 calls; its runtime is at the same clock-noise floor.
- **Slices:** a `slice<T>` adds a managed descriptor and per-access safety checks
  (bounds, source length, and generation). The scalar-slice loop therefore uses
  309 instructions vs 186 for direct `table:Get` and is slower on this tiny
  workload (4 ms vs 1 ms). This is an intentional safety/lifetime cost, not a
  claimed zero-cost result. Record slices can use `slice:GetView` for a borrowed
  data view without copying the elements.
- **Checked vs unchecked pipeline:** checked arithmetic adds 71 instructions to
  both the direct and operator variants (143 vs 72); within each pair the operator
  and procedural forms remain identical. Timer noise hides the runtime difference
  in this particularly arithmetic-light loop.
