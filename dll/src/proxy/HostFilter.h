#pragma once
// HostFilter.h — which processes the proxy stays a plain forwarder in.

#include <windows.h>

namespace Discrete::Proxy {

/// <summary>
/// True when <paramref name="exePath"/> names a program that never hosts a Unity
/// runtime although the proxy can sit beside it.
/// </summary>
/// <remarks>
/// A list of exact file names, and not a test for a Unity layout such as a
/// <c>*_Data</c> folder: a packed game keeps that folder inside its executable,
/// and refusing a game is far worse than waiting in a program that is not one.
/// Runs under the loader lock, so it does not allocate.
/// </remarks>
inline bool IsKnownNonGameHost(const wchar_t* exePath) noexcept {
    if (exePath == nullptr) return false;
    const wchar_t* leaf = exePath;
    for (const wchar_t* p = exePath; *p != L'\0'; ++p) {
        if (*p == L'\\' || *p == L'/') leaf = p + 1;
    }
    static constexpr const wchar_t* kNames[] = {
        L"UnityCrashHandler64.exe",
        L"UnityCrashHandler32.exe",
        L"UnityCrashHandler.exe",
        L"DiscreteUI.exe",
    };
    for (const wchar_t* name : kNames) {
        if (::CompareStringOrdinal(leaf, -1, name, -1, TRUE) == CSTR_EQUAL) return true;
    }
    return false;
}

}  // namespace Discrete::Proxy
