// AobPatternRs.cpp — implements Discrete::Aob::BuildPattern (AobPattern.h) over
// dll/rust/src/aob.rs (C ABI: dc_aob_build_pattern_mode in
// dll/rust/include/discrete_core.h).
//
// This file holds no decoding logic: it sizes the output buffers, makes one
// call, copies the result into PatternResult and asks the caller's predicate
// about the operands Rust reports as possible addresses (a process memory query,
// which the Rust side never makes). `bytes` is the caller's own buffer; the Rust
// side reads it as a plain slice and never touches game memory.

#include "AobPattern.h"

#include <discrete_core.h>

#include <utility>

namespace Discrete::Aob {

namespace {

// What BuildPattern returns if the Rust call reports failure, which takes an
// internal panic or an undersized buffer. The whole window as literal hex with
// decoderBailed = true at offset 0 is the conservative answer: a literal pattern
// is never over-wildcarded, and decoderBailed tells the caller that nothing was
// decoded.
PatternResult LiteralFallback(const std::uint8_t* bytes, std::size_t len) {
    static constexpr char kHex[] = "0123456789ABCDEF";
    PatternResult r;
    r.length          = len;
    r.requestedLength = len;
    if (len > 0) r.bytes.assign(bytes, bytes + len);
    r.wildcardMask.assign(len, false);
    r.decoderBailed = true;
    r.bailedAt      = 0;
    r.pattern.reserve(len * 3);
    for (std::size_t i = 0; i < len; ++i) {
        if (i > 0) r.pattern += ' ';
        r.pattern += kHex[bytes[i] >> 4];
        r.pattern += kHex[bytes[i] & 0x0F];
    }
    return r;
}

}  // namespace

PatternResult BuildPattern(const std::uint8_t* bytes, std::size_t len,
                           bool stopAtTerminal,
                           std::uint32_t bitness,
                           AddressPredicate isAddress,
                           std::size_t lookahead) {
    const std::size_t avail = len + lookahead;
    // Contract sizes: pattern >= 3*len bytes, mask >= len, candidates >= avail/5.
    std::string               pattern(len * 3, '\0');
    std::vector<std::uint8_t> mask(len, 0);
    std::vector<std::size_t>  candidates(avail / 5, 0);
    DcAobResult               out{};

    const std::int32_t ok = dc_aob_build_pattern_mode(
        bytes, len, avail, stopAtTerminal ? 1 : 0, bitness,
        pattern.data(), pattern.size(),
        mask.data(), mask.size(),
        candidates.data(), candidates.size(),
        &out);

    // The bound checks only guard against a contract violation on the Rust
    // side; with ok == 1 they always hold.
    if (ok != 1 || out.length > len || out.pattern_len > pattern.size() ||
        out.addr_candidate_count > candidates.size()) {
        return LiteralFallback(bytes, len);
    }

    PatternResult r;
    pattern.resize(out.pattern_len);
    r.pattern = std::move(pattern);
    if (out.length > 0) r.bytes.assign(bytes, bytes + out.length);
    r.wildcardMask.resize(out.length);
    for (std::size_t i = 0; i < out.length; ++i) {
        r.wildcardMask[i] = (mask[i] != 0);
    }
    r.length            = out.length;
    r.instructionCount  = out.instruction_count;
    r.relBranchCount    = out.rel_branch_count;
    r.ripRelCount       = out.rip_rel_count;
    r.absAddrCount      = out.abs_addr_count;
    r.decoderBailed     = (out.decoder_bailed != 0);
    r.bailedAt          = out.bailed_at;
    r.stoppedAtTerminal = (out.stopped_at_terminal != 0);
    r.requestedLength   = out.requested_length;
    WildcardAddressOperands(r, bytes, avail, candidates.data(), out.addr_candidate_count, isAddress);
    return r;
}

}  // namespace Discrete::Aob
