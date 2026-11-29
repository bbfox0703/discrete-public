// OwnMemory.h — memory of this DLL that its own scans do not look at.
//
// Every scan walks the whole process, the DLL's own heap included. A heap
// allocation that holds an object-header word (an Il2CppClass* or a MonoVTable*,
// or a copy of game memory that contains one) is therefore found as an instance
// of that class, and stays findable after it is freed. Containers of such words
// live here instead: in blocks taken from VirtualAlloc and listed in a registry
// that Memory::EnumerateCommittedRegions consults.
//
// Two ways to use it:
//   * OwnMemory::Vector / Map / Set — for values of any lifetime. They share one
//     process-wide arena.
//   * OwnMemory::Arena with the std::pmr containers — for one walk. Everything
//     goes back to the OS when the arena goes away, which a 32-bit game needs.
//
// Allocation failure throws std::bad_alloc, as the heap does.
#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <functional>
#include <memory_resource>
#include <mutex>
#include <new>
#include <shared_mutex>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

namespace Discrete::OwnMemory {

// ---------------------------------------------------------------------------
// Registry
// ---------------------------------------------------------------------------

// Holds off every block allocation and release while alive, so one walk over the
// address space sees either all of a block or none of it. Do not allocate from
// this module while holding one.
class RegistrySnapshot {
public:
    RegistrySnapshot();
    // True when `allocationBase` (MEMORY_BASIC_INFORMATION::AllocationBase) is
    // one of our blocks.
    bool Owns(const void* allocationBase) const noexcept;

private:
    std::shared_lock<std::shared_mutex> lock_;
};

struct Usage {
    std::size_t blocks = 0;
    std::size_t bytes  = 0;
};
Usage GetUsage();

// ---------------------------------------------------------------------------
// Arena
// ---------------------------------------------------------------------------

// Thread-safe. Requests up to kMaxPooledBytes are carved out of shared blocks and
// recycled per size class (16-byte steps, then powers of two); a larger one gets
// a block of its own, given back as soon as it is freed.
class Arena final : public std::pmr::memory_resource {
public:
    Arena() = default;
    ~Arena() override;
    Arena(const Arena&)            = delete;
    Arena& operator=(const Arena&) = delete;

private:
    void* do_allocate(std::size_t bytes, std::size_t alignment) override;
    void  do_deallocate(void* p, std::size_t bytes, std::size_t alignment) override;
    bool  do_is_equal(const std::pmr::memory_resource& other) const noexcept override {
        return this == &other;
    }

    struct FreeNode { FreeNode* next; };
    struct Block {
        void*  base;
        Block* next;
    };

    static constexpr std::size_t kGranule        = 16u;
    static constexpr std::size_t kFineBytes      = 1024u;
    static constexpr std::size_t kFineClasses    = kFineBytes / kGranule;
    static constexpr std::size_t kCoarseClasses  = 5u;   // 2 KiB .. 32 KiB
    static constexpr std::size_t kMaxPooledBytes = kFineBytes << kCoarseClasses;

    // Size class of a pooled request; `size` becomes the class's size.
    static std::size_t ClassOf(std::size_t& size) noexcept;

    std::mutex                                            mu_;
    std::array<FreeNode*, kFineClasses + kCoarseClasses>  free_{};
    Block*                                                blocks_  = nullptr;
    std::uint8_t*                                         bump_    = nullptr;
    std::uint8_t*                                         bumpEnd_ = nullptr;
};

// The process-wide arena. Never destroyed. A container with static lifetime must
// be leaked (NewLeaked): process exit kills the other threads first, and one of
// them may have held the arena lock that a destructor would wait for.
Arena& Shared();

// ---------------------------------------------------------------------------
// Containers over Shared()
// ---------------------------------------------------------------------------

// Stateless, unlike std::pmr::polymorphic_allocator: a copy or a default
// construction cannot fall back to the heap.
template <typename T>
struct Allocator {
    using value_type = T;

    Allocator() noexcept = default;
    template <typename U>
    Allocator(const Allocator<U>&) noexcept {}

    T* allocate(std::size_t n) {
        if (n > static_cast<std::size_t>(-1) / sizeof(T)) throw std::bad_array_new_length();
        return static_cast<T*>(Shared().allocate(n * sizeof(T), alignof(T)));
    }
    void deallocate(T* p, std::size_t n) noexcept {
        Shared().deallocate(p, n * sizeof(T), alignof(T));
    }
    template <typename U>
    bool operator==(const Allocator<U>&) const noexcept { return true; }
};

// An object that is never destroyed, for state that holds such words inline.
template <typename T>
T* NewLeaked() {
    return ::new (Shared().allocate(sizeof(T), alignof(T))) T();
}

template <typename T>
using Vector = std::vector<T, Allocator<T>>;
template <typename K, typename V>
using Map = std::unordered_map<K, V, std::hash<K>, std::equal_to<K>, Allocator<std::pair<const K, V>>>;
template <typename K>
using Set = std::unordered_set<K, std::hash<K>, std::equal_to<K>, Allocator<K>>;

}  // namespace Discrete::OwnMemory
