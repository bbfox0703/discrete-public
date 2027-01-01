// Memory.cpp — implementation of safe memory ops with SEH wrappers.

#include "Memory.h"

#include "OwnMemory.h"
#include "ParallelScanDriver.h"
#include "ScanCancel.h"
#include "SehFilter.h"

#include <windows.h>
#include <tlhelp32.h>
#include <immintrin.h>   // AVX2 scan inner loops
#include <intrin.h>      // __cpuid / __cpuidex / _xgetbv / _BitScanForward
#include <algorithm>
#include <atomic>
#include <cmath>
#include <memory>
#include <thread>
#include <utility>

namespace Discrete::Memory {

namespace {

// ---------------------------------------------------------------------------
// AVX2 runtime detection. The scan inner loops below have an AVX2 fast-path
// (32-byte-at-a-time anchor / qword compare) that produces byte-identical
// results to the scalar path; this gate decides at runtime whether the host
// CPU + OS can run the YMM instructions. Cached once. MSVC permits the AVX2
// intrinsics regardless of /arch, so the fast-path only ever executes when this
// is true; everything else falls through to scalar.
// ---------------------------------------------------------------------------
bool DetectAvx2() noexcept {
    int info[4] = {0, 0, 0, 0};
    __cpuid(info, 0);
    if (info[0] < 7) return false;                 // max leaf < 7 → no AVX2 leaf
    __cpuidex(info, 1, 0);
    const bool osxsave = (info[2] & (1 << 27)) != 0;
    const bool avx     = (info[2] & (1 << 28)) != 0;
    if (!osxsave || !avx) return false;
    // OS must have enabled XMM (bit 1) + YMM (bit 2) state saving.
    const unsigned long long xcr0 = _xgetbv(_XCR_XFEATURE_ENABLED_MASK);
    if ((xcr0 & 0x6) != 0x6) return false;
    __cpuidex(info, 7, 0);
    return (info[1] & (1 << 5)) != 0;              // EBX bit 5 = AVX2
}
const bool g_useAvx2 = DetectAvx2();

bool RegionHasProtect(const void* addr, std::size_t size, DWORD requiredAny, DWORD forbiddenAny) noexcept {
    // A range that wraps past the top of the address space would leave the loop below
    // nothing to check.
    if (size > UINTPTR_MAX - reinterpret_cast<std::uintptr_t>(addr)) return false;
    const std::uint8_t* p = static_cast<const std::uint8_t*>(addr);
    const std::uint8_t* end = p + size;
    while (p < end) {
        MEMORY_BASIC_INFORMATION mbi{};
        if (::VirtualQuery(p, &mbi, sizeof(mbi)) == 0) return false;
        if (mbi.State != MEM_COMMIT) return false;
        if (mbi.Protect & PAGE_GUARD) return false;
        if (mbi.Protect & forbiddenAny) return false;
        if ((mbi.Protect & requiredAny) == 0) return false;

        const std::uint8_t* regionEnd = static_cast<const std::uint8_t*>(mbi.BaseAddress) + mbi.RegionSize;
        if (regionEnd <= p) return false;
        p = regionEnd;
    }
    return true;
}

// The committed regions of the process, merged where they touch.
struct RegionList {
    struct Range { std::uintptr_t lo, hi; };   // [lo, hi)
    OwnMemory::Vector<Range> readable;
    OwnMemory::Vector<Range> files;

    static bool Covers(const OwnMemory::Vector<Range>& ranges, std::uintptr_t p, std::size_t size) noexcept {
        if (ranges.empty() || p >= ranges.back().hi) return false;
        auto it = std::upper_bound(ranges.begin(), ranges.end(), p,
                                   [](std::uintptr_t v, const Range& r) { return v < r.lo; });
        if (it == ranges.begin()) return false;
        --it;
        return p < it->hi && it->hi - p >= size;
    }
    static void Add(OwnMemory::Vector<Range>& ranges, std::uintptr_t lo, std::uintptr_t hi) {
        if (!ranges.empty() && ranges.back().hi == lo) ranges.back().hi = hi;
        else ranges.push_back({lo, hi});
    }
};
thread_local const RegionList* tl_regions = nullptr;

bool ListedReadable(const void* addr, std::size_t size) noexcept {
    return tl_regions != nullptr &&
           RegionList::Covers(tl_regions->readable, reinterpret_cast<std::uintptr_t>(addr), size);
}

constexpr DWORD kReadableProtect =
    PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY |
    PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;

#pragma warning(push)
#pragma warning(disable: 4509)  // SEH used in function with object that has destructor — none here.

bool ReadSeh(const void* addr, void* dst, std::size_t size) noexcept {
    __try {
        ::memcpy(dst, addr, size);
        return true;
    } __except (Discrete::Seh::MemoryAccessExceptionFilter(
                    GetExceptionCode(), GetExceptionInformation())) {
        return false;
    }
}

bool WriteSeh(void* addr, const void* src, std::size_t size) noexcept {
    __try {
        ::memcpy(addr, src, size);
        return true;
    } __except (Discrete::Seh::MemoryAccessExceptionFilter(
                    GetExceptionCode(), GetExceptionInformation())) {
        return false;
    }
}

#pragma warning(pop)

}  // namespace

bool IsReadable(const void* addr, std::size_t size) noexcept {
    if (!addr || size == 0) return false;
    if (ListedReadable(addr, size)) return true;
    return RegionHasProtect(addr, size, kReadableProtect, PAGE_NOACCESS);
}

bool IsWritable(const void* addr, std::size_t size) noexcept {
    if (!addr || size == 0) return false;
    constexpr DWORD kWritable =
        PAGE_READWRITE | PAGE_WRITECOPY |
        PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    return RegionHasProtect(addr, size, kWritable, PAGE_NOACCESS);
}

bool SafeReadBytes(const void* addr, void* dst, std::size_t size) noexcept {
    if (!addr || !dst || size == 0) return false;
    if (!IsReadable(addr, size)) return false;
    return ReadSeh(addr, dst, size);
}

namespace {
// Thread-local one-region readability cache for SafeReadBytesSeq. Holds the
// bounds of the last region a single-region read confirmed readable, so a burst
// of small same-region reads needs no further VirtualQuery. Bytes are NOT cached
// (only readability); the SEH-guarded memcpy still does the actual read.
thread_local const std::uint8_t* tl_rdBase = nullptr;
thread_local const std::uint8_t* tl_rdEnd  = nullptr;

bool IsReadableSeq(const void* addr, std::size_t size) noexcept {
    const std::uint8_t* p = static_cast<const std::uint8_t*>(addr);
    if (tl_rdBase && p >= tl_rdBase && p < tl_rdEnd &&
        static_cast<std::size_t>(tl_rdEnd - p) >= size)
        return true;   // cache hit — no syscall
    if (ListedReadable(addr, size)) return true;

    MEMORY_BASIC_INFORMATION mbi{};
    if (::VirtualQuery(p, &mbi, sizeof(mbi)) == 0) return false;
    if (mbi.State != MEM_COMMIT) return false;
    if (mbi.Protect & PAGE_GUARD) return false;
    if (mbi.Protect & PAGE_NOACCESS) return false;
    if ((mbi.Protect & kReadableProtect) == 0) return false;

    const std::uint8_t* rBase = static_cast<const std::uint8_t*>(mbi.BaseAddress);
    const std::uint8_t* rEnd  = rBase + mbi.RegionSize;
    if (p >= rBase && p < rEnd && static_cast<std::size_t>(rEnd - p) >= size) {
        tl_rdBase = rBase; tl_rdEnd = rEnd;   // whole read fits one readable region — cache it
        return true;
    }
    // Read straddles a region boundary (rare) — fall back to the multi-region
    // walk and don't cache.
    return RegionHasProtect(addr, size, kReadableProtect, PAGE_NOACCESS);
}
}  // namespace

bool SafeReadBytesSeq(const void* addr, void* dst, std::size_t size) noexcept {
    if (!addr || !dst || size == 0) return false;
    if (!IsReadableSeq(addr, size)) return false;
    return ReadSeh(addr, dst, size);
}

bool SafeWriteBytes(void* addr, const void* src, std::size_t size) noexcept {
    if (!addr || !src || size == 0) return false;
    if (!IsWritable(addr, size)) return false;
    return WriteSeh(addr, src, size);
}

namespace {

// Fills `out` up to the capacity it has and returns how many regions there are:
// growing it would allocate from OwnMemory, whose registry this walk holds.
std::size_t ListCommittedRegions(OwnMemory::Vector<CommittedRegion>& out) {
    std::size_t found = 0;
    const OwnMemory::RegistrySnapshot own;
    SYSTEM_INFO si{};
    ::GetSystemInfo(&si);

    const std::uint8_t* p   = static_cast<const std::uint8_t*>(si.lpMinimumApplicationAddress);
    const std::uint8_t* end = static_cast<const std::uint8_t*>(si.lpMaximumApplicationAddress);

    while (p < end) {
        MEMORY_BASIC_INFORMATION mbi{};
        if (::VirtualQuery(p, &mbi, sizeof(mbi)) == 0) break;

        const std::uint8_t* regionEnd =
            static_cast<const std::uint8_t*>(mbi.BaseAddress) + mbi.RegionSize;

        if (mbi.State == MEM_COMMIT &&
            !(mbi.Protect & PAGE_GUARD) &&
            !(mbi.Protect & PAGE_NOACCESS) &&
            !own.Owns(mbi.AllocationBase)) {
            CommittedRegion r{};
            r.base    = static_cast<const std::uint8_t*>(mbi.BaseAddress);
            r.size    = static_cast<std::size_t>(mbi.RegionSize);
            r.protect = mbi.Protect;
            r.type    = mbi.Type;
            ++found;
            if (out.size() < out.capacity()) out.push_back(r);
        }

        if (regionEnd <= p) break;
        p = regionEnd;
    }
    return found;
}

}  // namespace

OwnMemory::Vector<CommittedRegion> EnumerateCommittedRegions() {
    OwnMemory::Vector<CommittedRegion> out;
    std::size_t room = 4096u;
    for (;;) {
        out.reserve(room);
        const std::size_t found = ListCommittedRegions(out);
        if (found <= out.capacity()) return out;
        out.clear();
        room = found + found / 4u;   // regions can appear before the next walk
    }
}

RegionListScope::RegionListScope() {
    if (tl_regions != nullptr) return;
    auto list = std::make_unique<RegionList>();
    for (const CommittedRegion& r : EnumerateCommittedRegions()) {
        if ((r.protect & kReadableProtect) == 0) continue;
        const auto lo = reinterpret_cast<std::uintptr_t>(r.base);
        RegionList::Add(list->readable, lo, lo + r.size);
        if (r.type != MEM_PRIVATE) RegionList::Add(list->files, lo, lo + r.size);
    }
    tl_regions = list.release();
    owner_ = true;
}

RegionListScope::~RegionListScope() {
    if (!owner_) return;
    delete tl_regions;
    tl_regions = nullptr;
}

bool MayBeReadable(std::uintptr_t addr, std::size_t size) noexcept {
    return tl_regions == nullptr || RegionList::Covers(tl_regions->readable, addr, size);
}

bool PointsIntoLoadedFile(std::uintptr_t addr) noexcept {
    if (ListedReadable(reinterpret_cast<const void*>(addr), 1)) {
        return RegionList::Covers(tl_regions->files, addr, 1);
    }
    MEMORY_BASIC_INFORMATION mbi{};
    return ::VirtualQuery(reinterpret_cast<const void*>(addr), &mbi, sizeof(mbi)) != 0 &&
           mbi.State == MEM_COMMIT && (mbi.Type == MEM_IMAGE || mbi.Type == MEM_MAPPED);
}

namespace {
// The chunk scanners copy game memory into a window through the leaf `ReadSeh`
// and compare outside SEH, so growing the match list never runs inside a __try.
// 64 KiB stays hot in L1/L2 cache.
//
// The window lives on the scanning thread's stack: a copy holds the very bytes
// being searched for, object headers included, and the heap is scanned too, so a
// heap copy would be reported as a match. Thread stacks are excluded from scans.
constexpr std::size_t kScanWindowBytes = 64u * 1024u;

// A window reads this much past the positions it owns, at most. A longer needle
// is located by its first kMaxWindowOverlap bytes and the rest is verified in
// place.
constexpr std::size_t kMaxWindowOverlap = 4096u;

// The hits of one chunk, in memory that no scan looks at.
template <typename ResultT>
using ChunkHits = std::pmr::vector<ResultT>;

// Compute a stride-aligned window advance step near `kScanWindowBytes`.
inline std::size_t AlignedWindowStep(std::size_t stride) noexcept {
    if (stride == 0u) stride = 1u;
    return (stride >= kScanWindowBytes) ? stride : ((kScanWindowBytes / stride) * stride);
}

// Copies `size` bytes at `addr` into `window` and calls `scan(start, length)` for the
// part that can be read: all of it, or each stretch between the pages that went away
// since the regions were listed (a game's GC gives pages back while it runs). A stretch
// starts at a multiple of `stride`, so positions stay on the grid of the chunk.
// Returns the bytes that could not be read.
template <typename ScanFn>
std::size_t ScanReadable(const std::uint8_t* addr, std::uint8_t* window, std::size_t size,
                         std::size_t stride, ScanFn&& scan) {
    if (ReadSeh(addr, window, size)) {
        scan(std::size_t{0}, size);
        return 0;
    }
    constexpr std::size_t kPage = 4096;
    std::size_t failed = 0, start = 0;
    for (std::size_t at = 0; at < size;) {
        const std::size_t inPage = reinterpret_cast<std::uintptr_t>(addr + at) % kPage;
        const std::size_t n      = std::min(kPage - inPage, size - at);
        if (!ReadSeh(addr + at, window + at, n)) {
            if (at > start) scan(start, at - start);
            failed += n;
            start = (at + n + stride - 1) / stride * stride;
        }
        at += n;
    }
    if (size > start) scan(start, size - start);
    return failed;
}

// Scans one chunk for an aligned pointer match. Returns the bytes it could not read.
// A match `reject` refuses (when set) is dropped without counting toward `limit`
// and tallied into `excludedMatches`.
std::size_t ScanPointerChunkSafe(const std::uint8_t* base, std::size_t size,
                          std::uintptr_t target,
                          ChunkHits<const void*>& matches,
                          std::size_t limit,
                          const std::function<bool(std::uintptr_t)>& reject,
                          std::size_t& excludedMatches) {
    std::uintptr_t window[kScanWindowBytes / sizeof(std::uintptr_t)];
    std::size_t failed = 0;

    const auto scan = [&](const std::uintptr_t* arr, const std::uint8_t* origBase, std::size_t count) {
        std::size_t i = 0;
#if defined(_M_X64)
        // AVX2 4-qword (32-byte) compare. _mm256_cmpeq_epi64 is exact equality, so
        // hits match the scalar loop below byte-for-byte; this only finds them
        // faster. Runtime-gated (g_useAvx2); pre-AVX2 CPUs fall straight through to
        // scalar. The scalar loop handles the final < 4-qword tail. x64-only: on
        // x86 a "pointer" is a 4-byte dword (different lane width) — the rare
        // 32-bit path stays scalar.
        if (g_useAvx2) {
            const __m256i needle = _mm256_set1_epi64x(static_cast<long long>(target));
            for (; i + 4 <= count; i += 4) {
                __m256i v = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(arr + i));
                int mask = _mm256_movemask_pd(
                    _mm256_castsi256_pd(_mm256_cmpeq_epi64(v, needle)));  // 4 bits, 1/qword
                while (mask) {
                    unsigned long lane;
                    _BitScanForward(&lane, static_cast<unsigned long>(mask));
                    auto addr = reinterpret_cast<std::uintptr_t>(
                        origBase + (i + lane) * sizeof(std::uintptr_t));
                    if (reject && reject(addr)) {
                        ++excludedMatches;
                    } else {
                        matches.push_back(reinterpret_cast<const void*>(addr));
                        if (matches.size() >= limit) return;
                    }
                    mask &= mask - 1;   // clear lowest set bit
                }
            }
        }
#endif
        for (; i < count; ++i) {
            if (arr[i] == target) {
                auto addr = reinterpret_cast<std::uintptr_t>(origBase + i * sizeof(std::uintptr_t));
                if (reject && reject(addr)) {
                    ++excludedMatches;
                    continue;
                }
                matches.push_back(reinterpret_cast<const void*>(addr));
                if (matches.size() >= limit) return;
            }
        }
    };

    for (std::size_t off = 0; off < size && matches.size() < limit; off += kScanWindowBytes) {
        failed += ScanReadable(
            base + off, reinterpret_cast<std::uint8_t*>(window),
            std::min<std::size_t>(kScanWindowBytes, size - off), sizeof(std::uintptr_t),
            [&](std::size_t start, std::size_t length) {
                scan(window + start / sizeof(std::uintptr_t), base + off + start,
                     length / sizeof(std::uintptr_t));
            });
    }
    return failed;
}
}  // namespace

// ---------- Thread-stack enumeration ----------------------------------------
//
// Windows exposes per-thread stack base/limit via the TEB. Locating each
// thread's TEB requires `NtQueryInformationThread(ThreadBasicInformation)` —
// an ntdll export that's undocumented in winnt.h but ABI-stable across every
// Win32 release. We dynamically resolve it so the rest of the codebase doesn't
// need to link against ntdll's import lib.
//
// Each thread's TEB starts with an NT_TIB:
//   +0           ExceptionList
//   +sizeof(ptr) StackBase     (high end of the committed stack)
//   +2*sizeof(ptr) StackLimit  (low end)
// On x64: StackBase at +0x08, StackLimit at +0x10.
// On x86: StackBase at +0x04, StackLimit at +0x08.
// [StackLimit, StackBase) is the currently committed stack — exactly what we
// need to exclude. (The reserved-but-not-yet-committed pages below StackLimit
// have PAGE_GUARD and are already skipped by EnumerateCommittedRegions.)
//
// On x86 the x64 offsets read unrelated TEB fields: the bogus "stack" ranges would
// filter out heap regions where instances live. Scaling with sizeof(void*) makes
// the offsets arch-correct without per-arch branches.
//
// A thread of a 32-bit process on 64-bit Windows has a second stack, on which the
// system's own 64-bit code runs and where the registers are kept during a system call.
// It has a 64-bit TEB, two pages below the 32-bit one, which says so itself: its first
// word is the address of the 32-bit TEB, and at +0x30 is its own.

namespace {

struct ClientId {
    HANDLE UniqueProcess;
    HANDLE UniqueThread;
};

struct ThreadBasicInformation {
    long       ExitStatus;
    void*      TebBaseAddress;
    ClientId   ClientId;
    std::uintptr_t AffinityMask;
    long       Priority;
    long       BasePriority;
};

using NtQueryInformationThreadFn = LONG(NTAPI*)(HANDLE, int, void*, ULONG, ULONG*);

NtQueryInformationThreadFn ResolveNtQueryInformationThread() noexcept {
    // Dynamically-initialised function-local static: the C++11 rules make this
    // resolve exactly once and block every other thread until it has. A
    // hand-rolled "tried" flag would let a concurrent caller take away a NULL
    // pointer, which reads as "this OS cannot report thread stacks" and silently
    // drops ALL thread-stack filtering for that scan, so stack memory would be
    // scanned as if it were heap.
    static const NtQueryInformationThreadFn cached = []() noexcept {
        HMODULE nt = ::GetModuleHandleW(L"ntdll.dll");
        return nt ? reinterpret_cast<NtQueryInformationThreadFn>(
                        ::GetProcAddress(nt, "NtQueryInformationThread"))
                  : nullptr;
    }();
    return cached;
}

constexpr int kThreadBasicInformation = 0;

#if defined(_M_IX86)
// The 64-bit stack of the thread whose 32-bit TEB is at `teb32`. False when there is none.
bool ReadStack64(const std::uint8_t* teb32, ThreadStackRange& out) noexcept {
    constexpr std::uintptr_t kTeb64Below = 0x2000;
    struct Teb64 {
        std::uint64_t exceptionList;
        std::uint64_t stackBase;
        std::uint64_t stackLimit;
        std::uint64_t unused[3];
        std::uint64_t self;
    } teb{};
    static_assert(offsetof(Teb64, self) == 0x30);
    const auto at = reinterpret_cast<std::uintptr_t>(teb32);
    if (at <= kTeb64Below) return false;
    if (!SafeReadBytes(teb32 - kTeb64Below, &teb, sizeof(teb))) return false;
    if (teb.self != at - kTeb64Below || teb.exceptionList != at) return false;
    if (teb.stackLimit == 0 || teb.stackLimit >= teb.stackBase || teb.stackBase > 0xFFFFFFFFull) return false;
    out.low  = reinterpret_cast<const std::uint8_t*>(static_cast<std::uintptr_t>(teb.stackLimit));
    out.high = reinterpret_cast<const std::uint8_t*>(static_cast<std::uintptr_t>(teb.stackBase));
    return true;
}
#endif

}  // namespace

std::vector<ThreadStackRange> CollectThreadStackRanges() {
    std::vector<ThreadStackRange> out;
    auto query = ResolveNtQueryInformationThread();
    if (!query) return out;  // graceful degradation — caller scans without filtering

    HANDLE snap = ::CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
    if (snap == INVALID_HANDLE_VALUE) return out;

    const DWORD ownPid = ::GetCurrentProcessId();
    THREADENTRY32 te{};
    te.dwSize = sizeof(te);

    if (::Thread32First(snap, &te)) {
        do {
            if (te.dwSize >= FIELD_OFFSET(THREADENTRY32, th32OwnerProcessID) + sizeof(te.th32OwnerProcessID) &&
                te.th32OwnerProcessID == ownPid) {
                HANDLE th = ::OpenThread(THREAD_QUERY_LIMITED_INFORMATION, FALSE, te.th32ThreadID);
                if (th) {
                    ThreadBasicInformation tbi{};
                    if (query(th, kThreadBasicInformation, &tbi, sizeof(tbi), nullptr) == 0 && tbi.TebBaseAddress) {
                        // NT_TIB layout: ExceptionList(+0), StackBase(+ptr),
                        // StackLimit(+2*ptr). Offsets scale with pointer width
                        // so x86 reads +0x04/+0x08 and x64 reads +0x08/+0x10
                        // from the same source. Read via SafeReadBytes so a
                        // thread exiting mid-enum doesn't AV us.
                        constexpr std::size_t kStackBaseOffset  = sizeof(void*);
                        constexpr std::size_t kStackLimitOffset = 2 * sizeof(void*);
                        void* stackBase = nullptr;
                        void* stackLimit = nullptr;
                        auto* teb = static_cast<const std::uint8_t*>(tbi.TebBaseAddress);
                        if (SafeReadBytes(teb + kStackBaseOffset,  &stackBase,  sizeof(stackBase)) &&
                            SafeReadBytes(teb + kStackLimitOffset, &stackLimit, sizeof(stackLimit)) &&
                            stackBase && stackLimit && stackLimit < stackBase) {
                            ThreadStackRange r{};
                            r.low  = static_cast<const std::uint8_t*>(stackLimit);
                            r.high = static_cast<const std::uint8_t*>(stackBase);
                            out.push_back(r);
                        }
#if defined(_M_IX86)
                        if (ThreadStackRange r{}; ReadStack64(teb, r)) out.push_back(r);
#endif
                    }
                    ::CloseHandle(th);
                }
            }
            te.dwSize = sizeof(te);
        } while (::Thread32Next(snap, &te));
    }
    ::CloseHandle(snap);

    // Sort by `low` so the overlap-check in ScanForPointer can short-circuit.
    std::sort(out.begin(), out.end(), [](const ThreadStackRange& a, const ThreadStackRange& b) {
        return a.low < b.low;
    });
    return out;
}

ScanMemory ListScanMemory(const std::function<void()>& afterRegions) {
    ScanMemory m;
    m.regions = EnumerateCommittedRegions();
    if (afterRegions) afterRegions();
    m.stacks = CollectThreadStackRanges();
    std::erase_if(m.regions, [](CommittedRegion& r) {
        if (r.type != MEM_PRIVATE || (r.protect & PAGE_READWRITE) == 0) return false;   // not a stack
        MEMORY_BASIC_INFORMATION mbi{};
        if (::VirtualQuery(r.base, &mbi, sizeof(mbi)) == 0 || mbi.State == MEM_COMMIT) return false;
        // A heap also gives back the first pages of a region whose other blocks are in use.
        const std::size_t gone =
            static_cast<std::size_t>(static_cast<const std::uint8_t*>(mbi.BaseAddress) + mbi.RegionSize - r.base);
        if (gone >= r.size) return true;
        r.base += gone;
        r.size -= gone;
        // What follows a start that is gone can also be the stack of a new thread, and that
        // begins with its guard page.
        return ::VirtualQuery(r.base, &mbi, sizeof(mbi)) == 0 || mbi.State != MEM_COMMIT || mbi.Protect != r.protect;
    });
    return m;
}

namespace {

// Half-open overlap test: do [aLow, aHigh) and [bLow, bHigh) share any byte?
bool RangesOverlap(const std::uint8_t* aLow, const std::uint8_t* aHigh,
                   const std::uint8_t* bLow, const std::uint8_t* bHigh) noexcept {
    return aLow < bHigh && bLow < aHigh;
}

// ===================================================================
// Parallel region scan infrastructure.
//
// Design (see docs/Memory-Scanning-Internals.md §16):
//   * Serial pass: enumerate + filter committed regions (RW, non-image,
//     non-stack, optionally non-mapped) and accumulate region-level stats.
//   * Split accepted regions into a worklist of fixed-size chunks. Chunk
//     boundaries are aligned to the scan `stride` so the per-position grid
//     stays continuous across chunk seams; each chunk's `scanSize` includes
//     a tail overlap of `elemSize-1` bytes (clamped to region end) so an
//     element straddling a chunk seam is still found exactly once — owned
//     by the chunk that contains its START position.
//   * N worker threads grab chunks via an atomic index (work-stealing — the
//     dynamic grab balances tiny vs. huge regions). Each chunk writes its
//     matches into its own slot (perChunk[idx]) so the final concatenation
//     in index order yields address-ascending output with no sort. An
//     atomic match counter early-stops once `limit` is reached (the grabbed
//     set is always a contiguous low-index prefix → truncation keeps the
//     lowest-address matches).
//
// No per-chunk IsReadable/VirtualQuery: the region list already excludes
// PAGE_GUARD/PAGE_NOACCESS, and every window is read through the SEH leaf, so
// a page freed or AC-stripped since the listing costs that page alone (counted
// into readFailureBytes) and no chunk pays a VirtualQuery syscall.
// ===================================================================

// One unit of scan work. Owns the positions starting in [base, base+ownLen);
// `scanSize` already folds in the tail overlap so the inner loop's
// `i + elemSize <= scanSize` condition reports exactly the owned positions.
struct ScanWorkItem {
    const std::uint8_t* base;
    std::size_t         scanSize;
};

// Target chunk size — balances work-stealing granularity (enough chunks to
// keep all threads busy) against per-chunk overhead and AV blast radius.
constexpr std::size_t kScanWorkChunk = 1u * 1024u * 1024u;   // 1 MB

// Split filtered regions into a stride-aligned chunk worklist.
//   elemSize = bytes read per candidate position (sizeof(T) / needle len / 8)
//   stride   = position step (alignment); chunk boundaries are multiples of it
OwnMemory::Vector<ScanWorkItem> BuildScanChunks(
    const OwnMemory::Vector<std::pair<const std::uint8_t*, std::size_t>>& regions,
    std::size_t elemSize, std::size_t stride) {
    OwnMemory::Vector<ScanWorkItem> chunks;
    if (elemSize == 0) return chunks;
    if (stride == 0) stride = 1;
    // Round the chunk granularity down to a multiple of stride so chunk start
    // offsets stay on the global position grid (rbase + k*stride).
    std::size_t C = (kScanWorkChunk / stride) * stride;
    if (C < stride) C = stride;
    for (const auto& [rbase, rsize] : regions) {
        if (rsize < elemSize) continue;
        for (std::size_t off = 0; off < rsize; off += C) {
            const std::uint8_t* base   = rbase + off;
            std::size_t         ownLen = std::min(C, rsize - off);
            // Allow reading elemSize-1 bytes past the owned range so a
            // straddling element is found, but never past the region end.
            std::size_t scanSize = std::min(ownLen + (elemSize - 1), rsize - off);
            if (scanSize < elemSize) continue;     // no full element fits
            chunks.push_back(ScanWorkItem{base, scanSize});
        }
    }
    return chunks;
}

// Generic parallel driver. `chunkScan(base, scanSize, localOut, cap)` runs the
// caller's inner loop for one chunk, appending matches to `localOut` (capped at
// `cap`), returning the bytes it could not read. Results come back in
// address-ascending order, truncated to `limit`. Throws when a worker failed.
template <typename Results, typename ChunkScanFn>
Results RunParallelScan(
    const OwnMemory::Vector<ScanWorkItem>& chunks,
    std::size_t                      limit,
    std::atomic<std::size_t>&        readFailureBytes,
    ChunkScanFn                      chunkScan) {
    using ResultT = typename Results::value_type;
    Results out;
    if (chunks.empty() || limit == 0) return out;

    unsigned int nthreads = EffectiveScanThreads();
    if (nthreads > chunks.size()) nthreads = static_cast<unsigned int>(chunks.size());
    if (nthreads < 1) nthreads = 1;

    OwnMemory::Arena scanMemory;   // goes back to the OS with this scan
    std::vector<ChunkHits<ResultT>> perChunk;
    perChunk.reserve(chunks.size());
    for (std::size_t i = 0; i < chunks.size(); ++i) perChunk.emplace_back(&scanMemory);
    std::atomic<std::size_t> nextChunk{0};
    std::atomic<std::size_t> totalMatches{0};

    auto worker = [&]() {
        for (;;) {
            if (totalMatches.load(std::memory_order_relaxed) >= limit) break;
            if (ScanCancel::IsCancelRequested()) break;   // UI cancelled / disconnected
            std::size_t idx = nextChunk.fetch_add(1, std::memory_order_relaxed);
            if (idx >= chunks.size()) break;
            auto& local = perChunk[idx];
            const std::size_t failed = chunkScan(chunks[idx].base, chunks[idx].scanSize, local, limit);
            if (failed != 0) readFailureBytes.fetch_add(failed, std::memory_order_relaxed);
            if (!local.empty())
                totalMatches.fetch_add(local.size(), std::memory_order_relaxed);
        }
    };

    Detail::RunWorkerPool(nthreads, worker, [](auto fn) { return std::thread(fn); });

    out.reserve(std::min<std::size_t>(totalMatches.load(), limit));
    for (auto& l : perChunk) {
        for (auto& r : l) {
            if (out.size() >= limit) return out;
            out.push_back(r);
        }
    }
    return out;
}

// Serial region filter shared by the three scanners. Builds the accepted
// [base,size) region list and the region-level stat counters in one pass.
struct AcceptedRegions {
    OwnMemory::Vector<std::pair<const std::uint8_t*, std::size_t>> regions;
    std::size_t regionsTotal   = 0;
    std::size_t regionsScanned = 0;
    std::size_t skipImage      = 0;
    std::size_t skipMapped     = 0;
    std::size_t skipStack      = 0;
    std::size_t bytesScanned   = 0;
    std::size_t threadStacks   = 0;
};

AcceptedRegions FilterScanRegions(bool skipMapped) {
    AcceptedRegions a;
    constexpr DWORD kRW =
        PAGE_READWRITE | PAGE_WRITECOPY |
        PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
    const auto [regions, stacks] = ListScanMemory();
    a.threadStacks = stacks.size();
    a.regions.reserve(regions.size());
    for (const auto& r : regions) {
        if ((r.protect & kRW) == 0) continue;
        a.regionsTotal++;
        if (r.type == MEM_IMAGE) { a.skipImage++; continue; }
        if (skipMapped && r.type == MEM_MAPPED) { a.skipMapped++; continue; }
        const std::uint8_t* regionEnd = r.base + r.size;
        bool onStack = false;
        for (const auto& s : stacks) {
            if (s.low >= regionEnd) break;
            if (RangesOverlap(r.base, regionEnd, s.low, s.high)) { onStack = true; break; }
        }
        if (onStack) { a.skipStack++; continue; }
        a.regionsScanned++;
        a.bytesScanned += r.size;
        a.regions.emplace_back(r.base, r.size);
    }
    return a;
}

}  // namespace

// Worker thread count: leave 2 cores for the game + our own pipe/UI threads,
// clamp to a sane upper bound (memory-bandwidth-bound past ~8-16 threads).
// Exported so the IL2CPP snapshot heap walk (FindAllInstances) reuses the
// same policy.
unsigned int ScanThreadCount() noexcept {
    unsigned int hc = std::thread::hardware_concurrency();
    if (hc == 0) hc = 4;
    unsigned int t = (hc > 2) ? (hc - 2) : 1;
    if (t > 16) t = 16;
    return t;
}

// Per-scan thread cap (Value Search "Parallel" toggle). 0 = no cap.
// Thread-local so concurrent pipe clients never overwrite each other's
// cap; parallel drivers read EffectiveScanThreads() on the calling worker
// thread before spawning sub-threads.
static thread_local unsigned int t_scanThreadCap = 0;

void SetScanThreadCap(unsigned int cap) noexcept {
    t_scanThreadCap = cap;
}

unsigned int GetScanThreadCap() noexcept {
    return t_scanThreadCap;
}

unsigned int EffectiveScanThreads() noexcept {
    const unsigned int base = ScanThreadCount();
    const unsigned int cap  = t_scanThreadCap;
    return (cap != 0 && cap < base) ? cap : base;
}

std::vector<const void*> ScanForPointer(std::uintptr_t target, std::size_t limit, ScanStats* stats,
                                        const std::function<bool(std::uintptr_t)>& reject,
                                        bool skipMapped) {
    if (target == 0 || limit == 0) return {};

    // Filter 1: module sections (.data / .bss) hold class-pointer values
    // (IL2CPP RGCTX cache, Mono class tables) → skipped. Filter 1b: file-backed
    // mappings (opt-in). Filter 2: thread stacks (stale `T*` locals).
    AcceptedRegions acc = FilterScanRegions(skipMapped);
    if (stats) {
        stats->regionsTotal      = acc.regionsTotal;
        stats->regionsScanned    = acc.regionsScanned;
        stats->regionsSkipImage  = acc.skipImage;
        stats->regionsSkipMapped = acc.skipMapped;
        stats->regionsSkipStack  = acc.skipStack;
        stats->bytesScanned      = acc.bytesScanned;
        stats->threadStacks      = acc.threadStacks;
    }

    // Object headers are 8-byte aligned; scan at qword stride.
    auto chunks = BuildScanChunks(acc.regions, sizeof(std::uintptr_t), sizeof(std::uintptr_t));

    std::atomic<std::size_t> excludedMatches{0}, readFailureBytes{0};
    auto matches = RunParallelScan<std::vector<const void*>>(
        chunks, limit, readFailureBytes,
        [target, &reject, &excludedMatches](
            const std::uint8_t* base, std::size_t scanSize,
            ChunkHits<const void*>& local, std::size_t cap) -> std::size_t {
            std::size_t exc = 0;   // per-call (per-thread) — no shared-state race
            const std::size_t failed = ScanPointerChunkSafe(base, scanSize, target, local, cap,
                                                            reject, exc);
            if (exc) excludedMatches.fetch_add(exc, std::memory_order_relaxed);
            return failed;
        });
    if (stats) {
        stats->excludedMatches  = excludedMatches.load();
        stats->readFailureBytes = readFailureBytes.load();
    }
    return matches;
}

// ---------- Typed value scan ------------------------------------------------
//
// Reuses the same MEM_IMAGE + thread-stack filtering as `ScanForPointer`. Each
// region is scanned by a typed inner loop dispatched once on `req.dataType` so
// the per-byte hot path stays branch-free. The region walk runs across N worker
// threads via `RunParallelScan`.

namespace {

// Read the lower N bytes of an 8-byte payload as type T.
template <typename T>
inline T LoadPayload(const std::uint8_t* payload) noexcept {
    static_assert(std::is_trivially_copyable_v<T>, "T must be trivially copyable");
    T v{};
    ::memcpy(&v, payload, sizeof(T));
    return v;
}

template <typename T>
inline bool MatchExactInt(const std::uint8_t* p, const std::uint8_t* lo) noexcept {
    T candidate{};
    ::memcpy(&candidate, p, sizeof(T));
    T target = LoadPayload<T>(lo);
    return candidate == target;
}

template <typename T>
inline bool MatchRangeInt(const std::uint8_t* p, const std::uint8_t* lo, const std::uint8_t* hi) noexcept {
    T candidate{};
    ::memcpy(&candidate, p, sizeof(T));
    T tlo = LoadPayload<T>(lo);
    T thi = LoadPayload<T>(hi);
    return candidate >= tlo && candidate <= thi;
}

template <typename T>
inline bool MatchExactFloat(const std::uint8_t* p, const std::uint8_t* lo, double tol) noexcept {
    T candidate{};
    ::memcpy(&candidate, p, sizeof(T));
    if (!std::isfinite(static_cast<double>(candidate))) return false;
    T target = LoadPayload<T>(lo);
    return std::fabs(static_cast<double>(candidate) - static_cast<double>(target)) <= tol;
}

template <typename T>
inline bool MatchRangeFloat(const std::uint8_t* p, const std::uint8_t* lo, const std::uint8_t* hi) noexcept {
    T candidate{};
    ::memcpy(&candidate, p, sizeof(T));
    if (!std::isfinite(static_cast<double>(candidate))) return false;
    T tlo = LoadPayload<T>(lo);
    T thi = LoadPayload<T>(hi);
    return candidate >= tlo && candidate <= thi;
}

// Per-dataType inner loop. Walks local copied buffer [buf, buf+size) at
// `stride` and records original game addresses [origBase + i]. Bounded by `limit`.
template <typename T, bool IsRange, bool IsFloat>
void ScanChunk(const std::uint8_t* buf,
               const std::uint8_t* origBase,
               std::size_t          size,
               const ValueScanRequest& req,
               ChunkHits<ValueScanCandidate>& matches,
               std::size_t          limit) {
    const std::size_t stride = req.alignment ? req.alignment : sizeof(T);
    if (size < sizeof(T)) return;
    for (std::size_t i = 0; i + sizeof(T) <= size; i += stride) {
        const std::uint8_t* p = buf + i;
        bool hit = false;
        if constexpr (IsFloat) {
            if constexpr (IsRange) hit = MatchRangeFloat<T>(p, req.lo, req.hi);
            else                   hit = MatchExactFloat<T>(p, req.lo, req.tolerance);
            if (hit && req.skipDenormals) hit = std::fpclassify(LoadPayload<T>(p)) != FP_SUBNORMAL;
        } else {
            if constexpr (IsRange) hit = MatchRangeInt<T>(p, req.lo, req.hi);
            else                   hit = MatchExactInt<T>(p, req.lo);
        }
        if (hit) {
            ValueScanCandidate c{};
            c.addr = origBase + i;
            ::memcpy(c.value, p, sizeof(T));
            matches.push_back(c);
            if (matches.size() >= limit) return;
        }
    }
}

// Dispatch on dataType + scanType. Range/Exact and Int/Float branches are
// resolved at template-time so the hot loop has zero per-byte branching.
void DispatchScanChunk(const std::uint8_t* buf,
                       const std::uint8_t* origBase,
                       std::size_t          size,
                       const ValueScanRequest& req,
                       ChunkHits<ValueScanCandidate>& matches,
                       std::size_t          limit) {
    const bool isRange = (req.scanType == ValueScanType::Range);
    switch (req.dataType) {
        case ValueDataType::Int8:
            isRange ? ScanChunk<std::int8_t,   true,  false>(buf, origBase, size, req, matches, limit)
                    : ScanChunk<std::int8_t,   false, false>(buf, origBase, size, req, matches, limit);
            break;
        case ValueDataType::Int16:
            isRange ? ScanChunk<std::int16_t,  true,  false>(buf, origBase, size, req, matches, limit)
                    : ScanChunk<std::int16_t,  false, false>(buf, origBase, size, req, matches, limit);
            break;
        case ValueDataType::Int32:
            isRange ? ScanChunk<std::int32_t,  true,  false>(buf, origBase, size, req, matches, limit)
                    : ScanChunk<std::int32_t,  false, false>(buf, origBase, size, req, matches, limit);
            break;
        case ValueDataType::Int64:
            isRange ? ScanChunk<std::int64_t,  true,  false>(buf, origBase, size, req, matches, limit)
                    : ScanChunk<std::int64_t,  false, false>(buf, origBase, size, req, matches, limit);
            break;
        case ValueDataType::UInt8:
            isRange ? ScanChunk<std::uint8_t,  true,  false>(buf, origBase, size, req, matches, limit)
                    : ScanChunk<std::uint8_t,  false, false>(buf, origBase, size, req, matches, limit);
            break;
        case ValueDataType::UInt16:
            isRange ? ScanChunk<std::uint16_t, true,  false>(buf, origBase, size, req, matches, limit)
                    : ScanChunk<std::uint16_t, false, false>(buf, origBase, size, req, matches, limit);
            break;
        case ValueDataType::UInt32:
            isRange ? ScanChunk<std::uint32_t, true,  false>(buf, origBase, size, req, matches, limit)
                    : ScanChunk<std::uint32_t, false, false>(buf, origBase, size, req, matches, limit);
            break;
        case ValueDataType::UInt64:
            isRange ? ScanChunk<std::uint64_t, true,  false>(buf, origBase, size, req, matches, limit)
                    : ScanChunk<std::uint64_t, false, false>(buf, origBase, size, req, matches, limit);
            break;
        case ValueDataType::Float:
            isRange ? ScanChunk<float,         true,  true >(buf, origBase, size, req, matches, limit)
                    : ScanChunk<float,         false, true >(buf, origBase, size, req, matches, limit);
            break;
        case ValueDataType::Double:
            isRange ? ScanChunk<double,        true,  true >(buf, origBase, size, req, matches, limit)
                    : ScanChunk<double,        false, true >(buf, origBase, size, req, matches, limit);
            break;
    }
}

// Scans one chunk in stride-aligned windows, each reading `typeSize - 1` bytes
// past the positions it owns, so a straddling value belongs to exactly one
// window. Returns the bytes it could not read.
std::size_t ScanValueChunkSafe(const std::uint8_t* base,
                        std::size_t          size,
                        const ValueScanRequest& req,
                        ChunkHits<ValueScanCandidate>& matches,
                        std::size_t          limit) {
    const std::size_t typeSize = ValueDataTypeSize(req.dataType);
    if (typeSize == 0u || size < typeSize) return 0;
    const std::size_t stride  = req.alignment ? req.alignment : typeSize;
    const std::size_t step    = AlignedWindowStep(stride);
    // A step wider than the window owns its first position and no other.
    const std::size_t maxCopy = std::min(step, kScanWindowBytes) + typeSize - 1u;
    std::uint8_t scratch[kScanWindowBytes + kMaxWindowOverlap];
    std::size_t failed = 0;

    for (std::size_t off = 0; off < size; off += step) {
        if (matches.size() >= limit) break;
        const std::size_t rem = size - off;
        if (rem < typeSize) break;
        failed += ScanReadable(base + off, scratch, std::min<std::size_t>(rem, maxCopy), stride,
                               [&](std::size_t start, std::size_t length) {
            if (matches.size() >= limit) return;
            DispatchScanChunk(scratch + start, base + off + start, length, req, matches, limit);
        });
    }
    return failed;
}

}  // namespace

OwnMemory::Vector<ValueScanCandidate> ScanForValue(const ValueScanRequest& req,
                                                   ValueScanStats*         stats) {
    if (req.limit == 0) return {};
    const std::size_t typeSize = ValueDataTypeSize(req.dataType);
    if (typeSize == 0) return {};

    // Value scan keeps MEM_MAPPED regions (game data the user may search) —
    // only MEM_IMAGE + thread stacks are filtered.
    AcceptedRegions acc = FilterScanRegions(/*skipMapped=*/false);
    if (stats) {
        stats->regionsTotal     = acc.regionsTotal;
        stats->regionsScanned   = acc.regionsScanned;
        stats->regionsSkipImage = acc.skipImage;
        stats->regionsSkipStack = acc.skipStack;
        stats->bytesScanned     = acc.bytesScanned;
        stats->threadStacks     = acc.threadStacks;
    }

    const std::size_t stride = req.alignment ? req.alignment : typeSize;
    auto chunks = BuildScanChunks(acc.regions, typeSize, stride);

    std::atomic<std::size_t> readFailureBytes{0};
    auto matches = RunParallelScan<OwnMemory::Vector<ValueScanCandidate>>(
        chunks, req.limit, readFailureBytes,
        [&req](const std::uint8_t* base, std::size_t scanSize,
               ChunkHits<ValueScanCandidate>& local, std::size_t cap) -> std::size_t {
            return ScanValueChunkSafe(base, scanSize, req, local, cap);
        });
    if (stats) stats->readFailureBytes = readFailureBytes.load();
    return matches;
}

// ---------- String (byte-sequence) scan -------------------------------------
//
// CE-style UTF-16 / UTF-8 / ASCII search. The caller pre-encodes the
// needle into bytes (e.g. wstring → UTF-16LE bytes); this scanner just
// looks for that byte sequence in committed RW memory.

namespace {

template <typename Hits>
bool ScanStringWindow(const std::uint8_t* buf, const std::uint8_t* origBase,
                      std::size_t size,
                      const std::uint8_t* needle, std::size_t needleSize,
                      std::size_t stride,
                      Hits& matches,
                      std::size_t limit) {
    if (size < needleSize) return true;
    const std::size_t end = size - needleSize;
    std::size_t i = 0;
#if defined(_M_X64) || defined(_M_IX86)
    // AVX2 anchor scan. Broadcast needle[0], test 32 bytes per step with
    // cmpeq_epi8, then verify each candidate with the SAME memcmp the scalar path
    // uses → hits are byte-identical. Only stride-aligned candidate starts are
    // accepted (matching the scalar `i += stride` grid: 1 for ASCII/UTF-8, 2 for
    // UTF-16), so the SIMD finds exactly the scalar's match set. Runtime-gated; the
    // scalar loop handles the final < 32-byte tail. Works on x64 + x86 (byte logic
    // is bitness-agnostic; a 32-bit AVX2 CPU still has YMM).
    if (g_useAvx2) {
        const __m256i first = _mm256_set1_epi8(static_cast<char>(needle[0]));
        for (; i + 32 <= size; i += 32) {
            __m256i v = _mm256_loadu_si256(reinterpret_cast<const __m256i*>(buf + i));
            unsigned int mask = static_cast<unsigned int>(
                _mm256_movemask_epi8(_mm256_cmpeq_epi8(v, first)));
            while (mask) {
                unsigned long lane;
                _BitScanForward(&lane, mask);
                const std::size_t cand = i + lane;
                // cand <= end ⇒ cand + needleSize <= size (end = size - needleSize).
                if (cand % stride == 0 && cand <= end &&
                    std::memcmp(buf + cand, needle, needleSize) == 0) {
                    StringScanCandidate c{};
                    c.addr   = origBase + cand;
                    c.length = needleSize;
                    matches.push_back(c);
                    if (matches.size() >= limit) return true;
                }
                mask &= mask - 1;   // clear lowest set bit
            }
        }
        // Advance `i` to the next multiple of `stride` so the scalar
        // tail stays on the `0, stride, 2*stride, ...` alignment grid when
        // `stride` does not divide 32 (e.g. 3, 5, 6, 7, 64).
        if (stride > 1u) {
            const std::size_t rem = i % stride;
            if (rem != 0u) {
                const std::size_t delta = stride - rem;
                if (delta > end || i > end - delta) return true;
                i += delta;
            }
        }
    }
#endif
    for (; i <= end; i += stride) {
        if (std::memcmp(buf + i, needle, needleSize) == 0) {
            StringScanCandidate c{};
            c.addr   = origBase + i;
            c.length = needleSize;
            matches.push_back(c);
            if (matches.size() >= limit) return true;
        }
    }
    return true;
}

// Compares live memory with `expected` without copying it to the heap.
bool EqualsLiveMemory(const std::uint8_t* addr, const std::uint8_t* expected,
                      std::size_t size) noexcept {
    std::uint8_t block[1024];
    while (size > 0) {
        const std::size_t n = std::min(size, sizeof(block));
        if (!ReadSeh(addr, block, n) || std::memcmp(block, expected, n) != 0) return false;
        addr += n;
        expected += n;
        size -= n;
    }
    return true;
}

// Scans one chunk for the needle in stride-aligned windows, each reading far
// enough past the positions it owns to hold the whole needle (or its probe, see
// kMaxWindowOverlap). Returns the bytes it could not read.
std::size_t ScanStringChunkSafe(const std::uint8_t* base, std::size_t size,
                         const std::uint8_t* needle, std::size_t needleSize,
                         std::size_t stride,
                         ChunkHits<StringScanCandidate>& matches,
                         std::size_t limit) {
    if (needleSize == 0u || size < needleSize) return 0;
    const std::size_t step      = AlignedWindowStep(stride);
    const std::size_t probeSize = std::min(needleSize, kMaxWindowOverlap);
    // A step wider than the window owns its first position and no other.
    const std::size_t maxCopy   = std::min(step, kScanWindowBytes) + probeSize - 1u;
    std::uint8_t scratch[kScanWindowBytes + kMaxWindowOverlap];
    std::vector<StringScanCandidate> probeHits;
    std::size_t failed = 0;

    const auto scan = [&](const std::uint8_t* window, const std::uint8_t* origBase, std::size_t length) {
        if (matches.size() >= limit) return;
        if (probeSize == needleSize) {
            ScanStringWindow(window, origBase, length, needle, needleSize, stride, matches, limit);
            return;
        }
        probeHits.clear();
        ScanStringWindow(window, origBase, length, needle, probeSize, stride, probeHits,
                         static_cast<std::size_t>(-1));
        for (StringScanCandidate hit : probeHits) {
            const auto* at = static_cast<const std::uint8_t*>(hit.addr);
            if (static_cast<std::size_t>(base + size - at) < needleSize) break;
            if (!EqualsLiveMemory(at + probeSize, needle + probeSize, needleSize - probeSize)) continue;
            hit.length = needleSize;
            matches.push_back(hit);
            if (matches.size() >= limit) return;
        }
    };

    for (std::size_t off = 0; off < size && matches.size() < limit; off += step) {
        const std::size_t rem = size - off;
        if (rem < needleSize) break;
        failed += ScanReadable(base + off, scratch, std::min<std::size_t>(rem, maxCopy), stride,
                               [&](std::size_t start, std::size_t length) {
            scan(scratch + start, base + off + start, length);
        });
    }
    return failed;
}

}  // namespace

bool ScanStringSpan(const std::uint8_t* base, std::size_t size,
                    const std::uint8_t* needle, std::size_t needleSize,
                    std::size_t stride,
                    std::vector<StringScanCandidate>& matches,
                    std::size_t limit) {
    if (base == nullptr || needle == nullptr || needleSize == 0u || limit == 0u) {
        return true;
    }
    if (stride == 0u) stride = 1u;
    if (matches.size() >= limit) return true;
    return ScanStringWindow(base, base, size, needle, needleSize, stride, matches, limit);
}

std::vector<StringScanCandidate> ScanForString(const StringScanRequest& req,
                                                ValueScanStats* stats) {
    if (req.needle.empty() || req.limit == 0) return {};

    std::size_t stride = req.alignment;
    if (stride == 0) {
        stride = (req.encoding == StringEncoding::Utf16Le) ? 2u : 1u;
    }

    AcceptedRegions acc = FilterScanRegions(/*skipMapped=*/false);
    if (stats) {
        stats->regionsTotal     = acc.regionsTotal;
        stats->regionsScanned   = acc.regionsScanned;
        stats->regionsSkipImage = acc.skipImage;
        stats->regionsSkipStack = acc.skipStack;
        stats->bytesScanned     = acc.bytesScanned;
        stats->threadStacks     = acc.threadStacks;
    }

    // elemSize = needle length; BuildScanChunks' tail overlap (needleSize-1)
    // catches needles straddling a chunk seam — reported once, owned by the
    // chunk holding the needle's first byte.
    auto chunks = BuildScanChunks(acc.regions, req.needle.size(), stride);

    const std::uint8_t* needle     = req.needle.data();
    const std::size_t   needleSize = req.needle.size();
    std::atomic<std::size_t> readFailureBytes{0};
    auto matches = RunParallelScan<std::vector<StringScanCandidate>>(
        chunks, req.limit, readFailureBytes,
        [needle, needleSize, stride](
            const std::uint8_t* base, std::size_t scanSize,
            ChunkHits<StringScanCandidate>& local, std::size_t cap) -> std::size_t {
            return ScanStringChunkSafe(base, scanSize, needle, needleSize, stride, local, cap);
        });
    if (stats) stats->readFailureBytes = readFailureBytes.load();
    return matches;
}

}  // namespace Discrete::Memory
