// MonoGenericGuard.cpp — implementation.

#include "MonoGenericGuard.h"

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

// Whether an own or inherited field is a type parameter, or a struct that holds one.
// The depth bounds a corrupt chain; real ones are far shorter.
bool StorageUsesParameter(MonoClass* klass, int depth) {
    const auto& r = GetResolver();
    if (r.class_get_fields == nullptr || r.field_get_type == nullptr || r.type_get_type == nullptr) return false;
    for (; klass != nullptr && depth > 0; --depth) {
        void* iter = nullptr;
        while (MonoClassField* f = SehNextField(r.class_get_fields, klass, &iter)) {
            MonoType* type = SehCall(r.field_get_type, f);
            const int element = ElementType(type);
            if (element == Shared::kElementTypeVar || element == Shared::kElementTypeMVar) return true;
            if (element != Shared::kElementTypeGenericInst || r.class_from_mono_type == nullptr ||
                r.class_is_valuetype == nullptr) {
                continue;
            }
            MonoClass* fc = SehCall(r.class_from_mono_type, type);
            if (fc != nullptr && fc != klass && SehCall(r.class_is_valuetype, fc) != 0 &&
                StorageUsesParameter(fc, depth - 1)) {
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
        storage = StorageUsesParameter(klass, 16);
    }
    return Shared::IsOpenConstructedClass(open, definition, element, storage);
}

bool IsOpenGenericMethod(MonoMethod* method) {
    if (method == nullptr) return false;
    const auto& r = GetResolver();
    const Shared::ExportAnswer a = Ask(r.method_is_generic, method);
    const bool hasMVar = (a == Shared::ExportAnswer::Unbound) && SignatureHasMVar(method);
    return Shared::IsOpenGenericMethod(a, hasMVar);
}

}  // namespace Discrete::Mono
