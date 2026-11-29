// ThrottledRetry.h — shared retry-throttle policy for lazy runtime
// resolvers and offset/table discoveries: latch permanently on first success,
// and on failure throttle subsequent retry attempts so a missing export or
// early startup call neither locks out recovery forever (std::call_once) nor
// floods logs / wastes syscalls on every RPC.
#pragma once

#include <atomic>
#include <cstdint>
#include <mutex>

namespace Discrete::RetryPolicy {

inline constexpr std::uint64_t kDefaultRetryIntervalMs = 1000u;

// Returns true when no failure has been recorded yet (`lastFailTickMs == 0`)
// or at least `intervalMs` have elapsed since `lastFailTickMs` (using unsigned
// subtraction so GetTickCount64 wraparound is well-defined).
inline bool CanRetryNow(std::uint64_t lastFailTickMs,
                        std::uint64_t nowTickMs,
                        std::uint64_t intervalMs = kDefaultRetryIntervalMs) noexcept {
    if (lastFailTickMs == 0u) return true;
    return (nowTickMs - lastFailTickMs) >= intervalMs;
}

// Non-zero tick stamp helper (avoids colliding with the 0 "never failed"
// sentinel if GetTickCount64 ever returned 0).
inline std::uint64_t NonZeroTick(std::uint64_t nowTickMs) noexcept {
    return (nowTickMs == 0u) ? 1u : nowTickMs;
}

// A value discovered lazily: published once as an immutable object, so readers
// never see a half-written one, and retried on the throttle until it succeeds.
// The value is leaked on purpose (safe across process teardown).
template <typename T>
class PublishOnce {
public:
    // `discover(T&)` returns true on success; it runs under this object's lock.
    // `nowMs()` is the tick source. Null until the first success.
    template <typename NowFn, typename DiscoverFn>
    const T* Get(NowFn&& nowMs, DiscoverFn&& discover) {
        if (const T* p = value_.load(std::memory_order_acquire)) return p;
        std::lock_guard<std::mutex> lk(mu_);
        if (const T* p = value_.load(std::memory_order_relaxed)) return p;
        if (!CanRetryNow(lastFailTickMs_, nowMs())) return nullptr;
        T local{};
        if (!discover(local)) {
            lastFailTickMs_ = NonZeroTick(nowMs());
            return nullptr;
        }
        const T* published = new T(local);
        value_.store(published, std::memory_order_release);
        return published;
    }

private:
    std::atomic<const T*> value_{nullptr};
    std::mutex            mu_;
    std::uint64_t         lastFailTickMs_ = 0;
};

}  // namespace Discrete::RetryPolicy
