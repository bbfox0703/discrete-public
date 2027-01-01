// RefineRange.h — the bounds of a group scan's `range`, fitted to one field or width.
//
// A slot can hold fields of several widths, and its range is one pair of numbers. A
// bound outside a field's type says nothing against the field's value, so it moves to
// the nearest value the type has.
#pragma once

#include "ExportHelpers.h"
#include "Memory.h"

#include <nlohmann/json.hpp>

#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <type_traits>

namespace Discrete::RefineRange {

// The smallest T that is not below `v` (`lower`), or the largest that is not above it.
// False when there is none, or when `v` is not a number.
template <typename T>
bool FitBound(const nlohmann::json& v, bool lower, T& out) {
    namespace EH = ExportHelpers;
    constexpr T kMin = std::numeric_limits<T>::lowest();
    constexpr T kMax = (std::numeric_limits<T>::max)();
    // `v` is beyond every T on the side of `d`'s sign.
    const auto outside = [&](double d) {
        if ((d < 0.0) != lower) return false;
        out = lower ? kMin : kMax;
        return true;
    };

    double d = 0.0;
    if constexpr (std::is_floating_point_v<T>) {
        if (!EH::ParseStrictJsonDouble(v, d)) return false;
        if constexpr (std::is_same_v<T, float>) return EH::NarrowToFloat(d, out) || outside(d);
        else { out = d; return true; }
    } else {
        using Wide = std::conditional_t<std::is_signed_v<T>, std::int64_t, std::uint64_t>;
        const auto place = [&](auto w) {
            if (EH::CompareInts(w, Wide{kMin}) < 0) return outside(-1.0);
            if (EH::CompareInts(w, Wide{kMax}) > 0) return outside(1.0);
            out = static_cast<T>(w);
            return true;
        };
        std::int64_t  i = 0;
        std::uint64_t u = 0;
        // Integers first: a double does not hold every 64-bit one.
        if (EH::ParseStrictJsonInt64(v, i))  return place(i);
        if (EH::ParseStrictJsonUInt64(v, u)) return place(u);
        if (!EH::ParseStrictJsonDouble(v, d)) return false;
        d = lower ? std::ceil(d) : std::floor(d);
        if (EH::ParseStrictInt64FromDouble(d, i))  return place(i);
        if (EH::ParseStrictUInt64FromDouble(d, u)) return place(u);
        return outside(d);
    }
}

template <typename T>
bool FitTyped(const nlohmann::json& lo, const nlohmann::json& hi,
              std::uint8_t outLo[8], std::uint8_t outHi[8]) {
    T a{}, b{};
    if (!FitBound(lo, true, a) || !FitBound(hi, false, b) || b < a) return false;
    std::memcpy(outLo, &a, sizeof(T));
    std::memcpy(outHi, &b, sizeof(T));
    return true;
}

// [lo, hi] as the payloads CompareCandidateForRefine takes for a `dt` field. False when
// no value of the type lies in it, or a bound is not a number.
inline bool Fit(const nlohmann::json& lo, const nlohmann::json& hi, Memory::ValueDataType dt,
                std::uint8_t outLo[8], std::uint8_t outHi[8]) {
    std::memset(outLo, 0, 8);
    std::memset(outHi, 0, 8);
    switch (dt) {
        case Memory::ValueDataType::Int8:   return FitTyped<std::int8_t>(lo, hi, outLo, outHi);
        case Memory::ValueDataType::UInt8:  return FitTyped<std::uint8_t>(lo, hi, outLo, outHi);
        case Memory::ValueDataType::Int16:  return FitTyped<std::int16_t>(lo, hi, outLo, outHi);
        case Memory::ValueDataType::UInt16: return FitTyped<std::uint16_t>(lo, hi, outLo, outHi);
        case Memory::ValueDataType::Int32:  return FitTyped<std::int32_t>(lo, hi, outLo, outHi);
        case Memory::ValueDataType::UInt32: return FitTyped<std::uint32_t>(lo, hi, outLo, outHi);
        case Memory::ValueDataType::Int64:  return FitTyped<std::int64_t>(lo, hi, outLo, outHi);
        case Memory::ValueDataType::UInt64: return FitTyped<std::uint64_t>(lo, hi, outLo, outHi);
        case Memory::ValueDataType::Float:  return FitTyped<float>(lo, hi, outLo, outHi);
        case Memory::ValueDataType::Double: return FitTyped<double>(lo, hi, outLo, outHi);
    }
    return false;
}

}  // namespace Discrete::RefineRange
