// ManagedString.h — reads a System.String object out of game memory and tells it from anything else.
//
// A slot declared System.String can hold a stale pointer or one to some other object, whose bytes may well
// pass for a length and characters. The object's header says what it is. The header is compared as plain
// memory: the runtime must not be asked about a pointer that may not be an object.
//
// Header-only and runtime-independent. A `Read` is `bool(std::uintptr_t from, void* to, std::size_t bytes)`,
// false when the range cannot be read.
#pragma once

#include "ExportHelpers.h"
#include "ManagedLayout.h"
#include "ThrottledRetry.h"

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

namespace Discrete::ManagedString {

// What the first word of an object points to.
enum class HeaderWord {
    Class,   // IL2CPP: the Il2CppClass
    VTable,  // Mono: a MonoVTable, one per domain, whose own first word is the MonoClass*
};

// The System.String class of the running runtime, as object headers name it. Keep it in static storage: on
// the heap, a scan for String objects would find the words it holds.
class StringIdentity {
public:
    // Objects read without a single match before the class is worth a warning.
    static constexpr std::uint32_t kDoubtAfter = 256u;

    explicit StringIdentity(HeaderWord word) noexcept : word_(word) {}
    StringIdentity(const StringIdentity&)            = delete;
    StringIdentity& operator=(const StringIdentity&) = delete;

    // Asks `lookup()` for the class (0: not found) until there is one, at most once per retry interval.
    // Never waits: a thread that comes while another one asks goes on without the class.
    template <typename NowFn, typename LookupFn>
    void Resolve(NowFn&& nowMs, LookupFn&& lookup) {
        if (class_.load(std::memory_order_relaxed) != 0u) return;
        const std::uint64_t now  = nowMs();
        std::uint64_t       last = lastTryMs_.load(std::memory_order_relaxed);
        if (!RetryPolicy::CanRetryNow(last, now) ||
            !lastTryMs_.compare_exchange_strong(last, RetryPolicy::NonZeroTick(now))) return;
        class_.store(lookup(), std::memory_order_relaxed);
    }

    // Whether an object that starts with `header` is no String. Always false until one object has carried
    // the class: if real strings carry another one, every string of the game would be refused.
    template <typename Read>
    bool Rejects(std::uintptr_t header, Read&& rd) {
        const std::uintptr_t klass = class_.load(std::memory_order_relaxed);
        if (klass == 0u) return false;
        if (Names(header, klass, rd)) {
            if (!Confirmed()) confirmed_.store(true, std::memory_order_relaxed);
            return false;
        }
        if (Confirmed()) return true;
        unmatched_.fetch_add(1u, std::memory_order_relaxed);
        return false;
    }

    std::uintptr_t Class() const noexcept { return class_.load(std::memory_order_relaxed); }
    bool Confirmed() const noexcept { return confirmed_.load(std::memory_order_relaxed); }

    // True once, when kDoubtAfter objects were read and none of them carried the class.
    bool TakeDoubt() noexcept {
        return !Confirmed() && unmatched_.load(std::memory_order_relaxed) >= kDoubtAfter &&
               !doubtTaken_.exchange(true, std::memory_order_relaxed);
    }

private:
    template <typename Read>
    bool Names(std::uintptr_t header, std::uintptr_t klass, Read&& rd) {
        if (header == 0u) return false;
        if (word_ == HeaderWord::Class) return header == klass;
        // Nearly every string of a game has the same vtable, so one is worth remembering.
        if (header == knownVTable_.load(std::memory_order_relaxed)) return true;
        std::uintptr_t named = 0;
        if (!rd(header, &named, sizeof(named)) || named != klass) return false;
        knownVTable_.store(header, std::memory_order_relaxed);
        return true;
    }

    const HeaderWord            word_;
    std::atomic<std::uintptr_t> class_{0};
    std::atomic<std::uintptr_t> knownVTable_{0};
    std::atomic<std::uint64_t>  lastTryMs_{0};
    std::atomic<std::uint32_t>  unmatched_{0};
    std::atomic<bool>           confirmed_{false};
    std::atomic<bool>           doubtTaken_{false};
};

// How many characters (UTF-16 units) one reply may still carry. The reply is built inside the game, which
// in a 32-bit process has little address space to give.
class CharBudget {
public:
    explicit CharBudget(std::size_t units) noexcept : left_(units) {}
    // False, with nothing taken, when fewer than `units` are left.
    bool Take(std::size_t units) noexcept {
        if (units > left_) return false;
        left_ -= units;
        return true;
    }

private:
    std::size_t left_;
};

// Longest string read; a longer length is taken for something else than one.
inline constexpr std::int32_t kMaxStringChars = 65536;

enum class StringState { Text, HeaderUnreadable, OtherClass, BadLength, OverBudget, CharsUnreadable, NotText };

struct StringRead {
    StringState             state  = StringState::HeaderUnreadable;
    std::int32_t            length = 0;     // as the object has it, once the header was read
    ExportHelpers::Utf16Text text;          // of a Text only
};

// `string_error` on the wire; null for a Text.
inline const char* StringError(StringState state) noexcept {
    switch (state) {
        case StringState::Text:             return nullptr;
        case StringState::HeaderUnreadable: return "header unreadable";
        case StringState::OtherClass:       return "not a System.String object";
        case StringState::BadLength:        return "implausible length";
        case StringState::OverBudget:       return "not read (reply limit)";
        case StringState::CharsUnreadable:  return "chars unreadable";
        case StringState::NotText:          return "not text (pointer is not a real string)";
    }
    return "unknown";
}

// The object at `object`, which must not be null.
template <typename Read>
StringRead ReadManagedString(std::uintptr_t object, StringIdentity& identity, Read&& rd,
                             CharBudget* budget = nullptr) {
    StringRead out;
    std::uint8_t head[ManagedLayout::kStringCharsOffset] = {};
    if (!rd(object, head, sizeof(head))) return out;
    std::uintptr_t header = 0;
    std::memcpy(&header, head, sizeof(header));
    std::memcpy(&out.length, head + ManagedLayout::kStringLengthOffset, sizeof(out.length));

    const auto with = [&out](StringState state) { out.state = state; return std::move(out); };
    if (identity.Rejects(header, rd)) return with(StringState::OtherClass);
    if (out.length < 0 || out.length > kMaxStringChars) return with(StringState::BadLength);
    const auto count = static_cast<std::size_t>(out.length);
    if (budget != nullptr && !budget->Take(count)) return with(StringState::OverBudget);

    std::vector<std::uint16_t> chars(count);
    if (count > 0u && !rd(object + ManagedLayout::kStringCharsOffset, chars.data(), count * 2u))
        return with(StringState::CharsUnreadable);
    ExportHelpers::Utf16Text text = ExportHelpers::DecodeUtf16(chars.data(), chars.size());
    // A NUL, or a quarter of control characters and lone surrogates, on a text long enough to judge. CJK
    // text has neither.
    const std::size_t suspicious = text.ctrlCount + text.replCount;
    if (count >= 2u && (text.nulCount > 0u || suspicious * 4u >= count)) return with(StringState::NotText);
    out.text = std::move(text);
    return with(StringState::Text);
}

// The reply fields of a System.String slot at `slot`: `ptr` with `string` + `string_length`, a null
// `string`, or `string_error`; `error` when the slot itself cannot be read. A `string_error` that is about
// the length brings `string_length` along.
template <typename Read>
nlohmann::json DecodeStringSlot(std::uintptr_t slot, StringIdentity& identity, Read&& rd,
                                CharBudget* budget = nullptr) {
    nlohmann::json out;
    std::uintptr_t object = 0;
    if (!rd(slot, &object, sizeof(object))) { out["error"] = "unreadable"; return out; }
    char hex[32];
    std::snprintf(hex, sizeof(hex), "0x%016llX", static_cast<unsigned long long>(object));
    out["ptr"] = hex;
    if (object == 0u) { out["string"] = nullptr; return out; }

    StringRead s = ReadManagedString(object, identity, rd, budget);
    if (s.state == StringState::Text) {
        out["string"]        = std::move(s.text.utf8);
        out["string_length"] = s.length;
        return out;
    }
    out["string_error"] = StringError(s.state);
    if (s.state == StringState::BadLength || s.state == StringState::OverBudget ||
        s.state == StringState::NotText) out["string_length"] = s.length;
    return out;
}

// A findInstances `fieldFilter` predicate on the System.String slot at `slot`. Whatever is not text counts
// as an empty string that could not be decoded.
template <typename Read>
bool EvalStringSlotPredicate(std::uintptr_t slot, StringIdentity& identity, Read&& rd,
                             std::string_view op, std::string_view want) {
    std::uintptr_t object = 0;
    if (!rd(slot, &object, sizeof(object))) return false;
    const StringRead s = object != 0u ? ReadManagedString(object, identity, rd) : StringRead{};
    return ExportHelpers::EvalStringFieldPredicate(op, s.state == StringState::Text, s.text.utf8, want);
}

}  // namespace Discrete::ManagedString
