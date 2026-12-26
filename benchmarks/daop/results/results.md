# Yenscript DAOP benchmarks

Median of process-internal `monotonicMillis` measurements. Instruction/call/allocation counts cover generated user functions, not runtime builtins.

| Variant | ms | WAT bytes | Wasm instructions | calls | allocations | memory pages |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| read_direct | 1.000 | 103009 | 212 | 37 | 1 | 1 |
| read_before | 1.000 | 103033 | 212 | 37 | 1 | 1 |
| read_around | 1.000 | 103092 | 215 | 37 | 1 | 1 |
| read_before_around | 1.000 | 103112 | 215 | 37 | 1 | 1 |
| read_conditional_off | 1.000 | 103014 | 212 | 37 | 1 | 1 |
| read_runtime_condition | 1.000 | 103262 | 227 | 38 | 1 | 1 |
| append_direct | 0.000 | 101105 | 119 | 26 | 1 | 1 |
| append_before | 1.000 | 101128 | 119 | 26 | 1 | 1 |
| write_direct | 1.000 | 103145 | 222 | 34 | 1 | 1 |
| write_before | 1.000 | 103169 | 222 | 34 | 1 | 1 |
| iterate_direct | 1.000 | 103423 | 228 | 41 | 1 | 1 |
| iterate_before | 1.000 | 103447 | 228 | 41 | 1 | 1 |
| filter_direct | 0.000 | 104638 | 301 | 48 | 3 | 1 |
| filter_around | 0.000 | 105423 | 342 | 55 | 3 | 1 |
