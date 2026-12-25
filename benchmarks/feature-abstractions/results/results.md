# Yenscript feature-abstraction benchmarks

Median of process-internal `monotonicMillis` measurements. Instruction/call/allocation counts cover the generated user functions, not the runtime builtins.

| Variant | ms | WAT bytes | Wasm instructions | calls | allocations | memory pages |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| pipeline_direct | 9.000 | 100118 | 70 | 13 | 0 | 1 |
| pipeline_operator | 10.000 | 100118 | 70 | 13 | 0 | 1 |
| pipeline_direct_checked | 10.000 | 102329 | 141 | 13 | 0 | 1 |
| pipeline_operator_checked | 10.000 | 102329 | 141 | 13 | 0 | 1 |
| lambda_named | 9.000 | 99973 | 63 | 13 | 0 | 1 |
| lambda_inline | 8.000 | 99973 | 63 | 13 | 0 | 1 |
| map_manual | 4.000 | 103991 | 264 | 37 | 2 | 1 |
| map_operator | 1.000 | 103562 | 248 | 36 | 2 | 1 |
| filter_manual | 3.000 | 104081 | 270 | 37 | 2 | 1 |
| filter_operator | 1.000 | 103761 | 260 | 36 | 2 | 1 |
| slice_direct | 2.000 | 102381 | 186 | 28 | 1 | 1 |
| slice_view | 2.000 | 103292 | 237 | 35 | 1 | 1 |
| slice_param_direct | 3.000 | 103277 | 230 | 37 | 1 | 1 |
| slice_param_view | 2.000 | 105384 | 337 | 53 | 2 | 1 |
| labeled_flag | 78.000 | 101034 | 123 | 14 | 0 | 1 |
| labeled_break | 16.000 | 100865 | 114 | 14 | 0 | 1 |
| switch_full | 9.000 | 100542 | 99 | 13 | 0 | 1 |
| switch_shorthand | 8.000 | 100542 | 99 | 13 | 0 | 1 |
| introspection_literal | 9.000 | 99869 | 58 | 13 | 0 | 1 |
| introspection_intrinsic | 9.000 | 99869 | 58 | 13 | 0 | 1 |
| selection_manual | 2.000 | 104459 | 294 | 43 | 3 | 1 |
| selection_operator | 1.000 | 104010 | 272 | 40 | 3 | 1 |
