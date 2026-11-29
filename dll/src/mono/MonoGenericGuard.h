// MonoGenericGuard.h — open-generic checks to run before mono_compile_method /
// mono_runtime_invoke. Caller holds a ThreadAttachGuard.
#pragma once

#include "MonoTypes.h"

namespace Discrete::Mono {

// `klass` is an open generic definition (`Singleton<T>`), not an instantiation.
bool IsOpenGenericClass(MonoClass* klass);

// `method` has type parameters of its own (`GetComponent<T>()`).
bool IsOpenGenericMethod(MonoMethod* method);

}  // namespace Discrete::Mono
