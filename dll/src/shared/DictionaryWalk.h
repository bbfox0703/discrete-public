// DictionaryWalk.h — runtime-independent parts of the Dictionary<K,V> walk: where the
// object keeps its entries, and how a key is named.
#pragma once

#include <nlohmann/json.hpp>

#include <cstddef>
#include <cstdint>
#include <string>

namespace Discrete::DictionaryWalk {

// Case-insensitive field-name match tolerating one leading underscore.
// referencesource uses `entries`/`count`/`hashCode`; some corlibs prefix `_`.
inline bool NameIs(const std::string& s, const char* want) {
    const char* p = s.c_str();
    if (*p == '_') ++p;
    for (; *p != '\0' && *want != '\0'; ++p, ++want) {
        char a = (*p >= 'A' && *p <= 'Z') ? static_cast<char>(*p + 32) : *p;
        char b = (*want >= 'A' && *want <= 'Z') ? static_cast<char>(*want + 32) : *want;
        if (a != b) return false;
    }
    return *p == '\0' && *want == '\0';
}

// Header-inclusive offsets inside the dictionary object; -1 = no such field.
struct FieldOffsets {
    std::int32_t entries   = -1;
    std::int32_t count     = -1;
    std::int32_t freeCount = -1;

    bool Found() const noexcept { return entries >= 0 && count >= 0; }
};

inline constexpr int kMaxParentDepth = 16;

// `readInfo(klass)` answers the fields a class declares itself, `parentOf(klass)` its
// parent or null. The object may be of a class derived from Dictionary, which may have an
// `entries` and a `count` of its own. Nothing below Dictionary has them, so the match
// nearest the root is the dictionary's. False when the object's own class is unreadable.
template <typename Klass, typename ReadInfo, typename ParentOf>
bool FindFields(Klass* klass, ReadInfo&& readInfo, ParentOf&& parentOf, FieldOffsets& out) {
    out = {};
    for (int depth = 0; klass != nullptr && depth < kMaxParentDepth; ++depth) {
        const auto res = readInfo(klass);
        if (!res.ok) return depth > 0;
        FieldOffsets own;
        for (const auto& f : res.info.fields) {
            if (f.flags & 0x10u) continue;  // skip statics
            if      (own.entries   < 0 && NameIs(f.name, "entries"))   own.entries   = f.offset;
            else if (own.count     < 0 && NameIs(f.name, "count"))     own.count     = f.offset;
            else if (own.freeCount < 0 && NameIs(f.name, "freecount")) own.freeCount = f.offset;
        }
        if (own.Found()) out = own;
        klass = parentOf(klass);
    }
    return true;
}

// A struct key with this many characters gets no further members.
inline constexpr std::size_t kStructKeyLabelChars = 160;

// Short human-readable label of a decoded key; a struct is `(member, member)`. `slot` names
// a key that has no readable value, and tells apart two struct keys whose text was cut.
inline std::string KeyLabel(const nlohmann::json& key, std::size_t slot) {
    using nlohmann::json;
    if (key.contains("string")) {
        const json& s = key["string"];
        if (s.is_string()) return s.get<std::string>();
        if (s.is_null())   return "null";
    }
    if (key.contains("value")) {
        const json& v = key["value"];
        // NB: is_number_integer() is also true for unsigned in nlohmann, so the
        // unsigned check must come first to avoid get<long long> overflow.
        if (v.is_boolean())         return v.get<bool>() ? "true" : "false";
        if (v.is_number_unsigned()) return std::to_string(v.get<unsigned long long>());
        if (v.is_number_integer())  return std::to_string(v.get<long long>());
        if (v.is_number_float())    return std::to_string(v.get<double>());
        if (key.contains("value_kind")) return key["value_kind"].get<std::string>();
        return v.dump();
    }
    if (key.contains("fields") && key["fields"].is_array() && !key["fields"].empty()) {
        std::string out;
        for (const json& member : key["fields"]) {
            out += out.empty() ? "(" : ", ";
            if (out.size() > kStructKeyLabelChars) {
                out += "... #" + std::to_string(slot);
                break;
            }
            out += KeyLabel(member, slot);
        }
        return out + ")";
    }
    if (key.contains("ptr") && key["ptr"].is_string()) return key["ptr"].get<std::string>();
    return "#" + std::to_string(slot);
}

}  // namespace Discrete::DictionaryWalk
