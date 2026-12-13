// IL2CPPDomain.cpp — implementation.

#include "IL2CPPDomain.h"

#include "../shared/Logger.h"
#include "../shared/MagicStrings.h"
#include "../shared/RefreshingNameMap.h"
#include "../shared/RuntimeHealth.h"
#include "../shared/SehFilter.h"
#include "IL2CPPResolver.h"
#include "IL2CPPThreadAttach.h"

#include <windows.h>

#include <mutex>

namespace Discrete::IL2CPP {

namespace {

std::mutex g_enumMutex;
const char* SafeStr(const char* s) { return s ? s : ""; }

// Short name → image for the life of the process. IL2CPP creates an image for every
// assembly in the metadata and never frees one, so an image found once stays valid; a
// game restart is a new process and a new map.
constexpr std::uint64_t kImageMapRefreshMs = 1000;
Shared::RefreshingNameMap<const Il2CppImage*> g_imageMap{kImageMapRefreshMs};

// The domain's assemblies into `map`; false when the read returned none, so a refused
// read does not empty the map.
bool ReadImageMap(std::unordered_map<std::string, const Il2CppImage*>& map) {
    auto all = EnumerateAssemblies();
    map.reserve(all.size());
    for (auto& a : all) {
        if (a.image != nullptr) map.emplace(a.name, a.image);
    }
    return !map.empty();
}

#pragma warning(push)
#pragma warning(disable: 4509)  // SEH used in function with object unwinding
const Il2CppAssembly** SehGetAssemblies(fn_domain_get_assemblies fn,
                                        Il2CppDomain* d, std::size_t* sz) {
    __try { return fn(d, sz); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("il2cpp_domain_get_assemblies", GetExceptionCode());
        return nullptr;
    }
}
Il2CppDomain* SehDomainGet(fn_domain_get fn) {
    __try { return fn(); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const Il2CppImage* SehAssemblyImage(fn_assembly_get_image fn, const Il2CppAssembly* a) {
    __try { return fn(a); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const char* SehImageString(fn_image_get_name fn, const Il2CppImage* img) {
    __try { return fn(img); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
#pragma warning(pop)

}  // namespace

Il2CppDomain* GetDomain() {
    const auto& r = GetResolver();
    if (!r.resolved || r.domain_get == nullptr) return nullptr;
    return SehDomainGet(r.domain_get);
}

std::vector<AssemblyEntry> EnumerateAssemblies() {
    std::vector<AssemblyEntry> out;
    const auto& r = GetResolver();
    if (!r.resolved || r.domain_get_assemblies == nullptr || r.assembly_get_image == nullptr) {
        Discrete::Log::Write(MagicStrings::LogCategoryWalk,
            "IL2CPP::EnumerateAssemblies: resolver not ready");
        return out;
    }

    Il2CppDomain* domain = GetDomain();
    if (domain == nullptr) {
        Discrete::Log::Write(MagicStrings::LogCategoryWalk,
            "IL2CPP::EnumerateAssemblies: no domain");
        return out;
    }

    std::lock_guard<std::mutex> lock(g_enumMutex);
    // Checked under the lock: the holder before us may be the one that faulted.
    if (RuntimeHealth::HasFaulted()) {
        Discrete::Log::Write(MagicStrings::LogCategoryWalk,
            "EnumerateAssemblies: refused, " + RuntimeHealth::FormatReason());
        return out;
    }
    ThreadAttachGuard guard(domain);
    if (!guard.Attached()) {
        Discrete::Log::Write(MagicStrings::LogCategoryWalk,
            "IL2CPP::EnumerateAssemblies: il2cpp_thread_attach failed");
        return out;
    }

    std::size_t count = 0;
    const Il2CppAssembly** arr = SehGetAssemblies(r.domain_get_assemblies, domain, &count);
    if (arr == nullptr || count == 0) {
        Discrete::Log::Write(MagicStrings::LogCategoryWalk,
            "IL2CPP::EnumerateAssemblies: domain_get_assemblies returned empty");
        return out;
    }

    out.reserve(count);
    for (std::size_t i = 0; i < count; ++i) {
        const Il2CppAssembly* a = arr[i];
        if (a == nullptr) continue;
        AssemblyEntry e{};
        e.image = SehAssemblyImage(r.assembly_get_image, a);
        if (e.image != nullptr && r.image_get_name != nullptr) {
            e.name = SafeStr(SehImageString(r.image_get_name, e.image));
            // IL2CPP returns "Assembly-CSharp.dll" but Mono returns "Assembly-CSharp".
            // Strip the trailing ".dll" so the UI / pipe args stay backend-agnostic.
            if (e.name.size() > 4 &&
                e.name.compare(e.name.size() - 4, 4, ".dll") == 0) {
                e.name.resize(e.name.size() - 4);
            }
        }
        if (e.image != nullptr && r.image_get_filename != nullptr) {
            e.path = SafeStr(SehImageString(r.image_get_filename, e.image));
        }
        out.push_back(std::move(e));
    }

    char line[128];
    ::_snprintf_s(line, sizeof(line), _TRUNCATE,
                  "IL2CPP::EnumerateAssemblies: %zu assemblies", out.size());
    Discrete::Log::Write(MagicStrings::LogCategoryWalk, line);
    return out;
}

const Il2CppImage* FindImageByName(const std::string& assemblyName) {
    if (assemblyName.empty() || RuntimeHealth::HasFaulted()) return nullptr;
    return g_imageMap.Find(assemblyName, ::GetTickCount64(), ReadImageMap);
}

std::unordered_map<std::string, const Il2CppImage*> BuildImageMap() {
    if (RuntimeHealth::HasFaulted()) return {};
    return g_imageMap.Snapshot(::GetTickCount64(), ReadImageMap);
}

}  // namespace Discrete::IL2CPP
