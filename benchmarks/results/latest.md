# Yenscript benchmarks

Wall-clock end-to-end runtime, median of 3 runs after one warm-up. Each run includes process start and Wasm module load/instantiation.

| Benchmark | Checksum | Yenscript | C# | C# / Yenscript |
| --- | ---: | ---: | ---: | ---: |
| arith | 745000007 | 0.2173s | 0.0750s | 0.35x |
| fib | 63245986 | 0.5148s | 0.2972s | 0.58x |
| sort | 498314096 | 0.1454s | 0.0393s | 0.27x |
| map_int | 999046507 | 0.1564s | 0.0414s | 0.26x |
| map_string | 999899867 | 0.1790s | 0.1045s | 0.58x |
| set_int | 142858 | 0.2170s | 0.0540s | 0.25x |
| string_builder | 126097000 | 0.1409s | 0.0721s | 0.51x |
| allocations | 9780000 | 0.1830s | 0.0517s | 0.28x |

Lower is better. C#/Yenscript below 1 means C# was faster on this run.

Environment:

- Platform: `Windows-10-10.0.19045-SP0`
- Processor: `Intel64 Family 6 Model 154 Stepping 3, GenuineIntel`
- Yenscript compiler SHA-256: `861d9ddede07acde84409f59b144215f757c78af3bbb5bf14c0df16e50cc87f8`
- .NET: `10.0.402`
