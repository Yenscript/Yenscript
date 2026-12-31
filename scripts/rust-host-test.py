"""Run the compiled Rust host against existing WASM fixtures (no new source syntax).
Usage: python -I scripts/rust-host-test.py HOST_EXECUTABLE FIXTURE_DIRECTORY
"""
from pathlib import Path
import subprocess
import sys


def run(host, directory):
    expected = {
        "control": [("print", "precedence-ok")] + [("print", "loop")] * 3 + [("print", "grouping-ok")],
        "scopes": [("print", "short-circuit-ok"), ("print", "for-ok"), ("print", "scope-ok")],
        "functions": [("print", "functions-ok")],
        "strings": [
            ("print", "escapes-ok"),
            ("print", "Hello, 世界"),
            ("warning", "changed"),
            ("error", ""),
        ],
        "tables": [("print", "tables-ok")],
        "stdlib": [("print", "value=32"), ("warning", "-2147483648"), ("error", "false"), ("print", "true"), ("print", "utf8-ok")],
    }
    for name, messages in expected.items():
        result = subprocess.run([str(host), str(directory / (name + ".wasm"))],
                                capture_output=True, text=True, encoding="utf-8", timeout=30)
        assert result.returncode == 0, (name, result.stderr)
        assert result.stdout.splitlines() == [f"console_{channel}: {message}" for channel, message in messages], (name, result.stdout)
        print(name + ": Rust host output passed")
    for name in ("trap", "bounds"):
        result = subprocess.run([str(host), str(directory / (name + ".wasm"))],
                                capture_output=True, text=True, encoding="utf-8", timeout=30)
        assert result.returncode == 1, (name, result.returncode, result.stderr)
        assert "execution trapped:" in result.stderr, (name, result.stderr)
        assert "host survived trap" in result.stderr, (name, result.stderr)
        print(name + ": Rust host trap containment passed")


if __name__ == "__main__":
    if len(sys.argv) != 3:
        raise SystemExit("Usage: python -I scripts/rust-host-test.py HOST_EXECUTABLE FIXTURE_DIRECTORY")
    run(Path(sys.argv[1]).resolve(), Path(sys.argv[2]).resolve())
