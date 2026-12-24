# Discrete pipe protocol

The injected DLL exposes a named-pipe JSON-RPC surface for inspecting the host
Unity process. This document is the contract between the DLL and any UI /
script that talks to it.

## Command index

Every command the DLL registers, in the order of the sections below. *Backend* says
which runtime serves it: a command of one backend answers the other with
`result.error`. `tools/check_pipe_commands.py` fails the build when this table, the
sections below, `MagicStrings.h`, `PipeCommands.cs` and the registered handlers
disagree.

| Command | Backend | Purpose |
| --- | --- | --- |
| [`ping`](#ping-both) | Both | Liveness check |
| [`handshake`](#handshake-both) | Both | Backend, runtime, protocol version, build and process identity |
| [`scan`](#scan-both) | Both | Re-run backend detection and drop the cached class ranges |
| [`getDispatcherStats`](#getdispatcherstats-both) | Both | Main-thread dispatcher state |
| [`setKeepForeground`](#setkeepforeground--getkeepforeground-both) | Both | Turn the keep-foreground (run in background) hook on or off |
| [`getKeepForeground`](#setkeepforeground--getkeepforeground-both) | Both | Keep-foreground hook state |
| [`readMemory`](#readmemory-both) | Both | Read raw bytes |
| [`writeMemory`](#writememory-both) | Both | Write raw bytes |
| [`resolvePointer`](#resolvepointer-both) | Both | Follow a pointer chain |
| [`registerSymbol`](#registersymbol) | Both | Store an address under a name |
| [`lookupSymbol`](#lookupsymbol) | Both | Read a stored name back |
| [`listSymbols`](#listsymbols) | Both | List the stored names |
| [`getAssemblies`](#getassemblies-both) | Both | Loaded assemblies |
| [`getClasses`](#getclasses-both) | Both | An assembly's classes |
| [`getClassInfo`](#getclassinfo-both) | Both | One class: parent, fields, methods |
| [`getFieldInfo`](#getfieldinfo-both) | Both | One field of a class |
| [`getMethodInfo`](#getmethodinfo-both) | Both | Every overload of a named method |
| [`getStaticFieldData`](#getstaticfielddata-both) | Both | Address of a static field's storage |
| [`getMetadataStats`](#getmetadatastats-both) | Both | Name character-set statistics (obfuscation check) |
| [`dumpClassInfo`](#dumpclassinfo-both) | Both | getClassInfo for every user-assembly class in one call |
| [`monoCompileMethod`](#monocompilemethod-mono) | Mono | JIT-compile a method, return its native entry |
| [`monoGetVTable`](#monogetvtable-mono) | Mono | A class's MonoVTable in the root domain |
| [`findInstances`](#findinstances-both) | Both | Live instances of a class |
| [`walkInstance`](#walkinstance-both) | Both | Decode every field of one instance |
| [`walkInstances`](#walkinstances-both) | Both | walkInstance for many addresses in one call |
| [`setInstanceField`](#setinstancefield-both) | Both | Write a primitive field of an instance |
| [`listFieldValuesAcrossInstances`](#listfieldvaluesacrossinstances-both) | Both | One field's value across every live instance |
| [`searchSymbols`](#searchsymbols-both) | Both | Fields and methods whose name contains a substring, across classes |
| [`findFieldReferences`](#findfieldreferences-both--backend-symmetric-wire-shape) | Both | Methods that read or write a field |
| [`walkArray`](#walkarray-both) | Both | Decode a managed array's elements |
| [`getEnumValues`](#getenumvalues-both) | Both | Enum member names and values |
| [`il2cppGetMetadataStrings`](#il2cppgetmetadatastrings-il2cpp) | IL2CPP | Strings from global-metadata.dat |
| [`il2cppGetMetadataRegistration`](#il2cppgetmetadataregistration-il2cpp) | IL2CPP | Probe of the Il2CppMetadataRegistration scan (diagnostic) |
| [`diagnoseClassReferences`](#diagnoseclassreferences-il2cpp) | IL2CPP | Every slot holding a class pointer (diagnostic) |
| [`dumpLazyInitSlots`](#dumplazyinitslots-il2cpp) | IL2CPP | Sample lazy-init class slots (diagnostic) |
| [`scanFieldValue`](#scanfieldvalue) | Both | One-shot Unity-aware value scan |
| [`beginValueScan`](#beginvaluescan--refinevaluescan--endvaluescan) | Both | First Scan: open a value-scan session |
| [`refineValueScan`](#beginvaluescan--refinevaluescan--endvaluescan) | Both | Next Scan on a value-scan session |
| [`endValueScan`](#beginvaluescan--refinevaluescan--endvaluescan) | Both | Close a value-scan session |
| [`cancelScan`](#cancelscan) | Both | Cancel the calling program's running scans (sent on another connection) |
| [`beginGroupScan`](#begingroupscan--refinegroupscan--querygroupcandidates--endgroupscan) | Both | Multi-value group scan: open a session |
| [`refineGroupScan`](#begingroupscan--refinegroupscan--querygroupcandidates--endgroupscan) | Both | Next pass of a group scan |
| [`queryGroupCandidates`](#begingroupscan--refinegroupscan--querygroupcandidates--endgroupscan) | Both | Page through a group scan's candidates |
| [`endGroupScan`](#begingroupscan--refinegroupscan--querygroupcandidates--endgroupscan) | Both | Close a group-scan session |
| [`whatIsAt`](#whatisat) | Both | Instance, class and field at an address |
| [`getClassRangeStats`](#getclassrangestats) | Both | Class-pointer cache statistics (diagnostic) |
| [`findMethodInstances`](#findmethodinstances) | Both | Every overload of a method with its native address |
| [`getMethodAobPattern`](#getmethodaobpattern) | Both | CE AOB pattern from a native address |
| [`callMethod`](#callmethod-il2cpp--mono) | Both | Invoke a managed method |
| [`il2cppGetMetadataTypeFields`](#il2cppgetmetadatatypefields-il2cpp) | IL2CPP | A type's fields from metadata, const literals included |
| [`dumpIl2cppSymbols`](#dumpil2cppsymbols-il2cpp) | IL2CPP | Class and method labels for x64dbg / Ghidra / IDA |
| [`snapshotBegin`](#snapshotbegin) | Both | Capture every live managed instance: open a snapshot |
| [`snapshotChunk`](#snapshotchunk) | Both | Next classes of a snapshot |
| [`snapshotEnd`](#snapshotend) | Both | Close a snapshot session |

## Connection

| Property | Value |
| --- | --- |
| Pipe name | `\\.\pipe\DiscreteBfx_<pid>`, one per game process (the game's process id in decimal). The DLL also serves the [legacy name](#pipe-names) `\\.\pipe\DiscreteBfx` while no other process owns it |
| Direction | duplex (`InOut`) |
| Framing | line-delimited UTF-8 JSON; each request and each response is one line terminated with `\n` |
| Concurrency | up to 4 clients at a time (`kMaxClients`) over both names together, each served on its own worker thread; sessions (`snapshot*`, `beginValueScan`, `beginGroupScan`) are isolated per connection (`ownerClientId`), and so is cancellation (see [`cancelScan`](#cancelscan)) |
| Lifetime | created by `Discrete_StartPipe` after `Discrete_Init`; torn down by `Discrete_StopPipe` or `Discrete_Shutdown`. A name is never shared between processes: while another one owns it, the server retries every 0.25–2 s and the pipe comes up as soon as the name is free. Each name has an acceptor thread of its own, so a refused one does not delay the other |
| Line cap | a request line longer than 1 MiB is read to its end, skipped and answered with `-32600` and `"id": null`; the connection stays usable. A line that passes 64 MiB without a `\n` gets the client disconnected |

### Pipe names

`\\.\pipe\DiscreteBfx_<pid>` leads to process `<pid>` and to nothing else, which is
why a client that knows its game dials that name. A game's pipe is found without
opening any: list `\\.\pipe\` for the prefix. A listed name is a live server.

`\\.\pipe\DiscreteBfx` (legacy) is the one name every DLL served before. A newer DLL
still serves it when it can own it, so saved tables, older scripts and older UIs keep
working with a single game. With several games it leads to whichever came first, so a
client may use it only for an older DLL, and only after proof:

- **by process**: `GetNamedPipeServerProcessId` on the connection, or
- **by `handshake` on the same connection**: its `pid` must be the wanted process. A
  DLL that sends no `pid` is compared by `game_pointer_size` and `game_module`.

A connection never changes the process it leads to; a name can, between two
connections. DiscreteUI (`GamePipeConnector`) and the Lua bridge (the *Pipe transport*
block of `discrete_utils.lua`, `unity_invoke.lua` and `unity_symbols.lua`) follow
this. `Discrete_IsPipeListening` answers for the own name,
`Discrete_IsLegacyPipeListening` for the legacy one; a DLL without the latter export
has the legacy name only.

The client limit is shared, and an instance is offered only while a slot is free: with
every slot taken, an open of either name fails with `ERROR_PIPE_BUSY`, as a full pipe's
does. Two clients that go for the last slot through the two names at the same moment
may both get a connection; one of them is dropped at once. No client is connected and
left waiting.

Open from PowerShell:

```powershell
$client = New-Object System.IO.Pipes.NamedPipeClientStream(
    '.', "DiscreteBfx_$gamePid", 'InOut')
$client.Connect(5000)
$writer = New-Object System.IO.StreamWriter($client); $writer.AutoFlush = $true
$reader = New-Object System.IO.StreamReader($client)
```

## Envelope

### Request

```jsonc
{
  "id": <any>,        // echoed back; correlate request/response. May be omitted.
  "cmd": "<string>",  // required.
  "args": { ... }     // command-specific. Empty object if omitted.
}
```

### Response

Successful dispatch:

```jsonc
{
  "id": <echoed>,
  "result": { ... }   // command-specific payload.
}
```

Dispatcher-level failure:

```jsonc
{
  "id": <echoed-or-null>,
  "error": { "code": <int>, "message": "<string>" }
}
```

Error codes raised by the dispatcher itself:

| Code | Reason |
| --- | --- |
| `-32700` | request line was not valid JSON |
| `-32600` | request had no `cmd` field or exceeded max frame size |
| `-32601` | `cmd` not registered (unknown command) |
| `-32000` | handler threw a C++ exception (message is `what()`). A scan whose worker ran out of memory in the game process answers this way: it never returns the partial result |
| `-32603` | internal: response failed to serialize (rare; should not happen with `error_handler_t::replace`) |

**Handler-level errors (`result.error`):** Once a command dispatches to its
handler, business/runtime failures (e.g. runtime not resolved, class not found,
bad arg value, runtime faulted) are returned inside `result` with an
`"error": "<message>"` string field rather than an envelope `error`. Every
typed result DTO in `ProtocolModels.cs` exposes `Error` so callers can always
inspect handler-level failures alongside envelope errors:

```jsonc
{ "id": 1, "result": { "error": "class not found: Foo.Bar" } }
```

When you get `result.error`, the rest of the result object may carry partial
context (e.g. `step`, `address`, `trace` for `resolvePointer`).

**Runtime fault:** when a memory fault unwound out of a Mono / IL2CPP call that
may have held a runtime lock, every command that could enter the runtime again is
refused before its handler runs, so that no pipe slot blocks on a lock nobody
releases:

```jsonc
{ "id": 1, "result": { "ok": false, "error": "runtime_corrupted_restart_game",
                       "reason": "SEH fault 0xC0000005 inside mono_class_vtable ..." } }
```

Still answered: raw memory access, sessions that only re-read memory
(`refineValueScan`, `refineGroupScan`, `end*`, `snapshotEnd`), `cancelScan`, the
symbol map, the dispatcher and keep-foreground commands, the offline
`il2cppGetMetadata*` family, `ping`, and `handshake` — which then carries
`runtime_faulted: true`, `runtime_fault_reason`, and the last known
`assemblies_count`. The list is `kCommandsSafeAfterFault` in
`dll/src/shared/RuntimeGate.h`; a command that is not on it is gated. Only
restarting the game clears the state.

## Common argument conventions

### Addresses

Anywhere an `address`, `base`, or similar pointer-sized integer is accepted,
the DLL parses strictly via `ExportHelpers::ParseAddressStrict`:

* **hex string** with or without `0x`/`0X` prefix — `"0x7FF6CAFEBABE"` / `"7FF6CAFEBABE"` (must consume the entire string; leading spaces/signs, trailing garbage, decimal strings, and overflow are rejected)
* **non-negative JSON integer** — `140711840456894` (negative integers and floating-point numbers are rejected)
* values exceeding `UINTPTR_MAX` (e.g. `> 0xFFFFFFFF` on 32-bit x86 Mono targets) are rejected rather than silently truncated

Returned addresses are always uppercase hex strings (`"0x..."`).

### Class specs

Many commands resolve a runtime class by `assembly` + `namespace` + `name`:

```jsonc
{ "assembly": "Assembly-CSharp", "namespace": "", "name": "ItemMenu" }
```

`namespace` is the empty string for top-level types. `assembly` is the
short name (no `.dll` suffix), e.g. `"UnityEngine.CoreModule"` or
`"mscorlib"`.

### Backend tagging

Each command below is annotated with the backend that exposes it:

* **Both** — registered in the backend-agnostic block
* **Mono** — registered only when the Mono variant DLL is loaded
* **IL2CPP** — registered only when the IL2CPP variant DLL is loaded

The `handshake` `dll_variant` field tells you which variant you're talking to.

---

## Connection commands

### `ping` *(Both)*

Round-trip liveness check.

```jsonc
// request
{ "id": 1, "cmd": "ping" }
// response
{ "id": 1, "result": { "pong": true } }
```

### `handshake` *(Both)*

Identifies the runtime, the DLL build, and the backend it's compiled for.

```jsonc
{ "cmd": "handshake" }
// result:
{
  "engine": "Unity",
  "pid": 12345,                   // the game process this DLL lives in
  "legacy_pipe": true,            // this process also owns the legacy pipe name (absent: it has no other)
  "backend": "IL2CPP",            // detected from the host process
  "dll_variant": "IL2CPP",        // which DLL variant is loaded
  "game_module": "Game.exe",
  "unity_version": "2021.3.39f1",
  "metadata_version": 29,
  "assemblies_count": 57,
  "build": 1579,
  "protocol": 1,
  "stable_module_relative_methods": true,
  "commands": ["beginGroupScan", "beginValueScan", "..."]
}
```

`commands` lists every sorted RPC command name registered on the active DLL
variant so clients can probe optional capabilities without switching on the
`backend` string.

### `scan` *(Both)*

Same shape as `handshake`. Re-runs backend detection and invalidates cached
class ranges — useful after a domain reload (Mono) or assembly load.

### `getDispatcherStats` *(Both)*

Diagnostic snapshot of the main-thread dispatcher (`MainThreadDispatcher`)
used by `callMethod(..., main_thread: true)`. Takes no arguments.

```jsonc
// result:
{
  "initialized": true,
  "hook_installed": true,
  "main_thread_id": 12340,
  "tick_count": 4820,
  "submit_count": 12,
  "drain_count": 12,
  "timeout_count": 0,
  "reject_count": 0,
  "last_tick_age_ms": 8,
  "queue_depth": 0,
  "is_healthy": true
}
```

### `setKeepForeground` / `getKeepForeground` *(Both)*

Toggle or query the native Win32 run-in-background hook (`ForegroundHook`),
keeping Unity ticking when unfocused even when IL2CPP strips
`UnityEngine.Application.set_runInBackground`.

```jsonc
// setKeepForeground request: { "enable": true }
// response:                  { "state": 1 }    // 1 = enabled, 0 = disabled, < 0 = hook install error

// getKeepForeground request: {}
// response:                  { "state": 1 }    // 1 = enabled, 0 = disabled
```

---

## Memory commands

### `readMemory` *(Both)*

Read raw bytes from the host process.

| Arg | Type | Notes |
| --- | --- | --- |
| `address` | address | required |
| `size` | uint | required, `[1, 1048576]` |

```jsonc
// result:
{
  "address": "0x...", "size": 16,
  "hex": "DEADBEEF..."   // uppercase, 2 chars per byte, no separators
}
```

Soft errors: `result.error == "memory not readable"` (region uncommitted /
PAGE_NOACCESS / past PAGE_GUARD).

### `writeMemory` *(Both)*

Write raw bytes. Caller is responsible for not corrupting the runtime.

| Arg | Type | Notes |
| --- | --- | --- |
| `address` | address | required |
| `hex` | string | required; spaces / commas / newlines stripped before parse; even nibble count |

```jsonc
// result:
{ "address": "0x...", "written": 4 }
```

Soft errors: `result.error == "memory not writable"`.

### `resolvePointer` *(Both)*

Cheat Engine pointer-chain semantics: every offset except the last is
dereferenced; the last is added but not.

| Arg | Type | Notes |
| --- | --- | --- |
| `base` | address | required |
| `offsets` | int64[] | optional; signed offsets |
| `size` | uint | optional; if present and ≤ 4096, the final address is read and `hex` is included |

```jsonc
// result:
{
  "final_address": "0x...",
  "trace": ["0x...", "0x...", "0x..."],   // base, then post-each-step
  "size": 8, "hex": "0102030405060708"     // only if size given and read OK
}
```

Soft error mid-chain: `result.error == "deref failed at step"` plus
`step`, `address`, and `trace` so far.

---

## Symbol registry *(Both)*

A simple in-DLL named-pointer map. CRUD via a single command (action chooses
the verb) plus two convenience reads.

### `registerSymbol`

| Arg | Type | When |
| --- | --- | --- |
| `name` | string | always required |
| `action` | `"set"` (default) / `"get"` / `"delete"` | optional |
| `address` | address | required for `"set"` |

```jsonc
// set
{ "cmd": "registerSymbol",
  "args": { "name": "world_root", "address": "0x1F8A0000" } }
// → { "name": "world_root", "address": "0x...", "set": true }

// get
{ "cmd": "registerSymbol",
  "args": { "name": "world_root", "action": "get" } }
// → { "name": "world_root", "address": "0x..." }

// delete
{ "cmd": "registerSymbol",
  "args": { "name": "world_root", "action": "delete" } }
// → { "name": "world_root", "deleted": true }
```

### `lookupSymbol`

```jsonc
{ "cmd": "lookupSymbol", "args": { "name": "world_root" } }
// → { "name": "...", "address": "0x..." }
```

### `listSymbols`

```jsonc
{ "cmd": "listSymbols" }
// → { "count": 2, "symbols": [ {"name":"...","address":"0x..."}, ... ] }
```

The map is in-memory; it does not survive DLL unload.

---

## Assembly / class introspection

### `getAssemblies` *(Both)*

```jsonc
// → { "count": 57,
//      "assemblies": [{ "name": "Assembly-CSharp", "path": "..." }, ...] }
```

### `getClasses` *(Both)*

| Arg | Type | Notes |
| --- | --- | --- |
| `assembly` | string | required |

```jsonc
// IL2CPP result entry: { "namespace": "...", "name": "..." }
// Mono result entry  : { "namespace": "...", "name": "...", "token": <uint> }
```

### `getClassInfo` *(Both)*

Args: class spec.

```jsonc
{
  "namespace": "UnityEngine", "name": "Transform",
  "parent": { "namespace": "UnityEngine", "name": "Component" },
  "fields":  [{ "name": "m_CachedPtr", "type": "System.IntPtr",
                "offset": 16, "flags": 0, "static": false }, ...],
  "methods": [{ "name": "GetChild", "token": <uint>, "flags": <uint>,
                "static": false,
                "address": "0x..."  // IL2CPP only — AOT entry point
              }, ...]
}
```

`flags` is the raw CLR `FieldAttributes` / `MethodAttributes` bitfield.
The `static` boolean is `(flags & 0x10) != 0` for fields.

What the runtime says about an instance field's type is added where the type name
does not give it (BCL scalars, static fields and absent facts are left out):
`is_enum`, `is_value_type`, `underlying_type` (enums), `value_size` (inline size of a
value type, enums included). The class itself carries `value_size` when it is a value
type. A generic definition gets no `value_size`.

`layout_open: true` marks a generic definition whose field offsets need not be those of an
object. On IL2CPP that is each one, and the offsets are 0. On Mono it is one with an
instance field, own or inherited, that is of a type parameter or a struct that holds one;
its offsets hold when the type argument is a class. Otherwise the key is absent.

`enum_class` (`{"assembly", "namespace", "name"}`) is the exact class of an enum field, or
of the enum elements of a `T[]` field, ready for [`getEnumValues`](#getenumvalues-both): a
type name spells a nested enum like a namespace, and does not tell two assemblies apart.
A nested one is `Outer/Inner`; inside a generic class it is the definition's,
``Outer`1/Inner``. `walkInstance` fields and dictionary pairs carry it too.

### `getFieldInfo` *(Both)*

Args: class spec + `"field": "<name>"`. Same per-field shape as `getClassInfo`.

### `getMethodInfo` *(Both)*

Args: class spec + `"method": "<name>"`. Returns `{ "matches": [...] }` since
overloads share a name. Same per-method shape as `getClassInfo`.

### `getStaticFieldData` *(Both)*

Args: class spec + `"field": "<name>"`. Returns the in-process address of the
static field's storage so callers can `readMemory` it directly.

```jsonc
// → { "field": "...", "type": "...", "offset": <int>, "flags": <uint>,
//      "address": "0x..." }
```

A field without an address returns `"error": "static field not resolvable: <field>"`,
followed by ` (<reason>)` when the cause is known, and the `reason` on its own; test
`reason`, not the text. Values: `open_generic` (Mono: the class has unfilled type
parameters, so there is no storage), `vtable_null` (Mono), `static_data_null` (the
runtime has no storage for the class; on IL2CPP the game has not used it yet, or it is
an open generic, which never gets any), `thread_static`, `literal`, `not_static`, and
`""` when the class has no field of that name or a runtime call is missing.

### `getMetadataStats` *(Both)*

Summarizes type-name / namespace character-set statistics across all loaded
assemblies (Mono) or `global-metadata.dat` type definitions (IL2CPP) to help
the UI detect obfuscated / non-ASCII builds and unsupported metadata tables.
Takes no arguments.

```jsonc
// → {
//   "total": 12480, "ascii": 12450, "non_ascii": 30, "obfuscated_pct": 0.24,
//   "scope": "metadata_all" | "all_assemblies",
//   "assemblies_scanned": 57,     // Mono only
//   "tablesDegraded": false,      // IL2CPP only (true if v38+ stride validation failed)
//   "typeTablesSupported": true   // false for strings-only IL2CPP metadata versions
// }
```

### `dumpClassInfo` *(Both)*

Bulk `getClassInfo` across every class in the requested assemblies in a single
pipe RPC (used by batch SDK header / symbol exporters).

| Arg | Type | Notes |
| --- | --- | --- |
| `assemblies` | string[] | required; short assembly names (e.g. `["Assembly-CSharp"]`). A name listed twice counts once |
| `limit` | uint | optional; max classes returned (0 / omitted = unlimited) |

```jsonc
// → {
//   "rows": [
//     { "assembly": "Assembly-CSharp", "namespace": "Game", "name": "Player",
//       "parent": { "namespace": "UnityEngine", "name": "MonoBehaviour" },
//       "fields": [...], "methods": [...], "value_size": 12, "layout_open": true, "error": null }
//   ],
//   "count": 1503,
//   "scanned": 1503,
//   "truncated": false,
//   "missing_assemblies": []   // omitted when empty
// }
```

### `monoCompileMethod` *(Mono)*

Args: class spec + `"method": "<name>"`. JIT-compiles the uniquely-named
method and returns its native entry-point. An overloaded name answers `"error"`
with `"ambiguous": true` / `"match_count": <n>`; use `findMethodInstances` for it.

```jsonc
// → { "method": "...", "token": <uint>, "address": "0x...", "ambiguous": false, "match_count": 1 }
```

`"method not found: <name>"` means the class has no such method. Any other failure
answers `"error": "method not compiled: <name> (<reason>)"` with `"ambiguous": false`.
The reason says, for example, that the method is abstract or an interface method, that
it or its class is an open generic, that compiling raised a managed exception (named,
with its message: a static constructor that fails), or that the runtime faulted.

### `monoGetVTable` *(Mono)*

Args: class spec. Returns the `MonoVTable*` for the class in the root
domain — the same value `findInstances` searches for.

```jsonc
// → { "vtable": "0x..." }
```

A class whose type parameters are not filled in (`List<T>` itself, not `List<int>`)
has no vtable and no instances; the call returns an `error` that says so.

---

## Instance discovery & walking

### `findInstances` *(Both)*

Heap-scans every committed RW page for the class header pointer. In IL2CPP
that's the `Il2CppClass*` (the first qword of every object); in Mono it's the
`MonoVTable*`. Aligned to 8 bytes. On Mono, a class whose type parameters are not
filled in (`List<T>` itself, not `List<int>`) has no vtable and no instances; the
call returns an `error` that says so.

| Arg | Type | Notes |
| --- | --- | --- |
| `assembly`, `namespace`, `name` | class spec | required |
| `limit` | uint | optional, default 256, capped at 4096. **Bounds the RAW scan** — filtering (below) happens after, so a filtered query can return far fewer. Raise `limit` if the target may sit past the first `limit` raw hits. |
| `validate` | bool | optional, **default true**. Re-read the candidate's first qword; keep only if it still equals the class header (`MonoVTable*` / `Il2CppClass*`). Drops transient stack/register-spill slots. |
| `aliveOnly` | bool | optional, default false. For `UnityEngine.Object`-derived classes: require `m_CachedPtr` (at `+cachedPtrOffset`) `!= 0`. Drops destroyed Unity shells. |
| `cachedPtrOffset` | uint | optional, default = object header size (`0x10` on x64, `0x8` on x86). The `m_CachedPtr` offset used by `aliveOnly`. |
| `sane` | bool | optional, default false. Read this class's **managed reference fields** (non-static, non-value-type — from class metadata) and require each to be null OR point to readable committed memory. Drops stale/freed/torn slots that hold garbage (e.g. `0x8800D300C75AB77B`) in a reference field. Generic, no per-class config. Response reports `filter.sane_dropped` + `filter.sane_ref_fields` (0 ⇒ metadata unavailable, sane skipped). Value types and `IntPtr` (native pointers like `m_CachedPtr`) are NOT checked. |
| `fieldFilter` | array | optional. AND-combined predicates `{offset,type,op,value}` evaluated per candidate (see below). The **generic targeting engine** — the caller supplies the per-class predicate; nothing is class- or game-specific. |
| `liveOnly` | bool | optional, default false. **Mono only.** Enumerate via `mono_gc_walk_heap` (live objects only) instead of the raw scan. ⚠️ **`mono_gc_walk_heap` is a no-op stub on Unity's bdwgc/Boehm builds** (verified on Core Keeper: 0 objects) — the functional bdwgc path is the unity-liveness API (deferred). When the walk yields nothing, `liveOnly` falls back to the raw scan and sets `filter.live_walk_unsupported`; `filter.live_walk` reports whether the walk actually drove the result. |

**`fieldFilter` predicate** — each entry: `{ "offset": <uint>, "type": <managed type>, "op": <op>, "value": <operand> }`
- `type`: numeric (`System.Int32`/`UInt32`/`Int64`/`UInt64`/`Int16`/`UInt16`/`Byte`/`SByte`/`Single`/`Double`/`Boolean`/`Char`), pointer (`ptr`/`System.IntPtr`/`System.UIntPtr`/`ref`/`object`), or `string`/`System.String`.
- `op`: numeric → `==`,`!=`,`<`,`<=`,`>`,`>=`,`nonzero`(default),`zero`; pointer → `nonnull`(default),`null`,`==`,`!=`; string → `nonempty`,`empty`,`==`,`!=`,`contains`.
- `value`: numeric/bool for numeric ops (integers compare exactly, so a 64-bit operand may also be a decimal / `0x` string); hex string or number for pointer `==`/`!=`; string for string ops. Omit for `nonzero`/`nonnull`/`zero`/`null`/`empty`/`nonempty`. A malformed predicate keeps the candidate.
- Example — isolate Core Keeper's local player: `"fieldFilter":[{"offset":1532,"type":"System.Int32","op":"==","value":1}]` (`playerIndex==1`, offset `0x5FC`). The same engine works for any game by supplying a different predicate.

```jsonc
// IL2CPP result:
{
  "class_ptr": "0x...",         // Il2CppClass* — and also the searched-for first-qword pointer
  "count": 100, "limit": 256,
  "matches": ["0x...", "0x...", ...],
  "filter": { "applied": true, "raw_count": 100, "validate_dropped": 2,
              "alive_dropped": 0, "field_dropped": 0, "kept": 98 }
}
// Mono result:
{
  "class_ptr": "0x...",         // MonoClass* — class identity (added 2026-05-08 for cross-backend uniformity)
  "vtable": "0x...",            // MonoVTable* — the first-qword pointer the heap scan matched on
  "count": 100, "limit": 256,
  "matches": ["0x...", "0x...", ...],
  "filter": { "applied": true, "raw_count": 100, "validate_dropped": 0,
              "alive_dropped": 5, "field_dropped": 76, "kept": 1,
              "live_walk": false }   // live_walk=true when mono_gc_walk_heap was used
}
```

> **Reducing false positives — which lever?** Three fake profiles, three tools:
> 1. *Transient stack/register slots* → `validate` (on by default).
> 2. *Destroyed Unity shells* → `aliveOnly` (m_CachedPtr); or Mono `liveOnly`.
> 3. *Dead/uncollected objects + runtime bookkeeping* → Mono `liveOnly` (`mono_gc_walk_heap`); IL2CPP `excludeArena` (default on): drops a word that holds the class pointer without starting an object (a metadata table, a class struct), judged by the word itself and the one behind it, and never counts it toward `limit`.
> 3b. *Stale / freed / torn slots* (valid header, but reference fields hold garbage) → `sane` (reference-field pointer validation). Generic, both backends.
> 4. *Live but semantically-uninteresting siblings* (pooled / template / prefab instances of the same class — e.g. Core Keeper's ~80 PlayerControllers) → **only `fieldFilter`** can separate these, because they are genuinely live, valid objects. Liveness/arena filters do not remove them.

**Both backends now return `class_ptr`** so cross-backend consumers can
read one canonical field. **Mono's heap scan target is `vtable`** (the
MonoObject header's first qword is MonoVTable*, not MonoClass*) — if a
client validates instances by comparing `*(addr) == header`, use
`vtable` on Mono and `class_ptr` on IL2CPP.

⚠️ **False positives are common, especially for hot Unity classes.**
Heap scan is "first qword equals target" across all RW pages — it picks
up:
- **Thread stacks** (stale local variables of the matching pointer
  type — addresses look like `0x67_xxxx`, `0xB5_xxxx`, `0xF5_xxxx`).
- **IL2CPP metadata structures** (RGCTX entries, `Il2CppType` records,
  vtable pieces — these legitimately store class pointers at
  offset 0). Even Phase 17 `whatIsAt` can be fooled.

For consumers that intend to invoke `runtime_invoke` on the matches:
pre-filter with a class-pointer validation memory read AND a layout
sanity check (e.g. for `UnityEngine.Object` derivatives, validate
`m_CachedPtr` at +0x10 is a plausible native pointer). For
`UnityEngine.*`-derived classes, **prefer Unity's own enumeration
APIs** (e.g. `Object.FindObjectsOfType(Type, bool)` if not stripped) —
zero false positives. See
`docs/lessons-learned.md` "findInstances heap scan picks up
thread-stack false positives — validate before invoking".

### `walkInstance` *(Both)*

Given an instance start address + class spec, walk the inheritance chain and
decode every managed instance field. Static and literal fields are skipped.

| Arg | Type | Notes |
| --- | --- | --- |
| `address` | address | required; instance start (first qword is the class header) |
| `assembly`, `namespace`, `name` | class spec | required |

```jsonc
// → {
//   "address": "0x...", "namespace": "...", "name": "...",
//   "depth": 4,                 // chain length (self + ancestors), capped at 16
//   "count": 12,                // total fields decoded, capped at 4096
//   "fields": [
//     { "name": "x", "type": "System.Single", "offset": 16,
//       "from": "Vec3", "address": "0x...",
//       "value": 1.5 },
//     { "name": "label", "type": "System.String", "offset": 32,
//       "from": "Item", "address": "0x...",
//       "ptr": "0x...", "string": "Sword", "string_length": 5 },
//     { "name": "owner", "type": "Player", "offset": 40,
//       "from": "Item", "address": "0x...",
//       "ptr": "0x..." },                        // unknown reference type
//     ...
//   ]
// }
```

Per-field decoding rules:

| `type` | Output keys |
| --- | --- |
| `System.Boolean` | `value` (bool) |
| `System.Byte` / `System.SByte` | `value` (int) |
| `System.Int16` / `System.UInt16` / `System.Char` | `value` (int) |
| `System.Int32` / `System.UInt32` | `value` (int) |
| `System.Int64` / `System.UInt64` | `value` (int) |
| `System.Single` / `System.Double` | `value` (number) |
| `System.IntPtr` / `System.UIntPtr` | `ptr` (hex string) |
| `System.String` | `ptr` + (`string` + `string_length`) on success, or `string_error` |
| anything else | `ptr` (8-byte qword as hex) |

If the address is unreadable, the decoded entry carries `"error":
"unreadable"` instead of a value.

The string layout (`length` at `+0x10`, UTF-16 chars at `+0x14`) is identical
between Mono-bdwgc and IL2CPP, so the same decoder serves both backends.

### `walkInstances` *(Both)*

Several `walkInstance` requests in one round trip. Each item is the `args` object
of one `walkInstance` (every form of it, `klass_from_header_addr` included) and
runs through the same handler: same validation, same per-walk thread attach, same
trace lines in the walk log.

| Arg | Type | Notes |
| --- | --- | --- |
| `items` | array of objects | required, at most 256 (`WalkBatch::kMaxItems`); more is an error and walks nothing |
| `timeLimitMs` | int | optional, default 250, clamped to 20–5000 |
| `byteLimit` | int | optional, default 4 MiB, clamped to 64 KiB–16 MiB; an estimate of the reply, checked between items |

```jsonc
// → {
//   "requested": 3,
//   "count": 2,                 // results returned
//   "stop": "time",             // only when shorter than the request:
//                               // "time" | "bytes" | "cancelled" | "runtime_faulted"
//   "results": [ { <walkInstance result> }, { "error": "..." } ]
// }
```

`results[i]` answers `items[i]`, with its own `error` where that walk failed; one bad
item does not fail the rest. The bounds are checked between items and the first item
always runs, so a client that resends the remaining items makes progress (a
`"cancelled"` reply may be empty). Like `walkInstance` it is refused as a whole after a
runtime fault; a fault that latches half way ends it with
`"stop": "runtime_faulted"`. It owns a cancellation scope, so `cancelScan` and a
disconnect end it. Probe for it with the handshake's `commands`.

### `setInstanceField` *(Both)*

Phase 21a — **inverse of `walkInstance`'s per-field read**. Given an instance
address + cumulative field offset + a wire-type tag + a JSON-typed value,
writes `sizeof(type)` bytes at `instance + fieldOffset` via SEH-protected
`SafeWriteBytes`. Backend-agnostic (just process memory write — no Mono /
IL2CPP API calls; the caller already knows the field offset from a prior
`walkInstance` response).

v1 scope: primitives (bool, signed + unsigned 8/16/32/64, float, double, char)
plus raw address. Reference-type writes (`System.String`, object pointer)
are out of scope — they need `il2cpp_string_new` / `mono_string_new` plus
proper GC-root marshaling, deferred to v2.

| Arg | Type | Notes |
| --- | --- | --- |
| `address` | address | required; instance start (first qword is the class header) |
| `fieldOffset` | int | required; cumulative bytes from `address` to the field storage (0 if `address` already points at the field). Must be in `[0, 16_777_216]`. |
| `type` | string | required; one of `bool` / `int8` / `uint8` / `int16` / `uint16` / `int32` / `uint32` / `int64` / `uint64` / `float` / `double` / `char` / `address`. CLR names (`System.Int32`, `System.Boolean`, …) also accepted. |
| `value` | typed | required; JSON number for numeric types, `true`/`false` (or 0/1) for `bool`, `0x...` hex string for `address`, single-char string or numeric code point for `char`. Integer types also accept a decimal / `0x` string, and refuse a fractional or out-of-range value instead of truncating it. |

```jsonc
// → {
//   "ok":           true,                 // false when memory not writable / value out of range
//   "address":      "0x...",              // echoed instance address
//   "fieldOffset":  32,                   // echoed
//   "fieldAddress": "0x...",              // computed instance + offset
//   "type":         "int32",              // echoed
//   "written":      4                     // bytes actually written
// }
```

Soft errors (memory unwritable, value out of range for type, unsupported
type tag) land in the result envelope as `error: "..."` with `ok: false`
and (for unwritable memory) the echoed `address` / `fieldOffset` /
`fieldAddress` / `type` / `size` fields so the caller can show the rejected
write verbatim. For an unsupported type tag the result also carries a `hint`
pointing at the deferred-to-v2 reference-type story.

**Caveats**:
- The same heap-scan false positives as `findInstances` / `walkInstance`
  apply: writing to an address that *looks* like the right instance but is
  actually thread-stack residue or a metadata structure will overwrite
  unrelated memory. Validate the instance with a prior `walkInstance` /
  `whatIsAt` round-trip before writing if correctness matters.
- For value-type fields (`int`, `float`, `Vector3.x`), the offset is stable
  between reads and writes. For reference-type fields (deferred), the
  pointer at `instance + offset` may shift between the read and the
  user's Apply click — chain reads + writes inside one request when
  correctness matters.
- Boolean writes emit exactly one byte (`0x00` or `0x01`). The CLR
  semantically treats any non-zero byte as `true`, so a write of `1` and a
  prior value of `2` will both read back as `true` after the write.
- Float writes go through `double → float` narrowing; values outside
  `[FloatMin, FloatMax]` clamp to ±Infinity rather than failing.

### `listFieldValuesAcrossInstances` *(Both)*

Phase 21a — **row-wise inverse of `walkInstance`**. Where `walkInstance` is
"one instance, all fields", this is "all instances, one field". Heap-scans
for every live instance of the class (same scan as `findInstances`), then
decodes the field at `instance + fieldOffset` for each match.

Useful when chasing per-entity state across a class — e.g. "what `chrNo` does
every live `PARTY_WORK` instance have right now?", "which `Inventory`
instance has its `gold` set to 9999?".

| Arg | Type | Notes |
| --- | --- | --- |
| `assembly`, `namespace`, `name` | class spec | required |
| `fieldOffset` | int | required; **cumulative** byte offset from instance base (the UI walks the Inspector node's parent chain and sums offsets across value-struct ancestors) |
| `fieldType` | string | optional managed CLR type, e.g. `"System.Int32"`; selects the decoder. Unknown / unsupplied → raw 8-byte qword `ptr`. |
| `limit` | uint | optional, default 256, capped at 4096 |

```jsonc
// IL2CPP result:
{
  "class_ptr":   "0x0000000123456789",
  "count":       2,
  "limit":       256,
  "fieldOffset": 32,
  "fieldType":   "System.Int32",
  "rows": [
    { "instance": "0x...", "fieldAddress": "0x...", "value": 5 },
    { "instance": "0x...", "fieldAddress": "0x...", "value": 42 }
  ]
}
// Mono result is identical except an additional "vtable" field is emitted
// at the top level (same Mono-only quirk as findInstances).
```

Per-row decoding uses the same per-type rules as `walkInstance` —
primitives → `value`, `System.String` → `ptr` + `string` + `string_length`
(or `string_error`), everything else → raw 8-byte qword `ptr`. Unreadable
field memory for an instance lands on `row.error = "unreadable"` so the
caller can render a placeholder for that row without losing the other
matches.

**Caveats**:
- Caller is responsible for the *cumulative* offset. The DLL doesn't walk
  metadata to recompute it — it trusts the supplied offset. The UI's
  `InspectorFieldOffsetResolver` does the walk client-side; it bails out
  when the chain crosses any non-value-struct ancestor (pointer field,
  collection element) because those would need a per-row dereference /
  per-row index resolution at lookup time.
- The same heap-scan false positives as `findInstances` apply — thread
  stacks and metadata structures can match the class pointer pattern. Rows
  whose `fieldAddress` lands on unreadable memory at least flag themselves
  via `error: "unreadable"`, but a false-positive instance whose
  `instance + fieldOffset` happens to be readable will return a garbage
  value. See `findInstances` for the validation strategy.

### `searchSymbols` *(Both)*

Phase 25 — **cross-class field + method finder**. Walks every class in
the named assembly, iterates each class's fields + methods via the same
`EnumerateClasses` × `ReadClassInfo` path that drives `getClassInfo`,
and returns rows whose name contains the supplied ASCII case-insensitive
substring. Replaces the historical "click each class in turn" loop the
user reported when hunting a property like `MaxHP` across an assembly
with several-hundred classes.

| Arg | Type | Notes |
| --- | --- | --- |
| `assembly` | string | required unless `assemblies` is given; same name string `getClasses` accepts (e.g. `"Assembly-CSharp"`, `"UnityEngine.CoreModule"`). |
| `assemblies` | string[] | optional; searches several, in this order. A name listed twice counts once. |
| `pattern`  | string | required; non-empty ASCII case-insensitive substring (`'A'`-`'Z'` fold to `'a'`-`'z'`; non-ASCII bytes compare as-is). |
| `kinds`    | string[] | optional; subset of `["field", "method"]`. Default = both. At least one must be present; passing `[]` errors. |
| `limit`    | int    | optional; cap on returned rows. Default 200, hard cap 5000. |

```jsonc
// → {
//   "matches": [
//     {
//       "namespace": "Game",
//       "class":     "Player",
//       "name":      "MaxHP",
//       "kind":      "field",
//       "type":      "System.Int32",   // declared type (field kind only)
//       "offset":    64,               // bytes from instance base
//       "static":    false
//     },
//     {
//       "namespace": "",
//       "class":     "PlayerStats",
//       "name":      "get_MaxHP",
//       "kind":      "method",
//       "token":     100663552,        // metadata token (Mono + IL2CPP)
//       "static":    false,
//       "address":   "0x00007FF876123450"  // IL2CPP only — Mono omits this
//     }
//   ],
//   "scanned_classes": 153,            // distinct classes walked
//   "truncated":       false           // true when capped by `limit`
// }
```

**Backend differences (small)**:

- **IL2CPP method rows carry `address`** (the AOT `methodPointer`).
- **Mono method rows omit `address`** — calling `mono_compile_method`
  per method during a bulk scan would JIT every overload of every
  matching class, which is far too heavy. The user drills into a
  single overload via the Methods picker's "Find overloads" entry
  point, which JITs only that one method.
- **`kind` is always one of `"field"` / `"method"`** — properties
  in C# are surfaced via their `get_*` / `set_*` accessor methods
  (Mono / IL2CPP runtime convention); a `MaxHP` property hits as
  three rows: field `MaxHP` (if there's a backing field), method
  `get_MaxHP`, method `set_MaxHP`.

**Caveats**:

- The pattern is **substring**, not prefix or regex. Searching for
  `"set"` will match every setter in the assembly; narrow with
  prefix (`"set_MaxHP"`) or use the kind filter when the result set
  bloats.
- `truncated: true` means at least one matching row was *not* emitted
  — the user should narrow the pattern or raise the `limit`. The
  truncated set is order-of-iteration (whichever class the scan
  reached first), not "best matches first".
- `ReadClassInfo` walks declared members only — inherited fields /
  methods from parent classes don't surface here. Use `getClassInfo`
  with `include_inherited` for that path.
- The `format` of `address` matches `findMethodInstances` —
  `0x` prefix + uppercase hex, never zero-padded — so the UI can
  hand it to `CreateAAScript` / `whatIsAt` verbatim.

### `findFieldReferences` *(Both — backend-symmetric wire shape)*

Phase 28 — **inverse of [`searchSymbols`](#searchsymbols-both)**. Given a
single Unity field, returns every method that reads or writes it.

* **Mono** walks the IL bytecode of every method declared in the target
  assembly via `mono_method_get_header` + `mono_method_header_get_code`,
  matching `ldfld`(0x7B) / `ldflda`(0x7C) / `stfld`(0x7D) / `ldsfld`(0x7E)
  / `ldsflda`(0x7F) / `stsfld`(0x80) operand tokens against the target
  field's `mono_class_get_field_token`. Exact, no false positives.
  MemberRef (`0x0A`) operands — fields of generic types, in any instantiation —
  are decided from the metadata rows (field name + declaring type), so nothing is
  loaded. Operands that could not be decided are counted in `note`.
* **IL2CPP static** fields: resolve the field's static-storage absolute
  address via `il2cpp_class_get_static_data(klass) + field.offset`, scan
  `GameAssembly.dll`'s `.text` for `mov reg, [rip+disp32]` /
  `lea reg, [rip+disp32]` / `mov [rip+disp32], reg` instructions whose
  absolute target matches (`confidence: "exact"`). Most static fields live on the
  runtime heap, where no instruction can name them directly; for those the scan
  follows the class instead: a load of the class from its slot in the module, then
  of its `static_fields`, then any instruction that accesses `field.offset`
  (`confidence: "chain-exact"`). From metadata v27 on, a slot holds a token that
  names its class until the first method using it runs, so code that has not run
  yet is found too. Before v27 such a slot is empty: only code that has already
  run is found. When no row is found, `note` says which of these applies; it is
  absent when the `kind` filter alone removed the rows. The reply is an `error`
  when the class is an open generic (`List<T>` itself, not `List<int>`) and has no
  static storage, or when the scan could not run because the place of `static_fields`
  in the class structure is not known yet, as right after start-up. Each hit is
  attributed to its enclosing method: the `.pdata` entry covering the hit,
  followed through chained entries (shrink-wrapped or cold code) to the function's
  primary entry, must be a method of the scanned assembly. The compiler inlines
  short methods, so a method that only calls a getter can be listed itself.
* **IL2CPP instance** fields: decode the **declaring class's own
  methods** for `[gpReg + fieldOffset]` accesses (base ≠ `rip`/`rsp`/`rbp`,
  no index, `disp == field.offset`), classified read/write by the memory
  operand's action (`lea` → read). `confidence: "heuristic"` — the
  displacement match is not taint-checked against `this`, and the field
  header carries **no** `staticAddress` (instance fields have no single
  storage address). Method end is the end of the method's contiguous `.pdata`
  fragments, clamped to the next method's AOT entry / start+8 KB / the section
  end, terminated at `int3` padding. The first field of a struct sits at offset 0,
  which compiled code encodes without a displacement; such a field yields no rows
  and a `note` that says so.

**Scope**: same-assembly references only — methods of other assemblies are
not scanned. IL2CPP instance scan is additionally
scoped to the **declaring class** (references from other classes / inlined
accessors are missed; prefer Mono for exactness).

| Arg | Type | Notes |
| --- | --- | --- |
| `assembly`  | string | required; declaring assembly name (e.g. `"Assembly-CSharp"`). |
| `ns`        | string | optional, `""` allowed for top-level types. |
| `class`     | string | required; class simple name. Use `"Outer/Inner"` for nested types. |
| `fieldName` | string | required; field simple name. |
| `kind`      | string | optional; `"any"` (default) / `"read"` / `"write"`. |
| `limit`     | int    | optional; cap on returned rows. Default 200, hard cap 5000. |

`truncated: true` means references may be missing: the scan stopped at `limit`,
or memory ran out. On IL2CPP the class chain scan also stops after 65,536
accesses, counted before the `kind` filter and the assembly attribution, so fewer
rows than `limit` can be truncated.

A method has one row per accessing instruction. `count++` is a `read` and a `write` on
Mono; on IL2CPP it is that when compiled to a load and a store, and a single `write`
when compiled to one instruction, which `kind: "read"` then does not list.

```jsonc
// Mono response shape (instance field PLY_WORK.HP)
// → {
//   "ok": true,
//   "field": {
//     "name":     "HP",
//     "type":     "System.Int32",
//     "offset":   16,
//     "isStatic": false,
//     "token":    67108865         // 0x04000001 — Mono-only
//   },
//   "references": [
//     {
//       "assembly":      "Assembly-CSharp",
//       "namespace":     "MainGame",
//       "class":         "PLY_WORK",
//       "method":        "TakeDamage",
//       "methodToken":   100663553,
//       "methodFlags":   134,
//       "isMethodStatic": false,
//       "isStatic":      false,       // mirrors field.isStatic for per-row convenience
//       "kind":          "read",      // "read" / "write"
//       "confidence":    "exact",     // Mono is always "exact"
//       "ilOffset":      35,          // byte offset of the matching IL op (Mono-only)
//       "address":       null         // Mono — JIT addresses don't survive restart
//     }
//   ],
//   "scanned_methods": 1284,
//   "truncated":       false
// }
```

```jsonc
// IL2CPP response shape (static field Game.Player.InstanceCount)
// → {
//   "ok": true,
//   "field": {
//     "name":          "InstanceCount",
//     "type":          "System.Int32",
//     "offset":        0,
//     "isStatic":      true,
//     "staticAddress": "0x00007FF876200000"  // IL2CPP-only — the field's storage;
//                                            // absent while the game has not
//                                            // used the class yet
//   },
//   "references": [
//     {
//       "assembly":      "Assembly-CSharp",
//       "namespace":     "Game",
//       "class":         "Player",
//       "method":        "RegisterPlayer",
//       "methodToken":   100663600,
//       "methodFlags":   22,
//       "isMethodStatic": true,
//       "isStatic":      true,
//       "kind":          "read",       // "write" when the instruction changes the
//                                      // field; taking its address is a "read"
//       "confidence":    "exact",      // or "chain-exact": reached through the class
//       "address":       "0x00007FF876123450", // enclosing method's AOT entry
//       "hitAddress":    "0x00007FF876123460"  // exact IP of the matching insn
//     }
//   ],
//   "scanned_methods": 4523,
//   "truncated":       false
// }
```

```jsonc
// IL2CPP response shape (INSTANCE field Game.Player.currentHp)
// → {
//   "ok": true,
//   "field": {
//     "name":     "currentHp",
//     "type":     "System.Int32",
//     "offset":   24,            // offset within Il2CppObject (incl. header)
//     "isStatic": false
//     // NO staticAddress — instance fields have no single storage address
//   },
//   "references": [
//     {
//       "assembly":      "Assembly-CSharp",
//       "namespace":     "Game",
//       "class":         "Player",       // declaring-class scope only
//       "method":        "TakeDamage",
//       "methodToken":   100663700,
//       "methodFlags":   134,
//       "isMethodStatic": false,
//       "isStatic":      false,
//       "kind":          "read",         // "read" / "write" (mem operand action)
//       "confidence":    "heuristic",    // displacement match, no `this` taint
//       "address":       "0x00007FF876123450", // enclosing method's AOT entry
//       "hitAddress":    "0x00007FF876123461"  // exact IP of the matching insn
//     }
//   ],
//   "scanned_methods": 87,
//   "truncated":       false
// }
```

**Backend shape diffs (small)**:

| Field on row | Mono | IL2CPP |
|---|---|---|
| `address`    | always `null` | enclosing method's AOT entry |
| `hitAddress` | absent | exact IP of the matching insn |
| `ilOffset`   | byte offset of the IL op | absent (native scan, no IL boundary) |
| `confidence` | `"exact"` | `"exact"` (static) / `"heuristic"` (instance) |

| Field on header | Mono | IL2CPP |
|---|---|---|
| `token`         | target field's metadata token | absent |
| `staticAddress` | absent | static fields only (absent for instance fields) |

**Caveats**:

- IL2CPP **instance fields** use a heuristic, declaring-class-scoped scan
  (`confidence: "heuristic"`). Known recall gaps: references from **other
  classes** to a public field are missed (scope is the declaring class);
  accessors **inlined** into other-class callers are missed (inherent vs
  Mono's pre-JIT IL walk). `this` spilled to the stack and reloaded is still
  matched (the scan keys on the displacement, not the base's provenance), so
  that path keeps recall. False positives are possible (offset collisions
  with other objects touched in the same method) — prefer the Mono backend
  when exactness matters. Static fields work on both backends.
- IL2CPP **opcode coverage** is `0x8B` (MOV load) / `0x8D` (LEA) / `0x89`
  (MOV store) at both 6-byte (no REX) and 7-byte (REX prefix) forms.
  `MOV r/m, imm32` (0xC7) and SIMD `movss` / `movsd` (0xF3/0xF2 0x0F 0x10)
  are NOT matched in v1 — most static-field reads in AOT Unity IL2CPP
  are scalar MOV / LEA so this catches the vast majority. Float static
  reads via `movss` would miss; rare enough that adding coverage is
  v2.
- Mono **generic methods** are scanned once at the open-generic level.
  Instantiated versions share the same IL body, so a token match in
  the open generic counts for every instantiation — same semantics as
  dnSpy navigation.
- Cross-assembly attribution (IL2CPP) — hits whose enclosing method
  falls outside the target image are silently dropped. Scanning every
  user assembly's method index would be O(NM); v1 scopes to one image
  per call.

### `walkArray` *(Both)*

Reads a managed `T[]` header at `address` and returns up to `limit` per-element
entries. Element addresses are slot-relative (`data_address + i * element_size`);
primitive elements decode inline using the same per-type table as
`walkInstance`.

| Arg | Type | Notes |
| --- | --- | --- |
| `address` | address | required; start of the `MonoArray` / `Il2CppArray` header |
| `elementType` | string | optional managed-type name, e.g. `"System.Int32"`, `"MainGame.CARRYITEM"`. Default: the name of the array's own element class. A primitive as wide as the elements decides how they are decoded (`"System.IntPtr"` over a `long[]`). |
| `limit` | uint | optional, default 256, capped at 4096 |
| `elementSize` | uint | optional stride, for an array whose element class cannot be read; above 1 MiB is an error |
| `elementAssembly` | string | optional element-class spec, used when the array's own header does not name its element class; the class is looked up in this assembly. A generic definition (a name with a backtick) is ignored: it has no layout |
| `elementNamespace` | string | empty string for top-level types |
| `elementName` | string | element class simple name |

Header layout (identical between Mono-bdwgc and IL2CPP, x64):

```
+0x00 vtable*       +0x10 bounds*        (NULL for SZARRAY)
+0x08 sync          +0x18 max_length     (uintptr_t — total length)
                    +0x20 vector[0]      (first element)
```

`List<T>` handling stays client-side: the caller `readMemory`s the
`List._items` pointer at `+0x10` of the List object first, then `walkArray`s
that pointer.

```jsonc
// → {
//   "address":      "0x...",        // echoed
//   "data_address": "0x...",        // start of vector (header + 0x20)
//   "length":       42,             // total length read from header
//   "limit":        256,
//   "element_type": "MainGame.CARRYITEM",
//   "element_size": 8,              // sizeof(T) for value, 8 for ref
//   "is_pointer":   true,           // each slot is an 8-byte qword
//   "element_layout": "runtime",    // what the stride rests on, see below
//   "count":        42,             // how many were emitted (≤ length, ≤ limit)
//   "elements": [
//     { "index": 0, "address": "0x...", "ptr": "0x..." },
//     { "index": 1, "address": "0x...", "ptr": "0x..." },
//     ...
//   ],
//   // present only when the element class is known (element_layout
//   // "runtime" or "class"). A generic class shows its definition's name:
//   "element_class_namespace": "MainGame",
//   "element_class_name":      "CARRYITEM",
//   "element_is_value_type":   false
//   // present only when the elements are an enum's; they carry `value`:
//   // "element_is_enum":         true,
//   // "element_underlying_type": "System.Byte"
// }
```

`element_layout` names the source of the stride and of `is_pointer`:

| Value | Source |
| --- | --- |
| `runtime` | the element class the array object itself names |
| `class` | the class `elementAssembly` / `elementNamespace` / `elementName` lead to |
| `name` | the known size of `elementType` |
| `caller` | `elementSize` |
| `assumed` | nothing: pointer slots, which is wrong for an array of structs |

The stride is never clamped. An element with neither a decodable type nor a
pointer carries its raw bytes in `hex`, cut at 4096 bytes with
`hex_truncated: true`.

For primitive arrays the per-element shape carries `value` (or `string` /
`error` etc., same shape as `walkInstance.fields[]`). Soft errors land in the
top-level `error` (e.g. `"header unreadable"`, `"implausible length — not a
managed array?"` when the qword at `+0x18` exceeds 16 Mi).

---

## Enum decoding

### `getEnumValues` *(Both)*

The named members of an enum: a class whose parent is `System.Enum` (a class
derived from some other `Enum` is not one). The width comes from the runtime `value__` field
(`underlying_type`), and each member's constant is decoded with it.

* **IL2CPP**: finds the class's own type in `global-metadata.dat`, by its image and token,
  else by its declaring chain with the namespace of the outermost type; never by a name
  alone, and a tie is an error. Then reads each literal's `FieldDefault` blob and decodes
  it as libil2cpp does:
  * metadata v28 and later: `Int32` / `UInt32` are compressed. The unsigned form
    is ECMA-335 II.23.2 (1 / 2 / 4 bytes), plus `F0` + a little-endian uint32,
    `FE` = 0xFFFFFFFE and `FF` = 0xFFFFFFFF. `Int32` carries its sign in bit 0 of
    that value (`02` = 1, `01` = -1, `FF` = `Int32.MinValue`). This is not
    ECMA-335's compressed signed integer.
  * every other width, and every width before v28: raw little-endian.
* **Mono**: reads the literal through `mono_field_get_data`, whose blob is a
  compressed length followed by the raw little-endian value. Needs that export;
  otherwise `error` + `hint`.

| Arg | Type | Notes |
| --- | --- | --- |
| `assembly`, `namespace`, `name` | class spec | required |

```jsonc
// IL2CPP result:
{
  "assembly": "UnityEngine.CoreModule",
  "namespace": "UnityEngine", "name": "CameraType",   // a nested enum: "Outer/Inner"
  "underlying_type": "System.Int32",
  "count": 5,
  "values": [
    { "name": "Game",       "field_index": <int>, "value": 1,
      "enc_bytes": 1, "encoding": "compressed", "raw_hex": "02..." },
    { "name": "SceneView",  "field_index": <int>, "value": 2,
      "enc_bytes": 1, "encoding": "compressed", "raw_hex": "04..." },
    ...
  ]
}
// Mono entry: { "name": "...", "type": "...", "value": 1, "enc_bytes": 4,
//               "blob_prefix_bytes": 1, "raw_hex": "04..." }
```

`enc_bytes` is the encoded size of the value and `encoding` (`raw_le` /
`compressed`, IL2CPP integers) how it was read. `raw_hex` is the start of the
blob. A member whose blob cannot be decoded has `decode_error` and no `value`.

`assembly` is the one that declares the enum, which the request's need not be.

Soft errors: `class is not an enum` (with `parent`), `type not found in metadata: ...`,
`ambiguous in metadata: ...`. A `hint` beside the error means that no enum can be listed
in this game.

---

## IL2CPP metadata (raw)

These talk directly to the on-disk `global-metadata.dat` and bypass the
runtime. They're useful when the runtime view differs (e.g. literal fields
that were stripped from `il2cpp_class_get_fields` after JIT).

### `il2cppGetMetadataStrings` *(IL2CPP)*

Dump the string-literal pool.

| Arg | Type | Notes |
| --- | --- | --- |
| `offset` | uint | optional, default 0 |
| `limit` | uint | optional, default 0 = all |

```jsonc
// → { "version": 29, "count": 50000, "offset": 0, "returned": 100,
//      "strings": ["...", "...", null, ...] }
```

`null` entries mean a string failed bounds validation (extremely rare).

### `il2cppGetMetadataRegistration` *(IL2CPP)*

Diagnostic probe for the runtime `Il2CppMetadataRegistration` AOB scan used
by `il2cppGetMetadataTypeFields` for type-aware const-literal decoding. Takes
no arguments.

```jsonc
// → {
//   "found": true,
//   "address":     "0x00007FF6A8123400",   // omitted when found == false
//   "types_array": "0x00007FF6A8200000",
//   "types_count": 48120
// }
```

### `diagnoseClassReferences` *(IL2CPP)*

Diagnostic probe that scans `GameAssembly.dll` non-executable sections and
(optionally) committed RW heap regions for slots holding a class's
`Il2CppClass*` and `static_fields` pointers, returning surrounding raw bytes
for investigating lazy-initialized or compiler-generated static classes.

| Arg | Type | Notes |
| --- | --- | --- |
| `assembly` | string | required |
| `ns` | string | optional, default `""` |
| `class` | string | required |
| `heapScan` | bool | optional, default `true` |
| `heapLimit` | uint | optional, default `64` per pointer |

```jsonc
// → {
//   "ok": true, "classFqn": "...",
//   "classPtr": "0x...", "staticFieldsPtr": "0x...", "staticFieldsOffsetInClass": 184,
//   "module": { "base": "0x...", "size": 47968256, "sections": [...] },
//   "classStructDump": "...",
//   "moduleClassPtrSlots": [...], "moduleStaticFieldsSlots": [...],
//   "heapClassPtrSlots": [...], "heapStaticFieldsSlots": [...],
//   "stats": { "moduleBytesScanned": ..., "heapRegionsScanned": ..., "heapBytesScanned": ...,
//              "heapRegionsSkipped": ..., "heapCapHit": false }
// }
```

### `dumpLazyInitSlots` *(IL2CPP)*

Diagnostic probe that dumps sample IL2CPP lazy-init metadata slots
(`lea reg, [rip+SLOT]; call rel32`) with surrounding raw bytes.

| Arg | Type | Notes |
| --- | --- | --- |
| `limit` | uint | optional, default `32` |
| `bytesBefore` | uint | optional, default `16` |
| `bytesAfter` | uint | optional, default `48` |
| `onlyNonZero` | bool | optional, default `false` |

```jsonc
// → {
//   "ok": true, "totalSlots": 4120, "returned": 32,
//   "slots": [
//     { "slotAddress": "0x...", "leaIP": "0x...", "callIP": "0x...",
//       "token": { "raw": "0x...", "kind": 1, "kindName": "TypeInfo", "index": 1234 },
//       "callTarget": "0x...", "currentValue": "0x...",
//       "valueLocation": "null" | "in-module" | "heap" | "non-pointer-like",
//       "contextHex": "...", "contextSlotOffset": 16 }
//   ]
// }
```

---

## Value & group scanning *(Both)*

Unity-aware CE-style memory scanning. Raw value hits are resolved back to
owning managed instances and fields via `ReverseLookupIndex` / `whatIsAt`.
Stateful scan sessions (`beginValueScan`, `beginGroupScan`) are scoped to the
creating pipe connection (`ownerClientId`), drop automatically when that client
disconnects, and auto-expire after 60 minutes without a call that uses them. A
call on a session that is gone answers `error: "session_not_found"`; the client
must forget the id and scan again.

### `scanFieldValue`

Stateless single-shot scan for primitive or string values across the managed
heap (`classScope: false`) or across live instances of one class
(`classScope: true`). The class-scoped instance set is that of `findInstances`,
whose `skipMapped`, `excludeArena` (IL2CPP) and post-scan filter arguments it
accepts.

| Arg | Type | Notes |
| --- | --- | --- |
| `dataType` | string | required; `int8`/`int16`/`int32`/`int64`/`uint8`/`uint16`/`uint32`/`uint64`/`float`/`double`/`string` |
| `scanType` | string | `exact` (default) or `range` (for numeric types); `matchMode` (`contains` default / `exact`) and `encoding` (`utf16` default / `utf8` / `ascii`) for `string` |
| `value` | number / string | required; exact value or range lower bound (integer types also accept decimal strings for full 64-bit precision) |
| `valueTo` | number / string | required when `scanType == "range"` (inclusive upper bound) |
| `tolerance` | number | optional float/double epsilon (default `0.0001`) |
| `classScope` | bool | optional, default `false`; when `true`, requires `assembly`, `namespace`, `name` |
| `assembly`, `namespace`, `name` | class spec | required when `classScope == true` |
| `alignment` | uint | optional byte alignment (`0` = `sizeof(dataType)`, `1` = unaligned) |
| `limit` | uint | optional, default `50000` (`5000` for `string`), clamped to `50000` |
| `maxBackwardScan` | uint | optional, default `16384`, capped at `16384` |
| `parallel` | bool | optional, default `true` |

```jsonc
// → {
//   "ok": true, "mode": "global" | "class-scoped",
//   "count": 12, "scannedBytes": 268435456, "droppedNonManaged": 4102, "truncated": false,
//   "candidates": [
//     { "addr": "0x...", "instAddr": "0x...", "asm": "Assembly-CSharp",
//       "ns": "Game", "class": "Player", "field": "hp",
//       "fieldOffset": 32, "fieldKind": "leaf", "currentValue": 100 }
//   ]
// }
```

### `beginValueScan` / `refineValueScan` / `endValueScan`

Stateful CE-style First Scan / Next Scan workflow.

- **`beginValueScan`** accepts the same scan arguments as `scanFieldValue`
  plus optional `retainCap` / `rawCap` / `limit` (clamped to `50000`), stores
  surviving candidates server-side, and returns `sessionId` (decimal uint64
  string), `totalCandidates`, `count`, `truncated`, and the first page of
  `candidates`.
- **`refineValueScan`** takes `{ sessionId, scanType, value?, valueTo?, tolerance?, limit? }`
  where `scanType` is one of `exact` / `range` / `newValue` / `changed` /
  `unchanged` / `increased` / `decreased` (`limit` default `5000`, clamped to
  `50000`), prunes the session in place, and returns
  `{ ok, sessionId, scanType, dataType, count, totalCandidates, removed, truncated, candidates }`.
- **`endValueScan`** takes `{ sessionId }` and releases the session, returning
  `{ ok, sessionId, dropped }`.

### `cancelScan`

Cooperative cancellation for an in-flight value scan, group scan, heap scan,
or Rust xref/chain scan. Takes no arguments and returns
`{ ok: true, cancelled }`, where `cancelled` says whether a scan was running to
be cancelled.

A connection that is mid-scan cannot service a request, so `cancelScan` is sent
on another one (in dual-pipe mode, the UI's interactive pipe, or a short-lived
extra connection). It cancels the scans of **the calling program**: every scan
running on a connection that the same client process opened, which the server
knows from `GetNamedPipeClientProcessId`. The UI cannot cancel a CE bridge
script's scan, nor the other way round. Two connections of one process that both
scan are both cancelled.

A client that disconnects mid-scan cancels the scan of that connection and no
other, not even one that another connection of the same process runs.

### `beginGroupScan` / `refineGroupScan` / `queryGroupCandidates` / `endGroupScan`

Object-aware multi-value group scan (2–4 slots per object, matched via System
of Distinct Representatives so each slot maps to a distinct field on the same
managed instance).

- **`beginGroupScan`**: `{ slots: [{ dataType, scanType ("exact"|"range"), value, valueTo?, tolerance?, alignment? }], parallel?, retainCap?, rawCap?, limit? (default 200, max 50000), maxBackwardScan? }`
  → `{ ok, sessionId, mode: "group", count, totalCandidates, rawTruncated, truncated, candidates: [{ instAddr, asm, ns, class, slots: [...] }] }`.
  `rawTruncated` means a slot had more raw matches than `rawCap`: an instance may
  be missing, and no refine brings it back. `truncated` includes it.
  A field counts for a slot when the scan read the whole field the way it is
  stored: not the low half of an `Int32` read as an `Int16`, not an integer or a
  pointer whose bits read as a tiny float, nor a `UInt32` 4294967295 read as -1.
  Where an explicit layout overlaps members, one of them is enough.
  A slot's `dataType` is a concrete numeric type or an aggregate: `aggregateNoByte`
  (every width except the 1-byte ones) or `aggregateAll` (every width). An
  aggregate slot scans each width its `value` (and `valueTo`) fits exactly and
  skips the rest, so an integer operand must be sent as a JSON integer (or
  decimal / `0x` string) and not as a rounded double; if no width fits, the call
  fails.
- **`refineGroupScan`**: `{ sessionId, slots: [{ scanType, value?, valueTo?, tolerance? }], limit? (default 200, max 50000) }`
  → `{ ok, sessionId, count, totalCandidates, removed, truncated, candidates }`.
- **`queryGroupCandidates`**: `{ sessionId, offset? (non-negative int, default 0), limit? (default 200, max 50000) }`
  → `{ ok, sessionId, offset, count, totalCandidates, truncated, candidates }`.
- **`endGroupScan`**: `{ sessionId }` → `{ ok, sessionId, dropped }`.

---

## Address finder *(Both)*

Phases 17a + 17b — inverse of `findInstances`. Given an arbitrary process
address (typically from CE's *Find what writes / accesses*, pointer scan,
or manual probe), identify which managed instance + class + declared field
it sits inside. Algorithm: backward 8-byte stride scan from the queried
address looking for an object header whose first qword is a valid runtime
class pointer (IL2CPP) or vtable pointer (Mono); then walk the parent
chain and match the queried byte offset against each declared field's
`[offset, offset+size)` range.

### `whatIsAt`

Strategy A backward scan. Builds the class-pointer cache implicitly on first
call; subsequent calls reuse the cache.

| Arg | Type | Notes |
| --- | --- | --- |
| `address` | hex string / int | required — the address to look up |
| `maxBackwardScan` | uint | optional, default 4096; capped at 16384 |

Response — managed instance found:

```jsonc
// → {
//   "found": true,
//   "address":     "0x1FB9D39D8",     // queried address
//   "instance":    "0x1FB9D39D0",     // base of containing managed object
//   "class_ptr":   "0x7FF5...",       // Il2CppClass* / MonoClass*
//   "vtable_ptr":  "0x...",           // Mono only — MonoVTable* in object header
//   "assembly":    "Assembly-CSharp",
//   "namespace":   "MainGame",
//   "class":       "PLY_WORK",
//   "fieldOffset": 8,                 // bytes from instance base to queried address
//   "field": {                        // 17b — field whose [offset, offset+size) contains fieldOffset
//     "name":           "HP",
//     "type":           "System.Int32",
//     "offset":         8,
//     "size":           4,
//     "isStatic":       false,
//     "isValueType":    true,
//     "isEnum":         false,
//     "declaredIn":     "PLY_WORK",   // class name where this field is declared
//     "kind":           "leaf",       // leaf | value-struct | pointer | interior
//     "interiorOffset": 0             // present only when kind == "interior"
//     // "underlying_type": "System.Int32"   // present only when isEnum == true
//   },
//   "nearestField":      null,        // populated only when field == null (no exact range hit)
//   // "nearestFieldDelta": <int>     // present only when nearestField != null
//   "scannedRange": { "from": "0x...", "to": "0x..." },
//   "scannedSteps": <uint>            // number of 8-byte probes taken
// }
```

**Field kinds**:
- `leaf` — primitive type at the field's exact offset (`System.Int32`, `System.Single`, `System.Boolean`, …) or an `enum`.
- `value-struct` — value type at the field's exact offset (`Vector3`, `Color`, user struct, …).
- `pointer` — reference type at the field's exact offset (`System.String`, an array, a class).
- `interior` — queried offset falls inside the field's storage but not at its boundary; `interiorOffset` reports bytes from the field's start.

When no declared field's range contains the queried offset (e.g. inside compiler padding or the unmanaged tail of a class), `field` is `null` and the closest declared field below the offset is returned in `nearestField` along with `nearestFieldDelta` (queriedOffset − field.offset).

Response — no managed instance in the scanned range:

```jsonc
// → {
//   "found":   false,
//   "reason":  "no_klass_in_range",   // or class_range_cache_unavailable / no_il2cpp_domain / ...
//   "address": "0xDEADBEEF",
//   "scannedRange": { "from": "0x...", "to": "0x..." },
//   "scannedSteps": <uint>
// }
```

### `getClassRangeStats`

Diagnostic for the class-pointer cache. Exposed mostly for smoke tests; the
production caller never needs it (the cache builds on demand).

| Arg | Type | Notes |
| --- | --- | --- |
| `rebuild` | bool | optional, default false — drops + rebuilds the cache |

```jsonc
// IL2CPP → { "backend": "IL2CPP", "built": true, "class_count": 10001,
//            "min_klass": "0x7FF...", "max_klass": "0x7FF..." }
// Mono   → { "backend": "Mono",   "built": true, "class_count": 12345,
//            "vtable_count": 11234, "min_klass": "...", "max_klass": "...",
//            "min_vtable": "...", "max_vtable": "..." }
```

---

## Phase 18 — Find method instances + AOB pattern

Two paired commands. `findMethodInstances` enumerates every overload of a
method on a class with native address + decoded signature + a symbol-safe
human-readable suffix; `getMethodAobPattern` reads N bytes at any address
and returns a CE-style AOB pattern with rel8/rel32 immediates and
RIP-relative ModRM disp32 fields wildcarded.

### `findMethodInstances`

| Arg | Type | Notes |
| --- | --- | --- |
| `assembly`, `namespace`, `name` | strings | identify the class — same shape as `getClassInfo` |
| `method` | string | required — method name to enumerate overloads for |
| `signatureMatch` | string | optional — substring filter against the rendered signature (e.g. `"Vector3"` picks only the Vector3-arg overload) |

```jsonc
// → {
//   "method":  "Set",
//   "count":   2,
//   "matches": [
//     {
//       "name":               "Set",
//       "token":              <uint>,
//       "flags":              <uint>,           // MethodAttributes
//       "iflags":             <uint>,           // MethodImplAttributes
//       "isStatic":           false,
//       "isVirtual":          false,
//       "isAbstract":         false,
//       "compiled":           true,             // false for abstract / generic-without-args / a compile that raised
//       "address":            "0x7FF6A7773740", // post-JIT (Mono) / AOT (IL2CPP)
//       "paramTypes":         ["System.Single", "System.Single", "System.Single"],
//       "paramNames":         ["newX", "newY", "newZ"],   // empty when get_param_names unbound
//       "returnType":         "System.Void",
//       "declaringClass":     "Vector3",
//       "declaringNamespace": "UnityEngine",
//       "signature":          "(System.Single, System.Single, System.Single)",
//       "humanSuffix":        "3float"           // symbol-safe, used by AA-script generator
//     },
//     { "...second overload..." }
//   ]
// }
```

`humanSuffix` shape (single source of truth: `dll/src/shared/MethodSignatureFormat.h`):
- 0 args → `"noargs"`
- 1 arg → `"<Short>"` (e.g. `"Vector3"`)
- N same → `"<N><Short>"` (e.g. `"3float"`)
- N mixed → `"<S0>_<S1>_..."` (e.g. `"string_Card_Point"`)

C# keywords for primitives: `bool` / `byte` / `sbyte` / `short` / `ushort` /
`int` / `uint` / `long` / `ulong` / `float` / `double` / `char` / `string` /
`object` / `void`. Other types use the last segment after `.` or `/`,
generic backticks (`Foo`1[Bar]`) and `<…>` instantiations stripped, sanitised
to `[A-Za-z0-9_]`.

### `getMethodAobPattern`

Backend-agnostic. Walks N bytes through a minimal length disassembler, in the
host's ISA mode (64-bit, or 32-bit in an x86 Mono game), with conservative
wildcarding: rel8/rel32 immediates (CALL/JMP/Jcc/LOOPxx) and RIP-relative ModRM
disp32 → `??`. In 32-bit mode, absolute disp32 / moffs32 operands → `??` too, and
so is a 4-byte operand that may be an address (`push imm32`, `mov reg, imm32`,
`mov [mem], imm32`, ADD / SUB / CMP imm32, `[reg + disp32]`) when its value points
into readable memory at the time of the call; bit masks and other constants stay
literal. `length` usually ends inside an instruction; the bytes of its operand that
are in the pattern are wildcarded like any other (`E8 ?? ??`). Unknown opcode → fall
through with literal bytes (the AOB stays valid, just less version-stable across game
patches) and `decoderBailed: true`; a cut-off last instruction does not set it. False positives
(over-wildcarding) cause symbol ambiguity and are the failure mode we avoid.

| Arg | Type | Notes |
| --- | --- | --- |
| `address` | hex string / int | required — the method's native entry point |
| `length` | uint | optional, default 32, capped at 128 |

```jsonc
// → {
//   "address":      "0x7FF6A7773740",
//   "length":       32,
//   "pattern":      "F3 0F 11 09 F3 0F 11 51 04 ... 48 89 5C 24 ?? E8 ?? ?? ?? ??",
//   "bytes":        "F30F1109F30F11510...",          // raw hex, no wildcards
//   "moduleName":   "GameAssembly.dll",              // "" if address isn't in any loaded module
//   "moduleBase":   "0x7FF6A7260000",
//   "moduleOffset": "0x00000000005A3740",            // address - moduleBase
//   "moduleSize":   47968256,
//   "stats": {
//     "instructions": 17,                            // wholly inside the pattern
//     "wildcards":    8,
//     "relBranches":  2,                             // CALL/JMP/Jcc immediates wildcarded
//     "ripRel":       0,                             // RIP-relative disp32 fields wildcarded (64-bit)
//     "absAddr":      0                              // absolute-address operands wildcarded (32-bit)
//   },
//   "decoderBailed": false,
//   "bailedAt":      0                               // present only when decoderBailed == true
// }
```

The wire response is everything the UI needs to emit a complete
`aobscanmodule(name, MODULE, AOB)` line — module name + AOB pattern plus
the original address as a sanity-check trailing comment.

---

## Phase 19a / 19b / 19c — Lua-callable Unity methods

### `callMethod` *(IL2CPP + Mono)*

Invokes a managed method via `il2cpp_runtime_invoke` (IL2CPP backend) or
`mono_runtime_invoke` (Mono backend) with marshaled args and a typed
return value. **Static AND instance methods**, primitive / null / address
/ string args, primitive / address / UTF-8-decoded-string returns, plus
managed exception capture. Wire shape is byte-identical between the two
backends; the only differences visible to the caller are the `error`
strings when a backend-specific export is missing
(`il2cpp_runtime_invoke unbound` vs `mono_runtime_invoke unbound`,
similarly for `*_string_new`). Full spec, error-code table, marshaling
rules, GC-root caveats: [lua-invoke.md](https://github.com/bbfox0703/discrete-public/blob/main/docs/lua-invoke.md).

| Arg | Type | Notes |
| --- | --- | --- |
| `assembly`, `namespace`, `name` | strings | identify the class — same shape as `getClassInfo` |
| `method` | string | required — method name |
| `signatureMatch` | string | optional — substring filter against the rendered signature, same semantics as `findMethodInstances` |
| `instance` | hex string / int | managed object pointer for instance dispatch; null/omit for static methods (silently ignored if the resolved overload is static) |
| `args` | array of `{type, value}` | one entry per formal parameter; `type` is one of `bool`/`byte`/`sbyte`/`int16`/`uint16`/`int32`/`uint32`/`int64`/`uint64`/`float`/`double`/`char`/`string`/`address`/`null`/`value-struct` |
| `args[].value` | JSON, per `type` | see [lua-invoke.md](https://github.com/bbfox0703/discrete-public/blob/main/docs/lua-invoke.md); a `char` is a one-character string or an integer 0-65535, anything else is an error; `float` / `double` take a JSON number or one of the strings `"NaN"` / `"Infinity"` / `"-Infinity"`, and a missing or any other value answers `args[i].value not a number` |
| `args[].bytes` | hex string / byte array | **value-struct only** (Vector3/Quaternion/…): the struct's raw little-endian image, in place of `value` |
| `main_thread` | bool | optional — run on the Unity main thread (required for engine methods that touch the scene graph, e.g. `Transform.set_position`) |
| `returnStruct` | bool | optional — decode a value-type-by-value return into `returnStructBytes` (hex) + `returnStructSize`; pass `returnStructSize` as a byte-count fallback |

```jsonc
// → success
// {
//   "ok":          true,
//   "returnType":  "System.Int32",
//   "returnValue": 7,
//   "exception":   null,
//   "elapsedMs":   2,
//   "method": {
//     "address":     "0x7FF6A7773740",
//     "signature":   "(System.Int32)",
//     "humanSuffix": "int"
//   }
// }
//
// → managed exception caught
// {
//   "ok":          false,
//   "returnType":  "System.Int32",
//   "returnValue": null,
//   "exception":   "System.FormatException: Input string was not in a correct format.",
//   "elapsedMs":   3,
//   "method":      { "...": "..." }
// }
//
// → resolution failure
// { "error": "method_not_found" }     // or "ambiguous_method", "method_is_abstract",
//                                     // "open_generic_method", ...
```

Argument kinds must match the formal parameter type; anything else answers
`arg_type_mismatch`. Two that are easy to get wrong:

| Formal type | Accepted |
| --- | --- |
| `T*` (unsafe pointer) | `address` / `null`; the callee receives that pointer |
| `System.Nullable<T>` | Mono: `null`, or `address` of a boxed `T`. IL2CPP: `value-struct` with the `Nullable<T>` image |

`returnValue` encoding by `returnType`:

| `returnType` | `returnValue` shape |
| --- | --- |
| `System.Void` | `null` |
| `System.Boolean` | `true` / `false` |
| unsigned ints / `Char` | unsigned int |
| signed ints | signed int |
| Enum types | underlying signed/unsigned int |
| `System.Single` / `Double` | float |
| `System.IntPtr` / `UIntPtr` / any reference type | hex string `"0x..."` |
| `System.String` | UTF-8 string (decoded from the managed UTF-16 buffer) |
| Value type by value (Vector3 etc.) | `returnValue:null`; with `returnStruct:true` in the request, raw little-endian bytes in `returnStructBytes` (hex) + `returnStructSize`. Without the flag, `null` + `note`. |

Switch on `returnType`, not on the JSON type of `returnValue`.

---

### `il2cppGetMetadataTypeFields` *(IL2CPP)*

Per-type field listing including const literals (which don't appear in the
runtime field iterator). Each field reports its raw `FieldDefault` data when
present, decoded by its type tag when the runtime type table was found (the
integer encodings are those of [`getEnumValues`](#getenumvalues-both)).

| Arg | Type | Notes |
| --- | --- | --- |
| `namespace`, `name` | strings | `name` required; a nested type is `Outer/Inner` with the namespace of the outermost type |
| `assembly` | string | optional image name, with or without `.dll`. Without it a name that more than one image declares is an error |

```jsonc
// → {
//   "namespace": "Some.Ns", "name": "Type", "type_index": <int>,
//   "flags": <uint>, "token": <uint>,
//   "field_start": <int>, "field_count": <int>,
//   "fields": [
//     { "name": "...", "index": <int>, "type_index": <int>, "token": <uint>,
//       "default": {                        // only if FieldDefault exists
//         "type_index": <int>, "data_index": <int>,
//         "raw_hex_first16": "...", "raw_size": <int>,
//         "type_tag": 8, "value": 1,        // with "enc_bytes" / "encoding"
//         "decoded_string": "...",          // tag is string, or unknown and the bytes look like one
//         "value_kind": "normal" | "infinity" | "-infinity" | "nan"
//                                            // R4/R8 only — see note below
//       }
//     },
//     ...
//   ]
// }
```

**R4 / R8 special-value handling**: JSON disallows `Infinity` / `-Infinity`
/ `NaN` as numeric literals; nlohmann/json silently coerces those floats
to `null`. To preserve the semantic, R4 and R8 default values now also
emit a `value_kind` field — `"normal"` for finite values, `"infinity"` /
`"-infinity"` / `"nan"` for the IEEE-754 special cases (with `value`
set to JSON `null` in those three cases). Older clients that ignore
`value_kind` continue to see `value: null` for non-finite floats, same
as before this fix. Added 2026-05-08 closing the cosmetic backlog item
surfaced by the v31 cross-version sweep.

---

### `dumpIl2cppSymbols` *(IL2CPP)*

Bulk dump of every IL2CPP class and/or AOT method native entry across the
supplied assemblies. Drives the UI's "Export Symbols → x64dbg / Ghidra /
IDA" actions — see [export-formats.md](https://github.com/bbfox0703/discrete-public/blob/main/docs/export-formats.md) for the
debugger-side format details.

Mono is unsupported here on purpose: Mono managed methods live in dynamic
JIT pages with no stable module-relative offset, so a session snapshot
can't be reloaded into a debugger after a game restart.

| Arg | Type | Notes |
| --- | --- | --- |
| `assemblies`         | string[] | required; same name shape as `getClasses` (e.g. `"Assembly-CSharp"`). Missing assemblies are reported in `missing_assemblies` rather than failing the whole call. A name listed twice counts once. |
| `kinds`              | string[] | optional; subset of `["class", "method"]`. Default = both. |
| `computeHumanSuffix` | bool    | optional, default `true`. When `true`, every method row carries a `humanSuffix` field built from its formal-parameter types — same shape as `findMethodInstances`. Skip only if you don't care about overload collisions and want to shave the per-method param-walk cost on very large dumps. |
| `limit`              | int     | optional; `0` (default) = unlimited up to a 1,000,000-row safety cap. When the cap fires `truncated` is `true`. |

```jsonc
// → {
//   "moduleName":      "GameAssembly.dll",
//   "moduleBase":      "0x00007FF6A7260000",      // absolute, "0x..." hex
//   "moduleSize":      47968256,
//   "rows": [
//     { "kind": "class",  "assembly": "Assembly-CSharp",
//       "namespace": "Game", "class": "Player",
//       "address": "0x00007FF6A7990400" },
//     { "kind": "method", "assembly": "Assembly-CSharp",
//       "namespace": "Game", "class": "Player",
//       "name":     "TakeDamage",
//       "token":    100663552,
//       "static":   false,
//       "address":  "0x00007FF6A7773740",
//       "humanSuffix": "int" },
//     ...
//   ],
//   "count":              42_817,
//   "scanned_classes":    1_503,
//   "truncated":          false,
//   "missing_assemblies": ["Foo.Bar"]              // optional, omitted when empty
// }
```

**Address spaces**:

- Class rows' `address` is the `Il2CppClass*` — a `.data` pointer inside
  `GameAssembly.dll`. Useful as a label when reverse-engineering vtable /
  RGCTX lookups.
- Method rows' `address` is the AOT `methodPointer` — a `.text` entry
  point. Same value `findMethodInstances` returns.
- Both are subtractable from `moduleBase` to produce a stable
  module-relative offset, which is what x64dbg's `.dd64` labels use.

**Suffix collisions**: when `computeHumanSuffix` is enabled, two overloads
of the same method get distinct rows (`HumanSuffix="int"` vs
`HumanSuffix="float"`) — the UI's `SymbolExporter.BuildLabel` appends the
suffix so the resulting debugger labels stay unique.

**Cost guidance**: full dump of a typical Unity 2022 IL2CPP game's
`Assembly-CSharp` + 4-5 user assemblies runs ~1-3 seconds and produces
30-100k rows. With `computeHumanSuffix=false` it's roughly 2x faster but
overloads will collide in the rendered output.

---

## Phase 29a — Snapshot capture (Both)

Three-RPC streaming protocol so the UI can capture a wide
"every-class, every-instance, every-field" managed-state dump without
holding a single 100 MB JSON response in memory: `snapshotBegin` walks the heap
and plans the classes, `snapshotChunk` hands them out a page at a time, and
`snapshotEnd` releases the session.

### `snapshotBegin`

Request keys, all optional. Without `assemblies`, every assembly the runtime
reports is captured except the system / engine ones.

| Arg | Type | Notes |
| --- | --- | --- |
| `assemblies` | string array | explicit scope; also admits system / engine assemblies. A name listed twice counts once |
| `includeSystemAssemblies` | bool | default `false`; keep system / engine assemblies in the default scope |
| `instanceCap` | uint | instances per class; default `100`, max `8192` |
| `arrayCap` | uint | elements per array; default `50`, max `4096` |
| `instanceDecodeBudget` | uint | decoded instances in total; default `50000`, `0` = unlimited. Low-population classes are decoded first; a class reached after the budget is listed with `truncated: "instance_budget"` and no instances |
| `memHeadroomMB` | int | how much the game's private memory may grow during the decode; default 4096, capped at 60% of the free physical memory. A class reached after it is listed with `truncated: "memory_budget"` |
| `valueStructFields` | bool | default `true`; expand inline struct fields into `fields` |
| `structMemberCap` | uint | members per expanded struct; default `32`, max `256` |
| `captureStaticValues` | bool | default `false`; IL2CPP only. Mono never reads static values here |
| `arrayElementFields` | bool | default `false`; capture the fields of reference-type array elements one level deep |
| `elementFieldCap` | uint | fields per such element; default `16`, max `64` |
| `elementCaptureBudget` | uint | such elements in total; default `20000` |
| `arrayElementTargets` | string array | limit element capture to `"FQN"` / `"FQN.field"` entries |
| `genericInstances` | bool | default `true`; rows for generic instantiations (`Pool<Bullet>`, ...) of the images in scope |
| `parallel` | bool | default `true`; `false` forces a single scan thread |

Response:

```json
{
  "ok":             true,
  "snapshotId":     "3",                 // decimal uint64 string
  "capturedAt":     "2026-05-29T12:34:56Z",
  "gameBuildId":    "7f3a2b1c89e44d10",  // FNV-1a(modulepath+size+writeTime)
  "gameSessionId":  "5e8c1...",          // per-inject GUID
  "totalClasses":   3647,
  "totalInstances": 119370,
  "plan":           [ { "assembly": "...", "classes": 152 }, ... ],
  "scanStats":      { ... },
  "decodeStats":    { ... },              // Mono only here, see snapshotChunk
  "truncatedByMemory": false,            // Mono only here, see snapshotChunk
  "truncatedByCount":  false,
  "instanceCap":    100,                  // the caps in effect
  "arrayCap":       50,
  "excludedSystemAssemblies": 14,
  "includeSystemAssemblies":  false,
  "genericInstances":        true,
  "genericClasses":          37,         // rows added for generic instantiations
  "genericClassesSkipped":   0,          // no spellable / unique name
  "genericClassesTruncated": false,      // some instantiations may be missing
  "scanIncomplete":          false,      // the heap walk ran out of memory somewhere
  "gamePointerSize": 4,                  // x86 game → UI auto-clamps caps
  "gameWorkingSet":  1932735283,
  "gamePrivateUsage":2068054016
}
```

On x86 targets whose `PrivateUsage` reaches **75% of the process virtual
address space** (`GlobalMemoryStatusEx().ullTotalVirtual`, i.e. 1.5 GB for
2 GB non-LAA games and 3.0 GB for 4 GB WOW64 LAA games), the server **refuses**
the snapshot with `{ "ok": false, "error": "Game process at X.X GB ..." }` to
prevent an OOM crash. Hard caps are `instanceCap <= 8192`, `arrayCap <= 4096`,
`elementFieldCap <= 64`, `structMemberCap <= 256`. Snapshot sessions are scoped
to the creating pipe connection (`ownerClientId`), drop on that client's
disconnect, and auto-expire after 5 minutes of inactivity.

**Generic instantiations.** A closed generic class (`Pool<Bullet>`) has no TypeDef,
so it gets a row of its own, marked `"genericInstance": true`, when an object of it
is found and its image is one of the requested assemblies. `List<T>` and
`Dictionary<K,V>` live in mscorlib, so they need `includeSystemAssemblies` (or an
explicit scope naming it). The row's `name` is the TypeDef spelling plus the type
arguments, `Outer/Pool`1<Game.Bullet>`: stable across captures, unique per
assembly, and accepted as `name` by `walkInstance` together with the instance
`address`. Arrays get no rows; their elements belong to the field that holds them.

Limits: 2048 such classes per capture (512 on x86), besides `instanceCap` and the
decode budgets that apply to every row. IL2CPP finds them with one extra heap pass.
A narrow explicit scope on Mono uses the per-class pointer scan, which cannot find
them, and reports `genericClassesTruncated: true`.

### `snapshotChunk`

```json
{
  "snapshotId": "3",
  "cursor":     0,    // client-tracked; resumes from server's nextCursor
  "limit":      32    // max class entries this chunk (capped at 200)
}
```

Response is the next page of classes. IL2CPP decodes it during this call and
keeps nothing, so the game-side peak is about one chunk; a class whose instances
moved since `snapshotBegin` drops them and counts them in
`decodeStats.staleInstances`. Mono decoded everything in `snapshotBegin` and only
slices.

```json
{
  "ok":         true,
  "snapshotId": "3",
  "cursor":     0,
  "nextCursor": 32,
  "done":       false,
  "classes":    [ {
    "assembly": "Assembly-CSharp", "namespace": "Game", "name": "Player",
    "parent":   { "namespace": "UnityEngine", "name": "MonoBehaviour" },
    "statics":  [ { "name": "s_now", "type": "System.Int32", "offset": -1, "error": "thread_static" } ],
    "schema":   [ { "name": "hp", "type": "System.Int32", "offset": 32, "from": "Player" } ],
    "instances": [ { "address": "0x...", "v": [ { "value": 100 } ] } ]
  } ]
}
```

The UI loops until `done=true`. Field names, types and offsets are sent once per
class in `schema`; each instance carries only the values, in the same order, in
`v`. A value may be a scalar (`value`), `ptr`, `string`, inline struct `fields`,
`arrayElements` or `arrayError`. `offset` is -1 for a static with no offset (a
`[ThreadStatic]` field). A class that the budget cut has `truncated` and neither
`schema` nor `instances`; one that could not be read has `error`.

On IL2CPP the last chunk (`done=true`) also carries what is only known once the
decode has run: `decodeStats`, `truncatedByMemory`, `truncatedByCount`,
`gameWorkingSet`, `gamePrivateUsage` and `gamePointerSize`. They replace the
`snapshotBegin` values.

### `snapshotEnd`

```json
{ "snapshotId": "3" }
```

Releases the server-side session (the plan, and on Mono the decoded payloads).
UI calls this in a `finally` so the slot is freed even if the chunk loop errored.

### Lifecycle

| Step | Server state |
|---|---|
| `snapshotBegin` | Heap walk → per-class plan, kept in the session. Mono also decodes every class here, under one thread attach. |
| `snapshotChunk` (loop) | IL2CPP: decode the next plan rows and answer them. Mono: slice the decoded payloads, with no runtime call. |
| `snapshotEnd` | Drop the session. |

The DLL allows multiple concurrent snapshot sessions (per
`snapshotId`) so a future workflow can run two captures in parallel.

---

## Quick tour by use case

| Goal | Path |
| --- | --- |
| Verify the DLL is up | `ping` → `handshake` |
| Discover classes | `getAssemblies` → `getClasses` → `getClassInfo` |
| Get a static field's runtime address | `getStaticFieldData` |
| Find live instances of a class | `findInstances` |
| Inspect one instance | `walkInstance` (use an address from `findInstances`) |
| Dereference a pointer chain | `resolvePointer` |
| Read / write raw bytes | `readMemory` / `writeMemory` |
| Stash an address for later | `registerSymbol` / `lookupSymbol` |
| List enum members | `getEnumValues` |
| Read `const` literals stripped by IL2CPP | `il2cppGetMetadataTypeFields` |
| Identify the instance + class at an address (CE *what writes here*) | `whatIsAt` |
| Enumerate every overload of a method with native addresses | `findMethodInstances` |
| Generate a CE AOB pattern from a method's native address | `getMethodAobPattern` |
| Invoke a managed method with marshaled args (IL2CPP + Mono, static + instance) | `callMethod` |
| Dump every class + method as debugger labels (IL2CPP) | `dumpIl2cppSymbols` |
| Dump full class metadata across assemblies in one RPC | `dumpClassInfo` / `getMetadataStats` |
| CE-style Unity-aware value or multi-slot group scan | `beginValueScan` → `refineValueScan` → `endValueScan` (`beginGroupScan` / `cancelScan`) |
| Capture managed-state snapshot of the game (Phase 29a) | `snapshotBegin` → `snapshotChunk` loop → `snapshotEnd` |
| Keep game ticking while unfocused / check main-thread hook | `setKeepForeground` / `getKeepForeground` / `getDispatcherStats` |

---

## Versioning

* `handshake.protocol` is the integer protocol version. It bumps when the
  envelope shape, framing, or any reply key on a stable command changes in
  a backwards-incompatible way.
* `handshake.build` is the DLL build counter (see `build_number.txt`). Use
  it to detect a stale injection.

The current protocol version is **1**.
