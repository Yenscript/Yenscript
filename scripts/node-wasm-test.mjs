// Second-engine harness: runs the compiled fixtures under Node/V8.
// This is embedding-test infrastructure, not part of the compiler. It checks the
// same fixture outputs as scripts/wasm-runtime-test.py, plus metadata exports and
// the alloc/free contract. V8 has no fuel or memory ceiling hook here, so budgeted
// execution stays covered by the Wasmtime harness.
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const scriptDirectory = path.dirname(fileURLToPath(import.meta.url));
const repositoryRoot = path.resolve(scriptDirectory, "..");
const expectationsPath = path.join(repositoryRoot, "tests/hosts/wasm-expectations.json");
const expectations = JSON.parse(fs.readFileSync(expectationsPath, "utf8"));

const generatedExports = new Set(["_start", "alloc", "free"]);
const decoder = new TextDecoder("utf-8", { fatal: true });

function fail(message) {
  throw new Error(message);
}

function runFixture(wasmPath) {
  const stem = path.basename(wasmPath, ".wasm");
  const binary = fs.readFileSync(wasmPath);
  const metaPath = wasmPath.replace(/\.wasm$/, ".meta.json");
  const metadata = fs.existsSync(metaPath)
    ? JSON.parse(fs.readFileSync(metaPath, "utf8"))
    : null;

  if (metadata) {
    const digest = crypto.createHash("sha256").update(binary).digest("hex");
    if (digest !== metadata.wasmSha256) fail(`${stem}: stale metadata (wasm checksum)`);
  }

  const messages = [];
  let instance;
  let memory;

  const readString = (pointer, length) => {
    if (!memory) fail(`${stem}: console called before instantiation`);
    if (pointer < 0 || length < 0 || pointer + length > memory.buffer.byteLength)
      fail(`${stem}: invalid host string range`);
    return decoder.decode(new Uint8Array(memory.buffer, pointer, length));
  };

  const env = {};
  let inputLines = null;
  let inputCursor = 0;
  for (const level of ["print", "warning", "error"]) {
    env[`console_${level}`] = (pointer, length) => {
      messages.push([level, readString(pointer, length)]);
    };
  }
  env.random_bits = () => crypto.randomInt(0, 2 ** 32) - 2 ** 31;
  env.console_read = (pointer, capacity) => {
    if (!memory) fail(`${stem}: console called before instantiation`);
    if (pointer < 0 || capacity < 0 || pointer + capacity > memory.buffer.byteLength)
      fail(`${stem}: invalid console input buffer`);
    if (inputLines === null) inputLines = fs.readFileSync(0, "utf8").split(/\r?\n/);
    const line = inputCursor < inputLines.length ? inputLines[inputCursor++] : "";
    let bytes = Buffer.from(line, "utf8");
    if (bytes.length > capacity) bytes = bytes.subarray(0, capacity);
    new Uint8Array(memory.buffer, pointer, bytes.length).set(bytes);
    return bytes.length;
  };
  env.console_write = (pointer, length) => {
    process.stdout.write(readString(pointer, length));
  };
  env.console_control = (command, argument) => {
    switch (command) {
      case 0: return 80;
      case 1: return 24;
      case 2:
      case 11: return process.stdout.isTTY ? 1 : 0;
      case 3:
      case 4:
      case 5:
      case 12:
      case 13: return -1;
      case 14:
      case 15:
      case 16: return 0;
      default: return 0;
    }
  };
  env.console_beep = (duration, frequency) => {
    if (duration < 0 || frequency < 37 || frequency > 32767)
      fail(`${stem}: invalid console beep parameters`);
    if (duration > 0) process.stdout.write("\x07");
  };
  const colorForeground = [30, 34, 32, 36, 31, 35, 33, 37, 90, 94, 92, 96, 91, 95, 93, 97];
  const colorBackground = [40, 44, 42, 46, 41, 45, 43, 47, 100, 104, 102, 106, 101, 105, 103, 107];
  const consoleColors = { text: 7, background: 0 };
  env.console_get_text_color = () => consoleColors.text;
  env.console_set_text_color = (value) => {
    if (value < 0 || value > 15) fail(`${stem}: invalid console color`);
    consoleColors.text = value;
    process.stdout.write(`\x1b[${colorForeground[value]}m`);
  };
  env.console_get_background_color = () => consoleColors.background;
  env.console_set_background_color = (value) => {
    if (value < 0 || value > 15) fail(`${stem}: invalid console color`);
    consoleColors.background = value;
    process.stdout.write(`\x1b[${colorBackground[value]}m`);
  };
  env.console_reset_color = () => {
    consoleColors.text = 7;
    consoleColors.background = 0;
    process.stdout.write("\x1b[0m");
  };
  const osArgBytes = process.argv.slice(3).map((value) => Buffer.from(value, "utf8"));
  const osStarted = process.hrtime.bigint();
  env.os_args_count = () => osArgBytes.length;
  env.os_arg_length = (index) => {
    if (index < 0 || index >= osArgBytes.length) fail(`${stem}: invalid os.args index`);
    return osArgBytes[index].length;
  };
  env.os_arg_byte = (index, position) => {
    if (index < 0 || index >= osArgBytes.length) fail(`${stem}: invalid os.args index`);
    const data = osArgBytes[index];
    if (position < 0 || position >= data.length) fail(`${stem}: invalid os.arg byte index`);
    return data[position];
  };
  const osEnvBytes = (pointer, length) =>
    Buffer.from(process.env[readString(pointer, length)] ?? "", "utf8");
  env.os_env_length = (pointer, length) => osEnvBytes(pointer, length).length;
  env.os_env_byte = (pointer, length, position) => {
    const data = osEnvBytes(pointer, length);
    if (position < 0 || position >= data.length) fail(`${stem}: invalid os.env byte index`);
    return data[position];
  };
  const osCwdBytes = () => Buffer.from(process.cwd(), "utf8");
  env.os_cwd_length = () => osCwdBytes().length;
  env.os_cwd_byte = (position) => {
    const data = osCwdBytes();
    if (position < 0 || position >= data.length) fail(`${stem}: invalid os.cwd byte index`);
    return data[position];
  };
  env.os_chdir = (pointer, length) => {
    try {
      process.chdir(readString(pointer, length));
    } catch (error) {
      fail(`${stem}: os.chdir failed: ${error.message}`);
    }
  };
  env.os_now_seconds = () => Math.floor(Date.now() / 1000);
  env.os_monotonic_millis = () =>
    Math.min(2147483647, Number((process.hrtime.bigint() - osStarted) / 1000000n));
  env.os_monotonic_micros = () =>
    Math.min(2147483647, Number((process.hrtime.bigint() - osStarted) / 1000n));
  env.os_sleep_millis = (milliseconds) => {
    if (milliseconds < 0) fail(`${stem}: invalid os.sleepMillis duration`);
    Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, milliseconds);
  };
  env.os_exit = (code) => process.exit(code);
  const fsReadCache = new Map();
  const fsListCache = new Map();
  const fsFail = (operation, error) => {
    fail(`${stem}: os.fs.${operation} failed: ${error.message}`);
  };
  const fsPath = (pointer, length) => readString(pointer, length);
  const fsListEntries = (directory) => {
    if (!fsListCache.has(directory)) {
      try {
        fsListCache.set(
          directory,
          fs.readdirSync(directory).sort().map((name) => Buffer.from(name, "utf8")),
        );
      } catch (error) {
        fsFail("listDirectory", error);
      }
    }
    return fsListCache.get(directory);
  };
  env.os_fs_exists = (pointer, length) => (fs.existsSync(fsPath(pointer, length)) ? 1 : 0);
  env.os_fs_is_file = (pointer, length) => {
    try {
      return fs.statSync(fsPath(pointer, length)).isFile() ? 1 : 0;
    } catch {
      return 0;
    }
  };
  env.os_fs_is_dir = (pointer, length) => {
    try {
      return fs.statSync(fsPath(pointer, length)).isDirectory() ? 1 : 0;
    } catch {
      return 0;
    }
  };
  env.os_fs_read_length = (pointer, length) => {
    const path = fsPath(pointer, length);
    try {
      const data = fs.readFileSync(path);
      fsReadCache.set(path, data);
      return data.length;
    } catch (error) {
      fsFail("read", error);
    }
  };
  env.os_fs_read_byte = (pointer, length, position) => {
    const path = fsPath(pointer, length);
    if (!fsReadCache.has(path)) env.os_fs_read_length(pointer, length);
    const data = fsReadCache.get(path);
    if (position < 0 || position >= data.length) fail(`${stem}: invalid os.fs.read byte index`);
    return data[position];
  };
  env.os_fs_write = (pointer, length, contentPointer, contentLength) => {
    const path = fsPath(pointer, length);
    const contents = Buffer.from(readString(contentPointer, contentLength), "utf8");
    try {
      fs.writeFileSync(path, contents);
    } catch (error) {
      fsFail("write", error);
    }
    fsReadCache.clear();
    fsListCache.clear();
  };
  env.os_fs_append = (pointer, length, contentPointer, contentLength) => {
    const path = fsPath(pointer, length);
    const contents = Buffer.from(readString(contentPointer, contentLength), "utf8");
    try {
      fs.appendFileSync(path, contents);
    } catch (error) {
      fsFail("append", error);
    }
    fsReadCache.clear();
    fsListCache.clear();
  };
  env.os_fs_mkdir = (pointer, length) => {
    try {
      fs.mkdirSync(fsPath(pointer, length));
    } catch (error) {
      fsFail("makeDirectory", error);
    }
    fsListCache.clear();
  };
  env.os_fs_mkdir_all = (pointer, length) => {
    try {
      fs.mkdirSync(fsPath(pointer, length), { recursive: true });
    } catch (error) {
      fsFail("makeDirectoryAll", error);
    }
    fsListCache.clear();
  };
  env.os_fs_remove_file = (pointer, length) => {
    try {
      fs.unlinkSync(fsPath(pointer, length));
    } catch (error) {
      fsFail("removeFile", error);
    }
    fsReadCache.clear();
    fsListCache.clear();
  };
  env.os_fs_remove_dir = (pointer, length) => {
    try {
      fs.rmdirSync(fsPath(pointer, length));
    } catch (error) {
      fsFail("removeDirectory", error);
    }
    fsReadCache.clear();
    fsListCache.clear();
  };
  env.os_fs_rename = (oldPointer, oldLength, newPointer, newLength) => {
    try {
      fs.renameSync(fsPath(oldPointer, oldLength), fsPath(newPointer, newLength));
    } catch (error) {
      fsFail("rename", error);
    }
    fsReadCache.clear();
    fsListCache.clear();
  };
  env.os_fs_list_count = (pointer, length) =>
    fsListEntries(fsPath(pointer, length)).length;
  env.os_fs_list_length = (pointer, length, index) => {
    const entries = fsListEntries(fsPath(pointer, length));
    if (index < 0 || index >= entries.length) fail(`${stem}: invalid os.fs.list index`);
    return entries[index].length;
  };
  env.os_fs_list_byte = (pointer, length, index, position) => {
    const entries = fsListEntries(fsPath(pointer, length));
    if (index < 0 || index >= entries.length) fail(`${stem}: invalid os.fs.list index`);
    const entry = entries[index];
    if (position < 0 || position >= entry.length) fail(`${stem}: invalid os.fs.list byte index`);
    return entry[position];
  };

  const host = {};
  if (stem === "external") {
    host.add = (left, right) => left + right;
    host.identity = (value) => value;
    host.record = (pointer, length) => {
      messages.push(["record", readString(pointer, length)]);
    };
  }
  if (stem === "package-code") {
    host.add = (left, right) => left + right;
  }
  if (stem === "objects") {
    const counters = new Map([[1, 0]]);
    host.counter_create = () => 1;
    host.counter_default = () => 1;
    host.counter_get = (handle) => counters.get(handle);
    host.counter_set = (handle, value) => counters.set(handle, value);
    host.counter_add = (handle, amount) => {
      const next = counters.get(handle) + amount;
      counters.set(handle, next);
      return next;
    };
  }

  const module = new WebAssembly.Module(binary);
  instance = new WebAssembly.Instance(module, { env, host });
  memory = instance.exports.memory;

  const expectedTrap = expectations.traps.includes(stem);
  let trapped = false;

  try {
    instance.exports._start();
  } catch (error) {
    if (!(error instanceof WebAssembly.RuntimeError)) throw error;
    trapped = true;
  }

  if (expectedTrap && !trapped) fail(`${stem}: expected a trap but execution completed`);
  if (!expectedTrap) {
    if (trapped) fail(`${stem}: unexpected trap`);
    const expected = expectations.outputs[stem];
    if (!expected) fail(`${stem}: no expected output recorded`);
    const actual = JSON.stringify(messages);
    if (actual !== JSON.stringify(expected))
      fail(`${stem}: output mismatch\n  expected ${JSON.stringify(expected)}\n  actual   ${JSON.stringify(messages)}`);
  }

  if (metadata) {
    const recorded = new Set((metadata.exports ?? []).map((entry) => entry.name));
    const actual = WebAssembly.Module.exports(module)
      .filter((entry) => entry.kind === "function" && !generatedExports.has(entry.name))
      .map((entry) => entry.name);
    for (const name of actual)
      if (!recorded.has(name)) fail(`${stem}: metadata is missing export ${name}`);
    for (const name of recorded)
      if (!actual.includes(name)) fail(`${stem}: metadata lists unknown export ${name}`);
  }

  if (stem === "exports") {
    if (instance.exports.add(2, 3) !== 5) fail("exports: add(2,3) != 5");
    if (instance.exports.negate(1) !== 0) fail("exports: negate(1) != 0");
    if (instance.exports.negate(0) !== 1) fail("exports: negate(0) != 1");
  }

  // Host-side allocator contract, mirroring the Wasmtime harness.
  const allocated = instance.exports.alloc(70000);
  if (allocated % 8 !== 0) fail(`${stem}: alloc(70000) is not 8-byte aligned`);
  memory = instance.exports.memory;
  new Uint8Array(memory.buffer).set(new TextEncoder().encode("host-roundtrip"), allocated);
  const roundtrip = bytesAt(allocated, 14);
  if (decoder.decode(roundtrip) !== "host-roundtrip") fail(`${stem}: memory roundtrip failed`);
  instance.exports.free(allocated, 70000);
  if (instance.exports.alloc(70000) !== allocated) fail(`${stem}: freed block was not reused`);

  const first = instance.exports.alloc(32);
  const second = instance.exports.alloc(32);
  instance.exports.free(first, 32);
  if (instance.exports.alloc(24) !== first) fail(`${stem}: reused block has wrong capacity`);

  for (const invalid of [-1, 2147483647]) {
    try {
      instance.exports.alloc(invalid);
      fail(`${stem}: alloc(${invalid}) did not trap`);
    } catch (error) {
      if (!(error instanceof WebAssembly.RuntimeError)) throw error;
    }
  }

  try {
    instance.exports.free(second, 8);
    fail(`${stem}: mismatched free size did not trap`);
  } catch (error) {
    if (!(error instanceof WebAssembly.RuntimeError)) throw error;
  }

  if (!(instance.exports.alloc(8) > 0)) fail(`${stem}: alloc(8) failed after traps`);

  function bytesAt(pointer, length) {
    return new Uint8Array(memory.buffer, pointer, length);
  }
}

function main(argv) {
  if (argv.length !== 1) {
    console.error("Usage: node scripts/node-wasm-test.mjs <directory-or-fixture.wasm>");
    return 2;
  }

  const target = path.resolve(argv[0]);
  const fixtures = fs.statSync(target).isDirectory()
    ? fs.readdirSync(target).filter((name) => name.endsWith(".wasm")).sort()
        .map((name) => path.join(target, name))
    : [target];

  let failures = 0;
  for (const fixture of fixtures) {
    try {
      runFixture(fixture);
      console.log(`${path.basename(fixture, ".wasm")}: Node/V8 runtime passed`);
    } catch (error) {
      failures++;
      console.error(`${path.basename(fixture)}: FAILED\n${error.stack ?? error}`);
    }
  }
  return failures === 0 ? 0 : 1;
}

process.exit(main(process.argv.slice(2)));
