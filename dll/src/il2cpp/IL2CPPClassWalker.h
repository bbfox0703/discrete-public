// IL2CPPClassWalker.h — class / field / method enumeration on top of
// IL2CPPResolver. API mirrors mono/MonoClassWalker.h but the underlying calls
// hit GameAssembly.dll directly (no metadata-table walk required: IL2CPP gives
// us il2cpp_image_get_class_count + il2cpp_image_get_class).
#pragma once

#include "IL2CPPTypes.h"
#include "MetadataTypeMatch.h"
#include "../shared/OwnMemory.h"

#include <cstdint>
#include <string>
#include <vector>

namespace Discrete::ManagedString { class StringIdentity; }

namespace Discrete::IL2CPP {

struct ClassEntry {
    std::string  ns;
    std::string  name;
    Il2CppClass* klass = nullptr;
};

struct FieldEntry {
    std::string   name;
    std::string   typeName;
    std::int32_t  offset = 0;          // normalized offset (-1 sentinel for thread-static/invalid)
    std::uint32_t flags  = 0;
    // Enum / value-type detection — see the Mono walker for the rationale.
    // Defaults to false; populated only when the type → class bridge
    // (il2cpp_class_from_il2cpp_type) is available.
    bool          isEnum             = false;
    bool          isValueType        = false;
    std::string   underlyingTypeName;
    // Inline size of a value-type instance field, enums included. 0 = not known.
    std::size_t   valueSize          = 0;
    // Runtime class of an inline value-type STRUCT field (isValueType &&
    // !isEnum, not a primitive), captured during ReadClassInfo so the decode
    // paths recurse into struct members by class pointer instead of
    // re-resolving by name. nullptr otherwise. Never owned. See the Mono walker
    // for the full rationale.
    Il2CppClass*  valueTypeClass     = nullptr;
    // For 1D array fields (`T[]`), element layout resolved once via
    // il2cpp_class_get_element_class + il2cpp_class_is_valuetype +
    // il2cpp_class_value_size (+ enum underlying type) during ReadClassInfo.
    bool          arrayElemLayoutKnown = false;
    bool          arrayElemIsValueType = false;
    bool          arrayElemIsEnum      = false;
    std::size_t   arrayElemSize        = 0;
    std::string   arrayElemUnderlyingTypeName;
    // The exact class of an enum field, or of a T[] field's enum elements: what the
    // type name alone does not give for a nested enum or one of two same-named ones.
    std::string   enumAssembly;
    std::string   enumNs;
    std::string   enumName;            // "Outer/Inner"; empty = not an enum, or not known
};

struct MethodEntry {
    std::string   name;
    std::uint32_t token   = 0;
    std::uint32_t flags   = 0;
    void*         pointer = nullptr;   // AOT native code address
};

// An Il2CppClass* is an object-header word, so whatever holds one outside a stack
// frame lives in OwnMemory (a ClassInfo in an OwnMemory::Map, say).
struct ClassInfo {
    ClassEntry               self;
    ClassEntry               parent;
    std::size_t              valueSize = 0;  // inline size of a value type; 0 = not one, or not known
    bool                     layoutOpen = false;  // the field offsets need not be those of an object
    OwnMemory::Vector<FieldEntry> fields;
    std::vector<MethodEntry> methods;
};

struct ClassInfoResult {
    bool      ok = false;
    ClassInfo info;
};

// The classes `image` declares, nested ones included. FindClass also finds the ones it
// forwards to another image.
OwnMemory::Vector<ClassEntry> EnumerateClasses(const Il2CppImage* image);
Il2CppClass*            FindClass(const Il2CppImage* image,
                                  const std::string& ns, const std::string& name);

// The runtime's System.String, for telling a string object from anything else. Looks the class up on the
// first calls, attaching the thread for it. Any thread.
ManagedString::StringIdentity& RuntimeString();

ClassInfoResult         ReadClassInfo(Il2CppClass* klass);

// What singles `klass` out in global-metadata.dat. False when it is not a class.
bool                    IdentifyClass(Il2CppClass* klass, Metadata::TypeIdentity& out);

// Image that declares `klass`, which is not always one that finds it by name (a type
// forwarder). nullptr when not known. The thread is attached.
const Il2CppImage*      ClassImage(Il2CppClass* klass);

// Assembly that declares `klass`, without ".dll". Empty when not known.
std::string             ClassAssembly(Il2CppClass* klass);

// SEH-guarded il2cpp_object_get_class on a raw managed object pointer. Returns
// nullptr if the resolver lacks the export, the pointer is null, or the call
// faults (false-positive / garbage array slot).
Il2CppClass*            ClassOfObject(std::uintptr_t objPtr);

/// SEH-guarded sanity probe used by callers that resolve an
/// <c>Il2CppClass*</c> from an unverified source — e.g. the first qword of
/// an object header (klass-from-header expand path). Returns true when
/// <c>il2cpp_class_get_name(klass)</c> yields a non-empty C string without
/// access-violating. Falls back to false on any SEH or null-export.
bool ProbeKlassValid(Il2CppClass* klass);

// Guarded accessors for a class of any origin. "" / false when the export is
// missing or faults.
std::string ClassLeafName(Il2CppClass* klass);
std::string ClassNamespace(Il2CppClass* klass);
bool        ClassIsValueType(Il2CppClass* klass);

// Whether `klass` is, or derives from, the class `ns`.`name`. Attaches the thread.
bool ClassDerivesFrom(Il2CppClass* klass, const std::string& ns, const std::string& name);

// Whether an object of exactly the class `klass` starts at `address`. Only reads
// memory, so any address may be asked about.
bool IsObjectOfClass(std::uintptr_t address, Il2CppClass* klass);

struct StaticFieldAddress {
    bool          ok      = false;
    void*         address = nullptr;
    std::int32_t  offset  = -1;        // normalized offset (-1 for thread-static / unresolved)
    std::string   typeName;
    std::uint32_t flags   = 0;
    std::string   reason;              // populated when !ok ("not_static" / "literal" / "thread_static" / ...)
};
StaticFieldAddress ResolveStaticFieldAddress(Il2CppClass* klass, const std::string& fieldName);

/// A class's static storage base. Mirror of `Mono::ResolveStaticBaseAddress`.
/// Returns nullptr when the class has no static storage or the resolver isn't
/// bound. Per-field addresses are `base + f.offset`, using offsets already in
/// hand from <see cref="ReadClassInfo"/>.
void* ResolveStaticBaseAddress(Il2CppClass* klass);

struct MethodPointer {
    bool          ok         = false;
    bool          ambiguous  = false;  // true when >1 overload shares `methodName`
    std::size_t   matchCount = 0;
    void*         address    = nullptr;
    std::string   name;
    std::uint32_t token      = 0;
};
MethodPointer GetMethodPointerByName(Il2CppClass* klass, const std::string& methodName);

// Bulk enumeration used by dumpIl2cppSymbols. Like ReadClassInfo's method
// pass but additionally reads each method's parameter types so the caller
// can compute a symbol-safe overload-disambiguating suffix via
// shared/MethodSignatureFormat.h::MakeHumanSuffix. Heavier than
// ReadClassInfo (one runtime param-type call per parameter) so we only
// pay it in bulk-dump paths the user explicitly invokes.
struct MethodSignatureEntry {
    std::string              name;
    std::uint32_t            token       = 0;
    std::uint32_t            flags       = 0;
    void*                    pointer     = nullptr;  // AOT native code (nullptr for abstract / uncompiled generics)
    std::vector<std::string> paramTypes;
    std::string              humanSuffix;
};
std::vector<MethodSignatureEntry> EnumerateMethodSignatures(Il2CppClass* klass);

}  // namespace Discrete::IL2CPP
