// BackendDetector.h — sniff Unity backend (Mono / IL2CPP) and extract engine
// metadata (Unity version, IL2CPP global-metadata.dat version) from the host
// process. Used to populate the `handshake` pipe response.
#pragma once

#include <cstdint>
#include <optional>
#include <string>

namespace Discrete::BackendDetector {

enum class Backend : int {
    Unknown = 0,
    Mono    = 1,
    IL2CPP  = 2,
};

struct DetectionResult {
    Backend                       backend = Backend::Unknown;
    std::wstring                  monoModuleName;   // populated when backend == Mono
    std::wstring                  gameModule;       // base name of host exe
    std::wstring                  gameDataDir;      // <gameModule without .exe>_Data
    std::optional<std::string>    unityVersion;     // e.g. "2020.3.30f1"
    std::optional<std::uint32_t>  metadataVersion;  // IL2CPP global-metadata.dat version
};

// Full detection: backend, game data folder and engine versions. Reads files and
// writes a log line on every call.
DetectionResult Detect();

// The backend whose runtime module is loaded right now. Module lookups and
// nothing else, so it is fit for polling. `monoModuleName`, when given, receives
// the runtime's module name for Backend::Mono.
Backend ProbeBackend(std::wstring* monoModuleName = nullptr);

const char* BackendName(Backend b) noexcept;

}  // namespace Discrete::BackendDetector
