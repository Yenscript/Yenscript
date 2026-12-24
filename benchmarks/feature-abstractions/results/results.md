# Yenscript feature-abstraction benchmarks

Median of process-internal `monotonicMillis` measurements. Instruction/call/allocation counts cover the generated user functions, not the runtime builtins.

| Variant | ms | WAT bytes | Wasm instructions | calls | allocations | memory pages |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| pipeline_direct | 7.000 | 100230 | 72 | 15 | 0 | 1 |
| pipeline_operator | 7.000 | 100230 | 72 | 15 | 0 | 1 |
| pipeline_direct_checked | 7.000 | 102518 | 143 | 15 | 0 | 1 |
| pipeline_operator_checked | 7.000 | 102518 | 143 | 15 | 0 | 1 |
| lambda_named | 7.000 | 100071 | 66 | 14 | 0 | 1 |
| lambda_inline | 6.000 | 99973 | 63 | 13 | 0 | 1 |
| map_manual | 3.000 | 103991 | 264 | 37 | 2 | 1 |
| map_operator | 1.000 | 103591 | 252 | 36 | 2 | 1 |
| filter_manual | 2.000 | 104081 | 270 | 37 | 2 | 1 |
| filter_operator | 1.000 | 103846 | 267 | 36 | 2 | 1 |
| slice_direct | 2.000 | 102381 | 186 | 28 | 1 | 1 |
| slice_view | 2.000 | 103376 | 242 | 35 | 1 | 1 |
| slice_param_direct | 2.000 | 103277 | 230 | 37 | 1 | 1 |
| slice_param_view | 1.000 | 105384 | 337 | 53 | 2 | 1 |
| labeled_flag | 52.000 | 101034 | 123 | 14 | 0 | 1 |
| labeled_break | 11.000 | 100865 | 114 | 14 | 0 | 1 |
| switch_full | 7.000 | 100542 | 99 | 13 | 0 | 1 |
| switch_shorthand | 7.000 | 100542 | 99 | 13 | 0 | 1 |
| introspection_literal | 6.000 | 99869 | 58 | 13 | 0 | 1 |
| introspection_intrinsic | 6.000 | 99869 | 58 | 13 | 0 | 1 |
| selection_manual | 2.000 | 104459 | 294 | 43 | 3 | 1 |
| selection_operator | 0.000 | 104095 | 279 | 40 | 3 | 1 |
