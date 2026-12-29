// MonoTypeParser.h — converts MonoType* into a readable string (e.g.
// "System.Int32", "MyNs.Foo[]", "System.Collections.Generic.List`1<...>").
// Backed by mono_type_get_name, whose C string goes back to the runtime's own
// allocator, so callers always get a std::string.
#pragma once

#include "MonoTypes.h"

#include <string>

namespace Discrete::Mono {

std::string TypeName(MonoType* type);

}  // namespace Discrete::Mono
