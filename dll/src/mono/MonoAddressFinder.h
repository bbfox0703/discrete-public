// MonoAddressFinder.h — reverse lookup: which managed instance an arbitrary
// address sits inside. Counterpart of il2cpp/IL2CPPAddressFinder.h.
//
// Mono difference: an object's first word points at a MonoVTable*, not a
// MonoClass*. Vtables are verified lazily (klass at +0 is a TypeDef class or a
// validated dynamic klass, MonoDomain* at +2*ptr is the root domain) and
// memoised; mono_class_vtable is never called, since it allocates.
#pragma once

#include "MonoTypes.h"
#include "../shared/ExportHelpers.h"
#include "../shared/OwnMemory.h"

#include <cstddef>
#include <cstdint>
#include <functional>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace Discrete::Mono {

// Same shape as the IL2CPP `FieldHit`. Documented in detail in
// il2cpp/IL2CPPAddressFinder.h.
struct FieldHit {
    bool          present = false;
    std::string   name;
    std::string   typeName;
    std::size_t   offset      = 0;
    std::size_t   size        = 0;
    std::uint32_t flags       = 0;
    bool          isStatic    = false;
    bool          isValueType = false;
    bool          isEnum      = false;
    std::string   underlyingTypeName;
    std::string   declaredIn;
    std::string   kind;
    std::ptrdiff_t interiorOffset = 0;
    // CLR names of the primitives that start at the queried address, looking through
    // structs, enums and array elements. Several where an explicit layout overlaps them.
    std::vector<std::string> scalarTypes;
};

struct AddressLookup {
    bool         found = false;
    std::string  reason;
    std::uintptr_t instance    = 0;
    std::uintptr_t klassPtr    = 0;      // resolved MonoClass*
    std::uintptr_t vtablePtr   = 0;      // MonoVTable* found in object header
    std::string  assembly;
    std::string  ns;
    std::string  className;
    std::ptrdiff_t fieldOffset = 0;
    // Field resolution, as in IL2CPP::AddressLookup.
    FieldHit       field;
    FieldHit       nearestField;
    std::ptrdiff_t nearestFieldDelta = 0;
    std::uintptr_t queriedAddr = 0;
    std::uintptr_t scannedFrom = 0;
    std::uintptr_t scannedTo   = 0;
    std::size_t  scannedSteps  = 0;
};

struct ClassRangeStats {
    bool          built       = false;
    std::size_t   classCount  = 0;
    std::size_t   vtableCount = 0;
    std::uintptr_t minKlass   = 0;
    std::uintptr_t maxKlass   = 0;
    std::uintptr_t minVtable  = 0;
    std::uintptr_t maxVtable  = 0;
};

// Build the set of known classes; once built, add the assemblies loaded since, at
// most once per Shared::kImageRecheckMs.
bool BuildClassRangeCache();
void InvalidateClassRangeCache();
#if defined(DISCRETE_MONO_RESOLVER_TESTING)
// The next BuildClassRangeCache looks for new assemblies without waiting.
void ExpireImageRecheckForTests();
#endif

// Give back the instance list that ReverseLookupIndex::Build keeps for a run of
// scans. Call it when the run is over; the next Build() walks the heap again.
void ReleaseReverseIndexCache();
ClassRangeStats GetClassRangeStats();

AddressLookup WhatIsAt(std::uintptr_t addr, std::size_t maxBackwardScan);

// ScanForPointer's `reject` for a search for the vtable of `target`: true for a word
// that is no object header. Empty when the class cache cannot be built.
std::function<bool(std::uintptr_t)> RuntimeTableFilter(MonoClass* target);

// Layout of the elements an array of `klass` holds. False when the class cannot be
// read. Not for a generic definition, which has no layout to ask for.
bool DescribeElementClass(MonoClass* klass, ExportHelpers::ArrayElementClass& out);
// The element class of the live array object at `arrayObj`, from its own header.
// False when that is no array.
bool DescribeArrayElement(std::uintptr_t arrayObj, ExportHelpers::ArrayElementClass& out);

// Identity + field/array resolution, given a confirmed managed instance
// (`instance` base, its MonoVTable* `vtablePtr`, and the resolved MonoClass*
// `klassPtr`) and the queried `addr`. PRECONDITION: caller holds a
// ThreadAttachGuard for the Mono root domain (the SEH name/namespace/image +
// field-walk probes need it). Leaves scannedFrom/To/Steps untouched.
void ResolveInstanceLookup(std::uintptr_t addr, std::uintptr_t instance,
                           std::uintptr_t vtablePtr, std::uintptr_t klassPtr,
                           AddressLookup& out);

// Which closed generic instantiations a bulk walk also records. Array klasses are
// never recorded: an array's elements belong to the field that holds it.
struct DynamicKlassScope {
    std::unordered_set<std::uintptr_t> images;             // MonoImage* in scope
    // A 32-bit game pays for every recorded address out of its own 2-4 GB.
    std::size_t maxKlasses = (sizeof(void*) == 8) ? 2048 : 512;
};

// "All instances of all known classes" in one heap pass, grouped by class, at
// most `perClassCap` addresses per class.
struct BulkInstancesResult {
    OwnMemory::Map<MonoClass*, std::vector<std::uintptr_t>> byClass;
    std::size_t                          totalQwordsScanned = 0;
    std::size_t                          totalInstances     = 0;
    std::size_t                          regionsTotal       = 0;
    std::size_t                          regionsScanned     = 0;
    std::size_t                          regionsSkipImage   = 0;
    std::size_t                          regionsSkipStack   = 0;
    std::size_t                          bytesScanned       = 0;
    std::size_t                          vtablesResolved    = 0;
    bool                                 cancelled          = false;
    bool                                 incomplete         = false;  // a region was cut short by low memory
    OwnMemory::Vector<MonoClass*>        dynamicKlasses;     // generic instantiations in byClass
    bool                                 dynamicTruncated   = false;
};
BulkInstancesResult FindAllInstances(std::size_t perClassCap,
                                     const DynamicKlassScope* dynamicScope = nullptr);

// See the IL2CPP twins.
MonoImage* ImageOfClass(MonoClass* klass);
bool DescribeDynamicKlass(MonoClass* klass, std::string& ns, std::string& name);

// ---------------------------------------------------------------------------
// Batch reverse-lookup index; see IL2CPP::ReverseLookupIndex for the design.
// ---------------------------------------------------------------------------
//
// Mono difference vs IL2CPP: the walk can't binary-search the header qword
// directly (it's a MonoVTable*, not a MonoClass*). Build() derefs each
// candidate vtable to its klass + validates the MonoVTable::domain field
// against the root domain (same structural check FindAllInstances uses) before
// recording the instance. Build() is single-threaded by design: the heap walk
// can starve a 32-bit Mono game's main thread, so it keeps the bulk walk's
// Sleep(1)-yield-every-16MB pacing rather than sweeping in parallel.
//
// Lifetime: build once before a candidate loop, throw away after. NOT cached
// across calls — a GC cycle would invalidate the bases and we get no GC
// notification (same staleness rationale as WhatIsAt's per-call freshness).
class ReverseLookupIndex {
public:
    // Build the index: one single-threaded heap walk (mirrors FindAllInstances'
    // region filter + vtable→klass deref + domain validation + Sleep(1) yield)
    // collecting a FLAT, uncapped (instanceBase, vtable, klass) list, sorted by
    // base. Returns false if the class cache is unavailable (caller should fall
    // back to WhatIsAt), or the walk was cancelled or ran out of memory.
    //
    // reuseWindowMs > 0 opts into a process-wide cache of the sorted base list:
    // if a previous Build() that opted in ran within the window, its bases are copied instead
    // of re-walking the heap. For a fan-out of back-to-back scans whose
    // instance-base lists are identical. 0 (default) = always a fresh walk —
    // single / refine scans must stay fresh because a GC cycle between calls
    // would invalidate stale bases (same freshness rationale as WhatIsAt).
    bool Build(std::uint32_t reuseWindowMs = 0);

    // Resolve `addr` to its managed instance + field under WhatIsAt's contract.
    // `maxBackwardScan` bounds how far below `addr` a base
    // may sit to still count as containing it (same window WhatIsAt uses).
    // PRECONDITION: caller holds a ThreadAttachGuard (ResolveInstanceLookup's
    // SEH name probes need it). On a miss, returns AddressLookup{found=false}
    // with reason "no_klass_in_range".
    AddressLookup Lookup(std::uintptr_t addr, std::size_t maxBackwardScan);

    std::size_t InstanceCount() const { return bases_.size(); }
    std::size_t HitCount()      const { return hits_; }
    std::size_t LocalityHits()  const { return localityHits_; }

    // One sorted (base, vtable, klass) instance record. Public so the
    // process-wide reuse cache (see Build's reuseWindowMs) can store/copy it.
    struct Entry { std::uintptr_t base; std::uintptr_t vtable; std::uintptr_t klass; };

private:
    OwnMemory::Vector<Entry> bases_;     // sorted ascending by base
    // Locality cache — see IL2CPP::ReverseLookupIndex for why caching
    // [lastBase_, lastNextBase_) (not [base, base+window)) is the correct
    // invariant for skipping the binary search.
    std::uintptr_t lastBase_     = 0;
    std::uintptr_t lastVtable_   = 0;
    std::uintptr_t lastKlass_    = 0;
    std::uintptr_t lastNextBase_ = 0;    // base of the next instance above lastBase_
    std::size_t    lastExtent_   = 0;    // byte extent of lastBase_ (0 = unknown)
    std::size_t    hits_         = 0;
    std::size_t    localityHits_ = 0;
};

}  // namespace Discrete::Mono
