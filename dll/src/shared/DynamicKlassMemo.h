// DynamicKlassMemo.h — verdicts on klass candidates that no TypeDef names: the
// closed generic instantiations and array klasses the runtime creates on demand.
//
// Header-only and runtime-independent; both address finders use it and
// dll_core_test drives it with a counting validator.
#pragma once

#include "OwnMemory.h"

#include <cstddef>
#include <cstdint>
#include <mutex>
#include <utility>

namespace Discrete::AddressBounds {

enum class DynamicKlassKind : std::uint8_t { NotAKlass, Instance, Array };

// Address window the known klasses live in, widened by a slack. Klasses come out
// of a few runtime pools, so a heap word far outside it is not worth a probe.
struct KlassSpan {
    std::uintptr_t lo = 0u;
    std::uintptr_t hi = 0u;

    bool Contains(std::uintptr_t p) const noexcept { return p >= lo && p <= hi; }

    static KlassSpan Around(std::uintptr_t minKlass, std::uintptr_t maxKlass,
                            std::uintptr_t slack) noexcept {
        KlassSpan s;
        s.lo = (minKlass > slack) ? minKlass - slack : 0u;
        s.hi = (maxKlass < UINTPTR_MAX - slack) ? maxKlass + slack : UINTPTR_MAX;
        return s;
    }
};

// Who is asking. A probe costs a VirtualQuery and a few guarded reads inside the
// game, and most heap words are not klasses.
enum class ProbeEffort {
    Exact,  // one address from a user: probe whatever is new
    Batch,  // one of tens of thousands of scan hits: stay cheap
};

// A verdict holds for the set of known classes and images it was reached with, so a
// memo belongs to one set and goes with it. A walk that still uses an older set then
// cannot tell a newer one that a class is none.
class DynamicKlassMemo {
public:
    DynamicKlassMemo(std::size_t positiveCap, std::size_t negativeCap)
        : positiveCap_(positiveCap), negativeCap_(negativeCap) {}

    // `validate(candidate)` returns a DynamicKlassKind; it runs unlocked and at
    // most once per remembered candidate. Once the negative side is full, unknown
    // words are refused unprobed: always for Batch, outside `span` for Exact.
    // That bounds the total number of probes instead of repeating them.
    template <typename ValidateFn>
    DynamicKlassKind Classify(std::uintptr_t candidate, const KlassSpan& span,
                              ProbeEffort effort, ValidateFn&& validate) {
        {
            std::lock_guard<std::mutex> lk(mu_);
            if (auto it = positive_.find(candidate); it != positive_.end()) return it->second;
            if (negative_.find(candidate) != negative_.end()) return DynamicKlassKind::NotAKlass;
            const bool full   = negative_.size() >= negativeCap_;
            const bool inSpan = span.Contains(candidate);
            if (effort == ProbeEffort::Batch ? (full || !inSpan) : (full && !inSpan)) {
                return DynamicKlassKind::NotAKlass;
            }
        }
        const DynamicKlassKind kind = validate(candidate);
        std::lock_guard<std::mutex> lk(mu_);
        if (kind == DynamicKlassKind::NotAKlass) {
            if (negative_.size() < negativeCap_) negative_.insert(candidate);
        } else {
            InsertLocked(candidate, kind);
        }
        return kind;
    }

    // Record a klass found by other means. Returns false once the cap is reached.
    bool Insert(std::uintptr_t klass, DynamicKlassKind kind) {
        std::lock_guard<std::mutex> lk(mu_);
        negative_.erase(klass);
        return InsertLocked(klass, kind);
    }

    OwnMemory::Vector<std::pair<std::uintptr_t, DynamicKlassKind>> Klasses() const {
        std::lock_guard<std::mutex> lk(mu_);
        return {positive_.begin(), positive_.end()};
    }

private:
    bool InsertLocked(std::uintptr_t klass, DynamicKlassKind kind) {
        if (auto it = positive_.find(klass); it != positive_.end()) {
            it->second = kind;
            return true;
        }
        if (positive_.size() >= positiveCap_) return false;
        positive_.emplace(klass, kind);
        return true;
    }

    mutable std::mutex                               mu_;
    OwnMemory::Map<std::uintptr_t, DynamicKlassKind> positive_;
    OwnMemory::Set<std::uintptr_t>                   negative_;
    std::size_t                                      positiveCap_;
    std::size_t                                      negativeCap_;
};

}  // namespace Discrete::AddressBounds
