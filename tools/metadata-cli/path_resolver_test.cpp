// path_resolver_test.cpp — how a <spec> leads to a game's files, over a small
// install and a Steam library made in the temp folder. Never shipped.
//
// PathResolver.cpp is compiled into this file, with the registry value that
// names the Steam folder replaced: the library under test is not the user's.

#include <windows.h>

#include <cstdio>
#include <filesystem>
#include <fstream>
#include <string>

namespace {

std::wstring g_steamDir;

LSTATUS FakeRegGetValueW(HKEY, const wchar_t*, const wchar_t*, DWORD, DWORD*, void* data, DWORD* cb) {
    const DWORD need = static_cast<DWORD>((g_steamDir.size() + 1) * sizeof(wchar_t));
    if (data != nullptr) {
        if (*cb < need) return ERROR_MORE_DATA;
        ::memcpy(data, g_steamDir.c_str(), need);
    }
    *cb = need;
    return ERROR_SUCCESS;
}

}  // namespace

#define RegGetValueW FakeRegGetValueW
#include "PathResolver.cpp"
#undef RegGetValueW

namespace {

using namespace Discrete::CLI::PathResolve;

int g_checks = 0;
int g_failed = 0;

void Check(bool ok, const std::string& what) {
    ++g_checks;
    if (ok) return;
    ++g_failed;
    std::printf("FAIL: %s\n", what.c_str());
}

void Touch(const fs::path& p) {
    fs::create_directories(p.parent_path());
    std::ofstream(p) << 'x';
}

bool SameFile(const std::wstring& got, const fs::path& want) {
    std::error_code ec;
    return !got.empty() && fs::equivalent(got, want, ec);
}

void TestDirectorySpecs(const fs::path& tmp) {
    const fs::path root     = tmp / L"Some Game";
    const fs::path data     = root / L"Some Game_Data";
    const fs::path il2cpp   = data / L"il2cpp_data";
    const fs::path metadata = il2cpp / L"Metadata" / kMetadataLeaf;
    const fs::path assembly = root / kGameAssembly;
    Touch(metadata);
    Touch(assembly);

    auto finds = [&](const std::wstring& spec) {
        const std::string name = "'" + WideToUtf8(spec) + "' in " + WideToUtf8(fs::current_path().wstring());
        std::string err;
        auto md = Resolve(spec, Target::Metadata, &err);
        Check(md && SameFile(md->path, metadata) && SameFile(md->gameRoot, root), "metadata from " + name);
        auto ga = Resolve(spec, Target::GameAssembly, &err);
        Check(ga && SameFile(ga->path, assembly) && SameFile(ga->gameRoot, root), "GameAssembly from " + name);
        auto pair = ResolvePair(spec, &err);
        Check(pair && SameFile(pair->metadata, metadata) && SameFile(pair->gameAssembly, assembly),
              "the pair from " + name);
        auto both = ResolveMetadataWithBinary(spec, &err);
        Check(both && SameFile(both->metadata, metadata) && SameFile(both->gameAssembly, assembly),
              "metadata and binary from " + name);
    };

    for (const fs::path& dir : {root, data, il2cpp, metadata.parent_path()}) {
        for (const wchar_t* tail : {L"", L"\\", L"/", L"\\\\", L"\\."}) finds(dir.wstring() + tail);
        fs::current_path(dir);
        for (const wchar_t* spec : {L".", L".\\", L"./"}) finds(spec);
    }
    finds(L"..");       // from the Metadata folder
    finds(L"..\\");
    fs::current_path(root);
    finds(L"Some Game_Data\\");
    fs::current_path(tmp);

    const std::wstring drive = L"\\\\?\\" + tmp.root_path().wstring();
    Check(IsDir(NormalizeSpec(drive)), "the drive root " + WideToUtf8(drive) + " stays a directory");

    std::string err;
    Check(!Resolve(L"no such folder\\", Target::Metadata, &err) &&
              err == "no such file or directory: no such folder\\",
          "a missing folder is refused as it was typed, got: " + err);
}

void TestSteamFolders(const fs::path& tmp) {
    const fs::path common = tmp / L"Steam" / L"steamapps" / L"common";
    const std::size_t folders = kMaxChildDirs + 44;
    for (std::size_t i = 0; i < folders; ++i) fs::create_directories(common / (L"Game " + std::to_wstring(1000 + i)));
    Touch(common / L"Zero Game" / kGameAssembly);
    g_steamDir = (tmp / L"Steam").wstring();

    Check(EnumerateSteamGames().size() == folders + 1, "every folder of a large library is listed");
    std::string err;
    auto ga = Resolve(L"zero game", Target::GameAssembly, &err);
    Check(ga && SameFile(ga->path, common / L"Zero Game" / kGameAssembly), "the last folder is matched by name: " + err);
    Check(ChildDirs(common).size() == kMaxChildDirs, "the search below a spec stays capped");
}

}  // namespace

int main() {
    const fs::path start = fs::current_path();
    const fs::path tmp = fs::temp_directory_path() /
                         (L"path_resolver_test_" + std::to_wstring(::GetCurrentProcessId()));
    fs::create_directories(tmp);
    TestDirectorySpecs(tmp);
    TestSteamFolders(tmp);
    fs::current_path(start);
    std::error_code ec;
    fs::remove_all(tmp, ec);
    std::printf("path_resolver_test: %d/%d checks passed\n", g_checks - g_failed, g_checks);
    return g_failed == 0 ? 0 : 1;
}
