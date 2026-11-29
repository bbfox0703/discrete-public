// PipeServer.h — newline-delimited JSON named-pipe server.
//
// Wire format (each direction): one JSON object per line, terminated by '\n'.
// Request shape  : {"id": <int>, "cmd": <string>, "args": <object?>}
// Response shape : {"id": <int>, "result": <any>}
//                  or {"id": <int>, "error": {"code": <int>, "message": <string>}}
//
// Multi-client server: overlapped IO on an acceptor thread per pipe name plus one
// worker thread per accepted client, with a stop event and a bounded drain on
// Stop().
//
// Two names lead to the same handlers: the process's own (PipeNameForProcess), which
// no other game uses, and the legacy name, which is shared by every game and which
// this process serves while it is the one that owns it.
#pragma once

#include <nlohmann/json.hpp>

#include <cstdint>
#include <functional>
#include <initializer_list>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

namespace Discrete::PipeServer {

using Handler = std::function<nlohmann::json(const nlohmann::json& args)>;

// Register a command handler. Overwrites any previous handler for the same name.
// Every handler goes through RuntimeGate::Wrap.
void RegisterHandler(std::string name, Handler handler);

// Mark command names whose execution generates heavy managed/metadata
// allocations (batch scans, IL/AOT xref walks, snapshots, symbol dumps). A
// client worker's CurrentClientRanHeavyRpc() latches true once it dispatches
// any marked command, allowing disconnect hooks (e.g. GC drain) to skip
// lightweight short-lived bridge bursts.
void MarkHeavyCommands(std::initializer_list<const char*> names);

// Sorted list of all currently registered command names (emitted in
// handshake `"commands"` so the UI can query capabilities without branching
// on backend strings).
std::vector<std::string> RegisteredCommands();

// Per-client worker connection id (non-zero inside a client worker's
// RPC handlers and disconnect hooks; 0 outside PipeServer workers).
std::uint64_t CurrentClientId() noexcept;

// True inside a client worker (including its disconnect hooks) iff
// that client dispatched at least one command marked via MarkHeavyCommands().
bool CurrentClientRanHeavyRpc() noexcept;

/// Per-client cleanup hook. Fired after an accepted client disconnects
/// (clean exit OR pipe error) while the server runs, on the per-client worker
/// thread, after the pipe instance is closed but before the worker exits.
///
/// Hooks may be called concurrently from several client workers.
/// Implementations must be thread-safe.
///
/// Idempotent by `key`: re-registering an existing key replaces its
/// hook in place rather than appending a duplicate.
using DisconnectHook = std::function<void()>;
void RegisterDisconnectHook(std::string key, DisconnectHook hook);

/// Drop every registered disconnect hook. MUST be called on the teardown that
/// pairs with whatever registered them: Discrete_Shutdown clears the
/// g_initialized latch, so a Shutdown -> Init cycle clears and re-registers
/// cleanly.
void ClearDisconnectHooks();

/// Number of per-client worker threads currently inside DLL-owned work.
/// Counted before the worker is detached and decremented as its last act, so
/// inside a disconnect hook the calling worker still counts itself: a value of
/// 1 there means "I am the last client".
int ActiveClientCount();

// Start the server threads. Returns false if the server already runs, could not be
// started, or the own name's thread of an earlier run has not ended yet; the legacy
// name never decides it. The pipes themselves come up asynchronously: while another
// process owns a name, the server keeps retrying until it is free or Stop() is
// called.
bool Start();

// Stop the server threads and disconnect active clients. Idempotent; waits for
// the acceptors and then for the client workers, each up to a bounded deadline.
// A worker that outlives its deadline ends on its own later, or goes on serving
// its client when the server was started again by then.
void Stop();

// The pipe name of a process.
std::wstring PipeNameForProcess(std::uint32_t pid);

// True while this process owns an instance of its own pipe, i.e. clients that open
// that name reach this server. A running server that does not own one is waiting
// for another process to give the name up.
bool OwnsPipeName() noexcept;

// The same for the legacy name.
bool OwnsLegacyPipeName() noexcept;

// Waits until the running server has tried to create the first instance of its own
// pipe, at most `timeoutMs`. Not under the loader lock: the acceptor thread needs it to start.
void WaitForFirstInstance(std::uint32_t timeoutMs) noexcept;

// True if the server thread is currently running.
bool IsRunning() noexcept;

#if defined(DISCRETE_PIPE_SERVER_TESTING)
// Seams for the offline self-tests; not compiled into the shipped DLLs.
namespace Testing {
// Call while the server is stopped. The names must outlive the server; a null
// `legacy` is not served, and a null `own` brings the real names back.
void SetPipeNames(const wchar_t* own, const wchar_t* legacy) noexcept;
// Runs on the client worker before each request is parsed, and may throw there.
void SetBeforeDispatch(void (*hook)()) noexcept;
}  // namespace Testing
#endif

}  // namespace Discrete::PipeServer
