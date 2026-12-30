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
HEADER = """@AutomaticOwnershipManagement;
@UncheckedArithmetic;
using package system;
from system import *;
using package operating_system as os;
from os import *;
"""


def source(body):
    return HEADER + body


def pair_programs():
    p = {}
    p["pipeline_direct"] = source("""fn add(a: int, b: int): int { return a + b; }
fn mul(a: int, b: int): int { return a * b; }
fn main() {
    var sum: int = 0;
    const start: int = os:monotonicMillis();
    for (var i: int = 0; i < 2000000; i += 1) {
        const value: int = mul(add(i, 3), 2);
        sum = (sum + value) % 1000003;
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(sum));
}
""")
    p["pipeline_operator"] = source("""fn add(a: int, b: int): int { return a + b; }
fn mul(a: int, b: int): int { return a * b; }
fn main() {
    var sum: int = 0;
    const start: int = os:monotonicMillis();
    for (var i: int = 0; i < 2000000; i += 1) {
        const value: int = i |> add(3) |> mul(2);
        sum = (sum + value) % 1000003;
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(sum));
}
""")
    checked_header = HEADER.replace("@UncheckedArithmetic;\n", "")
    p["pipeline_direct_checked"] = checked_header + """fn add(a: int, b: int): int { return a + b; }
fn mul(a: int, b: int): int { return a * b; }
fn main() {
    var sum: int = 0;
    const start: int = os:monotonicMillis();
    for (var i: int = 0; i < 2000000; i += 1) {
        const value: int = mul(add(i, 3), 2);
        sum = (sum + value) % 1000003;
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(sum));
}
"""
    p["pipeline_operator_checked"] = checked_header + """fn add(a: int, b: int): int { return a + b; }
fn mul(a: int, b: int): int { return a * b; }
fn main() {
    var sum: int = 0;
    const start: int = os:monotonicMillis();
    for (var i: int = 0; i < 2000000; i += 1) {
        const value: int = i |> add(3) |> mul(2);
        sum = (sum + value) % 1000003;
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(sum));
}
"""
    p["lambda_named"] = source("""fn square(x: int): int { return x * x + 1; }
fn main() {
    var sum: int = 0;
    const start: int = os:monotonicMillis();
    for (var i: int = 0; i < 2000000; i += 1) {
        const value: int = square(i);
        sum = (sum + value) % 1000003;
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(sum));
}
""")
    p["lambda_inline"] = source("""fn square(x: int): int { return x * x + 1; }
fn main() {
    var sum: int = 0;
    const start: int = os:monotonicMillis();
    for (var i: int = 0; i < 2000000; i += 1) {
        const value: int = (\\x: int => x * x + 1)(i);
        sum = (sum + value) % 1000003;
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(sum));
}
""")
    values_prelude = """fn makeValues(): table<int> {
    const values: table<int> = {};
    for (var i: int = 0; i < 256; i += 1) { values:Append(i); }
    return values;
}
"""
    p["map_manual"] = source(values_prelude + """fn main() {
    const values: table<int> = makeValues();
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var round: int = 0; round < 2000; round += 1) {
        const mapped: table<int> = {};
        for (var i: int = 0; i < values.Length; i += 1) {
            const value: int = values:Get(i);
            mapped:Append(value * value);
        }
        total = (total + mapped.Length + mapped:Get(255)) % 1000003;
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    p["map_operator"] = source(values_prelude + """fn main() {
    const values: table<int> = makeValues();
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var round: int = 0; round < 2000; round += 1) {
        const mapped: table<int> = values |> map(\\x: int => x * x);
        total = (total + mapped.Length + mapped:Get(255)) % 1000003;
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    p["filter_manual"] = source(values_prelude + """fn main() {
    const values: table<int> = makeValues();
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var round: int = 0; round < 2000; round += 1) {
        const filtered: table<int> = {};
        for (var i: int = 0; i < values.Length; i += 1) {
            const value: int = values:Get(i);
            if (value % 2 == 0) { filtered:Append(value); }
        }
        total = (total + filtered.Length + filtered:Get(127)) % 1000003;
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    p["filter_operator"] = source(values_prelude + """fn main() {
    const values: table<int> = makeValues();
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var round: int = 0; round < 2000; round += 1) {
        const filtered: table<int> = values |> filter(\\x: int => x % 2 == 0);
        total = (total + filtered.Length + filtered:Get(127)) % 1000003;
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    slice_prelude = """fn makeValues(): table<int> {
    const values: table<int> = {};
    for (var i: int = 0; i < 256; i += 1) { values:Append(i); }
    return values;
}
"""
    p["slice_direct"] = source(slice_prelude + """fn main() {
    const values: table<int> = makeValues();
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var round: int = 0; round < 2000; round += 1) {
        for (var i: int = 0; i < 256; i += 1) { total = (total + values:Get(i)) % 1000003; }
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    p["slice_view"] = source(slice_prelude + """fn main() {
    const values: table<int> = makeValues();
    const part: slice<int> = values[0..256];
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var round: int = 0; round < 2000; round += 1) {
        for (var i: int = 0; i < 256; i += 1) { total = (total + part:Get(i)) % 1000003; }
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    p["slice_param_direct"] = source(slice_prelude + """fn consume(values: table<int>): int {
    var total: int = 0;
    for (var i: int = 0; i < values.Length; i += 1) { total = (total + values:Get(i)) % 1000003; }
    return total;
}
fn main() {
    const values: table<int> = makeValues();
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var round: int = 0; round < 2000; round += 1) { total = (total + consume(values)) % 1000003; }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    p["slice_param_view"] = source(slice_prelude + """fn consume(part: slice<int>): int {
    var total: int = 0;
    for (var i: int = 0; i < part.Length; i += 1) { total = (total + part:Get(i)) % 1000003; }
    return total;
}
fn main() {
    const values: table<int> = makeValues();
    const part: slice<int> = values[0..256];
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var round: int = 0; round < 2000; round += 1) { total = (total + consume(part)) % 1000003; }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    label_prelude = """fn flagged(): int {
    var found: int = 0;
    var stop: bool = false;
    for (var i: int = 0; i < 1000; i += 1) {
        for (var j: int = 0; j < 1000; j += 1) {
            if (!stop && i * 1000 + j == 350000) { found = i * 1000 + j; stop = true; }
        }
    }
    return found;
}
fn labeled(): int {
    var found: int = 0;
    #search: for (var i: int = 0; i < 1000; i += 1) {
        for (var j: int = 0; j < 1000; j += 1) {
            if (i * 1000 + j == 350000) { found = i * 1000 + j; break #search; }
        }
    }
    return found;
}
"""
    p["labeled_flag"] = source(label_prelude + """fn main() {
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var round: int = 0; round < 100; round += 1) { total = (total + flagged()) % 1000003; }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    p["labeled_break"] = source(label_prelude + """fn main() {
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var round: int = 0; round < 100; round += 1) { total = (total + labeled()) % 1000003; }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    switch_prelude = "enum Mode { Idle; Run; Stop; }\n"
    p["switch_full"] = source(switch_prelude + """fn main() {
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var i: int = 0; i < 2000000; i += 1) {
        const mode: Mode = switch (i % 3) { 0 => Mode.Idle, 1 => Mode.Run, else => Mode.Stop };
        const value: int = switch (mode) { Mode.Idle => 1, Mode.Run => 2, Mode.Stop => 3 };
        total = (total + value) % 1000003;
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    p["switch_shorthand"] = source(switch_prelude + """fn main() {
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var i: int = 0; i < 2000000; i += 1) {
        const mode: Mode = switch (i % 3) { 0 => Mode.Idle, 1 => Mode.Run, else => Mode.Stop };
        const value: int = switch (mode) { |> Idle => 1, |> Run => 2, |> Stop => 3 };
        total = (total + value) % 1000003;
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    intro_prelude = "record Enemy { hp: int; speed: int; }\n"
    p["introspection_literal"] = source(intro_prelude + """fn main() {
    const size: int = 8;
    const fieldCount: int = 2;
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var i: int = 0; i < 2000000; i += 1) { total = (total + size + fieldCount) % 1000003; }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    p["introspection_intrinsic"] = source(intro_prelude + """fn main() {
    const size: int = #sizeof(Enemy);
    const fieldCount: int = #fieldCount(Enemy);
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var i: int = 0; i < 2000000; i += 1) { total = (total + size + fieldCount) % 1000003; }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    selection_prelude = """record Enemy { hp: int; }
fn makeEnemies(): table<Enemy> {
    const enemies: table<Enemy> = {};
    for (var i: int = 0; i < 256; i += 1) { enemies:Append(Enemy { hp: i % 3 - 1 }); }
    return enemies;
}
"""
    p["selection_manual"] = source(selection_prelude + """fn main() {
    const enemies: table<Enemy> = makeEnemies();
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var round: int = 0; round < 1000; round += 1) {
        const selected: table<int> = {};
        for (var i: int = 0; i < enemies.Length; i += 1) {
            if (enemies[i].hp > 0) { selected:Append(i); }
        }
        total = (total + selected.Length) % 1000003;
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    p["selection_operator"] = source(selection_prelude + """fn main() {
    const enemies: table<Enemy> = makeEnemies();
    var total: int = 0;
    const start: int = os:monotonicMillis();
    for (var round: int = 0; round < 1000; round += 1) {
        const selected: table<int> = enemies[|> hp > 0];
        total = (total + selected.Length) % 1000003;
    }
    console:print(convert:intToString(os:monotonicMillis() - start) + " " + convert:intToString(total));
}
""")
    return p


def stats(wat):
    blocks = re.findall(r"(?ms)^  \(func \$f\d+.*?^  \)", wat)
    user = "\n".join(blocks)
    opcodes = re.compile(r"^(?:local\.|i32\.|i64\.|f32\.|f64\.|call |block\b|loop\b|if\b|else\b|end\b|br\b|br_if\b|return\b|unreachable\b|drop\b|memory\.|global\.)")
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
    parser.add_argument("--out", default=str(ROOT / "benchmarks/feature-abstractions/results"))
    args = parser.parse_args()
    compiler = Path(args.compiler)
    yenrun = Path(args.yenrun)
    env = dict(os.environ)
    env.setdefault("DOTNET_ROLL_FORWARD", "Major")
    def cmd(path):
        return ["dotnet", str(path)] if path.suffix.lower() == ".dll" else [str(path)]
    work = Path(tempfile.mkdtemp(prefix="yenscript-feature-bench-"))
    records = []
    try:
        for name, text in pair_programs().items():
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
    lines = ["# Yenscript feature-abstraction benchmarks", "", "Median of process-internal `monotonicMillis` measurements. Instruction/call/allocation counts cover the generated user functions, not the runtime builtins.", "", "| Variant | ms | WAT bytes | Wasm instructions | calls | allocations | memory pages |", "| --- | ---: | ---: | ---: | ---: | ---: | ---: |"]
    for x in records:
        lines.append("| {name} | {median_ms:.3f} | {wat_bytes} | {wasm_instructions} | {calls} | {allocations} | {memory_pages} |".format(**x))
    (out / "results.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print("wrote " + str(out))


if __name__ == "__main__":
    raise SystemExit(main())
