# Yenscript benchmarks

Wall-clock end-to-end runtime, median of 3 runs after one warm-up. Each run includes process start and Wasm module load/instantiation.

| Benchmark | Checksum | Yenscript | C# | C# / Yenscript |
| --- | ---: | ---: | ---: | ---: |
| arith | 745000007 | 0.2037s | 0.0776s | 0.38x |
| fib | 63245986 | 0.5074s | 0.2944s | 0.58x |
| sort | 498314096 | 0.1411s | 0.0391s | 0.28x |
| map_int | 999046507 | 0.1630s | 0.0404s | 0.25x |
| map_string | 999899867 | 0.1659s | 0.0920s | 0.55x |
| set_int | 142858 | 0.2078s | 0.0540s | 0.26x |
| string_builder | 126097000 | 0.1855s | 0.0755s | 0.41x |
| allocations | 9780000 | 0.1769s | 0.0515s | 0.29x |

Lower is better. C#/Yenscript below 1 means C# was faster on this run.

Environment:

- Platform: `Windows-10-10.0.19045-SP0`
- Processor: `Intel64 Family 6 Model 154 Stepping 3, GenuineIntel`
- Yenscript compiler SHA-256: `b9a1edefc9fc38d2f1bc6453bac83de40231f0f8d93e5cfa6707e26cf388b042`
- .NET: `10.0.402`
