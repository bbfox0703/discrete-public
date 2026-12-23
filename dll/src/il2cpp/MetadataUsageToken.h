// MetadataUsageToken.h — the encoded token a metadata usage slot of
// GameAssembly.dll holds until the first method that needs it runs.
//
// From metadata v27 on, every class, method, field or string literal that compiled
// code uses has a pointer-sized slot in the data section. The file ships it with a
// token; il2cpp_codegen_initialize_runtime_metadata replaces the token by the
// runtime pointer. Before v27 such a slot is empty until then.
//
//   bits 32-63  zero
//   bits 29-31  kind
//   bits  1-28  index into the table of that kind; for TypeInfo the types[] array of
//               Il2CppMetadataRegistration
//   bit      0  set: not initialised yet (a pointer never has it)
#pragma once

#include <cstdint>

namespace Discrete::IL2CPP {

inline constexpr std::uint8_t  kUsageKindTypeInfo  = 1;
inline constexpr std::uint32_t kUsageTokenMaxIndex = 0x0FFFFFFFu;

struct UsageToken {
    std::uint8_t  kind  = 0;   // 0 = the value is not a token
    std::uint32_t index = 0;
};

constexpr UsageToken DecodeUsageToken(std::uint64_t slotValue) noexcept {
    if ((slotValue >> 32) != 0 || (slotValue & 1u) == 0) return {};
    const auto lo   = static_cast<std::uint32_t>(slotValue);
    const auto kind = static_cast<std::uint8_t>(lo >> 29);
    if (kind == 0) return {};
    return {kind, (lo & 0x1FFFFFFFu) >> 1};
}

constexpr std::uint64_t EncodeTypeInfoToken(std::uint32_t typeIndex) noexcept {
    return (static_cast<std::uint64_t>(kUsageKindTypeInfo) << 29) |
           (static_cast<std::uint64_t>(typeIndex & kUsageTokenMaxIndex) << 1) | 1u;
}

}  // namespace Discrete::IL2CPP
