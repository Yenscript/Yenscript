# Yenscript feature-abstraction benchmarks

Median of process-internal `monotonicMillis` measurements. Instruction/call/allocation counts cover the generated user functions, not the runtime builtins.

| Variant | ms | WAT bytes | Wasm instructions | calls | allocations | memory pages |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| pipeline_direct | 7.000 | 50209 | 70 | 13 | 0 | 1 |
| pipeline_operator | 7.000 | 50209 | 70 | 13 | 0 | 1 |
| pipeline_direct_checked | 6.000 | 52420 | 141 | 13 | 0 | 1 |
| pipeline_operator_checked | 7.000 | 52420 | 141 | 13 | 0 | 1 |
| lambda_named | 7.000 | 50064 | 63 | 13 | 0 | 1 |
| lambda_inline | 6.000 | 50064 | 63 | 13 | 0 | 1 |
| map_manual | 3.000 | 53991 | 257 | 37 | 2 | 1 |
| map_operator | 1.000 | 53653 | 248 | 36 | 2 | 1 |
| filter_manual | 2.000 | 54081 | 263 | 37 | 2 | 1 |
| filter_operator | 1.000 | 53852 | 260 | 36 | 2 | 1 |
| slice_direct | 2.000 | 52472 | 186 | 28 | 1 | 1 |
| slice_view | 2.000 | 53383 | 237 | 35 | 1 | 1 |
| slice_param_direct | 2.000 | 53216 | 218 | 37 | 1 | 1 |
| slice_param_view | 2.000 | 55799 | 217 | 35 | 1 | 1 |
| labeled_flag | 56.000 | 51125 | 123 | 14 | 0 | 1 |
| labeled_break | 10.000 | 50956 | 114 | 14 | 0 | 1 |
| switch_full | 7.000 | 50633 | 99 | 13 | 0 | 1 |
| switch_shorthand | 7.000 | 50633 | 99 | 13 | 0 | 1 |
| introspection_literal | 7.000 | 49960 | 58 | 13 | 0 | 1 |
| introspection_intrinsic | 6.000 | 49960 | 58 | 13 | 0 | 1 |
| selection_manual | 2.000 | 54550 | 294 | 43 | 3 | 1 |
| selection_operator | 1.000 | 54101 | 272 | 40 | 3 | 1 |
