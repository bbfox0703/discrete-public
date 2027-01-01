// CallReturnValue.h — what a callMethod reply says about the value the method returned.
//
// Header-only and runtime-independent, so that the backends answer alike. A `Read` is
// `bool(std::uintptr_t from, void* to, std::size_t bytes)`, false when the range cannot be read.
#pragma once

#include "ExportHelpers.h"
#include "ManagedLayout.h"
#include "ManagedString.h"

#include <nlohmann/json.hpp>

#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <string>
#include <utility>
#include <vector>

namespace Discrete::Shared {

struct StringText {
    std::string utf8;
    std::string problem;  // why `utf8` is not the string's text; empty when it is
};

// The text of the System.String at `object`, which must not be null. A string over the limit is
// refused rather than cut: a caller that parses the text could not tell a part from the whole.
template <typename Read>
StringText ReadStringText(std::uintptr_t object, Read&& rd) {
    const auto refuse = [object](const std::string& why) {
        char at[32];
        std::snprintf(at, sizeof(at), "0x%016llX", static_cast<unsigned long long>(object));
        return StringText{{}, "string not returned: " + why + "; the object is at " + at};
    };

    std::int32_t length = 0;
    if (!rd(object + ManagedLayout::kStringLengthOffset, &length, sizeof(length)))
        return refuse("its length cannot be read");
    if (length < 0 || length > ManagedString::kMaxStringChars) {
        return refuse("it has " + std::to_string(length) + " characters, and the limit is " +
                      std::to_string(ManagedString::kMaxStringChars));
    }
    std::vector<std::uint16_t> chars(static_cast<std::size_t>(length));
    if (length > 0 && !rd(object + ManagedLayout::kStringCharsOffset, chars.data(), chars.size() * 2u))
        return refuse("its " + std::to_string(length) + " characters cannot be read");
    return {std::move(ExportHelpers::DecodeUtf16(chars.data(), chars.size()).utf8), {}};
}

// `returnValue`. JSON has no number for a NaN or an infinity (nlohmann writes null), so they go
// as the strings that a float argument takes.
template <typename Return>
nlohmann::json CallReturnValueJson(const Return& ret) {
    using Kind = typename Return::Kind;
    switch (ret.kind) {
    case Kind::Bool:        return ret.i64 != 0;
    case Kind::SignedInt:   return ret.i64;
    case Kind::UnsignedInt: return ret.u64;
    case Kind::Float:
        if (std::isnan(ret.f)) return "NaN";
        if (std::isinf(ret.f)) return ret.f > 0.0 ? "Infinity" : "-Infinity";
        return ret.f;
    case Kind::Address: {
        char hex[32];
        std::snprintf(hex, sizeof(hex), "0x%016llX", static_cast<unsigned long long>(ret.u64));
        return hex;
    }
    case Kind::String:
        if (!ret.note.empty()) return nullptr;
        return ret.s;
    case Kind::Void:
    case Kind::NullString:
    case Kind::ValueStruct:
    case Kind::Unsupported:
        return nullptr;
    }
    return nullptr;
}

}  // namespace Discrete::Shared
