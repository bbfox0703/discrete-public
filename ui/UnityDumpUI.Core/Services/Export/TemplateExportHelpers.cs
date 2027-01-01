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

        return IsBclCollection(type);
    }

    // Reference types without exception: IsPointerWideTypeName takes them for pointers unseen.
    private static readonly HashSet<string> s_bclCollections = new(StringComparer.Ordinal)
    {
        "System.Collections.Generic.Dictionary",
        "System.Collections.Generic.IDictionary",
        "System.Collections.Generic.IReadOnlyDictionary",
        "System.Collections.Generic.Queue",
        "System.Collections.Generic.Stack",
        "System.Collections.Generic.LinkedList",
        "System.Collections.Generic.SortedSet",
        "System.Collections.Generic.SortedDictionary",
        "System.Collections.Generic.SortedList",
        "System.Collections.Generic.HashSet",
        "System.Collections.Generic.IList",
        "System.Collections.Generic.IEnumerable",
        "System.Collections.Generic.IReadOnlyList",
        "System.Collections.Generic.ICollection",
        "System.Collections.Generic.IReadOnlyCollection",
    };

    private static bool IsBclCollection(string type)
    {
        int lt = type.IndexOf('<');
        return s_bclCollections.Contains(UnityTypeMap.StripArity(lt > 0 ? type.Substring(0, lt) : type));
    }

    /// <summary>Whether the name of <paramref name="type"/> alone says that a slot of it is one
    /// pointer wide: a native pointer, an array, or a BCL or engine class known to be a reference.
    /// False says nothing: any other class may be a struct.</summary>
    public static bool IsPointerWideTypeName(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return false;
        if (type.EndsWith('*') || IsArrayTypeName(type)) return true;
        // A name that goes on behind the type arguments is a nested class, and those of the
        // collections are mostly structs (Dictionary<K,V>.Entry).
        int lt = type.IndexOf('<');
        if (lt > 0 && ClosingBracket(type, lt) != type.Length - 1) return false;
        // Not UnityTypeMap.IsCollectionType: it goes by the end of the name, which a struct can have.
        return InstanceFieldClassifier.TryParseCollectionType(type, out _, out _)
            || IsBclCollection(type)
            || IsKnownFrameworkReference(type);
    }

    /// <summary>Whether every slot of an array of <paramref name="type"/>, classified as
    /// <paramref name="tc"/>, is certainly one pointer wide. A class that could not be resolved
    /// may be a struct, and then nothing says where its slots are.</summary>
    public static bool HasPointerSlots(TypeClass tc, string type)
        => tc.Category == TypeCategory.Reference || IsPointerWideTypeName(type);

    // "T[]", and "T[,]" of any rank.
    private static bool IsArrayTypeName(string type)
    {
        if (!type.EndsWith(']')) return false;
        int i = type.Length - 2;
        while (i >= 0 && type[i] == ',') --i;
        return i > 0 && type[i] == '[';
    }

    // Index of the '>' that closes the '<' at `open`; -1 when none does.
    private static int ClosingBracket(string type, int open)
    {
        int depth = 0;
        for (int i = open; i < type.Length; ++i)
        {
            if (type[i] == '<') ++depth;
            else if (type[i] == '>' && --depth == 0) return i;
        }
        return -1;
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
    /// <param name="Size">Inline byte size of an Enum / KnownValue, and of a ValueStruct
    /// whose size the runtime reported; 0 when it has to be computed.</param>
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
    /// as a stride. <see cref="SafeSize"/> is what the value certainly occupies: it counts such a
    /// member as one byte, and no trailing padding unless the runtime reported the size, since a
    /// Pack nobody sends would leave it out. A record of SafeSize bytes cannot reach past the
    /// value. <see cref="SafeAlign"/> is the alignment of the resolved members.</summary>
    public readonly record struct InlineLayout(int Size, int Align, int SafeSize, int SafeAlign)
    {
        public InlineLayout(int size, int align) : this(size, align, size, align) { }
    }

    /// <summary><see cref="ClassifyAsync"/> for a field, with what the runtime said about its
    /// type: that decides where the class could not be resolved, or is not the field's own.</summary>
    public static async Task<TypeClass> ClassifyFieldAsync(
        FieldEntry f, string? assemblyName, int ptr, ClassResolver? resolve, CancellationToken ct)
        => WithShape(await ClassifyAsync(f.Type, assemblyName, ptr, resolve, ct).ConfigureAwait(false),
                     f.IsEnum, f.IsValueType, f.UnderlyingType, f.ValueSize ?? 0);

    /// <summary>Apply a field's reported shape to <paramref name="tc"/>. A shape that is absent
    /// says nothing.</summary>
    public static TypeClass WithShape(
        TypeClass tc, bool isEnum, bool isValueType, string? underlyingType, int valueSize)
    {
        if (isEnum)
        {
            string? scalar = IsIntegerType(underlyingType) ? underlyingType
                : tc.Category == TypeCategory.Enum ? tc.ScalarType : null;
            int size = scalar is null ? valueSize : UnityTypeMap.Resolve(scalar).SizeBytes;
            bool own = tc.Category == TypeCategory.Enum;
            return size > 0
                ? new TypeClass(TypeCategory.Enum, own ? tc.Info : null, own ? tc.CycleKey : null,
                                scalar, size, size, true, size)
                : new TypeClass(TypeCategory.ValueStruct, null, null, null, 0, 0, false);
        }
        if (!isValueType) return tc;
        if (tc.Category is TypeCategory.Unresolved or TypeCategory.Reference)
            return new TypeClass(TypeCategory.ValueStruct, null, null, null, valueSize, 0, false, valueSize);
        bool sized = valueSize > 0 && (tc.Category == TypeCategory.ValueStruct
                                       || (tc.Category == TypeCategory.KnownValue && tc.ScalarType is null));
        return sized ? tc with { Size = valueSize, SafeSize = valueSize } : tc;
    }

    /// <summary>True for a type an enum may have as its underlying one.</summary>
    public static bool IsIntegerType(string? type)
        => type is "System.Boolean" or "System.Char" or "System.SByte" or "System.Byte"
                or "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32"
                or "System.Int64" or "System.UInt64" or "System.IntPtr" or "System.UIntPtr";

    /// <summary>Inline layout of a classified value; size 0 when it is not known, or not a value.</summary>
    public static async Task<InlineLayout> LayoutOfAsync(
        TypeClass tc, string? assemblyName, int ptr, ClassResolver? resolve, CancellationToken ct)
        => tc.Category switch
        {
            TypeCategory.Enum or TypeCategory.KnownValue =>
                new InlineLayout(tc.Size, Math.Max(tc.Align, 1), tc.SafeSize, 1),
            TypeCategory.ValueStruct when tc.Size > 0 => Reported(tc.Size),
            TypeCategory.ValueStruct when tc.LayoutKnown =>
                await ComputeInlineStructLayoutAsync(tc.Info!, assemblyName, ptr, resolve, ct).ConfigureAwait(false),
            _ => new InlineLayout(0, 1),
        };

    // A size the runtime reported. It sends no alignment: the widest one the size allows.
    private static InlineLayout Reported(int size)
        => new(size, size % 8 == 0 ? 8 : size % 4 == 0 ? 4 : size % 2 == 0 ? 2 : 1, size, 1);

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

        if (resolve is null) return unresolved;
        GetClassInfoResult? info = null;
        bool layoutKnown = true;
        string key = string.Empty;
        foreach (ClassSpelling sp in ClassSpellings(type))
        {
            if (key.Length == 0) key = $"{assemblyName ?? "?"}!{sp.Ns}.{sp.Name}";
            info = await resolve(sp.Ns, sp.Name, ct).ConfigureAwait(false);
            layoutKnown = sp.LayoutKnown;
            if (info is not null) break;
        }
        if (info is null) return unresolved;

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
            new FieldEntry { Type = inner }, assemblyName, ptr, resolve,
            new HashSet<string>(StringComparer.Ordinal), ct).ConfigureAwait(false);
        // The flag is certain; padding next to it is when T is a scalar of known width.
        TypeClass known = Known(null, il.Size + il.Align, il.Align);
        bool scalarInner = !UnityTypeMap.Resolve(inner, ptr).IsPointer
            ? UnityTypeMap.TryGetKnownMathComponents(inner) is null
            : il.SafeSize == il.Size && il.SafeSize == il.Align;
        return scalarInner ? known : known with { SafeSize = il.SafeSize + 1 };
    }

    /// <summary>One way a type may be spelled in a class lookup. <see cref="LayoutKnown"/> is
    /// false for the open definition of a generic instantiation.</summary>
    public readonly record struct ClassSpelling(string Ns, string Name, bool LayoutKnown);

    /// <summary>The (namespace, name) pairs a type may be looked up by, most likely first,
    /// System.* included (<see cref="InstanceFieldClassifier.TryParseClassName"/> refuses those
    /// because it decides what to WALK). A type name shows a nested class as a namespace segment,
    /// and the arguments of an enclosing generic class behind the nested one
    /// (<c>N.Outer.State&lt;int&gt;</c> is <c>N</c> + <c>Outer`1/State</c>).</summary>
    public static IEnumerable<ClassSpelling> ClassSpellings(string type)
    {
        if (!TrySplitSegments(type, out List<(string Name, int Arity)> segs)) yield break;
        int last = segs.Count - 1;
        (string name, int arity) = segs[last];
        string Dotted(int count) => string.Join('.', segs.GetRange(0, count).ConvertAll(s => s.Name));
        static string Open(string n, int a) => a == 0 ? n : n + "`" + a.ToString(CultureInfo.InvariantCulture);

        int generic = segs.FindIndex(s => s.Arity > 0);
        if (generic >= 0 && generic < last)
        {
            // The enclosing class says it is generic itself.
            for (int from = generic; from >= Math.Max(0, generic - 2); --from)
            {
                string outer = string.Join('/', segs.GetRange(from, last - from).ConvertAll(s => Open(s.Name, s.Arity)));
                yield return new ClassSpelling(Dotted(from), outer + "/" + name, false);
                if (arity > 0) yield return new ClassSpelling(Dotted(from), outer + "/" + Open(name, arity), false);
            }
            yield break;
        }

        yield return new ClassSpelling(Dotted(last), name, true);
        if (arity > 0) yield return new ClassSpelling(Dotted(last), Open(name, arity), false);
        for (int depth = 1; depth <= (arity > 0 ? 2 : 4) && depth <= last; ++depth)
        {
            int from = last - depth;
            List<string> outer = segs.GetRange(from, depth).ConvertAll(s => s.Name);
            if (arity == 0)
            {
                yield return new ClassSpelling(Dotted(from), string.Join('/', outer) + "/" + name, true);
                continue;
            }
            // The arguments belong to one of the enclosing classes, or to the class itself.
            for (int host = 0; host < depth; ++host)
            {
                var path = new List<string>(outer);
                path[host] = Open(path[host], arity);
                yield return new ClassSpelling(Dotted(from), string.Join('/', path) + "/" + name, false);
            }
            yield return new ClassSpelling(Dotted(from), string.Join('/', outer) + "/" + Open(name, arity), false);
        }
    }

    // Split at the dots outside generic arguments. Arity counts a segment's arguments, or is
    // its `n; the name is without either.
    private static bool TrySplitSegments(string type, out List<(string Name, int Arity)> segs)
    {
        segs = new List<(string, int)>();
        int start = 0, depth = 0, args = 0, nameEnd = -1;
        for (int i = 0; i <= type.Length; ++i)
        {
            char c = i < type.Length ? type[i] : '.';
            if (c is '<' or '[')
            {
                if (depth++ == 0)
                {
                    if (c == '[') return false;
                    nameEnd = i;
                    args = 1;
                }
            }
            else if (c is '>' or ']')
            {
                if (--depth < 0) return false;
            }
            else if (c == ',' && depth == 1)
            {
                ++args;
            }
            else if (c == '.' && depth == 0)
            {
                string raw = type[start..(nameEnd >= 0 ? nameEnd : i)];
                string bare = UnityTypeMap.StripArity(raw);
                int arity = args;
                if (bare.Length < raw.Length && !int.TryParse(raw.AsSpan(bare.Length + 1), NumberStyles.None,
                                                              CultureInfo.InvariantCulture, out arity))
                    return false;
                if (bare.Length == 0) return false;
                segs.Add((bare, arity));
                start = i + 1;
                args = 0;
                nameEnd = -1;
            }
        }
        return depth == 0 && segs.Count > 0;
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
        if (info.Fields is not { Count: > 0 } fields)
            return info.ValueSize is int vs0 and > 0 ? Reported(vs0) : new InlineLayout(0, 1);
        int headerAdj = ComputeValueTypeHeaderAdjust(info, ptr);
        int maxEnd = 0, safeEnd = 0;
        int maxAlign = 1, safeAlign = 1;

        foreach (FieldEntry f in fields)
        {
            if (f.Static || f.Offset < 0) continue;
            int relOff = Math.Max(0, f.Offset - headerAdj);
            InlineLayout fl = await MeasureFieldAsync(
                f, assemblyName, ptr, resolve, measuring, ct).ConfigureAwait(false);
            maxAlign  = Math.Max(maxAlign,  fl.Align);
            safeAlign = Math.Max(safeAlign, fl.SafeAlign);
            maxEnd    = Math.Max(maxEnd,  relOff + fl.Size);
            safeEnd   = Math.Max(safeEnd, relOff + fl.SafeSize);
        }

        if (info.ValueSize is int vs and > 0)
            return new InlineLayout(vs, maxAlign, vs, safeAlign);
        return maxEnd <= 0
            ? new InlineLayout(0, 1)
            : new InlineLayout(AlignUp(maxEnd, maxAlign), maxAlign, safeEnd, safeAlign);
    }

    public static int AlignUp(int value, int align) => (value + align - 1) / align * align;

    private static async Task<InlineLayout> MeasureFieldAsync(
        FieldEntry field, string? assemblyName, int ptr,
        ClassResolver? resolve, HashSet<string> measuring, CancellationToken ct)
    {
        string? fieldType = field.Type;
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

        TypeClass tc = await ClassifyFieldAsync(field, assemblyName, ptr, resolve, ct).ConfigureAwait(false);
        switch (tc.Category)
        {
        case TypeCategory.Enum:
        case TypeCategory.KnownValue:
            return new InlineLayout(tc.Size, Math.Max(tc.Align, 1), tc.SafeSize, tc.SafeSize < tc.Size ? 1 : Math.Max(tc.Align, 1));
        case TypeCategory.ValueStruct when tc.Size > 0:
            return Reported(tc.Size);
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

    /// <summary>The game's own base classes of <paramref name="info"/>, oldest first. The walk
    /// ends at a framework or engine class. One whose layout is not known goes to
    /// <paramref name="report"/>: its fields are missing from the output.</summary>
    public static async Task<List<GetClassInfoResult>> ResolveAncestorsAsync(
        GetClassInfoResult info, ClassResolver? resolve, ExportReport report, CancellationToken ct)
    {
        const int kMaxDepth = 32;   // a parent cycle in what the game reports ends here
        var chain = new List<GetClassInfoResult>();
        GetClassInfoResult current = info;
        for (int i = 0; i < kMaxDepth && current.Parent is { Name: { Length: > 0 } name } parent; ++i)
        {
            string ns = parent.Namespace ?? string.Empty;
            string full = ns.Length == 0 ? name : $"{ns}.{name}";
            if (IsFrameworkOrEngineNamespace(full)) break;
            GetClassInfoResult? next = resolve is null
                ? null
                : await resolve(ns, name, ct).ConfigureAwait(false);
            if (next is null)
            {
                report.Unresolved(full);
                break;
            }
            // Without one, its own bases are still ordinary classes.
            if (ReportLayout(next, report)) chain.Insert(0, next);
            current = next;
        }
        return chain;
    }

    /// <summary>Whether <paramref name="info"/> has instance fields without an offset. A class is
    /// looked up by name, which finds the definition of a generic one, and IL2CPP lays none out.</summary>
    public static bool HasNoLayout(GetClassInfoResult info)
        => info.Name is { } name && name.Contains('`')
           && info.Fields is { } fields && fields.Exists(f => !f.Static && f.Offset <= 0);

    /// <summary>Whether the fields of <paramref name="info"/> can be written. Tells
    /// <paramref name="report"/> when not, and when their offsets depend on a type argument.</summary>
    public static bool ReportLayout(GetClassInfoResult info, ExportReport? report)
    {
        string full = string.IsNullOrEmpty(info.Namespace) ? info.Name ?? "?" : $"{info.Namespace}.{info.Name}";
        if (HasNoLayout(info))
        {
            report?.WithoutOffset(full);
            return false;
        }
        if (info.LayoutOpen && info.Fields is { } fields && fields.Exists(f => !f.Static)) report?.ParameterLayout(full);
        return true;
    }

    /// <summary>The <paramref name="ancestors"/> whose fields have offsets. The others go
    /// to <paramref name="report"/>: their fields are missing from the output.</summary>
    public static IReadOnlyList<GetClassInfoResult>? WithKnownLayout(
        IReadOnlyList<GetClassInfoResult>? ancestors, ExportReport? report)
    {
        if (ancestors is null) return null;
        var known = new List<GetClassInfoResult>(ancestors.Count);
        foreach (GetClassInfoResult a in ancestors)
        {
            if (ReportLayout(a, report)) known.Add(a);
        }
        return known;
    }

    /// <summary><paramref name="self"/>, or where its fields have no offsets a copy that is left
    /// with its static ones. <paramref name="report"/> is told.</summary>
    public static GetClassInfoResult WithKnownLayout(GetClassInfoResult self, ExportReport? report)
        => ReportLayout(self, report)
            ? self
            : new GetClassInfoResult
            {
                Namespace = self.Namespace, Name = self.Name, Parent = self.Parent,
                Fields = self.Fields?.FindAll(f => f.Static), Methods = self.Methods,
                ValueSize = self.ValueSize, LayoutOpen = self.LayoutOpen,
            };

    /// <summary>The fields of a class and its ancestors: one object's layout.</summary>
    public static List<FieldEntry> ChainFields(GetClassInfoResult self, IReadOnlyList<GetClassInfoResult>? ancestors)
    {
        var all = new List<FieldEntry>();
        if (ancestors is not null)
            foreach (GetClassInfoResult a in ancestors)
                if (a.Fields is not null) all.AddRange(a.Fields);
        if (self.Fields is not null) all.AddRange(self.Fields);
        return all;
    }

    /// <summary>Bytes from <paramref name="offset"/> to the next instance field of
    /// <paramref name="fields"/>, which must hold the fields of every class of the object:
    /// <c>int.MaxValue</c> after the last one. A type whose size is a guess is no wider. A size
    /// that is known stands: a field inside it is a member of the same union.</summary>
    public static int RoomAt(IEnumerable<FieldEntry> fields, int offset)
    {
        int next = int.MaxValue;
        foreach (FieldEntry f in fields)
            if (!f.Static && f.Offset > offset && f.Offset < next) next = f.Offset;
        return next == int.MaxValue ? int.MaxValue : next - offset;
    }

    /// <summary><see cref="RoomAt(IEnumerable{FieldEntry}, int)"/> over a walk, which lists the
    /// whole inheritance chain.</summary>
    public static int RoomAt(List<WalkedField> fields, int offset)
    {
        int next = int.MaxValue;
        foreach (WalkedField f in fields)
            if (f.Offset > offset && f.Offset < next) next = f.Offset;
        return next == int.MaxValue ? int.MaxValue : next - offset;
    }

    /// <summary>Longest string the DLL decodes; a longer reported length is not a string's.</summary>
    public const int MaxCeStringChars = 65536;

    /// <summary>Characters reserved for a string whose length is unknown.</summary>
    public const int UnknownStringChars = 64;

    /// <summary>
    /// CE <c>&lt;Length&gt;</c> of a UTF-16 string record, in CHARACTERS: CE doubles it for a Unicode
    /// string and adds the terminator itself (cheat-engine 7.5 MemoryRecordUnit.pas,
    /// <c>getByteSize</c> / <c>GetValue</c>), so the decoded length reads exactly the string's own
    /// buffer. A longer one may run past the end of a mapped region, where CE shows <c>??</c>, and
    /// 0 makes CE read nothing even after the game puts text there. An empty string's object is
    /// padded, so 1 character and its terminator are still inside it.
    /// </summary>
    public static int CeStringLength(int? charLength, int minChars)
    {
        int len = charLength is int n && n >= 0 && n <= MaxCeStringChars ? n : UnknownStringChars;
        return Math.Max(1, Math.Max(len, Math.Min(minChars, MaxCeStringChars)));
    }

    /// <summary>The widest scalar of at most <paramref name="max"/> bytes.</summary>
    public static int ScalarWidth(int max) => max >= 8 ? 8 : max >= 4 ? 4 : max >= 2 ? 2 : 1;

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

    /// <summary>The batch walks of a memoized live source; null for any other.</summary>
    public static WalkPrefetch? PrefetchOf(ILiveExportSource live) => (live as MemoizingLive)?.Prefetch;

    private sealed class MemoizingLive : MemoizingLookup, ILiveExportSource
    {
        private readonly ILiveExportSource _live;

        public MemoizingLive(ILiveExportSource live) : base(live)
        {
            _live = live;
            Prefetch = new WalkPrefetch(live as IBatchWalkSource);
        }

        public WalkPrefetch Prefetch { get; }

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
            => Prefetch.TryTake(new WalkRequest(address, assembly, @namespace, name), out WalkInstanceResult ready)
                ? Task.FromResult(ready)
                : _live.WalkInstanceAsync(address, assembly, @namespace, name, ct);

        public Task<WalkInstanceResult> WalkInstanceFromHeaderAsync(string address, CancellationToken ct = default)
            => Prefetch.TryTake(WalkRequest.FromHeader(address), out WalkInstanceResult ready)
                ? Task.FromResult(ready)
                : _live.WalkInstanceFromHeaderAsync(address, ct);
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

    /// <summary>
    /// Text that CE stores in a <c>.CT</c> without XML escaping of its own: a record's
    /// description, address or script sent through the AOBMaker plugin. The characters
    /// <see cref="XmlEscape"/> replaces become <c>\uXXXX</c> the same way; the XML syntax
    /// characters stay, because CE escapes those itself. CE 7.7's <c>saveTable</c> stops
    /// writing at such a character (the file is truncated there) or writes a file it
    /// cannot load back. Returns <paramref name="s"/> itself when nothing changes.
    /// </summary>
    public static string CtStorableText(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        int first = -1;
        for (int i = 0; i < s.Length; ++i)
        {
            char c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { ++i; continue; }
            if (IsXmlForbiddenUnit(c)) { first = i; break; }
        }
        if (first < 0) return s;
        var sb = new StringBuilder(s.Length + 8);
        sb.Append(s, 0, first);
        for (int i = first; i < s.Length; ++i)
            AppendXmlChar(sb, s, ref i);
        return sb.ToString();
    }

    private static bool IsXmlForbiddenUnit(char c) =>
        char.IsSurrogate(c) || c == 0xFFFE || c == 0xFFFF || (c < 0x20 && c is not ('\t' or '\n' or '\r'));

    // Append s[i] (with its low surrogate when it starts a pair, advancing i) or,
    // when XML 1.0 forbids it, its \uXXXX form.
    private static void AppendXmlChar(StringBuilder sb, string s, ref int i)
    {
        char c = s[i];
        if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            sb.Append(c).Append(s[++i]);
        else if (IsXmlForbiddenUnit(c))
            AppendEscapedUnit(sb, c);
        else
            sb.Append(c);
    }

    private static void AppendEscapedUnit(StringBuilder sb, char c)
        => sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
}
