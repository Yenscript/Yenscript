#!/usr/bin/env python3
"""Build and time matching Yenscript and C# benchmarks.

This is a wall-clock end-to-end benchmark: each measurement includes process
startup, module compilation/instantiation, and execution.  Only benchmark
runtime is reported; compiler/binary builds happen before timing.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import platform
import statistics
import subprocess
import sys
import time
from datetime import datetime, timezone
from pathlib import Path


ROOT = Path(__file__).resolve().parent.parent
BENCH_DIR = ROOT / "benchmarks"
YS_DIR = BENCH_DIR / "ys"
CS_DIR = BENCH_DIR / "csharp"
BUILD_DIR = BENCH_DIR / ".build"

BENCHMARKS = [
    "arith",
    "fib",
    "sort",
    "map_int",
    "map_string",
    "set_int",
    "string_builder",
    "allocations",
]


def default_binary(name: str) -> Path:
    candidates = [
        ROOT / "dist" / (name + ".exe"),
        ROOT / "dist" / name,
    ]
    for candidate in candidates:
        if candidate.exists():
            return candidate
    return candidates[0]


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def run_process(command: list[str], env: dict[str, str], timeout: float) -> tuple[float, str, str]:
    started = time.perf_counter()
    completed = subprocess.run(
        command,
        cwd=ROOT,
        env=env,
        text=True,
        encoding="utf-8",
        errors="replace",
        capture_output=True,
        timeout=timeout,
    )
    elapsed = time.perf_counter() - started
    if completed.returncode != 0:
        raise RuntimeError(
            "command failed ({0}): {1}\nstdout:\n{2}\nstderr:\n{3}".format(
                completed.returncode,
                " ".join(command),
                completed.stdout,
                completed.stderr,
            )
        )
    return elapsed, completed.stdout.strip(), completed.stderr.strip()


def compile_yenscript(
    source: Path, output: Path, compiler_command: list[str], env: dict[str, str]
) -> float:
    output.parent.mkdir(parents=True, exist_ok=True)
    started = time.perf_counter()
    result = subprocess.run(
        [*compiler_command, "build", str(source), "-o", str(output)],
        cwd=ROOT,
        env=env,
        text=True,
        encoding="utf-8",
        errors="replace",
        capture_output=True,
    )
    elapsed = time.perf_counter() - started
    if result.returncode != 0:
        raise RuntimeError(
            "Yenscript compile failed for {0}:\n{1}\n{2}".format(
                source.name, result.stdout, result.stderr
            )
        )
    return elapsed


def build_csharp(env: dict[str, str], force: bool) -> Path:
    output_dir = BUILD_DIR / "csharp"
    dll = output_dir / "Yenscript.Benchmarks.dll"
    project = CS_DIR / "Yenscript.Benchmarks.csproj"

    if force or not dll.exists():
        result = subprocess.run(
            [
                "dotnet",
                "build",
                str(project),
                "-c",
                "Release",
                "-o",
                str(output_dir),
                "--nologo",
                "--verbosity",
                "quiet",
            ],
            cwd=ROOT,
            env=env,
            text=True,
            encoding="utf-8",
            errors="replace",
            capture_output=True,
        )
        if result.returncode != 0:
            raise RuntimeError(
                "C# build failed:\n{0}\n{1}".format(result.stdout, result.stderr)
            )
    if not dll.exists():
        raise RuntimeError("C# benchmark DLL was not produced: " + str(dll))
    return dll


def render_markdown(report: dict, environment: dict) -> str:
    lines = [
        "# Yenscript benchmarks",
        "",
        "Wall-clock end-to-end runtime, median of {0} runs after {1} warm-up run(s). "
        "Each run includes process start and Wasm module load/instantiation.".format(
            report["repeats"], report["warmups"]
        ),
        "",
        "| Benchmark | Checksum | Yenscript | C# | C# / Yenscript |",
        "| --- | ---: | ---: | ---: | ---: |",
    ]
    for item in report["benchmarks"]:
        lines.append(
            "| {0} | {1} | {2}s | {3}s | {4:.2f}x |".format(
                item["name"],
                item["checksum"],
                _format_seconds(item["yenscript_seconds"]),
                _format_seconds(item["csharp_seconds"]),
                item["csharp_to_yenscript"],
            )
        )
    lines.extend(
        [
            "",
            "Lower is better. C#/Yenscript below 1 means C# was faster on this run.",
            "",
            "Environment:",
            "",
            "- Platform: `{0}`".format(environment.get("platform", "unknown")),
            "- Processor: `{0}`".format(environment.get("processor", "unknown")),
            "- Yenscript compiler SHA-256: `{0}`".format(environment.get("compiler_sha256", "unknown")),
            "- .NET: `{0}`".format(environment.get("dotnet_version", "unknown")),
            "",
        ]
    )
    return "\n".join(lines)


def _format_seconds(value: float) -> str:
    return "{0:.4f}".format(value)


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--compiler", type=Path, default=default_binary("yenscriptc"))
    parser.add_argument(
        "--compiler-dll",
        type=Path,
        default=None,
        help="run the framework-dependent compiler DLL with dotnet instead of --compiler",
    )
    parser.add_argument("--yenrun", type=Path, default=default_binary("yenrun"))
    parser.add_argument("--repeats", type=int, default=3)
    parser.add_argument("--warmups", type=int, default=1)
    parser.add_argument("--timeout", type=float, default=120.0)
    parser.add_argument("--filter", default="", help="comma-separated benchmark names")
    parser.add_argument("--json", type=Path, default=None)
    parser.add_argument("--markdown", type=Path, default=None)
    parser.add_argument("--rebuild-csharp", action="store_true")
    parser.add_argument(
        "--fuel",
        type=int,
        default=None,
        help="meter execution with a fuel budget; by default run without fuel metering",
    )
    parser.add_argument("--max-memory-mib", type=int, default=512)
    args = parser.parse_args()

    selected = BENCHMARKS
    if args.filter:
        wanted = [item.strip() for item in args.filter.split(",") if item.strip()]
        unknown = [item for item in wanted if item not in BENCHMARKS]
        if unknown:
            parser.error("unknown benchmark(s): " + ", ".join(unknown))
        selected = [item for item in BENCHMARKS if item in wanted]

    compiler = args.compiler.resolve()
    yenrun = args.yenrun.resolve()
    if args.compiler_dll is not None:
        compiler_command = ["dotnet", str(args.compiler_dll.resolve())]
        if not args.compiler_dll.exists():
            parser.error("Yenscript compiler DLL not found: {0}".format(args.compiler_dll))
    else:
        compiler_command = [str(compiler)]
        if not compiler.exists():
            parser.error("Yenscript compiler not found: {0}".format(compiler))
    if not yenrun.exists():
        parser.error("Yenrun not found: {0}".format(yenrun))

    env = os.environ.copy()
    env.setdefault("DOTNET_ROLL_FORWARD", "Major")

    BUILD_DIR.mkdir(parents=True, exist_ok=True)
    csharp_dll = build_csharp(env, args.rebuild_csharp)

    def yenrun_command(wasm: Path) -> list[str]:
        command = [str(yenrun), "run", str(wasm), "--max-memory-mib", str(args.max_memory_mib)]

        if args.fuel is None:
            command.extend(["--no-fuel", "--signals-traps"])
        else:
            command.extend(["--fuel", str(args.fuel)])

        return command

    compile_times: dict[str, float] = {}
    comparison: list[dict] = []

    for name in selected:
        wasm = BUILD_DIR / "ys" / (name + ".wasm")
        compile_times[name] = compile_yenscript(
            YS_DIR / (name + ".ys"), wasm, compiler_command, env
        )

        for _ in range(args.warmups):
            ys_out, ys_err = run_process(
                yenrun_command(wasm),
                env,
                args.timeout,
            )[1:]
            cs_out, cs_err = run_process(
                ["dotnet", str(csharp_dll), name], env, args.timeout
            )[1:]
            if ys_out != cs_out:
                raise RuntimeError(
                    "checksum mismatch for {0}: YS={1!r} C#={2!r}\nYS stderr: {3}\nC# stderr: {4}".format(
                        name, ys_out, cs_out, ys_err, cs_err
                    )
                )

        ys_times: list[float] = []
        cs_times: list[float] = []
        checksum = ""
        for _ in range(args.repeats):
            ys_seconds, ys_stdout, ys_stderr = run_process(
                yenrun_command(wasm),
                env,
                args.timeout,
            )
            cs_seconds, cs_stdout, cs_stderr = run_process(
                ["dotnet", str(csharp_dll), name], env, args.timeout
            )
            if ys_stdout != cs_stdout:
                raise RuntimeError(
                    "checksum mismatch for {0}: YS={1!r} C#={2!r}\nYS stderr: {3}\nC# stderr: {4}".format(
                        name, ys_stdout, cs_stdout, ys_stderr, cs_stderr
                    )
                )
            checksum = ys_stdout
            ys_times.append(ys_seconds)
            cs_times.append(cs_seconds)

        ys_median = statistics.median(ys_times)
        cs_median = statistics.median(cs_times)
        item = {
            "name": name,
            "checksum": checksum,
            "yenscript_seconds": ys_median,
            "csharp_seconds": cs_median,
            "csharp_to_yenscript": cs_median / ys_median if ys_median else 0.0,
            "yenscript_runs": ys_times,
            "csharp_runs": cs_times,
            "yenscript_compile_seconds": compile_times[name],
        }
        comparison.append(item)
        print(
            "{0:16} YS {1:9.4f}s  C# {2:9.4f}s  C#/YS {3:6.2f}x  checksum {4}".format(
                name, ys_median, cs_median, item["csharp_to_yenscript"], checksum
            ),
            flush=True,
        )

    dotnet_version = subprocess.run(
        ["dotnet", "--version"], cwd=ROOT, env=env, text=True, capture_output=True
    ).stdout.strip()
    environment = {
        "timestamp_utc": datetime.now(timezone.utc).isoformat(),
        "platform": platform.platform(),
        "processor": platform.processor(),
        "processor_count": os.cpu_count(),
        "compiler": " ".join(compiler_command),
        "compiler_sha256": sha256(args.compiler_dll if args.compiler_dll is not None else compiler),
        "yenrun": str(yenrun),
        "yenrun_sha256": sha256(yenrun),
        "dotnet_version": dotnet_version,
        "fuel": args.fuel,
        "signals_traps": args.fuel is None,
        "max_memory_mib": args.max_memory_mib,
    }
    report = {
        "repeats": args.repeats,
        "warmups": args.warmups,
        "environment": environment,
        "benchmarks": comparison,
    }

    if args.json:
        args.json.parent.mkdir(parents=True, exist_ok=True)
        args.json.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8", newline="\n")
    if args.markdown:
        args.markdown.parent.mkdir(parents=True, exist_ok=True)
        args.markdown.write_text(render_markdown(report, environment), encoding="utf-8", newline="\n")
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except (RuntimeError, subprocess.TimeoutExpired) as error:
        print("benchmark error: " + str(error), file=sys.stderr)
        raise SystemExit(1)
