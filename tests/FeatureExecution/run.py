from __future__ import annotations

import argparse
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
CASES = [
    ("success.ys", ["5", "9", "16", "8", "2", "0", "2", "2", "-1", "2", "3", "22", "10", "2"], True),
    (
        "error_propagation.ys",
        [
            "10", "7", "5", "15", "3", "6", "none", "inner", "outer", "7", "inner", "outer", "4", "2",
            "step-ok", "4", "7", "7",
        ],
        True,
    ),
    ("error_propagation_auto.ys", ["13500"], True),
    (
        "coalesce_orelse.ys",
        [
            "5", "fallback", "42", "9", "fallback", "42", "9", "12",
            "7", "orelse", "99", "5", "option-orelse", "none", "8", "15", "orelse", "defer",
            "88", "5", "combo-none",
        ],
        True,
    ),
    ("coalesce_orelse_auto.ys", ["14000"], True),
    (
        "ranges.ys",
        ["3", "20", "40", "3", "10", "30", "4", "2", "25", "6", "2", "8", "12"],
        True,
    ),
    ("ranges_auto.ys", ["6500"], True),
    (
        "membership_within.ys",
        [
            "true", "false", "true", "true", "true", "false", "true", "false",
            "true", "true", "false", "false", "true", "true",
            "true", "false", "true", "false", "true", "false",
            "true", "3",
            "true", "false", "true",
            "true", "true", "false",
            "true", "false",
            "true", "false",
            "true", "false", "false", "true",
            "true", "false",
        ],
        True,
    ),
    (
        "wrapping_saturating_math.ys",
        [
            "-2147483648", "2147483647", "2147483647", "-2147483648",
            "-2", "2147483647", "0", "-2147483648",
            "-2147483648", "2147483647",
            "0", "4294967295", "4294967295", "0", "4294967295", "4294967294",
            "8", "2147483647", "15", "2147483647",
            "4294967291", "4294967295",
            "-2147483648", "-2147483648", "2147483647",
            "0", "0", "4294967295",
            "8", "-5",
        ],
        True,
    ),
    (
        "datetime_range.ys",
        [
            "2038-01-19T03:14:07Z",
            "1901-12-13T20:45:52Z",
            "2147483647",
            "-2147483648",
            "2101-03-01T12:00:00Z",
            "2100-03-01T12:01:00Z",
            "2038-01-19T03:14:08Z",
            "2040-03-11T06:30:00Z",
            "2040-03-11T07:30:00Z",
        ],
        True,
    ),
    (
        "generic_imports.ys",
        ["18"],
        True,
    ),
    (
        "console_control.ys",
        ["console-control-ok"],
        True,
    ),
    (
        "optimizer_features.ys",
        ["9", "77", "true", "micros-ok", "935003"],
        True,
    ),
    (
        "float_compare_gvn.ys",
        ["ne", "negated"],
        True,
    ),
    (
        "inlining_control_flow.ys",
        ["5", "-1", "15", "2"],
        True,
    ),
    (
        "optimizations.ys",
        [
            "2",
            "30",
            "2",
            "4",
            "2",
            "5",
            "9",
            "7",
            "9",
            "23",
            "5",
            "4",
            "4",
            "99",
            "99",
            "7",
            "300",
        ],
        True,
    ),
    (
        "bitwise.ys",
        [
            "-1", "8", "-4", "8", "3", "19", "11", "31", "-1", "-2", "-2147483648", "1",
            "255", "2147483644", "1", "2147483644", "16777215", "boolean-ok",
        ],
        True,
    ),
    (
        "uint.ys",
        [
            "9", "10", "4294967295", "0", "0", "4294967295", "4294967294", "1073741824",
            "2147483647", "5", "1", "1", "4294967294", "2147483648", "4294967295",
            "2147483648", "4294967295", "interp=9", "other", "9", "primitive", "greater",
            "less", "7", "8", "11", "1", "map-key", "nine", "set-key", "4.2949673e+09",
            "2147483648", "-1",
        ],
        True,
    ),
    ("uint_overflow_add.ys", [], False),
    ("uint_overflow_sub.ys", [], False),
    ("uint_overflow_mul.ys", [], False),
    ("shift_range.ys", [], False),
    ("compound_float_unit.ys", ["2.5", "6", "3.5"], True),
    (
        "optional_chaining.ys",
        [
            "Yerevan", "GUEST", "Yerevan", "prop-none", "Yerevan", "10", "after-none",
            "side-effect", "7", "7", "-1", "7", "get-prop-none", "7", "21", "old-none",
            "old-method-none", "80",
        ],
        True,
    ),
    (
        "feature_limits.ys",
        [
            "2", "a!", "2", "b!", "3", "ok", "1.5", "rec", "7", "12", "local", "20",
            "dynamic", "90", "90", "local", "20", "changed", "y", "local-string", "6",
            "2147483647", "28", "index", "16", "3.0", "1.5", "4", "1", "3.5", "a!", "b?",
            "3825",
        ],
        True,
    ),
    ("generics.ys", ["7", "2.5", "7", "hi", "2.5", "2.5", "generic", "460"], True),
    ("state.ys", ["1", "2", "10", "11", "11", "false", "true", "12", "7", "3.0", "0.5"], True),
    ("slice_inclusive_oob.ys", [], False),
    ("slice_inclusive_overflow.ys", [], False),
    ("slice_invalid.ys", [], False),
    ("slice_oob.ys", [], False),
    ("slice_shrink.ys", [], False),
    ("table_api_success.ys", ["2", "30", "1", "-1", "1", "b", "a"], True),
    ("daop_afterthrowing.ys", ["afterThrow"], False),
    (
        "daop_success.ys",
        [
            "A.before", "A.around-start", "B.before", "B.ret", "B.after", "A.around-end",
            "A.ret", "A.after", "A.write", "B.write", "A.append", "A.resize", "A.iterate",
            "1", "3", "2", "A.filter", "A.slice", "6", "A.write", "A.append", "A.write",
            "A.before", "A.around-start", "C.before", "C.before", "A.around-end", "A.ret",
            "A.after", "B.before", "B.ret", "B.after", "3", "B.before", "B.ret", "B.after", "22", "11", "11",
            "11", "B.before", "B.ret", "B.after", "11",
        ],
        True,
    ),
    ("testing_fail.ys", [], False),
]


def command(path: Path) -> list[str]:
    return ["dotnet", str(path)] if path.suffix.lower() == ".dll" else [str(path)]


def tool_env() -> dict[str, str]:
    env = dict(os.environ)
    env.setdefault("DOTNET_ROLL_FORWARD", "Major")
    return env


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--compiler", default=str(ROOT / "dist" / "yenscriptc.exe"))
    parser.add_argument("--yenrun", default=os.environ.get("YENRUN", str(ROOT / "dist" / "yenrun.exe")))
    parser.add_argument("--keep", action="store_true")
    args = parser.parse_args()
    compiler = Path(args.compiler)
    yenrun = Path(args.yenrun)
    for tool in (compiler, yenrun):
        if not tool.exists():
            raise SystemExit(f"missing tool: {tool}")
    out = Path(tempfile.mkdtemp(prefix="yenscript-features-"))
    failures = []
    try:
        for name, expected, should_succeed in CASES:
            source = ROOT / "tests" / "FeatureExecution" / name
            wasm = out / (source.stem + ".wasm")
            compile_run = subprocess.run(
                command(compiler) + ["build", str(source), "-o", str(wasm)],
                env=tool_env(),
                text=True,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
            )
            if compile_run.returncode != 0:
                failures.append(f"{name}: compile failed:\n{compile_run.stderr}")
                continue
            run = subprocess.run(
                command(yenrun)
                + ["run", str(wasm), "--no-fuel", "--signals-traps", "--max-memory-mib", "128"],
                env=tool_env(),
                text=True,
                stdout=subprocess.PIPE,
                stderr=subprocess.PIPE,
            )
            lines = [line.strip() for line in run.stdout.splitlines() if line.strip()]
            ok = (run.returncode == 0) == should_succeed and (not should_succeed or lines == expected)
            print(f"{name}: {'PASS' if ok else 'FAIL'} exit={run.returncode} stdout={lines}")
            if not ok:
                failures.append(
                    f"{name}: expected={expected} success={should_succeed} exit={run.returncode} "
                    f"stdout={lines}\n{run.stderr}"
                )
    finally:
        if not args.keep:
            shutil.rmtree(out, ignore_errors=True)
        else:
            print(f"artifacts: {out}")
    if failures:
        print("\n".join(failures), file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
