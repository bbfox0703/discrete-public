// ManagedLayout.h — managed-object byte offsets that scale with pointer width.
//
// Mono and IL2CPP share the same managed-object layout convention:
//
//   MonoObject / Il2CppObject prefix:
//     +0          vtable*         (sizeof(void*))
//     +sizeof(void*)  sync block  (sizeof(void*))
//   = header is 2 * sizeof(void*) bytes (16 on x64, 8 on x86).
//
//   MonoString / Il2CppString (reference type — header + fixed body):
//     +header          length          (int32, always 4 bytes)
//     +header + 4      chars[0]        (uint16 UTF-16 units)
//
//   MonoArray / Il2CppArray (SZARRAY — single-dimension):
//     +header                  bounds*    (sizeof(void*) — NULL for SZARRAY)
//     +header + sizeof(void*)  max_length (uintptr_t — total length)
//     +header + 2*sizeof(void*) vector[0] (first element)
//
//   System.Exception (IL2CPP, and Mono class libraries that name the field
//   `_message`; an old mono.dll orders the fields differently, so on Mono look the
//   field up by name):
//     +header          _className   (MonoString* / Il2CppString*)   legacy, often null
//     +header + ptr    _message     (MonoString* / Il2CppString*)   ← we read this
//     +header + 2*ptr  _data        (IDictionary*)
//     +header + 3*ptr  _innerException
//
// The offsets are constexpr expressions in sizeof(void*) so the same source
// compiles correctly for the x64 and the x86 Mono backend — no per-arch macros.
// IL2CPP is x64-only (no shipping 32-bit targets) and shares them.
#pragma once

#include <cstddef>
#include <cstdint>
#include <type_traits>

namespace Discrete::ManagedLayout {

inline constexpr std::size_t kPointerSize = sizeof(void*);

// MonoObject / Il2CppObject header (vtable + sync). 16 on x64, 8 on x86.
inline constexpr std::size_t kObjectHeader = 2 * kPointerSize;

// MonoString — int32 length at start of body, UTF-16 chars right after.
inline constexpr std::size_t kStringLengthOffset = kObjectHeader;
inline constexpr std::size_t kStringCharsOffset  = kObjectHeader + sizeof(std::int32_t);

// MonoArray (SZARRAY) — bounds*, max_length (uintptr_t), vector[].
inline constexpr std::size_t kArrayBoundsOffset    = kObjectHeader;
inline constexpr std::size_t kArrayMaxLengthOffset = kObjectHeader + kPointerSize;
inline constexpr std::size_t kArrayDataOffset      = kObjectHeader + 2 * kPointerSize;

// System.Exception._message in the layout above. On Mono this is the fallback for
// a field lookup that found nothing.
inline constexpr std::size_t kExceptionMessageOffset = kObjectHeader + kPointerSize;

// ECMA-335 FieldAttributes flags used across both Mono and IL2CPP walkers.
inline constexpr std::uint32_t kFieldAttrStatic  = 0x10u;
inline constexpr std::uint32_t kFieldAttrLiteral = 0x40u;

// Normalize any runtime field offset (int on Mono, size_t on IL2CPP where
// THREAD_STATIC_FIELD_OFFSET is (size_t)-1) into a unified int32_t with -1 as
// the sentinel for thread-static / invalid offsets.
template <typename T>
inline constexpr std::int32_t NormalizeFieldOffset32(T raw) noexcept {
    if constexpr (std::is_signed_v<T>) {
        if (raw < 0) return -1;
        if constexpr (sizeof(T) > 4) {
            if (static_cast<std::int64_t>(raw) > 0x7FFFFFFFLL) return -1;
        }
        return static_cast<std::int32_t>(raw);
    } else {
        if (raw > static_cast<T>(0x7FFFFFFFu)) return -1;
        return static_cast<std::int32_t>(raw);
    }
}

enum class StaticFieldStorageKind : int {
    Regular = 0,
    NotStatic,
    Literal,
    ThreadStatic,
};

// Classify whether a field has addressable per-domain/per-class static storage.
// Rejects non-static fields, ECMA-335 Literal (const) fields which have
// no static storage (offset 0 or -1 would alias slot 0 or underflow base-1),
// and [ThreadStatic] fields whose offset sentinel is -1 / (size_t)-1.
inline constexpr StaticFieldStorageKind ClassifyStaticFieldStorage(
    std::uint32_t flags, std::int32_t normalizedOffset) noexcept {
    if ((flags & kFieldAttrStatic) == 0u) return StaticFieldStorageKind::NotStatic;
    if ((flags & kFieldAttrLiteral) != 0u) return StaticFieldStorageKind::Literal;
    if (normalizedOffset < 0) return StaticFieldStorageKind::ThreadStatic;
    return StaticFieldStorageKind::Regular;
}

inline constexpr const char* StaticFieldStorageReason(StaticFieldStorageKind kind) noexcept {
    switch (kind) {
        case StaticFieldStorageKind::Regular:      return "";
        case StaticFieldStorageKind::NotStatic:    return "not_static";
        case StaticFieldStorageKind::Literal:      return "literal";
        case StaticFieldStorageKind::ThreadStatic: return "thread_static";
    }
    return "unknown";
}

struct StaticFieldFacts {
    std::uint32_t flags  = 0;
    std::int32_t  offset = -1;  // normalised, see NormalizeFieldOffset32
};

struct StaticStorageResult {
    StaticFieldStorageKind kind = StaticFieldStorageKind::NotStatic;
    StaticFieldFacts       facts;
    bool                   prepared = false;  // `prepare` ran and succeeded
};

// Where a static field lives, on a runtime that only knows once `prepare()` has
// created the class's static storage: Mono replaces the offset of a special
// static ([ThreadStatic], [ContextStatic]) with -1 while it creates the runtime
// vtable, and until then the field carries an ordinary layout offset. So the
// facts are read again afterwards. `prepare` is skipped when the first read
// already rules the field out.
template <typename ReadFn, typename PrepareFn>
inline StaticStorageResult ResolveStaticStorage(ReadFn&& read, PrepareFn&& prepare) {
    StaticStorageResult r;
    r.facts = read();
    r.kind  = ClassifyStaticFieldStorage(r.facts.flags, r.facts.offset);
    if (r.kind != StaticFieldStorageKind::Regular) return r;
    r.prepared = prepare();
    if (!r.prepared) return r;
    r.facts = read();
    r.kind  = ClassifyStaticFieldStorage(r.facts.flags, r.facts.offset);
    return r;
}

}  // namespace Discrete::ManagedLayout
