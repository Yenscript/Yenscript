# Yenscript benchmarks

Wall-clock end-to-end runtime, median of 3 runs after one warm-up. Each run includes process start and Wasm module load/instantiation.

| Benchmark | Checksum | Yenscript | C# | C# / Yenscript |
| --- | ---: | ---: | ---: | ---: |
| arith | 745000007 | 0.2484s | 0.0862s | 0.35x |
| fib | 63245986 | 0.5995s | 0.3098s | 0.52x |
| sort | 498314096 | 0.1566s | 0.0423s | 0.27x |
| map_int | 999046507 | 0.1668s | 0.0512s | 0.31x |
| map_string | 999899867 | 0.2369s | 0.1139s | 0.48x |
| set_int | 142858 | 0.2986s | 0.0696s | 0.23x |
| string_builder | 126097000 | 0.1648s | 0.0758s | 0.46x |
| allocations | 9780000 | 0.2010s | 0.0575s | 0.29x |

Lower is better. C#/Yenscript below 1 means C# was faster on this run.

Environment:

- Platform: `Windows-10-10.0.19045-SP0`
- Processor: `Intel64 Family 6 Model 154 Stepping 3, GenuineIntel`
- Yenscript compiler SHA-256: `634c36917ef7f68ee8acb83d0dcebfa84b29db4dab6505f4f6fa3afbd81d2bc8`
- .NET: `10.0.402`
