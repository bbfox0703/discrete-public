// HeapSections.h — the address ranges a garbage collector says its heap lies in.
#pragma once

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <iterator>

#include "OwnMemory.h"

namespace Discrete {

/// Filled from the collector's own walk, then sealed and read-only. Ranges are kept in
/// whole pages: the collector hands its memory out in those, and a walk beside a running
/// game can report a range a few bytes off.
class HeapSections {
public:
    /// May throw std::bad_alloc.
    void Add(std::uintptr_t start, std::size_t size) {
        if (size == 0 || start + size < start) return;
        const std::uintptr_t lo = start & ~(kPage - 1u);
        const std::uintptr_t hi = (start + size + kPage - 1u) & ~(kPage - 1u);
        if (hi <= lo) return;
        if (!ranges_.empty() && lo >= ranges_.back().lo && lo <= ranges_.back().hi) {
            ranges_.back().hi = (std::max)(ranges_.back().hi, hi);
            return;
        }
        ranges_.push_back({lo, hi});
    }

    void Seal() {
        std::sort(ranges_.begin(), ranges_.end(), [](const Range& a, const Range& b) { return a.lo < b.lo; });
        std::size_t kept = 0;
        for (const Range& r : ranges_) {
            if (kept != 0 && r.lo <= ranges_[kept - 1].hi) {
                ranges_[kept - 1].hi = (std::max)(ranges_[kept - 1].hi, r.hi);
            } else {
                ranges_[kept++] = r;
            }
        }
        ranges_.resize(kept);
    }

    bool Contains(std::uintptr_t addr) const {
        const auto it = std::upper_bound(ranges_.begin(), ranges_.end(), addr,
                                         [](std::uintptr_t a, const Range& r) { return a < r.lo; });
        return it != ranges_.begin() && addr < std::prev(it)->hi;
    }

    bool        Empty() const { return ranges_.empty(); }
    std::size_t Count() const { return ranges_.size(); }

    std::uint64_t Bytes() const {
        std::uint64_t sum = 0;
        for (const Range& r : ranges_) sum += r.hi - r.lo;
        return sum;
    }

private:
    static constexpr std::uintptr_t kPage = 4096u;

    struct Range {
        std::uintptr_t lo = 0;
        std::uintptr_t hi = 0;
    };
    OwnMemory::Vector<Range> ranges_;
};

}  // namespace Discrete
