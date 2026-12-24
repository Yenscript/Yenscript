# Yenscript feature-abstraction benchmarks

Median of process-internal `monotonicMillis` measurements. Instruction/call/allocation counts cover the generated user functions, not the runtime builtins.

| Variant | ms | WAT bytes | Wasm instructions | calls | allocations | memory pages |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| pipeline_direct | 6.000 | 99998 | 72 | 15 | 0 | 1 |
| pipeline_operator | 7.000 | 99998 | 72 | 15 | 0 | 1 |
| pipeline_direct_checked | 7.000 | 102286 | 143 | 15 | 0 | 1 |
| pipeline_operator_checked | 7.000 | 102286 | 143 | 15 | 0 | 1 |
| lambda_named | 6.000 | 99839 | 66 | 14 | 0 | 1 |
| lambda_inline | 6.000 | 99741 | 63 | 13 | 0 | 1 |
| map_manual | 3.000 | 103759 | 264 | 37 | 2 | 1 |
| map_operator | 3.000 | 103429 | 253 | 38 | 2 | 1 |
| filter_manual | 2.000 | 103849 | 270 | 37 | 2 | 1 |
| filter_operator | 2.000 | 103515 | 259 | 38 | 2 | 1 |
| slice_direct | 1.000 | 102149 | 186 | 28 | 1 | 1 |
| slice_view | 4.000 | 104331 | 309 | 46 | 2 | 1 |
| labeled_flag | 53.000 | 100802 | 123 | 14 | 0 | 1 |
| labeled_break | 10.000 | 100633 | 114 | 14 | 0 | 1 |
| switch_full | 7.000 | 100310 | 99 | 13 | 0 | 1 |
| switch_shorthand | 7.000 | 100310 | 99 | 13 | 0 | 1 |
| introspection_literal | 7.000 | 99637 | 58 | 13 | 0 | 1 |
| introspection_intrinsic | 7.000 | 99637 | 58 | 13 | 0 | 1 |
| selection_manual | 2.000 | 104227 | 294 | 43 | 3 | 1 |
| selection_operator | 2.000 | 103764 | 271 | 42 | 3 | 1 |
