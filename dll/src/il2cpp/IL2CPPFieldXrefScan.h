// IL2CPPFieldXrefScan.h — the pure scan kernels behind IL2CPPFieldXref,
// implemented in Rust (dll/rust/src/xref; regression driver
// tools/r2-diff/xref_dump.cpp).
//
// Everything that talks to the IL2CPP runtime (resolver, domain + thread attach,
// class / method / field enumeration, static data, method index, logging) stays
// in IL2CPPFieldXref.cpp; these functions only read GameAssembly.dll code through
// the SEH read shim (RustCore::SafeReadShim over Memory::SafeReadBytes) and return
// raw candidates in scan order. Kind filtering, method attribution and the
// `limit` cut-off are applied by the caller, in that order.
//
// `cancelled`, when non-null, receives whether cooperative cancellation stopped
// the scan early; `truncated` whether candidates are missing because memory ran
// out.
//
// x64 only (IL2CPP backend).

#pragma once

#include <cstddef>
#include <cstdint>
#include <vector>

namespace Discrete::IL2CPP::XrefScan {

// An executable section of the mapped module (absolute VA + VirtualSize).
struct ExecSection {
    std::uintptr_t va;
    std::size_t    size;
};

// Direct static path. One single-hop RIP-relative candidate whose absolute target
// equals the requested address: `ip` is the instruction start, `opcode` the
// primary opcode (0x8B MOV r,m / 0x8D LEA = read; 0x89 MOV m,r = write).
struct RipCandidate {
    std::uintptr_t ip;
    std::uint8_t   opcode;
};

// Scans every section in order (1 MiB chunks + 16-byte overlap; an unreadable
// chunk skips 4 KiB) for REX? + {8B,8D,89} + ModRM(mod=00,rm=101) + disp32
// whose RIP-relative target == `target`. Returns ALL candidates, in scan order
// (the caller stops at its own limit).
std::vector<RipCandidate> ScanRipRelative(const std::vector<ExecSection>& sections,
                                          std::uintptr_t target,
                                          bool* cancelled = nullptr,
                                          bool* truncated = nullptr);

// The real instruction start of a ScanRipRelative candidate. The scan knows no
// instruction boundaries, so a 0x40..0x4F byte that ends the previous
// instruction reads as a REX prefix and puts `ip` one byte early. Decodes
// linearly from the start of the function holding `ip` (its .pdata entry, else
// `functionStart`) and returns `ip` or `ip + 1`; `ip` when that cannot be told.
std::uintptr_t ResolveRipHitStart(std::uintptr_t ip, std::uintptr_t functionStart);

// Instance path. One method body to decode: [start, start + len), len already
// clamped by the caller (next method, 8 KiB cap, section end) and > 0.
struct MethodRange {
    std::uintptr_t start;
    std::size_t    len;
};

// One `[gpr + fieldOffset]` memory-operand access (base not RIP/RSP/RBP, no
// index, displacement present). `method` indexes the input vector, `ip` is the
// instruction start, `write` is the operand's write action (LEA = read).
struct InstanceHit {
    std::size_t    method;
    std::uintptr_t ip;
    bool           write;
};

// Linear-decodes each range (stops at the first 0xCC or decode failure; an
// unreadable range is skipped) and returns every matching operand, in order:
// method by method, instruction by instruction, operand by operand. An
// instruction with two matching operands yields two hits (the caller dedups by
// IP after its limit cut-off).
std::vector<InstanceHit> ScanInstanceAccesses(const std::vector<MethodRange>& methods,
                                              std::size_t fieldOffset,
                                              bool* cancelled = nullptr,
                                              bool* truncated = nullptr);

}  // namespace Discrete::IL2CPP::XrefScan
