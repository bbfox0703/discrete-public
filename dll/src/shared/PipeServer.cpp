// PipeServer.cpp — overlapped named-pipe server with line-delimited JSON dispatch.

#include "PipeServer.h"

#include "Logger.h"
#include "MagicStrings.h"
#include "MainThreadDispatcher.h"
#include "PipeLineBuffer.h"
#include "PipeSecurity.h"
#include "RuntimeGate.h"
#include "ScanCancel.h"

#include <windows.h>
#include <process.h>   // _beginthreadex

#include <algorithm>
#include <atomic>
#include <cwchar>
#include <mutex>
#include <optional>
#include <string>
#include <thread>
#include <unordered_set>
#include <utility>
#include <vector>

using nlohmann::json;

namespace Discrete::PipeServer {

namespace {

std::mutex g_mutex;
std::unordered_map<std::string, Handler> g_handlers;
// Command names passed to MarkHeavyCommands.
std::unordered_set<std::string> g_heavyCommands;
// Per-client disconnect hooks keyed by name. Read-mostly: written at init,
// snapshotted under g_mutex on every disconnect.
std::vector<std::pair<std::string, DisconnectHook>> g_disconnectHooks;

// Serializes Start and Stop.
std::mutex g_lifecycleMutex;
std::atomic<bool> g_running{false};
// Manual-reset event, signalled while the server is stopped. Created once and
// never closed: client workers wait on it without synchronization and can
// outlive the drain in Stop().
HANDLE g_stopEvent = nullptr;
// The clients served at a time, whichever name they came in by.
//
// The limit is on all names together, and an instance is offered only while a slot is
// free: a client that cannot be served is refused at its open, as a full pipe refuses
// it. Connected and left unanswered, a client without a read timeout would hang.
constexpr int kMaxClients = 4;

// Counts the slots and shows the count to waiting acceptors: exactly one of the two
// manual-reset events is signalled. They have the lifetime of g_stopEvent.
class ClientSlots {
public:
    // Creates the events on the first call.
    bool Init() noexcept {
        if (freeEvent_ == nullptr) freeEvent_ = ::CreateEventW(nullptr, TRUE, TRUE, nullptr);
        if (fullEvent_ == nullptr) fullEvent_ = ::CreateEventW(nullptr, TRUE, FALSE, nullptr);
        return freeEvent_ != nullptr && fullEvent_ != nullptr;
    }
    HANDLE FreeEvent() const noexcept { return freeEvent_; }
    HANDLE FullEvent() const noexcept { return fullEvent_; }

    bool TryAcquire() noexcept {
        ::AcquireSRWLockExclusive(&lock_);
        const bool got = used_ < kMaxClients;
        if (got && ++used_ == kMaxClients) {
            ::ResetEvent(freeEvent_);
            ::SetEvent(fullEvent_);
        }
        ::ReleaseSRWLockExclusive(&lock_);
        return got;
    }
    void Release() noexcept {
        ::AcquireSRWLockExclusive(&lock_);
        --used_;
        ::ResetEvent(fullEvent_);
        ::SetEvent(freeEvent_);
        ::ReleaseSRWLockExclusive(&lock_);
    }

private:
    SRWLOCK lock_ = SRWLOCK_INIT;
    int     used_ = 0;
    HANDLE  freeEvent_ = nullptr;
    HANDLE  fullEvent_ = nullptr;
};

ClientSlots g_slots;
// In-flight per-client workers. Incremented on the acceptor thread before the
// worker is detached and decremented as the worker's last act, so once the
// acceptors are gone the count covers every live worker.
std::atomic<int> g_activeClients{0};

// One pipe name and the thread that offers instances of it. The names do not wait
// for each other: whatever happens to one, the other is served.
struct Endpoint {
    explicit Endpoint(const char* tag) noexcept : label(tag) {}

    const char* const label;
    // Null while the name is not to be served.
    std::atomic<const wchar_t*> name{nullptr};
    // A raw handle, not a std::thread: process exit runs this module's static
    // destructors with the server still up, and destroying a joinable std::thread
    // ends the process with a fast-fail. Kept after a Stop() that timed out, so
    // the next Start() can tell whether that thread is gone.
    HANDLE thread = nullptr;
    // Manual-reset event, signalled once the running acceptor knows whether it got
    // the name. Same lifetime as g_stopEvent.
    HANDLE firstInstanceEvent = nullptr;
    // Instances of this process, from CreateNamedPipeW to after CloseHandle.
    std::atomic<int> openInstances{0};
};

Endpoint g_own{"own"};          // MagicStrings::PipeNamePrefix + pid
Endpoint g_legacy{"legacy"};    // MagicStrings::LegacyPipeName
// g_own.name points here unless a test set another name.
wchar_t g_ownNameBuffer[64] = {};

// Per-worker connection id (0 off-worker).
thread_local std::uint64_t t_currentClientId = 0;
// True once this client worker has dispatched any heavy command.
thread_local bool t_clientRanHeavyRpc = false;

#if defined(DISCRETE_PIPE_SERVER_TESTING)
std::atomic<bool> g_testNames{false};
std::atomic<void (*)()> g_testBeforeDispatch{nullptr};
#endif

constexpr DWORD kPipeBufferSize = 64 * 1024;

// Upper bound on each wait in Stop(), so it can never block its caller for good
// behind a thread that is stalled in an OS call.
constexpr DWORD kWorkerExitTimeoutMs = 2000;

// Callable from catch blocks and noexcept code: building the text may itself run
// out of memory, and a lost log line is better than a lost game.
void LogPipe(const char* text, const char* detail = "") noexcept {
    try {
        Log::Write(MagicStrings::LogCategoryPipe, std::string(text) + detail);
    } catch (...) {
    }
}
void LogPipe(const std::string& text) noexcept { LogPipe(text.c_str()); }

// One named-pipe instance, disconnected and closed on destruction.
class PipeInstance {
public:
    PipeInstance(HANDLE h, Endpoint& endpoint) noexcept : handle_(h), endpoint_(&endpoint) {
        if (Valid()) endpoint_->openInstances.fetch_add(1, std::memory_order_acq_rel);
    }
    PipeInstance(PipeInstance&& other) noexcept
        : handle_(std::exchange(other.handle_, INVALID_HANDLE_VALUE)), endpoint_(other.endpoint_) {}
    PipeInstance& operator=(PipeInstance&&) = delete;
    ~PipeInstance() noexcept { Close(); }

    bool   Valid() const noexcept { return handle_ != INVALID_HANDLE_VALUE; }
    HANDLE Get() const noexcept { return handle_; }

    void Close() noexcept {
        if (!Valid()) return;
        ::DisconnectNamedPipe(handle_);
        ::CloseHandle(handle_);
        handle_ = INVALID_HANDLE_VALUE;
        endpoint_->openInstances.fetch_sub(1, std::memory_order_acq_rel);
    }

private:
    HANDLE    handle_;
    Endpoint* endpoint_;
};

// One slot of g_slots, given back on destruction.
class ClientSlot {
public:
    ClientSlot() noexcept = default;
    ClientSlot(ClientSlot&& other) noexcept : held_(std::exchange(other.held_, false)) {}
    ClientSlot& operator=(ClientSlot&&) = delete;
    ~ClientSlot() noexcept { Release(); }

    bool TryAcquire() noexcept {
        held_ = g_slots.TryAcquire();
        return held_;
    }
    void Release() noexcept {
        if (std::exchange(held_, false)) g_slots.Release();
    }

private:
    bool held_ = false;
};

// Sleeps, but wakes at once when the server is stopped.
void WaitOrStop(DWORD ms) noexcept {
    ::WaitForSingleObject(g_stopEvent, ms);
}

// Write `data` then a newline without copying large response buffers.
// Mutates the moved `data` in-place to append '\n' and writes in bounded chunks
// so peak memory stays 1x (critical on 32-bit targets) and buffers > 2 GiB
// never truncate DWORD counts. Returns false on failure / disconnect.
bool WriteLine(HANDLE pipe, std::string data) {
    data.push_back('\n');
    OVERLAPPED ov{};
    ov.hEvent = ::CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!ov.hEvent) return false;

    bool ok = true;
    std::size_t offset = 0;
    constexpr std::size_t kMaxChunkBytes = 16u * 1024u * 1024u;
    while (offset < data.size()) {
        ::ResetEvent(ov.hEvent);
        const std::size_t remaining = data.size() - offset;
        const DWORD toWrite = static_cast<DWORD>(
            remaining < kMaxChunkBytes ? remaining : kMaxChunkBytes);
        DWORD written = 0;
        BOOL result = ::WriteFile(pipe, data.data() + offset, toWrite, &written, &ov);
        if (!result && ::GetLastError() != ERROR_IO_PENDING) {
            ok = false;
            break;
        }
        HANDLE waits[2] = { ov.hEvent, g_stopEvent };
        DWORD which = ::WaitForMultipleObjects(2, waits, FALSE, INFINITE);
        if (which == WAIT_OBJECT_0) {
            if (!::GetOverlappedResult(pipe, &ov, &written, FALSE) || written == 0) {
                ok = false;
                break;
            }
            offset += written;
        } else {
            ::CancelIoEx(pipe, &ov);
            // Wait (bWait=TRUE) for the cancellation to actually complete before
            // ov leaves scope — CancelIoEx is async, and the kernel may still
            // write the completion status into the stack-resident OVERLAPPED
            // after CancelIoEx returns. Ignore the result; we're tearing down.
            ::GetOverlappedResult(pipe, &ov, &written, TRUE);
            ok = false;
            break;
        }
    }
    ::CloseHandle(ov.hEvent);
    return ok;
}

enum class ReadLineResult {
    Ok,
    Closed,
    TooLarge,   // the line was skipped; the stream is at the next one
    Flooded,
};

// Read until '\n' or disconnect, preserving bytes after '\n' in `rxBuf` for
// subsequent pipelined requests.
ReadLineResult ReadLine(HANDLE pipe, Discrete::PipeFraming::LineBuffer& rxBuf, std::string& out) {
    using Discrete::PipeFraming::LineBuffer;

    // Fast path: a pipelined request is already buffered from the previous ReadFile.
    {
        auto st = rxBuf.TryPopLine(out);
        if (st == LineBuffer::ExtractStatus::LineReady) return ReadLineResult::Ok;
        if (st == LineBuffer::ExtractStatus::TooLarge)  return ReadLineResult::TooLarge;
        if (st == LineBuffer::ExtractStatus::Flooded)   return ReadLineResult::Flooded;
    }

    char buf[1024];
    OVERLAPPED ov{};
    ov.hEvent = ::CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!ov.hEvent) return ReadLineResult::Closed;

    ReadLineResult result = ReadLineResult::Closed;
    for (;;) {
        ::ResetEvent(ov.hEvent);
        DWORD read = 0;
        BOOL r = ::ReadFile(pipe, buf, sizeof(buf), &read, &ov);
        if (!r && ::GetLastError() != ERROR_IO_PENDING) {
            break;
        }
        HANDLE waits[2] = { ov.hEvent, g_stopEvent };
        DWORD which = ::WaitForMultipleObjects(2, waits, FALSE, INFINITE);
        if (which != WAIT_OBJECT_0) {
            ::CancelIoEx(pipe, &ov);
            // Drain the cancellation (bWait=TRUE) before ov + buf leave scope:
            // CancelIoEx is async, so the kernel may still write into the
            // stack-resident OVERLAPPED / read buffer after it returns.
            ::GetOverlappedResult(pipe, &ov, &read, TRUE);
            break;
        }
        if (!::GetOverlappedResult(pipe, &ov, &read, FALSE) || read == 0) {
            break;
        }
        rxBuf.Append(buf, read);
        auto st = rxBuf.TryPopLine(out);
        if (st == LineBuffer::ExtractStatus::LineReady) {
            result = ReadLineResult::Ok;
            break;
        }
        if (st == LineBuffer::ExtractStatus::TooLarge) {
            result = ReadLineResult::TooLarge;
            break;
        }
        if (st == LineBuffer::ExtractStatus::Flooded) {
            result = ReadLineResult::Flooded;
            break;
        }
    }
    ::CloseHandle(ov.hEvent);
    return result;
}

json BuildError(json id, int code, const std::string& message) {
    return json{
        {"id", std::move(id)},
        {"error", {{"code", code}, {"message", message}}},
    };
}

json Dispatch(const json& request) {
    json id = request.contains("id") ? request["id"] : json(nullptr);

    try {
        if (!request.contains("cmd") || !request["cmd"].is_string()) {
            return BuildError(id, -32600, "missing cmd");
        }
        const std::string cmd = request["cmd"].get<std::string>();

        Handler handler;
        bool isHeavy = false;
        {
            std::lock_guard lock(g_mutex);
            auto it = g_handlers.find(cmd);
            if (it != g_handlers.end()) handler = it->second;
            isHeavy = g_heavyCommands.contains(cmd);
        }
        if (!handler) return BuildError(id, -32601, "unknown cmd: " + cmd);
        if (isHeavy) t_clientRanHeavyRpc = true;

        // An omitted, null or non-object "args" is an empty object: handlers
        // call args.value(...), which throws on anything else.
        const json noArgs = json::object();
        const json& args = (request.contains("args") && request["args"].is_object())
            ? request["args"]
            : noArgs;
        json result = handler(args);
        return json{{"id", std::move(id)}, {"result", std::move(result)}};
    } catch (const std::exception& ex) {
        return BuildError(id, -32000, ex.what());
    } catch (...) {
        // Not only std::exception gets here: an IL2CPP export can throw the
        // runtime's own exception type.
        return BuildError(id, -32000, "non-standard C++ exception");
    }
}

// Watches one connection for its client going away while a scan runs.
//
// A scan handler runs synchronously on the worker thread, which therefore cannot
// notice a broken pipe until the handler returns, possibly minutes later. The
// pipe is probed only while this connection's own scan runs, so PeekNamedPipe
// never races the worker's overlapped ReadFile.
//
// RAII, because the thread reads the worker's stack: whatever leaves ServeClient
// has to stop and join it first.
class DisconnectMonitor {
public:
    DisconnectMonitor(HANDLE pipe, ScanCancel::ClientToken& token) noexcept
        : pipe_(pipe), token_(token), done_(::CreateEventW(nullptr, TRUE, FALSE, nullptr)) {
        if (done_ == nullptr) {
            LogPipe("no disconnect monitor for this client: CreateEventW failed");
            return;
        }
        try {
            thread_ = std::thread([this]() noexcept { Run(); });
        } catch (...) {
            // The client is served; a scan it abandons runs to its end.
            LogPipe("no disconnect monitor for this client: thread creation failed");
        }
    }
    ~DisconnectMonitor() noexcept {
        if (thread_.joinable()) {
            ::SetEvent(done_);
            thread_.join();
        }
        if (done_ != nullptr) ::CloseHandle(done_);
    }
    DisconnectMonitor(const DisconnectMonitor&)            = delete;
    DisconnectMonitor& operator=(const DisconnectMonitor&) = delete;

private:
    void Run() noexcept {
        while (::WaitForSingleObject(done_, kPollMs) == WAIT_TIMEOUT) {
            if (token_.ActiveCount() == 0) continue;
            DWORD avail = 0;
            if (::PeekNamedPipe(pipe_, nullptr, 0, nullptr, &avail, nullptr)) continue;
            const DWORD e = ::GetLastError();
            if (e == ERROR_BROKEN_PIPE || e == ERROR_PIPE_NOT_CONNECTED ||
                e == ERROR_INVALID_HANDLE) {
                token_.RequestCancel();
                return;
            }
        }
    }

    static constexpr DWORD kPollMs = 150;

    HANDLE                   pipe_;
    ScanCancel::ClientToken& token_;
    HANDLE                   done_;
    std::thread              thread_;
};

void ServeClient(HANDLE pipe) {
    // Connections opened by one program share an owner, which is how cancelScan
    // reaches a scan that runs on another of its connections.
    ULONG ownerPid = 0;
    if (!::GetNamedPipeClientProcessId(pipe, &ownerPid)) ownerPid = 0;
    LogPipe("client connected, pid ", std::to_string(ownerPid).c_str());

    ScanCancel::ClientToken     token(ownerPid);
    ScanCancel::ClientSlotGuard slot(token);
    DisconnectMonitor           monitor(pipe, token);

    Discrete::PipeFraming::LineBuffer rxBuf;
    while (g_running.load()) {
        std::string line;
        const ReadLineResult rl = ReadLine(pipe, rxBuf, line);
        if (rl == ReadLineResult::TooLarge) {
            LogPipe("request exceeded the line cap: skipped, answered -32600");
            if (!WriteLine(pipe, BuildError(nullptr, -32600, "request too large").dump())) break;
            continue;
        }
        if (rl == ReadLineResult::Flooded) {
            LogPipe("endless request line: client dropped");
            break;
        }
        if (rl != ReadLineResult::Ok) break;
        if (line.empty()) continue;

#if defined(DISCRETE_PIPE_SERVER_TESTING)
        if (auto hook = g_testBeforeDispatch.load()) hook();
#endif

        json request;
        try {
            request = json::parse(line);
        } catch (const std::exception& ex) {
            LogPipe("parse error: ", ex.what());
            if (!WriteLine(pipe, BuildError(nullptr, -32700, "invalid json").dump())) break;
            continue;
        }

        json response = Dispatch(request);
        // error_handler_t::replace: invalid UTF-8 in a field becomes U+FFFD
        // instead of an exception.
        std::string serialized;
        try {
            serialized = response.dump(-1, ' ', false, json::error_handler_t::replace);
        } catch (const std::exception& ex) {
            LogPipe("response dump failed: ", ex.what());
            const json reqId = request.contains("id") ? request["id"] : json(nullptr);
            serialized = BuildError(reqId, -32603,
                                    std::string("response serialization failed: ") + ex.what()).dump();
        }
        if (!WriteLine(pipe, std::move(serialized))) break;
    }
    LogPipe("client disconnected, pid ", std::to_string(ownerPid).c_str());
}

void RunDisconnectHooks() {
    // Snapshot under the mutex so registration cannot race with the iteration.
    std::vector<std::pair<std::string, DisconnectHook>> hooks;
    {
        std::lock_guard lock(g_mutex);
        hooks = g_disconnectHooks;
    }
    for (const auto& entry : hooks) {
        if (!entry.second) continue;
        try {
            entry.second();
        } catch (const std::exception& ex) {
            LogPipe("disconnect hook threw: ", ex.what());
        } catch (...) {
            LogPipe("disconnect hook threw a non-std exception");
        }
    }
}

// Body of a client worker thread. noexcept: an exception leaving a thread entry
// point ends the game, so one that the request loop did not handle costs this
// client its connection and nothing else.
void ClientWorker(PipeInstance pipe, ClientSlot slot, std::uint64_t clientId) noexcept {
    t_currentClientId   = clientId;
    t_clientRanHeavyRpc = false;
    try {
        ServeClient(pipe.Get());
    } catch (const std::exception& ex) {
        LogPipe("client worker aborted: ", ex.what());
    } catch (...) {
        LogPipe("client worker aborted: non-std exception");
    }
    // Before the hooks, which may take their time: the slot is free for the
    // next client meanwhile.
    pipe.Close();
    slot.Release();

    // Hooks do real runtime work (a GC drain). Never while the server is being
    // stopped, with the game still mutating the heap during teardown.
    if (g_running.load()) {
        try {
            RunDisconnectHooks();
        } catch (...) {
            LogPipe("disconnect hooks aborted");
        }
    }
    t_currentClientId   = 0;
    t_clientRanHeavyRpc = false;
    g_activeClients.fetch_sub(1, std::memory_order_acq_rel);
}

// Several clients are connected at once as a matter of course: the UI holds its
// connections for hours while CE bridge scripts connect for single requests. So
// each accepted client gets its own worker thread and the acceptor goes straight
// back to offering the next instance. Handlers are read-mostly; the worst race
// between two of them is a duplicate cache fill.
constexpr DWORD kMaxPipeInstances = kMaxClients;   // per name

constexpr DWORD kRetryMinMs = 250;
constexpr DWORD kRetryMaxMs = 2000;

// Logs a failing operation at most once per interval.
class ThrottledFailureLog {
public:
    void Report(const std::string& text) {
        const std::uint64_t nowMs = ::GetTickCount64();
        if (lastMs_ != 0 && nowMs - lastMs_ < kIntervalMs) {
            ++suppressed_;
            return;
        }
        std::string msg = text;
        if (suppressed_ > 0) msg += " (suppressed " + std::to_string(suppressed_) + " repeats)";
        LogPipe(msg);
        lastMs_     = nowMs;
        suppressed_ = 0;
    }
    void Reset() noexcept {
        lastMs_     = 0;
        suppressed_ = 0;
    }

private:
    static constexpr std::uint64_t kIntervalMs = 10000;
    std::uint64_t lastMs_     = 0;
    std::size_t   suppressed_ = 0;
};

enum class Offer {
    Client,      // a client is connected
    Withdrawn,   // none came before the server was stopped or the slots ran out
    Gone,        // one came and left again
    Failed,
};

// Offers `pipe` to clients until one connects, the slots run out or the server is
// stopped.
Offer OfferInstance(HANDLE pipe) {
    OVERLAPPED ov{};
    ov.hEvent = ::CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (ov.hEvent == nullptr) {
        LogPipe("CreateEventW failed in the acceptor");
        WaitOrStop(100);
        return Offer::Failed;
    }

    Offer result = Offer::Failed;
    if (::ConnectNamedPipe(pipe, &ov)) {
        result = Offer::Client;
    } else {
        const DWORD err = ::GetLastError();
        if (err == ERROR_PIPE_CONNECTED) {
            result = Offer::Client;
        } else if (err == ERROR_NO_DATA) {
            result = Offer::Gone;
        } else if (err == ERROR_IO_PENDING) {
            HANDLE waits[3] = { ov.hEvent, g_stopEvent, g_slots.FullEvent() };
            const DWORD which = ::WaitForMultipleObjects(3, waits, FALSE, INFINITE);
            // CancelIoEx is asynchronous: wait until the kernel is done with the
            // stack-resident OVERLAPPED. A client may have won against the cancel.
            if (which != WAIT_OBJECT_0) ::CancelIoEx(pipe, &ov);
            DWORD bytes = 0;
            if (::GetOverlappedResult(pipe, &ov, &bytes, TRUE)) {
                result = Offer::Client;
            } else if (which != WAIT_OBJECT_0) {
                result = Offer::Withdrawn;
            }
        }
    }
    ::CloseHandle(ov.hEvent);
    return result;
}

void SpawnClientWorker(PipeInstance pipe, ClientSlot slot) {
    static std::atomic<std::uint64_t> s_nextClientId{1};
    const std::uint64_t clientId = s_nextClientId.fetch_add(1, std::memory_order_relaxed);
    g_activeClients.fetch_add(1, std::memory_order_acq_rel);
    try {
        std::thread([p = std::move(pipe), s = std::move(slot), clientId]() mutable noexcept {
            ClientWorker(std::move(p), std::move(s), clientId);
        }).detach();
    } catch (...) {
        g_activeClients.fetch_sub(1, std::memory_order_acq_rel);
        LogPipe("failed to spawn a client worker thread");
    }
}

void AcceptLoop(Endpoint& endpoint) {
    Discrete::PipeSecurity::ScopedPipeSecurityAttributes pipeSec;
    if (!pipeSec.IsValid()) {
        LogPipe("WARN: failed to construct user+SYSTEM pipe security descriptor; using default DACL");
    }

    ThrottledFailureLog failures;
    bool refusalLogged = false;
    DWORD retryMs = kRetryMinMs;
    // The instance for the next client. While no slot is free it is kept parked:
    // disconnected, so that nobody can open it, and the name stays this process's.
    std::optional<PipeInstance> next;

    while (g_running.load()) {
        HANDLE freeOrStop[2] = { g_stopEvent, g_slots.FreeEvent() };
        const bool full = ::WaitForSingleObject(g_slots.FreeEvent(), 0) != WAIT_OBJECT_0;
        if (full) {
            if (next) ::DisconnectNamedPipe(next->Get());
            // Without any instance one has to be made all the same, for the name.
            if (next || endpoint.openInstances.load(std::memory_order_acquire) > 0) {
                ::WaitForMultipleObjects(2, freeOrStop, FALSE, INFINITE);
                continue;
            }
        }
        if (next) {
            const Offer offer = OfferInstance(next->Get());
            ClientSlot slot;
            if (offer == Offer::Client && g_running.load() && slot.TryAcquire()) {
                PipeInstance pipe = std::move(*next);
                next.reset();
                SpawnClientWorker(std::move(pipe), std::move(slot));
            } else if (offer == Offer::Failed) {
                next.reset();
            } else {
                // Also a client that took the other name's last slot's place: it is
                // refused here, and not connected and left waiting.
                ::DisconnectNamedPipe(next->Get());
            }
            continue;
        }

        // FILE_FLAG_FIRST_PIPE_INSTANCE while this process owns no instance: the
        // name is then either free or someone else's, and it must not be shared
        // with another process. The legacy name belongs to whichever game came
        // first, and nothing restarts this server, so a refusal is retried for as
        // long as the server is meant to run.
        const bool firstInstance = endpoint.openInstances.load(std::memory_order_acquire) == 0;
        const HANDLE created = ::CreateNamedPipeW(
            endpoint.name.load(),
            Discrete::PipeSecurity::MakePipeOpenMode(firstInstance),
            Discrete::PipeSecurity::MakePipeMode(),
            kMaxPipeInstances,
            kPipeBufferSize, kPipeBufferSize, 0, pipeSec.Get());
        const DWORD err = created != INVALID_HANDLE_VALUE ? ERROR_SUCCESS : ::GetLastError();
        if (err == ERROR_SUCCESS) next.emplace(created, endpoint);
        ::SetEvent(endpoint.firstInstanceEvent);
        if (!next) {
            std::string msg = std::string(endpoint.label) + " pipe: CreateNamedPipeW failed: " +
                              std::to_string(err);
            const bool refused = firstInstance && err == ERROR_ACCESS_DENIED;
            if (refused) {
                msg += " (the pipe name is owned by another process; retrying until it is free)";
            } else if (err == ERROR_PIPE_BUSY) {
                msg += " (all " + std::to_string(kMaxPipeInstances) + " slots in use)";
            }
            // Another game may hold the legacy name for hours: that is said once.
            if (!refused || !refusalLogged) failures.Report(msg);
            refusalLogged = refused;
            // A full pipe frees up whenever a client leaves, so it is not backed off.
            const bool busy = err == ERROR_PIPE_BUSY;
            WaitOrStop(busy ? kRetryMinMs : retryMs);
            retryMs = busy ? kRetryMinMs : (std::min)(retryMs * 2, kRetryMaxMs);
            continue;
        }
        if (refusalLogged) LogPipe(endpoint.label, " pipe: the name is ours now");
        failures.Reset();
        refusalLogged = false;
        retryMs = kRetryMinMs;
    }
}

unsigned __stdcall AcceptorThread(void* arg) noexcept {
    Endpoint& endpoint = *static_cast<Endpoint*>(arg);
    LogPipe(endpoint.label, " pipe: server started");
    while (g_running.load()) {
        try {
            AcceptLoop(endpoint);
        } catch (const std::exception& ex) {
            LogPipe("acceptor recovered from: ", ex.what());
            WaitOrStop(kRetryMaxMs);
        } catch (...) {
            LogPipe("acceptor recovered from a non-std exception");
            WaitOrStop(kRetryMaxMs);
        }
    }
    LogPipe(endpoint.label, " pipe: server stopped");
    return 0;
}

// The callers of these hold g_lifecycleMutex.

// Drops the handle of an acceptor that has ended. False while it still runs.
bool ReapAcceptor(Endpoint& endpoint, DWORD waitMs) noexcept {
    if (endpoint.thread == nullptr) return true;
    if (::WaitForSingleObject(endpoint.thread, waitMs) != WAIT_OBJECT_0) return false;
    ::CloseHandle(endpoint.thread);
    endpoint.thread = nullptr;
    return true;
}

bool SpawnAcceptor(Endpoint& endpoint) noexcept {
    endpoint.thread = reinterpret_cast<HANDLE>(
        ::_beginthreadex(nullptr, 0, &AcceptorThread, &endpoint, 0, nullptr));
    return endpoint.thread != nullptr;
}

// Creates `handle` when it does not exist yet.
bool EnsureEvent(HANDLE& handle) noexcept {
    if (handle == nullptr) handle = ::CreateEventW(nullptr, TRUE, FALSE, nullptr);
    return handle != nullptr;
}

void ChooseNames() noexcept {
#if defined(DISCRETE_PIPE_SERVER_TESTING)
    if (g_testNames.load()) return;
#endif
    ::_snwprintf_s(g_ownNameBuffer, _countof(g_ownNameBuffer), _TRUNCATE, L"%ls%lu",
                   MagicStrings::PipeNamePrefix, ::GetCurrentProcessId());
    g_own.name.store(g_ownNameBuffer);
    g_legacy.name.store(MagicStrings::LegacyPipeName);
}

}  // namespace

void RegisterHandler(std::string name, Handler handler) {
    Handler gated = RuntimeGate::Wrap(name, std::move(handler));
    std::lock_guard lock(g_mutex);
    g_handlers[std::move(name)] = std::move(gated);
}

void MarkHeavyCommands(std::initializer_list<const char*> names) {
    std::lock_guard lock(g_mutex);
    for (const char* name : names) {
        if (name != nullptr && *name != '\0') {
            g_heavyCommands.emplace(name);
        }
    }
}

void RegisterDisconnectHook(std::string key, DisconnectHook hook) {
    if (!hook) return;
    std::lock_guard lock(g_mutex);
    // Idempotent by key: replace in place, which also preserves the order.
    for (auto& entry : g_disconnectHooks) {
        if (entry.first == key) {
            entry.second = std::move(hook);
            return;
        }
    }
    g_disconnectHooks.emplace_back(std::move(key), std::move(hook));
}

void ClearDisconnectHooks() {
    std::lock_guard lock(g_mutex);
    g_disconnectHooks.clear();
}

int ActiveClientCount() {
    return g_activeClients.load(std::memory_order_relaxed);
}

std::vector<std::string> RegisteredCommands() {
    std::vector<std::string> names;
    {
        std::lock_guard lock(g_mutex);
        names.reserve(g_handlers.size());
        for (const auto& kv : g_handlers) {
            names.push_back(kv.first);
        }
    }
    std::sort(names.begin(), names.end());
    return names;
}

std::uint64_t CurrentClientId() noexcept {
    return t_currentClientId;
}

bool CurrentClientRanHeavyRpc() noexcept {
    return t_clientRanHeavyRpc;
}

bool Start() {
    std::lock_guard lifecycle(g_lifecycleMutex);
    if (g_running.load()) return false;
    // Two acceptors would serve the same name side by side.
    if (!ReapAcceptor(g_own, 0)) {
        LogPipe("PipeServer::Start: previous acceptor thread still alive - refusing restart");
        return false;
    }
    const bool legacyReaped = ReapAcceptor(g_legacy, 0);

    if (!EnsureEvent(g_stopEvent) || !EnsureEvent(g_own.firstInstanceEvent) ||
        !EnsureEvent(g_legacy.firstInstanceEvent)) {
        return false;
    }
    if (!g_slots.Init()) return false;
    ChooseNames();
    ::ResetEvent(g_stopEvent);
    ::ResetEvent(g_own.firstInstanceEvent);
    ::ResetEvent(g_legacy.firstInstanceEvent);
    g_running.store(true);

    if (!SpawnAcceptor(g_own)) {
        g_running.store(false);
        ::SetEvent(g_stopEvent);
        LogPipe("PipeServer::Start: failed to spawn acceptor thread");
        return false;
    }
    // Nothing that goes wrong with the legacy name fails the start. An acceptor of
    // the previous run that has not ended sees the new run and goes on.
    if (legacyReaped && g_legacy.name.load() != nullptr && !SpawnAcceptor(g_legacy)) {
        LogPipe("PipeServer::Start: failed to spawn the legacy acceptor thread");
    }
    return true;
}

void Stop() {
    std::lock_guard lifecycle(g_lifecycleMutex);
    if (!g_running.exchange(false)) {
        ReapAcceptor(g_own, 0);
        ReapAcceptor(g_legacy, 0);
        return;
    }
    ::SetEvent(g_stopEvent);
    // Wake workers that are busy in a scan, or blocked in
    // MainThreadDispatcher::SubmitAndWait, before draining.
    Discrete::ScanCancel::RequestCancelAll();
    Discrete::MainThreadDispatcher::AbortPending();

    const std::uint64_t deadline = ::GetTickCount64() + kWorkerExitTimeoutMs;
    for (Endpoint* endpoint : {&g_own, &g_legacy}) {
        const std::uint64_t now = ::GetTickCount64();
        if (!ReapAcceptor(*endpoint, now < deadline ? static_cast<DWORD>(deadline - now) : 0)) {
            LogPipe("PipeServer::Stop: acceptor did not exit within the timeout: ", endpoint->label);
        }
    }

    // Once more, for an item that a worker queued while the acceptor was exiting.
    Discrete::MainThreadDispatcher::AbortPending();
    if (!Discrete::MainThreadDispatcher::WaitUntilZeroWithDeadline(
            g_activeClients, kWorkerExitTimeoutMs, /*pollSleepMs=*/5)) {
        LogPipe("PipeServer::Stop: clients still active after the drain");
    }
    // Disconnect hooks stay registered: a StopPipe -> StartPipe cycle keeps what
    // Discrete_Init registered. Discrete_Shutdown clears them.
}

std::wstring PipeNameForProcess(std::uint32_t pid) {
    return MagicStrings::PipeNamePrefix + std::to_wstring(pid);
}

bool OwnsPipeName() noexcept {
    return g_running.load() && g_own.openInstances.load(std::memory_order_acquire) > 0;
}

bool OwnsLegacyPipeName() noexcept {
    return g_running.load() && g_legacy.openInstances.load(std::memory_order_acquire) > 0;
}

void WaitForFirstInstance(std::uint32_t timeoutMs) noexcept {
    HANDLE waits[2] = {nullptr, nullptr};
    {
        std::lock_guard lifecycle(g_lifecycleMutex);
        if (!g_running.load()) return;
        waits[0] = g_own.firstInstanceEvent;
        waits[1] = g_stopEvent;
    }
    // Both events are never closed, so waiting without the mutex is safe, and a
    // concurrent Stop() is not held up.
    ::WaitForMultipleObjects(2, waits, FALSE, timeoutMs);
}

bool IsRunning() noexcept {
    return g_running.load();
}

#if defined(DISCRETE_PIPE_SERVER_TESTING)
namespace Testing {

void SetPipeNames(const wchar_t* own, const wchar_t* legacy) noexcept {
    g_testNames.store(own != nullptr);
    g_own.name.store(own);
    g_legacy.name.store(legacy);
}
void SetBeforeDispatch(void (*hook)()) noexcept { g_testBeforeDispatch.store(hook); }

}  // namespace Testing
#endif

}  // namespace Discrete::PipeServer
