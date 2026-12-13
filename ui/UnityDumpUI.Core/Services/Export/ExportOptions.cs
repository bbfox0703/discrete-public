// ExportOptions.cs — user-tunable export knobs.
//
// Defaults match the most useful "I want a CE table" cadence: nest one
// pointer level (so the user sees the immediate sub-struct), 16 elements
// per array (enough for diagnosis without flooding CE's tree), and collapse
// pointer / array group headers in CE XML so the tree opens visually clean.

namespace UnityDumpUI.Core.Services.Export;

public sealed record ExportOptions(
    int  DrilldownDepth        = 1,
    int  ArrayLimit            = 16,
    bool CollapsePointerNodes  = true,
    bool LiveData              = false,
    // Game-process pointer size (8 = x64, 4 = x86/WOW64). Only consulted by
    // the live-data export for the managed-String inline char buffer offset
    // (header is 2*ptr, chars follow the int32 length → x64 +0x14, x86 +0xC).
    int  PointerSize           = 8,
    // CE <Description> verbosity. true (default): "name : Type [= value]" —
    // the full self-documenting form. false: bare field name only, for a
    // compact CE table. Only affects the description text, never the
    // addresses / offsets / variable types emitted into the entry.
    bool VerboseDescription    = true,

    // ---- Live-export collapse / flatten knobs (ported from UE5CEDumper) ----
    // All default OFF so existing exports / unit-test snapshots are unchanged.
    // They only take effect in the live walkInstance-driven exporter
    // (CeXmlExporter.Live), which is where the field tree actually exists;
    // the template exporter never expands value structs, so there is nothing
    // to flatten there. DescShowOffset is the one exception — it only decorates
    // the <Description> text, so it applies to both modes.

    // Append " (+0xNN)" (the field's offset within its parent) to every CE
    // entry's <Description>. Pairs with VerboseDescription independently.
    bool DescShowOffset        = false,

    // Flatten an inline value-type struct whose members are ALL primitive
    // scalars (Vector3 → "pos ▸ x" / "▸ y" / "▸ z" sibling leaves at the
    // combined offset) instead of a nested group. A struct member that is
    // itself a struct / pointer / collection disqualifies the parent (it stays
    // nested, and the inner struct flattens at its own level).
    bool FlattenValueStructs   = false,

    // Superset of FlattenValueStructs: also flatten structs whose members
    // include managed String fields (a save-data "record" struct). String
    // members emit a string record at the combined offset.
    bool FlattenLeafRecords    = false,

    // When a pointer-to-class dereferences to an object with at most
    // CollapseLeafPointerMaxFields fields, every one a primitive scalar (or a string
    // while CollapseStrings is on), write each field as its own record at the parent's
    // level (<Address>+ptrOff</Address> <Offsets><Offset>fieldOff</Offset></Offsets>)
    // instead of a group around them.
    bool CollapseLeafPointers  = false,

    // Fold a spine of single-child pointer dereferences (A → B → C, each object
    // having exactly one pointer field) into ONE CE multi-level-pointer entry
    // with a combined <Offsets> chain, instead of nested groups.
    bool CollapseChain         = false,

    // Tint alternating container-element rows ([0],[2],… vs [1],[3],…) with a
    // CE <Color>. Even/odd colours are RRGGBB hex strings (or null = CE theme);
    // converted to CE's COLORREF (BBGGRR) byte order at emit time.
    bool RecordColors          = false,
    string? RecordColorEven    = ExportOptions.DefaultRecordColorEven,
    string? RecordColorOdd     = null,

    // ---- Feature 1: minimum CE String buffer length (opt-in) --------------
    // When EnforceMinStringLength is on, every emitted CE String <Length> is
    // floored to MinStringLength characters: a live string shorter than the
    // floor is still read up to the floor (so a different save's longer string
    // in the same field renders fully), while a string at or above the floor is
    // left exactly as decoded. It sizes CE's read and bounds no write.
    bool EnforceMinStringLength = false,
    int  MinStringLength        = 32,

    // ---- Feature 2: fill empty array slots (opt-in) -----------------------
    // Assume every array slot holds data even when the current slot is a null
    // pointer, or the whole collection is empty / unallocated (the game hasn't
    // loaded that record yet — different save files populate different slots).
    // Null pointer-element slots and empty/unallocated collections are filled
    // from the element class's metadata layout (GetClassInfoAsync — no live
    // object needed) so the CE table carries the full per-element structure,
    // ready to resolve once any instance is written into the slot. String slots
    // reserve the MAX length observed across the array (floored by
    // MinStringLength when EnforceMinStringLength is on). POPULATED slots keep
    // their own live walk — only null / empty slots are templated. Never
    // overrides the framework/engine reference skip (List<Transform> etc. stay
    // watchable leaves). Off by default → the collection emit path is unchanged.
    bool FillEmptyArraySlots    = false,

    // Leave exported CE String records editable. Off by default: each carries a
    // read-only drop-down list (CeXmlExporter.StringRecordReadOnlyList), because
    // CE writes a typed string whole whatever <Length> says and a managed string
    // has no spare room after its last character.
    bool EditableStringRecords  = false,

    // Enum records carry a drop-down list of the enum's members (value : name), where the
    // lookup can list them. The record stays editable.
    bool EnumDropDowns          = true,

    // Characters a render may produce before it stops with a note: a bound on this process's
    // memory, not on what Cheat Engine takes. The builder, the finished string and the
    // clipboard each hold that much UTF-16.
    int  MaxOutputChars         = ExportOptions.DefaultMaxOutputChars,

    // Label dictionary pairs by their slot in the entries array ([0], [1], …) and give each a
    // record of its key, instead of naming the pair after the key decoded now: another save holds
    // other keys in those slots, and Cheat Engine then reads them.
    bool DictSlotLabels         = false,

    // Write array slots past the walked ones as well, up to PadArrayMinSlots or the array's
    // length, whichever is larger, each with the element layout, so that a slot the game fills
    // later resolves in Cheat Engine. Also does everything FillEmptyArraySlots does. With
    // DictSlotLabels, a dictionary's entry slots are padded the same way, up to its capacity.
    bool PadArraySlots          = false,
    int  PadArrayMinSlots       = 128,

    // Instead of PadArrayMinSlots: pad to twice the smallest power of two that holds the items
    // (a list's count, an array's length, a dictionary's used slots), so a short collection gets
    // a few spare slots and a long one as many as it already has, up to MaxPowerOfTwoPad.
    bool PadToPowerOfTwo        = false,

    // Give a List its _size record and a Dictionary its _count and _freeCount records, the
    // counters a table reads to know how many items a save holds.
    bool CountRecords           = true,

    // Write a managed string as one String record that dereferences the field (Offsets = the
    // first character) instead of a group holding a length record and a chars record, so a
    // table of many strings shows their text without expanding each one.
    bool CollapseStrings        = true,

    // How many fields an object may have for CollapseLeafPointers to fold it.
    int CollapseLeafPointerMaxFields = 2,

    // Put a Find entry in each array, List and dictionary: ticked in CE, it asks for text and
    // selects the first record after it whose value holds that text.
    bool FindScripts            = false,

    // An array or List whose items are one row each (a number, bool, enum or string) gets no
    // Find entry when it has at most this many rows: they fit on screen. 0 gives every one.
    int FindScriptSkipFlatUpTo  = 8)
{
    /// <summary>Several hundred thousand entries; a quarter of the longest .NET string.</summary>
    public const int DefaultMaxOutputChars = 256 * 1024 * 1024;

    /// <summary>The even-row record colour a fresh install and Reset use, RRGGBB.</summary>
    public const string DefaultRecordColorEven = "0080FF";

    /// <summary>The most slots the power-of-two padding writes: past this a table is too long to
    /// find a field in, so a longer collection gets only the slots it has.</summary>
    public const int MaxPowerOfTwoPad = 512;

    /// <summary>The most fields a collapsed pointer may lift to its parent's level; past this
    /// the object reads better as a group of its own.</summary>
    public const int MaxCollapsedFields = 8;

    /// <summary>The largest row count below which a flat array may go without a Find entry.</summary>
    public const int MaxFindSkipRows = 256;

    /// <summary>The most elements one walkArray returns; the DLL clamps its limit to this.</summary>
    public const int MaxArraySlots = 4096;

    /// <summary>Null slots and empty collections are written from the element layout.</summary>
    public bool FillsArraySlots => FillEmptyArraySlots || PadArraySlots;

    /// <summary>Elements to ask walkArray for, and slots an empty collection is filled with;
    /// 0 when collections are not listed.</summary>
    public int ArrayWalkLimit => ArrayLimit <= 0
        ? 0
        : System.Math.Min(MaxArraySlots, PadArraySlots && !PadToPowerOfTwo
                                         ? System.Math.Max(ArrayLimit, PadArrayMinSlots) : ArrayLimit);

    /// <summary>Slots an array of <paramref name="length"/> elements, <paramref name="used"/> of
    /// them holding items (all of them when not given), is written to when padding; 0 when it is
    /// not. The walked slots are written whatever this says.</summary>
    public int PadSlotsFor(ulong length, ulong? used = null)
    {
        if (!PadArraySlots || ArrayLimit <= 0) return 0;
        if (PadToPowerOfTwo) return DoubledPowerOfTwo(used ?? length);
        return (int)System.Math.Min((ulong)MaxArraySlots,
                                    System.Math.Max((ulong)System.Math.Max(0, PadArrayMinSlots), length));
    }

    /// <summary>2^(N+1) for the smallest 2^N that is at least <paramref name="items"/>, at most
    /// <see cref="MaxPowerOfTwoPad"/>.</summary>
    public static int DoubledPowerOfTwo(ulong items)
    {
        ulong fits = 1;
        while (fits < items && fits < MaxPowerOfTwoPad) fits <<= 1;
        return (int)System.Math.Min((ulong)MaxPowerOfTwoPad, fits * 2);
    }

    public static ExportOptions Defaults { get; } = new();

    /// <summary>Effective minimum CE String character length to floor emitted
    /// <c>&lt;Length&gt;</c> to — <see cref="MinStringLength"/> when
    /// <see cref="EnforceMinStringLength"/> is on (clamped non-negative), else 0
    /// (no floor).</summary>
    public int MinStringChars
        => EnforceMinStringLength ? System.Math.Max(0, MinStringLength) : 0;
}
