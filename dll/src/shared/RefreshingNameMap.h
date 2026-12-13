// RefreshingNameMap.h — a name → value map read from a source that only grows, rebuilt on a
// miss at most once per interval.
//
// The Mono backend keeps its assembly-name → MonoImage* map in one. Reading the source walks
// every loaded assembly under the runtime's lock, and a walk per lookup from the worker thread
// has frozen games; a hit costs no walk here. A name the source lacks rebuilds the map at most
// once per interval, so a newly loaded assembly is found within one interval and a name that
// never loads costs one walk per interval, not one per call.
#pragma once

#include <cstdint>
#include <mutex>
#include <string>
#include <unordered_map>
#include <utility>

namespace Discrete::Shared {

template <typename T>
class RefreshingNameMap {
public:
    using Map = std::unordered_map<std::string, T>;

    explicit RefreshingNameMap(std::uint64_t minRefreshMs) noexcept : minRefreshMs_(minRefreshMs) {}

    // The value for name, or T{} when there is none. `build(Map&)` fills a fresh map from the
    // source and returns false when the source could not be read: the map in hand is then kept,
    // and the next rebuild still waits out the interval.
    template <typename Build>
    T Find(const std::string& name, std::uint64_t nowMs, Build&& build) {
        std::lock_guard<std::mutex> lk(mu_);
        if (auto it = map_.find(name); it != map_.end()) return it->second;
        if (!DueLocked(nowMs)) return T{};
        RebuildLocked(nowMs, build);
        auto it = map_.find(name);
        return it != map_.end() ? it->second : T{};
    }

    // The whole map, rebuilt first when the last rebuild is an interval old.
    template <typename Build>
    Map Snapshot(std::uint64_t nowMs, Build&& build) {
        std::lock_guard<std::mutex> lk(mu_);
        if (DueLocked(nowMs)) RebuildLocked(nowMs, build);
        return map_;
    }

    // Forget everything; the next lookup rebuilds.
    void Clear() {
        std::lock_guard<std::mutex> lk(mu_);
        map_.clear();
        built_ = false;
    }

private:
    bool DueLocked(std::uint64_t nowMs) const noexcept {
        return !built_ || nowMs < lastBuildMs_ || nowMs - lastBuildMs_ >= minRefreshMs_;
    }

    template <typename Build>
    void RebuildLocked(std::uint64_t nowMs, Build& build) {
        built_ = true;
        lastBuildMs_ = nowMs;
        Map fresh;
        if (build(fresh)) map_ = std::move(fresh);
    }

    std::mutex          mu_;
    Map                 map_;
    std::uint64_t       lastBuildMs_ = 0;
    bool                built_ = false;
    const std::uint64_t minRefreshMs_;
};

}  // namespace Discrete::Shared
