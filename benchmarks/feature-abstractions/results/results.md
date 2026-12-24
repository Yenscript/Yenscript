# Yenscript feature-abstraction benchmarks

Median of process-internal `monotonicMillis` measurements. Instruction/call/allocation counts cover the generated user functions, not the runtime builtins.

| Variant | ms | WAT bytes | Wasm instructions | calls | allocations | memory pages |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| pipeline_direct | 7.000 | 100409 | 72 | 15 | 0 | 1 |
| pipeline_operator | 7.000 | 100409 | 72 | 15 | 0 | 1 |
| pipeline_direct_checked | 7.000 | 102697 | 143 | 15 | 0 | 1 |
| pipeline_operator_checked | 7.000 | 102697 | 143 | 15 | 0 | 1 |
| lambda_named | 7.000 | 100250 | 66 | 14 | 0 | 1 |
| lambda_inline | 7.000 | 100152 | 63 | 13 | 0 | 1 |
| map_manual | 3.000 | 104170 | 264 | 37 | 2 | 1 |
| map_operator | 1.000 | 103744 | 248 | 36 | 2 | 1 |
| filter_manual | 2.000 | 104260 | 270 | 37 | 2 | 1 |
| filter_operator | 1.000 | 103943 | 260 | 36 | 2 | 1 |
| slice_direct | 2.000 | 102560 | 186 | 28 | 1 | 1 |
| slice_view | 2.000 | 103471 | 237 | 35 | 1 | 1 |
| slice_param_direct | 2.000 | 103456 | 230 | 37 | 1 | 1 |
| slice_param_view | 1.000 | 105563 | 337 | 53 | 2 | 1 |
| labeled_flag | 77.000 | 101213 | 123 | 14 | 0 | 1 |
| labeled_break | 13.000 | 101044 | 114 | 14 | 0 | 1 |
| switch_full | 7.000 | 100721 | 99 | 13 | 0 | 1 |
| switch_shorthand | 8.000 | 100721 | 99 | 13 | 0 | 1 |
| introspection_literal | 7.000 | 100048 | 58 | 13 | 0 | 1 |
| introspection_intrinsic | 7.000 | 100048 | 58 | 13 | 0 | 1 |
| selection_manual | 2.000 | 104638 | 294 | 43 | 3 | 1 |
| selection_operator | 0.000 | 104192 | 272 | 40 | 3 | 1 |
