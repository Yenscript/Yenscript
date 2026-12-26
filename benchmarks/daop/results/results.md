# Yenscript DAOP benchmarks

Median of process-internal `monotonicMillis` measurements. Instruction/call/allocation counts cover generated user functions, not runtime builtins.

| Variant | ms | WAT bytes | Wasm instructions | calls | allocations | memory pages |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| read_direct | 1.000 | 53100 | 212 | 37 | 1 | 1 |
| read_before | 1.000 | 53124 | 212 | 37 | 1 | 1 |
| read_around | 1.000 | 53183 | 215 | 37 | 1 | 1 |
| read_before_around | 1.000 | 53203 | 215 | 37 | 1 | 1 |
| read_conditional_off | 1.000 | 53105 | 212 | 37 | 1 | 1 |
| read_runtime_condition | 1.000 | 53353 | 227 | 38 | 1 | 1 |
| append_direct | 0.000 | 51196 | 119 | 26 | 1 | 1 |
| append_before | 0.000 | 51219 | 119 | 26 | 1 | 1 |
| write_direct | 1.000 | 53236 | 222 | 34 | 1 | 1 |
| write_before | 1.000 | 53260 | 222 | 34 | 1 | 1 |
| iterate_direct | 1.000 | 53514 | 228 | 41 | 1 | 1 |
| iterate_before | 1.000 | 53538 | 228 | 41 | 1 | 1 |
| filter_direct | 1.000 | 54729 | 301 | 48 | 3 | 1 |
| filter_around | 1.000 | 55514 | 342 | 55 | 3 | 1 |
