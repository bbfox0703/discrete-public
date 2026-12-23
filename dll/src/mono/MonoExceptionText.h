// MonoExceptionText.h — readable text of managed strings and exceptions.
#pragma once

#include "MonoTypes.h"

#include <cstdint>
#include <string>

namespace Discrete::Mono {

// The System.String at `strPtr` (a MonoString*) as UTF-8. "" for null and for
// anything that does not read as a string.
std::string DecodeManagedString(std::uintptr_t strPtr);

// `Type: message`, or the type alone when there is no message.
std::string FormatException(MonoObject* exc);

}  // namespace Discrete::Mono
