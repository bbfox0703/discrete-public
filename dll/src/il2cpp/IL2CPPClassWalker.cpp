// IL2CPPClassWalker.cpp — implementation.

#include "IL2CPPClassWalker.h"
#include "ClassTreeList.h"
#include "../shared/ExportHelpers.h"

#include "../shared/AddressBounds.h"
#include "../shared/InstanceClassCheck.h"
#include "../shared/Logger.h"
#include "../shared/MagicStrings.h"
#include "../shared/ManagedLayout.h"
#include "../shared/ManagedString.h"
#include "../shared/Memory.h"
#include "../shared/MethodSignatureFormat.h"
#include "../shared/RuntimeHealth.h"
#include "../shared/SehFilter.h"
#include "IL2CPPDomain.h"
#include "IL2CPPResolver.h"
#include "IL2CPPThreadAttach.h"
#include "IL2CPPTypeParser.h"
#include "MetadataParser.h"

#include <windows.h>

#include <cstring>

namespace Discrete::IL2CPP {

namespace {

const char* SafeStr(const char* s) { return s ? s : ""; }

// Generic SEH guard for a one-arg IL2CPP runtime accessor. The field/method
// iterators (SehNextField/SehNextMethod) catch AVs while ADVANCING the
// iterator; the per-item accessors (field_get_name/offset/flags/type,
// method_get_name/token, class_get_name/namespace) dereference bad memory too on
// a garbage class pointer (one that fooled ProbeKlassValid) and would crash the
// GAME from our pipe worker thread. Through this a bad read returns a default
// (nullptr / 0) instead.
#pragma warning(push)
#pragma warning(disable: 4509)  // SEH in a function (no C++ unwinding here)
template <typename Fn, typename Arg>
auto SehCall(Fn fn, Arg a) -> decltype(fn(a)) {
    using R = decltype(fn(a));
    __try { return fn(a); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return R{}; }
}
#pragma warning(pop)

#pragma warning(push)
#pragma warning(disable: 4509)
Il2CppClass* SehDeclaring(fn_class_get_declaring fn, Il2CppClass* k) {
    __try { return fn(k); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
Il2CppClass* SehNextNested(fn_class_get_nested_types fn, Il2CppClass* k, void** iter) {
    __try { return fn(k, iter); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("il2cpp_class_get_nested_types", GetExceptionCode());
        return nullptr;
    }
}
#pragma warning(pop)

// Fill (name, ns) for a class. For nested types, walks the declaring chain
// and emits `Outer/Inner` (or deeper) so the lookup path can round-trip via
// FindClass + il2cpp_class_get_nested_types. Namespace is taken from the
// outermost type — IL2CPP/Mono only attach a namespace to top-level classes.
bool DescribeClass(Il2CppClass* klass, ClassEntry& out) {
    if (klass == nullptr) return false;
    const auto& r = GetResolver();
    out.klass = klass;
    if (r.class_get_name == nullptr) return true;

    std::string leaf = SafeStr(SehCall(r.class_get_name, klass));

    // Walk declaring chain (depth cap 16 — same as walkInstance).
    Il2CppClass* cur = klass;
    Il2CppClass* outer = klass;
    if (r.class_get_declaring != nullptr) {
        for (int i = 0; i < 16; ++i) {
            Il2CppClass* d = SehDeclaring(r.class_get_declaring, cur);
            if (d == nullptr) break;
            std::string n = (r.class_get_name != nullptr) ? SafeStr(SehCall(r.class_get_name, d)) : std::string{};
            if (!n.empty()) leaf = n + "/" + leaf;
            outer = d;
            cur = d;
        }
    }
    out.name = std::move(leaf);
    if (r.class_get_namespace != nullptr) out.ns = SafeStr(SehCall(r.class_get_namespace, outer));
    return true;
}

// Search the nested-types of `outer` for one whose simple name matches.
Il2CppClass* FindNestedByName(Il2CppClass* outer, const std::string& nestedName) {
    const auto& r = GetResolver();
    if (outer == nullptr || r.class_get_nested_types == nullptr || r.class_get_name == nullptr) {
        return nullptr;
    }
    void* iter = nullptr;
    for (;;) {
        Il2CppClass* k = SehNextNested(r.class_get_nested_types, outer, &iter);
        if (k == nullptr) return nullptr;
        const char* n = SehCall(r.class_get_name, k);
        if (n != nullptr && nestedName == n) return k;
    }
}

#pragma warning(push)
#pragma warning(disable: 4509)
std::size_t SehClassCount(fn_image_get_class_count fn, const Il2CppImage* img) {
    __try { return fn(img); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
Il2CppClass* SehClassByIdx(fn_image_get_class fn, const Il2CppImage* img, std::size_t i) {
    __try { return fn(img, i); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("il2cpp_image_get_class", GetExceptionCode());
        return nullptr;
    }
}
Il2CppClass* SehClassFromName(fn_class_from_name fn, const Il2CppImage* img,
                              const char* ns, const char* nm) {
    __try { return fn(img, ns, nm); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("il2cpp_class_from_name", GetExceptionCode());
        return nullptr;
    }
}
Il2CppClass* SehParent(fn_class_get_parent fn, Il2CppClass* k) {
    __try { return fn(k); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
FieldInfo* SehNextField(fn_class_get_fields fn, Il2CppClass* k, void** iter) {
    unsigned long code = 0;
    __try { return fn(k, iter); }
    __except ((code = GetExceptionCode()),
              Seh::RuntimeCallExceptionFilter(code, GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("il2cpp_class_get_fields", code);
        return nullptr;
    }
}
const MethodInfo* SehNextMethod(fn_class_get_methods fn, Il2CppClass* k, void** iter) {
    __try { return fn(k, iter); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("il2cpp_class_get_methods", GetExceptionCode());
        return nullptr;
    }
}
void* SehStaticData(fn_class_get_static_data fn, Il2CppClass* k) {
    __try { return fn(k); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
void* SehMethodPtr(fn_method_get_pointer fn, const MethodInfo* m) {
    __try { return fn(m); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
// MethodInfo's first qword (`methodPointer` field) is the AOT native entry
// point. Reading it directly is the only path on Unity 2021.3+, whose runtime
// does not export il2cpp_method_get_pointer.
void* SehMethodPtrFromStruct(const MethodInfo* m) {
    __try { return *reinterpret_cast<void* const*>(m); }
    __except (Seh::MemoryAccessExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const char* SehClassName(fn_class_get_name fn, Il2CppClass* k) {
    __try { return fn(k); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
Il2CppClass* SehClassFromIl2CppType(fn_class_from_il2cpp_type fn, const Il2CppType* t) {
    __try { return fn(t); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
int SehClassIsValueType(fn_class_is_valuetype fn, Il2CppClass* k) {
    // The export returns a C++ bool: only its low byte is defined.
    __try { return fn(k) & 0xFF; } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
int SehClassValueSize(fn_class_value_size fn, Il2CppClass* k) {
    __try { std::uint32_t align = 0; return fn(k, &align); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
std::uint32_t SehParamCount(fn_method_get_param_count fn, const MethodInfo* m) {
    __try { return fn(m); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0u; }
}
const Il2CppType* SehParamType(fn_method_get_param fn, const MethodInfo* m, std::uint32_t i) {
    __try { return fn(m, i); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const char* SehMethodName(fn_method_get_name fn, const MethodInfo* m) {
    __try { return fn(m); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
std::uint32_t SehMethodToken(fn_method_get_token fn, const MethodInfo* m) {
    __try { return fn(m); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0u; }
}
std::uint32_t SehMethodFlags(fn_method_get_flags fn, const MethodInfo* m, std::uint32_t* iflags) {
    __try { return fn(m, iflags); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0u; }
}
Il2CppClass* SehObjectGetClass(fn_object_get_class fn, Il2CppObject* o) {
    __try { return fn(o); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
// Copy a NUL-terminated runtime name into a bounded local buffer under SEH so
// garbage pointers never AV off mapped memory, then validate as printable ASCII
// or strict UTF-8 (supports CJK / Unicode obfuscated names while still
// rejecting control bytes, invalid UTF-8, empty or unterminated garbage).
bool SehCopyNameBounded(const char* s, char* out, std::size_t cap) noexcept {
    __try {
        for (std::size_t i = 0; i < cap; ++i) {
            char ch = s[i];
            out[i] = ch;
            if (ch == '\0') return i > 0;
        }
        return false;  // no NUL within cap bytes → garbage
    } __except (Discrete::Seh::MemoryAccessExceptionFilter(
                    GetExceptionCode(), GetExceptionInformation())) {
        return false;
    }
}

bool SehNameLooksSane(const char* s) {
    if (s == nullptr) return false;
    char buf[512];
    if (!SehCopyNameBounded(s, buf, sizeof(buf))) return false;
    return Discrete::AddressBounds::LooksLikePlausibleClassName(buf, sizeof(buf));
}
#pragma warning(pop)

// Shared validity gate, assuming the il2cpp thread is ALREADY attached (the
// caller holds a ThreadAttachGuard) so it never nests attach/detach. A genuine
// Il2CppClass — including the generic INSTANTIATIONS the header-walk targets —
// has a sane type name AND belongs to an image whose own name is sane. A
// managed-heap object misread as a class (e.g. a List<T> object pointer pulled
// from a field slot during Copy-CE-field) derefs klass->image to garbage, which
// has no sane image name — so the image round-trip is the discriminator a name
// check alone lacks. When the runtime doesn't export the image accessors (older
// builds) the name-sanity check stands alone.
bool KlassLooksValid_Attached(Il2CppClass* klass) {
    const auto& r = GetResolver();
    if (klass == nullptr || r.class_get_name == nullptr) return false;
    if (!SehNameLooksSane(SehClassName(r.class_get_name, klass))) return false;
    if (r.class_get_image != nullptr && r.image_get_name != nullptr) {
        const Il2CppImage* img = SehCall(r.class_get_image, klass);
        if (img == nullptr) return false;
        if (!SehNameLooksSane(SehCall(r.image_get_name, img))) return false;
    }
    return true;
}

// Assembly of a class, without ".dll". The caller holds a ThreadAttachGuard.
std::string AssemblyOf_Attached(Il2CppClass* klass) {
    const auto& r = GetResolver();
    if (klass == nullptr || r.class_get_image == nullptr || r.image_get_name == nullptr) return {};
    const Il2CppImage* img = SehCall(r.class_get_image, klass);
    const char* name = (img != nullptr) ? SehCall(r.image_get_name, img) : nullptr;
    return SehNameLooksSane(name) ? Metadata::ImageKey(name) : std::string{};
}

void* ReadMethodPointer(const MethodInfo* m) {
    if (m == nullptr) return nullptr;
    const auto& r = GetResolver();
    // Prefer the runtime-exported helper when present; on older Unity it's
    // always there and gives the canonical pointer.
    if (r.method_get_pointer != nullptr) {
        if (void* p = SehMethodPtr(r.method_get_pointer, m)) return p;
    }
    // Fallback: read MethodInfo->methodPointer directly. Layout has been
    // stable across the Unity 2018-2023 IL2CPP versions we target.
    return SehMethodPtrFromStruct(m);
}

}  // namespace

const Il2CppImage* ClassImage(Il2CppClass* klass) {
    const auto& r = GetResolver();
    return klass != nullptr && r.class_get_image != nullptr ? SehCall(r.class_get_image, klass) : nullptr;
}

std::string ClassLeafName(Il2CppClass* klass) {
    const auto& r = GetResolver();
    if (klass == nullptr || r.class_get_name == nullptr) return {};
    return SafeStr(SehCall(r.class_get_name, klass));
}

std::string ClassNamespace(Il2CppClass* klass) {
    const auto& r = GetResolver();
    if (klass == nullptr || r.class_get_namespace == nullptr) return {};
    return SafeStr(SehCall(r.class_get_namespace, klass));
}

bool ClassIsValueType(Il2CppClass* klass) {
    const auto& r = GetResolver();
    return klass != nullptr && r.class_is_valuetype != nullptr &&
           SehClassIsValueType(r.class_is_valuetype, klass) != 0;
}

bool ClassDerivesFrom(Il2CppClass* klass, const std::string& ns, const std::string& name) {
    const auto& r = GetResolver();
    Il2CppDomain* domain = (klass != nullptr && r.resolved) ? GetDomain() : nullptr;
    if (domain == nullptr || r.class_get_parent == nullptr) return false;
    ThreadAttachGuard guard(domain);
    return guard.Attached() && Shared::DerivesFrom(klass, ns, name,
        [&](Il2CppClass* k) { return SehParent(r.class_get_parent, k); },
        [](Il2CppClass* k) { return std::make_pair(ClassNamespace(k), ClassLeafName(k)); });
}

bool IsObjectOfClass(std::uintptr_t address, Il2CppClass* klass) {
    std::uintptr_t header = 0;
    return Memory::SafeReadBytes(reinterpret_cast<const void*>(address), &header, sizeof(header)) &&
           ExportHelpers::IsLiveIl2CppInstanceHeader(header, reinterpret_cast<std::uintptr_t>(klass));
}

bool ProbeKlassValid(Il2CppClass* klass) {
    if (klass == nullptr) return false;
    const auto& r = GetResolver();
    if (!r.resolved || r.class_get_name == nullptr) return false;
    Il2CppDomain* domain = GetDomain();
    if (domain == nullptr) return false;
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return false;
    return KlassLooksValid_Attached(klass);
}

OwnMemory::Vector<ClassEntry> EnumerateClasses(const Il2CppImage* image) {
    OwnMemory::Vector<ClassEntry> out;
    if (image == nullptr) return out;

    const auto& r = GetResolver();
    if (!r.resolved) return out;

    Il2CppDomain* domain = GetDomain();
    if (domain == nullptr) return out;
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return out;

    // Fast path — Unity 2019+ exports il2cpp_image_get_class_count /
    // il2cpp_image_get_class. Iterate them directly for the canonical class
    // list (top-level + nested, in metadata-token order).
    if (r.image_get_class_count != nullptr && r.image_get_class != nullptr) {
        std::size_t n = SehClassCount(r.image_get_class_count, image);
        if (n == 0) return out;
        out.reserve(n);
        for (std::size_t i = 0; i < n; ++i) {
            Il2CppClass* k = SehClassByIdx(r.image_get_class, image, i);
            ClassEntry e;
            if (DescribeClass(k, e)) out.push_back(std::move(e));
        }
        return out;
    }

    // Fallback path — Unity 2018.x IL2CPP runtimes don't export the two
    // image-iter APIs above. Walk the global TypeDefinitions table from
    // global-metadata.dat, attempt il2cpp_class_from_name for each
    // (namespace, name) against the requested image, and keep the classes
    // that are the image's own. Slower (O(N_global_typedefs) regardless of
    // image size) but functional.
    //
    // Caveats:
    //   * Nested types are stored in metadata with their unqualified name
    //     and an empty namespace; class_from_name with that key won't find
    //     them. Each class found brings the ones nested in it.
    //   * Generic type-defs whose runtime forms haven't been instantiated
    //     yet may also miss; that's a fundamental limitation of
    //     class_from_name and not specific to this fallback.
    //   * Every image has types of the same name (`<Module>`), and the table
    //     lists them all: this image's own answers each of them.
    if (r.class_from_name == nullptr) return out;

    const auto& mp = Metadata::Parser::Get();
    if (!mp.loaded()) {
        // No metadata.dat = no fallback enumeration available. Caller will
        // see an empty list; class lookup via FindClass still works for
        // explicitly-named types since it goes straight through
        // il2cpp_class_from_name.
        Discrete::Log::Write(MagicStrings::LogCategoryInit,
            "IL2CPPClassWalker: image_get_class_count missing AND "
            "global-metadata.dat unloaded — cannot enumerate classes");
        return out;
    }

    const std::uint32_t typeCount = mp.TypeDefinitionCount();
    out.reserve(typeCount / 16);  // most types belong to OTHER images
    OwnMemory::Set<const Il2CppClass*> listed;
    const auto nextNested = [&r](Il2CppClass* outer, void** iter) {
        return r.class_get_nested_types != nullptr ? SehNextNested(r.class_get_nested_types, outer, iter) : nullptr;
    };
    for (std::uint32_t i = 0; i < typeCount; ++i) {
        auto td = mp.GetTypeDefinition(static_cast<std::int32_t>(i));
        if (!td || td->name.empty()) continue;
        Il2CppClass* k = SehClassFromName(
            r.class_from_name, image, td->ns.c_str(), td->name.c_str());
        if (k == nullptr || !BelongsToImage(ClassImage(k), image)) continue;
        AppendClassTree(k, out, listed, DescribeClass, nextNested);
    }
    return out;
}

Il2CppClass* FindClass(const Il2CppImage* image,
                       const std::string& ns, const std::string& name) {
    if (image == nullptr || name.empty()) return nullptr;
    const auto& r = GetResolver();
    if (!r.resolved || r.class_from_name == nullptr) return nullptr;

    Il2CppDomain* domain = GetDomain();
    if (domain == nullptr) return nullptr;
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return nullptr;

    // Fast path: simple top-level type.
    std::size_t slash = name.find('/');
    if (slash == std::string::npos) {
        Il2CppClass* k = SehClassFromName(r.class_from_name, image, ns.c_str(), name.c_str());
        if (k != nullptr) return k;

        // Nested-type fallback (see Mono FindClass). A nested type's FQN arrives
        // with a '.' separator and gets split as ns="Outer", name="Inner", but
        // "Outer" is the enclosing type, not a namespace. Retry: last dot-segment
        // of `ns` = outer type, then find nested `name`. Failure-only; one level
        // deep.
        if (!ns.empty() && r.class_get_nested_types != nullptr) {
            std::size_t dot = ns.rfind('.');
            std::string nsHead    = (dot == std::string::npos) ? std::string() : ns.substr(0, dot);
            std::string outerName = (dot == std::string::npos) ? ns : ns.substr(dot + 1);
            Il2CppClass* outer = SehClassFromName(r.class_from_name, image, nsHead.c_str(), outerName.c_str());
            if (outer != nullptr) {
                Il2CppClass* nested = FindNestedByName(outer, name);
                if (nested != nullptr) return nested;
            }
        }
        return nullptr;
    }

    // Nested form: walk Outer/Mid/Inner via class_get_nested_types.
    std::string outerName = name.substr(0, slash);
    Il2CppClass* cur = SehClassFromName(r.class_from_name, image, ns.c_str(), outerName.c_str());
    if (cur == nullptr) return nullptr;

    std::size_t pos = slash + 1;
    while (pos < name.size() && cur != nullptr) {
        std::size_t next = name.find('/', pos);
        std::string segment = (next == std::string::npos)
            ? name.substr(pos)
            : name.substr(pos, next - pos);
        cur = FindNestedByName(cur, segment);
        if (next == std::string::npos) break;
        pos = next + 1;
    }
    return cur;
}

ManagedString::StringIdentity& RuntimeString() {
    static ManagedString::StringIdentity identity(ManagedString::HeaderWord::Class);
    identity.Resolve([] { return ::GetTickCount64(); }, [] {
        return reinterpret_cast<std::uintptr_t>(FindClass(FindImageByName("mscorlib"), "System", "String"));
    });
    return identity;
}

bool IdentifyClass(Il2CppClass* klass, Metadata::TypeIdentity& out) {
    out = {};
    const auto& r = GetResolver();
    Il2CppDomain* domain = (klass != nullptr && r.resolved) ? GetDomain() : nullptr;
    if (domain == nullptr) return false;
    ThreadAttachGuard guard(domain);
    if (!guard.Attached() || !KlassLooksValid_Attached(klass)) return false;

    out.image = AssemblyOf_Attached(klass);
    if (r.class_get_type_token != nullptr) out.token = SehCall(r.class_get_type_token, klass);
    out.chainKnown = r.class_get_declaring != nullptr && r.class_get_namespace != nullptr;
    Il2CppClass* outer = klass;
    out.chain.push_back(SafeStr(SehCall(r.class_get_name, klass)));
    for (int i = 0; out.chainKnown; ++i) {
        Il2CppClass* d = SehDeclaring(r.class_get_declaring, outer);
        if (d == nullptr) break;
        if (i == 16 || !KlassLooksValid_Attached(d)) {
            out.chainKnown = false;
            break;
        }
        out.chain.insert(out.chain.begin(), SafeStr(SehCall(r.class_get_name, d)));
        outer = d;
    }
    if (out.chainKnown) out.ns = SafeStr(SehCall(r.class_get_namespace, outer));
    return true;
}

std::string ClassAssembly(Il2CppClass* klass) {
    const auto& r = GetResolver();
    Il2CppDomain* domain = (klass != nullptr && r.resolved) ? GetDomain() : nullptr;
    if (domain == nullptr) return {};
    ThreadAttachGuard guard(domain);
    return guard.Attached() ? AssemblyOf_Attached(klass) : std::string{};
}

ClassInfoResult ReadClassInfo(Il2CppClass* klass) {
    ClassInfoResult result;
    if (klass == nullptr) return result;

    const auto& r = GetResolver();
    if (!r.resolved) return result;

    Il2CppDomain* domain = GetDomain();
    if (domain == nullptr) return result;
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return result;

    // Defence-in-depth: never decode a pointer that doesn't look like a real
    // Il2CppClass. A garbage class (a managed-object pointer pulled from a field
    // slot, or a stale parent handed back by class_get_parent) survives the
    // per-accessor SEH guards but AVs in the unbounded strlen that builds the
    // name string below. Reuse the already-held guard (no second attach → no
    // nested attach/detach, no perf hit beyond the cheap name/image probe).
    if (!KlassLooksValid_Attached(klass)) return result;

    DescribeClass(klass, result.info.self);
    const bool maybeOpenGeneric = result.info.self.name.find('`') != std::string::npos;
    if (r.class_get_parent != nullptr) {
        if (Il2CppClass* p = SehParent(r.class_get_parent, klass)) {
            DescribeClass(p, result.info.parent);
        }
    }

    if (r.class_get_fields != nullptr) {
        void* iter = nullptr;
        for (;;) {
            FieldInfo* f = SehNextField(r.class_get_fields, klass, &iter);
            if (f == nullptr) break;
            FieldEntry fe;
            if (r.field_get_name != nullptr)   fe.name   = SafeStr(SehCall(r.field_get_name, f));
            if (r.field_get_offset != nullptr) fe.offset = Discrete::ManagedLayout::NormalizeFieldOffset32(SehCall(r.field_get_offset, f));
            if (r.field_get_flags != nullptr)  fe.flags  = static_cast<std::uint32_t>(SehCall(r.field_get_flags, f));
            const Il2CppType* ft = (r.field_get_type != nullptr) ? SehCall(r.field_get_type, f) : nullptr;
            if (ft != nullptr) fe.typeName = TypeName(ft);
            // Field-class introspection — IL2CPP doesn't export `class_is_enum`,
            // so we detect enums by checking the field class's parent (every
            // enum derives from System.Enum). Skipped when the type→class
            // bridge isn't bound (older runtimes).
            if (ft != nullptr && r.class_from_il2cpp_type != nullptr) {
                Il2CppClass* fc = SehClassFromIl2CppType(r.class_from_il2cpp_type, ft);
                if (fc != nullptr) {
                    if (r.class_is_valuetype != nullptr) {
                        fe.isValueType = SehClassIsValueType(r.class_is_valuetype, fc) != 0;
                    }
                    auto detectEnum = [&](Il2CppClass* target, bool& outIsEnum, std::string& outUnderlying) {
                        if (r.class_get_parent == nullptr || r.class_get_name == nullptr) return;
                        Il2CppClass* parent = SehParent(r.class_get_parent, target);
                        if (parent == nullptr) return;
                        const char* pn = SehClassName(r.class_get_name, parent);
                        const char* pns = (r.class_get_namespace != nullptr)
                            ? SehCall(r.class_get_namespace, parent) : nullptr;
                        // Require System.Enum (not a user-defined Enum in another namespace).
                        if (pn == nullptr || std::strcmp(pn, "Enum") != 0) return;
                        if (r.class_get_namespace != nullptr &&
                            (pns == nullptr || std::strcmp(pns, "System") != 0)) return;
                        outIsEnum = true;
                        // Underlying type lives in the enum's `value__`
                        // instance field — same trick getEnumValues uses.
                        if (r.class_get_fields != nullptr) {
                            void* fit = nullptr;
                            for (;;) {
                                FieldInfo* uf = SehNextField(r.class_get_fields, target, &fit);
                                if (uf == nullptr) break;
                                const char* un = (r.field_get_name != nullptr)
                                    ? SehCall(r.field_get_name, uf) : nullptr;
                                if (un != nullptr && std::strcmp(un, "value__") == 0) {
                                    const Il2CppType* ut = (r.field_get_type != nullptr)
                                        ? SehCall(r.field_get_type, uf) : nullptr;
                                    if (ut != nullptr) outUnderlying = TypeName(ut);
                                    break;
                                }
                            }
                        }
                    };
                    auto nameEnum = [&fe](Il2CppClass* target) {
                        ClassEntry e;
                        if (!KlassLooksValid_Attached(target) || !DescribeClass(target, e)) return;
                        fe.enumAssembly = AssemblyOf_Attached(target);
                        fe.enumNs       = std::move(e.ns);
                        fe.enumName     = std::move(e.name);
                    };
                    detectEnum(fc, fe.isEnum, fe.underlyingTypeName);
                    // Not a static: each literal of an enum is of that enum itself.
                    if (fe.isEnum && (fe.flags & 0x10u) == 0) nameEnum(fc);
                    // Remember the field's runtime class for inline value-type
                    // STRUCT fields (not enums) so the decode paths recurse into
                    // members by exact class pointer. Set after enum detection so
                    // enums don't keep a class.
                    if (fe.isValueType && !fe.isEnum) fe.valueTypeClass = fc;

                    // A generic definition has no layout to ask for, and its name does not
                    // tell it from an instantiation.
                    if (fe.isValueType && !maybeOpenGeneric && (fe.flags & 0x10u) == 0
                        && r.class_value_size != nullptr) {
                        fe.valueSize = Discrete::ExportHelpers::PlausibleValueSize(
                            SehClassValueSize(r.class_value_size, fc));
                    }

                    // For 1D array fields (`T[]`), resolve element class metadata
                    // once here so snapshot array walks know the exact stride +
                    // value-type / enum classification without guessing.
                    if (fe.typeName.size() >= 2 &&
                        fe.typeName[fe.typeName.size() - 1] == ']' &&
                        fe.typeName[fe.typeName.size() - 2] == '[' &&
                        r.class_get_element_class != nullptr &&
                        r.class_is_valuetype != nullptr) {
                        Il2CppClass* ec = SehCall(r.class_get_element_class, fc);
                        // GUARD: il2cpp_class_get_element_class returns `fc` itself for non-arrays.
                        if (ec != nullptr && ec != fc) {
                            const bool eIsVt = SehClassIsValueType(r.class_is_valuetype, ec) != 0;
                            fe.arrayElemIsValueType = eIsVt;
                            if (!eIsVt) {
                                fe.arrayElemLayoutKnown = true;
                                fe.arrayElemSize = Discrete::ManagedLayout::kPointerSize;
                            } else {
                                detectEnum(ec, fe.arrayElemIsEnum, fe.arrayElemUnderlyingTypeName);
                                if (fe.arrayElemIsEnum) nameEnum(ec);
                                int vs = (r.class_value_size != nullptr)
                                    ? SehClassValueSize(r.class_value_size, ec) : 0;
                                if (vs > 0 && vs <= 4096) {
                                    fe.arrayElemSize = static_cast<std::size_t>(vs);
                                    fe.arrayElemLayoutKnown = true;
                                } else if (fe.arrayElemIsEnum && !fe.arrayElemUnderlyingTypeName.empty()) {
                                    fe.arrayElemLayoutKnown = true;
                                }
                            }
                        }
                    }
                }
            }
            result.info.fields.push_back(std::move(fe));
        }
    }

    // il2cpp lays no definition out: every offset of one is 0.
    if (maybeOpenGeneric && r.class_is_generic != nullptr) {
        result.info.layoutOpen = SehCall(r.class_is_generic, static_cast<const Il2CppClass*>(klass));
    }

    if (!maybeOpenGeneric && !result.info.fields.empty()
        && r.class_is_valuetype != nullptr && r.class_value_size != nullptr
        && SehClassIsValueType(r.class_is_valuetype, klass) != 0) {
        result.info.valueSize = Discrete::ExportHelpers::PlausibleValueSize(
            SehClassValueSize(r.class_value_size, klass));
    }

    if (r.class_get_methods != nullptr) {
        void* iter = nullptr;
        for (;;) {
            const MethodInfo* m = SehNextMethod(r.class_get_methods, klass, &iter);
            if (m == nullptr) break;
            MethodEntry me;
            if (r.method_get_name != nullptr)    me.name = SafeStr(SehCall(r.method_get_name, m));
            if (r.method_get_token != nullptr)   me.token = SehCall(r.method_get_token, m);
            if (r.method_get_flags != nullptr) {
                std::uint32_t iflags = 0;
                me.flags = SehMethodFlags(r.method_get_flags, m, &iflags);
            }
            me.pointer = ReadMethodPointer(m);  // works on Unity 2021.3+ via direct struct read
            result.info.methods.push_back(std::move(me));
        }
    }

    result.ok = true;
    return result;
}

Il2CppClass* ClassOfObject(std::uintptr_t objPtr) {
    if (objPtr == 0) return nullptr;
    const auto& r = GetResolver();
    if (!r.resolved || r.object_get_class == nullptr) return nullptr;
    return SehObjectGetClass(r.object_get_class, reinterpret_cast<Il2CppObject*>(objPtr));
}

StaticFieldAddress ResolveStaticFieldAddress(Il2CppClass* klass, const std::string& fieldName) {
    StaticFieldAddress out;
    if (klass == nullptr || fieldName.empty()) return out;

    const auto& r = GetResolver();
    if (!r.resolved || r.class_get_static_data == nullptr || r.class_get_fields == nullptr) {
        return out;
    }

    Il2CppDomain* domain = GetDomain();
    if (domain == nullptr) return out;
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return out;

    FieldInfo* match = nullptr;
    void* iter = nullptr;
    for (;;) {
        FieldInfo* f = SehNextField(r.class_get_fields, klass, &iter);
        if (f == nullptr) break;
        const char* n = (r.field_get_name != nullptr) ? SehCall(r.field_get_name, f) : nullptr;
        if (n != nullptr && fieldName == n) { match = f; break; }
    }
    if (match == nullptr) return out;

    std::uint32_t flags = (r.field_get_flags != nullptr)
                          ? static_cast<std::uint32_t>(SehCall(r.field_get_flags, match)) : 0u;
    std::int32_t offset = (r.field_get_offset != nullptr)
                          ? Discrete::ManagedLayout::NormalizeFieldOffset32(SehCall(r.field_get_offset, match))
                          : -1;
    const Il2CppType* matchType = (r.field_get_type != nullptr) ? SehCall(r.field_get_type, match) : nullptr;
    std::string typeName = (matchType != nullptr) ? TypeName(matchType) : std::string{};
    out.offset   = offset;
    out.flags    = flags;
    out.typeName = typeName;

    // Reject non-static, const/literal (0x40), and [ThreadStatic] (-1 / SIZE_MAX)
    // fields before touching static storage so we never return base-1 or alias
    // offset 0.
    const auto kind = Discrete::ManagedLayout::ClassifyStaticFieldStorage(flags, offset);
    if (kind != Discrete::ManagedLayout::StaticFieldStorageKind::Regular) {
        out.reason = Discrete::ManagedLayout::StaticFieldStorageReason(kind);
        Discrete::Log::Write(MagicStrings::LogCategoryWalk,
            std::string("IL2CPP::ResolveStaticFieldAddress: rejected (") + out.reason + ")");
        return out;
    }

    void* base = SehStaticData(r.class_get_static_data, klass);
    if (base == nullptr) {
        out.reason = "static_data_null";
        Discrete::Log::Write(MagicStrings::LogCategoryWalk,
            "IL2CPP::ResolveStaticFieldAddress: class_get_static_field_data returned null");
        return out;
    }

    out.ok       = true;
    out.address  = static_cast<std::uint8_t*>(base) + static_cast<std::size_t>(offset);
    return out;
}

// A class's static storage base. On IL2CPP this is one
// il2cpp_class_get_static_data call — no vtable indirection. Returns nullptr when
// the export isn't bound or the runtime returns null (some classes legitimately
// have no static storage). Per-static-field addresses are base + f.offset.
void* ResolveStaticBaseAddress(Il2CppClass* klass) {
    if (klass == nullptr) return nullptr;
    const auto& r = GetResolver();
    if (!r.resolved || r.class_get_static_data == nullptr) return nullptr;
    // Mirror MonoClassWalker::ResolveStaticBaseAddress: the guard is reentrant, so
    // a caller without an outer guard still runs attached to the IL2CPP domain.
    Il2CppDomain* domain = GetDomain();
    if (domain == nullptr) return nullptr;
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return nullptr;
    return SehStaticData(r.class_get_static_data, klass);
}

MethodPointer GetMethodPointerByName(Il2CppClass* klass, const std::string& methodName) {
    MethodPointer out;
    if (klass == nullptr || methodName.empty()) return out;

    const auto& r = GetResolver();
    // method_get_pointer is optional: Unity 2021.3+ doesn't export it, and
    // MethodInfo->methodPointer is read directly instead.
    if (!r.resolved || r.class_get_methods == nullptr) {
        return out;
    }

    Il2CppDomain* domain = GetDomain();
    if (domain == nullptr) return out;
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return out;

    // Scan all matching overloads and surface ambiguity rather than silently
    // returning the first overload.
    const MethodInfo* match = nullptr;
    std::size_t matchCount = 0;
    void* iter = nullptr;
    for (;;) {
        const MethodInfo* m = SehNextMethod(r.class_get_methods, klass, &iter);
        if (m == nullptr) break;
        const char* n = (r.method_get_name != nullptr) ? SehMethodName(r.method_get_name, m) : nullptr;
        if (n != nullptr && methodName == n) {
            if (match == nullptr) match = m;
            ++matchCount;
        }
    }
    out.matchCount = matchCount;
    out.ambiguous  = (matchCount > 1u);
    if (match == nullptr) return out;

    out.name  = methodName;
    out.token = (r.method_get_token != nullptr) ? SehMethodToken(r.method_get_token, match) : 0u;
    if (out.ambiguous) return out;
    out.address = ReadMethodPointer(match);
    out.ok = (out.address != nullptr);
    return out;
}

std::vector<MethodSignatureEntry> EnumerateMethodSignatures(Il2CppClass* klass) {
    std::vector<MethodSignatureEntry> out;
    if (klass == nullptr) return out;

    const auto& r = GetResolver();
    if (!r.resolved || r.class_get_methods == nullptr) return out;

    Il2CppDomain* domain = GetDomain();
    if (domain == nullptr) return out;
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return out;

    void* iter = nullptr;
    for (;;) {
        const MethodInfo* m = SehNextMethod(r.class_get_methods, klass, &iter);
        if (m == nullptr) break;

        MethodSignatureEntry me;
        if (r.method_get_name != nullptr) {
            const char* n = SehMethodName(r.method_get_name, m);
            if (n != nullptr) me.name = n;
        }
        if (r.method_get_token != nullptr) {
            me.token = SehMethodToken(r.method_get_token, m);
        }
        if (r.method_get_flags != nullptr) {
            std::uint32_t iflags = 0;
            me.flags = SehMethodFlags(r.method_get_flags, m, &iflags);
        }
        me.pointer = ReadMethodPointer(m);

        // Pull paramTypes when the resolver has the param accessors bound.
        // Missing on Unity 2018 builds where the export wasn't present —
        // callers degrade to humanSuffix = "noargs" (correct only for
        // 0-arg methods; ambiguous for overloads).
        std::uint32_t paramCount = 0;
        if (r.method_get_param_count != nullptr) {
            paramCount = SehParamCount(r.method_get_param_count, m);
        }
        if (paramCount > 0 && r.method_get_param != nullptr) {
            me.paramTypes.reserve(paramCount);
            for (std::uint32_t i = 0; i < paramCount; ++i) {
                const Il2CppType* pt = SehParamType(r.method_get_param, m, i);
                me.paramTypes.push_back(pt ? TypeName(pt) : std::string{});
            }
        }
        me.humanSuffix = Shared::MakeHumanSuffix(me.paramTypes);

        out.push_back(std::move(me));
    }
    return out;
}

}  // namespace Discrete::IL2CPP
