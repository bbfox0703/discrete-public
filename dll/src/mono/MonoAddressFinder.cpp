// MonoAddressFinder.cpp — implementation.

#include "MonoAddressFinder.h"

#include "../shared/AddressBounds.h"
#include "../shared/DynamicKlassMemo.h"
#include "../shared/LateImages.h"
#include "../shared/Logger.h"
#include "../shared/MagicStrings.h"
#include "../shared/ManagedLayout.h"
#include "../shared/Memory.h"
#include "../shared/OwnMemory.h"
#include "../shared/PagedSweep.h"
#include "../shared/ReuseCache.h"
#include "../shared/RuntimeHealth.h"
#include "../shared/ScanCancel.h"
#include "../shared/SehFilter.h"
#include "../shared/ThrottledRetry.h"
#include "MonoClassWalker.h"
#include "MonoDomain.h"
#include "MonoResolver.h"
#include "MonoThreadAttach.h"
#include "MonoTypeParser.h"
#include "MonoVtableFilter.h"

#include <windows.h>

#include <algorithm>
#include <cstring>
#include <memory>
#include <mutex>
#include <new>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace Discrete::Mono {

namespace {

using AddressBounds::DynamicKlassKind;
using AddressBounds::KlassFieldOffsets;
using AddressBounds::KlassSpan;
using AddressBounds::ProbeEffort;

struct ClassExtentInfo {
    bool        isArray       = false;
    bool        isString      = false;
    std::size_t instanceSize  = 0;
    std::size_t arrayElemSize = 0;
};

constexpr std::size_t kNotDynamicCap = (sizeof(void*) == 8) ? (1u << 19) : (1u << 16);
constexpr std::size_t kDynamicCap    = (sizeof(void*) == 8) ? (1u << 17) : (1u << 14);
constexpr std::size_t kExtentInfoCap = 262144u;

// The vectors are immutable once published: a lookup copies the shared_ptr, never them.
struct KlassSets {
    OwnMemory::Vector<std::uintptr_t> classSet;   // sorted TypeDef MonoClass*
    OwnMemory::Vector<std::uintptr_t> imageSet;   // sorted loaded MonoImage*
    std::uintptr_t              minKlass = 0;
    std::uintptr_t              maxKlass = 0;
    mutable AddressBounds::DynamicKlassMemo dynamic{kDynamicCap, kNotDynamicCap};

    bool ContainsClass(std::uintptr_t p) const {
        return p >= minKlass && p <= maxKlass &&
               std::binary_search(classSet.begin(), classSet.end(), p);
    }
    bool ContainsImage(std::uintptr_t p) const {
        return std::binary_search(imageSet.begin(), imageSet.end(), p);
    }
};
using KlassSetsPtr = std::shared_ptr<const KlassSets>;

// Intentionally leaked, like everything reachable from it: destroying the node
// containers at process exit would stall the game's shutdown.
struct Cache {
    std::mutex   mu;       // guards everything down to `extentInfo`
    KlassSetsPtr sets;     // null until built
    OwnMemory::Map<std::uintptr_t, std::uintptr_t>  vtableToKlass;  // verified vtables only
    std::uintptr_t minVtable = 0;
    std::uintptr_t maxVtable = 0;
    OwnMemory::Map<std::uintptr_t, ClassExtentInfo> extentInfo;     // klass → static size info

    std::mutex    buildMu;  // one builder at a time; a lookup never waits for it once `sets` exist
    std::uint64_t buildFailTickMs = 0;
    Shared::ImageRecheckTimer imageRecheck;
};
Cache& cache() {
    static Cache* p = OwnMemory::NewLeaked<Cache>();
    return *p;
}

KlassSetsPtr CurrentSets() {
    std::lock_guard<std::mutex> lk(cache().mu);
    return cache().sets;
}

// klass of a vtable some earlier lookup verified; 0 when unknown.
std::uintptr_t KnownVtableKlass(std::uintptr_t vtable) {
    std::lock_guard<std::mutex> lk(cache().mu);
    auto it = cache().vtableToKlass.find(vtable);
    return (it != cache().vtableToKlass.end()) ? it->second : 0u;
}

void RememberVtable(std::uintptr_t vtable, std::uintptr_t klass) {
    std::lock_guard<std::mutex> lk(cache().mu);
    if (!cache().vtableToKlass.emplace(vtable, klass).second) return;
    if (cache().minVtable == 0 || vtable < cache().minVtable) cache().minVtable = vtable;
    if (vtable > cache().maxVtable) cache().maxVtable = vtable;
}

#pragma warning(push)
#pragma warning(disable: 4509)
const char* SehClassNameProbe(fn_class_get_name fn, MonoClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const char* SehClassNamespaceProbe(fn_class_get_namespace fn, MonoClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
MonoImage* SehClassImageProbe(fn_class_get_image fn, MonoClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const char* SehImageNameProbe(fn_image_get_name fn, MonoImage* img) {
    __try { return fn(img); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
// SEH-protected field-walk primitives.
MonoClass* SehParentLookup(fn_class_get_parent fn, MonoClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
MonoClassField* SehNextFieldProbe(fn_class_get_fields fn, MonoClass* k, void** iter) {
    unsigned long code = 0;
    __try { return fn(k, iter); }
    __except ((code = GetExceptionCode()),
              Seh::RuntimeCallExceptionFilter(code, GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("mono_class_get_fields", code);
        return nullptr;
    }
}
const char* SehFieldNameProbe(fn_field_get_name fn, MonoClassField* f) {
    __try { return fn(f); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
int SehFieldOffsetProbe(fn_field_get_offset fn, MonoClassField* f) {
    __try { return fn(f); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
std::uint32_t SehFieldFlagsProbe(fn_field_get_flags fn, MonoClassField* f) {
    __try { return fn(f); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0u; }
}
MonoType* SehFieldTypeProbe(fn_field_get_type fn, MonoClassField* f) {
    __try { return fn(f); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
MonoClass* SehClassFromMonoType(fn_class_from_mono_type fn, MonoType* t) {
    __try { return fn(t); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
int SehIsValueTypeProbe(fn_class_is_valuetype fn, MonoClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
int SehIsEnumProbe(fn_class_is_enum fn, MonoClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
MonoType* SehEnumBasetypeProbe(fn_class_enum_basetype fn, MonoClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
int SehValueSizeProbe(fn_class_value_size fn, MonoClass* k) {
    __try { std::uint32_t a = 0; return fn(k, &a); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
std::int32_t SehClassInstanceSizeProbe(fn_class_instance_size fn, MonoClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
std::uint32_t SehObjectGetSizeProbe(fn_object_get_size fn, MonoObject* o) {
    __try { return fn(o); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0u; }
}
// Array element class lookup + rank check (enums also have
// element_class != klass, pointing at their underlying integer type, so rank
// or !is_enum is required to avoid misclassifying boxed enums as arrays).
MonoClass* SehElementClassProbe(fn_class_get_element_class fn, MonoClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
MonoType* SehClassTypeProbe(fn_class_get_type fn, MonoClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
int SehClassRankProbe(fn_class_get_rank fn, MonoClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
// Walk nesting chain for nested-class name resolution.
MonoClass* SehNestingProbe(fn_class_get_nesting_type fn, MonoClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
// Leaf SEH for dereferencing a pointer-sized word (vtable[0] / vtable+2*ptr).
bool SehReadKlassAt(std::uintptr_t addr, std::uintptr_t& outWord) noexcept {
    __try {
        outWord = *reinterpret_cast<const std::uintptr_t*>(addr);
        return true;
    } __except (Seh::MemoryAccessExceptionFilter(GetExceptionCode(), GetExceptionInformation())) {
        return false;
    }
}
// Strict SEH-leaf window copy (zero C++ destructors/allocations inside __try).
bool SehCopyRegionWindow(const std::uint8_t* src, void* dst, std::size_t n) noexcept {
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (Seh::MemoryAccessExceptionFilter(GetExceptionCode(), GetExceptionInformation())) {
        return false;
    }
}
#pragma warning(pop)

// Calibrate MonoClass::{image, element_class, name} offsets from known TypeDef
// classes, so dynamic klasses can be validated by reading memory alone.
bool DiscoverKlassOffsets(KlassFieldOffsets& out) {
    const auto& r = GetResolver();
    if (!r.resolved || r.class_get_image == nullptr ||
        r.class_get_element_class == nullptr || r.class_get_name == nullptr) {
        return false;
    }
    MonoDomain* domain = GetRootDomain();
    if (domain == nullptr) return false;
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return false;

    constexpr std::size_t kScanLimit     = 512u;
    constexpr std::size_t kStep          = sizeof(void*);
    constexpr std::size_t kSamplesWanted = 16u;

    std::vector<std::size_t> imgCand, elemCand, nameCand;
    bool imgSeeded = false, elemSeeded = false, nameSeeded = false;
    std::size_t sampled = 0u;

    auto assemblies = EnumerateAssemblies();
    for (const auto& a : assemblies) {
        if (a.image == nullptr) continue;
        auto classes = EnumerateClasses(a.image);
        std::size_t perAsm = 0u;
        for (const auto& ce : classes) {
            if (ce.klass == nullptr) continue;
            if (SehElementClassProbe(r.class_get_element_class, ce.klass) != ce.klass) continue;
            MonoImage* img = SehClassImageProbe(r.class_get_image, ce.klass);
            const char* nm = SehClassNameProbe(r.class_get_name, ce.klass);
            if (img == nullptr || nm == nullptr || *nm == '\0') continue;

            const auto selfPtr = reinterpret_cast<std::uintptr_t>(ce.klass);
            const auto imgPtr  = reinterpret_cast<std::uintptr_t>(img);
            const auto namePtr = reinterpret_cast<std::uintptr_t>(nm);
            const auto* bytes  = reinterpret_cast<const std::uint8_t*>(ce.klass);

            std::vector<std::size_t> imgHits, elemHits, nameHits;
            for (std::size_t off = 0u; off + kStep <= kScanLimit; off += kStep) {
                std::uintptr_t v = 0u;
                if (!Memory::SafeReadBytes(bytes + off, &v, sizeof(v))) break;
                if (v == imgPtr)  imgHits.push_back(off);
                if (v == selfPtr) elemHits.push_back(off);
                if (v == namePtr) nameHits.push_back(off);
            }
            Discrete::AddressBounds::IntersectCandidateOffsets(imgCand,  imgSeeded,  imgHits);
            Discrete::AddressBounds::IntersectCandidateOffsets(elemCand, elemSeeded, elemHits);
            Discrete::AddressBounds::IntersectCandidateOffsets(nameCand, nameSeeded, nameHits);

            ++sampled;
            ++perAsm;
            if (sampled >= kSamplesWanted || perAsm >= 4u) break;
        }
        if (sampled >= kSamplesWanted) break;
    }

    if (!imgCand.empty())  { out.imageOffset     = imgCand.front();  out.hasImageOffset = true; }
    if (!elemCand.empty()) { out.elemClassOffset = elemCand.front(); out.hasElemOffset  = true; }
    if (!nameCand.empty()) { out.nameOffset      = nameCand.front(); out.hasNameOffset  = true; }

    if (!out.Ready()) {
        Log::Write(MagicStrings::LogCategoryWalk,
            "AddrFinder(Mono): klass offset calibration incomplete — will retry");
        return false;
    }
    Log::Write(MagicStrings::LogCategoryWalk,
        "AddrFinder(Mono): calibrated klass offsets image=" +
        std::to_string(out.imageOffset) +
        " elem=" + std::to_string(out.elemClassOffset) +
        " name=" + std::to_string(out.nameOffset) +
        " (from " + std::to_string(sampled) + " samples)");
    return true;
}

// Published once; null until a calibration succeeded. A failed one is retried on
// a throttle, since its usual cause (runtime not ready) goes away.
RetryPolicy::PublishOnce<KlassFieldOffsets> g_klassOffsets;

const KlassFieldOffsets* KlassOffsets() {
    return g_klassOffsets.Get(::GetTickCount64, DiscoverKlassOffsets);
}

// Classify the klass of a structurally valid vtable that is not a TypeDef class.
// Reads memory only.
DynamicKlassKind ClassifyDynamicKlass(std::uintptr_t candidate, const KlassSets& sets) {
    const KlassFieldOffsets* offsets = KlassOffsets();
    if (offsets == nullptr || sets.imageSet.empty()) return DynamicKlassKind::NotAKlass;

    auto readPtr = [](std::uintptr_t addr, std::uintptr_t& out) -> bool {
        return Memory::SafeReadBytes(reinterpret_cast<const void*>(addr), &out, sizeof(out));
    };
    auto readBytes = [](std::uintptr_t addr, void* dst, std::size_t n) -> bool {
        return Memory::SafeReadBytes(reinterpret_cast<const void*>(addr), dst, n);
    };
    auto validate = [&](std::uintptr_t k) -> DynamicKlassKind {
        bool isArray = false;
        std::uintptr_t elemClass = 0u;
        const bool ok = AddressBounds::ValidateDynamicKlassMemory(
            k, *offsets, readPtr, readBytes,
            [&sets](std::uintptr_t img) { return sets.ContainsImage(img); },
            [&sets](std::uintptr_t c) { return sets.ContainsClass(c); },
            isArray, elemClass);
        if (!ok) return DynamicKlassKind::NotAKlass;
        return isArray ? DynamicKlassKind::Array : DynamicKlassKind::Instance;
    };
    // The vtable check already rejects nearly every heap word, so a candidate
    // that gets here is worth a probe wherever it lies.
    const KlassSpan anywhere{0u, UINTPTR_MAX};
    return sets.dynamic.Classify(candidate, anywhere, ProbeEffort::Exact, validate);
}

// Distinguish genuine managed arrays from enums (Mono sets an enum's
// element_class to its underlying integer type, so element_class != k alone
// misclassifies boxed enums as arrays). Caller holds a ThreadAttachGuard.
bool IsMonoArrayClass(MonoClass* k, MonoClass*& outElemClass) {
    outElemClass = nullptr;
    if (k == nullptr) return false;
    const auto& r = GetResolver();
    if (r.class_get_element_class == nullptr) return false;
    if (r.class_get_rank != nullptr) {
        if (SehClassRankProbe(r.class_get_rank, k) <= 0) return false;
    } else if (r.class_is_enum != nullptr && SehIsEnumProbe(r.class_is_enum, k) != 0) {
        return false;
    }
    MonoClass* elem = SehElementClassProbe(r.class_get_element_class, k);
    if (elem == nullptr || elem == k) return false;
    outElemClass = elem;
    return true;
}

// Compute (and cache per-class) the byte extent of a confirmed Mono object
// so WhatIsAt and ReverseLookupIndex reject out-of-bounds neighbor hits.
// Caller holds a ThreadAttachGuard.
ClassExtentInfo GetMonoClassExtentInfo(MonoClass* k) {
    const auto kp = reinterpret_cast<std::uintptr_t>(k);
    {
        std::lock_guard<std::mutex> lk(cache().mu);
        auto it = cache().extentInfo.find(kp);
        if (it != cache().extentInfo.end()) return it->second;
    }

    ClassExtentInfo info;
    const auto& r = GetResolver();
    MonoClass* elem = nullptr;
    if (IsMonoArrayClass(k, elem)) {
        info.isArray = true;
        info.arrayElemSize = ManagedLayout::kPointerSize;
        if (r.class_is_valuetype != nullptr &&
            SehIsValueTypeProbe(r.class_is_valuetype, elem) != 0 &&
            r.class_value_size != nullptr) {
            int sz = SehValueSizeProbe(r.class_value_size, elem);
            if (sz > 0) info.arrayElemSize = static_cast<std::size_t>(sz);
        }
    }
    if (!info.isArray) {
        const char* nm = (r.class_get_name != nullptr)
            ? SehClassNameProbe(r.class_get_name, k) : nullptr;
        const char* ns = (r.class_get_namespace != nullptr)
            ? SehClassNamespaceProbe(r.class_get_namespace, k) : nullptr;
        if (nm != nullptr && ns != nullptr &&
            std::strcmp(nm, "String") == 0 && std::strcmp(ns, "System") == 0) {
            info.isString = true;
        }
        if (r.class_instance_size != nullptr) {
            std::int32_t sz = SehClassInstanceSizeProbe(r.class_instance_size, k);
            if (sz > 0) info.instanceSize = static_cast<std::size_t>(sz);
        }
    }

    {
        std::lock_guard<std::mutex> lk(cache().mu);
        if (cache().extentInfo.size() < kExtentInfoCap) {
            cache().extentInfo.emplace(kp, info);
        }
    }
    return info;
}

std::size_t ComputeMonoInstanceExtent(std::uintptr_t instanceAddr, MonoClass* k) {
    const ClassExtentInfo ci = GetMonoClassExtentInfo(k);
    Discrete::AddressBounds::ObjectExtentSpec spec;
    spec.isArray       = ci.isArray;
    spec.isString      = ci.isString;
    spec.instanceSize  = ci.instanceSize;
    spec.arrayElemSize = ci.arrayElemSize;

    if (ci.isArray) {
        std::uintptr_t len = 0u;
        if (Memory::SafeReadBytes(
                reinterpret_cast<const void*>(instanceAddr + ManagedLayout::kArrayMaxLengthOffset),
                &len, sizeof(len))) {
            spec.arrayLength = static_cast<std::size_t>(len);
        }
    } else if (ci.isString) {
        std::int32_t clen = -1;
        if (Memory::SafeReadBytes(
                reinterpret_cast<const void*>(instanceAddr + ManagedLayout::kStringLengthOffset),
                &clen, sizeof(clen))) {
            spec.stringChars = clen;
        }
    } else if (spec.instanceSize == 0u) {
        const auto& r = GetResolver();
        if (r.object_get_size != nullptr) {
            std::uint32_t osz = SehObjectGetSizeProbe(
                r.object_get_size, reinterpret_cast<MonoObject*>(instanceAddr));
            if (osz > 0u) spec.instanceSize = static_cast<std::size_t>(osz);
        }
    }
    return Discrete::AddressBounds::ComputeObjectExtent(spec);
}

std::string StripDllSuffix(const std::string& s) {
    if (s.size() >= 4) {
        const std::string tail = s.substr(s.size() - 4);
        if (tail == ".dll" || tail == ".DLL") return s.substr(0, s.size() - 4);
    }
    return s;
}

// See il2cpp/IL2CPPAddressFinder.cpp for the design rationale (the two
// implementations are kept symmetric except where the Mono and IL2CPP runtime
// APIs diverge).
struct ResolvedField {
    std::string   name;
    std::string   typeName;
    std::size_t   offset      = 0;
    std::size_t   size        = 0;
    std::uint32_t flags       = 0;
    bool          isValueType = false;
    bool          isEnum      = false;
    std::string   underlyingTypeName;
    std::string   declaredIn;
    // For an inline value-type STRUCT field (isValueType && !isEnum, not a
    // primitive), the field's struct class, so a hit landing INSIDE the struct can
    // be named to the specific component (`_position.y`).
    MonoClass*    valueTypeClass = nullptr;
};

std::size_t SizeOfPrimitive(const std::string& t) {
    if (t == "System.Boolean" || t == "System.Byte" || t == "System.SByte") return 1;
    if (t == "System.Int16"   || t == "System.UInt16" || t == "System.Char") return 2;
    if (t == "System.Int32"   || t == "System.UInt32" || t == "System.Single") return 4;
    if (t == "System.Int64"   || t == "System.UInt64" || t == "System.Double") return 8;
    // Pointer-sized, NOT a literal 8: this backend builds x86 as well.
    if (t == "System.IntPtr"  || t == "System.UIntPtr") return ManagedLayout::kPointerSize;
    return 0;
}

bool TypeNameIsPrimitive(const std::string& t) {
    return SizeOfPrimitive(t) != 0;
}

// Caller MUST hold a ThreadAttachGuard. mono_field_get_offset returns
// offsets relative to MonoObject's start (header included), so they
// map directly against `addr - instance_base`.
std::vector<ResolvedField> EnumerateInstanceFields(MonoClass* klass) {
    std::vector<ResolvedField> out;
    if (klass == nullptr) return out;
    const auto& r = GetResolver();
    if (!r.resolved || r.class_get_fields == nullptr) return out;

    std::vector<MonoClass*> chain;
    for (MonoClass* cur = klass; cur != nullptr && chain.size() < 16; ) {
        chain.push_back(cur);
        if (r.class_get_parent == nullptr) break;
        cur = SehParentLookup(r.class_get_parent, cur);
    }

    for (auto it = chain.rbegin(); it != chain.rend(); ++it) {
        MonoClass* cur = *it;
        std::string declaredIn;
        if (r.class_get_name != nullptr) {
            const char* n = SehClassNameProbe(r.class_get_name, cur);
            if (n != nullptr) declaredIn = n;
        }

        void* iter = nullptr;
        for (;;) {
            MonoClassField* f = SehNextFieldProbe(r.class_get_fields, cur, &iter);
            if (f == nullptr) break;

            ResolvedField rf;
            rf.declaredIn = declaredIn;
            if (r.field_get_name != nullptr) {
                const char* n = SehFieldNameProbe(r.field_get_name, f);
                if (n != nullptr) rf.name = n;
            }
            if (r.field_get_offset != nullptr) {
                rf.offset = static_cast<std::size_t>(
                    SehFieldOffsetProbe(r.field_get_offset, f));
            }
            if (r.field_get_flags != nullptr) {
                rf.flags = SehFieldFlagsProbe(r.field_get_flags, f);
            }
            constexpr std::uint32_t kStatic = 0x10u;
            if ((rf.flags & kStatic) != 0u) continue;

            MonoType* ft = (r.field_get_type != nullptr)
                ? SehFieldTypeProbe(r.field_get_type, f) : nullptr;
            if (ft != nullptr) rf.typeName = TypeName(ft);

            std::size_t sz = 0;
            if (ft != nullptr && r.class_from_mono_type != nullptr) {
                MonoClass* fc = SehClassFromMonoType(r.class_from_mono_type, ft);
                if (fc != nullptr) {
                    if (r.class_is_valuetype != nullptr) {
                        rf.isValueType =
                            SehIsValueTypeProbe(r.class_is_valuetype, fc) != 0;
                    }
                    if (r.class_is_enum != nullptr &&
                        SehIsEnumProbe(r.class_is_enum, fc) != 0) {
                        rf.isEnum = true;
                        if (r.class_enum_basetype != nullptr) {
                            MonoType* ut = SehEnumBasetypeProbe(r.class_enum_basetype, fc);
                            if (ut != nullptr) rf.underlyingTypeName = TypeName(ut);
                        }
                    }
                    if (rf.isValueType && r.class_value_size != nullptr) {
                        int s = SehValueSizeProbe(r.class_value_size, fc);
                        if (s > 0) sz = static_cast<std::size_t>(s);
                    }
                    // Remember the struct class for value-type (non-enum,
                    // NON-primitive) fields so an interior hit can be named to its
                    // component. Primitives MUST stay null: their single internal
                    // field (e.g. System.Single.m_value) is of their own type, so
                    // storing the class would make NameStructComponent recurse
                    // into a self-referential field with an unchanged interior
                    // offset → infinite recursion.
                    if (rf.isValueType && !rf.isEnum && !TypeNameIsPrimitive(rf.typeName))
                        rf.valueTypeClass = fc;
                }
            }
            if (sz == 0) sz = SizeOfPrimitive(rf.typeName);
            // Last resort: an unresolved field is a reference (pointer) slot.
            // MUST be pointer-sized, not a literal 8 — Mono builds x86 too, and
            // rf.size decides field containment (see the `interior` / `end`
            // checks below). Four bytes too wide on x86 makes a field swallow
            // the start of the NEXT one, so whatIsAt / the address finder name
            // the wrong field with no sign anything went wrong.
            if (sz == 0) sz = ManagedLayout::kPointerSize;
            rf.size = sz;
            out.push_back(std::move(rf));
        }
    }

    std::sort(out.begin(), out.end(),
              [](const ResolvedField& a, const ResolvedField& b) {
                  return a.offset < b.offset;
              });
    return out;
}

void AddScalarsIn(MonoClass* valueClass, std::ptrdiff_t interior, int depthLeft,
                  std::vector<std::string>& out);

// Adds the CLR name of each primitive that starts `interior` bytes into the field.
void AddScalarsOf(const ResolvedField& rf, std::ptrdiff_t interior, std::vector<std::string>& out,
                  int depthLeft = 4) {
    if (rf.isEnum || TypeNameIsPrimitive(rf.typeName)) {
        const std::string& name = rf.isEnum ? rf.underlyingTypeName : rf.typeName;
        if (interior == 0 && !name.empty()) out.push_back(name);
    } else if (rf.isValueType) {
        AddScalarsIn(rf.valueTypeClass, interior, depthLeft, out);
    }
}

// The same inside an unboxed value of class `valueClass`; an enum or a primitive
// answers through its one instance field. An explicit layout may put several members
// at one place (`Color32` is an int over four bytes), and each of them counts.
// Caller holds a ThreadAttachGuard.
void AddScalarsIn(MonoClass* valueClass, std::ptrdiff_t interior, int depthLeft,
                  std::vector<std::string>& out) {
    if (valueClass == nullptr || interior < 0 || depthLeft <= 0) return;
    const auto members = EnumerateInstanceFields(valueClass);
    for (const auto& m : members) {
        const std::ptrdiff_t rel = static_cast<std::ptrdiff_t>(m.offset) -
                                   static_cast<std::ptrdiff_t>(ManagedLayout::kObjectHeader);
        const auto size = static_cast<std::ptrdiff_t>(m.size);
        if (rel < 0 || size <= 0 || interior < rel) continue;
        // A `fixed` buffer declares its first element and is as long as all of them.
        const bool repeats = members.size() == 1 && m.name == "FixedElementField";
        if (!repeats && interior >= rel + size) continue;
        AddScalarsOf(m, (interior - rel) % size, out, depthLeft - 1);
    }
}

std::string ClassifyKind(const ResolvedField& rf, std::ptrdiff_t fieldOffset) {
    bool exact = (fieldOffset == static_cast<std::ptrdiff_t>(rf.offset));
    if (!exact) return "interior";
    if (rf.isEnum) return "leaf";
    if (rf.isValueType) {
        return TypeNameIsPrimitive(rf.typeName) ? "leaf" : "value-struct";
    }
    return "pointer";
}

// When the queried offset lands INSIDE an inline value-type struct field (e.g. a
// Vector3 `_position` at +0x14C, hit at +0x150 = the `.y` float), name the
// specific component (`_position.y`) instead of reporting a generic "interior" hit
// on the whole struct. The struct's own member offsets are header-inclusive (boxed
// convention — Vector3.x = 0x10), so the struct-relative offset is
// `member.offset - kObjectHeader`, which matches the queried interior offset.
// Rewrites `fh` in place (name → parent.member, type/offset/size → the member).
// Recurses for nested struct members (Bounds.center.y), depth-capped against any
// repeating-class / zero-progress chain. Caller holds the ThreadAttachGuard
// (EnumerateInstanceFields needs it).
void NameStructComponent(const ResolvedField& parent, std::ptrdiff_t fieldOffset,
                         FieldHit& fh, int depthLeft = 4) {
    if (depthLeft <= 0) return;
    if (!parent.isValueType || parent.isEnum || parent.valueTypeClass == nullptr) return;
    const std::ptrdiff_t interior = fieldOffset - static_cast<std::ptrdiff_t>(parent.offset);
    if (interior <= 0) return;   // hit at the struct base → keep value-struct kind
    const long hdr = static_cast<long>(ManagedLayout::kObjectHeader);
    auto members = EnumerateInstanceFields(parent.valueTypeClass);
    for (const auto& m : members) {
        const std::ptrdiff_t rel = static_cast<std::ptrdiff_t>(m.offset) - hdr;
        if (rel < 0) continue;
        if (interior < rel || interior >= rel + static_cast<std::ptrdiff_t>(m.size)) continue;
        const std::ptrdiff_t absOffset = static_cast<std::ptrdiff_t>(parent.offset) + rel;
        fh.name        = parent.name + "." + m.name;
        fh.typeName    = m.typeName;
        fh.offset      = static_cast<std::size_t>(absOffset);
        fh.size        = m.size;
        fh.isValueType = m.isValueType;
        fh.isEnum      = m.isEnum;
        fh.underlyingTypeName = m.underlyingTypeName;
        const std::ptrdiff_t memberInterior = interior - rel;
        fh.kind = (memberInterior == 0)
            ? ClassifyKind(m, static_cast<std::ptrdiff_t>(m.offset))  // member-exact
            : "interior";
        fh.interiorOffset = memberInterior;
        // Nested struct member (e.g. Bounds.center.y) → recurse one more level.
        // valueTypeClass is null for primitives (set above), so a primitive
        // member never recurses; the depth cap bounds any other chain.
        if (memberInterior > 0 && m.isValueType && !m.isEnum &&
            m.valueTypeClass != nullptr) {
            ResolvedField nested = m;
            nested.name   = fh.name;                       // already parent.member
            nested.offset = static_cast<std::size_t>(absOffset);
            NameStructComponent(nested, fieldOffset, fh, depthLeft - 1);
        }
        return;
    }
}

// Names the member a hit inside an array element lands in: "[3]" becomes "[3].count_". `fh`
// holds the element. A primitive or an enum has one field, which is the whole element and
// names nothing. Caller holds a ThreadAttachGuard.
void NameArrayElementMember(MonoClass* elemClass, std::ptrdiff_t fieldOffset, FieldHit& fh) {
    if (fh.interiorOffset == 0) return;
    const auto& r = GetResolver();
    if (r.class_is_enum != nullptr && SehIsEnumProbe(r.class_is_enum, elemClass) != 0) return;
    if (TypeNameIsPrimitive(ClassNamespace(elemClass) + "." + ClassLeafName(elemClass))) return;
    ResolvedField element;
    element.name           = fh.name;
    element.offset         = fh.offset;
    element.isValueType    = true;
    element.valueTypeClass = elemClass;
    NameStructComponent(element, fieldOffset, fh);
}

FieldHit MakeFieldHit(const ResolvedField& rf, std::ptrdiff_t fieldOffset, bool exact) {
    FieldHit fh;
    fh.present     = true;
    fh.name        = rf.name;
    fh.typeName    = rf.typeName;
    fh.offset      = rf.offset;
    fh.size        = rf.size;
    fh.flags       = rf.flags;
    fh.isStatic    = false;
    fh.isValueType = rf.isValueType;
    fh.isEnum      = rf.isEnum;
    fh.underlyingTypeName = rf.underlyingTypeName;
    fh.declaredIn  = rf.declaredIn;
    fh.kind        = exact ? ClassifyKind(rf, fieldOffset) : "interior";
    fh.interiorOffset = (fh.kind == "interior")
        ? (fieldOffset - static_cast<std::ptrdiff_t>(rf.offset))
        : 0;
    // Promote an interior hit on a value-type struct to the specific component
    // (`_position.y`). No-op for primitives / pointers / base-of-struct hits.
    if (exact) NameStructComponent(rf, fieldOffset, fh);
    return fh;
}

void ResolveFieldAt(MonoClass* klass, std::ptrdiff_t fieldOffset,
                    FieldHit& outField, FieldHit& outNearest,
                    std::ptrdiff_t& outNearestDelta) {
    auto fields = EnumerateInstanceFields(klass);
    if (fields.empty()) return;

    const ResolvedField* exact = nullptr;
    const ResolvedField* nearest = nullptr;
    for (const auto& rf : fields) {
        auto begin = static_cast<std::ptrdiff_t>(rf.offset);
        auto end   = begin + static_cast<std::ptrdiff_t>(rf.size);
        if (fieldOffset >= begin && fieldOffset < end) {
            if (exact == nullptr || rf.size < exact->size) exact = &rf;
        }
        if (begin <= fieldOffset) {
            if (nearest == nullptr ||
                static_cast<std::ptrdiff_t>(nearest->offset) < begin) {
                nearest = &rf;
            }
        }
    }

    if (exact != nullptr) {
        outField = MakeFieldHit(*exact, fieldOffset, /*exact=*/true);
        for (const auto& rf : fields) {
            const std::ptrdiff_t into = fieldOffset - static_cast<std::ptrdiff_t>(rf.offset);
            if (into >= 0 && into < static_cast<std::ptrdiff_t>(rf.size)) {
                AddScalarsOf(rf, into, outField.scalarTypes);
            }
        }
    } else if (nearest != nullptr) {
        outNearest      = MakeFieldHit(*nearest, fieldOffset, /*exact=*/false);
        outNearestDelta = fieldOffset - static_cast<std::ptrdiff_t>(nearest->offset);
    }
}

}  // namespace

// Field/identity resolution for a confirmed instance. Every lookup path ends
// here, so they agree on the answer. PRECONDITION: caller holds a
// ThreadAttachGuard.
void ResolveInstanceLookup(std::uintptr_t addr, std::uintptr_t instance,
                           std::uintptr_t vtablePtr, std::uintptr_t klassPtr,
                           AddressLookup& out) {
    const auto& r = GetResolver();
    MonoClass* k = reinterpret_cast<MonoClass*>(klassPtr);
    std::uintptr_t p = instance;

    out.found       = true;
    out.instance    = p;
    out.vtablePtr   = vtablePtr;
    out.klassPtr    = klassPtr;
    out.fieldOffset = static_cast<std::ptrdiff_t>(addr - p);

    // Walk the nesting chain so nested classes round-trip via walkInstance /
    // FindClass. Mono uses `mono_class_get_nesting_type` (counterpart of IL2CPP's
    // class_get_declaring).
    const char* name = (r.class_get_name != nullptr)
        ? SehClassNameProbe(r.class_get_name, k) : nullptr;
    std::string leaf = (name != nullptr) ? name : "";
    MonoClass* outer = k;
    if (r.class_get_nesting_type != nullptr) {
        MonoClass* cur = k;
        for (int depth = 0; depth < 16; ++depth) {
            MonoClass* d = SehNestingProbe(r.class_get_nesting_type, cur);
            if (d == nullptr) break;
            const char* dn = SehClassNameProbe(r.class_get_name, d);
            if (dn != nullptr && *dn != '\0') {
                leaf = std::string(dn) + "/" + leaf;
            }
            outer = d;
            cur = d;
        }
    }
    out.className = std::move(leaf);
    if (r.class_get_namespace != nullptr) {
        const char* nsStr = SehClassNamespaceProbe(r.class_get_namespace, outer);
        if (nsStr != nullptr) out.ns = nsStr;
    }
    if (r.class_get_image != nullptr && r.image_get_name != nullptr) {
        MonoImage* img = SehClassImageProbe(r.class_get_image, k);
        if (img != nullptr) {
            const char* imgName = SehImageNameProbe(r.image_get_name, img);
            if (imgName != nullptr) out.assembly = StripDllSuffix(imgName);
        }
    }

    // Array element resolution. If klass is an array type (T[] / List<T>'s
    // _items), compute element index from the offset instead of falling through to
    // per-field resolution.
    //
    // GUARD: mono_class_get_element_class returns the class ITSELF for a
    // NON-array class (element_class == klass), so `elemClass != nullptr` alone
    // misclassifies EVERY plain object as an array — reporting real declared
    // fields as "[N]" elements with a bogus pointer-size element stride, and
    // (via field.present being set unconditionally below) defeating the group
    // scan's droppedNoField prune. Only treat it as an array when the element
    // class is genuinely a DIFFERENT class.
    bool resolvedAsArray = false;
    MonoClass* elemClass = nullptr;
    if (IsMonoArrayClass(k, elemClass)) {
        {
            std::ptrdiff_t dataOff = static_cast<std::ptrdiff_t>(ManagedLayout::kArrayDataOffset);
            if (out.fieldOffset >= dataOff) {
                std::uintptr_t arrayLength = 0;
                Memory::SafeReadBytes(
                    reinterpret_cast<void*>(p + ManagedLayout::kArrayMaxLengthOffset),
                    &arrayLength, sizeof(arrayLength));

                std::size_t elemSize = ManagedLayout::kPointerSize;
                bool elemIsValueType = false;
                if (r.class_is_valuetype != nullptr) {
                    elemIsValueType = SehIsValueTypeProbe(r.class_is_valuetype, elemClass) != 0;
                }
                if (elemIsValueType && r.class_value_size != nullptr) {
                    int sz = SehValueSizeProbe(r.class_value_size, elemClass);
                    if (sz > 0) elemSize = static_cast<std::size_t>(sz);
                }

                std::ptrdiff_t into       = out.fieldOffset - dataOff;
                std::size_t    elemIdx    = static_cast<std::size_t>(into) / elemSize;
                std::size_t    interior   = static_cast<std::size_t>(into) % elemSize;

                out.field.present    = true;
                out.field.name       = "[" + std::to_string(elemIdx) + "]";
                out.field.offset     = dataOff + elemIdx * elemSize;
                out.field.size       = elemSize;
                out.field.kind       = (interior == 0) ? "array-element" : "array-interior";
                out.field.isValueType = elemIsValueType;
                out.field.interiorOffset = static_cast<std::ptrdiff_t>(interior);
                if (r.class_get_name != nullptr) {
                    const char* enm = SehClassNameProbe(r.class_get_name, elemClass);
                    if (enm != nullptr) out.field.typeName = enm;
                }
                if (elemIsValueType) {
                    AddScalarsIn(elemClass, out.field.interiorOffset, 4, out.field.scalarTypes);
                    NameArrayElementMember(elemClass, out.fieldOffset, out.field);
                }
                char meta[64];
                std::snprintf(meta, sizeof(meta), "len=%zu idx=%zu",
                              static_cast<std::size_t>(arrayLength), elemIdx);
                out.field.declaredIn = meta;
                resolvedAsArray = true;
            }
        }
    }

    // Resolve which declared field contains the queried offset.
    if (!resolvedAsArray) {
        ResolveFieldAt(k, out.fieldOffset, out.field, out.nearestField,
                       out.nearestFieldDelta);
    }
}

namespace {

void SealSets(KlassSets& sets) {
    for (auto* v : {&sets.classSet, &sets.imageSet}) {
        std::sort(v->begin(), v->end());
        v->erase(std::unique(v->begin(), v->end()), v->end());
        v->shrink_to_fit();
    }
    sets.minKlass = sets.classSet.front();
    sets.maxKlass = sets.classSet.back();
}

// Publishes `next` (null: the next build enumerates everything again) and drops what
// was derived from the sets before it. A running scan keeps the sets it holds.
void ReplaceSets(KlassSetsPtr next) {
    {
        std::lock_guard<std::mutex> lk(cache().mu);
        cache().sets = std::move(next);
        cache().extentInfo.clear();
        cache().vtableToKlass.clear();
        cache().minVtable = 0;
        cache().maxVtable = 0;
    }
    ReleaseReverseIndexCache();
}

// Adds the classes of assemblies that loaded after the sets were built. The images
// already known are not walked again, and a list that cannot be read changes nothing.
void TakeInLateImages() {
    if (!cache().imageRecheck.Due(::GetTickCount64())) return;
    std::unique_lock<std::mutex> build(cache().buildMu, std::try_to_lock);
    if (!build.owns_lock()) return;
    const KlassSetsPtr old = CurrentSets();
    if (!old) return;
    ThreadAttachGuard guard(GetRootDomain());   // one attach for all the walks below
    if (!guard.Attached()) return;

    auto sets = std::allocate_shared<KlassSets>(OwnMemory::Allocator<KlassSets>());
    if (!Shared::AppendNewImages(EnumerateAssemblies(), old->imageSet,
                                 [](auto* image) { return EnumerateClasses(image); },
                                 sets->imageSet, sets->classSet)) {
        return;
    }
    Log::Write(MagicStrings::LogCategoryWalk,
               "AddrFinder: " + std::to_string(sets->imageSet.size()) +
               " more images loaded, with " + std::to_string(sets->classSet.size()) + " classes");
    sets->imageSet.insert(sets->imageSet.end(), old->imageSet.begin(), old->imageSet.end());
    sets->classSet.insert(sets->classSet.end(), old->classSet.begin(), old->classSet.end());
    SealSets(*sets);
    ReplaceSets(std::move(sets));
}

}  // namespace

bool BuildClassRangeCache() {
    if (CurrentSets()) {
        KlassOffsets();   // retries a calibration that failed earlier
        TakeInLateImages();
        return true;
    }

    std::lock_guard<std::mutex> build(cache().buildMu);
    if (CurrentSets()) return true;
    if (!RetryPolicy::CanRetryNow(cache().buildFailTickMs, ::GetTickCount64())) return false;

    auto sets = std::allocate_shared<KlassSets>(OwnMemory::Allocator<KlassSets>());
    if (!IsResolved()) {
        Log::Write(MagicStrings::LogCategoryWalk,
                   "AddrFinder: BuildClassRangeCache: mono not resolved");
    } else {
        cache().imageRecheck.Stamp(::GetTickCount64());
        const OwnMemory::Vector<std::uintptr_t> none;
        Shared::AppendNewImages(EnumerateAssemblies(), none,
                                [](auto* image) { return EnumerateClasses(image); },
                                sets->imageSet, sets->classSet);
    }
    // An empty walk is not published: it means the runtime was not ready.
    if (sets->classSet.empty()) {
        cache().buildFailTickMs = RetryPolicy::NonZeroTick(::GetTickCount64());
        return false;
    }
    SealSets(*sets);

    Log::Write(MagicStrings::LogCategoryWalk,
               "AddrFinder: cached " + std::to_string(sets->classSet.size()) +
               " MonoClass* across " + std::to_string(sets->imageSet.size()) +
               " images (root domain, lazy vtable)");
    ReplaceSets(std::move(sets));
    KlassOffsets();
    return true;
}

void InvalidateClassRangeCache() { ReplaceSets(nullptr); }

#if defined(DISCRETE_MONO_RESOLVER_TESTING)
void ExpireImageRecheckForTests() { cache().imageRecheck.Expire(); }
#endif

ClassRangeStats GetClassRangeStats() {
    std::lock_guard<std::mutex> lk(cache().mu);
    ClassRangeStats s;
    if (cache().sets) {
        s.built      = true;
        s.classCount = cache().sets->classSet.size();
        s.minKlass   = cache().sets->minKlass;
        s.maxKlass   = cache().sets->maxKlass;
    }
    s.vtableCount = cache().vtableToKlass.size();
    s.minVtable   = cache().minVtable;
    s.maxVtable   = cache().maxVtable;
    return s;
}

// The verdict on a header word.
struct VtableVerdict {
    std::uintptr_t   klass = 0;                             // 0 = not a vtable
    bool             isDynamic = false;                     // klass names no TypeDef
    DynamicKlassKind dynamicKind = DynamicKlassKind::NotAKlass;
};

// MonoVTable structural + class validation. One rule for every lookup and heap
// walk, including MonoVTable::domain == rootDomainAddr for both TypeDef classes
// and dynamic klasses, so the global memo never caches a struct that merely
// starts with a class pointer (MonoType, RuntimeTypeHandle, ...).
VtableVerdict InspectVTable(std::uintptr_t vtCandidate,
                            std::uintptr_t rootDomainAddr,
                            const KlassSets& sets) {
    VtableVerdict v;
    if (!IsPlausibleMonoVtableCandidate(vtCandidate)) return v;

    std::uintptr_t klassMaybe = 0;
    if (!SehReadKlassAt(vtCandidate, klassMaybe)) return v;

    std::uintptr_t domainAt = 0;
    if (!SehReadKlassAt(vtCandidate + kMonoVtableDomainOffset, domainAt)) return v;

    if (!ValidateMonoVtableHeader(vtCandidate, klassMaybe, domainAt, rootDomainAddr)) return v;

    if (!sets.ContainsClass(klassMaybe)) {
        v.dynamicKind = ClassifyDynamicKlass(klassMaybe, sets);
        if (v.dynamicKind == DynamicKlassKind::NotAKlass) return v;
        v.isDynamic = true;
    }
    v.klass = klassMaybe;
    return v;
}

namespace {

// CanBeMonoObjectHeader for the vtable word at `addr`, whose class is `klass`. Reads
// memory only.
bool IsObjectHeader(std::uintptr_t addr, std::uintptr_t klass, std::uintptr_t rootDomainAddr,
                    const KlassSets& sets) {
    std::uintptr_t sync = 0;
    if (!SehReadKlassAt(addr + sizeof(void*), sync)) return false;
    const auto layout = MonoObjectLayout::Of(GetResolver().moduleName != MagicStrings::ModuleMonoLegacy);
    return CanBeMonoObjectHeader(addr, sync, layout,
        [&](std::uintptr_t word) {
            return KnownVtableKlass(word) != 0u || InspectVTable(word, rootDomainAddr, sets).klass != 0u;
        },
        [klass](std::uintptr_t (&head)[kMonoClassHeadWords]) {
            return SehCopyRegionWindow(reinterpret_cast<const std::uint8_t*>(klass), head, sizeof(head));
        });
}

}  // namespace

std::function<bool(std::uintptr_t)> RuntimeTableFilter(MonoClass* target) {
    const KlassSetsPtr sets = BuildClassRangeCache() ? CurrentSets() : nullptr;
    if (!sets) return {};
    const auto domain = reinterpret_cast<std::uintptr_t>(GetRootDomain());
    const auto klass = reinterpret_cast<std::uintptr_t>(target);
    return [sets, domain, klass](std::uintptr_t addr) { return !IsObjectHeader(addr, klass, domain, *sets); };
}

bool DescribeElementClass(MonoClass* klass, ExportHelpers::ArrayElementClass& out) {
    ThreadAttachGuard guard(GetRootDomain());
    if (!guard.Attached() || !ProbeKlassValid(klass)) return false;
    const auto& r = GetResolver();
    if (r.class_is_valuetype == nullptr) return false;
    out = {};
    out.name = ClassLeafName(klass);
    out.ns          = ClassNamespace(klass);
    out.isValueType = ClassIsValueType(klass);
    if (!out.isValueType) return true;
    if (r.class_value_size != nullptr) {
        out.valueSize = ExportHelpers::PlausibleValueSize(SehValueSizeProbe(r.class_value_size, klass));
    }
    const auto members = EnumerateInstanceFields(klass);
    if (members.size() == 1 && members.front().name == "value__") {
        out.isEnum             = true;
        out.underlyingTypeName = members.front().typeName;
    }
    return true;
}

bool DescribeArrayElement(std::uintptr_t arrayObj, ExportHelpers::ArrayElementClass& out) {
    ThreadAttachGuard guard(GetRootDomain());
    if (!guard.Attached()) return false;
    MonoClass* klass = ClassOfObject(arrayObj);
    MonoClass* elem  = nullptr;
    return ProbeKlassValid(klass) && IsMonoArrayClass(klass, elem) && DescribeElementClass(elem, out);
}

AddressLookup WhatIsAt(std::uintptr_t addr, std::size_t maxBackwardScan) {
    AddressLookup out;
    out.queriedAddr = addr;
    if (addr == 0) {
        out.reason = "address is null";
        return out;
    }
    if (!BuildClassRangeCache()) {
        out.reason = "class_range_cache_unavailable";
        return out;
    }

    if (maxBackwardScan == 0)        maxBackwardScan = 4096;
    if (maxBackwardScan > 16 * 1024) maxBackwardScan = 16 * 1024;

    constexpr std::size_t kStride = 8;
    // Clamped near zero, so scannedFrom == rangeStart and
    // bufIdx == (p - rangeStart) for every step i in [0, maxSteps).
    const auto scanRange = Discrete::AddressBounds::ComputeBackwardScanRange(
        addr, maxBackwardScan, kStride);
    const std::uintptr_t start      = scanRange.start;
    const std::size_t    maxSteps   = scanRange.maxSteps;
    const std::size_t    bulkBytes  = scanRange.bulkBytes;
    const std::uintptr_t rangeStart = scanRange.rangeStart;
    out.scannedFrom = rangeStart;
    out.scannedTo   = scanRange.scannedTo;

    const auto& r = GetResolver();
    MonoDomain* domain = GetRootDomain();
    if (domain == nullptr) {
        out.reason = "no_mono_domain";
        return out;
    }
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) {
        out.reason = "mono_thread_attach_failed";
        return out;
    }

    const std::uintptr_t rootDomainAddr = reinterpret_cast<std::uintptr_t>(domain);
    const KlassSetsPtr sets = CurrentSets();
    if (!sets) {
        out.reason = "class_range_cache_unavailable";
        return out;
    }

    // Bulk-read the entire backward range page by page: one SafeReadBytes per
    // pointer-sized step would cost a VirtualQuery each. Pages that AV are
    // zero-filled, so the inner loop sees "no candidate" there.
    OwnMemory::Vector<std::uint8_t> bulkBuf(bulkBytes, 0);
    AddressBounds::ReadRangeByPage(rangeStart, bulkBuf.data(), bulkBytes,
        [](std::uintptr_t from, void* dst, std::size_t n) {
            return Memory::SafeReadBytes(reinterpret_cast<const void*>(from), dst, n);
        });

    for (std::size_t i = 0; i < maxSteps; ++i) {
        std::uintptr_t p = start - i * kStride;
        out.scannedSteps = i + 1;

        // Index into pre-read buffer in REVERSE (i=0 means start, which
        // is the rightmost qword in the buffer; i=maxSteps-1 means oldest).
        const std::size_t bufIdx = (maxSteps - 1 - i) * kStride;
        std::uintptr_t vtCandidate = 0;
        std::memcpy(&vtCandidate, bulkBuf.data() + bufIdx, sizeof(vtCandidate));
        if (!IsAlignedMonoVtablePtr(vtCandidate)) continue;

        std::uintptr_t klassCandidate = KnownVtableKlass(vtCandidate);
        if (klassCandidate == 0) {
            klassCandidate = InspectVTable(vtCandidate, rootDomainAddr, *sets).klass;
            if (klassCandidate == 0) continue;
            RememberVtable(vtCandidate, klassCandidate);
        }
        if (!IsObjectHeader(p, klassCandidate, rootDomainAddr, *sets)) continue;

        MonoClass* k = reinterpret_cast<MonoClass*>(klassCandidate);
        const char* name = (r.class_get_name != nullptr)
            ? SehClassNameProbe(r.class_get_name, k) : nullptr;
        if (name == nullptr || *name == '\0') continue;

        // An address past the end of an earlier neighbor object must not be
        // attributed to that neighbor.
        const std::size_t objExtent = ComputeMonoInstanceExtent(p, k);
        if (!Discrete::AddressBounds::IsOffsetWithinExtent(
                static_cast<std::ptrdiff_t>(addr - p), objExtent)) {
            continue;
        }

        // We already hold the ThreadAttachGuard (the helper's precondition).
        ResolveInstanceLookup(addr, p, vtCandidate, klassCandidate, out);

        return out;
    }

    out.reason = "no_klass_in_range";
    return out;
}

// ---------------------------------------------------------------------------
// Wide-heap "every instance of every known class" scan (Mono).
// ---------------------------------------------------------------------------
//
// Mono difference vs IL2CPP: an object's first word is a MonoVTable*, not a
// MonoClass*, so it cannot be searched in `classSet` directly. The word is read
// as a vtable pointer, dereferenced to its klass, and THAT is checked. A per-scan
// vtable→klass memo absorbs the cost: a class with N instances pays one deref.

namespace {

// Bytes that are unreadable from `addr` on: to the end of a non-readable region,
// else just the page.
std::size_t UnreadableBytesFrom(std::uintptr_t addr) noexcept {
    const std::size_t toPageEnd =
        PagedSweep::kPageBytes - static_cast<std::size_t>(addr & (PagedSweep::kPageBytes - 1u));
    MEMORY_BASIC_INFORMATION mbi{};
    if (::VirtualQuery(reinterpret_cast<const void*>(addr), &mbi, sizeof(mbi)) == 0) return toPageEnd;
    if (mbi.State == MEM_COMMIT && (mbi.Protect & (PAGE_NOACCESS | PAGE_GUARD)) == 0) return toPageEnd;
    return reinterpret_cast<std::uintptr_t>(mbi.BaseAddress) + mbi.RegionSize - addr;
}

// Collect the words of one region that may point to a vtable. Growth happens outside any SEH
// frame. False when memory ran out: the output then misses part of the region.
bool SweepRegionLoad(const std::uint8_t* base, std::size_t size,
                     std::pmr::vector<std::uintptr_t>& outQwords,
                     std::vector<const std::uint8_t*>& outAddrs)
{
    constexpr std::size_t kWindowBytes = 64u * 1024u;
    std::uintptr_t window[kWindowBytes / sizeof(std::uintptr_t)];
    auto copy = [](std::uintptr_t* dst, const std::uint8_t* src, std::size_t n) {
        return SehCopyRegionWindow(src, dst, n);
    };
    try {
        PagedSweep::SweepWords(base, size, window, kWindowBytes, copy, UnreadableBytesFrom,
            [&](std::uintptr_t addr, std::uintptr_t word) {
                if (!IsPlausibleMonoVtableCandidate(word) ||
                    !Memory::MayBeReadable(word, kMonoVtableDomainOffset + sizeof(void*))) return;
                outQwords.push_back(word);
                outAddrs.push_back(reinterpret_cast<const std::uint8_t*>(addr));
            });
        return true;
    } catch (const std::bad_alloc&) {
        // The second push_back of a pair may be the one that failed.
        outQwords.resize(outAddrs.size());
        return false;
    }
}

// Cap for NEGATIVE vtable-memo entries. A positive memo is bounded by the
// number of real vtables, but a negative is recorded for every DISTINCT
// non-vtable qword in the entire heap walk — and heap words are overwhelmingly
// unique (floats, counters, one-off pointers, string bytes). At roughly 48
// bytes per unordered_map node a multi-GB heap grew this to hundreds of MB
// *inside the game's own address space*. Past the cap we stop recording new
// negatives; everything already recorded still serves, so the
// frequently-repeated values — the ones the memo exists for — stay cached
// because they are seen early. The 32-bit build gets a far smaller cap: it
// shares the game's 2 GB.
//
// Namespace-scope on purpose: both heap walkers below (FindAllInstances and
// ReverseLookupIndex::Build) memoise, and keeping the cap in one place is what
// stops the two from drifting apart again.
constexpr std::size_t kMaxMemoEntries =
    (sizeof(void*) == 8) ? (2u * 1024u * 1024u) : (256u * 1024u);

}  // namespace

BulkInstancesResult FindAllInstances(std::size_t perClassCap,
                                     const DynamicKlassScope* dynamicScope) {
    BulkInstancesResult out;
    if (perClassCap == 0) perClassCap = 100;
    if (perClassCap > 8192) perClassCap = 8192;

    if (!BuildClassRangeCache()) {
        Log::Write(MagicStrings::LogCategoryScan,
                   "Snapshot: FindAllInstances(Mono) aborted — class range cache unavailable");
        return out;
    }

    const std::uintptr_t rootDomainAddr =
        reinterpret_cast<std::uintptr_t>(GetRootDomain());

    const KlassSetsPtr sets = CurrentSets();
    if (!sets) return out;
    const KlassFieldOffsets* offsets = KlassOffsets();

    // klass to record instances under, or null for a vtable that is not recorded
    // (not a vtable at all, an array, or a generic outside the scope).
    OwnMemory::Arena walkMemory;   // vtable words of this walk; released at its end
    std::pmr::unordered_map<std::uintptr_t, MonoClass*> vtMemo(&walkMemory);
    auto memoNegative = [&vtMemo](std::uintptr_t key) {
        if (vtMemo.size() < kMaxMemoEntries) vtMemo[key] = nullptr;
    };
    OwnMemory::Set<std::uintptr_t> dynamicSeen;

    // A dynamic klass is recorded only when it is a generic instantiation of an
    // image in scope. Deciding here keeps addresses the caller would throw away
    // out of a 32-bit game's address space.
    auto recordsDynamic = [&](const VtableVerdict& v) -> bool {
        if (dynamicScope == nullptr || offsets == nullptr ||
            v.dynamicKind != DynamicKlassKind::Instance) {
            return false;
        }
        if (dynamicSeen.find(v.klass) != dynamicSeen.end()) return true;
        std::uintptr_t image = 0;
        if (!Memory::SafeReadBytes(reinterpret_cast<const void*>(v.klass + offsets->imageOffset),
                                   &image, sizeof(image)) ||
            dynamicScope->images.find(image) == dynamicScope->images.end()) {
            return false;
        }
        if (dynamicSeen.size() >= dynamicScope->maxKlasses) {
            out.dynamicTruncated = true;
            return false;
        }
        dynamicSeen.insert(v.klass);
        return true;
    };

    constexpr DWORD kRW =
        PAGE_READWRITE | PAGE_WRITECOPY |
        PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;

    const Memory::RegionListScope regionList;
    auto regions = Memory::EnumerateCommittedRegions();
    auto stacks  = Memory::CollectThreadStackRanges();

    std::pmr::vector<std::uintptr_t> qwords(&walkMemory);
    std::vector<const std::uint8_t*> slots;
    qwords.reserve(1024);
    slots.reserve(1024);

    // Yield every N bytes scanned (running tally across regions). The walk reads
    // the whole heap in a tight loop, which saturates memory bandwidth and the
    // CPU cache and can starve the game's main thread, whatever the attach state
    // (the walk holds no attach). Sleep(1), not Sleep(0): Sleep(0) yields only to
    // a thread that is ready, and the main thread may be waiting on page-ins after
    // the scan evicted its working set. Sleep(1) always gives up the timeslice.
    constexpr std::size_t kYieldEveryBytes = 16ull * 1024ull * 1024ull;
    std::size_t bytesSinceYield = 0;

    for (const auto& r : regions) {
        if (ScanCancel::IsCancelRequested()) {
            out.cancelled = true;
            break;
        }
        if ((r.protect & kRW) == 0) continue;
        out.regionsTotal++;

        if (r.type == MEM_IMAGE) { out.regionsSkipImage++; continue; }
        // Skip MEM_MAPPED too. Mono's BDWGC heap is always MEM_PRIVATE
        // (VirtualAlloc/HeapAlloc backed), so file-backed mappings (asset files,
        // save data) only contribute data that happens to look like a known
        // vtable pointer, and each such false positive eats one slot of the
        // per-class cap. Counted in regionsSkipImage: same family of skip.
        if (r.type == MEM_MAPPED) { out.regionsSkipImage++; continue; }

        const std::uint8_t* regionEnd = r.base + r.size;
        bool onStack = false;
        for (const auto& s : stacks) {
            if (s.low >= regionEnd) break;
            if (s.high > r.base && s.low < regionEnd) { onStack = true; break; }
        }
        if (onStack) { out.regionsSkipStack++; continue; }

        out.regionsScanned++;
        out.bytesScanned += r.size;
        bytesSinceYield += r.size;
        if (bytesSinceYield >= kYieldEveryBytes) {
            ::Sleep(1);
            bytesSinceYield = 0;
        }

        qwords.clear();
        slots.clear();
        if (!SweepRegionLoad(r.base, r.size, qwords, slots)) out.incomplete = true;
        out.totalQwordsScanned += (r.size / sizeof(std::uintptr_t));

        // Phase: classify each qword as a vtable → instance.
        for (std::size_t i = 0; i < qwords.size(); ++i) {
            if ((i & 4095u) == 0u && ScanCancel::IsCancelRequested()) {
                out.cancelled = true;
                break;
            }
            std::uintptr_t qw = qwords[i];

            MonoClass* k = nullptr;
            if (auto memoIt = vtMemo.find(qw); memoIt != vtMemo.end()) {
                k = memoIt->second;
            } else {
                const VtableVerdict v = InspectVTable(qw, rootDomainAddr, *sets);
                if (v.klass != 0 && (!v.isDynamic || recordsDynamic(v))) {
                    k = reinterpret_cast<MonoClass*>(v.klass);
                }
                if (v.klass != 0) {
                    RememberVtable(qw, v.klass);
                    vtMemo[qw] = k;
                    out.vtablesResolved++;
                } else {
                    memoNegative(qw);
                }
            }
            if (k == nullptr) continue;

            // A slot of a runtime table would use up the per-class cap.
            const std::uintptr_t instAddr =
                reinterpret_cast<std::uintptr_t>(slots[i]);
            const auto listed = out.byClass.find(k);
            if (listed != out.byClass.end() && listed->second.size() >= perClassCap) continue;
            if (!IsObjectHeader(instAddr, reinterpret_cast<std::uintptr_t>(k), rootDomainAddr, *sets)) continue;
            out.byClass[k].push_back(instAddr);
            ++out.totalInstances;
        }
        if (out.cancelled) break;
    }

    if (out.cancelled || ScanCancel::IsCancelRequested()) {
        out.cancelled = true;
        out.byClass.clear();
        out.totalInstances = 0;
        Log::Write(MagicStrings::LogCategoryScan,
                   "Snapshot: FindAllInstances(Mono) cancelled — partial results discarded");
        return out;
    }

    for (std::uintptr_t k : dynamicSeen) {
        auto* klass = reinterpret_cast<MonoClass*>(k);
        if (out.byClass.find(klass) != out.byClass.end()) out.dynamicKlasses.push_back(klass);
    }

    Log::Write(MagicStrings::LogCategoryScan,
               "Snapshot: FindAllInstances(Mono) classes=" + std::to_string(out.byClass.size()) +
               " instances=" + std::to_string(out.totalInstances) +
               " dynamicKlasses=" + std::to_string(out.dynamicKlasses.size()) +
               " vtablesResolved=" + std::to_string(out.vtablesResolved) +
               " regionsScanned=" + std::to_string(out.regionsScanned) +
               " bytes=" + std::to_string(out.bytesScanned) +
               (out.incomplete ? " INCOMPLETE" : ""));
    return out;
}

MonoImage* ImageOfClass(MonoClass* klass) {
    const auto& r = GetResolver();
    return (klass != nullptr && r.class_get_image != nullptr)
        ? SehClassImageProbe(r.class_get_image, klass) : nullptr;
}

bool DescribeDynamicKlass(MonoClass* klass, std::string& ns, std::string& name) {
    const auto& r = GetResolver();
    if (klass == nullptr || r.class_get_name == nullptr || r.class_get_type == nullptr) return false;
    const char* leaf = SehClassNameProbe(r.class_get_name, klass);
    if (leaf == nullptr || *leaf == '\0') return false;
    std::string chain = leaf;
    MonoClass* outer = klass;
    for (int depth = 0; r.class_get_nesting_type != nullptr && depth < 16; ++depth) {
        MonoClass* d = SehNestingProbe(r.class_get_nesting_type, outer);
        if (d == nullptr) break;
        const char* dn = SehClassNameProbe(r.class_get_name, d);
        if (dn != nullptr && *dn != '\0') chain = std::string(dn) + "/" + chain;
        outer = d;
    }
    ns.clear();
    if (r.class_get_namespace != nullptr) {
        if (const char* n = SehClassNamespaceProbe(r.class_get_namespace, outer)) ns = n;
    }
    MonoType* type = SehClassTypeProbe(r.class_get_type, klass);
    if (type == nullptr) return false;
    name = AddressBounds::ComposeClosedGenericName(chain, TypeName(type));
    return !name.empty();
}

// ---------------------------------------------------------------------------
// ReverseLookupIndex
// ---------------------------------------------------------------------------

// Process-wide reuse cache for the sorted base list. The aggregate "any
// numeric width" value scan fans out N back-to-back beginValueScan calls whose
// instance-base lists are the same for its purpose, and one build is a whole
// heap walk. When a caller opts in via reuseWindowMs > 0 and a prior opted-in
// Build() finished within that window, we copy its bases instead of re-walking. Single / refine scans pass 0 and
// always rebuild — a GC cycle between independent user actions could otherwise
// hand back stale bases. Heap-leaked (matches the class-cache pattern) so
// process exit doesn't run the vector destructor.
using RevIndexCache = Shared::ReuseCache<OwnMemory::Vector<ReverseLookupIndex::Entry>>;
RevIndexCache& revIndexCache() {
    static RevIndexCache* p = new RevIndexCache();   // intentional leak
    return *p;
}

void ReleaseReverseIndexCache() { revIndexCache().Release(); }

bool ReverseLookupIndex::Build(std::uint32_t reuseWindowMs) {
    bases_.clear();
    lastBase_ = lastVtable_ = lastKlass_ = lastNextBase_ = 0;
    lastExtent_ = 0;
    hits_ = localityHits_ = 0;

    if (revIndexCache().TryCopy(bases_, reuseWindowMs, GetTickCount())) {
        Log::Write(MagicStrings::LogCategoryScan,
                   "ReverseLookupIndex(Mono): reused cached index instances=" +
                   std::to_string(bases_.size()));
        return true;
    }

    if (!BuildClassRangeCache()) {
        Log::Write(MagicStrings::LogCategoryScan,
                   "ReverseLookupIndex(Mono): build aborted — class range cache unavailable");
        return false;
    }

    // Root domain pointer for the MonoVTable::domain structural check (same as
    // FindAllInstances). A non-vtable structure whose first qword happens to be
    // a class pointer almost never has the root domain at +2*ptr.
    const std::uintptr_t rootDomainAddr =
        reinterpret_cast<std::uintptr_t>(GetRootDomain());

    const KlassSetsPtr sets = CurrentSets();
    if (!sets) return false;

    constexpr DWORD kRW =
        PAGE_READWRITE | PAGE_WRITECOPY |
        PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;

    const Memory::RegionListScope regionList;
    auto regions = Memory::EnumerateCommittedRegions();
    auto stacks  = Memory::CollectThreadStackRanges();

    // Per-scan vtable→klass memo (a class with N instances pays ONE deref +
    // domain check, then N-1 cache hits). Not merged into the global cache —
    // this is a throwaway index. Negatives are capped exactly as in
    // FindAllInstances: this walk covers the same multi-GB heap, so an
    // uncapped negative memo grows just as far inside the game's address space.
    OwnMemory::Arena walkMemory;
    std::pmr::unordered_map<std::uintptr_t, std::uintptr_t> vtMemo(&walkMemory);
    auto memoNegative = [&vtMemo](std::uintptr_t key) {
        if (vtMemo.size() < kMaxMemoEntries) vtMemo[key] = 0;
    };

    // Single-threaded by design (see header): a Mono heap walk can starve the
    // game's main thread, so it keeps FindAllInstances' Sleep(1)-yield pacing
    // rather than the IL2CPP index's parallel sweep.
    constexpr std::size_t kYieldEveryBytes = 16ull * 1024ull * 1024ull;
    std::size_t bytesSinceYield = 0;
    std::size_t qtotal = 0;

    std::pmr::vector<std::uintptr_t> qwords(&walkMemory);
    std::vector<const std::uint8_t*> slots;
    qwords.reserve(1024);
    slots.reserve(1024);

    for (const auto& r : regions) {
        if (ScanCancel::IsCancelRequested()) break;   // UI cancelled / disconnected
        if ((r.protect & kRW) == 0) continue;
        if (r.type == MEM_IMAGE || r.type == MEM_MAPPED) continue;
        const std::uint8_t* regionEnd = r.base + r.size;
        bool onStack = false;
        for (const auto& s : stacks) {
            if (s.low >= regionEnd) break;
            if (s.high > r.base && s.low < regionEnd) { onStack = true; break; }
        }
        if (onStack) continue;

        bytesSinceYield += r.size;
        if (bytesSinceYield >= kYieldEveryBytes) {
            ::Sleep(1);
            bytesSinceYield = 0;
        }

        qwords.clear();
        slots.clear();
        if (!SweepRegionLoad(r.base, r.size, qwords, slots)) {
            // A truncated index would silently miss; the caller's direct backward
            // scan stays correct.
            Log::Write(MagicStrings::LogCategoryScan,
                       "ReverseLookupIndex(Mono): out of memory — partial index discarded, cache untouched");
            bases_.clear();
            return false;
        }
        qtotal += (r.size / sizeof(std::uintptr_t));

        for (std::size_t i = 0; i < qwords.size(); ++i) {
            std::uintptr_t qw = qwords[i];   // candidate MonoVTable*
            std::uintptr_t klass = 0;

            auto memoIt = vtMemo.find(qw);
            if (memoIt != vtMemo.end()) {
                klass = memoIt->second;
                if (klass == 0) continue;   // memoised negative
            } else {
                klass = InspectVTable(qw, rootDomainAddr, *sets).klass;
                if (klass == 0) {
                    memoNegative(qw);
                    continue;
                }
                vtMemo[qw] = klass;
            }

            const std::uintptr_t instAddr = reinterpret_cast<std::uintptr_t>(slots[i]);
            if (!IsObjectHeader(instAddr, klass, rootDomainAddr, *sets)) continue;
            bases_.push_back(Entry{instAddr, qw, klass});
        }
    }

    // A cancelled walk left `bases_` a low-address PREFIX of the heap (the region
    // loop above breaks on cancel). Publishing that would stamp a near-empty index
    // as `valid` in the process-wide reuse cache and report success, so every later
    // Lookup() — including ones from a *different*, uncancelled request that reuses
    // the cache — would silently miss. Discard it and fail: callers fall back to
    // the (slower) direct backward scan and stay correct.
    if (ScanCancel::IsCancelRequested()) {
        Log::Write(MagicStrings::LogCategoryScan,
                   "ReverseLookupIndex(Mono): build cancelled — partial index discarded, cache untouched");
        bases_.clear();
        return false;
    }

    // Sort ascending by base for the binary-search lookup.
    std::sort(bases_.begin(), bases_.end(),
              [](const Entry& a, const Entry& b) { return a.base < b.base; });

    Log::Write(MagicStrings::LogCategoryScan,
               "ReverseLookupIndex(Mono): instances=" + std::to_string(bases_.size()) +
               " qwords=" + std::to_string(qtotal));

    revIndexCache().Keep(bases_, reuseWindowMs, GetTickCount());
    return true;
}

AddressLookup ReverseLookupIndex::Lookup(std::uintptr_t addr, std::size_t maxBackwardScan) {
    AddressLookup out;
    out.queriedAddr = addr;

    // Match WhatIsAt's window math: round addr down to 8, allow a base as far
    // as (maxSteps-1)*8 below it.
    if (maxBackwardScan == 0)        maxBackwardScan = 4096;
    if (maxBackwardScan > 16 * 1024) maxBackwardScan = 16 * 1024;
    constexpr std::size_t kStride = 8;
    std::uintptr_t start = addr & ~static_cast<std::uintptr_t>(kStride - 1);
    std::size_t maxSteps = maxBackwardScan / kStride;
    if (maxSteps == 0) maxSteps = 1;
    std::uintptr_t lowest = (start >= (maxSteps - 1) * kStride)
        ? start - (maxSteps - 1) * kStride : 0;
    out.scannedFrom = lowest;
    out.scannedTo   = start + kStride;

    // Locality fast-path: when `start` lies in [lastBase_, lastNextBase_) AND
    // `addr` lies inside lastBase_'s cached byte extent, lastBase_ is
    // provably the containing instance — skip the binary search.
    if (lastBase_ != 0 && start >= lastBase_ &&
        (lastNextBase_ == 0 || start < lastNextBase_) &&
        addr >= lastBase_ &&
        Discrete::AddressBounds::IsOffsetWithinExtent(
            static_cast<std::ptrdiff_t>(addr - lastBase_), lastExtent_)) {
        if (lastBase_ < lowest) {
            out.reason = "no_klass_in_range";
            return out;
        }
        ++localityHits_;
        ++hits_;
        ResolveInstanceLookup(addr, lastBase_, lastVtable_, lastKlass_, out);
        return out;
    }

    // Binary search for the nearest entry ≤ start whose object byte-extent
    // actually contains `addr`, backtracking over embedded klass/vtable pointers.
    auto sel = Discrete::AddressBounds::SelectContainingEntry(
        bases_, addr, start, lowest,
        [](const Entry& e) -> std::size_t {
            return ComputeMonoInstanceExtent(e.base, reinterpret_cast<MonoClass*>(e.klass));
        });
    if (!sel.found) {
        out.reason = "no_klass_in_range";
        return out;
    }

    lastBase_     = sel.entry.base;
    lastVtable_   = sel.entry.vtable;
    lastKlass_    = sel.entry.klass;
    lastNextBase_ = sel.nextBase;
    lastExtent_   = sel.extent;
    ++hits_;
    ResolveInstanceLookup(addr, sel.entry.base, sel.entry.vtable, sel.entry.klass, out);
    return out;
}

}  // namespace Discrete::Mono
