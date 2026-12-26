# Yenscript DAOP benchmarks

Run:

```powershell
python benchmarks\daop\run.py --runs 3
```

The benchmark compares table functions without a DAOP binding with the same
functions after weaving a contract. `tick()` is a tiny ordinary function called
by the advice. The current optimizer may inline it, so small advice cases can
have identical instruction/call counts to their direct counterpart while still
exercising the woven advice path.

| Variant | Comparison |
| --- | --- |
| `read_direct` / `read_before` | before `table.Read` calling `tick()` |
| `read_direct` / `read_around` | around `table.Read` with `proceed()` |
| `read_direct` / `read_before_around` | both before and around advice |
| `read_direct` / `read_conditional_off` | `!? DebugMode` with `DebugMode = false` |
| `read_direct` / `read_runtime_condition` | `!? (values.Length > 0)` evaluated at each Read |
| `append_direct` / `append_before` | before `table.Append` |
| `write_direct` / `write_before` | before `table.Write` |
| `iterate_direct` / `iterate_before` | before `table.Iterate` |
| `filter_direct` / `filter_around` | around `table.Filter` selection |

`results/results.md` is the generated machine-readable table. Instruction, call
and allocation counts cover generated user functions, not runtime builtins.
Measurements use the compiler's process-internal `monotonicMillis` clock; its
1 ms resolution is why tiny variants often show the same time.

The compile-time-false variant has the same instruction, call and allocation
counts as the direct program. Its WAT byte count can differ by a few bytes only
because each generated file embeds its own source file name. A declared aspect
that is never bound is rejected by `E230` instead of being benchmarked.
