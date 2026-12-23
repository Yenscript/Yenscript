module Yenscript.Core.WasmMaps

/// Runtime support for the built-in map<K,V> and set<K> types.
/// Both use the same open-addressing descriptor:
/// [0: length][4: capacity][8: slots][12: used][16: valueRetain][20: keyKind].
/// The slots block holds capacity states, then capacity keys, then capacity values.
let functions =
    """
  (func $map_zero (param $ptr i32) (param $bytes i32)
    (local $end i32)
    (local.set $end (i32.add (local.get $ptr) (local.get $bytes)))
    (block $done
      (loop $loop
        (br_if $done (i32.ge_u (local.get $ptr) (local.get $end)))
        (i32.store (local.get $ptr) (i32.const 0))
        (local.set $ptr (i32.add (local.get $ptr) (i32.const 4)))
        (br $loop))))
  (func $map_alloc_slots (param $cap i32) (result i32)
    (local $ptr i32)
    (local.set $ptr (call $alloc (i32.mul (local.get $cap) (i32.const 12))))
    (call $map_zero (local.get $ptr) (i32.mul (local.get $cap) (i32.const 12)))
    (local.get $ptr))
  (func $map_create (result i32)
    (local $m i32)
    (local.set $m (call $map_alloc_descriptor (i32.const 24)))
    (call $map_zero (local.get $m) (i32.const 24))
    (i32.store offset=4 (local.get $m) (i32.const 8))
    (i32.store offset=8 (local.get $m) (call $map_alloc_slots (i32.const 8)))
    (local.get $m))
  (func $map_hash_key (param $kind i32) (param $key i32) (param $cap i32) (result i32)
    (local $h i32)
    (local $len i32)
    (local $i i32)
    (if (i32.eqz (local.get $kind))
      (then
        (local.set $h (i32.xor (local.get $key) (i32.shr_u (local.get $key) (i32.const 16))))
        (local.set $h (i32.mul (local.get $h) (i32.const 0x7feb352d)))
        (local.set $h (i32.xor (local.get $h) (i32.shr_u (local.get $h) (i32.const 15))))
        (local.set $h (i32.mul (local.get $h) (i32.const 0x846ca68b)))
        (local.set $h (i32.xor (local.get $h) (i32.shr_u (local.get $h) (i32.const 16))))
        (return (i32.and (local.get $h) (i32.sub (local.get $cap) (i32.const 1))))))
    (local.set $len (call $builtin_byte_length (local.get $key)))
    (local.set $h (i32.const 0x811c9dc5))
    (block $done
      (loop $loop
        (br_if $done (i32.ge_u (local.get $i) (local.get $len)))
        (local.set $h
          (i32.mul
            (i32.xor (local.get $h) (call $builtin_byte_at (local.get $key) (local.get $i)))
            (i32.const 0x01000193)))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $loop)))
    (i32.and (local.get $h) (i32.sub (local.get $cap) (i32.const 1))))
  (func $map_string_equal (param $a i32) (param $b i32) (result i32)
    (local $len i32)
    (local $i i32)
    (local.set $len (call $builtin_byte_length (local.get $a)))
    (if (i32.ne (local.get $len) (call $builtin_byte_length (local.get $b)))
      (then (return (i32.const 0))))
    (block $done
      (loop $loop
        (br_if $done (i32.ge_u (local.get $i) (local.get $len)))
        (if (i32.ne
               (call $builtin_byte_at (local.get $a) (local.get $i))
               (call $builtin_byte_at (local.get $b) (local.get $i)))
          (then (return (i32.const 0))))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $loop)))
    (i32.const 1))
  (func $map_key_equal (param $kind i32) (param $a i32) (param $b i32) (result i32)
    (if (i32.eqz (local.get $kind))
      (then (return (i32.eq (local.get $a) (local.get $b)))))
    (call $map_string_equal (local.get $a) (local.get $b)))
  (func $map_probe (param $m i32) (param $key i32) (param $kind i32) (result i32)
    (local $cap i32)
    (local $slots i32)
    (local $keys i32)
    (local $index i32)
    (local $start i32)
    (local $state i32)
    (local $storedKey i32)
    (if (i32.eqz (local.get $m)) (then (return (i32.const -1))))
    (local.set $cap (i32.load offset=4 (local.get $m)))
    (local.set $slots (i32.load offset=8 (local.get $m)))
    (local.set $keys (i32.add (local.get $slots) (i32.mul (local.get $cap) (i32.const 4))))
    (local.set $index (call $map_hash_key (local.get $kind) (local.get $key) (local.get $cap)))
    (local.set $start (local.get $index))
    (block $done
      (loop $loop
        (local.set $state (i32.load (i32.add (local.get $slots) (i32.mul (local.get $index) (i32.const 4)))))
        (if (i32.eqz (local.get $state)) (then (return (i32.const -1))))
        (if (i32.eq (local.get $state) (i32.const 1))
          (then
            (local.set $storedKey
              (i32.load (i32.add (local.get $keys) (i32.mul (local.get $index) (i32.const 4)))))
            (if (call $map_key_equal (local.get $kind) (local.get $key) (local.get $storedKey))
              (then (return (local.get $index))))))
        (local.set $index
          (i32.and (i32.add (local.get $index) (i32.const 1)) (i32.sub (local.get $cap) (i32.const 1))))
        (br_if $done (i32.eq (local.get $index) (local.get $start)))
        (br $loop)))
    (i32.const -1))
  (func $map_available (param $m i32) (param $key i32) (param $kind i32) (result i32)
    (local $cap i32)
    (local $slots i32)
    (local $index i32)
    (local $start i32)
    (local $firstTomb i32)
    (local $state i32)
    (local.set $cap (i32.load offset=4 (local.get $m)))
    (local.set $slots (i32.load offset=8 (local.get $m)))
    (local.set $index (call $map_hash_key (local.get $kind) (local.get $key) (local.get $cap)))
    (local.set $start (local.get $index))
    (local.set $firstTomb (i32.const -1))
    (block $done
      (loop $loop
        (local.set $state (i32.load (i32.add (local.get $slots) (i32.mul (local.get $index) (i32.const 4)))))
        (if (i32.eq (local.get $state) (i32.const 2))
          (then
            (if (i32.lt_s (local.get $firstTomb) (i32.const 0))
              (then (local.set $firstTomb (local.get $index))))))
        (if (i32.eqz (local.get $state))
          (then
            (if (i32.ge_s (local.get $firstTomb) (i32.const 0))
              (then (return (local.get $firstTomb))))
            (return (local.get $index))))
        (local.set $index
          (i32.and (i32.add (local.get $index) (i32.const 1)) (i32.sub (local.get $cap) (i32.const 1))))
        (br_if $done (i32.eq (local.get $index) (local.get $start)))
        (br $loop)))
    (local.get $firstTomb))
  (func $map_grow (param $m i32) (param $kind i32)
    (local $oldCap i32)
    (local $oldSlots i32)
    (local $oldKeys i32)
    (local $oldValues i32)
    (local $newCap i32)
    (local $newSlots i32)
    (local $newKeys i32)
    (local $newValues i32)
    (local $i i32)
    (local $key i32)
    (local $value i32)
    (local $index i32)
    (local.set $oldCap (i32.load offset=4 (local.get $m)))
    (local.set $oldSlots (i32.load offset=8 (local.get $m)))
    (local.set $oldKeys (i32.add (local.get $oldSlots) (i32.mul (local.get $oldCap) (i32.const 4))))
    (local.set $oldValues (i32.add (local.get $oldKeys) (i32.mul (local.get $oldCap) (i32.const 4))))
    (local.set $newCap (i32.mul (local.get $oldCap) (i32.const 2)))
    (local.set $newSlots (call $map_alloc_slots (local.get $newCap)))
    (local.set $newKeys (i32.add (local.get $newSlots) (i32.mul (local.get $newCap) (i32.const 4))))
    (local.set $newValues (i32.add (local.get $newKeys) (i32.mul (local.get $newCap) (i32.const 4))))
    (block $done
      (loop $loop
        (br_if $done (i32.ge_u (local.get $i) (local.get $oldCap)))
        (if (i32.eq
              (i32.load (i32.add (local.get $oldSlots) (i32.mul (local.get $i) (i32.const 4))))
              (i32.const 1))
          (then
            (local.set $key
              (i32.load (i32.add (local.get $oldKeys) (i32.mul (local.get $i) (i32.const 4)))))
            (local.set $value
              (i32.load (i32.add (local.get $oldValues) (i32.mul (local.get $i) (i32.const 4)))))
            (local.set $index (call $map_hash_key (local.get $kind) (local.get $key) (local.get $newCap)))
            (block $found
              (loop $findLoop
                (br_if $found
                  (i32.eqz
                    (i32.load (i32.add (local.get $newSlots) (i32.mul (local.get $index) (i32.const 4))))))
                (local.set $index
                  (i32.and (i32.add (local.get $index) (i32.const 1))
                    (i32.sub (local.get $newCap) (i32.const 1))))
                (br $findLoop)))
            (i32.store
              (i32.add (local.get $newSlots) (i32.mul (local.get $index) (i32.const 4)))
              (i32.const 1))
            (i32.store
              (i32.add (local.get $newKeys) (i32.mul (local.get $index) (i32.const 4)))
              (local.get $key))
            (i32.store
              (i32.add (local.get $newValues) (i32.mul (local.get $index) (i32.const 4)))
              (local.get $value))))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $loop)))
    (call $free (local.get $oldSlots) (i32.mul (local.get $oldCap) (i32.const 12)))
    (i32.store offset=4 (local.get $m) (local.get $newCap))
    (i32.store offset=8 (local.get $m) (local.get $newSlots))
    (i32.store offset=12 (local.get $m) (i32.load (local.get $m))))
  (func $map_ensure (param $m i32) (param $kind i32)
    (local $cap i32)
    (local $used i32)
    (local.set $cap (i32.load offset=4 (local.get $m)))
    (local.set $used (i32.load offset=12 (local.get $m)))
    (if (i32.ge_u
          (i32.mul (i32.add (local.get $used) (i32.const 1)) (i32.const 4))
          (i32.mul (local.get $cap) (i32.const 3)))
      (then (call $map_grow (local.get $m) (local.get $kind)))))
  (func $map_set (param $m i32) (param $key i32) (param $value i32) (param $kind i32) (param $retain i32) (result i32)
    (local $found i32)
    (local $slot i32)
    (local $cap i32)
    (local $slots i32)
    (local $keys i32)
    (local $values i32)
    (local $old i32)
    (if (i32.eqz (local.get $m)) (then unreachable))
    (i32.store offset=20 (local.get $m) (local.get $kind))
    (i32.store offset=16 (local.get $m) (local.get $retain))
    (call $map_ensure (local.get $m) (local.get $kind))
    (local.set $cap (i32.load offset=4 (local.get $m)))
    (local.set $slots (i32.load offset=8 (local.get $m)))
    (local.set $keys (i32.add (local.get $slots) (i32.mul (local.get $cap) (i32.const 4))))
    (local.set $values (i32.add (local.get $keys) (i32.mul (local.get $cap) (i32.const 4))))
    (local.set $found (call $map_probe (local.get $m) (local.get $key) (local.get $kind)))
    (if (i32.ge_s (local.get $found) (i32.const 0))
      (then
        (if (i32.ne (local.get $retain) (i32.const 0))
          (then
            (local.set $old
              (i32.load (i32.add (local.get $values) (i32.mul (local.get $found) (i32.const 4)))))
            (if (i32.ne (local.get $old) (local.get $value))
              (then
                (drop (call $map_retain (local.get $value)))
                (call $map_release (local.get $old))))))
        (i32.store
          (i32.add (local.get $values) (i32.mul (local.get $found) (i32.const 4)))
          (local.get $value))
        (return (i32.const 0))))
    (local.set $slot (call $map_available (local.get $m) (local.get $key) (local.get $kind)))
    (if (i32.lt_s (local.get $slot) (i32.const 0)) (then unreachable))
    (if (i32.eqz
          (i32.load (i32.add (local.get $slots) (i32.mul (local.get $slot) (i32.const 4)))))
      (then
        (i32.store offset=12 (local.get $m)
          (i32.add (i32.load offset=12 (local.get $m)) (i32.const 1)))))
    (i32.store
      (i32.add (local.get $slots) (i32.mul (local.get $slot) (i32.const 4)))
      (i32.const 1))
    (i32.store
      (i32.add (local.get $keys) (i32.mul (local.get $slot) (i32.const 4)))
      (local.get $key))
    (i32.store
      (i32.add (local.get $values) (i32.mul (local.get $slot) (i32.const 4)))
      (local.get $value))
    (i32.store offset=0 (local.get $m)
      (i32.add (i32.load (local.get $m)) (i32.const 1)))
    (if (i32.eq (local.get $kind) (i32.const 1))
      (then (drop (call $map_retain (local.get $key)))))
    (if (i32.ne (local.get $retain) (i32.const 0))
      (then (drop (call $map_retain (local.get $value)))))
    (i32.const 1))
  (func $map_get (param $m i32) (param $key i32) (param $kind i32) (result i32)
    (local $found i32)
    (local $cap i32)
    (local.set $found (call $map_probe (local.get $m) (local.get $key) (local.get $kind)))
    (if (i32.lt_s (local.get $found) (i32.const 0)) (then unreachable))
    (local.set $cap (i32.load offset=4 (local.get $m)))
    (i32.load
      (i32.add
        (i32.add
          (i32.load offset=8 (local.get $m))
          (i32.mul (local.get $cap) (i32.const 8)))
        (i32.mul (local.get $found) (i32.const 4)))))
  (func $map_contains (param $m i32) (param $key i32) (param $kind i32) (result i32)
    (local $found i32)
    (local.set $found (call $map_probe (local.get $m) (local.get $key) (local.get $kind)))
    (i32.ge_s (local.get $found) (i32.const 0)))
  (func $map_remove (param $m i32) (param $key i32) (param $kind i32) (result i32)
    (local $found i32)
    (local $cap i32)
    (local $slots i32)
    (local $keys i32)
    (local $values i32)
    (local $storedKey i32)
    (local $value i32)
    (if (i32.eqz (local.get $m)) (then (return (i32.const 0))))
    (local.set $found (call $map_probe (local.get $m) (local.get $key) (local.get $kind)))
    (if (i32.lt_s (local.get $found) (i32.const 0)) (then (return (i32.const 0))))
    (local.set $cap (i32.load offset=4 (local.get $m)))
    (local.set $slots (i32.load offset=8 (local.get $m)))
    (local.set $keys (i32.add (local.get $slots) (i32.mul (local.get $cap) (i32.const 4))))
    (local.set $values (i32.add (local.get $keys) (i32.mul (local.get $cap) (i32.const 4))))
    (local.set $storedKey
      (i32.load (i32.add (local.get $keys) (i32.mul (local.get $found) (i32.const 4)))))
    (local.set $value
      (i32.load (i32.add (local.get $values) (i32.mul (local.get $found) (i32.const 4)))))
    (if (i32.ne (local.get $kind) (i32.const 0)) (then (call $map_release (local.get $storedKey))))
    (if (i32.ne (i32.load offset=16 (local.get $m)) (i32.const 0))
      (then (call $map_release (local.get $value))))
    (i32.store
      (i32.add (local.get $slots) (i32.mul (local.get $found) (i32.const 4)))
      (i32.const 2))
    (i32.store offset=0 (local.get $m)
      (i32.sub (i32.load (local.get $m)) (i32.const 1)))
    (i32.const 1))
  (func $map_clear (param $m i32)
    (local $i i32)
    (local $cap i32)
    (local $slots i32)
    (local $keys i32)
    (local $values i32)
    (local $state i32)
    (local $kind i32)
    (local $retain i32)
    (if (i32.eqz (local.get $m)) (then (return)))
    (local.set $cap (i32.load offset=4 (local.get $m)))
    (local.set $slots (i32.load offset=8 (local.get $m)))
    (local.set $keys (i32.add (local.get $slots) (i32.mul (local.get $cap) (i32.const 4))))
    (local.set $values (i32.add (local.get $keys) (i32.mul (local.get $cap) (i32.const 4))))
    (local.set $kind (i32.load offset=20 (local.get $m)))
    (local.set $retain (i32.load offset=16 (local.get $m)))
    (block $done
      (loop $loop
        (br_if $done (i32.ge_u (local.get $i) (local.get $cap)))
        (local.set $state
          (i32.load (i32.add (local.get $slots) (i32.mul (local.get $i) (i32.const 4)))))
        (if (i32.eq (local.get $state) (i32.const 1))
          (then
            (if (i32.ne (local.get $kind) (i32.const 0))
              (then
                (call $map_release
                  (i32.load (i32.add (local.get $keys) (i32.mul (local.get $i) (i32.const 4)))))))
            (if (i32.ne (local.get $retain) (i32.const 0))
              (then
                (call $map_release
                  (i32.load (i32.add (local.get $values) (i32.mul (local.get $i) (i32.const 4)))))))))
        (i32.store
          (i32.add (local.get $slots) (i32.mul (local.get $i) (i32.const 4)))
          (i32.const 0))
        (local.set $i (i32.add (local.get $i) (i32.const 1)))
        (br $loop)))
    (i32.store offset=0 (local.get $m) (i32.const 0))
    (i32.store offset=12 (local.get $m) (i32.const 0)))
  (func $map_destroy (param $m i32)
    (local $cap i32)
    (local $slots i32)
    (if (i32.eqz (local.get $m)) (then (return)))
    (call $map_clear (local.get $m))
    (local.set $cap (i32.load offset=4 (local.get $m)))
    (local.set $slots (i32.load offset=8 (local.get $m)))
    (if (i32.ne (local.get $slots) (i32.const 0))
      (then (call $free (local.get $slots) (i32.mul (local.get $cap) (i32.const 12))))))
  (func $builtin_map_create (result i32)
    (call $map_create))
  (func $builtin_map_destroy (param $m i32)
    (call $map_destroy (local.get $m)))
  (func $builtin_map_clear (param $m i32)
    (call $map_clear (local.get $m)))
  (func $builtin_map_set_int (param $m i32) (param $key i32) (param $value i32) (param $retain i32) (result i32)
    (call $map_set (local.get $m) (local.get $key) (local.get $value) (i32.const 0) (local.get $retain)))
  (func $builtin_map_set_string (param $m i32) (param $key i32) (param $value i32) (param $retain i32) (result i32)
    (call $map_set (local.get $m) (local.get $key) (local.get $value) (i32.const 1) (local.get $retain)))
  (func $builtin_map_get_int (param $m i32) (param $key i32) (result i32)
    (call $map_get (local.get $m) (local.get $key) (i32.const 0)))
  (func $builtin_map_get_string (param $m i32) (param $key i32) (result i32)
    (call $map_get (local.get $m) (local.get $key) (i32.const 1)))
  (func $builtin_map_contains_int (param $m i32) (param $key i32) (result i32)
    (call $map_contains (local.get $m) (local.get $key) (i32.const 0)))
  (func $builtin_map_contains_string (param $m i32) (param $key i32) (result i32)
    (call $map_contains (local.get $m) (local.get $key) (i32.const 1)))
  (func $builtin_map_remove_int (param $m i32) (param $key i32) (result i32)
    (call $map_remove (local.get $m) (local.get $key) (i32.const 0)))
  (func $builtin_map_remove_string (param $m i32) (param $key i32) (result i32)
    (call $map_remove (local.get $m) (local.get $key) (i32.const 1)))
"""

let manualPrelude =
    """
  (func $map_alloc_descriptor (param $size i32) (result i32)
    (call $alloc (local.get $size)))
  (func $map_retain (param $ptr i32) (result i32)
    (local.get $ptr))
  (func $map_release (param $ptr i32))
"""

let managedPrelude =
    """
  (func $map_alloc_descriptor (param $size i32) (result i32)
    (call $managed_alloc (local.get $size)))
  (func $map_retain (param $ptr i32) (result i32)
    (call $managed_retain (local.get $ptr)))
  (func $map_release (param $ptr i32)
    (call $managed_release (local.get $ptr)))
"""
