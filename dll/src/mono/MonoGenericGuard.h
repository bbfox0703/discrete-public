// MonoGenericGuard.h — open-generic checks to run before mono_compile_method,
// mono_runtime_invoke and mono_class_vtable. Caller holds a ThreadAttachGuard.
#pragma once

#include "MonoTypes.h"

namespace Discrete::Mono {

// `klass` is an open generic definition (`Singleton<T>`), not an instantiation.
bool IsOpenGenericClass(MonoClass* klass);

// `klass` has no vtable because a type parameter is still open: a definition, an
// instantiation over parameters, or a parameter. mono_class_vtable does not return
// an error for one, it aborts the process, and no SEH filter can stop that.
bool IsOpenConstructedClass(MonoClass* klass);

// `method`, declared by `klass`, has type parameters of its own (`GetComponent<T>()`).
bool IsOpenGenericMethod(MonoClass* klass, MonoMethod* method);

}  // namespace Discrete::Mono
