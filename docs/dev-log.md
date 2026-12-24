# Dev Log

Append-only milestone history, newest first. Each entry references a build number from `build_number.txt` so commits
can be cross-referenced. **Reading tip:** grep `^## ` for the index, then read the top.
Entries for **builds ≤1561** are archived (update this number on every split): builds 1528–1561 in
[archive/dev-log-2026-11-pre-build-1562.md](archive/dev-log-2026-11-pre-build-1562.md). Earlier history is in
[archive/status-history.md](archive/status-history.md) and the phase archives beside it.

> **Looking for current state or what is next?** See [plan.md](plan.md). This file records *what shipped*; the plan
> records *what works now* and *what is next*. An audit's per-finding status is its control table
> ([audit-2026-11-23-control.md](audit-2026-11-23-control.md)).

**How to write an entry**

- Heading: `## YYYY-MM-DD (build N) — What a user of the repo notices, in one line` followed by a `[TAG-YYYY-MM-DD]` in
  backticks when code comments, the plan or a control table refer to it. `(no build change)` when nothing that ships
  moved.
- Body: short bullets, each opening with a bold label -- **What changes**, **Why**, **Tests**, then the sizes / hashes of
  a shipped binary when there is one. A symptom, a cause, a measurement and a rejected alternative belong here, because
  a code comment may not hold them ([comment-rules.md](comment-rules.md)).
- Say what was not verified. A test count is the one the run printed.
- Existing entries are never rewritten; a correction is a new entry. When the file passes about 150 KB, the oldest
  entries move unchanged to `docs/archive/dev-log-YYYY-MM-pre-build-N.md` and the line above names it.

-----

## 2026-12-24 (build 1626) — The UI no longer sends one game's addresses to the next; unsaved snapshots survive a game switch `[UI-STATE-2026-12-24]`

- **What changes (another game or a restart):** Scene Explorer and Teleport resolve their type addresses, the assembly
  name and the target again on every connection. They kept them for the life of the window, so the next game got
  addresses of the last one, which the DLL passes to the runtime unchecked. The scene tree, the auto-detect results and
  the runInBackground flags are cleared too. Teleport markers stay: they are coordinates.
- **What changes (gravity):** the base gravity belongs to the game process. It was written into the next game as "base".
  It survives a reconnect to the same process. When the game's own value is not known, the status says that Unity's
  default was used.
- **What changes (SPC Query):** a run fills the grid in one step. A query that matches every field added its rows one by
  one, and the grid laid itself out again for each.
- **What changes (snapshots):**
  - A capture still streaming in is not counted by auto-prune, which could delete the one finished snapshot because of
    it.
  - Cancelling a capture ends the session in the game, which holds the decoded data there, and removes the partial row.
    The status says "Snapshot cancelled." and no longer stays at "Cancelling…".
  - Unsaved snapshots stay in the list when the game or the DB folder changes. They were dropped without a word. One
    of another game is saved into that game's own DB, and is unticked in SPC Query and Class Pivot.
  - A DB folder that does not open leaves the old DB in use, and is tried again the next time Settings is applied.
- **Why:** the view models live as long as the window, and no code told them that the connection had changed.
  `BackendAdapter.ConnectionId` now decides whether a kept address counts.
- **Review:** the four items are the first batch of a review of the whole repository. The fix itself had two review
  rounds, each finding checked by a second reader: 23 findings, all confirmed, 21 of them fixed. The other two are
  older than this change and left as they were: cancelling in the moment `snapshotBegin` succeeds can leave its session
  open, and changing the DB folder during a capture ends that capture.
- **Tests:** C# 1923 (was 1900), Rust 128 / 129, C++ 2368 / 2362, CE Lua 78 + 368, golden 1589 + 33, all passed. With
  the old behaviours put back in nine files, 15 of the new tests failed.
- **Test harness:** `TeleportFakePipe` answers a request past its last canned answer with an error and fails the test.
  Such a request used to hang the whole run.
- **Sizes:** `DiscreteUI.exe` 60,361,216 bytes (AOT), sha256 `15fb6fa8dc01b530…`.
- **Not verified:** anything with a running game or in the app window. The calls that `MainWindowViewModel` makes to
  reset the tabs have no test; the cached type addresses and the Teleport target are refused without them, the scene
  tree is not. Closing the app still drops unsaved snapshots without a question.

## 2026-12-23 (build 1625) — Compiling a method no longer closes a game on old Mono; AOB patterns keep no address bytes at their end `[MONO-COMPILE-GUARD-2026-12-23]` `[AOB-TAIL-2026-12-23]`

- **What changes (Mono):** `findMethodInstances`, `monoCompileMethod` and `callMethod` on an abstract or interface
  method, or on a class whose static constructor fails, return an error that names the cause. On an old `mono.dll` they
  ended the game. Some generic methods there faulted and locked the session with `runtime_corrupted_restart_game`; they
  are refused now. Exceptions on old Mono carry their message, not only the type.
- **What changes (AOB):** the operand bytes of the last instruction are wildcarded when `length` cuts it. They stayed
  literal, so a pattern could break with the next game update. `decoderBailed` now means an unknown opcode, and
  `instructions` counts the whole ones.
- **Why (Mono):** old `mono_compile_method` raises a managed exception, and without a managed caller the runtime ends
  the process. corlib's `RuntimeMethodHandle.GetFunctionPointer(IntPtr)` wraps the same function, so it now runs inside
  `mono_runtime_invoke`. Old Mono exports no `*_method_is_generic`, and the fallback saw a type parameter only at the
  top level of a signature; the GENERIC bit of the MethodDef signature decides now.
- **Why (AOB):** the decoder saw only the requested bytes. It now reads up to 15 more.
- **Also:** `Memory::IsReadable` and `IsWritable` said yes for a range that wraps past the top of the address space, so
  the 32-bit constant `-1` was wildcarded as an address. The test was run without the fix first and failed on both
  architectures.
- **How it was measured:** the shipped DLLs on game runtimes in a test host. Cities in Motion 2 (x86, old Mono), 904
  methods: deaths 32 -> 0, lockouts 208 -> 0; 1,159 patterns: cut 530 -> 0, address bytes kept 77 -> 0. Endless Legend
  (x64, old Mono) and Farthest Frontier (x64, bdwgc): 117,860 methods compiled, no death, and all 68,797 addresses that
  were compared equal the direct compile. Farthest Frontier IL2CPP, 1,510 patterns: address bytes kept 301 -> 0; 6 stop
  at an unknown opcode.
- **Golden:** the eight aob hashes were recorded again. The old decoder reproduced the old hashes; about 610,000 of the
  676,000 changed results were checked against it on a longer window, the rest follow from the new rules alone, none
  unexplained.
- **Review:** three reviewers, each followed by a verifier. Nine findings, eight confirmed and fixed. The ninth asked
  for a unit test of `callMethod`'s new guard; that path was run in the test host only.
- **Tests:** C# 1900, Rust 128 / 129 (was 126 / 127), C++ 2368 / 2362 (was 2293 / 2287), CE Lua 78 + 368, golden
  1589 + 33, all passed.
- **Sizes:** `DiscreteUI.exe` 60,326,400 bytes (AOT), sha256 `449aaab2f72f5b74…`.
- **Not verified:** anything inside a running game. A game with an old `mono.dll` whose class library is stripped of
  `GetFunctionPointer` still compiles directly and can still close; the `walk` log warns once. No such game was found.

## 2026-12-23 (build 1623) — `build.cmd` builds its own repository from any folder `[BUILD-CMD-ROOT-2026-12-23]`

- **What changes:** `build.cmd` with arguments runs the `build.ps1` beside it and writes `build_log.txt` there, whatever
  the current folder is. It used to take both from the current folder: an error in most folders, another repository's
  build in a folder that has a `build.ps1` of its own.
- **Why:** each argument is consumed with `shift`, which moves `%0` too, so `%~dp0` no longer named the script's folder.
  Without arguments nothing was shifted and it worked. The folder is now read before the arguments.
- **Tests:** copies of the old and new file with a stand-in for PowerShell, from three folders with four argument sets,
  in a path with a space: the old one picks the wrong folder in all six runs with arguments from elsewhere, the new one
  in none. Then a full `build.cmd publish` from another folder: exit 0, all suites passed, nothing left in that folder.
- **Sizes:** the same program as build 1621, built again. `DiscreteUI.exe` 60,326,400 bytes (AOT), sha256
  `858e50fedb69d046…`.

## 2026-12-23 (build 1621) — Generic classes no longer close a Mono game; IL2CPP static references are found before their code runs `[OPEN-GENERIC-2026-12-23]` `[XREF-TOKENS-2026-12-23]`

- **What changes (Mono):** Find instances, static addresses, `monoGetVTable`, field lists and snapshots on a class whose
  type parameters are not filled in (`Pair<K,V>` itself) return an error that says so, or skip the class. They used to
  end the game with `0xe0000001`.
- **What changes (IL2CPP):** Find References on a static field also finds code that has not run yet (metadata v27+),
  accesses by any instruction (`cmp`, `inc`, `addss`, ...), and every access of a method, not the first one. It works
  during the first seconds after start-up. An empty result says what was covered. A result removed by the read / write
  filter alone, and a class the game has not used yet, no longer give an error or misleading advice.
- **Why (Mono):** `mono_class_vtable` calls `g_error` for a field of an open type, which is not an exception. The parent
  of a generic definition is open too, and `mono_class_is_generic` says no for it.
- **Why (IL2CPP):** a slot holds `kind << 29 | index << 1 | 1` until its code runs. The 2026-05 attempt missed the shift
  and was filed as a dead end. The rest: one hop-3 shape was recognised, one hit reported per chain, and the
  `static_fields` offset was looked up in classes that were not set up yet.
- **Also:** the chain detector read `mov r8,[slot]` a second time as `mov eax,[slot]` and followed the wrong class. 53
  such false hits are gone from the seven golden images. The overlap between chunks now holds a whole trace window.
- **How it was measured:** Farthest Frontier ships as Mono and as IL2CPP (v31), so Mono's IL walk is the answer key. Both
  runtimes ran in a test host, not in the game. Of 176 methods that use 60 static fields, 0 were found before, 175 now;
  14 more methods hold an inlined access. All 289 hits lie inside the method they name.
- **Mono, same host:** 326 open generic classes and 11,316 static fields without a crash. Old `mono.dll` (Endless Legend,
  x64, no Unity export for the check): 424 generic classes refused, 396 plain classes still resolved.
- **Detector:** identical to the Zydis oracle, whose hop-3 rules were extended the same way (2 M fuzz cases, 3,000
  modules). On the seven golden images no old hit is lost except those 53. The chain hashes in `r2_golden.json` were
  recorded again.
- **Review:** four reviewers with a refutation pass, then a second round on the fixes. All confirmed findings are fixed.
- **Tests:** C# 1900, Rust 126 / 127 (was 121 / 122), C++ 2293 / 2287 (was 2249 / 2243), CE Lua 78 + 368, golden
  1589 + 33, all passed.
- **Sizes:** `DiscreteUI.exe` 60,326,400 bytes (AOT), sha256 `232dec999155c0fa…`.
- **Not verified:** either fix inside a running game; the new messages in the window; the "nothing found" notes on a real
  field (unit-tested only); v29 and v39 at run time (their slots were read offline and have the same encoding);
  references through shared generic code.

## 2026-12-23 (build 1615) — Proxy Deploy finds and removes the DLLs an uninstalled game left behind `[PROXY-LEFTOVER-2026-12-23]`

- **What changes:** **Find leftovers** in the Proxy Deploy window lists the `steamapps\common` folders that still hold
  our DLLs after Steam uninstalled the game; **Remove checked…** shows the exact list, then moves the files to the
  Recycle Bin and removes the folder only when that leaves it empty. Rules:
  [proxy-dlls.md](proxy-dlls.md#leftovers-of-uninstalled-games).
- **Also:** **Uninstall selected** works again on a row whose only remains are `.discrete.bak` / `.discrete.tmp` files or
  a lone backend DLL. It used to skip every row without a proxy, so a backup that was in use at the first uninstall
  could not be cleared from the window. The row reads "Discrete files present, use Uninstall".
- **Why:** Steam deletes only what it installed. Such a folder has no `.exe`, so the game list did not show it and the
  uninstaller refused it. UE5CEDumper already had this cleanup; its safety rules are the model.
- **Review:** three reviewers, then a refutation pass; three low findings, all fixed: a Recycle Bin smaller than the DLL
  would have destroyed the file while reporting a move (size is now checked against `MaxCapacity`); an `.exe` in a
  subfolder hid the leftover without a word (now a blocked row naming it); the first row label claimed an earlier
  uninstall. A library path with forward slashes made every removal refuse; found by the disk run below, fixed.
- **Tests:** C# 1900 (was 1857), Rust 121 / 122, C++ 2249 / 2243, all passed. On this PC: the real libraries (134
  folders) give one leftover, `AtelierReslerianaRW`, three DLLs, folder kept. Real Recycle Bin on copies of our DLLs in
  a scratch library: a locked file is kept and named, the rest arrives in the bin, the empty folder goes. In the AOT
  build: scan, result row, tick, confirmation window, Cancel.
- **Sizes:** `DiscreteUI.exe` 60,326,400 bytes (AOT), sha256 `d045660afbe57fed…`.
- **Not verified:** confirming a removal inside the AOT build; the bin-capacity check against a really undersized bin
  (unit-tested only, a size set by group policy is not read); a leftover of an x86 game.

## 2026-12-20 (no build change) — The pipe command reference ships in the release zip and is held to the code `[PIPE-DOC-SHIP-2026-12-20]`

- **What changes:** `docs/pipe-protocol.md` opens with a Command index (all 54 commands: backend, purpose, a link to
  the section) and `build.ps1` copies it into `dist\`, so the release zip carries it as Markdown for scripts, tools and
  AI agents. Its three links to sibling docs are absolute GitHub URLs, so the shipped copy stands alone. The release
  notes' Setup names it. New gate `tools/check_pipe_commands.py` (in `check_all.py`): `MagicStrings.h`,
  `PipeCommands.cs`, the registered handlers, the doc's sections and its index must name the same commands; every
  in-doc anchor resolves; no repository-relative link; the doc's protocol version equals the handshake's.
- **Why:** the maintainer asked for the pipe commands as a shipped document that cannot fall behind the code; English
  Markdown, readable by an AI as is, rather than an HTML rendering.
- **Tests:** the gate passes (54 commands, 0 problems); mutations each fail it: an index row removed, a section
  renamed, a Cmd* constant without handler / section / index row, a `PipeCommands.cs` constant removed, a broken
  anchor, a protocol-version mismatch. `check_all.py`: 11 gates, 0 failed. `Copy-CompanionArtifacts`, run on its own
  against a scratch dist folder, copies a byte-identical `pipe-protocol.md`. Not verified: a full `build.cmd` run, and a
  release zip containing the file.

## 2026-12-13 (no build change) — Release v1613 is published `[RELEASE-V1613-2026-12-13]`

- **What changes:** tag `v1613` on `main`'s merge commit `a3d1045` (PR #8); `release.yml` built
  `Discrete-v1613-win.zip` (37,242,063 bytes, sha256 `591246ccc149ca6d…`), and the maintainer published the release
  on 2026-12-13 with the rewritten notes: builds 1601–1613 against v1600 (Find entry, count and length records,
  collapsed strings, lifted fields, padding, dictionary slots, the Mono gchandle and instance-class fixes, copy feedback).
- **Tests:** the draft's `.sha256` matched the zip; its `DiscreteUI.exe` is the AOT build (60,198,912 bytes, the local
  publish's size) and its `build_number.txt` reads 1613. CI ran the release build on a GitHub Windows runner.
- **Not verified:** the zip itself on another PC.

-----

## 2026-12-13 (build 1613) — No Find entry in a short array of numbers or strings `[FIND-SKIP-FLAT-2026-12-13]`

- **What changes:** an array or List whose items are one row each (a BCL primitive, an enum or a string) gets no
  Find entry when it writes at most "Skip arrays of numbers / strings with at most this many rows" rows (default 8,
  0 to 256; padded rows count). Arrays of structs or objects, arrays filled before the game allocates them (always
  objects) and dictionaries keep theirs. The number sits under the Find checkbox and is kept between runs.
- **Why:** rows that fit on screen need no search, and the entry is one more row among them.
- **Tests:** `Int32[]` and `String[]` with 8 rows and a limit of 8 get none, with 9 get one, with a limit of 0 get one;
  3 items padded to 16 get one; an object array and a dictionary get one under a limit of 256; the limit is kept and
  clamps to 256. Negative control: `>=` for `>` and the walked count for the written one failed 3 tests; dropping
  the enum case failed none (no test builds an enum array). `build.cmd test`: 1,857 C# tests (0 skipped), x64 2,249
  checks, x86 2,243.
- **Binary:** `dist\Discrete-Mono.dll` 1,626,112 bytes (`35f6216921995d01…`), `dist\Discrete-IL2CPP.dll`
  2,178,048 (`5bdc2e296d6cab62…`), `dist\x86\Discrete-Mono.dll` 1,455,104 (`eb76942b2140cea5…`),
  `dist\DiscreteUI.exe` 60,198,912 (AOT, `4e3f4255719c021f…`).
- **Not verified:** enum arrays (no test), and the Find entry in CE (build 1612's list still holds).

-----

## 2026-12-13 (build 1612) — A Find entry in each copied array, List and dictionary `[FIND-ENTRY-2026-12-13]`

- **What changes:** with "Find entry in each array / dictionary" on (off by default), a live CE XML export puts an
  Auto Assembler entry "Find (tick, then type part of a value)" in each array, List and dictionary, after its count
  records and before its items. Ticked in Cheat Engine it asks for text (`inputQuery`), looks through every record
  listed after it in that group, nested ones included, for the first whose value holds the text, ticks and opens the
  groups down to it, selects it and scrolls the list to it, then unticks itself. Any type matches by its shown value,
  a drop-down item by its name too; case is ignored for ASCII, and Japanese / Chinese text matches byte for byte.
  Unreadable values (`??`), group values and other script entries are skipped. A miss shows a message box.
  The shared search functions are defined once per CE session (`DISCRETE_FIND_V`), and again by a newer entry.
  New `CeFindScriptGenerator`; Lua test `tools/verify/lua/find_in_node.lua`.
- **Why:** with hundreds of items a collection is hard to search by hand. The entry finds its collection through
  `memrec.Parent` (CE passes the record to the block), so it needs no unique name or ID and survives renumbering,
  renaming and copying. It starts after itself so the counters do not match first.
- **Tests:** on CE's Lua VM against a model of the address list: a part of a value, any case, a drop-down name,
  Japanese, Chinese and mixed text; the counter before it, `??`, a cancelled or empty query, and script entries are
  not matched; groups on the way are ticked and opened, others and the ones above stay; a miss shows a message and is
  no error; an entry outside a collection fails and keeps the Lua Engine open; a current shared version is not
  defined again, an older one is replaced; the entry unticks itself. In the export: placement in an array, a List and
  a dictionary, off by default, the setting kept. Negative control: case-sensitive matching and the entry before the
  counters failed 3 tests. `build.cmd test`: 1,850 C# tests (0 skipped), x64 2,249 checks, x86 2,243.
- **Binary:** `dist\Discrete-Mono.dll` 1,626,112 bytes (`6dddcc4d9eeec70f…`), `dist\Discrete-IL2CPP.dll`
  2,178,048 (`cdd192fc58d584c2…`), `dist\x86\Discrete-Mono.dll` 1,455,104 (`1e8e9e2d2e2bc7ee…`),
  `dist\DiscreteUI.exe` 60,192,256 (AOT, `01fa492e1d784db4…`).
- **Not verified:** in CE: the dialog, the selection and scrolling (`setSelectedRecord`, `List.Selected.makeVisible`),
  ticking a pointer group to show its children, and the time a search takes on a large collection.

-----

## 2026-12-13 (build 1611) — A copied raw array carries its length `[ARRAY-LENGTH-2026-12-13]`

- **What changes:** with "Count records" on, a raw array (`T[]`) in a live CE XML export gets a `length` record
  before its items: the array header's `max_length`, 8 Bytes at +18 on x64 and 4 Bytes at +C on x86, read live
  by Cheat Engine. Arrays filled before the game allocates them get it too. A List keeps its `_size` and gets no
  `length` (its backing array's length is its capacity, not its count).
- **Why:** a raw array has no `_size` field; its length lives in the header, so "Count records" showed nothing for
  `WrappedVector2List[]` or `Int32[]`.
- **Tests:** the length record first, at +18 / 8 Bytes and +C / 4 Bytes; none with the option off; none in a List;
  an unallocated array filled from metadata gets `length`, a List `_size`. The struct-array-without-a-stride test
  now allows the header record (it still writes no slot). Negative control: the length at the bounds offset and
  none on the filled path failed 3 tests. `build.cmd test`: 1,844 C# tests, x64 2,249 checks, x86 2,243.
- **Binary:** `dist\Discrete-Mono.dll` 1,626,112 bytes (`646618309e1a4a8a…`), `dist\Discrete-IL2CPP.dll`
  2,178,048 (`2bdb809e77d6e4d0…`), `dist\x86\Discrete-Mono.dll` 1,455,104 (`0f23ea8a0675fb1d…`),
  `dist\DiscreteUI.exe` 60,179,456 (AOT, `ab7004c8001f61e1…`).
- **Not verified:** the record in CE.

-----

## 2026-12-13 (build 1610) — A string is one record; a small object behind a pointer lifts its fields `[COLLAPSE-STRINGS-2026-12-13]`

- **What changes:** with "Collapse strings into one record" on (the default), a live CE XML export writes each managed
  string as one Unicode String record that dereferences the field (Offsets = the first character: +14 on x64, +C on
  x86) instead of a group holding a length record and a chars record. "Collapse pointer → object with at most this
  many fields" takes a limit (1 to 8, default 2) in place of exactly one: an object whose fields are all numbers,
  bools, enums, or strings while strings collapse, and at most that many, has each field written as a record at the
  pointer's level, "pointer ▸ field", a string with Offsets = [chars, field]. An object holding another object, a
  struct or a collection stays a group. Both settings are kept between runs.
- **Why:** an array of items with a name each needed every row expanded to read its text.
- **Tests:** one String record at the field with the chars offset for both pointer sizes, and in a copied collection;
  a string and a count behind a pointer lift with Offsets [14, 10] and [18]; the limit 1 keeps them a group, 2 and 8
  fold; strings not collapsed or a nested object keep the group; both settings survive a restart and the limit
  clamps to 8. The group-shape tests pin the option off. Negative control: reversed string offsets, no chars offset,
  and no limit failed 5 tests. `build.cmd test`: 1,839 C# tests, x64 2,249 checks, x86 2,243.
- **Binary:** `dist\Discrete-Mono.dll` 1,626,112 bytes (`78787ca8cc16c4a7…`), `dist\Discrete-IL2CPP.dll`
  2,178,048 (`3050464a232e4366…`), `dist\x86\Discrete-Mono.dll` 1,455,104 (`45d3c6e0101ac28c…`),
  `dist\DiscreteUI.exe` 60,179,456 (AOT, `0549fbb3f4fe164b…`).
- **Not verified:** the records in CE, and the limit box in the AOT exe.

-----

## 2026-12-13 (build 1609) — A copied List carries its _size and a Dictionary its _count and _freeCount `[COUNT-RECORDS-2026-12-13]`

- **What changes:** with "Count records" on (the default), a live CE XML export gives each List a `_size` record
  beside `_items`, and each Dictionary a `_count` and a `_freeCount` record beside its entries, each a 4-byte record
  at the field's own offset, so Cheat Engine reads the counter of whichever save is loaded. The DLL now reports where
  the dictionary keeps them (`dict_count_offset`, `dict_free_count_offset`, the same by-name lookup that finds
  `entries`, on both backends). A List's `_size` sits after `_items` in the standard layout the exporter already
  reads. The Inspector shows neither. The other bookkeeping fields (`_version`, `_syncRoot`, `_buckets`,
  `_comparer`, `_keys`, `_values`, `_freeList`) stay out. The power-of-two pad choice reads "Pad to 2 × the items,
  rounded up to a power of two (max 512)" and wraps instead of being cut off.
- **Why:** a table author reads these counters to know how many items a save holds; a count written into a
  description would be the count at export time.
- **Tests:** a List's `_size` at +18 before `_items`; a dictionary's `_count` and `_freeCount` at their reported
  offsets before `entries`, with key names and with slot names; none from a DLL that reports no offsets; none with
  the option off; the option on by default and off surviving a restart. `build.cmd test`: 1,829 C# tests, x64 2,249
  checks, x86 2,243; gates 8 run, 0 failed.
- **Binary:** `dist\Discrete-Mono.dll` 1,626,112 bytes (`93173c377288e387…`), `dist\Discrete-IL2CPP.dll`
  2,178,048 (`2aaddcd0195747f8…`), `dist\x86\Discrete-Mono.dll` 1,455,104 (`3aeb1cc2c88c803d…`),
  `dist\DiscreteUI.exe` 60,166,656 (AOT, `4ae4e3e7c46bdeb2…`).
- **Not verified:** the dictionary offsets the DLL reports from a running game (no test runs a dictionary capture on
  a real runtime); the records in CE.

## 2026-12-13 (build 1608) — Padding can follow how many items a collection holds: twice the power of two that holds them `[PAD-POWER-OF-TWO-2026-12-13]`

- **What changes:** under "Pad arrays past their last item", a second choice beside "Pad to at least (slots)": pad
  each array, list and dictionary to 2^(N+1), where 2^N is the smallest power of two that holds its items (46 → 128,
  16 → 32, 2 → 4), and never past 512 (`ExportOptions.MaxPowerOfTwoPad`). A list's items are its count (read from
  `_size`; its array's length when that read fails), an array's its length, a dictionary's its used entry slots (the
  pair count or the last used slot, whichever is larger), not its capacity. The slots read now are always written,
  so a collection longer than 512 keeps every walked slot and gets no padding. The choice persists
  (`export_pad_power_of_two`), and in this mode the walk is not widened to the fixed minimum.
- **Why:** one fixed minimum is too many for a two-entry dictionary and too few for a long list; the slot count
  should follow the collection. Past 512 rows a table is too long to find a field in.
- **Tests:** the formula (0, 1, 2, 16, 17, 46, 255–257 and 100,000 items); an array of 4 pads to 8; a list of 2 items
  in an array of 4 writes 4 slots (the fixed minimum still writes 6); dictionaries of 2 pairs with capacity 3 and 37
  pad to 4, pairs in slots 0 and 2 with capacity 17 to 8; the choice survives a restart and the two radio choices
  exclude each other. Negative control: sizing a list from its array's length and a dictionary from its capacity fails
  the list case and all three dictionary cases. `build.cmd test`: 1,824 C# tests, x64 2,249 checks, x86 2,243;
  gates 8 run, 0 failed.
- **Binary:** `dist\Discrete-Mono.dll` 1,625,088 bytes (`eafec414d10f73b3…`), `dist\Discrete-IL2CPP.dll`
  2,176,512 (`ac5d0b479921b05c…`), `dist\x86\Discrete-Mono.dll` 1,454,080 (`4d511b87773a5874…`),
  `dist\DiscreteUI.exe` 60,158,464 (AOT, `676ee9fc726594af…`). The DLLs change only in their build number.
- **Not verified:** in CE; the two radio buttons in the AOT exe.

## 2026-12-13 (build 1607) — A dictionary slot's flattened or collapsed value is named "value", not after the key `[INSTANCE-CLASS-CHECK-2026-12-13]`

- **What changes:** with dictionary entries named by slot, the rows the flatten and collapse options make from a
  pair's value (Flatten value structs, Flatten leaf records, Collapse pointer → single scalar, Collapse single-child
  pointer chain) read `value ▸ IsUnlocked (+10)` instead of `[Rosary Magnet] ▸ IsUnlocked (+10)`. Entries named by
  their key keep the key.
- **Why:** the slot's display name only replaced the value's own description; the three label builders those options
  use read the walked name, which for a pair is its key. A slot table written from one save then carried that save's
  key names on every slot.
- **Tests:** one case per option in slot mode (no key text anywhere in the table, the expected label in every slot)
  and in key mode (the key label kept). Negative control: passing the walked name to the label builders again fails
  the four slot cases. `build.cmd test`: 1,808 C# tests, x64 2,249 checks, x86 2,243; gates 8 run, 0 failed.
  Build 1606 in Hollow Knight Silksong: Show related on a PlayerData answered `instance_class_mismatch` four times,
  the walk log has no fault, and the game exited normally.
- **Binary:** `dist\Discrete-Mono.dll` 1,625,088 bytes (`762f07122c7f80af…`), `dist\Discrete-IL2CPP.dll`
  2,176,512 (`d2786e01616674d3…`), `dist\x86\Discrete-Mono.dll` 1,454,080 (`5513b8ec33069623…`),
  `dist\DiscreteUI.exe` 60,150,272 (AOT, `17ba0d2ec4fea4b4…`).
- **Not verified:** the corrected labels in CE.

## 2026-12-13 (build 1606) — Calling a method on an object of another class is refused, not run; dictionaries pad like arrays `[INSTANCE-CLASS-CHECK-2026-12-13]`

- **What changes:** both invokers check `this` before a non-static call. The object's class chain (`object_get_class`,
  then `class_get_parent`) must contain the class the method belongs to, matched by pointer or, for a generic
  definition, by namespace and name; otherwise `callMethod` answers `instance_class_mismatch`, and an object with no
  class `instance_not_an_object`, without entering the runtime. Value-type and interface targets and a chain deeper
  than 64 are not checked (`Shared::CheckInstanceClass`). The scene walk reads a GameObject's transform with
  `GameObject.get_transform`. The Inspector's Related grid has a fixed height. With slot names and padding both on, a
  live dictionary export writes every slot of its entry array (`dict_capacity`, new in the dictionary capture) up to
  the pad size, a free slot shaped like the last pair. Export options is wider, and its record colours have a colour
  picker each and a Reset button; a cleared even colour stays cleared after a restart.
- **Why:** Show related on a PlayerData found from Address Lookup (Hollow Knight Silksong, Mono, Unity 6000.0.61f1,
  build 1604) called `Component.get_gameObject` on it. PlayerData is not a Component; `mono_runtime_invoke` does not
  check `this`, the engine code faulted inside it (`native_crash_in_runtime_invoke`, 0xC0000005), and from then on the
  runtime was marked faulted, every later call was refused and the game could not exit, because the fault left the
  runtime's locks held. The scene walk made the same kind of call on every GameObject's parent step. The grid showed
  the found count but only its header: it was docked under the tree with a maximum height and no height.
- **Tests:** `Test_InstanceClassCheck` (a fake class graph: derived, same, generic definition, unrelated, interface,
  value type, a looping chain, no class; bounded name reads). In the IL2CPP runtime samples, `CallMethod` runs on a
  real string: `String.get_Length` returns 5, `Object.GetHashCode` runs, `StringBuilder.get_Length` is refused as a
  mismatch, a zeroed buffer as not an object, and the runtime is still healthy afterwards. Negative control: with the
  check bypassed, each of the three games fails those 4 checks. C#: the scene walk's request order, dictionary padding
  (slot count from the capacity, the pad size and the last slot; plain pairs without slot names), the colour picker's
  hex round trip, Reset, a cleared colour persisting. `build.cmd test`: x64 2,249 checks, x86 2,243, IL2CPP runtime
  341 / 164 / 173, 1,801 C# tests passed; gates 8 run, 0 failed.
- **Binary:** `dist\Discrete-Mono.dll` 1,625,088 bytes (SHA-256 `cf9270edbf4221da…`), `dist\Discrete-IL2CPP.dll`
  2,176,512 (`dac2bdb58487d4b0…`), `dist\x86\Discrete-Mono.dll` 1,454,080 (`acb6a5ef0eca533b…`),
  `dist\DiscreteUI.exe` 60,149,760 (AOT, `b36746eabd4f8b6c…`; `Avalonia.Controls.ColorPicker` added). In the AOT
  exe the pickers, their popup and the wider flyout render.
- **Not verified:** the Mono check in a running game (the Mono runtime samples are only mapped, not started);
  Show related on the same PlayerData should now answer with an error and leave the game able to exit. A padded
  dictionary in CE.

## 2026-12-13 (build 1604) — The IL2CPP backend looks assemblies up in a map too `[IMAGE-MAP-CACHE-2026-12-13]`

- **What changes:** `IL2CPP::FindImageByName` answers from the same kind of process-wide map as the Mono backend
  (`Shared::RefreshingNameMap`, a miss reads the domain again at most once a second, a faulted runtime returns
  nothing), and the new `IL2CPP::BuildImageMap` hands out that map. The by-name class lookup's cross-assembly fallback
  iterates it instead of reading the domain's assemblies again. Snapshot scope and the assembly list still read the
  domain every time.
- **Why:** IL2CPP's read is cheaper than Mono's (`il2cpp_domain_get_assemblies` hands back an array, under no lock that
  races BDWGC), but every by-name lookup still attached the thread, read every image name and logged a line, and the
  snapshot resolved each requested assembly with its own read. IL2CPP creates an image for every assembly in the
  metadata and never frees one, so a cached image stays valid for the process.
- **Tests:** the IL2CPP backend now runs against games' own runtimes. `GameAssembly.dll` starts without Unity once
  `il2cpp_set_data_dir` names its metadata and `il2cpp_init` runs, so `tools/verify/il2cpp_runtime_samples.py` (a gate)
  builds a run folder per golden-sample game under `out/il2cpp-runtime-samples/`. A runtime that imports Unity's
  `baselib.dll` takes it from the private repository (`il2cpp-runtimes/`), only ever beside the `GameAssembly.dll` it
  shipped with. `discrete_dll_test` starts each in a child process and checks the real resolver,
  `EnumerateAssemblies`, `FindImageByName` and `BuildImageMap`: the recorded assembly count, short names, every name
  finding the domain's image, the map equal to the domain, absent names, four threads at once, and a faulted runtime
  answering nothing until it is healthy again. Three games: SaGa Frontier Remastered and FINAL FANTASY VI PR
  (metadata v24), Utawarerumono Past and Present Rediscovered (v31); 645 checks on x64, and x86 recognises them as the
  other architecture. Negative controls: a wrong recorded count and a missing required name fail the child; dropping
  the fault check from `FindImageByName` fails all three games; a manifest that drops a needed `baselib.dll` fails the
  gate. `build.cmd test`: x64 2,234 checks, x86 2,228, 1,793 C# tests passed; gates 10 run, 0 failed.
  Iron Nest Heavy Turret Simulator is not a runtime sample: its installed build (Unity 6000.3.21f1, metadata v39) is
  newer than its golden sample. `metadata-cli` reads it as it reads the golden build (0 types wrong or lost, 122 of
  125 images matched against 121 of 124, 91.2% of methods resolved against 91.4%) and its runtime starts, so it
  needs no change.
- **Binary:** `dist\Discrete-IL2CPP.dll` 2,173,952 bytes (SHA-256 `86a91cdf38115e0d…`); `dist\DiscreteUI.exe`
  58,713,600 bytes (AOT, `544dfc88b6bacb2d…`, unchanged code).
- **Not verified:** in a running IL2CPP game; the walk log's `IL2CPP::EnumerateAssemblies` lines should drop to about
  one a second at most during a Copy CE XML.

## 2026-12-13 (build 1603) — The Mono backend looks assemblies up in a map instead of walking the domain each time `[IMAGE-MAP-CACHE-2026-12-13]`

- **What changes:** `Mono::FindImageByName` and `Mono::BuildImageMap` answer from one process-wide short-name →
  `MonoImage*` map (`Shared::RefreshingNameMap`). A hit walks nothing. A name the map lacks walks the domain again,
  at most once a second, so an assembly loaded later is found up to a second late and a name that never loads costs
  one walk a second. `BuildImageMap` walks again only when its last walk is a second old. A walk that reads nothing
  keeps the map. Once the runtime has faulted, both return nothing, as the walk they replace did.
- **Why:** each by-name lookup (walkInstance by class name, walkArray element classes, getClassInfo) ran a whole
  `mono_assembly_foreach`, and a miss in the owning assembly ran a second one for the cross-assembly fallback. Copy CE
  XML drives those per field and per candidate assembly; an earlier session's walk log held 3,930
  `EnumerateAssemblies` lines in 34 minutes, and back-to-back walks from the worker thread are the shape that has
  frozen games under BDWGC. The cache is safe for the life of a process because a Unity player never unloads an
  assembly from its root domain; a game restart is a new process and starts with an empty map. `getAssemblies` still
  walks every time, so the assembly list stays current.
- **Tests:** `Test_RefreshingNameMap` in `discrete_dll_test`: hits read nothing however late; a miss inside the
  interval reads nothing and one after it finds a name the source gained; an unreadable source keeps the map and is
  throttled; `Snapshot` reads only when due; a clock that went backwards reads again; `Clear` and a failed first
  read. `build.cmd test`: x64 2,231 checks, x86 2,228, 1,793 C# tests passed.
- **Binary:** `dist\DiscreteUI.exe` 58,713,600 bytes (AOT, SHA-256 `0dd48d5e59c39c50…`, unchanged code);
  `dist\Discrete-Mono.dll` 1,622,016 bytes (`081ea237a7727796…`); `dist\x86\Discrete-Mono.dll` 1,452,032 bytes.
- **Not verified:** in a running game. The walk log's `EnumerateAssemblies: N assemblies` lines should drop to about
  one a second at most during a Copy CE XML; a mod loader that loads assemblies late should still see them.

## 2026-12-13 (build 1602) — A Mono call with a string argument no longer corrupts the session; arrays pad, dictionaries name entries by slot `[GCHANDLE-V2-2026-12-13]`

- **What changes:**
  - Mono method calls pin their arguments with `mono_gchandle_new_v2` / `mono_gchandle_free_v2` whenever the runtime
    exports both (`PickMonoGcHandleApi`), and with the 32-bit pair only where the v2 pair is missing. Never a mixed pair.
  - Copy CE XML / Copy CE field: the array element limit goes up to 4096 (the walkArray cap) instead of 256.
  - New export option **Pad arrays past their last item** (with **Pad to at least**, default 128): every slot after the
    walked ones is written the way an element is (an object slot from the element class, a string slot at the longest
    length seen, a struct slot like the last item, a number as a number), up to the minimum or the array's length,
    whichever is larger, capped at 4096. It includes everything **Fill empty array slots** does. Padded arrays are not
    reported as cut.
  - New export option **Name dictionary entries [0], [1], … with a key record**: each pair becomes a group at its
    Entry named by slot, holding a `key` record (a string key reads the longest key seen) and a `value` record. The DLL
    now reports each pair's `key_offset` and `key_type`; without them (an older DLL) the slots carry the value only.
  - Text sent to the AOBMaker plugin (descriptions, group, script, addresses, record and node fields) goes through
    `CtStorableText`: control characters other than TAB/CR/LF, lone surrogates and U+FFFE/U+FFFF become `\uXXXX`, the
    same rule `AppendXmlChar` applies to exported tables. Generated Lua escapes U+FFFE/U+FFFF as `\u{FFFE}` in string
    literals and turns them into spaces in comments. InjectTableFile content is unchanged.
  - The game files the Mono fix rests on are in the private repository: `mono-runtimes/c9c3d552f0e2.tar.xz` (Hollow
    Knight Silksong's `mono-2.0-bdwgc.dll`, Unity 6000.0.61f1, x64) and its manifest, read by the new
    `tools/verify/mono_runtime_samples.py` (`list` / `add` / `check`; `check` is a gate in `check_all.py`).
- **Why:** In Silksong, Inspect → Related ran `Type.GetType(System.String)`, the first call that pinned a string. The
  runtime's `mono_gchandle_new` is the v2 function (same code, same jump) and returns a pointer-sized handle; the DLL
  declared it as returning `uint32_t`, so the handle lost its top half, and `mono_gchandle_free` (which zero-extends
  ecx) faulted on it: `WARN callMethod rejected: SEH fault 0xC0000005 inside mono_gchandle_free`. `RuntimeHealth` then
  marked the runtime corrupted, and every later call answered `getClasses: runtime_corrupted_restart_game`, so the
  assembly and class lists came back empty. IL2CPP already used pointer-sized handles.
  Dictionary labels such as `[Rosary Magnet]` name the key one save holds in that slot; another player's first entry
  can be another item. CE 7.7's `saveTable` stops writing a table at U+0001–U+001F (TAB/LF/CR aside) and writes a file it
  cannot load back with U+FFFE/U+FFFF, and the plugin hands it text that CE does not escape.
- **Tests:** `PickMonoGcHandleApi` cases in `dll_core_test`; `Test_MonoRuntimeSamplesPinWithV2Handles` maps each
  unpacked runtime sample without running it, binds the resolver against it (`ResolveNow`) and checks the v2 pair is
  chosen; `mono_runtime_samples.py check` reads the export code (the two facts plus two controls that must read no),
  and fails when a manifest fact is flipped (checked by hand). C#: `CeXmlExporterPadAndDictSlotTests`,
  `CtStorableTextTests`. `build.cmd test`: 1,793 C# tests passed; `discrete_dll_test` x64 2,200 checks (1 runtime sample bound), x86 2,197 (the sample is x64, skipped). `\u{FFFE}` runs on CE's own Lua 5.3 (`ce-lua-oracle.py --run`) and gives the bytes EF BF BE.
- **Binary:** `dist\DiscreteUI.exe` 58,713,600 bytes (AOT, SHA-256 `63f4b61b745f352b…`); `dist\Discrete-Mono.dll` 1,618,944 bytes (`ded509ff3fb326e3…`).
- **Not verified:** the fix in a running Silksong (needs the new `Discrete-Mono.dll` in a restarted game, then Inspect →
  Related); a padded table and a slot-named dictionary loaded into CE 7.7; the CT text rule through a real plugin push.
  The x86 test build has no x86 runtime sample, so it binds nothing.

## 2026-12-13 (build 1601) — Copy and CE actions say what they did; the Inspector keeps its rows under the mouse `[COPY-CE-ACTIONS-2026-12-13]`

- **What changes:**
  - Methods → **Copy address** on a Mono method that has not been compiled now compiles it and copies the address, as
    **Go to in CE** already did; a method with no body says why in the error line. It used to copy nothing and say nothing.
  - Every successful copy shows a 2-second "Copied" notice in the lower right with the first line of the text (main
    window, Field across instances, Field references, Method overloads). A refused clipboard still writes the error line.
  - A copy that had nothing to copy says so instead of doing nothing: static rows' instance address (Value Search,
    Group, Snapshot, SPC), an empty cell, Method overloads → **Copy addresses** with no compiled overload selected, and
    Inspector **Copy CE field** when no selected row has an address. The next successful copy clears the message.
  - A null pointer is a null pointer at any width (`InstanceFieldClassifier.IsNullPointer`): a null slot of a
    reference list is a leaf instead of an expandable row that walked address 0 (`expand [63] … addr=0x0` in a log),
    and x86 null fields no longer offer **Copy ptr**.
  - Inspector auto-refresh (250 ms / 1 s) skips a tick while a mouse button is down on the fields grid or its context
    menu is open, and a re-walk restores the selection by field path and declaring class, multi-row selections included.
    It used to restore one row by name, so a same-name row deeper in the tree could take the selection and a menu
    opened on several rows acted on one.
  - AOBMaker CE plugin (`D:\Github\AOBMaker`, not committed here): `NavigateHexView` / `NavigateDisassembler` now
    `show()` + `bringToFront()` the Memory View, select the target byte in the hex pane, run on CE's main thread, and
    answer `success:true` only when CE reports every step ran (`plugins/CEPlugin/src/navigate_lua.h`). Before, with
    the Memory View closed or covered, **Go to in CE** / **Hex in CE** did nothing visible and still reported success.
- **Why:** user report "Copy CE address/name 等和 CE 功能，似乎有些地方沒作用". The audit found these silent paths; the
  auto-refresh rebuild under the pointer was found by reading the code and was not reproduced.
- **Tests:** `build.cmd test`: C# 1763 passed, 0 failed (`CopyActionFeedbackTests` 14). AOBMaker
  `tools/build-ceplugin.py --tests --run`: passed, including `test_navigate_lua.cpp`; the chunk compiles and, with stubs,
  returns `1` / the no-Memory-View text / the error text on CE's own Lua 5.3 (`tools/ce-lua-oracle.py`). `check_all.py`:
  8 gates, 0 failed.
- **Binary:** `build.cmd publish` (AOT): `dist\DiscreteUI.exe` 58,680,832 bytes, SHA-256 `4c9686f51c86a365…`; Lua 78 + 368,
  golden PASS.
- **Not verified:** the notice and the held refresh in the running AOT exe; the plugin in CE 7.7 (it needs the rebuilt
  `AOBMaker_CEPlugin.dll` deployed, and Windows may only flash CE's taskbar button instead of raising it).

-----

## 2026-11-29 (build 1600) — The proxy only forwards in Unity's crash handler and in DiscreteUI `[PROXY-HOST-FILTER-2026-11-29]`

- **What changes:** `UnityCrashHandler64.exe` / `32` / `UnityCrashHandler.exe` and `DiscreteUI.exe` get no loader thread, no pinned
  proxy and no log (`HostFilter.h`). Every other program waits for a Unity runtime as before.
- **Why:** a live run (IL2CPP x64, proxy loaded, build 1599, otherwise clean) showed a "still waiting" line and a log folder for the
  game's crash handler and for each start of the UI from `dist\`, which holds the proxies. A side effect of A-M5: the loader gave up
  silently after 5 s before. Exact names, because a packed game has no `*_Data` folder on disk and must not be refused.
- **Tests:** `CI=true build.cmd publish`: C# 1749, Rust 121 / 122, C++ 2190 / 2191, Lua 78 + 368, golden 1589 + 33, no warnings;
  `proxy_precrt_gate --all`. Before / after on the shipped files: DiscreteUI with `version.dll` loaded wrote the line and the folder,
  now neither, and exits 0; an unknown host still writes it with both proxies. Not verified: a real crash handler, build 1600 in a game.

-----

## 2026-11-29 (build 1599) — The improvements reviewed by readers who did not write them `[SIBLING-IMPROVE-REVIEW-2026-11-29]`

- **Pipe, UI and Lua rows (5):** the "…" button comes back after a disconnect; a full DLL refuses a client instead of accepting and
  never answering it (an instance is offered only while a slot is free, and the spare one stays parked so the name is kept);
  "Connected" also pings the bulk connection, and the cancel fallback has a deadline; the symbol-release scan is linear (an
  embedded hex blob froze CE for seconds); a picker connects only on a row; the proof over the old name is tried twice.
- **Exports and AOBMaker (9):** IL2CPP enum members come from the class itself (image + token, or the declaring chain), so nested
  enums have lists and a name shared by two types is refused; "not found" no longer turns the lists off; lists are per assembly; a
  held push is dropped when its game goes; empty objects, array limit 0 and spare list capacity are not reported as losses; a
  table sent to CE carries no enum rows. Fields carry `enum_class`.
- **Behaviour change:** `il2cppGetMetadataTypeFields` takes a nested type as `Outer/Inner` with the outer namespace.
- **Proof on real metadata:** `metadata-cli check-identity` over the seven golden games (7.5k–40.5k types each): 0 wrong, 0 lost. A
  lookup by name alone would return another type for 61–359 enums per game. `metadata_golden.py` requires its exit code.
- **Tests:** `CI=true build.cmd publish`: C# 1749, Rust 121 / 122, C++ 2175 / 2176, Lua 78 + 368, golden 1589 + 33, no warnings;
  `proxy_precrt_gate --all`; the AOT UI opens and exits 0. Not verified: CE, AOBMaker, a game, the driven UI.

-----

## 2026-11-29 (build 1598) — One pipe per game; entries that share a symbol; calls that untick themselves `[PIPE-PER-PROCESS-2026-11-29]`

- **SYNC-41** The DLL serves `\\.\pipe\DiscreteBfx_<pid>`, and the old `\\.\pipe\DiscreteBfx` while it can own it, so saved tables and
  older UIs keep working with one game; a refused old name never stops the other. The four client slots are shared.
  `Discrete_IsPipeListening` is about the own name; `Discrete_IsLegacyPipeListening` and `handshake.legacy_pipe` are new.
- **UI:** Connect takes the one game there is and lists them when there are several ("…" always lists); after an inject it dials
  that process. The old name counts only when the server or the handshake proves the process. The status names the game.
- **Lua:** the scripts use the own name of CE's opened process and the old one only after a handshake on that connection.
- **SYNC-38** An untick looks at CE's address list: a symbol another ticked entry registers stays. There is no counter to go stale.
- **SYNC-39** A CallMethod entry unticks itself after the call, by a deferred timer; a refused call prints and unticks.
- **Tests:** `build.cmd test`: C# 1705, Rust 121 / 122, C++ 2090 / 2091 (two names, two processes, takeover), Lua 78 + 353, golden 1589 +
  33; `build.cmd dll` without warnings. 20 of 20 mutants detected. Not verified: CE, a game, elevated games, the driven UI.

-----

## 2026-11-29 (build 1597) — CE exports: enum lists, readable strings, what was left out, batched walks `[SIBLING-IMPROVE-2026-11-29]`

- **SYNC-30** Enum fields get a drop-down list in CE XML (live and template, array slots, dictionary values, flattened members). A
  shared list lives in one owner row reached by `DropDownListLink`. Never read-only, so a [Flags] combination can be typed. Caps:
  512 members, 256 enums. The "Enum drop-downs" toggle is on by default; CE opens its value dialog for those records.
- **SYNC-34** A CSX string is a nested structure: length, then Unicode text.
- **SYNC-35** Every export says what it left out (array limits, depth, cycles, unresolved types), on the status line and in CE XML
  as a comment, and stops at 256 Mi characters with a message.
- **SYNC-40** New RPC `walkInstances` (256 items, 250 ms, 4 MiB); the live exporter prefetches with it and falls back to single
  walks on an older DLL. The text is identical either way over 48 generated cases.
- Mono `getEnumValues` reads the literal through SEH.
- **Tests:** `build.cmd test`: C# 1670, C++ 1982 / 1983, Lua 78 + 277, golden 1589 + 33; `build.cmd dll` without warnings. Not
  verified: CE's display and paste of the lists and the CSX, batch walks in a game.

-----

## 2026-11-29 (no build change) — AOBMaker: "unique" is checked, the attached game is checked, CE XML can be sent `[SIBLING-IMPROVE-2026-11-29]`

- **SYNC-32** "Verified unique" needs one match in the method's own module; anything else is named. An old AOBMaker is recognised
  from its replies and a one-time strip names the minimum version (plugin and app v20260930).
- **SYNC-33** A push asks CE which process it has open and warns, without blocking, when it is none or another game; "Push
  anyway" sends what was held.
- **SYNC-36** "Send to CE" for CE XML in the Browser and the Inspector, with what the import dropped; the clipboard is used only
  when CE certainly got nothing. An import loses the read-only drop-down of string records, and the status says so.
- **SYNC-37** Pushed scripts go into the CE folder "Discrete (pushed)" (renamed or turned off from the gear). Record trees and CE
  XML stay at the root: the protocol would add a new folder of that name on every push. The bridge entry stays at the root.
- **Test fix:** the Lua tests read this machine's `dll-dir.txt`; they run with a profile of their own.
- **Tests:** `build.cmd test`: C# 1568, C++ 1951 / 1952, Lua 78 + 277, golden 1589 + 33. Not verified: CE, AOBMaker, the running UI.

-----

## 2026-11-29 (build 1596) — The sibling-sync fixes reviewed by readers who did not write them `[SIBLING-SYNC-REVIEW-2026-11-29]`

- **Found and fixed, exporters and AOBMaker client (7):** the address-lookup push ignores the field's size no longer; a guessed
  struct size never includes trailing padding and stops at the next field, live export included; `il2cpp.h` no longer
  inflates a struct that ends in an engine enum and drops its holders' members; a record tree the plugin did not build is not
  reported as created (End's count wins); an enum of unknown width is not 4 bytes; the room to the next field spans the
  inheritance chain; the CE XML fallback is well-formed.
- **The runtime's own answer.** `getClassInfo`, `dumpClassInfo`, `walkInstance` and dictionary pairs send `is_enum`,
  `is_value_type`, `underlying_type` and `value_size` where the type name does not say it. An older DLL still works.
- **Found and fixed, Lua and bridge (7):** `TrainerOrigin` is below the open table, because CE sets it for any table on the
  command line; an equal `pid` settles the handshake; ownership is per row and process, and a proxy's server that is still
  starting is never claimed; a later `dofile` of an older helper is noticed; a breadcrumb behind a profile name the code page
  cannot hold is found or named; the smoke jobs say which commit they need; the docs match.
- **Tests:** `CI=true build.cmd publish`: C# 1510, Rust 121 / 122, C++ 1951 / 1952, Lua 78 + 277, golden 1589 + 33, no warnings;
  `proxy_precrt_gate --all`; the AOT UI opens and exits 0. 21 of 22 and 15 of 17 mutations were caught first time; the rest led
  to a test or the removal of a redundant branch.
- **Not verified:** anything in CE or a game, among it the cost of the new size calls on `dumpClassInfo`.

-----

## 2026-11-29 (build 1595) — CE records that cannot write past their field; a bridge tick that means something `[SIBLING-SYNC-2026-11-29]`

- **CE XML.** **SYNC-09** String records are read-only (an "editable string records" option restores the old form): CE writes a
  typed string whole, and a managed string is an exact-size object. **SYNC-10** `<Length>` is in characters. **SYNC-11** No
  record has the type `Pointer`. **SYNC-12** An unexpanded struct is emitted at its real size, and no leaf is wider than its
  field; the same for dictionary values, array slots, `System.*` values and the template and CSX leaves.
- **Headers.** **SYNC-18** `il2cpp.h` has pool-unique names, escaped keywords, padding, enums with their underlying type and
  by-value structs defined before use; it is rendered off the UI thread. **SYNC-19** A member never takes a type name the
  struct spells. A test compiles both headers with `cl /Zs` over a nasty pool.
- **Bridge.** **SYNC-07** Flags are per process id. **SYNC-08** `unity_dump.lua` returns its outcome and the bridge row raises,
  so CE refuses the tick; the handshake must come from this process, and the DLL now sends its `pid`. **SYNC-24** Unticking
  stops only what that row started; `discreteShutdown()` always stops. **SYNC-04** A re-embedded helper replaces the loaded one
  (the text is compared), and `utils.lua` is `discrete_utils.lua`, so another script's `utils` is neither used nor replaced.
- **Injection.** **SYNC-14** Paths are handed to `injectDLL` in the ANSI form, or refused with advice. **SYNC-15** The module list
  decides whether the DLL is loaded, and a manual map is named. **SYNC-16** DiscreteUI writes `dll-dir.txt`; every place tried
  is listed. **SYNC-20** A second enable skips extract and inject.
- **Lua.** **SYNC-05** `donotsave`; **SYNC-21** numbers survive a comma locale; **SYNC-22** one escaper for strings and comments;
  **SYNC-23** a collector failure says why. **SYNC-31** Every generated `{$lua}` block is compiled, and the bridge rows are run, on
  Cheat Engine's own VM inside the C# tests.
- **Tests:** `build.cmd test`: C# 1479 (0 skipped), Rust 121 / 122, C++ 1940 / 1941, Lua 78 + 243, golden 1589 + 33. Mutations: 21 of
  22 in the Lua batch and 20 of 21 in the exporter batch were caught first time; the two others led to stronger tests.
- **Not verified:** anything in CE or a game. An unresolved array element type still gets pointer-wide slots.

-----

## 2026-11-29 (no build change) — AOBMaker answers are read, and "Copied" means copied `[SIBLING-SYNC-2026-11-29]`

- **SYNC-01** A refused `GenerateAob` is shown: `Rejected:` with the same-elevation advice, `Not code:` and the rest named, in the
  status line and as a warning above `[ENABLE]`. It used to fall back to the prologue pattern with a green chip.
- **SYNC-02**, **SYNC-03** Every AOBMaker call returns a typed result: unreachable, busy, refused with the plugin's text, timed
  out with "the record may exist", and whether CE really enabled the record. Deadlines are 5 s for navigation, 15 s for a
  create and 60 s with activation; nothing is retried. Everything used to read "pipe unavailable".
- **SYNC-06** All exchanges go through one gate and each owns its stream, so a refresh cannot cut an inject.
- **SYNC-13** A failed clipboard write says so; the copy is tried three times.
- **SYNC-17** A `System.String` field reaches CE as a working record through the record tree (plugin v20260813 or newer); an older
  plugin gets CE XML on the clipboard and is told so. The record tree has no read-only form, so that row warns in its text.
- **SYNC-25** Pushed scripts are created unticked; the checkbox is remembered.
- **Tests:** `build.cmd test`: C# 1412, the rest unchanged (golden over seven samples included). The red run was seen for
  SYNC-06 only. Nothing was run in CE or AOBMaker; the pipe tests use fake servers.

-----

## 2026-11-29 (no build change) — Golden samples live in the private repository `[GOLDEN-SAMPLES-2026-11-29]`

- **Why:** a golden entry is keyed by the hashes of the game's files, so an update of the game, or a move, left it with
  nothing to be compared with. Two of seven entries were in that state.
- **What changes:** `tools/verify/golden_samples.py` packs the two files an entry needs into the private repository
  (`golden-samples/`, 7 games, 134 MB of `.tar.xz`) and unpacks them, verified, into `out/golden-samples/`.
  `metadata_golden.py`, `r2_golden.py`, the Rust real-file test and `build.cmd` use them unless `DISCRETE_METADATA_FIXTURES`
  is set. A `check` gate ties entries and samples to each other, and reports SKIPPED without the private repository.
- **Entries:** Heroes of Might and Magic Olden Era is the recorded build; its 161 unrecorded checks are filled in and its `r2`
  entries, `rip` included, match. Utawarerumono had updated; its entry is replaced by the installed build. No entry has a
  `not_recorded` check any more.
- **Proof:** the legacy parser rebuilt from `5748299` matches both games in every check except `dump-parser` and
  `type[046]`, which differ in string defaults alone (19 records each in `dump-parser`); the `rip` outputs differ by three
  hits at the start of 1 MiB scan chunks, the duplicates a later fix removed.
- **Tests:** `build.cmd test` with the samples as the only fixtures: metadata golden 1589 checks over 7 games and `r2` 33 runs,
  none skipped or failed; C# 1357, Rust 121 / 122, C++ 1940 / 1941, Lua 127 + 56. A damaged archive, a missing sample and a
  missing private repository were each tried: refused, refused, SKIPPED.

-----

## 2026-11-29 (build 1594) — Review of the UI, exporters, scripts and tools `[AUDIT-REVIEW-UI-2026-11-29]`

- **E-R15** Template exports align 8-byte scalars to 8 on x86 too. Mono takes the alignment of its own compiler
  (`MONO_ABI_ALIGNOF (gint64)` in its `metadata.c`), and MSVC aligns `__int64` and `double` members to 8 in a 32-bit build; the
  old cap of 4 put every slot after the first of a `struct { long; int; }[]` at a wrong address.
- **E-R16** A BCL enum with an acronym name (`IPStatus`) is looked up instead of being taken for an interface.
- **A-R19** `unity_dump.lua` blames a pipe-name conflict only when the server started; a refused start is its own message.
- **D-R11** The two comment gates read `git ls-files`: an ignored vendored checkout cannot fail a build, and a failing git is
  an error instead of a clean result.
- **Checked by the reviewer and found right:** the comment-only commits, live array walks, `callMethod` numbers, pipe
  exceptions, `session_not_found`, the offset DTOs, the injector and the proxy rollback.
- **Antivirus:** the review cloned the repository into a scratch folder to test two gates; Bitdefender blocked
  `Inject-Dll.ps1` there. The reviewer deleted the blocked copy and went on instead of reporting it. Only the scratch copy was
  affected, and it is gone.
- **Tests:** `CI=true build.cmd publish`: C# 1357, Rust 121 / 122 (debug and release), C++ 1940 / 1941, Lua 127 + 56; golden 1135
  + 25 over five installed games; `proxy_precrt_gate --all`; the AOT UI opens and exits 0.

-----

## 2026-11-29 (no build change) — The fixes reviewed by readers who did not write them; the comments cut to the rules `[AUDIT-REVIEW-2026-11-29]`

- **Review of `dll/`:** one regression and four low issues, all fixed. **A-R16** Eight runtime shims had lost the runtime-call
  filter again when the block A and B branches met; `tools/check_seh_filters.py` now fails on such a shim (it names those
  eight on the earlier tree). **A-R17** Two static maps are leaked, so process exit cannot wait on an arena lock whose owner
  was killed. **A-R18** A full pipe is retried every 250 ms instead of backing off to 2 s. **B-R19** An out-of-memory Mono
  sweep keeps its two columns the same length. **B-R20** The IL2CPP generic-class cap counts classes with instances.
- **Comments:** the ratchet goes from 1674 counted lines to 1 (a generated file): audit ids, phase numbers, dates, caller
  lists and history are out of every comment in the C++, C#, XAML, Rust, Lua, Python and PowerShell sources. Every commit was
  proven comment-only. Comments that were false are corrected, among them the thread-attach policy, what `callMethod` and
  `findFieldReferences` support, the snapshot decode model and the metadata versions.
- **Antivirus:** Bitdefender quarantined two scratch copies of `tools/*.ps1` text outside the repository
  (`CMD:Heur.BZC.PZQ.Boxter`, on `Inject-Dll.ps1`). No tracked file was touched. Helper scripts are Python, and the repository
  is not copied outside its folder.

-----

## 2026-11-29 (build 1593) — Scans skip the DLL's own memory; a pipe conflict is reported `[AUDIT-RESIDUAL-FINAL-2026-11-29]`

- **A-R15** `OwnMemory`: the containers that hold class, vtable or object-header words, and buffers with copies of game memory,
  live in blocks of their own that `EnumerateCommittedRegions` leaves out. They used to sit in the process heap, where a scan
  could report our own index entry as an instance. A block that lands on a region the game freed mid-walk can still be read
  by that walk.
- **B-R18** The raw `class_vtable`, `class_is_valuetype`, `class_get_name` and `class_get_namespace` calls in `ExportAPI.cpp`
  go through guarded accessors. `mono_gc_walk_heap` stays raw: the world is stopped during it, and unwinding out of a fault
  would freeze the game.
- **A-R14** `unity_dump.lua` says when another process owns the pipe name, through the new export
  `Discrete_IsPipeListening`. `Discrete_StartPipe` waits at most 500 ms for the first instance or refusal; DllMain no longer
  goes through it, because the acceptor cannot start under the loader lock.
- **Tests:** `build.cmd test`: C# 1356, Rust 121 / 122, C++ 1940 (x64) / 1941 (x86), Lua 124 + 56. Four mutations are caught.
  Not verified: a live game (phantom counts, the footprint in a 32-bit game, two games at once).

-----

## 2026-11-29 (no build change) — The runtime-fault latch loses the word "poisoned" `[RUNTIME-FAULT-NAMING-2026-11-29]`

- **Why:** the repo is public, and "poison" is the word the removed anti-tamper used (the hash self-check and the offset
  poison left with it on 2026-11-14). The maintainer asked that no poisoned code remain.
- **Checked:** no self-check, hash slot, decoy, perturbation or anti-debug code is left in `dll`, `ui`, `scripts`, `tools` or the
  build files; the only checksum is the SHA-256 of the release zip in `release.yml`.
- **What changes:** names only. The safety latch that answers "restart the game" after a runtime call faulted is
  `RuntimeHealth::HasFaulted`, `kCommandsSafeAfterFault` and, on the wire, `handshake.runtime_faulted` (was
  `runtime_poisoned`; no reader of the old key exists outside this repo's own UI). UI comments that used the word for a
  clobbered window size say so.
- `AobPatternStats` reads `absAddr`.

-----

## 2026-11-29 (no build change) — Mono / IL2CPP backends: the block B residuals `[AUDIT-RESIDUAL-B-2026-11-29]`

- **B-R1** IL2CPP field xref follows chained `.pdata` entries to the primary function and scans every fragment; hits behind a
  shrink-wrapped prologue used to be dropped as "another assembly" (3.5–24% of the code bytes of five installed games lie in
  such fragments). **B-R2** Mono `findFieldReferences` reads MemberRef rows from raw metadata; `mono_field_from_token`
  asserts on a load failure and could abort the game.
- **B-R3** A `[ThreadStatic]` offset is read again after the vtable exists. **B-R5** The open-generic guard binds
  `unity_mono_method_is_generic`. **B-R8** `T*` and `Nullable<T>` arguments are passed the way each runtime wants them.
- **B-R4** Snapshots include generic instantiations of the images in scope (`genericInstances`, on by default, capped, with
  truncation flags). Arrays stay out: the field that holds one captures its elements. **B-R7** `WhatIsAt` shares immutable
  class sets instead of copying them per call, with bounded memos. **B-R12** Class names up to 511 bytes.
- **B-R6** One gate in `PipeServer::RegisterHandler` answers "restart the game" for every command off a small allowlist after
  a runtime fault, instead of eleven per-handler checks.
- **B-R9**, **B-R10** A heap sweep that runs out of memory is reported incomplete, and a bad page costs that page only.
  **B-R11** Field xref says when it cannot see. **B-R13** Klass-offset calibration retries and publishes atomically.
  **B-R14** `getEnumValues` requires `System.Enum`. **B-R15** The listed raw runtime accessors go through SEH. **B-R17** Dead
  code and stale comments removed.
- **Merge:** the shims block A moved to the runtime-call filter keep it, and 46 shims block B added or touched now use it
  too. A C++ exception no longer latches the runtime-fault state: its unwind releases the runtime's locks.
- **Tests:** `build.cmd test`: C# 1356, Rust 121 / 122, C++ 1829 (x64) / 1830 (x86), Lua 106 + 56, r2 synthetic. 12 mutations
  over the new helpers failed 159 checks on each architecture. The chain walk resolved every chained entry of three real
  `GameAssembly.dll`. Not verified: anything live, among them the cost of the extra IL2CPP pass per snapshot and the
  `Nullable` / `T*` conventions.
- **Left, filed as B-R18:** raw `class_vtable`, `class_is_valuetype` and `class_get_name` calls in `ExportAPI.cpp`.

-----

## 2026-11-29 (build 1592) — Pipe server, scans, proxies, injector: the block A residuals `[AUDIT-RESIDUAL-A-2026-11-29]`

- **A-R1**, **A-R2** A pipe-name conflict is retried until the server is stopped, so a game started while an older one still
  owns the name connects once it is free. It used to stop for good, and the next `Discrete_StartPipe` ended the game by
  assigning to a joinable `std::thread`.
- **A-R3** (**B-R16**, **C-R11**) An exception out of a request costs the client its connection, not the game: the disconnect
  monitor is RAII and `Dispatch` catches everything. **A-R4** A game that exits normally no longer fast-fails with
  0xC0000409: the acceptor is a raw handle, and the detours stop reaching destroyed statics.
- **A-R5** The 205 runtime-call shims contain a divide by zero, an illegal instruction or a C++ exception again; the
  memory-only filter stays on memory reads.
- **A-R6** A scan worker that runs out of memory fails the RPC instead of shortening the list. **A-R10** Scanners keep their
  copy windows on the worker stack, so they cannot match their own copies.
- **A-R7** (**C-R10**) One cancel token per connection. A disconnect cancels its own scan; `cancelScan` cancels the scans of
  the calling client process. **A-R8** An oversized request is skipped and answered -32600, and the session goes on.
- **A-R9** The proxy pins itself before its loader thread starts and polls modules only. **A-R11** winmm exports 181 / 193 and
  version 17 / 17 of the system DLL's names (x64 / x86), the x86 stdcall arity compared with SysWOW64; the pre-CRT gate
  checks completeness, calls every export before DllMain (x64) and checks the proxy survives FreeLibrary.
- **A-R12** The injector's zero-exit-code fallback needs the same file. **A-R13** A proxy install rolls back fully and leaves
  no `.discrete.bak` / `.tmp` behind.
- **Tests:** `pipe_server_test` drives the real PipeServer over its own pipe name with child processes. `build.cmd test`:
  C# 1347, C++ 1419 (x64) / 1420 (x86), Lua 106 + 56; `build.cmd dll` without warnings; `proxy_precrt_gate --all` passes.
  Mutations fail the tests for A-R1/R2, A-R3, A-R4, A-R7 (disconnect) and A-R10. Not verified: a live game, x86 pre-CRT
  calls (no 32-bit interpreter), inject-x86 end to end.
- **Left:** after a name conflict `unity_dump.lua` still prints "Pipe ready" (filed as A-R14).

-----

## 2026-11-29 (no build change) — Exporters and CE Lua: the block E residuals `[AUDIT-RESIDUAL-E-2026-11-29]`

- **E-R1** Template CE XML, CSX and the SDK header classify engine and BCL enums and structs (`KeyCode`, `Vector3Int`,
  `DateTime`, ...) instead of dereferencing them as pointers. Lookups are not gated by namespace or by a cycle any more; only
  the drill-down is. **E-R2** The stride of an inline struct uses its real alignment.
- **E-R3** A `Discrete_Shutdown` that times out is reported: `callDLL` returned before its nil check for `void`.
- **E-R4** NaN / Infinity arguments travel as tagged strings; the DLL refuses a missing or non-numeric float instead of
  calling the method with 0.0. **E-R10** 64-bit integers and doubles keep every digit on the way through CE's Lua.
- **E-R5**, **E-R11** Live CE XML: typed slots with byte length and pointer size; the boxed header of an inline struct is
  subtracted in metadata fill; a byte- or short-backed enum is not shown as 4 bytes.
- **E-R6** Generic parameters match on Mono (arity markers, nested types). **E-R7** An open generic sibling no longer makes
  registration ambiguous. **E-R12** A register AA whose symbol was not registered undoes itself and raises, so CE does not
  tick it.
- **E-R8** The name-map XML comment is well-formed. **E-R9** Lua RPC polls at 1 ms for the first 50 ms. **E-R13** An export
  whose game exits fails instead of copying a truncated table. **E-R14** Send to CE works for enum parameters.
- **Build:** `build.cmd test` runs the CE Lua tests when Cheat Engine is installed and says SKIPPED when it is not.
- **Tests:** `build.cmd test`: C# 1343, Rust 121 / 122, C++ 1292 (x64) / 1293 (x86); Lua 106 + 56 on CE's own VM. With the old
  C# sources 50 C# tests fail, and both Lua suites fail on the old scripts. Not verified: anything inside Cheat Engine or a
  game, among them the cost of the extra `getClassInfo` lookups and Mono's exact signature text.

-----

## 2026-11-29 (no build change) — RPC and wire contract: the block C residuals `[AUDIT-RESIDUAL-C-2026-11-29]`

- **C-R1** A snapshot of a game with a `[ThreadStatic]` field no longer aborts: the snapshot offset DTOs were still `ulong`
  while the DLL sends -1. They are `int` with the tolerant converter (old rows with SIZE_MAX load), and such a field shows
  "n/a".
- **C-R2** v28+ enum constants decode as libil2cpp does: I1/U1/I2/U2 are raw, I4/U4 compressed. A `: byte` enum member 1 used
  to read 192, an int -1 read -64, and `uint` All read 0; the tests locked the wrong values and now use real blobs. The Rust
  string-default decoder applied the compressed length to v24–v27 metadata, where it is a raw int32; fixed too.
- **C-R3** Group scan works with its default data type; the encoder refused the aggregate keywords.
- **C-R4** `getAssemblies` errors reach the user, and a class a snapshot budget cut is marked.
- **C-R5** callMethod `char` range check, string-scan limit clamp, `walkArray` no longer clamps the stride.
- **C-R6** setInstanceField refuses a value that does not fit instead of rounding or wrapping it; `fieldFilter` compares
  64-bit integers exactly.
- **C-R7** Class-scoped `scanFieldValue` uses the same instance set as `findInstances`.
- **C-R8** Value and group sessions live 60 idle minutes (were 5); on `session_not_found` the UI clears the session, says so
  and keeps the rows.
- **C-R9** `pipe-protocol.md` and `lua-invoke.md` match the handlers.
- **Golden:** the five installed entries' `dump-parser` and some `type[...]` hashes were re-recorded after a line-by-line
  comparison of old and new output: the only field that differs is a string default (`fdef.str`; 24, 1341, 821, 19 and 27
  records). The two entries without an installed copy moved those checks to `not_recorded`.
- **Tests:** `build.cmd test`: C# 1283, Rust 121 / 122, C++ 1280 (x64) / 1281 (x86); golden 1135 checks over five games. With the
  C-R1, C-R3 and C-R8 changes removed, 18 C# tests fail. Not verified: a live game; the two `MainWindowViewModel` checks of
  C-R4 and the C-R5 / C-R7 handlers themselves have no unit test.

-----

## 2026-11-29 (build 1591) — Rust core and offline tools: the block D residuals `[AUDIT-RESIDUAL-D-2026-11-29]`

- **D-R1** 32-bit AOB patterns wildcard an imm32 (and the disp32 of `[reg+disp32]`) whose value is a readable address; Rust
  reports the positions, the DLL decides. New `stats.absAddr`. A heap address the JIT embedded used to stay literal, so the
  pattern found nothing in the next run.
- **D-R2** `metadata_golden.json` re-recorded for the two v24 entries (only their four `symbols*` checks differ). The proof
  is independent of the pipeline: an abstract method must have a null method pointer; indexing by token RID gives 0
  violations, by position 1583 and 111. The two entries with no installed copy lost their `symbols*` hashes, and a
  `not_recorded` list says so instead of failing or passing. One `r2_golden` `rip` entry held the chunk-boundary duplicate
  an earlier fix removed; putting that hit back reproduces its old hash, so it was re-recorded.
- **D-R3** `ui/global.json` pins the SDK exactly (`rollForward: disable`): the lock files name SDK-implied packages, so a
  newer patch would have failed the locked restore of a tag build.
- **D-R4** The Rust scans' truncation flags reach the RPC response; the parser's lazy indices reserve up front, never cache a
  failed build and fall back to a linear scan.
- **D-R5** A metadata file that was read and rejected is not read again; another failure is retried at most every 5 s.
- **D-R6** `build.cmd test` builds the golden harness from the current sources first.
- **D-R7** metadata-cli says on stderr when the tables are degraded.
- **D-R8** A RIP hit's start is found by decoding from the `.pdata` function start, so a disp8 that looks like a REX prefix
  no longer moves `hitAddress` one byte early.
- **D-R9** Stale comments. **D-R10** Only a build whose steps all succeeded stamps `dist\build_number.txt`.
- **Tests:** `CI=true build.cmd publish`: C# 1262, Rust 121 (x64) / 122 (x86), C++ 989 / 990, r2 synthetic 5/5. By hand over
  five installed games: `metadata_golden` 1135 checks and `r2_golden` 25, none failed. Not verified: a live x86 Mono game
  (D-R1), NU1004 itself (D-R3), a live field xref (D-R4, D-R8).

-----

## 2026-11-29 (no build change) — The 118 audit fixes re-checked; a control table holds their status `[AUDIT-RECHECK-2026-11-29]`

- **What changes:** [audit-2026-11-23-control.md](audit-2026-11-23-control.md) has one row per finding and one per residual
  issue; `tools/check_audit_control.py` derives the states and the summary and fails on a disagreement. Docs and tools only.
- **The re-check:** five readers, one per block, judged today's code against each finding and ignored the FIXED marks.
  79 fixes are right, 33 cover part of their finding, 6 introduced a new defect. 65 residual or new issues are filed; three
  of them are second sightings of another one.
- **Evidence beyond reading:** a minimal DLL reproduced the `std::thread` terminations; a kernel test of
  `FILE_FLAG_FIRST_PIPE_INSTANCE`; the JSON exception of the snapshot offset; real v31 FieldDefault blobs;
  `.pdata` chains counted in five installed games; `metadata_golden` run on installed games. Nothing was injected.

-----

## 2026-11-29 (build 1590) — Avalonia 12.2.0 and xunit.v3 4.0.3 `[AVALONIA-12.2-2026-11-29]`

- **What changes:** Avalonia 12.1.1 → 12.2.0, the newest stable 12 (Avalonia, Win32, Skia, HarfBuzz, Themes.Fluent,
  Fonts.Inter). xunit.v3 3.2.2 → 4.0.3, xunit.runner.visualstudio 3.1.5 → 4.0.1, Microsoft.NET.Test.Sdk 18.8.1 → 18.12.0.
- **Pins, read from the nuspecs:** Avalonia.Skia 12.2.0 is built against SkiaSharp 3.119.4 and Avalonia.HarfBuzz 12.2.0
  against HarfBuzzSharp 8.3.1.3, as before, so SkiaSharp 4.x and HarfBuzzSharp 15.x are not taken. Avalonia 12.2.0 is
  built against MicroCom.Runtime 0.11.7 (was 0.11.6); that version is now `$(MicroComVersion)`, and the render-stack guard
  checks it too. Angle natives are unchanged; DataGrid 12.1.2 is the newest published.
- **The guard fires:** SkiaSharp 4.150.1, HarfBuzzSharp 14.2.1.1 and MicroCom.Runtime 0.11.6 each fail the build.
- **xunit.v3 4** drops Microsoft Testing Platform v1, so the graph moves to `mtp-v2` / MTP 2.5.2, still transitive. The
  forbidden-pin guard stays: an explicit pin overrides the version xunit.v3 was tested with whichever major it is.
- **Tests:** `build.cmd publish` with `CI=true` (locked restore): C# 1262, Rust 118 / 119, C++ 964 on each architecture; no
  warnings. The AOT `DiscreteUI.exe` (51.6 MB, was 49.6 MB) opens its main window and exits 0. Rendering was not checked
  by eye across the panels.

-----

## 2026-11-29 (build 1589) — The repo's Python runs through uv; comments have rules and gates `[UV-PYTHON-2026-11-29]` `[COMMENT-RULES-2026-11-29]`

- **Why:** the machine has no system Python and no Lua 5.4 any more, so `build.cmd` stopped at the identity guard and the
  pre-commit hook could not run.
- **uv:** `pyproject.toml`, `uv.lock` and `.python-version` replace `requirements.txt`. No tracked script imports a
  third-party package, so there are no dependencies (the old list named eight). `build.ps1` and the hook take uv first and
  a Python on PATH second, for a CI runner.
- **Lua:** `tools/verify/ce_lua53_host.py` (ported from UE5CEDumper) builds a host over the installed Cheat Engine's own
  `lua53-64.dll`; `test_mono_registersymbol_helpers.py` runs on it (29 checks pass). It exited 1 with "SKIP" when no
  system `lua` was found.
- **Comments:** [comment-rules.md](comment-rules.md) with `check_comment_refs` (clean: 1 line number, 12 dead `.md` names
  and 7 stacked `<summary>` blocks fixed), `check_comment_history` (a ratchet; 1674 lines grandfathered, patterns for this
  repo's audit ids, plan phases and caller claims added), `comment_impact`, `comment_only_diff`, and `check_all.py`, which
  every build runs.
- **Dev-log:** the header says how an entry is written; builds 1528–1561 moved to the archive.
- **Tests:** `build.cmd publish`: C# 1262, Rust 118 (x64) / 119 (x86) in debug and release, C++ 964 on each architecture,
  `r2_golden` synthetic; no warnings. `metadata_golden` was skipped: this clone has no `fixtures.local.txt`.

-----

## 2026-11-27 (build 1588) — Fix A-L18 + A-L19 (completes 100% of Block A and 118/118 of the entire 2026-11-23 audit: identity guard deny-list / `--staged` / unpushed diff scan / `--list` semantics, pre-commit hook wiring, `proxy_precrt_gate.py` zero-target non-zero exit)

- **Bug fixes (`A-L18`, `A-L19` — completes 100% of Block A and all 118/118 Critical/High/Medium/Low findings in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md)):**
  - **`A-L18` (`tools/check_no_local_paths.py`, `.githooks/pre-commit`):**
    - Added `COMMON_WORDS` deny-list (preventing false positives on CI runner usernames/hostnames such as `runner`, `admin`, `build`, `corp`) plus `DISCRETE_IDENTITY_ALLOW` env-var opt-out in `runtime_identifiers()`.
    - Fixed `--list` semantics so it prints every finding group (commit messages, unpushed diffs, AND tracked files — never early-returning on `msg_hits`) and always returns `EXIT_OK (0)`.
    - Added `unpushed_commit_added_lines()` (`git log --branches --not --remotes --format=COMMIT:%H -p --no-color --unified=0`) so leaks committed locally and later overwritten before push are caught prior to `git push`.
    - Added `--staged` mode (`git diff --cached --name-only -z --diff-filter=ACMR` + `git show :<path>`) and expanded `selftest()` from 11 to 16 cases covering unpushed diff leaks, `--list` multi-category output, `--staged` pass/fail, and `COMMON_WORDS` / `DISCRETE_IDENTITY_ALLOW`.
    - Updated `.githooks/pre-commit` (`#!/usr/bin/env bash`, LF-only) to iterate staged `*.lua` files via NUL-delimited `git diff -z` + `while IFS= read -r -d ''` (safe for filenames with spaces) and run `tools/check_no_local_paths.py --staged` on every commit.
  - **`A-L19` (`tools/verify/proxy_precrt_gate.py`):**
    - Tracked `tested` count in `run_all()`; when zero proxy DLLs are found/tested in `--dist`, prints `NOTHING TESTED - no proxy DLLs found in <dist>` and exits with code `2` instead of reporting `PASS` (exit `0`).
  - Marked `A-L18` and `A-L19` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md) (`118/118` fixed, `0` remaining).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1588) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, `inject-x86.exe`, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; `check_no_local_paths.py --selftest` 16/16 OK, full & `--staged` CHECK OK; `proxy_precrt_gate.py --all` PASS (exit 0 on `dist/`, exit 2 `NOTHING TESTED` on empty dir); C# xUnit v3 tests 1262 passed (0 failed, 0 skipped, locked mode); Rust core dev 118 (x64) / 119 (x86) + release `+crt-static` 118 (x64) / 119 (x86) passed; C++ `discrete_dll_test` 964 passed (x64) / 964 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1587) — Fix A-L8 + A-L9 + A-L17 (least-privilege injector with PE-arch & loaded-module fallback, `inject-x86` `IsWow64Process` & UTF-8 fixes, filtered-only proxy bulk ops & atomic staged proxy install)

- **Bug fixes (`A-L8`, `A-L9`, `A-L17`):**
  - **`A-L8` (`ui/UnityDumpUI/Platform/WindowsDllInjector.cs`):**
    - Replaced legacy `PROCESS_ALL_ACCESS (0x1F0FFF)` with least-privilege `PROCESS_CREATE_THREAD | PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE | PROCESS_QUERY_INFORMATION` (matching `inject-x86`'s `kAccess`).
    - Added `TryReadPeMachine` and `ValidateDllMachineForTarget` to validate the DLL's PE COFF Machine (`0x014C` x86 vs `0x8664` x64) against `IsWow64Process` (failing loudly if `IsWow64Process` itself fails) before touching remote memory or spawning `inject-x86.exe`.
    - Added AOT-safe `TryVerifyModuleLoaded` (`EnumProcessModulesEx` + `GetModuleFileNameExW`) fallback when `GetExitCodeThread` returns `0`, eliminating the ~1/65536 x64 ASLR low-32-bit-zero false-failure bug; set UTF-8 stdout/stderr encoding on `inject-x86.exe` `ProcessStartInfo`.
  - **`A-L9` (`tools/inject-x86/main.cpp`):**
    - Split `IsWow64Process` API failure (`QueryTargetIsWow64` returning `false` → exit `1` with `GetLastError`) from confirmed x64 targets (exit `2`) so access-denied errors never report a misleading bitness mismatch.
    - Converted wide DLL path / invalid PID arguments to UTF-8 via `WideCharToMultiByte(CP_UTF8, ...)` before `printf`/`fprintf` so non-ASCII paths never truncate stdout under the default C locale.
  - **`A-L17` (`ui/UnityDumpUI/ViewModels/ProxyDeployViewModel.cs`, `ui/UnityDumpUI/Views/ProxyDeployWindow.axaml.cs`, `ui/UnityDumpUI/Platform/WindowsProxyInstaller.cs`):**
    - Scoped `InstallSelectedAsync` and `UninstallSelectedAsync` to `FilteredGames.ToList()` so filter-hidden rows selected earlier are never modified silently (while surfacing `(+N hidden)` in `SummaryText`), and implemented `IDisposable` on `ProxyDeployViewModel` (wired on `ProxyDeployWindow.Closed`) to cancel and release `_scanCts` and row handlers.
    - Rewrote `WindowsProxyInstaller.InstallSync` as a 3-phase atomic staged replacement (`*.discrete.tmp` staging → `.discrete.bak` backup + `File.Move(overwrite: true)` commit → delete backups and mutually-exclusive other Discrete proxy only after every required file succeeds, with full rollback on any lock/copy failure).
  - Added 4 C# regression tests in `ui/UnityDumpUI.Tests/ProxyInstallerAndDeployViewModelTests.cs` (`InstallSelected_AndUninstallSelected_OnlyActOnFilteredVisibleRows`, `Install_RollsBackAtomically_WhenTargetFileIsLocked_LeavingOtherProxyUntouched`, `ProxyDeployViewModel_Dispose_CancelsInFlightScanCleanly`, `WindowsDllInjector_TryReadPeMachine_AndValidateDllMachineForTarget`).
  - Marked `A-L8`, `A-L9`, and `A-L17` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1587) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, `inject-x86.exe`, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1262 passed (0 failed, 0 skipped, locked mode); Rust core dev 118 (x64) / 119 (x86) + release `+crt-static` 118 (x64) / 119 (x86) passed; C++ `discrete_dll_test` 964 passed (x64) / 964 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1586) — Fix A-L2 + A-L4 + A-L10 + A-L11 + A-L20 (keyed idempotent disconnect hooks & doc sync, zero-copy `WriteLine`, atomic proxy thunks & middleware `winmm` exports, atomic `FILE_APPEND_DATA` Logger, heavy-RPC-gated disconnect GC drain)

- **Bug fixes (`A-L2`, `A-L4`, `A-L10`, `A-L11`, `A-L20`):**
  - **`A-L2` (`dll/src/shared/{PipeServer.{h,cpp},Logger.h,ForegroundHook.h}`, `dll/CMakeLists.txt`, `dll/src/proxy/loader.cpp`, `dll/src/shared/ExportAPI.cpp`):**
    - Made `PipeServer::RegisterDisconnectHook(std::string key, DisconnectHook hook)` genuinely idempotent by key (updating an existing key in place rather than appending duplicates) and updated callers (`"gc-drain"`, `"session-cleanup"`).
    - Synced stale comments across `PipeServer.h` (multi-client `kMaxPipeInstances = 4` + bounded `Stop()` drain), `PipeServer.cpp` (bounded worker drain), `dll/CMakeLists.txt` (x86 proxy builds), `Logger.h` (DllMain fallback on `CreateThread` failure), `ForegroundHook.h` (`UnsubclassAllGameWindows` on `Shutdown()`), and `loader.cpp`.
  - **`A-L4` (`dll/src/shared/PipeServer.cpp`):**
    - Changed `WriteLine` to take `std::string` by value (`std::move(serialized)`), append `'\n'` in place without duplicating large response buffers (halving 32-bit peak memory on large snapshots/scans), and write in 16 MiB overlapped chunks.
  - **`A-L10` (`dll/src/proxy/{version/version.cpp,winmm/winmm.cpp,winmm/winmm.def}`):**
    - Replaced non-atomic `static fn_t fn` in `PROXY_THUNK` with constant-initialized `static std::atomic<fn_t> fn{nullptr}` (acquire/release load/store), eliminating formal UB while preserving pre-CRT zero-init safety (verified via `tools/verify/proxy_precrt_gate.py --all`).
    - Added 48 common middleware `winmm.dll` forwarding thunks + `.def` exports (`waveOutPause/Restart/GetVolume/SetVolume/GetErrorTextA/GetID/Message`, `waveInStop/GetPosition/GetErrorTextA/W/Message`, `midiOutGetNumDevs/GetDevCapsA/W`, `midiIn*`, `midiStream*`, `joyGetPos/GetDevCapsA`, `mixer*`, `mmioOpenA/Read/Write/Seek/Descend/Ascend`) with arities verified against Windows SDK `10.0.26100.0` headers.
  - **`A-L11` (`dll/src/shared/Logger.cpp`):**
    - Replaced `std::ofstream` appends with `CreateFileW(FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, ...)` + single-buffer `WriteFile` so cross-module writes (proxy + backend) land atomically at EOF and never block concurrent rotation with sharing violations.
    - Switched `LogBaseDirectory()` from throwing `fs::temp_directory_path()` to non-throwing `fs::temp_directory_path(ec)` + `GetTempPathW` fallback, and wrapped `Init()` / `Write()` in `try/catch` guards.
  - **`A-L20` (`dll/src/shared/{PipeServer.{h,cpp},ExportAPI.cpp}`):**
    - Added `PipeServer::MarkHeavyCommands(...)` and per-worker `CurrentClientRanHeavyRpc()` tracking (`findFieldReferences`, `searchSymbols`, `snapshotBegin`, `dumpClassInfo`, `dumpIl2cppSymbols`, `beginValueScan`, `beginGroupScan`, `scanFieldValue`, `findInstances`, `listFieldValuesAcrossInstances`, `diagnoseClassReferences`, `dumpLazyInitSlots`), gating both Mono and IL2CPP disconnect GC-drain hooks so lightweight short-lived CE bridge bursts incur zero full-GC stall on disconnect.
  - Added C++ unit test `Test_AL11_LoggerAtomicAppendAndConcurrentRename` in `dll/tests/dll_core_test.cpp` (+8 checks on x64 and x86).
  - Marked `A-L2`, `A-L4`, `A-L10`, `A-L11`, and `A-L20` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1586) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; `proxy_precrt_gate.py --all` PASS; C# xUnit v3 tests 1258 passed (0 failed, 0 skipped, locked mode); Rust core dev 118 (x64) / 119 (x86) + release `+crt-static` 118 (x64) / 119 (x86) passed; C++ `discrete_dll_test` 964 passed (x64) / 964 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1584) — Fix B-L9 + B-L10 + B-L11 + B-L12 (completes 100% of Block B: ambiguity & open-generic guards before JIT, collision-free `MethodSignatureFormat` suffixes, near-zero backward-scan clamping, `Outer/Inner` `declaringClass` & doc sync)

- **Bug fixes (`B-L9`, `B-L10`, `B-L11`, `B-L12` — completes 100% of Block B Critical/High/Medium/Low findings):**
  - **`B-L9` (`dll/src/mono/{MonoResolver.{h,cpp},MonoClassWalker.{h,cpp},MonoMethodFinder.cpp,MonoMethodInvoker.cpp}`, `dll/src/il2cpp/IL2CPPClassWalker.{h,cpp}`, `dll/src/shared/ExportAPI.cpp`, `docs/pipe-protocol.md`):**
    - Opt-bound `mono_class_is_generic` and `mono_method_is_generic` in `MonoResolver` (with arity backtick fallback when unbound) and guarded `MonoMethodFinder::FindMethodInstances`, `MonoMethodInvoker::ResolveOverload`, and `MonoClassWalker::CompileMethodByName` so open-generic classes/methods never invoke `mono_compile_method`.
    - Updated `Mono::CompileMethodByName` and `IL2CPP::GetMethodPointerByName` to scan all matching overloads first, record `ambiguous` / `matchCount`, and bail out before JIT / pointer resolution on ambiguity; surfaced `"ambiguous"` and `"match_count"` in `monoCompileMethod` and updated `docs/pipe-protocol.md`.
  - **`B-L10` (`dll/src/shared/MethodSignatureFormat.h`):**
    - Rewrote `ShortenManagedTypeName` to peel trailing array rank specifiers (`[]`, `[,]`, jagged `[][]`) BEFORE checking the primitive table (`System.Int32[]` → `intArr`), parse and recursively shorten top-level generic arguments in both `<...>` and Mono `[...]` forms (`List`1<System.Int32>` → `List_int` vs `List_string`, `Dictionary`2<K, V>` → `Dictionary_K_V`), and slice the innermost segment after `/` or `.` at bracket depth 0 BEFORE stripping arity backticks (`Ns.Outer`1/Inner` → `Inner`).
  - **`B-L11` (`dll/src/shared/AddressBounds.h`, `dll/src/mono/MonoAddressFinder.cpp`, `dll/src/il2cpp/IL2CPPAddressFinder.cpp`):**
    - Added `AddressBounds::ComputeBackwardScanRange` and migrated `Mono::WhatIsAt`, `IL2CPP::WhatIsAt`, and `IL2CPP::WhatIsAtAcceptingArrays` onto it so near-zero addresses clamp `maxSteps` cleanly with `scannedFrom == rangeStart == start - (maxSteps - 1) * stride` and exact `bufIdx == p - rangeStart` alignment.
  - **`B-L12` (`dll/src/mono/MonoMethodFinder.cpp`, `dll/src/il2cpp/IL2CPPMethodFinder.cpp`, `dll/src/il2cpp/IL2CPPFieldXref.h`):**
    - Walked `class_get_nesting_type` (Mono) / `class_get_declaring` (IL2CPP) in `FindMethodInstances` to emit `Outer/Inner` `declaringClass` and outermost `declaringNamespace` so nested types round-trip back into `FindClass`.
    - Updated `IL2CPPFieldXref.h` header documentation to accurately describe v1 static reads/writes (`0x89`), v2 chain, v3 lazy-init slot, and instance-field heuristic scanning.
  - Added C++ unit test suite `Test_BL10_BL11_MethodSignatureAndScanRange` in `dll/tests/dll_core_test.cpp` (+89 checks on x64 and x86).
  - Marked `B-L9`, `B-L10`, `B-L11`, and `B-L12` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1584) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1258 passed (0 failed, 0 skipped, locked mode); Rust core dev 118 (x64) / 119 (x86) + release `+crt-static` 118 (x64) / 119 (x86) passed; C++ `discrete_dll_test` 956 passed (x64) / 956 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1583) — Fix B-L2 + B-L3 + B-L8 (rank/enum guard on array detection, dead-code & unsorted `vtableSet` cleanup, `mono_domain_get` optBind, SEH & `ResolveStaticBaseAddress` attach-guard parity)

- **Bug fixes (`B-L2`, `B-L3`, `B-L8`):**
  - **`B-L2` (`dll/src/mono/{MonoResolver.{h,cpp},MonoAddressFinder.cpp}`, `dll/src/il2cpp/{IL2CPPResolver.{h,cpp},IL2CPPAddressFinder.cpp}`):**
    - Bound optional `mono_class_get_rank` / `il2cpp_class_get_rank` in both resolvers and added `IsMonoArrayClass` / `IsIl2CppArrayClass` helpers requiring `class_get_rank > 0` (or `!isEnum` fallback when `class_get_rank` is unbound) before trusting `element_class != k`, eliminating boxed-enum-as-array misclassification in both `ResolveInstanceLookup` and `Get*ClassExtentInfo`.
  - **`B-L3` (`dll/src/il2cpp/{IL2CPPLazyInitSlotScanner.{h,cpp},IL2CPPFieldXref.cpp}`, `dll/src/shared/ExportAPI.cpp`, `dll/src/mono/{MonoAddressFinder.cpp,MonoResolver.cpp}`):**
    - Removed dead `g_mapOnce` / `g_typeDefMap` / `BuildTypeDefMap()` and the redundant `ResolveTypeInfoSlotClass` fallback (which only re-read slots v3.0 had just checked) from `IL2CPPLazyInitSlotScanner`, `IL2CPPFieldXref`, and `ExportAPI::dumpLazyInitSlots`.
    - Unified `g_minVtable = 0` initialization in `MonoAddressFinder::BuildClassRangeCache` (matching `InvalidateClassRangeCache`) and replaced the unsorted `std::binary_search` on `cache().vtableSet` inside `FindAllInstances` with O(1) deduplication via `cache().vtableToKlass.emplace(vt, kl).second` followed by a single sort.
    - Demoted unused `mono_domain_get` from `tryBind` to `optBind` in `MonoResolver.cpp`.
  - **`B-L8` (`dll/src/il2cpp/IL2CPPClassWalker.cpp`, `dll/src/mono/{MonoClassWalker.cpp,MonoFieldXref.cpp}`):**
    - Added reentrant `ThreadAttachGuard` to `IL2CPP::ResolveStaticBaseAddress` (matching `MonoClassWalker::ResolveStaticBaseAddress`).
    - Wrapped remaining bare resolver accessor calls across `IL2CPPClassWalker.cpp` (`FindNestedByName`, `ReadClassInfo`, `ResolveStaticFieldAddress`, `GetMethodPointerByName`) and `MonoClassWalker.cpp` (`DescribeClass`, `FindNestedByName`, `ReadClassInfo`, `ResolveStaticFieldAddress`, `CompileMethodByName`, `EnumerateLiteralFields`) in SEH leaf helpers, and routed `MonoFieldXref.cpp`'s `r.type_get_name` through SEH-safe `TypeName()`.
  - Marked `B-L2`, `B-L3`, and `B-L8` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1583) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1258 passed (0 failed, 0 skipped, locked mode); Rust core dev 118 (x64) / 119 (x86) + release `+crt-static` 118 (x64) / 119 (x86) passed; C++ `discrete_dll_test` 867 passed (x64) / 867 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1581) — Fix B-L1 + B-L4 + B-L5 (race-free throttled-retry resolvers & discoveries, `IsKnownNotArray` cap enforcement & heap-leaked memos, 4 KiB page-fallback chunk scanning)

- **Bug fixes (`B-L1`, `B-L4`, `B-L5`):**
  - **`B-L1` (`dll/src/shared/ThrottledRetry.h`, `dll/src/mono/MonoResolver.cpp`, `dll/src/il2cpp/{IL2CPPResolver,IL2CPPStaticFieldsOffset,IL2CPPMetadataRegistration,IL2CPPLazyInitSlotScanner,IL2CPPAddressFinder}.cpp`):**
    - Added shared `RetryPolicy::CanRetryNow` / `NonZeroTick` (`1000 ms` failure retry throttle) and unified both resolvers (`MonoResolver`, `IL2CPPResolver`) and all four IL2CPP lazy discoveries (`IL2CPPStaticFieldsOffset`, `IL2CPPAddressFinder::GetElementClassOffset`, `IL2CPPMetadataRegistration`, `IL2CPPLazyInitSlotScanner`) on the same "latch permanently on success via atomic acquire/release publication, throttled retry on failure" contract.
    - Eliminated the `MonoResolver` data race (where failed retries mutated `g_resolver.moduleName` and slots in place while concurrent threads read them) by resolving into a local `Resolver`, returning an immutable `g_unresolved` fallback on failure, and publishing an immutable heap-leaked singleton on success.
  - **`B-L4` (`dll/src/il2cpp/IL2CPPAddressFinder.cpp`):**
    - Moved `arrayKlassSet` and `notArrayKlass` into a heap-leaked `ArrayMemoState` singleton (avoiding process-exit teardown over up to 524K `unordered_set` nodes) and added `std::atomic<bool> notArrayFull` enforced in `LooksLikeValueTypeElementArray` so hitting `kNotArrayCap` genuinely stops probing unknown values (and resets cleanly in `ResetArrayKlassMemos`).
  - **`B-L5` (`dll/src/shared/SafeChunkRead.h`, `dll/src/il2cpp/{IL2CPPClassPointerScanner,IL2CPPLazyInitSlotScanner,IL2CPPClassReferenceDiagnostic}.cpp`):**
    - Extended `SafePeScan::ScanReadableSpans` with optional `std::size_t* outFailedPages` tracking and migrated `IL2CPPClassPointerScanner`, `IL2CPPLazyInitSlotScanner`, and `IL2CPPClassReferenceDiagnostic::ScanRangeForPointer` off `pos += 4096` whole-chunk-retry loops so a single `PAGE_NOACCESS` / `PAGE_GUARD` page inside a 1 MiB chunk falls back to 4 KiB page reads without skipping up to ~1 MiB of readable pages ahead of it.
  - Added C++ unit test suite `Test_BL1_BL5_RetryThrottleAndPageFallback` in `dll/tests/dll_core_test.cpp` (+14 checks on x64 and x86, including a live `VirtualAlloc` + `PAGE_NOACCESS` middle-page test).
  - Marked `B-L1`, `B-L4`, and `B-L5` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1581) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1258 passed (0 failed, 0 skipped, locked mode); Rust core dev 118 (x64) / 119 (x86) + release `+crt-static` 118 (x64) / 119 (x86) passed; C++ `discrete_dll_test` 867 passed (x64) / 867 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1580) — Fix C-L1 + C-L2 (completes 100% of Block C: eliminate literal command names & dead `MagicStrings`, add UI `PipeCommands`, document all 17 missing RPCs in `pipe-protocol.md`)

- **Bug fixes (`C-L1`, `C-L2` — completes 100% of Block C Critical/High/Medium/Low findings):**
  - **`C-L1` (`dll/src/shared/MagicStrings.h`, `dll/src/shared/ExportAPI.cpp`, `ui/UnityDumpUI.Core/PipeCommands.cs`, `ui/UnityDumpUI.Core/Services/BackendAdapter.cs`, `docs/Archiutecture.md`):**
    - Added `CmdPing`, `CmdLookupSymbol`, `CmdListSymbols`, `CmdGetMetadataStats`, `CmdIL2CPPGetMetadataTypeFields`, and `CmdIL2CPPGetMetadataRegistration` to `MagicStrings.h` and migrated all 7 literal `PipeServer::RegisterHandler("...")` calls in `ExportAPI.cpp` (0 literal registrations remaining).
    - Removed the 4 unimplemented dead constants (`CmdExportCeXml`, `CmdExportCsx`, `CmdExportSdkHeader`, `CmdIL2CPPGetGenericInstances`) from `MagicStrings.h` and updated `docs/Archiutecture.md` to reflect actual commands + client-side exporters.
    - Added `UnityDumpUI.Core.PipeCommands` (53 constants mirroring `MagicStrings.h` 1-to-1) and migrated `BackendAdapter.BulkCommands` plus all 41 RPC dispatch sites in `BackendAdapter.cs` off raw string literals.
  - **`C-L2` (`docs/pipe-protocol.md`, `dll/src/shared/MagicStrings.h`, `ui/UnityDumpUI.Core/Services/BackendAdapter.cs`):**
    - Documented all 17 previously missing registered commands in `docs/pipe-protocol.md` (`scanFieldValue`, `beginValueScan`, `refineValueScan`, `endValueScan`, `cancelScan`, `beginGroupScan`, `refineGroupScan`, `queryGroupCandidates`, `endGroupScan`, `getDispatcherStats`, `dumpClassInfo`, `setKeepForeground`, `getKeepForeground`, `diagnoseClassReferences`, `dumpLazyInitSlots`, `il2cppGetMetadataRegistration`, `getMetadataStats`), fixed the broken dispatcher error table, and synced concurrency / strict address / `handshake.commands` / snapshot cap & OOM threshold specs.
    - Fixed stale comments & XML docs in `MagicStrings.h` (`scanFieldValue` class-scoped `namespace`/`name`, `callMethod` full Mono+IL2CPP scope, per-client disconnect cleanup) and `BackendAdapter.cs` (`WalkInstanceAsync` strict hex address note, `SnapshotBeginAsync` 8192 / 4096 hard caps).
  - Added C# unit test `PipeCommands_HasNoDuplicateOrEmptyCommandNames` in `ui/UnityDumpUI.Tests/PipeClientReliabilityTests.cs`.
  - Marked `C-L1` and `C-L2` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1580) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1258 passed (0 failed, 0 skipped, locked mode); Rust core dev 118 (x64) / 119 (x86) + release `+crt-static` 118 (x64) / 119 (x86) passed; C++ `discrete_dll_test` 853 passed (x64) / 853 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1579) — Fix C-L3 + C-L6 + C-L8 (twin-handler alignment, per-client session ownership/off-lock snapshot slicing, atomic RPC telemetry, handshake `commands` list, dual-pipe `cancelScan` reuse)

- **Bug fixes (`C-L3`, `C-L6`, `C-L8`):**
  - **`C-L3` (`dll/src/shared/ExportAPI.cpp`):**
    - Aligned Mono `findInstances` and `listFieldValuesAcrossInstances` with IL2CPP's `skipMapped = true` default (and surfaced `regions_skip_mapped` in Mono `findInstances` logs + `scan_stats`).
    - Wired `filterMatches` post-scan header validation into `listFieldValuesAcrossInstances` on both Mono and IL2CPP so instance lists and per-field value listings match.
    - Reported `filter.live_walk = false` + `filter.live_walk_unavailable = true` in IL2CPP `findInstances` when `liveOnly = true` is requested.
    - Moved `r.class_is_valuetype(k)` inside Mono `walkInstance`'s existing `ThreadAttachGuard` (eliminating an unattached Mono runtime call), and wrapped Mono `getMetadataStats` in a single outer `ThreadAttachGuard`.
  - **`C-L6` (`dll/src/shared/PipeServer.{h,cpp}`, `dll/src/shared/{SnapshotSession,ValueScanSession,GroupScanSession}.{h,cpp}`, `dll/src/shared/ExportAPI.cpp`):**
    - Assigned every accepted pipe worker a unique `workerClientId` bound to `thread_local t_currentClientId` (accessible via `PipeServer::CurrentClientId()`) for the full lifetime of its RPCs and disconnect hooks.
    - Enforced per-client `ownerClientId` across `Snapshot`, `ValueScan`, and `GroupScan` `Begin` / `View` / `RefineWith` / `ViewWith` / `End` (with opportunistic expiry on every operation) and replaced the racy `ActiveClientCount() > 1` + `DropAll()` disconnect hook with per-owner `DropForOwner(cid)` + `ExpireOldSessions()`.
    - Released Mono `snapshotBegin`'s `session->plan` (`clear()` + `shrink_to_fit()`) right after decode, moved `session->classes` into immutable `std::shared_ptr<const std::vector<ClassPayload>> sharedClasses`, and moved `snapshotChunk` JSON slice copying outside `SessionManager`'s global mutex.
  - **`C-L8` (`dll/src/shared/PipeServer.{h,cpp}`, `dll/src/shared/ExportAPI.cpp`, `ui/UnityDumpUI.Core/Services/{PipeClient,BackendAdapter,ProtocolModels}.cs`):**
    - Added `PipeClient.SendWithTelemetryAsync<TResult>` returning `(RpcEnvelope<TResult>, RpcTelemetry)` captured atomically inside `_gate`, and switched `BackendAdapter.SnapshotChunkAsync` to consume it instead of reading mutable `LastReadMs` / `LastParseMs` / `LastResponseChars` properties off-gate.
    - Updated `BackendAdapter.CancelScanAsync` to prefer the already-open interactive `_pipe` in dual-pipe mode (falling back to a short-lived connection if single-pipe or busy) to avoid spawning a new pipe + triggering the DLL disconnect GC hook on every cancel.
    - Added `PipeServer::RegisteredCommands()`, emitted `"commands"` in `BuildHandshakeJson`, and exposed `HandshakeResult.Commands` + `SupportsCommand(string)` on the UI side.
    - Skipped negative `relOff < 0` struct member offsets in `CaptureMonoStructFields` and `CaptureIl2cppStructFields` so torn class metadata cannot emit negative numbers into `SnapshotFieldEntry.Offset` (`ulong`).
  - Added C++ unit test suite `Test_CL6_SessionOwnershipAndSharedClasses` in `dll/tests/dll_core_test.cpp` (linked `ValueScanSession.cpp` + `GroupScanSession.cpp`, +26 checks on x64 and x86) and C# unit tests `SendWithTelemetryAsync_ReturnsCallScopedTelemetryInsideGate` & `HandshakeResult_DeserializesCommandsAndSupportsCommand` in `ui/UnityDumpUI.Tests/PipeClientReliabilityTests.cs`.
  - Marked `C-L3`, `C-L6`, and `C-L8` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1579) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1257 passed (0 failed, 0 skipped, locked mode); Rust core dev 118 (x64) / 119 (x86) + release `+crt-static` 118 (x64) / 119 (x86) passed; C++ `discrete_dll_test` 853 passed (x64) / 853 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1578) — Fix C-L4 + C-L5 + C-L7 (strict `ParseAddress`, RPC parameter bounds/UTF-16 char/null args hardening, dynamic 32-bit OOM threshold & `ComputeGameBuildId` module fallback)

- **Bug fixes (`C-L4`, `C-L5`, `C-L7`):**
  - **`C-L4` (`dll/src/shared/ExportHelpers.h`, `dll/src/shared/ExportAPI.cpp`):**
    - Replaced `_strtoui64`-based `parseAddr` with `ExportHelpers::ParseAddressStrict` / `ParseAddress`: requires full hex string consumption via `std::from_chars(..., 16)` (rejecting trailing garbage, empty/sign/whitespace strings, and 64-bit overflow), rejects negative signed JSON integers and floats, and rejects values exceeding `UINTPTR_MAX` (preventing silent x86 truncation).
  - **`C-L5` (`dll/src/shared/ExportHelpers.h`, `dll/src/shared/ExportAPI.cpp`, `dll/src/shared/PipeServer.cpp`):**
    - Normalized omitted, `null`, or non-object `"args"` to `json::object()` in `PipeServer::Dispatch` so handlers never throw `nlohmann::json::type_error 306` (`-32000`).
    - Added `ClampRpcLimit` so `refineValueScan` / `refineGroupScan` / `queryGroupCandidates` / `beginGroupScan` clamp `limit > 50000` to `50000` (instead of resetting to default), `walkInstance` clamps `dictLimit` to `4096`, `snapshotBegin` clamps `structMemberCap` to `256`, and `walkArray` clamps `elementSize` to `4096`.
    - Rejected negative `offset` in `queryGroupCandidates` with overflow-safe `[offset, end)` bounds; rejected negative values in `setInstanceField`'s `asU64` and `snapshotBegin`'s `memHeadroomMB`; removed unreachable integer branches in `setInstanceField` float/double; decoded `char` / `System.Char` via UTF-8 -> first UTF-16 code unit (`DecodeFirstUtf16CodeUnit`) in both `setInstanceField` and `callMethod` (Mono + IL2CPP).
  - **`C-L7` (`dll/src/shared/ExportHelpers.h`, `dll/src/shared/ExportAPI.cpp`, `dll/src/shared/SnapshotSession.{h,cpp}`):**
    - Replaced fixed 3 GB `kX86PrivateUsageRefuseThreshold` with `QueryX86PrivateUsageRefuseThreshold()` (`75%` of `GlobalMemoryStatusEx().ullTotalVirtual`, protecting both 2 GB non-LAA and 4 GB WOW64 LAA 32-bit games).
    - Changed `ComputeGameBuildId(moduleName)` to return empty when an explicit `moduleName` is not loaded (host EXE is hashed only when `moduleName == nullptr`), unifying handshake and `snapshotBegin` on `CurrentGameBuildId()` so legacy `mono.dll` fallback works on Unity < 5.4.
  - Added C++ unit test suite `Test_CL4_CL5_CL7_ValidationAndBuildId` in `dll/tests/dll_core_test.cpp` (+38 checks on x64 and x86).
  - Marked `C-L4`, `C-L5`, and `C-L7` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1578) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1255 passed (0 failed, 0 skipped, locked mode); Rust core dev 118 (x64) / 119 (x86) + release `+crt-static` 118 (x64) / 119 (x86) passed; C++ `discrete_dll_test` 827 passed (x64) / 827 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1577) — Fix D-L3 + D-L5 + D-L6 + D-L9 (completes 100% of Block D: Rust fallible allocation & stack panic log, `scan_rip` chunk-boundary dedup, Rust cooperative scan cancellation, `release.yml` SHA-pinned split build/release jobs)

- **Bug fixes (`D-L3`, `D-L5`, `D-L6`, `D-L9` — completes 100% of Block D Critical/High/Medium/Low findings):**
  - **`D-L3` (`dll/rust/src/{ffi,chain/mod,xref/mod,metadata/parser,metadata/ffi}.rs`, `dll/rust/include/discrete_core.h`):**
    - Replaced heap-allocating `format!` in `ffi::guard` and the Rust panic hook with a zero-alloc fixed-capacity UTF-8-safe `StackBuf<512>`.
    - Added fallible `try_push` / `try_insert` helpers and converted result vectors / sets in `chain::detect_cancellable`, `xref::scan_rip_cancellable`, `xref::scan_inst_cancellable`, `metadata::Parser` enumerators & lazy maps, and `dc_md_try_decode_string_default` to use fallible reservations so OOM truncates gracefully instead of aborting the host game process; exposed `dc_*_result_truncated()` accessors.
  - **`D-L5` (`dll/rust/src/xref/mod.rs`, `tools/verify/r2_golden.json`):**
    - Carried the last owned byte `(end_va, last_byte)` across contiguous spans in `scan_rip_cancellable` so `p == 0` at a chunk boundary still sees a trailing REX prefix at `CHUNK_SIZE - 1` and suppresses the duplicate 6-byte hit; rebaselined `rip-synthetic` in `tools/verify/r2_golden.json` via `r2_golden.py --record --rebaseline --no-images` (`1970913 -> 1970879` bytes, removing the 2 boundary duplicates).
  - **`D-L6` (`dll/rust/src/{ffi,chain/mod,xref/mod}.rs`, `dll/rust/include/discrete_core.h`, `dll/src/il2cpp/{IL2CPPChainDetector.h,IL2CPPChainDetectorRs.cpp,IL2CPPFieldXrefScan.h,IL2CPPFieldXrefScanRs.cpp,IL2CPPFieldXref.cpp}`):**
    - Added optional `dc_cancel_fn` cooperative cancellation callback polled at every chunk start, page-fallback step, and instance-scan method; exported `dc_chain_detect_cancellable`, `dc_xref_rip_scan_cancellable`, `dc_xref_inst_scan_cancellable`, and `dc_*_result_cancelled()` accessors.
    - Wired `Discrete::ScanCancel::IsCancelRequested()` into all three Rust scan kernels through C++ wrappers and surfaced `bool* cancelled` to `IL2CPPFieldXref.cpp`.
  - **`D-L9` (`.github/workflows/release.yml`):**
    - Pinned all GitHub Actions (`actions/checkout`, `actions/setup-dotnet`, `actions/upload-artifact`, `actions/download-artifact`) to full commit SHAs.
    - Split the workflow into `build` (`permissions: contents: read`) and `release` (`needs: build`, `permissions: contents: write`, verifies artifact `.sha256` before creating/updating the draft release), and guarded `rustup self update` behind a `< 1.28.0` version check.
  - Added Rust unit tests (`stack_buf_truncates_on_utf8_boundary_without_alloc`, `rip_rex_at_chunk_boundary_is_not_duplicated_in_next_chunk`, `rip_and_inst_support_cooperative_cancellation`, and chain cancellation FFI test).
  - Marked `D-L3`, `D-L5`, `D-L6`, and `D-L9` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1577) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1255 passed (0 failed, 0 skipped, locked mode); Rust core dev 118 (x64) / 119 (x86) + release `+crt-static` 118 (x64) / 119 (x86) passed; C++ `discrete_dll_test` 789 passed (x64) / 789 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1575) — Fix D-L2 + D-L4 + D-L12 (metadata version warnings & `typeTablesSupported`, `Parser::Get()` retry + Windows read-only file mapping, lazy `OnceLock` metadata lookup indices)

- **Bug fixes (`D-L2`, `D-L4`, `D-L12`):**
  - **`D-L2` (`dll/rust/src/metadata/{parser,ffi}.rs`, `dll/rust/include/discrete_core.h`, `dll/src/il2cpp/{MetadataParser.h,MetadataParserRs.cpp}`, `dll/src/shared/ExportAPI.cpp`, `ui/UnityDumpUI.Core/Services/ProtocolModels.cs`, `CLAUDE.md`):**
    - Split the non-verified metadata soft warning in `Parser::load_header()` into an explicit strings-only warning for versions with no `TypeDefinition` layout (v16–23/25/26/28/30) vs an unverified v31-layout warning for v32–34.
    - Removed dead v30 match arms in `method_def_sizeof` and `get_method_definition`.
    - Added `Parser::type_tables_supported()` / `dc_md_type_tables_supported()` / `Parser::typeTablesSupported()`, surfaced `typeTablesSupported` in `getMetadataStats` (both IL2CPP and Mono) and `MetadataStatsResult.TypeTablesSupported`, and clarified `CLAUDE.md` to distinguish strings acceptance (v16–v39) from type-table support (v24/27/29/31–39).
  - **`D-L4` (`dll/src/il2cpp/MetadataParserHostPath.cpp`, `dll/rust/src/metadata/parser.rs`):**
    - Replaced the one-shot magic static in `Parser::Get()` with a mutex-guarded retry loader publishing an immutable `Parser*` atomically once loaded (lock-free steady state, zero data race, retries cleanly if an earlier load failed before `BackendDetector` resolved `gameDataDir` or while the file was locked).
    - Replaced whole-file heap copying in `Parser::load_from_path` on Windows with a read-only `CreateFileMappingW` + `MapViewOfFile` (`PAGE_READONLY` / `FILE_MAP_READ`) backing (`MetadataBacking::Mapped`) with automatic fallback to `ReadFile` and clean `UnmapViewOfFile` on drop.
  - **`D-L12` (`dll/rust/src/metadata/parser.rs`):**
    - Added lazy `OnceLock` indices for `find_type_by_name` (FNV-1a `(ns, 0xFF, name)` -> ascending TypeDef indices), `get_image` / `find_image_containing_method` (cached per-image `(method_start, method_end)` ranges), and `find_field_default` (`global_field_index` -> first matching row index), preserving exact linear-scan first-match semantics while eliminating O(N) / O(types) rescans per lookup.
  - Added Rust unit tests (`version_type_tables_supported_and_split_warnings`, `load_from_path_uses_readonly_file_mapping_and_releases_on_drop`, `lazy_indices_preserve_first_match_semantics`) and C# DTO deserialization test (`MetadataStatsResult_DeserializesTypeTablesSupportedAndDegradedFlags`).
  - Marked `D-L2`, `D-L4`, and `D-L12` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1575) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1255 passed (0 failed, 0 skipped, locked mode); Rust core dev 115 (x64) / 116 (x86) + release `+crt-static` 115 (x64) / 116 (x86) passed; C++ `discrete_dll_test` 789 passed (x64) / 789 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1574) — Fix D-L1 + D-L7 + D-L8 + D-L10 + D-L11 (Rust MSRV 1.88, build-only `build_number.txt` bump, stale comments/vars cleanup, golden `--rebaseline` guard, `CodeGenModulesFinder` u32 count + loop/slots fix)

- **Bug fixes (`D-L1`, `D-L7`, `D-L8`, `D-L10`, `D-L11`):**
  - **`D-L1` (`dll/rust/Cargo.toml`):** Updated `rust-version` from `"1.85"` to `"1.88"` to accurately match let-chains in `chain/decode.rs`.
  - **`D-L7` (`build.ps1`):** Restricted `Bump-BuildNumber` to actual binary-producing targets (`DLL`, `ProxyDLL`, `MetadataCli`, `UI`, `All`) so `Test`, `CppTest`, `Deploy`, and `DeployScripts` leave `build_number.txt` aligned with the binaries in `dist\`.
  - **`D-L8` (`build.ps1`, `CMakeLists.txt`, `tools/metadata-cli/CMakeLists.txt`, `dll/rust/src/metadata/layout.rs`):** Removed unused `$SLN` pointing to non-existent `ui\Discrete.sln`, updated Zydis-era include comments to reflect current MinHook-only `dll/vendor/`, and clarified that `layout.rs`'s `Il2CppDumperV35plus` line citations correspond to commit `bbd9c0c2`.
  - **`D-L10` (`tools/verify/metadata_golden.py`, `tools/verify/r2_golden.py`):** Changed `--record` to add missing keys only and refuse overwriting changed existing golden entries unless `--rebaseline` is also passed (printing a per-check diff summary on rebaseline; rejecting `--rebaseline` without `--record`).
  - **`D-L11` (`tools/metadata-cli/CodeGenModulesFinder.{h,cpp}`, `tools/metadata-cli/main.cpp`):** Read `Il2CppCodeGenModule::methodPointerCount` as 4-byte `uint32_t` (ignoring x64 alignment padding), guarded `methodPointersRva` against underflow when `methodPtrsVa == 0`, replaced the fragile `for` loop with an explicit `while` advance (`off = cursor`), and exposed `Found::arraySlots` (`array_slots` in `CmdCodeModules`) including intermediate null slots.
  - Marked `D-L1`, `D-L7`, `D-L8`, `D-L10`, and `D-L11` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1574) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1254 passed (0 failed, 0 skipped, locked mode); Rust core dev 112/113 + release `+crt-static` 112/113 passed; C++ `discrete_dll_test` 789 passed (x64) / 789 passed (x86); `r2_golden.py --no-images` 7/7 passed; verified `--rebaseline` guard on both golden scripts.

-----

## 2026-11-27 (build 1573) — Fix E-L5 + E-L7 + E-L10 + E-L11 (completes 100% of Block E: CE math-struct expansion, Lua UTF-16 surrogate & JSON hardening, handshake capability flag, dead-code & doc cleanup + tests)

- **Bug fixes (`E-L5`, `E-L7`, `E-L10`, `E-L11` — completes 100% of Block E Critical/High/Medium/Low findings):**
  - **`E-L5` (`UnityTypeMap.cs`, `CeXmlExporter.cs`, `CsxExporter.cs`):**
    - Replaced non-standard CE keywords (`12 Bytes` / `16 Bytes` / `24 Bytes`) in `UnityTypeMap.Resolve` with `Array of byte` (with `<ByteLength>` emission in `CeXmlExporter.EmitLeaf`) and added `UnityTypeMap.TryGetKnownMathComponents` covering `Vector2`/`Vector3`/`Vector4`/`Quaternion`/`Color`/`Color32`/`Rect`/`Bounds`.
    - Expanded known Unity math structs into typed `Float` / `Byte` sub-fields across `CeXmlExporter` (fields & arrays) and `CsxExporter` (`Render`, `RenderAsync`, and arrays).
  - **`E-L7` (`scripts/unity_symbols.lua`, `scripts/unity_invoke.lua`):**
    - Upgraded `unity_symbols.lua` with full JSON string escaping (`escapeStr` covering `\`, `"`, `\b`/`\f`/`\n`/`\r`/`\t`, control chars `< 0x20`), full JSON unescaping including UTF-16 surrogate pairs (`\uD800-\uDBFF` + `\uDC00-\uDFFF` -> 4-byte UTF-8), strict malformed-token errors, `resp == nil` / `pcall(parseValue)` guards, and `null` encoding for non-finite numbers.
    - Upgraded `unity_invoke.lua` to decode UTF-16 surrogate pairs into valid 4-byte UTF-8 (fixing CESU-8 output), decode `\b`/`\f`, and serialize `NaN`/`Infinity`/`-Infinity` as JSON `null`.
  - **`E-L10` (`dll/src/shared/ExportAPI.cpp`, `ProtocolModels.cs`, `MainWindowViewModel.cs`, `MainWindow.axaml.cs`, `SnapshotViewModel.cs`):**
    - Added `stable_module_relative_methods` capability flag to DLL handshake (`HandshakeResult.StableModuleRelativeMethods`), wired `MainWindowViewModel.CanExportSymbols()` to `SupportsStableMethodSymbols` (with fallback for older DLLs), simplified `MainWindow.axaml.cs` `supportsSignatureMatch` to `vm.IsConnected`, and checked `gameassembly`/`userassembly`/`il2cpp` before `mono` in `SnapshotViewModel.GuessBackend()`.
  - **`E-L11` (`CeXmlExporter.cs`, `CeXmlExporter.Live.cs`, `MonoRegisterSymbolAaScriptGenerator.cs`, `AaLuaLoader.cs`, `UnityTypeMap.cs`, `SdkHeaderExporter.cs`, `docs/ui-spec.md`):**
    - Deduplicated `MonoRegisterSymbolAaScriptGenerator`'s CT Lua loader onto `AaLuaLoader.AppendSelfLoad` (with optional `missingHint`), rejected multi-parameter generics in `UnityTypeMap.ExtractElementClass`, fell back to a pointer leaf in `CeXmlExporter.Live.cs` when legacy DLL dictionary pairs omit `Index`, removed the duplicate obsolete `<summary>` in `CeXmlExporter.cs`, fixed `docs/Architecture.md` -> `docs/Archiutecture.md` comments, and updated `docs/ui-spec.md` line reference (`MainWindow.axaml:3804`).
  - **Tests:** Added 6 new xUnit tests across `CeXmlAndCsxTemplateExporterTests`, `CeXmlExporterLiveTests`, `BridgeLuaResourcesTests`, and `ValueScanWireAndDtoContractTests`, plus verified `unity_symbols.lua` and `unity_invoke.lua` codecs with a real `lua.EXE` behavioral test (`EL7_EL8_LUA_TESTS_PASSED`).
  - Marked `E-L5`, `E-L7`, `E-L10`, and `E-L11` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1573) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1254 passed (0 failed, 0 skipped, locked mode); Rust core dev 112/113 + release `+crt-static` 112/113 passed; C++ `discrete_dll_test` 789 passed (x64) / 789 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1571) — Fix E-L1 + E-L2 + E-L3 + E-L6 + E-L8 (AA error()/HAD_ERROR/literal hardening, XML 1.0 control-char escaping, unconditional Lua error reporting + tests)

- **Branch milestone:** Merged all High & Medium audit fixes from `dev` into `main` via PR #3 (`143154b`).
- **Bug fixes (`E-L1`, `E-L2`, `E-L3`, `E-L6`, `E-L8`):**
  - **`E-L1` (`ui/UnityDumpUI.Core/Services/Export/AobAaScriptGenerator.cs`):**
    - Added `AaLuaLoader.AppendHadErrorReset(sb)` to `[DISABLE] {$lua}` so a prior failed `[ENABLE]` does not keep CE's Lua Engine open on subsequent clean disables.
  - **`E-L2` (`AaLuaLoader.cs`, `AobAaScriptGenerator.cs`, `MonoRegisterSymbolAaScriptGenerator.cs`, `CallMethodAaScriptGenerator.cs`, `AddressLookupAaScriptGenerator.cs`):**
    - Replaced `print + return` with `error('[Discrete] ...')` (keeping `_G.DISCRETE_HAD_ERROR = true`) on AA precondition failures (missing CT Lua file, parse error, bridge not loaded) so Cheat Engine rejects enabling the entry instead of ticking its checkbox.
    - Removed the unnecessary Lua bridge check from `AddressLookupAaScriptGenerator` (pure `{$asm}` `alloc`/`registersymbol`/`dq` needs no bridge and never pops Lua Engine).
  - **`E-L3` (`ui/UnityDumpUI.Core/Services/Export/CallMethodAaScriptGenerator.cs`):**
    - Escaped embedded NUL in Lua single-quoted strings as `\000` (3 decimal digits) so adjacent digits cannot form `\012` etc.
    - Emitted `0/0`, `1/0`, `-1/0` for `NaN`/`Infinity`/`-Infinity` float/double arguments instead of bare undefined Lua globals.
    - Threw `ArgumentException` on unparseable boolean/integer/float/char argument strings (caught and surfaced by `MethodCallViewModel`) instead of silently substituting `0`.
  - **`E-L6` (`TemplateExportHelpers.cs`, `CeXmlExporter.cs`, `CsxExporter.cs`):**
    - Unified XML escaping in `TemplateExportHelpers.XmlEscape`, sanitizing XML 1.0 illegal control characters (`< 0x20` except `\t`/`\n`/`\r`), unpaired UTF-16 surrogates, and `0xFFFE`/`0xFFFF` as `\uXXXX` while preserving valid CJK and surrogate-pair emoji.
  - **`E-L8` (`scripts/unity_dump.lua`, `scripts/unity_symbols.lua`, `BootstrapAaScriptGenerator.cs`):**
    - Upgraded `discreteShutdown` failure logging from `U.warn` to unconditional `U.err`, checked `pcall(discreteShutdown)`'s return value in `BootstrapAaScriptGenerator` `[DISABLE]` (flagging `_G.DISCRETE_HAD_ERROR = true` on failure), and changed `registerMethodSymbol`'s ambiguous `sigFilter` branch to report via `err()` and return `false` instead of silently picking the first overload.
  - **Tests:** Added 19 new xUnit tests across `AobAaScriptGeneratorTests`, `AddressLookupAaScriptGeneratorTests`, `CallMethodAaScriptGeneratorTests`, `BootstrapAaScriptGeneratorTests`, `MonoRegisterSymbolAaScriptGeneratorTests`, `CeXmlAndCsxTemplateExporterTests`, and `BridgeLuaResourcesTests`; verified Lua syntax with `lua.EXE`.
  - Marked `E-L1`, `E-L2`, `E-L3`, `E-L6`, and `E-L8` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1571) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1248 passed (0 failed, 0 skipped, locked mode); Rust core dev 112/113 + release `+crt-static` 112/113 passed; C++ `discrete_dll_test` 789 passed (x64) / 789 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1570) — Fix D-M4 + D-M5 + D-M6 + D-M7 (Rust release `+crt-static` & golden-hash build gates, `release.yml` draft/published guard, `metadata-cli` token-RID method indexing, pinned NuGet/SDK + locked-mode restores)

- **Bug fixes (`D-M4`, `D-M5`, `D-M6`, `D-M7` — completes 100% of High & Medium audit findings across all 5 blocks A–E):**
  - **`D-M4` (`build.ps1`, `dll/rust/src/metadata/tests.rs`, `tools/verify/r2_golden.json`):**
    - Updated `Run-RustTests` in `build.ps1` to also run `cargo test --release --locked` with `CARGO_ENCODED_RUSTFLAGS=-Ctarget-feature=+crt-static` for both `x86_64-pc-windows-msvc` and `i686-pc-windows-msvc` in `Publish` mode (verifying unwinding and ABI under the exact shipping profile + static CRT).
    - Reordered `-Target All` to run `Build-MetadataCli` before `Run-Tests` and added `Run-GoldenTests`: runs `metadata_golden.py` + `r2_golden.py` when fixtures are configured (`exit 1` = build failure, `exit 2` = warning), and runs `r2_golden.py --no-images` synthetic checks even when no game fixtures are present (e.g. CI).
    - Updated `real_metadata_fixtures` (`dll/rust/src/metadata/tests.rs`) to emit `SKIPPED` to stderr when `DISCRETE_METADATA_FIXTURES` is unset/empty, and surfaced `Fixtures:` and `Golden:` status lines in `build.ps1`'s Build Summary.
    - Rebaselined `rip-synthetic` in `tools/verify/r2_golden.json` for the `D-M1` unreadable-page recovery fix (all 4 other synthetic suites unchanged; 7/7 synthetic runs pass).
  - **`D-M5` (`.github/workflows/release.yml`):**
    - Hardened the `Create / update GitHub Release` step to inspect `gh release view $tag --json isDraft,body` first: refuses to overwrite an already-published release (`isDraft == false`), preserves maintainer-rewritten notes on existing drafts (uploading assets only), and checks `$LASTEXITCODE` on every `gh` invocation.
  - **`D-M6` (`dll/src/shared/MethodTokenIndex.h`, `tools/metadata-cli/SymbolPipeline.{h,cpp}`, `tools/metadata-cli/main.cpp`, `dll/tests/dll_core_test.cpp`):**
    - Switched `SymbolPipeline` `methodPointers[]` lookup from `m.index - image.methodStart` to ECMA-335 token RID `(m.token & 0x00FFFFFF) - 1` (rejecting RID 0 and overflow-safe slot bounds), matching IL2CPP's runtime `GetTokenRowId(method.token) - 1`.
    - Added `PipelineResult::methodsIndexMismatch` comparing token-RID vs legacy offset formulas (printed to stderr in `CmdSymbols` when non-zero) and added `Test_DM6_MethodTokenPointerIndex` to `discrete_dll_test`.
  - **`D-M7` (`ui/Directory.Build.props`, `ui/global.json`, `ui/UnityDumpUI/UnityDumpUI.csproj`, `ui/UnityDumpUI.Core/UnityDumpUI.Core.csproj`, `ui/UnityDumpUI.Tests/UnityDumpUI.Tests.csproj`, `build.ps1`, `.github/workflows/release.yml`, `ui/*/packages*.lock.json`):**
    - Pinned `CommunityToolkit.Mvvm` (`8.4.2`), `xunit.v3` (`$(XunitV3Version)` = `3.2.2`), and `xunit.runner.visualstudio` (`3.1.5`).
    - Enabled `RestorePackagesWithLockFile=true` with `RestoreLockedMode=true` on CI (`CI=true`), using `packages.aot.lock.json` when `PublishAot=true` and declaring `RuntimeIdentifiers=win-x64` on `UnityDumpUI.Core` so AOT publish, single-file publish, and `dotnet test` all pass locked restore cleanly without `NU1004`.
    - Tightened `ui/global.json` to `10.0.404` with `rollForward: latestPatch`, updated `release.yml` `setup-dotnet` to `global-json-file: ui/global.json`, and made `build.ps1` run `dotnet --version` and `dotnet publish` from `ui/` so `ui/global.json` governs all .NET invocations.
  - Marked `D-M4`, `D-M5`, `D-M6`, and `D-M7` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1570) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1229 passed (0 failed, 0 skipped, locked mode); Rust core dev tests 112 passed (x64) / 113 passed (i686) + release `+crt-static` tests 112 passed (x64) / 113 passed (i686); C++ `discrete_dll_test` 789 checks passed (x64) / 789 checks passed (x86); `r2_golden.py --no-images` 7/7 passed (5 matched golden, 0 failed).

-----

## 2026-11-27 (build 1568) — Fix D-M1 + D-M2 + D-M3 (page-by-page readable-span fallback for Rust chain/xref scans, compile-time x64/x86 ABI layout checks for all 14 FFI structs, v38/v39 per-table stride/count validation + `tablesDegraded` + tests)

- **Bug fixes (`D-M1`, `D-M2`, `D-M3`):**
  - **`D-M1` (`dll/rust/src/ffi.rs`, `dll/rust/src/chain/mod.rs`, `dll/rust/src/xref/mod.rs`):**
    - Added `Reader::scan_readable_spans` in `ffi.rs` and wired both `chain::detect` and `xref::scan_rip` through it: keeps the single-read 1 MiB + overlap fast path bit-for-bit identical on fully readable sections, and falls back to 4 KiB page-by-page coalesced readable spans when an anti-cheat stripped (`PAGE_NOACCESS` / `PAGE_GUARD`) page fails a chunk read — preserving all readable code before and after the bad page with chunk-boundary overlap and counting `failed_reads` per unreadable page instead of dropping up to 1 MiB of preceding code.
  - **`D-M2` (`dll/rust/src/lib.rs`, `dll/src/shared/RustCore.cpp`):**
    - Added compile-time `size_of` / `align_of` / `offset_of!` assertions on the Rust side (`lib.rs`) mirrored identically by C++ `static_assert(sizeof/alignof/offsetof)` in `RustCore.cpp` for all 14 `#[repr(C)]` FFI structs in `discrete_core.h` (`DcBytes`, `DcTypeDef`, `DcFieldDef`, `DcMethodDef`, `DcParameterDef`, `DcImageDef`, `DcFieldDefault`, `DcAobResult`, `DcChainMatch`, `DcChainStats`, `DcXrefSection`, `DcXrefRipHit`, `DcXrefRange`, `DcXrefInstHit`) under both 64-bit and 32-bit pointer widths.
  - **`D-M3` (`dll/rust/src/metadata/parser.rs`, `dll/rust/src/metadata/ffi.rs`, `dll/rust/include/discrete_core.h`, `dll/src/il2cpp/MetadataParser.h`, `dll/src/il2cpp/MetadataParserRs.cpp`, `dll/src/shared/ExportAPI.cpp`, `ui/UnityDumpUI.Core/Services/ProtocolModels.cs`):**
    - Added per-table v38/v39 validation (`section.size == section.count * stride` and `section.size % stride == 0`) after bounds checks for `typeDefinitions`, `fields`, `fieldDefaults`, `methods`, `parameters`, and `images`: any mismatched table is zeroed, logged with `WARN`, and sets `tables_degraded = true`.
    - Logged `WARN` and set `tables_degraded = true` when v38+ `type_index_size` inference from `parameters` fails (instead of silently falling back to 4), and when `validate_type_table` demotes a file to strings-only.
    - Exported `dc_md_tables_degraded` through `Parser::tablesDegraded()` to IL2CPP `getMetadataStats` (`tablesDegraded`) and `MetadataStatsResult.TablesDegraded`.
  - **Tests:**
    - Added `unreadable_middle_page_preserves_preceding_and_following_chains` (`chain/tests.rs`), updated `rip_unreadable_page_preserves_preceding_and_following_readable_pages` (`xref/tests.rs`), and added `v38_mismatched_method_and_image_table_strides_zero_only_corrupt_tables` (`metadata/tests.rs`).
  - Marked `D-M1`, `D-M2`, and `D-M3` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `.\build.cmd publish` (build #1568) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1229 passed (0 failed, 0 skipped); Rust core tests 112 passed (x64) / 113 passed (i686); C++ `discrete_dll_test` 778 checks passed (x64) / 778 checks passed (x86).

-----

## 2026-11-27 (build 1567) — Fix E-M4 (bounded-timeout CE Lua bridge pipe RPC via `connectToPipe` + `createThread`/`pump` + tests)

- **Bug fixes (`E-M4` — completes 100% of Block E High & Medium findings, 2/2 High + 7/7 Medium):**
  - **`E-M4` (`scripts/utils.lua`, `scripts/unity_symbols.lua`, `scripts/unity_invoke.lua`, `ui/UnityDumpUI.Core/Services/Export/BootstrapAaScriptGenerator.cs`):**
    - Replaced unbounded blocking `io.open([[\\.\pipe\DiscreteBfx]], "r+b")` + `f:read("*l")` on CE's GUI thread with a bounded-timeout pipe transaction (`M.pipeRpcRaw` in `utils.lua`, mirrored standalone in `unity_symbols.lua` and `unity_invoke.lua`):
      - Prefers Cheat Engine's native `connectToPipe("DiscreteBfx", timeoutMs)` (`LuaPipeClient`, `FILE_FLAG_OVERLAPPED` + `CancelIo` + `OnTimeout`) inside `createThread`, while the calling GUI thread polls with `sleep(20); pump()` and enforces a wall-clock deadline that tears down the pipe handle once (`_closePipeOnce`) on expiry.
      - Falls back cleanly to `io.open` when running outside CE (or on old CE builds without `connectToPipe`), and rejects truncated EOF responses before `\n` (also preventing `unity_symbols.lua`'s `parseValue(nil)` crash).
    - Scaled `unity_invoke.lua`'s `callUnityMethod` RPC timeout dynamically when `opts.mainThread = true` (`math.max(10000, clamp(mainThreadTimeoutMs, 1, 60000) + 5000)`, plus optional `opts.rpcTimeoutMs`).
    - Switched `BootstrapAaScriptGenerator.cs`'s `[ENABLE]` smoke handshake to `pcall(U.pipeRpcRaw, ..., 5000)` so a stalled DLL cannot freeze CE on table enable.
  - **Tests:**
    - Added `PipeRpcScripts_UseBoundedTimeout_ConnectToPipe_AndWorkerThreadPump` (3 theory cases), `UnityInvoke_ScalesRpcTimeout_WithMainThreadTimeoutMs` to `ui/UnityDumpUI.Tests/BridgeLuaResourcesTests.cs`, and `Build_SmokeHandshake_UsesBoundedTimeoutPipeRpcRawUnderPcall` to `ui/UnityDumpUI.Tests/BootstrapAaScriptGeneratorTests.cs`.
    - Verified all 3 modified Lua files parse cleanly (`lua.EXE` exit 0) and pass 5/5 behavioral mock tests (normal CRLF read, `OnTimeout` single-destroy timeout, truncated EOF rejection, `callUnityMethod` `mainThreadTimeoutMs` scaling, and `unity_symbols.lua` timeout error).
  - Marked `E-M4` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `.\build.cmd publish` (build #1567) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1229 passed (0 failed, 0 skipped); Rust core tests 110 passed (x64) / 111 passed (i686); C++ `discrete_dll_test` 778 checks passed (x64) / 778 checks passed (x86).

-----

## 2026-11-27 (build 1566) — Fix C-M4 + C-M5 (snapshot array struct/enum element layout resolution, IL2CPP streaming instance header revalidation, idempotent cursor replay & lock-free SessionManager decode + tests)

- **Bug fixes (`C-M4`, `C-M5` — completes 100% of Block C High & Medium findings, 3/3 High + 8/8 Medium):**
  - **`C-M4` (`dll/src/shared/ExportHelpers.h`, `MonoClassWalker.{h,cpp}`, `IL2CPPClassWalker.{h,cpp}`, `ExportAPI.cpp`, `ProtocolModels.cs`, `SnapshotViewModel.cs`, `SnapshotValueLocatorEngine.cs`):**
    - Populated per-field 1D array element layout metadata (`arrayElemLayoutKnown`, `arrayElemIsValueType`, `arrayElemIsEnum`, `arrayElemSize`, `arrayElemUnderlyingTypeName`) once during `ReadClassInfo` on both Mono and IL2CPP via `class_get_element_class` (guarded `ec != fc`) + `class_is_valuetype` + `class_value_size` + enum underlying type detection.
    - Added `ResolveSnapshotArrayElementPlan` in `ExportHelpers.h` and wired it into `walkArrayElementsInline`: primitives and enums decode at their exact underlying width (`decodeType = underlyingTypeName`), named Unity math structs (`Vector3[]`, `Color[]`, etc.) fan out via `decodeField` at exact struct stride, custom value-type structs emit raw `hex` blobs at `class_value_size` stride (never `ptr` and never handed to Layer-B `elementFieldCapturer`), reference classes use pointer stride + optional Layer-B capture, and unresolved layouts return `arrayError: "unknown_element_layout"` instead of guessing pointer stride.
    - Added lazy `SnapshotArrayElement.Hex` (`ElementExtras`) in `ProtocolModels.cs` and rendered `hex=…` in `SnapshotViewModel.FormatArrayElement` / `SnapshotValueLocatorEngine.RenderElement`.
  - **`C-M5` (`dll/src/shared/SnapshotSession.h`, `dll/src/shared/ExportHelpers.h`, `dll/src/shared/ExportAPI.cpp`, `ProtocolModels.cs`):**
    - Revalidated every IL2CPP streaming instance's live object header word (`SafeReadBytesSeq(instAddr) == expectedKlass`) before decoding fields in `Il2cppStreamDecoder::DecodeOneClass`, skipping GC-freed/repurposed slots and tracking `staleInstances` in `decodeStats` (surfaced on `SnapshotDecodeStats.StaleInstances`).
    - Made `Il2cppStreamDecoder::DecodeRange` idempotent via `highWaterCursor_` (`ShouldChargeStreamingPlanRow`): replayed cursor ranges still decode payloads without double-counting stats or prematurely exhausting instance/element budgets.
    - Changed `Session::streamDecoder` from `std::unique_ptr` to `std::shared_ptr` so IL2CPP `CmdSnapshotChunk` releases `SessionManager::mu_` immediately after grabbing the `shared_ptr` — running `DecodeRange`, `gc_collect(0)`, and `Sleep(500)` outside the global lock (serialized per-session by `Il2cppStreamDecoder::decodeMu_`, released prior to GC drain and sleep) so concurrent `snapshotBegin` / `snapshotEnd` / disconnect `DropAll()` are never stalled and mid-chunk teardown never causes UAF. Also rejected `domain == nullptr` directly in IL2CPP `CmdSnapshotBegin`.
  - **Tests:**
    - Linked `SnapshotSession.cpp` into `discrete_dll_test` and added `Test_CM4_CM5_SnapshotArrayLayoutAndStreamingSafety` (+40 checks on x64 and x86) verifying `ResolveSnapshotArrayElementPlan` across all element kinds, `IsLiveIl2CppInstanceHeader`, `ShouldChargeStreamingPlanRow` replay idempotency, and concurrent `SessionManager::End` while a mock streaming decoder blocks outside `View`.
    - Added `SnapshotChunk_CustomStructArrayHex_UnknownLayoutError_AndStaleInstances_RoundTrip` to `ui/UnityDumpUI.Tests/ValueScanWireAndDtoContractTests.cs`.
  - Marked `C-M4` and `C-M5` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `.\build.cmd publish` (build #1566) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1224 passed (0 failed, 0 skipped); Rust core tests 110 passed (x64) / 111 passed (i686); C++ `discrete_dll_test` 778 checks passed (x64) / 778 checks passed (x86).

-----

## 2026-11-27 (build 1565) — Fix C-M6 + C-M7 + C-M8 (`searchSymbols` single-assembly `truncated`, handler-level `result.error` & `SnapshotClassEntry.truncated` DTOs, lossless 64-bit value/group scans + tests)

- **Bug fixes (`C-M6`, `C-M7`, `C-M8`):**
  - **`C-M6` (`dll/src/shared/ExportHelpers.h`, `dll/src/shared/ExportAPI.cpp`):**
    - Added `RecordSearchSymbolsAsmCap` in `ExportHelpers.h` and wired it into both Mono and IL2CPP `CmdSearchSymbols`: when a single-assembly query hits the per-assembly match cap, it now sets `truncated: true` (leaving `truncated_assemblies` absent) instead of putting the assembly in `truncated_assemblies` with `truncated: false`. Multi-assembly queries continue to populate `truncated_assemblies`.
  - **`C-M7` (`ui/UnityDumpUI.Core/Services/ProtocolModels.cs`, `ui/UnityDumpUI/ViewModels/AssemblyBrowserViewModel.cs`, `ui/UnityDumpUI/ViewModels/SnapshotViewModel.cs`, `docs/pipe-protocol.md`):**
    - Added `[JsonPropertyName("error")]` (`Error`) to `GetAssembliesResult`, `ClassRangeStatsResult`, `HandshakeResult` (alongside `RuntimePoisoned` / `RuntimeFaultReason`), `PingResult`, and `CancelScanResult`, and added `[JsonPropertyName("truncated")]` (`Truncated`) to `SnapshotClassEntry` so `"memory_budget"` / `"instance_budget"` reasons are preserved.
    - Updated `AssemblyBrowserViewModel` and `SnapshotViewModel` to check `res.Error` after `GetAssembliesAsync` and surface/log backend faults instead of silently treating them as 0 assemblies.
    - Documented the handler-level `result.error` convention in [pipe-protocol.md](pipe-protocol.md).
  - **`C-M8` (`dll/src/shared/ExportHelpers.h`, `dll/src/shared/ExportAPI.cpp`, `ui/UnityDumpUI.Core/Services/ValueScanWireEncoder.cs`, `ui/UnityDumpUI.Core/Services/ProtocolModels.cs`, `ui/UnityDumpUI.Core/Services/BackendAdapter.cs`, `ui/UnityDumpUI/ViewModels/ValueSearchViewModel.cs`, `ui/UnityDumpUI/ViewModels/ValueSearchViewModel.Group.cs`):**
    - Added strict non-truncating JSON numeric parsers (`ParseStrictJsonInt64`, `ParseStrictJsonUInt64`, `ParseStrictJsonDouble`, plus string/double helpers) in `ExportHelpers.h` and switched `PackJsonValueToBytes` in `ExportAPI.cpp` to use them — rejecting NaN/Inf, fractional doubles for integer widths (e.g. `3.7` for `int32`), out-of-range doubles (eliminating C++ UB), trailing string garbage, negative strings for `uint64`, and `> INT64_MAX` values for `int64`.
    - Added Native AOT-safe `ValueScanWireEncoder.TryEncodeNumericArg` encoding integer widths directly as `Int64`/`UInt64` JSON numbers (preserving full 64-bit precision above `2^53`, supporting `0x` hex, rejecting decimals and range overflows) and floating-point widths as `Double` (rejecting NaN/Infinity).
    - Changed `GroupSlotRequest.Value` / `ValueTo` to `JsonElement?`, added lossless `JsonElement` overloads of `BeginValueScanAsync` / `RefineValueScanAsync` in `BackendAdapter`, and updated single-width, aggregate, and group scan paths in `ValueSearchViewModel` to encode per concrete width.
  - **Tests:**
    - Added `Test_CM6_CM8_SearchSymbolsTruncAndStrictJsonNumerics` (+31 checks on x64 and x86) to `dll/tests/dll_core_test.cpp`.
    - Added `ui/UnityDumpUI.Tests/ValueScanWireAndDtoContractTests.cs` (+6 xUnit v3 tests covering single-assembly `searchSymbols` truncation, result-level `error` & `SnapshotClassEntry.Truncated` DTOs, 64-bit `ValueScanWireEncoder` precision, and exact JSON integer emission over a live named pipe).
  - Marked `C-M6`, `C-M7`, and `C-M8` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `.\build.cmd publish` (build #1565) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1223 passed (0 failed, 0 skipped); Rust core tests 110 passed (x64) / 111 passed (i686); C++ `discrete_dll_test` 738 checks passed (x64) / 738 checks passed (x86).

-----

## 2026-11-27 (build 1562) — Fix B-M8 + B-M9 (+ B-L7) (Mono MemberRef `0x0A` generic/cross-assembly field xref resolution, IL2CPP `.pdata`-bounded exact enclosing-method attribution via `RtlLookupFunctionEntry`, IL2CPP struct unboxed offset & `Il2CppClass*` nested-class matching + tests)

- **Bug fixes (`B-M8`, `B-M9`, `B-L7` + field-xref parts of `B-L11` & `B-L12` — completes 100% of Block B High & Medium findings, 2/2 High + 11/11 Medium):**
  - **`B-M8` (`dll/src/shared/FieldXrefHelpers.h`, `MonoResolver.{h,cpp}`, `MonoFieldXref.{h,cpp}`, `ExportAPI.cpp`):**
    - Added optional bindings for `mono_field_from_token` and `mono_field_get_parent` in `MonoResolver`.
    - Extended `MonoFieldXref.cpp` to resolve `0x0Axxxxxx` MemberRef operands (used by ECMA-335 for generic types like `Singleton<T>.instance` / `Pool<T>._items` and cross-assembly field accesses) once per unique token via `mono_field_from_token` with a per-walk memo cache, matching against target field pointer, same-image FieldDef token, or same-image canonical declaring definition `(ns, Outer/Inner)` + field name (`MatchesMonoFieldIdentity`).
    - Added `FindFieldRefsResult::note` (surfaced in `ExportAPI.cpp` `CmdFindFieldReferences`) to emit a clear advisory when the declaring class is generic and either `mono_field_from_token` is unbound or unresolved open-generic MemberRef tokens exist with 0 matches.
    - Fixed x86 `size_t` overflow in IL `switch` operand advance (`SafeIlSwitchAdvance`), guarded `limit == 0`, and wrapped all Mono metadata accessors in `MonoFieldXref.cpp` in SEH leaves.
  - **`B-M9` (`dll/src/shared/FieldXrefHelpers.h`, `dll/src/il2cpp/IL2CPPFieldXref.{h,cpp}`):**
    - Replaced unbounded `upper_bound - 1` enclosing-method attribution in `IL2CPPFieldXref.cpp` with `FindEnclosingMethodExact` backed by Win64 `RtlLookupFunctionEntry` (PE `.pdata` unwind table): when `.pdata` knows `[funcBegin, funcEnd)` for `ip`, `methodIndex` must match `entry.address == funcBegin` exactly, cleanly dropping hits inside interleaved functions from other assemblies instead of misattributing them to the target image as `exact`.
    - Added a bounded leaf-function fallback (`< 256 B`) that still rejects hits falling past a preceding `.pdata`-bounded method's `EndAddress`, and clamped per-method decode ranges in `FindInstanceFieldReferences` to `.pdata`'s `EndAddress`.
    - Guarded `limit == 0` and updated the stale `FieldRefKind::Write` comment in `IL2CPPFieldXref.h` (`B-L12`).
  - **`B-L7` (`dll/src/shared/FieldXrefHelpers.h`, `dll/src/il2cpp/IL2CPPFieldXref.cpp`):**
    - Adjusted `FindInstanceFieldReferences` to subtract `ManagedLayout::kObjectHeader` when the declaring class is a value type (`struct`, where AOT `this` is unboxed; `ComputeIl2CppInstanceScanOffset`).
    - Recorded `Il2CppClass* klass` in `MethodIndexEntry` and matched declaring-class methods by pointer equality (`m.klass == target.klass`) instead of `(ns, className)` strings, fixing 0-match recalls on nested classes resolved via dot-fallback (`Ns.Outer` + `Inner` vs `Ns` + `Outer/Inner`).
  - **Tests:**
    - Added `Test_BM8_BM9_BL7_FieldXrefMemberRefPdataAndStructOffset` (+35 checks x64 / +32 checks x86) to `dll/tests/dll_core_test.cpp` verifying token classification, generic `MatchesMonoFieldIdentity` (direct/token/name/cross-image/mismatch), x86-safe `SafeIlSwitchAdvance` overflow guards, `FindEnclosingMethodExact` across interleaved other-assembly functions & leaf fallbacks plus live Win64 `RtlLookupFunctionEntry`, and `ComputeIl2CppInstanceScanOffset`.
  - Marked `B-M8`, `B-M9`, and `B-L7` as fixed in [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md).
- **Tests & build:** `.\build.cmd publish` (build #1562) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1217 passed (0 failed, 0 skipped); Rust core tests 110 passed (x64) / 111 passed (i686); C++ `discrete_dll_test` 707 checks passed (x64) / 707 checks passed (x86).

-----
