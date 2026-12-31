"""Run scripted console/TUI fixtures with a simulated interactive host.

This is intentionally separate from the generic fixture runners: normal test
hosts must report no cursor/mouse capability, while this host explicitly claims
the capabilities it scripts.
"""

from pathlib import Path
import subprocess
import sys

import wasmtime


ROOT = Path(__file__).resolve().parents[1]
FIXTURES = ROOT / "tests" / "ConsoleIntegration"
OUT = ROOT / "artifacts" / "console-integration"
CLI = ROOT / "src" / "Yenscript.Cli" / "bin" / "Release" / "net9.0" / "yenscriptc.dll"


def compile_fixtures():
    OUT.mkdir(parents=True, exist_ok=True)
    for source in sorted(FIXTURES.glob("*.ys")):
        subprocess.run(
            [
                "dotnet",
                str(CLI),
                "build",
                str(source),
                "-o",
                str(OUT / (source.stem + ".wasm")),
            ],
            cwd=ROOT,
            check=True,
        )


def pack_mouse(kind, button, x, y):
    return (kind & 7) | ((button & 7) << 3) | ((x & 8191) << 6) | ((y & 8191) << 19)


class ConsoleHost:
    def __init__(self, scenario):
        self.scenario = scenario
        self.messages = []
        self.writes = []
        self.control_calls = []
        self.reads = list(scenario.get("reads", []))
        self.read_keys = dict(scenario.get("read_key", {}))
        self.poll_key = scenario.get("poll_key", -1)
        self.read_char = scenario.get("read_char", -1)
        self.eof_value = scenario.get("eof", 0)
        self.caps = scenario.get("caps", 0)
        self.cursor = scenario.get("cursor", (4, 7))
        self.mouse_events = list(scenario.get("mouse_events", []))
        self.sizes = scenario.get("sizes", [(80, 24)])
        self.width_index = 0
        self.height_index = 0
        self.raw_mode = False
        self.echo = True
        self.mouse_enabled = False
        self.alt_screen = False
        self.text_color = 7
        self.background_color = 0

    def snapshot(self):
        return self.raw_mode, self.echo, self.mouse_enabled, self.alt_screen

    def restore_terminal(self):
        if self.raw_mode or not self.echo or self.mouse_enabled or self.alt_screen:
            self.writes.append("\x1b[?1049l\x1b[0m\x1b[?25h")
        self.raw_mode = False
        self.echo = True
        self.mouse_enabled = False
        self.alt_screen = False

    def read(self):
        return self.reads.pop(0) if self.reads else ""

    def write(self, text):
        self.writes.append(text)
        if "\x1b[?1049h" in text:
            self.alt_screen = True
        if "\x1b[?1049l" in text:
            self.alt_screen = False

    def control(self, command, argument):
        self.control_calls.append((command, argument))
        if command == 0:
            index = min(self.width_index, len(self.sizes) - 1)
            self.width_index += 1
            return self.sizes[index][0]
        if command == 1:
            index = min(self.height_index, len(self.sizes) - 1)
            self.height_index += 1
            return self.sizes[index][1]
        if command == 2:
            return self.scenario.get("is_tty", 0)
        if command == 3:
            return self.read_keys.get(argument, -1)
        if command == 4:
            return self.poll_key
        if command == 5:
            return self.read_char
        if command == 6:
            return self.eof_value
        if command == 7:
            self.raw_mode = argument != 0
            return 1
        if command == 8:
            self.echo = argument != 0
            return 1
        if command == 9:
            return 0
        if command == 10:
            return 1
        if command == 11:
            return self.scenario.get("ansi", 0)
        if command == 12:
            return self.cursor[0] if self.caps & 1 else -1
        if command == 13:
            return self.cursor[1] if self.caps & 1 else -1
        if command == 14:
            return self.caps
        if command == 15:
            if not (self.caps & 2) or not self.mouse_enabled or not self.mouse_events:
                return 0
            return pack_mouse(*self.mouse_events.pop(0))
        if command == 16:
            if self.caps & 2:
                self.mouse_enabled = argument != 0
                return 1
            return 0
        return 0


def read_host_string(caller, pointer, length):
    if pointer < 0 or length < 0:
        raise wasmtime.Trap("Invalid console string range")
    memory = caller.get("memory")
    if pointer + length > memory.data_len(caller):
        raise wasmtime.Trap("Invalid console string range")
    return bytes(memory.read(caller, pointer, pointer + length)).decode("utf-8")


def build_linker(host):
    config = wasmtime.Config()
    config.consume_fuel = True
    engine = wasmtime.Engine(config)
    store = wasmtime.Store(engine)
    store.set_fuel(5_000_000)
    linker = wasmtime.Linker(engine)
    i32 = wasmtime.ValType.i32()
    i32_to_i32 = wasmtime.FuncType([i32, i32], [i32])
    i32_pair_to_void = wasmtime.FuncType([i32, i32], [])

    for level in ("print", "warning", "error"):
        def callback(caller, pointer, length, level=level):
            host.messages.append((level, read_host_string(caller, pointer, length)))

        linker.define_func("env", "console_" + level, i32_pair_to_void, callback, access_caller=True)

    def console_read(caller, pointer, capacity):
        memory = caller.get("memory")
        if pointer < 0 or capacity < 0 or pointer + capacity > memory.data_len(caller):
            raise wasmtime.Trap("Invalid console input buffer")
        data = host.read().encode("utf-8")
        if len(data) > capacity:
            data = data[:capacity]
        if data:
            memory.write(caller, data, pointer)
        return len(data)

    linker.define_func("env", "console_read", i32_to_i32, console_read, access_caller=True)

    def console_write(caller, pointer, length):
        host.write(read_host_string(caller, pointer, length))

    linker.define_func("env", "console_write", i32_pair_to_void, console_write, access_caller=True)

    def console_control(command, argument):
        return host.control(command, argument)

    linker.define_func("env", "console_control", i32_to_i32, console_control)

    def console_beep(duration, frequency):
        if duration < 0 or frequency < 37 or frequency > 32767:
            raise wasmtime.Trap("Invalid console beep parameters")

    linker.define_func("env", "console_beep", i32_pair_to_void, console_beep)

    linker.define_func(
        "env",
        "console_get_text_color",
        wasmtime.FuncType([], [i32]),
        lambda: host.text_color,
    )
    linker.define_func(
        "env",
        "console_set_text_color",
        wasmtime.FuncType([i32], []),
        lambda value: setattr(host, "text_color", value),
    )
    linker.define_func(
        "env",
        "console_get_background_color",
        wasmtime.FuncType([], [i32]),
        lambda: host.background_color,
    )
    linker.define_func(
        "env",
        "console_set_background_color",
        wasmtime.FuncType([i32], []),
        lambda value: setattr(host, "background_color", value),
    )
    def console_reset_color():
        host.text_color = 7
        host.background_color = 0

    linker.define_func(
        "env",
        "console_reset_color",
        wasmtime.FuncType([], []),
        console_reset_color,
    )
    return engine, store, linker


def run_case(name, scenario, expected_messages, **expectations):
    host = ConsoleHost(scenario)
    engine, store, linker = build_linker(host)
    module = wasmtime.Module.from_file(engine, str(OUT / (name + ".wasm")))
    instance = linker.instantiate(store, module)
    trapped = False
    try:
        instance.exports(store)["_start"](store)
    except wasmtime.Trap:
        trapped = True

    before_restore = host.snapshot()
    writes_before_restore = list(host.writes)
    host.restore_terminal()
    after_restore = host.snapshot()

    assert trapped == expectations.get("expect_trap", False), (name, trapped)
    assert host.messages == expected_messages, (name, host.messages)
    if "expected_writes" in expectations:
        assert writes_before_restore == expectations["expected_writes"], (
            name,
            writes_before_restore,
        )
    if "expected_state_before_restore" in expectations:
        assert before_restore == expectations["expected_state_before_restore"], (
            name,
            before_restore,
        )
    if expectations.get("expect_host_restore"):
        assert after_restore == (False, True, False, False), (name, after_restore)
    for command in expectations.get("forbidden_control_calls", []):
        assert all(entry[0] != command for entry in host.control_calls), (
            name,
            command,
            host.control_calls,
        )
    if "expected_control_arguments" in expectations:
        for command, argument in expectations["expected_control_arguments"]:
            assert (command, argument) in host.control_calls, (name, command, argument)


def main():
    compile_fixtures()

    run_case(
        "input",
        {
            "is_tty": 1,
            "ansi": 1,
            "reads": ["hello"],
            "read_key": {0: 65},
            "poll_key": 66,
            "read_char": 67,
        },
        [
            ("print", "line=hello"),
            ("print", "key=65"),
            ("print", "poll=66"),
            ("print", "char=67"),
        ],
    )
    run_case(
        "poll",
        {"is_tty": 1, "ansi": 1, "read_key": {0: 90, 250: -1}, "poll_key": 89},
        [
            ("print", "immediate=90"),
            ("print", "timeout=-1"),
            ("print", "poll=89"),
        ],
    )
    run_case(
        "eof",
        {
            "is_tty": 1,
            "ansi": 1,
            "eof": 1,
            "reads": [""],
            "read_key": {1: -1},
            "read_char": -1,
            "poll_key": -1,
        },
        [
            ("print", "eof=true"),
            ("print", "line="),
            ("print", "key=-1"),
            ("print", "char=-1"),
            ("print", "poll=-1"),
        ],
    )
    run_case(
        "capabilities",
        {"is_tty": 0, "ansi": 0, "caps": 0},
        [
            ("print", "caps=0"),
            ("print", "cursor-supported=false"),
            ("print", "mouse-supported=false"),
            ("print", "cursor=-1,-1"),
            ("print", "no-mouse-event"),
        ],
        forbidden_control_calls=[12, 13, 15],
    )
    run_case(
        "capabilities",
        {"is_tty": 1, "ansi": 1, "caps": 3, "cursor": (4, 7), "mouse_events": []},
        [
            ("print", "caps=3"),
            ("print", "cursor-supported=true"),
            ("print", "mouse-supported=true"),
            ("print", "cursor=4,7"),
            ("print", "no-mouse-event"),
        ],
    )
    run_case(
        "mouse",
        {
            "is_tty": 1,
            "ansi": 1,
            "caps": 3,
            "mouse_events": [(2, 0, 3, 5), (4, 1, 10, 2)],
        },
        [
            ("print", "down,3,5,0"),
            ("print", "wheel,10,2,1"),
        ],
        expected_state_before_restore=(False, True, False, False),
        expected_control_arguments=[(16, 1), (16, 0)],
    )
    run_case(
        "alt-screen",
        {"is_tty": 1, "ansi": 1, "caps": 0},
        [("print", "alt-screen-ok")],
        expected_writes=["\x1b[?1049h", "alt-body", "\x1b[?1049l"],
    )
    run_case(
        "resize",
        {"is_tty": 1, "ansi": 1, "caps": 0, "sizes": [(80, 24), (120, 40)]},
        [
            ("print", "first=80x24"),
            ("print", "second=120x40"),
        ],
    )
    run_case(
        "restore",
        {"is_tty": 1, "ansi": 1, "caps": 3},
        [("print", "restore-ok")],
        expected_writes=[
            "\x1b[?1049h",
            "\x1b[?25l",
            "\x1b[?1049l\x1b[0m\x1b[?25h",
        ],
        expected_state_before_restore=(False, True, False, False),
    )
    run_case(
        "restore-trap",
        {"is_tty": 1, "ansi": 1, "caps": 3},
        [("print", "before-trap")],
        expect_trap=True,
        expected_writes=["\x1b[?1049h"],
        expect_host_restore=True,
    )

    print("All scripted console/TUI fixtures passed.")


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        print(f"Console/TUI integration failed: {error}", file=sys.stderr)
        raise
