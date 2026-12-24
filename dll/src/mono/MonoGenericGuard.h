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

// `klass` is an open generic definition whose layout depends on the type argument: an
// own or inherited instance field is of a type parameter, or a struct that holds one.
// Mono lays a definition out with a reference in that place, so its offsets are those
// of an instantiation over classes. Without such a field they hold for every one.
bool IsOpenLayout(MonoClass* klass);

// `method`, declared by `klass`, has type parameters of its own (`GetComponent<T>()`).
bool IsOpenGenericMethod(MonoClass* klass, MonoMethod* method);

}  // namespace Discrete::Mono
