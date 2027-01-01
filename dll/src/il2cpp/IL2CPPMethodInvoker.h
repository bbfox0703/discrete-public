// IL2CPPMethodInvoker.h — callMethod backend (IL2CPP).
//
// Resolves a method by class + name (+ optional signatureMatch substring),
// marshals typed CallArgs into the IL2CPP `void**` params array, invokes
// `il2cpp_runtime_invoke` (static or instance), captures managed exceptions,
// and unboxes the return value into a typed CallReturn.
#pragma once

#include "IL2CPPTypes.h"

#include <cstdint>
#include <string>
#include <vector>

namespace Discrete::IL2CPP {

// Wire `type` tag for an argument or return value. Mirrors the JSON arg
// schema in docs/lua-invoke.md exactly. ExportAPI.cpp parses the JSON and
// produces a CallArg per element of the request `args` array.
enum class CallArgKind {
    Null,
    Bool,
    Byte,
    SByte,
    Int16,
    UInt16,
    Int32,
    UInt32,
    Int64,
    UInt64,
    Float,
    Double,
    Char,
    String,    // alloc Il2CppString* via il2cpp_string_new(utf8).
    Address,
    ValueStruct,  // value-type-by-value arg (Vector3/Quaternion/…) — raw
                  // little-endian struct bytes carried in `bytes`. params[i]
                  // points at a padded backing buffer (value-type convention).
};

struct CallArg {
    CallArgKind   kind = CallArgKind::Null;
    std::int64_t  i64  = 0;        // signed integer carrier
    std::uint64_t u64  = 0;        // unsigned integer / address / char carrier
    double        f    = 0.0;      // float / double carrier (separate so cast-loss is visible)
    std::string   s;               // utf-8 (string args)
    std::vector<std::uint8_t> bytes;  // ValueStruct — raw struct value bytes
};

// Discriminated return shape. The invoker fills `kind` per the resolved
// method's formal returnType; ExportAPI.cpp picks the right JSON key
// (returnValue: number / null / hex string).
struct CallReturn {
    enum class Kind {
        Void,
        Bool,
        SignedInt,    // any signed integer width — value lives in i64
        UnsignedInt,  // any unsigned integer width — value in u64
        Float,        // single or double — value in f
        Address,      // reference-type return, raw managed pointer in u64
        String,       // managed string decoded to UTF-8 in s
        NullString,   // a null System.String
        ValueStruct,  // value-type-by-value return — raw unboxed bytes in `bytes`
        Unsupported,  // value-type-by-value return we can't decode
    };
    Kind          kind = Kind::Void;
    std::string   typeName;        // e.g. "System.Int32", "System.Void"
    std::int64_t  i64  = 0;
    std::uint64_t u64  = 0;
    double        f    = 0.0;
    std::string   s;               // for Kind::String
    std::string   note;            // why the value of a Kind::String is not in `s`; empty when it is
    std::vector<std::uint8_t> bytes;  // for Kind::ValueStruct — raw struct bytes
};

struct CallMethodResult {
    bool          ok = false;             // true iff call ran AND no managed exception
    std::string   error;                  // protocol-level (resolution / arg / config). Empty if call ran.
    std::string   exception;              // managed exception "Type: message". Empty if no exception.
    CallReturn    ret;
    void*         addressCalled   = nullptr;
    std::string   methodSignature;        // rendered "(System.Int32, System.Single)"
    std::string   humanSuffix;
    std::int64_t  elapsedMs       = 0;
};

// `instance` is the managed object for an instance method (an error when it is
// 0) and is ignored for a static one.
// `wantStructReturn` opts into decoding a value-type-by-value return
// (Vector3/Quaternion/…) into CallReturn::bytes: the boxed return is unboxed
// and `class_value_size` (or `structReturnSizeHint` when the export is
// unbound / returns garbage) bytes are copied out. Off by default so the
// legacy shape (Unsupported + note) is unchanged for callers that don't ask.
CallMethodResult CallMethod(Il2CppClass* klass,
                            const std::string& methodName,
                            const std::string& signatureMatch,
                            std::uintptr_t instance,
                            const std::vector<CallArg>& args,
                            bool wantStructReturn = false,
                            std::uint32_t structReturnSizeHint = 0);

}  // namespace Discrete::IL2CPP
