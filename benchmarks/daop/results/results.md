# Yenscript DAOP benchmarks

Median of process-internal `monotonicMillis` measurements. Instruction/call/allocation counts cover generated user functions, not runtime builtins.

| Variant | ms | WAT bytes | Wasm instructions | calls | allocations | memory pages |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| read_direct | 1.000 | 103161 | 224 | 37 | 1 | 1 |
| read_before | 1.000 | 103185 | 224 | 37 | 1 | 1 |
| read_around | 2.000 | 103244 | 227 | 37 | 1 | 1 |
| read_before_around | 1.000 | 103264 | 227 | 37 | 1 | 1 |
| read_conditional_off | 1.000 | 103166 | 224 | 37 | 1 | 1 |
| read_runtime_condition | 1.000 | 103566 | 251 | 38 | 1 | 1 |
| append_direct | 0.000 | 101105 | 119 | 26 | 1 | 1 |
| append_before | 0.000 | 101128 | 119 | 26 | 1 | 1 |
| write_direct | 1.000 | 103145 | 222 | 34 | 1 | 1 |
| write_before | 0.000 | 103169 | 222 | 34 | 1 | 1 |
| iterate_direct | 1.000 | 103514 | 235 | 41 | 1 | 1 |
| iterate_before | 1.000 | 103538 | 235 | 41 | 1 | 1 |
| filter_direct | 1.000 | 104638 | 301 | 48 | 3 | 1 |
| filter_around | 1.000 | 105423 | 342 | 55 | 3 | 1 |
