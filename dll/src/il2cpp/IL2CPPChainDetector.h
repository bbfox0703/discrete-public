// IL2CPPChainDetector.h — class-pointer chain detector.
//
// Recognises the 2-hop class-pointer indirection IL2CPP AOT code uses
// when reading or writing a static field:
//
//     mov R1, [rip + CLASS_PTR_DISP32]      ; hop 1: load Il2CppClass*
//     mov R2, [R1 + STATIC_FIELDS_OFFSET]   ; hop 2: deref to static_fields
//     mov R3, [R2 + FIELD_OFFSET]           ; hop 3 READ
//   OR
//     mov [R2 + FIELD_OFFSET], R3           ; hop 3 WRITE
//   OR
//     lea R3, [R2 + FIELD_OFFSET]           ; hop 3 — take field address
//                                           ; (treated as READ; common
//                                           ; pattern for value-type
//                                           ; field access)
//   OR
//     cmp / addss / inc ... [R2 + FIELD_OFFSET] ; hop 3 — any other access,
//                                           ; WRITE when it changes the field
//
// Every hop 3 of a chain is a match of its own: a load and a later store of the field
// are a READ and a WRITE. One read-modify-write instruction is a WRITE.
//
// Why this exists
// ---------------
// A direct RIP-relative scan cannot see most IL2CPP static fields:
// `static_fields` is heap-allocated by the runtime, outside
// GameAssembly.dll, and no machine instruction can RIP-relative-address a
// runtime address. The `Il2CppClass*` IS in `.data` / `.rdata` and IS
// RIP-addressable, so this detector walks the 2-hop chain the compiler
// actually emits. See `docs/lessons-learned.md` on
// `static_fields` being runtime-heap-allocated.
//
// Register tracking caveats
// -------------------------
// * Follows the fall-through path in a straight line: code reached by a taken
//   branch or behind an unconditional jump is not part of the trace.
// * Sub-register aliasing (rax / eax / ax / al all share storage) is
//   handled by comparing registers in their 64-bit canonical form.
// * The forward trace caps at 32 instructions per candidate. Compilers insert
//   null and class-init checks between the hops. A CALL drops the volatile
//   registers, so a chain does not leak across one.
#pragma once

#include "IL2CPPClassPointerScanner.h"

#include <cstddef>
#include <cstdint>
#include <string>
#include <vector>

namespace Discrete::IL2CPP {

struct ChainMatch {
    /// IP of the chain's hop-3 instruction (the actual field read or write).
    std::uintptr_t hitIP = 0;
    /// IP of the chain's hop-1 instruction (the initial RIP-relative
    /// class-pointer load). Useful for cross-referencing class-init
    /// sequences.
    std::uintptr_t hopOneIP = 0;
    /// "read" or "write".
    std::string    refKind;
};

struct ChainScanStats {
    /// Total candidate hits — instructions matching the hop-1 pattern
    /// `mov reg, [rip+disp]` whose `disp` resolved into one of the
    /// supplied class-pointer slots.
    std::size_t hopOneCandidates = 0;
    /// Candidates that DID NOT find a hop-2 deref within the forward
    /// trace window. Means the class pointer was loaded for some
    /// reason other than static-field access (type comparison, vtable
    /// lookup, etc.).
    std::size_t chainBroken = 0;
    /// Field accesses found (= `result.size()`); one chain can hold several.
    std::size_t chainsEmitted = 0;
    /// Bytes scanned across all executable sections.
    std::size_t bytesScanned = 0;
    /// SafeReadBytes failures (AC-stripped pages).
    std::size_t failedReads = 0;
};

/// Scan GameAssembly.dll's executable sections for IL2CPP static-field
/// access chains targeting any of `classPointerSlots` followed by the
/// 2-hop deref through `staticFieldsOffset` + `targetFieldOffset`.
///
/// Returns 0-N matches. Caps internally at `matchLimit`. The `stats`
/// out-param (optional) reports diagnostic counters for the log line.
/// When `cancelled` is non-null, receives true iff cooperative cancellation
/// stopped the scan early. When `truncated` is non-null, receives true iff more
/// chains may exist than were returned: the scan stopped at `matchLimit`, or
/// memory ran out.
std::vector<ChainMatch> DetectFieldAccessChains(
    const std::vector<ClassPointerSlot>& classPointerSlots,
    std::size_t                          staticFieldsOffset,
    std::size_t                          targetFieldOffset,
    std::size_t                          matchLimit,
    ChainScanStats*                      stats,
    bool*                                cancelled = nullptr,
    bool*                                truncated = nullptr);

}  // namespace Discrete::IL2CPP
