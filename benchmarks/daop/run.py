from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import re
import shutil
import statistics
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[2]
HEADER = """@AutomaticOwnershipManagment;
@UncheckedArithmetic;
using package system;
from system import *;
using package operating_system as os;
from os import *;
"""


def source(body: str) -> str:
    return HEADER + body


VALUES = """fn makeValues(): table<int> {
    const values: table<int> = {};
    for (var i: int = 0; i < 256; i += 1) { values:Append(i); }
    return values;
}
"""

ENEMIES = """record Enemy { hp: int; }
fn makeEnemies(): table<Enemy> {
    const values: table<Enemy> = {};
    for (var i: int = 0; i < 256; i += 1) { values:Append(Enemy { hp: i % 3 }); }
    return values;
}
"""


def programs():
    p = {}
    read_body = """fn consume(values: table<int>@BINDING@): int {
    var total: int = 0;
    for (var round: int = 0; round < 1000; round += 1) {
        for (var i: int = 0; i < values.Length; i += 1) {
            total = (total + values:Get(i)) % 1000003;
        }
    }
    return total;
}
fn main() {
    const values: table<int> = makeValues();
    const start: int = os:monotonicMillis();
    const total: int = consume(values);
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
"""
    p["read_direct"] = source(VALUES + read_body.replace("@BINDING@", ""))
    p["read_before"] = source(
        "fn tick(): int { return 1; }\n"
        "aspect TickRead { before table.Read { tick(); } }\n"
        + VALUES
        + read_body.replace("@BINDING@", " !: TickRead")
    )
    p["read_around"] = source(
        "aspect AroundRead { around table.Read { proceed(); } }\n"
        + VALUES
        + read_body.replace("@BINDING@", " !: AroundRead")
    )
    p["read_before_around"] = source(
        "fn tick(): int { return 1; }\n"
        "aspect A { before table.Read { tick(); } around table.Read { proceed(); } }\n"
        + VALUES
        + read_body.replace("@BINDING@", " !: A")
    )
    p["read_conditional_off"] = source(
        "const DebugMode: bool = false;\n"
        "aspect A { before table.Read { tick(); } }\n"
        "fn tick(): int { return 1; }\n"
        + VALUES
        + read_body.replace("@BINDING@", " !: A !? DebugMode")
    )
    p["read_runtime_condition"] = source(
        "fn tick(): int { return 1; }\n"
        "aspect A { before table.Read { tick(); } }\n"
        + VALUES
        + read_body.replace("@BINDING@", " !: A !? (values.Length > 0)")
    )
    append_body = """fn fill(values: table<int>@BINDING@) {
    for (var i: int = 0; i < 20000; i += 1) { values:Append(i); }
}
fn main() {
    const values: table<int> = {};
    const start: int = os:monotonicMillis();
    fill(values);
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(values.Length));
}
"""
    p["append_direct"] = source(append_body.replace("@BINDING@", ""))
    p["append_before"] = source(
        "fn tick(): int { return 1; }\n"
        "aspect A { before table.Append { tick(); } }\n"
        + append_body.replace("@BINDING@", " !: A")
    )
    write_body = """fn write(values: table<int>@BINDING@) {
    for (var round: int = 0; round < 1000; round += 1) {
        for (var i: int = 0; i < values.Length; i += 1) { values:Set(i, round + i); }
    }
}
fn main() {
    const values: table<int> = makeValues();
    const start: int = os:monotonicMillis();
    write(values);
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(values:Get(255)));
}
"""
    p["write_direct"] = source(VALUES + write_body.replace("@BINDING@", ""))
    p["write_before"] = source(
        "fn tick(): int { return 1; }\n"
        "aspect A { before table.Write { tick(); } }\n"
        + VALUES
        + write_body.replace("@BINDING@", " !: A")
    )
    iterate_body = """fn iterate(values: table<int>@BINDING@): int {
    var total: int = 0;
    for (var round: int = 0; round < 1000; round += 1) {
        for (const value: int in values) { total = (total + value) % 1000003; }
    }
    return total;
}
fn main() {
    const values: table<int> = makeValues();
    const start: int = os:monotonicMillis();
    const total: int = iterate(values);
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
"""
    p["iterate_direct"] = source(VALUES + iterate_body.replace("@BINDING@", ""))
    p["iterate_before"] = source(
        "fn tick(): int { return 1; }\n"
        "aspect A { before table.Iterate { tick(); } }\n"
        + VALUES
        + iterate_body.replace("@BINDING@", " !: A")
    )
    filter_body = """fn select(values: table<Enemy>@BINDING@): int {
    var total: int = 0;
    for (var round: int = 0; round < 1000; round += 1) {
        const selected: table<int> = values[|> hp > 0];
        total = (total + selected.Length) % 1000003;
    }
    return total;
}
fn main() {
    const values: table<Enemy> = makeEnemies();
    const start: int = os:monotonicMillis();
    const total: int = select(values);
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
"""
    p["filter_direct"] = source(ENEMIES + filter_body.replace("@BINDING@", ""))
    p["filter_around"] = source(
        "aspect A { around table.Filter { proceed(); } }\n"
        + ENEMIES
        + filter_body.replace("@BINDING@", " !: A")
    )
    p["aspect_unused"] = source(
        "aspect Unused { before table.Read { } }\n"
        + VALUES
        + read_body.replace("@BINDING@", "")
    )
    return p


def stats(wat: str):
    blocks = re.findall(r"(?ms)^  \(func \$f\d+.*?^  \)", wat)
    user = "\n".join(blocks)
    opcodes = re.compile(
        r"^(?:local\.|i32\.|i64\.|f32\.|f64\.|call |block\b|loop\b|if\b|else\b|end\b|br\b|br_if\b|return\b|unreachable\b|drop\b|memory\.|global\.)"
    )
    instructions = 0
    for block in blocks:
        for line in block.splitlines():
            text = line.strip()
            if opcodes.match(text) and not text.startswith("nop"):
                instructions += 1
    memory = re.search(r"\(memory \(export \"memory\"\) (\d+)\)", wat)
    return {
        "wat_bytes": len(wat.encode("utf-8")),
        "wasm_instructions": instructions,
        "calls": len(re.findall(r"\bcall \$", user)),
        "allocations": len(re.findall(r"\bcall \$(?:managed_alloc|alloc)\b", user)),
        "memory_pages": int(memory.group(1)) if memory else None,
    }


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--compiler", default=str(ROOT / "src/Yenscript.Cli/bin/Release/net9.0/yenscriptc.dll"))
    parser.add_argument("--yenrun", default=os.environ.get("YENRUN", str(ROOT.parent / "Yenrun/src/Yenrun.Cli/bin/Release/net10.0/yenrun.dll")))
    parser.add_argument("--runs", type=int, default=3)
    parser.add_argument("--out", default=str(ROOT / "benchmarks/daop/results"))
    args = parser.parse_args()
    compiler = Path(args.compiler)
    yenrun = Path(args.yenrun)
    env = dict(os.environ)
    env.setdefault("DOTNET_ROLL_FORWARD", "Major")

    def cmd(path: Path):
        return ["dotnet", str(path)] if path.suffix.lower() == ".dll" else [str(path)]

    work = Path(tempfile.mkdtemp(prefix="yenscript-daop-bench-"))
    records = []
    try:
        for name, text in programs().items():
            ys = work / (name + ".ys")
            wasm = work / (name + ".wasm")
            ys.write_text(text, encoding="utf-8", newline="\n")
            r = subprocess.run(cmd(compiler) + ["build", str(ys), "-o", str(wasm)], env=env, text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            if r.returncode != 0:
                raise SystemExit("compile failed for " + name + ":\n" + r.stderr)
            wat = (work / (name + ".wat")).read_text(encoding="utf-8")
            timings = []
            checksum = None
            for _ in range(args.runs):
                r = subprocess.run(cmd(yenrun) + ["run", str(wasm), "--no-fuel", "--signals-traps", "--max-memory-mib", "512"], env=env, text=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
                if r.returncode != 0:
                    raise SystemExit("run failed for " + name + ":\n" + r.stderr)
                parts = r.stdout.strip().split()
                if len(parts) != 2:
                    raise SystemExit("unexpected output for " + name + ": " + repr(r.stdout))
                timings.append(int(parts[0]))
                if checksum is None:
                    checksum = parts[1]
                elif checksum != parts[1]:
                    raise SystemExit("checksum changed for " + name)
            record = {"name": name, **stats(wat), "median_ms": statistics.median(timings), "runs_ms": timings, "checksum": checksum}
            records.append(record)
            print(json.dumps(record))
    finally:
        shutil.rmtree(work, ignore_errors=True)
    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    (out / "results.json").write_text(json.dumps(records, indent=2) + "\n", encoding="utf-8")
    lines = [
        "# Yenscript DAOP benchmarks",
        "",
        "Median of process-internal `monotonicMillis` measurements. Instruction/call/allocation counts cover generated user functions, not runtime builtins.",
        "",
        "| Variant | ms | WAT bytes | Wasm instructions | calls | allocations | memory pages |",
        "| --- | ---: | ---: | ---: | ---: | ---: | ---: |",
    ]
    for x in records:
        lines.append("| {name} | {median_ms:.3f} | {wat_bytes} | {wasm_instructions} | {calls} | {allocations} | {memory_pages} |".format(**x))
    (out / "results.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print("wrote " + str(out))


if __name__ == "__main__":
    raise SystemExit(main())
