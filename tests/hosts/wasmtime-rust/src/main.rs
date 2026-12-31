use anyhow::{Context, Result, anyhow};
use std::io::{BufRead, Write};
use std::process::ExitCode;
use std::sync::Arc;
use std::sync::atomic::{AtomicI32, Ordering};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};
use wasmtime::{Caller, Config, Engine, Linker, Module, Store, StoreLimits, StoreLimitsBuilder};

struct HostState {
    limits: StoreLimits,
}

fn read_host_string(caller: &mut Caller<'_, HostState>, ptr: i32, len: i32) -> Result<String> {
    let memory = caller
        .get_export("memory")
        .and_then(|export| export.into_memory())
        .ok_or_else(|| anyhow!("Missing memory export"))?;
    let start = usize::try_from(ptr).context("Negative string pointer")?;
    let length = usize::try_from(len).context("Negative string length")?;
    let end = start.checked_add(length).context("String range overflow")?;
    let bytes = memory
        .data(caller)
        .get(start..end)
        .ok_or_else(|| anyhow!("String outside linear memory"))?;
    Ok(std::str::from_utf8(bytes)?.to_owned())
}

fn run() -> Result<bool> {
    let path = std::env::args()
        .nth(1)
        .context("Usage: yenscript-wasmtime-test-host program.wasm")?;
    let mut config = Config::new();
    config.consume_fuel(true);
    let engine = Engine::new(&config)?;
    let module = Module::from_file(&engine, &path)?;
    let mut linker = Linker::new(&engine);
    for name in ["console_print", "console_warning", "console_error"] {
        linker.func_wrap(
            "env",
            name,
            move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32| -> Result<()> {
                let memory = caller
                    .get_export("memory")
                    .and_then(|export| export.into_memory())
                    .ok_or_else(|| anyhow!("Missing memory export"))?;
                let start = usize::try_from(ptr).context("Negative string pointer")?;
                let length = usize::try_from(len).context("Negative string length")?;
                let end = start.checked_add(length).context("String range overflow")?;
                let bytes = memory
                    .data(&caller)
                    .get(start..end)
                    .ok_or_else(|| anyhow!("String outside linear memory"))?;
                println!("{name}: {}", std::str::from_utf8(bytes)?);
                Ok(())
            },
        )?;
    }
    linker.func_wrap(
        "env",
        "console_read",
        move |mut caller: Caller<'_, HostState>, ptr: i32, capacity: i32| -> Result<i32> {
            let memory = caller
                .get_export("memory")
                .and_then(|export| export.into_memory())
                .ok_or_else(|| anyhow!("Missing memory export"))?;
            let start = usize::try_from(ptr).context("Negative input buffer pointer")?;
            let capacity = usize::try_from(capacity).context("Negative input capacity")?;
            let end = start
                .checked_add(capacity)
                .ok_or_else(|| anyhow!("Input buffer range overflow"))?;
            if end > memory.data(&caller).len() {
                return Err(anyhow!("Input buffer outside linear memory"));
            }
            let mut line = String::new();
            let stdin = std::io::stdin();
            let read = stdin.lock().read_line(&mut line)?;
            if read == 0 {
                line.clear();
            } else if line.ends_with('\n') {
                line.pop();
                if line.ends_with('\r') {
                    line.pop();
                }
            }
            let bytes = line.as_bytes();
            let count = bytes.len().min(capacity);
            memory
                .data_mut(&mut caller)
                .get_mut(start..start + count)
                .ok_or_else(|| anyhow!("Input buffer outside linear memory"))?
                .copy_from_slice(&bytes[..count]);
            Ok(count as i32)
        },
    )?;
    linker.func_wrap(
        "env",
        "console_beep",
        move |duration: i32, frequency: i32| -> Result<()> {
            if duration < 0 || !(37..=32767).contains(&frequency) {
                anyhow::bail!("Invalid console beep parameters");
            }
            if duration > 0 {
                print!("\x07");
                std::io::stdout().flush()?;
            }
            Ok(())
        },
    )?;
    linker.func_wrap(
        "env",
        "console_write",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32| -> Result<()> {
            let text = read_host_string(&mut caller, ptr, len)?;
            print!("{text}");
            std::io::stdout().flush()?;
            Ok(())
        },
    )?;
    linker.func_wrap(
        "env",
        "console_control",
        move |command: i32, _argument: i32| -> i32 {
            match command {
                0 => 80,
                1 => 24,
                2 | 11 => {
                    if std::io::IsTerminal::is_terminal(&std::io::stdout()) { 1 } else { 0 }
                }
                3 | 4 | 5 | 12 | 13 => -1,
                14 | 15 | 16 => 0,
                _ => 0,
            }
        },
    )?;
    const FOREGROUND_CODES: [i32; 16] = [
        30, 34, 32, 36, 31, 35, 33, 37, 90, 94, 92, 96, 91, 95, 93, 97,
    ];
    const BACKGROUND_CODES: [i32; 16] = [
        40, 44, 42, 46, 41, 45, 43, 47, 100, 104, 102, 106, 101, 105, 103, 107,
    ];
    let text_color = Arc::new(AtomicI32::new(7));
    let background_color = Arc::new(AtomicI32::new(0));
    let text = text_color.clone();
    linker.func_wrap("env", "console_get_text_color", move || -> i32 {
        text.load(Ordering::Relaxed)
    })?;
    let text = text_color.clone();
    linker.func_wrap(
        "env",
        "console_set_text_color",
        move |value: i32| -> Result<()> {
            if !(0..=15).contains(&value) {
                anyhow::bail!("Invalid console color");
            }
            text.store(value, Ordering::Relaxed);
            print!("\x1b[{}m", FOREGROUND_CODES[value as usize]);
            std::io::stdout().flush()?;
            Ok(())
        },
    )?;
    let background = background_color.clone();
    linker.func_wrap("env", "console_get_background_color", move || -> i32 {
        background.load(Ordering::Relaxed)
    })?;
    let background = background_color.clone();
    linker.func_wrap(
        "env",
        "console_set_background_color",
        move |value: i32| -> Result<()> {
            if !(0..=15).contains(&value) {
                anyhow::bail!("Invalid console color");
            }
            background.store(value, Ordering::Relaxed);
            print!("\x1b[{}m", BACKGROUND_CODES[value as usize]);
            std::io::stdout().flush()?;
            Ok(())
        },
    )?;
    let text = text_color.clone();
    let background = background_color.clone();
    linker.func_wrap("env", "console_reset_color", move || -> Result<()> {
        text.store(7, Ordering::Relaxed);
        background.store(0, Ordering::Relaxed);
        print!("\x1b[0m");
        std::io::stdout().flush()?;
        Ok(())
    })?;
    let os_args = Arc::new(
        std::env::args()
            .skip(2)
            .map(|value| value.into_bytes())
            .collect::<Vec<_>>(),
    );
    let os_args_count = os_args.clone();
    linker.func_wrap("env", "os_args_count", move || -> i32 {
        os_args_count.len() as i32
    })?;
    let os_args_length = os_args.clone();
    linker.func_wrap("env", "os_arg_length", move |index: i32| -> Result<i32> {
        if index < 0 || index as usize >= os_args_length.len() {
            anyhow::bail!("Invalid os.args index");
        }
        Ok(os_args_length[index as usize].len() as i32)
    })?;
    let os_args_byte = os_args.clone();
    linker.func_wrap(
        "env",
        "os_arg_byte",
        move |index: i32, position: i32| -> Result<i32> {
            if index < 0 || index as usize >= os_args_byte.len() {
                anyhow::bail!("Invalid os.args index");
            }
            let bytes = &os_args_byte[index as usize];
            if position < 0 || position as usize >= bytes.len() {
                anyhow::bail!("Invalid os.arg byte index");
            }
            Ok(bytes[position as usize] as i32)
        },
    )?;
    linker.func_wrap(
        "env",
        "os_env_length",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32| -> Result<i32> {
            let name = read_host_string(&mut caller, ptr, len)?;
            Ok(std::env::var(name).map(|v| v.len() as i32).unwrap_or(0))
        },
    )?;
    linker.func_wrap(
        "env",
        "os_env_byte",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32, position: i32| -> Result<i32> {
            let name = read_host_string(&mut caller, ptr, len)?;
            let value = std::env::var(name).unwrap_or_default();
            let bytes = value.as_bytes();
            if position < 0 || position as usize >= bytes.len() {
                anyhow::bail!("Invalid os.env byte index");
            }
            Ok(bytes[position as usize] as i32)
        },
    )?;
    linker.func_wrap("env", "os_cwd_length", move || -> i32 {
        std::env::current_dir()
            .map(|path| path.to_string_lossy().len() as i32)
            .unwrap_or(0)
    })?;
    linker.func_wrap("env", "os_cwd_byte", move |position: i32| -> Result<i32> {
        let path = std::env::current_dir()?.to_string_lossy().into_owned();
        let bytes = path.as_bytes();
        if position < 0 || position as usize >= bytes.len() {
            anyhow::bail!("Invalid os.cwd byte index");
        }
        Ok(bytes[position as usize] as i32)
    })?;
    linker.func_wrap(
        "env",
        "os_chdir",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32| -> Result<()> {
            let path = read_host_string(&mut caller, ptr, len)?;
            std::env::set_current_dir(path)?;
            Ok(())
        },
    )?;
    linker.func_wrap("env", "os_now_seconds", move || -> i32 {
        SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .map(|duration| duration.as_secs() as i32)
            .unwrap_or(0)
    })?;
    let os_started = Arc::new(Instant::now());
    let os_started_millis = os_started.clone();
    linker.func_wrap("env", "os_monotonic_millis", move || -> i32 {
        os_started_millis
            .elapsed()
            .as_millis()
            .min(i32::MAX as u128) as i32
    })?;
    let os_started_micros = os_started.clone();
    linker.func_wrap("env", "os_monotonic_micros", move || -> i32 {
        os_started_micros
            .elapsed()
            .as_micros()
            .min(i32::MAX as u128) as i32
    })?;
    linker.func_wrap(
        "env",
        "os_sleep_millis",
        move |milliseconds: i32| -> Result<()> {
            if milliseconds < 0 {
                anyhow::bail!("Invalid os.sleepMillis duration");
            }
            std::thread::sleep(Duration::from_millis(milliseconds as u64));
            Ok(())
        },
    )?;
    linker.func_wrap("env", "os_exit", move |code: i32| -> Result<()> {
        std::process::exit(code);
    })?;
    let fs_read_cache = Arc::new(std::sync::Mutex::new(std::collections::HashMap::<String, Vec<u8>>::new()));
    let fs_list_cache = Arc::new(std::sync::Mutex::new(std::collections::HashMap::<String, Vec<Vec<u8>>>::new()));
    let fs_exists_cache = fs_read_cache.clone();
    linker.func_wrap(
        "env",
        "os_fs_exists",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32| -> Result<i32> {
            let path = read_host_string(&mut caller, ptr, len)?;
            Ok(std::path::Path::new(&path).exists() as i32)
        },
    )?;
    linker.func_wrap(
        "env",
        "os_fs_is_file",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32| -> Result<i32> {
            let path = read_host_string(&mut caller, ptr, len)?;
            Ok(std::path::Path::new(&path).is_file() as i32)
        },
    )?;
    linker.func_wrap(
        "env",
        "os_fs_is_dir",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32| -> Result<i32> {
            let path = read_host_string(&mut caller, ptr, len)?;
            Ok(std::path::Path::new(&path).is_dir() as i32)
        },
    )?;
    let cache = fs_exists_cache.clone();
    linker.func_wrap(
        "env",
        "os_fs_read_length",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32| -> Result<i32> {
            let path = read_host_string(&mut caller, ptr, len)?;
            let data = std::fs::read(&path)?;
            let length = data.len() as i32;
            cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?.insert(path, data);
            Ok(length)
        },
    )?;
    let cache = fs_exists_cache.clone();
    linker.func_wrap(
        "env",
        "os_fs_read_byte",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32, position: i32| -> Result<i32> {
            let path = read_host_string(&mut caller, ptr, len)?;
            let data = {
                let mut cache = cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?;
                if !cache.contains_key(&path) {
                    cache.insert(path.clone(), std::fs::read(&path)?);
                }
                cache.get(&path).cloned().unwrap_or_default()
            };
            if position < 0 || position as usize >= data.len() {
                anyhow::bail!("Invalid os.fs.read byte index");
            }
            Ok(data[position as usize] as i32)
        },
    )?;
    let cache = fs_exists_cache.clone();
    let list_cache = fs_list_cache.clone();
    linker.func_wrap(
        "env",
        "os_fs_write",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32, cptr: i32, clen: i32| -> Result<()> {
            let path = read_host_string(&mut caller, ptr, len)?;
            let contents = read_host_string(&mut caller, cptr, clen)?;
            std::fs::write(path, contents.as_bytes())?;
            cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?.clear();
            list_cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?.clear();
            Ok(())
        },
    )?;
    let cache = fs_exists_cache.clone();
    let list_cache = fs_list_cache.clone();
    linker.func_wrap(
        "env",
        "os_fs_append",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32, cptr: i32, clen: i32| -> Result<()> {
            let path = read_host_string(&mut caller, ptr, len)?;
            let contents = read_host_string(&mut caller, cptr, clen)?;
            let mut file = std::fs::OpenOptions::new().append(true).create(true).open(path)?;
            file.write_all(contents.as_bytes())?;
            cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?.clear();
            list_cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?.clear();
            Ok(())
        },
    )?;
    let list_cache = fs_list_cache.clone();
    linker.func_wrap(
        "env",
        "os_fs_mkdir",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32| -> Result<()> {
            let path = read_host_string(&mut caller, ptr, len)?;
            std::fs::create_dir(path)?;
            list_cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?.clear();
            Ok(())
        },
    )?;
    let list_cache = fs_list_cache.clone();
    linker.func_wrap(
        "env",
        "os_fs_mkdir_all",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32| -> Result<()> {
            let path = read_host_string(&mut caller, ptr, len)?;
            std::fs::create_dir_all(path)?;
            list_cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?.clear();
            Ok(())
        },
    )?;
    let cache = fs_exists_cache.clone();
    let list_cache = fs_list_cache.clone();
    linker.func_wrap(
        "env",
        "os_fs_remove_file",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32| -> Result<()> {
            let path = read_host_string(&mut caller, ptr, len)?;
            std::fs::remove_file(path)?;
            cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?.clear();
            list_cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?.clear();
            Ok(())
        },
    )?;
    let cache = fs_exists_cache.clone();
    let list_cache = fs_list_cache.clone();
    linker.func_wrap(
        "env",
        "os_fs_remove_dir",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32| -> Result<()> {
            let path = read_host_string(&mut caller, ptr, len)?;
            std::fs::remove_dir(path)?;
            cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?.clear();
            list_cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?.clear();
            Ok(())
        },
    )?;
    let cache = fs_exists_cache.clone();
    let list_cache = fs_list_cache.clone();
    linker.func_wrap(
        "env",
        "os_fs_rename",
        move |mut caller: Caller<'_, HostState>, old_ptr: i32, old_len: i32, new_ptr: i32, new_len: i32| -> Result<()> {
            let old_path = read_host_string(&mut caller, old_ptr, old_len)?;
            let new_path = read_host_string(&mut caller, new_ptr, new_len)?;
            std::fs::rename(old_path, new_path)?;
            cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?.clear();
            list_cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?.clear();
            Ok(())
        },
    )?;
    let list_cache = fs_list_cache.clone();
    linker.func_wrap(
        "env",
        "os_fs_list_count",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32| -> Result<i32> {
            let path = read_host_string(&mut caller, ptr, len)?;
            let mut cache = list_cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?;
            if !cache.contains_key(&path) {
                let mut entries = std::fs::read_dir(&path)?
                    .map(|entry| entry.map(|value| value.file_name().to_string_lossy().as_bytes().to_vec()))
                    .collect::<std::io::Result<Vec<_>>>()?;
                entries.sort();
                cache.insert(path.clone(), entries);
            }
            Ok(cache.get(&path).map(|entries| entries.len() as i32).unwrap_or(0))
        },
    )?;
    let list_cache = fs_list_cache.clone();
    linker.func_wrap(
        "env",
        "os_fs_list_length",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32, index: i32| -> Result<i32> {
            let path = read_host_string(&mut caller, ptr, len)?;
            let mut cache = list_cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?;
            if !cache.contains_key(&path) {
                let mut entries = std::fs::read_dir(&path)?
                    .map(|entry| entry.map(|value| value.file_name().to_string_lossy().as_bytes().to_vec()))
                    .collect::<std::io::Result<Vec<_>>>()?;
                entries.sort();
                cache.insert(path.clone(), entries);
            }
            let entries = cache.get(&path).ok_or_else(|| anyhow!("Missing os.fs.list cache"))?;
            if index < 0 || index as usize >= entries.len() {
                anyhow::bail!("Invalid os.fs.list index");
            }
            Ok(entries[index as usize].len() as i32)
        },
    )?;
    let list_cache = fs_list_cache.clone();
    linker.func_wrap(
        "env",
        "os_fs_list_byte",
        move |mut caller: Caller<'_, HostState>, ptr: i32, len: i32, index: i32, position: i32| -> Result<i32> {
            let path = read_host_string(&mut caller, ptr, len)?;
            let mut cache = list_cache.lock().map_err(|_| anyhow!("os.fs cache poisoned"))?;
            if !cache.contains_key(&path) {
                let mut entries = std::fs::read_dir(&path)?
                    .map(|entry| entry.map(|value| value.file_name().to_string_lossy().as_bytes().to_vec()))
                    .collect::<std::io::Result<Vec<_>>>()?;
                entries.sort();
                cache.insert(path.clone(), entries);
            }
            let entries = cache.get(&path).ok_or_else(|| anyhow!("Missing os.fs.list cache"))?;
            if index < 0 || index as usize >= entries.len() {
                anyhow::bail!("Invalid os.fs.list index");
            }
            let entry = &entries[index as usize];
            if position < 0 || position as usize >= entry.len() {
                anyhow::bail!("Invalid os.fs.list byte index");
            }
            Ok(entry[position as usize] as i32)
        },
    )?;
    linker.func_wrap("env", "random_bits", || -> i32 {
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.subsec_nanos() as i32)
            .unwrap_or(0)
    })?;
    let limits = StoreLimitsBuilder::new()
        .memory_size(64 * 1024 * 1024)
        .build();
    let mut store = Store::new(&engine, HostState { limits });
    store.limiter(|state| &mut state.limits);
    store.set_fuel(2_000_000)?;
    let instance = linker.instantiate(&mut store, &module)?;
    let start = instance.get_typed_func::<(), ()>(&mut store, "_start")?;
    match start.call(&mut store, ()) {
        Ok(()) => Ok(true),
        Err(trap) => {
            eprintln!("execution trapped: {trap:#}");
            // Prove trap containment: a typed export remains callable afterwards.
            let alloc = instance.get_typed_func::<i32, i32>(&mut store, "alloc")?;
            anyhow::ensure!(
                alloc.call(&mut store, 8)? > 0,
                "Allocation failed after trap"
            );
            eprintln!("host survived trap");
            Ok(false)
        }
    }
}

fn main() -> ExitCode {
    match run() {
        Ok(true) => ExitCode::SUCCESS,
        Ok(false) => ExitCode::FAILURE,
        Err(error) => {
            eprintln!("host error: {error:#}");
            ExitCode::FAILURE
        }
    }
}
