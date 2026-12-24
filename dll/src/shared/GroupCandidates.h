// GroupCandidates.h — the steps of a "Multiple values" group scan between the raw
// hits and the session: hits in, candidate instances out. Runtime-free, so
// dll_core_test drives it.
#pragma once

#include "GroupMatch.h"
#include "GroupScanSession.h"
#include "Memory.h"
#include "OwnMemory.h"

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

namespace Discrete::GroupScan {

// Each distinct class and field name once. A scan has millions of hits and few
// names, and a 32-bit game has no room for a copy per hit.
class NamePool {
public:
    // Valid as long as the pool.
    const std::string* Intern(std::string name) { return &*names_.insert(std::move(name)).first; }
    std::size_t Size() const noexcept { return names_.size(); }

private:
    std::unordered_set<std::string> names_;
};

// One (instance, field) that the scan for slot `slotIdx` matched. The names belong
// to the scan's NamePool and are never null.
struct GroupScanHit {
    std::uintptr_t        instance    = 0;
    std::uintptr_t        addr        = 0;
    std::int64_t          fieldOffset = 0;
    std::uint8_t          value[8]    = {};
    const std::string*    asmName     = nullptr;
    const std::string*    ns          = nullptr;
    const std::string*    className   = nullptr;
    const std::string*    field       = nullptr;
    const std::string*    fieldType   = nullptr;
    const std::string*    fieldKind   = nullptr;
    Memory::ValueDataType width       = Memory::ValueDataType::Int32;  // the field's own width
    int                   slotIdx     = 0;
};

// Group hits by instance, dedup leaves by address (one leaf per field — the SDR
// distinctness key), build each slot's convergence list, and keep the instances
// where a System of Distinct Representatives exists across all slots. Sorted by
// instance address for a deterministic view.
//
// `perSlotLeafCap` bounds the leaves one slot brings into an object: a value that
// fills a big array must not leave the other slots without room. A field that an
// earlier slot brought in costs a later one nothing. `objectsCut` counts the objects
// that had more.
inline std::vector<Candidate> BuildGroupCandidates(const OwnMemory::Vector<GroupScanHit>& hits,
                                                   int nSlots, std::size_t retainCap,
                                                   std::size_t perSlotLeafCap,
                                                   std::size_t* objectsCut = nullptr) {
    const auto slots = static_cast<std::size_t>(nSlots);
    // Most instances miss a slot. Find those first, so that they get no names and
    // no containers of their own.
    OwnMemory::Map<std::uintptr_t, std::uint32_t> slotsSeen;
    for (const auto& h : hits) slotsSeen[h.instance] |= 1u << h.slotIdx;
    const std::uint32_t everySlot = (1u << nSlots) - 1u;

    struct Accum {
        Candidate                               cand;
        std::vector<std::size_t>                added;       // leaves each slot brought in
        std::unordered_map<std::uintptr_t, int> leafByAddr;  // addr -> index into cand.leaves
        bool                                    cut = false;
    };
    std::unordered_map<std::uintptr_t, Accum> byInst;
    for (const auto& h : hits) {
        if (slotsSeen[h.instance] != everySlot) continue;
        const auto slot = static_cast<std::size_t>(h.slotIdx);
        Accum& a = byInst[h.instance];
        if (a.cand.instAddr == 0) {
            a.cand.instAddr  = h.instance;
            a.cand.asmName   = *h.asmName;
            a.cand.ns        = *h.ns;
            a.cand.className = *h.className;
            a.cand.slotLeaves.assign(slots, {});
            a.added.assign(slots, 0u);
        }
        int leafIdx;
        auto it = a.leafByAddr.find(h.addr);
        if (it == a.leafByAddr.end()) {
            if (a.added[slot] >= perSlotLeafCap) {
                a.cut = true;
                continue;
            }
            ++a.added[slot];
            Leaf lf;
            lf.addr        = h.addr;
            lf.fieldOffset = h.fieldOffset;
            lf.width       = h.width;
            lf.field       = *h.field;
            lf.fieldType   = *h.fieldType;
            lf.fieldKind   = *h.fieldKind;
            std::memcpy(lf.prevValue, h.value, 8);
            leafIdx = static_cast<int>(a.cand.leaves.size());
            a.cand.leaves.push_back(std::move(lf));
            a.leafByAddr.emplace(h.addr, leafIdx);
        } else {
            leafIdx = it->second;
        }
        auto& sl = a.cand.slotLeaves[slot];
        if (std::find(sl.begin(), sl.end(), leafIdx) == sl.end())
            sl.push_back(leafIdx);
    }

    std::vector<Candidate> out;
    std::size_t cut = 0;
    for (auto& kv : byInst) {
        Candidate& c = kv.second.cand;
        std::vector<GroupMatch::SlotMatches> sm(slots);
        for (std::size_t s = 0; s < slots; ++s) sm[s].leafIdx = c.slotLeaves[s];
        if (!GroupMatch::HasDistinctAssignment(sm, static_cast<int>(c.leaves.size()))) continue;
        if (kv.second.cut) ++cut;
        out.push_back(std::move(c));
    }
    if (objectsCut != nullptr) *objectsCut = cut;
    std::sort(out.begin(), out.end(),
              [](const Candidate& a, const Candidate& b) { return a.instAddr < b.instAddr; });
    if (out.size() > retainCap) out.resize(retainCap);
    return out;
}

// The current value of a leaf, zero-padded. Reads the field's own width and no
// more: the bytes behind the last field of a heap page may not be readable.
inline bool ReadLeafValue(const Leaf& leaf, std::uint8_t (&out)[8]) noexcept {
    std::memset(out, 0, sizeof(out));
    return Memory::SafeReadBytes(reinterpret_cast<const void*>(leaf.addr), out,
                                 Memory::ValueDataTypeSize(leaf.width));
}

}  // namespace Discrete::GroupScan
