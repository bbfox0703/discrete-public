// IL2CPPFieldXrefScanRs.cpp — implements the IL2CPPFieldXrefScan.h kernels over
// Rust (dll/rust/src/xref, C ABI dc_xref_* in dll/rust/include/discrete_core.h).
//
// This file holds no scan logic: it copies the caller's ranges into the C ABI
// structs, hands them plus the SEH read shim to Rust, and copies the candidates
// back in order. Rust never dereferences game memory — every byte of
// GameAssembly.dll it looks at comes through RustCore::SafeReadShim
// (Memory::SafeReadBytes under SEH). Rust catches its own panics (the scan
// returns NULL), so nothing unwinds across this boundary; the only C++
// exceptions possible here are std::bad_alloc from the vectors below, and the
// RAII handles free the Rust result on that path too.

#include "IL2CPPFieldXrefScan.h"

#include "../shared/RustCore.h"
#include "../shared/ScanCancel.h"

#include <discrete_core.h>

#include <windows.h>

#include <cstddef>
#include <cstdint>
#include <vector>

namespace Discrete::IL2CPP::XrefScan {

namespace {

extern "C" std::int32_t XrefCancelShim(void*) noexcept {
    return Discrete::ScanCancel::IsCancelRequested() ? 1 : 0;
}

// Frees a Rust result handle on every exit path (NULL is accepted by the
// free functions).
template <typename H, void (*Free)(H*)>
class ResultHandle {
public:
    explicit ResultHandle(H* h) noexcept : h_(h) {}
    ~ResultHandle() { Free(h_); }
    ResultHandle(const ResultHandle&)            = delete;
    ResultHandle& operator=(const ResultHandle&) = delete;
    const H* get() const noexcept { return h_; }

private:
    H* h_;
};

using RipHandle  = ResultHandle<DcXrefRipResult, &dc_xref_rip_result_free>;
using InstHandle = ResultHandle<DcXrefInstResult, &dc_xref_inst_result_free>;

}  // namespace

std::vector<RipCandidate> ScanRipRelative(const std::vector<ExecSection>& sections,
                                          std::uintptr_t target,
                                          bool* cancelled,
                                          bool* truncated) {
    if (cancelled != nullptr) *cancelled = false;
    if (truncated != nullptr) *truncated = false;
    std::vector<RipCandidate> out;

    std::vector<DcXrefSection> secs;
    secs.reserve(sections.size());
    for (const auto& s : sections) secs.push_back(DcXrefSection{s.va, s.size});

    const RipHandle r(dc_xref_rip_scan_cancellable(secs.data(), secs.size(), target,
                                                   &Discrete::RustCore::SafeReadShim, nullptr,
                                                   &XrefCancelShim, nullptr));
    // NULL = internal panic or the 1 MiB chunk buffer could not be allocated:
    // nothing was scanned, so an empty result says nothing.
    if (r.get() == nullptr) {
        if (truncated != nullptr) *truncated = true;
        return out;
    }
    if (cancelled != nullptr) {
        *cancelled = dc_xref_rip_result_cancelled(r.get()) != 0;
    }
    if (truncated != nullptr) {
        *truncated = dc_xref_rip_result_truncated(r.get()) != 0;
    }

    const std::size_t n = dc_xref_rip_result_len(r.get());
    out.reserve(n);
    for (std::size_t i = 0; i < n; ++i) {
        DcXrefRipHit h{};
        if (dc_xref_rip_result_get(r.get(), i, &h) != 1) break;
        out.push_back(RipCandidate{h.ip, h.opcode});
    }
    return out;
}

std::uintptr_t ResolveRipHitStart(std::uintptr_t ip, std::uintptr_t functionStart) {
#if defined(_M_AMD64) || defined(_M_ARM64)
    // A chained fragment's own start is as good as the primary function's and
    // closer to `ip`.
    DWORD64 imageBase = 0;
    const RUNTIME_FUNCTION* rf =
        ::RtlLookupFunctionEntry(static_cast<DWORD64>(ip), &imageBase, nullptr);
    if (rf != nullptr && imageBase != 0) {
        functionStart = static_cast<std::uintptr_t>(imageBase + rf->BeginAddress);
    }
#endif
    return dc_xref_rip_hit_start(functionStart, ip, &Discrete::RustCore::SafeReadShim, nullptr);
}

std::vector<InstanceHit> ScanInstanceAccesses(const std::vector<MethodRange>& methods,
                                              std::size_t fieldOffset,
                                              bool* cancelled,
                                              bool* truncated) {
    if (cancelled != nullptr) *cancelled = false;
    if (truncated != nullptr) *truncated = false;
    std::vector<InstanceHit> out;

    std::vector<DcXrefRange> ranges;
    ranges.reserve(methods.size());
    for (const auto& m : methods) ranges.push_back(DcXrefRange{m.start, m.len});

    const InstHandle r(dc_xref_inst_scan_cancellable(ranges.data(), ranges.size(), fieldOffset,
                                                     &Discrete::RustCore::SafeReadShim, nullptr,
                                                     &XrefCancelShim, nullptr));
    // NULL = internal panic or the read buffer could not be allocated: nothing
    // was scanned, so an empty result says nothing.
    if (r.get() == nullptr) {
        if (truncated != nullptr) *truncated = true;
        return out;
    }
    if (cancelled != nullptr) {
        *cancelled = dc_xref_inst_result_cancelled(r.get()) != 0;
    }
    if (truncated != nullptr) {
        *truncated = dc_xref_inst_result_truncated(r.get()) != 0;
    }

    const std::size_t n = dc_xref_inst_result_len(r.get());
    out.reserve(n);
    for (std::size_t i = 0; i < n; ++i) {
        DcXrefInstHit h{};
        if (dc_xref_inst_result_get(r.get(), i, &h) != 1) break;
        out.push_back(InstanceHit{h.method, h.ip, h.write != 0});
    }
    return out;
}

}  // namespace Discrete::IL2CPP::XrefScan
