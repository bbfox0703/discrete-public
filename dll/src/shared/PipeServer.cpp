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
#include <mutex>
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
// Acceptor thread. A raw handle, not a std::thread: process exit runs this
// module's static destructors with the server still up, and destroying a
// joinable std::thread ends the process with a fast-fail. Kept after a Stop()
// that timed out, so the next Start() can tell whether that thread is gone.
HANDLE g_acceptorThread = nullptr;
std::atomic<bool> g_running{false};
// Manual-reset event, signalled while the server is stopped. Created once and
// never closed: client workers wait on it without synchronization and can
// outlive the drain in Stop().
HANDLE g_stopEvent = nullptr;
// Manual-reset event, signalled once the running acceptor knows whether it got
// the pipe name. Same lifetime as g_stopEvent.
HANDLE g_firstInstanceEvent = nullptr;
// In-flight per-client workers. Incremented on the acceptor thread before the
// worker is detached and decremented as the worker's last act, so once the
// acceptor is gone the count covers every live worker.
std::atomic<int> g_activeClients{0};
// Pipe instances of this process, from CreateNamedPipeW to after CloseHandle.
std::atomic<int> g_openInstances{0};
// Per-worker connection id (0 off-worker).
thread_local std::uint64_t t_currentClientId = 0;
// True once this client worker has dispatched any heavy command.
thread_local bool t_clientRanHeavyRpc = false;

std::atomic<const wchar_t*> g_pipeName{MagicStrings::PipeName};
#if defined(DISCRETE_PIPE_SERVER_TESTING)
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
    PipeInstance() noexcept = default;
    explicit PipeInstance(HANDLE h) noexcept : handle_(h) {
        if (Valid()) g_openInstances.fetch_add(1, std::memory_order_acq_rel);
    }
    PipeInstance(PipeInstance&& other) noexcept
        : handle_(std::exchange(other.handle_, INVALID_HANDLE_VALUE)) {}
    PipeInstance& operator=(PipeInstance&& other) noexcept {
        if (this != &other) {
            Close();
            handle_ = std::exchange(other.handle_, INVALID_HANDLE_VALUE);
        }
        return *this;
    }
    ~PipeInstance() noexcept { Close(); }

    bool   Valid() const noexcept { return handle_ != INVALID_HANDLE_VALUE; }
    HANDLE Get() const noexcept { return handle_; }

    void Close() noexcept {
        if (!Valid()) return;
        ::DisconnectNamedPipe(handle_);
        ::CloseHandle(handle_);
        handle_ = INVALID_HANDLE_VALUE;
        g_openInstances.fetch_sub(1, std::memory_order_acq_rel);
    }

private:
    HANDLE handle_ = INVALID_HANDLE_VALUE;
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
void ClientWorker(PipeInstance pipe, std::uint64_t clientId) noexcept {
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
constexpr DWORD kMaxPipeInstances = 4;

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

// Waits for a client on `pipe`. False when none came: stop, or a failed wait.
bool WaitForClient(HANDLE pipe) {
    OVERLAPPED ov{};
    ov.hEvent = ::CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (ov.hEvent == nullptr) {
        LogPipe("CreateEventW failed in the acceptor");
        WaitOrStop(100);
        return false;
    }

    bool ready = false;
    if (::ConnectNamedPipe(pipe, &ov)) {
        ready = true;
    } else {
        const DWORD err = ::GetLastError();
        if (err == ERROR_PIPE_CONNECTED) {
            ready = true;
        } else if (err == ERROR_IO_PENDING) {
            HANDLE waits[2] = { ov.hEvent, g_stopEvent };
            const DWORD which = ::WaitForMultipleObjects(2, waits, FALSE, INFINITE);
            DWORD bytes = 0;
            if (which == WAIT_OBJECT_0) {
                ready = ::GetOverlappedResult(pipe, &ov, &bytes, FALSE) != FALSE;
            } else {
                // CancelIoEx is asynchronous: wait until the kernel is done with
                // the stack-resident OVERLAPPED.
                ::CancelIoEx(pipe, &ov);
                ::GetOverlappedResult(pipe, &ov, &bytes, TRUE);
            }
        }
    }
    ::CloseHandle(ov.hEvent);
    return ready;
}

void SpawnClientWorker(PipeInstance pipe) {
    static std::atomic<std::uint64_t> s_nextClientId{1};
    const std::uint64_t clientId = s_nextClientId.fetch_add(1, std::memory_order_relaxed);
    g_activeClients.fetch_add(1, std::memory_order_acq_rel);
    try {
        std::thread([p = std::move(pipe), clientId]() mutable noexcept {
            ClientWorker(std::move(p), clientId);
        }).detach();
    } catch (...) {
        g_activeClients.fetch_sub(1, std::memory_order_acq_rel);
        LogPipe("failed to spawn a client worker thread");
    }
}

void AcceptLoop() {
    Discrete::PipeSecurity::ScopedPipeSecurityAttributes pipeSec;
    if (!pipeSec.IsValid()) {
        LogPipe("WARN: failed to construct user+SYSTEM pipe security descriptor; using default DACL");
    }

    ThrottledFailureLog failures;
    DWORD retryMs = kRetryMinMs;

    while (g_running.load()) {
        // FILE_FLAG_FIRST_PIPE_INSTANCE while this process owns no instance: the
        // name is then either free or someone else's, and it must not be shared
        // with another process. The other owner is usually on its way out (a
        // previous run of the same game) or a second game the user will close,
        // and nothing restarts this server, so a refusal is retried for as long
        // as the server is meant to run.
        const bool firstInstance = g_openInstances.load(std::memory_order_acquire) == 0;
        PipeInstance pipe(::CreateNamedPipeW(
            g_pipeName.load(),
            Discrete::PipeSecurity::MakePipeOpenMode(firstInstance),
            Discrete::PipeSecurity::MakePipeMode(),
            kMaxPipeInstances,
            kPipeBufferSize, kPipeBufferSize, 0, pipeSec.Get()));
        const DWORD err = pipe.Valid() ? ERROR_SUCCESS : ::GetLastError();
        ::SetEvent(g_firstInstanceEvent);
        if (!pipe.Valid()) {
            std::string msg = "CreateNamedPipeW failed: " + std::to_string(err);
            if (firstInstance && err == ERROR_ACCESS_DENIED) {
                msg += " (the pipe name is owned by another process; retrying until it is free)";
            } else if (err == ERROR_PIPE_BUSY) {
                msg += " (all " + std::to_string(kMaxPipeInstances) + " slots in use)";
            }
            failures.Report(msg);
            // A full pipe frees up whenever a client leaves, so it is not backed off.
            const bool full = err == ERROR_PIPE_BUSY;
            WaitOrStop(full ? kRetryMinMs : retryMs);
            retryMs = full ? kRetryMinMs : (std::min)(retryMs * 2, kRetryMaxMs);
            continue;
        }
        failures.Reset();
        retryMs = kRetryMinMs;

        if (!WaitForClient(pipe.Get())) continue;
        if (!g_running.load()) break;
        SpawnClientWorker(std::move(pipe));
    }
}

unsigned __stdcall AcceptorThread(void*) noexcept {
    LogPipe("pipe server started");
    while (g_running.load()) {
        try {
            AcceptLoop();
        } catch (const std::exception& ex) {
            LogPipe("acceptor recovered from: ", ex.what());
            WaitOrStop(kRetryMaxMs);
        } catch (...) {
            LogPipe("acceptor recovered from a non-std exception");
            WaitOrStop(kRetryMaxMs);
        }
    }
    LogPipe("pipe server stopped");
    return 0;
}

// Drops the handle of an acceptor that has ended. False while it still runs.
// Caller holds g_lifecycleMutex.
bool ReapAcceptor(DWORD waitMs) noexcept {
    if (g_acceptorThread == nullptr) return true;
    if (::WaitForSingleObject(g_acceptorThread, waitMs) != WAIT_OBJECT_0) return false;
    ::CloseHandle(g_acceptorThread);
    g_acceptorThread = nullptr;
    return true;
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
    if (!ReapAcceptor(0)) {
        LogPipe("PipeServer::Start: previous acceptor thread still alive - refusing restart");
        return false;
    }

    if (g_stopEvent == nullptr) {
        g_stopEvent = ::CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (g_stopEvent == nullptr) return false;
    }
    if (g_firstInstanceEvent == nullptr) {
        g_firstInstanceEvent = ::CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (g_firstInstanceEvent == nullptr) return false;
    }
    ::ResetEvent(g_stopEvent);
    ::ResetEvent(g_firstInstanceEvent);
    g_running.store(true);

    g_acceptorThread = reinterpret_cast<HANDLE>(
        ::_beginthreadex(nullptr, 0, &AcceptorThread, nullptr, 0, nullptr));
    if (g_acceptorThread == nullptr) {
        g_running.store(false);
        ::SetEvent(g_stopEvent);
        LogPipe("PipeServer::Start: failed to spawn acceptor thread");
        return false;
    }
    return true;
}

void Stop() {
    std::lock_guard lifecycle(g_lifecycleMutex);
    if (!g_running.exchange(false)) {
        ReapAcceptor(0);
        return;
    }
    ::SetEvent(g_stopEvent);
    // Wake workers that are busy in a scan, or blocked in
    // MainThreadDispatcher::SubmitAndWait, before draining.
    Discrete::ScanCancel::RequestCancelAll();
    Discrete::MainThreadDispatcher::AbortPending();

    if (!ReapAcceptor(kWorkerExitTimeoutMs)) {
        LogPipe("PipeServer::Stop: acceptor did not exit within the timeout");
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

bool OwnsPipeName() noexcept {
    return g_running.load() && g_openInstances.load(std::memory_order_acquire) > 0;
}

void WaitForFirstInstance(std::uint32_t timeoutMs) noexcept {
    HANDLE waits[2] = {nullptr, nullptr};
    {
        std::lock_guard lifecycle(g_lifecycleMutex);
        if (!g_running.load()) return;
        waits[0] = g_firstInstanceEvent;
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

void SetPipeName(const wchar_t* name) noexcept { g_pipeName.store(name); }
void SetBeforeDispatch(void (*hook)()) noexcept { g_testBeforeDispatch.store(hook); }

}  // namespace Testing
#endif

}  // namespace Discrete::PipeServer
