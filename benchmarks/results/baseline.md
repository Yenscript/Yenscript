# Yenscript benchmarks

Wall-clock end-to-end runtime, median of 3 runs after one warm-up. Each run includes process start and Wasm module load/instantiation.

| Benchmark | Checksum | Yenscript | C# | C# / Yenscript |
| --- | ---: | ---: | ---: | ---: |
| arith | 745000007 | 0.2140s | 0.0800s | 0.37x |
| fib | 63245986 | 0.5406s | 0.3088s | 0.57x |
| sort | 498314096 | 0.1623s | 0.0431s | 0.27x |
| map_int | 999046507 | 0.2296s | 0.0455s | 0.20x |
| map_string | 999899867 | 0.3828s | 0.1136s | 0.30x |
| set_int | 142858 | 0.3408s | 0.0571s | 0.17x |
| string_builder | 126097000 | 0.1731s | 0.0738s | 0.43x |
| allocations | 9780000 | 0.2200s | 0.0553s | 0.25x |

Lower is better. C#/Yenscript below 1 means C# was faster on this run.

Environment:

- Platform: `Windows-10-10.0.19045-SP0`
- Processor: `Intel64 Family 6 Model 154 Stepping 3, GenuineIntel`
- Yenscript compiler SHA-256: `34fbf2cab604ebf1eb6c588aa1eaf63e6f8f43e4cc2e3be80cc1b218bbffcb65`
- .NET: `10.0.402`
