# Yenscript DAOP benchmarks

Median of process-internal `monotonicMillis` measurements. Instruction/call/allocation counts cover generated user functions, not runtime builtins.

| Variant | ms | WAT bytes | Wasm instructions | calls | allocations | memory pages |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| read_direct | 1.000 | 103161 | 224 | 37 | 1 | 1 |
| read_before | 1.000 | 103308 | 229 | 38 | 1 | 1 |
| read_around | 1.000 | 103387 | 236 | 37 | 1 | 1 |
| read_before_around | 1.000 | 103530 | 241 | 38 | 1 | 1 |
| read_conditional_off | 1.000 | 103166 | 224 | 37 | 1 | 1 |
| read_runtime_condition | 1.000 | 103689 | 256 | 39 | 1 | 1 |
| append_direct | 0.000 | 101105 | 119 | 26 | 1 | 1 |
| append_before | 0.000 | 101251 | 124 | 27 | 1 | 1 |
| write_direct | 0.000 | 103145 | 222 | 34 | 1 | 1 |
| write_before | 1.000 | 103292 | 227 | 35 | 1 | 1 |
| iterate_direct | 1.000 | 103514 | 235 | 41 | 1 | 1 |
| iterate_before | 1.000 | 103661 | 240 | 42 | 1 | 1 |
| filter_direct | 0.000 | 104638 | 301 | 48 | 3 | 1 |
| filter_around | 1.000 | 105423 | 342 | 55 | 3 | 1 |
| aspect_unused | 1.000 | 103165 | 224 | 37 | 1 | 1 |
