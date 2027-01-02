# Dev Log

Append-only milestone history, newest first. Each entry references a build number from `build_number.txt` so commits
can be cross-referenced. **Reading tip:** grep `^## ` for the index, then read the top.
Entries for **builds ≤1580** are archived (update this number on every split): builds 1562–1580 in
[archive/dev-log-2026-11-pre-build-1581.md](archive/dev-log-2026-11-pre-build-1581.md), builds 1528–1561 in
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

## 2027-01-02 (build 1658) — IL2CPP snapshots start in a second instead of a minute, large snapshot queries no longer freeze the window, and five more faults found in seven live games `[LIVE-CHECKS-2027-01-02B]`

- **What was checked:** what this PC can show of LIVE-9 to 26, 31, 32, 33, 35 to 38, 41, 55 and 56, in Silksong and 活俠傳 (Mono x64), Ara Fell (Mono x86), SaGa
  Frontier (IL2CPP v24), SaGa Frontier 2 (v29), Farthest Frontier (v31) and Songs of Silence (v39), from the UI and over the pipe. Values were compared with
  `ReadProcessMemory`, references were decoded with a disassembler. Everything not named below passed. What stays open is in the plan.
- **IL2CPP snapshots (BUG-111):** `snapshotBegin` took 43 to 59 s in Farthest Frontier, nearly all of it in the kernel: each of 40,296 dynamic classes was read
  with its own `VirtualQuery`. They go through one region list now, as the Mono walks did. 0.6 to 1.3 s, with the same number of objects. The first value scan
  builds its index the same way and gains too.
- **Snapshot queries (BUG-110):** the window did not answer while the field index of each snapshot was built, and then for 5 s more while the suggestion lists were
  filled one name at a time. The index, the name lists and the comparison of a diff are made off the UI thread, and a list is replaced in one step. SPC over
  seven Silksong snapshots: no pause above 0.25 s in 36 s. Diff: one of 0.4 s.
- **Keep Foreground (BUG-112):** switched off while the game was behind another window, it left the game running, because the loss of focus had been kept from it
  and Windows does not repeat it. It is posted now. Ara Fell pauses again within 2 s; the window in front stays in front.
- **Field references of an inherited field (BUG-109):** the Inspector knew the name of the declaring class but not where it is, and looked in the target's namespace
  and assembly: "class not found". `walkInstance` says it per field (`from_namespace`, `from_assembly`). Found in Silksong: fields of `UnityEngine.Object` and of
  PlayMaker's base classes. With an older DLL the lookup is the old one.
  The name is kept with the cached class, so a walk makes no extra thread attach.
- **Field references in generic code:** on IL2CPP, accesses in the shared code of generic methods were left out without a word (Farthest Frontier: 383 users
  expected from the Mono build's IL, 4 listed). `note` says how many accesses have no row,
  beside what an empty list means. Naming the methods is WORK-24.
- **Call Method (BUG-107):** a boxed value returned as `System.Object` or as an interface was decoded as a number, or refused as a struct, and its address was lost. The address is
  returned, as for other objects.
- **Copy coords (BUG-108)** rounded to three decimals, so a pasted position was not the same place. It copies the exact value; the display still rounds.
- **A second diff while one runs:** the box *Force include instances* starts a diff of its own. Now that the comparison runs beside the UI, a slow earlier one could have
  replaced the result of a later one. The later one stays.
- **Class Pivot** said "Hydrating…" for as long as it ranked. It says what it does. That it is slow is WORK-23.
- **Found, not changed:** the gravity factor has no effect in a 2D game (IDEA-21); the Fields tab stops at a parent in another assembly without saying so (IDEA-22).
- **Proxy Deploy:** *Find leftovers* found the 5 folders and nothing else in 91; 15 DLLs went to the Recycle Bin, 4 empty folders were removed, and the one with other
  files stayed.
- **Tests:** C# 3220 (1 skipped: it needs the right to create symbolic links), Rust 128 / 129, C++ 3397 / 3386, CE Lua 117 + 569, golden 2076 (9 games) + 41,
  `metadata-cli` type names 38, symbols 4 and paths 145, build scripts 38, none failed.
- **Sizes:** `DiscreteUI.exe` 61,379,584 bytes (AOT), sha256 `e50ba4881fd5cf6d…`; `Discrete-IL2CPP.dll` 2,252,800, `7601bced18c320b6…`;
  `Discrete-Mono.dll` 1,693,184, `07141e638a751145…` (x86 1,521,152, `8c26e06bc88b3b24…`); `metadata-cli.exe` 747,008, `d7dee7c0106f9714…`.
- **Not verified:** the Keep Foreground difference in an IL2CPP game (the three tried run on in the background by themselves); a class name outside ASCII (no game has
  one); a static field asked for under a forwarded assembly name; anything inside Cheat Engine. A boxed value behind an interface, an empty reference list
  with unlisted accesses, and two diffs at once come from a review of this change: the first and the last have unit tests, the second has none, and none was seen in a game.

-----

## 2027-01-02 (build 1654) — Keep Foreground wakes a paused game, IL2CPP snapshots lose their phantom rows, and twelve more faults found in three live games `[LIVE-CHECKS-2027-01-02]`

- **What was checked:** LIVE-43, 44, 45, 47, 48, 50, 51, 52, 53 and 54 in Silksong (Mono x64), Ara Fell (Mono x86) and SaGa Frontier 2 (IL2CPP),
  first with build 1653. LIVE-43, the 32-bit part of LIVE-48 and the Ghidra part of LIVE-53 failed; the rest passed. What was found is fixed here.
- **Keep Foreground (BUG-2, open again since build 1646):** a game that had paused when the box was ticked stayed paused. Unity's player resumes on
  `WM_ACTIVATE`, which was left out for fear of the focus. It is posted now. Silksong and Ara Fell go from 0 to 120 and 60 frames a second in the
  background; the window in front stays in front, and a minimized game stays minimized (5 of 5 each).
- **32-bit snapshots (BUG-95):** the guard looked at private memory only. In Ara Fell the address space was full at 2.6 GB, and the snapshot ended
  with "bad allocation". A snapshot is refused below 15 % free address space and stops below 10 %. At 8 % free it stopped and the game went on.
- **IL2CPP phantom rows (BUG-96):** more than half of the snapshot's "instances" in SaGa Frontier 2 were metadata that holds a class pointer. The
  runtime lists its heap (`il2cpp_gc_foreach_heap`), and what lies outside is no object. About 37,800 rows became 16,144; rows with a second word
  that no object has went from about 23,700 to 3. v1640 has the same fault. On 6 of 7 runtimes of installed games no metadata is left; Unity 2018.1 has no such
  list and keeps the old rule. A list that takes longer than 200 ms is not asked for again by *Find instances*.
- **Write and Call windows (BUG-97):** an integer that could not be read (`abc`, or one too big for the field) was not refused: the number before it was
  written or sent. Both windows say what is wrong and stay open.
- **Freeze and Keep Foreground switches (BUG-98):** after a refusal the switch stayed on, and the next click did the opposite. It goes back now, and so
  does the Keep Foreground box when the command itself fails.
- **Ghidra symbols (BUG-99):** of 26,734 names 6,266 were lost in the import, because a second `f` row renames the function of a shared address.
  Later rows are `l` (a label). All 26,734 are there after an import into Ghidra 12.1.2. `metadata-cli` does the same; its golden hashes changed in
  that letter only (compared line by line, 8 games).
- **The hint on a paused game (BUG-100)** named a button that is not always there.
- **Address columns (BUG-101)** cut 64-bit addresses at 200 % scaling. They take the width they need.
- **Snapshot messages:** a drop in memory read `(+-41.10 MB)` (BUG-102). A snapshot showed another time after a reload, and no date (BUG-104): it shows the
  time the capture began, with the date when that is not today.
- **The A / B pickers of a diff (BUG-103)** shrank to nothing in a narrow window. The row wraps, and *Drop* stays in view.
- **Pivot (BUG-105)** said nothing about a misspelled key or value field. It names it.
- **Snapshot refusal (BUG-106):** the message advised lower caps, which the check does not look at. It says to restart the game.
- **Rejected:** telling an object from metadata by the address range between the first and last object (metadata lies between the sections).
- **Tests:** C# 3210 (1 skipped: it needs the right to create symbolic links), Rust 128 / 129, C++ 3381 / 3370, CE Lua 117 + 569,
  golden 2076 (9 games) + 41, `metadata-cli` type names 38, symbols 4 and paths 145, build scripts 38, none failed. No trim or AOT warning.
- **Sizes:** `DiscreteUI.exe` 61,350,912 bytes (AOT), sha256 `2dffc518102bf483…`; `Discrete-IL2CPP.dll` 2,249,216, `4d166f930bbcc567…`;
  `Discrete-Mono.dll` 1,689,088, `2615e3886caf42a0…` (x86 1,519,104, `f26a8cff72d3f093…`); `metadata-cli.exe` 747,008, `35a577fdfc690c9e…`.
- **Not verified:** the heap list of an older runtime after hours of play (LIVE-57); symbols in x64dbg and IDA (LIVE-34); a dictionary with struct keys and
  entries in an IL2CPP game (the ones in SaGa Frontier 2 were empty). The Keep Foreground box after a failed command was tested without a game.

-----

## 2027-01-02 (build 1653) — A settings file that is repaired or finished later is taken over, and the diff range compares big integers exactly `[BUG-93-94-2027-01-02]`

- **Settings (BUG-94), corrections to build 1652:**
  - A damaged `settings.json` is read again every 2 seconds too. It can have been half written at the start; before, the defaults could be
    saved over it once it was whole. A save in its place reads it once more first.
  - The program saves nothing of itself until the file is read or replaced, so the AOBMaker hint waits.
  - A save that was refused because the file had to be read first is made later, without another change. In a narrow race every save was
    refused until the next start.
  - The banner says it for as long as it is true. A game exit, a failed connect or a failed export used to take the message away.
  - The size limit deletes nothing in a folder that is open only because the settings came late.
  - Settings that come late do not replace the export base address of the instance that is being inspected.
- **Snapshot diff (BUG-93):** the value range compares integers exactly with a typed fraction. `4503599627370496` passed a minimum of
  `4503599627370496.5`.
- **Why:** two more reviews of the settings code found these after build 1652. They are faults of that build, except for the value range.
- **Rejected:** giving a damaged file up at once (that is what lost a half-written one); saving over a damaged file that was deleted a moment
  ago (a program that replaces the file deletes it first, and the banner would name a backup that was not made).
- **How it was checked:** three reviewers with different questions, each followed by one that tried to refute what was found. What was left was
  one false banner and four wrong sentences, all corrected. With the old behaviour put back, 7 of the new tests fail, and 2 for the range.
- **Tests:** C# 3169 (1 skipped: it needs the right to create symbolic links), Rust 128 / 129, C++ 3368 / 3357, CE Lua 117 + 569,
  golden 2076 (9 games) + 41, `metadata-cli` type names 38 and paths 145, build scripts 38, none failed. No trim or AOT warning.
- **Sizes:** `DiscreteUI.exe` 61,339,136 bytes (AOT), sha256 `85c2ea757e12b637…`; `Discrete-IL2CPP.dll` 2,238,976, `f4c7f5ea1d76847b…`;
  `Discrete-Mono.dll` 1,688,064, `9f6a1b006c4bbadd…` (x86 1,517,568, `3bcae9abb8e4fb59…`); `metadata-cli.exe` 745,472, `4f338e7d66a468d3…`.
- **Not verified:** the program was not started and nothing ran in a game: LIVE-56.

-----

## 2027-01-02 (build 1652) — Exports are never cut off, a settings file that was not loaded is said, and big integers are compared exactly `[BUG-89-92-2027-01-02]`

- **Exports (BUG-89):** every export (`.CT`, `.csx`, `.h`, x64dbg, Ghidra, IDA, `il2cpp.h`) is written beside the target and then moved over it.
  Closing the program or a full disk leaves the old file. A read-only target, one another program holds, or a folder that takes no new file is an error.
- **Settings (BUG-90):** a `settings.json` that is damaged, held by another program or gone is said in the red banner. One that is held is never
  written over; it is read again every 2 seconds and taken over, with what was changed meanwhile. A damaged one is kept as `.bak`.
- **Snapshots are not deleted because of lost settings:** the limit that deletes old snapshots is off while defaults stand in for a file that was
  not loaded. With the default of 200 MB, following the advice to choose the own folder again would have deleted snapshots in it.
- **IL2CPP 2018.1 (BUG-91):** `UnityEngine.dll` lists only its own classes, so a search over all assemblies shows each class once. On the
  R-Type runtime the lists of all images go from 4536 rows to 3841, and no class is lost.
- **findFieldReferences** with an assembly that only forwards the class looks in the assembly that declares it, and names that one in each row, on
  IL2CPP and Mono. It used to find nothing there.
- **64-bit integers (BUG-92):** SPC, SPC group, the snapshot group search and *Find by value* compare integers exactly over the whole range,
  however the number is typed (`6.38000000000000001e17`). The live group search refuses a number whose fraction a double would round away
  (`638000000000000001.5`), because the rounded one would match an integer field.
- **Scans (TEST-12):** a thread that ended while a scan made its lists left its stack in them, and the scan could report the stack of its own worker.
  In a 32-bit game on 64-bit Windows, each thread's second, 64-bit stack is left out too.
- **AOBMaker and Connect (TEST-11):** Windows skips names in its pipe list while other pipes close: 8 of 522 listings missed a running AOBMaker, 11
  of 605 a game pipe. AOBMaker is asked for by name now, and the game list is read in one call; no miss in about 1,800 listings. With two games
  open, Connect could go to the other one without asking.
- **Speed:** SPC on 300,000 small integers takes about 90 ms instead of 77; on integers above 2^53 about 190 instead of 125.
- **Rejected:** writing an export in place when the move fails (it brings the cut-off file back); switching an open snapshot database when the settings
  come late; `decimal` or `Int128` for every comparison (slower, and wrong for float fields); listing the stacks before the regions (a game
  allocation that took over the addresses would be skipped).
- **How it was checked:** three groups in separate worktrees, each reviewed by an agent that wrote none of it; then the corrections were reviewed
  twice more. Corrected on the way: the banner's advice that would have deleted snapshots, a scan that skipped a live heap region when only its
  first page was given back, a settings file that came back late and was replaced by the defaults, and messages that stayed or went at the wrong time.
- **Tests:** C# 3158 (1 skipped: it needs the right to create symbolic links), Rust 128 / 129, C++ 3368 / 3357, CE Lua 117 + 569,
  golden 2076 (9 games) + 41, `metadata-cli` type names 38 and paths 145, build scripts 38, none failed. The x86 C++ tests failed in 7 of 45
  runs before the scan fix and in 0 of 60 after it. The publish build of the UI gave no trim or AOT warning.
- **Sizes:** `DiscreteUI.exe` 61,336,064 bytes (AOT), sha256 `7d6cec45b2be1140…`; `Discrete-IL2CPP.dll` 2,238,976, `cb94da655def30ba…`;
  `Discrete-Mono.dll` 1,688,064, `fe38f6536b66de3e…` (x86 1,517,568, `ed2f2dc259eb7d59…`); `metadata-cli.exe` 745,472, `848be806f630ddb3…`.
- **Not verified:** the program was not started and nothing ran in a game: LIVE-56. `Test_ValueScanDoesNotFindItsOwnHits` was never seen failing, so
  that the scan fix cures it is an assumption.

-----

## 2027-01-02 (build 1651) — Closing the program cancels a running capture, and the Scene search has a Cancel `[BUG-11-12-88-2027-01-02]`

- **Closing during a capture (BUG-11):** the capture is cancelled, the game is told to drop its session, and no partial snapshot stays. If unsaved
  snapshots bring up the question, *Cancel* there keeps the window open and the capture goes on. A game that does not answer holds the window
  for about 4 seconds at most; then the connection is closed, and the DLL drops the session itself.
- **Cancel of a capture:** pressed during the last step, the snapshot no longer appears in the list; pressed during the first step, the session in
  the game is ended, where it used to stay until the DLL's idle limit.
- **Scene tab:** a Cancel button for the search and for *Enable runInBackground*. What was found stays. The call that is out at that moment still
  runs in the game, which the tooltip says.
- **IL2CPP 2018.1:** nested classes are in the class list, as `Outer/Inner`. The cause was not the one in the backlog: on that runtime *every*
  nested class was missing, not one of two with the same name. On the R-Type Dimensions EX runtime `Assembly-CSharp` lists 982 classes, not 838.
- **Typed numbers:** the value range of the snapshot diff compares a float as a float, so a bound of 0.3 includes 0.3f, and compares large integers
  exactly. The delta of *Find by value* and of SPC allows the rounding of the two values, instead of a flat 1e-6.
- **Find by value, delta:** A and B stay on the picked snapshots when others are added or dropped; they were list positions before.
- **Files:** a hotkey or settings save that fails is shown. The window placement is written to a temporary file first. Bookmarks and hotkeys are
  read from their `.bak` when only that is left. The status text of a diff goes with the diff.
- **May need a change on your side:** deleting only a bookmark or hotkey file brings back the previous state from its `.bak`; delete both to start
  over. A delta of 0.1 no longer finds a double that holds widened floats unless a tolerance is typed.
- **Rejected:** keeping the part of a capture that had arrived (it would look complete); holding back a Windows sign-out for a capture; a cancel
  command for `callMethod` (a call already running in the game cannot be taken back); the `.bak` only when a `.tmp` is there too (a cleaner that
  removes the `.tmp` would make the data look lost).
- **How it was checked:** three groups in separate worktrees, each reviewed by an agent that wrote none of it; one ran the real dialogs in a
  headless window. They found eight small problems, all corrected: a double that moved in several steps between the snapshots was missed, a
  cancel could wait without limit for the game, the settings message stayed after another save had worked, and a test that failed by chance.
- **Tests:** C# 3051, Rust 128 / 129, C++ 3351 / 3335, CE Lua 117 + 569, golden 2076 (9 games) + 41, `metadata-cli` type names 38 and paths 145,
  build scripts 38, none failed or skipped. The publish build of the UI gave no trim or AOT warning.
- **Sizes:** `DiscreteUI.exe` 61,228,544 bytes (AOT), sha256 `45ab3c33a81f12c2…`; `Discrete-IL2CPP.dll` 2,237,440, `35e59a50cab87e82…`;
  `Discrete-Mono.dll` 1,687,040, `c54f72b291e4bb56…` (x86 1,516,544, `530aaea7952db7ea…`); `metadata-cli.exe` 745,472, `7a286f1fb5846d2f…`.
  The Mono DLLs and the CLI differ from build 1650 in the build number.
- **Not verified:** the program was not started and nothing ran in a game: LIVE-55. What was seen and left for the next round is BUG-89 to BUG-92
  and TEST-12.

-----

## 2027-01-02 (build 1650) — SPC and Pivot results go with their snapshots, and a bookmark that was not saved says so `[BUG-87-2027-01-02]`

- **SPC and Class Pivot:** results, scores and rankings go as soon as a snapshot they were made from is dropped, pruned, cleared or belongs to
  another game's database, with their status line and banner. Those of other snapshots stay. A run whose snapshot goes meanwhile says so.
  The address and class lookup of the Snapshot tab does the same. One class does this for all of them (`SnapshotResult`).
- **Started queries:** both Pivot scores, the class shortlist, the ranking, *Suggest key & run* and the snapshot diff use the boxes as they were at
  the click.
- **Suggest key & run** no longer runs with the old key when the suggested one is refused, and says why. It also says when another class was set
  during the scoring, where it used to end in silence.
- **Snapshot diff:** dropping a snapshot that is not part of the diff leaves the diff.
- **Bookmarks:** a save that fails is shown in the Inspector, and the pins are kept and tried again with the next save, until the program closes.
- **SPC progress bar** is visible in every run; it was inside a strip that an empty status line hid.
- **Changed on purpose:** the cross-session and cross-build banner comes with the result, not at the start of a run.
- **Rejected:** the Snapshot tab's own results on the same class (they also go for unsaved snapshots when the database closes, on purpose); running
  with the old key plus a warning (it looks like the run that was asked for); a retry inside the bookmark save (it would block the window).
- **How it was checked:** fixed in a worktree and reviewed by two agents, one for timing and one for what the user sees. They found six small
  problems; the hidden progress bar was the largest. All are corrected, each with a test that fails on the old behaviour except a comment.
  Two tests were unreliable and are corrected: two classes shared one bookmark file, and a search could end before the test looked.
- **Tests:** C# 2947, Rust 128 / 129, C++ 3349 / 3333, CE Lua 117 + 569, golden 2076 (9 games) + 41, `metadata-cli` type names 38 and paths 145,
  build scripts 38, none failed or skipped. The publish build of the UI gave no trim or AOT warning.
- **Sizes:** `DiscreteUI.exe` 61,032,448 bytes (AOT), sha256 `d014c06c7e8154af…`; `Discrete-IL2CPP.dll` 2,236,416, `1e788ca55f11e349…`;
  `Discrete-Mono.dll` 1,687,040, `ac9634cea9a7ee09…` (x86 1,516,544, `fc7c45e90f3b19ef…`); `metadata-cli.exe` 745,472, `6be519be9cd605b0…`.
  The DLLs and the CLI differ from build 1649 in the build number.
- **Not verified:** the program was not started and nothing ran in a game: LIVE-54. What was seen and left alone is BUG-88.

-----

## 2027-01-01 (build 1649) — Exported symbols keep every method of equal classes, and seven small UI and scan faults `[BUG-85-86-2027-01-01]`

- **Export Symbols (BUG-85):** a label that stood for several addresses ends in its assembly, and in `_rva<HEX>` where that is not enough, in all
  three formats. Labels that were unique do not change, also when an added suffix would give their name; `metadata-cli symbols` follows that last
  rule now too, with the golden files unchanged.
- **Group scan over all widths:** a range is cut to each width, as the single-value scan does, so -10 to 40000 also finds 16-bit fields. A range
  without a value in any width, or a reversed one, is refused and the rows stay.
- **Inspector:** a second click on a row that is still loading takes the first one back; before, the children could be listed twice.
- **Snapshots:** group results go with the database or the snapshots they came from, and so does a diff whose snapshot is pruned. The saved row
  holds the caps and the scope the capture ran with, not what the boxes say later.
- **Pivot, Find by value, SPC:** a run uses the boxes as they were when it started, and Pivot says so when the query was changed meanwhile.
- **Bookmarks:** those made without a connected game are shown and kept; the next one no longer replaces `bookmarks.default.txt`.
- **Symbol Finder:** a thread-static field in the auto-find grid has no offset instead of `0xFFFFFFFF`.
- **Not a bug:** Value Search cannot show an empty Current value for NaN or an infinity, because every scan and every next scan drops such a
  value. A test holds that now.
- **May need a change on your side:** labels of methods that shared one are different in a new export. A wide group range reads more fields and
  can reach the limit that shows "more matches exist than were read".
- **Rejected:** the assembly in every label (it renames all); ignoring the second click (a slow load could not be taken back); moving pins
  without a game to the next game that connects (nothing says which game they are from).
- **How it was checked:** two groups in separate worktrees, each reviewed by an agent that wrote none of it. It found two problems, both
  corrected: the expander was disabled while its row loaded, so the second click did nothing, and Find by value still read its boxes late.
- **Tests:** C# 2819, Rust 128 / 129, C++ 3349 / 3333, CE Lua 117 + 569, golden 2076 (9 games) + 41, `metadata-cli` type names 38 and paths 145,
  build scripts 38, none failed or skipped. The publish build of the UI gave no trim or AOT warning.
- **Sizes:** `DiscreteUI.exe` 61,015,040 bytes (AOT), sha256 `47518f1f1ada91d8…`; `Discrete-IL2CPP.dll` 2,236,416, `0f84e92a041ad06f…`;
  `Discrete-Mono.dll` 1,687,040, `49c11fbabbb3576b…` (x86 1,516,544, `a40212044c9684be…`); `metadata-cli.exe` 745,472, `ac2f24a5757ecb38…`.
- **Not verified:** nothing ran in a game, the program was not started, and no export was loaded into a debugger: LIVE-53. Problems seen next to
  the fixes and left alone are BUG-87.

-----

## 2027-01-01 (build 1648) — The other 72 findings of the old-code scan: messages that stay, files that survive, labels that differ `[OLD-CODE-LOW-2027-01-01]`

The low findings of the scan behind `[OLD-CODE-BUGS-2027-01-01]`, BUG-13 to BUG-84. The original text of each is in
[archive/old-code-scan-2027-01-01.md](archive/old-code-scan-2027-01-01.md).

- **Teleport, bookmarks:** a bookmark or hotkey file that cannot be read is no longer replaced: nothing is written until it can be read again, and
  what changed meanwhile is added. Bookmarks whose label starts with `#` come back. A registered combo pressed while one is being set goes to the
  box. An action's own error stays when the pose cannot be read again. Auto-detect is sure of a class only when it has one instance.
- **Inspector:** the sort, and rows opened or closed during a refresh, survive it. A message about something you did stays. A row that cannot be
  read stays closed and can be tried again; one that was open comes back by itself. Value columns sort as numbers. NaN and the infinities are
  shown (new reply key `value_kind`), a struct has a value across instances, and a fraction is refused for an integer.
- **Browser, windows, exports:** filtering keeps what is open. Closing a field window stops its scan in the game. Two Address Lookup records of
  one object have a symbol each. An `.idc` script survives a control character in a name.
- **Snapshots:** "" is a text and not a pointer. An assembly name may hold spaces. Deltas of 64-bit integers are exact. Memory, size, status,
  statistics and banner follow a load, an unload, a prune and a change of database.
- **Pivot, SPC, Value Search:** another class clears the fields of the last one. An array pivot without rows says why. An SPC bound that cannot be
  read stops the run. An aggregate width that cannot hold the value ends, and ranges are cut to each width. A scan uses the boxes as they were
  when it started. Auto-hide no longer hides `SystemManager` and the like.
- **DLL:** a struct key of a dictionary is shown by its members, and a class derived from `Dictionary` opens. A hit in a struct array names the
  member. The class in which a snapshot's budget ran out is marked. `callMethod` tells a null string, a string it does not show (new key
  `note`), NaN and the infinities apart.
- **A patched game is noticed on Mono too:** new `game_code_id` / `gameCodeId`, from the size and time of `GameAssembly.dll` or of every DLL in
  `Managed`. Older snapshots are marked "stale (other game version)", and Diff, SPC and Pivot warn. `game_build_id` stays the key of the saved
  files, so none is orphaned. The database gets one nullable column when it is opened; its version number stays, so older programs still open it.
- **CE Lua:** overloads that share a suffix are registered as `__Suffix`, `_2`, `_3` in the order of their tokens; before, none of them was. A
  method without an address registers nothing. Pipe errors are readable.
- **Tools:** `build /?` and `clean /?` print the help and do nothing else. `build.cmd` works in a folder whose name has a `)`. The elevated part
  of a deploy closes at Enter, reports a failure, and copies the x86 Mono DLL. `Inject-Dll.ps1` needs the DLL of the target's bitness alone.
  `metadata-cli` takes `.` and a trailing backslash, and finds games in a large Steam library.
- **May need a change on your side:** `build il2cpp` builds no x86 files any more; use `mono` or `dll`. A `metadata-cli symbols` label that stood
  for several addresses now ends in its assembly (332 labels in seven sample games, whose golden files were recorded again). `callMethod`
  answers `null` where it sent `0x000…` or "" for a string, and Lua gets real NaN and infinity numbers.
- **Rejected:** a cut-off text for a long string (a script cannot tell a part from the whole); `Assembly-CSharp.dll` alone as the version of a
  Mono game (an installed game was patched twice without it changing; the price is that a mod in `Managed` counts as a new version); adding the
  assembly to every label (it would rename all of them).
- **How it was checked:** nine groups in separate worktrees, most fixes with the old behaviour put back to see their tests fail. Reviewers that
  wrote none of it found 14 problems in the fixes, all corrected. The largest: `MoveNext` of a coroutine ranked above the methods worth calling,
  a table of free blocks listed as the largest types of a dump, and the `Assembly-CSharp.dll` one above.
- **Tests:** `build.ps1 -Target Test`: C# 2788, Rust 128 / 129, C++ 3230 / 3214, CE Lua 117 + 569, golden 2076 (9 games) + 41,
  `metadata-cli` type names 38 and paths 145, build scripts 38, none failed or skipped. The symbol label and installer tests passed too. New in
  `build.ps1`: `test_metadata_cli_symbols.py`, `path_resolver_test`, `test_build_scripts.py`, `test_install_ce_scripts.py`.
  The publish build of the UI gave no trim or AOT warning.
- **Sizes:** `DiscreteUI.exe` 60,969,472 bytes (AOT), sha256 `6549e34ca8a0a6f3…`; `Discrete-IL2CPP.dll` 2,234,880, `10e2d21c79f6dc2c…`;
  `Discrete-Mono.dll` 1,686,016, `57778999d4f91d20…` (x86 1,516,032, `7c9219a8f20104ff…`); `metadata-cli.exe` 742,400, `0238cf79421c3580…`.
- **Not verified:** nothing ran in a game or in Cheat Engine, the program was not started, and no deploy was run: LIVE-49 to LIVE-52. Both
  dictionary walkers and both snapshot loops are in `ExportAPI.cpp`, which no test links (TEST-1). That older programs open the database was
  tried with their SQL and not with a released binary. A test of the AOBMaker client failed now and then for a reason not found (TEST-11).
  Problems seen next to the fixes and left alone are BUG-85 and BUG-86.

-----

## 2027-01-01 (build 1647) — 31 bugs in code nobody had touched since August, one of which closed the app `[OLD-CODE-BUGS-2027-01-01]`

Code last changed before 2026-09-01 was read for bugs. 103 were confirmed; these are the one high and the 30 medium ones.

- **Teleport, Scene, method calls:** a speed or gravity button pressed while the game goes away no longer ends the app. A scene search stops at
  the first name the game refuses and says its list is partial. Undo is dropped with its target. `65` typed for a char is `A` everywhere, one
  character is that character, and longer text is refused. Send to CE keeps "Run on Unity main thread".
- **Inspector, Value Search:** a pin of a plain C# object is found again when its first field is 0. An enum field can be listed, frozen and
  written across instances at its own width. An aggregate scan with an unusable value says so instead of clearing the rows; "To" shows for
  either range. A double-click on a header or a scroll bar acts on no row. Headers sort in seven more grids of the AOT build.
- **Exports:** the root of an IL2CPP generic definition no longer has all fields at offset 0. "Copy CE field (relative root)" of an array slot
  writes its distance from the array; a list slot or a dictionary value comes with the `_items` / `entries` group, so it resolves when pasted
  under the collection.
- **Snapshots, SPC, group search:** a typed decimal meets a `System.Single` field as a float (`FieldNumber.cs`), deltas and range ends
  included. Array rows show their length, not an address. Raised caps stay on a 32-bit game. "Statics only" unticks itself again.
- **Pivot:** a suggested key holds no reference, array or tracked value, and there may be none. Objects that share a key are no change over
  time. A class without a key is still ranked when it has one instance or the snapshots are of one session. Dialogs show errors and progress.
- **DLL:** `aliveOnly` applies to `UnityEngine.Object` classes alone (new reply key `filter.alive_applied`). Snapshots walk arrays of classes
  without a namespace, set up no class on Mono, and on 32-bit stop at 80% of the address space. `refineGroupScan` fits a range to each width.
  A boxed struct is read past its header. IL2CPP 2018.1 lists each class once.
- **CE Lua, metadata-cli:** `registerClassSymbols` names each overload `.m_<Name>__<HumanSuffix>`. `type` / `method` refuse a name that
  several types have and list them; `Outer/Inner` or `index:N` picks one.
- **May need a change on your side:** on IL2CPP the plain `.m_<Name>` of an overloaded method is gone. Scripts that call `metadata-cli type`
  with a repeated name get exit 1. Records already in a cheat table keep the old thread choice until they are sent again.
- **Rejected:** a tolerance scaled to the delta (too small for a small move of a large value); keys from addresses within one session (they line
  up nothing in the next); a stability floor for keys (it refuses real ids of objects that come and go).
- **How it was checked:** seven groups fixed in separate worktrees, each with the old behaviour put back to see its tests fail. Two reviews by
  agents that wrote none of it found 15 further problems in the fixes, all corrected; the largest were symbol names that differ in case alone,
  list slots pasted one dereference short, and changing classes that dropped out of "Likely game-state".
- **Tests:** `build.ps1 -Target Test`: C# 2474, Rust 128 / 129, C++ 3107 / 3091, CE Lua 87 + 524, golden 2076 (9 games) + 41,
  `metadata-cli` type names 38, none failed or skipped. The publish build of the UI gave no trim or AOT warning.
  `build.ps1` now runs `test_metadata_cli_types.py` too.
- **Sizes:** `DiscreteUI.exe` 60,857,344 bytes (AOT), sha256 `e3f45b4b29313aad…`; `Discrete-IL2CPP.dll` 2,225,664, `863899161752816a…`;
  `Discrete-Mono.dll` 1,674,240, `007e5220c0f76dfc…` (x86 1,505,792, `1678d0f17e89d1c9…`); `metadata-cli.exe` 734,720, `8a24aac71134c912…`.
- **Not verified:** nothing ran in a game or in Cheat Engine, and the program was not started: LIVE-46 to LIVE-48. The handlers in
  `ExportAPI.cpp` are compiled but not under test (TEST-1). No test fails without the Mono snapshot change, and neither the freeze it avoids nor
  the 32-bit crash was reproduced. A class with one instance is ranked without a key, but a pivot of it still needs one picked by hand.
  Problems seen next to the fixes and left alone are BUG-12.

-----

## 2026-12-29 (no build change) — Farthest Frontier's IL2CPP build is a sample too, beside its Mono build `[TEST-SAMPLES-FF-2026-12-29]`

- **What changes:** Farthest Frontier (Unity 2022.3.62f3, metadata v31) is a golden sample (231 metadata checks, four `r2` entries) and an
  IL2CPP runtime sample (85 assemblies, with `baselib.dll`). The private repository grows by 22 MB.
- **Why:** the game ships both backends from one Unity version, and its Mono runtime is a sample already. It is the only such pair.
- **Proof:** the legacy parser rebuilt from `5748299` gives the same 444,416 `dump-parser` records except 21 string defaults. Of the
  other checks that differ, 46 `type` checks differ in the `default_*` fields alone and four are the `symbols*` ones. `rip` and
  `inst` match the kernels of that commit; `aob` and `chain` were changed on purpose later.
- **R-Type Dimensions EX, completed:** all its 54 differing `type` checks were compared the same way: the `default_*` fields alone.
- **Tests:** `build.ps1 -Target Test`: C# 2235, Rust 128 / 129, C++ 2994 / 2978, CE Lua 87 + 480, golden 2076 (9 games) + 41, none
  failed or skipped.
- **Not verified:** no test compares the two backends of the game with each other. Nothing ran in the game.

-----

## 2026-12-29 (no build change) — Tests read the private samples only, never an installed game `[TEST-SAMPLES-2026-12-29]`

- **What changes:** `metadata_golden.py`, `r2_golden.py`, the Rust real-file test and `build.cmd` take their games from the private
  repository and nowhere else. `fixtures.local.txt` is not read any more, its template is gone, and `build.cmd` replaces a
  `DISCRETE_METADATA_FIXTURES` from the shell. An installed game is read only when its path is given to a harness.
- **Why:** the list of installed games was used beside the samples. Builds 1645 and 1646 had to leave out four games that were no
  longer where the list said, and a game that had updated was reported as skipped.
- **New golden sample:** R-Type Dimensions EX (Unity 2018.1.9f2, metadata v24.0), 228 metadata checks and four `r2` entries. Its symbol
  export is refused, as documented for anything before v24.2; the harness now checks the refusal and that no file is left.
- **New IL2CPP runtimes:** R-Type Dimensions EX (v24.0), SaGa Frontier 2 Remastered (v29), Songs of Silence (v39). They ran v24 and v31 before.
- **New Mono runtimes:** six, one per set of exports the resolver meets: x86, `mono.dll`, and runtimes without the v2 gchandle pair.
  There was one x64 runtime before. 13 MB in all.
- **Runtime tests:** the sample's metadata now lies where a game's would, `<program>_Data` beside the program, so the class list
  read from `global-metadata.dat` on Unity 2018 is under test. Three checks assumed a newer runtime: the class-list exports,
  `il2cpp_class_get_static_field_data`, and a `DateTime` of 8 bytes (16 in the older class library).
- **Proof for R-Type:** the legacy parser rebuilt from `5748299` gives the same 89,666 `dump-parser` records except 362 string
  defaults, which it is known to misread. 173 of 228 checks are identical; the others looked at show those defaults and the
  `default_raw` field added since. `rip` and `inst` match the kernels of that commit; `aob` and `chain` differ, as they do on two
  older samples checked the same way, because those outputs were changed on purpose later.
- **Tests:** `build.ps1 -Target Test` with a `fixtures.local.txt` and a variable that both name a missing game: C# 2235, Rust 128 / 129,
  C++ 2993 / 2978, CE Lua 87 + 480, golden 1845 (8 games) + 37, none failed or skipped.
- **Not verified:** a whole build without the private repository was not run (the three sample tools were: they list nothing and say SKIPPED). v24.1, v27 and v35 to v38 still have no file (TEST-6, TEST-7).
  The CE Lua tests still use the installed Cheat Engine's Lua VM.

-----

## 2026-12-29 (build 1646) — Closing asks about unsaved snapshots, and values that are not strings no longer read as text `[BUG-FIXES-2026-12-29]`

- **Closing with unsaved snapshots (BUG-5):** the program asks "Save and close / Close without saving / Cancel", lists the snapshots,
  shows progress, and stays open with the reason when one cannot be saved or when the size limit removed one that was just saved.
  Before, they were dropped without a word. Two saves of one snapshot at the same time now write one row.
- **Strings (BUG-8):** a `System.String` field, dictionary key or value, or array slot that points at an object of another class shows
  `not a System.String object` and the pointer. The decoder judged only the characters; it now compares the object's header with the
  runtime's String class. The check starts once a first real string has carried that class, so a wrong lookup cannot turn strings into errors.
- **`walkArray`:** slots of a `string[]` carry their text or error beside `ptr`, at most 1048576 characters in one reply. The Inspector
  no longer reads those strings itself; with an older DLL it shows the pointer. An array string over 65536 characters says
  `implausible length`, as a field does. `fieldFilter` `empty` / `null` also match a pointer to a non-string.
- **Arrays of an unknown element type (BUG-7):** CE XML and CSX no longer write slots at pointer distance when the element may be a struct
  of unknown size; the array stays and the type is named as not resolved. The Inspector lists such slots, marked, but does not open or copy
  them. Open generic definitions (`T[]`) change most. **Cost:** a template array of an unresolved class that is a reference loses its rows.
  The stride of a struct or `Nullable<T>` with an unresolved member and no reported size is still an estimate.
- **Keep Foreground (BUG-2, not closed):** switched on while the game is in the background, it posts `WM_ACTIVATEAPP` and `WM_SETFOCUS`
  so a paused game can go on. `WM_ACTIVATE` is left out: `DefWindowProc` answers it with `SetFocus`, which could take the foreground.
- **Top bar (BUG-1):** the "Dev tool" reminder has its own column and shortens, down to nothing in a narrow window, instead of being
  drawn over the AOBMaker App status.
- **CE Lua (BUG-3):** the `io.open` fallback repositions the stream before each request, so a second request on one connection goes
  through. No Cheat Engine 7.5+ takes that path.
- **Unit tests (BUG-4):** they no longer write to `%LOCALAPPDATA%\discrete`. `AppDataPaths` is the one place that asks Windows for the
  folder, the test run redirects it, and a test fails when another file asks. The path of every shipped file is unchanged.
- **Already fixed, only the backlog was stale:** BUG-9 since build 1630 (`GroupProbeRule.h`), BUG-10 since build 1633 (`g_free`; seen on
  x86). Both got more test cover. **BUG-6** is left alone: a full fix takes every method address away from such a game.
- **Tests:** C# 2235, Rust 128 / 129 (also under the shipping profile), C++ 2967 / 2956, CE Lua 87 + 480, golden 2079 (metadata, 1 of 10 files skipped: no golden entry) + 45 (r2), all passed. After the
  C# run the real `bookmarks.default.txt` kept its time stamp. On eight x64 Mono runtimes hosted without a game, and on the IL2CPP
  samples, the String class found by name is the one real strings carry. A review of the change found eight defects, all fixed.
- **How it was built:** `build.ps1 -Mode Publish` per target, side by side, then the test suites side by side; the fixtures of four
  uninstalled games were left out, as for build 1645.
- **Sizes:** `DiscreteUI.exe` 60,744,192 bytes (AOT), sha256 `a6c19fe78d450f33…`; `Discrete-IL2CPP.dll` 2,211,840, `9d566a4ddeeafb7d…`;
  `Discrete-Mono.dll` 1,660,928, `cfb7e0faf6804ae5…` (x86 1,495,040, `293b14b3d3d447b2…`); `metadata-cli.exe` 729,600, `2c3331c2200bb3b8…`.
- **Not verified:** nothing ran in a game or in Cheat Engine, and the program was not started. String identity on 32-bit Mono, whether
  Unity goes on after the two messages, and the close question and top bar on screen are LIVE-43 to LIVE-45.

-----

## 2026-12-29 (build 1645) — NuGet packages updated: Avalonia 12.2.2, SQLite 3.55.0 `[NUGET-2026-12-29]`

- **What changes:** Avalonia 12.2.0 → 12.2.2, `SourceGear.sqlite3` 3.53.4 → 3.55.0, `Microsoft.Data.Sqlite.Core` 10.0.11 → 10.0.16.
  Tests only: xunit.v3 4.0.3 → 4.0.4, `xunit.runner.visualstudio` 4.0.1 → 4.0.2, `Microsoft.NET.Test.Sdk` 18.12.0 → 18.13.0,
  `Microsoft.Bcl.AsyncInterfaces` 10.0.11 → 10.0.16. No source changed.
- **Not taken:** SkiaSharp 4 and HarfBuzzSharp 15, because Avalonia 12.2.2 still asks for 3.119.4 / 8.3.1.3; the 11.0 line of the
  Microsoft packages, because the program targets net10.0. The SDK pin stays 10.0.404. No package has a known vulnerability.
- **Tests:** C# 2188, Rust 128 / 129, C++ 2709 / 2698, CE Lua 87 + 475 and `r2_golden` passed. `metadata_golden`: 9 matched, 1 skipped
  (the installed SaGa Frontier Remastered is a build without a golden entry; its golden sample passed). Locked restore passes for both lock files.
- **How they ran:** `build.cmd publish` wrote `dist\` but ended with exit 1. `fixtures.local.txt` on this machine lists four games that
  are no longer installed, and the Rust fixture test fails on a listed file that is missing. The Rust tests and `metadata_golden` were
  run again with the ten files that exist, which include the golden samples of those four games.
- **Sizes:** `DiscreteUI.exe` 60,709,888 bytes (AOT), sha256 `6ed10d8e944a7e4c…`; `Discrete-IL2CPP.dll` 2,206,720, `9633a509fed35efb…`;
  `Discrete-Mono.dll` 1,654,784, `06048c3095822fac…` (x86 1,489,408, `f9d4a9ea31cebafd…`); `metadata-cli.exe` 729,600, `22cbd28d9c4207e9…`.
- **Not verified:** the Rust tests under the shipping profile (release, static CRT) did not run for this build. The program was not
  started, so rendering and opening an existing snapshot database with SQLite 3.55.0 were not looked at.

-----

## 2026-12-29 (no build change) — Open work is one numbered list in plan.md, and the docs record when they were last gone through `[DOC-TIDY-2026-12-29]`

- **What changes:** every open item has an id (`BUG-`, `TEST-`, `LIVE-`, `WORK-`, `IDEA-`) in [plan.md](plan.md#open-backlog--todo). Live
  checks are grouped by the kind of game they need. Other documents name the id instead of keeping a list of their own.
- **What changes (record):** plan.md has a table with the date and the commit up to which the docs were read. The next pass reads
  only what changed since that commit.
- **Moved unchanged:** the old state notes, backlog and phase table to
  [archive/plan-backlog-until-2026-12-29.md](archive/plan-backlog-until-2026-12-29.md), and "Recent batches" to
  [archive/plan-batches-2026-06-to-2026-11.md](archive/plan-batches-2026-06-to-2026-11.md). Only relative links were adjusted.
- **Why:** plan.md was 201 KB, most of it finished work, and open items were also in about 20 other documents, in the
  "Not verified" lines of this log and in the audit's control table. Finding what is open meant reading all of them.
- **Dropped as done, after a look at the code:** retired Lua files in `dist\`; the `C4244` warning on x86; type-aware const
  literals; 32-bit Mono; hotkey rebinding; the fake AOBMaker pipe and the live CE XML fixture; `metadata-cli` for v31–v39 and methods.
- **Confirmed while checking (BUG-4):** a unit test writes `bookmarks.default.txt` into the real settings folder. Not fixed here.
- **Also:** links and section anchors that led nowhere in the current documents. The older archives keep links to deleted files.
- **Tests:** a throwaway script found no missing file, anchor, id or tag in the current documents, and the moved
  sections line for line in the archives. The header, the document map and the cross-PC steps of plan.md were rewritten. `check_all.py` passes.
- **Not verified:** whether a live check listed as open was done by hand and never written down.

-----

## 2026-12-28 (build 1644) — `dist\` is published again, with the region-list fix `[PUBLISH-1644-2026-12-28]`

- **What changes:** `dist\` holds the code of build 1643 (`[OWN-REGION-LISTS-2026-12-28]`); it was still build 1642. No source changed.
- **Tests:** `build.cmd publish` exit 0: C# 2188, Rust 128 / 129, C++ 2709 / 2698, CE Lua 87 + 475, golden 1617 + 33, all passed.
- **Sizes:** `DiscreteUI.exe` 60,612,608 bytes (AOT), sha256 `30d8f6af4d27965b…`; `Discrete-IL2CPP.dll` 2,206,720, `c65bd47eda49be72…`;
  `Discrete-Mono.dll` 1,654,784, `097bf07dc70b5024…` (x86 1,489,408, `c56d9a7a82cbd045…`); `metadata-cli.exe` 729,600,
  `bdfdde98774f177a…`.
- **Not verified:** the program was not started, and nothing was run in a game or in Cheat Engine.

-----

## 2026-12-28 (build 1643) — A scan no longer takes its own list of memory regions for objects `[OWN-REGION-LISTS-2026-12-28]`

- **What changes:** snapshots, `findInstances`, value and pointer scans and the address index no longer report a slot of the scan's
  own region list as an instance. It took a class struct that starts exactly where a memory region starts, so it was rare: one
  such "instance" in 2 of 42 runs of a sample game's runtime.
- **Why (product):** the lists of regions and of 1 MB chunks were on the process heap, which the scan reads too. An entry is
  `{base, size}`: with a class at `base` it looks like an object header, class pointer first, and a size passes for a monitor
  word. The lists are now in `OwnMemory`, which scans skip, like the other lists of a scan since `[OWN-HITS-2026-12-24]`.
  `EnumerateCommittedRegions` reserves room before it takes the block registry, because growing would need the same lock.
- **Why (test):** this began as the unstable x64 check `refused == 0` in `il2cpp_runtime_test.cpp`. For all 10 refused addresses
  that were captured the lookup said `no_klass_in_range`, and most were in blocks of the process heap: a word that passed for a header
  during the sweep, or the word behind it, had changed before the lookup. Two captures at the time of the sweep show a free heap block with
  the heap's own list links, and a block whose class word stayed while the word behind it changed. The lookup was right each
  time. The product fix removes one source of such words, not the heap's own.
- **Tests, sweep against lookup:** a refusal counts when a new sweep still reports the address and a second lookup still refuses
  it. The 40,000 pinned objects get no second chance. A failure now names class, address and reason.
- **Tests, metadata filter:** `kept * 20 <= raw` failed once in 60 runs for the same reason: with 32 hits the limit was one stray word.
  It asks 20 static classes now instead of 7 (105 to 174 hits); the limit is still 5%.
- **Tests, new:** a scan for the start of a region finds nothing but what is stored there, on x64 and x86.
- **Tests, negative control:** with the old lists the new test fails; with a lookup that refuses any monitor word, and with a
  filter that only looks at the alignment, the two checks fail on all three samples.
- **Tests, result:** the x64 test binary passed 24 of 24 runs, and 24 of 24 again after the change was moved onto build 1642. In 7 of
  the 48, one address had changed after the sweep, which the old check would have failed. C# 2188, Rust 128 / 129, C++ 2709 / 2698
  (was 2705 / 2694), CE Lua 87 + 475, golden 1617 + 33, all passed. `build.cmd dll` builds the DLLs as 1643.
- **Not verified:** nothing was run in a game, and no publish was made: `dist\` in the main checkout is still build 1642.
- **Seen, not changed:** the sweep also lists a few addresses for interfaces and abstract classes (`ICloneable`, `Array`), which
  cannot have instances. They are probably words of the runtime's own tables, with a small number or a private pointer behind them; the sweep
  and the lookup agree on them.

-----

## 2026-12-28 (build 1642) — Send to CE keeps drop-down lists, locks and colors with AOBMaker v20261227 `[AOBMAKER-V20261227-2026-12-28]`

- **What changes, Send to CE:** with the AOBMaker app and its CE plugin both at v20261227 or later, a table goes to CE with its enum
  drop-downs, the locks of its string records, colors and code pages. DiscreteUI asks both first: the app by the file version of
  the program that serves its pipe, the plugin by `GetCapabilities`. With an older one it works as before, and the status names the
  part that is too old. A table that is over the 10 MiB limit only because of its enum lists is sent without them, with its locks.
- **What changes, Address Lookup:** a string record sent to CE is locked. An entry with a string or a struct goes into the
  push folder like the scripts do. Both need plugin v20261227; the status says when the entry is at the root, and why.
- **What changes, unique AOB:** a pattern that the AOBMaker app itself warns about (the code changed or looks patched) is no
  longer marked as verified unique; the prologue pattern is used, with the reason.
- **What changes, CE XML:** a pointer back to the exported object is one row and no longer expands the object a second time. The
  Find entry selects its hit after CE has handled the click, which used to put the selection back on the entry, and recomputes
  the groups' addresses first, so a list the game has reallocated is searched at its new address. An older Find entry in the
  same table keeps working.
- **Why:** AOBMaker and UE5CEDumper moved on; the list is [sibling-sync-2026-12-28.md](sibling-sync-2026-12-28.md) (SYNC-42–49).
- **Docs:** the root cause recorded for `Stream size mismatch` was wrong: Lua reads a CRLF inside a long bracket as LF; CE's streams
  change nothing. `<Color>` is blue-first, not `RRGGBB`.
- **Review:** four reviewers and four verifiers on the diff; five findings held (status wording, a doc heading, and an untick
  check that could no longer fail), all fixed.
- **Tests:** C# 2188 (was 2157), Rust 128 / 129, C++ 2705 / 2694, CE Lua 87 + 475, golden 1617 + 33, all passed in the last run, after
  the publish. In the publish run one C# test still expected an old sentence; only the test changed after it. One C++ x64 check on a
  runtime sample (`il2cpp_runtime_test.cpp`, `refused == 0`) failed in 5 of 10 runs on the same, unchanged C++ code: it is unstable, and open.
- **Sizes:** `DiscreteUI.exe` 60,612,608 bytes (AOT), sha256 `b8cd9bfb753f9938…`; `Discrete-IL2CPP.dll` 2,206,208, `9bf3e34c9dee1bb4…`;
  `Discrete-Mono.dll` 1,654,784, `c1352e219216cb02…` (x86 1,488,896, `836db83819045951…`); `metadata-cli.exe` 729,600,
  `fbed90d11410cb0f…`. The C++ code is the one of build 1641.
- **Not verified:** nothing was run in Cheat Engine. The AOBMaker app and plugin on the PC are build 190, too old for the new path,
  so lists, locks and folders were tested against fake pipes and AOBMaker's source.

-----

## 2026-12-26 (no build change) — Ara Fell (Unity 2019.2, 32-bit Mono) is in the test matrix `[ARA-FELL-SMOKE-2026-12-26]`

- **What changes:** [test-matrix.md](test-matrix.md) has a row for Ara Fell, `2019.2.17f1`, Mono x86, run with the DLLs of build 1641.
- **Why:** the table had no Unity 2019.2 target. The version is detected, and the read-only commands work.
- **Tests:** a script on the pipe compared the answers with `ReadProcessMemory`; the counts are in the row. Its first run reported two
  failures, both from the script: it read null strings through their pointer, and compared per-frame timers across two frames.
- **Not verified:** DiscreteUI, Cheat Engine, writes, and a loaded save. No input was sent to the game.

-----

## 2026-12-25 (build 1641) — Symbol exports label methods only, no class at a wrong address `[SYMBOL-METHODS-ONLY-2026-12-25]`

- **What changes:** Export Symbols → x64dbg, Ghidra and IDA write the methods and no `Class_…` labels. The declaring class is
  still in the comment of each method (x64dbg, IDA) and in its label. `metadata-cli symbols` always did it this way.
- **Why:** the runtime allocates `Il2CppClass` structures outside `GameAssembly.dll`. A `.dd64` label is relative to that
  module, so a class label landed on a wrong address; in Ghidra and IDA it was outside the image and dead after a restart.
- **Protocol:** unchanged. `dumpIl2cppSymbols` still answers `kinds: ["class"]`; the UI no longer asks for it.
- **Comments:** the ones in the handler, `ProtocolModels.cs` and `SymbolExporter.cs` no longer place the classes in the module.
- **Tests:** C# 2157 (was 2156), Rust 128 / 129, C++ 2705 / 2694, CE Lua 87 + 475, golden 1617 + 33, all passed. The new test, with
  a class address below and one above the module, failed for both on the old exporters.
- **Sizes:** `DiscreteUI.exe` 60,553,216 bytes (AOT), sha256 `588d91f7de6e5bec…`; `Discrete-IL2CPP.dll` 2,206,208, `413e2819d14ca92b…`;
  `Discrete-Mono.dll` 1,654,784, `8f5912cba84843b7…` (x86 1,488,896, `bb39af9d3f830e81…`); `metadata-cli.exe` 729,600,
  `a35fe56e12f89057…`.
- **Not verified:** an export from a running game, and the import into x64dbg, Ghidra or IDA. No test covers the request that
  the main window sends; the exporters skip class rows whatever it asks for.

-----

## 2026-12-24 (no build change) — Release v1640 is published `[RELEASE-V1640-2026-12-24]`

- **What changes:** tag `v1640` on `main`'s merge commit `f4bc950` (PR #19); `release.yml` built
  `Discrete-v1640-win.zip` (37,493,924 bytes, sha256 `48373199375f1d08…`), and the maintainer published the release
  on 2026-12-24 with the rewritten notes: builds 1614–1640 against v1613.
- **Tests:** the draft's `.sha256` matched the zip; its `DiscreteUI.exe` is the AOT build (60,553,216 bytes, the local
  publish's size), its `build_number.txt` reads 1640, and its `pipe-protocol.md` equals the tag's. CI ran the release
  build on a GitHub Windows runner; the CE Lua tests and the checks on real metadata and runtime samples are skipped
  there, because it has no Cheat Engine and no private samples.
- **Not verified:** the agent that prepared the draft did not run the programs in the zip.

-----

## 2026-12-24 (no build change) — The docs say where the class addresses of a symbol dump really are `[SYMBOL-CLASS-ADDRESS-2026-12-24]`

- **What changes:** [pipe-protocol.md](pipe-protocol.md) and [export-formats.md](export-formats.md) no longer say that the
  class rows of `dumpIl2cppSymbols` lie in the `.data` of `GameAssembly.dll`. They are valid for one run of the game and
  have no module-relative offset; method rows are as documented before.
- **Why:** the runtime allocates `Il2CppClass` structures. In Farthest Frontier 0 of 5012 class addresses were in the module.
- **Open:** the exporters still write class labels, and a `.dd64` one lands on a wrong address. The comments in the handler,
  `ProtocolModels.cs` and `SymbolExporter.cs` still say what the docs said.

-----

## 2026-12-24 (build 1640) — Snapshots hold objects only, and scans of a large game end in seconds `[OBJECT-HEADERS-2026-12-24]`

Three findings of the live smoke of builds 1621-1636.

- **What changes (Mono):** snapshots, `findInstances`, the class-scoped scans and address lookup no longer take a slot of
  the runtime's own tables for an object. `excludeArena: false` turns the filter off, as on IL2CPP, and
  `scan_stats.excluded_matches` counts what it dropped.
- **What changes (IL2CPP):** a snapshot refuses a metadata word when the word behind it is any known class. It knew the
  ordinary classes and the generic ones in scope, but not the others, so it listed "instances" that address lookup refused.
- **What changes (speed):** group scan, value search and string search resolve their hits much faster, and so do the Mono
  heap walks. A group scan without a number type on Farthest Frontier did not end in 10 minutes.
- **Why (Mono):** a vtable pointer is also in the domain's list of vtables, in the `MonoClassRuntimeInfo` of every class, and
  in constants of compiled code. Only an alignment of 8 was asked for; bdwgc aligns objects to two pointers.
- **Why (speed):** every guarded read asked `VirtualQuery` first, and that call walks the pages of the region it lands in:
  3.8 ms for each hit without an object in a 6.7 GB game. The Mono walks followed every word that looked like a pointer and
  took an access violation for most. Both now use a list of regions taken once (`Memory::RegionListScope`).
- **Measured in running games:**

  | | Before | After |
  |---|---|---|
  | Resolving 6,000 hits (Farthest Frontier, IL2CPP) | 22.7 s | 0.07 s |
  | Group scan without a number type, no cap (same) | not done in 10 min | 36 s |
  | Snapshot, Farthest Frontier Mono (2.2 GB) | 130 s | 8 s |
  | Snapshot rows that address lookup refuses, IL2CPP | 66 of 500 (SaGa Frontier 2) | 0 of 700 (Farthest Frontier) |
  | Hits for classes without instances (`Math`, `Console`...), Silksong | 32 | 0 |

  Snapshot and `findInstances` counts agree for 409 of 409 classes in Silksong and 390 of 390 in Farthest Frontier Mono.
  The game was in different states for the before and after of the group scan: it used 6.7 GB then and 2.2 GB now.
- **Tests:** C# unchanged (2156), Rust 128 / 129, C++ 2705 / 2694 (was 2608 / 2601), CE Lua 87 + 475, all passed.
- **Sizes:** `DiscreteUI.exe` 60,553,216 bytes (AOT), sha256 `d9537d6970f59b17…`; `Discrete-IL2CPP.dll` 2,206,208, `7e3dcbd48e560df0…`;
  `Discrete-Mono.dll` 1,654,784, `26fa01c799fb0a9d…` (x86 1,488,896, `a55e17236e86c3be…`); `metadata-cli.exe` 729,600,
  `baae57d628ecba75…`.
- **Limit:** the legacy `mono.dll` keeps a plain pointer to the monitor behind the vtable, so a runtime structure with a
  pointer there looks like a locked object and stays: 15 of 35 such hits in Kingdom: Classic (x86).
- **Not verified:** the live runs used the DLLs of builds 1638 and 1639, whose sources differ from 1640 in nothing but the
  build number (1639) or the Mono walk (1638, IL2CPP only). x64 with the legacy `mono.dll`, SaGa Frontier 2 again, and the UI.

## 2026-12-24 (build 1636) — A bad argument or a game change is reported instead of giving a wrong result `[CALL-ARGS-AND-GAME-CHANGE-2026-12-24]`

The open item of build 1635 and the suspected bugs that the coverage measurement had listed. The Lua and C# fixes got a
test that failed first; the DLL's value checks moved into `ExportHelpers.h`, where `dll_core_test` covers them.

- **What changes (calls and writes):**
  - `callMethod` refuses a missing, `null` or fractional value for an integer, and a text for a bool. It sent 0 or cut the
    fraction. It and `setInstanceField` refuse a finite number that a float cannot hold; the game got infinity.
  - CE Lua: `unityGetPosition` returns three values, so `unityTeleportTo(a, unityGetPosition(b))` works. The `arg*`
    builders raise on `nil` and on a fraction. `argBool(0)` and `argBool("false")` are false.
  - A `string` in `fieldFilter` compares as Unicode. Every character outside ASCII was a `?`, so a Chinese or Japanese
    text never matched, and two different ones were equal.
  - Call method finds the names of a nested enum. For an enum that cannot be listed, a short number is sent as the number,
    not as an address. A reference, an array or a pointer still takes an address, and 0 is null.
- **What changes (after a game change):**
  - The export base address goes back to the one the user typed. The address of the inspected instance is no longer saved
    or used for the next game. The Symbol Finder is emptied and its running search ends.
  - Auto-detect and Detect by movement stop when the connection changes. They sent addresses of the old game to the new.
- **What changes (results that were wrong or missing without a word):**
  - Copied CE fields leave out static fields and name them; their address was the instance plus the static offset.
  - Symbol and `il2cpp.h` export report the DLL's error and the missing assemblies, not only the row cap.
  - Teleport and gravity report a position reply without bytes. It was read as (0, 0, 0). A CharacterController is
    switched on again when the call that switches it off breaks off.
  - A bookmark keeps its object when that object is behind the instance limit, and two classes of one name in two
    namespaces are two bookmarks.
  - Go to a found value opens the struct down to the member. A `List<T>` shows its count, not its capacity. A Scene node
    that failed to load says why and loads again when it is opened again.
  - Find by value refuses `7,5` (it was read as 75), and a tolerance or Delta that is not a number.
  - The Stat Finder stops at once on Cancel or when the game is gone.
- **What changes (settings):** the settings file is read while another program has it open, with a few retries. A file that
  could not be loaded is copied to `settings.json.bak` before the first save. It was replaced with the defaults.
- **Independent review:** five findings, all fixed before this build: a 0 typed for a class parameter was sent as an
  integer; a `float` argument of `callMethod` could still become infinity; `argString(nil)` sent the text `nil`; one
  refused child call hid all children in Show related; a bookmark could open a destroyed object.
- **Tests:** C# 2156 (was 2099), Rust 128 / 129, C++ 2608 / 2601, CE Lua 87 + 475 (was 378), all passed.
- **Sizes:** `DiscreteUI.exe` 60,553,216 bytes (AOT), sha256 `4142c0639518aacb…`; `Discrete-IL2CPP.dll` 2,203,648, `c9999e1d01dff88f…`;
  `Discrete-Mono.dll` 1,650,688, `5c1a1a7f4022f0f3…` (x86 1,484,288, `335b3d3e0be9c776…`); `metadata-cli.exe` 729,600,
  `3e512a05658c45d6…`.
- **Not verified:** a running game, and the windows themselves.
- **Limits:** an unlisted enum that is not an `Int32` underneath is still refused by the game's side
  (`arg_type_mismatch`). A type inside a constructed generic is not looked up, so its row stays a text box.

## 2026-12-24 (build 1635) — Teleport, speed, gravity and player detection work on games with one UnityEngine.dll `[ONE-ENGINE-DLL-2026-12-24]`

Found while the coverage of the tests was measured.

- **What changes:**
  - On a game older than Unity 2017.2 (Kingdom, LEAVES, Endless Legend) these find the engine classes: Teleport with its
    CharacterController switch, game speed and gravity, Auto-detect and Detect by movement, and in CE Lua
    `unityResolveTransform`, `unityGetPosition`, `unitySetPosition` and `unityTeleportTo`.
  - Inspect on a row of the Scene tab opens the GameObject in the assembly that the game has it in.
- **Why:** the callers try `UnityEngine.CoreModule`, then `UnityEngine`, but went on only after `class not found`. The DLL
  answers `assembly not found: UnityEngine.CoreModule` when there is no such image, so the second name was never tried.
  Player detection also kept the wrong assembly for the rest of the run. The Scene tab had `UnityEngine.CoreModule`
  written in. The old test used the text that such a game does not send.
- **One rule:** the three C# copies of the candidates and of the test are now `EngineAssemblies`. When no assembly has the
  class, the error names the missing module, not the single DLL that a split engine may not have.
- **Tests:** C# 2099 (was 2084), Rust 128 / 129, C++ 2571 / 2564, CE Lua 87 + 378 (was 368), all passed. The new
  `MonolithicUnityTests` drive a fake game that has only `mscorlib`, `UnityEngine` and `Assembly-CSharp`, with the DLL's
  own texts; one test fails when `ExportAPI.cpp` words them another way. The teleport, tweak, detection and Lua tests
  failed before the fix.
- **Sizes:** `DiscreteUI.exe` 60,506,624 bytes (AOT), sha256 `6776cba5fdc15fea…`; `Discrete-IL2CPP.dll` 2,197,504, `9514c444e47ac82d…`;
  `Discrete-Mono.dll` 1,644,032, `d60682583f074afc…` (x86 1,482,240, `a18e37ca7932a29b…`); `metadata-cli.exe` 729,600,
  `4d0af5971062ff88…`. The DLL sources did not change.
- **Not verified:** a running game. The one line that connects the Scene tab to the main window has no test.
- **Open:** `unityGetPosition` returns a fourth value, the read position of `string.unpack`. In
  `unityTeleportTo(a, unityGetPosition(b))` it arrives as `opts` and raises an error.

## 2026-12-24 (build 1634) — Capped lists say so, assemblies loaded later are recognised, the test scripts pick the right game `[LOW-FINDINGS-2026-12-24]`

Fourth and last batch of the review of the whole repository: the 37 findings that were left, all of low severity. One
(auto-refresh walks the previous instance) was fixed before.

- **What changes (limits are shown):**
  - Next Scan lists up to Limit rows, for a group scan too (its panel has the Limit box now), and says how many of how
    many. It stopped at 500 without a word.
  - Snapshot and SPC group search test every object and list up to 500 game matches and 500 engine matches, with the real
    totals. They stopped at 500 before the system filter, so engine objects could push out all the game's own.
  - Field across instances has a Limit box (default 256, up to 4096). A list that stopped there reads `256+ (limit
    reached)`, and so does the freeze status.
  - The Scene tab's "in scene" number is the length of the array, not the capped count.
- **What changes (values that are written):**
  - A number that is not finite, or too large for a `Single`, is refused in Write value and in the freeze. The first ended
    the freeze while its toggle stayed on, the second was written as infinity. The freeze now says why it does not write
    and goes on with the next valid number. When the loop ends for another reason, the toggle goes off and says so.
  - An emptied number box is refused. Call method and Write value sent the number that was there before.
- **What changes (other UI):**
  - Disconnect and a game exit clear the same things, now also Address Lookup, the bookmarks, the related objects and the
    Value Search results. A scan that still runs at that moment no longer fills the empty tab.
  - Run Pivot takes the class from the assembly that was picked. When the class is not there, it takes the one that has it
    and says so.
  - "Ignore system assemblies" matches whole names. It hid a game's own `SystemManager` or `MonoPlayer`.
  - The lookups on the Snapshot tab load A and B first. They called a snapshot that was not loaded "not captured".
  - Run group on the SPC tab follows the snapshot list, a late class list no longer fills the Browser, the save dialogs
    of the symbol exports and of `il2cpp.h` filter on the right extension, and a closed snapshot database is not locked
    any more.
- **What changes (CE):** a dictionary key that is a struct is an Array of byte up to the value; it was a pointer that
  could reach into the value. `mono_registerSymbolEx` finds methods with parameters on the installed CE.
- **What changes (DLL):**
  - Objects of an assembly that the game loads later are recognised. The class list was built once.
  - `whatIsAt` finds an object at the start of a region whose neighbour cannot be read.
  - Group scan: each slot can bring 256 fields into an object. One common value in a big array could hide the match of
    another slot. A refine reads only the width of the field, and names are kept once, which saves memory in a 32-bit
    game.
  - A string scan that is cancelled during the index build stops. It resolved every match the slow way first.
  - Mono: a snapshot leaves out objects that were collected between the walk and the decode, and `callMethod` does not
    invoke a method whose compile faulted.
  - IL2CPP: static enum fields of a snapshot are numbers, and `il2cppGetMetadataTypeFields` finds a type by name on
    metadata v24.0 / v24.1.
- **What changes (tools):**
  - The `Test-*.ps1` scripts use the pipe of one game and refuse to choose between several (`DISCRETE_PID` picks one). They
    used the old shared name, which could be the wrong game. `Test-SetInstanceField.ps1` can send its request.
  - `Inject-Dll.ps1` leaves the path in the target when the load thread has not ended.
  - A README.html that could not be made is noticed: the build falls back to README.md, and `publish` fails.
  - The smoke tools find this checkout by themselves. `comment_only_diff.py` and `comment_impact.py` exit 2 when git
    fails, and the first one knows raw, verbatim and Rust strings. Preview versions of Visual Studio are found.
- **Protocol:** [pipe-protocol.md](pipe-protocol.md) was compared with the handlers command by command and corrected. New
  keys: `limit_reached` in `listFieldValuesAcrossInstances`; `decodeStats.staleInstances` on Mono; `is_enum` and
  `is_value_type` in the IL2CPP `statics` rows, where any struct now has `fields`; `ok: false` when `snapshotBegin`
  refuses for memory. The UI still works with an older DLL.
- **Review:** two looks at these changes gave 13 and 8 findings. All are fixed. The two that mattered: walks that still
  ran could write old verdicts into the memo of a new class list, and a scan that ran while the game was left filled the
  tab that had just been cleared.
- **Tests:** C# 2084 (was 2005), Rust 128 / 129, C++ 2571 / 2564 (was 2503 / 2496), CE Lua 87 (was 78) + 368, golden
  1617 + 33, all passed. 47 old behaviours were put back in 27 files, and a test failed for each. `ProxySmoke.csproj` compiles; it
  was not run. Built with a newer SDK it had rewritten two lock files; [its README](../tools/smoke/README.md) now says
  where to build it.
- **Sizes:** `DiscreteUI.exe` 60,505,600 bytes (AOT), sha256 `af5fcb826a1724b7…`; `Discrete-IL2CPP.dll` 2,197,504,
  `f00d255ffea96360…`; `Discrete-Mono.dll` 1,644,032, `9dac46e3da5a90b7…` (x86 1,482,240, `57989a551766dce9…`);
  `metadata-cli.exe` 729,600, `c04152d6e5650a70…`.
- **Antivirus:** Bitdefender quarantined two files with the text of `Inject-Dll.ps1` outside the repository: the saved
  output of a command that printed it, and the editor's backup copy. The script in the repository is intact.
- **Not verified:** anything with a running game, and the Limit box on screen. `Inject-Dll.ps1` was read again but not run.
  No test covers the handlers in `ExportAPI.cpp`, nor that both ways to disconnect clear the tabs.
- **Open:** [pipe-protocol.md](pipe-protocol.md) and [export-formats.md](export-formats.md) say that the class addresses of
  `dumpIl2cppSymbols` lie inside `GameAssembly.dll`. The handler does not check it, and it needs a look in a game.

## 2026-12-24 (build 1633) — The Inspector keeps to the class on screen; searches and structure exports see struct members and inherited fields `[TARGET-AND-FIELDS-2026-12-24]`

Third batch of the review of the whole repository: 16 findings.

- **What changes (Inspector):**
  - Inspect on another class ends the find, the walk and the expand of the old one. Its instances were listed under the
    new class, and a click walked them with the wrong layout. The same holds for a bookmark recall that comes back late.
  - Auto-refresh goes on for the new target. It stopped while the box still showed an interval.
- **What changes (snapshots):**
  - Find by value looks inside inline structs, in array elements too, and `9410` finds a float `9410.0` without a
    tolerance.
  - "Likely game-state" and the array pivot read struct members (`_id.raw`). Each instance or element got the key
    `(missing)`, so they merged into one row.
  - SPC group mode uses the options it shows. "Statics only" and the class filter of single mode went on there unseen.
  - A query holds its snapshots until it ends, then drops what it loaded. The SPC group search kept them all, and Diff
    and Pivot could unload each other's, which left a wrong diff.
  - Open, prune, VACUUM and delete run off the UI thread. VACUUM of 240 MB held the window for 2.3 s.
  - An assembly listed twice, or loaded twice, counts once. The snapshot could not be saved.
- **What changes (exports):** nested classes in the `.csx` and in the structure mode of the CE XML show their inherited
  fields. The report names a generic base: IL2CPP has no offsets for one, so its fields are left out; on Mono they are
  written, and can be wrong when `T` is a value type.
- **What changes (other):**
  - Detect by movement picks its transforms from the first 4096. It took the first 600.
  - Symbol Finder and the key scoring read `<Health>k__BackingField` as `Health`.
  - `metadata-cli type` prints the value of a constant, typed from `GameAssembly.dll`. Numbers were printed as text.
  - On an old `mono.dll` the type names are freed (`g_free`). The list of every instance that a value scan keeps for
    the next width is given back when the client goes on to something else or leaves.
- **Protocol:** [`getClassInfo`](pipe-protocol.md#getclassinfo-both) and `dumpClassInfo` mark a generic definition whose
  offsets depend on `T` with `layout_open`. The UI still works with an older DLL.
- **Review:** three looks at these changes gave 19, 4 and 5 findings. All are fixed, but for the limit in "Left as it
  was". Among them: every generic base was left out at first, although Mono has correct offsets for a `Singleton<T>`.
- **Tests:** C# 2005 (was 1943), Rust 128 / 129, C++ 2503 / 2496 (was 2485 / 2478), CE Lua 78 + 368, golden 1617 + 33, all
  passed. With old behaviours put back in 13 files, 43 C# tests and 6 C++ checks on each architecture failed.
- **Golden:** 245 `type` entries recorded again and 28 `type` entries with the binary added. Old and new output were
  compared for each type of the seven samples: only the keys of the default value differ, and each text that is gone was
  empty, of a constant with another type, or not valid text.
- **Sizes:** `DiscreteUI.exe` 60,470,272 bytes (AOT), sha256 `8c41899e0065220f…`; `Discrete-IL2CPP.dll` 2,192,896,
  `d36126abaff190a2…`; `Discrete-Mono.dll` 1,638,912, `ed445ac527783d82…` (x86 1,479,680, `9d2d39dc62f5d0d7…`);
  `metadata-cli.exe` 729,600, `fa758264770f17fd…`.
- **Not verified:** anything with a running game. No test covers a capture whose database is replaced while it streams,
  nor `layout_open` on IL2CPP.
- **Left as it was:** a base class is looked up by name, first in the assembly of the exported class. Where two
  assemblies have a class of that name, the wrong one can be found. An older DLL does not send `layout_open`, so
  the report does not name such a base on Mono.

## 2026-12-24 (build 1632) — A value scan no longer finds copies of its own hits `[OWN-HITS-2026-12-24]`

- **What changes (Value Search, group scan):** the raw match count is the game's own again. Hits kept by an earlier scan,
  by an open session or by the scan still running are not found any more.
  - They counted toward the raw cap (1,000,000, or 50,000 in a 32-bit game). The cap keeps the lowest addresses, so
    copies could push out real matches above them.
  - They also counted toward `rawTruncated`, `truncated`, `droppedNonManaged` and `rawTotal`, and toward the 5000 hits
    that make the reverse index worth building. Below that, each one cost a lookup.
- **Why:** a hit keeps the value next to its address, on the heap that the scans read. The value is padded with zeros to
  8 bytes, so one `Int32` hit was also found as the other integer widths. In a group scan the lists of the first
  widths were there while the next ones ran.
- **How:** these lists live in `OwnMemory`, which `EnumerateCommittedRegions` skips: the hits of `ScanForValue`, the
  session candidates and leaves, the resolved group hits, the searched values of a group scan, and the values a group
  Next Scan reads. The per-chunk lists of all three scanners use an arena that goes back to the OS with the scan.
- **Text scan:** its hits hold an address and a length, no text, so the returned list stays on the heap. It still finds
  the needle of its own request, once.
- **Tests:** C# 1943, Rust 128 / 129, C++ 2485 / 2478 (was 2460 / 2453), CE Lua 78 + 368, golden 1589 + 33, all passed.
  The new test repeats a scan with 16,576 real matches, with earlier results held and freed and with sessions open and
  closed. On the old code it failed on both architectures, with up to 273,735 (x64) and 384,281 (x86) hits.
  `Test_ScanGoesOnPastALostPage` is back to a limit of 1000.
- **Sizes:** `DiscreteUI.exe` 60,397,568 bytes (AOT), sha256 `8ea043f9eb6e8aa5…`; `Discrete-IL2CPP.dll` 2,190,848,
  `dc13b601ac94c772…`; `Discrete-Mono.dll` 1,636,352, `dd8d1928daee99a2…` (x86 1,477,120, `51288b8babc19798…`);
  `metadata-cli.exe` 695,808, `9d1e303ac1bba19f…`.
- **Not verified:** anything with a running game. The effect on the handlers was read from the code; the test host does
  not compile them.
- **Left as it was:** the JSON of a request and its reply holds the values on the heap too: a few per request, and one
  for each row that is shown. A later scan can find those.

## 2026-12-24 (build 1630) — Instances, group scans, arrays and symbol exports no longer leave things out or show the wrong value without a word `[SILENT-RESULTS-2026-12-24]`

Second batch of the review of the whole repository: results that were wrong while nothing on the screen said so.

- **What changes (IL2CPP instances and snapshots):**
  - Find instances, List field across instances and the snapshots keep every object. They dropped each hit between the
    lowest and the highest `Il2CppClass*`, a span of 3.4 and 20.8 GiB in two games, with objects inside.
  - Metadata slots that hold a class pointer are told from object headers by the 16-byte alignment and the word
    behind them. They made up at least 26-39% of the rows in the snapshots checked.
- **What changes (memory scans):** a page that goes away while a scan runs costs that page. The pointer, value and text
  scans gave up the rest of the 1 MB block, so matches behind it were missing.
- **What changes (group scan):**
  - A field counts when the scan read the whole field the way it is stored. The low half of an `Int32` counted as an
    `Int16`, and with a range from 0 nearly every integer and pointer counted as a tiny float. A `UInt32` 4294967295 no
    longer counts as -1.
  - A slot with value 0 also searches the float widths with its tolerance.
  - The reply says `rawTruncated` when a slot had more matches than were read, and the UI says that an instance may be
    missing.
- **What changes (Value Search):**
  - Next Scan uses the Tol box. It used the DLL's 0.0001.
  - The "numeric" First Scan goes through every width. It stopped at the first one that filled the display limit. The
    widths take turns in the list, and Next Scan refines all of them.
  - Cancel keeps the widths that were finished and closes the one in flight. They stayed in the game for an hour. A Next
    Scan cancelled while the answer is on its way shows what the game now holds.
- **What changes (arrays):** `walkArray` takes the element class from the array itself, so `Vector3[]`, `Color[]` or an
  enum array of another assembly show their values. They were shown as 8-byte pointers. `element_layout` says what the
  stride rests on.
- **What changes (Inspector, Mono):** address, call and overload actions on an inherited method use the class that
  declares it.
- **What changes (exports):**
  - x64dbg `.dd64` addresses carry `0x`. x64dbg read them all as 0, so every label fell on the module base.
  - The Ghidra file has no `//` lines; `ImportSymbolsScript.py` stopped at them.
  - The live CE export of a jagged array or an array of lists uses pointers as its elements, not the leaf struct.
- **What changes (metadata-cli):** `symbols` and `code-modules` list every module. They ended at `__Generated`, so
  `mscorlib.dll` and what follows it were missing on current games; a module whose method table is filled at run time
  ended the list too. The seven golden samples now show 108 / 104 / 253 / 57 / 45 / 124 / 48 modules (were 106 / 100 /
  158 / 54 / 45 / 121 / 48).
- **Review:** four readers and a second reader for each finding: 9 findings, two of them the same, all confirmed and
  fixed. Among them: `Color32` and other overlapping layouts were lost by the new group rule.
- **Found on the way:** a test failed now and then in the full run. It was the memory-scan item above: in 48 repeated
  runs, 4 met 0.2-0.8 MB that the heap had given back during the scan, and all 4 still found the word.
- **Tests:** C# 1943 (was 1923), Rust 128 / 129, C++ 2460 / 2453 (was 2368 / 2362), CE Lua 78 + 368, golden 1589 + 33, all
  passed. With old behaviours put back in nine files, 12 C# tests and 27 / 28 C++ checks failed. A worker-pool test that
  depended on which thread starts first no longer does.
- **Golden:** the `symbols` checks of the seven samples were recorded again. Old and new output were compared first: no
  label, comment, Ghidra or IDC row was lost, and no row points into the middle of a function.
- **Sizes:** `DiscreteUI.exe` 60,397,568 bytes (AOT), sha256 `8a96d15218669a67…`; `Discrete-IL2CPP.dll` 2,195,968,
  `f5e14fa98c24e0f5…`; `Discrete-Mono.dll` 1,641,472, `608b2bb837b4c008…` (x86 1,470,976, `2f4ee2ced2282066…`);
  `metadata-cli.exe` 695,808, `b9e9844979912553…`.
- **Not verified:** anything with a running game, in the app window, or in x64dbg and Ghidra. The IL2CPP rules ran
  against the runtimes of three games in the test host.
- **Left as it was:** a value scan keeps its hits on the normal heap, so a later scan finds those copies as well. They
  are dropped as unmanaged, but they count toward the raw cap. In a test with 5 real matches, repeated scans reached
  397,546.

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
