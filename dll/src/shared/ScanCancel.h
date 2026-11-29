// ScanCancel.h — cooperative cancellation for long value / heap / xref scans.
//
// A scan runs synchronously on the pipe worker thread that received the
// request and can take minutes, so cancelling it has to come from somewhere
// else: the client that asked for it disconnected, or the same program sent
// cancelScan on another of its connections.
//
// Cancellation is per connection. Each connection owns a ClientToken, the
// worker thread binds it (ClientSlotGuard), a scan handler holds a Scope on it,
// and the scan loops poll IsCancelRequested(), which reads the token bound to
// the polling thread. A scan worker pool therefore has to re-bind the
// requesting thread's token on every thread it starts (TokenBinding).
//
// Two routes set a token's cancel flag:
//   * ClientToken::RequestCancel — that connection (its disconnect monitor).
//   * RequestCancelForOwner      — every connection opened by one client process
//                                  (cancelScan: a client scans on one connection
//                                  and cancels on another).
//
// A token packs its scope count and cancel flag into one word, so "set the flag
// only while a scan runs" and "clear the flag when the last scope leaves" are
// each a single atomic step: a late cancel can never leak into the next scan.
#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <mutex>

namespace Discrete::ScanCancel {

class ClientToken {
public:
    explicit constexpr ClientToken(std::uint32_t ownerPid = 0u) noexcept
        : ownerPid_(ownerPid) {}
    ClientToken(const ClientToken&)            = delete;
    ClientToken& operator=(const ClientToken&) = delete;

    // Process id of the client at the other end of the pipe; 0 when unknown.
    std::uint32_t OwnerPid() const noexcept { return ownerPid_; }

    bool IsCancelRequested() const noexcept {
        return (state_.load(std::memory_order_relaxed) & 1ull) != 0ull;
    }

    std::uint64_t ActiveCount() const noexcept {
        return state_.load(std::memory_order_acquire) >> 1u;
    }

    // Returns true when a scan is running on this token (it is cancelled now).
    bool RequestCancel() noexcept {
        std::uint64_t cur = state_.load(std::memory_order_acquire);
        while ((cur >> 1u) > 0ull) {
            if ((cur & 1ull) != 0ull) return true;
            if (state_.compare_exchange_weak(
                    cur, cur | 1ull,
                    std::memory_order_acq_rel, std::memory_order_acquire)) {
                return true;
            }
        }
        return false;
    }

    void Enter() noexcept {
        std::uint64_t cur = state_.load(std::memory_order_acquire);
        for (;;) {
            const std::uint64_t count = cur >> 1u;
            // A nested scope keeps a flag that is already set.
            const std::uint64_t cancelBit = (count == 0ull) ? 0ull : (cur & 1ull);
            const std::uint64_t next      = ((count + 1ull) << 1u) | cancelBit;
            if (state_.compare_exchange_weak(
                    cur, next,
                    std::memory_order_acq_rel, std::memory_order_acquire)) {
                return;
            }
        }
    }

    void Leave() noexcept {
        std::uint64_t cur = state_.load(std::memory_order_acquire);
        for (;;) {
            const std::uint64_t count = cur >> 1u;
            const std::uint64_t next =
                (count <= 1ull) ? 0ull : (((count - 1ull) << 1u) | (cur & 1ull));
            if (state_.compare_exchange_weak(
                    cur, next,
                    std::memory_order_acq_rel, std::memory_order_acquire)) {
                return;
            }
        }
    }

private:
    friend struct ClientSlotGuard;
    friend std::size_t CancelMatching(bool anyOwner, std::uint32_t ownerPid) noexcept;

    const std::uint32_t        ownerPid_;
    std::atomic<std::uint64_t> state_{0u};        // (scope count << 1) | cancel flag
    ClientToken*               next_ = nullptr;   // registry link, under g_registryMutex
};

namespace detail {
// Stands in for work that runs on no client connection.
inline ClientToken g_unboundToken{};

inline thread_local ClientToken* t_token = nullptr;

// Intrusive list of the tokens of live connections. An intrusive list has no
// destructor to run at process exit, when every other thread has been killed.
inline std::mutex   g_registryMutex;
inline ClientToken* g_registryHead = nullptr;
}  // namespace detail

inline ClientToken& CurrentToken() noexcept {
    return detail::t_token != nullptr ? *detail::t_token : detail::g_unboundToken;
}

inline bool IsCancelRequested() noexcept {
    return CurrentToken().IsCancelRequested();
}

inline std::size_t CancelMatching(bool anyOwner, std::uint32_t ownerPid) noexcept {
    std::size_t cancelled = 0;
    std::lock_guard<std::mutex> lock(detail::g_registryMutex);
    for (ClientToken* t = detail::g_registryHead; t != nullptr; t = t->next_) {
        if (!anyOwner && t->ownerPid_ != ownerPid) continue;
        if (t->RequestCancel()) ++cancelled;
    }
    return cancelled;
}

// Cancels every scan requested by one client process, on whichever of its
// connections they run. Returns how many connections had one. An unknown owner
// (0) matches other unknown owners, so a host that cannot report client process
// ids still has a working cancelScan.
inline std::size_t RequestCancelForOwner(std::uint32_t ownerPid) noexcept {
    return CancelMatching(/*anyOwner=*/false, ownerPid);
}

// Cancels every running scan of every client (server shutdown).
inline std::size_t RequestCancelAll() noexcept {
    return CancelMatching(/*anyOwner=*/true, 0u) +
           (detail::g_unboundToken.RequestCancel() ? 1u : 0u);
}

// Makes `token` the calling thread's token, for a thread that works on behalf of
// the thread that serves the connection.
struct TokenBinding {
    explicit TokenBinding(ClientToken& token) noexcept : prev_(detail::t_token) {
        detail::t_token = &token;
    }
    ~TokenBinding() noexcept { detail::t_token = prev_; }
    TokenBinding(const TokenBinding&)            = delete;
    TokenBinding& operator=(const TokenBinding&) = delete;

private:
    ClientToken* prev_;
};

// Registers a connection's token and binds it to its worker thread for the
// lifetime of the connection.
struct ClientSlotGuard {
    explicit ClientSlotGuard(ClientToken& token) noexcept : token_(token), binding_(token) {
        std::lock_guard<std::mutex> lock(detail::g_registryMutex);
        token_.next_           = detail::g_registryHead;
        detail::g_registryHead = &token_;
    }
    ~ClientSlotGuard() noexcept {
        std::lock_guard<std::mutex> lock(detail::g_registryMutex);
        for (ClientToken** link = &detail::g_registryHead; *link != nullptr; link = &(*link)->next_) {
            if (*link == &token_) {
                *link = token_.next_;
                break;
            }
        }
    }
    ClientSlotGuard(const ClientSlotGuard&)            = delete;
    ClientSlotGuard& operator=(const ClientSlotGuard&) = delete;

private:
    ClientToken& token_;
    TokenBinding binding_;
};

// RAII for the duration of a scan handler: a scan is cancellable only while a
// Scope is alive on its token.
struct Scope {
    Scope() noexcept : token_(CurrentToken()) { token_.Enter(); }
    ~Scope() noexcept { token_.Leave(); }
    Scope(const Scope&)            = delete;
    Scope& operator=(const Scope&) = delete;

private:
    ClientToken& token_;
};

}  // namespace Discrete::ScanCancel
