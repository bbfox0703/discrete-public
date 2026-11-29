// TemplateExportHelpers.cs — shared metadata classification and layout math
// for template-mode CE XML (CeXmlExporter) and CE Structure Dissect (CsxExporter).
//
// Keeps enum underlying-type resolution, inline ValueType boxed-header offset
// normalization, sequential struct stride alignment, and contiguous vs non-array
// collection classification identical across both exporters.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityDumpUI.Core.Services;

namespace UnityDumpUI.Core.Services.Export;

internal static class TemplateExportHelpers
{
    /// <summary>True when a resolved class is a managed VALUE type — its base is
    /// <c>System.ValueType</c> (struct) or <c>System.Enum</c> (enum).</summary>
    public static bool IsValueTypeClass(GetClassInfoResult info)
        => info.Parent is { Namespace: "System", Name: "ValueType" or "Enum" };

    /// <summary>True when a resolved class is an enum (base <c>System.Enum</c>).</summary>
    public static bool IsEnumClass(GetClassInfoResult info)
        => info.Parent is { Namespace: "System", Name: "Enum" };

    /// <summary>Resolve an enum's underlying integer type from its <c>value__</c>
    /// instance field (or first non-static primitive field). Falls back to
    /// <c>System.Int32</c> when metadata omits it.</summary>
    public static string ResolveEnumUnderlyingType(GetClassInfoResult enumClass)
    {
        if (enumClass.Fields is { Count: > 0 } fields)
        {
            FieldEntry? firstNonStatic = null;
            foreach (FieldEntry f in fields)
            {
                if (f.Static) continue;
                firstNonStatic ??= f;
                if (string.Equals(f.Name, "value__", StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(f.Type)
                    && !UnityTypeMap.Resolve(f.Type).IsPointer)
                {
                    return f.Type!;
                }
            }
            if (firstNonStatic is not null
                && !string.IsNullOrEmpty(firstNonStatic.Type)
                && !UnityTypeMap.Resolve(firstNonStatic.Type).IsPointer)
            {
                return firstNonStatic.Type!;
            }
        }
        return "System.Int32";
    }

    /// <summary>True for pointer-sized native integers (<c>System.IntPtr</c> /
    /// <c>System.UIntPtr</c>) whose width tracks <see cref="ExportOptions.PointerSize"/>.</summary>
    public static bool IsNativeIntType(string? type)
        => type is "System.IntPtr" or "System.UIntPtr";

    /// <summary>Normalize pointer size to 4 (x86) or 8 (x64).</summary>
    public static int NormalizePointerSize(int pointerSize)
        => pointerSize == 4 ? 4 : 8;

    /// <summary>CE VariableType for a pointer-sized slot ("4 Bytes" on x86, "8 Bytes" on x64).</summary>
    public static string PointerVartype(int ptr)
        => ptr == 4 ? "4 Bytes" : "8 Bytes";

    /// <summary>True for generic collection / container types that do NOT share
    /// a contiguous SZARRAY / <c>List._items</c> layout (<c>HashSet</c>,
    /// <c>Dictionary</c>, <c>IList</c>, <c>IEnumerable</c>, <c>IReadOnlyList</c>,
    /// <c>Queue</c>, <c>Stack</c>, etc.). Exporters must not fabricate flat array
    /// slots or treat the container pointer as pointing directly to an element.</summary>
    public static bool IsNonArrayCollectionType(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return false;
        if (InstanceFieldClassifier.TryParseCollectionType(type, out _, out _))
            return false;
        if (UnityTypeMap.IsCollectionType(type))
            return true;

        int lt = type.IndexOf('<');
        string outer = UnityTypeMap.StripArity(lt > 0 ? type.Substring(0, lt) : type);
        return outer is "System.Collections.Generic.Dictionary"
                     or "System.Collections.Generic.IDictionary"
                     or "System.Collections.Generic.IReadOnlyDictionary"
                     or "System.Collections.Generic.Queue"
                     or "System.Collections.Generic.Stack"
                     or "System.Collections.Generic.LinkedList"
                     or "System.Collections.Generic.SortedSet"
                     or "System.Collections.Generic.SortedDictionary"
                     or "System.Collections.Generic.SortedList"
                     or "System.Collections.Generic.HashSet"
                     or "System.Collections.Generic.IList"
                     or "System.Collections.Generic.IEnumerable"
                     or "System.Collections.Generic.IReadOnlyList"
                     or "System.Collections.Generic.ICollection"
                     or "System.Collections.Generic.IReadOnlyCollection";
    }

    /// <summary>True for engine / BCL namespaces whose reference classes should
    /// not be fanned out during template drilldown.</summary>
    public static bool IsFrameworkOrEngineNamespace(string? type)
    {
        if (string.IsNullOrEmpty(type)) return false;
        if (type.EndsWith("*", StringComparison.Ordinal)) return true;
        return type.StartsWith("UnityEngine.", StringComparison.Ordinal)
            || type.StartsWith("Unity.", StringComparison.Ordinal)
            || type.StartsWith("System.", StringComparison.Ordinal)
            || type.StartsWith("TMPro.", StringComparison.Ordinal)
            || type.StartsWith("Mono.", StringComparison.Ordinal)
            || type.StartsWith("Microsoft.", StringComparison.Ordinal);
    }

    /// <summary>Mono and IL2CPP <c>getClassInfo</c> report ValueType instance field
    /// offsets header-inclusive (boxed convention: starting at <c>2 * ptr</c>, i.e.
    /// <c>0x10</c> on x64 / <c>0x08</c> on x86). When the struct is stored inline
    /// (inside a parent class or a <c>T[]</c> array), there is no object header.
    /// Subtract <c>2 * ptr</c> when all non-static field offsets sit at or above
    /// <c>2 * ptr</c>; return 0 if offsets are already 0-based.</summary>
    public static int ComputeValueTypeHeaderAdjust(GetClassInfoResult info, int ptr)
    {
        if (info.Fields is not { Count: > 0 } fields) return 0;
        int minOff = int.MaxValue;
        foreach (FieldEntry f in fields)
        {
            if (f.Static || f.Offset < 0) continue;
            if (f.Offset < minOff) minOff = f.Offset;
        }
        int objHeader = 2 * ptr;
        return (minOff != int.MaxValue && minOff >= objHeader) ? objHeader : 0;
    }

    // ---------- Type classification --------------------------------------

    /// <summary>Framework value structs worth expanding: small math / geometry /
    /// color data. Every other framework value struct is engine bookkeeping and
    /// stays one opaque leaf.</summary>
    private static readonly HashSet<string> s_expandableFrameworkValueStructs = new(StringComparer.Ordinal)
    {
        "UnityEngine.Vector2", "UnityEngine.Vector3", "UnityEngine.Vector4",
        "UnityEngine.Vector2Int", "UnityEngine.Vector3Int",
        "UnityEngine.Quaternion", "UnityEngine.Color", "UnityEngine.Color32",
        "UnityEngine.Rect", "UnityEngine.RectInt", "UnityEngine.Bounds", "UnityEngine.BoundsInt",
        "UnityEngine.Matrix4x4", "UnityEngine.Ray", "UnityEngine.Ray2D", "UnityEngine.Plane",
        "Unity.Mathematics.float2", "Unity.Mathematics.float3", "Unity.Mathematics.float4",
        "Unity.Mathematics.int2", "Unity.Mathematics.int3", "Unity.Mathematics.int4",
        "Unity.Mathematics.quaternion",
        "Unity.Mathematics.float2x2", "Unity.Mathematics.float3x3", "Unity.Mathematics.float4x4",
    };

    /// <summary>True for a framework value struct that must not be expanded.
    /// Game value structs (no framework prefix) always expand.</summary>
    public static bool IsOpaqueFrameworkValueStruct(string? type)
        => IsFrameworkOrEngineNamespace(type) && !s_expandableFrameworkValueStructs.Contains(type!);

    /// <summary>What a field / element type that <see cref="UnityTypeMap"/> maps to
    /// "pointer" really is.</summary>
    public enum TypeCategory
    {
        /// <summary>The class could not be resolved: it may be a value or a reference.</summary>
        Unresolved,
        Enum,
        /// <summary>A BCL value type of fixed layout (<c>DateTime</c>, <c>Nullable&lt;T&gt;</c>, …).</summary>
        KnownValue,
        ValueStruct,
        Reference,
    }

    /// <param name="Category">See <see cref="TypeCategory"/>.</param>
    /// <param name="Info">The resolved class; null for Unresolved and KnownValue.</param>
    /// <param name="CycleKey">Identity of the resolved class for recursion guards.</param>
    /// <param name="ScalarType">CLR primitive an Enum / KnownValue reads as; null when
    /// the value is an opaque blob.</param>
    /// <param name="Size">Inline byte size of an Enum / KnownValue.</param>
    /// <param name="Align">Inline alignment of an Enum / KnownValue.</param>
    /// <param name="LayoutKnown">False when <paramref name="Info"/> is an open generic
    /// definition standing in for an instantiation: good enough to tell a value from
    /// a reference, but its field offsets say nothing about the instantiation.</param>
    /// <param name="SafeSize">Bytes the value certainly occupies; below
    /// <paramref name="Size"/> when that is part guess.</param>
    public readonly record struct TypeClass(
        TypeCategory Category, GetClassInfoResult? Info, string? CycleKey,
        string? ScalarType, int Size, int Align, bool LayoutKnown, int SafeSize = 0);

    /// <summary>Inline layout of a value. <see cref="Size"/> / <see cref="Align"/> count a member
    /// whose class could not be resolved as a pointer, which is what it most often is, so they serve
    /// as a stride. <see cref="SafeSize"/> / <see cref="SafeAlign"/> count it as one byte: a record
    /// that writes SafeSize bytes cannot reach past the value.</summary>
    public readonly record struct InlineLayout(int Size, int Align, int SafeSize, int SafeAlign)
    {
        public InlineLayout(int size, int align) : this(size, align, size, align) { }
    }

    /// <summary>Resolves a class by (namespace, name); null when it does not exist.</summary>
    public delegate Task<GetClassInfoResult?> ClassResolver(string ns, string name, CancellationToken ct);

    /// <summary>A <see cref="ClassResolver"/> over <paramref name="lookup"/> for types
    /// referenced from <paramref name="assemblyName"/>; null when there is no lookup.</summary>
    public static ClassResolver? ResolverFor(IClassInfoLookup? lookup, string? assemblyName)
        => lookup is null
            ? null
            : (ns, name, ct) => TryLookupClassAsync(lookup, assemblyName, ns, name, ct);

    /// <summary>Classify a type by looking its class up, whatever its namespace and
    /// whether or not it is already being expanded: an enum or struct that is read as
    /// a pointer makes Cheat Engine dereference an integer. Whether to RECURSE into
    /// the result is the caller's decision. Collections are references to the caller
    /// already and are not expected here.</summary>
    public static async Task<TypeClass> ClassifyAsync(
        string? type, string? assemblyName, int ptr, ClassResolver? resolve, CancellationToken ct)
    {
        var unresolved = new TypeClass(TypeCategory.Unresolved, null, null, null, 0, 0, false);
        if (string.IsNullOrWhiteSpace(type) || type.EndsWith("*", StringComparison.Ordinal))
            return unresolved;

        if (IsKnownFrameworkReference(type))
            return new TypeClass(TypeCategory.Reference, null, null, null, 0, 0, false);

        if (await TryKnownValueAsync(type, assemblyName, ptr, resolve, ct).ConfigureAwait(false)
            is { } known)
            return known;

        if (resolve is null || !TrySplitClassName(type, out string ns, out string name, out int arity))
            return unresolved;

        bool layoutKnown = true;
        GetClassInfoResult? info = await resolve(ns, name, ct).ConfigureAwait(false);
        if (info is null && arity > 0)
        {
            layoutKnown = false;
            info = await resolve(ns, name + "`" + arity.ToString(CultureInfo.InvariantCulture), ct)
                .ConfigureAwait(false);
        }
        if (info is null) return unresolved;

        string key = $"{assemblyName ?? "?"}!{ns}.{name}";
        if (IsEnumClass(info))
        {
            string underlying = ResolveEnumUnderlyingType(info);
            int size = UnityTypeMap.Resolve(underlying).SizeBytes;
            return new TypeClass(TypeCategory.Enum, info, key, underlying, size, size, layoutKnown, size);
        }
        return IsValueTypeClass(info)
            ? new TypeClass(TypeCategory.ValueStruct, info, key, null, 0, 0, layoutKnown)
            : new TypeClass(TypeCategory.Reference, info, key, null, 0, 0, layoutKnown);
    }

    // Looking up a class that has no instance field makes the Mono backend set its
    // vtable up from the pipe thread, which is not free of risk when done in bulk.
    // Delegates, interfaces and engine components are exactly that kind, are what
    // engine-typed fields mostly are, and are references without asking.
    private static readonly HashSet<string> s_frameworkReferences = new(StringComparer.Ordinal)
    {
        // System.Enum is a reference type, although its base is System.ValueType.
        "System.String", "System.Object", "System.Enum", "System.ValueType", "System.Array",
        "System.Type", "System.Exception", "System.Delegate", "System.MulticastDelegate",
        "System.Action", "System.Func", "System.Predicate", "System.Comparison",
        "System.EventHandler", "System.Random", "System.WeakReference", "System.Lazy",
        "System.Threading.Tasks.Task", "System.Threading.Thread", "System.Text.StringBuilder",
        "UnityEngine.Object", "UnityEngine.GameObject", "UnityEngine.Component",
        "UnityEngine.Behaviour", "UnityEngine.MonoBehaviour", "UnityEngine.ScriptableObject",
        "UnityEngine.Transform", "UnityEngine.RectTransform", "UnityEngine.Coroutine",
        "UnityEngine.AnimationCurve", "UnityEngine.AnimationClip", "UnityEngine.Animation",
        "UnityEngine.Animator", "UnityEngine.RuntimeAnimatorController",
        "UnityEngine.AudioClip", "UnityEngine.AudioSource", "UnityEngine.Camera", "UnityEngine.Light",
        "UnityEngine.Canvas", "UnityEngine.CanvasGroup", "UnityEngine.Material", "UnityEngine.Shader",
        "UnityEngine.Mesh", "UnityEngine.MeshFilter", "UnityEngine.MeshRenderer",
        "UnityEngine.SkinnedMeshRenderer", "UnityEngine.SpriteRenderer", "UnityEngine.LineRenderer",
        "UnityEngine.TrailRenderer", "UnityEngine.Renderer", "UnityEngine.ParticleSystem",
        "UnityEngine.Sprite", "UnityEngine.Texture", "UnityEngine.Texture2D", "UnityEngine.RenderTexture",
        "UnityEngine.TextAsset", "UnityEngine.Rigidbody", "UnityEngine.Rigidbody2D",
        "UnityEngine.Collider", "UnityEngine.Collider2D", "UnityEngine.CharacterController",
        "UnityEngine.Events.UnityEvent", "UnityEngine.Events.UnityAction",
        "UnityEngine.UI.Text", "UnityEngine.UI.Image", "UnityEngine.UI.RawImage",
        "UnityEngine.UI.Button", "UnityEngine.UI.Slider", "UnityEngine.UI.Toggle",
        "TMPro.TMP_Text", "TMPro.TextMeshPro", "TMPro.TextMeshProUGUI",
    };

    private static bool IsKnownFrameworkReference(string type)
    {
        int lt = type.IndexOf('<');
        string root = UnityTypeMap.StripArity(lt > 0 ? type.Substring(0, lt) : type);
        if (s_frameworkReferences.Contains(root)) return true;
        // BCL interfaces, by their naming rule (IDisposable; not Index, Int128, or an
        // acronym such as the enum IPStatus).
        if (!root.StartsWith("System.", StringComparison.Ordinal)) return false;
        string name = root.Substring(root.LastIndexOf('.') + 1);
        return name.Length > 2 && name[0] == 'I' && char.IsUpper(name[1]) && char.IsLower(name[2]);
    }

    /// <summary>BCL value types whose layout is fixed by the runtime's own code, so
    /// they need no lookup. <c>Nullable&lt;T&gt;</c> is T plus a flag; the flag's
    /// position differs between corlibs but the size does not.</summary>
    private static async Task<TypeClass?> TryKnownValueAsync(
        string type, string? assemblyName, int ptr, ClassResolver? resolve, CancellationToken ct)
    {
        static TypeClass Known(string? scalar, int size, int align)
            => new(TypeCategory.KnownValue, null, null, scalar, size, align, true, size);

        switch (type)
        {
        case "System.DateTime":       return Known("System.UInt64", 8, 8);
        case "System.TimeSpan":       return Known("System.Int64", 8, 8);
        case "System.DateTimeOffset": return Known(null, 16, 8);   // DateTime + Int16
        case "System.Decimal":        return Known(null, 16, 4);
        case "System.Guid":           return Known(null, 16, 4);
        }

        int lt = type.IndexOf('<');
        if (lt <= 0 || !type.EndsWith(">", StringComparison.Ordinal)
            || UnityTypeMap.StripArity(type.Substring(0, lt)) != "System.Nullable")
            return null;
        string inner = type.Substring(lt + 1, type.Length - lt - 2).Trim();
        InlineLayout il = await MeasureFieldAsync(
            inner, assemblyName, ptr, resolve, new HashSet<string>(StringComparer.Ordinal), ct).ConfigureAwait(false);
        return Known(null, il.Size + il.Align, il.Align) with { SafeSize = il.SafeSize + il.SafeAlign };
    }

    /// <summary>Split a type name for a class lookup, System.* included
    /// (<see cref="InstanceFieldClassifier.TryParseClassName"/> refuses those because
    /// it decides what to WALK). <paramref name="arity"/> is the number of generic
    /// arguments, 0 for a non-generic type.</summary>
    private static bool TrySplitClassName(string type, out string ns, out string name, out int arity)
    {
        ns = string.Empty;
        arity = 0;
        string outer = type;
        int lt = type.IndexOf('<');
        if (lt > 0 && type.EndsWith(">", StringComparison.Ordinal))
        {
            outer = type.Substring(0, lt);
            arity = 1;
            int depth = 0;
            for (int i = lt + 1; i < type.Length - 1; ++i)
            {
                char c = type[i];
                if (c is '<' or '[') ++depth;
                else if (c is '>' or ']') --depth;
                else if (c == ',' && depth == 0) ++arity;
            }
        }
        name = outer;
        if (outer.Length == 0 || outer.EndsWith("]", StringComparison.Ordinal)) return false;
        int dot = outer.LastIndexOf('.');
        if (dot >= 0)
        {
            ns   = outer.Substring(0, dot);
            name = outer.Substring(dot + 1);
        }
        return name.Length > 0;
    }

    /// <summary>CE VariableType for an opaque inline value of <paramref name="size"/>
    /// bytes: an integer keyword where one fits, else an Array of byte.</summary>
    public static string OpaqueVartype(int size) => size switch
    {
        1 => "Byte",
        2 => "2 Bytes",
        4 => "4 Bytes",
        8 => "8 Bytes",
        _ => "Array of byte",
    };

    /// <summary>Inline size and alignment of a <c>System.ValueType</c> struct (boxed
    /// header stripped, size padded to the largest member alignment, which is capped
    /// at <paramref name="ptr"/>): the stride of a contiguous <c>T[]</c> /
    /// <c>List&lt;T&gt;</c>. Size 0 when the class reports no instance field.</summary>
    public static Task<InlineLayout> ComputeInlineStructLayoutAsync(
        GetClassInfoResult info, string? assemblyName, int ptr,
        ClassResolver? resolve, CancellationToken ct)
        => ComputeLayoutAsync(info, assemblyName, ptr, resolve,
                              new HashSet<string>(StringComparer.Ordinal), ct);

    // `measuring` holds the structs on the current nesting path only. It is never
    // the caller's expansion set: a struct re-entered through a reference is being
    // expanded further up, but its inline size is still needed here.
    private static async Task<InlineLayout> ComputeLayoutAsync(
        GetClassInfoResult info, string? assemblyName, int ptr,
        ClassResolver? resolve, HashSet<string> measuring, CancellationToken ct)
    {
        if (info.Fields is not { Count: > 0 } fields) return new InlineLayout(0, 1);
        int headerAdj = ComputeValueTypeHeaderAdjust(info, ptr);
        int maxEnd = 0, safeEnd = 0;
        int maxAlign = 1, safeAlign = 1;

        foreach (FieldEntry f in fields)
        {
            if (f.Static || f.Offset < 0) continue;
            int relOff = Math.Max(0, f.Offset - headerAdj);
            InlineLayout fl = await MeasureFieldAsync(
                f.Type, assemblyName, ptr, resolve, measuring, ct).ConfigureAwait(false);
            maxAlign  = Math.Max(maxAlign,  fl.Align);
            safeAlign = Math.Max(safeAlign, fl.SafeAlign);
            maxEnd    = Math.Max(maxEnd,  relOff + fl.Size);
            safeEnd   = Math.Max(safeEnd, relOff + fl.SafeSize);
        }

        return maxEnd <= 0
            ? new InlineLayout(0, 1)
            : new InlineLayout(AlignUp(maxEnd, maxAlign), maxAlign, AlignUp(safeEnd, safeAlign), safeAlign);
    }

    private static int AlignUp(int value, int align) => (value + align - 1) / align * align;

    private static async Task<InlineLayout> MeasureFieldAsync(
        string? fieldType, string? assemblyName, int ptr,
        ClassResolver? resolve, HashSet<string> measuring, CancellationToken ct)
    {
        ManagedTypeShape shape = UnityTypeMap.Resolve(fieldType, ptr);
        if (!shape.IsPointer)
        {
            if (IsNativeIntType(fieldType))
                return new InlineLayout(ptr, ptr);
            int sz = shape.SizeBytes;
            // The runtimes take the alignment of their own compiler, which for Windows
            // aligns 8-byte scalars to 8 in a 32-bit build too.
            int al = sz switch
            {
                <= 1 => 1,
                2    => 2,
                4    => 4,
                8    => UnityTypeMap.TryGetKnownMathComponents(fieldType) is null ? 8 : 4,
                _    => 4, // the math structs are float-aligned
            };
            return new InlineLayout(sz, al);
        }

        if (string.IsNullOrEmpty(fieldType)
            || fieldType.EndsWith("*", StringComparison.Ordinal)
            || InstanceFieldClassifier.TryParseCollectionType(fieldType, out _, out _)
            || IsNonArrayCollectionType(fieldType))
            return new InlineLayout(ptr, ptr);

        TypeClass tc = await ClassifyAsync(fieldType, assemblyName, ptr, resolve, ct).ConfigureAwait(false);
        switch (tc.Category)
        {
        case TypeCategory.Enum:
        case TypeCategory.KnownValue:
            return new InlineLayout(tc.Size, tc.Align, tc.SafeSize, tc.SafeSize < tc.Size ? 1 : tc.Align);
        case TypeCategory.Reference:
            return new InlineLayout(ptr, ptr);
        case TypeCategory.ValueStruct when tc.LayoutKnown && measuring.Add(tc.CycleKey!):
            try
            {
                InlineLayout sl = await ComputeLayoutAsync(
                    tc.Info!, assemblyName, ptr, resolve, measuring, ct).ConfigureAwait(false);
                // An empty struct still takes one byte.
                return sl with { Size = Math.Max(sl.Size, 1), SafeSize = Math.Max(sl.SafeSize, 1) };
            }
            finally { measuring.Remove(tc.CycleKey!); }
        default:
            return new InlineLayout(ptr, ptr, 1, 1);
        }
    }

    /// <summary>Bytes from <paramref name="offset"/> to the next instance field of
    /// <paramref name="fields"/>: no field at that offset can be wider. <c>int.MaxValue</c> for
    /// the last one.</summary>
    public static int RoomAt(IReadOnlyList<FieldEntry> fields, int offset)
    {
        int next = int.MaxValue;
        foreach (FieldEntry f in fields)
            if (!f.Static && f.Offset > offset && f.Offset < next) next = f.Offset;
        return next == int.MaxValue ? int.MaxValue : next - offset;
    }

    /// <summary>True for a failure that concerns one lookup only, so the export may go
    /// on without it. A cancellation or a lost pipe is not: every later lookup would
    /// fail too, and the truncated result would look complete.</summary>
    public static bool IsTolerable(Exception ex)
        => ex is not (OperationCanceledException or PipeDisconnectedException);

    /// <summary>Safe <see cref="IClassInfoLookup.GetClassInfoAsync"/> wrapper that
    /// tolerates failures of this one lookup and error payloads.</summary>
    public static async Task<GetClassInfoResult?> TryLookupClassAsync(
        IClassInfoLookup lookup,
        string? assemblyName,
        string ns,
        string name,
        CancellationToken ct)
    {
        GetClassInfoResult? result;
        try
        {
            result = await lookup.GetClassInfoAsync(
                assemblyName ?? string.Empty, ns, name, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTolerable(ex))
        {
            return null;
        }
        return (result is not null && string.IsNullOrEmpty(result.Error)) ? result : null;
    }

    /// <summary>Wrap <paramref name="lookup"/> so one render asks for each class once:
    /// the same field types recur in every array slot.</summary>
    public static IClassInfoLookup? Memoize(IClassInfoLookup? lookup)
        => lookup is null or MemoizingLookup ? lookup : new MemoizingLookup(lookup);

    /// <summary>The live-source twin of <see cref="Memoize(IClassInfoLookup?)"/>: class
    /// layouts are cached, reads of live memory are not.</summary>
    public static ILiveExportSource Memoize(ILiveExportSource live)
        => live is MemoizingLive ? live : new MemoizingLive(live);

    private sealed class MemoizingLive : MemoizingLookup, ILiveExportSource
    {
        private readonly ILiveExportSource _live;

        public MemoizingLive(ILiveExportSource live) : base(live) => _live = live;

        public Task<ReadMemoryResult> ReadMemoryAsync(string address, int size, CancellationToken ct = default)
            => _live.ReadMemoryAsync(address, size, ct);

        public Task<WalkArrayResult> WalkArrayAsync(
            string address, string? elementType, int? limit, int? elementSize,
            string? elementAssembly, string? elementNamespace, string? elementName,
            CancellationToken ct = default)
            => _live.WalkArrayAsync(address, elementType, limit, elementSize,
                                    elementAssembly, elementNamespace, elementName, ct);

        public Task<WalkInstanceResult> WalkInstanceAsync(
            string address, string assembly, string? @namespace, string name, CancellationToken ct = default)
            => _live.WalkInstanceAsync(address, assembly, @namespace, name, ct);

        public Task<WalkInstanceResult> WalkInstanceFromHeaderAsync(string address, CancellationToken ct = default)
            => _live.WalkInstanceFromHeaderAsync(address, ct);
    }

    private class MemoizingLookup : IClassInfoLookup
    {
        private readonly IClassInfoLookup _inner;
        private readonly Dictionary<(string, string, string), GetClassInfoResult?> _seen = new();

        public MemoizingLookup(IClassInfoLookup inner) => _inner = inner;

        public async Task<GetClassInfoResult?> GetClassInfoAsync(
            string assembly, string @namespace, string name, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var key = (assembly, @namespace, name);
            if (_seen.TryGetValue(key, out GetClassInfoResult? cached)) return cached;
            GetClassInfoResult? info = await _inner
                .GetClassInfoAsync(assembly, @namespace, name, ct).ConfigureAwait(false);
            _seen[key] = info;
            return info;
        }
    }

    /// <summary>
    /// XML 1.0-safe escaping shared by the XML exporters. Escapes XML syntax
    /// characters and replaces characters forbidden by XML 1.0 (control characters
    /// &lt; 0x20 except TAB/LF/CR, unpaired UTF-16 surrogates, and the
    /// non-characters 0xFFFE/0xFFFF) with printable <c>\uXXXX</c> sequences, so CE's
    /// XML parser never rejects a table over an obfuscated name or a live string.
    /// </summary>
    public static string XmlEscape(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; ++i)
        {
            char c = s[i];
            switch (c)
            {
            case '<':  sb.Append("&lt;");   break;
            case '>':  sb.Append("&gt;");   break;
            case '&':  sb.Append("&amp;");  break;
            case '"':  sb.Append("&quot;"); break;
            case '\'': sb.Append("&apos;"); break;
            default:   AppendXmlChar(sb, s, ref i); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Text safe inside an XML comment, where entities are not expanded: the same
    /// forbidden characters as <see cref="XmlEscape"/> become <c>\uXXXX</c>, and so
    /// does every hyphen that follows another one (<c>--</c> is not allowed in a
    /// comment) or ends the text (it could meet the closing <c>--&gt;</c>).
    /// </summary>
    public static string XmlCommentText(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; ++i)
        {
            if (s[i] == '-' && ((i > 0 && s[i - 1] == '-') || i == s.Length - 1))
                AppendEscapedUnit(sb, s[i]);
            else
                AppendXmlChar(sb, s, ref i);
        }
        return sb.ToString();
    }

    // Append s[i] (with its low surrogate when it starts a pair, advancing i) or,
    // when XML 1.0 forbids it, its \uXXXX form.
    private static void AppendXmlChar(StringBuilder sb, string s, ref int i)
    {
        char c = s[i];
        if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            sb.Append(c).Append(s[++i]);
        else if (char.IsSurrogate(c) || c == 0xFFFE || c == 0xFFFF
                 || (c < 0x20 && c is not ('\t' or '\n' or '\r')))
            AppendEscapedUnit(sb, c);
        else
            sb.Append(c);
    }

    private static void AppendEscapedUnit(StringBuilder sb, char c)
        => sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
}
