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
    __except (Seh::MemoryAccessExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return R{}; }
}
MonoType* SehSigNextParam(fn_signature_get_params fn, MonoMethodSignature* sig, void** iter) {
    __try { return fn(sig, iter); }
    __except (Seh::MemoryAccessExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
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

bool IsOpenGenericMethod(MonoMethod* method) {
    if (method == nullptr) return false;
    const auto& r = GetResolver();
    const Shared::ExportAnswer a = Ask(r.method_is_generic, method);
    const bool hasMVar = (a == Shared::ExportAnswer::Unbound) && SignatureHasMVar(method);
    return Shared::IsOpenGenericMethod(a, hasMVar);
}

}  // namespace Discrete::Mono
