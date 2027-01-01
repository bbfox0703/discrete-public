// FieldXrefHelpers.h — runtime-independent logic behind MonoFieldXref and
// IL2CPPFieldXref: MemberRef matching over raw metadata rows, overflow-safe IL
// switch decoding, enclosing-method attribution over x64 unwind data, and
// value-type instance-offset adjustment.
//
// Header-only so dll_core_test can exercise it on both x64 and x86 without a
// live Unity runtime.
#pragma once

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <string>
#include <vector>

namespace Discrete::FieldXref {

// ECMA-335 metadata token table prefixes (high byte).
inline constexpr std::uint32_t kTokenTableMask = 0xFF000000u;
inline constexpr std::uint32_t kTokenFieldDef  = 0x04000000u;
inline constexpr std::uint32_t kTokenMemberRef = 0x0A000000u;

inline constexpr bool IsFieldDefToken(std::uint32_t tok) noexcept {
    return (tok & kTokenTableMask) == kTokenFieldDef;
}

inline constexpr bool IsMemberRefToken(std::uint32_t tok) noexcept {
    return (tok & kTokenTableMask) == kTokenMemberRef;
}

// Overflow-safe IL `switch` instruction advance (1 opcode + 4-byte
// count + 4 * count int32 jump targets). Returns 0 if truncated or if
// `count * 4` would overflow size_t (notably on 32-bit x86).
inline constexpr std::size_t SafeIlSwitchAdvance(std::uint32_t count,
                                                 std::size_t remaining) noexcept {
    if (remaining < 5u) return 0u;
    const std::size_t maxCount = (remaining - 5u) / 4u;
    if (static_cast<std::size_t>(count) > maxCount) return 0u;
    return 5u + static_cast<std::size_t>(count) * 4u;
}

// ---------------------------------------------------------------------------
// MemberRef (0x0Axxxxxx) matching
// ---------------------------------------------------------------------------
//
// Decided from the raw metadata rows, never through mono_field_from_token: that
// export aborts the process when the referenced type or field cannot be loaded
// (an assertion, not an access violation, so no SEH frame can contain it), and
// a scanned image may well reference a type that is not shipped. It also needs
// a generic context to resolve `Foo<!0>`, which the row comparison does not.

// ECMA-335 §II.22 table ids and column positions used below.
inline constexpr int kTableTypeRef   = 0x01;
inline constexpr int kTableMemberRef = 0x0A;
inline constexpr int kTableTypeSpec  = 0x1B;

inline constexpr int kTypeRefScope     = 0;
inline constexpr int kTypeRefName      = 1;
inline constexpr int kTypeRefNamespace = 2;
inline constexpr int kMemberRefClass   = 0;
inline constexpr int kMemberRefName    = 1;
inline constexpr int kTypeSpecBlob     = 0;

// The scanned image is the image that declares the target field.
struct MemberRefTarget {
    std::uint32_t typeDefRow = 0;  // 1-based TypeDef row of the declaring type; 0 = unknown
    std::string   ns;
    std::string   className;       // "Outer/Inner" form
    std::string   fieldName;
};

enum class MemberRefMatch {
    No,
    Yes,
    Unknown,  // a row, string or blob needed for the answer could not be read
};

// ECMA-335 §II.23.2 compressed unsigned integer. Advances `pos` on success.
inline bool ReadCompressedUInt(const std::uint8_t* p, std::size_t size,
                               std::size_t& pos, std::uint32_t& out) noexcept {
    if (pos >= size) return false;
    const std::uint8_t b0 = p[pos];
    if ((b0 & 0x80u) == 0u) {
        out = b0;
        pos += 1u;
        return true;
    }
    if ((b0 & 0xC0u) == 0x80u) {
        if (size - pos < 2u) return false;
        out = (static_cast<std::uint32_t>(b0 & 0x3Fu) << 8) | p[pos + 1u];
        pos += 2u;
        return true;
    }
    if ((b0 & 0xE0u) == 0xC0u) {
        if (size - pos < 4u) return false;
        out = (static_cast<std::uint32_t>(b0 & 0x1Fu) << 24) |
              (static_cast<std::uint32_t>(p[pos + 1u]) << 16) |
              (static_cast<std::uint32_t>(p[pos + 2u]) << 8) |
              p[pos + 3u];
        pos += 4u;
        return true;
    }
    return false;
}

// A TypeRef names a type of this image only when its outermost resolution scope
// is the module itself; an AssemblyRef / ModuleRef scope is another image.
template <typename Metadata>
inline MemberRefMatch MatchTypeRefRow(Metadata& md, std::uint32_t row,
                                      const MemberRefTarget& target) {
    std::string full;
    for (int depth = 0; depth < 16; ++depth) {
        std::uint32_t scope = 0u, nameIdx = 0u;
        std::string name;
        if (row == 0u || row > md.Rows(kTableTypeRef) ||
            !md.Cell(kTableTypeRef, row, kTypeRefScope, scope) ||
            !md.Cell(kTableTypeRef, row, kTypeRefName, nameIdx) ||
            !md.String(nameIdx, name)) {
            return MemberRefMatch::Unknown;
        }
        full = full.empty() ? name : name + "/" + full;
        const std::uint32_t tag = scope & 3u;
        if (tag == 3u) {  // enclosing TypeRef
            row = scope >> 2;
            continue;
        }
        if (tag != 0u) return MemberRefMatch::No;
        std::uint32_t nsIdx = 0u;
        std::string ns;
        if (!md.Cell(kTableTypeRef, row, kTypeRefNamespace, nsIdx) || !md.String(nsIdx, ns)) {
            return MemberRefMatch::Unknown;
        }
        return (ns == target.ns && full == target.className) ? MemberRefMatch::Yes
                                                             : MemberRefMatch::No;
    }
    return MemberRefMatch::Unknown;
}

inline MemberRefMatch MatchTypeDefRow(std::uint32_t row, const MemberRefTarget& target) noexcept {
    if (target.typeDefRow == 0u) return MemberRefMatch::Unknown;
    return (row == target.typeDefRow) ? MemberRefMatch::Yes : MemberRefMatch::No;
}

// `Foo<int>` and the open `Foo<!0>` are both GENERICINST over the same
// definition, so every instantiation matches the declaring type.
template <typename Metadata>
inline MemberRefMatch MatchTypeSpecRow(Metadata& md, std::uint32_t row,
                                       const MemberRefTarget& target) {
    std::uint32_t blobIdx = 0u;
    if (row == 0u || row > md.Rows(kTableTypeSpec) ||
        !md.Cell(kTableTypeSpec, row, kTypeSpecBlob, blobIdx)) {
        return MemberRefMatch::Unknown;
    }
    std::uint8_t buf[32] = {};
    const std::size_t got = md.Blob(blobIdx, buf, sizeof(buf));
    std::size_t pos = 0u;
    std::uint32_t len = 0u;
    if (!ReadCompressedUInt(buf, got, pos, len)) return MemberRefMatch::Unknown;
    const std::size_t end = (len < got - pos) ? pos + len : got;

    constexpr std::uint8_t kValueType = 0x11u, kClass = 0x12u, kGenericInst = 0x15u;
    constexpr std::uint8_t kCModReqd = 0x1Fu, kCModOpt = 0x20u;
    while (pos < end && (buf[pos] == kCModReqd || buf[pos] == kCModOpt)) {
        ++pos;
        std::uint32_t ignored = 0u;
        if (!ReadCompressedUInt(buf, end, pos, ignored)) return MemberRefMatch::Unknown;
    }
    if (pos < end && buf[pos] == kGenericInst) ++pos;
    if (pos >= end) return MemberRefMatch::Unknown;
    if (buf[pos] != kValueType && buf[pos] != kClass) return MemberRefMatch::No;
    ++pos;
    std::uint32_t coded = 0u;
    if (!ReadCompressedUInt(buf, end, pos, coded)) return MemberRefMatch::Unknown;
    switch (coded & 3u) {
        case 0u: return MatchTypeDefRow(coded >> 2, target);
        case 1u: return MatchTypeRefRow(md, coded >> 2, target);
        default: return MemberRefMatch::Unknown;
    }
}

// `Metadata` reads one image:
//   std::uint32_t Rows(int table);
//   bool Cell(int table, std::uint32_t row1, int col, std::uint32_t& out);
//   bool String(std::uint32_t heapIndex, std::string& out);
//   std::size_t Blob(std::uint32_t heapIndex, std::uint8_t* dst, std::size_t cap);
//     -- copies from the blob's length prefix on, returns the bytes copied.
template <typename Metadata>
inline MemberRefMatch MatchMemberRefField(Metadata& md, std::uint32_t token,
                                          const MemberRefTarget& target) {
    if (!IsMemberRefToken(token)) return MemberRefMatch::No;
    const std::uint32_t row = token & 0x00FFFFFFu;
    std::uint32_t nameIdx = 0u, parent = 0u;
    std::string name;
    // The row bound is checked before any Cell call: the runtime's decoder
    // asserts on an out-of-range row.
    if (row == 0u || row > md.Rows(kTableMemberRef) ||
        !md.Cell(kTableMemberRef, row, kMemberRefName, nameIdx) ||
        !md.String(nameIdx, name)) {
        return MemberRefMatch::Unknown;
    }
    if (name != target.fieldName) return MemberRefMatch::No;
    if (!md.Cell(kTableMemberRef, row, kMemberRefClass, parent)) return MemberRefMatch::Unknown;
    // MemberRefParent coded index, §II.24.2.6.
    switch (parent & 7u) {
        case 0u: return MatchTypeDefRow(parent >> 3, target);
        case 1u: return MatchTypeRefRow(md, parent >> 3, target);
        case 4u: return MatchTypeSpecRow(md, parent >> 3, target);
        default: return MemberRefMatch::No;  // ModuleRef / MethodDef parents hold no class field
    }
}

// Advisory for a walk that met operands it could not decide. Independent of how
// many rows matched: a partial result must not pass for a complete one.
inline std::string IncompleteMemberRefNote(std::size_t unresolved, bool metadataApiBound) {
    if (!metadataApiBound) {
        return "This Mono runtime does not export the metadata row API, so references "
               "through MemberRef (0x0A) tokens (fields of generic types) were not "
               "checked; the list may be incomplete.";
    }
    return std::to_string(unresolved) +
           " MemberRef (0x0A) operand(s) could not be decoded from the metadata; the "
           "list may be incomplete.";
}

// ---------------------------------------------------------------------------
// x64 unwind data
// ---------------------------------------------------------------------------

// IMAGE_RUNTIME_FUNCTION_ENTRY, redeclared so the x86 test build sees it too.
struct RuntimeFunctionEntry {
    std::uint32_t beginRva  = 0;
    std::uint32_t endRva    = 0;
    std::uint32_t unwindRva = 0;
};

// The unwind entry that covers an address. A function may own several: the
// compiler puts the code after a late register save (shrink wrapping) or a cold
// block into a secondary entry chained to the first, so `begin` is a method
// entry point only for the primary one. `owner` always is.
struct FunctionFragment {
    std::uintptr_t begin = 0;
    std::uintptr_t end   = 0;
    std::uintptr_t owner = 0;
};

inline constexpr int kMaxUnwindChain = 32;

// Follow `rf` to its primary entry. `read(rva, dst, size)` copies image memory.
// Returns false when a link cannot be read; `primary` is then unspecified.
template <typename ReadFn>
inline bool ResolvePrimaryFunction(const RuntimeFunctionEntry& rf, ReadFn&& read,
                                   RuntimeFunctionEntry& primary) {
    constexpr std::uint32_t kIndirect      = 1u;  // unwindRva points at another table entry
    constexpr std::uint8_t  kFlagChainInfo = 4u;  // UNW_FLAG_CHAININFO
    RuntimeFunctionEntry cur = rf;
    for (int depth = 0; depth < kMaxUnwindChain; ++depth) {
        RuntimeFunctionEntry next;
        if ((cur.unwindRva & kIndirect) != 0u) {
            if (!read(cur.unwindRva & ~kIndirect, &next, sizeof(next))) return false;
            cur = next;
            continue;
        }
        // UNWIND_INFO: version:3 flags:5, prolog size, code count, frame; then
        // the 2-byte unwind codes padded to an even count; then the parent entry.
        std::uint8_t header[4] = {};
        if (!read(cur.unwindRva, header, sizeof(header))) return false;
        if (((header[0] >> 3) & kFlagChainInfo) == 0u) {
            primary = cur;
            return true;
        }
        const std::uint32_t codeSlots = (static_cast<std::uint32_t>(header[2]) + 1u) & ~1u;
        if (!read(cur.unwindRva + 4u + codeSlots * 2u, &next, sizeof(next))) return false;
        cur = next;
    }
    return false;
}

// End of the code that starts at `start` and belongs to the function `start`
// opens: the primary fragment plus the chained fragments laid out directly
// behind it. 0 when `start` is not a primary entry. Stops past `limit`.
template <typename LookupFn>
inline std::uintptr_t ContiguousFunctionEnd(std::uintptr_t start, std::uintptr_t limit,
                                            LookupFn&& lookup) {
    FunctionFragment frag;
    if (!lookup(start, frag) || frag.begin != start || frag.owner != start || frag.end <= start) {
        return 0u;
    }
    std::uintptr_t end = frag.end;
    while (end < limit) {
        FunctionFragment next;
        if (!lookup(end, next) || next.owner != start || next.begin != end || next.end <= end) break;
        end = next.end;
    }
    return end;
}

// Enclosing-method attribution over the unwind table.
//
// `Index` is a random-access container whose elements expose `std::uintptr_t
// address`, sorted ascending by it. `lookup(addr, FunctionFragment&)` returns true iff the unwind
// table covers `addr`.
//
// Rules:
//   1. If `lookup(ip)` succeeds, `idx` MUST contain the fragment's owner. A hit
//      inside another assembly's interleaved AOT function has an owner that is
//      not in `idx` and is rejected instead of misattributed to the preceding
//      method.
//   2. If it fails (leaf function with no unwind entry): take the largest
//      `entry.address <= ip` within kLeafFallbackMaxBytes, unless `entry` itself
//      has an unwind entry that ends at or before `ip`.
inline constexpr std::size_t kLeafFallbackMaxBytes = 256u;

template <typename Index, typename LookupFn>
inline const typename Index::value_type* FindEnclosingMethodExact(const Index& idx,
                                                                  std::uintptr_t ip,
                                                                  LookupFn&& lookup) {
    using Entry = typename Index::value_type;
    if (idx.empty()) return nullptr;

    FunctionFragment frag;
    if (lookup(ip, frag)) {
        if (ip < frag.begin || ip >= frag.end) return nullptr;
        auto it = std::lower_bound(
            idx.begin(), idx.end(), frag.owner,
            [](const Entry& e, std::uintptr_t value) {
                return e.address < value;
            });
        return (it != idx.end() && it->address == frag.owner) ? &(*it) : nullptr;
    }

    auto it = std::upper_bound(
        idx.begin(), idx.end(), ip,
        [](std::uintptr_t value, const Entry& e) {
            return value < e.address;
        });
    if (it == idx.begin()) return nullptr;
    --it;
    if (ip - it->address >= kLeafFallbackMaxBytes) return nullptr;

    FunctionFragment entryFrag;
    if (lookup(it->address, entryFrag) && ip >= entryFrag.end) return nullptr;
    return &(*it);
}

// Where the code of the method at `start` ends at the latest: the next address in `idx`
// (sorted as above), 0 when `start` is the last one. Identical methods are folded into one
// body, so the entry after a method may have the same address.
template <typename Index>
inline std::uintptr_t NextMethodAddress(const Index& idx, std::uintptr_t start) {
    using Entry = typename Index::value_type;
    const auto it = std::upper_bound(
        idx.begin(), idx.end(), start,
        [](std::uintptr_t value, const Entry& e) { return value < e.address; });
    return it != idx.end() ? it->address : 0u;
}

// IL2CPP `il2cpp_field_get_offset` includes the boxed Il2CppObject header
// (`kObjectHeader`, 0x10 on x64 / 0x08 on x86) even on value types (structs),
// whereas AOT instance methods on structs receive an UNBOXED `this` pointer.
// Subtract `objectHeaderBytes` for value-type declaring classes so the AOT
// displacement scanner matches the real `[this + disp]` encoding.
inline constexpr std::size_t ComputeIl2CppInstanceScanOffset(
    std::size_t metadataFieldOffset,
    bool declaringClassIsValueType,
    std::size_t objectHeaderBytes) noexcept {
    if (declaringClassIsValueType && metadataFieldOffset >= objectHeaderBytes) {
        return metadataFieldOffset - objectHeaderBytes;
    }
    return metadataFieldOffset;
}

// The instance kernel matches operands that encode a displacement. Offset 0 is
// encoded without one, and anything past a plausible object size is a
// thread-static / open-generic sentinel.
inline constexpr bool InstanceOffsetIsScannable(std::size_t offset) noexcept {
    return offset != 0u && offset <= 0x10000u;
}

}  // namespace Discrete::FieldXref
