# Config conformance

`config-conformance-selected.txt` records official TOML/YAML conformance cases
that exercise the documented `config` dialect. The file is generated from:

- `toml-lang/toml-test` commit `96fd088448ec0f4d9f061c730ed7854399c46faf`,
  using `tests/files-toml-1.0.0`;
- `yaml/yaml-test-suite` commit `da267a5c4782e7361e82889e76c0dc7df0e1e870`.

Run the selected cases with:

```sh
python scripts/config-conformance.py --yenrun dist/yenrun
```

The runner is [config-runner.ys](config-runner.ys); it parses each supplied file
through the embedded `config` package and prints `OK` or `ERR <message>`.
Run `python scripts/config-conformance.py --all` to see the current full-suite
result. The full suites currently include cases outside the documented dialect
or invalid-input cases that still need stricter validation; passing the selected
matrix does not claim complete YAML 1.2 or TOML 1.0 support. The intentional
limits are listed in [builtin-packages.md](../../docs/builtin-packages.md).
