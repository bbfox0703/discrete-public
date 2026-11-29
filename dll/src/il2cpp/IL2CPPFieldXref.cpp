// IL2CPPFieldXref.cpp — findFieldReferences for IL2CPP. The paths and their
// limits are described in IL2CPPFieldXref.h.

#include "IL2CPPFieldXref.h"

#include "IL2CPPChainDetector.h"
#include "IL2CPPFieldXrefScan.h"
#include "IL2CPPClassPointerScanner.h"
#include "IL2CPPClassWalker.h"
#include "IL2CPPDomain.h"
#include "IL2CPPLazyInitSlotScanner.h"
#include "IL2CPPResolver.h"
#include "IL2CPPStaticFieldsOffset.h"
#include "IL2CPPThreadAttach.h"
#include "IL2CPPTypeParser.h"
#include "../shared/FieldXrefHelpers.h"
#include "../shared/Logger.h"
#include "../shared/MagicStrings.h"
#include "../shared/ManagedLayout.h"
#include "../shared/Memory.h"
#include "../shared/RuntimeHealth.h"
#include "../shared/ScanCancel.h"
#include "../shared/SehFilter.h"
#include "../shared/ModuleHelper.h"

#include <windows.h>

#include <algorithm>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <unordered_set>

namespace Discrete::IL2CPP {

namespace {

// Classify a primary opcode by access direction.
//   0x8B  MOV r, r/m   → "read"
//   0x8D  LEA r, m     → "read"
//   0x89  MOV r/m, r   → "write"
const char* OpcodeKind(std::uint8_t op) noexcept {
    switch (op) {
        case 0x8B: return "read";
        case 0x8D: return "read";
        case 0x89: return "write";
        default:   return "";
    }
}

// One entry in the per-image method-pointer index. Sorted by `address` so
// `std::upper_bound` recovers the enclosing method for any IP.
struct MethodIndexEntry {
    std::uintptr_t address;
    Il2CppClass*   klass = nullptr;  // pointer identity for nested-class match
    std::string    ns;
    std::string    className;
    std::string    methodName;
    std::uint32_t  methodToken;
    std::uint32_t  methodFlags;
    bool           isMethodStatic;
};

#pragma warning(push)
#pragma warning(disable: 4509)
const MethodInfo* SehNextMethod(fn_class_get_methods fn, Il2CppClass* k, void** iter) {
    __try { return fn(k, iter); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("il2cpp_class_get_methods", GetExceptionCode());
        return nullptr;
    }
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
void* SehStaticData(fn_class_get_static_data fn, Il2CppClass* k) {
    __try { return fn(k); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
void* SehMethodPtr(fn_method_get_pointer fn, const MethodInfo* m) {
    __try { return fn(m); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
void* SehMethodPtrFromStruct(const MethodInfo* m) {
    __try { return *reinterpret_cast<void* const*>(m); }
    __except (Seh::MemoryAccessExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
std::uint32_t SehMethodFlags(fn_method_get_flags fn, const MethodInfo* m, std::uint32_t* iflags) {
    __try { return fn(m, iflags); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0u; }
}
std::uint32_t SehMethodToken(fn_method_get_token fn, const MethodInfo* m) {
    __try { return fn(m); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0u; }
}
const char* SehMethodName(fn_method_get_name fn, const MethodInfo* m) {
    __try { return fn(m); } __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
bool SehClassIsValueType(fn_class_is_valuetype fn, Il2CppClass* k) {
    __try { return (fn(k) & 0xFF) != 0; }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return false; }
}
Il2CppClass* SehClassGetParent(fn_class_get_parent fn, Il2CppClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const char* SehClassName(fn_class_get_name fn, Il2CppClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const char* SehClassNs(fn_class_get_namespace fn, Il2CppClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const char* SehFieldName(fn_field_get_name fn, FieldInfo* f) {
    __try { return fn(f); }
    __except (Seh::MemoryAccessExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
bool SehFieldOffset(fn_field_get_offset fn, FieldInfo* f, std::size_t* out) {
    __try { *out = fn(f); return true; }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return false; }
}
bool SehFieldFlags(fn_field_get_flags fn, FieldInfo* f, std::uint32_t* out) {
    __try { *out = static_cast<std::uint32_t>(fn(f)); return true; }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return false; }
}
const Il2CppType* SehFieldType(fn_field_get_type fn, FieldInfo* f) {
    __try { return fn(f); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
#pragma warning(pop)

bool IsValueTypeClass(Il2CppClass* k) {
    if (k == nullptr) return false;
    const auto& r = GetResolver();
    if (r.class_is_valuetype != nullptr) {
        return SehClassIsValueType(r.class_is_valuetype, k);
    }
    if (r.class_get_parent != nullptr && r.class_get_name != nullptr) {
        Il2CppClass* parent = SehClassGetParent(r.class_get_parent, k);
        if (parent != nullptr) {
            const char* pName = SehClassName(r.class_get_name, parent);
            const char* pNs   = r.class_get_namespace ? SehClassNs(r.class_get_namespace, parent) : nullptr;
            if (pName != nullptr && pNs != nullptr && std::strcmp(pNs, "System") == 0 &&
                (std::strcmp(pName, "ValueType") == 0 || std::strcmp(pName, "Enum") == 0)) {
                return true;
            }
        }
    }
    return false;
}

// The unwind entry covering `ip`, with the primary entry of its function as
// the owner (see FieldXref::FunctionFragment).
bool LookupFunctionFragment(std::uintptr_t ip, FieldXref::FunctionFragment& out) noexcept {
#if defined(_M_AMD64)
    DWORD64 imageBase = 0;
    PRUNTIME_FUNCTION rf = ::RtlLookupFunctionEntry(
        static_cast<DWORD64>(ip), &imageBase, nullptr);
    if (rf == nullptr || imageBase == 0) return false;

    FieldXref::RuntimeFunctionEntry entry;
    if (!Memory::SafeReadBytes(rf, &entry, sizeof(entry))) return false;
    const auto base = static_cast<std::uintptr_t>(imageBase);
    out.begin = base + entry.beginRva;
    out.end   = base + entry.endRva;
    if (ip < out.begin || ip >= out.end) {
        // The OS already followed an indirect table entry: it returns the
        // function that owns `ip`, whose own range lies elsewhere.
        out.begin = ip;
        out.end   = ip + 1u;
    }

    auto read = [base](std::uint32_t rva, void* dst, std::size_t size) {
        return Memory::SafeReadBytes(reinterpret_cast<const void*>(base + rva), dst, size);
    };
    FieldXref::RuntimeFunctionEntry primary;
    // An unreadable chain leaves the fragment itself as owner, so the hit is
    // rejected unless it really opens a method.
    if (!FieldXref::ResolvePrimaryFunction(entry, read, primary)) primary = entry;
    out.owner = base + primary.beginRva;
    return true;
#else
    (void)ip; (void)out;
    return false;
#endif
}

void* ReadMethodPointer(const MethodInfo* m) {
    if (m == nullptr) return nullptr;
    const auto& r = GetResolver();
    if (r.method_get_pointer != nullptr) {
        if (void* p = SehMethodPtr(r.method_get_pointer, m)) return p;
    }
    return SehMethodPtrFromStruct(m);
}

// Walk every class in `image` and accumulate a sorted method-pointer
// index. Out-parameter receives the total methods walked (drives the
// `scanned_methods` response field).
OwnMemory::Vector<MethodIndexEntry> BuildMethodIndex(const Il2CppImage* image,
                                                std::size_t* outMethodCount) {
    OwnMemory::Vector<MethodIndexEntry> idx;
    if (outMethodCount != nullptr) *outMethodCount = 0;
    if (image == nullptr) return idx;

    const auto& r = GetResolver();
    if (r.class_get_methods == nullptr) return idx;

    auto classes = EnumerateClasses(image);
    idx.reserve(classes.size() * 8);
    for (const auto& ce : classes) {
        if (ce.klass == nullptr) continue;

        void* iter = nullptr;
        for (;;) {
            const MethodInfo* m = SehNextMethod(r.class_get_methods, ce.klass, &iter);
            if (m == nullptr) break;
            if (outMethodCount != nullptr) ++(*outMethodCount);

            void* p = ReadMethodPointer(m);
            if (p == nullptr) continue;
            MethodIndexEntry e;
            e.address     = reinterpret_cast<std::uintptr_t>(p);
            e.klass       = ce.klass;
            e.ns          = ce.ns;
            e.className   = ce.name;
            if (r.method_get_name != nullptr) {
                if (const char* mn = SehMethodName(r.method_get_name, m)) e.methodName = mn;
            }
            if (r.method_get_token != nullptr) {
                e.methodToken = SehMethodToken(r.method_get_token, m);
            }
            std::uint32_t iflags = 0;
            if (r.method_get_flags != nullptr) {
                e.methodFlags = SehMethodFlags(r.method_get_flags, m, &iflags);
                e.isMethodStatic = (e.methodFlags & 0x10u) != 0;
            }
            idx.push_back(std::move(e));
        }
    }

    std::sort(idx.begin(), idx.end(),
              [](const MethodIndexEntry& a, const MethodIndexEntry& b) {
                  return a.address < b.address;
              });
    return idx;
}

const MethodIndexEntry* FindEnclosing(const OwnMemory::Vector<MethodIndexEntry>& idx,
                                       std::uintptr_t ip) {
    return FieldXref::FindEnclosingMethodExact(idx, ip, LookupFunctionFragment);
}

struct ResolvedStaticField {
    Il2CppClass*   klass       = nullptr;
    void*          address     = nullptr;
    std::size_t    offset      = 0;
    std::string    typeName;
    std::uint32_t  flags       = 0;
    bool           isStatic    = false;
    bool           isValueType = false;
    std::string    error;
};

// Storage facts of the matched field. A failed read becomes `out.error`: a
// defaulted offset or flag word would silently point the scan at another field.
void ReadTargetField(FieldInfo* f, ResolvedStaticField& out) {
    const auto& r = GetResolver();
    if (r.field_get_offset != nullptr && !SehFieldOffset(r.field_get_offset, f, &out.offset)) {
        out.error = "il2cpp_field_get_offset faulted on the target field";
        return;
    }
    if (r.field_get_flags != nullptr && !SehFieldFlags(r.field_get_flags, f, &out.flags)) {
        out.error = "il2cpp_field_get_flags faulted on the target field";
        return;
    }
    out.isStatic = (out.flags & 0x10u) != 0;  // FieldAttributes::Static
    if (r.field_get_type != nullptr) {
        if (const Il2CppType* ft = SehFieldType(r.field_get_type, f)) out.typeName = TypeName(ft);
    }
}

ResolvedStaticField ResolveStaticField(const Il2CppImage* image,
                                       const std::string& ns,
                                       const std::string& className,
                                       const std::string& fieldName) {
    ResolvedStaticField out;

    out.klass = FindClass(image, ns, className);
    if (out.klass == nullptr) {
        out.error = "class not found: " + (ns.empty() ? className : ns + "." + className);
        return out;
    }

    const auto& r = GetResolver();
    if (r.class_get_static_data == nullptr) {
        out.error = "il2cpp_class_get_static_data unbound";
        return out;
    }
    if (r.class_get_fields == nullptr || r.field_get_name == nullptr) {
        out.error = "il2cpp runtime missing field iteration exports";
        return out;
    }

    void* iter = nullptr;
    FieldInfo* targetField = nullptr;
    for (;;) {
        FieldInfo* f = SehNextField(r.class_get_fields, out.klass, &iter);
        if (f == nullptr) break;
        const char* name = SehFieldName(r.field_get_name, f);
        if (name == nullptr) continue;
        if (fieldName == name) {
            targetField = f;
            ReadTargetField(f, out);
            break;
        }
    }
    if (targetField == nullptr) {
        out.error = "field not found: " + fieldName;
        return out;
    }
    if (!out.error.empty()) return out;
    if (!out.isStatic) {
        out.error = "field references for instance fields not supported on IL2CPP backend in v1";
        return out;
    }
    // FieldAttributes::Literal (0x40) — `const` fields and enum members.
    // The C# compiler inlines literals as `ldc.i4`/`ldc.r4`/etc. with the
    // value baked into the call site, so no `ldsfld <token>` IL op is ever
    // emitted (Mono path) and no `mov reg, [rip+static_addr]` is ever
    // emitted (IL2CPP path) — the field's metadata token never appears in
    // executable code. IL2CPP additionally returns NULL from
    // class_get_static_data for enum-only classes because there's no real
    // static storage block to allocate. Either way, Phase 28 v1 cannot
    // find references to literal fields; surface the limit clearly so the
    // user knows it's a semantic constraint, not a backend bug.
    if ((out.flags & 0x40u) != 0) {
        out.error =
            "literal const field (or enum member) — the C# compiler inlines "
            "the value at every use site (`ldc.i4 <value>` etc.), so the "
            "field's metadata token never appears in IL or native code and "
            "there's nothing for Phase 28 to match against. "
            "This is a semantic limitation of inlined constants, not a "
            "backend bug.";
        return out;
    }
    if (Discrete::ManagedLayout::NormalizeFieldOffset32(out.offset) < 0) {
        out.error =
            "thread-static field ([ThreadStatic]) — stored per thread in TLS "
            "rather than in the class's shared static_fields block (offset=-1), "
            "so there is no single static address for Phase 28 to scan.";
        return out;
    }
    void* staticBase = SehStaticData(r.class_get_static_data, out.klass);
    if (staticBase == nullptr) {
        // Non-literal static field whose declaring class hasn't allocated
        // a static-storage block. Two common causes: (1) the class hasn't
        // been initialized yet (IL2CPP allocates lazily on first access —
        // try touching a static method or reading another static field
        // first), (2) the class is a generic open type whose per-
        // instantiation storage hasn't been requested.
        out.error =
            "il2cpp_class_get_static_data returned null — the declaring "
            "class has no allocated static storage block. Either the "
            "class hasn't been initialised at runtime yet (try invoking "
            "any of its static methods from CE / the Methods tab first), "
            "or it's a generic open type without active instantiations. "
            "Phase 28 v1 doesn't force class init.";
        return out;
    }
    out.address = static_cast<std::uint8_t*>(staticBase) + out.offset;
    return out;
}

// Phase 28b instance path — resolve an INSTANCE field's class + offset.
// Mirrors ResolveStaticField's field-iteration prefix but does NOT touch
// static storage (no class_get_static_data) and rejects STATIC fields
// (the caller routes those to ResolveStaticField). `out.offset` is the
// field's offset within the Il2CppObject INCLUDING the object header — the
// exact value the AOT codegen encodes as the disp in `mov reg, [base+disp]`,
// so it can be compared directly against a decoded memory operand's
// displacement. `out.address` stays null (no single storage address for an
// instance field — it lives per-object on the GC heap).
ResolvedStaticField ResolveInstanceField(const Il2CppImage* image,
                                         const std::string& ns,
                                         const std::string& className,
                                         const std::string& fieldName) {
    ResolvedStaticField out;

    out.klass = FindClass(image, ns, className);
    if (out.klass == nullptr) {
        out.error = "class not found: " + (ns.empty() ? className : ns + "." + className);
        return out;
    }

    const auto& r = GetResolver();
    if (r.class_get_fields == nullptr || r.field_get_name == nullptr) {
        out.error = "il2cpp runtime missing field iteration exports";
        return out;
    }

    void* iter = nullptr;
    FieldInfo* targetField = nullptr;
    for (;;) {
        FieldInfo* f = SehNextField(r.class_get_fields, out.klass, &iter);
        if (f == nullptr) break;
        const char* name = SehFieldName(r.field_get_name, f);
        if (name == nullptr) continue;
        if (fieldName == name) {
            targetField = f;
            ReadTargetField(f, out);
            break;
        }
    }
    if (targetField == nullptr) {
        out.error = "field not found: " + fieldName;
        return out;
    }
    if (!out.error.empty()) return out;
    if (out.isStatic) {
        // Caller should have routed this to ResolveStaticField. Defensive.
        out.error = "internal: static field routed to instance resolver";
        return out;
    }
    // Literal (0x40) instance fields don't exist in C# (const implies static),
    // but be defensive — an inlined-constant offset is meaningless to scan for.
    if ((out.flags & 0x40u) != 0) {
        out.error = "literal field has no instance storage to scan for";
        return out;
    }
    out.isValueType = IsValueTypeClass(out.klass);
    return out;
}

// PE walker — given a module's image base, returns the (RVA, virtualSize)
// of every section flagged as executable. Reads via SafeReadBytes so an
// AC-stripped header still leaves the rest of the DLL intact (the PE
// headers we need are below 4KB and never AC-stripped in practice).
using ExecutableSection = XrefScan::ExecSection;  // absolute VA + VirtualSize

std::vector<ExecutableSection> EnumerateExecutableSections(void* moduleBase) {
    std::vector<ExecutableSection> out;
    if (moduleBase == nullptr) return out;
    auto base = reinterpret_cast<std::uint8_t*>(moduleBase);

    auto dos = Memory::SafeRead<IMAGE_DOS_HEADER>(base);
    if (!dos || dos->e_magic != IMAGE_DOS_SIGNATURE) return out;
    auto nt = Memory::SafeRead<IMAGE_NT_HEADERS64>(base + dos->e_lfanew);
    if (!nt || nt->Signature != IMAGE_NT_SIGNATURE) return out;

    auto sectionsAddr = base + dos->e_lfanew
                        + offsetof(IMAGE_NT_HEADERS64, OptionalHeader)
                        + nt->FileHeader.SizeOfOptionalHeader;
    const std::uint16_t nSect = nt->FileHeader.NumberOfSections;
    out.reserve(nSect);
    for (std::uint16_t i = 0; i < nSect; ++i) {
        auto sh = Memory::SafeRead<IMAGE_SECTION_HEADER>(sectionsAddr + i * sizeof(IMAGE_SECTION_HEADER));
        if (!sh) break;
        if ((sh->Characteristics & IMAGE_SCN_MEM_EXECUTE) == 0) continue;
        ExecutableSection s;
        s.va   = reinterpret_cast<std::uintptr_t>(base) + sh->VirtualAddress;
        s.size = sh->Misc.VirtualSize;
        out.push_back(s);
    }
    return out;
}

}  // namespace

FindFieldRefsResult FindStaticFieldReferences(const Il2CppImage* image,
                                              const std::string& ns,
                                              const std::string& className,
                                              const std::string& fieldName,
                                              FieldRefKind       kindFilter,
                                              std::size_t        limit) {
    FindFieldRefsResult result;
    if (image == nullptr) { result.error = "image is null"; return result; }
    if (limit == 0) limit = 200;

    const auto& r = GetResolver();
    if (!r.resolved) { result.error = "il2cpp runtime not resolved"; return result; }

    Il2CppDomain* domain = GetDomain();
    if (domain == nullptr) { result.error = "il2cpp domain unavailable"; return result; }

    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) { result.error = "il2cpp thread attach failed"; return result; }

    ResolvedStaticField target = ResolveStaticField(image, ns, className, fieldName);
    if (!target.error.empty()) { result.error = std::move(target.error); return result; }
    result.staticAddress = target.address;

    Log::Write(MagicStrings::LogCategoryWalk,
               "FieldXref: target " + (ns.empty() ? className : ns + "." + className) +
               "." + fieldName + " staticAddress=0x" +
               [](std::uintptr_t v) {
                   char buf[32]; std::snprintf(buf, sizeof(buf), "%016llX",
                       static_cast<unsigned long long>(v)); return std::string(buf);
               }(reinterpret_cast<std::uintptr_t>(target.address)) +
               " offset=" + std::to_string(target.offset) +
               " type=" + target.typeName);

    // GameAssembly.dll module bounds for the RIP scan.
    void* gaBase = ModuleHelper::GetModuleBase(MagicStrings::ModuleIL2CPP);
    if (gaBase == nullptr) {
        result.error = "GameAssembly.dll not loaded — cannot run RIP scan";
        return result;
    }

    auto sections = EnumerateExecutableSections(gaBase);
    if (sections.empty()) {
        result.error = "no executable sections in GameAssembly.dll";
        return result;
    }

    // Method-pointer index drives the IP → method attribution. Built once,
    // reused for every hit.
    OwnMemory::Vector<MethodIndexEntry> methodIndex = BuildMethodIndex(image,
                                                                 &result.scannedMethods);
    if (ScanCancel::IsCancelRequested()) {
        result.cancelled = true;
        result.ok = false;
        result.matches.clear();
        return result;
    }

    Log::Write(MagicStrings::LogCategoryWalk,
               "FieldXref: methodIndex built — " +
               std::to_string(methodIndex.size()) + " methods indexed (of " +
               std::to_string(result.scannedMethods) + " walked), executable sections=" +
               std::to_string(sections.size()));

    const std::uintptr_t targetAddr = reinterpret_cast<std::uintptr_t>(target.address);

    // Diagnostic counters — distinguish "no candidates matched the target" from
    // "candidates matched but were dropped" (cross-assembly attribution / kind
    // filter). Logged once at end of scan.
    std::size_t candidateHits     = 0;  // disp32 resolved to targetAddr
    std::size_t droppedKindFilter = 0;  // candidate dropped by Read/Write filter
    std::size_t droppedNoEnclose  = 0;  // candidate dropped — not in this image

    // Helper: emit one hit if it survives kind + assembly attribution.
    // Captures all the lambda state to keep the inner scan loop tight.
    auto emitHit = [&](std::uintptr_t startIP, std::uint8_t op) -> bool {
        ++candidateHits;
        const char* k = OpcodeKind(op);
        if (kindFilter == FieldRefKind::Read  && std::strcmp(k, "read")  != 0) {
            ++droppedKindFilter; return false;
        }
        if (kindFilter == FieldRefKind::Write && std::strcmp(k, "write") != 0) {
            ++droppedKindFilter; return false;
        }
        const MethodIndexEntry* enc = FindEnclosing(methodIndex, startIP);
        if (enc == nullptr) {  // hit in a method outside the target image
            ++droppedNoEnclose;
            return false;
        }
        FieldRefMatch hit;
        hit.ns             = enc->ns;
        hit.className      = enc->className;
        hit.methodName     = enc->methodName;
        hit.methodToken    = enc->methodToken;
        hit.methodFlags    = enc->methodFlags;
        hit.isMethodStatic = enc->isMethodStatic;
        hit.methodAddress  = reinterpret_cast<void*>(enc->address);
        hit.hitAddress     = reinterpret_cast<void*>(
            XrefScan::ResolveRipHitStart(startIP, enc->address));
        hit.isStatic       = true;
        hit.refKind        = k;
        hit.confidence     = "exact";
        result.matches.push_back(std::move(hit));
        return true;
    };

    // Scan kernel (IL2CPPFieldXrefScan): every single-hop RIP-relative
    // candidate, in scan order. The kind filter, method attribution and limit
    // cut-off are applied here in that same order, so the result (and the
    // counters logged below) match the original inline loop exactly.
    bool ripCancelled = false;
    bool ripTruncated = false;
    for (const auto& c : XrefScan::ScanRipRelative(sections, targetAddr,
                                                   &ripCancelled, &ripTruncated)) {
        if (ripCancelled || ScanCancel::IsCancelRequested()) {
            result.cancelled = true;
            result.ok = false;
            result.matches.clear();
            return result;
        }
        if (emitHit(c.ip, c.opcode) && result.matches.size() >= limit) {
            result.truncated = true;
            break;
        }
    }
    if (ripCancelled || ScanCancel::IsCancelRequested()) {
        result.cancelled = true;
        result.ok = false;
        result.matches.clear();
        return result;
    }

    if (ripTruncated) result.truncated = true;

    Log::Write(MagicStrings::LogCategoryWalk,
               "FieldXref: scan complete — candidateHits=" + std::to_string(candidateHits) +
               " emitted=" + std::to_string(result.matches.size()) +
               " droppedKindFilter=" + std::to_string(droppedKindFilter) +
               " droppedNoEnclose=" + std::to_string(droppedNoEnclose) +
               " truncated=" + (result.truncated ? "1" : "0"));

    // ---------------------------------------------------------------------
    // Phase 28b-v2 — class-pointer chained-disassembly fallback.
    //
    // When v1's single-hop RIP scan returned 0 matches AND the field's
    // static-storage address sits OUTSIDE GameAssembly.dll's module image
    // (= IL2CPP allocated `static_fields` on the runtime heap, which is
    // the ~universal case for user-code statics), the v1 scanner was
    // structurally unable to see references. v2 chases the 2-hop chain
    // the AOT code actually emits:
    //     mov R1, [rip + CLASS_PTR_DISP32]    ; hop 1 — class pointer load
    //     mov R2, [R1 + STATIC_FIELDS_OFF]    ; hop 2 — deref to static block
    //     mov R3, [R2 + FIELD_OFFSET]         ; hop 3 — read (or write/lea)
    //
    // Stage A (offline-ish): locate every `.data` / `.rdata` slot holding
    //   `(uintptr_t)target.klass` — these are the `[rip + DISP32]` targets
    //   we'll scan for in stage B.
    // Stage B (executable scan + forward-trace, IL2CPPChainDetector): for
    //   each candidate hop-1 load, decode forward to confirm hops 2 + 3 with
    //   the expected offsets.
    //
    // Only fires when v1 returned 0 — preserves backward compatibility
    // for the rare case where the static IS baked into the module image
    // (then v1 is authoritative + already returned the matches).
    {
        const std::size_t gaSize = ModuleHelper::GetModuleSize(MagicStrings::ModuleIL2CPP);
        const std::uintptr_t gaLo = reinterpret_cast<std::uintptr_t>(gaBase);
        const std::uintptr_t gaHi = gaLo + gaSize;
        const bool outsideModule  = (targetAddr < gaLo) || (targetAddr >= gaHi);

        if (result.matches.empty() && outsideModule && target.klass != nullptr) {
            const std::size_t sfo = GetStaticFieldsOffsetInClass();
            if (sfo == 0) {
                Log::Write(MagicStrings::LogCategoryWalk,
                    "FieldXref: v2 chain detection unavailable — "
                    "offsetof(static_fields) discovery failed at init");
            } else {
                // ---- v2 direct slots (Phase 28b-v2) -------------------------
                auto slots = EnumerateClassPointerSlots(target.klass);
                const std::size_t v2SlotCount = slots.size();

                // ---- lazy-init slots ----------------------------------------
                //
                // A per-method lazy-init slot discovered in `.text` belongs to
                // the target when its current value is the class pointer, i.e.
                // once the AOT method using it has executed in this session.
                // Matching slots join the chain detector's input set.
                std::size_t v3CandidateSlots   = 0;
                std::size_t v3MatchingRuntime  = 0;
                {
                    const std::uintptr_t targetClassVal =
                        reinterpret_cast<std::uintptr_t>(target.klass);
                    const auto& lazySlots = EnumerateLazyInitSlots();
                    v3CandidateSlots = lazySlots.size();

                    // Fast dedup against v2 slots — small set, linear scan
                    // is fine for the common case (v2 returns 0-12 slots).
                    auto slotAlreadyKnown = [&slots](std::uintptr_t addr) {
                        for (const auto& existing : slots) {
                            if (existing.address == addr) return true;
                        }
                        return false;
                    };

                    for (const auto& ls : lazySlots) {
                        if (ScanCancel::IsCancelRequested()) {
                            result.cancelled = true;
                            result.ok = false;
                            result.matches.clear();
                            return result;
                        }
                        if (slotAlreadyKnown(ls.slotAddress)) continue;

                        std::uintptr_t slotValue = 0;
                        if (!Memory::SafeReadBytes(
                                reinterpret_cast<const void*>(ls.slotAddress),
                                &slotValue, sizeof(slotValue)) ||
                            slotValue != targetClassVal) {
                            continue;
                        }
                        ++v3MatchingRuntime;

                        ClassPointerSlot extra{};
                        extra.address   = ls.slotAddress;
                        extra.sectionVa = 0;
                        slots.push_back(extra);
                    }
                }
                const std::size_t v3MatchingSlots = v3MatchingRuntime;

                Log::Write(MagicStrings::LogCategoryWalk,
                    "FieldXref: v2 starting — staticFieldsOffset=" +
                    std::to_string(sfo) + " fieldOffset=" +
                    std::to_string(target.offset) +
                    " v2DirectSlots=" + std::to_string(v2SlotCount) +
                    " v3LazyInitCandidates=" + std::to_string(v3CandidateSlots) +
                    " v3MatchingRuntime=" + std::to_string(v3MatchingRuntime) +
                    " totalSlots=" + std::to_string(slots.size()));

                if (!slots.empty()) {
                    if (ScanCancel::IsCancelRequested()) {
                        result.cancelled = true;
                        result.ok = false;
                        result.matches.clear();
                        return result;
                    }
                    ChainScanStats v2stats{};
                    bool chainCancelled = false;
                    bool chainTruncated = false;
                    auto chains = DetectFieldAccessChains(
                        slots, sfo, target.offset, limit, &v2stats, &chainCancelled,
                        &chainTruncated);
                    if (chainCancelled || ScanCancel::IsCancelRequested()) {
                        result.cancelled = true;
                        result.ok = false;
                        result.matches.clear();
                        return result;
                    }
                    // The detector stops at `limit` chains before the kind filter
                    // and the assembly attribution below, so even an empty result
                    // is incomplete then.
                    if (chainTruncated) result.truncated = true;
                    Log::Write(MagicStrings::LogCategoryWalk,
                        "FieldXref: v2 scan complete — hopOneCandidates=" +
                        std::to_string(v2stats.hopOneCandidates) +
                        " chainBroken=" + std::to_string(v2stats.chainBroken) +
                        " chainsEmitted=" + std::to_string(v2stats.chainsEmitted) +
                        " bytesScanned=" + std::to_string(v2stats.bytesScanned) +
                        " failedReads=" + std::to_string(v2stats.failedReads));

                    // Build the v3-slot address set so we can tag each match
                    // with the right confidence ("chain-lazy" for hits whose
                    // hop-1 IP loads from a v3-only slot, "chain-exact" for
                    // hits surfaced via v2's direct-slot set).
                    std::unordered_set<std::uintptr_t> v3OnlySlots;
                    if (v3MatchingSlots > 0) {
                        v3OnlySlots.reserve(v3MatchingSlots);
                        for (std::size_t i = v2SlotCount; i < slots.size(); ++i) {
                            v3OnlySlots.insert(slots[i].address);
                        }
                    }

                    // Attribute each chain hit to its enclosing method via
                    // the existing v1 method-pointer index. Apply read/write
                    // filter at this layer (v2 already knows kind from the
                    // chain shape, but the user-requested filter is enforced
                    // here for parity with the v1 path).
                    //
                    // ChainMatch does not carry which slot hop-1 referenced, so a
                    // hit is tagged "chain-lazy" only when no direct slot existed.
                    const std::string confidenceTag =
                        (v2SlotCount == 0 && v3MatchingSlots > 0)
                            ? "chain-lazy"
                            : "chain-exact";

                    std::size_t v2Dropped = 0;
                    for (const auto& c : chains) {
                        if (kindFilter == FieldRefKind::Read  && c.refKind != "read")  {
                            ++v2Dropped; continue;
                        }
                        if (kindFilter == FieldRefKind::Write && c.refKind != "write") {
                            ++v2Dropped; continue;
                        }
                        const MethodIndexEntry* enc =
                            FindEnclosing(methodIndex, c.hitIP);
                        if (enc == nullptr) {
                            ++v2Dropped;  // hit in a different assembly's code
                            continue;
                        }
                        FieldRefMatch m;
                        m.ns             = enc->ns;
                        m.className      = enc->className;
                        m.methodName     = enc->methodName;
                        m.methodToken    = enc->methodToken;
                        m.methodFlags    = enc->methodFlags;
                        m.isMethodStatic = enc->isMethodStatic;
                        m.methodAddress  = reinterpret_cast<void*>(enc->address);
                        m.hitAddress     = reinterpret_cast<void*>(c.hitIP);
                        m.isStatic       = true;
                        m.refKind        = c.refKind;
                        m.confidence     = confidenceTag;
                        result.matches.push_back(std::move(m));
                    }
                    Log::Write(MagicStrings::LogCategoryWalk,
                        "FieldXref: v2 emitted " +
                        std::to_string(result.matches.size()) +
                        " matches (dropped " + std::to_string(v2Dropped) +
                        " on kind/enclose filter, confidence=" +
                        confidenceTag + ")");
                }
            }
        }
    }

    // Structural-limit advisory. IL2CPP allocates `static_fields` on the runtime
    // heap during class init, so compiled code cannot RIP-address the field; it
    // loads the Il2CppClass* from a slot and dereferences it. When the storage is
    // outside the GameAssembly.dll image and nothing matched, the usual reason is
    // that the slot is still empty, not that the field is unused. Storage inside
    // the image makes the scan authoritative, so no note is needed there.
    if (result.matches.empty() && !result.truncated) {
        std::size_t gaSize = ModuleHelper::GetModuleSize(MagicStrings::ModuleIL2CPP);
        std::uintptr_t gaLo = reinterpret_cast<std::uintptr_t>(gaBase);
        std::uintptr_t gaHi = gaLo + gaSize;
        bool outsideModule = (targetAddr < gaLo) || (targetAddr >= gaHi);
        if (outsideModule && candidateHits == 0) {
            // Kept short and jargon-free: this is the UI banner text.
            result.note =
                "No matches found. The IL2CPP scanner can't detect "
                "references to this field type yet. This usually means "
                "either (a) the code that uses this field hasn't run in "
                "the current game session — try playing the relevant "
                "game content first, then re-scan, or (b) it's a "
                "compiler-generated field (lambda cache, async-state-"
                "machine, etc.) which isn't supported on the IL2CPP "
                "backend in this build. Mono targets handle these cases "
                "correctly via IL walking.";
        }
    }

    result.ok = true;
    return result;
}

// ---------------------------------------------------------------------------
// Phase 28b instance path — INSTANCE-field reverse lookup.
//
// Static fields have a single RIP-addressable (or chain-reachable) storage
// address, so the static scanner can match the WHOLE .text. Instance fields
// live per-object on the GC heap — there is no single address to match. The
// codegen for `this.field` is `mov reg, [base + fieldOffset]` where `base`
// derives from the instance pointer; the only stable signal is the
// displacement == the field's offset within Il2CppObject.
//
// `[reg + disp]` is ubiquitous, so to keep false positives sane we scope the
// scan to the DECLARING CLASS'S OWN METHODS only (where `this` is an instance
// of the target type, making disp==fieldOffset a plausible field access).
// Within those methods every `[gpReg + fieldOffset]` access (base != RIP /
// RSP / RBP, no index) is emitted as a HEURISTIC match — we do NOT taint-track
// `this` in v1, so offset collisions with other objects touched in the same
// method are possible. The UI surfaces confidence="heuristic" + an advisory.
//
// Known v1 recall gaps (documented, accepted): external classes accessing a
// public field are missed (out of scope); cross-method inlining of accessors
// is missed (inherent vs Mono's pre-JIT IL walk); rbp-spilled `this` reloads
// are still matched (we match the displacement, not the base provenance).
FindFieldRefsResult FindInstanceFieldReferences(const Il2CppImage* image,
                                                const std::string& ns,
                                                const std::string& className,
                                                const std::string& fieldName,
                                                FieldRefKind       kindFilter,
                                                std::size_t        limit) {
    FindFieldRefsResult result;
    if (image == nullptr) { result.error = "image is null"; return result; }
    if (limit == 0) limit = 200;

    const auto& r = GetResolver();
    if (!r.resolved) { result.error = "il2cpp runtime not resolved"; return result; }

    Il2CppDomain* domain = GetDomain();
    if (domain == nullptr) { result.error = "il2cpp domain unavailable"; return result; }

    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) { result.error = "il2cpp thread attach failed"; return result; }

    ResolvedStaticField target = ResolveInstanceField(image, ns, className, fieldName);
    if (!target.error.empty()) { result.error = std::move(target.error); return result; }
    result.staticAddress = nullptr;  // instance fields have no single storage addr

    // For value-type declaring classes (structs), AOT instance methods
    // receive an UNBOXED `this` pointer, so the machine-code displacement is
    // `metadataOffset - kObjectHeader` rather than the boxed field offset.
    const std::size_t fieldOffset = FieldXref::ComputeIl2CppInstanceScanOffset(
        target.offset, target.isValueType, ManagedLayout::kObjectHeader);
    if (!FieldXref::InstanceOffsetIsScannable(fieldOffset)) {
        Log::Write(MagicStrings::LogCategoryWalk,
                   "FieldXref(instance): unscannable fieldOffset=" +
                   std::to_string(fieldOffset) + " for " +
                   (ns.empty() ? className : ns + "." + className) + "." + fieldName);
        result.note = (fieldOffset == 0)
            ? "The field sits at offset 0 of its struct. Compiled code reaches it as "
              "`[reg]` with no displacement, which the scanner cannot tell apart from "
              "any other pointer access, so references to it are not reported."
            : "The runtime reports an implausible offset for this field, so no "
              "references can be matched.";
    }

    void* gaBase = ModuleHelper::GetModuleBase(MagicStrings::ModuleIL2CPP);
    if (gaBase == nullptr) {
        result.error = "GameAssembly.dll not loaded — cannot run instance scan";
        return result;
    }
    auto sections = EnumerateExecutableSections(gaBase);
    if (sections.empty()) {
        result.error = "no executable sections in GameAssembly.dll";
        return result;
    }
    // Section-end lookup: clamp a method's decode range to the section it
    // starts in so we never read past .text into the next section.
    auto sectionEndFor = [&sections](std::uintptr_t ip) -> std::uintptr_t {
        for (const auto& s : sections) {
            if (ip >= s.va && ip < s.va + s.size) return s.va + s.size;
        }
        return 0;  // not in any executable section
    };

    // Full sorted method index (drives method-end via next-greater address
    // and the scanned-method count).
    OwnMemory::Vector<MethodIndexEntry> methodIndex = BuildMethodIndex(image,
                                                                 &result.scannedMethods);
    if (ScanCancel::IsCancelRequested()) {
        result.cancelled = true;
        result.ok = false;
        result.matches.clear();
        return result;
    }

    Log::Write(MagicStrings::LogCategoryWalk,
               "FieldXref(instance): target " +
               (ns.empty() ? className : ns + "." + className) + "." + fieldName +
               " offset=" + std::to_string(fieldOffset) +
               " type=" + target.typeName +
               " methodIndex=" + std::to_string(methodIndex.size()));

    // Per-method decode range cap. Real Unity AOT methods are almost always
    // < 8 KB; huge switch/Burst methods are rare and clamping them only loses
    // a few far-out hits, which is the right trade for a heuristic.
    constexpr std::size_t kMaxMethodBytes = 8u * 1024u;

    std::size_t scannedDeclMethods = 0;
    std::size_t candidateHits      = 0;
    std::size_t droppedKindFilter  = 0;

    // Decode ranges of the declaring class's methods. end = next-greater
    // address in the FULL sorted index (the next method's entry), clamped to
    // start+cap and the section end.
    // rangeOrdinal = scannedDeclMethods after that range's method was counted.
    // The original inline loop stopped walking methods at the limit, so a
    // truncated scan logs the ordinal of the method that hit it, not the total.
    std::vector<XrefScan::MethodRange> ranges;
    std::vector<const MethodIndexEntry*> rangeMethod;
    std::vector<std::size_t> rangeOrdinal;
    for (std::size_t mi = 0; mi < methodIndex.size(); ++mi) {
        const MethodIndexEntry& m = methodIndex[mi];
        // Compare by Il2CppClass* identity rather than (ns, name) strings so
        // nested classes resolved via dot-fallback (`Ns.Outer` + `Inner` vs `Ns`
        // + `Outer/Inner`) never silently produce 0 methods.
        if (m.klass != target.klass) continue;
        ++scannedDeclMethods;

        const std::uintptr_t methodStart = m.address;
        std::uintptr_t methodEnd = methodStart + kMaxMethodBytes;
        // Clamp to the function's own code so the decode never bleeds into an
        // interleaved method from another assembly.
        const std::uintptr_t unwindEnd = FieldXref::ContiguousFunctionEnd(
            methodStart, methodEnd, LookupFunctionFragment);
        if (unwindEnd != 0u && unwindEnd < methodEnd) methodEnd = unwindEnd;
        if (mi + 1 < methodIndex.size()) {
            const std::uintptr_t next = methodIndex[mi + 1].address;
            if (next > methodStart && next < methodEnd) methodEnd = next;
        }
        const std::uintptr_t secEnd = sectionEndFor(methodStart);
        if (secEnd == 0) continue;  // method entry not in an exec section
        if (methodEnd > secEnd) methodEnd = secEnd;

        std::size_t rangeLen = static_cast<std::size_t>(methodEnd - methodStart);
        if (rangeLen == 0) continue;
        if (rangeLen > kMaxMethodBytes) rangeLen = kMaxMethodBytes;
        ranges.push_back({methodStart, rangeLen});
        rangeMethod.push_back(&m);
        rangeOrdinal.push_back(scannedDeclMethods);
    }

    // Scan kernel (IL2CPPFieldXrefScan): every `[gpr + fieldOffset]` memory
    // operand in those ranges, in decode order. Kind filter and limit apply
    // here in the same order as the original inline loop.
    bool instCancelled = false;
    bool instTruncated = false;
    for (const auto& h : XrefScan::ScanInstanceAccesses(ranges, fieldOffset,
                                                        &instCancelled, &instTruncated)) {
        if (instCancelled || ScanCancel::IsCancelRequested()) {
            result.cancelled = true;
            result.ok = false;
            result.matches.clear();
            return result;
        }
        const char* k = h.write ? "write" : "read";
        ++candidateHits;
        if (kindFilter == FieldRefKind::Read  && std::strcmp(k, "read")  != 0) {
            ++droppedKindFilter; continue;
        }
        if (kindFilter == FieldRefKind::Write && std::strcmp(k, "write") != 0) {
            ++droppedKindFilter; continue;
        }

        const MethodIndexEntry& m = *rangeMethod[h.method];
        FieldRefMatch hit;
        hit.ns             = m.ns;
        hit.className      = m.className;
        hit.methodName     = m.methodName;
        hit.methodToken    = m.methodToken;
        hit.methodFlags    = m.methodFlags;
        hit.isMethodStatic = m.isMethodStatic;
        hit.methodAddress  = reinterpret_cast<void*>(m.address);
        hit.hitAddress     = reinterpret_cast<void*>(h.ip);
        hit.isStatic       = false;
        hit.refKind        = k;
        hit.confidence     = "heuristic";
        result.matches.push_back(std::move(hit));
        if (result.matches.size() >= limit) {
            result.truncated   = true;
            scannedDeclMethods = rangeOrdinal[h.method];
            break;
        }
    }

    if (instTruncated) result.truncated = true;

    // Dedup by hitAddress (one instruction can in principle be emitted once
    // per matching memory operand; collapse to one row per IP). Matches the
    // chain detector's sort+unique-by-hitIP house style.
    std::sort(result.matches.begin(), result.matches.end(),
              [](const FieldRefMatch& a, const FieldRefMatch& b) {
                  return a.hitAddress < b.hitAddress;
              });
    result.matches.erase(
        std::unique(result.matches.begin(), result.matches.end(),
                    [](const FieldRefMatch& a, const FieldRefMatch& b) {
                        return a.hitAddress == b.hitAddress;
                    }),
        result.matches.end());

    Log::Write(MagicStrings::LogCategoryWalk,
               "FieldXref(instance): scan complete — declMethods=" +
               std::to_string(scannedDeclMethods) +
               " candidateHits=" + std::to_string(candidateHits) +
               " emitted=" + std::to_string(result.matches.size()) +
               " droppedKindFilter=" + std::to_string(droppedKindFilter) +
               " truncated=" + (result.truncated ? "1" : "0"));

    result.ok = true;
    return result;
}

}  // namespace Discrete::IL2CPP
