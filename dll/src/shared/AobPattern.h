// AobPattern.h — minimal x86 length disassembler + AOB pattern builder. Walks a
// caller-owned copy of some code bytes instruction by instruction and emits a
// Cheat-Engine-style AOB pattern string in which every operand that moves with
// the code or between runs is wildcarded: rel8/rel32 branch immediates,
// RIP-relative disp32 fields (64-bit) and absolute addresses (32-bit).
//
// A full disassembler is not pulled in: for method prologues the instruction
// subset to recognise is small (PUSH/POP, MOV with stack offsets, SUB/ADD RSP,
// LEA, CALL/JMP/Jcc). Conservative wildcarding is the invariant: when the
// decoder hits an opcode it doesn't recognise, it emits the remaining bytes as
// literal hex (no wildcards). False negatives (less wildcarding) make the AOB
// more brittle across game patches; users regenerate. False positives
// (over-wildcarding) match multiple regions in the binary and produce ambiguous
// symbols.
#pragma once

#include <cstddef>
#include <cstdint>
#include <cstring>
#include <string>
#include <vector>

namespace Discrete::Aob {

struct PatternResult {
    std::string         pattern;        // "48 89 5C 24 ?? E8 ?? ?? ?? ??"
    std::vector<std::uint8_t> bytes;    // raw bytes that were read (always literal)
    std::vector<bool>   wildcardMask;   // parallel to bytes; true = "??" in pattern
    std::size_t         length = 0;     // bytes the pattern actually covers
    std::size_t         instructionCount = 0;  // wholly inside the pattern
    std::size_t         relBranchCount   = 0;  // CALL/JMP/Jcc relative immediates wildcarded
    std::size_t         ripRelCount      = 0;  // RIP-relative ModRM disp32 wildcarded (64-bit)
    std::size_t         absAddrCount     = 0;  // absolute-address operands wildcarded (32-bit)
    bool                decoderBailed = false; // hit unknown opcode mid-stream
    std::size_t         bailedAt = 0;          // byte offset where decoder gave up (only valid when bailed)

    // Set when the decoder reached a RET / unconditional JMP inside the window,
    // i.e. the requested length ran past the end of the code being signed.
    // `length` is then the trimmed length and `requestedLength` the original.
    bool                stoppedAtTerminal = false;
    std::size_t         requestedLength   = 0;
};

// Build an AOB pattern from `bytes[0..len)` using the minimal decoder.
//
// `stopAtTerminal` (default) truncates the pattern at the first RET /
// unconditional JMP. A caller asks for N bytes from a function entry as an upper
// bound, but a short function ends well before N, and the bytes after it are
// padding, JIT bookkeeping or the next function — none of which belong in a
// signature for THIS function: they match elsewhere (zeros especially) and move
// between runs.
//
// Pass false for `stopAtTerminal` to get exactly `len` bytes regardless.
// `bitness` defaults to the active DLL's pointer width, which is the mode the
// host's code runs in.
//
// `isAddress` (32-bit mode) decides whether the value of a 4-byte operand is an
// address in the host process; such an operand is wildcarded, because a JITted
// method that embeds a heap pointer embeds another one in the next run. Null
// leaves every such operand literal.
//
// `lookahead` is how many bytes after `bytes[0..len)` are readable too. The window
// usually ends inside an instruction: its operand bytes that are in the window are
// wildcarded without it, but whether a 4-byte value is an address takes all four.
inline constexpr std::size_t kInstructionLookahead = 15;  // no x86 instruction is longer

using AddressPredicate = bool (*)(std::uintptr_t value) noexcept;

PatternResult BuildPattern(const std::uint8_t* bytes, std::size_t len,
                           bool stopAtTerminal = true,
                           std::uint32_t bitness = static_cast<std::uint32_t>(sizeof(void*) * 8),
                           AddressPredicate isAddress = nullptr,
                           std::size_t lookahead = 0);

// Wildcards the 4-byte operands of `r` at `offsets` whose value `isAddress`
// accepts, in the mask, the pattern text and absAddrCount. The values are read from
// `code[0..avail)`, which begins where the pattern does and may go on after it. An
// offset outside the pattern, or without four bytes of `code`, is ignored.
inline void WildcardAddressOperands(PatternResult& r, const std::uint8_t* code, std::size_t avail,
                                    const std::size_t* offsets, std::size_t count,
                                    AddressPredicate isAddress) {
    constexpr std::size_t kOperandSize = sizeof(std::uint32_t);
    if (isAddress == nullptr) return;
    for (std::size_t i = 0; i < count; ++i) {
        const std::size_t at = offsets[i];
        if (at >= r.length || avail < kOperandSize || at > avail - kOperandSize) continue;
        std::uint32_t value = 0;
        std::memcpy(&value, code + at, sizeof(value));
        if (!isAddress(static_cast<std::uintptr_t>(value))) continue;
        for (std::size_t b = at; b < at + kOperandSize && b < r.length; ++b) {
            r.wildcardMask[b] = true;
            // Every byte is two characters plus a separating space.
            r.pattern[b * 3]     = '?';
            r.pattern[b * 3 + 1] = '?';
        }
        ++r.absAddrCount;
    }
}

}  // namespace Discrete::Aob
