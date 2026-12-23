// OpenGenericGuard.h — decides whether a class or method still lacks type
// arguments. Such a method can be neither compiled nor invoked, and such a class
// has no vtable.
//
// Header-only and runtime-independent: the backends feed it the answers of
// whatever exports their runtime has, dll_core_test feeds it every combination.
#pragma once

#include <cstddef>
#include <cstdint>
#include <string_view>

namespace Discrete::Shared {

// Answer of an optional runtime export.
enum class ExportAnswer { Unbound, No, Yes };

// CLR element types (ECMA-335 §II.23.1.16) the fallbacks look at.
inline constexpr int kElementTypeUnknown     = -1;
inline constexpr int kElementTypeVar         = 0x13;
inline constexpr int kElementTypeGenericInst = 0x15;
inline constexpr int kElementTypeMVar        = 0x1E;

struct ClassGenericFacts {
    ExportAnswer     isGeneric   = ExportAnswer::Unbound;  // *_class_is_generic
    ExportAnswer     isInflated  = ExportAnswer::Unbound;  // *_class_is_inflated
    int              elementType = kElementTypeUnknown;    // of the class's own type
    std::string_view name;
};

// A closed instantiation (`List<int>`) is not open. Its class name is the same
// backtick-arity name as the definition's, so the name alone decides only when
// no export can tell the two apart.
inline bool IsOpenGenericClass(const ClassGenericFacts& f) noexcept {
    if (f.isGeneric != ExportAnswer::Unbound) return f.isGeneric == ExportAnswer::Yes;
    if (f.isInflated == ExportAnswer::Yes || f.elementType == kElementTypeGenericInst) return false;
    return f.name.find('`') != std::string_view::npos;
}

// Wider than IsOpenGenericClass: a class whose storage depends on a type parameter
// nobody has filled in. Besides the definition (`Cell<T>`) that is an instantiation
// over parameters, such as the base class of `Grid<T> : Cell<T[]>`, and the
// parameter itself.
//
// `storageUsesParameter`: some own or inherited field has a type parameter as its
// type. Only consulted when the runtime cannot answer.
inline bool IsOpenConstructedClass(ExportAnswer isOpenConstructed, bool isOpenGeneric, int elementType,
                                   bool storageUsesParameter) noexcept {
    if (isOpenGeneric) return true;
    if (isOpenConstructed != ExportAnswer::Unbound) return isOpenConstructed == ExportAnswer::Yes;
    return elementType == kElementTypeVar || elementType == kElementTypeMVar || storageUsesParameter;
}

// Longest prefix of a signature blob MethodSignatureIsGeneric looks at.
inline constexpr std::size_t kMethodSignaturePrefix = 5;

// Whether a MethodDef's signature blob (ECMA-335 §II.23.2.1), length prefix
// included, declares type parameters. Unbound when `size` bytes do not reach the
// calling convention.
inline ExportAnswer MethodSignatureIsGeneric(const std::uint8_t* blob, std::size_t size) noexcept {
    constexpr std::uint8_t kGeneric = 0x10;
    if (size == 0) return ExportAnswer::Unbound;
    // Compressed length: 0xxxxxxx is one byte, 10xxxxxx two, 110xxxxx four.
    const std::size_t at = (blob[0] & 0x80u) == 0 ? 1u : (blob[0] & 0x40u) == 0 ? 2u : 4u;
    if (at >= size) return ExportAnswer::Unbound;
    return (blob[at] & kGeneric) != 0 ? ExportAnswer::Yes : ExportAnswer::No;
}

// `declaredGeneric`: what the method's own metadata says. `signatureHasMVar`: some
// parameter or the return type is a bare method type parameter; blind to nested uses
// (`List<T>`, `T[]`), so it is consulted last, for a method without metadata.
inline bool IsOpenGenericMethod(ExportAnswer isGeneric, ExportAnswer declaredGeneric,
                                bool signatureHasMVar) noexcept {
    if (isGeneric != ExportAnswer::Unbound) return isGeneric == ExportAnswer::Yes;
    if (declaredGeneric != ExportAnswer::Unbound) return declaredGeneric == ExportAnswer::Yes;
    return signatureHasMVar;
}

}  // namespace Discrete::Shared
