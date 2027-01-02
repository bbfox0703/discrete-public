# Export Formats — CE XML / CSX / SDK Header / Debugger symbols

> The UI exports the currently-selected class as one of three single-class
> formats, plus a whole-process debugger-symbol dump driven from the
> Tools menu. All exporters live in
> [`ui/UnityDumpUI.Core/Services/Export/`](../ui/UnityDumpUI.Core/Services/Export);
> the single-class ones run client-side off the cached `getClassInfo`
> response (no per-export DLL round-trip), the debugger-symbol path
> takes one `dumpIl2cppSymbols` round-trip for the whole process.

---

## TL;DR — which format when?

| Format | What it's for | File extension |
|---|---|---|
| **CE XML (.CT)** | Drop-in cheat-table address list. Open directly in Cheat Engine. Live mode embeds real instance addresses → cheats work immediately without scanning. | `.CT` |
| **CSX (Structure Dissect)** | CE's "Structure Dissect" feature. Snapshot the class layout for offset-relative reuse across many instances of the same type. | `.csx` |
| **SDK header (.h)** | Plain C/C++ struct definition with `+0xNN` offset comments. For external consumers (mods, native tools, RE notes). | `.h` |
| **x64dbg `.dd64`** | Debugger label database — method entry points, module-relative to `GameAssembly.dll`. IL2CPP only. | `.dd64` |
| **Ghidra symbol text** | Same payload as `.dd64` but in `ImportSymbolsScript.py` format (absolute address). IL2CPP only. | `.txt` |
| **IDA `.idc`** | Same payload as `.dd64` but as a `MakeName` / `MakeComm` IDC script. IL2CPP only. | `.idc` |

UI entry points: single-class exports live on the Browser tab's class
context menu (**Export .h…**, **Export .csx…**, **Export .CT…**, plus
**Copy CE XML** / **Copy CE field**). Whole-process debugger exports
live on the connection bar's **Tools** flyout (**Export Symbols →
x64dbg / Ghidra / IDA**).

---

## 1. CE XML (.CT)

[CeXmlExporter.cs](../ui/UnityDumpUI.Core/Services/Export/CeXmlExporter.cs)

### Shape

```xml
<CheatTable>
  <CheatEntries>
    <CheatEntry>
      <ID>0</ID>
      <Description>"MainGame.PLY_WORK @ 0x..."</Description>
      <ShowAsHex>1</ShowAsHex>
      <GroupHeader>1</GroupHeader>
      <Address>00007FF6...</Address>
      <CheatEntries>
        <CheatEntry>
          <Description>"+0x10  HP : Int32"</Description>
          <VariableType>4 Bytes</VariableType>
          <Address>00007FF6...+10</Address>
        </CheatEntry>
        <CheatEntry GroupHeader="1">
          <Description>"+0x18  weapon : Item"</Description>
          <VariableType>4 Bytes</VariableType>
          <Address>00007FF6...+18</Address>
          <Offsets><Offset>0</Offset></Offsets>
          <CheatEntries>
            <!-- pointer drilldown — Item's fields rooted at *(addr+0x18) -->
          </CheatEntries>
        </CheatEntry>
        ...
      </CheatEntries>
    </CheatEntry>
  </CheatEntries>
</CheatTable>
```

Matches a CE "Save selected" round-trip exactly — opens cleanly in
CE 7.5+ without warnings.

### Live mode vs structure mode

- **Structure mode** (default for **Export .CT…**): root `<Address>`
  is the user-supplied **base** (e.g. `[GameAssembly.dll+12345678]`),
  fields are offsets from that base. Reusable across instances.
- **Live mode** (toggle "Use live data in CE XML" — Phase 10f): root
  `<Address>` is the **actual instance pointer** captured at export
  time. Pointer fields use the dereferenced child address; array
  slots get their slot data address. Cheats work the moment the .CT
  loads — no scan required. Good for one-shot debugging.

The right-click "Copy CE XML rooted here" / "Copy CE field" actions
on the Inspector grid (Phase 11.5) always operate in live mode rooted
at the right-clicked node — same code path, just scoped to a subtree.

### Pointer / array / value-struct routing

Each field is classified by `WalkedFieldKind` and rendered:

- **Scalar** (`int`, `float`, `bool`, `enum`): `<VariableType>`
  matching CE's primitive types (`4 Bytes`, `Float`, `Byte`, etc.).
  Enum fields carry a drop-down list of the members (see
  [Enum drop-downs](#enum-drop-downs)) and use the underlying integer type, engine and BCL enums
  (`UnityEngine.KeyCode`, `System.DayOfWeek`) included. When it cannot be told, the
  record is as wide as the reported size, else as the room to the next field up to 4
  bytes, else one byte.
- **Pointer** (managed reference type): wrapped in a `GroupHeader`
  entry with `<Offsets><Offset>0</Offset></Offsets>` for the deref.
  If `Drilldown depth > 0`, a child `<CheatEntries>` block walks the
  pointed-to class.
- **Array / List<T>**: indexed children at slot offsets (data-start
  varies — array header, List<T>'s `_items` array). `Array element
  limit` caps the number of slots emitted (default 16). When the element
  type cannot be resolved it may be a struct of unknown size: the array node
  stays (in live mode with its length or `_size` record) but has no slots.
- **Value struct**: inline child fields with offsets relative to the
  parent (no pointer indirection). Game structs and the engine's math /
  geometry / color structs expand; any other engine / BCL value
  (`LayerMask`, `System.Decimal`, `Nullable<T>`, …) is one inline leaf of its
  own size — `Array of byte` with a `<ByteLength>` when no CE integer type fits. So is
  a struct at the depth cap. A record never reaches past the value it stands for, so
  editing it cannot change the next one:
  - the size the runtime reports (`value_size` in
    [pipe-protocol.md](pipe-protocol.md)) is taken as it is;
  - without one, the size is what the members certainly occupy: no trailing padding
    (a `Pack` is not on the wire), and one byte for a member whose class does not
    resolve;
  - with neither (an open generic, a class that does not resolve) it is one `Byte`,
    marked `(size unknown)` in verbose mode;
  - a size that is known stands even where another field lies inside it: that is a
    member of the same explicit layout, not a neighbour. Only a guessed width ends at
    the next field, and the next field may belong to a base or a derived class.
- **Unknown type**: every type that is not a built-in is looked up by name,
  whatever its namespace, only to tell a value from a reference. An engine /
  BCL type that cannot be resolved stays a pointer-sized leaf: it may be a
  value, and CE would dereference it. When the next field is closer than a pointer, the
  leaf ends there.
- **String** (`System.String`): UTF-16 char buffer at `+0x14` after
  the standard string header. `<Length>` is in characters (CE doubles it for Unicode and
  adds the terminator): the decoded length, at least 1, or 64 when it is not known.
- **`<VariableType>`** is never `Pointer`: CE reads no bytes for it, so the value column
  would be blank. A pointer slot is `4 Bytes` (x86) / `8 Bytes` (x64), shown as hex.

#### String records are read-only

CE writes a typed string whole, plus its terminator, at the record's address; `<Length>`
does not limit the write (CE grows it to fit). A managed string is allocated at its exact
length, so a longer text overwrites the next object on the game's heap, and the string's
own length field stays stale. Every String record therefore carries
`<DropDownList ReadOnly="1">` with the single entry `*:…`: CE gives a record with a
drop-down list no inline editor, its list dialog leaves a trailing `*` entry out, and
with user input disallowed and nothing to pick it writes nothing. The value column still
shows the live string. `Editable string records` leaves the list out.

The list stops CE's value editor only. These still write the record: a multi-record edit
begun on another record, a parent record set to pass its value to its children, a hotkey,
a freeze, Lua's `memrec.Value`, and a user who empties the list in CE's Dropdown options.

### Options panel

| Option | Default | Effect |
|---|---|---|
| `Drilldown depth` | 1 | How many pointer dereferences to follow. 0 = pointer fields stop at the address. |
| `Array element limit` | 16 | Max array slots per array field. |
| `Collapse pointer/array nodes` | off | Render pointer / array as a single line instead of expanding children. |
| `Use live data` | off | Switch from structure to live mode (real addresses + walked array elements). |
| `CE XML base address` | inferred | Override for structure mode's root `<Address>`. |
| `Reserve a minimum string length` + `Min string length (chars)` | off / 32 | Floor every CE `String` `<Length>` to N characters, so a currently-short string still displays a longer value under a different save; a string already ≥ N is left as-is. `ZeroTerminate=1` keeps CE stopping at the real NUL. It sizes what CE reads and limits no write. A length that runs past the end of a mapped region makes CE show `??`. |
| `Editable string records` | off | Leave String records editable in CE: see [String records are read-only](#string-records-are-read-only). |
| `Enum drop-downs` | on | Enum records carry a drop-down list of the enum's members. See below. |
| `Fill empty array slots` | off | Assume every array slot holds data even when a slot is a null pointer or the whole collection is empty/unallocated (the game hasn't loaded that record yet). See below. |

#### Enum drop-downs

An enum record (a field, an array slot, a dictionary value, a flattened or
collapsed member; live and structure mode, and "Copy CE field") shows
`2 : Sword` in CE's value column and its value dialog lists the members. The
members come from `getEnumValues`, asked once per enum and export.

- **The record stays editable.** The list is never `ReadOnly`, so CE's dialog takes
  any number: a combination of `[Flags]` members, or a value the list does not hold.
  (The wire does not say whether an enum is `[Flags]`, and the list does not need to
  know.) CE opens its value dialog instead of the inline editor for a record with a
  list; turn the option off to keep the inline editor.
- **The value text is the one CE shows** for that record: decimal, signed or unsigned,
  at the record's width. A list belongs to one display form of one enum, and a record
  whose width is not the enum's own gets none. Members of equal value are listed once,
  under the first name. CE splits a line at its first `:`, so a `:` in a name is safe;
  a line break in one becomes a space.
- **One list per enum.** An enum one record uses has its list in that record. An enum
  several records use has its list once, in an `enum lists` group row at the end of the
  table, and the records carry a `<DropDownListLink>`. CE finds the owner by its
  description, without case, over the whole address list, so the owner is described by
  the enum, its assembly and the display form (`enum list: Assembly-CSharp!Game.State
  (4 bytes, signed)`; ASCII only, as CE converts the code page of a description but not
  of a link): two exports pasted into one table resolve to equal lists, and two enums of
  one name in two assemblies do not share one.
  Deleting the row leaves plain numbers in every record that links to it. When two
  exports brought two equal rows, CE knows the description only once: deleting either
  row may leave the records of both plain until the table is saved and loaded again,
  which finds the row that is left.
- **Which enum.** The DLL names the class of an enum field, and of an enum array's
  elements, in full (`enum_class` in [pipe-protocol.md](pipe-protocol.md)), so nested
  enums, enums inside a generic class and same-named ones are the right ones. Where it
  does not (an older DLL, a `List<T>`), the type name is looked up in its likely
  spellings; a name shared by two assemblies is then the one the exported class's own
  assembly finds first.
- **Send to CE** carries the lists when the AOBMaker app and its CE plugin are both
  v20261227 or later. With an older one they are left out, because the rows that hold them
  would be empty; so are they when the table is over AOBMaker's size limit with them. The
  status line says how many records show plain numbers. The clipboard copy of a table that
  could not be sent keeps them.
- **Bounds**: 512 members per list, 256 enums and 1 Mi characters of lists per export.
  A shortened or missing list is in the [report](#what-was-left-out), and a shortened
  shared list says so in its description. An enum whose members cannot be read (stripped
  metadata, a Mono without `mono_field_get_data`) has no list; after 8 answers in a row
  that say so the export stops asking. An enum that was not found only goes without.

#### `Fill empty array slots` (live mode)

Different save files populate different slots, so a live array is often
heterogeneous — some slots point at real instances, some are null (`0x0`), and
the whole list may not be allocated yet. Off, the exporter emits only what is
live now (null slots → bare `[i]` leaf, empty list → one watchable pointer). On,
every slot is templated so the CE table carries the full per-element structure
for any save:

- **Null pointer slots** in a populated array are filled from the **element
  class's metadata** (`GetClassInfoAsync` — no live object needed), addressed
  with the same relative deref chain (`+dataOff+i*stride`, `Offsets=[0]`) a
  populated sibling uses. Because no live pointer value ever enters the table,
  the slot re-resolves the moment the game writes an instance into it.
- **Polymorphic collections** — a collection declared as base type `T` that
  actually holds subclass instances (e.g. `LibraryItemData[]` holding `Book`
  entries with more fields). Walking each populated slot by its object header
  shows each slot's *real* runtime type, so a `Book` slot (many fields) sits
  next to a base slot (few) as structurally different rows. When type variance
  is detected across the populated slots, **every** slot is instead templated
  from the **richest** concrete type found (the one with the most fields), so
  the whole array is uniform and any slot resolves for a fully-completed save
  where it might hold the richest subclass. A **monomorphic** array (every slot
  exactly the declared type) keeps its faithful per-slot live walk (which also
  preserves live values and resolves generic instantiations metadata can't).
- **Empty / unallocated collections** (null handle or `List._items == null`) are
  filled with `Array element limit` metadata slots so the table is ready before
  the game builds the list.
- **String slots** reserve the **max** length observed across the array (floored
  by `Min string length` when that option is on), so the array reads uniformly.
- **Framework / engine reference** element types (`List<Transform>`,
  `SpriteRenderer[]`, `Unity.Entities.*`, `System.*` …) are **never** filled or
  fanned out — the framework skip always wins.

Metadata-filled bodies walk the base-class chain (inherited fields first, like
the live walk). Because a metadata `FieldEntry` carries no per-field
enum/value-type flag, an ambiguous game-type member is classified from the
member class's **base type** (`getClassInfo`'s `parent`): `System.Enum` → inline
leaf of its underlying type, `System.ValueType` → inline group (no deref, boxed
header stripped from the member offsets), otherwise a
reference → pointer-deref group; each recurses within `Drilldown depth`. Nested
collections inside a metadata body are emitted as watchable leaves (a metadata
layout lacks the live SZARRAY data offset, so a nested-array chain is never
fabricated). Only **reference** element classes are filled for the empty/
unallocated-collection case (exact pointer stride); a value-struct element array
whose handle is null falls back to a single leaf rather than risk a mis-strided
inline fill. Filled slots are emitted collapsed when `Collapse pointer/array
nodes` is on, so slots that stay null don't visually dominate the table.

---

### When an export fails

A field whose class cannot be resolved degrades to a leaf, the items of an array of
such a class are left out, and the export goes on. A
cancelled export, a lost pipe (the game exited) and a failed root walk in live
mode end it with an error: the clipboard and the file are left alone rather than
overwritten with a truncated table.

---

## 2. CSX (Structure Dissect)

[CsxExporter.cs](../ui/UnityDumpUI.Core/Services/Export/CsxExporter.cs)

### Shape

```xml
<Structures>
  <Structure Name="MainGame.PLY_WORK"
             AutoFill="0" AutoCreate="1" DefaultHex="0"
             AutoDestroy="0" DoNotSaveLocal="0" RLECompression="1"
             AutoCreateStructsize="1024">
    <Elements>
      <Element Offset="0"  Vartype="Pointer"  Bytesize="8"
               OffsetHex="00000000" Description="vtable" DisplayMethod="unsigned integer"/>
      <Element Offset="16" Vartype="4 Bytes"  Bytesize="4"
               OffsetHex="00000010" Description="HP : Int32"/>
      <Element Offset="20" Vartype="4 Bytes"  Bytesize="4"
               OffsetHex="00000014" Description="MAX_HP : Int32"/>
      <Element Offset="24" Vartype="Pointer"  Bytesize="8"
               OffsetHex="00000018" Description="name : System.String">
        <Structure Name="System.String">
          <Elements>
            <Element Offset="16" Vartype="4 Bytes" Bytesize="4" .../>
            <Element Offset="20" Vartype="Unicode String" Bytesize="128" .../>
          </Elements>
        </Structure>
      </Element>
      <Element Offset="32" Vartype="Pointer"  Bytesize="8"
               OffsetHex="00000020" Description="weapon : Item">
        <Structure Name="Item">
          <Elements>
            <!-- Item's own fields, rooted at offset 0 within the pointed-to allocation -->
          </Elements>
        </Structure>
      </Element>
    </Elements>
  </Structure>
</Structures>
```

Matches a CE "Save structure" round-trip. Open in **Memory View →
Tools → Dissect data/structures…** then **File → Open dissect
data**.

### Strings

Within the drilldown depth a `System.String` (a field, an array or list slot) is a
pointer to the string object's `length` (4 Bytes at `2*ptr`) and text (`Unicode String`
at `2*ptr+4`, so `+0x14` on x64 and `+0x0C` on x86). A CSX `Bytesize` is in **bytes**,
where the `<Length>` of a cheat table is in characters. A layout knows no length, so the
text window is 64 characters, or `Min string length` when that is longer. CE reads the
whole window, and shows nothing for a string whose window runs past the end of mapped
memory. Editing the text in CE writes the typed string whole into the game's buffer:
keep it no longer than the current one.

### When to use

CSX represents the **schema** of a class, with offsets relative to
the start of the allocation. Once loaded into CE, you point Dissect
Data at any instance address and CE renders the same field layout.

CE XML (.CT) is the right choice when you want a cheat-table that
just opens and works. CSX is the right choice when you want CE's
"explore this struct over many instances" workflow.

### Live mode caveat

CSX is structurally an **offset-relative** format. There's no
"absolute address" notion to embed — so live mode doesn't apply
here. The "Use live data" toggle on the Browser only affects CE XML.

---

## 3. SDK Header (.h)

[SdkHeaderExporter.cs](../ui/UnityDumpUI.Core/Services/Export/SdkHeaderExporter.cs)

### Shape

```cpp
// Generated by Discrete — SDK header
// Class:    MainGame.PLY_WORK
#pragma once
#include <cstddef>
#include <cstdint>

#pragma pack(push, 1)
struct PLY_WORK {
    uint8_t _pad_0000[0x10];    // +0x0  object header / padding
    int32_t HP;    // +0x10  System.Int32
    int32_t MAX_HP;    // +0x14  System.Int32
    void* weapon;    // +0x18  MainGame.Item
};
#pragma pack(pop)

static_assert(offsetof(PLY_WORK, HP) == 0x10, "PLY_WORK::HP offset mismatch");
// ... one per member
```

### Field rendering

- **Primitives**: `int32_t`, `uint64_t`, `float`, etc. via
  [UnityTypeMap.cs](../ui/UnityDumpUI.Core/Services/Export/UnityTypeMap.cs).
- **Reference types**: `void*` (`uint32_t` on x86) with the managed type in the
  comment.
- **Unity math structs** (`Vector3`, `Color`, …): by value; their definitions
  are written at the top under `DISCRETE_UNITY_MATH_TYPES` when one is used.
- **Other value structs**: `uint8_t name[0xNN]`, or a comment when the size is
  unknown. **Enums**: their underlying integer type.
- **Names**: a member that repeats, is a C++ or compiler keyword or a C library
  macro, or is named like a type the struct spells (`Color Color;`) is renamed;
  the comment then carries `[name: <managed name>]`. A struct named like a
  keyword or a math type gets a `_`.
- **Static fields**: skipped (don't sit in the instance).
- **Literal fields** (`const`): skipped.

### Inheritance

When `GetClassInfoResult.Parent` is populated, parent fields are
emitted first under a `/* inherited from <ParentNamespace>.<ParentName> */`
banner, oldest base first. Caller (the Browser VM) is responsible
for fetching parent class info via `BackendAdapter.GetClassInfoAsync`
and threading it through as the `ancestors` list (oldest → newest).

This matches what dnSpy / IDA's class-explorer would emit for the
same class.

### When to use

- **External RE tools** (IDA, Ghidra, x64dbg) that consume C headers.
- **Native mod authors** building patches that need to know the layout.
- **Documentation** for a game's class hierarchy.
- **Diff-checking** layouts across game versions (text-diffable).

### Whole-game variant — `il2cpp.h` batch export

Phase C of [il2cppdumper-comparison.md](il2cppdumper-comparison.md).
The single-class flow above scales poorly when you want every class
at once — call it 5K-200K times per game. The Tools-menu **Export
il2cpp.h (whole game)…** entry walks every user assembly in one go
and concatenates an Il2CppDumper-equivalent `il2cpp.h`, with one
big difference: method **AOT addresses** are inlined as trailing
comments per class. Il2CppDumper's own `il2cpp.h` only has field
layouts (it puts method addresses in `dump.cs` / `script.json`).

[Il2cppHeaderBatchExporter.cs](../ui/UnityDumpUI.Core/Services/Export/Il2cppHeaderBatchExporter.cs)

Shape:

```cpp
// auto-generated by Discrete — whole-game IL2CPP header (C++)
#pragma once
#include <cstdint>

// ============================================================
// Assembly: Assembly-CSharp  (3128 classes)
// ============================================================

// Class: Game.Player
// inherits UnityEngine.MonoBehaviour
#pragma pack(push, 1)
struct Game_Player {
    uint8_t _pad_0000[0x10];    // +0x0  object header / padding
    int32_t HP;    // +0x10  System.Int32
    int32_t MAX_HP;    // +0x14  System.Int32
    void* weapon;    // +0x18  Game.Item
};
#pragma pack(pop)
// Methods (AOT entry points, GameAssembly.dll absolute):
//            .ctor    @ 0x00007FF600001000    token=0x06000001
//            TakeDamage    @ 0x00007FF600001100    token=0x06000002
// [static]   ResetCache    @ 0x00007FF600001200    token=0x06000003
```

Key differences from the single-class `.h`:

- **Fully-qualified struct names**: `Game_Player`, not `Player`. Matches the
  debugger-symbol label naming so you can cross-reference between the `.h` and the
  `.dd64` / `.idc` / `.py` files. Classes that would share an identifier (the same
  class in two assemblies, `A.B` + `C` and `A` + `B_C`, obfuscated names) get a
  suffix: the assembly (`Game_Foo__Plugins`) or a number. A name depends on the set
  of classes, not on their order; the `// Class:` line says which class it is.
- **It compiles** as C++11 or later (`HeaderCompileTests` runs `cl /Zs` over a
  synthetic pool where MSVC is installed): members sit at their offsets through
  1-byte packing and explicit padding, names are made safe as above, the math types
  used are defined at the top.
- **Value types are their inline layout** (the boxed header is stripped, trailing
  padding included) and are held by value (`Game_Stat stat;`); an enum is
  `enum class Game_Kind : uint8_t {};`. Either is written before the first struct
  that holds it, so it may appear under another assembly's banner; its own place
  then says `is defined above`. A struct's size is the reported one, else that of its
  resolved members, bounded by the least room a field of it has; a type outside the
  dumped assemblies (an engine enum) is the shape the runtime reports for the field,
  else the bytes it has room for. A guess never makes a struct larger. Engine value
  types other than the math structs are bytes.
- **A generic definition has no members** (`Game_Pool_1`): IL2CPP gives its fields no
  offsets, so a comment in the struct lists them. Its methods follow as usual.
- **No flattened inheritance**: each struct declares only its own
  declared fields, with a `// inherits <Parent>` banner so the
  reader walks the chain manually. Avoids the depth-first explosion
  on the ~200K-class IL2CPP games in our corpus (single-class
  exporter still does flatten when called with explicit ancestors).
- **Soft-fail per class**: a `getClassInfo` error on one class emits
  `// SKIPPED <class> — getClassInfo failed` instead of tearing the
  whole dump down. The status bar surfaces the skip count.
- **Mono support**: the menu greys out (same `CanExportSymbols`
  gate as the debugger-symbol exports) — Mono JIT addresses don't
  survive a restart, so the method-address trailer would be lies.

### Manual live-verification steps

After any change to `Il2cppHeaderBatchExporter.cs` or the wiring,
run this against a real IL2CPP game. The unit tests in
`UnityDumpUI.Tests/Il2cppHeaderBatchExporterTests.cs` cover rendering
shape but can't catch live-RPC regressions.

1. Launch any IL2CPP game from the test matrix (e.g. Heroes of Might
   and Magic: Olden Era — v31 IL2CPP x64).
2. Inject `Discrete-IL2CPP.dll` via DiscreteUI's Inject & Connect.
3. Wait for the connection bar to show `Connected · IL2CPP · …`.
4. Click the Tools menu → **Export il2cpp.h (whole game)…**.
5. Save somewhere; wait — large games take ~20-40 seconds. The
   View log surfaces `export il2cpp.h: <assembly> — N classes
   emitted so far` every 200 classes.
6. Open the file. Spot-check:
   - Assembly banners present, one per user assembly.
   - Struct names are FQN (e.g. `UnityEngine_GameObject`).
   - At least one well-known class has plausible field offsets
     (`UnityEngine_Transform.m_CachedPtr` at `+0x10` on x64).
   - Method-address trailer lines look like real `GameAssembly.dll`
     absolute addresses (typically `0x00007FF6...`).
   - No `// SKIPPED` markers on common BCL types — those mean the
     pipe layer regressed on `getClassInfo`.

---

## 4. Debugger symbols — x64dbg `.dd64` / Ghidra / IDA `.idc`

[SymbolExporter.cs](../ui/UnityDumpUI.Core/Services/Export/SymbolExporter.cs)

Whole-process symbol dump targeted at static-RE workflows: load the
output into a disassembler so every AOT method entry (`.text`) gets a
human-readable label. Triggered from the Tools menu while connected
to an IL2CPP game.

### How it differs from the single-class exporters

- **Source**: one `dumpIl2cppSymbols` round-trip across every user
  assembly, not a per-class `getClassInfo`. The DLL emits flat
  `SymbolDumpRow`s (address + label inputs); the UI asks for
  `kinds: ["method"]` and renders them.
- **Default assembly filter**: passes the assembly list through
  `SystemAssemblyFilter.SelectUserAssemblies` so system /
  `UnityEngine.*` / `Unity.*` / BCL DLLs don't bloat the output.
- **IL2CPP only**: the Mono backend leaves the menu greyed out. Mono
  managed methods JIT into dynamic pages with no module-relative
  offset, so a snapshot can't survive a game restart in a debugger.

### Label naming

Single source of truth: `SymbolExporter.AssignLabels`, over `BuildLabel`. Every label is
sanitised to `[A-Za-z0-9_]` (spaces / `.` / `/` / `<` / `>` / `` ` ``
collapse to `_`).

The shape is `<Namespace>_<Class>__<Method>[_<HumanSuffix>]`, for example
`Game_Player__TakeDamage_int`.

The `HumanSuffix` comes from the backend's
[`MethodSignatureFormat.h::MakeHumanSuffix`](../dll/src/shared/MethodSignatureFormat.h)
and matches `findMethodInstances` byte-for-byte:

- 0 args → `noargs`
- 1 arg → C# keyword (`int`, `float`, `string`) or last-segment of the
  type name
- N same-typed → `<N><Short>` (e.g. `3float`)
- N mixed → `<S0>_<S1>_...` (e.g. `string_Card_Point`)

Without the suffix, every `Update`/`Start`/`OnEnable` (Unity message
methods) would collide across hundreds of classes. The suffix is what
keeps x64dbg from silently dropping all-but-one of every overload set.

A debugger keeps one address per name. A label that would stand for several addresses
(the same class in two assemblies) therefore gets the assembly of each method behind it,
sanitised and without `.dll`: `Player__Run_noargs_Game_Core`. Where that is not enough (two
assemblies whose names become equal, two overloads whose parameter types have one short
name, or a name that another method has already) the offset in the module follows:
`..._A_1_rvaAB10`. Without the module's base it is the absolute address. All other labels
stay as above, also those of methods that share one label and one address because the
linker folded equal code. The three formats use the same labels, and they do not depend on
the order of the rows. [`metadata-cli symbols`](metadata-cli.md) has the same rules.

### Classes have no label

The runtime allocates the `Il2CppClass` structures while the game runs. They are not
inside `GameAssembly.dll` and move on every start, so a label file for that module
cannot hold them. The declaring class is in the comment of each method (`.dd64`, `.idc`)
and in its label. A script that wants the pointers of the current run asks
[`dumpIl2cppSymbols`](pipe-protocol.md#dumpil2cppsymbols-il2cpp) for `kinds: ["class"]`.

### Per-format details

#### x64dbg `.dd64`

```json
{
  "labels": [
    { "module": "GameAssembly.dll",
      "address": "0x5A3740",
      "manual": true,
      "text": "Game_Player__Update_noargs" }
  ],
  "comments": [
    { "module": "GameAssembly.dll",
      "address": "0x5A3740",
      "manual": true,
      "text": "Assembly-CSharp:Game.Player" }
  ]
}
```

- `address` is **module-relative HEX with** a `0x` prefix. x64dbg reads the
  field with the format `0x%llX`; without the prefix every address is 0, and all
  labels land on the module's base. The module's base is added at load time.
- Method rows always get a paired comment (`{Assembly}:{Namespace}.{Class}`)
  so the disassembly user can see the declaring class without expanding
  the label.
- When the backend can't locate `GameAssembly.dll` (`moduleBase` = 0)
  the renderer falls back to absolute hex so the labels still load,
  just without rebase support.

Import via: Tools → Database management → Import.

#### Ghidra symbols (`.txt`)

```
Game_Player__Stop_noargs 0x00007FF6CAFEBABE f
Game_Player__Move_Vector3 0x00007FF6DEADBEEF f
Game_Enemy__Move_Vector3 0x00007FF6DEADBEEF l
```

- Absolute hex with `0x` prefix (Ghidra wants it that way).
- No comment or blank line: the script reads every line as a symbol and stops at
  one that is none.
- Type letter: `f` for the first method of an address, which names the function there, and
  `l` (a label) for each further one. The linker folds equal code, so several methods can
  share an address; a second `f` would replace the name that the first one gave.
- The addresses are those of the running game, where Windows chose the place of the module.
  Before the import, set the image base in Ghidra (Window → Memory Map → Set Image Base) to
  the base of `GameAssembly.dll` in that run of the game.
- Import with Ghidra's `ImportSymbolsScript.py` once the `GameAssembly.dll` image is loaded
  into the project. Ghidra 12 ships the script in its Jython extension, which is not
  installed by default: install it under File → Install Extensions in the
  project window and restart Ghidra.

#### IDA `.idc`

```c
#include <idc.idc>

// Generated by Discrete — IDA Symbol Import
static main() {
    MakeName(0x00007FF600009999, "Game_Player__TakeDamage_int");
    MakeComm(0x00007FF600009999, "Assembly-CSharp:Game.Player");
    ...
}
```

- Absolute hex (IDA's IDC accepts that shape natively).
- Method rows pair `MakeName` + `MakeComm` (declaring class
  qualifier). Quotes and backslashes inside the qualifier are escaped and
  control characters become spaces — though sanitised labels can never
  produce them, the comment payload isn't sanitised.
- Run from File → Script file… after loading `GameAssembly.dll`.

### Cost guidance

A typical Unity 2022 IL2CPP game with `Assembly-CSharp` + 4-5 user
assemblies produces 30k-100k rows in 1-3 seconds. The 1,000,000-row
safety cap (`limit: 0` request → unlimited up to cap) hasn't been
reached in any test game so far; when it does, the response carries
`truncated: true` and the UI surfaces a banner.

---

## Common helpers

### What was left out

An export that leaves something out says so on the status line, in compact mode too, and
in the View log. A cheat table also carries it as an XML comment ahead of
`<CheatTable>`, which CE skips; a `.csx` has no comment (CE's structure loader takes
every child node for an element). A `.h` has no such summary; a comment stands where a
member is missing.
[ExportReport.cs](../ui/UnityDumpUI.Core/Services/Export/ExportReport.cs) counts, for one
render:

- collections with more items than the array limit (and the longest one), dictionaries
  cut by the walk, layout-only collections whose length is not known, and collections
  not listed because the limit is 0;
- objects, structs and collections not expanded because of the drilldown depth, and
  references back to an object being expanded;
- objects and arrays that could not be read (an object without fields was read);
- types nothing is known about, by name: a field of one is an opaque value, the items
  of an array of one are left out;
- generic definitions without offsets (IL2CPP), by name: their fields are left out;
- shortened and missing enum lists.

Engine and framework objects are not followed by design and are not counted. The slots
of a `List<T>` are its capacity, so it is cut only when its `_size` is more than what was
written; when that cannot be read the report says that the item count is not known.

**Output bound.** `ExportOptions.MaxOutputChars` (256 Mi characters) bounds what one
render of a cheat table or a `.csx` may produce. Every loop that emits checks it and the
cancellation; at the bound the render stops, closes what is open, and says `STOPPED at
the output limit`. The file loads and is not complete. It protects the UI's own memory
(the builder, the string and the clipboard each hold the text); CE has no such limit.

### Inherited fields in nested structures

Structure mode of the CE XML and the `.csx` follows pointer fields and reference-array
slots into other classes. Such a class always shows the fields of its base classes too,
oldest base first; the root class shows them when *Show inherited members* is ticked. The
walk up ends at the first engine or framework base (`MonoBehaviour`, `System.*`). A base
whose class info cannot be read is named in the report above.

A generic base (`Pooled<T>`) is known by its definition only:

- IL2CPP gives a definition no offsets. Its fields are left out, the report names it, and
  the walk goes on with its own bases.
- On Mono the offsets of a definition are written. Where they depend on `T` (`layout_open`
  in [`getClassInfo`](pipe-protocol.md#getclassinfo-both)) they hold when `T` is a class,
  and the report names the base: with a value type for `T` they can be wrong.

The same goes for the root class, in the SDK header too, and where the live export writes a
layout from metadata (an empty reference). Without offsets the root keeps its bases and
loses its own fields; both headers list those in a comment, with their types. A cheat table
of selected fields leaves them out as well.

A base class is looked up by namespace and name, first in the assembly of the exported
class, because `getClassInfo` does not say which assembly a parent is in. Where two
assemblies have a class of the same full name, the one found can be the wrong one.

### Batch walks

The live cheat-table export reads a list of siblings (an object's pointer and struct
members, the slots of an array, the values of a dictionary) with
[`walkInstances`](pipe-protocol.md#walkinstances-both) when the connected DLL serves it
(its handshake lists the command), 64 at a time, and while at most 512 results are
waiting it fetches the next breadth levels with them. The emitter is the same either
way: it takes a fetched result where there is one and makes a single walk where there is
not (an older DLL, a reply that stopped early, a retry by name). Batches ask for nothing
the emitter would not walk, and the output is identical
([ExportBatchWalkTests.cs](../ui/UnityDumpUI.Tests/ExportBatchWalkTests.cs)).

### `UnityTypeMap.cs`

Maps managed type names (`System.Int32`, `UnityEngine.Vector3`) to:

- CE primitive `<VariableType>` strings (`4 Bytes`, `Pointer`, `Float`).
- C/C++ scalar types (`int32_t`, `void*`, `float`).
- Byte sizes for `<Bytesize>` / `static_assert`.

Fallback for unknown types: `Pointer` / `void*` / 8 bytes (assumes
managed reference). Conservative — better than guessing wrong on a
real value type.

### `IClassInfoLookup.cs`

Async lookup interface for fetching peer class info during drilldown
(CE XML pointer expansion, CSX nested structures). Backed by
`BackendAdapter` in production, mockable for tests.

### `AobAaScriptGenerator.cs`

Phase 18c — emits the AOB AA script consumed by
`MethodOverloadsViewModel.CopyAobScriptAsync` /
`CreateAaScriptInCeAsync`. Not a class-export format; included here
because it lives in the same folder.

---

## Wire format vs export format

The UI exporters consume **already-walked** data from
`getClassInfo` / `walkInstance` / `walkArray` (cached in the
ViewModels). The DLL itself does NOT have an exporter — DLL-side
`FieldExporter` + `exportCe*` pipe commands were deliberately
skipped (Phase 10): the UI does it locally, which is cheaper, more
flexible, and lets the user adjust drilldown depth / array limit /
live mode without round-tripping the DLL.

The three formats are pure functions of the cached class info +
options + (for CE XML live mode) the optional walked-instance tree.

## Source map

| File | What |
|---|---|
| [CeXmlExporter.cs](../ui/UnityDumpUI.Core/Services/Export/CeXmlExporter.cs) | `.CT` cheat-table emitter — structure & live modes |
| [CeXmlExporter.State.cs](../ui/UnityDumpUI.Core/Services/Export/CeXmlExporter.State.cs) | Per-render state: ids, output bound, enum drop-down lists |
| [CeXmlExporter.Prefetch.cs](../ui/UnityDumpUI.Core/Services/Export/CeXmlExporter.Prefetch.cs) | Batch walks for the live mode |
| [ExportReport.cs](../ui/UnityDumpUI.Core/Services/Export/ExportReport.cs) | What an export left out |
| [CsxExporter.cs](../ui/UnityDumpUI.Core/Services/Export/CsxExporter.cs) | `.csx` Structure Dissect emitter |
| [SdkHeaderExporter.cs](../ui/UnityDumpUI.Core/Services/Export/SdkHeaderExporter.cs) | `.h` C/C++ struct emitter |
| [SymbolExporter.cs](../ui/UnityDumpUI.Core/Services/Export/SymbolExporter.cs) | x64dbg `.dd64` / Ghidra label / IDA `.idc` emitter (IL2CPP only) |
| [ExportOptions.cs](../ui/UnityDumpUI.Core/Services/Export/ExportOptions.cs) | Shared option DTO (depth, array limit, collapse, live, base address, min string length, fill empty array slots, enum drop-downs, output bound) |
| [UnityTypeMap.cs](../ui/UnityDumpUI.Core/Services/Export/UnityTypeMap.cs) | Type-name → CE / C / size mapping |
| [IClassInfoLookup.cs](../ui/UnityDumpUI.Core/Services/Export/IClassInfoLookup.cs) | Drilldown peer lookup interface |
| [AobAaScriptGenerator.cs](../ui/UnityDumpUI.Core/Services/Export/AobAaScriptGenerator.cs) | Phase 18c AOB AA-script emitter |
