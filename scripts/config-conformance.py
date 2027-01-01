"""Run pinned official TOML/YAML conformance cases through the config package.

The selected manifest records cases from the official suites that match the
documented config dialect. Full-suite mode reports current known failures and
does not imply complete YAML 1.2 or TOML 1.0 support.
"""

from __future__ import annotations

import argparse
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import subprocess
import sys
import tempfile

import yaml


ROOT = Path(__file__).resolve().parents[1]
TOML_REV = "96fd088448ec0f4d9f061c730ed7854399c46faf"
YAML_REV = "da267a5c4782e7361e82889e76c0dc7df0e1e870"
TOML_URL = "https://github.com/toml-lang/toml-test.git"
YAML_URL = "https://github.com/yaml/yaml-test-suite.git"
MANIFEST = ROOT / "tests" / "Conformance" / "config-conformance-selected.txt"
RUNNER = ROOT / "tests" / "Conformance" / "config-runner.ys"


def ensure_repo(path: Path, url: str, revision: str) -> None:
    if not (path / ".git").exists():
        path.mkdir(parents=True, exist_ok=True)
        subprocess.run(["git", "init", str(path)], check=True, stdout=subprocess.DEVNULL)
        subprocess.run(["git", "-C", str(path), "remote", "add", "origin", url], check=True)
    current = subprocess.run(
        ["git", "-C", str(path), "rev-parse", "HEAD"],
        capture_output=True,
        text=True,
    )
    if current.returncode != 0 or current.stdout.strip() != revision:
        subprocess.run(
            ["git", "-C", str(path), "fetch", "--depth", "1", "origin", revision],
            check=True,
            stdout=subprocess.DEVNULL,
        )
        subprocess.run(
            ["git", "-C", str(path), "checkout", "--detach", "FETCH_HEAD"],
            check=True,
            stdout=subprocess.DEVNULL,
        )


def runner_command(compiler: Path) -> list[str]:
    if compiler.suffix.lower() == ".dll":
        return ["dotnet", str(compiler)]
    return [str(compiler)]


def build_runner(compiler: Path, output: Path) -> None:
    output.parent.mkdir(parents=True, exist_ok=True)
    subprocess.run(
        runner_command(compiler)
        + ["build", str(RUNNER), "-o", str(output)],
        cwd=ROOT,
        check=True,
    )


def tool_command(path: Path) -> list[str]:
    if path.suffix.lower() == ".dll":
        return ["dotnet", str(path)]
    return [str(path)]


def yaml_cases(suite: Path) -> dict[str, tuple[str, str]]:
    cases: dict[str, tuple[str, str]] = {}
    for source in sorted((suite / "src").glob("*.yaml")):
        try:
            document = yaml.safe_load(source.read_text(encoding="utf-8"))
        except Exception as error:
            raise SystemExit(f"cannot read YAML suite metadata {source}: {error}")
        entries = document if isinstance(document, list) else [document]
        for index, entry in enumerate(entries):
            if not isinstance(entry, dict) or "yaml" not in entry:
                continue
            expected = "fail" if entry.get("fail", False) else "ok"
            cases[f"{source.name}#{index}"] = (entry["yaml"], expected)
    return cases


def run_case(yenrun: Path, runner: Path, test_path: Path, format: str, expected: str) -> tuple[bool, str]:
    completed = subprocess.run(
        tool_command(yenrun)
        + ["run", str(runner), "--no-fuel", "--signals-traps", "--", str(test_path), format],
        capture_output=True,
        text=True,
        timeout=60,
    )
    lines = (completed.stdout or "").strip().splitlines()
    if not lines:
        return False, completed.stderr.strip() or "no output"
    last = lines[-1].strip()
    if expected == "ok":
        return last == "OK", last
    return last.startswith("ERR "), last


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--yenrun", type=Path, default=ROOT / "dist" / "yenrun.exe")
    parser.add_argument(
        "--compiler",
        type=Path,
        default=ROOT / "src" / "Yenscript.Cli" / "bin" / "Release" / "net9.0" / "yenscriptc.dll",
    )
    parser.add_argument("--toml-test", type=Path, default=ROOT / "artifacts" / "conformance" / "toml-test")
    parser.add_argument(
        "--yaml-test-suite",
        type=Path,
        default=ROOT / "artifacts" / "conformance" / "yaml-test-suite",
    )
    parser.add_argument("--manifest", type=Path, default=MANIFEST)
    parser.add_argument("--all", action="store_true", help="run all official cases and report failures")
    parser.add_argument("--jobs", type=int, default=8)
    args = parser.parse_args()

    ensure_repo(args.toml_test, TOML_URL, TOML_REV)
    ensure_repo(args.yaml_test_suite, YAML_URL, YAML_REV)
    toml_root = args.toml_test / "tests"
    runner = ROOT / "artifacts" / "conformance" / "config-runner.wasm"
    build_runner(args.compiler, runner)

    yaml_lookup = yaml_cases(args.yaml_test_suite)
    selected: list[tuple[str, Path, str, str]] = []
    with tempfile.TemporaryDirectory(prefix="ys-config-conformance-") as temporary:
        temp = Path(temporary)
        yaml_extracted: dict[str, Path] = {}

        if args.all:
            toml_list = (toml_root / "files-toml-1.0.0").read_text(encoding="utf-8").splitlines()
            for relative in toml_list:
                relative = relative.strip()
                if not relative.endswith(".toml"):
                    continue
                expected = "ok" if relative.startswith("valid/") else "fail"
                selected.append((f"toml {relative}", toml_root / relative, "toml", expected))
            for identifier, (content, expected) in sorted(yaml_lookup.items()):
                output = temp / (identifier.replace("#", "-") + ".yaml")
                output.write_text(content, encoding="utf-8")
                selected.append((f"yaml {identifier}", output, "yaml", expected))
        else:
            for line in args.manifest.read_text(encoding="utf-8").splitlines():
                line = line.strip()
                if not line or line.startswith("#"):
                    continue
                suite, identifier, expected = line.split()
                if suite == "toml":
                    selected.append((line, toml_root / identifier, "toml", expected))
                elif suite == "yaml":
                    if identifier not in yaml_lookup:
                        raise SystemExit(f"unknown YAML case in manifest: {identifier}")
                    content, suite_expected = yaml_lookup[identifier]
                    if suite_expected != expected:
                        raise SystemExit(f"manifest expectation disagrees with suite for {identifier}")
                    if identifier not in yaml_extracted:
                        output = temp / (identifier.replace("#", "-") + ".yaml")
                        output.write_text(content, encoding="utf-8")
                        yaml_extracted[identifier] = output
                    selected.append((line, yaml_extracted[identifier], "yaml", expected))
                else:
                    raise SystemExit(f"unknown suite in manifest: {line}")

        def execute(item: tuple[str, Path, str, str]) -> tuple[str, str, str, bool, str]:
            label, path, format, expected = item
            ok, output = run_case(args.yenrun, runner, path, format, expected)
            return label, format, expected, ok, output

        with ThreadPoolExecutor(max_workers=max(1, args.jobs)) as pool:
            results = list(pool.map(execute, selected))

    failures = [result for result in results if not result[3]]
    by_suite: dict[str, list[tuple[str, str, str, bool, str]]] = {}
    for result in results:
        by_suite.setdefault(result[1], []).append(result)
    for suite, entries in sorted(by_suite.items()):
        passed = sum(1 for entry in entries if entry[3])
        print(f"{suite}: {passed}/{len(entries)} passed")
    if failures:
        print(f"{len(failures)} conformance case(s) failed", file=sys.stderr)
        for label, _, expected, _, output in failures[:50]:
            print(f"  {label}: expected {expected}, got {output}", file=sys.stderr)
        return 1
    print(f"selected config conformance passed ({len(results)} cases)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
