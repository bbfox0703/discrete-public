// IL2CPPDomain.h — domain access + assembly enumeration for IL2CPP.
#pragma once

#include "IL2CPPTypes.h"

#include <string>
#include <unordered_map>
#include <vector>

namespace Discrete::IL2CPP {

struct AssemblyEntry {
    std::string         name;       // e.g. "Assembly-CSharp"
    std::string         path;       // empty if image_get_filename unavailable
    const Il2CppImage*  image;
};

Il2CppDomain* GetDomain();
std::vector<AssemblyEntry> EnumerateAssemblies();

// An assembly's image by its short name (e.g. "Assembly-CSharp"), or nullptr when
// none is loaded or the runtime has faulted. Answers from a process-wide map; a
// name the map lacks reads the domain's assemblies again at most once a second.
const Il2CppImage* FindImageByName(const std::string& assemblyName);

// The short-name → image map FindImageByName answers from, read again first when
// the last read is a second old. Empty once the runtime has faulted.
std::unordered_map<std::string, const Il2CppImage*> BuildImageMap();

}  // namespace Discrete::IL2CPP
