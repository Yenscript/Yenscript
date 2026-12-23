# Yenscript benchmarks

Wall-clock end-to-end runtime, median of 3 runs after one warm-up. Each run includes process start and Wasm module load/instantiation.

| Benchmark | Checksum | Yenscript | C# | C# / Yenscript |
| --- | ---: | ---: | ---: | ---: |
| arith | 745000007 | 0.2310s | 0.0794s | 0.34x |
| fib | 63245986 | 0.5443s | 0.3038s | 0.56x |
| sort | 498314096 | 0.1624s | 0.0427s | 0.26x |
| map_int | 999046507 | 0.2350s | 0.0441s | 0.19x |
| map_string | 999899867 | 0.2001s | 0.1133s | 0.57x |
| set_int | 142858 | 0.3397s | 0.0594s | 0.17x |
| string_builder | 126097000 | 0.1556s | 0.0762s | 0.49x |
| allocations | 9780000 | 0.2079s | 0.0572s | 0.28x |

Lower is better. C#/Yenscript below 1 means C# was faster on this run.

Environment:

- Platform: `Windows-10-10.0.19045-SP0`
- Processor: `Intel64 Family 6 Model 154 Stepping 3, GenuineIntel`
- Yenscript compiler SHA-256: `61855d1b050261d821464d081ba8d0c917fe536cd47a365e9e8be0307de0d2b7`
- .NET: `10.0.402`
