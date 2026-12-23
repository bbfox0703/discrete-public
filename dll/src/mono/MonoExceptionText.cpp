// MonoExceptionText.cpp — implementation.

#include "MonoExceptionText.h"

#include "../shared/ManagedLayout.h"
#include "../shared/Memory.h"
#include "../shared/SehFilter.h"
#include "MonoResolver.h"

#include <windows.h>

#include <cstddef>
#include <cstring>
#include <vector>

namespace Discrete::Mono {

namespace {

const char* SafeStr(const char* s) { return s ? s : ""; }

#pragma warning(push)
#pragma warning(disable: 4509)
template <typename R, typename A>
R SehCall(R (*fn)(A), A arg) {
    __try { return fn(arg); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return R{}; }
}
MonoClassField* SehNextField(fn_class_get_fields fn, MonoClass* k, void** iter) {
    __try { return fn(k, iter); }
    __except (Seh::RuntimeCallExceptionFilter(GetExceptionCode(), GetExceptionInformation())) { return nullptr; }
}
#pragma warning(pop)

// Where System.Exception keeps its message. The field is `_message` in newer class
// libraries and `message`, at another offset, in the one of an old mono.dll. The
// depth bounds a corrupt chain.
std::size_t MessageOffset(MonoClass* k) {
    const auto& r = GetResolver();
    if (r.class_get_parent != nullptr && r.class_get_fields != nullptr && r.class_get_name != nullptr &&
        r.field_get_name != nullptr && r.field_get_offset != nullptr) {
        for (int depth = 0; k != nullptr && depth < 32; ++depth, k = SehCall(r.class_get_parent, k)) {
            if (std::strcmp(SafeStr(SehCall(r.class_get_name, k)), "Exception") != 0) continue;
            void* iter = nullptr;
            while (MonoClassField* f = SehNextField(r.class_get_fields, k, &iter)) {
                const char* name = SafeStr(SehCall(r.field_get_name, f));
                if (std::strcmp(name, "_message") != 0 && std::strcmp(name, "message") != 0) continue;
                const int offset = SehCall(r.field_get_offset, f);
                if (offset > 0) return static_cast<std::size_t>(offset);
            }
        }
    }
    return ManagedLayout::kExceptionMessageOffset;
}

}  // namespace

std::string DecodeManagedString(std::uintptr_t strPtr) {
    if (strPtr == 0) return {};
    auto rd = [](std::uintptr_t a, void* dst, std::size_t n) {
        return Memory::SafeReadBytes(reinterpret_cast<void*>(a), dst, n);
    };
    std::int32_t len = 0;
    if (!rd(strPtr + ManagedLayout::kStringLengthOffset, &len, 4)) return {};
    if (len <= 0 || len > 65536) return {};

    std::vector<std::uint16_t> chars(static_cast<std::size_t>(len));
    if (!rd(strPtr + ManagedLayout::kStringCharsOffset, chars.data(),
            static_cast<std::size_t>(len) * sizeof(std::uint16_t))) {
        return {};
    }

    std::string utf8;
    utf8.reserve(static_cast<std::size_t>(len));
    auto pushCp = [&utf8](std::uint32_t cp) {
        if (cp < 0x80u) utf8.push_back(static_cast<char>(cp));
        else if (cp < 0x800u) {
            utf8.push_back(static_cast<char>(0xC0u | (cp >> 6)));
            utf8.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
        } else if (cp < 0x10000u) {
            utf8.push_back(static_cast<char>(0xE0u | (cp >> 12)));
            utf8.push_back(static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)));
            utf8.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
        } else {
            utf8.push_back(static_cast<char>(0xF0u | (cp >> 18)));
            utf8.push_back(static_cast<char>(0x80u | ((cp >> 12) & 0x3Fu)));
            utf8.push_back(static_cast<char>(0x80u | ((cp >> 6) & 0x3Fu)));
            utf8.push_back(static_cast<char>(0x80u | (cp & 0x3Fu)));
        }
    };
    for (std::size_t i = 0; i < chars.size(); ++i) {
        std::uint32_t cp = chars[i];
        if (cp >= 0xD800u && cp <= 0xDBFFu && i + 1 < chars.size()) {
            std::uint32_t lo = chars[i + 1];
            if (lo >= 0xDC00u && lo <= 0xDFFFu) {
                cp = 0x10000u + ((cp - 0xD800u) << 10) + (lo - 0xDC00u);
                ++i;
            } else {
                cp = 0xFFFDu;
            }
        } else if (cp >= 0xDC00u && cp <= 0xDFFFu) {
            cp = 0xFFFDu;
        }
        pushCp(cp);
    }
    return utf8;
}

std::string FormatException(MonoObject* exc) {
    if (exc == nullptr) return {};

    const auto& r = GetResolver();
    std::string typeName = "System.Exception";
    MonoClass* excClass = nullptr;
    if (r.object_get_class != nullptr) {
        MonoClass* k = SehCall(r.object_get_class, exc);
        excClass = k;
        if (k != nullptr) {
            std::string ns;
            std::string nm;
            if (r.class_get_namespace != nullptr) ns = SafeStr(SehCall(r.class_get_namespace, k));
            if (r.class_get_name      != nullptr) nm = SafeStr(SehCall(r.class_get_name, k));
            if (!nm.empty()) typeName = ns.empty() ? nm : (ns + "." + nm);
        }
    }

    std::uintptr_t msgPtr = 0;
    auto rd = [](std::uintptr_t a, void* dst, std::size_t n) {
        return Memory::SafeReadBytes(reinterpret_cast<void*>(a), dst, n);
    };
    if (rd(reinterpret_cast<std::uintptr_t>(exc) + MessageOffset(excClass),
           &msgPtr, sizeof(msgPtr)) &&
        msgPtr != 0) {
        std::string msg = DecodeManagedString(msgPtr);
        if (!msg.empty()) return typeName + ": " + msg;
    }
    return typeName;
}

}  // namespace Discrete::Mono
