// IL2CPPLazyInitSlotScanner.h — lazy-init slot discovery.
//
// Why this exists
// ---------------
// ClassPointerScanner walks `.data`/`.rdata` for slots that currently hold the
// target `Il2CppClass*`. IL2CPP also emits a per-method lazy-init cache slot for
// each class a method needs; those stay NULL until the method first runs and
// `il2cpp_codegen_initialize_method` fills them.
//
// Live-decoded codegen pattern (SaGa F2R `<>c.<>9__0_X` accessor):
//
//     lea  rcx, [rip + SLOT_ADDR]               ; pass &SLOT to init
//     call il2cpp_codegen_initialize_method     ; fills SLOT with class ptr
//     ...                                       ; lock or [rsp], 0   (mem barrier)
//     mov  byte [rip + INIT_FLAG], 1            ; mark init done
//     mov  rcx, [rip + SLOT_ADDR]               ; read slot (now Il2CppClass*)
//     mov  rdx, [rcx + 0xB8]                    ; static_fields
//     mov  [rdx + FIELD_OFFSET], rax            ; field access
//
// What this scanner does
// ----------------------
// One-time `.text` walk that collects every `lea reg, [rip+disp32]`
// instruction immediately followed by a `call rel32` whose target lies
// inside GameAssembly.dll's executable region. Each match's `lea`
// target is recorded as a candidate lazy-init slot — the AOT code
// expects that slot to hold an `Il2CppClass*` after the init call
// returns.
//
// The field-xref scan reads each slot's current value and feeds the slots that
// hold the target class pointer to the chain detector. A slot whose method has
// not run yet holds no class pointer, so it cannot be attributed.
#pragma once

#include "IL2CPPTypes.h"  // forward decl of Il2CppClass / Il2CppType

#include <cstddef>
#include <cstdint>
#include <vector>

namespace Discrete::IL2CPP {

struct LazyInitSlot {
    /// Absolute VA of the `.data` / `.bss` slot the lea instruction pointed to.
    /// After `il2cpp_codegen_initialize_runtime_metadata` runs, this slot
    /// holds either an `Il2CppClass*` (kind=1), `Il2CppType*` (kind=2),
    /// `MethodInfo*` (kind=3/6), `FieldInfo*` (kind=4), or `Il2CppString*`
    /// (kind=5). Before init, the slot holds the encoded token (see
    /// `tokenAtScan` below).
    std::uintptr_t slotAddress = 0;

    /// IP of the matched `lea` instruction. Useful for cross-reference
    /// debugging.
    std::uintptr_t leaIP       = 0;

    /// IP of the matched `call` instruction (always 5 bytes after the
    /// lea's start: 7-byte lea + 0 padding).
    std::uintptr_t callIP      = 0;

    /// Resolved absolute target of the call. The IL2CPP runtime init
    /// function (typically `il2cpp_codegen_initialize_runtime_metadata`).
    /// All slots in a given session share the same callTarget; the
    /// scanner doesn't filter by it (the signature is sufficient).
    std::uintptr_t callTarget  = 0;

    /// Slot's value as observed at scan time, when its high 32 bits are zero and
    /// the low 32 bits look like a metadata-usage token. 0 when the slot was
    /// already initialised (holds a heap pointer) or held a non-token value.
    /// Diagnostic only: an index cannot be mapped to a class without a runtime
    /// table that newer metadata versions no longer have.
    ///
    /// Token encoding (standard IL2CPP `Il2CppMetadataUsage`):
    ///   bits 29-31: kind   (1=TypeInfo / 2=Il2CppType / 3=MethodDef /
    ///                       4=FieldInfo / 5=StringLiteral / 6=MethodRef)
    ///   bits 0-28:  index  (into the corresponding metadata table)
    std::uint32_t tokenAtScan = 0;
    /// Decoded kind from `tokenAtScan` (0 if no token was captured).
    std::uint8_t  tokenKind   = 0;
    /// Decoded index from `tokenAtScan` (0 if no token was captured). Whether it
    /// is 0- or 1-based depends on the IL2CPP version.
    std::uint32_t tokenIndex  = 0;
};

/// Walks GameAssembly.dll's `il2cpp` exec section for the canonical
/// IL2CPP class-init signature (`lea reg,[rip+SLOT]; call rel32;
/// lock or [rsp],0; mov byte [rip+FLAG],1`). For each match, captures
/// the slot address, the call IPs, and the slot's value at scan time.
///
/// Returns a deduplicated list of LazyInitSlots sorted by slotAddress.
///
/// Internally cached on first successful scan (throttled retry on
/// early failure) — subsequent calls are a lock-free `const&` return.
const std::vector<LazyInitSlot>& EnumerateLazyInitSlots();

}  // namespace Discrete::IL2CPP
