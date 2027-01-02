// IL2CPPAddressFinder.cpp — implementation.

#include "IL2CPPAddressFinder.h"

#include "../shared/AddressBounds.h"
#include "../shared/DynamicKlassMemo.h"
#include "../shared/HeapSections.h"
#include "../shared/LateImages.h"
#include "../shared/Logger.h"
#include "../shared/MagicStrings.h"
#include "../shared/ManagedLayout.h"
#include "../shared/Memory.h"
#include "../shared/OwnMemory.h"
#include "../shared/PagedSweep.h"
#include "../shared/ParallelScanDriver.h"
#include "../shared/ReuseCache.h"
#include "../shared/RuntimeHealth.h"
#include "../shared/ScanCancel.h"
#include "../shared/SehFilter.h"
#include "../shared/ThrottledRetry.h"
#include "IL2CPPClassWalker.h"
#include "IL2CPPDomain.h"
#include "IL2CPPResolver.h"
#include "IL2CPPThreadAttach.h"
#include "IL2CPPTypeParser.h"

#include <windows.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstring>
#include <memory>
#include <mutex>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

namespace Discrete::IL2CPP {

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

constexpr std::size_t kNotDynamicCap  = 1u << 19;
constexpr std::size_t kDynamicCap     = 1u << 17;
constexpr std::size_t kExtentInfoCap  = 262144u;
constexpr std::uintptr_t kKlassSpanSlack = 256u * 1024u * 1024u;
constexpr std::uintptr_t kKlassHeaderBytes = 512u;  // also the calibration scan limit

bool InsideKlassStruct(const OwnMemory::Vector<std::uintptr_t>& sortedKlasses, std::uintptr_t addr) {
    const auto it = std::upper_bound(sortedKlasses.begin(), sortedKlasses.end(), addr);
    return it != sortedKlasses.begin() && addr - *std::prev(it) < kKlassHeaderBytes;
}

// Whether the class pointer at `addr` can start an object; see
// AddressBounds::CanBeIl2CppObjectHeader.
template <typename InsideKlassFn, typename IsKlassFn>
bool IsHeaderAt(std::uintptr_t addr, InsideKlassFn&& insideKlass, IsKlassFn&& isKlass) {
    std::uint64_t monitor = 0;
    return Memory::SafeReadBytesSeq(reinterpret_cast<const void*>(addr + ManagedLayout::kPointerSize),
                                    &monitor, ManagedLayout::kPointerSize) &&
           AddressBounds::CanBeIl2CppObjectHeader(addr, monitor, insideKlass, isKlass,
                                                  Memory::PointsIntoLoadedFile);
}

// The vectors are immutable once published: a lookup copies the shared_ptr, never them.
struct KlassSets {
    OwnMemory::Vector<std::uintptr_t> classSet;   // sorted TypeDef Il2CppClass*
    OwnMemory::Vector<std::uintptr_t> imageSet;   // sorted loaded Il2CppImage*
    std::uintptr_t              minKlass = 0;
    std::uintptr_t              maxKlass = 0;
    KlassSpan                   span;
    mutable AddressBounds::DynamicKlassMemo dynamic{kDynamicCap, kNotDynamicCap};

    bool ContainsClass(std::uintptr_t p) const {
        return p >= minKlass && p <= maxKlass &&
               std::binary_search(classSet.begin(), classSet.end(), p);
    }
    bool InsideClass(std::uintptr_t addr) const {
        return InsideKlassStruct(classSet, addr);
    }
    bool ContainsImage(std::uintptr_t p) const {
        return std::binary_search(imageSet.begin(), imageSet.end(), p);
    }
};
using KlassSetsPtr = std::shared_ptr<const KlassSets>;

// Intentionally leaked, like everything reachable from it: destroying the node
// containers at process exit would stall the game's shutdown.
struct Cache {
    std::mutex   mu;       // guards `sets` and `extentInfo`
    KlassSetsPtr sets;     // null until built
    OwnMemory::Map<std::uintptr_t, ClassExtentInfo> extentInfo;  // klass → static size info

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

// SEH-protected name probe. il2cpp_class_get_name dereferences several layers
// of pointer state — when the candidate isn't a real Il2CppClass*, the chain
// faults at unpredictable depth. We catch the AV here so the worker thread
// keeps running.
#pragma warning(push)
#pragma warning(disable: 4509)
const char* SehClassNameProbe(fn_class_get_name fn, Il2CppClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const char* SehClassNamespaceProbe(fn_class_get_namespace fn, Il2CppClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
// Steps from a nested class to its declaring (outer) class, nullptr at the top
// level. The chain builds the slash-form name (Outer/Inner) FindClass accepts.
Il2CppClass* SehClassDeclaringProbe(fn_class_get_declaring fn, Il2CppClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const Il2CppImage* SehClassImageProbe(fn_class_get_image fn, Il2CppClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const char* SehImageNameProbe(fn_image_get_name fn, const Il2CppImage* img) {
    __try { return fn(img); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
// SEH-protected field-walk primitives: enumerate a class's instance fields and
// compute each field's storage size without crashing on ill-formed metadata.
Il2CppClass* SehParentLookup(fn_class_get_parent fn, Il2CppClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
FieldInfo* SehNextFieldProbe(fn_class_get_fields fn, Il2CppClass* k, void** iter) {
    unsigned long code = 0;
    __try { return fn(k, iter); }
    __except ((code = GetExceptionCode()),
              Seh::RuntimeCallExceptionFilter(code, GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("il2cpp_class_get_fields", code);
        return nullptr;
    }
}
const char* SehFieldNameProbe(fn_field_get_name fn, FieldInfo* f) {
    __try { return fn(f); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
std::size_t SehFieldOffsetProbe(fn_field_get_offset fn, FieldInfo* f) {
    __try { return fn(f); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
int SehFieldFlagsProbe(fn_field_get_flags fn, FieldInfo* f) {
    __try { return fn(f); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
const Il2CppType* SehFieldTypeProbe(fn_field_get_type fn, FieldInfo* f) {
    __try { return fn(f); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
Il2CppClass* SehClassFromTypeProbe(fn_class_from_il2cpp_type fn, const Il2CppType* t) {
    __try { return fn(t); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
int SehIsValueTypeProbe(fn_class_is_valuetype fn, Il2CppClass* k) {
    // The export returns a C++ bool: only its low byte is defined.
    __try { return fn(k) & 0xFF; }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
int SehValueSizeProbe(fn_class_value_size fn, Il2CppClass* k) {
    __try { std::uint32_t a = 0; return fn(k, &a); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
std::int32_t SehClassInstanceSizeProbe(fn_class_instance_size fn, const Il2CppClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
std::uint32_t SehObjectGetSizeProbe(fn_object_get_size fn, Il2CppObject* o) {
    __try { return fn(o); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0u; }
}
// Array element class lookup + rank/enum checks.
Il2CppClass* SehElementClassProbe(fn_class_get_element_class fn, Il2CppClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const Il2CppType* SehClassTypeProbe(fn_class_get_type fn, Il2CppClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
int SehClassRankProbe(fn_class_get_rank fn, const Il2CppClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}
bool SehIsEnumProbe(fn_class_is_enum fn, const Il2CppClass* k) {
    __try { return fn(k); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return false; }
}
#pragma warning(pop)

// Distinguish genuine managed arrays from enums (IL2CPP sets an enum's
// element_class to its underlying integer type, so element_class != k alone
// misclassifies boxed enums as arrays). Caller holds a ThreadAttachGuard.
bool IsIl2CppArrayClass(Il2CppClass* k, Il2CppClass*& outElemClass) {
    outElemClass = nullptr;
    if (k == nullptr) return false;
    const auto& r = GetResolver();
    if (r.class_get_element_class == nullptr) return false;
    if (r.class_get_rank != nullptr) {
        if (SehClassRankProbe(r.class_get_rank, k) <= 0) return false;
    } else if (r.class_is_enum != nullptr) {
        if (SehIsEnumProbe(r.class_is_enum, k)) return false;
    } else if (r.class_get_parent != nullptr && r.class_get_name != nullptr) {
        if (Il2CppClass* parent = SehParentLookup(r.class_get_parent, k)) {
            const char* pn  = SehClassNameProbe(r.class_get_name, parent);
            const char* pns = (r.class_get_namespace != nullptr)
                ? SehClassNamespaceProbe(r.class_get_namespace, parent) : nullptr;
            if (pn != nullptr && std::strcmp(pn, "Enum") == 0 &&
                (r.class_get_namespace == nullptr ||
                 (pns != nullptr && std::strcmp(pns, "System") == 0))) {
                return false;
            }
        }
    }
    Il2CppClass* elem = SehElementClassProbe(r.class_get_element_class, k);
    if (elem == nullptr || elem == k) return false;
    outElemClass = elem;
    return true;
}

DynamicKlassKind ValidateDynamicKlass(std::uintptr_t candidate, const KlassSets& sets,
                                      const KlassFieldOffsets& offsets) {
    auto readPtr = [](std::uintptr_t addr, std::uintptr_t& out) -> bool {
        return Memory::SafeReadBytes(reinterpret_cast<const void*>(addr), &out, sizeof(out));
    };
    auto readBytes = [](std::uintptr_t addr, void* dst, std::size_t n) -> bool {
        return Memory::SafeReadBytes(reinterpret_cast<const void*>(addr), dst, n);
    };
    bool isArray = false;
    std::uintptr_t elemClass = 0u;
    const bool ok = AddressBounds::ValidateDynamicKlassMemory(
        candidate, offsets, readPtr, readBytes,
        [&sets](std::uintptr_t img) { return sets.ContainsImage(img); },
        [&sets](std::uintptr_t k) { return sets.ContainsClass(k); },
        isArray, elemClass);
    if (!ok) return DynamicKlassKind::NotAKlass;
    return isArray ? DynamicKlassKind::Array : DynamicKlassKind::Instance;
}

// Calibrate Il2CppClass::{image, element_class, name} offsets from known TypeDef
// classes, so dynamic klasses can be validated by reading memory alone.
bool DiscoverKlassOffsets(KlassFieldOffsets& out) {
    const auto& r = GetResolver();
    if (!r.resolved || r.class_get_image == nullptr ||
        r.class_get_element_class == nullptr || r.class_get_name == nullptr) {
        return false;
    }
    Il2CppDomain* domain = GetDomain();
    if (domain == nullptr) return false;
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return false;

    constexpr std::size_t kScanLimit     = static_cast<std::size_t>(kKlassHeaderBytes);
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
            const Il2CppImage* img = SehClassImageProbe(r.class_get_image, ce.klass);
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
            "AddrFinder(IL2CPP): klass offset calibration incomplete — will retry");
        return false;
    }
    Log::Write(MagicStrings::LogCategoryWalk,
        "AddrFinder(IL2CPP): calibrated klass offsets image=" +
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

// Classify a header word that is not a TypeDef class. Reads memory only.
DynamicKlassKind ClassifyDynamicKlass(std::uintptr_t candidate, const KlassSets& sets,
                                      ProbeEffort effort) {
    const KlassFieldOffsets* offsets = KlassOffsets();
    if (offsets == nullptr || sets.imageSet.empty()) return DynamicKlassKind::NotAKlass;

    return sets.dynamic.Classify(candidate, sets.span, effort,
        [&sets, offsets](std::uintptr_t k) { return ValidateDynamicKlass(k, sets, *offsets); });
}

ClassExtentInfo GetIl2CppClassExtentInfo(Il2CppClass* k) {
    const auto kp = reinterpret_cast<std::uintptr_t>(k);
    {
        std::lock_guard<std::mutex> lk(cache().mu);
        auto it = cache().extentInfo.find(kp);
        if (it != cache().extentInfo.end()) return it->second;
    }

    ClassExtentInfo info;
    const auto& r = GetResolver();
    Il2CppClass* elem = nullptr;
    if (IsIl2CppArrayClass(k, elem)) {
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

std::size_t ComputeIl2CppInstanceExtent(std::uintptr_t instanceAddr, Il2CppClass* k) {
    const ClassExtentInfo ci = GetIl2CppClassExtentInfo(k);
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
                r.object_get_size, reinterpret_cast<Il2CppObject*>(instanceAddr));
            if (osz > 0u) spec.instanceSize = static_cast<std::size_t>(osz);
        }
    }
    return Discrete::AddressBounds::ComputeObjectExtent(spec);
}

// The runtime's own answer to where objects can lie. Null when it has none to give (an
// old runtime without the export) or one that does not add up; the header rule then
// decides alone. Objects made after the walk may lie outside.
using HeapSectionsPtr = std::shared_ptr<const HeapSections>;

struct HeapWalk {
    HeapSections* sections;
    bool          complete;
};

void OnHeapSection(void* section, void* userData) {
    struct Head { std::uintptr_t start; std::uint32_t size; };   // a wider size keeps its low half here
    const auto* head = static_cast<const Head*>(section);
    auto*       walk = static_cast<HeapWalk*>(userData);
    try {
        walk->sections->Add(head->start, head->size);
    } catch (...) {   // must not unwind through the runtime's frames
        walk->complete = false;
    }
}

bool SehForeachHeap(fn_gc_foreach_heap fn, HeapWalk* walk) {
    __try { fn(&OnHeapSection, walk); return true; }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return false; }
}

std::int64_t SehGcUsedSize(fn_gc_get_used_size fn) {
    __try { return fn(); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0; }
}

// Some runtimes search their free lists again for every free block they pass, so in a
// fragmented heap a walk can take longer than the request it serves. What is asked for
// once per class does without the ranges then.
constexpr std::chrono::milliseconds kSlowHeapWalk{200};
std::atomic<bool> g_heapWalkIsSlow{false};

HeapSectionsPtr WalkManagedHeap() {
    const auto& r = GetResolver();
    if (r.gc_foreach_heap == nullptr || r.gc_get_used_size == nullptr) return nullptr;
    // The game keeps running, so a walk can meet a block that is being handed out and lose
    // its way. One that missed much of the heap shows in the sum; less of it where the
    // runtime lists free blocks too, which `used` leaves out.
    constexpr std::uint64_t kGrowthSlack = 16u * 1024u * 1024u;
    std::uint64_t used = 0, found = 0;
    const auto begun = std::chrono::steady_clock::now();
    const auto took  = [&] {
        const auto ms = std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - begun);
        g_heapWalkIsSlow.store(ms > kSlowHeapWalk, std::memory_order_relaxed);
        return " ms=" + std::to_string(ms.count());
    };
    for (int attempt = 0; attempt < 3; ++attempt) {
        auto sections = std::allocate_shared<HeapSections>(OwnMemory::Allocator<HeapSections>());
        HeapWalk walk{sections.get(), true};
        if (!SehForeachHeap(r.gc_foreach_heap, &walk) || !walk.complete) continue;
        sections->Seal();
        used  = static_cast<std::uint64_t>((std::max)(SehGcUsedSize(r.gc_get_used_size), std::int64_t{0}));
        found = sections->Bytes();
        if (used != 0 && found + (std::min)(kGrowthSlack, used / 8u) >= used) {
            Log::Write(MagicStrings::LogCategoryScan,
                       "AddrFinder(IL2CPP): managed heap sections=" + std::to_string(sections->Count()) +
                       " bytes=" + std::to_string(found) + " used=" + std::to_string(used) + took());
            return sections;
        }
    }
    Log::Write(MagicStrings::LogCategoryScan,
               "AddrFinder(IL2CPP): managed heap sections not usable, bytes=" + std::to_string(found) +
               " used=" + std::to_string(used) + took());
    return nullptr;
}

// Sorted membership set for one heap sweep.
struct SweepSet {
    OwnMemory::Vector<std::uintptr_t> klasses;
    HeapSectionsPtr             heap;
    std::uintptr_t              lo = 0;
    std::uintptr_t              hi = 0;

    void Seal() {
        std::sort(klasses.begin(), klasses.end());
        klasses.erase(std::unique(klasses.begin(), klasses.end()), klasses.end());
        lo = klasses.empty() ? 0 : klasses.front();
        hi = klasses.empty() ? 0 : klasses.back();
    }
    bool Contains(std::uintptr_t p) const {
        return p >= lo && p <= hi && std::binary_search(klasses.begin(), klasses.end(), p);
    }
    bool IsHeader(std::uintptr_t addr) const {
        return (heap == nullptr || heap->Contains(addr)) &&
               IsHeaderAt(addr, [this](std::uintptr_t a) { return InsideKlassStruct(klasses, a); },
                          [this](std::uintptr_t w) { return Contains(w); });
    }
};

// The backward scans' form of the same rule: they know the TypeDef classes, and
// tell a dynamic one by its struct.
bool IsHeaderForLookup(std::uintptr_t addr, std::uintptr_t klass, const KlassSets& sets) {
    return IsHeaderAt(addr,
        [&](std::uintptr_t a) { return a - klass < kKlassHeaderBytes || sets.InsideClass(a); },
        [&](std::uintptr_t w) {
            return (w & 7u) == 0u &&
                   (sets.ContainsClass(w) ||
                    ClassifyDynamicKlass(w, sets, ProbeEffort::Batch) != DynamicKlassKind::NotAKlass);
        });
}

// Strip ".dll" suffix from image name so it round-trips against the
// EnumerateAssemblies output (which strips the suffix).
std::string StripDllSuffix(const std::string& s) {
    if (s.size() >= 4) {
        const std::string tail = s.substr(s.size() - 4);
        if (tail == ".dll" || tail == ".DLL") return s.substr(0, s.size() - 4);
    }
    return s;
}

// A resolved field row. Same shape as FieldHit, without the offset classifier:
// that is filled in once a winner is picked.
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
    // Struct class of an inline value-type (non-enum) field, so a hit landing
    // inside it can be named to the component (`_position.y`).
    Il2CppClass*  valueTypeClass = nullptr;
};

// Sizing rule for a primitive type by managed name. Used as a sanity check
// against class_value_size and a fallback when the type → class bridge
// isn't bound (older Unity / unusual builds).
std::size_t SizeOfPrimitive(const std::string& t) {
    if (t == "System.Boolean" || t == "System.Byte" || t == "System.SByte") return 1;
    if (t == "System.Int16"   || t == "System.UInt16" || t == "System.Char") return 2;
    if (t == "System.Int32"   || t == "System.UInt32" || t == "System.Single") return 4;
    if (t == "System.Int64"   || t == "System.UInt64" || t == "System.Double") return 8;
    // Pointer-sized. Equals 8 in this backend (IL2CPP is x64 only), but spelled
    // as the constant because a literal 8 is wrong on x86.
    if (t == "System.IntPtr"  || t == "System.UIntPtr") return ManagedLayout::kPointerSize;
    return 0;
}

bool TypeNameIsPrimitive(const std::string& t) {
    return SizeOfPrimitive(t) != 0;
}

// Walk the parent chain (depth-capped, mirrors walkInstance) and emit a flat
// list of every INSTANCE field in offset order, oldest-class fields first.
// Caller must hold a ThreadAttachGuard.
OwnMemory::Vector<ResolvedField> EnumerateInstanceFields(Il2CppClass* klass) {
    OwnMemory::Vector<ResolvedField> out;
    if (klass == nullptr) return out;
    const auto& r = GetResolver();
    if (!r.resolved || r.class_get_fields == nullptr) return out;

    OwnMemory::Vector<Il2CppClass*> chain;
    for (Il2CppClass* cur = klass; cur != nullptr && chain.size() < 16; ) {
        chain.push_back(cur);
        if (r.class_get_parent == nullptr) break;
        cur = SehParentLookup(r.class_get_parent, cur);
    }

    // Base class first so derived layout follows in memory order.
    for (auto it = chain.rbegin(); it != chain.rend(); ++it) {
        Il2CppClass* cur = *it;
        std::string declaredIn = (r.class_get_name != nullptr)
            ? (SehClassNameProbe(r.class_get_name, cur) ?
               SehClassNameProbe(r.class_get_name, cur) : "")
            : "";

        void* iter = nullptr;
        for (;;) {
            FieldInfo* f = SehNextFieldProbe(r.class_get_fields, cur, &iter);
            if (f == nullptr) break;

            ResolvedField rf;
            rf.declaredIn = declaredIn;
            if (r.field_get_name != nullptr) {
                const char* n = SehFieldNameProbe(r.field_get_name, f);
                if (n != nullptr) rf.name = n;
            }
            if (r.field_get_offset != nullptr) {
                rf.offset = SehFieldOffsetProbe(r.field_get_offset, f);
            }
            if (r.field_get_flags != nullptr) {
                rf.flags = static_cast<std::uint32_t>(
                    SehFieldFlagsProbe(r.field_get_flags, f));
            }
            // Skip statics — they live outside the instance and would
            // otherwise pollute the offset match (their offsets are relative
            // to the static block, not the object base).
            constexpr std::uint32_t kStatic = 0x10u;
            if ((rf.flags & kStatic) != 0u) continue;

            const Il2CppType* ft = (r.field_get_type != nullptr)
                ? SehFieldTypeProbe(r.field_get_type, f) : nullptr;
            if (ft != nullptr) rf.typeName = TypeName(ft);

            // Determine size + value-type-ness from the field's runtime
            // class. Falls back to a primitive-name table when the
            // type → class bridge isn't bound; final fallback is 8.
            std::size_t sz = 0;
            if (ft != nullptr && r.class_from_il2cpp_type != nullptr) {
                Il2CppClass* fc = SehClassFromTypeProbe(r.class_from_il2cpp_type, ft);
                if (fc != nullptr) {
                    if (r.class_is_valuetype != nullptr) {
                        rf.isValueType =
                            SehIsValueTypeProbe(r.class_is_valuetype, fc) != 0;
                    }
                    // Detect enum (no `class_is_enum` export — every enum
                    // derives from System.Enum, same trick as ReadClassInfo).
                    if (r.class_get_parent != nullptr && r.class_get_name != nullptr) {
                        Il2CppClass* parent = SehParentLookup(r.class_get_parent, fc);
                        if (parent != nullptr) {
                            const char* pn = SehClassNameProbe(r.class_get_name, parent);
                            const char* pns = (r.class_get_namespace != nullptr)
                                ? SehClassNameProbe(r.class_get_namespace, parent) : nullptr;
                            // System.Enum, not a user-defined Enum in another namespace.
                            if (pn != nullptr && std::strcmp(pn, "Enum") == 0 &&
                                (r.class_get_namespace == nullptr ||
                                 (pns != nullptr && std::strcmp(pns, "System") == 0))) {
                                rf.isEnum = true;
                                // Underlying type lives in the enum's
                                // `value__` instance field.
                                void* fit = nullptr;
                                for (;;) {
                                    FieldInfo* uf = SehNextFieldProbe(
                                        r.class_get_fields, fc, &fit);
                                    if (uf == nullptr) break;
                                    const char* un = (r.field_get_name != nullptr)
                                        ? SehFieldNameProbe(r.field_get_name, uf) : nullptr;
                                    if (un != nullptr && std::strcmp(un, "value__") == 0) {
                                        const Il2CppType* ut = (r.field_get_type != nullptr)
                                            ? SehFieldTypeProbe(r.field_get_type, uf)
                                            : nullptr;
                                        if (ut != nullptr) rf.underlyingTypeName = TypeName(ut);
                                        break;
                                    }
                                }
                            }
                        }
                    }
                    if (rf.isValueType && r.class_value_size != nullptr) {
                        int s = SehValueSizeProbe(r.class_value_size, fc);
                        if (s > 0) sz = static_cast<std::size_t>(s);
                    }
                    // Remember the struct class for value-type (non-enum,
                    // NON-primitive) fields so an interior hit names its
                    // component. Primitives MUST stay null: their internal
                    // self-typed field would make NameStructComponent recurse
                    // forever on an unchanged interior offset (see Mono twin).
                    if (rf.isValueType && !rf.isEnum && !TypeNameIsPrimitive(rf.typeName))
                        rf.valueTypeClass = fc;
                }
            }
            if (sz == 0) {
                // Primitive-name fallback (covers BCL types when the
                // type → class bridge can't resolve the field).
                sz = SizeOfPrimitive(rf.typeName);
            }
            if (sz == 0) {
                // Reference type or unresolved type → pointer width.
                sz = ManagedLayout::kPointerSize;
            }
            rf.size = sz;
            out.push_back(std::move(rf));
        }
    }

    // Sort by offset so the contains-check + nearestField search are linear.
    std::sort(out.begin(), out.end(),
              [](const ResolvedField& a, const ResolvedField& b) {
                  return a.offset < b.offset;
              });
    return out;
}

void AddScalarsIn(Il2CppClass* valueClass, std::ptrdiff_t interior, int depthLeft,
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
void AddScalarsIn(Il2CppClass* valueClass, std::ptrdiff_t interior, int depthLeft,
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

// Pick the kind classifier for a matched field at the queried offset.
std::string ClassifyKind(const ResolvedField& rf, std::ptrdiff_t fieldOffset) {
    bool exact = (fieldOffset == static_cast<std::ptrdiff_t>(rf.offset));
    if (!exact) return "interior";
    if (rf.isEnum) return "leaf";
    if (rf.isValueType) {
        // Treat known primitive-shaped value types as "leaf" for caller
        // ergonomics (so a System.Int32 hit isn't reported as
        // "value-struct"). Anything else (Vector3, Color, Quaternion,
        // user struct …) → "value-struct".
        return TypeNameIsPrimitive(rf.typeName) ? "leaf" : "value-struct";
    }
    return "pointer";
}

// Struct-member-by-offset resolution, shared by inline value-type FIELDS and
// value-type ARRAY ELEMENTS. Given a value-type struct class and an `interior`
// byte offset WITHIN the struct (0 = struct base), find the member containing it
// and rewrite `fh`: name = namePrefix + member ("_position." + "y", or "[3]." +
// "count_"), plus type/size/kind/interiorOffset. Member offsets are
// header-inclusive, so struct-relative = member.offset - kObjectHeader.
// `baseOffset` is the struct's absolute offset within the containing object, so
// fh.offset stays absolute. Recurses one level per nested value struct,
// depth-capped against any repeating-class chain.
// PRECONDITION: `structClass` is a validated real Il2CppClass; caller holds a
// ThreadAttachGuard.
void NameValueStructMember(Il2CppClass* structClass, std::ptrdiff_t interior,
                           const std::string& namePrefix, std::ptrdiff_t baseOffset,
                           FieldHit& fh, int depthLeft = 4) {
    if (depthLeft <= 0 || structClass == nullptr || interior <= 0) return;
    const long hdr = static_cast<long>(ManagedLayout::kObjectHeader);
    auto members = EnumerateInstanceFields(structClass);
    for (const auto& m : members) {
        const std::ptrdiff_t rel = static_cast<std::ptrdiff_t>(m.offset) - hdr;
        if (rel < 0) continue;
        if (interior < rel || interior >= rel + static_cast<std::ptrdiff_t>(m.size)) continue;
        const std::ptrdiff_t absOffset = baseOffset + rel;
        fh.name        = namePrefix + m.name;
        fh.typeName    = m.typeName;
        fh.offset      = static_cast<std::size_t>(absOffset);
        fh.size        = m.size;
        fh.isValueType = m.isValueType;
        fh.isEnum      = m.isEnum;
        fh.underlyingTypeName = m.underlyingTypeName;
        const std::ptrdiff_t memberInterior = interior - rel;
        fh.kind = (memberInterior == 0)
            ? ClassifyKind(m, static_cast<std::ptrdiff_t>(m.offset))
            : "interior";
        fh.interiorOffset = memberInterior;
        if (memberInterior > 0 && m.isValueType && !m.isEnum &&
            m.valueTypeClass != nullptr) {
            NameValueStructMember(m.valueTypeClass, memberInterior,
                                  fh.name + ".", absOffset, fh, depthLeft - 1);
        }
        return;
    }
}

void NameStructComponent(const ResolvedField& parent, std::ptrdiff_t fieldOffset,
                         FieldHit& fh, int depthLeft = 4) {
    if (!parent.isValueType || parent.isEnum || parent.valueTypeClass == nullptr) return;
    const std::ptrdiff_t interior = fieldOffset - static_cast<std::ptrdiff_t>(parent.offset);
    if (interior <= 0) return;   // hit at the struct base → keep value-struct kind
    NameValueStructMember(parent.valueTypeClass, interior, parent.name + ".",
                          static_cast<std::ptrdiff_t>(parent.offset), fh, depthLeft);
}

// Names the member a hit inside an array element lands in: "[3]" becomes "[3].count_". `fh`
// holds the element. A primitive or an enum has one field, which is the whole element and
// names nothing. Caller holds a ThreadAttachGuard.
void NameArrayElementMember(Il2CppClass* elemClass, std::ptrdiff_t fieldOffset, FieldHit& fh) {
    if (fh.interiorOffset == 0) return;
    const auto& r = GetResolver();
    if (r.class_is_enum != nullptr && SehIsEnumProbe(r.class_is_enum, elemClass)) return;
    if (TypeNameIsPrimitive(ClassNamespace(elemClass) + "." + ClassLeafName(elemClass))) return;
    ResolvedField element;
    element.name           = fh.name;
    element.offset         = fh.offset;
    element.isValueType    = true;
    element.valueTypeClass = elemClass;
    NameStructComponent(element, fieldOffset, fh);
}

// Project a ResolvedField + classifier back into the public FieldHit shape.
FieldHit MakeFieldHit(const ResolvedField& rf, std::ptrdiff_t fieldOffset, bool exact) {
    FieldHit fh;
    fh.present     = true;
    fh.name        = rf.name;
    fh.typeName    = rf.typeName;
    fh.offset      = rf.offset;
    fh.size        = rf.size;
    fh.flags       = rf.flags;
    fh.isStatic    = false;  // statics filtered out during enumeration
    fh.isValueType = rf.isValueType;
    fh.isEnum      = rf.isEnum;
    fh.underlyingTypeName = rf.underlyingTypeName;
    fh.declaredIn  = rf.declaredIn;
    fh.kind        = exact ? ClassifyKind(rf, fieldOffset) : "interior";
    fh.interiorOffset = (fh.kind == "interior")
        ? (fieldOffset - static_cast<std::ptrdiff_t>(rf.offset))
        : 0;
    // Name the struct component on an interior value-struct hit.
    if (exact) NameStructComponent(rf, fieldOffset, fh);
    return fh;
}

// Walks a class's full instance-field layout (parent chain included) and
// resolves the queried offset to either:
//   * A field whose [offset, offset+size) range contains the queried offset
//     — populated into `outField`, with `kind` classifier.
//   * The closest field whose offset <= queried offset — populated into
//     `outNearest`, with `outNearestDelta = queriedOffset - field.offset`.
// Both flags can be false if the class has no instance fields at all.
//
// Caller must hold a ThreadAttachGuard.
void ResolveFieldAt(Il2CppClass* klass, std::ptrdiff_t fieldOffset,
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
            // Prefer the first innermost match — ties broken by the smaller
            // size (more specific field wins). With static-field skip + size
            // fallback to 8 the typical case has no overlap.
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

// ---------------------------------------------------------------------------
// Value-type ARRAY-element reverse lookup (safe). Runtime-synthesized array
// klasses (e.g. ItemInfo[], the List<T>._items backing array) are NOT in the
// metadata classSet, so the reverse-lookup index drops hits that land inside
// them. To recover those WITHOUT the fatal mistake of calling il2cpp class
// APIs on unvalidated heap pointers (which CTD'd the game), we:
//   (1) dynamically calibrate the offset of Il2CppClass::element_class once,
//       using only classSet-validated classes + the bound API;
//   (2) at scan time, READ that field off a candidate via SafeReadBytes
//       (VirtualQuery+SEH-guarded, garbage-safe) and only trust the candidate
//       as an array klass if the read points at a real classSet member;
//   (3) run every subsequent API call on that validated ELEMENT class only —
//       never on the array klass itself.
// ---------------------------------------------------------------------------

// Latched on the first discovered non-zero offset; a failure (e.g. runtime /
// class cache not ready yet) is retried at most once per second.
std::atomic<std::size_t> g_ecOffset{0};   // offsetof(Il2CppClass, element_class); 0 = unset
std::mutex               g_ecMu;
std::uint64_t            g_ecLastFailTickMs = 0;

// Discover offsetof(Il2CppClass, element_class) by the same brute-force-find +
// cache recipe as IL2CPPStaticFieldsOffset.cpp. For a NON-array class libil2cpp
// sets element_class == self, so we scan classSet samples for the qword equal
// to the class pointer and intersect the matching offsets across samples; the
// lowest stable offset is element_class (castClass sits one slot higher and,
// for szarrays, equals element_class anyway — so either is safe; lowest is
// canonical). All API calls here are on classSet-validated pointers.
std::size_t DiscoverElementClassOffset() {
    const auto& r = GetResolver();
    if (!r.resolved || r.class_get_element_class == nullptr) return 0;
    if (!BuildClassRangeCache()) return 0;
    Il2CppDomain* domain = GetDomain();
    if (domain == nullptr) return 0;
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) return 0;

    constexpr std::size_t kScanLimit     = 512;
    constexpr std::size_t kStep          = sizeof(void*);
    constexpr std::size_t kSamplesWanted = 16;

    std::vector<std::size_t> candidates;   // self-holding offsets, ascending
    bool seeded = false;
    std::size_t sampled = 0;

    auto assemblies = EnumerateAssemblies();
    for (const auto& a : assemblies) {
        if (a.image == nullptr) continue;
        auto classes = EnumerateClasses(a.image);
        for (const auto& ce : classes) {
            if (ce.klass == nullptr) continue;
            const std::uintptr_t self = reinterpret_cast<std::uintptr_t>(ce.klass);
            // Clean non-array sample: API returns the class itself.
            if (SehElementClassProbe(r.class_get_element_class, ce.klass) != ce.klass) continue;
            const auto* bytes = reinterpret_cast<const std::uint8_t*>(ce.klass);
            std::vector<std::size_t> hits;
            for (std::size_t off = 0; off + kStep <= kScanLimit; off += kStep) {
                std::uintptr_t v = 0;
                if (!Memory::SafeReadBytes(bytes + off, &v, sizeof(v))) break;
                if (v == self) hits.push_back(off);
            }
            if (hits.empty()) continue;
            if (!seeded) { candidates = std::move(hits); seeded = true; }
            else {
                std::vector<std::size_t> next;
                for (std::size_t o : candidates)
                    if (std::find(hits.begin(), hits.end(), o) != hits.end()) next.push_back(o);
                candidates.swap(next);
            }
            if (seeded && candidates.empty()) {  // inconsistent — give up safely
                Log::Write(MagicStrings::LogCategoryWalk,
                    "AddrFinder: element_class offset discovery inconsistent — array reverse-lookup disabled");
                return 0;
            }
            if (++sampled >= kSamplesWanted) break;
        }
        if (sampled >= kSamplesWanted) break;
    }

    if (!candidates.empty()) {
        const std::size_t foundOff = candidates.front();   // lowest = element_class
        Log::Write(MagicStrings::LogCategoryWalk,
            "AddrFinder: discovered element_class offset = " + std::to_string(foundOff) +
            " (from " + std::to_string(sampled) + " samples)");
        return foundOff;
    }
    Log::Write(MagicStrings::LogCategoryWalk,
        "AddrFinder: element_class offset discovery failed — array reverse-lookup disabled");
    return 0;
}

std::size_t GetElementClassOffset() {
    if (const std::size_t cached = g_ecOffset.load(std::memory_order_acquire); cached != 0) {
        return cached;
    }
    std::lock_guard<std::mutex> lk(g_ecMu);
    if (const std::size_t cached = g_ecOffset.load(std::memory_order_relaxed); cached != 0) {
        return cached;
    }
    const std::uint64_t now = ::GetTickCount64();
    if (!RetryPolicy::CanRetryNow(g_ecLastFailTickMs, now)) {
        return 0;
    }
    const std::size_t off = DiscoverElementClassOffset();
    if (off != 0) {
        g_ecOffset.store(off, std::memory_order_release);
        return off;
    }
    g_ecLastFailTickMs = RetryPolicy::NonZeroTick(::GetTickCount64());
    return 0;
}

// Memo of confirmed value-type-element array klasses → their element class,
// plus NEGATIVE memo of header qword values proven NOT to be value-type-element
// array klasses.
//
// Heap-leaked singleton (matching `cache()`). `notArrayFull` makes hitting the
// cap degrade to already-known array klasses instead of re-probing unknowns on
// every call.
struct ArrayKlassEntry { std::uintptr_t arrayKlass; std::uintptr_t elemKlass; };
constexpr std::size_t kNotArrayCap = 1u << 19;   // 524288 distinct values

struct ArrayMemoState {
    std::mutex                         arrayKlassMu;
    OwnMemory::Vector<ArrayKlassEntry> arrayKlassSet;   // sorted by arrayKlass
    std::mutex                         notArrayMu;
    OwnMemory::Set<std::uintptr_t>     notArrayKlass;
    std::atomic<bool>                  notArrayFull{false};
};

ArrayMemoState& arrayMemos() {
    static ArrayMemoState* inst = new ArrayMemoState();
    return *inst;
}

bool LookupArrayKlassMemo(std::uintptr_t k, std::uintptr_t& elemOut) {
    auto& m = arrayMemos();
    std::lock_guard<std::mutex> lk(m.arrayKlassMu);
    auto it = std::lower_bound(m.arrayKlassSet.begin(), m.arrayKlassSet.end(), k,
        [](const ArrayKlassEntry& e, std::uintptr_t v) { return e.arrayKlass < v; });
    if (it != m.arrayKlassSet.end() && it->arrayKlass == k) { elemOut = it->elemKlass; return true; }
    return false;
}
void RememberArrayKlass(std::uintptr_t k, std::uintptr_t elem) {
    auto& m = arrayMemos();
    std::lock_guard<std::mutex> lk(m.arrayKlassMu);
    auto it = std::lower_bound(m.arrayKlassSet.begin(), m.arrayKlassSet.end(), k,
        [](const ArrayKlassEntry& e, std::uintptr_t v) { return e.arrayKlass < v; });
    if (it == m.arrayKlassSet.end() || it->arrayKlass != k)
        m.arrayKlassSet.insert(it, ArrayKlassEntry{k, elem});
}

bool IsKnownNotArray(std::uintptr_t k) {
    auto& m = arrayMemos();
    std::lock_guard<std::mutex> lk(m.notArrayMu);
    return m.notArrayKlass.find(k) != m.notArrayKlass.end();
}
// Returns false once the cap is hit (signals "stop probing unknowns").
bool RememberNotArray(std::uintptr_t k) {
    auto& m = arrayMemos();
    std::lock_guard<std::mutex> lk(m.notArrayMu);
    if (m.notArrayKlass.size() >= kNotArrayCap) {
        m.notArrayFull.store(true, std::memory_order_release);
        return false;
    }
    m.notArrayKlass.insert(k);
    if (m.notArrayKlass.size() >= kNotArrayCap) {
        m.notArrayFull.store(true, std::memory_order_release);
    }
    return true;
}
void ForgetNotArray(std::uintptr_t k) {
    auto& m = arrayMemos();
    std::lock_guard<std::mutex> lk(m.notArrayMu);
    m.notArrayKlass.erase(k);
}

// Discard the array-klass memos: a verdict depends on which classes are known.
void ResetArrayKlassMemos() {
    auto& m = arrayMemos();
    { std::lock_guard<std::mutex> lk(m.arrayKlassMu); m.arrayKlassSet.clear(); }
    {
        std::lock_guard<std::mutex> lk(m.notArrayMu);
        m.notArrayKlass.clear();
        m.notArrayFull.store(false, std::memory_order_release);
    }
}

// SAFE array-klass test: decide whether `candidate` is an array klass whose
// element type is a known value type — using ONLY a raw SafeReadBytes of the
// calibrated element_class field. No runtime API call ever touches `candidate`.
// On success, `elemOut` is the (classSet-validated) element class.
bool LooksLikeValueTypeElementArray(std::uintptr_t candidate, Il2CppClass*& elemOut) {
    if (candidate == 0) return false;
    std::uintptr_t memoElem = 0;
    if (LookupArrayKlassMemo(candidate, memoElem)) {      // known array → O(log n)
        elemOut = reinterpret_cast<Il2CppClass*>(memoElem);
        return true;
    }
    if (arrayMemos().notArrayFull.load(std::memory_order_acquire)) {
        return false;                                      // cap hit → treat unknowns as non-arrays
    }
    if (IsKnownNotArray(candidate)) return false;          // known non-array → O(1), no probe
    const std::size_t O = GetElementClassOffset();
    if (O == 0) return false;
    // First sighting of this value → one element_class read (the expensive op,
    // now amortized by the negative memo across the whole scan).
    std::uintptr_t elemPtr = 0;
    bool isArray = false;
    const KlassSetsPtr sets = CurrentSets();
    if (!sets) return false;
    if (Memory::SafeReadBytes(reinterpret_cast<const void*>(candidate + O),
                              &elemPtr, sizeof(elemPtr)) &&
        elemPtr != 0 && elemPtr != candidate &&            // non-array (self)
        sets->ContainsClass(elemPtr)) {                    // element must be a real class
        Il2CppClass* elem = reinterpret_cast<Il2CppClass*>(elemPtr);
        const auto& r = GetResolver();
        if (r.class_is_valuetype != nullptr &&
            SehIsValueTypeProbe(r.class_is_valuetype, elem) != 0) {   // value-type only
            elemOut = elem;
            RememberArrayKlass(candidate, elemPtr);
            isArray = true;
        }
    }
    if (!isArray) {
        RememberNotArray(candidate);                       // don't re-probe this value
        // New sets are published before the memos are reset, so a verdict that came
        // in after the reset is one from the sets before.
        if (CurrentSets() != sets) ForgetNotArray(candidate);
    }
    return isArray;
}

// Fill `out` for a hit at `addr` inside the array object based at `p`, whose
// element class is the VALIDATED `elemClass`. Uses only `elemClass` for every
// API call (never the unvalidated array klass). Caller holds a ThreadAttachGuard.
void ResolveArrayElementSafe(std::uintptr_t addr, std::uintptr_t p,
                             Il2CppClass* elemClass, AddressLookup& out) {
    const auto& r = GetResolver();
    out.found       = true;
    out.instance    = p;
    out.klassPtr    = 0;   // array klass deliberately not exposed (unvalidated)
    out.fieldOffset = static_cast<std::ptrdiff_t>(addr - p);

    std::string elemName;
    if (r.class_get_name != nullptr) {
        const char* n = SehClassNameProbe(r.class_get_name, elemClass);
        if (n != nullptr) elemName = n;
    }
    out.className = elemName.empty() ? "[]" : (elemName + "[]");
    if (r.class_get_namespace != nullptr) {
        const char* ns = SehClassNamespaceProbe(r.class_get_namespace, elemClass);
        if (ns != nullptr) out.ns = ns;
    }
    if (r.class_get_image != nullptr && r.image_get_name != nullptr) {
        const Il2CppImage* img = SehClassImageProbe(r.class_get_image, elemClass);
        if (img != nullptr) {
            const char* in = SehImageNameProbe(r.image_get_name, img);
            if (in != nullptr) out.assembly = StripDllSuffix(in);
        }
    }

    const std::ptrdiff_t dataOff = static_cast<std::ptrdiff_t>(ManagedLayout::kArrayDataOffset);
    if (out.fieldOffset < dataOff) {   // hit in the array header (length/bounds)
        out.field.present = true;
        out.field.name    = "(array header)";
        out.field.kind    = "array-interior";
        return;
    }
    std::size_t elemSize = ManagedLayout::kPointerSize;
    if (r.class_value_size != nullptr) {
        int sz = SehValueSizeProbe(r.class_value_size, elemClass);
        if (sz > 0) elemSize = static_cast<std::size_t>(sz);
    }
    const std::ptrdiff_t into     = out.fieldOffset - dataOff;
    const std::size_t    idx      = static_cast<std::size_t>(into) / elemSize;
    const std::size_t    interior = static_cast<std::size_t>(into) % elemSize;

    out.field.present     = true;
    out.field.name        = "[" + std::to_string(idx) + "]";
    out.field.offset      = static_cast<std::size_t>(dataOff) + idx * elemSize;
    out.field.size        = elemSize;
    out.field.isValueType = true;
    out.field.kind        = (interior == 0) ? "array-element" : "array-interior";
    out.field.interiorOffset = static_cast<std::ptrdiff_t>(interior);
    out.field.typeName    = elemName;
    AddScalarsIn(elemClass, out.field.interiorOffset, 4, out.field.scalarTypes);
    NameArrayElementMember(elemClass, out.fieldOffset, out.field);
}

void SealSets(KlassSets& sets) {
    for (auto* v : {&sets.classSet, &sets.imageSet}) {
        std::sort(v->begin(), v->end());
        v->erase(std::unique(v->begin(), v->end()), v->end());
        v->shrink_to_fit();
    }
    sets.minKlass = sets.classSet.front();
    sets.maxKlass = sets.classSet.back();
    sets.span     = KlassSpan::Around(sets.minKlass, sets.maxKlass, kKlassSpanSlack);
}

// Publishes `next` (null: the next build enumerates everything again) and drops what
// was derived from the sets before it. A running scan keeps the sets it holds.
void ReplaceSets(KlassSetsPtr next) {
    {
        std::lock_guard<std::mutex> lk(cache().mu);
        cache().sets = std::move(next);
        cache().extentInfo.clear();
    }
    ReleaseReverseIndexCache();
    // The klass struct offsets stay: they do not depend on which assemblies are
    // loaded.
    ResetArrayKlassMemos();
}

// Adds the classes of assemblies that loaded after the sets were built. The images
// already known are not walked again, and a list that cannot be read changes nothing.
void TakeInLateImages() {
    if (!cache().imageRecheck.Due(::GetTickCount64())) return;
    std::unique_lock<std::mutex> build(cache().buildMu, std::try_to_lock);
    if (!build.owns_lock()) return;
    const KlassSetsPtr old = CurrentSets();
    if (!old) return;
    ThreadAttachGuard guard(GetDomain());   // one attach for all the walks below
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
                   "AddrFinder: BuildClassRangeCache: il2cpp not resolved");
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
               " Il2CppClass* pointers across " + std::to_string(sets->imageSet.size()) +
               " images, range [" +
               std::to_string(sets->minKlass) + ", " + std::to_string(sets->maxKlass) + "]");
    ReplaceSets(std::move(sets));
    KlassOffsets();
    return true;
}

void InvalidateClassRangeCache() { ReplaceSets(nullptr); }

ClassRangeStats GetClassRangeStats() {
    ClassRangeStats s;
    if (const KlassSetsPtr sets = CurrentSets()) {
        s.built      = true;
        s.classCount = sets->classSet.size();
        s.minKlass   = sets->minKlass;
        s.maxKlass   = sets->maxKlass;
    }
    return s;
}

std::function<bool(std::uintptr_t)> MetadataHitFilter(Il2CppClass* target) {
    const KlassSetsPtr sets = BuildClassRangeCache() ? CurrentSets() : nullptr;
    if (!sets) return {};
    auto known = std::allocate_shared<SweepSet>(OwnMemory::Allocator<SweepSet>());
    known->klasses = sets->classSet;
    for (const auto& [klass, kind] : sets->dynamic.Klasses()) known->klasses.push_back(klass);
    known->klasses.push_back(reinterpret_cast<std::uintptr_t>(target));
    if (!g_heapWalkIsSlow.load(std::memory_order_relaxed)) known->heap = WalkManagedHeap();
    known->Seal();
    return [known](std::uintptr_t addr) { return !known->IsHeader(addr); };
}

// Field/identity resolution for a confirmed managed instance — base pointer
// `instance` + its validated Il2CppClass* `klassPtr` — and the queried `addr`.
// Every lookup path ends here, so they agree on the answer. Populates `out`:
// found flag, instance/klassPtr/fieldOffset, the declaring-type chain (className
// / ns / assembly), and the array-element or declared-field resolution.
//
// PRECONDITION: the caller holds a ThreadAttachGuard for the IL2CPP domain —
// the SEH-protected name/declaring/namespace/image probes call back into
// managed-state code that expects an attached thread. Does NOT touch
// scannedFrom/To/Steps (those are the backward-scan's diagnostics; the
// interval-tree path leaves them at their defaults).
void ResolveInstanceLookup(std::uintptr_t addr, std::uintptr_t instance,
                           std::uintptr_t klassPtr, AddressLookup& out) {
    const auto& r = GetResolver();
    Il2CppClass* k = reinterpret_cast<Il2CppClass*>(klassPtr);
    std::uintptr_t p = instance;

    out.found       = true;
    out.instance    = p;
    out.klassPtr    = klassPtr;
    out.fieldOffset = static_cast<std::ptrdiff_t>(addr - p);

    // Walk declaring-type chain so nested classes round-trip cleanly back
    // through walkInstance / FindClass (same logic as
    // IL2CPPClassWalker::DescribeClass).
    const char* name = (r.class_get_name != nullptr)
        ? SehClassNameProbe(r.class_get_name, k) : nullptr;
    std::string leaf = (name != nullptr) ? name : "";
    Il2CppClass* outer = k;
    if (r.class_get_declaring != nullptr) {
        Il2CppClass* cur = k;
        for (int depth = 0; depth < 16; ++depth) {
            Il2CppClass* d = SehClassDeclaringProbe(r.class_get_declaring, cur);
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

    // Namespace comes from the OUTER class (nested types have empty ns).
    if (r.class_get_namespace != nullptr) {
        const char* nsStr = SehClassNamespaceProbe(r.class_get_namespace, outer);
        if (nsStr != nullptr) out.ns = nsStr;
    }
    if (r.class_get_image != nullptr && r.image_get_name != nullptr) {
        const Il2CppImage* img = SehClassImageProbe(r.class_get_image, k);
        if (img != nullptr) {
            const char* imgName = SehImageNameProbe(r.image_get_name, img);
            if (imgName != nullptr) out.assembly = StripDllSuffix(imgName);
        }
    }

    // Array element resolution. If klass is an array type, compute the element
    // index from the queried offset and report it as an array element instead of
    // falling through to declared-field resolution.
    //
    // GUARD: il2cpp_class_get_element_class returns the class ITSELF for a
    // NON-array class (see the `!= ce.klass` non-array test used during
    // element_class-offset discovery above), so `elemClass != nullptr` alone
    // misclassifies every plain object as an array. Only treat it as an array
    // when the element class is genuinely a DIFFERENT class.
    bool resolvedAsArray = false;
    Il2CppClass* elemClass = nullptr;
    if (IsIl2CppArrayClass(k, elemClass)) {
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

                std::ptrdiff_t into     = out.fieldOffset - dataOff;
                std::size_t    elemIdx  = static_cast<std::size_t>(into) / elemSize;
                std::size_t    interior = static_cast<std::size_t>(into) % elemSize;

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

bool DescribeElementClass(Il2CppClass* klass, ExportHelpers::ArrayElementClass& out) {
    ThreadAttachGuard guard(GetDomain());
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
    ThreadAttachGuard guard(GetDomain());
    if (!guard.Attached()) return false;
    Il2CppClass* klass = ClassOfObject(arrayObj);
    Il2CppClass* elem  = nullptr;
    return ProbeKlassValid(klass) && IsIl2CppArrayClass(klass, elem) && DescribeElementClass(elem, out);
}

AddressLookup WhatIsAt(std::uintptr_t addr, std::size_t maxBackwardScan) {
    AddressLookup out;
    out.queriedAddr = addr;

    if (addr == 0) {
        out.reason = "address is null";
        return out;
    }

    // Make sure the cache is ready. BuildClassRangeCache is idempotent.
    if (!BuildClassRangeCache()) {
        out.reason = "class_range_cache_unavailable";
        return out;
    }

    // 4 KB default per the spec; cap at 16 KB so a malformed request can't
    // pin the worker thread for long.
    if (maxBackwardScan == 0)       maxBackwardScan = 4096;
    if (maxBackwardScan > 16 * 1024) maxBackwardScan = 16 * 1024;

    // Round down to 8-byte boundary. Object headers are pointer-aligned.
    // Clamped near zero, so scannedFrom == rangeStart and
    // bufIdx == (p - rangeStart) for every step i in [0, maxSteps).
    constexpr std::size_t kStride = 8;
    const auto scanRange = Discrete::AddressBounds::ComputeBackwardScanRange(
        addr, maxBackwardScan, kStride);
    const std::uintptr_t start      = scanRange.start;
    const std::size_t    maxSteps   = scanRange.maxSteps;
    const std::size_t    bulkBytes  = scanRange.bulkBytes;
    const std::uintptr_t rangeStart = scanRange.rangeStart;
    out.scannedFrom = rangeStart;
    out.scannedTo   = scanRange.scannedTo;

    const auto& r = GetResolver();

    // We need a single thread-attach scope for the SEH-protected name probes
    // — every probe potentially calls back into managed-state code that
    // expects the thread to be attached.
    Il2CppDomain* domain = GetDomain();
    if (domain == nullptr) {
        out.reason = "no_il2cpp_domain";
        return out;
    }
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) {
        out.reason = "il2cpp_thread_attach_failed";
        return out;
    }

    // Bulk-read the entire backward range page by page: one SafeReadBytes per
    // 8-byte step would cost a VirtualQuery syscall each.
    OwnMemory::Vector<std::uint8_t> bulkBuf(bulkBytes, 0);
    AddressBounds::ReadRangeByPage(rangeStart, bulkBuf.data(), bulkBytes,
        [](std::uintptr_t from, void* dst, std::size_t n) {
            return Memory::SafeReadBytes(reinterpret_cast<const void*>(from), dst, n);
        });

    const KlassSetsPtr sets = CurrentSets();
    if (!sets) { out.reason = "class_range_cache_unavailable"; return out; }

    for (std::size_t i = 0; i < maxSteps; ++i) {
        std::uintptr_t p = start - i * kStride;
        out.scannedSteps = i + 1;

        // Read the candidate header qword from the pre-read buffer.
        // Unreadable pages were zero-filled above so the alignment / non-
        // null filter below silently skips them.
        const std::size_t bufIdx = (maxSteps - 1 - i) * kStride;
        std::uintptr_t klassCandidate = 0;
        std::memcpy(&klassCandidate, bulkBuf.data() + bufIdx, sizeof(klassCandidate));
        if (klassCandidate == 0) continue;
        if ((klassCandidate & 7u) != 0) continue;  // klass pointers are 8-aligned
        if (!sets->ContainsClass(klassCandidate) &&
            ClassifyDynamicKlass(klassCandidate, *sets, ProbeEffort::Exact) ==
                DynamicKlassKind::NotAKlass) {
            continue;
        }
        if (!IsHeaderForLookup(p, klassCandidate, *sets)) continue;

        // Range hit + alignment OK. Final filter: make sure the class object
        // still looks alive. il2cpp_class_get_name dereferences a chain of
        // metadata pointers, so an SEH catch is mandatory here.
        Il2CppClass* k = reinterpret_cast<Il2CppClass*>(klassCandidate);
        const char* name = (r.class_get_name != nullptr)
            ? SehClassNameProbe(r.class_get_name, k) : nullptr;
        if (name == nullptr || *name == '\0') continue;

        // An address past the end of an earlier neighbor object must not be
        // attributed to that neighbor.
        const std::size_t objExtent = ComputeIl2CppInstanceExtent(p, k);
        if (!Discrete::AddressBounds::IsOffsetWithinExtent(
                static_cast<std::ptrdiff_t>(addr - p), objExtent)) {
            continue;
        }

        // We already hold the ThreadAttachGuard (the helper's precondition).
        ResolveInstanceLookup(addr, p, klassCandidate, out);
        return out;
    }

    out.reason = "no_klass_in_range";
    return out;
}

AddressLookup WhatIsAtAcceptingArrays(std::uintptr_t addr, std::size_t maxBackwardScan) {
    // Superset of WhatIsAt: also accepts value-type-element ARRAY objects
    // (int[], ItemInfo[], List<T>._items) whose runtime array klass is absent
    // from classSet. SAFE — an unvalidated candidate is only ever touched via
    // SafeReadBytes (see LooksLikeValueTypeElementArray); all runtime API calls
    // run on the validated element class inside ResolveArrayElementSafe.
    AddressLookup out;
    out.queriedAddr = addr;
    if (addr == 0) { out.reason = "address is null"; return out; }
    if (!BuildClassRangeCache()) { out.reason = "class_range_cache_unavailable"; return out; }

    if (maxBackwardScan == 0)        maxBackwardScan = 4096;
    if (maxBackwardScan > 16 * 1024) maxBackwardScan = 16 * 1024;
    // Perf: the array base sits just below the hit (element offset = idx*stride),
    // so a small window finds it for the low-index elements worth resolving, and
    // keeps this per-dropped-candidate scan cheap (it runs tens of thousands of
    // times). Large-index elements in huge arrays are intentionally not resolved.
    constexpr std::size_t kArrayFallbackWindow = 1024;
    if (maxBackwardScan > kArrayFallbackWindow) maxBackwardScan = kArrayFallbackWindow;

    constexpr std::size_t  kStride = 8;
    constexpr std::uintptr_t kMaxPlausibleArrayLen = 0x4000000;  // 64M elements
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
    Il2CppDomain* domain = GetDomain();
    if (domain == nullptr) { out.reason = "no_il2cpp_domain"; return out; }
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) { out.reason = "il2cpp_thread_attach_failed"; return out; }

    OwnMemory::Vector<std::uint8_t> bulkBuf(bulkBytes, 0);
    AddressBounds::ReadRangeByPage(rangeStart, bulkBuf.data(), bulkBytes,
        [](std::uintptr_t from, void* dst, std::size_t n) {
            return Memory::SafeReadBytes(reinterpret_cast<const void*>(from), dst, n);
        });

    const KlassSetsPtr sets = CurrentSets();
    if (!sets) { out.reason = "class_range_cache_unavailable"; return out; }

    for (std::size_t i = 0; i < maxSteps; ++i) {
        std::uintptr_t p = start - i * kStride;
        out.scannedSteps = i + 1;

        const std::size_t bufIdx = (maxSteps - 1 - i) * kStride;   // == p - rangeStart
        std::uintptr_t klassCandidate = 0;
        std::memcpy(&klassCandidate, bulkBuf.data() + bufIdx, sizeof(klassCandidate));
        if (klassCandidate == 0) continue;
        if ((klassCandidate & 7u) != 0) continue;

        if (sets->ContainsClass(klassCandidate) ||
            ClassifyDynamicKlass(klassCandidate, *sets, ProbeEffort::Batch) !=
                DynamicKlassKind::NotAKlass) {
            if (!IsHeaderForLookup(p, klassCandidate, *sets)) continue;
            // Known metadata or validated dynamic (generic/array) class —
            // identical to WhatIsAt, including object-extent bounds check.
            Il2CppClass* k = reinterpret_cast<Il2CppClass*>(klassCandidate);
            const char* name = (r.class_get_name != nullptr)
                ? SehClassNameProbe(r.class_get_name, k) : nullptr;
            if (name == nullptr || *name == '\0') continue;
            const std::size_t objExtent = ComputeIl2CppInstanceExtent(p, k);
            if (!Discrete::AddressBounds::IsOffsetWithinExtent(
                    static_cast<std::ptrdiff_t>(addr - p), objExtent)) {
                continue;
            }
            ResolveInstanceLookup(addr, p, klassCandidate, out);
            return out;
        }

        // Not a known class — try it as a value-type-element array. Cheap
        // structural gate from the bulk buffer first (sane length at
        // p+kArrayMaxLengthOffset) so the VirtualQuery-backed element-class
        // read only fires on array-shaped headers.
        const std::size_t lenIdx = bufIdx + ManagedLayout::kArrayMaxLengthOffset;
        if (lenIdx + sizeof(std::uintptr_t) > bulkBytes) continue;
        std::uintptr_t arrLen = 0;
        std::memcpy(&arrLen, bulkBuf.data() + lenIdx, sizeof(arrLen));
        if (arrLen == 0 || arrLen > kMaxPlausibleArrayLen) continue;
        if (!IsHeaderForLookup(p, klassCandidate, *sets)) continue;

        Il2CppClass* elem = nullptr;
        if (!LooksLikeValueTypeElementArray(klassCandidate, elem)) continue;

        // `addr` must fall within this array's actual byte extent.
        std::size_t elemSize = ManagedLayout::kPointerSize;
        if (r.class_value_size != nullptr) {
            int sz = SehValueSizeProbe(r.class_value_size, elem);
            if (sz > 0) elemSize = static_cast<std::size_t>(sz);
        }
        Discrete::AddressBounds::ObjectExtentSpec arrSpec;
        arrSpec.isArray       = true;
        arrSpec.arrayLength   = static_cast<std::size_t>(arrLen);
        arrSpec.arrayElemSize = elemSize;
        const std::size_t arrExtent = Discrete::AddressBounds::ComputeObjectExtent(arrSpec);
        if (!Discrete::AddressBounds::IsOffsetWithinExtent(
                static_cast<std::ptrdiff_t>(addr - p), arrExtent)) {
            continue;
        }

        ResolveArrayElementSafe(addr, p, elem, out);
        return out;
    }

    out.reason = "no_klass_in_range";
    return out;
}

// ---------------------------------------------------------------------------
// Heap sweeps
// ---------------------------------------------------------------------------
//
// Visit each pointer-aligned word in committed RW non-image non-stack memory
// once. The region filter matches Memory::ScanForPointer, so module .data and
// stack residue (which hold class pointers for other legitimate reasons) do not
// pollute the result. Worker threads only touch process memory and read-only
// snapshots; no runtime call happens on them, so they need no thread attach.

namespace {

#pragma warning(push)
#pragma warning(disable: 4509)  // SEH in function with non-trivial dtor — none here.

// Leaf: copy `n` bytes of foreign memory into a local buffer. False on AV.
bool SehCopySpan(void* dst, const void* src, std::size_t n) noexcept {
    __try { ::memcpy(dst, src, n); return true; }
    __except (Seh::MemoryAccessExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return false; }
}

#pragma warning(pop)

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

// May throw std::bad_alloc from `onWord`; the caller's worker turns that into an
// incomplete result.
template <typename OnWord>
std::size_t SweepChunkWords(const std::uint8_t* base, std::size_t size, OnWord&& onWord) {
    constexpr std::size_t kWindowBytes = 64u * 1024u;
    std::uintptr_t window[kWindowBytes / sizeof(std::uintptr_t)];
    return PagedSweep::SweepWords(base, size, window, kWindowBytes,
                                  SehCopySpan, UnreadableBytesFrom, onWord);
}

struct SweepChunk {
    const std::uint8_t* base = nullptr;
    std::size_t         size = 0;
};

// Accepted regions split into 8-aligned 1 MB chunks. A word never straddles a
// chunk seam, so each is owned by exactly one chunk. `stats` is optional.
OwnMemory::Vector<SweepChunk> CollectSweepChunks(BulkInstancesResult* stats) {
    constexpr DWORD kRW =
        PAGE_READWRITE | PAGE_WRITECOPY |
        PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    constexpr std::size_t kChunk = 1u * 1024u * 1024u;   // multiple of 8

    const auto [regions, stacks] = Memory::ListScanMemory();
    BulkInstancesResult ignored;
    BulkInstancesResult& st = (stats != nullptr) ? *stats : ignored;

    OwnMemory::Vector<SweepChunk> chunks;
    for (const auto& r : regions) {
        if ((r.protect & kRW) == 0) continue;
        st.regionsTotal++;
        // MEM_IMAGE holds class tables and MEM_MAPPED file-backed game data with
        // stray class-pointer values; the managed heap is MEM_PRIVATE.
        if (r.type == MEM_IMAGE || r.type == MEM_MAPPED) {
            st.regionsSkipImage++;
            continue;
        }
        const std::uint8_t* regionEnd = r.base + r.size;
        bool onStack = false;
        for (const auto& s : stacks) {
            if (s.low >= regionEnd) break;
            if (s.high > r.base && s.low < regionEnd) { onStack = true; break; }
        }
        if (onStack) { st.regionsSkipStack++; continue; }
        st.regionsScanned++;
        st.bytesScanned += r.size;
        for (std::size_t off = 0; off < r.size; off += kChunk) {
            chunks.push_back(SweepChunk{r.base + off, std::min(kChunk, r.size - off)});
        }
    }
    return chunks;
}

// EffectiveScanThreads() honours the serial / anti-tamper thread cap.
unsigned int SweepThreads(std::size_t chunkCount) {
    unsigned int n = Memory::EffectiveScanThreads();
    if (n > chunkCount) n = static_cast<unsigned int>(chunkCount);
    return (n < 1) ? 1u : n;
}

// Run `body(tid, chunk)` over all chunks on `nthreads` workers. False when a
// worker had to give up (out of memory): the per-thread results then miss part
// of the heap. A cancel also leaves them partial; callers check it themselves.
template <typename Body>
bool SweepInParallel(const OwnMemory::Vector<SweepChunk>& chunks, unsigned int nthreads, Body&& body) {
    std::atomic<std::size_t> nextChunk{0};
    std::atomic<bool> complete{true};
    Memory::Detail::RunIndexedWorkerPool(nthreads, [&](unsigned int tid) {
        try {
            for (;;) {
                if (ScanCancel::IsCancelRequested()) break;
                const std::size_t idx = nextChunk.fetch_add(1, std::memory_order_relaxed);
                if (idx >= chunks.size()) break;
                body(tid, chunks[idx]);
            }
        } catch (...) {
            complete.store(false, std::memory_order_relaxed);
        }
    });
    return complete.load(std::memory_order_relaxed);
}

// Calls `onHit(instanceAddr, klass)` for every member of `set` that can start an
// object. `known` is every class there is: a class outside `set` in the word behind
// marks metadata just as well.
template <typename OnHit>
std::size_t SweepForKlasses(const SweepChunk& c, const SweepSet& set, const SweepSet& known,
                            OnHit&& onHit) {
    return SweepChunkWords(c.base, c.size, [&](std::uintptr_t addr, std::uintptr_t word) {
        if (word < set.lo || word > set.hi ||
            (addr & (AddressBounds::kIl2CppObjectAlignment - 1u)) != 0u) return;
        if (set.Contains(word) && known.IsHeader(addr)) onHit(addr, word);
    });
}

// Find every dynamic klass the runtime has created so far, by its own struct
// rather than by its objects: a klass holds its image pointer at a calibrated
// offset, and the images form a small, tightly packed set. Without this a sweep
// would only know the klasses some earlier lookup happened to meet. Costs one
// more pass over the heap. False when cancelled or incomplete.
bool SeedDynamicKlasses(const KlassSets& sets, const OwnMemory::Vector<SweepChunk>& chunks) {
    const KlassFieldOffsets* offsets = KlassOffsets();
    if (offsets == nullptr || sets.imageSet.empty()) return false;

    const std::uintptr_t lo = sets.imageSet.front();
    const std::uintptr_t hi = sets.imageSet.back();
    const unsigned int nthreads = SweepThreads(chunks.size());
    std::vector<OwnMemory::Vector<std::uintptr_t>> perThread(nthreads);
    const bool complete = SweepInParallel(chunks, nthreads,
        [&](unsigned int tid, const SweepChunk& c) {
            SweepChunkWords(c.base, c.size, [&](std::uintptr_t addr, std::uintptr_t word) {
                if (word < lo || word > hi || !sets.ContainsImage(word)) return;
                const std::uintptr_t klass = addr - offsets->imageOffset;
                if ((klass & 7u) == 0u && !sets.ContainsClass(klass)) perThread[tid].push_back(klass);
            });
        });
    if (ScanCancel::IsCancelRequested()) return false;

    std::size_t added = 0;
    bool room = true;
    for (const auto& v : perThread) {
        for (std::uintptr_t klass : v) {
            const DynamicKlassKind kind = ValidateDynamicKlass(klass, sets, *offsets);
            if (kind == DynamicKlassKind::NotAKlass) continue;
            if (sets.dynamic.Insert(klass, kind)) ++added;
            else room = false;
        }
    }
    Log::Write(MagicStrings::LogCategoryScan,
               "AddrFinder(IL2CPP): dynamic klasses=" + std::to_string(added) +
               (room ? "" : " (capped)") + (complete ? "" : " (incomplete)"));
    return complete && room;
}

}  // namespace

BulkInstancesResult FindAllInstances(std::size_t perClassCap,
                                     const DynamicKlassScope* dynamicScope) {
    BulkInstancesResult out;
    if (perClassCap == 0) perClassCap = 100;
    if (perClassCap > 8192) perClassCap = 8192;

    const bool built = BuildClassRangeCache();
    const KlassSetsPtr sets = built ? CurrentSets() : nullptr;
    if (!sets) {
        Log::Write(MagicStrings::LogCategoryScan,
                   "Snapshot: FindAllInstances aborted — class range cache unavailable");
        return out;
    }

    // The runtime can have tens of thousands of dynamic klasses, each read on its own.
    const Memory::RegionListScope regionList;
    const OwnMemory::Vector<SweepChunk> chunks = CollectSweepChunks(&out);

    SweepSet set, known;
    set.klasses = sets->classSet;
    known.klasses = sets->classSet;
    const bool seeded = SeedDynamicKlasses(*sets, chunks);
    if (dynamicScope != nullptr) {
        if (!seeded) out.dynamicTruncated = true;
        const KlassFieldOffsets* offsets = KlassOffsets();
        auto dynamic = sets->dynamic.Klasses();
        std::sort(dynamic.begin(), dynamic.end());   // a cap keeps a stable subset
        for (const auto& [klass, kind] : dynamic) {
            if (kind != DynamicKlassKind::Instance || offsets == nullptr) continue;
            std::uintptr_t image = 0;
            if (!Memory::SafeReadBytes(reinterpret_cast<const void*>(klass + offsets->imageOffset),
                                       &image, sizeof(image)) ||
                dynamicScope->images.find(image) == dynamicScope->images.end()) {
                continue;
            }
            out.dynamicKlasses.push_back(reinterpret_cast<Il2CppClass*>(klass));
            set.klasses.push_back(klass);
        }
    }
    for (const auto& [klass, kind] : sets->dynamic.Klasses()) known.klasses.push_back(klass);
    set.Seal();
    known.Seal();
    known.heap = WalkManagedHeap();

    // Each thread caps its per-class list; the merge sorts by address and
    // truncates again, so the captured subset is the lowest-address one whatever
    // the thread timing (cross-snapshot diffs depend on that).
    const unsigned int nthreads = SweepThreads(chunks.size());
    std::vector<OwnMemory::Map<Il2CppClass*, std::vector<std::uintptr_t>>> perThread(nthreads);
    std::vector<std::size_t> qScanned(nthreads, 0);
    out.incomplete = !SweepInParallel(chunks, nthreads,
        [&](unsigned int tid, const SweepChunk& c) {
            auto& map = perThread[tid];
            qScanned[tid] += SweepForKlasses(c, set, known, [&](std::uintptr_t addr, std::uintptr_t klass) {
                auto& list = map[reinterpret_cast<Il2CppClass*>(klass)];
                if (list.size() < perClassCap) list.push_back(addr);
            });
        });

    if (ScanCancel::IsCancelRequested()) {
        out.cancelled = true;
        out.byClass.clear();
        out.dynamicKlasses.clear();
        out.totalInstances = 0;
        Log::Write(MagicStrings::LogCategoryScan,
                   "Snapshot: FindAllInstances(IL2CPP) cancelled — partial results discarded");
        return out;
    }

    for (auto& m : perThread) {
        for (auto& kv : m) {
            auto& dst = out.byClass[kv.first];
            dst.insert(dst.end(), kv.second.begin(), kv.second.end());
        }
    }
    if (dynamicScope != nullptr) {
        // The cap counts classes with instances; open and static-only
        // instantiations have none and would use it up.
        std::erase_if(out.dynamicKlasses,
                      [&](Il2CppClass* k) { return out.byClass.find(k) == out.byClass.end(); });
        if (out.dynamicKlasses.size() > dynamicScope->maxKlasses) {
            out.dynamicTruncated = true;
            for (std::size_t i = dynamicScope->maxKlasses; i < out.dynamicKlasses.size(); ++i) {
                out.byClass.erase(out.dynamicKlasses[i]);
            }
            out.dynamicKlasses.resize(dynamicScope->maxKlasses);
        }
    }
    for (auto& kv : out.byClass) {
        std::sort(kv.second.begin(), kv.second.end());
        if (kv.second.size() > perClassCap) kv.second.resize(perClassCap);
        out.totalInstances += kv.second.size();
    }
    for (std::size_t q : qScanned) out.totalQwordsScanned += q;

    Log::Write(MagicStrings::LogCategoryScan,
               "Snapshot: FindAllInstances(IL2CPP) classes=" + std::to_string(out.byClass.size()) +
               " instances=" + std::to_string(out.totalInstances) +
               " dynamicKlasses=" + std::to_string(out.dynamicKlasses.size()) +
               " regionsScanned=" + std::to_string(out.regionsScanned) +
               " bytes=" + std::to_string(out.bytesScanned) +
               " threads=" + std::to_string(nthreads) +
               (out.incomplete ? " INCOMPLETE" : ""));
    return out;
}

const Il2CppImage* ImageOfClass(Il2CppClass* klass) {
    const auto& r = GetResolver();
    return (klass != nullptr && r.class_get_image != nullptr)
        ? SehClassImageProbe(r.class_get_image, klass) : nullptr;
}

bool DescribeDynamicKlass(Il2CppClass* klass, std::string& ns, std::string& name) {
    const auto& r = GetResolver();
    if (klass == nullptr || r.class_get_name == nullptr || r.class_get_type == nullptr) return false;
    const char* leaf = SehClassNameProbe(r.class_get_name, klass);
    if (leaf == nullptr || *leaf == '\0') return false;
    std::string chain = leaf;
    Il2CppClass* outer = klass;
    for (int depth = 0; r.class_get_declaring != nullptr && depth < 16; ++depth) {
        Il2CppClass* d = SehClassDeclaringProbe(r.class_get_declaring, outer);
        if (d == nullptr) break;
        const char* dn = SehClassNameProbe(r.class_get_name, d);
        if (dn != nullptr && *dn != '\0') chain = std::string(dn) + "/" + chain;
        outer = d;
    }
    ns.clear();
    if (r.class_get_namespace != nullptr) {
        if (const char* n = SehClassNamespaceProbe(r.class_get_namespace, outer)) ns = n;
    }
    const Il2CppType* type = SehClassTypeProbe(r.class_get_type, klass);
    if (type == nullptr) return false;
    name = AddressBounds::ComposeClosedGenericName(chain, TypeName(type));
    return !name.empty();
}

// ---------------------------------------------------------------------------
// ReverseLookupIndex
// ---------------------------------------------------------------------------

// Process-wide reuse cache for the sorted base list — see the Mono port for
// the full rationale. The aggregate "any numeric width" value scan fans out N
// back-to-back beginValueScan calls whose instance-base lists are identical;
// reuseWindowMs > 0 copies a recent build instead of re-walking. Heap-leaked
// (matches the class-cache pattern) so process exit skips the destructor.
using RevIndexCache = Shared::ReuseCache<OwnMemory::Vector<ReverseLookupIndex::Entry>>;
RevIndexCache& revIndexCache() {
    static RevIndexCache* p = new RevIndexCache();   // intentional leak
    return *p;
}

void ReleaseReverseIndexCache() { revIndexCache().Release(); }

bool ReverseLookupIndex::Build(std::uint32_t reuseWindowMs) {
    bases_.clear();
    lastBase_ = lastKlass_ = lastNextBase_ = 0;
    lastExtent_ = 0;
    hits_ = localityHits_ = 0;

    if (revIndexCache().TryCopy(bases_, reuseWindowMs, GetTickCount())) {
        Log::Write(MagicStrings::LogCategoryScan,
                   "ReverseLookupIndex(IL2CPP): reused cached index instances=" +
                   std::to_string(bases_.size()));
        return true;
    }

    if (!BuildClassRangeCache()) {
        Log::Write(MagicStrings::LogCategoryScan,
                   "ReverseLookupIndex: build aborted — class range cache unavailable");
        return false;
    }

    const KlassSetsPtr sets = CurrentSets();
    if (!sets) return false;

    const Memory::RegionListScope regionList;
    const OwnMemory::Vector<SweepChunk> chunks = CollectSweepChunks(nullptr);

    // Every klass WhatIsAt accepts: TypeDefs plus the generic instantiations and
    // array klasses. An incomplete seed only loses dynamic ones, and those still
    // have the WhatIsAtAcceptingArrays fallback, so the index stays usable.
    SeedDynamicKlasses(*sets, chunks);
    SweepSet set;
    set.klasses = sets->classSet;
    for (const auto& [klass, kind] : sets->dynamic.Klasses()) set.klasses.push_back(klass);
    set.Seal();
    set.heap = WalkManagedHeap();

    const unsigned int nthreads = SweepThreads(chunks.size());
    std::vector<OwnMemory::Vector<std::pair<std::uintptr_t, std::uintptr_t>>> perThread(nthreads);
    std::vector<std::size_t> qScanned(nthreads, 0);
    const bool complete = SweepInParallel(chunks, nthreads,
        [&](unsigned int tid, const SweepChunk& c) {
            auto& vec = perThread[tid];
            qScanned[tid] += SweepForKlasses(c, set, set, [&](std::uintptr_t addr, std::uintptr_t klass) {
                vec.emplace_back(addr, klass);
            });
        });
    if (!complete) {
        Log::Write(MagicStrings::LogCategoryScan,
                   "ReverseLookupIndex(IL2CPP): out of memory — partial index discarded, cache untouched");
        bases_.clear();
        return false;
    }

    // A cancelled sweep left each worker's slice partial (the workers break on
    // cancel). Publishing the concatenation would stamp a truncated index as
    // `valid` in the process-wide reuse cache and report success, so every later
    // Lookup() — including ones from a *different*, uncancelled request that
    // reuses the cache — would silently miss. Discard it and fail: callers fall
    // back to the (slower) direct backward scan and stay correct.
    if (ScanCancel::IsCancelRequested()) {
        Log::Write(MagicStrings::LogCategoryScan,
                   "ReverseLookupIndex(IL2CPP): build cancelled — partial index discarded, cache untouched");
        bases_.clear();
        return false;
    }

    std::size_t total = 0;
    for (auto& v : perThread) total += v.size();
    bases_.reserve(total);
    for (auto& v : perThread) {
        for (auto& pr : v) bases_.push_back(Entry{pr.first, pr.second});
    }
    // Sort ascending by base. Each chunk's hits are already ascending and
    // chunks don't overlap, but per-thread interleaving across the worklist
    // means the concatenation isn't globally sorted — sort once.
    std::sort(bases_.begin(), bases_.end(),
              [](const Entry& a, const Entry& b) { return a.base < b.base; });

    std::size_t qtotal = 0;
    for (std::size_t q : qScanned) qtotal += q;
    Log::Write(MagicStrings::LogCategoryScan,
               "ReverseLookupIndex(IL2CPP): instances=" + std::to_string(bases_.size()) +
               " qwords=" + std::to_string(qtotal) +
               " threads=" + std::to_string(nthreads));

    revIndexCache().Keep(bases_, reuseWindowMs, GetTickCount());
    return true;
}

AddressLookup ReverseLookupIndex::Lookup(std::uintptr_t addr, std::size_t maxBackwardScan) {
    AddressLookup out;
    out.queriedAddr = addr;

    // Match WhatIsAt's window math: round addr down to 8, allow a base as far
    // as (maxSteps-1)*8 below it. The nearest 8-aligned object base ≤ addr
    // inside that window is the containing instance (identical to the
    // backward scan's "first class pointer found" result).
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
        ResolveInstanceLookup(addr, lastBase_, lastKlass_, out);
        return out;
    }

    // Binary search for the nearest entry ≤ start whose object byte-extent
    // actually contains `addr`, backtracking over embedded klass pointers.
    auto sel = Discrete::AddressBounds::SelectContainingEntry(
        bases_, addr, start, lowest,
        [](const Entry& e) -> std::size_t {
            return ComputeIl2CppInstanceExtent(e.base, reinterpret_cast<Il2CppClass*>(e.klass));
        });
    if (!sel.found) {
        out.reason = "no_klass_in_range";
        return out;
    }

    lastBase_     = sel.entry.base;
    lastKlass_    = sel.entry.klass;
    lastNextBase_ = sel.nextBase;
    lastExtent_   = sel.extent;
    ++hits_;
    ResolveInstanceLookup(addr, sel.entry.base, sel.entry.klass, out);
    return out;
}

}  // namespace Discrete::IL2CPP
