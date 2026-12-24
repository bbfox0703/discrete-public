// ValueScanSession.h — session container for the CE-style First Scan /
// Next Scan workflow. The session holds the candidate list between RPCs so
// the client can `refineValueScan(sessionId, scanType)` instead of
// re-running the full memory scan on every step.
//
// Lifecycle:
//   beginValueScan   → SessionManager::Begin returns a new sessionId.
//   refineValueScan  → SessionManager::RefineWith runs the caller's
//                      comparator against the cached candidates,
//                      pruning in place.
//   endValueScan     → SessionManager::End drops the session immediately.
//
// A session dies with the connection that created it (DropForOwner); the
// kExpirySeconds idle window only catches a client that stays connected and
// never ends its session. Manager holds a global mutex; session ownership is
// via unique_ptr to keep the move semantics cheap when refining (the caller's
// lambda runs inside the lock holding a reference to the candidates vector; a
// refine reads a bounded candidate list, so a coarse lock is enough).
#pragma once

#include "Memory.h"
#include "OwnMemory.h"

#include <chrono>
#include <cstdint>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_map>
#include <utility>
#include <vector>

namespace Discrete::ValueScan {

// One scan candidate as remembered between RPCs. We cache the metadata
// resolved by whatIsAt on the FIRST scan so refine rounds don't have to
// re-resolve (which is expensive — backward scan + name probe per address).
// The `prevValue` slot is updated to the LATEST read value on every
// successful refine, so changed/unchanged/etc. always compare against
// "what we saw last time we looked at this slot". A list of these belongs in
// OwnMemory: on the heap, a later scan for the value finds `prevValue`.
struct Candidate {
    std::uintptr_t addr        = 0;     // memory address of the value
    std::uintptr_t instAddr    = 0;     // managed instance base (whatIsAt)
    std::int64_t   fieldOffset = 0;     // bytes from instance base
    std::uint8_t   prevValue[8]= {};    // last-observed bytes; size = ValueDataTypeSize(dt)
    std::string    asmName;             // assembly name (no .dll suffix)
    std::string    ns;                  // namespace
    std::string    className;
    std::string    field;
    std::string    fieldType;           // CLR-style typename
    std::string    fieldKind;           // "leaf"|"interior"|"near"|"value-struct"|...
    std::string    nearestFieldName;    // populated when fieldKind=="near"
    std::int64_t   nearestFieldDelta = 0;
};

struct Session {
    std::uint64_t                          id            = 0;
    std::uint64_t                          ownerClientId = 0;  // 0 = unowned/test
    Memory::ValueDataType                  dt            = Memory::ValueDataType::Int32;
    OwnMemory::Vector<Candidate>           candidates;
    std::chrono::steady_clock::time_point  lastUse;
};

class SessionManager {
public:
    static SessionManager& Instance();

    // Allocate a new session, take ownership of the candidate vector,
    // return its sessionId. Triggers a lazy expiry pass on existing
    // sessions so abandoned sessions don't accumulate.
    std::uint64_t Begin(Memory::ValueDataType dt,
                        OwnMemory::Vector<Candidate> candidates,
                        std::uint64_t ownerClientId = 0);

    // Run `fn(dataType, candidates&)` under the manager's lock. Returns false if
    // the session doesn't exist, expired, or belongs to a different client. `fn`
    // may mutate the candidates vector.
    template <typename Fn>
    bool RefineWith(std::uint64_t sessionId, Fn&& fn, std::uint64_t callerClientId = 0) {
        std::lock_guard<std::mutex> lk(mu_);
        ExpireOldSessionsLocked(std::chrono::steady_clock::now());
        auto it = sessions_.find(sessionId);
        if (it == sessions_.end()) return false;
        if (it->second->ownerClientId != 0 && callerClientId != 0 &&
            it->second->ownerClientId != callerClientId) {
            return false;
        }
        it->second->lastUse = std::chrono::steady_clock::now();
        fn(it->second->dt, it->second->candidates);
        return true;
    }

    // Read-only access — same lock as RefineWith but caller promises not
    // to mutate (used by Begin's optional "echo back the row set" path).
    template <typename Fn>
    bool ViewWith(std::uint64_t sessionId, Fn&& fn, std::uint64_t callerClientId = 0) {
        std::lock_guard<std::mutex> lk(mu_);
        ExpireOldSessionsLocked(std::chrono::steady_clock::now());
        auto it = sessions_.find(sessionId);
        if (it == sessions_.end()) return false;
        if (it->second->ownerClientId != 0 && callerClientId != 0 &&
            it->second->ownerClientId != callerClientId) {
            return false;
        }
        it->second->lastUse = std::chrono::steady_clock::now();
        fn(it->second->dt, it->second->candidates);
        return true;
    }

    // Drop a specific session (enforces ownerClientId when both are non-zero).
    bool End(std::uint64_t sessionId, std::uint64_t callerClientId = 0);

    // Drop all sessions owned by a disconnecting client.
    std::size_t DropForOwner(std::uint64_t ownerClientId);

    // Idle window: long enough that playing between two Next Scans keeps the
    // candidates.
    static constexpr std::chrono::seconds kExpirySeconds{3600};

    // Drop sessions whose lastUse is older than kExpirySeconds at `now`.
    void ExpireOldSessions(std::chrono::steady_clock::time_point now =
                               std::chrono::steady_clock::now());

    // Drop every session — called from pipe shutdown / DLL unload.
    void DropAll();

    // Diagnostic snapshot.
    struct Stats {
        std::size_t   sessionCount    = 0;
        std::size_t   totalCandidates = 0;
        std::uint64_t nextId          = 0;
    };
    Stats GetStats();

private:
    SessionManager() = default;
    SessionManager(const SessionManager&) = delete;
    SessionManager& operator=(const SessionManager&) = delete;

    void ExpireOldSessionsLocked(std::chrono::steady_clock::time_point now) {
        for (auto it = sessions_.begin(); it != sessions_.end(); ) {
            if (now - it->second->lastUse > kExpirySeconds) {
                it = sessions_.erase(it);
            } else {
                ++it;
            }
        }
    }

    std::mutex                                                       mu_;
    std::unordered_map<std::uint64_t, std::unique_ptr<Session>>      sessions_;
    std::uint64_t                                                    nextId_ = 1;
};

}  // namespace Discrete::ValueScan
