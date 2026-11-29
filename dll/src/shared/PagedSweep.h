// PagedSweep.h — visits every pointer-sized word of a memory range that may lose
// pages while it is being read (a GC heap can decommit a page between the region
// enumeration and the sweep).
//
// Header-only and runtime-independent so dll_core_test can inject faults.
#pragma once

#include <cstddef>
#include <cstdint>

namespace Discrete::PagedSweep {

inline constexpr std::size_t kPageBytes = 4096u;

// Copies windows of `windowBytes` through `copy(dst, src, n)` (false on fault)
// and calls `onWord(address, value)` per word. A window that faults is retried
// page by page, so only the unreadable pages are lost. After a bad page
// `skipFrom(address)` says how many bytes are unreadable from there on; the
// sweep resumes behind them (at least at the next page).
//
// `window` must hold `windowBytes`, a multiple of the page size.
// Returns the number of words visited.
template <typename CopyFn, typename SkipFn, typename OnWordFn>
std::size_t SweepWords(const std::uint8_t* base, std::size_t size,
                       std::uintptr_t* window, std::size_t windowBytes,
                       CopyFn&& copy, SkipFn&& skipFrom, OnWordFn&& onWord) {
    constexpr std::size_t kWord = sizeof(std::uintptr_t);
    std::size_t visited = 0u;

    auto emit = [&](std::size_t off, std::size_t bytes) {
        const std::size_t words = bytes / kWord;
        const std::uintptr_t addr = reinterpret_cast<std::uintptr_t>(base) + off;
        for (std::size_t i = 0u; i < words; ++i) onWord(addr + i * kWord, window[i]);
        visited += words;
    };

    const std::size_t total = size & ~(kWord - 1u);
    std::size_t off = 0u;
    while (off < total) {
        const std::size_t chunk = (total - off < windowBytes) ? total - off : windowBytes;
        if (copy(window, base + off, chunk)) {
            emit(off, chunk);
            off += chunk;
            continue;
        }
        const std::size_t chunkEnd = off + chunk;
        while (off < chunkEnd) {
            const std::uintptr_t cur = reinterpret_cast<std::uintptr_t>(base) + off;
            std::size_t step = kPageBytes - static_cast<std::size_t>(cur & (kPageBytes - 1u));
            if (step > chunkEnd - off) step = chunkEnd - off;
            step &= ~(kWord - 1u);
            if (step == 0u) step = kWord;  // misaligned base: never stall
            if (copy(window, base + off, step)) {
                emit(off, step);
                off += step;
                continue;
            }
            std::size_t skip = skipFrom(cur) & ~(kWord - 1u);
            if (skip < step) skip = step;
            off = (skip < total - off) ? off + skip : total;
        }
    }
    return visited;
}

}  // namespace Discrete::PagedSweep
