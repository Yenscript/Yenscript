# Yenscript benchmarks

Wall-clock end-to-end runtime, median of 5 runs after 2 warm-up run(s). Each run includes process start and Wasm module load/instantiation.

| Benchmark | Checksum | Yenscript | C# | C# / Yenscript |
| --- | ---: | ---: | ---: | ---: |
| arith | 745000007 | 0.1596s | 0.0748s | 0.47x |
| fib | 63245986 | 0.3643s | 0.2975s | 0.82x |
| sort | 498314096 | 0.0975s | 0.0404s | 0.41x |
| map_int | 999046507 | 0.1305s | 0.0424s | 0.33x |
| map_string | 999899867 | 0.1401s | 0.0989s | 0.71x |
| set_int | 142858 | 0.1857s | 0.0539s | 0.29x |
| string_builder | 126097000 | 0.1189s | 0.0726s | 0.61x |
| allocations | 9780000 | 0.1346s | 0.0513s | 0.38x |

Lower is better. C#/Yenscript below 1 means C# was faster on this run.

Environment:

- Platform: `Windows-10-10.0.19045-SP0`
- Processor: `Intel64 Family 6 Model 154 Stepping 3, GenuineIntel`
- Yenscript compiler SHA-256: `af39a832ff067f8ee778de8c7e3ef7758b15310f12bfdb3db22d733ad5c8d5f0`
- .NET: `10.0.402`
