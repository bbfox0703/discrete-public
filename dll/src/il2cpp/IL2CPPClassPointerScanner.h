// IL2CPPClassPointerScanner.h — inverse class-pointer scan.
//
// Given an `Il2CppClass*` target, walk every data section of
// `GameAssembly.dll` looking for 8-byte slots whose stored value equals that
// pointer, or is a token the runtime will replace by it (MetadataUsageToken.h).
// Each hit is a "class pointer slot" — a `.data` / `.rdata` location holding a
// cached reference to the class, whether or not code using it has run yet.
//
// Why this exists
// ---------------
// static_fields is heap-allocated by the runtime, outside the
// `GameAssembly.dll` module image, and no machine instruction can
// RIP-relative-address a runtime address. What AOT code emits is a 2-hop
// indirection through the class pointer:
//
//     mov rax, [rip + CLASS_PTR_DISP32]      ; hop 1: load Il2CppClass* (from .data)
//     mov rax, [rax + STATIC_FIELDS_OFFSET]  ; hop 2: deref to static_fields
//     mov reg, [rax + FIELD_OFFSET]          ; hop 3: read field
//
// The `Il2CppClass*` IS RIP-addressable because it lives in `.data` /
// `.rdata`. This scanner finds every `.data` slot holding the target
// pointer; the chain detector's forward trace then scans `.text` for
// RIP-relative loads of those slots and verifies the trailing
// dereference chain. It reads the live mapped module rather than the PE on
// disk, so runtime-patched cells are seen too.
//
// A class pointer can sit in MULTIPLE `.data` slots — IL2CPP emits a
// per-translation-unit class cache, so a class touched from N
// compilation units lands in N storage slots. The chain detector
// scans for refs to ALL of them.
#pragma once

#include "IL2CPPTypes.h"

#include <cstdint>
#include <vector>

namespace Discrete::IL2CPP {

struct ClassPointerSlot {
    /// Absolute VA of the 8-byte slot holding the class pointer or its token.
    std::uintptr_t address;
    /// Absolute VA of the containing section's start (for debug).
    std::uintptr_t sectionVa;
    /// The slot still holds a token: no code using it has run yet.
    bool           holdsToken;
};

/// Walks GameAssembly.dll's non-executable data sections looking for
/// every 8-byte aligned qword whose value equals `(uintptr_t)targetClass` or one
/// of `typeInfoTokens` (TypeInfoTokensOf; the slots of a class are read once, so
/// one that is filled in during the walk matches either way).
/// Returns 0-N slots — empty result usually means GameAssembly.dll isn't
/// loaded or the class isn't referenced from anywhere in compiled code
/// (rare; even pure-data classes are referenced by metadata tables).
std::vector<ClassPointerSlot> EnumerateClassPointerSlots(
    Il2CppClass* targetClass, const std::vector<std::uint64_t>& typeInfoTokens);

/// The tokens that stand for `klass` in a slot not initialised yet, sorted. Empty
/// when the runtime's types[] array cannot be found or read.
std::vector<std::uint64_t> TypeInfoTokensOf(Il2CppClass* klass);

}  // namespace Discrete::IL2CPP
