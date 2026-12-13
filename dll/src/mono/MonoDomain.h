// MonoDomain.h — root domain access + assembly enumeration.
#pragma once

#include "MonoTypes.h"

#include <string>
#include <unordered_map>
#include <vector>

namespace Discrete::Mono {

struct AssemblyEntry {
    std::string name;   // e.g. "Assembly-CSharp"
    std::string path;   // full disk path of the assembly file (utf-8); empty if unknown
    MonoImage*  image;  // owning image — kept for later phases
};

// Returns Mono's root AppDomain pointer, or nullptr if mono module / exports
// are not yet available.
MonoDomain* GetRootDomain();

// Enumerates every assembly currently loaded by the Mono runtime.
// Internally attaches the calling thread to Mono via ThreadAttachGuard.
// Returns empty vector if the runtime is not ready.
std::vector<AssemblyEntry> EnumerateAssemblies();

// Looks up an assembly's MonoImage* by its short name (e.g. "Assembly-CSharp").
// Returns nullptr if not loaded, or once the runtime has faulted. Answers from a
// process-wide map; a name the map lacks re-walks the domain (mono_assembly_foreach
// + thread attach) at most once per second, because walking it from the pipe
// worker thread over and over races the main-thread BDWGC GC and can freeze the
// game. An assembly loaded after the last walk is therefore found up to a second late.
MonoImage* FindImageByName(const std::string& assemblyName);

// The short-name → MonoImage* map FindImageByName answers from, walked again
// first when the last walk is a second old. Names are unique per runtime; the
// first image wins on the (theoretical) duplicate. Empty once the runtime has
// faulted.
std::unordered_map<std::string, MonoImage*> BuildImageMap();

}  // namespace Discrete::Mono
