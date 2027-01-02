// ProtocolModels.cs — typed DTOs for the pipe protocol.
//
// Mirror of `docs/pipe-protocol.md`. Every `result` payload the DLL emits
// for a command we call gets a class here. JSON property names are the
// wire field names exactly (snake_case-to-camelCase mismatches caused the
// first-pass serializer to silently drop fields).

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace UnityDumpUI.Core.Services;

/// <summary>
/// Top-level pipe envelope. Exactly one of <see cref="Result"/> or
/// <see cref="Error"/> is present on the wire; both are nullable so the
/// source-gen serializer can reuse the same shape for both.
/// </summary>
public sealed class RpcEnvelope<TResult> where TResult : class
{
    [JsonPropertyName("id")]      public int?      Id     { get; set; }
    [JsonPropertyName("result")]  public TResult?  Result { get; set; }
    [JsonPropertyName("error")]   public RpcError? Error  { get; set; }
}

public sealed class RpcError
{
    [JsonPropertyName("code")]    public int    Code    { get; set; }
    [JsonPropertyName("message")] public string Message { get; set; } = string.Empty;
}

/// <summary>
/// `handshake` / `scan` result. See pipe-protocol.md §Connection commands.
/// </summary>
public sealed class HandshakeResult
{
    [JsonPropertyName("engine")]            public string? Engine          { get; set; }
    /// <summary>The game process the DLL lives in; null from a DLL that does not say.</summary>
    [JsonPropertyName("pid")]               public uint?   Pid             { get; set; }
    /// <summary>True while this game also owns the legacy pipe name. Null from a DLL that
    /// has no pipe of its own.</summary>
    [JsonPropertyName("legacy_pipe")]       public bool?   LegacyPipe      { get; set; }
    [JsonPropertyName("backend")]           public string? Backend         { get; set; }
    [JsonPropertyName("dll_variant")]       public string? DllVariant      { get; set; }
    [JsonPropertyName("game_module")]       public string? GameModule      { get; set; }
    [JsonPropertyName("unity_version")]     public string? UnityVersion    { get; set; }
    [JsonPropertyName("metadata_version")]  public int?    MetadataVersion { get; set; }
    [JsonPropertyName("assemblies_count")]  public int     AssembliesCount { get; set; }
    [JsonPropertyName("build")]             public uint    Build           { get; set; }
    [JsonPropertyName("protocol")]          public int     Protocol        { get; set; }
    /// <summary>Fingerprint hash of the active game module
    /// (FNV-1a over file path + size + last-write-time). Same value
    /// <see cref="SnapshotBeginResult.GameBuildId"/> carries: the key of
    /// what the UI saves per game. On Mono the module is the runtime, so a
    /// patch of the game can leave it as it is; see <see cref="GameCodeId"/>.</summary>
    [JsonPropertyName("game_build_id")]     public string? GameBuildId     { get; set; }

    /// <summary>Fingerprint of the game's own code. Null or empty when the DLL
    /// is older or could not tell.</summary>
    [JsonPropertyName("game_code_id")]      public string? GameCodeId      { get; set; }

    /// <summary>sizeof(void*) inside the
    /// game process. 4 on WOW64 / x86 targets, 8 on x64. UI uses this
    /// to auto-clamp snapshot caps on 32-bit games where the DLL-side
    /// JSON cache can push past the 4 GB user-space ceiling.</summary>
    [JsonPropertyName("game_pointer_size")]  public int?  GamePointerSize  { get; set; }

    /// <summary>Current game-process WorkingSet in bytes (physical
    /// memory mapping). Sampled fresh per handshake call. UI displays
    /// alongside its own WorkingSet so the user sees real memory
    /// pressure on the target.</summary>
    [JsonPropertyName("game_working_set")]   public ulong? GameWorkingSet  { get; set; }

    /// <summary>Current game-process PrivateUsage in bytes — total
    /// committed virtual memory. Closer-to-real metric for the 32-bit
    /// address-space pressure that triggers OOM. Used by the DLL's
    /// snapshotBegin pre-check (>3 GB on x86 refuses the snapshot).</summary>
    [JsonPropertyName("game_private_usage")] public ulong? GamePrivateUsage { get; set; }

    /// <summary>True when a runtime call faulted.</summary>
    [JsonPropertyName("runtime_faulted")]     public bool    RuntimeFaulted     { get; set; }
    [JsonPropertyName("runtime_fault_reason")] public string? RuntimeFaultReason  { get; set; }
    /// <summary>Backend-agnostic capability flag: true when managed
    /// methods have stable module-relative RVAs (supports symbol export).</summary>
    [JsonPropertyName("stable_module_relative_methods")] public bool? StableModuleRelativeMethods { get; set; }
    /// <summary>Sorted list of RPC command names registered on the DLL
    /// pipe server, so the UI can probe command availability without branching
    /// on backend names. Null on older DLLs.</summary>
    [JsonPropertyName("commands")]             public List<string>? Commands      { get; set; }
    [JsonPropertyName("error")]                public string? Error               { get; set; }

    public bool SupportsCommand(string cmd)
        => Commands is not null && Commands.Contains(cmd);
}

/// <summary>
/// `ping` result.
/// </summary>
public sealed class PingResult
{
    [JsonPropertyName("pong")]  public bool    Pong  { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
}

/// <summary>`cancelScan` ack. <see cref="Cancelled"/>: a scan of this program was running.</summary>
public sealed class CancelScanResult
{
    [JsonPropertyName("ok")]        public bool    Ok        { get; set; }
    [JsonPropertyName("cancelled")] public bool    Cancelled { get; set; }
    [JsonPropertyName("error")]     public string? Error     { get; set; }
}

/// <summary>
/// `setKeepForeground` / `getKeepForeground` result. Native run-in-background
/// Win32 hook state: 1 = enabled, 0 = disabled, negative = hook-install error.
/// </summary>
public sealed class KeepForegroundResult
{
    [JsonPropertyName("state")] public int     State { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
}

// ---------------------------------------------------------------------------
// Assembly / class introspection.
//
// These mirror docs/pipe-protocol.md §"Assembly / class introspection". The
// DLL response shape is identical between Mono and IL2CPP except where noted
// (Mono adds `token` to class entries; IL2CPP fills `address` on methods).
// ---------------------------------------------------------------------------

/// <summary>
/// `getAssemblies` result.
/// </summary>
public sealed class GetAssembliesResult
{
    [JsonPropertyName("count")]      public int                       Count      { get; set; }
    [JsonPropertyName("assemblies")] public List<AssemblyEntry>       Assemblies { get; set; } = new();
    /// <summary>Handler-level error string (e.g. runtime not resolved).</summary>
    [JsonPropertyName("error")]      public string?                   Error      { get; set; }
}

public sealed class AssemblyEntry
{
    [JsonPropertyName("name")] public string  Name { get; set; } = string.Empty;
    [JsonPropertyName("path")] public string? Path { get; set; }
}

/// <summary>
/// `getClasses` result.
/// </summary>
public sealed class GetClassesResult
{
    [JsonPropertyName("assembly")] public string?           Assembly { get; set; }
    [JsonPropertyName("count")]    public int               Count    { get; set; }
    [JsonPropertyName("classes")]  public List<ClassEntry>  Classes  { get; set; } = new();
    [JsonPropertyName("error")]    public string?           Error    { get; set; }
}

public sealed class ClassEntry
{
    [JsonPropertyName("namespace")] public string? Namespace { get; set; }
    [JsonPropertyName("name")]      public string  Name      { get; set; } = string.Empty;
    // Mono only.
    [JsonPropertyName("token")]     public uint?   Token     { get; set; }
}

/// <summary>
/// `getClassInfo` result.
/// </summary>
public sealed class GetClassInfoResult
{
    [JsonPropertyName("namespace")] public string?                 Namespace { get; set; }
    [JsonPropertyName("name")]      public string?                 Name      { get; set; }
    [JsonPropertyName("parent")]    public ClassRef?               Parent    { get; set; }
    [JsonPropertyName("fields")]    public List<FieldEntry>?       Fields    { get; set; }
    [JsonPropertyName("methods")]   public List<MethodEntry>?      Methods   { get; set; }
    /// <summary>Inline size of a value type as the runtime reports it; null when it
    /// is not one, or not known.</summary>
    [JsonPropertyName("value_size")] public int?                   ValueSize { get; set; }
    /// <summary>A generic definition whose field offsets are not those of its objects.
    /// An older DLL does not say it.</summary>
    [JsonPropertyName("layout_open")] public bool                  LayoutOpen { get; set; }
    [JsonPropertyName("error")]     public string?                 Error     { get; set; }
}

public sealed class ClassRef
{
    [JsonPropertyName("namespace")] public string? Namespace { get; set; }
    [JsonPropertyName("name")]      public string? Name      { get; set; }
}

public sealed class FieldEntry
{
    [JsonPropertyName("name")]   public string  Name   { get; set; } = string.Empty;
    [JsonPropertyName("type")]   public string? Type   { get; set; }
    [JsonPropertyName("offset"), JsonConverter(typeof(FieldOffsetJsonConverter))]
    public int Offset { get; set; }
    [JsonPropertyName("flags")]  public uint    Flags  { get; set; }
    [JsonPropertyName("static")] public bool    Static { get; set; }

    // The runtime's own answer about an instance field's type, sent where the type
    // name does not give it. Absent = false / not known.
    [JsonPropertyName("is_enum")]         public bool    IsEnum         { get; set; }
    [JsonPropertyName("is_value_type")]   public bool    IsValueType    { get; set; }
    [JsonPropertyName("underlying_type")] public string? UnderlyingType { get; set; }
    [JsonPropertyName("value_size")]      public int?    ValueSize      { get; set; }
    [JsonPropertyName("enum_class")]      public EnumClassRef? EnumClass { get; set; }
}

/// <summary>The exact class of an enum field, or of a <c>T[]</c> field's enum elements.
/// <see cref="Name"/> spells a nested enum <c>Outer/Inner</c>.</summary>
public sealed class EnumClassRef
{
    [JsonPropertyName("assembly")]  public string? Assembly  { get; set; }
    [JsonPropertyName("namespace")] public string? Namespace { get; set; }
    [JsonPropertyName("name")]      public string? Name      { get; set; }
}

public sealed class MethodEntry
{
    [JsonPropertyName("name")]    public string  Name    { get; set; } = string.Empty;
    [JsonPropertyName("token")]   public uint    Token   { get; set; }
    [JsonPropertyName("flags")]   public uint    Flags   { get; set; }
    [JsonPropertyName("static")]  public bool    Static  { get; set; }
    // IL2CPP only — Mono path returns the JIT entry from monoCompileMethod on demand.
    [JsonPropertyName("address")] public string? Address { get; set; }
}

// ---------------------------------------------------------------------------
// Live inspection (instance discovery, instance walking,
// static field data, raw memory read).
// ---------------------------------------------------------------------------

/// <summary>
/// `findInstances` result. IL2CPP fills <see cref="ClassPtr"/>; Mono fills
/// <see cref="VTable"/>. Both backends share <see cref="Matches"/>.
/// </summary>
public sealed class FindInstancesResult
{
    [JsonPropertyName("class_ptr")] public string?       ClassPtr { get; set; }
    [JsonPropertyName("vtable")]    public string?       VTable   { get; set; }
    [JsonPropertyName("count")]     public int           Count    { get; set; }
    [JsonPropertyName("limit")]     public int           Limit    { get; set; }
    [JsonPropertyName("matches")]   public List<string>  Matches   { get; set; } = new();
    [JsonPropertyName("filter")]    public InstanceFilterStats? Filter { get; set; }
    [JsonPropertyName("cancelled")] public bool          Cancelled { get; set; }
    [JsonPropertyName("error")]     public string?       Error     { get; set; }

    /// <summary>The scan stopped at its limit, so an instance missing here can still be alive.
    /// The limit applies before the filters.</summary>
    [JsonIgnore]
    public bool ReachedLimit => Limit > 0 && System.Math.Max(Filter?.RawCount ?? 0, Matches.Count) >= Limit;
}

public sealed class InstanceFilterStats
{
    [JsonPropertyName("raw_count")] public int RawCount { get; set; }
}

/// <summary>
/// `walkInstance` result. Decodes managed instance fields up the inheritance
/// chain (depth capped at 16, count capped at 4096 by the DLL).
/// </summary>
public sealed class WalkInstanceResult
{
    [JsonPropertyName("address")]   public string?               Address   { get; set; }
    [JsonPropertyName("namespace")] public string?               Namespace { get; set; }
    [JsonPropertyName("name")]      public string?               Name      { get; set; }
    [JsonPropertyName("depth")]     public int                   Depth     { get; set; }
    [JsonPropertyName("count")]     public int                   Count     { get; set; }
    [JsonPropertyName("fields")]    public List<WalkedField>?    Fields    { get; set; }
    [JsonPropertyName("error")]     public string?               Error     { get; set; }
    /// <summary>Authoritative game-process pointer size (4 = x86/WOW64, 8 =
    /// x64) reported by the DLL walk. 0 when absent (older DLL). The live
    /// CE-XML exporter prefers this over the handshake-cached value for
    /// String header offsets + List&lt;T&gt;._items deref.</summary>
    [JsonPropertyName("pointer_size")] public int                PointerSize { get; set; }
}

/// <summary>One item of a `walkInstances` request: the arguments of one `walkInstance`.</summary>
public sealed class WalkInstancesItem
{
    [JsonPropertyName("address")]                public string  Address         { get; set; } = string.Empty;
    [JsonPropertyName("assembly")]               public string? Assembly        { get; set; }
    [JsonPropertyName("namespace")]              public string? Namespace       { get; set; }
    [JsonPropertyName("name")]                   public string? Name            { get; set; }
    [JsonPropertyName("klass_from_header_addr")] public string? HeaderAddress   { get; set; }
}

/// <summary>
/// `walkInstances` result. <see cref="Results"/> answers the first items in order, each with
/// its own error; it is shorter than the request when <see cref="Stop"/> is set
/// (`time` / `bytes` / `cancelled` / `runtime_faulted`).
/// </summary>
public sealed class WalkInstancesResult
{
    [JsonPropertyName("requested")] public int                       Requested { get; set; }
    [JsonPropertyName("count")]     public int                       Count     { get; set; }
    [JsonPropertyName("stop")]      public string?                   Stop      { get; set; }
    [JsonPropertyName("results")]   public List<WalkInstanceResult>? Results   { get; set; }
    [JsonPropertyName("error")]     public string?                   Error     { get; set; }
}

/// <summary>
/// One decoded field from <c>walkInstance</c>. Per pipe-protocol.md the per-type
/// payload is heterogeneous (bool / int / number / hex string / decoded UTF-16
/// string / unreadable marker), so <see cref="Value"/> is a raw
/// <see cref="JsonElement"/> the UI inspects at render time.
/// </summary>
public sealed class WalkedField
{
    [JsonPropertyName("name")]          public string       Name         { get; set; } = string.Empty;
    [JsonPropertyName("type")]          public string?      Type         { get; set; }
    [JsonPropertyName("offset"), JsonConverter(typeof(FieldOffsetJsonConverter))]
    public int Offset { get; set; }
    [JsonPropertyName("from")]          public string?      From         { get; set; }
    /// <summary>Where <see cref="From"/> is, which for an inherited field need not be where
    /// the walked class is. Null from a DLL that does not say.</summary>
    [JsonPropertyName("from_namespace")] public string?     FromNamespace { get; set; }
    /// <inheritdoc cref="FromNamespace"/>
    [JsonPropertyName("from_assembly")] public string?      FromAssembly  { get; set; }
    [JsonPropertyName("address")]       public string?      Address      { get; set; }

    // Decoded payload — exactly one of these is meaningful per row.
    [JsonPropertyName("value")]         public JsonElement? Value        { get; set; }
    /// <summary>What a float without a JSON number is (<c>nan</c> / <c>infinity</c> /
    /// <c>-infinity</c>); null for any other value, and from a DLL that does not say.</summary>
    [JsonPropertyName("value_kind")]    public string?      ValueKind    { get; set; }
    [JsonPropertyName("ptr")]           public string?      Ptr          { get; set; }
    [JsonPropertyName("string")]        public string?      String       { get; set; }
    [JsonPropertyName("string_length")] public int?         StringLength { get; set; }
    [JsonPropertyName("string_error")]  public string?      StringError  { get; set; }
    [JsonPropertyName("error")]         public string?      Error        { get; set; }

    // Server-side type classification so the inspector
    // can route enums to a Leaf row (showing the int) and reserve ValueStruct
    // expansion for actual value-type structs (Vector3, custom structs, …).
    // Both default to false; populated only when the runtime resolver has
    // the right exports bound (see MonoResolver / IL2CPPResolver).
    [JsonPropertyName("is_enum")]         public bool    IsEnum         { get; set; }
    [JsonPropertyName("is_value_type")]   public bool    IsValueType    { get; set; }
    [JsonPropertyName("underlying_type")] public string? UnderlyingType { get; set; }
    /// <summary>Inline size of a value-type field; null when not known.</summary>
    [JsonPropertyName("value_size")]      public int?    ValueSize      { get; set; }
    [JsonPropertyName("enum_class")]      public EnumClassRef? EnumClass { get; set; }

    // Dictionary<K,V> walk: the DLL emits key→value pairs as embedded child
    // <see cref="Fields"/> (each named "[key]" with its value decode merged) and
    // marks the parent with <c>dict</c>/<c>dict_count</c>. Unlike value-structs
    // (which the Inspector re-walks via RPC on expand), dict pairs live only in
    // this payload — the classifier routes a Dict row to embedded-child expand.
    [JsonPropertyName("dict")]            public bool          Dict        { get; set; }
    [JsonPropertyName("dict_count")]      public int           DictCount   { get; set; }
    [JsonPropertyName("dict_truncated")]  public bool          DictTruncated { get; set; }
    [JsonPropertyName("dict_error")]      public string?       DictError   { get; set; }
    [JsonPropertyName("dict_key")]        public string?       DictKey     { get; set; }
    // Where a dict pair's key sits in its Entry, and the type it is decoded as; absent from an
    // older DLL.
    [JsonPropertyName("key_offset")]      public int?          KeyOffset   { get; set; }
    [JsonPropertyName("key_type")]        public string?       KeyType     { get; set; }
    [JsonPropertyName("index")]           public int?          Index       { get; set; }
    // Deref-chain offsets so the CE-XML exporter can address dict pairs
    // relatively: dict field → +DictEntriesOffset (deref) → +DictDataOffset +
    // Index*DictStride + pair.Offset. Raw offset of `entries` within the dict
    // object; SZARRAY data start; Entry value-type stride.
    [JsonPropertyName("dict_entries_offset")] public int DictEntriesOffset { get; set; }
    [JsonPropertyName("dict_data_offset")]    public int DictDataOffset    { get; set; }
    [JsonPropertyName("dict_stride")]         public int DictStride        { get; set; }
    // Length of the Entry[] array, the slots a later save can fill; absent from an older DLL.
    [JsonPropertyName("dict_capacity")]       public int? DictCapacity     { get; set; }
    /// <summary>Where the dictionary object keeps its used-slot count and its free-slot count
    /// (header-inclusive); null from a DLL that does not report them.</summary>
    [JsonPropertyName("dict_count_offset")]      public int? DictCountOffset     { get; set; }
    [JsonPropertyName("dict_free_count_offset")] public int? DictFreeCountOffset { get; set; }
    /// <summary>Embedded child fields (dict pairs, or a pre-expanded value
    /// struct). Present when the DLL fanned the field out inline.</summary>
    [JsonPropertyName("fields")]          public List<WalkedField>? Fields { get; set; }
}

/// <summary>
/// `getStaticFieldData` result — runtime address of the static field's storage
/// so callers can <c>readMemory</c> it directly.
/// </summary>
public sealed class GetStaticFieldDataResult
{
    [JsonPropertyName("field")]   public string? Field   { get; set; }
    [JsonPropertyName("type")]    public string? Type    { get; set; }
    [JsonPropertyName("offset"), JsonConverter(typeof(FieldOffsetJsonConverter))]
    public int Offset { get; set; }
    [JsonPropertyName("flags")]   public uint    Flags   { get; set; }
    [JsonPropertyName("address")] public string? Address { get; set; }
    [JsonPropertyName("error")]   public string? Error   { get; set; }
}

/// <summary>
/// `readMemory` result. Soft errors land in <see cref="Error"/>
/// (e.g. "memory not readable").
/// </summary>
public sealed class ReadMemoryResult
{
    [JsonPropertyName("address")] public string? Address { get; set; }
    [JsonPropertyName("size")]    public int     Size    { get; set; }
    [JsonPropertyName("hex")]     public string? Hex     { get; set; }
    [JsonPropertyName("error")]   public string? Error   { get; set; }
}

/// <summary>
/// `setInstanceField` result — Inspector field write-back.
/// <see cref="Ok"/> is true on a successful write of <see cref="Written"/>
/// bytes at <see cref="FieldAddress"/>. Soft errors (memory not writable,
/// value out of range, unsupported type) land in <see cref="Error"/>; the
/// returned object still carries <see cref="FieldAddress"/> / <see cref="Type"/>
/// so the UI can show the rejected address verbatim.
/// </summary>
public sealed class SetInstanceFieldResult
{
    [JsonPropertyName("ok")]           public bool    Ok           { get; set; }
    [JsonPropertyName("address")]      public string? Address      { get; set; }
    [JsonPropertyName("fieldOffset")]  public long    FieldOffset  { get; set; }
    [JsonPropertyName("fieldAddress")] public string? FieldAddress { get; set; }
    [JsonPropertyName("type")]         public string? Type         { get; set; }
    [JsonPropertyName("written")]      public int     Written      { get; set; }
    [JsonPropertyName("size")]         public int     Size         { get; set; }
    [JsonPropertyName("error")]        public string? Error        { get; set; }
    [JsonPropertyName("hint")]         public string? Hint         { get; set; }
}

/// <summary>
/// `walkArray` result — one entry per slot in a managed <c>T[]</c>, capped
/// by the request limit. Pointer-typed arrays come back with <c>ptr</c>
/// set per slot (the object pointer), string arrays with their text beside
/// it (see <see cref="WalkedArrayElement"/>); primitive arrays come back
/// with what the field decoder gives for the type.
/// </summary>
public sealed class WalkArrayResult
{
    [JsonPropertyName("address")]       public string?               Address      { get; set; }
    [JsonPropertyName("data_address")]  public string?               DataAddress  { get; set; }
    /// <summary>Array length read from the header — may exceed <see cref="Count"/> when capped.</summary>
    [JsonPropertyName("length")]        public ulong                 Length       { get; set; }
    [JsonPropertyName("limit")]         public int                   Limit        { get; set; }
    [JsonPropertyName("element_type")]  public string?               ElementType  { get; set; }
    [JsonPropertyName("element_size")]  public int                   ElementSize  { get; set; }
    [JsonPropertyName("is_pointer")]    public bool                  IsPointer    { get; set; }
    [JsonPropertyName("count")]         public int                   Count        { get; set; }
    [JsonPropertyName("elements")]      public List<WalkedArrayElement>? Elements { get; set; }
    [JsonPropertyName("error")]         public string?               Error        { get; set; }
    // ↓ empty when the DLL knows no element class (see ElementLayout).
    [JsonPropertyName("element_class_namespace")] public string? ElementClassNamespace { get; set; }
    [JsonPropertyName("element_class_name")]      public string? ElementClassName      { get; set; }
    [JsonPropertyName("element_is_value_type")]   public bool?   ElementIsValueType    { get; set; }
    [JsonPropertyName("element_is_enum")]         public bool    ElementIsEnum         { get; set; }
    [JsonPropertyName("element_underlying_type")] public string? ElementUnderlyingType { get; set; }
    /// <summary>What the stride rests on: <c>runtime</c> (the array's own class), <c>class</c>
    /// (the class the request named), <c>name</c>, <c>caller</c> (the request's size), or
    /// <c>assumed</c>: pointer slots because nothing said otherwise.</summary>
    [JsonPropertyName("element_layout")]          public string? ElementLayout         { get; set; }
}

/// <summary>
/// One slot in a <see cref="WalkArrayResult"/>. Same per-type payload model
/// as <see cref="WalkedField"/>. A string slot carries its <c>ptr</c> beside the
/// <c>string</c>, or beside the <c>string_error</c> that says why there is no text;
/// a DLL that decodes no string slots sends the <c>ptr</c> alone.
/// </summary>
public sealed class WalkedArrayElement
{
    [JsonPropertyName("index")]         public int          Index        { get; set; }
    [JsonPropertyName("address")]       public string?      Address      { get; set; }
    [JsonPropertyName("value")]         public JsonElement? Value        { get; set; }
    /// <summary>As <see cref="WalkedField.ValueKind"/>.</summary>
    [JsonPropertyName("value_kind")]    public string?      ValueKind    { get; set; }
    [JsonPropertyName("ptr")]           public string?      Ptr          { get; set; }
    [JsonPropertyName("string")]        public string?      String       { get; set; }
    [JsonPropertyName("string_length")] public int?         StringLength { get; set; }
    [JsonPropertyName("string_error")]  public string?      StringError  { get; set; }
    [JsonPropertyName("hex")]           public string?      Hex          { get; set; }
    [JsonPropertyName("error")]         public string?      Error        { get; set; }
}

// ---------------------------------------------------------------------------
// Reverse-property lookup.
//
// `listFieldValuesAcrossInstances` is the row-wise inverse of `walkInstance`:
// it takes one class + one field offset + the field's managed type, finds
// every live instance via the same heap scan as `findInstances`, then decodes
// the field at instance + offset for each. The UI uses this to answer "what
// value does field X have across every live instance of class Y right now?"
// — useful when chasing per-entity state (player chrNo, item slot id, …).
//
// Scope is value-typed fields whose offset is statically fixed from the
// instance base. Pointer-traversal fields and array-element fields are
// rejected at the UI layer (they'd need per-row deref / per-row index
// resolution, neither of which fits the bulk scan model). See
// `docs/pipe-protocol.md` §"listFieldValuesAcrossInstances".
// ---------------------------------------------------------------------------

/// <summary>
/// `listFieldValuesAcrossInstances` result. <see cref="ClassPtr"/> and
/// (Mono-only) <see cref="VTable"/> echo the values <c>findInstances</c>
/// returns so cross-backend consumers can use one canonical class identity
/// field. <see cref="Rows"/> is empty (count = 0) when no live instances of
/// the class were located; a non-empty rows list with every row carrying
/// <c>error</c> is the "instances found but offset unreadable" case.
/// </summary>
public sealed class ListFieldValuesResult
{
    [JsonPropertyName("class_ptr")]   public string?                    ClassPtr    { get; set; }
    [JsonPropertyName("vtable")]      public string?                    VTable      { get; set; }
    [JsonPropertyName("count")]       public int                        Count       { get; set; }
    [JsonPropertyName("limit")]       public int                        Limit       { get; set; }
    /// <summary>The scan stopped at the limit; null from a DLL that does not say.</summary>
    [JsonPropertyName("limit_reached")] public bool?                    LimitReached { get; set; }
    [JsonPropertyName("fieldOffset")] public long                       FieldOffset { get; set; }
    [JsonPropertyName("fieldType")]   public string?                    FieldType   { get; set; }
    [JsonPropertyName("rows")]        public List<ListFieldValueRow>?   Rows        { get; set; }
    [JsonPropertyName("cancelled")]   public bool                       Cancelled   { get; set; }
    [JsonPropertyName("error")]       public string?                    Error       { get; set; }
}

/// <summary>
/// One decoded row from <see cref="ListFieldValuesResult.Rows"/>. Per-type
/// payload mirrors <see cref="WalkedField"/>: a scalar, a pointer, a text, an
/// error, or the <see cref="Fields"/> of a struct the DLL knows.
/// </summary>
public sealed class ListFieldValueRow
{
    [JsonPropertyName("instance")]      public string?      Instance     { get; set; }
    [JsonPropertyName("fieldAddress")]  public string?      FieldAddress { get; set; }
    [JsonPropertyName("value")]         public JsonElement? Value        { get; set; }
    /// <summary>As <see cref="WalkedField.ValueKind"/>.</summary>
    [JsonPropertyName("value_kind")]    public string?      ValueKind    { get; set; }
    [JsonPropertyName("fields")]        public List<WalkedField>? Fields { get; set; }
    [JsonPropertyName("ptr")]           public string?      Ptr          { get; set; }
    [JsonPropertyName("string")]        public string?      String       { get; set; }
    [JsonPropertyName("string_length")] public int?         StringLength { get; set; }
    [JsonPropertyName("string_error")]  public string?      StringError  { get; set; }
    [JsonPropertyName("error")]         public string?      Error        { get; set; }
}

// ---------------------------------------------------------------------------
// Address finder (reverse lookup).
//
// `whatIsAt` is the inverse of `findInstances`: given any process address,
// walk backwards looking for an object header whose first qword is a valid
// runtime class pointer (IL2CPP) or vtable pointer (Mono); then resolve the
// queried byte offset back to the declared field whose [offset, offset+size)
// range contains it (or the closest one below).
// ---------------------------------------------------------------------------

/// <summary>
/// `whatIsAt` result. <see cref="Found"/> = true means the backward scan
/// landed inside a managed instance; <see cref="Field"/> /
/// <see cref="NearestField"/> carry the field-offset resolution.
/// </summary>
public sealed class WhatIsAtResult
{
    [JsonPropertyName("found")]              public bool                  Found             { get; set; }
    [JsonPropertyName("reason")]             public string?               Reason            { get; set; }
    [JsonPropertyName("address")]            public string?               Address           { get; set; }
    [JsonPropertyName("instance")]           public string?               Instance          { get; set; }
    [JsonPropertyName("class_ptr")]          public string?               ClassPtr          { get; set; }
    [JsonPropertyName("vtable_ptr")]         public string?               VTablePtr         { get; set; }
    [JsonPropertyName("assembly")]           public string?               Assembly          { get; set; }
    [JsonPropertyName("namespace")]          public string?               Namespace         { get; set; }
    [JsonPropertyName("class")]              public string?               Class             { get; set; }
    [JsonPropertyName("fieldOffset")]        public long                  FieldOffset       { get; set; }
    [JsonPropertyName("field")]              public WhatIsAtField?        Field             { get; set; }
    [JsonPropertyName("nearestField")]       public WhatIsAtField?        NearestField      { get; set; }
    [JsonPropertyName("nearestFieldDelta")]  public long?                 NearestFieldDelta { get; set; }
    [JsonPropertyName("scannedRange")]       public WhatIsAtScanRange?    ScannedRange      { get; set; }
    [JsonPropertyName("scannedSteps")]       public int                   ScannedSteps      { get; set; }
    [JsonPropertyName("error")]              public string?               Error             { get; set; }
}

public sealed class WhatIsAtField
{
    [JsonPropertyName("name")]            public string  Name             { get; set; } = string.Empty;
    [JsonPropertyName("type")]            public string? Type             { get; set; }
    [JsonPropertyName("offset"), JsonConverter(typeof(FieldOffsetJsonConverter))]
    public int Offset { get; set; }
    [JsonPropertyName("size")]            public int     Size             { get; set; }
    [JsonPropertyName("isStatic")]        public bool    IsStatic         { get; set; }
    [JsonPropertyName("isValueType")]     public bool    IsValueType      { get; set; }
    [JsonPropertyName("isEnum")]          public bool    IsEnum           { get; set; }
    [JsonPropertyName("declaredIn")]      public string? DeclaredIn       { get; set; }
    /// <summary>"leaf" | "value-struct" | "pointer" | "interior".</summary>
    [JsonPropertyName("kind")]            public string? Kind             { get; set; }
    [JsonPropertyName("interiorOffset")]  public int?    InteriorOffset   { get; set; }
    [JsonPropertyName("underlying_type")] public string? UnderlyingType   { get; set; }
}

public sealed class WhatIsAtScanRange
{
    [JsonPropertyName("from")] public string? From { get; set; }
    [JsonPropertyName("to")]   public string? To   { get; set; }
}

/// <summary>
/// `getClassRangeStats` result — diagnostic for the address-finder cache.
/// Mono populates the vtable counters; IL2CPP leaves them null.
/// </summary>
public sealed class ClassRangeStatsResult
{
    [JsonPropertyName("backend")]      public string? Backend     { get; set; }
    [JsonPropertyName("built")]        public bool    Built       { get; set; }
    [JsonPropertyName("class_count")]  public int     ClassCount  { get; set; }
    [JsonPropertyName("vtable_count")] public int?    VtableCount { get; set; }
    [JsonPropertyName("min_klass")]    public string? MinKlass    { get; set; }
    [JsonPropertyName("max_klass")]    public string? MaxKlass    { get; set; }
    [JsonPropertyName("min_vtable")]   public string? MinVtable   { get; set; }
    [JsonPropertyName("max_vtable")]   public string? MaxVtable   { get; set; }
    /// <summary>Handler-level error string.</summary>
    [JsonPropertyName("error")]        public string? Error       { get; set; }
}

/// <summary>
/// `getMetadataStats` result — name-shape stats over all type definitions
/// the backend can see. Drives the stripped-metadata banner;
/// <see cref="Verdict"/> is one of "clean" / "partial_strip" /
/// "heavy_strip" (or null when the metadata isn't loaded).
/// </summary>
public sealed class MetadataStatsResult
{
    [JsonPropertyName("scope")]              public string?  Scope             { get; set; }
    [JsonPropertyName("total_classes")]      public int      TotalClasses      { get; set; }
    [JsonPropertyName("with_namespace")]     public int      WithNamespace     { get; set; }
    [JsonPropertyName("single_char_names")]  public int      SingleCharNames   { get; set; }
    [JsonPropertyName("short_names_2")]      public int      ShortNames2       { get; set; }
    [JsonPropertyName("compiler_generated")] public int      CompilerGenerated { get; set; }
    [JsonPropertyName("numeric_lead")]       public int      NumericLead       { get; set; }
    [JsonPropertyName("avg_name_length")]    public double?  AvgNameLength     { get; set; }
    [JsonPropertyName("min_name_length")]    public int?     MinNameLength     { get; set; }
    [JsonPropertyName("max_name_length")]    public int      MaxNameLength     { get; set; }
    [JsonPropertyName("strip_ratio")]        public double?  StripRatio        { get; set; }
    [JsonPropertyName("verdict")]            public string?  Verdict           { get; set; }
    /// <summary>True when any IL2CPP metadata table was zeroed/demoted
    /// due to v38+ stride/count validation failure or TypeDef[0] mismatch.</summary>
    [JsonPropertyName("tablesDegraded")]      public bool     TablesDegraded      { get; set; }
    /// <summary>True when the loaded metadata version has a supported
    /// TypeDefinition layout (v24/27/29/31-39); false for strings-only
    /// versions (v16-23/25/26/28/30); null when omitted by older DLLs.</summary>
    [JsonPropertyName("typeTablesSupported")] public bool?    TypeTablesSupported { get; set; }
    [JsonPropertyName("error")]               public string?  Error               { get; set; }
}

// ---------------------------------------------------------------------------
// Find method instances + AOB pattern generator.
// findMethodInstances enumerates every overload of a named method on a class
// and returns each one's native address (Mono: post-JIT; IL2CPP: AOT) +
// decoded signature + a symbol-safe humanSuffix used for AA-script naming.
// getMethodAobPattern reads N bytes at any address, walks them with a
// minimal x64 length disassembler, returns a CE-style pattern with
// rel8/rel32 immediates and RIP-relative ModRM disp32 wildcarded.
// ---------------------------------------------------------------------------

public sealed class FindMethodInstancesResult
{
    [JsonPropertyName("method")]  public string                 Method  { get; set; } = string.Empty;
    [JsonPropertyName("count")]   public int                    Count   { get; set; }
    [JsonPropertyName("matches")] public List<MethodOverloadEntry> Matches { get; set; } = new();
    [JsonPropertyName("error")]   public string?                Error   { get; set; }
}

// ---------------------------------------------------------------------------
// Cross-class symbol finder.
//
// Searches every class in a single assembly for fields + methods whose name
// contains the (case-insensitive ASCII) substring `pattern`. One RPC call
// replaces the historical "click each class in turn" loop.
//
// Wire shape is unified across backends: Mono and IL2CPP emit the same
// `SearchSymbolMatch` records, with `Address` populated only on IL2CPP
// (Mono needs mono_compile_method to JIT a method, which is too expensive
// for bulk scanning — JIT is deferred to the user's follow-up "Call method"
// click).
// ---------------------------------------------------------------------------

public sealed class SearchSymbolsResult
{
    /// <summary>Matching rows, capped at the requested `limit` (default 200).</summary>
    [JsonPropertyName("matches")]         public List<SearchSymbolMatch> Matches        { get; set; } = new();
    /// <summary>Classes the backend walked. May exceed Matches.Count if Hits filtered out.</summary>
    [JsonPropertyName("scanned_classes")] public int                     ScannedClasses { get; set; }
    /// <summary>True when the result was cut short by `limit` — the user
    /// should narrow the pattern or raise the cap.</summary>
    [JsonPropertyName("truncated")]       public bool                    Truncated      { get; set; }
    /// <summary>Assemblies the caller asked for that the backend couldn't
    /// resolve (multi-assembly mode only). Empty / omitted on the wire
    /// in single-assembly mode where a missing assembly is a hard error.</summary>
    [JsonPropertyName("missing_assemblies")] public List<string>?        MissingAssemblies { get; set; }
    /// <summary>Per-assembly truncation (build #547 follow-up). In
    /// multi-assembly mode each assembly gets its own <c>limit</c> budget
    /// so a single big assembly (e.g. <c>Ak.Wwise.Api.WAAPI</c>) can't
    /// starve the rest. Any assembly that filled its per-asm budget is
    /// reported here so the UI can surface a "raise the limit to see more
    /// from X, Y, Z" hint. Empty / omitted in single-assembly mode (use
    /// <see cref="Truncated"/> there).</summary>
    [JsonPropertyName("truncated_assemblies")] public List<string>?      TruncatedAssemblies { get; set; }
    [JsonPropertyName("error")]           public string?                 Error          { get; set; }
}

public sealed class SearchSymbolMatch
{
    [JsonPropertyName("namespace")] public string  Namespace { get; set; } = string.Empty;
    [JsonPropertyName("class")]     public string  Class     { get; set; } = string.Empty;
    /// <summary>Assembly the row was found in. Multi-assembly scans need this
    /// to navigate back to the right Browser tab; single-assembly scans
    /// repeat the caller's input here for shape consistency.</summary>
    [JsonPropertyName("assembly")]  public string? Assembly  { get; set; }
    [JsonPropertyName("name")]      public string  Name      { get; set; } = string.Empty;
    /// <summary>"field" or "method".</summary>
    [JsonPropertyName("kind")]      public string  Kind      { get; set; } = string.Empty;
    /// <summary>Field type for "field" rows. Empty for "method" (return type
    /// isn't carried by the lightweight scan — use findMethodInstances for
    /// full method signatures).</summary>
    [JsonPropertyName("type")]      public string? Type      { get; set; }
    /// <summary>Field offset in bytes from instance base (for "field" rows).</summary>
    [JsonPropertyName("offset"), JsonConverter(typeof(NullableFieldOffsetJsonConverter))]
    public int? Offset { get; set; }
    /// <summary>AOT method address (IL2CPP "method" rows only). Mono methods
    /// land here as null because Mono JIT is deferred to the user-driven
    /// findMethodInstances / Call method flow.</summary>
    [JsonPropertyName("address")]   public string? Address   { get; set; }
    [JsonPropertyName("token")]     public uint?   Token     { get; set; }
    [JsonPropertyName("static")]    public bool    IsStatic  { get; set; }
}

/// <summary>
/// `dumpIl2cppSymbols` result — IL2CPP-only bulk dump of AOT method entry
/// points (code inside GameAssembly.dll) and `Il2CppClass*` pointers
/// (allocated by the runtime, outside the module). Drives the
/// debugger-symbol exporters (x64dbg .dd64 / Ghidra labels / IDA .idc).
/// </summary>
public sealed class DumpIl2cppSymbolsResult
{
    /// <summary>The module that owns the address of every method row.
    /// Always "GameAssembly.dll" for IL2CPP, or empty when the module
    /// can't be located (the backend then leaves <see cref="ModuleBase"/>
    /// at 0 too).</summary>
    [JsonPropertyName("moduleName")]      public string  ModuleName      { get; set; } = string.Empty;
    /// <summary>Module image base, formatted as uppercase "0x..." hex.
    /// "0x0000000000000000" when the module isn't located.</summary>
    [JsonPropertyName("moduleBase")]      public string  ModuleBase      { get; set; } = string.Empty;
    [JsonPropertyName("moduleSize")]      public ulong   ModuleSize      { get; set; }
    [JsonPropertyName("rows")]            public List<SymbolDumpRow> Rows { get; set; } = new();
    [JsonPropertyName("count")]           public int     Count           { get; set; }
    [JsonPropertyName("scanned_classes")] public int     ScannedClasses  { get; set; }
    [JsonPropertyName("truncated")]       public bool    Truncated       { get; set; }
    [JsonPropertyName("missing_assemblies")] public List<string>? MissingAssemblies { get; set; }
    [JsonPropertyName("error")]           public string? Error           { get; set; }
}

/// <summary>
/// `dumpClassInfo` result — bulk equivalent of `getClassInfo`. One row
/// per class across every requested assembly, in ONE pipe round-trip.
/// Replaces the N×getClassInfo client-side loop that
/// <see cref="Export.Il2cppHeaderBatchExporter"/> originally used (and
/// that caused the SaGa F2R >60s slow-quit documented in
/// lessons-learned.md "Phase C follow-up — IL2CPP equivalent"). Same
/// wire shape on both backends; Mono method rows carry null `Address`.
/// </summary>
public sealed class DumpClassInfoResult
{
    [JsonPropertyName("rows")]               public List<DumpedClassRow>  Rows               { get; set; } = new();
    [JsonPropertyName("count")]              public int                   Count              { get; set; }
    [JsonPropertyName("scanned")]            public int                   Scanned            { get; set; }
    [JsonPropertyName("truncated")]          public bool                  Truncated          { get; set; }
    [JsonPropertyName("missing_assemblies")] public List<string>?         MissingAssemblies  { get; set; }
    [JsonPropertyName("error")]              public string?               Error              { get; set; }
}

public sealed class DumpedClassRow
{
    [JsonPropertyName("assembly")]  public string                  Assembly  { get; set; } = string.Empty;
    [JsonPropertyName("namespace")] public string?                 Namespace { get; set; }
    [JsonPropertyName("name")]      public string                  Name      { get; set; } = string.Empty;
    [JsonPropertyName("parent")]    public ClassRef?               Parent    { get; set; }
    [JsonPropertyName("fields")]    public List<FieldEntry>?       Fields    { get; set; }
    [JsonPropertyName("methods")]   public List<MethodEntry>?      Methods   { get; set; }
    /// <summary>See <see cref="GetClassInfoResult.ValueSize"/>.</summary>
    [JsonPropertyName("value_size")] public int?                   ValueSize { get; set; }
    /// <summary>When set, this row failed server-side (e.g. ReadClassInfo
    /// returned !ok). Fields / Methods are then empty. UI consumers treat
    /// this the same as a null getClassInfo result — emit a `// SKIPPED`
    /// marker in the il2cpp.h instead of a struct body.</summary>
    [JsonPropertyName("error")]     public string?                 Error     { get; set; }
}

public sealed class SymbolDumpRow
{
    /// <summary>"class" or "method".</summary>
    [JsonPropertyName("kind")]        public string  Kind        { get; set; } = string.Empty;
    [JsonPropertyName("assembly")]    public string  Assembly    { get; set; } = string.Empty;
    [JsonPropertyName("namespace")]   public string  Namespace   { get; set; } = string.Empty;
    [JsonPropertyName("class")]       public string  Class       { get; set; } = string.Empty;
    /// <summary>Method simple name (method rows only).</summary>
    [JsonPropertyName("name")]        public string? Name        { get; set; }
    /// <summary>Method metadata token (method rows only).</summary>
    [JsonPropertyName("token")]       public uint?   Token       { get; set; }
    /// <summary>Method static flag (method rows only).</summary>
    [JsonPropertyName("static")]      public bool?   IsStatic    { get; set; }
    /// <summary>Absolute address, uppercase "0x..." hex. For class rows it's
    /// the `Il2CppClass*`, valid for this run of the game only; for method rows
    /// it's the AOT methodPointer.</summary>
    [JsonPropertyName("address")]     public string  Address     { get; set; } = string.Empty;
    /// <summary>Overload-disambiguating suffix (method rows only) — same
    /// shape as <c>findMethodInstances</c>: "noargs" / "int" / "3float" /
    /// "string_Card_Point". Keeps label collisions out of the
    /// generated debugger symbols.</summary>
    [JsonPropertyName("humanSuffix")] public string? HumanSuffix { get; set; }
}

// ---------------------------------------------------------------------------
// Field → Methods cross-reference (`findFieldReferences`).
//
// Inverse of <see cref="SearchSymbolsResult"/>: given a Unity field, list
// every method that touches it. Same wire shape across backends; the
// behavioural differences are captured in the response fields:
//   - Mono: <see cref="FieldReferenceRow.Address"/> null (JIT addresses
//     don't survive across runs; user-driven `findMethodInstances` /
//     `callMethod` flows are the way to get a real entry pointer).
//     <see cref="FieldReferenceRow.IlOffset"/> populated.
//   - IL2CPP: <see cref="FieldReferenceRow.Address"/> populated with
//     the AOT entry of the enclosing method; IlOffset null.
//   - IL2CPP also surfaces <see cref="FieldReferenceFieldInfo.StaticAddress"/>
//     so the UI can show where the field is stored.
// ---------------------------------------------------------------------------

public sealed class FindFieldReferencesResult
{
    [JsonPropertyName("ok")]              public bool                       Ok             { get; set; }
    [JsonPropertyName("field")]           public FieldReferenceFieldInfo?   Field          { get; set; }
    [JsonPropertyName("references")]      public List<FieldReferenceRow>    References     { get; set; } = new();
    [JsonPropertyName("scanned_methods")] public int                        ScannedMethods { get; set; }
    [JsonPropertyName("truncated")]       public bool                       Truncated      { get; set; }
    [JsonPropertyName("cancelled")]       public bool                       Cancelled      { get; set; }
    [JsonPropertyName("error")]           public string?                    Error          { get; set; }
    /// <summary>What the scan did not cover, or how to read an empty result.
    /// Can accompany rows. The text comes from the DLL and is shown as is. Null
    /// when there is nothing to add.</summary>
    [JsonPropertyName("note")]            public string?                    Note           { get; set; }
}

public sealed class FieldReferenceFieldInfo
{
    [JsonPropertyName("name")]          public string  Name          { get; set; } = string.Empty;
    [JsonPropertyName("type")]          public string? Type          { get; set; }
    [JsonPropertyName("offset"), JsonConverter(typeof(NullableLongFieldOffsetJsonConverter))]
    public long? Offset { get; set; }
    [JsonPropertyName("isStatic")]      public bool    IsStatic      { get; set; }
    /// <summary>Mono only — the field's FieldDef metadata token (0x04xxxxxx)
    /// that identifies the field while walking IL operand immediates.</summary>
    [JsonPropertyName("token")]         public uint?   Token         { get; set; }
    /// <summary>IL2CPP static fields: the address of the field's storage. Null
    /// while the game has not used the class yet; the scan can still find
    /// references then.</summary>
    [JsonPropertyName("staticAddress")] public string? StaticAddress { get; set; }
}

public sealed class FieldReferenceRow
{
    [JsonPropertyName("assembly")]       public string  Assembly       { get; set; } = string.Empty;
    [JsonPropertyName("namespace")]      public string  Namespace      { get; set; } = string.Empty;
    [JsonPropertyName("class")]          public string  Class          { get; set; } = string.Empty;
    [JsonPropertyName("method")]         public string  Method         { get; set; } = string.Empty;
    [JsonPropertyName("methodToken")]    public uint    MethodToken    { get; set; }
    [JsonPropertyName("methodFlags")]    public uint    MethodFlags    { get; set; }
    [JsonPropertyName("isMethodStatic")] public bool    IsMethodStatic { get; set; }
    /// <summary>True iff the *target* field is static. Carried per-row so
    /// the UI doesn't have to glance back at <see cref="FindFieldReferencesResult.Field"/>.</summary>
    [JsonPropertyName("isStatic")]       public bool    IsStatic       { get; set; }
    /// <summary>"read" or "write".</summary>
    [JsonPropertyName("kind")]           public string  Kind           { get; set; } = string.Empty;
    /// <summary>"exact", "chain-exact" (IL2CPP static field reached through its
    /// class) or "heuristic" (IL2CPP instance field, matched by offset).</summary>
    [JsonPropertyName("confidence")]     public string  Confidence     { get; set; } = string.Empty;
    /// <summary>Enclosing method's AOT entry address as uppercase "0x..."
    /// hex (IL2CPP). Null on Mono — JIT addresses don't survive restarts
    /// and bulk JIT is too expensive for this scan.</summary>
    [JsonPropertyName("address")]        public string? Address        { get; set; }
    /// <summary>Exact instruction pointer of the matching insn — IL2CPP
    /// only. Useful for "Navigate to disassembly" handoff.</summary>
    [JsonPropertyName("hitAddress")]     public string? HitAddress     { get; set; }
    /// <summary>Byte offset of the matching IL op within the method body
    /// — Mono only.</summary>
    [JsonPropertyName("ilOffset")]       public uint?   IlOffset       { get; set; }
}

// ---------------------------------------------------------------------------
// Main-thread dispatcher diagnostics.
//
// Read-only snapshot of the DLL's main-thread queue counters. Drives the
// connection-bar "Enable runInBackground" banner: if
// <see cref="DispatcherStatsResult.IsHealthy"/> is false but
// <see cref="DispatcherStatsResult.HookInstalled"/> is true, the engine
// is alive but stopped ticking — almost always means
// `Application.runInBackground = false` and the game lost focus. The
// banner surfaces a one-click fix instead of letting the user discover
// it via a 5-second RPC timeout.
// ---------------------------------------------------------------------------

public sealed class DispatcherStatsResult
{
    [JsonPropertyName("initialized")]      public bool   Initialized     { get; set; }
    [JsonPropertyName("hook_installed")]   public bool   HookInstalled   { get; set; }
    [JsonPropertyName("main_thread_id")]   public uint   MainThreadId    { get; set; }
    [JsonPropertyName("tick_count")]       public ulong  TickCount       { get; set; }
    [JsonPropertyName("submit_count")]     public ulong  SubmitCount     { get; set; }
    [JsonPropertyName("drain_count")]      public ulong  DrainCount      { get; set; }
    [JsonPropertyName("timeout_count")]    public ulong  TimeoutCount    { get; set; }
    [JsonPropertyName("reject_count")]     public ulong  RejectCount     { get; set; }
    /// <summary>Milliseconds since the dispatcher's drain hook last fired.
    /// Big values (&gt;1000ms) on a connected target almost always mean
    /// the engine has paused — typically focus-loss with
    /// <c>runInBackground=false</c>.</summary>
    [JsonPropertyName("last_tick_age_ms")] public long   LastTickAgeMs   { get; set; }
    [JsonPropertyName("queue_depth")]      public uint   QueueDepth      { get; set; }
    /// <summary>True when the hook is installed AND the drain has fired
    /// recently. False = either no hook (engine doesn't have one of the
    /// expected entry points) OR the engine is paused.</summary>
    [JsonPropertyName("is_healthy")]       public bool   IsHealthy       { get; set; }
    [JsonPropertyName("error")]            public string? Error          { get; set; }
}

// ---------------------------------------------------------------------------
// Unity-aware value search (scanFieldValue + Begin/Refine/End).
// ---------------------------------------------------------------------------

public sealed class ValueScanCandidate
{
    [JsonPropertyName("addr")]         public string  Address      { get; set; } = string.Empty;
    [JsonPropertyName("instAddr")]     public string? InstanceAddr { get; set; }
    [JsonPropertyName("asm")]          public string? Assembly     { get; set; }
    [JsonPropertyName("ns")]           public string? Namespace    { get; set; }
    [JsonPropertyName("class")]        public string? Class        { get; set; }
    [JsonPropertyName("field")]        public string? Field        { get; set; }
    [JsonPropertyName("fieldType")]    public string? FieldType    { get; set; }
    [JsonPropertyName("fieldKind")]    public string? FieldKind    { get; set; }
    [JsonPropertyName("fieldOffset")]  public long?   FieldOffset  { get; set; }
    /// <summary>Stringified current value — number for numeric scans, string
    /// for string scans. Wire shape is JSON value; we accept it as string
    /// after the round-trip to keep AOT serializers happy.</summary>
    [JsonPropertyName("currentValue")] public JsonElement? CurrentValue { get; set; }
    [JsonPropertyName("matchedLength")] public int?   MatchedLength { get; set; }
}

public sealed class BeginValueScanResult
{
    [JsonPropertyName("ok")]                public bool   Ok                { get; set; }
    [JsonPropertyName("sessionId")]         public string SessionId         { get; set; } = string.Empty;
    [JsonPropertyName("mode")]              public string Mode              { get; set; } = string.Empty;
    [JsonPropertyName("dataType")]          public string DataType          { get; set; } = string.Empty;
    [JsonPropertyName("scanType")]          public string ScanType          { get; set; } = string.Empty;
    /// <summary>Rows actually returned to the UI (= min(retained, display limit)).</summary>
    [JsonPropertyName("count")]             public int    Count             { get; set; }
    /// <summary>Managed candidates RETAINED in the DLL session for refine (≥ Count).
    /// Decoupled from display (2026-06-06) so a common value's instance survives
    /// the first scan even though only Count rows cross the pipe.</summary>
    [JsonPropertyName("totalCandidates")]   public int    TotalCandidates   { get; set; }
    [JsonPropertyName("retainCap")]         public int    RetainCap         { get; set; }
    [JsonPropertyName("droppedNonManaged")] public int    DroppedNonManaged { get; set; }
    [JsonPropertyName("truncated")]         public bool   Truncated         { get; set; }
    /// <summary>Raw memory matches hit the rawCap ceiling — there may be MORE
    /// instances of this value than were scanned (raise the cap or refine).</summary>
    [JsonPropertyName("rawTruncated")]      public bool   RawTruncated      { get; set; }
    /// <summary>Retained set hit retainCap — some managed matches weren't kept.</summary>
    [JsonPropertyName("retainTruncated")]   public bool   RetainTruncated   { get; set; }
    /// <summary>More candidates are retained than displayed (refine to narrow).</summary>
    [JsonPropertyName("displayTruncated")]  public bool   DisplayTruncated  { get; set; }
    [JsonPropertyName("scannedBytes")]      public long   ScannedBytes      { get; set; }
    [JsonPropertyName("candidates")]        public List<ValueScanCandidate> Candidates { get; set; } = new();
    [JsonPropertyName("error")]             public string? Error            { get; set; }
}

public sealed class RefineValueScanResult
{
    [JsonPropertyName("ok")]              public bool   Ok              { get; set; }
    [JsonPropertyName("sessionId")]       public string SessionId       { get; set; } = string.Empty;
    [JsonPropertyName("scanType")]        public string ScanType        { get; set; } = string.Empty;
    [JsonPropertyName("dataType")]        public string DataType        { get; set; } = string.Empty;
    [JsonPropertyName("count")]           public int    Count           { get; set; }
    [JsonPropertyName("totalCandidates")] public int    TotalCandidates { get; set; }
    [JsonPropertyName("removed")]         public int    Removed         { get; set; }
    [JsonPropertyName("truncated")]       public bool   Truncated       { get; set; }
    [JsonPropertyName("candidates")]      public List<ValueScanCandidate> Candidates { get; set; } = new();
    [JsonPropertyName("error")]           public string? Error          { get; set; }
}

public sealed class EndValueScanResult
{
    [JsonPropertyName("ok")]        public bool   Ok        { get; set; }
    [JsonPropertyName("sessionId")] public string SessionId { get; set; } = string.Empty;
    [JsonPropertyName("dropped")]   public bool   Dropped   { get; set; }
    [JsonPropertyName("error")]     public string? Error    { get; set; }
}

// ---------------------------------------------------------------------------
// Group scan (multiple-values) — begin/refine/query/end. The candidate +
// slot-match DTOs are shared across the live (DLL) path and the Snapshot / SPC
// group engines so all three bind the same master-detail result template.
// ---------------------------------------------------------------------------

/// <summary>One slot of a group scan REQUEST. On the first scan the server
/// honours dataType + scanType(exact|range) + value(+valueTo); on refine it
/// reads scanType (incl. changed/unchanged/increased/decreased) + value(s) and
/// ignores dataType (the session remembers each slot's width).</summary>
public sealed class GroupSlotRequest
{
    [JsonPropertyName("dataType")]  public string       DataType  { get; set; } = "int32";
    [JsonPropertyName("scanType")]  public string       ScanType  { get; set; } = "exact";
    /// <summary>Exact typed JSON value (Int64/UInt64 for integer slots, Double for float/double).</summary>
    [JsonPropertyName("value")]     public JsonElement? Value     { get; set; }
    [JsonPropertyName("valueTo")]   public JsonElement? ValueTo   { get; set; }
    [JsonPropertyName("tolerance")] public double?      Tolerance { get; set; }
}

/// <summary>One slot's match within a group candidate. <see cref="MatchedOffsets"/>
/// lists every field offset that still satisfies the slot; <see cref="Locked"/> is
/// set once a single field remains. The other fields describe the slot's SDR
/// representative leaf (distinct per slot).</summary>
public sealed class GroupSlotMatch
{
    [JsonPropertyName("slotIdx")]        public int          SlotIndex      { get; set; }
    [JsonPropertyName("matchedOffsets")] public List<long>   MatchedOffsets { get; set; } = new();
    [JsonPropertyName("locked")]         public bool         Locked         { get; set; }
    [JsonPropertyName("addr")]           public string?      Address        { get; set; }
    [JsonPropertyName("fieldOffset")]    public long?        FieldOffset    { get; set; }
    [JsonPropertyName("field")]          public string?      Field          { get; set; }
    [JsonPropertyName("fieldType")]      public string?      FieldType      { get; set; }
    [JsonPropertyName("fieldKind")]      public string?      FieldKind      { get; set; }
    [JsonPropertyName("currentValue")]   public JsonElement? CurrentValue   { get; set; }
}

/// <summary>One matched instance: N values co-occur at distinct fields. Each
/// slot maps to a distinct field (a System of Distinct Representatives).</summary>
public sealed class GroupCandidate
{
    [JsonPropertyName("instAddr")] public string  InstanceAddr { get; set; } = string.Empty;
    [JsonPropertyName("asm")]      public string? Assembly     { get; set; }
    [JsonPropertyName("ns")]       public string? Namespace    { get; set; }
    [JsonPropertyName("class")]    public string? Class        { get; set; }
    [JsonPropertyName("slots")]    public List<GroupSlotMatch> Slots { get; set; } = new();
}

public sealed class BeginGroupScanResult
{
    [JsonPropertyName("ok")]              public bool   Ok              { get; set; }
    [JsonPropertyName("sessionId")]       public string SessionId       { get; set; } = string.Empty;
    [JsonPropertyName("mode")]            public string Mode            { get; set; } = string.Empty;
    [JsonPropertyName("slotCount")]       public int    SlotCount       { get; set; }
    [JsonPropertyName("count")]           public int    Count           { get; set; }
    [JsonPropertyName("totalCandidates")] public int    TotalCandidates { get; set; }
    [JsonPropertyName("retainCap")]       public int    RetainCap       { get; set; }
    [JsonPropertyName("rawTotal")]        public long   RawTotal        { get; set; }
    /// <summary>A slot had more memory matches than were read: an instance may be
    /// missing, and refining cannot bring it back.</summary>
    [JsonPropertyName("rawTruncated")]    public bool   RawTruncated    { get; set; }
    [JsonPropertyName("truncated")]       public bool   Truncated       { get; set; }
    [JsonPropertyName("scannedBytes")]    public long   ScannedBytes    { get; set; }
    [JsonPropertyName("cancelled")]       public bool   Cancelled       { get; set; }
    [JsonPropertyName("candidates")]      public List<GroupCandidate> Candidates { get; set; } = new();
    [JsonPropertyName("error")]           public string? Error          { get; set; }
}

public sealed class RefineGroupScanResult
{
    [JsonPropertyName("ok")]              public bool   Ok              { get; set; }
    [JsonPropertyName("sessionId")]       public string SessionId       { get; set; } = string.Empty;
    [JsonPropertyName("count")]           public int    Count           { get; set; }
    [JsonPropertyName("totalCandidates")] public int    TotalCandidates { get; set; }
    [JsonPropertyName("removed")]         public int    Removed         { get; set; }
    [JsonPropertyName("truncated")]       public bool   Truncated       { get; set; }
    [JsonPropertyName("candidates")]      public List<GroupCandidate> Candidates { get; set; } = new();
    [JsonPropertyName("error")]           public string? Error          { get; set; }
}

public sealed class QueryGroupCandidatesResult
{
    [JsonPropertyName("ok")]              public bool   Ok              { get; set; }
    [JsonPropertyName("sessionId")]       public string SessionId       { get; set; } = string.Empty;
    [JsonPropertyName("offset")]          public int    Offset          { get; set; }
    [JsonPropertyName("count")]           public int    Count           { get; set; }
    [JsonPropertyName("totalCandidates")] public int    TotalCandidates { get; set; }
    [JsonPropertyName("truncated")]       public bool   Truncated       { get; set; }
    [JsonPropertyName("candidates")]      public List<GroupCandidate> Candidates { get; set; } = new();
    [JsonPropertyName("error")]           public string? Error          { get; set; }
}

public sealed class EndGroupScanResult
{
    [JsonPropertyName("ok")]        public bool   Ok        { get; set; }
    [JsonPropertyName("sessionId")] public string SessionId { get; set; } = string.Empty;
    [JsonPropertyName("dropped")]   public bool   Dropped   { get; set; }
    [JsonPropertyName("error")]     public string? Error    { get; set; }
}

public sealed class MethodOverloadEntry
{
    [JsonPropertyName("name")]               public string       Name              { get; set; } = string.Empty;
    [JsonPropertyName("token")]              public uint         Token             { get; set; }
    [JsonPropertyName("flags")]              public uint         Flags             { get; set; }
    [JsonPropertyName("iflags")]             public uint         IFlags            { get; set; }
    [JsonPropertyName("isStatic")]           public bool         IsStatic          { get; set; }
    [JsonPropertyName("isVirtual")]          public bool         IsVirtual         { get; set; }
    [JsonPropertyName("isAbstract")]         public bool         IsAbstract        { get; set; }
    [JsonPropertyName("compiled")]           public bool         Compiled          { get; set; }
    [JsonPropertyName("address")]            public string?      Address           { get; set; }
    [JsonPropertyName("paramTypes")]         public List<string> ParamTypes        { get; set; } = new();
    [JsonPropertyName("paramNames")]         public List<string> ParamNames        { get; set; } = new();
    [JsonPropertyName("returnType")]         public string?      ReturnType        { get; set; }
    [JsonPropertyName("declaringClass")]     public string?      DeclaringClass    { get; set; }
    [JsonPropertyName("declaringNamespace")] public string?      DeclaringNamespace { get; set; }
    [JsonPropertyName("signature")]          public string?      Signature         { get; set; }
    [JsonPropertyName("humanSuffix")]        public string?      HumanSuffix       { get; set; }
}

public sealed class GetMethodAobPatternResult
{
    [JsonPropertyName("address")]       public string?               Address       { get; set; }
    [JsonPropertyName("length")]        public int                   Length        { get; set; }
    [JsonPropertyName("pattern")]       public string?               Pattern       { get; set; }
    [JsonPropertyName("bytes")]         public string?               Bytes         { get; set; }
    [JsonPropertyName("moduleName")]    public string?               ModuleName    { get; set; }
    [JsonPropertyName("moduleBase")]    public string?               ModuleBase    { get; set; }
    [JsonPropertyName("moduleOffset")]  public string?               ModuleOffset  { get; set; }
    [JsonPropertyName("moduleSize")]    public long                  ModuleSize    { get; set; }
    [JsonPropertyName("stats")]         public AobPatternStats?      Stats         { get; set; }
    [JsonPropertyName("decoderBailed")] public bool                  DecoderBailed { get; set; }
    [JsonPropertyName("bailedAt")]      public int?                  BailedAt      { get; set; }
    [JsonPropertyName("error")]         public string?               Error         { get; set; }
}

public sealed class AobPatternStats
{
    [JsonPropertyName("instructions")] public int Instructions { get; set; }
    [JsonPropertyName("wildcards")]    public int Wildcards    { get; set; }
    [JsonPropertyName("relBranches")]  public int RelBranches  { get; set; }
    [JsonPropertyName("ripRel")]       public int RipRel       { get; set; }
    [JsonPropertyName("absAddr")]      public int AbsAddr      { get; set; }
}

// ---------------------------------------------------------------------------
// callMethod (Lua-callable Unity methods).
//
// Wire shape mirrors docs/lua-invoke.md. Request carries:
//   * class triple (assembly + namespace + name) — same as getClassInfo
//   * method name + optional signatureMatch substring
//   * optional instance hex address (null/omit = static)
//   * args array of {type, value} pairs
// Response is the typed return value (decoded per the resolved method's
// formal returnType — see lua-invoke.md "returnValue encoding by
// returnType" table) plus any captured managed exception.
// ---------------------------------------------------------------------------

/// <summary>
/// One {type, value} pair in the wire `args` array. `Value` is polymorphic
/// (string for "string", number for primitives, hex string for "address",
/// JsonValueKind.Null for "null") — kept as <see cref="JsonElement"/> so
/// the source-gen serializer doesn't need a polymorphic shape.
/// </summary>
public sealed class CallArgRequest
{
    [JsonPropertyName("type")]  public string      Type  { get; set; } = string.Empty;
    [JsonPropertyName("value")] public JsonElement Value { get; set; }
    /// <summary>
    /// Value-struct arg only (wire `type: "value-struct"`): the struct's raw
    /// little-endian memory image as a hex string. Omitted (null) for every
    /// other arg kind, which carry their payload in <see cref="Value"/>.
    /// </summary>
    [JsonPropertyName("bytes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Bytes { get; set; }
}

public sealed class CallMethodResult
{
    /// <summary>True iff the call ran AND no managed exception was raised.</summary>
    [JsonPropertyName("ok")]          public bool                  Ok          { get; set; }
    /// <summary>Protocol-level error (resolution / arg / config). Empty if call ran.</summary>
    [JsonPropertyName("error")]       public string?               Error       { get; set; }
    /// <summary>The resolved method's formal return type (e.g. "System.Int32").</summary>
    [JsonPropertyName("returnType")]  public string?               ReturnType  { get; set; }
    /// <summary>
    /// Polymorphic — number for primitives, string for System.String (decoded
    /// UTF-8) and address-encoded reference types ("0x..."), the strings
    /// "NaN" / "Infinity" / "-Infinity" for a float JSON has no number for, null
    /// for void, a null string, or a value that <see cref="Note"/> says was not
    /// returned. Caller should switch on <see cref="ReturnType"/>, not on the
    /// JSON kind.
    /// </summary>
    [JsonPropertyName("returnValue")] public JsonElement           ReturnValue { get; set; }
    /// <summary>"Type: message" if a managed exception was caught; null otherwise.</summary>
    [JsonPropertyName("exception")]   public string?               Exception   { get; set; }
    [JsonPropertyName("elapsedMs")]   public long                  ElapsedMs   { get; set; }
    /// <summary>
    /// Value-type-by-value return (Vector3/Quaternion/…): the struct's raw
    /// little-endian bytes as a hex string. Present only when the call passed
    /// <c>returnStruct:true</c> and the DLL decoded it. Decode the float
    /// components with <see cref="CallArgFactory.DecodeStructFloats"/>.
    /// </summary>
    [JsonPropertyName("returnStructBytes")] public string?         ReturnStructBytes { get; set; }
    /// <summary>Byte length of <see cref="ReturnStructBytes"/> (0 when absent).</summary>
    [JsonPropertyName("returnStructSize")]  public int             ReturnStructSize  { get; set; }
    /// <summary>Why <see cref="ReturnValue"/> is null although the method
    /// returned something.</summary>
    [JsonPropertyName("note")]        public string?               Note        { get; set; }
    [JsonPropertyName("method")]      public CallMethodMethodInfo? Method      { get; set; }
}

public sealed class CallMethodMethodInfo
{
    [JsonPropertyName("address")]     public string? Address     { get; set; }
    [JsonPropertyName("signature")]   public string? Signature   { get; set; }
    [JsonPropertyName("humanSuffix")] public string? HumanSuffix { get; set; }
}

// ---------------------------------------------------------------------------
// getEnumValues. Used by the smart-typed editors so the MethodCallWindow can
// render a ComboBox of named enum members instead of a raw integer TextBox.
// IL2CPP combines runtime + metadata; Mono needs the optional export
// mono_field_get_data (returns `error` if missing — caller treats that as
// soft-fail and reverts to text).
// ---------------------------------------------------------------------------

public sealed class GetEnumValuesResult
{
    /// <summary>The assembly that declares the enum; null from a DLL that does not say.</summary>
    [JsonPropertyName("assembly")]        public string?              Assembly       { get; set; }
    [JsonPropertyName("namespace")]       public string?              Namespace      { get; set; }
    [JsonPropertyName("name")]            public string?              Name           { get; set; }
    [JsonPropertyName("underlying_type")] public string?              UnderlyingType { get; set; }
    [JsonPropertyName("count")]           public int                  Count          { get; set; }
    [JsonPropertyName("values")]          public List<EnumValueEntry> Values         { get; set; } = new();
    [JsonPropertyName("error")]           public string?              Error          { get; set; }
    [JsonPropertyName("hint")]            public string?              Hint           { get; set; }
    /// <summary>When the class isn't an enum the DLL returns the parent class name (e.g. "Object").</summary>
    [JsonPropertyName("parent")]          public string?              Parent         { get; set; }
}

public sealed class EnumValueEntry
{
    [JsonPropertyName("name")]         public string       Name        { get; set; } = string.Empty;
    [JsonPropertyName("field_index")]  public int?         FieldIndex  { get; set; }
    /// <summary>
    /// Decoded numeric value (number for integer / float / Boolean enums, raw
    /// numeric for Char). Null when the DLL couldn't decode the blob and set
    /// <see cref="DecodeError"/> instead.
    /// </summary>
    [JsonPropertyName("value")]        public JsonElement? Value       { get; set; }
    [JsonPropertyName("enc_bytes")]    public int?         EncBytes    { get; set; }
    [JsonPropertyName("raw_hex")]      public string?      RawHex      { get; set; }
    [JsonPropertyName("decode_error")] public string?      DecodeError { get; set; }
}

// ---------------------------------------------------------------------------
// Snapshot & Diff (snapshotBegin / snapshotChunk / snapshotEnd).
// ---------------------------------------------------------------------------

/// <summary>Per-assembly summary returned in the Begin response's `plan`
/// array. UI uses this for the "X classes / Y instances per assembly"
/// progress feedback.</summary>
public sealed class SnapshotPlanEntry
{
    [JsonPropertyName("assembly")]      public string Assembly      { get; set; } = string.Empty;
    [JsonPropertyName("classCount")]    public int    ClassCount    { get; set; }
    [JsonPropertyName("instanceCount")] public int    InstanceCount { get; set; }
}

public sealed class SnapshotScanStats
{
    [JsonPropertyName("regionsTotal")]     public int  RegionsTotal     { get; set; }
    [JsonPropertyName("regionsScanned")]   public int  RegionsScanned   { get; set; }
    [JsonPropertyName("regionsSkipImage")] public int  RegionsSkipImage { get; set; }
    [JsonPropertyName("regionsSkipStack")] public int  RegionsSkipStack { get; set; }
    [JsonPropertyName("bytesScanned")]     public long BytesScanned     { get; set; }
    /// <summary>Mono-only stat — number of vtable→klass derefs the wide scan
    /// resolved on its first pass. IL2CPP returns null.</summary>
    [JsonPropertyName("vtablesResolved")]  public int? VtablesResolved  { get; set; }
}

public sealed class SnapshotDecodeStats
{
    [JsonPropertyName("decodedClasses")]           public int DecodedClasses           { get; set; }
    [JsonPropertyName("decodedInstances")]         public int DecodedInstances         { get; set; }
    /// <summary>IL2CPP streaming instances skipped during deferred chunk
    /// decode because their live object header no longer matched the expected
    /// class pointer (freed / repurposed between Begin and Chunk).</summary>
    [JsonPropertyName("staleInstances")]           public int StaleInstances           { get; set; }
    [JsonPropertyName("decodedArrays")]            public int DecodedArrays            { get; set; }
    [JsonPropertyName("skippedOpenGenericArrays")] public int SkippedOpenGenericArrays { get; set; }
    [JsonPropertyName("classInfoCacheHits")]       public int ClassInfoCacheHits       { get; set; }
    [JsonPropertyName("classInfoCacheMisses")]     public int ClassInfoCacheMisses     { get; set; }

    /// <summary>Number of reference-array elements whose
    /// inner fields were captured this snapshot.</summary>
    [JsonPropertyName("decodedElementSets")]       public int DecodedElementSets       { get; set; }

    /// <summary>True if the element-capture budget was
    /// reached and the remaining reference-array elements were left ptr-only
    /// (blanket capture on a large game). The UI surfaces this so the user
    /// knows to narrow with explicit targets for full coverage.</summary>
    [JsonPropertyName("elementBudgetHit")]         public bool ElementBudgetHit        { get; set; }
}

public sealed class SnapshotBeginResult
{
    [JsonPropertyName("ok")]              public bool   Ok              { get; set; }
    [JsonPropertyName("snapshotId")]      public string SnapshotId      { get; set; } = string.Empty;
    [JsonPropertyName("capturedAt")]      public string CapturedAt      { get; set; } = string.Empty;
    [JsonPropertyName("gameBuildId")]     public string GameBuildId     { get; set; } = string.Empty;
    /// <summary>See <see cref="HandshakeResult.GameCodeId"/>.</summary>
    [JsonPropertyName("gameCodeId")]      public string? GameCodeId     { get; set; }
    [JsonPropertyName("gameSessionId")]   public string GameSessionId   { get; set; } = string.Empty;
    [JsonPropertyName("instanceCap")]     public int    InstanceCap     { get; set; }
    [JsonPropertyName("arrayCap")]        public int    ArrayCap        { get; set; }

    /// <summary>Effective reference-array inner-field
    /// capture state for this snapshot. The DLL echoes back the value it
    /// actually used after the x86 blanket gate, so the UI can tell when a
    /// requested capture was silently disabled on a 32-bit target (request
    /// true but this false → "enabled inner-field capture needs a target on
    /// 32-bit").</summary>
    [JsonPropertyName("arrayElementFields")] public bool ArrayElementFields { get; set; }
    [JsonPropertyName("elementFieldCap")]    public int  ElementFieldCap    { get; set; }

    [JsonPropertyName("totalClasses")]    public int    TotalClasses    { get; set; }
    [JsonPropertyName("totalInstances")]  public int    TotalInstances  { get; set; }
    [JsonPropertyName("plan")]            public List<SnapshotPlanEntry> Plan       { get; set; } = new();
    [JsonPropertyName("scanStats")]       public SnapshotScanStats?      ScanStats   { get; set; }
    [JsonPropertyName("decodeStats")]     public SnapshotDecodeStats?    DecodeStats { get; set; }
    [JsonPropertyName("excludedSystemAssemblies")] public int            ExcludedSystemAssemblies { get; set; }
    [JsonPropertyName("includeSystemAssemblies")]  public bool           IncludeSystemAssemblies  { get; set; }
    [JsonPropertyName("cancelled")]       public bool                    Cancelled   { get; set; }
    [JsonPropertyName("error")]           public string?                 Error       { get; set; }

    /// <summary>True when the decode stopped early because the
    /// game's private usage crossed the memory budget (snapshot is partial).</summary>
    [JsonPropertyName("truncatedByMemory")] public bool TruncatedByMemory { get; set; }

    /// <summary>True when the decode stopped early because the
    /// total decoded-instance budget was reached. The ascending-population
    /// plan sort means the dropped classes are the high-population ones.</summary>
    [JsonPropertyName("truncatedByCount")]  public bool TruncatedByCount  { get; set; }

    /// <summary>Rows added for closed generic instantiations (Pool&lt;Bullet&gt;).</summary>
    [JsonPropertyName("genericClasses")]          public int  GenericClasses          { get; set; }

    /// <summary>Some generic instantiations may have no row (cap, or a scan that
    /// cannot find them).</summary>
    [JsonPropertyName("genericClassesTruncated")] public bool GenericClassesTruncated { get; set; }

    /// <summary>The heap walk ran out of memory somewhere, so instances may be
    /// missing from any class.</summary>
    [JsonPropertyName("scanIncomplete")]          public bool ScanIncomplete          { get; set; }

    /// <summary>Game-process pointer size echoed back
    /// from the DLL on every snapshotBegin. 4 = x86 (32-bit OOM risk),
    /// 8 = x64. Populated even when Error is set (the 32-bit OOM
    /// refusal includes it so the UI can show the right banner).</summary>
    [JsonPropertyName("gamePointerSize")]    public int?   GamePointerSize  { get; set; }

    /// <summary>Post-decode game-process WorkingSet in bytes. UI surfaces
    /// this in the snapshot status line alongside its own WorkingSet.</summary>
    [JsonPropertyName("gameWorkingSet")]     public ulong? GameWorkingSet   { get; set; }

    /// <summary>Post-decode game-process PrivateUsage in bytes — used
    /// by the UI to warn before snap #2 if we're approaching the
    /// 32-bit OOM threshold.</summary>
    [JsonPropertyName("gamePrivateUsage")]   public ulong? GamePrivateUsage { get; set; }
}

/// <summary>One field inside an instance (or one static field of a class).
/// The shape mirrors the existing <see cref="WalkedField"/> with the
/// addition of <see cref="ArrayElements"/> (inline T[] capture from the
/// snapshot walker) and <see cref="ArrayError"/> for arrays whose stored
/// pointer didn't point at a valid managed array header (false-positive
/// instances).</summary>
public sealed class SnapshotFieldEntry
{
    // Phase "field-compact": this object exists ~12M× in a large snapshot, so
    // its per-instance footprint dominates the retained Classes tree. The COMMON
    // field (scalar number / bool / enum) populates only the schema keys
    // (name/type/offset/from/is_enum/is_value_type) + one value (ValueRaw). The
    // rarely-set members live in a lazily-allocated <see cref="FieldExtras"/> so
    // the common field carries one extra null ref instead of ~9 inline slots, and
    // the two tri-state bools pack into <see cref="_flags"/>. Every wire/DB
    // property is preserved verbatim (same name + [JsonPropertyName] + type) as a
    // forwarding accessor, so the source-gen JSON round-trip and every consumer
    // (diff / SPC / pivot / export / interner) are byte- and behaviour-identical.
    private byte         _flags;
    private FieldExtras? _extras;

    private const byte EnumKnown = 1 << 0, EnumTrue = 1 << 1;
    private const byte VtKnown   = 1 << 2, VtTrue   = 1 << 3;

    [JsonPropertyName("name")]              public string       Name             { get; set; } = string.Empty;
    [JsonPropertyName("type")]              public string       Type             { get; set; } = string.Empty;
    /// <summary>Byte offset, or -1 when the field has none (a [ThreadStatic]
    /// static). Stored snapshots can carry the raw unsigned sentinel, so the
    /// converter folds anything outside Int32 to -1 instead of throwing.</summary>
    [JsonPropertyName("offset"), JsonConverter(typeof(FieldOffsetJsonConverter))]
    public int Offset { get; set; }
    [JsonPropertyName("from")]              public string?      From             { get; set; }

    /// <summary>Tri-state (null / false / true), packed into <see cref="_flags"/>.
    /// In practice the DLL only ever emits <c>true</c> (omits the key otherwise),
    /// but the packing preserves all three states for a lossless round-trip.</summary>
    [JsonPropertyName("is_enum")]
    public bool? IsEnum
    {
        get => (_flags & EnumKnown) == 0 ? null : (_flags & EnumTrue) != 0;
        set => _flags = (byte)((_flags & ~(EnumKnown | EnumTrue))
                       | (value is bool b ? EnumKnown | (b ? EnumTrue : 0) : 0));
    }

    /// <summary>Tri-state (null / false / true), packed into <see cref="_flags"/>.</summary>
    [JsonPropertyName("is_value_type")]
    public bool? IsValueType
    {
        get => (_flags & VtKnown) == 0 ? null : (_flags & VtTrue) != 0;
        set => _flags = (byte)((_flags & ~(VtKnown | VtTrue))
                       | (value is bool b ? VtKnown | (b ? VtTrue : 0) : 0));
    }

    /// <summary>Value compaction — the field's scalar value as raw
    /// JSON text (e.g. <c>325</c>, <c>true</c>, <c>"hi"</c>). Stored as a small
    /// string instead of a <see cref="JsonElement"/> so the model doesn't retain
    /// a standalone <c>JsonDocument</c> per value. Serializes under the wire key
    /// <c>"value"</c> via <see cref="RawJsonStringConverter"/> (lossless), so old
    /// snapshots round-trip unchanged.</summary>
    [JsonPropertyName("value")]
    [JsonConverter(typeof(RawJsonStringConverter))]
    public string? ValueRaw { get; set; }

    /// <summary>Back-compat accessor: the value as a <see cref="JsonElement"/>.
    /// GET parses <see cref="ValueRaw"/> on demand (transient document, GC'd);
    /// SET stores the element's raw text. Not serialized (the wire/DB key is
    /// <c>"value"</c> via <see cref="ValueRaw"/>). Hot paths should prefer
    /// <see cref="ValueRaw"/> to avoid the per-access parse.</summary>
    [JsonIgnore]
    public JsonElement? Value
    {
        get
        {
            if (ValueRaw is null) return null;
            try { return JsonDocument.Parse(ValueRaw).RootElement; }
            catch (JsonException) { return null; }
        }
        set => ValueRaw = value is { } v ? v.GetRawText() : null;
    }

    [JsonPropertyName("ptr")]               public string?      Ptr              { get; set; }
    [JsonPropertyName("string")]            public string?      StringValue      { get; set; }

    // ↓ rarely-set members — backed by the lazy FieldExtras side-object. A field
    //   that doesn't set any of these keeps _extras == null. Snapshot decode does
    //   NOT emit a per-field "address" (only instance/array-element level), so
    //   Address is effectively always null here.
    [JsonPropertyName("address")]
    public string? Address
    {
        get => _extras?.Address;
        set { if (value is not null) (_extras ??= new()).Address = value; else if (_extras is not null) _extras.Address = null; }
    }

    [JsonPropertyName("string_length")]
    public int? StringLength
    {
        get => _extras?.StringLength;
        set { if (value is not null) (_extras ??= new()).StringLength = value; else if (_extras is not null) _extras.StringLength = null; }
    }

    [JsonPropertyName("string_error")]
    public string? StringError
    {
        get => _extras?.StringError;
        set { if (value is not null) (_extras ??= new()).StringError = value; else if (_extras is not null) _extras.StringError = null; }
    }

    [JsonPropertyName("error")]
    public string? Error
    {
        get => _extras?.Error;
        set { if (value is not null) (_extras ??= new()).Error = value; else if (_extras is not null) _extras.Error = null; }
    }

    [JsonPropertyName("arrayElements")]
    public SnapshotArrayElements? ArrayElements
    {
        get => _extras?.ArrayElements;
        set { if (value is not null) (_extras ??= new()).ArrayElements = value; else if (_extras is not null) _extras.ArrayElements = null; }
    }

    /// <summary>Inline value-type struct members (Vector3 x/y/z,
    /// Quaternion x/y/z/w, custom struct fields), one level deep, captured at
    /// snapshot time by the DLL's value-struct decode. Each member is itself a
    /// <see cref="SnapshotFieldEntry"/> (name/type/offset + a scalar value).
    /// Null on primitives, references, arrays, and captures without
    /// struct members. Mirrors <see cref="SnapshotArrayElement.Fields"/>;
    /// rides through the deduped <c>V</c> path + <c>payload_gzip</c> as a
    /// value key, so old <c>.db</c> files stay compatible.</summary>
    [JsonPropertyName("fields")]
    public List<SnapshotFieldEntry>? Fields
    {
        get => _extras?.Fields;
        set { if (value is not null) (_extras ??= new()).Fields = value; else if (_extras is not null) _extras.Fields = null; }
    }

    [JsonPropertyName("arrayError")]
    public string? ArrayError
    {
        get => _extras?.ArrayError;
        set { if (value is not null) (_extras ??= new()).ArrayError = value; else if (_extras is not null) _extras.ArrayError = null; }
    }

    // ulong? not long?: C++ writes std::uintptr_t which on x64 is uint64.
    // False-positive instances can have garbage values > Int64.MaxValue
    // (build #627 SaGa F2R / BongoCat smoke: JsonException at this field
    // when value didn't fit signed long). ulong covers the full range.
    [JsonPropertyName("arrayErrorLength")]
    public ulong? ArrayErrorLength
    {
        get => _extras?.ArrayErrorLength;
        set { if (value is not null) (_extras ??= new()).ArrayErrorLength = value; else if (_extras is not null) _extras.ArrayErrorLength = null; }
    }
}

/// <summary>Lazily-allocated overflow storage for the rarely-set
/// <see cref="SnapshotFieldEntry"/> members. NOT serialized directly (no
/// <c>[JsonPropertyName]</c>, never registered in the source-gen context) — the
/// owning entry's forwarding properties carry the wire keys. Keeping these off
/// the common (scalar) field cuts ~9 inline slots per entry × millions of
/// fields.</summary>
internal sealed class FieldExtras
{
    public string?                   Address;
    public int?                      StringLength;
    public string?                   StringError;
    public string?                   Error;
    public SnapshotArrayElements?    ArrayElements;
    public List<SnapshotFieldEntry>? Fields;
    public string?                   ArrayError;
    public ulong?                    ArrayErrorLength;
}

/// <summary>Per-class field metadata, emitted ONCE per class on the
/// wire (the dedup). A class's instances carry only a value array
/// (<see cref="SnapshotInstanceEntry.V"/>) aligned to this schema order; the UI
/// re-expands them into <see cref="SnapshotFieldEntry"/> on receive
/// (<see cref="SnapshotChunkResult.NormalizeDeduped"/>) so every downstream
/// consumer + SQLite stays on the existing model. Old (non-deduped) snapshots
/// have <see cref="SnapshotClassEntry.Schema"/> null and keep inline fields.</summary>
public sealed class SnapshotFieldSchema
{
    [JsonPropertyName("name")]          public string  Name        { get; set; } = string.Empty;
    [JsonPropertyName("type")]          public string  Type        { get; set; } = string.Empty;
    /// <inheritdoc cref="SnapshotFieldEntry.Offset"/>
    [JsonPropertyName("offset"), JsonConverter(typeof(FieldOffsetJsonConverter))]
    public int Offset { get; set; }
    [JsonPropertyName("from")]          public string? From        { get; set; }
    [JsonPropertyName("is_enum")]       public bool?   IsEnum      { get; set; }
    [JsonPropertyName("is_value_type")] public bool?   IsValueType { get; set; }
}

public sealed class SnapshotArrayElement
{
    // Same compaction rationale as SnapshotFieldEntry: ~6M of these in a large
    // snapshot. A primitive element populates only Index + ValueRaw; the rarer
    // members (error / address / fields / element_class_error) live in the lazy
    // <see cref="ElementExtras"/>. Wire keys + public API preserved verbatim.
    private ElementExtras? _extras;

    [JsonPropertyName("index")]   public int          Index   { get; set; }

    /// <summary>Value compaction — see
    /// <see cref="SnapshotFieldEntry.ValueRaw"/>. Raw JSON text backing store.</summary>
    [JsonPropertyName("value")]
    [JsonConverter(typeof(RawJsonStringConverter))]
    public string?      ValueRaw { get; set; }

    /// <summary>Back-compat accessor (computed). See
    /// <see cref="SnapshotFieldEntry.Value"/>.</summary>
    [JsonIgnore]
    public JsonElement? Value
    {
        get
        {
            if (ValueRaw is null) return null;
            try { return JsonDocument.Parse(ValueRaw).RootElement; }
            catch (JsonException) { return null; }
        }
        set => ValueRaw = value is { } v ? v.GetRawText() : null;
    }

    [JsonPropertyName("ptr")]     public string?      Ptr     { get; set; }
    [JsonPropertyName("string")]  public string?      String  { get; set; }

    [JsonPropertyName("error")]
    public string? Error
    {
        get => _extras?.Error;
        set { if (value is not null) (_extras ??= new()).Error = value; else if (_extras is not null) _extras.Error = null; }
    }

    [JsonPropertyName("address")]
    public string? Address
    {
        get => _extras?.Address;
        set { if (value is not null) (_extras ??= new()).Address = value; else if (_extras is not null) _extras.Address = null; }
    }

    /// <summary>For a reference-type array element,
    /// the element object's own captured fields, one level deep. Null on
    /// elements captured before Layer B, on primitive elements, and when
    /// the DLL's <c>arrayElementFields</c> capture was off. Lets the Class
    /// Pivot tab key array elements by an inner field (e.g.
    /// <c>StatConvertCollectionData[]</c> keyed by <c>_propertyID</c>)
    /// instead of by array index, sidestepping index-shuffle + address
    /// drift. <see cref="SnapshotElementClassError"/> is set instead when
    /// the element pointer didn't resolve to a managed object.</summary>
    [JsonPropertyName("fields")]
    public List<SnapshotFieldEntry>? Fields
    {
        get => _extras?.Fields;
        set { if (value is not null) (_extras ??= new()).Fields = value; else if (_extras is not null) _extras.Fields = null; }
    }

    /// <summary>Populated (in place of <see cref="Fields"/>)
    /// when Layer B capture was requested for this element but the element
    /// pointer didn't resolve to a valid managed object
    /// (<c>object_get_class</c> failed / null slot / garbage). Lets the UI
    /// distinguish "no inner capture attempted" (null) from "attempted but
    /// the slot wasn't a live object" (this set).</summary>
    [JsonPropertyName("element_class_error")]
    public string? SnapshotElementClassError
    {
        get => _extras?.ElementClassError;
        set { if (value is not null) (_extras ??= new()).ElementClassError = value; else if (_extras is not null) _extras.ElementClassError = null; }
    }

    /// <summary>Raw hex bytes for inline custom value-type struct array
    /// elements whose stride was resolved via <c>class_value_size</c> (stored
    /// in lazy <see cref="ElementExtras"/> so primitive/ref elements pay zero
    /// memory overhead).</summary>
    [JsonPropertyName("hex")]
    public string? Hex
    {
        get => _extras?.Hex;
        set { if (value is not null) (_extras ??= new()).Hex = value; else if (_extras is not null) _extras.Hex = null; }
    }
}

/// <summary>Lazily-allocated overflow storage for the rarely-set
/// <see cref="SnapshotArrayElement"/> members. See <see cref="FieldExtras"/>.</summary>
internal sealed class ElementExtras
{
    public string?                   Error;
    public string?                   Address;
    public List<SnapshotFieldEntry>? Fields;
    public string?                   ElementClassError;
    public string?                   Hex;
}

public sealed class SnapshotArrayElements
{
    // ulong: C++ writes std::uintptr_t. Legitimate arrays are capped
    // at 16M by the DLL implausible-length check before reaching here,
    // so values comfortably fit in any integer. ulong (not long) is
    // defensive against future garbage paths and matches the C++ type.
    [JsonPropertyName("length")]       public ulong                         Length       { get; set; }
    [JsonPropertyName("count")]        public int                           Count        { get; set; }
    [JsonPropertyName("element_type")] public string?                       ElementType  { get; set; }
    [JsonPropertyName("element_size")] public ulong                         ElementSize  { get; set; }
    [JsonPropertyName("is_pointer")]   public bool                          IsPointer    { get; set; }
    [JsonPropertyName("elements")]     public List<SnapshotArrayElement>    Elements     { get; set; } = new();
}

public sealed class SnapshotInstanceEntry
{
    [JsonPropertyName("address")] public string                     Address { get; set; } = string.Empty;
    [JsonPropertyName("fields")]  public List<SnapshotFieldEntry>   Fields  { get; set; } = new();

    /// <summary>Deduped wire — value-only field objects aligned to the
    /// owning class's <see cref="SnapshotClassEntry.Schema"/>. Each entry carries
    /// only the value keys (address/value/ptr/string/arrayElements/…); the schema
    /// keys (name/type/offset/from) are filled from the class schema by
    /// <see cref="SnapshotChunkResult.NormalizeDeduped"/>, which then moves these
    /// into <see cref="Fields"/> and clears this. Null for old snapshots.</summary>
    [JsonPropertyName("v")]       public List<SnapshotFieldEntry>?  V       { get; set; }
}

public sealed class SnapshotClassParent
{
    [JsonPropertyName("namespace")] public string Namespace { get; set; } = string.Empty;
    [JsonPropertyName("name")]      public string Name      { get; set; } = string.Empty;
}

public sealed class SnapshotClassEntry
{
    [JsonPropertyName("assembly")]  public string                       Assembly  { get; set; } = string.Empty;
    [JsonPropertyName("namespace")] public string                       Namespace { get; set; } = string.Empty;
    [JsonPropertyName("name")]      public string                       Name      { get; set; } = string.Empty;
    [JsonPropertyName("parent")]    public SnapshotClassParent?         Parent    { get; set; }
    [JsonPropertyName("statics")]   public List<SnapshotFieldEntry>?    Statics   { get; set; }
    [JsonPropertyName("instances")] public List<SnapshotInstanceEntry>? Instances { get; set; }
    [JsonPropertyName("error")]     public string?                      Error     { get; set; }
    /// <summary>Non-null when the DLL skipped/truncated this class under
    /// budget pressure ("memory_budget" or "instance_budget"). <see cref="Instances"/> then
    /// holds what was decoded before the cut, or is null.</summary>
    [JsonPropertyName("truncated")] public string?                      Truncated { get; set; }

    /// <summary>Deduped wire — field metadata emitted once per class.
    /// When non-null, each instance's <see cref="SnapshotInstanceEntry.V"/> is
    /// re-expanded against this into <see cref="SnapshotInstanceEntry.Fields"/>
    /// by <see cref="SnapshotChunkResult.NormalizeDeduped"/>. Null = old format
    /// (instances already carry inline fields).</summary>
    [JsonPropertyName("schema")]    public List<SnapshotFieldSchema>?   Schema    { get; set; }
}

public sealed class SnapshotChunkResult
{
    [JsonPropertyName("ok")]         public bool                       Ok         { get; set; }
    [JsonPropertyName("snapshotId")] public string                     SnapshotId { get; set; } = string.Empty;
    [JsonPropertyName("cursor")]     public int                        Cursor     { get; set; }
    [JsonPropertyName("nextCursor")] public int                        NextCursor { get; set; }
    [JsonPropertyName("done")]       public bool                       Done       { get; set; }
    [JsonPropertyName("classes")]    public List<SnapshotClassEntry>   Classes    { get; set; } = new();
    [JsonPropertyName("error")]      public string?                    Error      { get; set; }

    // IL2CPP game-side streaming decode. With decode deferred from
    // snapshotBegin into the chunks, the final decode stats + truncation + post-
    // stream game memory aren't known until the LAST chunk, so the DLL attaches
    // them to the done=true chunk response. These stay null/false on every
    // non-final chunk and for a non-streaming (Mono / legacy) DLL — the UI then
    // falls back to the snapshotBegin values, so older backends are unaffected.
    [JsonPropertyName("decodeStats")]       public SnapshotDecodeStats? DecodeStats       { get; set; }
    [JsonPropertyName("truncatedByMemory")] public bool                 TruncatedByMemory { get; set; }
    [JsonPropertyName("truncatedByCount")]  public bool                 TruncatedByCount  { get; set; }
    [JsonPropertyName("gameWorkingSet")]    public ulong?               GameWorkingSet    { get; set; }
    [JsonPropertyName("gamePrivateUsage")]  public ulong?               GamePrivateUsage  { get; set; }
    [JsonPropertyName("gamePointerSize")]   public int?                 GamePointerSize   { get; set; }

    /// <summary>Wall-clock ms spent in
    /// <see cref="NormalizeDeduped"/> re-expanding this chunk, set C#-side by the
    /// adapter (NOT a wire field). Lets the capture summary split the SnapshotChunk
    /// round-trip into server-decode+pipe ("rest") vs the C# re-expansion.</summary>
    [JsonIgnore] public long ExpandMs { get; set; }

    /// <summary>The pipe round-trip split for this chunk, copied
    /// from the <see cref="PipeClient"/> by the adapter (NOT wire fields).
    /// <see cref="ReadMs"/> = ReadLineAsync wall (DLL handler + transfer);
    /// <see cref="ParseMs"/> = JSON deserialize; <see cref="ResponseChars"/> = raw
    /// response length.</summary>
    [JsonIgnore] public long ReadMs        { get; set; }
    [JsonIgnore] public long ParseMs       { get; set; }
    [JsonIgnore] public int  ResponseChars { get; set; }

    /// <summary>Re-expand the deduped wire into the existing
    /// <see cref="SnapshotFieldEntry"/> model so every downstream consumer +
    /// SQLite stays unchanged. For each class with a non-null
    /// <see cref="SnapshotClassEntry.Schema"/>, fill each instance's value-only
    /// <see cref="SnapshotInstanceEntry.V"/> entries with the schema metadata,
    /// move them into <see cref="SnapshotInstanceEntry.Fields"/>, then drop the
    /// transient schema/V so they don't double-retain. Idempotent + a no-op for
    /// old (non-deduped) chunks. Call once immediately after deserialization.</summary>
    public void NormalizeDeduped()
    {
        foreach (var c in Classes)
        {
            var schema = c.Schema;
            if (schema is null) continue;       // old format — instances already inline
            if (c.Instances is { } insts)
            {
                foreach (var inst in insts)
                {
                    if (inst.V is not { } values) continue;
                    int n = values.Count < schema.Count ? values.Count : schema.Count;
                    var fields = new List<SnapshotFieldEntry>(n);
                    for (int i = 0; i < n; i++)
                    {
                        var s = schema[i];
                        var f = values[i];   // value-only; fill the schema keys
                        f.Name        = s.Name;
                        f.Type        = s.Type;
                        f.Offset      = s.Offset;
                        f.From        = s.From;
                        f.IsEnum      = s.IsEnum;
                        f.IsValueType = s.IsValueType;
                        fields.Add(f);
                    }
                    inst.Fields = fields;
                    inst.V = null;
                }
            }
            c.Schema = null;
        }
    }
}

public sealed class SnapshotEndResult
{
    [JsonPropertyName("ok")]         public bool   Ok         { get; set; }
    [JsonPropertyName("snapshotId")] public string SnapshotId { get; set; } = string.Empty;
    [JsonPropertyName("dropped")]    public bool   Dropped    { get; set; }
    [JsonPropertyName("error")]      public string? Error     { get; set; }
}
