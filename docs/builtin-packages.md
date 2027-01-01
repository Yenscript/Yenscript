# Built-in packages

Yenscript ships ten built-in packages, embedded in the compiler and available
without `.ysp` files:

| Package | Contents |
| --- | --- |
| `system` | `console`, `strings`, `convert` |
| `math` | integer/float math, Vec2/Vec3/Vec4/Mat4/Quat and utility helpers |
| `json` | opaque `Json` handles, parsing, serialization, accessors, and builders |
| `encoding` | hex, base64, UTF-8 conversion and byte buffers |
| `text` | high-level byte/UTF-8 string operations |
| `collections` | stacks for int/float/string and an int queue |
| `testing` | assertions, typed equality helpers, and explicit failure; no test runner |
| `csv` | RFC 4180-style CSV parsing/stringifying, headers, row accessors, and file helpers over `fs` |
| `config` | `.env`, INI, TOML, and YAML configuration values over filesystem helpers |
| `operating_system` | host-backed args/env/cwd/filesystem/date-time/sleep/exit; import it `as os` |

The built-in packages do not duplicate low-level host bindings: `text` and
`encoding` import the shared byte methods from `system.strings`. Fallible
package APIs report `result<T, Error>` values with package-specific custom errors
instead of using deliberate division-by-zero traps. Lower-level/native package
functions whose tables still document `traps` keep core WASM/host trap behavior.

`table<T>` is a built-in language type, documented at the end of this page. It is not a
package. See [Language](language.md) for the syntax used below and
[Packages](packages.md) for how `.ysp` packages and embedded packages work.

## Importing

```yenscript
using package system;
using package math;
using package json;
using package encoding;
using package text;
using package collections;
using package testing;
using package csv;
using package operating_system as os;

from system import *;
from math import *;
from json import *;
from encoding import *;
from text import *;
from collections import *;
from testing import *;
from csv import *;
from os import *;
```

`using package alias;` registers the alias only and exposes no declarations.
`from alias import name;` imports just that declaration; `from alias import *;`
imports all declarations. Imported functions work unqualified and through the
alias (`sqrt(9.0)`, `math:sqrt(9.0)`); imported types work as `Type` and
`alias.Type` (`json.Json`). Objects such as `console` must be imported explicitly
(`from system import console;`); after that both `console:print(...)` and
`system.console:print(...)` work.

Built-in package API names are case-insensitive. `convert:IntToString`,
`CONVERT:INTTOSTRING`, `math:Factorial`, `math:PoW`, `json:Parse`, `doc:isnull()`,
and `doc.length` all resolve to their declared members. This covers built-in functions,
methods, properties, statics, object/type/enum names, enum cases, and the built-in
string/table `Length`/`Get`/`Set` members. Package aliases and references, primitive
type names, and all names declared in your own `.ys` or `.ysp` files remain
case-sensitive; user functions `helper` and `Helper` are distinct.

Portable built-in routines map to the internal `__yenscript` host module and add no
imports for an embedder to provide. `console` output methods are external `env`
imports; `console:read()` is a runtime builtin backed by the `env.console_read` input
bridge.

```yenscript
using package system;
using package math;
using package json;
from system import *;
from math import *;
from json import *;

fn main() {
    var sum: int = pow(2, 5);
    var root: float = math:sqrt(9.0);
    var doc: Json = json:parse("{\"answer\":42,\"ok\":true}");
    if (doc:Get("ok"):AsBool()) {
        var answer: int = doc:Get("answer"):AsInt();
console:print(
    "answer=" + convert:intToString(answer + sum + convert:floatToInt(root)));
    }
}
```

## `system`

### `console`

`console` is an object in the `system` package. Its methods are backed by host
imports or the portable string runtime; the embedding host decides how messages are
rendered, where `read` gets input, and whether/how it plays `beep`. Yenrun writes `print` to stdout and
`warning`/`error` to stderr, one line per call, with `warning: `/`error: ` prefixes.
Console colors are available through `console.color.<name>` and the
`console.BackgroundColor` / `console.TextColor` properties.

| Method | Signature | Host import |
| --- | --- | --- |
| `print(message)` | `(message: string): void` | `env.console_print(ptr, len)` |
| `warning(message)` | `(message: string): void` | `env.console_warning(ptr, len)` |
| `error(message)` | `(message: string): void` | `env.console_error(ptr, len)` |
| `read()` | `(): string` | runtime builtin over `env.console_read(ptr, capacity)` |
| `beep(milliseconds, frequency)` | `(milliseconds: int, frequency: int): void` | `env.console_beep(milliseconds, frequency)` |

The string argument is passed to the host as a pointer and UTF-8 byte length. Error
logging does not abort the program; only a trap terminates execution. A host that does
not implement these imports cannot instantiate a module that declares them.

```yenscript
console:print("message");
console:warning("not fatal");
console:error("still not a trap");
var line: string = console:read();
console:beep(50, 880);
```

`console:beep` plays `frequency` Hz for `milliseconds` milliseconds. The frequency
must be in `37..32767`; duration must be non-negative; invalid values trap in the
host. Yenrun uses `Console.Beep` on Windows and a terminal bell fallback on other
platforms; other hosts may choose a different implementation. The order is
`(milliseconds, frequency)`.

`console:read()` reads one line, excluding its trailing line ending, and returns it as
a newly allocated string. The host writes at most 4096 UTF-8 bytes into the module's
input buffer; longer lines are truncated by the host. At end of input the result is
an empty string. The automatically generated string follows the current ownership
mode (legacy/manual or automatic).

The expanded terminal helpers are ordinary Yenscript functions in the `system`
package, exposed as methods of the same `console` object: `write`, `writeRaw`,
`flush`, `clear`, `clearLine`, `clearRegion`, `enterAltScreen`, `exitAltScreen`,
`scroll`, `setScrollRegion`, `width`, `height`, `size` (returns `ConsoleSize`),
`isTty`, `supportsAnsi`, `enableVt`, `setCursor`, `hideCursor`, `showCursor`,
`saveCursor`, `restoreCursor`, `moveCursor`, `writeAt`, `putChar`, `fg256`,
`bg256`, `fgRgb`, `bgRgb`, `bold`, `dim`, `underline`, `reverse`, `italic`,
`resetAttrs`, `setTitle`, `reset`, `restore`, `readKey`, `pollKey`, `readChar`,
`eof`, `setRawMode`, `setEcho`, `capabilities`, `supportsCursor`, `supportsMouse`,
`getCursor`, `enableMouse`, `disableMouse`, and `pollMouse`. Output helpers use ANSI
sequences where applicable. The two host imports behind them are
`env.console_write` and `env.console_control`; `console:_control` is an internal
bridge.

The cursor and mouse additions use these declarations:

```yenscript
record ConsoleCursor { x: int; y: int; }

variant MouseEventKind {
    MouseMove,
    MouseButtonDown,
    MouseButtonUp,
    MouseWheel
}

record ConsoleMouseEvent {
    kind: MouseEventKind;
    x: int;
    y: int;
    button: int;
}
```

`console:getCursor()` returns a zero-based `ConsoleCursor`. If the host does not
advertise cursor-query support, or either coordinate is unavailable, the fallback
is `ConsoleCursor { x: -1, y: -1 }`.

`console:capabilities()` returns the host capability bitmask from
`console_control(14, 0)`: bit 0 means cursor position queries, bit 1 means mouse
polling/capture. `console:supportsCursor()` and `console:supportsMouse()` decode
those bits. Hosts that do not implement the newer commands return `0` and therefore
fall back cleanly.

Mouse polling is non-blocking. `console:enableMouse()` and `console:disableMouse()`
send `console_control(16, 1/0)`; `console:pollMouse()` also sends the enable command
before polling. It returns `none()` when mouse support is absent or no event is ready,
otherwise `some(ConsoleMouseEvent { ... })` using zero-based coordinates. Mouse event
kinds are `MouseMove`, `MouseButtonDown`, `MouseButtonUp`, and `MouseWheel`. Buttons are
`0` left, `1` middle, and `2` right; for `MouseWheel`, `0` means up and `1` means down.
`console:restore()` disables mouse capture before emitting its terminal reset sequence.

In Yenrun, `setRawMode` and `setEcho` apply the real terminal state through
termios on Unix and the Windows Console API on Windows. Raw mode disables
canonical line buffering and disables echo unless `setEcho(true)` was requested,
while Ctrl+C remains a process interrupt. `enableVt` enables ANSI virtual
terminal processing on Windows console output; `supportsAnsi` reports whether
the current output supports it. The original input/output modes are restored on
normal exit, traps, and Ctrl+C, and the host emits a terminal reset sequence
when it changed terminal state.

### Console colors

The `color` enum contains the C# `ConsoleColor` values in the same order:

`black`, `darkBlue`, `darkGreen`, `darkCyan`, `darkRed`, `darkMagenta`,
`darkYellow`, `gray`, `darkGray`, `blue`, `green`, `cyan`, `red`, `magenta`,
`yellow`, `white` (`0..15`). Names and property names are matched case-insensitively
for the built-in `system` package.

| Property | Host imports |
| --- | --- |
| `console.BackgroundColor` | `env.console_get_background_color()`, `env.console_set_background_color(color)` |
| `console.TextColor` (alias `console.ForegroundColor`) | `env.console_get_text_color()`, `env.console_set_text_color(color)` |
| `console:resetColor()` | `env.console_reset_color()` |

```yenscript
console.BackgroundColor = console.color.green;
console.TextColor = console.color.green;
console.ForegroundColor = console.color.white;
console:resetColor();
```

The properties are read/write and return the current color. Invalid color indices
trap in the host. `console:resetColor()` restores text to `gray` (7) and
background to `black` (0) and emits the terminal reset sequence. Yenrun emits ANSI SGR color sequences; other hosts may map the
same numeric colors to their own console API.

### `strings`

| Function / property | Signature | Behavior |
| --- | --- | --- |
| `strings:byteLength(value)` | `(value: string): int` | UTF-8 byte length, not a codepoint count |
| `strings:byteAt(value, index)` | `(value: string, index: int): int` | Zero-based UTF-8 byte at `index`; traps if out of range |
| `strings:sliceBytes(value, start, length)` | `(value: string, start: int, length: int): string` | Copies the byte range `[start, start + length)` into a new string; traps on invalid ranges |
| `strings:fromBytes(value)` | `(value: table<int>): string` | Builds a string from bytes `0..255`; traps on an invalid byte |
| `strings:equals(left, right)` | `(left: string, right: string): bool` | Bytewise equality; same as `==`/`!=` |
| `value.Length` | property `int` | UTF-8 byte length; same as `byteLength` |

Strings are immutable. `left + right` concatenates two `string` operands into a new
string; both operands must be strings (there is no implicit numeric conversion), and
`+=` updates a variable. Once imported with `from system import *;`, the object methods
can be called as `console:print(...)`, `strings:equals(...)`, or `convert:intToString(...)`.
Named imports also work: after `from system import console;`, both
`console:print(...)` and `system.console:print(...)` are available. `using package
system;` alone exposes no names.
`byteAt` and `sliceBytes` use byte indices, not codepoint indices; slicing may cut a
multi-byte UTF-8 sequence. `fromBytes` checks the `0..255` byte range but does not
validate UTF-8; use `encoding:utf8Decode` for strict UTF-8 validation.

### `convert`

| Function | Signature | Behavior |
| --- | --- | --- |
| `convert:intToString(value)` | `(value: int): string` | Signed decimal, including `-2147483648` |
| `convert:uintToString(value)` | `(value: uint): string` | Unsigned decimal, including `4294967295` |
| `convert:boolToString(value)` | `(value: bool): string` | `"true"` or `"false"` |
| `convert:intToFloat(value)` | `(value: int): float` | `f32.convert_i32_s`; large ints may round to f32 |
| `convert:uintToFloat(value)` | `(value: uint): float` | `f32.convert_i32_u`; large values may round to f32 |
| `convert:floatToInt(value)` | `(value: float): int` | `i32.trunc_f32_s`; truncates toward zero, traps on NaN and out-of-range values |
| `convert:floatToUint(value)` | `(value: float): uint` | `i32.trunc_f32_u`; truncates toward zero, traps on NaN and out-of-range values |
| `convert:stringToInt(value)` | `(value: string): int` | Optional `+`/`-` then decimal digits; traps on empty input, non-digits, and overflow past the int range |
| `convert:stringToFloat(value)` | `(value: string): float` | Decimal syntax with optional sign, fraction, and `e`/`E` exponent; traps on malformed input, exponents past ±100000, and results outside the finite f32 range; underflow yields zero |
| `convert:stringToBool(value)` | `(value: string): bool` | Exact `"true"` or `"false"`; traps on anything else |
| `convert:floatToString(value)` | `(value: float): string` | Up to 9 significant digits with trailing zeros trimmed; plain decimal for exponents −4…8, scientific `d.de±XX` otherwise; `"0"`/`"-0"`, `"inf"`/`"-inf"`, `"nan"` for special values; parsing the result back yields the same f32 |

Parsing is strict: no surrounding whitespace is accepted, and invalid input traps
instead of returning a partial result. Numeric conversions never happen implicitly;
use `convert` explicitly.

## `math`

`math` is a package of top-level functions. `from math import name;` imports one
function; `from math import *;` imports all of them. Imported functions work both
unqualified and through the alias (`math:name(...)`); `using package math;` alone
exposes nothing. Integer and float functions
do not overload one name: int versions keep the short names (`abs`, `min`, `max`, `clamp`,
`pow`, `sign`) and float versions use `fabs`, `fmin`, `fmax`, `fclamp`, `fpow`, `fsign`,
plus `sqrt`/`floor`/etc and `fneg`.

### Integer functions

| Function | Signature | Behavior |
| --- | --- | --- |
| `abs(value)` | `(value: int): int` | Absolute value; `abs(-2147483648)` traps |
| `min(a, b)` | `(a: int, b: int): int` | Signed minimum |
| `max(a, b)` | `(a: int, b: int): int` | Signed maximum |
| `clamp(value, low, high)` | `(value: int, low: int, high: int): int` | Limits to `[low, high]`; traps if `low > high` |
| `pow(value, exponent)` | `(value: int, exponent: int): int` | Integer exponentiation; negative exponent traps; exponent zero returns `1`; signed overflow traps as integer overflow |
| `factorial(value)` | `(value: int): result<int, InvalidFactorial>` | Iterative product `1 * 2 * ... * value`; `0` and `1` return `ok(1)`; negative input or signed overflow returns `err(InvalidFactorial { value })` |
| `sign(value)` | `(value: int): int` | Returns `-1`, `0`, or `1` |

The package makes the implementation split explicit:

- **Core f32 opcodes.** `sqrt`, `floor`, `ceil`, `trunc`, `round`, `fabs`, `fmin`,
  `fmax`, `fclamp`, `copysign`, `pi`, and `e` are declared as `__yenscript` bindings
  whose generated wrappers emit core Wasm `f32.sqrt`, `f32.floor`, `f32.ceil`,
  `f32.trunc`, `f32.nearest`, `f32.abs`, `f32.min`, `f32.max`, `f32.copysign`, and
  `f32.const` instructions. `fclamp` adds the `low > high` trap around `f32.min` /
  `f32.max`; none of these bindings imports a host function. `fneg` is an ordinary
  Yenscript `fn` whose unary negation lowers to `f32.neg`. Normal float `+`, `-`, `*`,
  and `/` lower directly to core f32 arithmetic.
- **Portable runtime helpers.** Integer `abs`, `min`, `max`, `clamp`, and `pow` bind to
  `__yenscript` helpers emitted by the portable runtime because their trap behavior
  (including `abs(-2147483648)` and `pow` overflow) cannot be represented by a bare
  Wasm integer instruction. These are software helpers, not core integer opcodes.
- **Software Yenscript.** `factorial`, `sign`, the transcendental and hyperbolic
  functions, `fpow`, `hypot`, `cbrt`, `fsign`, float classification/fraction helpers,
  `approxEqual`, all geometry functions, and all number-theory functions are ordinary
  `fn`s in the embedded `math.ysp` and are compiled into the importing module. They add
  no host imports and use f32 arithmetic through the core operations above.
- **Environment entropy.** `randomBits` directly imports `env.random_bits`; the other
  random functions use the portable runtime generator described below.

### Float functions

| Function | Signature | Behavior |
| --- | --- | --- |
| `sqrt(value)` | `(value: float): float` | Square root (`f32.sqrt`) |
| `floor(value)` | `(value: float): float` | Round down (`f32.floor`) |
| `ceil(value)` | `(value: float): float` | Round up (`f32.ceil`) |
| `trunc(value)` | `(value: float): float` | Truncate toward zero (`f32.trunc`) |
| `round(value)` | `(value: float): float` | Nearest, ties to even (`f32.nearest`) |
| `fabs(value)` | `(value: float): float` | Float absolute value |
| `fmin(a, b)` | `(a: float, b: float): float` | f32 minimum; NaN propagates |
| `fmax(a, b)` | `(a: float, b: float): float` | f32 maximum; NaN propagates |
| `fclamp(value, low, high)` | `(value: float, low: float, high: float): float` | Limits to `[low, high]`; traps if `low > high` |
| `copysign(magnitude, sign)` | `(magnitude: float, sign: float): float` | Magnitude with the sign bit of `sign` |
| `fneg(value)` | `(value: float): float` | Negates the value (`f32.neg`) |
| `isNaN(value)` | `(value: float): bool` | True for NaN |
| `isInf(value)` | `(value: float): bool` | True for positive or negative infinity |
| `isFinite(value)` | `(value: float): bool` | True for finite values; false for NaN and infinities |
| `signBit(value)` | `(value: float): bool` | True when the IEEE sign bit is set, including `-0.0` |
| `fract(value)` | `(value: float): float` | Fractional part `value - floor(value)` in `[0, 1)` |
| `pi()` | `(): float` | f32 approximation of π (`3.1415927`) |
| `e()` | `(): float` | f32 approximation of e (`2.7182817`) |
| `tau()` | `(): float` | f32 approximation of 2π (`6.2831855`) |
| `sin(value)`, `cos(value)`, `tan(value)` | `(value: float): float` | Trigonometric functions |
| `asin(value)`, `acos(value)`, `atan(value)` | `(value: float): float` | Inverse trigonometric functions |
| `atan2(y, x)` | `(y: float, x: float): float` | Quadrant-aware arctangent |
| `sinh(value)`, `cosh(value)`, `tanh(value)` | `(value: float): float` | Hyperbolic functions |
| `asinh(value)`, `acosh(value)`, `atanh(value)` | `(value: float): float` | Inverse hyperbolic functions |
| `exp(value)` | `(value: float): float` | Exponential |
| `log(value)`, `log2(value)`, `log10(value)` | `(value: float): float` | Natural, base-2, and base-10 logarithms |
| `fpow(base, exponent)` | `(base: float, exponent: float): float` | Float power; `pow` remains the integer version |
| `hypot(x, y)` | `(x: float, y: float): float` | Scaled `sqrt(x*x + y*y)` |
| `cbrt(value)` | `(value: float): float` | Cube root |
| `fsign(value)` | `(value: float): float` | Float sign: `-1`, `0`, `1`, or NaN |

Float operations follow IEEE-754 f32. Float division by zero produces infinity or NaN
instead of trapping; see [Language](language.md) for NaN comparison rules.

### Number theory

`math` declares `record PrimeFactor { prime: int; exponent: int; }` and
`variant NumberTheoryError` for the fallible integer operations. Import `PrimeFactor`
and `NumberTheoryError` with `from math import ...;` before naming the result type
explicitly. All number-theory functions are ordinary Yenscript functions; none uses a
host import.

| Function | Signature | Behavior |
| --- | --- | --- |
| `gcd(a, b)` | `(a: int, b: int): result<int, NumberTheoryError>` | Non-negative greatest common divisor; `gcd(0, 0)` is `0`; returns `NumberTheoryGcdOverflow` when the mathematical result exceeds `2147483647` |
| `lcm(a, b)` | `(a: int, b: int): result<int, NumberTheoryError>` | Non-negative least common multiple; a zero operand gives `0`; returns `NumberTheoryLcmOverflow` when the result exceeds `2147483647` |
| `isPrime(value)` | `(value: int): bool` | Deterministic trial division; values below `2` are not prime |
| `nextPrime(value)` | `(value: int): result<int, NumberTheoryError>` | Smallest prime strictly greater than `value`; values below `2` return `2`; `2147483647` returns `NumberTheoryPrimeSearchOverflow` |
| `factorize(value)` | `(value: int): result<table<PrimeFactor>, NumberTheoryError>` | Prime factorization in ascending-prime order; requires `value >= 2` |
| `primeFactors(value)` | `(value: int): result<table<int>, NumberTheoryError>` | Prime factors with multiplicity in ascending order; requires `value >= 2` |
| `divisors(value)` | `(value: int): result<table<int>, NumberTheoryError>` | Positive divisors in ascending order; requires `value >= 1` |
| `totient(value)` | `(value: int): result<int, NumberTheoryError>` | Euler's totient; requires `value >= 1`; `totient(1)` is `1` |
| `modPow(base, exponent, modulus)` | `(base: int, exponent: int, modulus: int): result<int, NumberTheoryError>` | Modular exponentiation with `modulus > 0` and `exponent >= 0`; returns the normalized residue in `0 ..< modulus` |

The `NumberTheoryError` variant has these cases:

- `NumberTheoryInvalidInput { value }` — `factorize`/`primeFactors` received a value
  below `2`, or `divisors`/`totient` received a value below `1`.
- `NumberTheoryInvalidModulus { value }` — `modPow` received `modulus <= 0`.
- `NumberTheoryNegativeExponent { value }` — `modPow` received `exponent < 0`.
- `NumberTheoryGcdOverflow { left; right }` — the gcd of the two inputs does not fit in
  `int` (for example `gcd(-2147483648, 0)`).
- `NumberTheoryLcmOverflow { left; right }` — the lcm of the two inputs does not fit in
  `int`.
- `NumberTheoryPrimeSearchOverflow { value }` — `nextPrime` was called with
  `2147483647`, so no larger `int` prime exists.

`modPow` uses addition-based modular multiplication, so it does not overflow while
computing intermediate products even for large moduli. `gcd` and `lcm` use unsigned
magnitudes internally to accept negative inputs safely.

### Geometry

`math` also declares `Vec2 { x: float; y: float; }`,
`Vec3 { x: float; y: float; z: float; }`,
`Vec4 { x: float; y: float; z: float; w: float; }`,
`Mat3 { r0: Vec3; r1: Vec3; r2: Vec3; }`,
`Mat4 { r0: Vec4; r1: Vec4; r2: Vec4; r3: Vec4; }`, and
`Quat { x: float; y: float; z: float; w: float; }`. Import the names you need
with `from math import ...;` (or `from math import *;`) to use them directly or
as `math.Vec3`, `math.Mat4`, etc.

| Function | Signature | Behavior |
| --- | --- | --- |
| `vec2(x, y)` / `vec3(x, y, z)` | `(...): Vec2` / `Vec3` | Construct vectors |
| `vec2Add`, `vec2Sub`, `vec2Scale` | `(Vec2, ...): Vec2` | Vector arithmetic |
| `vec2Dot(a, b)` | `(Vec2, Vec2): float` | Dot product |
| `vec2LengthSquared(a)`, `vec2Length(a)` | `(Vec2): float` | Squared length / length |
| `vec2Normalize(a)` | `(Vec2): Vec2` | Unit vector; a zero vector stays zero |
| `vec2Distance(a, b)` | `(Vec2, Vec2): float` | Euclidean distance |
| `vec2Lerp(a, b, t)` | `(Vec2, Vec2, float): Vec2` | Linear interpolation |
| `vec3Add`, `vec3Sub`, `vec3Scale` | `(Vec3, ...): Vec3` | Vector arithmetic |
| `vec3Dot(a, b)` | `(Vec3, Vec3): float` | Dot product |
| `vec3Cross(a, b)` | `(Vec3, Vec3): Vec3` | Cross product |
| `vec3LengthSquared(a)`, `vec3Length(a)` | `(Vec3): float` | Squared length / length |
| `vec3Normalize(a)` | `(Vec3): Vec3` | Unit vector; a zero vector stays zero |
| `vec3Distance(a, b)` | `(Vec3, Vec3): float` | Euclidean distance |
| `vec3Lerp(a, b, t)` | `(Vec3, Vec3, float): Vec3` | Linear interpolation |
| `vec2Perp(a)` | `(Vec2): Vec2` | Perpendicular `(-a.y, a.x)` |
| `vec2Reflect(incident, normal)` | `(Vec2, Vec2): Vec2` | Reflection about a normal (unit normal expected) |
| `vec2ClampLength(v, maxLength)` | `(Vec2, float): Vec2` | Limit length; non-positive limit returns zero |
| `vec3Reflect(incident, normal)` | `(Vec3, Vec3): Vec3` | Reflection about a normal (unit normal expected) |
| `vec3Project(a, onto)` | `(Vec3, Vec3): Vec3` | Projection onto an axis; near-zero denominator returns zero |
| `vec3Min(a, b)`, `vec3Max(a, b)` | `(Vec3, Vec3): Vec3` | Component-wise minimum/maximum |
| `vec3ClampLength(v, maxLength)` | `(Vec3, float): Vec3` | Limit length; non-positive limit returns zero |

Scalar utilities in the same package are:

- `lerp(a, b, t)`, `inverseLerp(a, b, value)`, `remap(inMin, inMax, outMin, outMax, value)`;
- `smoothstep(edge0, edge1, x)`, `degToRad(degrees)`, `radToDeg(radians)`;
- `moveTowards(current, target, maxDelta)`, `approxEqual(a, b, epsilon)`.

`inverseLerp`/`remap` return a safe boundary value for a near-zero input span;
`smoothstep` returns zero for a near-zero edge span. `moveTowards` with a
non-positive `maxDelta` returns `current`; `approxEqual` compares
`fabs(a - b) <= epsilon`.

### Mat3

`Mat3` is a row-major 3x3 matrix with rows `r0`, `r1`, and `r2` (each a `Vec3`) and
column-vector multiplication (`m * v`). It provides `mat3Identity`, `mat3Zero`,
`mat3Transpose`, `mat3Mul`, `mat3TransformVec3`, `mat3Scale`, `mat3ScaleUniform`,
`mat3RotateX/Y/Z`, `mat3FromMat4`, `mat3ToMat4`, and `mat3Determinant`.

`mat3TransformVec3` applies the linear map and has no translation component.
`mat3FromMat4` copies the upper-left 3x3 block, while `mat3ToMat4` embeds the matrix
with `w = 0` in the first three rows and the homogeneous last row `(0, 0, 0, 1)`.
The rotation helpers use the same right-handed convention as their `Mat4` counterparts;
`mat3Determinant` returns the scalar determinant as `float`.

### Vec4, Mat4 and Quat

`Vec4` provides `vec4(x, y, z, w)`, `vec4FromVec3(v, w)`, `vec4ToVec3(v)`,
`vec4PerspectiveDivide(v)` (returns zero for `fabs(w) < 0.0000001`), `vec4Add`,
`vec4Sub`, `vec4Scale`, `vec4Dot`, `vec4LengthSquared`, `vec4Length`,
`vec4Normalize`, and `vec4Lerp`.

`Mat4` is a row-major 4×4 matrix with rows `r0..r3` and column-vector
multiplication (`m * v`). It provides `mat4Identity`, `mat4Zero`, `mat4Transpose`,
`mat4Mul`, `mat4TransformVec4`, `mat4TransformPoint` (w = 1, no perspective
divide), `mat4TransformDir` (w = 0), `mat4Translate`, `mat4Scale`,
`mat4ScaleUniform`, `mat4RotateX/Y/Z`, `mat4LookAt`, `mat4Perspective`, and
`mat4Ortho`. Look-at and projection matrices follow the right-handed OpenGL-style
conventions; `mat4TransformPoint` preserves the transformed xyz without dividing
by w.

`Quat` provides `quatIdentity` (0, 0, 0, 1), `quatFromAxisAngle(axis, angle)`
(normalizes the axis; zero axis returns identity), `quatMul` (Hamilton product),
`quatNormalize`, `quatRotateVec3`, `quatSlerp` (shortest-arc spherical
interpolation, with normalized inputs), and `mat4FromQuat`. `quatRotateVec3` and
`mat4FromQuat` normalize their quaternion input.

### Random functions

| Function | Signature | Behavior |
| --- | --- | --- |
| `random()` | `(): float` | Uniform f32 in `[0, 1)` with 2⁻²⁴ granularity; fresh sequence on every execution |
| `randomInt(min, max)` | `(min: int, max: int): int` | Uniform integer in `[min, max]`, both ends inclusive; traps if `min > max`; the full int range is supported; fresh sequence on every execution |
| `fixedRandomInt(min, max)` | `(min: int, max: int): int` | Deterministic variant: the same inclusive range semantics, but the sequence is fixed across executions and unaffected by `seedRandom` |
| `seedRandom(seed)` | `(seed: int): void` | Overrides the startup seed of `random`/`randomInt`; the same seed reproduces the same sequence |
| `randomBits()` | `(): int` | Raw 32-bit host entropy (the `env.random_bits` import) |

The generator is splitmix64 in the portable WASM runtime with module-local state.
When reachable code uses `random`/`randomInt`, the module imports
`env.random_bits() -> i32` and `_start` seeds the generator from it before `main`
runs, so `random`/`randomInt` produce a new sequence on every execution. Calling
`seedRandom` replaces the host seed and makes the sequence reproducible.
`fixedRandomInt` draws from a separate stream with a fixed initial state (`0`); it is
identical on every execution and independent of `seedRandom`. The generator is not
cryptographic. `random`/`randomInt` advance the shared state; `seedRandom` resets it.

Transcendental functions are implemented in Yenscript over f32 operations, so they add
no host imports. They follow f32 precision and IEEE edge behavior for NaN/infinity
(for example `log(0)` is `-inf`, `log(-1)` is NaN, and `exp` saturates at the f32
range). The arithmetic functions have no side effects; the random functions share the
module-local generator state. Apart from `env.random_bits`, no math function requires
host imports.

```yenscript
using package math;
from math import *;

fn main() {
    var a: int = pow(2, 5);          // 32
    var b: float = sqrt(9.0);        // 3.0
    var c: float = round(2.5);       // 2.0 (ties to even)
    var d: int = clamp(99, 0, 10);   // 10
}
```

## `json`

The `json` package declares an opaque `Json` handle type and top-level functions. JSON
values live in linear memory and are accessed only through `Json` methods. The JSON
runtime code is emitted only when a JSON host function is referenced; importing
`system` alone does not link the JSON parser/stringifier into the WAT module.
The package has no external host imports.

```yenscript
using package system;
using package json;
from system import *;
from json import *;

fn main() {
    var doc: Json = json:parse("{\"name\":\"Yen\",\"values\":[1,2.5,true,null]}");
    console:print(doc:Get("name"):AsString());
    var values: Json = doc:Get("values");
    console:print(convert:intToString(values.Length));
    console:print(convert:intToString(values:At(0):AsInt()));
    if (values:At(1):IsNumber()) {
        console:print(convert:intToString(convert:floatToInt(values:At(1):AsFloat())));
    }
    console:print(json:stringify(doc));
}
```

### Functions

| Function | Signature | Behavior |
| --- | --- | --- |
| `parse(text)` | `(text: string): Json` | Parses JSON text; returns the null handle on failure |
| `stringify(value)` | `(value: Json): string` | Compact JSON text; a null handle produces `null` |
| `newNull()` | `(): Json` | JSON `null` node |
| `newBool(value)` | `(value: bool): Json` | JSON boolean |
| `newInt(value)` | `(value: int): Json` | JSON number with a decimal token |
| `newString(value)` | `(value: string): Json` | JSON string from an immutable Yenscript string |
| `newNumber(text)` | `(text: string): Json` | JSON number from a valid JSON number token; returns the null handle otherwise |
| `newArray()` | `(): Json` | Empty JSON array |
| `newObject()` | `(): Json` | Empty JSON object |
| `set(object, key, value)` | `(object: Json, key: string, value: Json): void` | Replaces an existing member or appends a new one |
| `push(array, value)` | `(array: Json, value: Json): void` | Appends an element |

As package functions they are also available as `json:parse(...)`,
`json:stringify(...)`, and so on after importing them. `Json` is available as
`json.Json` after importing `Json` (`from json import Json;` or `from json import *;`),
not merely after `using package json;`.

### `Json` methods and properties

| Member | Result | Behavior |
| --- | --- | --- |
| `Kind()` | `int` | `0` null, `1` bool, `2` number, `3` string, `4` array, `5` object; `-1` for a null handle |
| `IsNull()`, `IsBool()`, `IsNumber()`, `IsString()`, `IsArray()`, `IsObject()` | `bool` | Type tests; false for a null handle |
| `Length` | `int` | Element count for arrays or member count for objects; `0` for other kinds and null handles |
| `Get(key)` | `Json` | Object member; null handle when missing or not an object |
| `At(index)` | `Json` | Array element; null handle when out of range or not an array |
| `Key(index)` | `string` | Object key by ordinal; empty string when out of range or not an object |
| `AsString()` | `string` | String value; empty string for other kinds |
| `AsBool()` | `bool` | Boolean value; `false` for other kinds |
| `AsInt()` | `int` | Leading integer digits of a number token, ignoring any fraction or exponent; `0` for other kinds |
| `AsFloat()` | `float` | Number token parsed as f32; `0.0` for other kinds |

### Values, errors, and limits

- `json:parse` returns a nonzero node for valid JSON, including the JSON value `null`.
  Malformed text or nesting deeper than 128 containers returns the **null handle** `0`.
  Test for parse failure with `doc == null`; test for the JSON `null` value with
  `doc:IsNull()`. Accessors on handle `0` return their defaults (`Kind()` returns `-1`,
  `IsNull()` is false, other values are zero/empty/false) and do not trap.
- `newNumber` validates the entire string as a JSON number token; on failure it returns
  handle `0`. `newInt` creates the decimal token of its argument.
- `AsInt` reads only the leading integer digits of a number token and ignores any fraction\n  or exponent (for example `1e3` gives `1`). For decimal or exponent numbers, use\n  `AsFloat` and `convert:floatToInt`; `AsFloat` converts tokens to f32 for arithmetic and\n  caps enormous exponents.\n- Numbers are stored as their original token text. A value parsed from JSON keeps its
  exact numeric text and `stringify` writes that text back, so parsing and serializing
  preserves numbers without float formatting. `AsFloat` converts a token to f32 for
  arithmetic, with f32 precision and a capped exponent range; it is not an exact decimal
  parser.
- JSON strings are parsed as UTF-8. The parser accepts `\"`, `\\`, `\/`, `\b`, `\f`,
  `\n`, `\r`, `\t`, and `\uXXXX`, including surrogate pairs; it rejects malformed
  escapes, lone surrogates, unescaped control bytes below `0x20`, and malformed number
  tokens. The stringifier escapes `"`, `\`, and control bytes (using `\u00XX` for other
  control characters) and passes non-ASCII UTF-8 bytes through unchanged. The output is
  compact, with no insignificant whitespace.
- Objects preserve member order. A duplicate key keeps its first position and takes the
  last value.
- `set` and `push` silently do nothing when the receiver has the wrong kind (not an
  object/array) or the value is a null handle. Create JSON null explicitly with
  `newNull()`. There is no `delete`, no pretty-printer, and no arbitrary-precision number
  type.
- `Json` handles are opaque and owned by the runtime. `null` is permitted for a `Json`
  variable and compares equal to the null handle. Passing a null handle to an accessor
  follows the defaults above.
- Allocations made by the JSON runtime are never freed automatically. The program's
  memory limit bounds total DOM, string, and builder allocation; see
  [Embedding](embedding.md).

```yenscript
using package system;
using package json;
from system import *;
from json import *;

fn main() {
    var object: Json = json:newObject();
    json:set(object, "name", json:newString("Yen"));
    json:set(object, "active", json:newBool(true));

    var items: Json = json:newArray();
    json:push(items, json:newInt(1));
    json:push(items, json:newNumber("2.5"));
    json:push(items, json:newNull());
    json:set(object, "items", items);

    console:print(json:stringify(object));
    // {"name":"Yen","active":true,"items":[1,2.5,null]}
}
```

## `encoding`

`encoding` is an embedded package implemented in Yenscript and compiled into the
importing module. It uses the portable string/byte builtins (`strings:byteAt`,
`strings:sliceBytes`, `strings:fromBytes`) internally and adds no host imports.
A byte buffer is an ordinary `table<int>` whose elements must be in `0..255`.

| Function | Signature | Behavior |
| --- | --- | --- |
| `bytesFromString(value)` | `(value: string): table<int>` | Copies the UTF-8 bytes of a string into a new byte table |
| `stringFromBytes(bytes)` | `(bytes: table<int>): result<string, EncodingError>` | Builds a string from a byte table; returns `EncodingError` for values outside `0..255`; does not validate UTF-8 |
| `appendByte(buffer, value)` | `(buffer: table<int>, value: int): result<bool, EncodingError>` | Appends one validated byte; returns `EncodingError` for invalid bytes |
| `appendBytes(buffer, bytes)` | `(buffer: table<int>, bytes: table<int>): result<bool, EncodingError>` | Appends validated bytes; returns `EncodingError` on the first invalid byte |
| `clearBytes(buffer)` | `(buffer: table<int>): void` | Sets the buffer length to zero |
| `bytesEqual(left, right)` | `(left: table<int>, right: table<int>): bool` | Bytewise equality of two buffers |
| `utf8Encode(value)` | `(value: string): table<int>` | Returns the UTF-8 bytes of a string |
| `utf8Decode(bytes)` | `(bytes: table<int>): result<string, EncodingError>` | Strictly validates UTF-8; returns `EncodingError` for malformed or truncated sequences |
| `hexEncode(value)` | `(value: string): string` | Lowercase hexadecimal encoding of the string bytes |
| `hexDecode(value)` | `(value: string): result<string, EncodingError>` | Decodes hexadecimal (upper or lower case); returns `EncodingError` for odd length or invalid digits |
| `base64Encode(value)` | `(value: string): string` | Standard padded base64 encoding |
| `base64Decode(value)` | `(value: string): result<string, EncodingError>` | Strict padded base64 decoding; returns `EncodingError` for invalid length, characters, or padding |
| `base64UrlEncode(value)` | `(value: string): string` | Unpadded base64url using `-` and `_` |
| `base64UrlDecode(value)` | `(value: string): result<string, EncodingError>` | Strict base64url decoding; accepts omitted padding and rejects invalid lengths or characters |
| `urlEncode(value)` | `(value: string): string` | RFC 3986 percent-encoding of UTF-8 bytes; unreserved `A-Z a-z 0-9 - . _ ~` are left as-is |
| `urlDecode(value)` | `(value: string): result<string, EncodingError>` | Decode `%HH` octets; `+` remains a literal plus and malformed percent escapes return `EncodingError` |
| `utf8IsValid(bytes)` | `(bytes: table<int>): bool` | True when every entry is a byte and the buffer is valid UTF-8 |
| `utf8CodePointCount(bytes)` | `(bytes: table<int>): result<int, EncodingError>` | Number of Unicode scalar values in valid UTF-8 bytes |
| `utf8CodePoints(bytes)` | `(bytes: table<int>): result<table<int>, EncodingError>` | Decode valid UTF-8 bytes into Unicode scalar values |
| `utf8CodePointAt(bytes, byteIndex)` | `(bytes: table<int>, byteIndex: int): result<int, EncodingError>` | Decode the scalar starting at a leading-byte offset |
| `utf8CodePointByteIndex(bytes, codePointIndex)` | `(bytes: table<int>, codePointIndex: int): result<int, EncodingError>` | Byte offset of a scalar index; the count itself maps to the byte length |
| `utf8EncodeCodePoint(codePoint)` | `(codePoint: int): result<table<int>, EncodingError>` | Encode one Unicode scalar value as UTF-8 bytes |
| `utf8EncodeCodePoints(points)` | `(points: table<int>): result<table<int>, EncodingError>` | Encode scalar values into a new UTF-8 byte table |
| `utf8AppendCodePoint(buffer, codePoint)` | `(buffer: table<int>, codePoint: int): result<bool, EncodingError>` | Validate and append one scalar encoded as UTF-8 |

Byte-buffer operations return `EncodingError { index, value }` for invalid values.
`utf8Decode` rejects overlong forms, surrogates, values above `U+10FFFF`, and
malformed continuation bytes. Hex and base64 decoding return raw bytes as strings;
use `utf8Decode` if the result must be validated as UTF-8. Use `IsOk()`/
`Unwrap()` or `IsErr()`/`UnwrapErr()` to handle these results (the required
result-handling diagnostics still apply).

`base64UrlDecode` accepts both padded and unpadded base64url and reuses strict
base64 validation after translating URL-safe alphabet characters. `urlEncode`
operates on UTF-8 bytes and uses uppercase hex digits; `urlDecode` returns raw
bytes as a string without validating UTF-8.

The codepoint APIs reject surrogate values (`U+D800..U+DFFF`) and values above
`U+10FFFF`; `utf8EncodeCodePoint` reports the invalid scalar as `value` with
`index = 0`, while `utf8EncodeCodePoints` reports its table index. For
`utf8CodePointAt`, an out-of-range offset or continuation byte is reported with
the byte offset and byte value. `utf8CodePointByteIndex` reports an invalid
codepoint index with `value = 0`; malformed UTF-8 for any codepoint API reports
the byte offset and byte value where validation failed.

```yenscript
using package system;
from system import *;
using package encoding;
from encoding import *;

fn main() {
    const encoded: string = hexEncode("Yen");       // "59656e"
    const decodedResult: result<string, EncodingError> = hexDecode(encoded);
    if (decodedResult:IsOk()) {
        const decoded: string = decodedResult:Unwrap();
        const packed: string = base64Encode(decoded);  // "WWVu"
        const bytes: table<int> = utf8Encode(decoded);
        const utf8Result: result<string, EncodingError> = utf8Decode(bytes);
        if (utf8Result:IsOk()) {
            if (utf8Result:Unwrap() == decoded) {
                console:print(packed);
            }
        }
    }
}
```

## `text`

`text` is an embedded Yenscript package built on the portable byte/string runtime.
String indices are **byte indices**, not codepoint indices. `charCount` and
`codePointAt` validate UTF-8 and return custom errors for malformed or
out-of-range input.

| Function | Signature | Behavior |
| --- | --- | --- |
| `startsWith(value, prefix)` / `endsWith(value, suffix)` | `(string, string): bool` | Bytewise prefix/suffix test; empty affix is true |
| `removePrefix(value, prefix)`, `removeSuffix(value, suffix)` | `(string, string): string` | Remove one matching affix; otherwise return the original string |
| `contains(value, needle)` | `(string, string): bool` | Bytewise substring test |
| `countOccurrences(value, needle)` | `(string, string): int` | Count non-overlapping bytewise matches; an empty needle returns `0` |
| `indexOf(value, needle)` | `(string, string): int` | First byte index, or `-1`; empty needle returns `0` |
| `lastIndexOf(value, needle)` | `(string, string): int` | Last byte index, or `-1`; empty needle returns byte length |
| `slice(value, start, end)` | `(string, int, int): string` | Copy byte range `[start, end)`; invalid range traps |
| `substring(value, start, length)` | `(string, int, int): string` | Copy `length` bytes from `start`; invalid range traps |
| `trim(value)`, `trimStart(value)`, `trimEnd(value)` | `(string): string` | Strip ASCII whitespace (`space`, tab, LF, CR, VT, FF) |
| `repeat(value, count)` | `(string, int): result<string, TextRepeatError>` | Repeat the string; negative count returns `TextRepeatError` |
| `toLowerAscii(value)`, `toUpperAscii(value)` | `(string): string` | Change ASCII letters only; other bytes are unchanged |
| `split(value, separator)` | `(string, string): result<table<string>, TextPatternError>` | Split on bytewise occurrences; empty separator returns `TextPatternError` |
| `splitLines(value)` | `(string): table<string>` | Split on LF, CRLF, or CR; a trailing line ending produces a final empty element |
| `join(parts, separator)` | `(table<string>, string): string` | Join strings with a separator |
| `replace(value, search, replacement)` | `(string, string, string): result<string, TextPatternError>` | Replace all non-overlapping matches; empty search returns `TextPatternError` |
| `charCount(value)` | `(string): result<int, TextUtf8Error>` | Number of UTF-8 codepoints; invalid UTF-8 returns `TextUtf8Error` |
| `codePointAt(value, byteIndex)` | `(string, int): result<int, TextCodePointError>` | Decode the codepoint starting at a leading byte; invalid input returns `TextCodePointError` |
| `codePointCount(value)` | `(string): result<int, TextUtf8Error>` | Alias of `charCount` for Unicode scalar values |
| `codePoints(value)` | `(string): result<table<int>, TextUtf8Error>` | Decode all Unicode scalar values into a table |
| `fromCodePoints(points)` | `(table<int>): result<string, TextCodePointError>` | Validate and encode scalar values as UTF-8 |
| `codePointByteIndex(value, codePointIndex)` | `(string, int): result<int, TextCodePointError>` | Byte offset of a scalar index; the count itself maps to the byte length |
| `charAt(value, codePointIndex)` | `(string, int): result<string, TextCodePointError>` | Return the single codepoint at a scalar index |
| `sliceCodePoints(value, start, end)` | `(string, int, int): result<string, TextCodePointError>` | Copy scalar range `[start, end)` |
| `reverse(value)` | `(string): result<string, TextUtf8Error>` | Reverse Unicode scalar values, preserving each codepoint's bytes |
| `isValidUtf8(value)` | `(string): bool` | True when the string is valid UTF-8 |
| `isAscii(value)` | `(string): bool` | True when all bytes are below `0x80` |
| `isUnicodeWhitespace(codePoint)` | `(int): bool` | Test the Unicode `White_Space` property |
| `trimUnicode(value)`, `trimStartUnicode(value)`, `trimEndUnicode(value)` | `(string): result<string, TextUtf8Error>` | Strip Unicode `White_Space` codepoints rather than ASCII bytes only |

UTF-8 validation for complete byte buffers is in `encoding:utf8Decode` and
`encoding:utf8IsValid`. Codepoint indices count Unicode scalar values, not
grapheme clusters. `fromCodePoints` reports the invalid scalar as `value` and
its table position as `index`; scalar-index operations report an out-of-range
index with `value = 0`, while malformed UTF-8 reports the byte offset and byte
value. The existing `trim` helpers strip ASCII whitespace; the Unicode variants
use the `White_Space` property. `text` still does not perform Unicode case
folding, normalization, or grapheme segmentation; `toLowerAscii` and
`toUpperAscii` remain ASCII-only.

## `collections`

`collections` is an embedded Yenscript package. Stacks are ordinary tables: the last
element is the top, so `Length`, `Get`, `Set`, `Append`, and `Resize` remain available.

| Function | Signature | Behavior |
| --- | --- | --- |
| `pushInt`, `popInt`, `peekInt`, `clearInt` | `table<int>` | Stack operations; `popInt`/`peekInt` return `result<int, EmptyCollection>` |
| `pushFloat`, `popFloat`, `peekFloat`, `clearFloat` | `table<float>` | Stack operations; `popFloat`/`peekFloat` return `result<float, EmptyCollection>` |
| `pushString`, `popString`, `peekString`, `clearString` | `table<string>` | Stack operations; `popString`/`peekString` return `result<string, EmptyCollection>` |
| `newIntQueue()` | `(): table<int>` | Create an int queue |
| `queuePush(queue, value)`, `queuePop(queue)`, `queuePeek(queue)` | `table<int>` / `int` | FIFO operations; `queuePop`/`queuePeek` return `result<int, EmptyCollection>` |
| `queueLength(queue)`, `queueClear(queue)` | `table<int>` | Length and reset; `queueLength` returns `result<int, EmptyCollection>` |
| `newIntDeque()`, `newFloatDeque()`, `newStringDeque()` | `(): IntDeque` / `FloatDeque` / `StringDeque` | Create a double-ended queue (two-stack representation) |
| `dequePushFront{Int,Float,String}`, `dequePushBack{Int,Float,String}` | `(Deque, value): void` | Push at either end |
| `dequePopFront{Int,Float,String}`, `dequePopBack{Int,Float,String}` | `(Deque): value` | Pop from either end; empty returns `result<value, EmptyCollection>` |
| `dequePeekFront{Int,Float,String}`, `dequePeekBack{Int,Float,String}` | `(Deque): value` | Inspect either end; empty returns `result<value, EmptyCollection>` |
| `dequeLength{Int,Float,String}`, `dequeClear{Int,Float,String}` | `(Deque): int/void` | Length and reset |
| `newIntPriorityQueue()`, `priorityQueuePushInt(queue, value, priority)` | `(): IntPriorityQueue` / `(...): void` | Max-priority queue: higher priority is popped first |
| `priorityQueuePopInt`, `priorityQueuePeekInt`, `priorityQueueLengthInt`, `priorityQueueClearInt` | `IntPriorityQueue` | Remove/inspect/length/reset; empty pop/peek return `result<int, EmptyCollection>` |

`pop*`/`peek*` and queue operations return `err(EmptyCollection { })` on empty
collections. Queue operations require
a table created by `newIntQueue` (slot 0 holds the head offset). Generic collections are
planned after the language gains generics; for now stacks are specialized for the three
common element types, deques are specialized for int/float/string, and the priority
queue is int-valued/int-priority. Priority ties have no stable ordering guarantee.
`map`/`set` are built-in language types rather than members of this package; see
[Language](language.md#maps-and-sets).

## `testing`

`testing` is an embedded assertion library. It does not provide a test runner,
test discovery, fixtures, reporting, or a separate process; assertion failures
report their message to stderr through `console:error` and then trap.

| Function | Signature | Behavior |
| --- | --- | --- |
| `equalInt`, `notEqualInt` | `(int, int): bool` | Compare two signed integers |
| `equalUint`, `notEqualUint` | `(uint, uint): bool` | Compare two unsigned integers |
| `equalFloat`, `notEqualFloat` | `(float, float): bool` | IEEE-754 comparison; NaN is not equal to itself |
| `equalBool`, `notEqualBool` | `(bool, bool): bool` | Compare two booleans |
| `equalString`, `notEqualString` | `(string, string): bool` | Compare two strings bytewise |
| `assert` | `(bool, string): void` | Fail and trap when the condition is false |
| `assertTrue` | `(bool, string): void` | Alias-style assertion for a true condition |
| `assertFalse` | `(bool, string): void` | Fail and trap when the condition is true |
| `assertEqualInt`, `assertNotEqualInt` | `(int, int, string): void` | Integer equality assertions |
| `assertEqualUint`, `assertNotEqualUint` | `(uint, uint, string): void` | Unsigned equality assertions |
| `assertEqualFloat`, `assertNotEqualFloat` | `(float, float, string): void` | Float equality assertions using IEEE-754 equality |
| `assertEqualBool`, `assertNotEqualBool` | `(bool, bool, string): void` | Boolean equality assertions |
| `assertEqualString`, `assertNotEqualString` | `(string, string, string): void` | String equality assertions |
| `fail` | `(string): void` | Print the message and trap explicitly |

Assertion and failure functions take a message as their last argument. Their
message is written to stderr before the deterministic trap; a passing assertion
does not write output. `fail("")` is allowed when no message is needed. The
equality helpers are ordinary boolean expressions, so they can also be combined
with `if`/`&&`/`||` without trapping. They cover the primitive scalar types;
use the language `==`/`!=` operators directly for records, enums, variants, and
other types that support equality. Because failures are WASM traps, a test
process cannot continue after the first failed assertion and deferred blocks do
not run during failure.

## `csv`

`csv` is an embedded CSV reader/writer for comma-separated data and configurable
one-byte delimiters. Cells are always strings; CSV has no implicit numeric or
boolean type conversion.

`CsvTable` contains `headers: table<string>`, `rows: table<table<string>>`,
`hasHeaders: bool`, and `delimiter: string`. `CsvError` contains `line`,
`column`, and `message`; parse diagnostics are one-based and point at the
offending field or row.

| Function | Signature | Behavior |
| --- | --- | --- |
| `parse(text, delimiter, hasHeader)` | `(string, string, bool): result<CsvTable, CsvError>` | Parse CSV; delimiter must be one byte and not a quote/CR/LF |
| `parseDefault(text)` | `(string): result<CsvTable, CsvError>` | Comma delimiter with a header row |
| `parseRows(text, delimiter)` | `(string, string): result<CsvTable, CsvError>` | Headerless parsing |
| `stringify(table, delimiter)` | `(CsvTable, string): result<string, CsvError>` | Serialize header (when present) and rows with LF line endings |
| `stringifyRows(rows, delimiter)` | `(table<table<string>>, string): result<string, CsvError>` | Serialize rows without headers |
| `load(path, delimiter, hasHeader)` | `(string, string, bool): result<CsvTable, CsvError>` | Read a file through the `fs` filesystem functions |
| `loadDefault(path)` | `(string): result<CsvTable, CsvError>` | Comma delimiter with a header row |
| `loadRows(path, delimiter)` | `(string, string): result<CsvTable, CsvError>` | Headerless file parsing |
| `save(path, table, delimiter)` | `(string, CsvTable, string): result<int, CsvError>` | Write serialized CSV through the `fs` filesystem functions |
| `rowCount(table)`, `columnCount(table)` | `(CsvTable): int` | Row and effective column counts |
| `headers(table)`, `hasHeaders(table)` | `(CsvTable): table<string>/bool` | Header metadata |
| `rowAt(table, row)`, `headerAt(table, index)` | `(CsvTable, int): result<table<string>/string, CsvError>` | Bounds-checked row/header access |
| `cellAt(table, row, column)` | `(CsvTable, int, int): result<string, CsvError>` | Bounds-checked cell access |
| `columnIndex(table, header)`, `cellByHeader(table, row, header)` | `(CsvTable, string...): result<int/string, CsvError>` | Exact header-name lookup |

CSV quoting follows the usual RFC 4180 style: a field is quoted when needed, a
quoted field may contain delimiters and embedded CR/LF/newlines, and a quote in
a quoted field is written as `""`. The parser accepts quoted fields with embedded
newlines, `""` escapes, CRLF or LF row endings, optional UTF-8 BOM, and blank
lines between rows. Quotes inside unquoted fields, characters between a closing
quote and the delimiter/newline, unterminated quotes, and rows with inconsistent
field counts return `CsvError`. A blank line is skipped; a quoted empty field is
a real one-cell row. The parser is strict about leading whitespace before an
opening quote and spaces after a closing quote. `stringify` quotes empty fields,
fields containing the delimiter/quote/newlines, and fields with leading or
trailing spaces/tabs. It emits LF line endings and includes the header row when
`table.hasHeaders` is true and `headers` is non-empty.

`load`/`loadDefault`/`loadRows` and `save` use the filesystem capability exposed
by `operating_system` (imported by this package under the alias `fs`); the host
still supplies filesystem permissions. A missing path returns `CsvError`, while
lower-level host read/write failures keep their normal trap behavior. `save`
returns `ok(0)` on success. `CsvError` accessor failures (out-of-range
row/column or unknown header) use line/column `0` because they are not parse
positions.

## `config`

`config` is an embedded package for parsing and serializing configuration values. It is
lossless for the data it models and never mutates the process environment when parsing
text.

`ConfigValue` is a non-null handle to flat entry storage. `ConfigKind` has `Null`,
`Bool`, `Int`, `Float`, `String`, `Array`, `Object`, `Date`, `Time`, and `DateTime`.
`Int` is a signed 64-bit config integer; `asInt64` returns its preserved decimal text,
while `asInt`/`getInt` return `int` only when the value fits in 32 bits. `Float` is an
IEEE-754 binary64 config float; `asFloat64` returns the preserved exact text and
`asFloat`/`getFloat` provide an f32 approximation when in range. `Date`, `Time`, and
`DateTime` keep TOML temporal values as text. `Null` is config-data null, not a
language `null` literal.

`ConfigDocument` wraps the entries, root, `ConfigFormat` (`Env`, `Ini`, `Toml`,
`Yaml`, or `Unknown`), and YAML document roots. Use `documentRoot`,
`documentRootAt`, `documentCount`, and `documentFormat`. `ConfigError` carries
`key`, `index`, `line`, `column`, and `message`; syntax and limit failures report
one-based line/column positions where available.

```yenscript
using package config;
from config import *;

fn main() {
    const loaded: result<ConfigDocument, ConfigError> = parseTomlDocument(
        "big = 9223372036854775807\nwhen = 2024-02-29T12:34:56Z\n[server]\nhost = \"localhost\"\n");
    if (loaded:IsOk()) {
        const document: ConfigDocument = loaded:Unwrap();
        const root: ConfigValue = documentRoot(document);
        const big: option<ConfigValue> = get(root, "big");
        if (big:IsSome()) {
            const exact: result<string, ConfigError> = asInt64(big:Unwrap());
        }
    }
}
```

Parsing and documents:

- `parseEnvDocument`, `parseIniDocument`, `parseTomlDocument`, `parseYamlDocument`
  return `result<ConfigDocument, ConfigError>`.
- `parseEnvDocumentWith(text, interpolate, duplicatePolicy)` and
  `parseIniDocumentWith(text, interpolate, duplicatePolicy)` expose `$NAME`/`${NAME}`
  interpolation and `ConfigDuplicatePolicy` (`LastWins`, `FirstWins`, `Reject`).
- `parseDocument(text, format)` selects a parser explicitly.
- `parseEnv`, `parseIni`, `parseToml`, and `parseYaml` remain compatibility wrappers
  returning a `ConfigValue` root; new code should use the document APIs for diagnostics.
- `loadDocument(path)` detects `.env`, `.ini`, `.toml`, `.yaml`, and `.yml`.
  `.config` is intentionally not auto-detected because it has no canonical format;
  use `loadDocumentAs(path, format)` or `parseDocument` when the caller knows the format.
  `load(path)` is the compatibility wrapper returning the first document root.
- `get`, `at`, `length`, `lookup`; kind checks `isNull`, `isBool`, `isInt`, `isFloat`,
  `isString`, `isArray`, `isObject`, `isDate`, `isTime`, `isDateTime`.
- `asBool`, `asInt`, `asInt64`, `asFloat`, `asFloat64`, `asString`, `asDate`,
  `asTime`, `asDateTime`, plus object accessors `getString`, `getInt`, `getFloat`,
  `getBool`. Type mismatches, missing keys, and out-of-range narrowing conversions
  return `ConfigError`.

Formats and dialect limits:

- `.env`: `KEY=VALUE`, optional `export`, `#` comments, single/double quoted values
  with common escapes, quoted or backslash multiline values, empty values, and
  `$NAME`/`${NAME}` interpolation from earlier values (`$$` is a literal `$`).
  Duplicate keys default to last-wins and can be changed with the policy argument.
- `.ini`: `[section]`/`[a.b]`, `key=value` or `key: value`, dotted keys, `#`/`;`
  comments outside quotes, quoted/escaped values, continuation lines, optional
  interpolation, and configurable duplicate-key policy.
- TOML 1.0 syntax: tables, arrays of tables, dotted/quoted keys, inline tables,
  arrays, comments, basic and literal strings including multiline strings and
  `\u`/`\U` escapes, integer bases (decimal, hex, octal, binary) with exact 64-bit
  text storage, floats including `inf`/`nan`, local/offset dates and times, and
  duplicate-key/table-header diagnostics. Arrays of object values serialize as
  valid inline TOML tables rather than preserving `[[array-of-tables]]` spelling.
- YAML 1.2 core syntax: block and flow mappings/sequences, plain/quoted/core-tagged
  scalars, common `|`/`>` block scalars, comments, directives (accepted/skipped),
  per-document anchors/aliases, `!!str`/`!!int`/`!!float`/`!!bool`/`!!null`/
  `!!seq`/`!!map` tags, multi-document streams, and `<<` merge keys. Unknown tags
  and unknown/recursive aliases are rejected. Complex explicit keys (`? key`),
  full block-scalar chomping/indent indicators, and every YAML 1.2 edge case are
  not yet covered; the parser rejects unsupported constructs where it can detect
  them and lists these limits here. No claim of complete YAML 1.2 conformance is
  made before specification tests pass.
- All parsers enforce a 4 MiB input limit, a 100,000-node limit, and a nesting-depth
  limit of 64. Serialization uses `serialize(document, format)` or the format-specific
  `serializeEnv`, `serializeIni`, `serializeToml`, and `serializeYaml` functions;
  these return `result<string, ConfigError>` and report unsupported values (for
  example TOML `Null`, INI arrays, env nested values, or TOML/INI/ENV multi-document
  streams) instead of guessing.

### Conformance

`scripts/config-conformance.py` runs selected cases from the pinned official
`toml-test` TOML 1.0.0 list and `yaml-test-suite` through the embedded parser.
The selected matrix in
[`tests/Conformance/config-conformance-selected.txt`](../tests/Conformance/config-conformance-selected.txt)
currently contains 493 TOML cases (all 208 official TOML 1.0 valid cases plus
285 invalid cases already rejected correctly) and 178 YAML cases. Passing that
matrix is a regression guard for the documented dialect, not a claim of complete
TOML 1.0 or YAML 1.2 support. `--all` reports the remaining official-suite
failures (stricter invalid-input rejection and unsupported YAML constructs such
as complex keys/indent indicators); those limitations are listed above and in
[the conformance README](../tests/Conformance/README.md). The policy is explicit:
no "full YAML/TOML support" claim is made until the complete selected
specification suites pass.

## `operating_system`

The host package's full package name is `operating_system`; use `os` as a package
alias:

```yenscript
using package operating_system as os;
from os import *;
```

The package is implemented in Yenscript over host callbacks; byte-indexed
arguments/environment/cwd callbacks avoid host-side string allocation.

| Function | Signature | Behavior |
| --- | --- | --- |
| `args()` | `(): table<string>` | Program arguments supplied by the host |
| `env(name)` | `(string): string` | Environment value; missing variable is `""` |
| `cwd()` / `chdir(path)` | `(): string` / `(string): void` | Current directory and change directory; failure traps |
| `nowSeconds()` | `(): int` | Unix epoch seconds |
| `monotonicMillis()` | `(): int` | Monotonic milliseconds since host start, capped to int32 |
| `monotonicMicros()` | `(): int` | Monotonic microseconds since host start, capped to int32 |
| `wait(seconds)` | `(int): void` | Sleeps for whole seconds; negative or too-large duration traps |
| `sleepMillis(milliseconds)` | `(int): void` | Sleeps for milliseconds; negative duration traps; uses the existing `env.os_sleep_millis` host import |
| `exit(code)` | `(int): void` | Terminates the host with the given process exit code |
| `exists(path)`, `isFile(path)`, `isDirectory(path)` | `(string): bool` | Filesystem existence/type checks; do not trap on a missing path |
| `readText(path)`, `writeText(path, text)`, `appendText(path, text)` | `(string, ...): string/void` | Read, overwrite, or append UTF-8 text; host I/O errors trap |
| `makeDirectory(path)`, `makeDirectoryAll(path)` | `(string): void` | Create a directory, recursively for the latter |
| `removeFile(path)`, `removeDirectory(path)` | `(string): void` | Delete a file or an empty directory; failures trap |
| `rename(oldPath, newPath)` | `(string, string): void` | Rename/move a file or directory |
| `listDirectory(path)` | `(string): table<string>` | Sorted entry names (files and directories) |

Host imports used by the package (module `env`): `os_args_count`, `os_arg_length`,
`os_arg_byte`, `os_env_length`, `os_env_byte`, `os_cwd_length`, `os_cwd_byte`,
`os_chdir`, `os_now_seconds`, `os_monotonic_millis`, `os_monotonic_micros`,
`os_sleep_millis`,
`os_exit`, and the filesystem callbacks `os_fs_exists`, `os_fs_is_file`,
`os_fs_is_dir`, `os_fs_read_length`, `os_fs_read_byte`, `os_fs_write`,
`os_fs_append`, `os_fs_mkdir`, `os_fs_mkdir_all`, `os_fs_remove_file`,
`os_fs_remove_dir`, `os_fs_rename`, `os_fs_list_count`, `os_fs_list_length`,
and `os_fs_list_byte`. `wait` converts seconds to milliseconds for
`os_sleep_millis`.
`exit` is host-dependent; Yenrun terminates the process with the
requested code, while embedding hosts may choose to isolate it.

### Date and time

`operating_system` declares `Date`, `Time`, `DateTime`, `DateTimeOffset`, and
`Duration` records:

```yenscript
const epoch: DateTime = dateTimeFromEpochSeconds(946684800);
const parsedResult: result<DateTime, InvalidDateTime> = parseIso("2024-02-29T12:34:56Z");
if (parsedResult:IsOk()) {
    const parsed: DateTime = parsedResult:Unwrap();
    console:print(formatIso(parsed));
}
```

- `isLeapYear(year)`, `daysInMonth(year, month): result<int, InvalidMonth>`;
- `dateTimeFromEpochSeconds(seconds)`, `epochSecondsFromDateTime(value)`;
- `nowUtc()`, `nowLocal(offsetSeconds)` (UTC plus an explicit offset);
- `addSeconds(value, seconds)`, `addDays(value, days)`,
  `addDuration(value, duration)`;
- `toDateTimeOffset(value, offsetSeconds)`, `toUtcDateTime(value)`;
- `durationFromSeconds`, `durationSeconds`, `durationAdd`, `durationSub`;
- `formatDateIso(date)`, `formatTimeIso(time)`, `formatIso(dateTime)`,
  `parseIso(text): result<DateTime, InvalidDateTime>` (strict
  `YYYY-MM-DDTHH:MM:SS` with optional trailing `Z`).

Calendar conversion is implemented in Yenscript with the civil-date algorithm;
the host only supplies `nowSeconds`. There is no automatic timezone database in
the package: local time uses an explicit offset, and invalid ISO input returns
`InvalidDateTime { text }`.

`DateTime` stores split civil fields, and `addSeconds`, `addDays`,
`addDuration`, and offset conversion use day counts plus second-of-day. Those
operations therefore work for dates after 2038 within the civil-date field
range without going through i32 epoch seconds. The epoch APIs
(`nowSeconds`, `dateTimeFromEpochSeconds`, `epochSecondsFromDateTime`) remain
i32-based and are limited to `1901-12-13T20:45:52Z` through
`2038-01-19T03:14:07Z`; `nowUtc` and `nowLocal` inherit that host-clock limit.
`Duration.seconds` and `DateTimeOffset.offsetSeconds` are i32 seconds and
duration arithmetic is checked, trapping on overflow. DST transitions are
represented by explicit `DateTimeOffset` offsets, not an automatic timezone
database. This version has no microsecond-precision `DateTime`/`Duration`
fields; `sleepMicros` remains an optional follow-up.

### Argument parsing

`parseArgs(values)` returns a `ParsedArgs` record with `flags`, `options`, and
`positionals` tables. Tokens after `--` are positional; bare `--name`/`-n` are
flags; `--name=value` and `-n=value` are options.

```yenscript
const parsed: ParsedArgs = parseArgs(os:args());
if (flag(parsed, "verbose")) { ... }
const output: string = option(parsed, "output");
const present: bool = hasOption(parsed, "output");
```

`option` returns `""` when the option is absent; `hasOption` distinguishes an
explicitly present option with an empty value.

### Filesystem

```yenscript
makeDirectoryAll("data");
writeText("data/hello.txt", "hello");
appendText("data/hello.txt", " world");
if (exists("data/hello.txt") && isFile("data/hello.txt")) {
    console:print(readText("data/hello.txt"));
}
for (const entry: string in listDirectory("data")) {
    console:print(entry);
}
rename("data/hello.txt", "data/renamed.txt");
removeFile("data/renamed.txt");
removeDirectory("data");
```

The package exposes host filesystem access directly; it is not sandboxed by
itself. An embedding host controls permissions and may reject operations. Text
functions read/write UTF-8 bytes and trap on I/O failures; `listDirectory`
returns names sorted by the host implementations. Reads cache file bytes on the
host between `readText`'s length and byte callbacks.

## `table<T>`

`table<T>` is a built-in type constructor in the language, not a package or a generic
package declaration.

- `const values: table<int> = {1, 2, 3};` creates a table. Variables, including
  tables, must be initialized; the `null` literal no longer exists.
- `values.Length` is the element count (`int`).
- `values:Get(index)` returns an element; `values:Set(index, value)` replaces one.
- `values:Append(value)` appends one element, growing capacity geometrically.
- `values:Resize(newLength)` changes the length. Growing zero/default-initializes new
  elements (empty strings for `string`); shrinking keeps the prefix and, under
  automatic ownership, releases removed managed elements. Negative lengths trap.
- Indices are zero-based. Negative/out-of-range indices trap; accessing a null table
  traps.
- Tables are mutable and shared by reference. Strings and nested tables are stored as
  references/handles. There is no structural equality for tables.
- `table<Record>` supports the same `Append`/`Resize` operations with flat inline
  record slots. There is no delete or keyed-table API; iterate with
  `for (const item: T in values) { ... }`. Tables are not garbage-collected;
  automatic ownership releases acyclic managed values by reference counting,
  and cyclic managed types are rejected with `E028`.
- Empty literal `{}` needs an expected `table<T>` type; a literal mixing incompatible
  element types is rejected (`E107`).

```yenscript
fn main() {
    var values: table<int> = {1, 2, 3};
    values:Set(1, 42);
    values:Append(4);
    values:Resize(6);
    var second: int = values:Get(1);
    var count: int = values.Length;
}
```

## Built-in package limits

`operating_system` exposes the host filesystem, date/time, environment, and process
exit capabilities. The built-in packages intentionally provide no network, thread,
or general process-spawning API; programs that need those must declare native
functions in an external `.ysp` and have the host link them. There is no garbage
collector, no language-level string indexing/iteration, and no general host math
capability. Randomness uses host entropy (`env.random_bits`) to seed a deterministic
PRNG; `math:fixedRandomInt` is the fully deterministic variant.

Filesystem support is already implemented and is not a future package. Network
capability is planned for v0.4; crypto and regex libraries are deferred to v0.5
or later. These future additions remain explicit host-backed capabilities.
