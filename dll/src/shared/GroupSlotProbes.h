// GroupSlotProbes.h — the value scans that one slot of a group First Scan stands for.
// Runtime-free, so dll_core_test drives it.
#pragma once

#include "GroupProbeRule.h"
#include "Memory.h"
#include "OwnMemory.h"
#include "RefineRange.h"

#include <nlohmann/json.hpp>

#include <algorithm>
#include <cstddef>
#include <vector>

namespace Discrete::GroupScan {

// One request per width of `widths` that can hold a match, without one that would find
// the addresses of another. `pack(operand, width, bytes)` is false for a number that is
// no value of the width.
//
// With several widths the client named no type, so its numbers say nothing about the
// width: a range is cut to what each one covers. A single width was asked for by name
// and has to hold the operands as they are.
//
// Returns why the slot cannot be scanned, or null.
template <typename Pack>
const char* SlotProbes(const nlohmann::json& slot, Memory::ValueScanType type,
                       const std::vector<Memory::ValueDataType>& widths, Pack&& pack,
                       OwnMemory::Vector<Memory::ValueScanRequest>& out) {
    const bool range = type == Memory::ValueScanType::Range;
    const bool cut   = range && widths.size() > 1;
    if (!slot.contains("value")) return "slot missing 'value'";
    if (range && !slot.contains("valueTo")) return "slot scanType=range requires 'valueTo'";

    for (const Memory::ValueDataType width : widths) {
        Memory::ValueScanRequest req{};
        req.dataType      = width;
        req.scanType      = type;
        req.tolerance     = slot.value("tolerance", 0.0001);
        req.alignment     = static_cast<std::size_t>(slot.value("alignment", 0));
        req.skipDenormals = true;
        const bool fits = cut
            ? RefineRange::Fit(slot["value"], slot["valueTo"], width, req.lo, req.hi)
            : pack(slot["value"], width, req.lo) && (!range || pack(slot["valueTo"], width, req.hi));
        if (!fits) continue;
        if (std::none_of(out.begin(), out.end(), [&](const auto& other) { return SameProbe(other, req); }))
            out.push_back(req);
    }
    if (!out.empty()) return nullptr;
    return cut ? "no numeric width has a value from slot 'value' to 'valueTo'"
               : "slot 'value' fits no numeric width";
}

}  // namespace Discrete::GroupScan
