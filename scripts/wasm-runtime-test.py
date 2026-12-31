"""Run a compiled WASM fixture with bounded fuel and no WASI permissions.
Development dependency: wasmtime==38.0.0. Arguments: path/to/fixture.wasm.
"""
import hashlib
import json
import os
from pathlib import Path
import random
import sys
import time
import wasmtime


def run(filename):
    path = Path(filename)
    config = wasmtime.Config()
    config.consume_fuel = True
    engine = wasmtime.Engine(config)
    store = wasmtime.Store(engine)
    # The config fixture parses five configuration formats and needs a little
    # more headroom than the small language fixtures.
    store.set_fuel(2_000_000)
    linker = wasmtime.Linker(engine)
    messages = []
    def read(caller, pointer, length):
        memory = caller.get("memory")
        if pointer < 0 or length < 0 or pointer + length > memory.data_len(caller):
            raise wasmtime.Trap("Invalid host string range")
        return bytes(memory.read(caller, pointer, pointer + length)).decode("utf-8")
    for level in ("print", "warning", "error"):
        def callback(caller, pointer, length, level=level):
            messages.append((level, read(caller, pointer, length)))
        signature = wasmtime.FuncType([wasmtime.ValType.i32(), wasmtime.ValType.i32()], [])
        linker.define_func("env", "console_" + level, signature, callback, access_caller=True)
    def console_read(caller, pointer, capacity):
        memory = caller.get("memory")
        if pointer < 0 or capacity < 0 or pointer + capacity > memory.data_len(caller):
            raise wasmtime.Trap("Invalid console input buffer")
        line = sys.stdin.readline()
        if line.endswith("\n"):
            line = line[:-1]
        if line.endswith("\r"):
            line = line[:-1]
        data = line.encode("utf-8")
        if len(data) > capacity:
            data = data[:capacity]
        if data:
            memory.write(caller, data, pointer)
        return len(data)
    linker.define_func(
        "env", "console_read",
        wasmtime.FuncType([wasmtime.ValType.i32(), wasmtime.ValType.i32()],
                          [wasmtime.ValType.i32()]),
        console_read, access_caller=True)
    def console_write(caller, pointer, length):
        sys.stdout.write(read(caller, pointer, length))
        sys.stdout.flush()
    linker.define_func(
        "env", "console_write",
        wasmtime.FuncType([wasmtime.ValType.i32(), wasmtime.ValType.i32()], []),
        console_write, access_caller=True)
    def console_control(command, argument):
        if command == 0:
            return 80
        if command == 1:
            return 24
        if command in (2, 11):
            return 1 if sys.stdout.isatty() else 0
        if command == 9:
            sys.stdout.flush()
            return 0
        if command in (3, 4, 5):
            return -1
        if command in (12, 13):
            return -1
        return 0
    linker.define_func(
        "env", "console_control",
        wasmtime.FuncType([wasmtime.ValType.i32(), wasmtime.ValType.i32()],
                          [wasmtime.ValType.i32()]),
        console_control)
    def console_beep(duration, frequency):
        if duration < 0 or frequency < 37 or frequency > 32767:
            raise wasmtime.Trap("Invalid console beep parameters")
        if duration == 0:
            return
        if sys.platform == "win32":
            try:
                import winsound
                winsound.Beep(frequency, duration)
            except (ImportError, RuntimeError):
                pass
        else:
            sys.stdout.write("\a")
            sys.stdout.flush()
    linker.define_func(
        "env", "console_beep",
        wasmtime.FuncType([wasmtime.ValType.i32(), wasmtime.ValType.i32()], []),
        console_beep)
    color_foreground = [30, 34, 32, 36, 31, 35, 33, 37, 90, 94, 92, 96, 91, 95, 93, 97]
    color_background = [40, 44, 42, 46, 41, 45, 43, 47, 100, 104, 102, 106, 101, 105, 103, 107]
    console_colors = {"text": 7, "background": 0}
    def get_text_color():
        return console_colors["text"]
    def set_text_color(value):
        if value < 0 or value > 15:
            raise wasmtime.Trap("Invalid console color")
        console_colors["text"] = value
        sys.stdout.write("\x1b[" + str(color_foreground[value]) + "m")
        sys.stdout.flush()
    def get_background_color():
        return console_colors["background"]
    def set_background_color(value):
        if value < 0 or value > 15:
            raise wasmtime.Trap("Invalid console color")
        console_colors["background"] = value
        sys.stdout.write("\x1b[" + str(color_background[value]) + "m")
        sys.stdout.flush()
    def reset_color():
        console_colors["text"] = 7
        console_colors["background"] = 0
        sys.stdout.write("\x1b[0m")
        sys.stdout.flush()
    linker.define_func("env", "console_get_text_color",
                       wasmtime.FuncType([], [wasmtime.ValType.i32()]), get_text_color)
    linker.define_func("env", "console_set_text_color",
                       wasmtime.FuncType([wasmtime.ValType.i32()], []), set_text_color)
    linker.define_func("env", "console_get_background_color",
                       wasmtime.FuncType([], [wasmtime.ValType.i32()]), get_background_color)
    linker.define_func("env", "console_set_background_color",
                       wasmtime.FuncType([wasmtime.ValType.i32()], []), set_background_color)
    linker.define_func("env", "console_reset_color",
                       wasmtime.FuncType([], []), reset_color)
    def random_bits():
        value = random.getrandbits(32)
        return value - (1 << 32) if value >= (1 << 31) else value
    linker.define_func("env", "random_bits",
                       wasmtime.FuncType([], [wasmtime.ValType.i32()]),
                       random_bits)
    os_args = [os.fsencode(value) for value in sys.argv[2:]]
    os_started = time.monotonic_ns()
    def os_arg_length(index):
        if index < 0 or index >= len(os_args):
            raise wasmtime.Trap("Invalid os.args index")
        return len(os_args[index])
    def os_arg_byte(index, position):
        if index < 0 or index >= len(os_args):
            raise wasmtime.Trap("Invalid os.args index")
        data = os_args[index]
        if position < 0 or position >= len(data):
            raise wasmtime.Trap("Invalid os.arg byte index")
        return data[position]
    def os_env_length(caller, ptr, length):
        name = read(caller, ptr, length)
        return len(os.environ.get(name, "").encode("utf-8"))
    def os_env_byte(caller, ptr, length, position):
        name = read(caller, ptr, length)
        data = os.environ.get(name, "").encode("utf-8")
        if position < 0 or position >= len(data):
            raise wasmtime.Trap("Invalid os.env byte index")
        return data[position]
    def os_cwd_length():
        return len(os.getcwdb())
    def os_cwd_byte(position):
        data = os.getcwdb()
        if position < 0 or position >= len(data):
            raise wasmtime.Trap("Invalid os.cwd byte index")
        return data[position]
    def os_chdir(caller, ptr, length):
        path = read(caller, ptr, length)
        try:
            os.chdir(path)
        except OSError as error:
            raise wasmtime.Trap("os.chdir failed: " + str(error))
    def os_sleep_millis(milliseconds):
        if milliseconds < 0:
            raise wasmtime.Trap("Invalid os.sleepMillis duration")
        time.sleep(milliseconds / 1000.0)
    def os_exit(code):
        os._exit(int(code))
    def os_monotonic_millis():
        return min(2147483647, (time.monotonic_ns() - os_started) // 1_000_000)
    def os_monotonic_micros():
        return min(2147483647, (time.monotonic_ns() - os_started) // 1_000)
    i32_type = wasmtime.ValType.i32()
    fs_read_string = read
    fs_read_cache = {}
    fs_list_cache = {}

    def fs_fail(operation, error):
        raise wasmtime.Trap("os.fs." + operation + " failed: " + str(error))

    def fs_path(caller, ptr, length):
        return fs_read_string(caller, ptr, length)

    def os_fs_exists(caller, ptr, length):
        return int(os.path.exists(fs_path(caller, ptr, length)))

    def os_fs_is_file(caller, ptr, length):
        return int(os.path.isfile(fs_path(caller, ptr, length)))

    def os_fs_is_dir(caller, ptr, length):
        return int(os.path.isdir(fs_path(caller, ptr, length)))

    def os_fs_read_length(caller, ptr, length):
        path = fs_path(caller, ptr, length)
        try:
            with open(path, "rb") as file:
                data = file.read()
        except OSError as error:
            fs_fail("read", error)
        fs_read_cache[path] = data
        return len(data)

    def os_fs_read_byte(caller, ptr, length, position):
        path = fs_path(caller, ptr, length)
        data = fs_read_cache.get(path)
        if data is None:
            os_fs_read_length(caller, ptr, length)
            data = fs_read_cache.get(path, b"")
        if position < 0 or position >= len(data):
            raise wasmtime.Trap("Invalid os.fs.read byte index")
        return data[position]

    def os_fs_write(caller, ptr, length, content_ptr, content_length):
        path = fs_path(caller, ptr, length)
        contents = fs_read_string(caller, content_ptr, content_length).encode("utf-8")
        try:
            with open(path, "wb") as file:
                file.write(contents)
        except OSError as error:
            fs_fail("write", error)
        fs_read_cache.clear()
        fs_list_cache.clear()

    def os_fs_append(caller, ptr, length, content_ptr, content_length):
        path = fs_path(caller, ptr, length)
        contents = fs_read_string(caller, content_ptr, content_length).encode("utf-8")
        try:
            with open(path, "ab") as file:
                file.write(contents)
        except OSError as error:
            fs_fail("append", error)
        fs_read_cache.clear()
        fs_list_cache.clear()

    def os_fs_mkdir(caller, ptr, length):
        path = fs_path(caller, ptr, length)
        try:
            os.mkdir(path)
        except OSError as error:
            fs_fail("makeDirectory", error)
        fs_list_cache.clear()

    def os_fs_mkdir_all(caller, ptr, length):
        path = fs_path(caller, ptr, length)
        try:
            os.makedirs(path, exist_ok=True)
        except OSError as error:
            fs_fail("makeDirectoryAll", error)
        fs_list_cache.clear()

    def os_fs_remove_file(caller, ptr, length):
        path = fs_path(caller, ptr, length)
        try:
            os.remove(path)
        except OSError as error:
            fs_fail("removeFile", error)
        fs_read_cache.clear()
        fs_list_cache.clear()

    def os_fs_remove_dir(caller, ptr, length):
        path = fs_path(caller, ptr, length)
        try:
            os.rmdir(path)
        except OSError as error:
            fs_fail("removeDirectory", error)
        fs_read_cache.clear()
        fs_list_cache.clear()

    def os_fs_rename(caller, old_ptr, old_length, new_ptr, new_length):
        old_path = fs_read_string(caller, old_ptr, old_length)
        new_path = fs_read_string(caller, new_ptr, new_length)
        try:
            os.rename(old_path, new_path)
        except OSError as error:
            fs_fail("rename", error)
        fs_read_cache.clear()
        fs_list_cache.clear()

    def fs_list_entries(path):
        entries = fs_list_cache.get(path)
        if entries is None:
            try:
                names = sorted(os.listdir(path))
                entries = [name.encode("utf-8") for name in names]
            except OSError as error:
                fs_fail("listDirectory", error)
            fs_list_cache[path] = entries
        return entries

    def os_fs_list_count(caller, ptr, length):
        return len(fs_list_entries(fs_read_string(caller, ptr, length)))

    def os_fs_list_length(caller, ptr, length, index):
        entries = fs_list_entries(fs_read_string(caller, ptr, length))
        if index < 0 or index >= len(entries):
            raise wasmtime.Trap("Invalid os.fs.list index")
        return len(entries[index])

    def os_fs_list_byte(caller, ptr, length, index, position):
        entries = fs_list_entries(fs_read_string(caller, ptr, length))
        if index < 0 or index >= len(entries):
            raise wasmtime.Trap("Invalid os.fs.list index")
        entry = entries[index]
        if position < 0 or position >= len(entry):
            raise wasmtime.Trap("Invalid os.fs.list byte index")
        return entry[position]

    linker.define_func("env", "os_fs_exists", wasmtime.FuncType([i32_type, i32_type], [i32_type]), os_fs_exists, access_caller=True)
    linker.define_func("env", "os_fs_is_file", wasmtime.FuncType([i32_type, i32_type], [i32_type]), os_fs_is_file, access_caller=True)
    linker.define_func("env", "os_fs_is_dir", wasmtime.FuncType([i32_type, i32_type], [i32_type]), os_fs_is_dir, access_caller=True)
    linker.define_func("env", "os_fs_read_length", wasmtime.FuncType([i32_type, i32_type], [i32_type]), os_fs_read_length, access_caller=True)
    linker.define_func("env", "os_fs_read_byte", wasmtime.FuncType([i32_type, i32_type, i32_type], [i32_type]), os_fs_read_byte, access_caller=True)
    linker.define_func("env", "os_fs_write", wasmtime.FuncType([i32_type, i32_type, i32_type, i32_type], []), os_fs_write, access_caller=True)
    linker.define_func("env", "os_fs_append", wasmtime.FuncType([i32_type, i32_type, i32_type, i32_type], []), os_fs_append, access_caller=True)
    linker.define_func("env", "os_fs_mkdir", wasmtime.FuncType([i32_type, i32_type], []), os_fs_mkdir, access_caller=True)
    linker.define_func("env", "os_fs_mkdir_all", wasmtime.FuncType([i32_type, i32_type], []), os_fs_mkdir_all, access_caller=True)
    linker.define_func("env", "os_fs_remove_file", wasmtime.FuncType([i32_type, i32_type], []), os_fs_remove_file, access_caller=True)
    linker.define_func("env", "os_fs_remove_dir", wasmtime.FuncType([i32_type, i32_type], []), os_fs_remove_dir, access_caller=True)
    linker.define_func("env", "os_fs_rename", wasmtime.FuncType([i32_type, i32_type, i32_type, i32_type], []), os_fs_rename, access_caller=True)
    linker.define_func("env", "os_fs_list_count", wasmtime.FuncType([i32_type, i32_type], [i32_type]), os_fs_list_count, access_caller=True)
    linker.define_func("env", "os_fs_list_length", wasmtime.FuncType([i32_type, i32_type, i32_type], [i32_type]), os_fs_list_length, access_caller=True)
    linker.define_func("env", "os_fs_list_byte", wasmtime.FuncType([i32_type, i32_type, i32_type, i32_type], [i32_type]), os_fs_list_byte, access_caller=True)
    linker.define_func("env", "os_args_count", wasmtime.FuncType([], [i32_type]), lambda: len(os_args))
    linker.define_func("env", "os_arg_length", wasmtime.FuncType([i32_type], [i32_type]), os_arg_length)
    linker.define_func("env", "os_arg_byte", wasmtime.FuncType([i32_type, i32_type], [i32_type]), os_arg_byte)
    linker.define_func("env", "os_env_length", wasmtime.FuncType([i32_type, i32_type], [i32_type]), os_env_length, access_caller=True)
    linker.define_func("env", "os_env_byte", wasmtime.FuncType([i32_type, i32_type, i32_type], [i32_type]), os_env_byte, access_caller=True)
    linker.define_func("env", "os_cwd_length", wasmtime.FuncType([], [i32_type]), os_cwd_length)
    linker.define_func("env", "os_cwd_byte", wasmtime.FuncType([i32_type], [i32_type]), os_cwd_byte)
    linker.define_func("env", "os_chdir", wasmtime.FuncType([i32_type, i32_type], []), os_chdir, access_caller=True)
    linker.define_func("env", "os_now_seconds", wasmtime.FuncType([], [i32_type]), lambda: int(time.time()))
    linker.define_func("env", "os_monotonic_millis", wasmtime.FuncType([], [i32_type]), os_monotonic_millis)
    linker.define_func("env", "os_monotonic_micros", wasmtime.FuncType([], [i32_type]), os_monotonic_micros)
    linker.define_func("env", "os_sleep_millis", wasmtime.FuncType([i32_type], []), os_sleep_millis)
    linker.define_func("env", "os_exit", wasmtime.FuncType([i32_type], []), os_exit)
    i32 = wasmtime.ValType.i32()
    if path.stem == "external":
        linker.define_func("host", "add", wasmtime.FuncType([i32, i32], [i32]), lambda a,b:a+b)
        linker.define_func("host", "identity", wasmtime.FuncType([i32], [i32]), lambda a:a)
        linker.define_func("host", "record", wasmtime.FuncType([i32,i32], []),
                           lambda caller,p,n:messages.append(("record",read(caller,p,n))), access_caller=True)
    if path.stem == "package-code":
        linker.define_func("host", "add", wasmtime.FuncType([i32, i32], [i32]), lambda a,b:a+b)
    if path.stem == "objects":
        counters = {1:0}
        linker.define_func("host", "counter_create", wasmtime.FuncType([], [i32]), lambda:1)
        linker.define_func("host", "counter_default", wasmtime.FuncType([], [i32]), lambda:1)
        linker.define_func("host", "counter_get", wasmtime.FuncType([i32], [i32]), lambda handle:counters[handle])
        linker.define_func("host", "counter_set", wasmtime.FuncType([i32,i32], []), lambda h,v:counters.__setitem__(h,v))
        def add(handle, amount):
            counters[handle] += amount
            return counters[handle]
        linker.define_func("host", "counter_add", wasmtime.FuncType([i32,i32], [i32]), add)
    module = wasmtime.Module.from_file(engine, str(path))
    instance = linker.instantiate(store, module)
    assert not messages, "Instantiation must not execute main"
    meta = json.loads(path.with_suffix(".meta.json").read_text())
    binary = path.read_bytes()
    assert hashlib.sha256(binary).hexdigest() == meta["wasmSha256"]
    # At decoded instruction boundaries, opcode 0x01 is an actual nop, not an
    # immediate byte or string payload. Every source marker must survive assembly.
    import re
    points = [(int(line), int(column)) for line, column in
              re.findall(r"nop ;; ys:(\d+):(\d+)", path.with_suffix(".wat").read_text(encoding="utf-8"))]
    markers = [entry for entry in meta["mappings"] if binary[entry["offset"]] == 0x01]
    assert len(markers) == len(points), "Source-marker count changed during assembly"
    assert [(entry["line"], entry["column"]) for entry in markers] == points
    baseline_path = Path(__file__).resolve().parents[1] / "tests/Yenscript.Core.Tests/Fixtures/Wasm/ir-baseline.json"
    baseline = json.loads(baseline_path.read_text(encoding="utf-8"))
    fixture = next(entry for entry in baseline["fixtures"] if entry["name"] == path.stem)
    assert meta["version"] == baseline["metaVersion"], "M1.0 must not change metadata version"
    assert len(markers) == fixture["sourceMarkers"], "M1.0 source-marker count regression"
    assert hashlib.sha256(path.with_suffix(".wat").read_bytes()).hexdigest() == fixture["watSha256"], "M1.0 WAT regression"
    assert hashlib.sha256(binary).hexdigest() == fixture["wasmSha256"], "M1.0 WASM regression (pinned WABT 1.0.42 required)"
    trap_lines = {"trap": 5, "bounds": 3, "float-trap": 6, "convert-trap": 4, "random-trap": 4, "fix-random-trap": 4, "const-trap": 5}
    expectations_path = Path(__file__).resolve().parents[1] / "tests/hosts/wasm-expectations.json"
    expectations = json.loads(expectations_path.read_text(encoding="utf-8"))
    assert set(trap_lines) == set(expectations["traps"])
    trapped = False
    try:
        instance.exports(store)["_start"](store)
    except wasmtime.Trap as trap:
        if path.stem not in trap_lines:
            raise
        trapped = True
        locations = []
        for frame in trap.frames:
            locations = [m for m in meta["mappings"] if m["functionIndex"] == frame.func_index and m["offset"] == frame.module_offset]
            if locations:
                break
        assert locations and locations[0]["line"] == trap_lines[path.stem], locations
        print("Trap mapped to source line", locations[0]["line"], "at binary offset", frame.module_offset)
    if path.stem in trap_lines:
        assert trapped, "Expected integer division trap"
    else:
        expected = [tuple(entry) for entry in expectations["outputs"][path.stem]]
        assert messages == expected, messages
    if path.stem == "exports":
        recorded = {entry["name"] for entry in meta.get("exports", [])}
        assert recorded == {"add", "negate"}, recorded
        funcs = instance.exports(store)
        assert funcs["add"](store, 2, 3) == 5
        assert funcs["negate"](store, 1) == 0
        assert funcs["negate"](store, 0) == 1
        print("exports callable from the host")
    exports = instance.exports(store)
    pointer = exports["alloc"](store, 70_000)
    assert pointer % 8 == 0
    exports["memory"].write(store, b"host-roundtrip", pointer)
    assert bytes(exports["memory"].read(store, pointer, pointer + 14)) == b"host-roundtrip"
    exports["free"](store, pointer, 70_000)
    assert exports["alloc"](store, 70_000) == pointer
    first = exports["alloc"](store,32)
    second = exports["alloc"](store,32)
    exports["free"](store,first,32)
    assert exports["alloc"](store,24) == first
    for args in [(-1,), (2147483647,)]:
        try:
            exports["alloc"](store,*args)
        except wasmtime.Trap:
            pass
        else:
            raise AssertionError("Invalid allocation did not trap")
    try:
        exports["free"](store,second,8)
    except wasmtime.Trap:
        pass
    else:
        raise AssertionError("Mismatched free size did not trap")
    assert exports["alloc"](store,8)>0
    print(path.stem + ": WASM runtime integration passed")


if __name__ == "__main__":
    if len(sys.argv) != 2:
        raise SystemExit("Usage: python -I scripts/wasm-runtime-test.py fixture.wasm")
    run(sys.argv[1])
