# Cheat Engine Bridge Integration (Phase 22)

> **Audience**: end-users producing a `.CT` to share, plus developers
> verifying Phase 22 changes against a live install. If you're new to
> Discrete, read [README.md](../README.md) first.

The Phase 22 pipeline lets DiscreteUI mutate a **currently-open** Cheat
Engine table via the AOBMaker plugin — no Ascii85 encoder, no offline
`.CT` builder, no manual `Table → Add File…` dance. End-users open a
table, click DiscreteUI buttons, save the table — done.

---

## What you need

| Component | Where | Notes |
|---|---|---|
| Cheat Engine 7.6+ | [cheatengine.org](https://www.cheatengine.org) | 7.5 also works for Phase 17/18/19; Phase 22 verified on 7.6. |
| AOBMaker CE plugin | [github.com/.../AOBMaker](https://github.com/) — `plugins/CEPlugin/` | DLL must be in CE's `autorun/` or `plugin/` folder. Confirm "AOBMaker" appears in CE's plugin list. Versions: see [What each AOBMaker version gives](#what-each-aobmaker-version-gives). |
| DiscreteUI | This repo, `dist/DiscreteUI.exe` | Single-file AOT build. |
| `Discrete-{IL2CPP,Mono}.dll` | This repo, `dist/` | Inject into the target Unity game via DiscreteUI's **Pick & inject…** button. |
| A Unity game | Your choice | Mono or IL2CPP, x64. See [test-matrix.md](test-matrix.md) for verified targets. |

The AOBMaker **CE plugin** opens a named pipe at `\\.\pipe\AOBMakerCEBridge`
on every CE launch. DiscreteUI's connection-bar shows a green
**"AOBMaker DLL plugin: connected"** chip when the pipe is reachable; grey
**"not connected"** otherwise. The chip refreshes on every bridge call (no
polling); a plugin that is busy with another client counts as connected.

> **Two separate AOBMaker integrations.** This chip is the **CE plugin**
> (`\\.\pipe\AOBMakerCEBridge`) — it pushes AA scripts / records into CE. A
> *second*, independent integration talks to the AOBMaker **standalone app**
> (`\\.\pipe\AOBMaker` → `GenerateAob`) for **unique** AOBs; it has its own
> **"AOBMaker App: connected/disconnected"** chip + ↻ refresh button. See
> [AOBMaker app integration](#aobmaker-app-integration-unique-aob-via-generateaob)
> below. Either, both, or neither may be running.

### What each AOBMaker version gives

The CE plugin DLL and the standalone app are separate files; update both.
**Recommended: v20261227 or later for both.** v20260930 is enough for everything
except the rows below that name a later one.

| Needs | Minimum | With an older one |
|---|---|---|
| Pushing scripts and records, embedding Lua, HEX / Disasm navigation | any | — |
| Sending a `System.String` field to CE (the plugin's record tree) | CE plugin **v20260813** | DiscreteUI says nothing was created and puts the table on the clipboard as CE XML |
| The reason a record tree failed | CE plugin **v20260910** | An older plugin answers the chunk with success and the number *sent*. DiscreteUI goes by the number End reports, so it still says that the tree is missing or partial, without the reason |
| A value struct with no scalar width (3, 5, 12 … bytes) as an Array of byte | CE plugin **v20260930** (`bulk.byteLength`) | The record is the widest scalar inside the value, never wider than it |
| Knowing whether CE enabled a pushed script, and why not (`activated` + reason) | CE plugin **v20260930** | the status says the plugin does not report it; check the tick in CE |
| `GenerateAob` refusing a data address (`Not code:`) | app **v20260930** | a data address can return an AOB of other code |
| Pushed scripts in one folder | CE plugin **v20260813** | The scripts land at the root |
| The folder looked for at the root only | CE plugin **v20260930** | The first record of that name that is not a script, at any depth, becomes the parent; a failed push can leave an empty folder |
| **Send to CE** for CE XML | app **v20260930** and a CE plugin of the same build | An older app is not asked (it drops bits, options and symbolic offsets without a word): the table goes to the clipboard. An older plugin makes the app refuse the table, and it goes to the clipboard too |
| The list of what an import left out (`dropped`) | app **v20261125** | DiscreteUI lists what it knows is not carried, and says that the app did not |
| Drop-down lists (the lock of a string record, enum value names), colors and code pages in **Send to CE** | app **and** CE plugin **v20261227** (build 201, `bulk.dropDown`) | Enum lists are taken out, a string record says *view only* in its description, and the status names the part that is too old |
| The lock of a string record in an Address Lookup | CE plugin **v20261227** (`bulk.dropDown`) | The description says *view only* |
| An Address Lookup with a string or a struct in the folder for pushed scripts | CE plugin **v20261227** (`bulk.parentId`) | It lands at the root |
| `GenerateAob` warning that the code at the address changed or looks patched | app **v20261223** | The pattern is used without that check |

From **v20260910** the app answers `GenerateAob` only for a caller at its own
integrity level or higher, under the same Windows user. The same check applies
to `ImportCheatTableXml`.

**How DiscreteUI tells the age.** The plugin has a command for it from v20261227 on
(`GetCapabilities`: build number and feature names); it is asked before an import that
has lists or colors and before a record tree goes into a folder. The app has none: its
build number is the last part of the file version of the program that serves the pipe.
For older parts it goes by what replies carry:

| Seen | Means |
|---|---|
| `GetRecordValues` with a space before its `[` (asked once when the plugin appears, and on ↻; it changes nothing): `statuses` has an entry / is empty / `Unknown type` | CE plugin v20260930 or later / older / older than v20260813 |
| An Auto-activate reply without `activated`; a `CreateRecordTreeBegin` reply without `bulk.scriptVerbatim` | CE plugin older than v20260930 |
| A failed `GenerateAob` reply without `success`; silence on an unknown command (asked before an import) | app older than v20260930 |

An old part gives one line under the connection bar, once (`settings.json`
`aobmaker_hints_shown`), which never blocks anything.

### Is CE on this game?

Before a push that acts on the game (scripts, Address Lookup and Method Call
entries, CE XML) DiscreteUI asks the plugin which process CE has open
(`GetAttachedProcess`, one exchange, 1.5 s at most, through the same gate as the
push). The process id is compared with the connected game's, as its pipe and
its handshake give it.

- The same process, no game connected, or no answer (no plugin, busy, a plugin
  that does not know the command): the push goes ahead.
- No process open, or another one: nothing is sent, and a strip names both
  processes and offers **Push anyway** and **Don't push**. *Push anyway* sends
  what was held, whatever is selected by then.
- A held push belongs to the game it was made for. A disconnect, a new connection
  or another process at the other end drops it, and the strip says so; *Push
  anyway* checks once more before it sends. A game that changes while the plugin
  is being asked gets nothing.

**Inject Discrete Bridge** is not checked: its entry does nothing until it is
ticked, and it then works on what CE has open at that moment. Neither is HEX /
disassembler navigation.

### Where pushed entries land

Scripts (Method Overloads, Method Call, Address Lookup with its child records)
go into one CE folder, **Discrete (pushed)**. The ⚙ next to the plugin chip
renames it or turns it off (`push_folder`, `push_folder_off`). The plugin reuses
a group header of that name at the root of the address list, or makes one; the
default name is an unlikely one because of the older plugins' search (above).

At the root, always:

- **Load Discrete Bridge**: the entries that use the bridge need it ticked
  first, and deleting the folder must not take the loader with it.
- CE XML: the app's import has no folder.
- With a plugin older than v20261227, an Address Lookup with a string or a struct as
  bytes, which goes as a record tree. The status line says where it is.

A newer plugin puts such a tree into the folder: DiscreteUI looks the folder up
(`FindRecords`), names it as the parent (`parentId` with `parentDescription`), and sends
it as the first record of the tree when there is none. When the plugin cannot say whether
the folder is there, or the folder is gone by then, the tree goes to the root, so that no
second folder of the same name appears; the status line says that too.

### What a push reports

`AobMakerBridge` returns an `AobMakerResult`; every button shows its sentence.
Nothing is ever sent a second time automatically.

| Outcome | Status says | In CE |
|---|---|---|
| Ok, unticked (the default) | created, not enabled | the record, unticked |
| Ok, Auto-activate | enabled / *did not enable it: reason* / not reported | the record; on "did not enable" it stays, unticked |
| Unreachable, access denied, busy | that, and the remedy | nothing |
| Refused | the plugin's own text | nothing, or a partial tree with its count |
| Timed out, no reply, cancelled after sending | *it may exist — check CE before retrying* | unknown |

Deadlines: 5 s for navigation, 15 s for a create or a table file, 60 s for a
create with **Auto-activate**, because CE runs the whole script before it
answers. The wait is async, and **Cancel push** in the Method Overloads window
ends it without interrupting CE.

**Auto-activate** is off until the user ticks it, and the choice is kept in
`settings.json` (`push_auto_activate`). The plugin has one worker: a ticked
script that opens a dialog in CE blocks every client until it is closed.

Requests of one DiscreteUI never overlap: `AobMakerPipe` only exchanges through
a lease on its gate, and each exchange owns its stream. An availability check
during a push waits for it.

---

## End-user journey (the 5-click happy path)

1. **Launch Cheat Engine 7.6**. Open any table (an empty one is fine —
   `File → New Cheat Table`).
2. **Launch DiscreteUI**. The connection bar should turn green:
   `AOBMaker DLL plugin: connected`. (If it stays grey, see *Troubleshooting*.)
3. **Pick & inject** the target Unity game (existing button — Phase
   9.5). Wait for `Connected — build N`.
4. *(Optional but useful)*: browse to a class / call a method / run an
   address lookup so you have something to push to CE.
5. **Tools → "Inject Discrete Bridge into CE Table…"**. Embeds the **core**
   only — `discrete_utils.lua` + `unity_dump.lua` (inject the backend DLL + start the
   pipe) — plus the `Load Discrete Bridge` AA entry. The status banner ends
   with `Bridge ready (2 files + bootstrap AA) — enable "Load Discrete
   Bridge" in CE to activate`. Every other lua helper is embedded
   automatically by the action that needs it (see step 7) — you don't pick
   anything here.
6. **Switch to CE**, find the new **Load Discrete Bridge** entry in
   the address list, **toggle its checkbox**. It stays ticked only when the
   pipe answers for the game CE has open; otherwise CE refuses the tick and the
   Lua Engine shows why. (With `DISCRETE_DEBUG = 1` a success prints
   `[Discrete] Load Discrete Bridge: ready -- <backend> / DLL build N`.)
7. *(Now or later)* push individual features to CE:
   - **Methods grid** → right-click an overload → *"Create AA in CE"*
     (Phase 18c — AOB scan + registersymbol; works with or without
     the bridge loaded).
   - **MethodCallWindow** → fill in args → *"Send to CE Table…"*
     (Phase 22e — wraps `callUnityMethod(...)` so toggling the entry
     repeats the call).
   - **Address Lookup tab** → run a `whatIsAt` → *"Send to CE Table…"*
     (Phase 22e — registers the instance pointer as a CE symbol +
     adds a child memory record per resolved field offset).
8. **CE → File → Save** the `.CT`. Re-opening it in a fresh CE process
   recreates the same surface, provided the user re-runs Discrete's
   *Inject Discrete Bridge* (the table files survive the save; the
   bootstrap AA's `[ENABLE]` is the only thing that pulls the lua back
   in on a clean CE start).

That's the whole flow. Everything below is reference material.

---

## What lands in the CT (action-driven)

After step 5, `Table → Show table files` lists just the **core**:

```
discrete_utils.lua              ← core (unity_dump.lua loads it)
unity_dump.lua                  ← core (inject DLL + start pipe)
```

Each **Send to CE Table / Create AA** action then embeds the one lua helper
*its* generated AA self-loads, on demand — so the CT only ever carries the
lua its own entries actually use:

| Action | Embeds | The generated AA self-loads via `findTableFile` |
|---|---|---|
| MethodCall → *Send to CE Table* | `unity_invoke.lua`            | `callUnityMethod` |
| Methods → *Create AA in CE* (Mono JIT) | `unity_symbols.lua`     | `registerMethodSymbol` |
| Methods → *register (sig-match)* (DLL-free) | `mono_registersymbol_helpers.lua` | `discrete_mono_registerSymbolEx` |
| Address Lookup → *Send to CE Table* | *(none — pure asm symbol)* | — |

**Re-embedding replaces what is loaded.** CE keeps one Lua state for the whole
session, longer than any table, so a helper whose functions are already defined
may be the copy of an older table or an older DiscreteUI. A row therefore
compares the *text* of the table's file with the text that ran last
(`_G.discrete_loadedFiles[<file>]`) and runs the file again when they differ, or
when the function the file defines is no longer the one that run defined
(another script ran its own copy); an unchanged file is not run twice. The core needs no such record: every tick
of *Load Discrete Bridge* runs `unity_dump.lua`, which loads
`discrete_utils.lua` from beside itself (never through `require`, whose cache
would return an older copy) and publishes it as
`package.loaded['discrete_utils']`. The un-prefixed `mono_*` helpers are
replaced only when they came from this file; a user's own autorun functions of
the same names stay. Rows pushed by an older DiscreteUI keep their old loader
(load once per CE session) until they are pushed again.

> **`register (sig-match)` is universal across Mono AND IL2CPP.** CE's
> "Activate Mono features" dissector drives the `mono_*` Lua API on *both*
> backends, so signature-match registration resolves the live method address on
> either — it is **not** Mono-only (the `mono_` prefix is a misnomer). It is the
> recommended register path: relaunch-safe *and* game-update-safe (resolves by
> class + method + signature, never a hardcoded address or baked module offset).
> The button surfaces for any connected Unity target; the only prerequisite is
> that the user enables **Activate Mono features** in CE for the game. Do **not**
> special-case IL2CPP with `GameAssembly.dll+offset` — a baked offset breaks the
> moment the game updates.

The UI-only tools (Structure Dissect, Scene explorer, reverse address
lookup) are **not** part of the bridge — DiscreteUI drives those over the
pipe in C#; an end-user with only a `.CT` never invokes their lua, so they're
never embedded.

### Backend DLLs go *beside the .CT*, not inside it

The DLLs are **not** embedded — ship them next to the distributed `.CT`
so they can be updated independently and stay off AV radar. Place all
three (the bridge picks the right one at runtime by backend + bitness via
`discrete_utils.lua`'s `M.findDll`):

```
Discrete-Mono.dll        ← Mono, 64-bit
Discrete-IL2CPP.dll      ← IL2CPP, 64-bit (no 32-bit build exists)
Discrete-Mono-x86.dll    ← Mono, 32-bit (renamed from dist/x86/Discrete-Mono.dll
                            so it doesn't collide with the x64 name)
```

A table script cannot ask CE which file its table came from, so `M.findDll`
tries these places in order and takes the first that holds the right-bitness
DLL (`Discrete-Mono-x86.dll`, or `x86\Discrete-Mono.dll` as in `dist\`, for a
32-bit game). When none does, the error lists every place and, for one that was
not searched, why:

| # | Place | Condition |
|---|---|---|
| 0 | the global `DISCRETE_DLL_PATH` | a UTF-8 file path set by a script (Mode B does) |
| 1 | the folder of `unity_dump.lua` | it was run from a file outside CE's folder |
| 2 | the open table's folder | CE's *Open* dialog (else *Save*) names a `.CT` that carries the bridge on disk. The dialogs keep the last table of the session, so a table without the bridge, or a last-saved one that is not the open one, is not used |
| 3 | DiscreteUI's own folder | `%LOCALAPPDATA%\discrete\dll-dir.txt`, which DiscreteUI writes at startup when backend DLLs are beside it: UTF-8, no BOM, one absolute folder path, replaced atomically |
| 4 | the open table's folder, unchecked | a `.CETRAINER`, or a table file that cannot be read |
| 5 | the folder CE was started with (`TrainerOrigin`) | CE sets it for any table or trainer on its command line, so for a double-clicked `.CT` too, and keeps it when another table is opened. Used when the open table is a trainer, or when the dialogs name no table (an attach overwrites them) and a `.CT` there carries the bridge, or there is no `.CT` at all |
| 6 | `<CE>\discrete\`, then `<CE>\` | |
| 7 | `%LOCALAPPDATA%\discrete\`, then the legacy `Discrete_Dumper\` | |

**Non-ASCII folders.** CE's `injectDLL` hands the path to `LoadLibraryA`, so it
needs the ANSI code-page form of a path that CE's dialogs and the breadcrumb
give as UTF-8 (`M.pathForms`, checked by converting back). A path without an
exact ANSI form is refused before injecting; move the DLL to a plain path, or
inject with DiscreteUI's *Pick & inject*, which does not go through CE.
`%LOCALAPPDATA%` itself reaches Lua in the ANSI code page. When a profile name
does not fit, the real folder is looked up through CE's UTF-8 folder list and
the breadcrumb is read through CE's streams; when that is not unique or not
possible, the report says the path cannot be represented.

**What `injectDLL` returned is not believed on its own.** Afterwards the target's
module list is asked, for a bounded time: a DLL that shows up is loaded even
though CE returned `false` (it gave up waiting), and one that does not show up
after `true` either failed to load or was mapped by hand (CE's *Always force load
modules*). A hand-mapped copy is not supported (it cannot handle exceptions) and
is never followed by a second injection into the same process.

**Packaging helper.** `tools\Package-CTDist.ps1` assembles the
distribution folder for you — it copies the three DLLs out of `dist\`,
renaming `dist\x86\Discrete-Mono.dll` → `Discrete-Mono-x86.dll`, and can
drop your `.CT` in alongside:

```powershell
# Build all three first:
.\build.ps1 -Target DLL -Backend Both -Arch Both
# Then assemble a ready-to-zip folder:
.\tools\Package-CTDist.ps1 -Destination .\release\MyTrainer -CtFile .\MyTrainer.CT
```

A missing build (e.g. you only built Mono, or skipped `-Arch Both`) is
reported and skipped, not fatal — so a Mono-only or IL2CPP-only
distribution is one command too.

…and the address list gains one Auto-Assembler entry:

```
Load Discrete Bridge       [ ]
```

Each subsequent *Send to CE Table…* click adds one more entry. Those that use
the pipe start with the bridge guard: CE refuses the tick, with a clear hint,
unless *Load Discrete Bridge* was verified **for the process CE has open now**.

### What a tick of *Load Discrete Bridge* proves

`unity_dump.lua` returns its outcome (`ok`, `reason`, `pid`, `backend`, `build`,
`started`) and the entry raises an error, so CE does not tick it, when there is
no process, no Unity backend, no DLL, a failed injection, a pipe server that did
not start, a pipe name another process holds, or a handshake that does not come
from this process.

The bridge and its rows talk to the pipe of the process CE has open,
`DiscreteBfx_<pid>`, so several games with Discrete loaded do not get in each other's
way. An older DLL in the game (a proxy that was never refreshed) serves only the
legacy name `DiscreteBfx`, which belongs to one game at a time: then every request is
preceded by a handshake on the same connection, and nothing is sent when that answer
comes from another process. The *pipe name conflict* message is about that case
only.

That handshake is paid on **every** request to an older DLL (a bulk registration makes
twice as many round trips), and the proof is not kept. The next request is another
connection, the legacy name may lead to another game by then, and CE's Lua has no way
to tell whether the server behind it is still the one that was proven: the same pid
opened in CE does not mean the same process answers. Keeping the connection open would
keep the proof, at the price of one of the DLL's few slots for as long as CE runs.
Updating the DLL removes the cost. A first handshake may be slow, so one that is not
answered within 5 s is tried once more before the request fails.

The handshake's `pid` settles whose answer it is; another backend or build is then
only mentioned in a debug run. A DLL that sends no `pid` is compared by backend,
build, pointer size and executable name. When both runtimes are loaded (a mod
loader may host Mono inside an IL2CPP game), IL2CPP is the backend, as in the DLL.

`_G.discrete_bridgeLoaded` then holds that **process id**. CE unticks every entry
*without running `[DISABLE]`* when it opens another process, so the flag of a
game that is gone must not count; every tick runs the whole start again (a mapped
DLL is not injected twice). `true`, set by an entry from an older DiscreteUI, is
still accepted by the rows.

### Teardown lifecycle (dormant only — no FreeLibrary)

**Disable `Load Discrete Bridge` → undoes what *this entry* started.** An entry
owns the pipe of a process in which it injected the DLL, or revived one that
`discreteShutdown()` had parked in this CE session. Ownership is kept per process
and per memory record (`_G.discrete_bridgeOwners[pid]`), so a second bridge entry,
an entry of another table, and a switch to another game and back change nothing
about it. Only the owner's `[DISABLE]`, with that process open, calls
`discreteShutdown()`. Everything else is left alone: a DLL that DiscreteUI or a
proxy brought along, also while it is still starting or waiting for its pipe name,
one parked in an earlier CE session, and the pipe of another entry (whose rows
also stay usable). To stop any of them, run `discreteShutdown()` in CE's Lua
Engine: it stops the pipe whoever started it.

`discreteShutdown()` invokes the DLL's `Discrete_Shutdown` export:
the pipe server thread is stopped + joined and the `runtime_invoke` MinHook
detour is removed. The DLL stays **mapped** — re-enabling is cheap, since
`unity_dump.lua`'s `main()` sees the module already mapped, skips
re-injection, and just restarts the pipe (no refcount growth across
toggles).

There is intentionally **no full-unload (FreeLibrary) entry.** Unmapping a
DLL that hooks the per-frame `runtime_invoke` can't be made crash-safe: for
an IL2CPP game the main thread is almost always inside the detour at the
moment of unmap, so `FreeLibrary` reliably CTDs the game. Dormant teardown
(hook removed, pipe stopped, ~1 MB of address space left mapped) is the
only teardown we expose — and it's sufficient for distribution: re-enable
to resume, or just close the game to fully reclaim everything.

---

## Navigation (nothing lands in the CT)

Two of the bridge's seven commands only *move CE's view*: they create no
memory record and leave the table untouched. Of the rest, four mutate the
open table and `CheckAvailability` just probes the pipe. Six UI actions
send these two.

| Wire command | Moves | UI actions that send it |
|---|---|---|
| `NavigateHexView` | Memory View, hex pane | Inspector row → **HEX** (the field's own address) · **HEX (ptr)** (what the pointer points at) |
| `NavigateDisassembler` | Memory View, disassembler pane | Browser Methods grid → *Go to method in CE* · Method Overloads window, per overload row · Field References → *Go to method head* · *Go to access address* |

The two Field-References entries are separate commands over one helper
(`GoToMethodHead` / `GoToAccessAddress` → `NavigateInCeAsync`): the first
jumps to the method's entry point, the second to the exact instruction that
touched the field.

Request shape is the smallest of the whole protocol — `type` plus a bare
hex address, no other fields:

```json
{"type": "NavigateDisassembler", "address": "7FF6A21C340"}
```

The address goes out as **bare hex**: `AobMakerBridge.StripHexPrefix` trims
a leading `0x`, so callers may pass either form. An empty address is
`NotSent` without touching the pipe. The reply deadline is 5 s.

Two failure modes are distinct and the UI reports them differently:

- **No address to go to.** Caught before the pipe. A Mono method that was
  never JIT-compiled, an abstract method, or a generic definition has no
  native entry — the caller says so ("no compiled body to jump to") and
  never sends a request. For Mono this is expected on first sight of a
  method; JIT it and the address appears.
- **The exchange did not succeed.** The caller shows the outcome's own
  sentence (not running, busy, access denied, refused with the plugin's text,
  timed out). `IsAvailable` is a *cached* result of the last exchange and is
  never used to skip one.

---

## Generated entry shapes

### Methods grid → "Create AA in CE" (Phase 18c)

```
[ENABLE]
{$lua}
if syntaxcheck then return end
-- WARNING: this AOB is the method prologue and is NOT guaranteed unique … (DLL pattern)
--   ─or─  -- NOTE: AOB generated by the AOBMaker app and verified unique … (app route)
{$asm}
// MainGame.PLY_WORK.AddGrowHpMax(System.Int32) → 0x7FF876123450
aobscanmodule(PLY_WORK_AddGrowHpMax_int32, GameAssembly.dll, 48 8B …)
registersymbol(PLY_WORK_AddGrowHpMax_int32)

{$lua}
…one-shot timer: report the symbol once the assembler pass registered it…

[DISABLE]
{$lua}
…remove the symbol, unless another ticked entry registers it too…
```

No bridge-loaded guard — this is pure AOB and works standalone. The first
comment line after the `syntaxcheck` guard is an AOB-quality banner: a loud
"NOT unique — verify/adjust" warning for the DLL method-prologue pattern, or a
short "verified unique" note when the AOBMaker app produced the AOB (see
[AOBMaker app integration](#aobmaker-app-integration-unique-aob-via-generateaob)).
When a unique AOB starts *before* the method entry (Mode D extended it
backwards), the script scans into an `<sym>_aob` anchor and registers the real
method-entry symbol at `anchor + injectionOffset` in a `{$lua}` block.

### Entries that share a symbol

The symbol name comes from class, method and overload, so the same method pushed
twice (by AOB, by mono register, from the clipboard) gives entries with one symbol.
CE keeps one list of symbols: what any of them removes is gone for all. So a
generated `[DISABLE]`, and an `[ENABLE]` that undoes a failed registration, first
asks **CE's address list** who else is ticked and registers the symbol, and leaves
it alone if somebody does. The last one unticked removes it.

There is no counter. CE unticks entries without running `[DISABLE]` when it opens
another process, and drops them when another table is opened or an entry is deleted;
a count kept in Lua would survive all of that. The ticks in the address list are what
is true. An entry counts when its script calls anything named `…register…symbol…`
with the symbol as the first argument (the assembler's `registersymbol(a b)`
included), so an entry saved by an older DiscreteUI, or written by hand, counts too.
What an older entry does on its own untick cannot be helped: it removes the symbol.

This is why AOB entries, which register through the assembler, remove through Lua:
`unregisterSymbol` takes out a symbol whoever registered it.

### MethodCallWindow → "Send to CE Table…" (Phase 22e)

```
[ENABLE]
{$lua}
if syntaxcheck then return end
if _G.discrete_bridgeLoaded ~= true and _G.discrete_bridgeLoaded ~= getOpenedProcessID() then
  _G.DISCRETE_HAD_ERROR = true
  error('[Discrete] Enable "Load Discrete Bridge" first')
end
…load unity_invoke.lua from the table, unless this version of it ran already…

local args = {
  argInt32(7),
}
local r = callUnityMethod(
  'Assembly-CSharp', 'MainGame', 'PLY_WORK', 'AddGrowHpMax',
  args,
  { signatureMatch = '(System.Int32)', instance = '0x000002201761E3D0', mainThread = true })
prettyPrint(r)
…schedule the untick…

[DISABLE]
{$lua}
-- callMethod has no teardown — tick the entry again to repeat the call
```

Each option is there only when it is set; `mainThread = true` is the dialog's
"Run on Unity main thread" box, and without it the call runs on the DLL's pipe thread.

The entry is **momentary**: about 50 ms after the call it unticks itself, so every
tick (or hotkey press) is a call. It has to wait, because CE sets `Active` only after
the script has run: an untick from inside `[ENABLE]` changes nothing
(`TMemoryRecord.setActive`). The timer looks the entry up again and unticks it only
when it is the same object with the same script, so an entry deleted meanwhile, or
one that took its place in another table, is left alone. The untick runs nothing that
prints or closes the Lua Engine. A call that raises (no bridge, no pipe) refuses the
tick; one the game refused prints why and unticks as well.

### Address Lookup → "Send to CE Table…" (Phase 22e)

Parent AA script (no bridge needed):
```
[ENABLE]
{$asm}
alloc(DiscreteAt_PLY_WORK_000002201761E3D0_5C0A91F3, 8)
registersymbol(DiscreteAt_PLY_WORK_000002201761E3D0_5C0A91F3)
DiscreteAt_PLY_WORK_000002201761E3D0_5C0A91F3:
dq 0x000002201761E3D0

[DISABLE]
{$asm}
unregistersymbol(DiscreteAt_PLY_WORK_000002201761E3D0_5C0A91F3)
dealloc(DiscreteAt_PLY_WORK_000002201761E3D0_5C0A91F3)
```

The last eight digits are random: each entry has a symbol of its own, so unticking one
leaves the other entries on the same object working.

…with one child memory record per resolved field, e.g.:
- `HP @+0x10  (System.Int32, 4B)` — Address `DiscreteAt_PLY_WORK_…`,
  Offsets `[0x10]`, type `Dword`, signed.
- `name @+0x28  (System.String, 8B)` — Offsets `[0x14, 0x28]` (x64; `0x0C` on
  x86), type `String`, Unicode, zero-terminated, Length 64 **characters**.

`CreateAAScriptWithRecords` has no string length, and a string record without
one shows nothing, so a table with a string goes through
`CreateRecordTreeBegin` / `Chunk` / `End` (parent script + child, one chunk,
`End` sent once on every path). A plugin that answers `Unknown type` gets no
request after that; the same table goes to the clipboard as CE XML. The string
record carries a locked drop-down list, which leaves CE's value editor nothing to
write: CE writes a longer typed text past the end of the string. A plugin whose Begin
reply does not list `bulk.dropDown` gets the warning in the row's description instead.

---

### Foreign names in generated scripts

Class, method and type names go into a script through `LuaText`: `Quoted` inside
Lua literals (the value is exactly the name), `Comment` inside `--` / `//`
comments (line breaks and control characters become spaces). Both break a closing
long bracket, because AOBMaker carries the script inside one. `CeLuaVmTests`
compiles every `{$lua}` block of every generator on CE's own Lua VM with names an
obfuscator could produce.

Symbols are registered with `donotsave` (`registerSymbol(name, address, true)`):
a table saved while a row is ticked must not bring the old absolute address back.

---

## AOBMaker app integration (unique AOB via GenerateAob)

Separate from the CE-plugin bridge above, DiscreteUI can also talk to the
**AOBMaker standalone app**. When `AOBMaker.exe` is running it listens on
`\\.\pipe\AOBMaker` and exposes a `GenerateAob` command (spec:
`D:\Github\AOBMaker\docs\GenerateAob-Pipe-Command.md`) that turns a
module + address into a **unique** AOB (Mode D: it expands the pattern around
the seed instruction until it matches exactly once in the module).

**Why it matters.** The Methods-grid `Copy: aobscan` / `Push aobscan to CE`
actions otherwise use the DLL's *method-prologue* pattern, which is frequently
**non-unique** (many methods share opening bytes → the scan can land on the
wrong site). Routing through the app yields a verified-unique AOB and removes
the "adjust it yourself" caveat.

**Connection bar.** A second chip — **"AOBMaker App: connected / disconnected"**
— sits next to the DLL-plugin chip, with its own **↻** refresh button. It's
probed once at startup; click ↻ after starting `AOBMaker.exe` to re-check.

**How the routing works.**
- When the App chip is **connected**, both `Copy: aobscan` and `Push aobscan to
  CE` call `GenerateAob` per selected overload (IL2CPP / module-backed only).
  Expect a **few seconds** per overload (Mode D scans the whole module). On
  success the AA carries the unique AOB and the front banner becomes the
  *"verified unique via AOBMaker app"* note. Success means that the reply itself
  says `matchCount` 1 in the method's own module, without a `Warning:` in its message;
  a reply that names another module, another count, or neither, or that warns about its
  own pattern, counts as a failure and says which.
- When **disconnected**, it uses the DLL prologue pattern + the loud "NOT unique
  — verify/adjust" warning. Mono-JIT overloads always keep the bridge-resolve
  path (no module to AOB-scan).
- When a request **fails** (refused caller, `Not code:`, game unreadable, no
  unique pattern, a pattern the app warns about, busy, timed out), the prologue pattern is used as well, and
  both the status line and one `// WARNING: no unique AOB for …` line per
  overload above `[ENABLE]` say why. A failure of the app itself is not asked
  for again for the remaining overloads.
- **Process targeting.** The app needs to know which process to scan; DiscreteUI
  resolves the **game PID** from the connected pipe's
  *server* end (`GetNamedPipeServerProcessId` — our backend DLL lives inside the
  game) and passes it as `processId`. If unknown, the app falls back to its own
  resolution (e.g. CE's attached process).

**Experimental gating.** The `Copy: register (sig-match)` button on the Method
Overloads window is now hidden unless **experimental features** are enabled
(footer checkbox). Its `Push register to CE ★` sibling is unaffected.

### Send to CE (CE XML)

*Inspector → ⋯ Send → Send CE XML to CE*, and *Send CE field to CE* in the
Inspector and Browser field menus, hand the table that the matching *Copy*
command would copy to the app (`ImportCheatTableXml`), which builds it in CE
through its plugin. The copy commands stay.

- **Limits.** 10 MiB per request; the app's caller check; one table at a time;
  the root of the address list, unticked. While an import runs (up to minutes),
  DiscreteUI's own requests to the plugin wait, because the plugin serves one
  client at a time.
- **Drop-down lists, colors and code pages** need v20261227 for the app and the plugin.
  Both are asked before the table is sent. With both, the table goes as it is, and the
  status warns only when the reply names a list as left out. Otherwise enum drop-downs are taken
  out before sending, and a string record that loses its lock gets *view only* in its
  description: a longer text typed in CE overwrites what follows the string. The status
  says which part is too old, or that it could not tell.
- **A table over the limit** only because of its enum lists is sent again without them,
  with the locks of its string records. The status says so.
- **Never carried**: hotkeys. The status line names what was left out with its record count.
- **Nothing is rolled back.** A status that counts records already in CE, or says
  that some may be, has to be cleaned up in CE before another try.
- **Clipboard.** Only when CE certainly got nothing (app not running, busy,
  refused, too old, too large, refused table, plugin not reachable) does the
  table go to the clipboard, with its locks, and the status says so. Never both.

An Address Lookup that an old plugin cannot build still falls back to the
clipboard: an import would end in the very command that plugin lacks.

Clients: [`CeXmlSender.cs`](../ui/UnityDumpUI/ViewModels/CeXmlSender.cs),
[`CeTableImport.cs`](../ui/UnityDumpUI.Core/Services/CeTableImport.cs).

### Client

[`AobMakerAppClient.cs`](../ui/UnityDumpUI.Core/Services/AobMakerAppClient.cs)
(same transport as the CE-plugin bridge, [`AobMakerPipe.cs`](../ui/UnityDumpUI.Core/Services/AobMakerPipe.cs);
30 s response timeout for the Mode-D scan). The chip says the app is running,
not that it will serve a request: the pipe is open to every user, and the
caller check comes later.

---

## Troubleshooting

### "AOBMaker DLL plugin: not connected" stays grey

- Confirm CE is **running** with the AOBMaker plugin installed
  (`Edit → Settings → Plugins` should list it).
- DiscreteUI's startup probe runs once at launch. Once CE comes up,
  you can either:
  - Click *Tools → Inject Discrete Bridge*; the very first step is a
    fresh `CheckAvailability` that flips the chip green if the pipe
    is now reachable.
  - Or click any AOBMaker-driven button (HEX in Inspector, a Push
    button in Method Overloads); each call updates the chip. The
    chip's own **↻** does the same.

### "AOBMaker App: disconnected" stays grey

- This is the **standalone app** chip, not the CE plugin — confirm
  `AOBMaker.exe` (the GUI app) is actually running, then click the App **↻**.
- `Copy: aobscan` still works while disconnected; it just uses the DLL
  prologue pattern (with the "NOT unique" warning) instead of a unique AOB.

### `Copy: aobscan` produced the DLL pattern even though the App chip is green

- The status line and the top of the script name the reason; it is also logged
  under the `view` category. Besides a refused caller (next entry): game memory
  unreadable under usermode RPM for a strongly-protected target, or no unique
  pattern within Mode D's extend cap.
- Mono-JIT overloads always use the bridge-resolve path (no module to AOB-scan)
  regardless of the app.

### "the AOBMaker app refused this caller (Rejected: …)"

- AOBMaker runs as administrator and DiscreteUI does not, or they run under
  different Windows users. The App chip stays green in this state. Run both at
  the **same elevation** (both as administrator, or neither) under the same
  user. If CE is elevated, AOBMaker and DiscreteUI have to be as well.

### "Windows refused the connection to AOBMaker's CE plugin"

- The same mismatch between DiscreteUI and Cheat Engine. Run both at the same
  elevation, under the same Windows user.

### "AOBMaker's CE plugin is busy"

- The plugin serves one request at a time. Look for a dialog open in CE (a
  ticked script's message box holds the plugin until it is closed), or for
  another tool that is talking to it. Nothing was sent; try again afterwards.

### "It may exist in CE … check CE before retrying"

- CE did not answer before the deadline, or the push was cancelled after it was
  sent. CE may still be running the script. Look in CE's address list first: a
  second push creates a second record.

### "Created '…', but CE did not enable it: …"

- The record is in CE, unticked, and the text after the colon is CE's own
  reason. Fix the cause and tick the record; pushing again adds a second one.

### "Cheat Engine has … open, not …"

- CE is attached to another process, or to one that has ended (a restarted game
  has a new process id). Open the game in CE, then push again; or **Push anyway**.

### "Nothing was sent to CE … The table is on the clipboard instead"

- The sentence in the middle is the reason. Paste into CE's address list.

### "… record(s) are in CE already, and AOBMaker does not take them back"

- An import stopped part-way. Delete what it left before sending or pasting the
  table again, or CE has it twice.

### "Copy failed: the clipboard still holds the previous content"

- Another program (a clipboard manager, a remote-desktop session) held the
  clipboard through three attempts. Copy again before pasting.

### Inject step succeeds but `Load Discrete Bridge` enable does nothing

- Open CE's Lua console (`Ctrl+Alt+L`) before flipping the checkbox.
  Errors print there, not in DiscreteUI.
- Most common cause: no `Discrete-{Backend}.dll` in any place the bridge looks;
  the message lists them (see *Backend DLLs go beside the .CT*). Either:
  - Inject the DLL via DiscreteUI's *Pick & inject…* first (preferred —
    DiscreteUI knows where its own DLL is), then enable the bridge;
  - Or start DiscreteUI once: it records its folder for CE's scripts;
  - Or copy the DLLs from `dist/` into `<CE-install>/discrete/`.
    The proxy-deploy panel doesn't help here — that's for the
    proxy DLLs, not the dumper.

### CE does not keep the bridge ticked

The bridge did not come up for the game CE has open, and the Lua Engine says why.
`Pipe name conflict` / `the pipe answers for another process`: the DLL in this game is
an older one without a pipe of its own, and another game with Discrete loaded holds
the legacy pipe. Update the DLL (for a proxy: *Proxy Deploy… → Update all deployed*)
and restart the game, or close the other game. `the pipe does not answer` right after
the first injection: wait a few seconds and tick again (the DLL is not injected a
second time).

### "Send to CE Table" button is hidden

The button only appears when DiscreteUI has wired its session-wide
AOBMaker bridge into the spawning window. The MethodCallWindow opened
from `MainWindow`'s right-click path always wires it; the Address
Lookup button is wired by `MainWindowViewModel` at construction. If
the button is hidden in either place, file an issue with a log capture
(see below) — it likely means the wiring drifted.

### A bridge call shows `Stream size mismatch: wrote N, stream has M`

The CE plugin is an old one; update it.

- **M is 0**: a plugin older than v20260813, whose way of writing never reached the table
  file. Every file fails.
- **M is a little less than N**: the file has CRLF line ends or a leading line break, which
  plugins before v20261224 lose. DiscreteUI's own files are LF only and do not cause this.

### A game restart unticks everything

CE does that itself when it opens another process. Tick *Load Discrete Bridge*
again: the rows refuse until the bridge was verified for the new process.

---

## Manual smoke checklist

Run after any Phase 22 code change:

1. Build clean: `.\build.ps1 -Mode Publish`. Acceptance: 0/0 trim+AOT
   warnings, `xx/xx tests pass`.
2. Open CE 7.6 + a **new empty cheat table** (no surprise pre-existing
   files).
3. Launch the freshly-built `dist/DiscreteUI.exe`. Wait ~1 s. Verify
   the connection bar shows `AOBMaker DLL plugin: connected` (green).
4. *Tools → Inject Discrete Bridge into CE Table*. Status banner walks
   `(1/4) Checking AOBMaker plugin availability…` →
   `(4/4) Creating Load Discrete Bridge AA entry…` →
   `Bridge ready (2 files + bootstrap AA) …`. Total ≤ 2 s.
5. CE → `Table → Show table files`. Verify `discrete_utils.lua` + `unity_dump.lua`
   are present (the action helpers get embedded later, in steps 8–9).
6. CE address list shows `Load Discrete Bridge` entry. Enable it. It stays
   ticked and nothing is printed (`DISCRETE_DEBUG = 1` prints the build).
7. Inject the DLL via DiscreteUI's *Pick & inject…* (or skip if step 6
   already injected via the bootstrap). Browse a class.
8. Methods grid → *Find overloads…* → tick one → *Push aobscan to CE*. A new
   **unticked** record appears; enable it; CE Lua console prints `[discrete]
   <symbol> = <addr>`. Repeat with *Auto-activate* ticked: the status says CE
   enabled it.
9. Methods grid → right-click → *Call method…* → fill an arg → *Send to
   CE Table*. New entry appears; enable it; Lua console prints the
   return value and the entry unticks itself. Enable it again: it calls again.
10. Address Lookup tab → paste a known instance address (typically from
    Inspector right-click → "Find what's at this address") → run lookup
    → *Send to CE Table*. New parent + child entries appear; enable
    parent; child shows the field's live value in CE's grid. Repeat for a
    `System.String` field: the child shows the text.
11. *File → Save* the table. Close CE entirely. Re-open the saved
    `.CT`. Re-enable *Load Discrete Bridge*. Verify all entries from
    steps 8–10 still enable cleanly without re-running the inject.

---

## PowerShell wire-only smoke

For a faster iteration loop that doesn't require a Unity game (just
CE + AOBMaker), use [`tools/Test-BridgeInject.ps1`](../tools/Test-BridgeInject.ps1).
It drives the AOBMaker pipe directly with stub payloads and reports
per-step success/failure. Useful when validating an AOBMaker plugin
update or a Discrete wire-format change in isolation.

```powershell
# Probe + minimal inject (1 file + 1 AA entry):
.\tools\Test-BridgeInject.ps1

# Full pipeline replay (mirrors the production InjectDiscreteBridge command):
.\tools\Test-BridgeInject.ps1 -Full
```

After the script reports OK, switch to CE: `Table → Show table files`
should list `_discrete_smoke.lua` (or the bridge files it pushed in `-Full`
mode); the address list should gain `Discrete: smoke probe` (or `Load
Discrete Bridge` in `-Full` mode). (Note: the production bridge now embeds
core only — the helper lua is added per action — so `-Full` is a wire smoke,
not an exact replica of the current inject set.)

---

## Architecture references

- Phase 22 plan + sub-phases: [Phase 22](archive/plan-archive-phases-17-28.md#phase-22--live-ct-population-via-aobmaker--shipped-2026-05-12)
- AOBMaker plugin protocol: `D:\Github\AOBMaker\plugins\CEPlugin\src\protocol.h`
- AOBMaker app `GenerateAob` pipe spec: `D:\Github\AOBMaker\docs\GenerateAob-Pipe-Command.md`
- Discrete CE-plugin bridge client: [`AobMakerBridge.cs`](../ui/UnityDumpUI.Core/Services/AobMakerBridge.cs),
  outcomes [`AobMakerResult.cs`](../ui/UnityDumpUI.Core/Services/AobMakerResult.cs),
  transport [`AobMakerPipe.cs`](../ui/UnityDumpUI.Core/Services/AobMakerPipe.cs)
- AOBMaker's client contract: `D:\Github\AOBMaker\docs\API-CEPlugin.md`,
  `API-AOBMaker-UI.md`, `Bulk-Records-Protocol-Spec.md`
- Discrete AOBMaker-app client (GenerateAob): [`AobMakerAppClient.cs`](../ui/UnityDumpUI.Core/Services/AobMakerAppClient.cs)
- Embedded lua manifest: [`BridgeLuaResources.cs`](../ui/UnityDumpUI.Core/Services/BridgeLuaResources.cs)
- Bootstrap AA template: [`BootstrapAaScriptGenerator.cs`](../ui/UnityDumpUI.Core/Services/Export/BootstrapAaScriptGenerator.cs)
- Inject orchestrator: [`BridgeInjector.cs`](../ui/UnityDumpUI.Core/Services/BridgeInjector.cs)
- Per-feature generators:
  [`CallMethodAaScriptGenerator.cs`](../ui/UnityDumpUI.Core/Services/Export/CallMethodAaScriptGenerator.cs),
  [`AddressLookupAaScriptGenerator.cs`](../ui/UnityDumpUI.Core/Services/Export/AddressLookupAaScriptGenerator.cs)

### CE plugin SDK — background reading only

Discrete builds **no** CE plugin; it is a pipe client of AOBMaker's.
These two cover the peer's side of the fence and are reference material,
not something to implement against:

- `D:\Github\UE5CEDumper\docs\ce-plugin-api-reference.md`
  ([public mirror](https://github.com/bbfox0703/UE5CEDumper/blob/main/docs/ce-plugin-api-reference.md)) — plugin lifecycle,
  the `pluginsync` main-thread marshaling model, and CE's internal
  `TVariableType` ordinals. That last one is load-bearing here: it is where
  the "NOT SDK header order" caveat on `CeValueType` in
  [`AobMakerBridge.cs`](../ui/UnityDumpUI.Core/Services/AobMakerBridge.cs)
  comes from.
- `D:\Github\UE5CEDumper\docs\ce-plugin-sdk-notes.md`
  ([public mirror](https://github.com/bbfox0703/UE5CEDumper/blob/main/docs/ce-plugin-sdk-notes.md)) — the same ground read
  out of CE's Pascal rather than the C header, plus the `executeCodeEx`
  traps behind the "prefer pipe RPC" rule in
  [`lessons-learned.md`](lessons-learned.md).
