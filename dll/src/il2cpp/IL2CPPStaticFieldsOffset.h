// IL2CPPStaticFieldsOffset.h — offsetof(Il2CppClass, static_fields) discovery.
//
// Runtime-version-independent discovery of `offsetof(Il2CppClass,
// static_fields)`. IL2CPP stores per-class static storage as a `void*`
// member somewhere in the `Il2CppClass` struct, but the offset of that
// member differs across IL2CPP versions (v24 / v27 / v29 / v31 /
// v35-v39 each shift it around as fields are added / reordered).
//
// Rather than hardcode the offset per version (which would need
// recompiles whenever Unity ships a new IL2CPP layout), this helper
// auto-discovers it at runtime:
//
//   0. A caller that already has a class with static storage passes it, and
//      steps 1-2 are skipped
//   1. Walk every assembly's class list, mscorlib first: the runtime itself
//      sets up String and its neighbours before any game code runs
//   2. Find the first class where `il2cpp_class_get_static_data()`
//      returns a non-null pointer (= class has at least one static
//      field AND is already runtime-initialised)
//   3. Linear-scan the first 1024 bytes of that class's struct,
//      8-byte aligned, looking for the returned pointer value as a
//      stored qword
//   4. The byte offset of the match IS `offsetof(static_fields)`
//
// The chain detector needs this offset to recognise the second hop of the
// IL2CPP static-field access pattern:
//
//     mov rax, [rip + CLASS_PTR_DISP32]            ; hop 1: load Il2CppClass*
//     mov rax, [rax + STATIC_FIELDS_OFFSET]        ; hop 2: deref to static block
//     mov reg, [rax + FIELD_OFFSET]                ; hop 3: read field
//
// without the offset constant, hop 2 cannot be distinguished from any
// other class-pointer dereference (e.g. parent-class access, vtable
// indirection, interface dispatch).
//
// Latched on success: the caller that succeeds pays the discovery cost, every
// later call is an atomic load. A failure is retried, throttled. Thread-safe.
#pragma once

#include "IL2CPPTypes.h"

#include <cstddef>

namespace Discrete::IL2CPP {

/// Returns the byte offset of `static_fields` within `Il2CppClass`.
/// `known` is any class the caller is working on; when it has static storage the
/// offset is read from it, however early in the game's start-up that is.
/// Returns 0 when discovery fails (resolver unbound, no class with
/// non-null static storage in the first 1024 probed classes, or
/// pointer not found in scan window). Treat 0 as "chain detection
/// unavailable"; the answer can change once the game has set up a class.
std::size_t GetStaticFieldsOffsetInClass(Il2CppClass* known = nullptr);

}  // namespace Discrete::IL2CPP
