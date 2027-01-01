// MonoExceptionText.h — readable text of managed strings and exceptions.
#pragma once

#include "../shared/CallReturnValue.h"
#include "MonoTypes.h"

#include <cstdint>
#include <string>

namespace Discrete::Mono {

// The System.String at `object`, which must not be null.
Shared::StringText ReadStringText(std::uintptr_t object);

// `Type: message`, or the type alone when there is no message.
std::string FormatException(MonoObject* exc);

}  // namespace Discrete::Mono
