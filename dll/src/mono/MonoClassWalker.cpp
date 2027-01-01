// MonoClassWalker.cpp — implementation.

#include "MonoClassWalker.h"
#include "../shared/ExportHelpers.h"

#include "../shared/AddressBounds.h"
#include "../shared/InstanceClassCheck.h"
#include "../shared/Logger.h"
#include "../shared/MagicStrings.h"
#include "../shared/ManagedLayout.h"
#include "../shared/ManagedString.h"
#include "../shared/Memory.h"
#include "../shared/RuntimeHealth.h"
#include "../shared/SehFilter.h"
#include "MonoDomain.h"
#include "MonoGenericGuard.h"
#include "MonoMethodCompiler.h"
#include "MonoResolver.h"
#include "MonoThreadAttach.h"
#include "MonoTypeParser.h"
#include "MonoVtableFilter.h"

#include <windows.h>

namespace Discrete::Mono {

namespace {

const char* SafeStr(const char* s) { return s ? s : ""; }

#pragma warning(push)
#pragma warning(disable: 4509)
template <typename R, typename A>
R SehCall(R (*fn)(A), A arg) {
    __try { return fn(arg); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return R{}; }
}
MonoClass* SehNesting(fn_class_get_nesting_type fn, MonoClass* k) {
    __try { return fn(k); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
MonoClass* SehNextNested(fn_class_get_nested_types fn, MonoClass* k, void** iter) {
    __try { return fn(k, iter); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("mono_class_get_nested_types", GetExceptionCode());
        return nullptr;
    }
}
std::uint32_t SehMethodFlags(fn_method_get_flags fn, MonoMethod* m, std::uint32_t* iflags) {
    __try { return fn(m, iflags); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0u; }
}
#pragma warning(pop)

// Fill a ClassEntry. Nested classes are surfaced as `Outer/Inner` so
// FindClass can round-trip them via mono_class_get_nested_types. Namespace
// is taken from the outermost class — Mono only attaches a namespace there.
bool DescribeClass(MonoClass* klass, std::uint32_t token, ClassEntry& out) {
    if (klass == nullptr) return false;
    const auto& r = GetResolver();
    out.klass = klass;
    out.token = token;
    if (r.class_get_name == nullptr) return true;

    std::string leaf = SafeStr(SehCall(r.class_get_name, klass));

    MonoClass* cur = klass;
    MonoClass* outer = klass;
    if (r.class_get_nesting_type != nullptr) {
        for (int i = 0; i < 16; ++i) {
            MonoClass* n = SehNesting(r.class_get_nesting_type, cur);
            if (n == nullptr) break;
            std::string nm = SafeStr(SehCall(r.class_get_name, n));
            if (!nm.empty()) leaf = nm + "/" + leaf;
            outer = n;
            cur = n;
        }
    }
    out.name = std::move(leaf);
    if (r.class_get_namespace != nullptr) out.ns = SafeStr(SehCall(r.class_get_namespace, outer));
    return true;
}

// Search direct nested children of `outer` for a name match.
MonoClass* FindNestedByName(MonoClass* outer, const std::string& nestedName) {
    const auto& r = GetResolver();
    if (outer == nullptr || r.class_get_nested_types == nullptr || r.class_get_name == nullptr) {
        return nullptr;
    }
    void* iter = nullptr;
    for (;;) {
        MonoClass* k = SehNextNested(r.class_get_nested_types, outer, &iter);
        if (k == nullptr) return nullptr;
        const char* n = SehCall(r.class_get_name, k);
        if (n != nullptr && nestedName == n) return k;
    }
}

#pragma warning(push)
#pragma warning(disable: 4509)
// Each *_Seh helper wraps a single Mono call; SEH cannot cohabit a frame with
// destructors, so the helpers stay leaf-only.
const MonoTableInfo* SehGetTable(fn_image_get_table_info fn, MonoImage* img, int idx) {
    __try { return fn(img, idx); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
int SehGetRows(fn_table_info_get_rows fn, const MonoTableInfo* t) {
    __try { return fn(t); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return -1; }
}
MonoClass* SehClassGet(fn_class_get fn, MonoImage* img, std::uint32_t tok) {
    __try { return fn(img, tok); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("mono_class_get", GetExceptionCode());
        return nullptr;
    }
}
MonoClass* SehClassFromName(fn_class_from_name fn, MonoImage* img, const char* ns, const char* nm) {
    __try { return fn(img, ns, nm); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("mono_class_from_name", GetExceptionCode());
        return nullptr;
    }
}
MonoClass* SehParent(fn_class_get_parent fn, MonoClass* k) {
    __try { return fn(k); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
MonoClassField* SehNextField(fn_class_get_fields fn, MonoClass* k, void** iter) {
    unsigned long code = 0;
    __try { return fn(k, iter); }
    __except ((code = GetExceptionCode()),
              Seh::RuntimeCallExceptionFilter(code, GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("mono_class_get_fields", code);
        return nullptr;
    }
}
MonoMethod* SehNextMethod(fn_class_get_methods fn, MonoClass* k, void** iter) {
    __try { return fn(k, iter); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("mono_class_get_methods", GetExceptionCode());
        return nullptr;
    }
}
MonoClass* SehClassFromMonoType(fn_class_from_mono_type fn, MonoType* t) {
    __try { return fn(t); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("mono_class_from_mono_type", GetExceptionCode());
        return nullptr;
    }
}
int SehClassIsEnum(fn_class_is_enum fn, MonoClass* k) {
    __try { return fn(k); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
int SehClassIsValueType(fn_class_is_valuetype fn, MonoClass* k) {
    __try { return fn(k); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
MonoType* SehEnumBasetype(fn_class_enum_basetype fn, MonoClass* k) {
    __try { return fn(k); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
MonoClass* SehGetElementClass(fn_class_get_element_class fn, MonoClass* k) {
    __try { return fn(k); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
int SehClassValueSize(fn_class_value_size fn, MonoClass* k) {
    __try { std::uint32_t align = 0; return fn(k, &align); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
MonoClass* SehObjectGetClass(fn_object_get_class fn, MonoObject* o) {
    __try { return fn(o); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const char* SehClassNameProbe(fn_class_get_name fn, MonoClass* k) {
    __try { return fn(k); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
MonoVTable* SehVTable(fn_class_vtable fn, MonoDomain* d, MonoClass* k) {
    unsigned long code = 0;
    __try { return fn(d, k); }
    __except ((code = GetExceptionCode()),
              Seh::RuntimeCallExceptionFilter(code, GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("mono_class_vtable", code);
        return nullptr;
    }
}
void* SehStaticData(fn_vtable_get_static_data fn, MonoVTable* v) {
    __try { return fn(v); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
MonoImage* SehClassImageProbe(fn_class_get_image fn, MonoClass* k) {
    __try { return fn(k); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const char* SehImageNameProbe(fn_image_get_name fn, MonoImage* img) {
    __try { return fn(img); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
// Copy a NUL-terminated runtime name into a bounded local buffer under SEH so
// arbitrary garbage pointers never AV off mapped memory, then validate as
// printable ASCII or strict UTF-8 (allows CJK / Unicode obfuscated names
// while still rejecting control chars, invalid UTF-8, empty or unterminated
// garbage).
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

// Shared validity gate, assuming the Mono thread is ALREADY attached (caller
// holds a ThreadAttachGuard) so it never nests attach/detach. A genuine
// MonoClass has a sane type name AND belongs to an image whose own name is sane.
// A managed-heap object misread as a class derefs klass->image to garbage, which
// has no sane image name — the image round-trip is the discriminator a name check
// alone lacks. Image accessors absent (older runtime) → name-sanity stands alone.
bool KlassLooksValid_Attached(MonoClass* klass) {
    const auto& r = GetResolver();
    if (klass == nullptr || r.class_get_name == nullptr) return false;
    if (!SehNameLooksSane(SehClassNameProbe(r.class_get_name, klass))) return false;
    if (r.class_get_image != nullptr && r.image_get_name != nullptr) {
        MonoImage* img = SehClassImageProbe(r.class_get_image, klass);
        if (img == nullptr) return false;
        if (!SehNameLooksSane(SehImageNameProbe(r.image_get_name, img))) return false;
    }
    return true;
}

// The way to mono_class_vtable: it aborts the process on a class with an open type
// parameter. The caller holds a ThreadAttachGuard.
MonoVTable* CreateVTable_Attached(MonoDomain* domain, MonoClass* klass) {
    const auto& r = GetResolver();
    if (r.class_vtable == nullptr || IsOpenConstructedClass(klass)) return nullptr;
    return SehVTable(r.class_vtable, domain, klass);
}

// Assembly of a class. The caller holds a ThreadAttachGuard.
std::string AssemblyOf_Attached(MonoClass* klass) {
    const auto& r = GetResolver();
    if (klass == nullptr || r.class_get_image == nullptr || r.image_get_name == nullptr) return {};
    MonoImage* img = SehClassImageProbe(r.class_get_image, klass);
    const char* name = (img != nullptr) ? SehImageNameProbe(r.image_get_name, img) : nullptr;
    return SehNameLooksSane(name) ? std::string(name) : std::string{};
}

}  // namespace

MonoImage* ClassImage(MonoClass* klass) {
    const auto& r = GetResolver();
    return klass != nullptr && r.class_get_image != nullptr ? SehClassImageProbe(r.class_get_image, klass) : nullptr;
}

std::string ClassAssembly(MonoClass* klass) {
    const auto& r = GetResolver();
    MonoDomain* domain = (klass != nullptr && r.resolved) ? GetRootDomain() : nullptr;
    if (domain == nullptr) return {};
    ThreadAttachGuard guard(domain);
    return guard.Attached() ? AssemblyOf_Attached(klass) : std::string{};
}

std::vector<ClassEntry> EnumerateClasses(MonoImage* image) {
    std::vector<ClassEntry> out;
    if (image == nullptr) return out;

    const auto& r = GetResolver();
    if (!r.resolved || r.image_get_table_info == nullptr ||
        r.table_info_get_rows == nullptr || r.class_get == nullptr) {
        return out;
    }

    MonoDomain* domain = GetRootDomain();
    if (domain == nullptr) return out;

    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return out;

    const MonoTableInfo* table = SehGetTable(r.image_get_table_info, image, MonoTableTypedef);
    if (table == nullptr) {
        Discrete::Log::Write(MagicStrings::LogCategoryWalk,
            "EnumerateClasses: image_get_table_info returned null");
        return out;
    }
    int rows = SehGetRows(r.table_info_get_rows, table);
    if (rows <= 0) return out;

    out.reserve(static_cast<std::size_t>(rows));
    // Row 0 (token 0x02000001) is the synthetic <Module> class — skip it.
    for (int i = 1; i < rows; ++i) {
        std::uint32_t token = MonoTokenTypeDef | static_cast<std::uint32_t>(i + 1);
        MonoClass* klass = SehClassGet(r.class_get, image, token);
        ClassEntry entry;
        if (DescribeClass(klass, token, entry)) {
            out.push_back(std::move(entry));
        }
    }
    return out;
}

MonoClass* FindClass(MonoImage* image, const std::string& ns, const std::string& name) {
    if (image == nullptr || name.empty()) return nullptr;
    const auto& r = GetResolver();
    if (!r.resolved || r.class_from_name == nullptr) return nullptr;

    MonoDomain* domain = GetRootDomain();
    if (domain == nullptr) return nullptr;

    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return nullptr;

    // Fast path: simple top-level type.
    std::size_t slash = name.find('/');
    if (slash == std::string::npos) {
        MonoClass* k = SehClassFromName(r.class_from_name, image, ns.c_str(), name.c_str());
        if (k != nullptr) return k;

        // Nested-type fallback. A nested type's FQN comes across with a '.'
        // separator (e.g. "CharacterData.NonSerialized"), which callers split as
        // ns="CharacterData", name="NonSerialized". But "CharacterData" is the
        // ENCLOSING TYPE, not a namespace, so the direct lookup fails. Retry: treat
        // the last dot-segment of `ns` as the outer type (its own namespace = the
        // remaining head), resolve it, then find the nested `name` via
        // mono_class_get_nested_types. One level of nesting; failure-only, so
        // top-level lookups are unaffected.
        if (!ns.empty() && r.class_get_nested_types != nullptr) {
            std::size_t dot = ns.rfind('.');
            std::string nsHead   = (dot == std::string::npos) ? std::string() : ns.substr(0, dot);
            std::string outerName = (dot == std::string::npos) ? ns : ns.substr(dot + 1);
            MonoClass* outer = SehClassFromName(r.class_from_name, image, nsHead.c_str(), outerName.c_str());
            if (outer != nullptr) {
                MonoClass* nested = FindNestedByName(outer, name);
                if (nested != nullptr) return nested;
            }
        }
        return nullptr;
    }

    // Nested form: walk Outer/Mid/Inner via mono_class_get_nested_types.
    std::string outerName = name.substr(0, slash);
    MonoClass* cur = SehClassFromName(r.class_from_name, image, ns.c_str(), outerName.c_str());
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
    static ManagedString::StringIdentity identity(ManagedString::HeaderWord::VTable);
    identity.Resolve([] { return ::GetTickCount64(); }, [] {
        return reinterpret_cast<std::uintptr_t>(FindClass(FindImageByName("mscorlib"), "System", "String"));
    });
    return identity;
}

ClassInfoResult ReadClassInfo(MonoClass* klass, bool forceSetup) {
    ClassInfoResult result;
    if (klass == nullptr) return result;

    const auto& r = GetResolver();
    if (!r.resolved) return result;

    MonoDomain* domain = GetRootDomain();
    if (domain == nullptr) return result;

    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return result;

    // Defence-in-depth: never decode a pointer that doesn't look like a real
    // MonoClass. A garbage class (a managed-object pointer pulled from a field
    // slot, or a stale parent from class_get_parent) survives the per-accessor
    // SEH guards but AVs in the unbounded strlen that builds the name string
    // (DescribeClass below calls class_get_name RAW). Reuse the held guard.
    if (!KlassLooksValid_Attached(klass)) return result;

    DescribeClass(klass, 0, result.info.self);
    const bool maybeOpenGeneric = result.info.self.name.find('`') != std::string::npos;

    if (r.class_get_parent != nullptr) {
        if (MonoClass* parent = SehParent(r.class_get_parent, klass)) {
            DescribeClass(parent, 0, result.info.parent);
        }
    }

    // Collect this class's OWN fields. Wrapped in a lambda so it can run a
    // second time after a forced class setup (below). `mono_class_get_fields`
    // returns NOTHING for a class whose metadata hasn't been set up yet — a
    // class only ever reached via a field-type reference / Inspector drilldown
    // (never JIT-touched, e.g. the element class of a list field), which would
    // then show its inherited fields only. The find-instances path sets up its
    // target implicitly through `mono_class_vtable`.
    auto collectFields = [&]() {
        if (r.class_get_fields == nullptr) return;
        void* iter = nullptr;
        for (;;) {
            MonoClassField* f = SehNextField(r.class_get_fields, klass, &iter);
            if (f == nullptr) break;
            FieldEntry fe;
            if (r.field_get_name != nullptr)   fe.name = SafeStr(SehCall(r.field_get_name, f));
            if (r.field_get_offset != nullptr) fe.offset = Discrete::ManagedLayout::NormalizeFieldOffset32(SehCall(r.field_get_offset, f));
            if (r.field_get_flags != nullptr)  fe.flags = SehCall(r.field_get_flags, f);
            MonoType* ft = (r.field_get_type != nullptr) ? SehCall(r.field_get_type, f) : nullptr;
            if (ft != nullptr) fe.typeName = TypeName(ft);
            // Field-class introspection — drives the inspector's classifier.
            // Skipped for STATIC fields (they're filtered out at emit time
            // anyway) and when the runtime export isn't available. Without
            // class_from_mono_type we can't bridge MonoType*→MonoClass*, so
            // is_enum / is_value_type stay false and the UI keeps its old
            // best-effort behaviour.
            if (ft != nullptr && r.class_from_mono_type != nullptr) {
                MonoClass* fc = SehClassFromMonoType(r.class_from_mono_type, ft);
                if (fc != nullptr) {
                    if (r.class_is_valuetype != nullptr) {
                        fe.isValueType = SehClassIsValueType(r.class_is_valuetype, fc) != 0;
                    }
                    if (r.class_is_enum != nullptr) {
                        fe.isEnum = SehClassIsEnum(r.class_is_enum, fc) != 0;
                    }
                    auto nameEnum = [&fe](MonoClass* target) {
                        ClassEntry e;
                        if (!KlassLooksValid_Attached(target) || !DescribeClass(target, 0, e)) return;
                        fe.enumAssembly = AssemblyOf_Attached(target);
                        fe.enumNs       = std::move(e.ns);
                        fe.enumName     = std::move(e.name);
                    };
                    // Not a static: each literal of an enum is of that enum itself.
                    if (fe.isEnum && (fe.flags & 0x10u) == 0) nameEnum(fc);
                    if (fe.isEnum && r.class_enum_basetype != nullptr) {
                        MonoType* base = SehEnumBasetype(r.class_enum_basetype, fc);
                        if (base != nullptr) fe.underlyingTypeName = TypeName(base);
                    }
                    // Remember the field's runtime class for inline value-type
                    // STRUCT fields (not enums) so the decode paths can recurse
                    // into the struct's members by class pointer (exact,
                    // nested-type-safe). Primitives also match isValueType but the
                    // decode-site gate excludes them (they decode to a scalar
                    // value, never a bare pointer).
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
                        MonoClass* ec = SehGetElementClass(r.class_get_element_class, fc);
                        // GUARD: mono_class_get_element_class returns `fc` itself for non-arrays.
                        if (ec != nullptr && ec != fc) {
                            const bool eIsVt = SehClassIsValueType(r.class_is_valuetype, ec) != 0;
                            fe.arrayElemIsValueType = eIsVt;
                            if (!eIsVt) {
                                fe.arrayElemLayoutKnown = true;
                                fe.arrayElemSize = Discrete::ManagedLayout::kPointerSize;
                            } else {
                                if (r.class_is_enum != nullptr) {
                                    fe.arrayElemIsEnum = SehClassIsEnum(r.class_is_enum, ec) != 0;
                                    if (fe.arrayElemIsEnum) nameEnum(ec);
                                }
                                if (fe.arrayElemIsEnum && r.class_enum_basetype != nullptr) {
                                    MonoType* ebase = SehEnumBasetype(r.class_enum_basetype, ec);
                                    if (ebase != nullptr) fe.arrayElemUnderlyingTypeName = TypeName(ebase);
                                }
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
    };
    collectFields();

    // One-shot force-setup: if the class reported NO own fields, resolve it via
    // a SINGLE mono_class_vtable(rootDomain, klass). This sets up the field table
    // so the retry sees the real fields. Only fires on the rare empty-field case,
    // so already-set-up classes pay nothing.
    //
    // GATED on forceSetup: mono_class_vtable from the worker thread can deadlock
    // the BDWGC GC. One call for a single-class drilldown is safe; a bulk metadata
    // scan hits thousands of never-set-up classes, each one a roll of the dice, so
    // bulk scanners pass false.
    if (forceSetup && result.info.fields.empty() && r.class_vtable != nullptr) {
        if (CreateVTable_Attached(domain, klass) != nullptr) {
            collectFields();
        }
    }

    if (maybeOpenGeneric) result.info.layoutOpen = IsOpenLayout(klass);

    if (!maybeOpenGeneric && !result.info.fields.empty()
        && r.class_is_valuetype != nullptr && r.class_value_size != nullptr
        && SehClassIsValueType(r.class_is_valuetype, klass) != 0) {
        result.info.valueSize = Discrete::ExportHelpers::PlausibleValueSize(
            SehClassValueSize(r.class_value_size, klass));
    }

    if (r.class_get_methods != nullptr) {
        void* iter = nullptr;
        for (;;) {
            MonoMethod* m = SehNextMethod(r.class_get_methods, klass, &iter);
            if (m == nullptr) break;
            MethodEntry me;
            if (r.method_get_name != nullptr)  me.name = SafeStr(SehCall(r.method_get_name, m));
            if (r.method_get_token != nullptr) me.token = SehCall(r.method_get_token, m);
            if (r.method_get_flags != nullptr) {
                std::uint32_t iflags = 0;
                me.flags = SehMethodFlags(r.method_get_flags, m, &iflags);
            }
            result.info.methods.push_back(std::move(me));
        }
    }

    result.ok = true;
    return result;
}

MonoClass* ClassOfObject(std::uintptr_t objPtr) {
    if (objPtr == 0) return nullptr;
    const auto& r = GetResolver();
    if (!r.resolved || r.object_get_class == nullptr) return nullptr;
    return SehObjectGetClass(r.object_get_class, reinterpret_cast<MonoObject*>(objPtr));
}

std::string ClassLeafName(MonoClass* klass) {
    const auto& r = GetResolver();
    if (klass == nullptr || r.class_get_name == nullptr) return {};
    return SafeStr(SehCall(r.class_get_name, klass));
}

std::string ClassNamespace(MonoClass* klass) {
    const auto& r = GetResolver();
    if (klass == nullptr || r.class_get_namespace == nullptr) return {};
    return SafeStr(SehCall(r.class_get_namespace, klass));
}

bool ClassIsValueType(MonoClass* klass) {
    const auto& r = GetResolver();
    return klass != nullptr && r.class_is_valuetype != nullptr &&
           SehClassIsValueType(r.class_is_valuetype, klass) != 0;
}

bool ClassDerivesFrom(MonoClass* klass, const std::string& ns, const std::string& name) {
    const auto& r = GetResolver();
    MonoDomain* domain = GetRootDomain();
    if (klass == nullptr || domain == nullptr || r.class_get_parent == nullptr) return false;
    ThreadAttachGuard guard(domain);
    return guard.Attached() && Shared::DerivesFrom(klass, ns, name,
        [&](MonoClass* k) { return SehParent(r.class_get_parent, k); },
        [](MonoClass* k) { return std::make_pair(ClassNamespace(k), ClassLeafName(k)); });
}

bool IsObjectOfClass(std::uintptr_t address, MonoClass* klass) {
    return klass != nullptr && MonoInstanceCheck(reinterpret_cast<std::uintptr_t>(klass))
        .IsLive(address, [](std::uintptr_t from, void* dst, std::size_t n) {
            return Memory::SafeReadBytes(reinterpret_cast<const void*>(from), dst, n);
        });
}

MonoVTable* ClassVTable(MonoClass* klass, std::string* error) {
    MonoDomain* domain = GetRootDomain();
    if (klass == nullptr || domain == nullptr) return nullptr;
    MonoVTable* vt = CreateVTable_Attached(domain, klass);
    if (vt == nullptr && error != nullptr) {
        *error = IsOpenConstructedClass(klass)
            ? "open generic class: it has no vtable and no instances of its own until its type "
              "parameters are filled in"
            : "mono_class_vtable returned null";
    }
    return vt;
}

bool ProbeKlassValid(MonoClass* klass) {
    if (klass == nullptr) return false;
    const auto& r = GetResolver();
    if (!r.resolved || r.class_get_name == nullptr) return false;
    MonoDomain* domain = GetRootDomain();
    if (domain == nullptr) return false;
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return false;
    return KlassLooksValid_Attached(klass);
}

StaticFieldAddress ResolveStaticFieldAddress(MonoClass* klass, const std::string& fieldName) {
    StaticFieldAddress out;
    if (klass == nullptr || fieldName.empty()) return out;

    const auto& r = GetResolver();
    if (!r.resolved || r.class_vtable == nullptr || r.vtable_get_static_data == nullptr ||
        r.class_get_fields == nullptr) {
        return out;
    }

    MonoDomain* domain = GetRootDomain();
    if (domain == nullptr) return out;

    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return out;

    // Find the field by name first; we need its offset and type before touching the vtable.
    MonoClassField* match = nullptr;
    void* iter = nullptr;
    for (;;) {
        MonoClassField* f = SehNextField(r.class_get_fields, klass, &iter);
        if (f == nullptr) break;
        const char* n = (r.field_get_name != nullptr) ? SehCall(r.field_get_name, f) : nullptr;
        if (n != nullptr && fieldName == n) { match = f; break; }
    }
    if (match == nullptr) return out;

    MonoType* matchType = (r.field_get_type != nullptr) ? SehCall(r.field_get_type, match) : nullptr;
    out.typeName = (matchType != nullptr) ? TypeName(matchType) : std::string{};

    MonoVTable* vt = nullptr;
    const auto storage = Discrete::ManagedLayout::ResolveStaticStorage(
        [&]() {
            Discrete::ManagedLayout::StaticFieldFacts facts;
            if (r.field_get_flags != nullptr) facts.flags = SehCall(r.field_get_flags, match);
            if (r.field_get_offset != nullptr) {
                facts.offset = Discrete::ManagedLayout::NormalizeFieldOffset32(
                    SehCall(r.field_get_offset, match));
            }
            return facts;
        },
        [&]() {
            vt = CreateVTable_Attached(domain, klass);
            return vt != nullptr;
        });
    out.flags  = storage.facts.flags;
    out.offset = storage.facts.offset;
    if (storage.kind != Discrete::ManagedLayout::StaticFieldStorageKind::Regular) {
        out.reason = Discrete::ManagedLayout::StaticFieldStorageReason(storage.kind);
        Discrete::Log::Write(MagicStrings::LogCategoryWalk,
            std::string("ResolveStaticFieldAddress: rejected (") + out.reason + ")");
        return out;
    }
    if (vt == nullptr) {
        out.reason = IsOpenConstructedClass(klass) ? "open_generic" : "vtable_null";
        Discrete::Log::Write(MagicStrings::LogCategoryWalk,
            "ResolveStaticFieldAddress: no vtable (" + out.reason + ")");
        return out;
    }
    void* base = SehStaticData(r.vtable_get_static_data, vt);
    if (base == nullptr) {
        out.reason = "static_data_null";
        Discrete::Log::Write(MagicStrings::LogCategoryWalk,
            "ResolveStaticFieldAddress: vtable_get_static_field_data returned null");
        return out;
    }

    out.ok       = true;
    out.address  = static_cast<std::uint8_t*>(base) + static_cast<std::size_t>(out.offset);
    return out;
}

// A class's static storage base: vtable + static_data once per class. Per-field
// addresses are base + f.offset.
void* ResolveStaticBaseAddress(MonoClass* klass) {
    if (klass == nullptr) return nullptr;
    const auto& r = GetResolver();
    if (!r.resolved || r.class_vtable == nullptr || r.vtable_get_static_data == nullptr) {
        return nullptr;
    }
    MonoDomain* domain = GetRootDomain();
    if (domain == nullptr) return nullptr;

    // Caller is expected to hold a ThreadAttachGuard (reentrant guard
    // turns this into a no-op when nested under the snapshot's outer
    // guard). We still open a fallback guard here so direct callers
    // outside the snapshot path stay correct.
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return nullptr;

    MonoVTable* vt = CreateVTable_Attached(domain, klass);
    if (vt == nullptr) return nullptr;
    return SehStaticData(r.vtable_get_static_data, vt);
}

CompiledMethodAddress CompileMethodByName(MonoClass* klass, const std::string& methodName) {
    CompiledMethodAddress out;
    if (klass == nullptr || methodName.empty()) return out;

    const auto& r = GetResolver();
    if (!r.resolved || r.class_get_methods == nullptr || r.compile_method == nullptr) {
        out.reason = "mono runtime not resolved";
        return out;
    }

    MonoDomain* domain = GetRootDomain();
    if (domain == nullptr) {
        out.reason = "no mono root domain";
        return out;
    }

    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) {
        out.reason = "mono_thread_attach failed";
        return out;
    }

    // Scan all overloads first so an ambiguous lookup is detected BEFORE
    // compiling, which has side effects.
    MonoMethod* match = nullptr;
    std::size_t matchCount = 0;
    void* iter = nullptr;
    for (;;) {
        MonoMethod* m = SehNextMethod(r.class_get_methods, klass, &iter);
        if (m == nullptr) break;
        const char* n = (r.method_get_name != nullptr) ? SehCall(r.method_get_name, m) : nullptr;
        if (n != nullptr && methodName == n) {
            if (match == nullptr) match = m;
            ++matchCount;
        }
    }
    // A fault ends the enumeration the way the last method does.
    if (RuntimeHealth::HasFaulted()) {
        out.reason = RuntimeHealth::FormatReason();
        return out;
    }
    out.matchCount = matchCount;
    out.ambiguous  = (matchCount > 1u);
    if (match == nullptr) return out;

    out.name  = methodName;
    out.token = (r.method_get_token != nullptr) ? SehCall(r.method_get_token, match) : 0u;
    if (out.ambiguous) {
        Discrete::Log::Write(MagicStrings::LogCategoryWalk,
            "CompileMethodByName: ambiguous method '" + methodName + "' (" +
            std::to_string(matchCount) + " overloads) — skipped JIT");
        return out;
    }

    CompileOutcome compiled = CompileMethod_Attached(klass, match);
    if (compiled.address == nullptr) {
        Discrete::Log::Write(MagicStrings::LogCategoryWalk,
            "CompileMethodByName: no code for '" + methodName + "': " + compiled.reason);
        out.reason = std::move(compiled.reason);
        return out;
    }
    out.address = compiled.address;
    out.ok = true;
    return out;
}

namespace {
#pragma warning(push)
#pragma warning(disable: 4509)
const char* SehFieldData(fn_field_get_data fn, MonoClassField* f) {
    __try { return fn(f); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
#pragma warning(pop)
}  // namespace

std::vector<LiteralFieldEntry> EnumerateLiteralFields(MonoClass* klass) {
    std::vector<LiteralFieldEntry> out;
    if (klass == nullptr) return out;

    const auto& r = GetResolver();
    if (!r.resolved || r.class_get_fields == nullptr) return out;
    if (r.field_get_data == nullptr) return out;  // optional export missing

    MonoDomain* domain = GetRootDomain();
    if (domain == nullptr) return out;

    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return out;

    void* iter = nullptr;
    for (;;) {
        MonoClassField* f = SehNextField(r.class_get_fields, klass, &iter);
        if (f == nullptr) break;
        std::uint32_t flags = (r.field_get_flags != nullptr) ? SehCall(r.field_get_flags, f) : 0u;
        // FIELD_ATTRIBUTE_LITERAL = 0x40 (ECMA-335 §II.23.1.5).
        if (!(flags & 0x40u)) continue;

        LiteralFieldEntry e;
        if (r.field_get_name != nullptr)  e.name     = SafeStr(SehCall(r.field_get_name, f));
        if (r.field_get_type != nullptr) {
            if (MonoType* ft = SehCall(r.field_get_type, f)) e.typeName = TypeName(ft);
        }
        e.data = SehFieldData(r.field_get_data, f);
        if (e.name.empty()) continue;
        out.push_back(std::move(e));
    }
    return out;
}

}  // namespace Discrete::Mono
