// SnapshotSession.cpp — implementation of the snapshot session container.

#include "SnapshotSession.h"

#include "MagicStrings.h"

#include <windows.h>

#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <ctime>
#include <cwchar>
#include <random>

namespace Discrete::Snapshot {

SessionManager& SessionManager::Instance() {
    // Heap-allocated, intentionally leaked singleton — same rationale as
    // ValueScanSession's manager: the plan vector can hold tens of MB of
    // small allocations (per-instance address vectors + string class
    // names), and running the destructor chain over those at process
    // exit can make the game APPEAR to hang during shutdown.
    static SessionManager* inst = new SessionManager();
    return *inst;
}

std::uint64_t SessionManager::Begin(std::unique_ptr<Session> session,
                                    std::uint64_t ownerClientId) {
    auto now = std::chrono::steady_clock::now();
    std::lock_guard<std::mutex> lk(mu_);
    ExpireOldSessionsLocked(now);
    std::uint64_t id       = nextId_++;
    session->id            = id;
    session->ownerClientId = ownerClientId;
    session->lastUse       = now;
    sessions_.emplace(id, std::move(session));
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

void SessionManager::ExpireOldSessions() {
    auto now = std::chrono::steady_clock::now();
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
        s.totalPlanItems += kv.second->plan.size();
    }
    return s;
}

const std::string& SessionManager::GameSessionId() {
    // Generated once per DLL load. Cheap RNG; this isn't a security token,
    // just a way for the UI to detect "same game launch" vs "after restart".
    static const std::string id = []() -> std::string {
        std::random_device rd;
        std::mt19937_64 gen(rd());
        char buf[17];
        std::snprintf(buf, sizeof(buf), "%016llx",
                      static_cast<unsigned long long>(gen()));
        return std::string(buf);
    }();
    return id;
}

// FNV-1a 64-bit. Used for build-id derivation — fast, no external deps,
// good-enough collision resistance for cross-machine "same build?" checks.
static std::uint64_t Fnv1a64(const void* data, std::size_t n) {
    constexpr std::uint64_t kOffset = 14695981039346656037ull;
    constexpr std::uint64_t kPrime  = 1099511628211ull;
    const std::uint8_t* p = static_cast<const std::uint8_t*>(data);
    std::uint64_t h = kOffset;
    for (std::size_t i = 0; i < n; ++i) {
        h ^= static_cast<std::uint64_t>(p[i]);
        h *= kPrime;
    }
    return h;
}

namespace {

// What tells one version of a file from another without reading it.
struct FileStamp {
    std::uint64_t size      = 0;
    std::uint64_t lastWrite = 0;
};

// `Info` is any of the Win32 structures that carry a file's size and times.
template <typename Info>
FileStamp StampOf(const Info& info) {
    return {(static_cast<std::uint64_t>(info.nFileSizeHigh) << 32) | info.nFileSizeLow,
            (static_cast<std::uint64_t>(info.ftLastWriteTime.dwHighDateTime) << 32) |
                info.ftLastWriteTime.dwLowDateTime};
}

bool ReadFileStamp(const wchar_t* path, FileStamp& out) {
    WIN32_FILE_ATTRIBUTE_DATA info{};
    if (!::GetFileAttributesExW(path, GetFileExInfoStandard, &info)) return false;
    out = StampOf(info);
    return true;
}

std::string Hex16(std::uint64_t v) {
    char hex[17];
    std::snprintf(hex, sizeof(hex), "%016llx", static_cast<unsigned long long>(v));
    return hex;
}

}  // namespace

std::string ComputeGameBuildId(const wchar_t* moduleName) {
    // Resolve module → on-disk path → (size, write_time). FNV-1a over the
    // path+metadata triple gives us a stable per-build hash without paying
    // SHA256 cost.
    // When an explicit moduleName is requested and not loaded, return an empty
    // string so callers can fall through to a secondary module (e.g. legacy
    // mono.dll) before explicitly requesting the host EXE (nullptr).
    HMODULE mod = ::GetModuleHandleW(moduleName);
    if (mod == nullptr) {
        return {};
    }

    wchar_t pathBuf[MAX_PATH] = {};
    DWORD pathLen = (mod != nullptr)
        ? ::GetModuleFileNameW(mod, pathBuf, MAX_PATH)
        : 0u;

    FileStamp file;
    if (pathLen > 0 && pathLen < MAX_PATH) (void)ReadFileStamp(pathBuf, file);

    std::uint64_t h = Fnv1a64(pathBuf, static_cast<std::size_t>(pathLen) * sizeof(wchar_t));
    h ^= Fnv1a64(&file.size,      sizeof(file.size));
    h ^= Fnv1a64(&file.lastWrite, sizeof(file.lastWrite));
    return Hex16(h);
}

std::string ComputeManagedCodeId(const std::wstring& managedDir) {
    // A game can keep its scripts in assemblies of any name, next to an Assembly-CSharp.dll that its
    // patches never touch. A sum, because the order in which a folder is listed is up to the file system.
    WIN32_FIND_DATAW fd{};
    HANDLE find = ::FindFirstFileW((managedDir + L"\\*.dll").c_str(), &fd);
    if (find == INVALID_HANDLE_VALUE) return {};
    std::uint64_t sum = 0;
    do {
        const FileStamp file = StampOf(fd);
        sum += Fnv1a64(fd.cFileName, std::wcslen(fd.cFileName) * sizeof(wchar_t)) ^ Fnv1a64(&file, sizeof(file));
    } while (::FindNextFileW(find, &fd));
    ::FindClose(find);
    return Hex16(sum);
}

std::string ComputeModuleCodeId(const wchar_t* moduleName) {
    HMODULE mod = ::GetModuleHandleW(moduleName);
    wchar_t path[MAX_PATH] = {};
    if (mod == nullptr) return {};
    const DWORD length = ::GetModuleFileNameW(mod, path, MAX_PATH);
    FileStamp file;
    if (length == 0 || length >= MAX_PATH || !ReadFileStamp(path, file)) return {};
    return Hex16(Fnv1a64(&file, sizeof(file)));
}

std::string CapturedAtUtcNow() {
    // Use std::chrono for time acquisition; format via gmtime_s so we
    // don't pull in std::format (AOT/trim-friendly + matches the rest
    // of the codebase's printf-style formatting).
    using clock = std::chrono::system_clock;
    auto now = clock::now();
    std::time_t t = clock::to_time_t(now);
    std::tm tm{};
    gmtime_s(&tm, &t);
    char buf[32];
    std::snprintf(buf, sizeof(buf),
                  "%04d-%02d-%02dT%02d:%02d:%02dZ",
                  tm.tm_year + 1900, tm.tm_mon + 1, tm.tm_mday,
                  tm.tm_hour, tm.tm_min, tm.tm_sec);
    return std::string(buf);
}

}  // namespace Discrete::Snapshot
