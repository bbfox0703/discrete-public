// il2cpp_runtime_test.cpp — the IL2CPP backend against games' own runtimes, started outside the game.
//
// A GameAssembly.dll runs its runtime without Unity once il2cpp_set_data_dir names the folder holding its
// metadata and il2cpp_init starts it. tools/verify/il2cpp_runtime_samples.py unpacks such a folder per game under
// out/il2cpp-runtime-samples/, with a sample.json of what the runtime reported when the sample was recorded. A
// runtime cannot be stopped and another started in its place, so each sample runs in a child process of this
// test executable.

#include "il2cpp_runtime_test.h"

#include "IL2CPPClassPointerScanner.h"
#include "IL2CPPDomain.h"
#include "IL2CPPMetadataRegistration.h"
#include "IL2CPPMethodInvoker.h"
#include "IL2CPPResolver.h"
#include "IL2CPPStaticFieldsOffset.h"
#include "Memory.h"
#include "MetadataUsageToken.h"
#include "RuntimeHealth.h"

#include <nlohmann/json.hpp>
#include <windows.h>

#include <cstdio>
#include <fstream>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

namespace {

namespace IL2CPP = Discrete::IL2CPP;

constexpr int kChildOtherArchitecture = 3;
constexpr DWORD kChildTimeoutMs = 180000;

int g_childChecks = 0;
int g_childFailures = 0;

#define CHILD_CHECK(cond)                                                                     \
    do {                                                                                      \
        ++g_childChecks;                                                                      \
        if (!(cond)) {                                                                        \
            ++g_childFailures;                                                                \
            std::fprintf(stderr, "  FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);            \
        }                                                                                     \
    } while (0)

using StartFn = int (*)(const char*);
using DataDirFn = void (*)(const char*);

bool EndsWithDll(const std::string& s) {
    return s.size() >= 4 && s.compare(s.size() - 4, 4, ".dll") == 0;
}

void CheckImageLookups(const std::vector<std::string>& required, std::size_t expectedAssemblies) {
    CHILD_CHECK(IL2CPP::IsResolved());

    const auto all = IL2CPP::EnumerateAssemblies();
    CHILD_CHECK(all.size() == expectedAssemblies);
    std::unordered_map<std::string, const IL2CPP::Il2CppImage*> first;
    for (const auto& a : all) {
        CHILD_CHECK(!a.name.empty());
        CHILD_CHECK(!EndsWithDll(a.name));
        CHILD_CHECK(a.image != nullptr);
        first.emplace(a.name, a.image);
    }
    for (const auto& name : required) CHILD_CHECK(first.count(name) == 1);
    if (first.count(required.front()) == 0) return;

    // Every name the domain reports finds the image the domain reports for it.
    int wrong = 0;
    for (const auto& [name, image] : first) {
        if (IL2CPP::FindImageByName(name) != image) ++wrong;
    }
    CHILD_CHECK(wrong == 0);

    const auto map = IL2CPP::BuildImageMap();
    CHILD_CHECK(map == first);

    CHILD_CHECK(IL2CPP::FindImageByName("Discrete.NoSuchAssembly") == nullptr);
    CHILD_CHECK(IL2CPP::FindImageByName("") == nullptr);
    // A name with the ".dll" the runtime reports is not a short name.
    CHILD_CHECK(IL2CPP::FindImageByName(required.front() + ".dll") == nullptr);

    // Lookups from several threads at once agree with the domain.
    std::atomic<int> threadWrong{0};
    std::vector<std::thread> threads;
    for (int t = 0; t < 4; ++t) {
        threads.emplace_back([&] {
            for (const auto& [name, image] : first) {
                if (IL2CPP::FindImageByName(name) != image) threadWrong.fetch_add(1);
            }
        });
    }
    for (auto& t : threads) t.join();
    CHILD_CHECK(threadWrong.load() == 0);

    // A faulted runtime answers nothing, from the map or the domain; the map comes back once it is healthy.
    const auto* known = first.at(required.front());
    Discrete::RuntimeHealth::MarkRuntimeFault("il2cpp_runtime_test", EXCEPTION_ACCESS_VIOLATION);
    CHILD_CHECK(IL2CPP::FindImageByName(required.front()) == nullptr);
    CHILD_CHECK(IL2CPP::BuildImageMap().empty());
    CHILD_CHECK(IL2CPP::EnumerateAssemblies().empty());
    Discrete::RuntimeHealth::ResetForTests();
    CHILD_CHECK(IL2CPP::FindImageByName(required.front()) == known);
}

// An instance method runs only on an object of its own class: a String is refused as `this`
// for a StringBuilder method, a pointer with no class is refused for any, and neither call
// reaches the runtime, which stays healthy.
void CheckCallMethodThis() {
    const auto& r = IL2CPP::GetResolver();
    const IL2CPP::Il2CppImage* corlib = IL2CPP::FindImageByName("mscorlib");
    CHILD_CHECK(corlib != nullptr && r.class_from_name != nullptr && r.string_new != nullptr);
    if (corlib == nullptr || r.class_from_name == nullptr || r.string_new == nullptr) return;
    IL2CPP::Il2CppClass* stringClass  = r.class_from_name(corlib, "System", "String");
    IL2CPP::Il2CppClass* builderClass = r.class_from_name(corlib, "System.Text", "StringBuilder");
    IL2CPP::Il2CppClass* objectClass  = r.class_from_name(corlib, "System", "Object");
    CHILD_CHECK(stringClass != nullptr && builderClass != nullptr && objectClass != nullptr);
    if (stringClass == nullptr || builderClass == nullptr || objectClass == nullptr) return;

    const auto text = reinterpret_cast<std::uintptr_t>(r.string_new("hello"));
    CHILD_CHECK(text != 0);
    if (text == 0) return;

    const auto own = IL2CPP::CallMethod(stringClass, "get_Length", "()", text, {});
    CHILD_CHECK(own.ok);
    CHILD_CHECK(own.ret.i64 == 5);
    // A method of a base class takes a derived object.
    const auto inherited = IL2CPP::CallMethod(objectClass, "GetHashCode", "()", text, {});
    CHILD_CHECK(inherited.ok);

    const auto other = IL2CPP::CallMethod(builderClass, "get_Length", "()", text, {});
    CHILD_CHECK(!other.ok);
    CHILD_CHECK(other.error == "instance_class_mismatch");

    std::uint64_t noObject[8] = {};
    const auto none = IL2CPP::CallMethod(stringClass, "get_Length", "()",
                                         reinterpret_cast<std::uintptr_t>(noObject), {});
    CHILD_CHECK(!none.ok);
    CHILD_CHECK(none.error == "instance_not_an_object");

    CHILD_CHECK(!Discrete::RuntimeHealth::HasFaulted());
}

// Every token computed for a class stands for that class and no other, as the runtime itself reads it,
// and code that has not run yet is found by it.
void CheckTypeInfoTokens(const std::string& assembly, std::int32_t metadataVersion) {
    const auto& r = IL2CPP::GetResolver();
    const auto types = IL2CPP::MetadataRegistration::TypesArray();
    CHILD_CHECK(types != nullptr);
    CHILD_CHECK(r.image_get_class_count != nullptr && r.image_get_class != nullptr &&
                r.class_from_il2cpp_type != nullptr);
    if (types == nullptr || r.image_get_class_count == nullptr || r.image_get_class == nullptr ||
        r.class_from_il2cpp_type == nullptr) return;

    int asked = 0, without = 0, wrong = 0, waiting = 0;
    for (const auto& name : {std::string("mscorlib"), assembly}) {
        const IL2CPP::Il2CppImage* image = IL2CPP::FindImageByName(name);
        CHILD_CHECK(image != nullptr);
        if (image == nullptr) return;
        const std::size_t count = r.image_get_class_count(image);
        for (std::size_t i = 1; i < count; i += count / 100 + 1) {
            auto* klass = const_cast<IL2CPP::Il2CppClass*>(r.image_get_class(image, i));
            if (klass == nullptr) continue;
            ++asked;
            const auto tokens = IL2CPP::TypeInfoTokensOf(klass);
            if (tokens.empty()) ++without;
            if (IL2CPP::EnumerateClassPointerSlots(klass, tokens).size() >
                IL2CPP::EnumerateClassPointerSlots(klass, {}).size()) ++waiting;
            for (const std::uint64_t token : tokens) {
                const auto decoded = IL2CPP::DecodeUsageToken(token);
                const auto* type = static_cast<const IL2CPP::Il2CppType*>(types[decoded.index]);
                if (decoded.kind != IL2CPP::kUsageKindTypeInfo || r.class_from_il2cpp_type(type) != klass) ++wrong;
            }
        }
    }
    CHILD_CHECK(asked > 100);
    CHILD_CHECK(without == 0);
    CHILD_CHECK(wrong == 0);
    // Before v27 a slot is empty until its code runs, and no token stands in it.
    CHILD_CHECK((waiting > 0) == (metadataVersion >= 27));

    // Any class works as the source of the offset, and the walk needs none.
    const std::size_t sfo = IL2CPP::GetStaticFieldsOffsetInClass();
    CHILD_CHECK(sfo != 0);

    IL2CPP::Il2CppClass* stringClass = r.class_from_name(IL2CPP::FindImageByName("mscorlib"), "System", "String");
    CHILD_CHECK(stringClass != nullptr);
    if (stringClass == nullptr) return;
    // The runtime has set String up by now, so its slot holds the class itself.
    CHILD_CHECK(!IL2CPP::EnumerateClassPointerSlots(stringClass, {}).empty());
    std::printf("  type tokens (metadata v%d): %d classes, %d of them in a slot no code has filled in; "
                "static_fields at 0x%zX\n", metadataVersion, asked, waiting, sfo);
}

}  // namespace

int RunIl2CppRuntimeChildMode(const char* folder) {
    ::SetErrorMode(SEM_NOGPFAULTERRORBOX | SEM_FAILCRITICALERRORS);
    char full[MAX_PATH] = {};
    if (::GetFullPathNameA(folder, MAX_PATH, full, nullptr) == 0) return 1;
    const std::string dir = full;

    // The folder first, so the runtime's own imports (baselib.dll) load from beside it.
    HMODULE ga = ::LoadLibraryExA((dir + "\\GameAssembly.dll").c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (ga == nullptr) {
        if (::GetLastError() == ERROR_BAD_EXE_FORMAT) return kChildOtherArchitecture;
        std::fprintf(stderr, "  FAIL: GameAssembly.dll in %s did not load (error %lu)\n", dir.c_str(),
                     ::GetLastError());
        return 1;
    }

    std::ifstream in(dir + "\\sample.json");
    const nlohmann::json sample = nlohmann::json::parse(in, nullptr, false);
    CHILD_CHECK(!sample.is_discarded());
    if (sample.is_discarded()) return 1;
    const auto required = sample.value("required", std::vector<std::string>{});
    const auto assemblies = sample.value("assemblies", std::size_t{0});
    CHILD_CHECK(!required.empty());

    auto setDataDir = reinterpret_cast<DataDirFn>(::GetProcAddress(ga, "il2cpp_set_data_dir"));
    auto init = reinterpret_cast<StartFn>(::GetProcAddress(ga, "il2cpp_init"));
    CHILD_CHECK(setDataDir != nullptr && init != nullptr);
    if (setDataDir == nullptr || init == nullptr || required.empty()) return 1;
    setDataDir((dir + "\\il2cpp_data").c_str());
    const int started = init("IL2CPP Root Domain");
    CHILD_CHECK(started != 0);

    if (started != 0) CheckImageLookups(required, assemblies);
    if (started != 0) CheckCallMethodThis();
    std::int32_t metadataHeader[2] = {};   // magic, version
    std::ifstream(dir + "\\il2cpp_data\\Metadata\\global-metadata.dat", std::ios::binary)
        .read(reinterpret_cast<char*>(metadataHeader), sizeof(metadataHeader));
    CHILD_CHECK(metadataHeader[1] >= 24);
    if (started != 0) CheckTypeInfoTokens(required.back(), metadataHeader[1]);

    std::printf("  IL2CPP runtime %s: %zu assemblies, %d checks, %d failed\n",
                sample.value("game", std::string{"?"}).c_str(), assemblies, g_childChecks, g_childFailures);
    std::fflush(stdout);
    std::fflush(stderr);
    // The runtime's shutdown is not under test, and it waits on threads the game would have stopped.
    ::TerminateProcess(::GetCurrentProcess(), g_childFailures == 0 ? 0 : 1);
    return 1;
}

void RunIl2CppRuntimeSampleTests(std::atomic<int>& checks, std::atomic<int>& failures) {
    const std::wstring root = std::wstring(L"" DISCRETE_REPO_ROOT) + L"\\out\\il2cpp-runtime-samples";
    WIN32_FIND_DATAW fd{};
    HANDLE find = ::FindFirstFileW((root + L"\\*").c_str(), &fd);
    if (find == INVALID_HANDLE_VALUE) {
        std::printf("  IL2CPP runtime samples: none unpacked, skipped\n");
        return;
    }
    wchar_t self[MAX_PATH] = {};
    ::GetModuleFileNameW(nullptr, self, MAX_PATH);
    int ran = 0, otherArch = 0;
    do {
        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0 || fd.cFileName[0] == L'.') continue;
        std::wstring cmd = std::wstring(L"\"") + self + L"\" il2cpp-runtime \"" + root + L"\\" + fd.cFileName + L"\"";
        STARTUPINFOW si{};
        si.cb = sizeof(si);
        si.dwFlags = STARTF_USESTDHANDLES;
        si.hStdInput = ::GetStdHandle(STD_INPUT_HANDLE);
        si.hStdOutput = ::GetStdHandle(STD_OUTPUT_HANDLE);
        si.hStdError = ::GetStdHandle(STD_ERROR_HANDLE);
        PROCESS_INFORMATION pi{};
        std::fflush(stdout);
        ++checks;
        if (!::CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, TRUE, 0, nullptr, nullptr, &si, &pi)) {
            ++failures;
            std::fprintf(stderr, "  FAIL: could not start the IL2CPP runtime child (error %lu)\n", ::GetLastError());
            continue;
        }
        DWORD code = 1;
        if (::WaitForSingleObject(pi.hProcess, kChildTimeoutMs) != WAIT_OBJECT_0) {
            ::TerminateProcess(pi.hProcess, 1);
            ::WaitForSingleObject(pi.hProcess, INFINITE);
            std::fprintf(stderr, "  FAIL: the IL2CPP runtime child timed out\n");
        } else {
            ::GetExitCodeProcess(pi.hProcess, &code);
        }
        ::CloseHandle(pi.hThread);
        ::CloseHandle(pi.hProcess);
        if (code == kChildOtherArchitecture) {
            --checks;
            ++otherArch;
            continue;
        }
        if (code != 0) {
            ++failures;
            std::fprintf(stderr, "  FAIL: IL2CPP runtime sample %ls (exit %lu)\n", fd.cFileName, code);
        }
        ++ran;
    } while (::FindNextFileW(find, &fd));
    ::FindClose(find);
    std::printf("  IL2CPP runtime samples: %d run, %d of the other architecture\n", ran, otherArch);
}
