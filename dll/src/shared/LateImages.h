// LateImages.h — the assemblies a game loads after the address finder has built its
// class sets. An object of a class the sets lack is not recognised at all, so the
// list of loaded assemblies is read again now and then.
#pragma once

#include "ThrottledRetry.h"

#include <algorithm>
#include <atomic>
#include <cstdint>

namespace Discrete::Shared {

// Reading the list takes the runtime's assembly lock, which the game wants too.
inline constexpr std::uint64_t kImageRecheckMs = 5000u;

// When to read the list again. Safe to ask from any thread, and cheap enough for
// every address lookup.
class ImageRecheckTimer {
public:
    // The list was read at `nowMs`.
    void Stamp(std::uint64_t nowMs) noexcept {
        last_.store(RetryPolicy::NonZeroTick(nowMs), std::memory_order_relaxed);
    }
    // True for one caller per interval; that caller reads the list.
    bool Due(std::uint64_t nowMs) noexcept {
        std::uint64_t last = last_.load(std::memory_order_relaxed);
        return RetryPolicy::CanRetryNow(last, nowMs, kImageRecheckMs) &&
               last_.compare_exchange_strong(last, RetryPolicy::NonZeroTick(nowMs),
                                             std::memory_order_relaxed);
    }
    // The next Due() is true.
    void Expire() noexcept { last_.store(0u, std::memory_order_relaxed); }

private:
    std::atomic<std::uint64_t> last_{0u};
};

// Appends the images of `loaded` that the sorted `known` lacks, and the classes of
// those images. `classesOf(image)` walks a whole image, so it is asked about new
// ones alone. False when there is none.
template <typename Assemblies, typename Words, typename ClassesOfFn>
bool AppendNewImages(const Assemblies& loaded, const Words& known, ClassesOfFn&& classesOf,
                     Words& images, Words& classes) {
    bool any = false;
    for (const auto& a : loaded) {
        if (a.image == nullptr) continue;
        const auto image = reinterpret_cast<std::uintptr_t>(a.image);
        if (std::binary_search(known.begin(), known.end(), image)) continue;
        any = true;
        images.push_back(image);
        for (const auto& c : classesOf(a.image)) {
            if (c.klass != nullptr) classes.push_back(reinterpret_cast<std::uintptr_t>(c.klass));
        }
    }
    return any;
}

}  // namespace Discrete::Shared
