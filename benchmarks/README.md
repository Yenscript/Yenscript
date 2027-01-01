# Yenscript benchmarks

This directory is the end-to-end Yenscript-vs-C# suite. The broader
[cross-language benchmark repository](https://github.com/Yenscript/benchmark)
compares C#, F#, Java, Kotlin, Lua, Python, Ruby, JavaScript, PHP, VBScript, and
PowerShell as well, and includes the enum/switch/result, map/set, and record
workloads plus sort, prime-sieve, and matrix workloads.

The benchmark suite compares Yenscript programs with matching C# programs.
Every workload is compiled once and then executed as a separate process; the
reported number is the median wall-clock time of the full process invocation.
Both implementations must print the same checksum or the runner fails.

## Workloads

| Name | Yenscript file | C# counterpart | Exercises |
| --- | --- | --- | --- |
| `arith` | `ys/arith.ys` | `Program.cs:Arith` | Tight integer loop, checked arithmetic, branches |
| `fib` | `ys/fib.ys` | `Program.cs:Fib` | Recursive function calls |
| `sort` | `ys/sort.ys` | `Program.cs:Sort` | `table<int>` indexing, mutation, insertion sort |
| `map_int` | `ys/map_int.ys` | `Program.cs:MapInt` | Built-in `map<int, int>` insert/get/update |
| `map_string` | `ys/map_string.ys` | `Program.cs:MapString` | String hashing/equality, `map<string, int>` |
| `set_int` | `ys/set_int.ys` | `Program.cs:SetInt` | Built-in `set<int>` insertion and membership |
| `string_builder` | `ys/string_builder.ys` | `Program.cs:StringBuilderBench` | Automatic ownership string append |
| `allocations` | `ys/allocations.ys` | `Program.cs:Allocations` | Short-lived managed strings and integer conversion |

All Yenscript files avoid benchmark-only output except for the final checksum.
`map_string`, `string_builder`, and `allocations` use
`@AutomaticOwnershipManagement`; the rest use Manual ownership.

## Running

Build the compiler and `yenrun`, then from the repository root:

```powershell
python benchmarks/run_benchmarks.py --repeats 3 --warmups 1 `
    --json benchmarks/results/latest.json `
    --markdown benchmarks/results/latest.md
```

The script builds `benchmarks/csharp/Yenscript.Benchmarks.csproj` in Release
mode, compiles each `.ys` file with `dist/yenscriptc.exe`, and runs the
resulting `.wasm` through `dist/yenrun.exe`. It cross-checks checksums after
every run. On non-Windows platforms the script looks for `dist/yenscriptc`
and `dist/yenrun`; pass `--compiler`/`--yenrun` to override the paths.

Useful options:

- `--filter arith,map_string` runs selected workloads.
- `--compiler-dll src/Yenscript.Cli/bin/Release/net9.0/yenscriptc.dll`
  uses a framework-dependent compiler DLL during development.
- `--rebuild-csharp` forces the C# project to be rebuilt.
- `--timeout`, `--fuel`, `--max-memory-mib` are available in the script; the
  runner uses 512 MiB and 100 billion fuel units for the checked-in suite.

Each invocation includes process startup and WebAssembly load/instantiation.
This is a deliberately end-to-end comparison, not a pure in-process compute
microbenchmark. Warm-up runs happen before timed runs. Results are
machine-specific; `results/` records the baseline and current numbers from
the development environment.

## Runtime optimizations measured by the suite

- `map` string hashing and equality now read the string descriptor and payload
  directly instead of calling `strings:byteAt` for every byte; equality also
  has a pointer-equality fast path.
- Integer map probes use a cheaper multiplicative hash mix and compare integer
  keys inline instead of calling the generic key-equality helper. The int mix is
  computed once per operation, and growth/generic probe paths inline the int-key
  hash instead of calling the generic hash helper.
- Map slot clearing and growth use `memory.fill` instead of a per-word loop.
- `strings` equality/concat/append helpers use direct descriptor length/payload
  loads and the equality pointer fast path.
- The managed string append capacity path remains in place; tests cover both
  auto-ownership reuse and the manual concatenation fallback.

The pre-optimization and post-optimization measurements are kept in
`results/baseline.*` and `results/latest.*`.

Five-run medians after two warm-ups on the development machine (same C#
binaries, same workloads; C#/Yenscript below 1 means C# was faster):

| Benchmark | Yenscript | C# | C# / Yenscript |
| --- | ---: | ---: | ---: |
| `arith` | 0.1596s | 0.0748s | 0.47x |
| `fib` | 0.3643s | 0.2975s | 0.82x |
| `sort` | 0.0975s | 0.0404s | 0.41x |
| `map_int` | 0.1305s | 0.0424s | 0.33x |
| `map_string` | 0.1401s | 0.0989s | 0.71x |
| `set_int` | 0.1857s | 0.0539s | 0.29x |
| `string_builder` | 0.1189s | 0.0726s | 0.61x |
| `allocations` | 0.1346s | 0.0513s | 0.38x |

Run the suite locally for your machine and compiler build; raw individual
timings, checksums, compiler hashes, and environment details are in the JSON
reports. The pre-optimization reference measurements remain in
`results/baseline.*`, while `results/latest.*` records the current run.
