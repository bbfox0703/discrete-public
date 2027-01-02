// foreground_hook_test.cpp — the keep-foreground lock over real windows, without touching the desktop.
//
// ForegroundHook.cpp is compiled into this file with its export lookup redirected, so MinHook patches a
// stand-in of this process: user32 stays as it is, the cursor is never confined, and the test says which
// window is in front. The windows lie off-screen and are shown without being activated, and their window
// procedure keeps every activation and focus message from DefWindowProc, which would move the focus.

#include <windows.h>

#include <MinHook.h>

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <future>
#include <mutex>
#include <utility>
#include <vector>

#include "Logger.h"
#include "MagicStrings.h"
#include "foreground_hook_test.h"
#include "pipe_server_test.h"

namespace {

std::atomic<HWND> g_front{nullptr};   // what Windows says is in front
std::atomic<int>  g_frontAsked{0};    // keeps the stand-in longer than the bytes MinHook replaces

}  // namespace

static __declspec(noinline) HWND WINAPI StandInGetForegroundWindow() {
    g_frontAsked.fetch_add(1);
    return g_front.load();
}

// No ClipCursor and no SetCursorPos: the lock works without them, and they act on the whole desktop.
static FARPROC WINAPI StandInGetProcAddress(HMODULE, const char* name) {
    return std::strcmp(name, "GetForegroundWindow") == 0
        ? reinterpret_cast<FARPROC>(&StandInGetForegroundWindow) : nullptr;
}

#define GetProcAddress StandInGetProcAddress
#define GetForegroundWindow StandInGetForegroundWindow
#include "ForegroundHook.cpp"
#undef GetProcAddress
#undef GetForegroundWindow

namespace {

namespace Lock = Discrete::ForegroundHook;

struct Seen {
    HWND   window;
    UINT   message;
    WPARAM wParam;
};
std::vector<Seen> g_seen;
bool g_paused = false;   // as in Unity's player: paused by a deactivation, resumed by WM_ACTIVATE alone

LRESULT CALLBACK GameWndProc(HWND h, UINT msg, WPARAM w, LPARAM l) {
    switch (msg) {
        case WM_ACTIVATEAPP:
            if (w == FALSE) g_paused = true;
            g_seen.push_back({h, msg, w});
            return 0;
        case WM_ACTIVATE:
            g_paused = LOWORD(w) == WA_INACTIVE;
            [[fallthrough]];
        case WM_NCACTIVATE:
        case WM_SETFOCUS:
        case WM_KILLFOCUS:
            g_seen.push_back({h, msg, w});
            return 0;
        default:
            return ::DefWindowProcW(h, msg, w, l);
    }
}

constexpr const wchar_t* kWindowClass = L"DiscreteForegroundHookTest";

HWND MakeWindow(int width, int height) {
    HWND h = ::CreateWindowExW(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW, kWindowClass, L"", WS_POPUP,
                               -20000, -20000, width, height, nullptr, nullptr,
                               ::GetModuleHandleW(nullptr), nullptr);
    if (h != nullptr) ::ShowWindow(h, SW_SHOWNOACTIVATE);
    return h;
}

void Pump() {
    MSG m;
    while (::PeekMessageW(&m, nullptr, 0, 0, PM_REMOVE)) ::DispatchMessageW(&m);
}

int Count(HWND window, UINT message) {
    int n = 0;
    for (const Seen& s : g_seen) n += s.window == window && s.message == message ? 1 : 0;
    return n;
}

LONG_PTR ProcOf(HWND window) { return static_cast<LONG_PTR>(::GetWindowLongPtrW(window, GWLP_WNDPROC)); }

void Test_ForegroundLock() {
    WNDCLASSEXW wc{};
    wc.cbSize        = sizeof(wc);
    wc.lpfnWndProc   = &GameWndProc;
    wc.hInstance     = ::GetModuleHandleW(nullptr);
    wc.lpszClassName = kWindowClass;
    CHECK(::RegisterClassExW(&wc) != 0);
    HWND game  = MakeWindow(300, 200);
    HWND small_ = MakeWindow(100, 80);
    CHECK(game != nullptr && small_ != nullptr);
    if (game == nullptr || small_ == nullptr) return;
    const LONG_PTR ownProc = ProcOf(game);

    // The game lost the focus and paused before the lock goes on. It is told that it is active, on its
    // largest window.
    ::SendMessageW(game, WM_ACTIVATEAPP, FALSE, 0);
    CHECK(g_paused);
    g_seen.clear();
    CHECK(Lock::SetKeepForeground(true) == 1);
    Pump();
    CHECK(!g_paused);
    CHECK(Count(game, WM_ACTIVATEAPP) == 1 && Count(game, WM_ACTIVATE) == 1 && Count(game, WM_SETFOCUS) == 1);
    CHECK(Count(small_, WM_ACTIVATEAPP) == 0 && Count(small_, WM_ACTIVATE) == 0 && Count(small_, WM_SETFOCUS) == 0);

    // Enabling again in the background says it again.
    g_seen.clear();
    CHECK(Lock::SetKeepForeground(true) == 1);
    Pump();
    CHECK(Count(game, WM_ACTIVATEAPP) == 1 && Count(game, WM_SETFOCUS) == 1);

    // A deactivation that comes later reaches the game as an activation, a lost focus not at all.
    g_seen.clear();
    ::SendMessageW(game, WM_ACTIVATEAPP, FALSE, 0);
    ::SendMessageW(game, WM_KILLFOCUS, 0, 0);
    CHECK(!g_paused && Count(game, WM_ACTIVATEAPP) == 1 && Count(game, WM_KILLFOCUS) == 0);

    // A game that is in front needs no telling.
    g_seen.clear();
    g_front.store(game);
    CHECK(Lock::SetKeepForeground(true) == 1);
    Pump();
    CHECK(g_seen.empty());
    g_front.store(nullptr);

    // A minimized one is left alone. The small window goes first: it would be the largest otherwise.
    ::DestroyWindow(small_);
    ::ShowWindow(game, SW_SHOWMINNOACTIVE);
    Pump();
    CHECK(::IsIconic(game) != 0);
    g_seen.clear();
    CHECK(Lock::SetKeepForeground(true) == 1);
    Pump();
    CHECK(Count(game, WM_ACTIVATEAPP) == 0 && Count(game, WM_ACTIVATE) == 0 && Count(game, WM_SETFOCUS) == 0);
    ::ShowWindow(game, SW_SHOWNOACTIVATE);
    Pump();
    CHECK(::IsIconic(game) == 0);

    // The caller does not wait for a game thread that handles no messages.
    g_seen.clear();
    auto enabled = std::async(std::launch::async, [] { return Lock::SetKeepForeground(true); });
    const bool returned = enabled.wait_for(std::chrono::seconds(5)) == std::future_status::ready;
    CHECK(returned);
    CHECK(g_seen.empty());
    while (enabled.wait_for(std::chrono::milliseconds(10)) != std::future_status::ready) Pump();
    CHECK(enabled.get() == 1);
    Pump();
    CHECK(Count(game, WM_ACTIVATEAPP) == 1 && Count(game, WM_SETFOCUS) == 1);

    // Off, the messages are the game's own again; after the shutdown so is the window procedure.
    CHECK(ProcOf(game) != ownProc);
    CHECK(Lock::SetKeepForeground(false) == 0);
    ::SendMessageW(game, WM_ACTIVATEAPP, FALSE, 0);
    CHECK(g_paused);
    Lock::Shutdown();
    CHECK(ProcOf(game) == ownProc);

    ::DestroyWindow(game);
    Pump();
    ::UnregisterClassW(kWindowClass, wc.hInstance);
    MH_Uninitialize();
}

}  // namespace

void RunForegroundHookTests() { Test_ForegroundLock(); }
