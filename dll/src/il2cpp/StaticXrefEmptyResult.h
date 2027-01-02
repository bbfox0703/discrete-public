// StaticXrefEmptyResult.h — what a static-field reference scan that lists nothing
// tells the user.
//
// "No rows" has several meanings: the field is unused, the code using it has not
// run and is invisible, the accesses are all of the other kind, or the scan could
// not run. They call for different actions, so each gets its own text. Pure, so the
// decision is tested without a runtime.
#pragma once

#include <cstddef>
#include <cstdint>
#include <string>

namespace Discrete::IL2CPP {

struct EmptyXrefFacts {
    bool          hasStorage       = false;  // the class has a static_fields block
    bool          storageInModule  = false;  // code can name the field's address directly
    bool          foundOtherKind   = false;  // accesses exist, but the kind filter dropped them
    bool          openGeneric      = false;  // type parameters are not filled in
    bool          chainRan         = false;  // offsetof(Il2CppClass, static_fields) is known
    bool          classHasTokens   = false;  // the class was found in the runtime's types[]
    bool          sawTokenSlot     = false;  // a slot of the class still holds its token
    std::uint32_t metadataVersion  = 0;      // 0 = the metadata file could not be read
};

enum class EmptyXref {
    Answered,         // nothing to add: the empty list is the answer
    NotReady,         // error: offsetof(static_fields) was not found
    OpenGeneric,      // error: the question has no answer for this class
    LayoutUnknown,    // note: not even in this class, which has storage
    AllCodeScanned,   // note: code that has not run was covered too
    OnlyRunCode,      // note: code that has not run is invisible
    CoverageUnknown,  // note: cannot tell which of the two applies
};

constexpr EmptyXref ClassifyEmptyStaticXref(const EmptyXrefFacts& f) noexcept {
    if (f.foundOtherKind || (f.hasStorage && f.storageInModule)) return EmptyXref::Answered;
    if (f.openGeneric && !f.hasStorage) return EmptyXref::OpenGeneric;
    if (!f.chainRan) return f.hasStorage ? EmptyXref::LayoutUnknown : EmptyXref::NotReady;
    if (!f.classHasTokens) return EmptyXref::OnlyRunCode;
    // Slots hold tokens from metadata v27 on. A token seen in a slot proves it when
    // the file cannot be read; no token proves nothing, since every slot of the class
    // may be initialised already.
    if (f.sawTokenSlot || f.metadataVersion >= 27) return EmptyXref::AllCodeScanned;
    return f.metadataVersion == 0 ? EmptyXref::CoverageUnknown : EmptyXref::OnlyRunCode;
}

constexpr bool IsError(EmptyXref e) noexcept {
    return e == EmptyXref::NotReady || e == EmptyXref::OpenGeneric;
}

// Shown as is in the UI banner. Empty for Answered.
constexpr const char* EmptyXrefText(EmptyXref e) noexcept {
    switch (e) {
        case EmptyXref::Answered: return "";
        case EmptyXref::NotReady:
            return "The scan could not run: where this game keeps a class's static fields is "
                   "not known yet. If the game is still starting, let it finish loading, then "
                   "re-scan.";
        case EmptyXref::OpenGeneric:
            return "This generic class has no static fields of its own: its type parameters "
                   "are not filled in, and the game's code uses the filled-in classes.";
        case EmptyXref::LayoutUnknown:
            return "The scan could not follow references through the class: this game's "
                   "class layout was not recognised.";
        case EmptyXref::AllCodeScanned:
            return "No matches found. The scan covers the methods of this assembly, including "
                   "code that hasn't run yet. The field may be unused here, used from another "
                   "assembly, or accessed in a way the IL2CPP scanner doesn't recognise.";
        case EmptyXref::OnlyRunCode:
            return "No matches found. On this game the scan only sees code that has already "
                   "run: play the relevant game content first, then re-scan. References from "
                   "other assemblies are not listed.";
        case EmptyXref::CoverageUnknown:
            return "No matches found. The field may be unused here, used from another assembly, "
                   "or used by code that hasn't run yet.";
    }
    return "";
}

// Accesses that are really there but have no row, with rows beside them or without.
// Code shared by generic methods belongs to no method the runtime names, so leaving
// them out in silence would pass a partial list off as all of it. Empty for 0.
inline std::string UnlistedAccessesText(std::size_t count) {
    if (count == 0) return {};
    return std::to_string(count) +
           (count == 1 ? " access is not listed: it is" : " accesses are not listed: they are") +
           " in code that belongs to no method of this assembly, such as the shared code of "
           "generic methods, or to another assembly.";
}

}  // namespace Discrete::IL2CPP
