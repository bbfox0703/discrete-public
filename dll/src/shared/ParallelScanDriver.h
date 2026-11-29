// ParallelScanDriver.h — exception-safe worker-pool drivers for the heap scans.
// A header so the offline self-tests can inject thread-spawn failures and
// worker exceptions.
//
// Contract:
//   * Every started thread is joined before the driver returns or throws.
//   * A thread that cannot be started is not an error: the work left over is
//     drained on the calling thread.
//   * A worker body that throws leaves its share of the work undone, so the
//     driver throws ScanWorkerFailed once all workers are done. The caller must
//     let it propagate: a result built from the other workers would be a
//     truncated scan that looks complete.
//   * Pool threads poll the cancel token of the thread that started the pool.
#pragma once

#include "ScanCancel.h"

#include <atomic>
#include <exception>
#include <thread>
#include <utility>
#include <vector>

namespace Discrete::Memory::Detail {

// Carries no allocated text: the usual cause is an exhausted address space.
class ScanWorkerFailed : public std::exception {
public:
    const char* what() const noexcept override {
        return "scan aborted: a scan worker failed (usually out of memory in the game "
               "process); no partial result was kept";
    }
};

template <typename IndexedWorkerFn, typename SpawnFn>
void RunIndexedWorkerPool(unsigned int nthreads, IndexedWorkerFn&& worker, SpawnFn&& spawnThread) {
    std::atomic<bool> failed{false};
    ScanCancel::ClientToken& token = ScanCancel::CurrentToken();
    // noexcept: an exception leaving a thread entry point ends the process.
    auto safeWorker = [&worker, &failed, &token](unsigned int tid) noexcept {
        ScanCancel::TokenBinding binding(token);
        try {
            worker(tid);
        } catch (...) {
            failed.store(true, std::memory_order_relaxed);
        }
    };

    if (nthreads <= 1) {
        safeWorker(0u);
    } else {
        std::vector<std::thread> pool;
        bool spawnFailed = false;
        try {
            pool.reserve(nthreads);
            for (unsigned int t = 0; t < nthreads; ++t) {
                pool.push_back(spawnThread([safeWorker, t]() noexcept { safeWorker(t); }));
            }
        } catch (...) {
            spawnFailed = true;
        }
        for (auto& th : pool) {
            if (th.joinable()) th.join();
        }
        // Slot 0 is idle once joined. Workers append to their slot rather than
        // overwrite it, so it can take the rest of the work.
        if (spawnFailed) safeWorker(0u);
    }

    if (failed.load(std::memory_order_relaxed)) throw ScanWorkerFailed();
}

template <typename IndexedWorkerFn>
void RunIndexedWorkerPool(unsigned int nthreads, IndexedWorkerFn&& worker) {
    RunIndexedWorkerPool(
        nthreads,
        std::forward<IndexedWorkerFn>(worker),
        [](auto&& fn) { return std::thread(std::forward<decltype(fn)>(fn)); });
}

// For workers that keep no per-thread state.
template <typename WorkerFn, typename SpawnFn>
void RunWorkerPool(unsigned int nthreads, WorkerFn&& worker, SpawnFn&& spawnThread) {
    RunIndexedWorkerPool(
        nthreads,
        [&worker](unsigned int) { worker(); },
        std::forward<SpawnFn>(spawnThread));
}

}  // namespace Discrete::Memory::Detail
