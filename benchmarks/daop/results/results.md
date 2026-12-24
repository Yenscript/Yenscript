# Yenscript DAOP benchmarks

Median of process-internal `monotonicMillis` measurements. Instruction/call/allocation counts cover generated user functions, not runtime builtins.

| Variant | ms | WAT bytes | Wasm instructions | calls | allocations | memory pages |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| read_direct | 1.000 | 104709 | 224 | 37 | 1 | 1 |
| read_before | 1.000 | 104856 | 229 | 38 | 1 | 1 |
| read_around | 1.000 | 104792 | 227 | 37 | 1 | 1 |
| read_before_around | 1.000 | 104935 | 232 | 38 | 1 | 1 |
| read_conditional_off | 1.000 | 104714 | 224 | 37 | 1 | 1 |
| read_runtime_condition | 1.000 | 105237 | 256 | 39 | 1 | 1 |
| append_direct | 0.000 | 102653 | 119 | 26 | 1 | 1 |
| append_before | 0.000 | 102799 | 124 | 27 | 1 | 1 |
| write_direct | 0.000 | 104693 | 222 | 34 | 1 | 1 |
| write_before | 0.000 | 104840 | 227 | 35 | 1 | 1 |
| iterate_direct | 1.000 | 105062 | 235 | 41 | 1 | 1 |
| iterate_before | 1.000 | 105209 | 240 | 42 | 1 | 1 |
| filter_direct | 1.000 | 106186 | 301 | 48 | 3 | 1 |
| filter_around | 1.000 | 106971 | 342 | 55 | 3 | 1 |
