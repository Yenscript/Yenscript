# Yenscript benchmarks

Wall-clock end-to-end runtime, median of 3 runs after one warm-up. Each run includes process start and Wasm module load/instantiation.

| Benchmark | Checksum | Yenscript | C# | C# / Yenscript |
| --- | ---: | ---: | ---: | ---: |
| arith | 745000007 | 0.2305s | 0.0784s | 0.34x |
| fib | 63245986 | 0.5599s | 0.3096s | 0.55x |
| sort | 498314096 | 0.1662s | 0.0428s | 0.26x |
| map_int | 999046507 | 0.2224s | 0.0436s | 0.20x |
| map_string | 999899867 | 0.2019s | 0.1101s | 0.55x |
| set_int | 142858 | 0.3185s | 0.0567s | 0.18x |
| string_builder | 126097000 | 0.1551s | 0.0781s | 0.50x |
| allocations | 9780000 | 0.2085s | 0.0539s | 0.26x |

Lower is better. C#/Yenscript below 1 means C# was faster on this run.

Environment:

- Platform: `Windows-10-10.0.19045-SP0`
- Processor: `Intel64 Family 6 Model 154 Stepping 3, GenuineIntel`
- Yenscript compiler SHA-256: `b74dac71ca3d910fecf5ec08d7ba4104709e11145c4b1b218ff027b27d7b6f4a`
- .NET: `10.0.402`
