// ValueScanSession.cpp — implementation of the value-scan session container.

#include "ValueScanSession.h"

namespace Discrete::ValueScan {

SessionManager& SessionManager::Instance() {
    // Heap-allocated, intentionally leaked singleton. Sessions hold tens of
    // thousands of candidates with string metadata each — easily 10+ MB of small
    // allocations — and running the destructor chain over those at process exit
    // can make the game APPEAR to hang during shutdown.
    //
    // The leak is harmless: Windows reclaims the entire process heap on
    // termination, and the DLL stays loaded until then (ModuleLifecycle pins it).
    static SessionManager* inst = new SessionManager();
    return *inst;
}

std::uint64_t SessionManager::Begin(Memory::ValueDataType dt,
                                     OwnMemory::Vector<Candidate> candidates,
                                     std::uint64_t ownerClientId) {
    auto now = std::chrono::steady_clock::now();
    std::lock_guard<std::mutex> lk(mu_);
    ExpireOldSessionsLocked(now);
    std::uint64_t id = nextId_++;
    auto sess = std::make_unique<Session>();
    sess->id            = id;
    sess->ownerClientId = ownerClientId;
    sess->dt            = dt;
    sess->candidates    = std::move(candidates);
    sess->lastUse       = now;
    sessions_.emplace(id, std::move(sess));
    return id;
}

bool SessionManager::End(std::uint64_t sessionId, std::uint64_t callerClientId) {
    std::lock_guard<std::mutex> lk(mu_);
    ExpireOldSessionsLocked(std::chrono::steady_clock::now());
    auto it = sessions_.find(sessionId);
    if (it == sessions_.end()) return false;
    if (it->second->ownerClientId != 0 && callerClientId != 0 &&
        it->second->ownerClientId != callerClientId) {
        return false;
    }
    sessions_.erase(it);
    return true;
}

std::size_t SessionManager::DropForOwner(std::uint64_t ownerClientId) {
    if (ownerClientId == 0) return 0;
    std::lock_guard<std::mutex> lk(mu_);
    std::size_t dropped = 0;
    for (auto it = sessions_.begin(); it != sessions_.end(); ) {
        if (it->second->ownerClientId == ownerClientId) {
            it = sessions_.erase(it);
            ++dropped;
        } else {
            ++it;
        }
    }
    return dropped;
}

void SessionManager::ExpireOldSessions(std::chrono::steady_clock::time_point now) {
    std::lock_guard<std::mutex> lk(mu_);
    ExpireOldSessionsLocked(now);
}

void SessionManager::DropAll() {
    std::lock_guard<std::mutex> lk(mu_);
    sessions_.clear();
}

SessionManager::Stats SessionManager::GetStats() {
    Stats s;
    std::lock_guard<std::mutex> lk(mu_);
    s.sessionCount = sessions_.size();
    s.nextId       = nextId_;
    for (const auto& kv : sessions_) {
        s.totalCandidates += kv.second->candidates.size();
    }
    return s;
}

}  // namespace Discrete::ValueScan
