// version.cpp — proxy DLL exporting version.dll's symbols. Forwards every
// export at runtime to the real C:\Windows\System32\version.dll via
// GetProcAddress thunks.
//
// The Windows headers declare every version.dll export with
// __declspec(dllimport), which clashes with our __declspec(dllexport)
// (C2375). To avoid that we name the C functions Proxy_<symbol> here
// and alias them as the public export via version.def — same approach
// used by BepInEx-style proxy projects.

#include "../loader.h"

#include <windows.h>

#include <atomic>

namespace {

std::atomic<HMODULE> g_real{nullptr};
// Non-blocking and re-entrant — see the twin in winmm.cpp for the full
// reasoning. The old CAS + bounded `for (i < 1000) Sleep(0)` spin blocked the
// losing thread and, if the spin expired, left g_real null so the thunk called
// through a null pointer. Proxy_LoadRealDll is already SRWLOCK-serialised,
// name-cached and refcount-safe, so racing callers converge on their own.
void EnsureReal() noexcept {
    if (g_real.load(std::memory_order_acquire) != nullptr) return;
    HMODULE m = Discrete::Proxy::Proxy_LoadRealDll(L"version.dll");
    g_real.store(m, std::memory_order_release);
}

template <typename Fn>
Fn ResolveExport(const char* name) noexcept {
    EnsureReal();
    return reinterpret_cast<Fn>(Discrete::Proxy::Proxy_GetRealExport(
        g_real.load(std::memory_order_acquire), name));
}

}  // namespace

// Internal symbol Proxy_<name>; aliased to <name> by version.def. The
// alias keeps the public export ABI identical while sidestepping the
// system header's dllimport decl.
//
// `failval` is what the export answers when the PRE-CRT GATE refuses. It has to
// be that export's own DOCUMENTED failure value, because the caller in that
// window is Windows' loader and it will act on the answer.
//
// ⚠ The two null cases are NOT the same, and the macro keeps them apart:
//
//   CRT not up yet   → the resolver was never entered. Answer `failval` and do
//                      NOT forward. Nothing is latched: `fn` stays null and the
//                      host's own next call resolves for real.
//   CRT up, fn null  → the resolver RAN and the name is genuinely absent from
//                      the real DLL (or the real DLL would not load). Fall
//                      through to `fn args` and crash loudly, ON PURPOSE — a
//                      silent stub here would hide a broken proxy behind a
//                      plausible return value.
//
// `static std::atomic<fn_t> fn{nullptr}` stays CONSTANT-initialised (C++20
// constexpr atomic constructor: zero-filled .bss, zero `_Init_thread_header`
// CRT machinery) while eliminating the formal data race across concurrent
// callers on first resolution. Never replace with
// `static auto fn = ResolveExport<fn_t>(...)` — a magic static would latch
// null on a pre-CRT call and drag in CRT guard variables.
#define PROXY_THUNK(ret, conv, name, params, args, failval)               \
    extern "C" ret conv Proxy_##name params {                             \
        using fn_t = ret (conv*) params;                                  \
        static std::atomic<fn_t> fn{nullptr};                             \
        fn_t resolvedFn = fn.load(std::memory_order_acquire);             \
        if (resolvedFn == nullptr) {                                      \
            if (!Discrete::Proxy::Proxy_CrtReady()) {                     \
                Discrete::Proxy::Proxy_NotePreCrtCall();                  \
                return failval;                                           \
            }                                                             \
            resolvedFn = ResolveExport<fn_t>(#name);                      \
            fn.store(resolvedFn, std::memory_order_release);              \
        }                                                                 \
        return resolvedFn args;                                           \
    }

PROXY_THUNK(BOOL, WINAPI, GetFileVersionInfoA,
    (LPCSTR a, DWORD b, DWORD c, LPVOID d), (a, b, c, d), FALSE)
PROXY_THUNK(BOOL, WINAPI, GetFileVersionInfoW,
    (LPCWSTR a, DWORD b, DWORD c, LPVOID d), (a, b, c, d), FALSE)
PROXY_THUNK(BOOL, WINAPI, GetFileVersionInfoExA,
    (DWORD f, LPCSTR a, DWORD b, DWORD c, LPVOID d), (f, a, b, c, d), FALSE)
PROXY_THUNK(BOOL, WINAPI, GetFileVersionInfoExW,
    (DWORD f, LPCWSTR a, DWORD b, DWORD c, LPVOID d), (f, a, b, c, d), FALSE)

PROXY_THUNK(DWORD, WINAPI, GetFileVersionInfoSizeA, (LPCSTR a, LPDWORD b), (a, b), 0)
PROXY_THUNK(DWORD, WINAPI, GetFileVersionInfoSizeW, (LPCWSTR a, LPDWORD b), (a, b), 0)
PROXY_THUNK(DWORD, WINAPI, GetFileVersionInfoSizeExA,
    (DWORD f, LPCSTR a, LPDWORD b), (f, a, b), 0)
PROXY_THUNK(DWORD, WINAPI, GetFileVersionInfoSizeExW,
    (DWORD f, LPCWSTR a, LPDWORD b), (f, a, b), 0)

// No public prototype: four pointer-sized slots forward whatever it is given.
PROXY_THUNK(DWORD_PTR, WINAPI, GetFileVersionInfoByHandle,
    (DWORD_PTR a, DWORD_PTR b, DWORD_PTR c, DWORD_PTR d), (a, b, c, d), 0)

// 0 means success for both of these families; the refusal answer is a failure bit.
PROXY_THUNK(DWORD, WINAPI, VerFindFileA,
    (DWORD a, LPCSTR b, LPCSTR c, LPCSTR d, LPSTR e, PUINT f, LPSTR g, PUINT h),
    (a, b, c, d, e, f, g, h), VFF_BUFFTOOSMALL)
PROXY_THUNK(DWORD, WINAPI, VerFindFileW,
    (DWORD a, LPCWSTR b, LPCWSTR c, LPCWSTR d, LPWSTR e, PUINT f, LPWSTR g, PUINT h),
    (a, b, c, d, e, f, g, h), VFF_BUFFTOOSMALL)
PROXY_THUNK(DWORD, WINAPI, VerInstallFileA,
    (DWORD a, LPCSTR b, LPCSTR c, LPCSTR d, LPCSTR e, LPCSTR f, LPSTR g, PUINT h),
    (a, b, c, d, e, f, g, h), VIF_OUTOFMEMORY)
PROXY_THUNK(DWORD, WINAPI, VerInstallFileW,
    (DWORD a, LPCWSTR b, LPCWSTR c, LPCWSTR d, LPCWSTR e, LPCWSTR f, LPWSTR g, PUINT h),
    (a, b, c, d, e, f, g, h), VIF_OUTOFMEMORY)

PROXY_THUNK(BOOL, WINAPI, VerQueryValueA,
    (LPCVOID a, LPCSTR b, LPVOID* c, PUINT d), (a, b, c, d), FALSE)
PROXY_THUNK(BOOL, WINAPI, VerQueryValueW,
    (LPCVOID a, LPCWSTR b, LPVOID* c, PUINT d), (a, b, c, d), FALSE)

PROXY_THUNK(DWORD, WINAPI, VerLanguageNameA, (DWORD a, LPSTR b, DWORD c), (a, b, c), 0)
PROXY_THUNK(DWORD, WINAPI, VerLanguageNameW, (DWORD a, LPWSTR b, DWORD c), (a, b, c), 0)

#undef PROXY_THUNK

BOOL APIENTRY DllMain(HMODULE self, DWORD reason, LPVOID /*reserved*/) {
    if (reason == DLL_PROCESS_ATTACH) {
        // FIRST statement, before anything here can allocate. Reaching DllMain
        // means _DllMainCRTStartup has already run __acrt_initialize, so the
        // heap is real from this point on — which is exactly what every thunk's
        // pre-CRT gate above is asking about. See loader.h.
        Discrete::Proxy::Proxy_MarkCrtReady();
        ::DisableThreadLibraryCalls(self);
        // No EnsureReal() here — resolving under the loader lock while the
        // host .exe's static imports are still initialising is what crashed
        // Octopath Traveler for UE5CEDumper's dxgi proxy. Thunks resolve on
        // first call, on a game thread, after DllMain returns.
        Discrete::Proxy::Proxy_StartBackendLoader(self);
    }
    return TRUE;
}
