// CodeGenModulesFinder.h — Phase D step 4. Offline counterpart to the
// runtime IL2CPP method-pointer lookup path (`Il2CppCodeRegistration::
// codeGenModules`).
//
// Why we scan for codeGenModules directly (instead of locating
// Il2CppCodeRegistration first): the CodeRegistration struct has
// significant per-version layout drift (different fields appearing /
// disappearing across v22 / v24.2 / v24.5 / v27.1 / v29.1 — see
// vendor/Il2CppDumper/Il2Cpp/Il2CppClass.cs:5-66 for the [Version]
// attributes). Trying to validate that whole shape requires a
// per-version validator.
//
// `codeGenModules`, by contrast, is a uniform structure across every
// version that has it (Min=24.2 onwards):
//
//   codeGenModules: ptr → array of `Il2CppCodeGenModule*`
//     each `Il2CppCodeGenModule`:
//       0x00  ptr   moduleName              (always — first field)
//       0x08  u32   methodPointerCount      (+ 4-byte alignment pad on x64)
//       0x10  ptr   methodPointers          (array of native func ptrs)
//       0x18+ ... version-variable tail (adjustorThunks etc.)
//
// A `moduleName` that ends in ".dll" is a strong signal: it starts a run of
// 8-byte aligned pointers in the data sections. The other entries need only
// a text name, because the toolchain also emits modules that are no assembly
// file (`__Generated`). Code registration stores the entry count in front of
// its pointer to the array; where that pointer is found, the count decides
// the length. We expose each module's name + methodPointers RVA + count.
//
// Limitations (this v0.1):
//   * Pre-v24.2 (R-Type Dimensions! v24.0) has NO codeGenModules —
//     it uses the flat `methodPointers` on CodeRegistration directly.
//     That code path is TBD; the finder returns std::nullopt for
//     v24.0 / v24.1 targets.
//   * x64 only (8-byte pointers). x86 IL2CPP support TBD.

#pragma once

#include "PEParser.h"

#include <cstddef>
#include <cstdint>
#include <optional>
#include <string>
#include <vector>

namespace Discrete::Phase_D::CodeGenModules {

struct Module {
    std::string   name;                    // "Assembly-CSharp.dll" etc.
    std::uint64_t modulePtrVa     = 0;     // VA of the Il2CppCodeGenModule struct
    std::uint64_t modulePtrRva    = 0;     // RVA of the same
    std::uint64_t methodPointersVa  = 0;   // VA of methodPointers[]
    std::uint64_t methodPointersRva = 0;
    std::uint64_t methodCount       = 0;
};

struct Found {
    std::uint64_t        arrayRva      = 0;    // RVA of the codeGenModules pointer-array itself
    std::uint64_t        arrayVa       = 0;
    std::size_t          moduleCount   = 0;    // non-null Il2CppCodeGenModule* entries
    std::size_t          arraySlots    = 0;    // Total array slots (incl. intermediate nulls)
    std::vector<Module>  modules;
    std::string          sectionName;          // section the array lived in
};

// Scan the PE for the `codeGenModules` array. Returns the modules
// list (each with its native methodPointers RVA and count). `errOut`
// (optional) receives a one-line note on failure.
//
// `minModules` / `maxModules` (default 2 / 1024) bound the contiguous-
// pointer run search — real games have at least mscorlib + Assembly-
// CSharp (≥2 modules), and even Songs of Silence's 250-assembly game
// stays well under 1024.
std::optional<Found> FindOffline(const std::uint8_t* bytes,
                                  std::size_t          size,
                                  const PE::Image&     img,
                                  std::size_t          minModules = 2,
                                  std::size_t          maxModules = 1024,
                                  std::string*         errOut    = nullptr);

}  // namespace Discrete::Phase_D::CodeGenModules
