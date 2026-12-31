"""Minimal Wasmtime embedder: python -I scripts/run-wasm.py program.wasm.
Requires wasmtime==38.0.0. No WASI imports or OS permissions are linked.
The host caps fuel and memory, and treats one instance as one execution.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import random
import sys
import time
import wasmtime


def run(filename, fuel, max_memory_mib):
    path = Path(filename)
    binary = path.read_bytes()
    metadata_path = path.with_suffix(".meta.json")
    metadata = json.loads(metadata_path.read_text()) if metadata_path.exists() else None
    if metadata and metadata["wasmSha256"] != hashlib.sha256(binary).hexdigest():
        raise ValueError("Stale source metadata: binary checksum mismatch")
    config = wasmtime.Config()
    config.consume_fuel = True
    engine = wasmtime.Engine(config)
    store = wasmtime.Store(engine)
    store.set_fuel(fuel)
    store.set_limits(memory_size=max_memory_mib * 1024 * 1024)
    linker = wasmtime.Linker(engine)
    for level in ("print", "warning", "error"):
        def callback(caller, ptr, length, level=level):
            memory = caller.get("memory")
            if ptr < 0 or length < 0 or ptr + length > memory.data_len(caller):
                raise wasmtime.Trap("Invalid console string range")
            text = bytes(memory.read(caller, ptr, ptr + length)).decode("utf-8")
            print(text if level == "print" else level + ": " + text,
                  file=sys.stdout if level == "print" else sys.stderr)
        linker.define_func("env", "console_" + level,
                           wasmtime.FuncType([wasmtime.ValType.i32(), wasmtime.ValType.i32()], []),
                           callback, access_caller=True)
    def console_read(caller, ptr, capacity):
        memory = caller.get("memory")
        if ptr < 0 or capacity < 0 or ptr + capacity > memory.data_len(caller):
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
            memory.write(caller, data, ptr)
        return len(data)
    linker.define_func("env", "console_read",
                       wasmtime.FuncType([wasmtime.ValType.i32(), wasmtime.ValType.i32()],
                                         [wasmtime.ValType.i32()]),
                       console_read, access_caller=True)
    def console_write(caller, ptr, length):
        memory = caller.get("memory")
        if ptr < 0 or length < 0 or ptr + length > memory.data_len(caller):
            raise wasmtime.Trap("Invalid console string range")
        sys.stdout.write(bytes(memory.read(caller, ptr, ptr + length)).decode("utf-8"))
        sys.stdout.flush()
    linker.define_func("env", "console_write",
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
    linker.define_func("env", "console_control",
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
    linker.define_func("env", "console_beep",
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
    def read_host_string(caller, ptr, length):
        memory = caller.get("memory")
        if ptr < 0 or length < 0 or ptr + length > memory.data_len(caller):
            raise wasmtime.Trap("Invalid host string range")
        return bytes(memory.read(caller, ptr, ptr + length)).decode("utf-8")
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
        name = read_host_string(caller, ptr, length)
        return len(os.environ.get(name, "").encode("utf-8"))
    def os_env_byte(caller, ptr, length, position):
        name = read_host_string(caller, ptr, length)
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
        path = read_host_string(caller, ptr, length)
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
    fs_read_string = read_host_string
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
    module = wasmtime.Module(engine, binary)
    instance = linker.instantiate(store, module)
    try:
        instance.exports(store)["_start"](store)
    except wasmtime.Trap as trap:
        print("WASM trap:", trap, file=sys.stderr)
        if metadata:
            for frame in trap.frames:
                locations = [m for m in metadata["mappings"]
                             if m["functionIndex"] == frame.func_index and m["offset"] == frame.module_offset]
                if locations:
                    location = locations[0]
                    print(f"  --> {metadata['source']}:{location['line']}:{location['column']}", file=sys.stderr)
                    break
        return 1
    return 0


def main(argv):
    parser = argparse.ArgumentParser(
        description="Run a compiled Yenscript module once with bounded fuel and memory; no WASI.")
    parser.add_argument("filename", help="path to the .wasm file")
    parser.add_argument("--fuel", type=int, default=1_000_000,
                        help="fuel budget for the single _start invocation (default: 1000000)")
    parser.add_argument("--max-memory-mib", type=int, default=64,
                        help="memory ceiling in MiB (default: 64)")
    args = parser.parse_args(argv)
    return run(args.filename, args.fuel, args.max_memory_mib)


if __name__ == "__main__":
    try:
        raise SystemExit(main(sys.argv[1:]))
    except (OSError, ValueError, wasmtime.WasmtimeError) as error:
        print("Host error:", error, file=sys.stderr)
        raise SystemExit(1)
