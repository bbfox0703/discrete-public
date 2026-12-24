// GroupProbeRule.h — which raw hits of a group scan count for a field.
//
// A slot scans the heap once per width it may be stored in, so a hit says only
// that some bytes read as the wanted value at that width. It is the field's value
// when the probe read the whole field the way the field is stored: the low half
// of an Int32, or an Int32 whose bits happen to be a tiny float, is not.
#pragma once

#include "Memory.h"

#include <cstdint>
#include <cstring>
#include <string>
#include <string_view>
#include <vector>

namespace Discrete::GroupScan {

inline constexpr bool IsFloatWidth(Memory::ValueDataType t) noexcept {
    return t == Memory::ValueDataType::Float || t == Memory::ValueDataType::Double;
}

inline constexpr bool IsSignedWidth(Memory::ValueDataType t) noexcept {
    using DT = Memory::ValueDataType;
    return t == DT::Int8 || t == DT::Int16 || t == DT::Int32 || t == DT::Int64;
}

// The width a CLR primitive is stored at. False for anything a number is not
// searched in: IntPtr / UIntPtr, references, structs, an empty name.
inline bool ScalarWidth(std::string_view clrName, Memory::ValueDataType& out) noexcept {
    using DT = Memory::ValueDataType;
    struct Row { std::string_view name; DT width; };
    static constexpr Row kRows[] = {
        {"System.SByte", DT::Int8},   {"System.Byte", DT::UInt8},    {"System.Boolean", DT::UInt8},
        {"System.Int16", DT::Int16},  {"System.UInt16", DT::UInt16}, {"System.Char", DT::UInt16},
        {"System.Int32", DT::Int32},  {"System.UInt32", DT::UInt32},
        {"System.Int64", DT::Int64},  {"System.UInt64", DT::UInt64},
        {"System.Single", DT::Float}, {"System.Double", DT::Double},
    };
    for (const Row& r : kRows) {
        if (r.name == clrName) { out = r.width; return true; }
    }
    return false;
}

// Whether a hit of `probe` with the bytes `matched` is the value of a scalar of type
// `scalarType`. `leafWidth` is then the scalar's own width: a signed probe also stands
// for the unsigned one of its size and the reverse, as long as both read the same
// number, which they do with the top bit clear.
inline bool ProbeReadsScalar(Memory::ValueDataType probe, const std::uint8_t* matched,
                             std::string_view scalarType, Memory::ValueDataType& leafWidth) noexcept {
    if (!ScalarWidth(scalarType, leafWidth)) return false;
    const std::size_t size = Memory::ValueDataTypeSize(probe);
    return size == Memory::ValueDataTypeSize(leafWidth) &&
           IsFloatWidth(probe) == IsFloatWidth(leafWidth) &&
           (IsSignedWidth(probe) == IsSignedWidth(leafWidth) || (matched[size - 1] & 0x80u) == 0);
}

// The same for the scalars that start at the hit address: one of them is enough.
inline bool ProbeReadsAnyScalar(Memory::ValueDataType probe, const std::uint8_t* matched,
                                const std::vector<std::string>& scalarTypes,
                                Memory::ValueDataType& leafWidth) noexcept {
    for (const std::string& name : scalarTypes) {
        if (ProbeReadsScalar(probe, matched, name, leafWidth)) return true;
    }
    return false;
}

// Whether two requests of one slot find the same addresses: the same bytes at the
// same size, as for Int32 and UInt32 of a positive value. A float request compares
// with a tolerance, so equal bytes make it the twin of another float request alone.
inline bool SameProbe(const Memory::ValueScanRequest& a, const Memory::ValueScanRequest& b) noexcept {
    const std::size_t size = Memory::ValueDataTypeSize(a.dataType);
    return a.scanType == b.scanType && size == Memory::ValueDataTypeSize(b.dataType) &&
           IsFloatWidth(a.dataType) == IsFloatWidth(b.dataType) &&
           std::memcmp(a.lo, b.lo, size) == 0 &&
           (a.scanType != Memory::ValueScanType::Range || std::memcmp(a.hi, b.hi, size) == 0);
}

}  // namespace Discrete::GroupScan
