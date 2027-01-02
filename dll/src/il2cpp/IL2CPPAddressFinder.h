// IL2CPPAddressFinder.h — reverse lookup: given an arbitrary process address,
// walk backwards in 8-byte strides for an Il2Cpp object header (first qword ==
// Il2CppClass*) and resolve which managed instance the address sits inside.
//
// A header word is accepted when it is a TypeDef class (cached by enumerating
// every assembly once) or a dynamic klass — a closed generic instantiation or an
// array klass, which no TypeDef names — validated by reading its struct. Only
// accepted pointers are ever passed to the runtime.
#pragma once

#include "IL2CPPTypes.h"
#include "../shared/ExportHelpers.h"
#include "../shared/OwnMemory.h"

#include <cstddef>
#include <cstdint>
#include <functional>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace Discrete::IL2CPP {

// Field-offset resolution result: the declared field the queried address falls
// inside, or the closest one below it when there is no exact match.
struct FieldHit {
    bool          present = false;
    std::string   name;
    std::string   typeName;
    std::size_t   offset      = 0;       // declared offset inside the instance
    std::size_t   size        = 0;       // size of this field's storage
    std::uint32_t flags       = 0;
    bool          isStatic    = false;
    bool          isValueType = false;
    bool          isEnum      = false;
    std::string   underlyingTypeName;     // when isEnum == true
    std::string   declaredIn;             // class name where this field was declared
    // Classifier for the queried address:
    //   "leaf"           — exact match on a primitive-sized value-type field
    //   "value-struct"   — exact match on a multi-field value type (Vector3 etc.)
    //   "pointer"        — exact match on a reference-type field (string / class / array)
    //   "interior"       — address falls inside the field but not at its boundary
    std::string   kind;
    std::ptrdiff_t interiorOffset = 0;    // when kind == "interior", offset within the field
    // CLR names of the primitives that start at the queried address, looking through
    // structs, enums and array elements. Several where an explicit layout overlaps them.
    std::vector<std::string> scalarTypes;
};

struct AddressLookup {
    bool         found = false;          // true → scan landed on a managed instance
    std::string  reason;                  // populated when found == false
    // Populated when found == true:
    std::uintptr_t instance    = 0;      // base of the containing managed object
    std::uintptr_t klassPtr    = 0;      // Il2CppClass* read from object header
    std::string  assembly;                // e.g. "Assembly-CSharp"
    std::string  ns;                      // namespace; "" for global
    std::string  className;               // e.g. "PLY_WORK"
    std::ptrdiff_t fieldOffset = 0;      // bytes from instance base to queried address
    // Field resolution. `field` carries the matching declared field when the
    // queried offset falls inside one; otherwise `field.present` is false and
    // `nearestField` carries the closest field below the offset (with
    // `nearestFieldDelta` measuring the gap).
    FieldHit       field;
    FieldHit       nearestField;
    std::ptrdiff_t nearestFieldDelta = 0;
    // Always populated:
    std::uintptr_t queriedAddr = 0;
    std::uintptr_t scannedFrom = 0;       // inclusive
    std::uintptr_t scannedTo   = 0;       // exclusive
    std::size_t  scannedSteps  = 0;       // number of 8-byte probes attempted
};

struct ClassRangeStats {
    bool          built       = false;
    std::size_t   classCount  = 0;
    std::uintptr_t minKlass   = 0;
    std::uintptr_t maxKlass   = 0;
};

// Build (or refresh) the cached set of Il2CppClass* pointers reachable from
// the runtime domain. Idempotent; safe to call from any thread. Returns true
// when the cache holds at least one entry. Internally walks every assembly
// → image → class enumerated by IL2CPPClassWalker, so it costs one full
// class enumeration on first call (~tens of ms for typical games). A later call
// adds the assemblies loaded since, at most once per Shared::kImageRecheckMs.
bool BuildClassRangeCache();

// Discard cached state so the next BuildClassRangeCache enumerates everything again.
void InvalidateClassRangeCache();

// Give back the instance list that ReverseLookupIndex::Build keeps for a run of
// scans. Call it when the run is over; the next Build() walks the heap again.
void ReleaseReverseIndexCache();

ClassRangeStats GetClassRangeStats();

// For Memory::ScanForPointer(target): refuses the metadata words that hold
// `target` but start no object, as the sweeps below do: by the word and the one behind
// it, and by the ranges of the managed heap where the runtime lists them fast. A lookup of a
// single address goes by the words alone. Null when the class cache is unavailable. The
// predicate makes no runtime call.
std::function<bool(std::uintptr_t)> MetadataHitFilter(Il2CppClass* target);

// Strategy A backward scan from `addr`. Walks backwards in 8-byte strides up
// to `maxBackwardScan` bytes, validates each candidate via the class-range
// cache + SEH-protected name probe, returns the first hit. Builds the cache
// implicitly on first use.
AddressLookup WhatIsAt(std::uintptr_t addr, std::size_t maxBackwardScan);

// Layout of the elements an array of `klass` holds. False when the class cannot be
// read. Not for a generic definition, which has no layout to ask for.
bool DescribeElementClass(Il2CppClass* klass, ExportHelpers::ArrayElementClass& out);
// The element class of the live array object at `arrayObj`, from its own header.
// False when that is no array.
bool DescribeArrayElement(std::uintptr_t arrayObj, ExportHelpers::ArrayElementClass& out);

// Superset of WhatIsAt that also accepts value-type-element array objects
// (int[], ItemInfo[], List<T>._items backing arrays) whose runtime-synthesized
// klass is absent from the metadata class cache. Used as the value-scan
// fallback for candidates the ReverseLookupIndex couldn't attribute, so a
// scalar hit inside a struct array element resolves to ElementType[idx].member
// instead of being dropped. SAFE: an unvalidated candidate is only read via
// Memory::SafeReadBytes (never passed to a runtime API); every API call runs on
// the validated element class. Same backward-scan + ThreadAttachGuard contract
// as WhatIsAt.
AddressLookup WhatIsAtAcceptingArrays(std::uintptr_t addr, std::size_t maxBackwardScan);

// Identity + field/array resolution, given a confirmed managed instance
// (`instance` base + its validated Il2CppClass* `klassPtr`) and the queried
// `addr`. PRECONDITION: caller holds a ThreadAttachGuard for the IL2CPP domain
// (the SEH name/declaring/namespace/image probes need it). Leaves
// scannedFrom/To/Steps untouched (backward-scan diagnostics).
void ResolveInstanceLookup(std::uintptr_t addr, std::uintptr_t instance,
                           std::uintptr_t klassPtr, AddressLookup& out);

// Which closed generic instantiations a bulk walk also records. Array klasses are
// never recorded: an array's elements belong to the field that holds it.
struct DynamicKlassScope {
    std::unordered_set<std::uintptr_t> images;             // Il2CppImage* in scope
    std::size_t                        maxKlasses = 2048;
};

// "All instances of all known classes" in one heap pass, grouped by class
// pointer, at most `perClassCap` addresses per class (the lowest ones). The keys
// are raw Il2CppClass*; the caller resolves names under a ThreadAttachGuard.
struct BulkInstancesResult {
    OwnMemory::Map<Il2CppClass*, std::vector<std::uintptr_t>> byClass;
    std::size_t                          totalQwordsScanned = 0;
    std::size_t                          totalInstances     = 0;
    std::size_t                          regionsTotal       = 0;
    std::size_t                          regionsScanned     = 0;
    std::size_t                          regionsSkipImage   = 0;
    std::size_t                          regionsSkipStack   = 0;
    std::size_t                          bytesScanned       = 0;
    bool                                 cancelled          = false;
    bool                                 incomplete         = false;  // a worker ran out of memory
    OwnMemory::Vector<Il2CppClass*>      dynamicKlasses;     // in scope; not all have instances
    bool                                 dynamicTruncated   = false;  // some may be missing
};
BulkInstancesResult FindAllInstances(std::size_t perClassCap,
                                     const DynamicKlassScope* dynamicScope = nullptr);

// Image of a validated class; null when the runtime cannot say. Caller holds a
// ThreadAttachGuard, here and below.
//
// Names of a closed generic instantiation: `ns` of its outermost declaring type,
// and "Outer/Pool`1<Game.Bullet>". False when the runtime cannot spell its type
// arguments, without which two instantiations would share a name.
const Il2CppImage* ImageOfClass(Il2CppClass* klass);
bool DescribeDynamicKlass(Il2CppClass* klass, std::string& ns, std::string& name);

// ---------------------------------------------------------------------------
// Batch reverse-lookup index (interval lookup + locality cache).
// ---------------------------------------------------------------------------
//
// WhatIsAt() answers ONE address by walking backwards up to maxBackwardScan
// bytes hunting for a class pointer; a value scan needs that once PER candidate.
// This index flips it: ONE up-front heap walk records every managed instance's
// base, sorted; then each candidate is an O(log N) search for the nearest base ≤
// addr (with an O(1) locality fast-path for clustered candidates).
//
// It covers the same klasses WhatIsAt accepts. Two differences remain: a klass
// created after Build() is unknown to the index, and WhatIsAtAcceptingArrays can
// still recognise arrays whose klass fails the dynamic-klass validation.
//
// Lifetime: build once before a candidate loop, throw away after. NOT cached
// across calls — a GC cycle would invalidate the bases and we get no GC
// notification.
class ReverseLookupIndex {
public:
    // Build the index: a parallel heap pass for the dynamic klasses, then one
    // collecting a FLAT, uncapped (instanceBase, klassPtr) list, sorted by base.
    // Returns false if the class cache is unavailable, or the walk was cancelled
    // or ran out of memory (caller should fall back to WhatIsAt).
    //
    // reuseWindowMs > 0 opts into a process-wide cache of the sorted base list:
    // if a previous Build() that opted in ran within the window, its bases are copied instead
    // of re-walking the heap. For a fan-out of back-to-back scans whose
    // instance-base lists are identical. 0 (default) = always a fresh walk
    // (single / refine scans must stay fresh — a GC cycle between calls would
    // invalidate stale bases).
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

    // One sorted (base, klass) instance record. Public so the process-wide
    // reuse cache (see Build's reuseWindowMs) can store/copy it.
    struct Entry { std::uintptr_t base; std::uintptr_t klass; };

private:
    OwnMemory::Vector<Entry> bases_;     // sorted ascending by base
    // Locality cache — adjacent value-scan candidates usually fall in the same
    // instance. Remember the last hit's base AND the next base above it; a new
    // addr whose 8-rounded `start` lies in [lastBase_, lastNextBase_) provably
    // has lastBase_ as its nearest base ≤ start (no other base in between), so
    // we can skip the binary search. Caching just [base, base+window) would be
    // WRONG — a closer base could sit between lastBase_ and addr.
    std::uintptr_t lastBase_     = 0;
    std::uintptr_t lastKlass_    = 0;
    std::uintptr_t lastNextBase_ = 0;    // base of the next instance above lastBase_
    std::size_t    lastExtent_   = 0;    // byte extent of lastBase_ (0 = unknown)
    std::size_t    hits_         = 0;
    std::size_t    localityHits_ = 0;
};

}  // namespace Discrete::IL2CPP
