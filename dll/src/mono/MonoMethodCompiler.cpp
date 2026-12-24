// MonoMethodCompiler.cpp — implementation.

#include "MonoMethodCompiler.h"

#include "../shared/Logger.h"
#include "../shared/MagicStrings.h"
#include "../shared/Memory.h"
#include "../shared/RuntimeHealth.h"
#include "../shared/SehFilter.h"
#include "MonoExceptionText.h"
#include "MonoGenericGuard.h"
#include "MonoResolver.h"

#include <windows.h>

#include <atomic>
#include <cstdint>

namespace Discrete::Mono {

namespace {

constexpr std::uint32_t kMethodStatic   = 0x0010u;
constexpr std::uint32_t kMethodAbstract = 0x0400u;

#pragma warning(push)
#pragma warning(disable: 4509)
MonoImage* SehGetCorlib(fn_get_corlib fn) {
    __try { return fn(); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
MonoClass* SehClassFromName(fn_class_from_name fn, MonoImage* img, const char* ns, const char* name) {
    __try { return fn(img, ns, name); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
MonoMethod* SehMethodFromName(fn_class_get_method_from_name fn, MonoClass* k, const char* name, int params) {
    __try { return fn(k, name, params); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
std::uint32_t SehMethodFlags(fn_method_get_flags fn, MonoMethod* m) {
    std::uint32_t iflags = 0;
    __try { return fn(m, &iflags); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return 0u; }
}
void* SehCompile(fn_compile_method fn, MonoMethod* m) {
    __try { return fn(m); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("mono_compile_method", GetExceptionCode());
        return nullptr;
    }
}
MonoObject* SehInvokeStatic(fn_runtime_invoke fn, MonoMethod* m, void** params, MonoObject** exc) {
    __try { return fn(m, nullptr, params, exc); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) {
        RuntimeHealth::MarkRuntimeFault("mono_compile_method", GetExceptionCode());
        return nullptr;
    }
}
void* SehUnbox(fn_object_unbox fn, MonoObject* o) {
    __try { return fn(o); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
#pragma warning(pop)

// `static IntPtr RuntimeMethodHandle.GetFunctionPointer(IntPtr)`: corlib's own
// wrapper around mono_compile_method. Null when the game's corlib is stripped of it.
MonoMethod* ManagedCompiler() {
    static std::atomic<MonoMethod*> cached{nullptr};
    if (MonoMethod* m = cached.load(std::memory_order_acquire)) return m;

    const auto& r = GetResolver();
    if (r.get_corlib == nullptr || r.class_from_name == nullptr || r.class_get_method_from_name == nullptr ||
        r.method_get_flags == nullptr || r.runtime_invoke == nullptr || r.object_unbox == nullptr) {
        return nullptr;
    }
    MonoImage* corlib = SehGetCorlib(r.get_corlib);
    if (corlib == nullptr) return nullptr;
    MonoClass* k = SehClassFromName(r.class_from_name, corlib, "System", "RuntimeMethodHandle");
    if (k == nullptr) return nullptr;
    MonoMethod* m = SehMethodFromName(r.class_get_method_from_name, k, "GetFunctionPointer", 1);
    if (m == nullptr || (SehMethodFlags(r.method_get_flags, m) & kMethodStatic) == 0u) return nullptr;
    cached.store(m, std::memory_order_release);
    return m;
}

void WarnUnguardedOnce() {
    static std::atomic<bool> warned{false};
    if (warned.exchange(true, std::memory_order_relaxed)) return;
    Log::Write(MagicStrings::LogCategoryWalk,
        "WARN: this game's class library has no RuntimeMethodHandle.GetFunctionPointer, so methods are compiled "
        "directly; on this old Mono a method whose static constructor fails can close the game");
}

}  // namespace

CompileOutcome CompileMethod_Attached(MonoClass* klass, MonoMethod* method) {
    CompileOutcome out;
    const auto& r = GetResolver();
    if (method == nullptr || r.compile_method == nullptr) {
        out.reason = "no method, or mono_compile_method is not exported";
        return out;
    }
    // A fault may have left the loader lock held: the next compile would wait for it for ever.
    if (RuntimeHealth::HasFaulted()) {
        out.reason = RuntimeHealth::FormatReason();
        return out;
    }
    if (r.method_get_flags != nullptr && (SehMethodFlags(r.method_get_flags, method) & kMethodAbstract) != 0u) {
        out.reason = "abstract or interface method: it has no code of its own";
        return out;
    }
    if (IsOpenGenericClass(klass) || IsOpenGenericMethod(klass, method)) {
        out.reason = "open generic: it has no code until its type parameters are filled in";
        return out;
    }

    if (MonoMethod* compiler = ManagedCompiler()) {
        void*       handle    = method;
        void*       params[1] = {&handle};
        MonoObject* exc       = nullptr;
        MonoObject* boxed     = SehInvokeStatic(r.runtime_invoke, compiler, params, &exc);
        if (exc != nullptr) {
            out.exception = FormatException(exc);
            out.reason    = "compiling raised " + out.exception;
            return out;
        }
        void* value = (boxed != nullptr) ? SehUnbox(r.object_unbox, boxed) : nullptr;
        if (value != nullptr) (void)Memory::SafeReadBytes(value, &out.address, sizeof(out.address));
    } else {
        // Refusing here would leave such a game without any method address.
        if (r.moduleName == MagicStrings::ModuleMonoLegacy) WarnUnguardedOnce();
        out.address = SehCompile(r.compile_method, method);
    }
    if (out.address == nullptr) {
        out.reason = RuntimeHealth::HasFaulted() ? RuntimeHealth::FormatReason()
                                                 : "the runtime returned no code address";
    }
    return out;
}

}  // namespace Discrete::Mono
