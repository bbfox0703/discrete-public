// MonoExceptionText.cpp — implementation.

#include "MonoExceptionText.h"

#include "../shared/ManagedLayout.h"
#include "../shared/Memory.h"
#include "../shared/SehFilter.h"
#include "MonoResolver.h"

#include <windows.h>

#include <cstddef>
#include <cstring>

namespace Discrete::Mono {

namespace {

const char* SafeStr(const char* s) { return s ? s : ""; }

#pragma warning(push)
#pragma warning(disable: 4509)
template <typename R, typename A>
R SehCall(R (*fn)(A), A arg) {
    __try { return fn(arg); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return R{}; }
}
MonoClassField* SehNextField(fn_class_get_fields fn, MonoClass* k, void** iter) {
    __try { return fn(k, iter); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
#pragma warning(pop)

// Where System.Exception keeps its message. The field is `_message` in newer class
// libraries and `message`, at another offset, in the one of an old mono.dll. The
// depth bounds a corrupt chain.
std::size_t MessageOffset(MonoClass* k) {
    const auto& r = GetResolver();
    if (r.class_get_parent != nullptr && r.class_get_fields != nullptr && r.class_get_name != nullptr &&
        r.field_get_name != nullptr && r.field_get_offset != nullptr) {
        for (int depth = 0; k != nullptr && depth < 32; ++depth, k = SehCall(r.class_get_parent, k)) {
            if (std::strcmp(SafeStr(SehCall(r.class_get_name, k)), "Exception") != 0) continue;
            void* iter = nullptr;
            while (MonoClassField* f = SehNextField(r.class_get_fields, k, &iter)) {
                const char* name = SafeStr(SehCall(r.field_get_name, f));
                if (std::strcmp(name, "_message") != 0 && std::strcmp(name, "message") != 0) continue;
                const int offset = SehCall(r.field_get_offset, f);
                if (offset > 0) return static_cast<std::size_t>(offset);
            }
        }
    }
    return ManagedLayout::kExceptionMessageOffset;
}

}  // namespace

Shared::StringText ReadStringText(std::uintptr_t object) {
    return Shared::ReadStringText(object, [](std::uintptr_t a, void* dst, std::size_t n) {
        return Memory::SafeReadBytes(reinterpret_cast<void*>(a), dst, n);
    });
}

std::string FormatException(MonoObject* exc) {
    if (exc == nullptr) return {};

    const auto& r = GetResolver();
    std::string typeName = "System.Exception";
    MonoClass* excClass = nullptr;
    if (r.object_get_class != nullptr) {
        MonoClass* k = SehCall(r.object_get_class, exc);
        excClass = k;
        if (k != nullptr) {
            std::string ns;
            std::string nm;
            if (r.class_get_namespace != nullptr) ns = SafeStr(SehCall(r.class_get_namespace, k));
            if (r.class_get_name      != nullptr) nm = SafeStr(SehCall(r.class_get_name, k));
            if (!nm.empty()) typeName = ns.empty() ? nm : (ns + "." + nm);
        }
    }

    std::uintptr_t msgPtr = 0;
    auto rd = [](std::uintptr_t a, void* dst, std::size_t n) {
        return Memory::SafeReadBytes(reinterpret_cast<void*>(a), dst, n);
    };
    if (rd(reinterpret_cast<std::uintptr_t>(exc) + MessageOffset(excClass),
           &msgPtr, sizeof(msgPtr)) &&
        msgPtr != 0) {
        const std::string msg = ReadStringText(msgPtr).utf8;
        if (!msg.empty()) return typeName + ": " + msg;
    }
    return typeName;
}

}  // namespace Discrete::Mono
