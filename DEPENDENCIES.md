# Dependencies

This file records the dependency decisions for the current development line.
Nothing here is a published support commitment; no version of the WebAssembly
line has been released yet.

## Policy

- Dependencies are pinned to exact versions in project files.
- Upgrades are deliberate changes with a test run, not automatic updates.
- Build-time-only tools (WABT, Wasmtime, the Rust toolchain) never appear in the
  generated module's runtime requirements. The CLI embeds the pinned WABT
  `wat2wasm` binary for Windows/Linux x64; see
  `src/Yenscript.Cli/Tools/README.md`.
- The compiler core must stay Native AOT compatible; a dependency that breaks
  AOT trimming is not acceptable.

## Parser

`FParsec` **2.0.0-beta2** (MIT) is used by `Yenscript.Core`.

Decision (December 2026): stay on `2.0.0-beta2`. It is the newest version
published on NuGet; there is no stable 2.x release to upgrade to. The older
`1.1.1` is stable but older than the pinned beta, so moving to it would trade a
known-tested dependency for an older one without a clear maintenance win.

Risk accepted: a pre-release dependency in the compiler frontend. Mitigations:
the version is pinned, the whole grammar is covered by parser tests and the
fixture baseline, and `Lowering` does not rely on FParsec behavior outside the
parse result. Revisit when a stable 2.x is published; that migration must keep
diagnostic codes and positions unchanged.

## Runtime, CLI, and tooling

| Dependency | Version | Scope | Notes |
| --- | --- | --- | --- |
| .NET SDK | 9.0.100+ (`global.json`, `latestMajor`) | build | Newer SDKs are allowed |
| .NET runtime | 9.0.x, pinned `9.0.23` in `Directory.Build.props` | managed execution and tests | Published AOT binaries are self-contained |
| `System.CommandLine` | 2.0.0 | CLI | MIT |
| WABT (`wat2wasm`) | 1.0.42 | embedded in the CLI; test tooling | Assembles WAT; Windows/Linux x64 binaries are unmodified official releases, Apache-2.0 |
| Wasmtime | 38.0.0 | tests and examples only | Python package; Rust host pins 38 with `Cargo.lock` |
| xUnit, FsCheck | 2.9.2 / 3.2.0 | tests | Not shipped |

## Lock files and security review

All four Yenscript projects have committed `packages.lock.json` dependency
lock files. `Directory.Build.props` enables `RestorePackagesWithLockFile`, and
CI restores with `--locked-mode` so an unreviewed transitive change fails the
build instead of silently entering a release.

Review performed on 2026-12-20: `dotnet list Yenscript.sln package --vulnerable
--include-transitive` reported no known vulnerable packages for
`Yenscript.Core`, `Yenscript.Cli`, `Yenscript.Core.Tests`, or
`Yenscript.Cli.Tests` against the configured NuGet sources.

The FParsec `2.0.0-beta2` prerelease risk remains explicitly accepted above:
the version is pinned, parse behavior is covered by the grammar tests and
fixture baseline, and upgrades require a deliberate lock-file update and test
run. Revisit that decision when a stable 2.x release is available.
