// OwnMemory.cpp — implementation.

#include "OwnMemory.h"

#include <windows.h>

#include <algorithm>

namespace Discrete::OwnMemory {

namespace {

// Address space is the scarce resource of a 32-bit game.
constexpr std::size_t kBlockBytes = (sizeof(void*) == 8) ? 1024u * 1024u : 256u * 1024u;
// VirtualAlloc hands out address space in units of this size.
constexpr std::size_t kReserveGranularity = 64u * 1024u;
constexpr std::size_t kBlockHeaderBytes   = 64u;

struct BlockInfo {
    std::uintptr_t base;
    std::size_t    bytes;
};

struct Registry {
    std::shared_mutex      mu;
    std::vector<BlockInfo> blocks;  // sorted by base
};
// Leaked: blocks are still released while static destructors run.
Registry& registry() {
    static Registry* r = new Registry();
    return *r;
}

bool BaseLess(const BlockInfo& a, std::uintptr_t base) noexcept { return a.base < base; }

// Commits `bytes` and lists them, as one step for anyone holding a snapshot.
void* CommitBlock(std::size_t bytes) {
    Registry& r = registry();
    std::unique_lock<std::shared_mutex> lock(r.mu);
    r.blocks.reserve(r.blocks.size() + 1u);   // nothing may throw once committed
    void* p = ::VirtualAlloc(nullptr, bytes, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
    if (p == nullptr) throw std::bad_alloc();
    const auto base = reinterpret_cast<std::uintptr_t>(p);
    r.blocks.insert(std::lower_bound(r.blocks.begin(), r.blocks.end(), base, BaseLess),
                    BlockInfo{base, bytes});
    return p;
}

void ReleaseBlock(void* p) noexcept {
    Registry& r = registry();
    std::unique_lock<std::shared_mutex> lock(r.mu);
    const auto base = reinterpret_cast<std::uintptr_t>(p);
    const auto it = std::lower_bound(r.blocks.begin(), r.blocks.end(), base, BaseLess);
    if (it != r.blocks.end() && it->base == base) r.blocks.erase(it);
    ::VirtualFree(p, 0, MEM_RELEASE);
}

std::size_t RoundUp(std::size_t bytes, std::size_t to) {
    if (bytes > static_cast<std::size_t>(-1) - (to - 1u)) throw std::bad_alloc();
    return (bytes + to - 1u) & ~(to - 1u);
}

}  // namespace

RegistrySnapshot::RegistrySnapshot() : lock_(registry().mu) {}

bool RegistrySnapshot::Owns(const void* allocationBase) const noexcept {
    const Registry& r = registry();
    const auto base = reinterpret_cast<std::uintptr_t>(allocationBase);
    const auto it = std::lower_bound(r.blocks.begin(), r.blocks.end(), base, BaseLess);
    return it != r.blocks.end() && it->base == base;
}

Usage GetUsage() {
    Registry& r = registry();
    std::shared_lock<std::shared_mutex> lock(r.mu);
    Usage u;
    u.blocks = r.blocks.size();
    for (const BlockInfo& b : r.blocks) u.bytes += b.bytes;
    return u;
}

Arena::~Arena() {
    for (Block* b = blocks_; b != nullptr; ) {
        Block* next = b->next;
        ReleaseBlock(b->base);
        b = next;
    }
}

std::size_t Arena::ClassOf(std::size_t& size) noexcept {
    if (size == 0u) size = 1u;
    if (size <= kFineBytes) {
        size = (size + kGranule - 1u) & ~(kGranule - 1u);
        return size / kGranule - 1u;
    }
    std::size_t cls = kFineClasses, bytes = kFineBytes * 2u;
    while (bytes < size) {
        bytes *= 2u;
        ++cls;
    }
    size = bytes;
    return cls;
}

void* Arena::do_allocate(std::size_t bytes, std::size_t alignment) {
    if (bytes > kMaxPooledBytes || alignment > kGranule) {
        if (alignment > kReserveGranularity) throw std::bad_alloc();
        return CommitBlock(RoundUp(bytes == 0u ? 1u : bytes, kReserveGranularity));
    }
    std::size_t size = bytes;
    const std::size_t slot = ClassOf(size);

    std::lock_guard<std::mutex> lock(mu_);
    if (FreeNode* n = free_[slot]) {
        free_[slot] = n->next;
        return n;
    }
    if (static_cast<std::size_t>(bumpEnd_ - bump_) < size) {
        // The tail of the old block is abandoned; it is under kMaxPooledBytes.
        auto* base = static_cast<std::uint8_t*>(CommitBlock(kBlockBytes));
        auto* b    = reinterpret_cast<Block*>(base);
        b->base = base;
        b->next = blocks_;
        blocks_ = b;
        bump_    = base + kBlockHeaderBytes;
        bumpEnd_ = base + kBlockBytes;
    }
    void* p = bump_;
    bump_ += size;
    return p;
}

void Arena::do_deallocate(void* p, std::size_t bytes, std::size_t alignment) {
    if (p == nullptr) return;
    if (bytes > kMaxPooledBytes || alignment > kGranule) {
        ReleaseBlock(p);
        return;
    }
    std::size_t size = bytes;
    const std::size_t slot = ClassOf(size);
    std::lock_guard<std::mutex> lock(mu_);
    auto* n = static_cast<FreeNode*>(p);
    n->next = free_[slot];
    free_[slot] = n;
}

Arena& Shared() {
    static Arena* a = new Arena();
    return *a;
}

}  // namespace Discrete::OwnMemory
