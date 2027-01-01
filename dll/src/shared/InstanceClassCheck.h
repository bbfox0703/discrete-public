// InstanceClassCheck.h — whether an object may be passed as `this` to a method of a class.
//
// The runtime's invoke does not check `this`. An engine method called on an object of an
// unrelated class reads its native handle from whatever field sits there and faults inside
// the runtime, which leaves the runtime's locks held: the game then hangs on the next
// lookup and cannot exit. Refusing such a call before invoking keeps the game usable.
#pragma once

#include <cstddef>
#include <string>
#include <utility>

namespace Discrete::Shared {

// A class name the runtime handed back, copied byte by byte through `readByte(p, c)` so a
// class pointer read from a non-object gives a short or empty name instead of a fault.
template <typename ReadByte>
std::string ReadBoundedName(const char* s, ReadByte&& readByte, std::size_t maxChars = 255) {
    std::string out;
    if (s == nullptr) return out;
    for (std::size_t i = 0; i < maxChars; ++i) {
        char c = 0;
        if (!readByte(s + i, c) || c == '\0') break;
        out.push_back(c);
    }
    return out;
}

enum class InstanceClassVerdict {
    Compatible,    // the object's class is the target or derives from it
    Incompatible,  // the object's class chain ends without meeting the target
    Unchecked,     // cannot be judged here (struct, interface, chain too deep): invoke as before
    NotAnObject,   // the pointer has no class
};

// Deepest class chain followed; real hierarchies are a few dozen at most, and a chain longer
// than this is read from memory that is not a class.
inline constexpr int kInstanceClassMaxDepth = 64;

// `parent(k)` gives k's base class or null at the root; `ident(k)` gives {namespace, name}.
// A class is matched by pointer or by namespace and name, because a method resolved on a
// generic definition belongs to a different class object than the instantiated one the
// object carries. A struct target is not judged: `this` is then the unboxed value, not an
// object. A target with no base class other than System.Object is an interface, whose
// implementers the base chain does not list.
template <typename K, typename ParentFn, typename IdentFn>
InstanceClassVerdict CheckInstanceClass(K* objectClass, K* target, bool targetIsValueType,
                                        ParentFn&& parent, IdentFn&& ident) {
    if (target == nullptr || targetIsValueType) return InstanceClassVerdict::Unchecked;
    if (objectClass == nullptr) return InstanceClassVerdict::NotAnObject;

    const std::pair<std::string, std::string> want = ident(target);
    K* cur = objectClass;
    for (int depth = 0; cur != nullptr; ++depth) {
        if (depth >= kInstanceClassMaxDepth) return InstanceClassVerdict::Unchecked;
        if (cur == target) return InstanceClassVerdict::Compatible;
        if (!want.second.empty() && ident(cur) == want) return InstanceClassVerdict::Compatible;
        cur = parent(cur);
    }

    if (parent(target) == nullptr && !(want.first == "System" && want.second == "Object"))
        return InstanceClassVerdict::Unchecked;
    return InstanceClassVerdict::Incompatible;
}

// Whether `klass` is, or derives from, the class `ns`.`name`. `parent` and `ident` as above.
template <typename K, typename ParentFn, typename IdentFn>
bool DerivesFrom(K* klass, const std::string& ns, const std::string& name,
                 ParentFn&& parent, IdentFn&& ident) {
    const std::pair<std::string, std::string> want{ns, name};
    for (int depth = 0; klass != nullptr && depth < kInstanceClassMaxDepth; ++depth) {
        if (ident(klass) == want) return true;
        klass = parent(klass);
    }
    return false;
}

}  // namespace Discrete::Shared
