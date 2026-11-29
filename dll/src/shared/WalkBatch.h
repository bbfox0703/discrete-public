// WalkBatch.h — the `walkInstances` command: many walkInstance requests in one
// round trip.
//
// The walk itself is the backend's walkInstance handler, so one item costs and
// returns what one walkInstance call does. This header owns the bounds: item
// count, time and reply size, plus the reasons to stop early. It calls no
// runtime function and holds no lock.
#pragma once

#include <nlohmann/json.hpp>

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <exception>
#include <new>
#include <string>
#include <utility>

namespace Discrete::WalkBatch {

inline constexpr std::size_t  kMaxItems      = 256;
inline constexpr std::int64_t kDefaultTimeMs = 250;
inline constexpr std::int64_t kMinTimeMs     = 20;
inline constexpr std::int64_t kMaxTimeMs     = 5000;
inline constexpr std::int64_t kDefaultBytes  = 4 * 1024 * 1024;
inline constexpr std::int64_t kMinBytes      = 64 * 1024;
inline constexpr std::int64_t kMaxBytes      = 16 * 1024 * 1024;

// Rough size of `j` on the wire, close enough to bound a reply without
// serializing it twice.
inline std::size_t ApproxSize(const nlohmann::json& j) {
    switch (j.type()) {
        case nlohmann::json::value_t::object: {
            std::size_t n = 2;
            for (auto it = j.begin(); it != j.end(); ++it) {
                n += it.key().size() + 4 + ApproxSize(it.value());
            }
            return n;
        }
        case nlohmann::json::value_t::array: {
            std::size_t n = 2;
            for (const auto& v : j) n += 1 + ApproxSize(v);
            return n;
        }
        case nlohmann::json::value_t::string:
            return j.get_ref<const std::string&>().size() + 2;
        default:
            return 8;
    }
}

// An integer argument clamped to [lo, hi]; `def` when it is absent or not an integer.
inline std::int64_t BoundArg(const nlohmann::json& args, const char* key,
                             std::int64_t def, std::int64_t lo, std::int64_t hi) {
    const auto it = args.find(key);
    if (it == args.end() || !it->is_number_integer()) return def;
    if (it->is_number_unsigned() &&
        it->get<std::uint64_t>() > static_cast<std::uint64_t>(hi)) return hi;
    return std::clamp(it->get<std::int64_t>(), lo, hi);
}

// Walks args["items"] in order. Each item is the argument object of one
// walkInstance call; its result, error included, is the entry of the same index
// in "results".
//
//   walk(item) -> json   one walk. An exception it throws becomes that item's
//                        error, except std::bad_alloc, which fails the request.
//   cancelled() -> bool  polled before every item.
//   faulted() -> bool    a runtime fault latched: no further item may enter the
//                        runtime.
//   nowMs() -> int64     a monotonic clock.
//
// When it stops early "stop" says why and "results" is shorter than "items". The
// first item is walked whatever the time and size bounds, so a caller that
// resends the rest makes progress.
template <typename Walk, typename Cancelled, typename Faulted, typename NowMs>
nlohmann::json Run(const nlohmann::json& args, Walk&& walk, Cancelled&& cancelled,
                   Faulted&& faulted, NowMs&& nowMs) {
    using json = nlohmann::json;
    if (!args.is_object() || !args.contains("items") || !args["items"].is_array()) {
        return json{{"error", "missing 'items' array"}};
    }
    const json& items = args["items"];
    if (items.size() > kMaxItems) {
        return json{{"error", "too many items (max " + std::to_string(kMaxItems) + ")"}};
    }
    const std::int64_t timeMs = BoundArg(args, "timeLimitMs", kDefaultTimeMs, kMinTimeMs, kMaxTimeMs);
    const std::int64_t bytes  = BoundArg(args, "byteLimit", kDefaultBytes, kMinBytes, kMaxBytes);

    const std::int64_t start = nowMs();
    std::int64_t used = 0;
    const char*  stop = nullptr;
    json results = json::array();
    for (const json& item : items) {
        if (cancelled()) { stop = "cancelled"; break; }
        if (faulted())   { stop = "runtime_faulted"; break; }
        if (!results.empty()) {
            if (nowMs() - start >= timeMs) { stop = "time"; break; }
            if (used >= bytes)             { stop = "bytes"; break; }
        }
        json r;
        if (!item.is_object()) {
            r = json{{"error", "item is not an object"}};
        } else {
            try {
                r = walk(item);
            } catch (const std::bad_alloc&) {
                throw;
            } catch (const std::exception& e) {
                r = json{{"error", e.what()}};
            }
        }
        used += static_cast<std::int64_t>(ApproxSize(r));
        results.push_back(std::move(r));
    }

    json out{
        {"requested", items.size()},
        {"count",     results.size()},
    };
    if (stop != nullptr) out["stop"] = stop;
    out["results"] = std::move(results);
    return out;
}

}  // namespace Discrete::WalkBatch
