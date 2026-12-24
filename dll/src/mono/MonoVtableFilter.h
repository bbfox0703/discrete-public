// MonoVtableFilter.h — MonoVTable* alignment and structural validation. Pure and
// header-only, so every heap walk and the offline x64/x86 self-tests enforce
// identical vtable criteria.
#pragma once

#include <cstddef>
#include <cstdint>

namespace Discrete::Mono {

// MonoVTable* is pointer-aligned (4 on x86, 8 on x64): on 32-bit Mono,
// classes implementing any interface prepend a 19-slot IMT (19 * 4 = 76 bytes,
// 4 mod 8) ahead of the vtable inside an 8-byte-aligned mempool.
inline constexpr std::uintptr_t kMonoVtableAlignMask    = alignof(void*) - 1;
inline constexpr std::uintptr_t kMinPlausibleVtableAddr = 0x10000u;
inline constexpr std::size_t    kMonoVtableDomainOffset = 2u * sizeof(std::uintptr_t);

inline constexpr bool IsAlignedMonoVtablePtr(std::uintptr_t addr) noexcept {
    return addr != 0 && (addr & kMonoVtableAlignMask) == 0;
}

inline constexpr bool IsPlausibleMonoVtableCandidate(std::uintptr_t addr) noexcept {
    return IsAlignedMonoVtablePtr(addr) && addr >= kMinPlausibleVtableAddr;
}

// Unified structural check for a MonoVTable header:
//   * vtAddr is pointer-aligned and >= 0x10000
//   * vt[+0] (MonoClass*) is 8-byte aligned and >= 0x10000
//   * vt[+2*ptr] (MonoDomain*) equals the process's non-null rootDomainAddr
// Rejects MonoType / RuntimeTypeHandle / internal structs whose +0 holds a
// MonoClass*.
inline constexpr bool ValidateMonoVtableHeader(std::uintptr_t vtAddr,
                                               std::uintptr_t klassAt0,
                                               std::uintptr_t domainAt2Ptr,
                                               std::uintptr_t rootDomainAddr) noexcept {
    if (!IsPlausibleMonoVtableCandidate(vtAddr)) return false;
    if (klassAt0 < kMinPlausibleVtableAddr || (klassAt0 & 7u) != 0) return false;
    if (rootDomainAddr == 0 || domainAt2Ptr != rootDomainAddr) return false;
    return true;
}

// What a runtime puts at the start of an object. `objectAlign`: every object starts at
// a multiple of it. `lockWord`: the word behind the vtable keeps its state in the two
// low bits, so a bare pointer there is none.
struct MonoObjectLayout {
    std::uintptr_t objectAlign = 8u;
    bool           lockWord    = false;

    // bdwgc hands out granules of two pointers. The legacy mono.dll has an older
    // collector and keeps a plain pointer to the monitor.
    static constexpr MonoObjectLayout Of(bool isBdwgc) noexcept {
        return isBdwgc ? MonoObjectLayout{2u * sizeof(void*), true} : MonoObjectLayout{};
    }
};

// How far into a MonoClass its pointers are looked at, in words.
inline constexpr std::size_t kMonoClassHeadWords = 64u;

// Whether the word at `addr`, known to be a vtable pointer, can start an object. The
// runtime keeps the same pointer in its own tables, in the same kind of memory:
//   * the list of all vtables of a domain has another vtable behind it;
//   * MonoClassRuntimeInfo {max_domain, vtables[]} is pointed to by the class itself,
//     a little below the vtable word, where no pointer to an object ever goes;
//   * constants in compiled code have code or a bare pointer behind them.
// `isVtable(word)`; `readClassHead(dst)` copies kMonoClassHeadWords words of the
// object's class and returns false when they cannot be read.
template <typename IsVtableFn, typename ReadClassHeadFn>
bool CanBeMonoObjectHeader(std::uintptr_t addr, std::uintptr_t syncWord, const MonoObjectLayout& layout,
                           IsVtableFn&& isVtable, ReadClassHeadFn&& readClassHead) {
    if ((addr & (layout.objectAlign - 1u)) != 0u) return false;
    if (syncWord != 0u) {
        const auto wide = static_cast<std::uint64_t>(syncWord);
        if ((wide >> 47) != 0u) return false;   // not a user-mode address
        if (layout.lockWord && (wide >> 32) != 0u && (syncWord & 3u) == 0u) return false;
        if (isVtable(syncWord)) return false;
    }
    std::uintptr_t head[kMonoClassHeadWords];
    if (!readClassHead(head)) return true;
    constexpr std::uintptr_t kInfoReach = 4u * sizeof(void*);
    for (const std::uintptr_t word : head) {
        if (word < addr && addr - word <= kInfoReach) return false;
    }
    return true;
}

// Whether the objects a heap walk found are still instances of `expectedKlass`: the
// collector may have reused an address since. Reads memory only. `read(addr, dst, n)`
// is a guarded read. A vtable outlives the walk, so the one seen last is not followed
// again.
class MonoInstanceCheck {
public:
    explicit MonoInstanceCheck(std::uintptr_t expectedKlass) noexcept : klass_(expectedKlass) {}

    template <typename ReadFn>
    bool IsLive(std::uintptr_t object, ReadFn&& read) {
        std::uintptr_t vtable = 0;
        if (!read(object, &vtable, sizeof(vtable))) return false;
        if (vtable != 0 && vtable == knownVtable_) return true;
        if (!IsPlausibleMonoVtableCandidate(vtable)) return false;
        std::uintptr_t klass = 0;   // the first field of a MonoVTable
        if (!read(vtable, &klass, sizeof(klass)) || klass != klass_) return false;
        knownVtable_ = vtable;
        return true;
    }

private:
    std::uintptr_t klass_;
    std::uintptr_t knownVtable_ = 0;
};

}  // namespace Discrete::Mono
