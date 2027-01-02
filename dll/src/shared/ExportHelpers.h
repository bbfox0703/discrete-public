// ExportHelpers.h — pure, runtime-independent helpers shared by ExportAPI.cpp
// and the offline C++ self-test suite (dll/tests/dll_core_test.cpp).
#pragma once

#include "ManagedLayout.h"

#include <nlohmann/json.hpp>

#include <algorithm>
#include <charconv>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <limits>
#include <string>
#include <string_view>
#include <type_traits>
#include <vector>

namespace Discrete::ExportHelpers {

// Appends `name` unless it is empty or listed already. Assemblies are looked up by
// name, so one listed twice would have its classes reported twice.
inline void AddDistinct(std::vector<std::string>& names, const std::string& name) {
    if (!name.empty() && std::find(names.begin(), names.end(), name) == names.end())
        names.push_back(name);
}

// True for the parent of every CLR enum. The namespace is part of the test: a
// game may well have a class of its own called Enum.
inline bool IsSystemEnum(std::string_view ns, std::string_view name) noexcept {
    return ns == "System" && name == "Enum";
}

// Name of a float that JSON has no number for (nlohmann writes null), as `value_kind`
// carries it on the wire; null for a finite one.
inline const char* NonFiniteKind(double v) noexcept {
    if (std::isnan(v)) return "nan";
    if (std::isinf(v)) return v > 0.0 ? "infinity" : "-infinity";
    return nullptr;
}

template <typename T>
inline void PutFloatValue(nlohmann::json& out, T v) {
    static_assert(std::is_floating_point_v<T>);
    if (const char* kind = NonFiniteKind(v)) {
        out["value"]      = nullptr;
        out["value_kind"] = kind;
    } else {
        out["value"] = v;
    }
}

// Normalize a runtime field offset before emitting it to JSON.
// IL2CPP encodes [ThreadStatic] fields with THREAD_STATIC_FIELD_OFFSET = -1
// inside std::size_t (18446744073709551615 on x64, 4294967295 on x86);
// Mono uses signed int (-1) for FieldEntry and std::size_t for FieldHit.
// Normalize any negative value or unsigned value exceeding INT32_MAX to -1
// so signed-integer JSON consumers never fail on [ThreadStatic] fields.
template <typename T>
inline std::int64_t NormalizeFieldOffset(T raw) noexcept {
    if constexpr (std::is_signed_v<T>) {
        if (raw < 0) return -1;
        if constexpr (sizeof(T) > 4) {
            if (static_cast<std::int64_t>(raw) > 0x7FFFFFFFLL) return -1;
        }
        return static_cast<std::int64_t>(raw);
    } else {
        if (raw > static_cast<T>(0x7FFFFFFFu)) return -1;
        return static_cast<std::int64_t>(raw);
    }
}

// A BCL scalar: its width and kind follow from its name.
inline bool IsBuiltinScalar(std::string_view t) noexcept {
    return t == "System.Boolean" || t == "System.Char"
        || t == "System.SByte"   || t == "System.Byte"
        || t == "System.Int16"   || t == "System.UInt16"
        || t == "System.Int32"   || t == "System.UInt32"
        || t == "System.Int64"   || t == "System.UInt64"
        || t == "System.IntPtr"  || t == "System.UIntPtr"
        || t == "System.Single"  || t == "System.Double";
}

// What the runtime says about an instance field's type, where its name does not:
// a client needs it for a type it cannot look up (another assembly, a generic
// instantiation). Absent members are false / unknown.
template <typename Field>
inline void AddFieldShape(nlohmann::json& out, const Field& f) {
    if ((f.flags & 0x10u) != 0 || IsBuiltinScalar(f.typeName)) return;
    if (f.isEnum)      out["is_enum"]       = true;
    if (f.isValueType) out["is_value_type"] = true;
    if (!f.underlyingTypeName.empty()) out["underlying_type"] = f.underlyingTypeName;
    if (f.isValueType && f.valueSize > 0) out["value_size"] = f.valueSize;
    if (!f.enumName.empty()) {
        out["enum_class"] = nlohmann::json{
            {"assembly", f.enumAssembly}, {"namespace", f.enumNs}, {"name", f.enumName}};
    }
}

// Upper bound of a plausible inline value.
inline constexpr int kMaxValueSize = 1 << 20;

inline std::size_t PlausibleValueSize(int raw) noexcept {
    return raw > 0 && raw <= kMaxValueSize ? static_cast<std::size_t>(raw) : 0;
}

// libil2cpp's ReadCompressedUInt32 (utils/MemoryRead.cpp). The 1/2/4-byte forms
// follow ECMA-335 II.23.2; 0xF0 is followed by a raw little-endian uint32, and
// 0xFE / 0xFF stand for UINT32_MAX - 1 / UINT32_MAX. False when the lead byte is
// not a defined form or the encoded bytes run past `avail`.
inline bool ReadCompressedUInt32(const std::uint8_t* p, std::size_t avail,
                                 std::uint32_t& outValue,
                                 std::size_t&   outBytes) noexcept {
    if (avail < 1) return false;
    const std::uint8_t b0 = p[0];
    if ((b0 & 0x80u) == 0u) {
        outValue = b0;
        outBytes = 1;
        return true;
    }
    if ((b0 & 0xC0u) == 0x80u) {
        if (avail < 2) return false;
        outValue = (static_cast<std::uint32_t>(b0 & 0x3Fu) << 8) | p[1];
        outBytes = 2;
        return true;
    }
    if ((b0 & 0xE0u) == 0xC0u) {
        if (avail < 4) return false;
        outValue = (static_cast<std::uint32_t>(b0 & 0x1Fu) << 24)
                 | (static_cast<std::uint32_t>(p[1])       << 16)
                 | (static_cast<std::uint32_t>(p[2])       <<  8)
                 |  static_cast<std::uint32_t>(p[3]);
        outBytes = 4;
        return true;
    }
    if (b0 == 0xF0u) {
        if (avail < 5) return false;
        std::memcpy(&outValue, p + 1, 4);
        outBytes = 5;
        return true;
    }
    if (b0 == 0xFEu || b0 == 0xFFu) {
        outValue = b0 == 0xFEu ? 0xFFFFFFFEu : 0xFFFFFFFFu;
        outBytes = 1;
        return true;
    }
    return false;
}

// libil2cpp's ReadCompressedInt32: the unsigned form with the sign in bit 0
// (n >= 0 as 2n, n < 0 as -2n - 1), and UINT32_MAX for INT32_MIN. This is not
// ECMA-335's compressed signed integer, which rotates the sign bit instead.
inline bool ReadCompressedInt32(const std::uint8_t* p, std::size_t avail,
                                std::int32_t& outValue,
                                std::size_t&  outBytes) noexcept {
    std::uint32_t enc = 0;
    if (!ReadCompressedUInt32(p, avail, enc, outBytes)) return false;
    if (enc == 0xFFFFFFFFu) {
        outValue = (std::numeric_limits<std::int32_t>::min)();
    } else {
        const auto mag = static_cast<std::int32_t>(enc >> 1);
        outValue = (enc & 1u) != 0u ? -mag - 1 : mag;
    }
    return true;
}

inline std::uint8_t ClrTypeNameToIl2CppTag(const std::string& typeName) noexcept {
    if (typeName == "System.Boolean") return 0x02;
    if (typeName == "System.Char")    return 0x03;
    if (typeName == "System.SByte")   return 0x04;
    if (typeName == "System.Byte")    return 0x05;
    if (typeName == "System.Int16")   return 0x06;
    if (typeName == "System.UInt16")  return 0x07;
    if (typeName == "System.Int32")   return 0x08;
    if (typeName == "System.UInt32")  return 0x09;
    if (typeName == "System.Int64")   return 0x0A;
    if (typeName == "System.UInt64")  return 0x0B;
    if (typeName == "System.Single")  return 0x0C;
    if (typeName == "System.Double")  return 0x0D;
    return 0;
}

// Decode an IL2CPP field-default blob by its type tag, as libil2cpp's
// BlobReader::GetConstantValueFromBlob does. From metadata v28 on I4 and U4 are
// compressed; before that, and for every other numeric tag in every version, the
// blob is the raw little-endian value. False when the blob does not hold a whole
// value or the tag is not numeric.
inline bool DecodeIl2CppFieldDefaultByTag(std::int32_t metadataVersion,
                                          std::uint8_t tag,
                                          const std::uint8_t* p,
                                          std::size_t avail,
                                          nlohmann::json& out) {
    constexpr std::int32_t kFirstCompressedIntVersion = 28;
    const bool compressed32 = metadataVersion >= kFirstCompressedIntVersion;
    auto put = [&](auto value, std::size_t bytes, const char* encoding) {
        out["value"]     = value;
        out["enc_bytes"] = bytes;
        out["encoding"]  = encoding;
        return true;
    };
    auto putRaw = [&](auto typed) {
        if (avail < sizeof(typed)) return false;
        std::memcpy(&typed, p, sizeof(typed));
        using Wide = std::conditional_t<std::is_signed_v<decltype(typed)>,
                                        std::int64_t, std::uint64_t>;
        return put(static_cast<Wide>(typed), sizeof(typed), "raw_le");
    };
    switch (tag) {
        case 0x02:  // Boolean
            if (avail < 1) return false;
            out["value"] = (p[0] != 0);
            out["enc_bytes"] = 1;
            return true;
        case 0x03:  // Char
            if (avail < 2) return false;
            {
                std::uint16_t v = 0;
                std::memcpy(&v, p, 2);
                out["value"] = v;
                out["enc_bytes"] = 2;
            }
            return true;
        case 0x04: return putRaw(std::int8_t{});    // I1
        case 0x05: return putRaw(std::uint8_t{});   // U1
        case 0x06: return putRaw(std::int16_t{});   // I2
        case 0x07: return putRaw(std::uint16_t{});  // U2
        case 0x08:  // I4
            if (!compressed32) return putRaw(std::int32_t{});
            {
                std::int32_t v = 0;
                std::size_t  w = 0;
                return ReadCompressedInt32(p, avail, v, w) &&
                       put(static_cast<std::int64_t>(v), w, "compressed");
            }
        case 0x09:  // U4
            if (!compressed32) return putRaw(std::uint32_t{});
            {
                std::uint32_t v = 0;
                std::size_t   w = 0;
                return ReadCompressedUInt32(p, avail, v, w) &&
                       put(static_cast<std::uint64_t>(v), w, "compressed");
            }
        case 0x0A:  // I8
            if (avail < 8) return false;
            {
                std::int64_t v = 0;
                std::memcpy(&v, p, 8);
                out["value"] = v;
                out["enc_bytes"] = 8;
            }
            return true;
        case 0x0B:  // U8
            if (avail < 8) return false;
            {
                std::uint64_t v = 0;
                std::memcpy(&v, p, 8);
                out["value"] = v;
                out["enc_bytes"] = 8;
            }
            return true;
        case 0x0C:  // R4
            if (avail < 4) return false;
            {
                float v = 0.f;
                std::memcpy(&v, p, 4);
                out["enc_bytes"] = 4;
                if (std::isnan(v)) {
                    out["value"] = nullptr;
                    out["value_kind"] = "nan";
                } else if (std::isinf(v)) {
                    out["value"] = nullptr;
                    out["value_kind"] = (v > 0.f) ? "infinity" : "-infinity";
                } else {
                    out["value"] = v;
                    out["value_kind"] = "normal";
                }
            }
            return true;
        case 0x0D:  // R8
            if (avail < 8) return false;
            {
                double v = 0.0;
                std::memcpy(&v, p, 8);
                out["enc_bytes"] = 8;
                if (std::isnan(v)) {
                    out["value"] = nullptr;
                    out["value_kind"] = "nan";
                } else if (std::isinf(v)) {
                    out["value"] = nullptr;
                    out["value_kind"] = (v > 0.0) ? "infinity" : "-infinity";
                } else {
                    out["value"] = v;
                    out["value_kind"] = "normal";
                }
            }
            return true;
        case 0x0E:  // String — handled separately via TryDecodeStringDefault
            return false;
        default:
            return false;
    }
}

// Normalize per-assembly cap into global `truncated` vs multi-assembly
// `truncatedAssemblies` matching the SearchSymbolsResult DTO contract:
// single-assembly mode sets `truncated = true` (leaving `truncatedAssemblies`
// empty), while multi-assembly mode records the capped assembly name in
// `truncatedAssemblies` so other assemblies can still be scanned.
inline void RecordSearchSymbolsAsmCap(bool multiAsm,
                                      bool thisAsmCapped,
                                      const std::string& assemblyName,
                                      bool& truncated,
                                      std::vector<std::string>& truncatedAssemblies) {
    if (!thisAsmCapped) return;
    if (multiAsm) {
        truncatedAssemblies.push_back(assemblyName);
    } else {
        truncated = true;
    }
}

// Strict JSON numeric-value parsers for value/group scans.
// Rejects non-finite doubles (NaN/Inf), fractional floats for integer scans
// (3.7 will NOT silently truncate to 3), out-of-range doubles (avoiding C++
// float-to-int UB), trailing garbage in strings ("3.7", "12abc"), negative
// strings for unsigned targets ("-1"), and >INT64_MAX unsigned values for
// signed targets. Preserves full 64-bit integer precision.
inline std::string_view TrimAsciiWs(std::string_view s) noexcept {
    while (!s.empty() && (s.front() == ' ' || s.front() == '\t' || s.front() == '\r' || s.front() == '\n')) {
        s.remove_prefix(1);
    }
    while (!s.empty() && (s.back() == ' ' || s.back() == '\t' || s.back() == '\r' || s.back() == '\n')) {
        s.remove_suffix(1);
    }
    return s;
}

inline bool ParseStrictInt64FromDouble(double d, std::int64_t& out) noexcept {
    if (!std::isfinite(d)) return false;
    if (std::trunc(d) != d) return false;
    // Exact IEEE-754 bounds: -2^63 is representable; +2^63 is strictly > INT64_MAX.
    if (d < -9223372036854775808.0 || d >= 9223372036854775808.0) return false;
    out = static_cast<std::int64_t>(d);
    return true;
}

inline bool ParseStrictUInt64FromDouble(double d, std::uint64_t& out) noexcept {
    if (!std::isfinite(d)) return false;
    if (d < 0.0) return false;
    if (std::trunc(d) != d) return false;
    // Exact IEEE-754 upper bound: 2^64 is strictly > UINT64_MAX.
    if (d >= 18446744073709551616.0) return false;
    out = static_cast<std::uint64_t>(d);
    return true;
}

inline bool ParseStrictInt64FromString(std::string_view raw, std::int64_t& out) noexcept {
    std::string_view s = TrimAsciiWs(raw);
    if (s.empty()) return false;
    bool neg = false;
    if (s.front() == '+') {
        s.remove_prefix(1);
    } else if (s.front() == '-') {
        neg = true;
        s.remove_prefix(1);
    }
    if (s.empty()) return false;
    int base = 10;
    if (s.size() > 2 && s[0] == '0' && (s[1] == 'x' || s[1] == 'X')) {
        base = 16;
        s.remove_prefix(2);
    }
    if (s.empty()) return false;
    std::uint64_t mag = 0;
    const char* first = s.data();
    const char* last  = s.data() + s.size();
    auto res = std::from_chars(first, last, mag, base);
    if (res.ec != std::errc{} || res.ptr != last) return false;
    if (neg) {
        constexpr std::uint64_t kAbsMin = static_cast<std::uint64_t>(std::numeric_limits<std::int64_t>::max()) + 1ull;
        if (mag > kAbsMin) return false;
        if (mag == kAbsMin) {
            out = std::numeric_limits<std::int64_t>::min();
        } else {
            out = -static_cast<std::int64_t>(mag);
        }
        return true;
    }
    if (mag > static_cast<std::uint64_t>(std::numeric_limits<std::int64_t>::max())) return false;
    out = static_cast<std::int64_t>(mag);
    return true;
}

inline bool ParseStrictUInt64FromString(std::string_view raw, std::uint64_t& out) noexcept {
    std::string_view s = TrimAsciiWs(raw);
    if (s.empty()) return false;
    if (s.front() == '+') s.remove_prefix(1);
    if (s.empty() || s.front() == '-') return false;
    int base = 10;
    if (s.size() > 2 && s[0] == '0' && (s[1] == 'x' || s[1] == 'X')) {
        base = 16;
        s.remove_prefix(2);
    }
    if (s.empty()) return false;
    std::uint64_t val = 0;
    const char* first = s.data();
    const char* last  = s.data() + s.size();
    auto res = std::from_chars(first, last, val, base);
    if (res.ec != std::errc{} || res.ptr != last) return false;
    out = val;
    return true;
}

inline bool ParseStrictJsonInt64(const nlohmann::json& v, std::int64_t& out) noexcept {
    if (v.is_number_unsigned()) {
        std::uint64_t u = v.get<std::uint64_t>();
        if (u > static_cast<std::uint64_t>(std::numeric_limits<std::int64_t>::max())) return false;
        out = static_cast<std::int64_t>(u);
        return true;
    }
    if (v.is_number_integer()) {
        out = v.get<std::int64_t>();
        return true;
    }
    if (v.is_number_float()) {
        return ParseStrictInt64FromDouble(v.get<double>(), out);
    }
    if (v.is_string()) {
        return ParseStrictInt64FromString(v.get_ref<const std::string&>(), out);
    }
    return false;
}

inline bool ParseStrictJsonUInt64(const nlohmann::json& v, std::uint64_t& out) noexcept {
    if (v.is_number_unsigned()) {
        out = v.get<std::uint64_t>();
        return true;
    }
    if (v.is_number_integer()) {
        std::int64_t s = v.get<std::int64_t>();
        if (s < 0) return false;
        out = static_cast<std::uint64_t>(s);
        return true;
    }
    if (v.is_number_float()) {
        return ParseStrictUInt64FromDouble(v.get<double>(), out);
    }
    if (v.is_string()) {
        return ParseStrictUInt64FromString(v.get_ref<const std::string&>(), out);
    }
    return false;
}

inline bool ParseStrictJsonDouble(const nlohmann::json& v, double& out) noexcept {
    if (v.is_number()) {
        double d = v.get<double>();
        if (!std::isfinite(d)) return false;
        out = d;
        return true;
    }
    if (v.is_string()) {
        std::string_view s = TrimAsciiWs(v.get_ref<const std::string&>());
        if (s.empty()) return false;
        double d = 0.0;
        const char* first = s.data();
        const char* last  = s.data() + s.size();
        auto res = std::from_chars(first, last, d);
        if (res.ec != std::errc{} || res.ptr != last || !std::isfinite(d)) return false;
        out = d;
        return true;
    }
    return false;
}

// A callMethod `char` operand given as a JSON integer: one UTF-16 code unit.
// nlohmann stores a non-negative literal as unsigned, so both integer kinds are
// range-checked here.
inline bool ParseJsonCharCode(const nlohmann::json& v, std::uint16_t& out) noexcept {
    if (!v.is_number_integer()) return false;
    std::uint64_t code = 0;
    if (!ParseStrictJsonUInt64(v, code) || code > 0xFFFFu) return false;
    out = static_cast<std::uint16_t>(code);
    return true;
}

// Integer operands of setInstanceField: a JSON integer, an integral float in
// range, a decimal / 0x string, or a boolean as 0 / 1. A fractional or
// out-of-range value is refused instead of being truncated.
inline bool ParseFieldWriteInt64(const nlohmann::json& v, std::int64_t& out) noexcept {
    if (v.is_boolean()) { out = v.get<bool>() ? 1 : 0; return true; }
    return ParseStrictJsonInt64(v, out);
}

inline bool ParseFieldWriteUInt64(const nlohmann::json& v, std::uint64_t& out) noexcept {
    if (v.is_boolean()) { out = v.get<bool>() ? 1u : 0u; return true; }
    return ParseStrictJsonUInt64(v, out);
}

// A double as the float nearest to it. False for a finite value beyond the float
// range, which would otherwise become an infinity the caller did not write.
inline bool NarrowToFloat(double d, float& out) noexcept {
    constexpr double kMax   = (std::numeric_limits<float>::max)();
    constexpr double kLimit = 340282356779733661637539395458142568448.0;  // rounds to infinity from here on
    if (std::isfinite(d) && std::fabs(d) > kMax) {
        if (std::fabs(d) >= kLimit) return false;
        out = std::copysign(static_cast<float>(kMax), d < 0 ? -1.0f : 1.0f);
        return true;
    }
    if (std::isinf(d)) out = std::copysign(std::numeric_limits<float>::infinity(), d < 0 ? -1.0f : 1.0f);
    else               out = static_cast<float>(d);
    return true;
}

// Three-way compare of an integer against a double without rounding the integer.
inline int CompareIntToDouble(std::int64_t v, double w) noexcept {
    if (w >= 9223372036854775808.0) return -1;
    if (w < -9223372036854775808.0) return 1;
    const double t  = std::trunc(w);
    const auto   ti = static_cast<std::int64_t>(t);
    if (v != ti) return v < ti ? -1 : 1;
    return w > t ? -1 : (w < t ? 1 : 0);
}

inline int CompareIntToDouble(std::uint64_t v, double w) noexcept {
    if (w >= 18446744073709551616.0) return -1;
    if (w < 0.0) return 1;
    const double t  = std::trunc(w);
    const auto   ti = static_cast<std::uint64_t>(t);
    if (v != ti) return v < ti ? -1 : 1;
    return w > t ? -1 : 0;
}

inline int CompareInts(std::int64_t v, std::int64_t w) noexcept { return v < w ? -1 : (v > w ? 1 : 0); }
inline int CompareInts(std::uint64_t v, std::uint64_t w) noexcept { return v < w ? -1 : (v > w ? 1 : 0); }
inline int CompareInts(std::int64_t v, std::uint64_t w) noexcept {
    return v < 0 ? -1 : CompareInts(static_cast<std::uint64_t>(v), w);
}
inline int CompareInts(std::uint64_t v, std::int64_t w) noexcept {
    return w < 0 ? 1 : CompareInts(v, static_cast<std::uint64_t>(w));
}

// Three-way compare of a field value (std::int64_t, std::uint64_t, float or double)
// against a JSON operand: integers compare exactly, anything involving a
// floating-point side compares as double. A float field holds the float nearest to
// what was typed, so its operand is rounded the same way first; one the float range
// does not hold, too small a one included, stays a double. False when the operand is
// not numeric.
template <typename T>
inline bool CompareToJsonOperand(T v, const nlohmann::json& operand, int& cmp) noexcept {
    auto asDouble = [&](double w) {
        if (!std::isfinite(w)) return false;
        if constexpr (std::is_floating_point_v<T>) {
            if (std::isnan(v)) return false;
            if constexpr (std::is_same_v<T, float>) {
                float nearest = 0.0f;
                if (NarrowToFloat(w, nearest) && (nearest != 0.0f || w == 0.0)) w = nearest;
            }
            const double d = v;
            cmp = d < w ? -1 : (d > w ? 1 : 0);
        } else {
            cmp = CompareIntToDouble(v, w);
        }
        return true;
    };
    auto asInt = [&](auto w) {
        if constexpr (std::is_floating_point_v<T>) return asDouble(static_cast<double>(w));
        else { cmp = CompareInts(v, w); return true; }
    };
    if (operand.is_boolean())         return asInt(std::int64_t{operand.get<bool>() ? 1 : 0});
    if (operand.is_number_unsigned()) return asInt(operand.get<std::uint64_t>());
    if (operand.is_number_integer())  return asInt(operand.get<std::int64_t>());
    if (operand.is_string()) {
        const auto& s = operand.get_ref<const std::string&>();
        std::int64_t  si = 0;
        std::uint64_t ui = 0;
        if (ParseStrictInt64FromString(s, si))  return asInt(si);
        if (ParseStrictUInt64FromString(s, ui)) return asInt(ui);
    }
    double w = 0.0;
    return ParseStrictJsonDouble(operand, w) && asDouble(w);
}

// `value` of a callMethod float / double argument. Takes a JSON number, or one
// of the tags "NaN" / "Infinity" / "-Infinity" for the values JSON has no number
// form for. A missing or any other value is refused: the invoker must never run
// with a 0.0 the caller did not send.
inline bool ParseCallFloatArg(const nlohmann::json& arg, double& out) {
    const auto it = arg.find("value");
    if (it == arg.end()) return false;
    if (it->is_number()) {
        out = it->get<double>();
        return true;
    }
    if (!it->is_string()) return false;
    const std::string& s = it->get_ref<const std::string&>();
    if (s == "NaN")            out = std::numeric_limits<double>::quiet_NaN();
    else if (s == "Infinity")  out = std::numeric_limits<double>::infinity();
    else if (s == "-Infinity") out = -std::numeric_limits<double>::infinity();
    else return false;
    return true;
}

// What is wrong with the `value` of a callMethod `float` (`single`) or `double`
// argument, or nullptr with the number in `out`.
inline const char* CallFloatArgError(const nlohmann::json& arg, bool single, double& out) {
    double d = 0.0;
    if (!ParseCallFloatArg(arg, d)) return "not a number";
    float narrowed = 0.0f;
    if (single && !NarrowToFloat(d, narrowed)) return "out of range for float";
    out = d;
    return nullptr;
}

// `value` of a callMethod integer argument, as its two's complement bits: the
// marshaler cuts them to the formal parameter's width. A missing or fractional
// value is refused for the reason ParseCallFloatArg gives.
inline bool ParseCallIntArg(const nlohmann::json& arg, std::uint64_t& bits) noexcept {
    const auto it = arg.find("value");
    if (it == arg.end()) return false;
    std::int64_t i = 0;
    if (ParseFieldWriteInt64(*it, i)) { bits = static_cast<std::uint64_t>(i); return true; }
    return ParseFieldWriteUInt64(*it, bits);
}

// `value` of a callMethod bool argument: a JSON boolean, or an integer for zero /
// not zero. Anything else, "false" included, is refused.
inline bool ParseCallBoolArg(const nlohmann::json& arg, bool& out) {
    const auto it = arg.find("value");
    if (it == arg.end()) return false;
    if (it->is_boolean())        { out = it->get<bool>(); return true; }
    if (it->is_number_unsigned()) { out = it->get<std::uint64_t>() != 0; return true; }
    if (it->is_number_integer())  { out = it->get<std::int64_t>() != 0; return true; }
    return false;
}

// The text of a managed string, with what speaks against it being text at all: a
// real one has no embedded NUL, C0 control or lone surrogate (written as U+FFFD).
struct Utf16Text {
    std::string utf8;
    std::size_t nulCount  = 0;
    std::size_t ctrlCount = 0;
    std::size_t replCount = 0;
};

inline Utf16Text DecodeUtf16(const std::uint16_t* chars, std::size_t count) {
    Utf16Text out;
    out.utf8.reserve(count);
    auto push = [&out](std::uint32_t byte) { out.utf8.push_back(static_cast<char>(byte)); };
    for (std::size_t i = 0; i < count; ++i) {
        std::uint32_t cp = chars[i];
        if (cp == 0) ++out.nulCount;
        else if (cp < 0x20u && cp != 0x09u && cp != 0x0Au && cp != 0x0Du) ++out.ctrlCount;
        if (cp >= 0xD800u && cp <= 0xDBFFu && i + 1 < count &&
            chars[i + 1] >= 0xDC00u && chars[i + 1] <= 0xDFFFu) {
            cp = 0x10000u + ((cp - 0xD800u) << 10) + (chars[i + 1] - 0xDC00u);
            ++i;
        } else if (cp >= 0xD800u && cp <= 0xDFFFu) {
            cp = 0xFFFDu;
            ++out.replCount;
        }
        if (cp < 0x80u) {
            push(cp);
        } else if (cp < 0x800u) {
            push(0xC0u | (cp >> 6));
            push(0x80u | (cp & 0x3Fu));
        } else if (cp < 0x10000u) {
            push(0xE0u | (cp >> 12));
            push(0x80u | ((cp >> 6) & 0x3Fu));
            push(0x80u | (cp & 0x3Fu));
        } else {
            push(0xF0u | (cp >> 18));
            push(0x80u | ((cp >> 12) & 0x3Fu));
            push(0x80u | ((cp >> 6) & 0x3Fu));
            push(0x80u | (cp & 0x3Fu));
        }
    }
    return out;
}

// A findInstances `fieldFilter` predicate on a managed string. `text` is its UTF-8
// form, as JSON carries the operand; `decoded` is false for a null or unreadable one.
inline bool EvalStringFieldPredicate(std::string_view op, bool decoded,
                                     std::string_view text, std::string_view want) noexcept {
    if (op == "nonempty" || op == "nonnull") return !text.empty();
    if (op == "empty"    || op == "null")    return text.empty();
    if (op == "==")       return text == want;
    if (op == "!=")       return text != want;
    if (op == "contains") return text.find(want) != std::string_view::npos;
    return decoded;  // unknown op -> presence test
}

// Exact snapshot array-element layout resolution: no guessed pointer stride for
// struct/enum arrays, so the reference capturers never run on value-type slot
// bytes.
inline constexpr std::size_t kMaxSnapshotArrayElemSize = 4096;

inline std::size_t KnownPrimitiveElementSize(
    std::string_view typeName,
    std::size_t pointerSize = ManagedLayout::kPointerSize) noexcept {
    if (typeName == "System.Boolean" || typeName == "System.Byte" || typeName == "System.SByte") return 1;
    if (typeName == "System.Int16"   || typeName == "System.UInt16" || typeName == "System.Char") return 2;
    if (typeName == "System.Int32"   || typeName == "System.UInt32" || typeName == "System.Single") return 4;
    if (typeName == "System.Int64"   || typeName == "System.UInt64" || typeName == "System.Double") return 8;
    if (typeName == "System.IntPtr"  || typeName == "System.UIntPtr") return pointerSize;
    return 0;
}

// A findInstances `fieldFilter` predicate on a numeric field whose raw
// little-endian bytes are `bytes` (KnownPrimitiveElementSize(type) of them).
// `operand` is null when the predicate has no `value`, which compares against 0.
// An unknown type or a non-numeric operand keeps the candidate.
inline bool EvalNumericFieldPredicate(std::string_view type, const std::uint8_t* bytes,
                                      std::string_view op, const nlohmann::json* operand) {
    auto eval = [&](auto v) {
        using T = decltype(v);
        if (op == "zero") return v == T{};
        const bool ordered = op == "==" || op == "!=" || op == "<" || op == "<=" ||
                             op == ">"  || op == ">=";
        if (!ordered) return v != T{};
        if constexpr (std::is_floating_point_v<T>) {
            if (std::isnan(v)) return op == "!=";
        }
        static const nlohmann::json kZero = 0;
        int cmp = 0;
        if (!CompareToJsonOperand(v, operand != nullptr ? *operand : kZero, cmp)) return true;
        if (op == "==") return cmp == 0;
        if (op == "!=") return cmp != 0;
        if (op == "<")  return cmp <  0;
        if (op == "<=") return cmp <= 0;
        if (op == ">")  return cmp >  0;
        return cmp >= 0;
    };
    auto load = [&](auto typed) {
        std::memcpy(&typed, bytes, sizeof(typed));
        using Raw = decltype(typed);
        if constexpr (std::is_floating_point_v<Raw>)  return eval(typed);
        else if constexpr (std::is_signed_v<Raw>)     return eval(static_cast<std::int64_t>(typed));
        else                                          return eval(static_cast<std::uint64_t>(typed));
    };
    if (type == "System.Boolean" || type == "System.Byte") return load(std::uint8_t{});
    if (type == "System.SByte")                            return load(std::int8_t{});
    if (type == "System.Int16")                            return load(std::int16_t{});
    if (type == "System.UInt16" || type == "System.Char")  return load(std::uint16_t{});
    if (type == "System.Int32")                            return load(std::int32_t{});
    if (type == "System.UInt32")                           return load(std::uint32_t{});
    if (type == "System.Int64")                            return load(std::int64_t{});
    if (type == "System.UInt64")                           return load(std::uint64_t{});
    if (type == "System.Single")                           return load(float{});
    if (type == "System.Double")                           return load(double{});
    return true;
}

inline std::size_t KnownNamedMathStructSize(std::string_view typeName) noexcept {
    if (typeName == "UnityEngine.Color32")    return 4;
    if (typeName == "UnityEngine.Vector2"    || typeName == "UnityEngine.Vector2Int") return 8;
    if (typeName == "UnityEngine.Vector3"    || typeName == "UnityEngine.Vector3Int") return 12;
    if (typeName == "UnityEngine.Vector4"    || typeName == "UnityEngine.Quaternion" ||
        typeName == "UnityEngine.Color"      || typeName == "UnityEngine.Rect") return 16;
    return 0;
}

// What the runtime says about the element class of an array.
struct ArrayElementClass {
    std::string ns;
    std::string name;
    bool        isValueType = false;
    bool        isEnum      = false;
    std::size_t valueSize   = 0;        // unboxed bytes of a value type; 0 if unknown
    std::string underlyingTypeName;     // an enum's own integer type

    std::string FullName() const { return ns.empty() ? name : ns + "." + name; }
};

// How `walkArray` reads the slots of an array.
struct ArraySlotPlan {
    std::size_t elemSize  = 0;
    bool        isPointer = false;
    std::string decodeType;             // for decodeField; empty: the bare pointer, or raw bytes
    const char* source    = "";         // `element_layout` on the wire
};

// `elem` is the element class, null when it is not known; `elemSource` says where
// it came from. A class beats every hint, except that a primitive the caller names
// is a way to read the slots as long as it has their width. Without a class the
// name decides, then the caller's stride, and pointer slots are the last guess.
inline ArraySlotPlan PlanArraySlots(std::string_view callerType,
                                    const ArrayElementClass* elem,
                                    const char* elemSource,
                                    std::size_t callerElementSize,
                                    std::size_t pointerSize = ManagedLayout::kPointerSize) {
    const std::size_t callerPrimitive = KnownPrimitiveElementSize(callerType, pointerSize);
    if (elem != nullptr) {
        const std::string  name    = elem->FullName();
        const std::string& scalar  = elem->isEnum ? elem->underlyingTypeName : name;
        const std::size_t  natural = KnownPrimitiveElementSize(scalar, pointerSize);
        const std::size_t  size    = !elem->isValueType ? pointerSize
                                   : elem->valueSize > 0 ? elem->valueSize : natural;
        if (size > 0) {
            if (callerPrimitive == size) return {size, false, std::string(callerType), elemSource};
            if (!elem->isValueType)      return {size, true, name == "System.String" ? name : std::string{}, elemSource};
            if (natural > 0)             return {size, false, scalar, elemSource};
            return {size, false, KnownNamedMathStructSize(name) > 0 ? name : std::string{}, elemSource};
        }
    }
    if (callerPrimitive > 0) return {callerPrimitive, false, std::string(callerType), "name"};
    if (callerType == "System.String") return {pointerSize, true, std::string(callerType), "name"};
    if (const std::size_t math = KnownNamedMathStructSize(callerType); math > 0)
        return {math, false, std::string(callerType), "name"};
    if (callerElementSize > 0) return {callerElementSize, false, {}, "caller"};
    return {pointerSize, true, {}, "assumed"};
}

// What a snapshot does with the array a field holds.
enum class SnapshotArrayField {
    None,        // not a `T[]`; a `T[,]` has another header and is not walked
    OpenLayout,  // declared by a generic definition, whose offsets are not those of an object
    Walk,
};

inline SnapshotArrayField ClassifySnapshotArrayField(std::string_view typeName,
                                                     bool declaringLayoutOpen) noexcept {
    if (typeName.size() < 3 || !typeName.ends_with("[]")) return SnapshotArrayField::None;
    return declaringLayoutOpen ? SnapshotArrayField::OpenLayout : SnapshotArrayField::Walk;
}

struct SnapshotArrayElemHint {
    bool        layoutKnown = false;
    bool        isValueType = false;
    bool        isEnum      = false;
    std::size_t valueSize   = 0;        // unboxed byte size for value types; 0 if unknown
    std::string underlyingTypeName;     // enum underlying CLR type (e.g. "System.Int32")
};

enum class SnapshotArrayElemDecodeKind {
    Unknown,         // cannot safely determine stride → emit arrayError: "unknown_element_layout"
    Primitive,       // scalar primitive / enum (decodeField(decodeType, slotAddr))
    NamedMathStruct, // known Unity math struct (decodeField → {"fields":[...]})
    RawValueStruct,  // custom value-type struct with known stride (emit {"hex": ...}, never ptr)
    StringRef,       // System.String reference element
    ObjectRef,       // managed reference element (ptr + optional Layer-B capturer)
};

struct SnapshotArrayElemPlan {
    SnapshotArrayElemDecodeKind kind      = SnapshotArrayElemDecodeKind::Unknown;
    std::size_t                 elemSize  = 0;
    bool                        isPointer = false;
    std::string                 elementType;  // bare element type (trailing "[]" stripped once)
    std::string                 decodeType;   // CLR type passed to decodeField (underlying type for enums)
};

inline SnapshotArrayElemPlan ResolveSnapshotArrayElementPlan(
    std::string_view elementTypeRaw,
    const SnapshotArrayElemHint& hint,
    std::size_t pointerSize = ManagedLayout::kPointerSize) {
    SnapshotArrayElemPlan plan;
    std::string elemType(elementTypeRaw);
    if (elemType.size() >= 2 &&
        elemType[elemType.size() - 1] == ']' &&
        elemType[elemType.size() - 2] == '[') {
        elemType.resize(elemType.size() - 2);
    }
    plan.elementType = elemType;

    // 1. Built-in CLR primitives (exact known width).
    if (const std::size_t primSize = KnownPrimitiveElementSize(elemType, pointerSize); primSize > 0) {
        plan.kind       = SnapshotArrayElemDecodeKind::Primitive;
        plan.elemSize   = primSize;
        plan.isPointer  = false;
        plan.decodeType = elemType;
        return plan;
    }

    // 2. System.String — always a reference element with UTF-16 string decode.
    if (elemType == "System.String") {
        plan.kind       = SnapshotArrayElemDecodeKind::StringRef;
        plan.elemSize   = pointerSize;
        plan.isPointer  = true;
        plan.decodeType = elemType;
        return plan;
    }

    // 3. System.Object or jagged arrays (T[][] → element type T[]) — always reference elements.
    if (elemType == "System.Object" ||
        (elemType.size() >= 2 && elemType.back() == ']')) {
        plan.kind       = SnapshotArrayElemDecodeKind::ObjectRef;
        plan.elemSize   = pointerSize;
        plan.isPointer  = true;
        plan.decodeType = elemType;
        return plan;
    }

    // 4. Known inline Unity math structs (decodeField fans out x/y/z/w/r/g/b/a).
    if (const std::size_t mathSize = KnownNamedMathStructSize(elemType); mathSize > 0) {
        std::size_t stride = mathSize;
        if (hint.layoutKnown && hint.isValueType &&
            hint.valueSize > 0 && hint.valueSize <= kMaxSnapshotArrayElemSize) {
            stride = hint.valueSize;
        }
        plan.kind       = SnapshotArrayElemDecodeKind::NamedMathStruct;
        plan.elemSize   = stride;
        plan.isPointer  = false;
        plan.decodeType = elemType;
        return plan;
    }

    // 5. Runtime element-class hint from class_get_element_class + class_is_valuetype.
    //    If unavailable, NEVER guess pointer stride — report Unknown so the caller
    //    emits arrayError: "unknown_element_layout".
    if (!hint.layoutKnown) {
        return plan;  // Unknown
    }

    if (!hint.isValueType) {
        plan.kind       = SnapshotArrayElemDecodeKind::ObjectRef;
        plan.elemSize   = pointerSize;
        plan.isPointer  = true;
        plan.decodeType = elemType;
        return plan;
    }

    // Value type (enum or custom struct).
    if (hint.isEnum) {
        const std::size_t uSize = KnownPrimitiveElementSize(hint.underlyingTypeName, pointerSize);
        if (uSize > 0) {
            plan.kind       = SnapshotArrayElemDecodeKind::Primitive;
            plan.elemSize   = uSize;
            plan.isPointer  = false;
            plan.decodeType = hint.underlyingTypeName;
            return plan;
        }
        // Enum whose underlying type string couldn't be resolved, but runtime size is valid.
        if (hint.valueSize > 0 && hint.valueSize <= kMaxSnapshotArrayElemSize) {
            plan.kind      = SnapshotArrayElemDecodeKind::RawValueStruct;
            plan.elemSize  = hint.valueSize;
            plan.isPointer = false;
            return plan;
        }
        return plan;  // Unknown
    }

    if (hint.valueSize > 0 && hint.valueSize <= kMaxSnapshotArrayElemSize) {
        plan.kind      = SnapshotArrayElemDecodeKind::RawValueStruct;
        plan.elemSize  = hint.valueSize;
        plan.isPointer = false;
        return plan;
    }

    return plan;  // Unknown
}

// The type a field's bytes are decoded as. An enum is stored as its underlying
// integer; under its own name it would be read as a pointer.
inline const std::string& DecodedTypeName(const std::string& typeName, bool isEnum,
                                          const std::string& underlyingTypeName) noexcept {
    return (isEnum && !underlyingTypeName.empty()) ? underlyingTypeName : typeName;
}

// What to take off the field offsets of a class to walk it at an address. The runtime
// counts a value type's members from the start of its boxed object, so they are one
// object header too high for a struct that lies inside something else.
// `isObject`: the address is that of an object of the class.
inline long WalkOffsetAdjust(bool isValueType, bool isObject) noexcept {
    return isValueType && !isObject ? static_cast<long>(ManagedLayout::kObjectHeader) : 0;
}

// Revalidate an IL2CPP managed object header word against the expected
// Il2CppClass* before decoding fields on a deferred streaming chunk.
inline bool IsLiveIl2CppInstanceHeader(std::uintptr_t liveHeaderWord,
                                       std::uintptr_t expectedKlass) noexcept {
    return expectedKlass != 0 && liveHeaderWord == expectedKlass;
}

// Idempotent cursor helper for streaming snapshot decode. Returns true
// when plan index `idx` is newly visited (stats/budgets should be charged and
// `highWaterCursor` advances to `idx + 1`), false when `idx` was already decoded
// in an earlier call (replay: decode payload without double-counting stats).
inline bool ShouldChargeStreamingPlanRow(std::size_t idx,
                                         std::size_t& highWaterCursor) noexcept {
    if (idx < highWaterCursor) return false;
    highWaterCursor = idx + 1;
    return true;
}

// What a snapshot class whose decode a budget stopped carries as `truncated`, whether or not
// some of its instances were decoded before; null while there is budget.
inline const char* SnapshotCutReason(bool memoryBudgetHit, bool instanceBudgetHit) noexcept {
    if (memoryBudgetHit)   return "memory_budget";
    if (instanceBudgetHit) return "instance_budget";
    return nullptr;
}

// Strict address parser for JSON RPC args.
//   * String values are ALWAYS parsed as hexadecimal (optional "0x"/"0X"
//     prefix). Rejects empty strings, signs/whitespace, trailing garbage,
//     64-bit overflow, and values exceeding `maxAddr` (e.g. > UINT32_MAX on x86).
//   * Numeric values accept non-negative integers only (rejects negative signed
//     integers, floats, booleans, and values exceeding `maxAddr`).
inline bool ParseAddressStrict(
    const nlohmann::json& v,
    std::uint64_t&        out,
    std::uint64_t         maxAddr = (std::numeric_limits<std::uintptr_t>::max)()) noexcept {
    if (v.is_string()) {
        const auto& s = v.get_ref<const std::string&>();
        const char* p = s.data();
        const char* end = p + s.size();
        if (end - p >= 2 && p[0] == '0' && (p[1] == 'x' || p[1] == 'X')) {
            p += 2;
        }
        if (p == end) return false;
        // std::from_chars does not accept leading '+'/'-' or whitespace; checking
        // the first character explicitly keeps behavior obvious and tight.
        const unsigned char first = static_cast<unsigned char>(*p);
        const bool isHex = (first >= '0' && first <= '9') ||
                           (first >= 'a' && first <= 'f') ||
                           (first >= 'A' && first <= 'F');
        if (!isHex) return false;
        std::uint64_t val = 0;
        const auto res = std::from_chars(p, end, val, 16);
        if (res.ec != std::errc{} || res.ptr != end) return false;
        if (val > maxAddr) return false;
        out = val;
        return true;
    }
    if (v.is_number_unsigned()) {
        const std::uint64_t val = v.get<std::uint64_t>();
        if (val > maxAddr) return false;
        out = val;
        return true;
    }
    if (v.is_number_integer()) {
        const std::int64_t iv = v.get<std::int64_t>();
        if (iv < 0) return false;
        const std::uint64_t val = static_cast<std::uint64_t>(iv);
        if (val > maxAddr) return false;
        out = val;
        return true;
    }
    return false;
}

inline bool ParseAddress(const nlohmann::json& v, std::uintptr_t& out) noexcept {
    std::uint64_t raw = 0;
    if (!ParseAddressStrict(v, raw, (std::numeric_limits<std::uintptr_t>::max)())) {
        return false;
    }
    out = static_cast<std::uintptr_t>(raw);
    return true;
}

// Decode the first Unicode code point of a UTF-8 string into its first
// UTF-16 code unit (CLR System.Char). Rejects empty or malformed UTF-8.
inline bool DecodeFirstUtf16CodeUnit(std::string_view utf8, std::uint16_t& out) noexcept {
    if (utf8.empty()) return false;
    const auto b0 = static_cast<unsigned char>(utf8[0]);
    if (b0 < 0x80u) {
        out = static_cast<std::uint16_t>(b0);
        return true;
    }
    auto isCont = [](unsigned char b) noexcept { return (b & 0xC0u) == 0x80u; };
    if (b0 >= 0xC2u && b0 <= 0xDFu) {
        if (utf8.size() < 2) return false;
        const auto b1 = static_cast<unsigned char>(utf8[1]);
        if (!isCont(b1)) return false;
        const std::uint32_t cp = ((static_cast<std::uint32_t>(b0 & 0x1Fu)) << 6) | (b1 & 0x3Fu);
        out = static_cast<std::uint16_t>(cp);
        return true;
    }
    if (b0 >= 0xE0u && b0 <= 0xEFu) {
        if (utf8.size() < 3) return false;
        const auto b1 = static_cast<unsigned char>(utf8[1]);
        const auto b2 = static_cast<unsigned char>(utf8[2]);
        if (!isCont(b1) || !isCont(b2)) return false;
        const std::uint32_t cp = ((static_cast<std::uint32_t>(b0 & 0x0Fu)) << 12) |
                                 ((static_cast<std::uint32_t>(b1 & 0x3Fu)) << 6)  |
                                  (b2 & 0x3Fu);
        if (cp < 0x800u || (cp >= 0xD800u && cp <= 0xDFFFu)) return false;
        out = static_cast<std::uint16_t>(cp);
        return true;
    }
    if (b0 >= 0xF0u && b0 <= 0xF4u) {
        if (utf8.size() < 4) return false;
        const auto b1 = static_cast<unsigned char>(utf8[1]);
        const auto b2 = static_cast<unsigned char>(utf8[2]);
        const auto b3 = static_cast<unsigned char>(utf8[3]);
        if (!isCont(b1) || !isCont(b2) || !isCont(b3)) return false;
        const std::uint32_t cp = ((static_cast<std::uint32_t>(b0 & 0x07u)) << 18) |
                                 ((static_cast<std::uint32_t>(b1 & 0x3Fu)) << 12) |
                                 ((static_cast<std::uint32_t>(b2 & 0x3Fu)) << 6)  |
                                  (b3 & 0x3Fu);
        if (cp < 0x10000u || cp > 0x10FFFFu) return false;
        // High surrogate (first UTF-16 code unit for supplementary scalar values).
        out = static_cast<std::uint16_t>(0xD800u + ((cp - 0x10000u) >> 10));
        return true;
    }
    return false;
}

// Clamp an RPC limit parameter: <= 0 falls back to `defaultVal`, values
// exceeding `maxVal` clamp to `maxVal` (never reset to default).
inline std::size_t ClampRpcLimit(std::int64_t requested,
                                 std::size_t  defaultVal,
                                 std::size_t  maxVal) noexcept {
    if (requested <= 0) return defaultVal;
    const auto u = static_cast<std::uint64_t>(requested);
    if (u > static_cast<std::uint64_t>(maxVal)) return maxVal;
    return static_cast<std::size_t>(u);
}

// 32-bit OOM pre-check threshold as 75% of the process's actual virtual
// address space (`GlobalMemoryStatusEx().ullTotalVirtual`). Properly protects
// non-LAA 2 GB 32-bit games (1.5 GB threshold) as well as 4 GB WOW64 LAA games
// (~3.0 GB threshold).
inline std::uint64_t ComputeX86PrivateUsageRefuseThreshold(
    std::uint64_t totalVirtualBytes) noexcept {
    if (totalVirtualBytes == 0) {
        return 1536ULL * 1024 * 1024;  // conservative 75% of 2 GB fallback
    }
    return (totalVirtualBytes / 4ULL) * 3ULL;
}

// Private memory is only part of what fills a 32-bit address space: reserved heap
// arenas, images and file views count too, and a game can run out far below the share
// above. So a snapshot also needs this much of it free to start, and stops at the
// smaller share.
inline constexpr unsigned kSnapshotRefuseFreePercent = 15;
inline constexpr unsigned kSnapshotStopFreePercent   = 10;

/// Whether `free` is less than `percent` of `total`; false when the total is unknown.
inline constexpr bool FreeShareBelow(std::uint64_t free, std::uint64_t total, unsigned percent) noexcept {
    return total != 0 && free < total / 100u * percent;
}

// Private usage at which a snapshot's decode stops: what the process had before, plus
// `headroomBytes`. A 32-bit process also stops at 80% of its address space, however
// much memory the machine has: images, stacks and fragments need the rest. That is
// above the pre-check's threshold, so a capture that was let in has room to work with.
inline std::uint64_t ComputeSnapshotMemoryBudget(std::uint64_t privateUsageBytes,
                                                 std::uint64_t headroomBytes,
                                                 std::uint32_t pointerSize,
                                                 std::uint64_t totalVirtualBytes) noexcept {
    const std::uint64_t budget = privateUsageBytes + headroomBytes;
    if (pointerSize != 4) return budget;
    const std::uint64_t space = totalVirtualBytes != 0 ? totalVirtualBytes : 2048ULL * 1024 * 1024;
    return (std::min)(budget, (space / 5ULL) * 4ULL);
}

}  // namespace Discrete::ExportHelpers
