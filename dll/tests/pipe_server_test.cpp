// pipe_server_test.cpp — PipeServer over real named pipes whose names belong to
// this test run, so a game with the DLL loaded cannot interfere.

#include "pipe_server_test.h"

#include "PipeServer.h"
#include "ScanCancel.h"

#include <windows.h>

#include <atomic>
#include <cstdint>
#include <new>
#include <string>
#include <thread>
#include <utility>
#include <vector>

using nlohmann::json;
namespace PS = Discrete::PipeServer;
namespace SC = Discrete::ScanCancel;

namespace {

constexpr wchar_t kPipeNameEnv[] = L"DISCRETE_TEST_PIPE";
constexpr wchar_t kLegacySuffix[] = L"_legacy";
constexpr wchar_t kOtherSuffix[]  = L"_other";
constexpr int     kChildExitCode = 7;

// Client end of the pipe. Overlapped, so a server that never answers fails a
// check instead of hanging the test run.
class TestClient {
public:
    TestClient() = default;
    ~TestClient() { Close(); }
    TestClient(const TestClient&)            = delete;
    TestClient& operator=(const TestClient&) = delete;

    bool Connect(const std::wstring& name, DWORD timeoutMs) {
        const ULONGLONG deadline = ::GetTickCount64() + timeoutMs;
        for (;;) {
            pipe_ = ::CreateFileW(name.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr,
                                  OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr);
            if (pipe_ != INVALID_HANDLE_VALUE) return true;
            if (::GetTickCount64() >= deadline) return false;
            ::Sleep(10);
        }
    }

    void Close() {
        if (pipe_ != INVALID_HANDLE_VALUE) ::CloseHandle(pipe_);
        pipe_ = INVALID_HANDLE_VALUE;
    }

    bool Send(const std::string& line, DWORD timeoutMs = 10000) {
        const std::string data = line + "\n";
        std::size_t off = 0;
        while (off < data.size()) {
            DWORD n = 0;
            if (!Io(true, const_cast<char*>(data.data()) + off,
                    static_cast<DWORD>(data.size() - off), timeoutMs, n) || n == 0) {
                return false;
            }
            off += n;
        }
        return true;
    }

    // Empty on timeout or disconnect.
    std::string ReadLine(DWORD timeoutMs = 10000) {
        for (;;) {
            const auto nl = rx_.find('\n');
            if (nl != std::string::npos) {
                std::string line = rx_.substr(0, nl);
                rx_.erase(0, nl + 1);
                return line;
            }
            char buf[4096];
            DWORD n = 0;
            if (!Io(false, buf, sizeof(buf), timeoutMs, n) || n == 0) return {};
            rx_.append(buf, n);
        }
    }

    json Call(const std::string& cmd, DWORD timeoutMs = 10000) {
        if (!Send(json{{"id", 1}, {"cmd", cmd}}.dump(), timeoutMs)) return json("send failed");
        return Parse(ReadLine(timeoutMs));
    }

    static json Parse(const std::string& line) {
        json j = json::parse(line, nullptr, /*allow_exceptions=*/false);
        return j.is_discarded() ? json("no reply") : j;
    }

private:
    bool Io(bool write, char* data, DWORD len, DWORD timeoutMs, DWORD& transferred) {
        OVERLAPPED ov{};
        ov.hEvent = ::CreateEventW(nullptr, TRUE, FALSE, nullptr);
        if (ov.hEvent == nullptr) return false;
        const BOOL started = write ? ::WriteFile(pipe_, data, len, nullptr, &ov)
                                   : ::ReadFile(pipe_, data, len, nullptr, &ov);
        bool ok = started != FALSE || ::GetLastError() == ERROR_IO_PENDING;
        if (ok) {
            if (::WaitForSingleObject(ov.hEvent, timeoutMs) != WAIT_OBJECT_0) ::CancelIoEx(pipe_, &ov);
            ok = ::GetOverlappedResult(pipe_, &ov, &transferred, TRUE) != FALSE;
        }
        ::CloseHandle(ov.hEvent);
        return ok;
    }

    HANDLE      pipe_ = INVALID_HANDLE_VALUE;
    std::string rx_;
};

bool IsEcho(const json& reply) {
    return reply.is_object() && reply.contains("result") && reply["result"] == "echo";
}

int ErrorCode(const json& reply) {
    if (!reply.is_object() || !reply.contains("error")) return 0;
    return reply["error"].value("code", 0);
}

bool WaitFor(const std::atomic<int>& counter, int atLeast, DWORD timeoutMs = 10000) {
    const ULONGLONG deadline = ::GetTickCount64() + timeoutMs;
    while (counter.load() < atLeast) {
        if (::GetTickCount64() >= deadline) return false;
        ::Sleep(5);
    }
    return true;
}

// "block" holds its worker until released and does not react to a cancel.
std::atomic<int>  g_blockEntered{0};
std::atomic<bool> g_blockRelease{false};
// "gauge" answers like "echo" and keeps the most that ran at once.
std::atomic<int>  g_gauge{0};
std::atomic<int>  g_gaugeMost{0};
// "scan" runs until it is cancelled or released.
std::atomic<int>  g_scanEntered{0};
std::atomic<int>  g_scanCancelled{0};
std::atomic<bool> g_scanRelease{false};

// What "who" answers.
const char* g_who = "parent";

void RegisterTestHandlers() {
    PS::RegisterHandler("who", [](const json&) -> json { return g_who; });
    PS::RegisterHandler("echo", [](const json&) -> json { return "echo"; });
    PS::RegisterHandler("gauge", [](const json&) -> json {
        const int now = g_gauge.fetch_add(1) + 1;
        int most = g_gaugeMost.load();
        while (now > most && !g_gaugeMost.compare_exchange_weak(most, now)) {}
        ::Sleep(5);
        g_gauge.fetch_sub(1);
        return "echo";
    });
    PS::RegisterHandler("throwStd", [](const json&) -> json { throw std::bad_alloc(); });
    PS::RegisterHandler("throwOther", [](const json&) -> json { throw 42; });
    PS::RegisterHandler("block", [](const json&) -> json {
        g_blockEntered.fetch_add(1);
        while (!g_blockRelease.load()) ::Sleep(5);
        return "unblocked";
    });
    PS::RegisterHandler("scan", [](const json&) -> json {
        SC::Scope scope;
        g_scanEntered.fetch_add(1);
        while (!g_scanRelease.load() && !SC::IsCancelRequested()) ::Sleep(5);
        const bool cancelled = SC::IsCancelRequested();
        if (cancelled) g_scanCancelled.fetch_add(1);
        return json{{"cancelled", cancelled}};
    });
    PS::RegisterHandler("cancelScan", [](const json&) -> json {
        return SC::RequestCancelForOwner(SC::CurrentToken().OwnerPid());
    });
}

bool WaitUntil(bool (*condition)(), DWORD timeoutMs) {
    const ULONGLONG deadline = ::GetTickCount64() + timeoutMs;
    while (!condition()) {
        if (::GetTickCount64() >= deadline) return false;
        ::Sleep(5);
    }
    return true;
}

// Starts this executable again in a child mode.
class ChildProcess {
public:
    explicit ChildProcess(const wchar_t* mode) {
        wchar_t exe[MAX_PATH * 2] = {};
        ::GetModuleFileNameW(nullptr, exe, _countof(exe));
        std::wstring cmd = L"\"" + std::wstring(exe) + L"\" " + mode;
        STARTUPINFOW si{};
        si.cb = sizeof(si);
        PROCESS_INFORMATION pi{};
        if (::CreateProcessW(exe, cmd.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi)) {
            ::CloseHandle(pi.hThread);
            process_ = pi.hProcess;
        }
    }
    ~ChildProcess() {
        if (process_ == nullptr) return;
        Kill();
        ::CloseHandle(process_);
    }
    ChildProcess(const ChildProcess&)            = delete;
    ChildProcess& operator=(const ChildProcess&) = delete;

    bool Started() const { return process_ != nullptr; }
    void Kill() { ::TerminateProcess(process_, 99); }
    DWORD WaitExitCode(DWORD timeoutMs) {
        DWORD code = STILL_ACTIVE;
        if (::WaitForSingleObject(process_, timeoutMs) == WAIT_OBJECT_0) {
            ::GetExitCodeProcess(process_, &code);
        }
        return code;
    }

private:
    HANDLE process_ = nullptr;
};

HANDLE CreateForeignInstance(const std::wstring& name) {
    return ::CreateNamedPipeW(name.c_str(), PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE,
                              PIPE_TYPE_BYTE, 4, 4096, 4096, 0, nullptr);
}

void Test_StartStopAndDispatchErrors(const std::wstring& name) {
    CHECK(!PS::IsRunning());
    CHECK(!PS::OwnsPipeName());
    PS::WaitForFirstInstance(10000);   // a stopped server has nothing to wait for
    PS::Stop();   // stopping a stopped server is a no-op
    for (int round = 0; round < 3; ++round) {
        CHECK(PS::Start());
        CHECK(PS::IsRunning());
        CHECK(!PS::Start());
        PS::WaitForFirstInstance(5000);
        CHECK(PS::OwnsPipeName());
        TestClient c;
        CHECK(c.Connect(name, 5000));
        CHECK(IsEcho(c.Call("echo")));
        CHECK(PS::OwnsPipeName());
        PS::Stop();
        CHECK(!PS::IsRunning());
        CHECK(!PS::OwnsPipeName());
        CHECK(PS::ActiveClientCount() == 0);
        CHECK(c.ReadLine(2000).empty());
    }

    CHECK(PS::Start());
    TestClient c;
    CHECK(c.Connect(name, 5000));
    CHECK(ErrorCode(c.Call("nonexistent")) == -32601);
    CHECK(c.Send("{not json") && ErrorCode(TestClient::Parse(c.ReadLine())) == -32700);
    CHECK(c.Send("[1,2]") && ErrorCode(TestClient::Parse(c.ReadLine())) == -32600);
    CHECK(ErrorCode(c.Call("throwStd")) == -32000);
    // An exception that is not a std::exception costs the request, not more.
    CHECK(ErrorCode(c.Call("throwOther")) == -32000);
    CHECK(IsEcho(c.Call("echo")));
    PS::Stop();
}

// Another owner of the pipe name delays the server, nothing else.
void Test_PipeNameConflict(const std::wstring& name) {
    HANDLE foreign = CreateForeignInstance(name);
    CHECK(foreign != INVALID_HANDLE_VALUE);

    CHECK(PS::Start());
    const ULONGLONG asked = ::GetTickCount64();
    PS::WaitForFirstInstance(5000);   // the first refusal ends the wait
    CHECK(::GetTickCount64() - asked < 4000);
    CHECK(!PS::OwnsPipeName());
    ::Sleep(700);
    CHECK(PS::IsRunning());
    CHECK(!PS::OwnsPipeName());
    CHECK(!PS::Start());   // the enable script's second StartPipe

    // Stopping while it waits for the name is prompt, and so is a restart.
    const ULONGLONG t0 = ::GetTickCount64();
    PS::Stop();
    CHECK(::GetTickCount64() - t0 < 1500);
    CHECK(PS::Start());
    ::Sleep(300);

    ::CloseHandle(foreign);
    TestClient c;
    CHECK(c.Connect(name, 8000));
    CHECK(IsEcho(c.Call("echo")));
    CHECK(PS::OwnsPipeName());
    PS::Stop();
}

// A client worker of the previous run still holds an instance.
void Test_RestartWithLingeringClient(const std::wstring& name) {
    g_blockEntered.store(0);
    g_blockRelease.store(false);
    CHECK(PS::Start());
    TestClient lingering;
    CHECK(lingering.Connect(name, 5000));
    CHECK(lingering.Send(json{{"id", 9}, {"cmd", "block"}}.dump()));
    CHECK(WaitFor(g_blockEntered, 1));

    PS::Stop();
    CHECK(PS::ActiveClientCount() == 1);

    CHECK(PS::Start());
    TestClient fresh;
    CHECK(fresh.Connect(name, 5000));
    CHECK(IsEcho(fresh.Call("echo")));

    // The old worker finishes its request and carries on.
    g_blockRelease.store(true);
    const json reply = TestClient::Parse(lingering.ReadLine());
    CHECK(reply.is_object() && reply.value("id", 0) == 9 && reply["result"] == "unblocked");
    CHECK(IsEcho(lingering.Call("echo")));
    PS::Stop();
    CHECK(PS::ActiveClientCount() == 0);
}

// An exception out of the request loop, next to the live monitor thread.
void Test_WorkerExceptionDropsOneClient(const std::wstring& name) {
    CHECK(PS::Start());
    TestClient victim;
    TestClient other;
    CHECK(victim.Connect(name, 5000));
    CHECK(IsEcho(victim.Call("echo")));
    CHECK(other.Connect(name, 5000));
    CHECK(IsEcho(other.Call("echo")));

    PS::Testing::SetBeforeDispatch([]() { throw std::bad_alloc(); });
    CHECK(victim.Send(json{{"id", 1}, {"cmd", "echo"}}.dump()));
    CHECK(victim.ReadLine(5000).empty());
    PS::Testing::SetBeforeDispatch(nullptr);

    CHECK(IsEcho(other.Call("echo")));
    TestClient again;
    CHECK(again.Connect(name, 5000));
    CHECK(IsEcho(again.Call("echo")));
    PS::Stop();
}

// An oversized request gets its answer and the connection survives.
void Test_OversizedRequestIsAnswered(const std::wstring& name) {
    CHECK(PS::Start());
    TestClient c;
    CHECK(c.Connect(name, 5000));
    const std::string big =
        "{\"id\":5,\"cmd\":\"echo\",\"args\":{\"hex\":\"" + std::string(5u * 1024u * 1024u / 2u, '0') + "\"}}";
    CHECK(c.Send(big));
    const json reply = TestClient::Parse(c.ReadLine());
    CHECK(ErrorCode(reply) == -32600);
    CHECK(reply.is_object() && reply.contains("id") && reply["id"].is_null());
    CHECK(IsEcho(c.Call("echo")));
    PS::Stop();
}

// cancelScan reaches the caller's own scans, a disconnect only its own.
void Test_CancelIsPerClient(const std::wstring& name) {
    g_scanEntered.store(0);
    g_scanCancelled.store(0);
    g_scanRelease.store(false);
    CHECK(PS::Start());

    ChildProcess otherProgram(L"scan-client");
    CHECK(otherProgram.Started());
    CHECK(WaitFor(g_scanEntered, 1));

    TestClient bulk;
    CHECK(bulk.Connect(name, 5000));
    CHECK(bulk.Send(json{{"id", 1}, {"cmd", "scan"}}.dump()));
    CHECK(WaitFor(g_scanEntered, 2));

    // Sent on a second connection of the same program, as the UI does.
    TestClient interactive;
    CHECK(interactive.Connect(name, 5000));
    json reply = interactive.Call("cancelScan");
    CHECK(reply.is_object() && reply["result"] == 1);
    reply = TestClient::Parse(bulk.ReadLine());
    CHECK(reply.is_object() && reply["result"]["cancelled"] == true);
    CHECK(g_scanCancelled.load() == 1);   // the other program still scans

    // The other program dies: its scan is cancelled, this one's is not.
    CHECK(bulk.Send(json{{"id", 2}, {"cmd", "scan"}}.dump()));
    CHECK(WaitFor(g_scanEntered, 3));
    otherProgram.Kill();
    CHECK(WaitFor(g_scanCancelled, 2));
    ::Sleep(400);
    CHECK(g_scanCancelled.load() == 2);

    // Nor does one connection's disconnect cancel the same program's other scan.
    {
        TestClient second;
        CHECK(second.Connect(name, 5000));
        CHECK(second.Send(json{{"id", 3}, {"cmd", "scan"}}.dump()));
        CHECK(WaitFor(g_scanEntered, 4));
    }
    CHECK(WaitFor(g_scanCancelled, 3));
    ::Sleep(400);
    CHECK(g_scanCancelled.load() == 3);

    g_scanRelease.store(true);
    reply = TestClient::Parse(bulk.ReadLine());
    CHECK(reply.is_object() && reply["result"]["cancelled"] == false);
    PS::Stop();
}

// A process may end while the server runs.
void Test_ProcessExitWithServerRunning() {
    ChildProcess child(L"exit-with-server");
    CHECK(child.Started());
    CHECK(child.WaitExitCode(20000) == static_cast<DWORD>(kChildExitCode));
}

void Test_OwnPipeName() {
    CHECK(PS::PipeNameForProcess(1234) == L"\\\\.\\pipe\\DiscreteBfx_1234");
    CHECK(PS::PipeNameForProcess(0xFFFFFFFFu) == L"\\\\.\\pipe\\DiscreteBfx_4294967295");
    // Without names of a test's choosing the server comes up under the process's own.
    ChildProcess child(L"real-own-name");
    CHECK(child.Started());
    CHECK(child.WaitExitCode(20000) == static_cast<DWORD>(kChildExitCode));
}

// What an open of the name fails with; ERROR_SUCCESS when it succeeds.
DWORD OpenError(const std::wstring& name) {
    const HANDLE h = ::CreateFileW(name.c_str(), GENERIC_READ | GENERIC_WRITE, 0, nullptr,
                                   OPEN_EXISTING, FILE_FLAG_OVERLAPPED, nullptr);
    if (h == INVALID_HANDLE_VALUE) return ::GetLastError();
    ::CloseHandle(h);
    return ERROR_SUCCESS;
}

// The acceptor takes the last slot a moment after the client has its connection.
bool WaitUntilRefused(const std::wstring& name) {
    const ULONGLONG deadline = ::GetTickCount64() + 5000;
    while (OpenError(name) == ERROR_SUCCESS) {
        if (::GetTickCount64() >= deadline) return false;
        ::Sleep(20);
    }
    return true;
}

// A client that finds no slot learns it at once: from its open, or from a connection
// that is dropped.
bool RefusedOrDropped(const std::wstring& name) {
    TestClient c;
    if (!c.Connect(name, 0)) return true;
    const ULONGLONG t0 = ::GetTickCount64();
    return !IsEcho(c.Call("echo", 2500)) && ::GetTickCount64() - t0 < 1000;
}

// Clients crowd both names. One that gets a connection is answered or dropped, but
// never left waiting, and no more than the limit are served at once.
void Test_NoClientIsLeftUnanswered(const std::wstring& name, const std::wstring& legacy) {
    CHECK(PS::Start());
    std::atomic<int> answered{0};
    std::atomic<int> unanswered{0};
    g_gaugeMost.store(0);
    std::atomic<bool> stop{false};
    std::vector<std::thread> crowd;
    for (int i = 0; i < 12; ++i) {
        crowd.emplace_back([&, i] {
            while (!stop.load()) {
                TestClient c;
                if (!c.Connect(i % 2 == 0 ? name : legacy, 0)) {
                    ::Sleep(1);
                    continue;
                }
                const ULONGLONG t0 = ::GetTickCount64();
                if (IsEcho(c.Call("gauge", 3000))) {
                    answered.fetch_add(1);
                } else if (::GetTickCount64() - t0 > 2000) {
                    unanswered.fetch_add(1);
                }
            }
        });
    }
    ::Sleep(3000);
    stop.store(true);
    for (std::thread& t : crowd) t.join();
    CHECK(answered.load() > 50);
    CHECK(unanswered.load() == 0);
    CHECK(g_gaugeMost.load() >= 2 && g_gaugeMost.load() <= 4);
    CHECK(WaitUntil([] { return PS::ActiveClientCount() == 0; }, 5000));
    for (const std::wstring& n : {name, legacy}) {
        TestClient c;
        CHECK(c.Connect(n, 5000));
        CHECK(IsEcho(c.Call("echo")));
    }
    PS::Stop();
}

// Both names lead to the same handlers, the same client limit and the same owners.
void Test_TwoNames(const std::wstring& name, const std::wstring& legacy) {
    PS::Testing::SetPipeNames(name.c_str(), legacy.c_str());
    for (int round = 0; round < 3; ++round) {
        CHECK(PS::Start());
        PS::WaitForFirstInstance(5000);
        CHECK(PS::OwnsPipeName());
        CHECK(WaitUntil(&PS::OwnsLegacyPipeName, 5000));
        TestClient own;
        TestClient old;
        CHECK(own.Connect(name, 5000));
        CHECK(old.Connect(legacy, 5000));
        CHECK(IsEcho(own.Call("echo")));
        CHECK(IsEcho(old.Call("echo")));
        PS::Stop();
        CHECK(!PS::OwnsPipeName());
        CHECK(!PS::OwnsLegacyPipeName());
        CHECK(PS::ActiveClientCount() == 0);
    }

    // Four clients of one name use every slot: both names then refuse an open, and
    // both stay this process's.
    for (const auto& [taken, other] : {std::pair(name, legacy), std::pair(legacy, name)}) {
        CHECK(PS::Start());
        TestClient held[4];
        for (TestClient& c : held) {
            CHECK(c.Connect(taken, 5000));
            CHECK(IsEcho(c.Call("echo")));
        }
        // The first client to come after that, with nobody before it on either name.
        CHECK(RefusedOrDropped(other));
        CHECK(RefusedOrDropped(taken));
        ::Sleep(300);
        CHECK(OpenError(other) == ERROR_PIPE_BUSY);
        CHECK(OpenError(taken) == ERROR_PIPE_BUSY);
        CHECK(PS::ActiveClientCount() == 4);
        CHECK(PS::OwnsPipeName());
        CHECK(PS::OwnsLegacyPipeName());
        CHECK(CreateForeignInstance(other) == INVALID_HANDLE_VALUE);
        CHECK(CreateForeignInstance(taken) == INVALID_HANDLE_VALUE);

        // A freed slot is offered on either name, and taken once.
        held[0].Close();
        TestClient late;
        CHECK(late.Connect(other, 5000));
        CHECK(IsEcho(late.Call("echo")));
        CHECK(WaitUntilRefused(taken));
        CHECK(WaitUntilRefused(other));
        late.Close();
        CHECK(held[0].Connect(taken, 5000));
        CHECK(IsEcho(held[0].Call("echo")));
        CHECK(RefusedOrDropped(other));

        const ULONGLONG t0 = ::GetTickCount64();
        PS::Stop();   // prompt with a parked instance
        CHECK(::GetTickCount64() - t0 < 1500);
        CHECK(PS::ActiveClientCount() == 0);
        for (TestClient& c : held) c.Close();
        CHECK(OpenError(name) == ERROR_FILE_NOT_FOUND);
        CHECK(OpenError(legacy) == ERROR_FILE_NOT_FOUND);
        // Every slot came back.
        CHECK(PS::Start());
        for (TestClient& c : held) {
            CHECK(c.Connect(other, 5000));
            CHECK(IsEcho(c.Call("echo")));
        }
        PS::Stop();
    }
    Test_NoClientIsLeftUnanswered(name, legacy);

    // cancelScan through one name reaches the caller's scan on the other.
    g_scanEntered.store(0);
    g_scanCancelled.store(0);
    g_scanRelease.store(false);
    CHECK(PS::Start());
    TestClient scanning;
    TestClient cancelling;
    CHECK(scanning.Connect(name, 5000));
    CHECK(scanning.Send(json{{"id", 1}, {"cmd", "scan"}}.dump()));
    CHECK(WaitFor(g_scanEntered, 1));
    CHECK(cancelling.Connect(legacy, 5000));
    const json reply = cancelling.Call("cancelScan");
    CHECK(reply.is_object() && reply["result"] == 1);
    CHECK(WaitFor(g_scanCancelled, 1));
    g_scanRelease.store(true);
    PS::Stop();
}

// Another owner of the legacy name costs that name and nothing else.
void Test_LegacyNameRefused(const std::wstring& name, const std::wstring& legacy) {
    HANDLE foreign = CreateForeignInstance(legacy);
    CHECK(foreign != INVALID_HANDLE_VALUE);
    const ULONGLONG t0 = ::GetTickCount64();
    CHECK(PS::Start());
    PS::WaitForFirstInstance(5000);
    CHECK(PS::OwnsPipeName());
    TestClient c;
    CHECK(c.Connect(name, 5000));
    CHECK(IsEcho(c.Call("echo")));
    CHECK(::GetTickCount64() - t0 < 1500);
    CHECK(!PS::OwnsLegacyPipeName());
    CHECK(!PS::Start());
    c.Close();

    const ULONGLONG t1 = ::GetTickCount64();
    PS::Stop();   // prompt while the legacy name is waited for
    CHECK(::GetTickCount64() - t1 < 1500);
    CHECK(PS::Start());
    ::Sleep(400);
    CHECK(!PS::OwnsLegacyPipeName());
    ::CloseHandle(foreign);
    TestClient old;
    CHECK(WaitUntil(&PS::OwnsLegacyPipeName, 8000));
    CHECK(old.Connect(legacy, 5000));
    CHECK(IsEcho(old.Call("echo")));
    PS::Stop();
}

// Nor does a taken own name keep the legacy one from being served.
void Test_OwnNameRefused(const std::wstring& name, const std::wstring& legacy) {
    HANDLE foreign = CreateForeignInstance(name);
    CHECK(foreign != INVALID_HANDLE_VALUE);
    CHECK(PS::Start());
    PS::WaitForFirstInstance(5000);
    CHECK(!PS::OwnsPipeName());
    TestClient old;
    CHECK(old.Connect(legacy, 5000));
    CHECK(IsEcho(old.Call("echo")));
    CHECK(PS::OwnsLegacyPipeName());
    CHECK(!PS::OwnsPipeName());
    ::CloseHandle(foreign);
    TestClient c;
    CHECK(WaitUntil(&PS::OwnsPipeName, 8000));
    CHECK(c.Connect(name, 5000));
    CHECK(IsEcho(c.Call("echo")));
    PS::Stop();
}

std::string WhoAnswers(const std::wstring& name) {
    TestClient c;
    if (!c.Connect(name, 8000)) return "nobody";
    const json reply = c.Call("who");
    if (!reply.is_object() || !reply.contains("result")) return "nothing";
    return reply["result"].get<std::string>();
}

// Two processes: each has its own name, and the legacy one leads to the first until
// that one gives it up.
void Test_TwoProcesses(const std::wstring& name, const std::wstring& legacy) {
    CHECK(PS::Start());
    CHECK(WaitUntil(&PS::OwnsLegacyPipeName, 5000));
    ChildProcess other(L"serve");
    CHECK(other.Started());
    const std::wstring otherName = name + kOtherSuffix;
    CHECK(WhoAnswers(otherName) == "child");
    CHECK(WhoAnswers(name) == "parent");
    CHECK(WhoAnswers(legacy) == "parent");

    PS::Stop();
    CHECK(WhoAnswers(legacy) == "child");
    CHECK(WhoAnswers(otherName) == "child");

    // The other process has the legacy name now, which this one does without.
    CHECK(PS::Start());
    PS::WaitForFirstInstance(5000);
    CHECK(PS::OwnsPipeName());
    CHECK(WhoAnswers(name) == "parent");
    CHECK(WhoAnswers(legacy) == "child");
    CHECK(!PS::OwnsLegacyPipeName());

    other.Kill();
    CHECK(other.WaitExitCode(10000) == 99);
    CHECK(WaitUntil(&PS::OwnsLegacyPipeName, 8000));
    CHECK(WhoAnswers(legacy) == "parent");
    PS::Stop();
}

std::wstring PipeNameFromEnv() {
    wchar_t buf[256] = {};
    const DWORD n = ::GetEnvironmentVariableW(kPipeNameEnv, buf, _countof(buf));
    return (n > 0 && n < _countof(buf)) ? std::wstring(buf) : std::wstring();
}

// The server keeps a pointer to each.
std::wstring g_name;
std::wstring g_legacyName;

}  // namespace

int RunPipeServerChildMode(const char* mode) {
    ::SetErrorMode(SEM_NOGPFAULTERRORBOX | SEM_FAILCRITICALERRORS);
    const std::string which = mode;
    g_name = PipeNameFromEnv();
    if (g_name.empty()) return 2;

    if (which == "exit-with-server") {
        g_name += L"_exit";
        g_legacyName = g_name + kLegacySuffix;
        PS::Testing::SetPipeNames(g_name.c_str(), g_legacyName.c_str());
        RegisterTestHandlers();
        TestClient c;
        TestClient old;
        if (!PS::Start() || !c.Connect(g_name, 5000) || !IsEcho(c.Call("echo"))) return 3;
        if (!old.Connect(g_legacyName, 5000) || !IsEcho(old.Call("echo"))) return 3;
        return kChildExitCode;
    }
    if (which == "real-own-name") {
        RegisterTestHandlers();
        TestClient c;
        if (!PS::Start()) return 3;
        if (!c.Connect(PS::PipeNameForProcess(::GetCurrentProcessId()), 5000)) return 3;
        if (!IsEcho(c.Call("echo")) || !PS::OwnsPipeName()) return 3;
        PS::Stop();
        return kChildExitCode;
    }
    if (which == "serve") {
        g_who = "child";
        g_legacyName = g_name + kLegacySuffix;
        g_name += kOtherSuffix;
        PS::Testing::SetPipeNames(g_name.c_str(), g_legacyName.c_str());
        RegisterTestHandlers();
        if (!PS::Start()) return 3;
        ::Sleep(60000);   // ended by the parent
        return 6;
    }
    if (which == "scan-client") {
        TestClient c;
        if (!c.Connect(g_name, 5000)) return 4;
        c.Call("scan", 60000);
        return 0;
    }
    return 5;
}

void RunPipeServerTests() {
    g_name = L"\\\\.\\pipe\\DiscreteServerTest_" + std::to_wstring(::GetCurrentProcessId()) +
             L"_" + std::to_wstring(::GetTickCount64());
    ::SetEnvironmentVariableW(kPipeNameEnv, g_name.c_str());
    g_legacyName = g_name + kLegacySuffix;
    PS::Testing::SetPipeNames(g_name.c_str(), nullptr);
    RegisterTestHandlers();

    Test_StartStopAndDispatchErrors(g_name);
    Test_PipeNameConflict(g_name);
    Test_RestartWithLingeringClient(g_name);
    Test_WorkerExceptionDropsOneClient(g_name);
    Test_OversizedRequestIsAnswered(g_name);
    Test_CancelIsPerClient(g_name);
    Test_ProcessExitWithServerRunning();

    Test_OwnPipeName();
    Test_TwoNames(g_name, g_legacyName);
    Test_LegacyNameRefused(g_name, g_legacyName);
    Test_OwnNameRefused(g_name, g_legacyName);
    Test_TwoProcesses(g_name, g_legacyName);
}
