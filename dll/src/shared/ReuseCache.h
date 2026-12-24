// ReuseCache.h — one large result kept for a short run of requests that ask for
// the same thing.
//
// The result can be a list of every object in the game. A caller that does not ask
// for reuse leaves none behind, and one that is too old for the next caller is
// released before a new one is built. No timer watches the window: at the end of
// the run the list stays until Release(), which is for whoever can tell that the
// run is over.
#pragma once

#include <cstddef>
#include <cstdint>
#include <mutex>
#include <new>

namespace Discrete::Shared {

template <typename Vec>
class ReuseCache {
public:
    // Copies the kept result into `out` when it is at most `windowMs` old. A miss
    // releases what is kept. `nowMs` is GetTickCount(), whose wrap is harmless.
    bool TryCopy(Vec& out, std::uint32_t windowMs, std::uint32_t nowMs) {
        std::lock_guard<std::mutex> lk(mu_);
        if (valid_ && windowMs > 0 && nowMs - builtAt_ <= windowMs) {
            try {
                out = kept_;
                return true;
            } catch (const std::bad_alloc&) {
                out.clear();
            }
        }
        ReleaseLocked();
        return false;
    }

    // Keeps a copy for the callers that follow; nothing when `windowMs` is 0 or
    // there is no memory for one.
    void Keep(const Vec& result, std::uint32_t windowMs, std::uint32_t nowMs) {
        if (windowMs == 0) return;
        std::lock_guard<std::mutex> lk(mu_);
        try {
            kept_    = result;
            builtAt_ = nowMs;
            valid_   = true;
        } catch (const std::bad_alloc&) {
            ReleaseLocked();
        }
    }

    // Gives the memory back, not only the contents.
    void Release() {
        std::lock_guard<std::mutex> lk(mu_);
        ReleaseLocked();
    }

    std::size_t KeptCapacity() const {
        std::lock_guard<std::mutex> lk(mu_);
        return kept_.capacity();
    }

private:
    void ReleaseLocked() {
        Vec().swap(kept_);
        valid_ = false;
    }

    mutable std::mutex mu_;
    Vec                kept_;
    std::uint32_t      builtAt_ = 0;
    bool               valid_   = false;
};

}  // namespace Discrete::Shared
