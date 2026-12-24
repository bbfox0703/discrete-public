// MonoGenericGuard.cpp — implementation.

#include "MonoGenericGuard.h"

#include "../shared/Memory.h"
#include "../shared/OpenGenericGuard.h"
#include "../shared/SehFilter.h"
#include "MonoResolver.h"

#include <windows.h>

#include <cstdint>

namespace Discrete::Mono {

namespace {

#pragma warning(push)
#pragma warning(disable: 4509)
template <typename R, typename A>
R SehCall(R (*fn)(A), A arg) {
    __try { return fn(arg); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return R{}; }
}
MonoType* SehSigNextParam(fn_signature_get_params fn, MonoMethodSignature* sig, void** iter) {
    __try { return fn(sig, iter); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
MonoClassField* SehNextField(fn_class_get_fields fn, MonoClass* k, void** iter) {
    __try { return fn(k, iter); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
const MonoTableInfo* SehTableInfo(fn_image_get_table_info fn, MonoImage* img, int table) {
    __try { return fn(img, table); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
bool SehRowCol(fn_metadata_decode_row_col fn, const MonoTableInfo* t, int row0, std::uint32_t col,
               std::uint32_t* out) {
    __try { *out = fn(t, row0, col); return true; }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return false; }
}
const char* SehHeapPtr(fn_metadata_heap fn, MonoImage* img, std::uint32_t index) {
    __try { return fn(img, index); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
#pragma warning(pop)

template <typename A>
Shared::ExportAnswer Ask(int (*fn)(A), A arg) {
    if (fn == nullptr) return Shared::ExportAnswer::Unbound;
    return (SehCall(fn, arg) != 0) ? Shared::ExportAnswer::Yes : Shared::ExportAnswer::No;
}

int ElementType(MonoType* type) {
    const auto& r = GetResolver();
    if (type == nullptr || r.type_get_type == nullptr) return Shared::kElementTypeUnknown;
    return SehCall(r.type_get_type, type);
}

bool SignatureHasMVar(MonoMethod* method) {
    const auto& r = GetResolver();
    if (r.method_signature == nullptr || r.type_get_type == nullptr) return false;
    MonoMethodSignature* sig = SehCall(r.method_signature, method);
    if (sig == nullptr) return false;
    if (r.signature_get_return_type != nullptr &&
        ElementType(SehCall(r.signature_get_return_type, sig)) == Shared::kElementTypeMVar) {
        return true;
    }
    if (r.signature_get_params == nullptr) return false;
    void* iter = nullptr;
    for (;;) {
        MonoType* pt = SehSigNextParam(r.signature_get_params, sig, &iter);
        if (pt == nullptr) return false;
        if (ElementType(pt) == Shared::kElementTypeMVar) return true;
    }
}

// Reads the MethodDef row of `method`. Exact for every method that has one.
Shared::ExportAnswer DeclaredGeneric(MonoClass* klass, MonoMethod* method) {
    constexpr std::uint32_t kSignatureColumn = 4;  // ECMA-335 §II.22.26
    constexpr auto kUnknown = Shared::ExportAnswer::Unbound;
    const auto& r = GetResolver();
    if (klass == nullptr || r.method_get_token == nullptr || r.class_get_image == nullptr ||
        r.image_get_table_info == nullptr || r.table_info_get_rows == nullptr ||
        r.metadata_decode_row_col == nullptr || r.metadata_blob_heap == nullptr) {
        return kUnknown;
    }
    const std::uint32_t token = SehCall(r.method_get_token, method);
    const std::uint32_t row   = token & 0x00FFFFFFu;
    if ((token & 0xFF000000u) != MonoTokenMethodDef || row == 0u) return kUnknown;
    MonoImage* image = SehCall(r.class_get_image, klass);
    const MonoTableInfo* table = (image != nullptr) ? SehTableInfo(r.image_get_table_info, image, MonoTableMethod)
                                                    : nullptr;
    // The decoder asserts on a row the table does not have.
    if (table == nullptr || static_cast<std::int64_t>(row) > SehCall(r.table_info_get_rows, table)) return kUnknown;
    std::uint32_t index = 0;
    if (!SehRowCol(r.metadata_decode_row_col, table, static_cast<int>(row - 1u), kSignatureColumn, &index)) {
        return kUnknown;
    }
    const char* blob = SehHeapPtr(r.metadata_blob_heap, image, index);
    std::uint8_t head[Shared::kMethodSignaturePrefix] = {};
    std::size_t  got = 0;
    while (blob != nullptr && got < sizeof(head) && Memory::SafeReadBytes(blob + got, &head[got], 1)) ++got;
    return Shared::MethodSignatureIsGeneric(head, got);
}

// Whether an own or inherited field is a type parameter, or a struct that holds one;
// `instanceOnly` leaves static fields out. The depth bounds a corrupt chain; real ones are far shorter.
bool StorageUsesParameter(MonoClass* klass, int depth, bool instanceOnly) {
    const auto& r = GetResolver();
    if (r.class_get_fields == nullptr || r.field_get_type == nullptr || r.type_get_type == nullptr) return false;
    for (; klass != nullptr && depth > 0; --depth) {
        void* iter = nullptr;
        while (MonoClassField* f = SehNextField(r.class_get_fields, klass, &iter)) {
            if (instanceOnly && r.field_get_flags != nullptr && (SehCall(r.field_get_flags, f) & 0x10u) != 0) continue;
            MonoType* type = SehCall(r.field_get_type, f);
            const int element = ElementType(type);
            if (element == Shared::kElementTypeVar || element == Shared::kElementTypeMVar) return true;
            if (element != Shared::kElementTypeGenericInst || r.class_from_mono_type == nullptr ||
                r.class_is_valuetype == nullptr) {
                continue;
            }
            MonoClass* fc = SehCall(r.class_from_mono_type, type);
            if (fc != nullptr && fc != klass && SehCall(r.class_is_valuetype, fc) != 0 &&
                StorageUsesParameter(fc, depth - 1, instanceOnly)) {
                return true;
            }
        }
        klass = (r.class_get_parent != nullptr) ? SehCall(r.class_get_parent, klass) : nullptr;
    }
    return false;
}

}  // namespace

bool IsOpenGenericClass(MonoClass* klass) {
    if (klass == nullptr) return false;
    const auto& r = GetResolver();
    Shared::ClassGenericFacts f;
    f.isGeneric = Ask(r.class_is_generic, klass);
    if (f.isGeneric == Shared::ExportAnswer::Unbound) {
        f.isInflated = Ask(r.class_is_inflated, klass);
        if (r.class_get_type != nullptr) f.elementType = ElementType(SehCall(r.class_get_type, klass));
        if (r.class_get_name != nullptr) {
            if (const char* name = SehCall(r.class_get_name, klass)) f.name = name;
        }
    }
    return Shared::IsOpenGenericClass(f);
}

bool IsOpenConstructedClass(MonoClass* klass) {
    if (klass == nullptr) return false;
    const auto& r = GetResolver();
    const bool definition = IsOpenGenericClass(klass);
    const Shared::ExportAnswer open = Ask(r.class_is_open_constructed, klass);
    int element = Shared::kElementTypeUnknown;
    bool storage = false;
    if (!definition && open == Shared::ExportAnswer::Unbound) {
        if (r.class_get_type != nullptr) element = ElementType(SehCall(r.class_get_type, klass));
        storage = StorageUsesParameter(klass, 16, /*instanceOnly=*/false);
    }
    return Shared::IsOpenConstructedClass(open, definition, element, storage);
}

bool IsOpenLayout(MonoClass* klass) {
    return IsOpenGenericClass(klass) && StorageUsesParameter(klass, 16, /*instanceOnly=*/true);
}

bool IsOpenGenericMethod(MonoClass* klass, MonoMethod* method) {
    if (method == nullptr) return false;
    constexpr auto kUnknown = Shared::ExportAnswer::Unbound;
    const Shared::ExportAnswer runtime  = Ask(GetResolver().method_is_generic, method);
    const Shared::ExportAnswer declared = (runtime == kUnknown) ? DeclaredGeneric(klass, method) : kUnknown;
    const bool hasMVar = runtime == kUnknown && declared == kUnknown && SignatureHasMVar(method);
    return Shared::IsOpenGenericMethod(runtime, declared, hasMVar);
}

}  // namespace Discrete::Mono
