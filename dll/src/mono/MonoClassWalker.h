// MonoClassWalker.h — class / field / method enumeration on top of MonoResolver.
#pragma once

#include "MonoTypes.h"

#include <cstdint>
#include <string>
#include <vector>

namespace Discrete::ManagedString { class StringIdentity; }

namespace Discrete::Mono {

struct ClassEntry {
    std::string ns;     // namespace ("" for global)
    std::string name;
    std::uint32_t token = 0;
    MonoClass*  klass = nullptr;
};

struct FieldEntry {
    std::string   name;
    std::string   typeName;
    std::int32_t  offset = 0;          // normalized offset (-1 sentinel for thread-static/invalid)
    std::uint32_t flags  = 0;          // FieldAttributes (Static = 0x10, Literal = 0x40, etc.)
    // Enum / value-type detection, so the inspector can classify a field as Leaf
    // (enum/primitive) vs ValueStruct (Vector3 etc.) vs PointerToClass without
    // re-parsing the runtime metadata. Both default to false; populated when the
    // resolver has the right exports bound.
    bool          isEnum             = false;
    bool          isValueType        = false;
    // For enum fields: the underlying integer type name (e.g.
    // "System.Int32"). Empty when isEnum=false or detection failed.
    std::string   underlyingTypeName;
    // Inline size of a value-type instance field, enums included. 0 = not known.
    std::size_t   valueSize          = 0;
    // For an inline value-type STRUCT field (isValueType && !isEnum, not a
    // primitive), the field's runtime class, captured during ReadClassInfo so the
    // snapshot / walkInstance decode can recurse into its members WITHOUT
    // re-resolving the type by name (which is ambiguous for nested types). nullptr
    // otherwise. Raw pointer to an incomplete type — never owned, valid for the
    // session.
    MonoClass*    valueTypeClass     = nullptr;
    // For 1D array fields (`T[]`), element layout resolved once via
    // mono_class_get_element_class + mono_class_is_valuetype +
    // mono_class_value_size (+ enum basetype) during ReadClassInfo, so the snapshot
    // array walk never guesses pointer stride on struct/enum arrays.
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
    std::uint32_t token = 0;
    std::uint32_t flags = 0;           // MethodAttributes
};

struct ClassInfo {
    ClassEntry               self;
    ClassEntry               parent;       // empty if no parent
    std::size_t              valueSize = 0;  // inline size of a value type; 0 = not one, or not known
    bool                     layoutOpen = false;  // the field offsets need not be those of an object
    std::vector<FieldEntry>  fields;
    std::vector<MethodEntry> methods;
};

// Enumerates every type definition in `image`. The image must come from one of
// the AssemblyEntry results returned by EnumerateAssemblies().
std::vector<ClassEntry> EnumerateClasses(MonoImage* image);

// Looks up a class by namespace + name (use "" namespace for top-level types).
// Returns nullptr if not found.
MonoClass* FindClass(MonoImage* image, const std::string& ns, const std::string& name);

// The runtime's System.String, for telling a string object from anything else. Looks the class up on the
// first calls, attaching the thread for it. Any thread.
ManagedString::StringIdentity& RuntimeString();

// Reads parent + fields + methods of a class. Returns std::nullopt when the
// class is null or runtime is unavailable (callers should map to pipe error).
struct ClassInfoResult {
    bool      ok = false;
    ClassInfo info;
};
// forceSetup (default true): when a class reports NO own fields (metadata not
// set up — common for never-instantiated types), force a one-shot
// mono_class_vtable() to populate the field table so the retry sees real
// fields. REQUIRED for the Inspector single-class drilldown.
//
// FREEZE WARNING: mono_class_vtable() from the pipe worker thread races the
// main-thread BDWGC GC and can deadlock the game. One call (single-class
// drilldown) is safe; calling it across thousands of never-set-up classes is
// NOT. BULK metadata scanners MUST pass forceSetup=false: the rare not-set-up
// class shows no fields, and the vtable is never touched.
ClassInfoResult ReadClassInfo(MonoClass* klass, bool forceSetup = true);

// Image that declares `klass`, which is not always one that finds it by name (a type
// forwarder). nullptr when not known. The thread is attached.
MonoImage*      ClassImage(MonoClass* klass);

// Assembly that declares `klass`. Empty when not known.
std::string     ClassAssembly(MonoClass* klass);

// SEH-guarded mono_object_get_class on a raw managed object pointer. Returns
// nullptr if the resolver lacks the export, the pointer is null, or the call
// faults (a false-positive / garbage array slot).
MonoClass* ClassOfObject(std::uintptr_t objPtr);

// SEH-guarded sanity probe for a MonoClass* that came from an unverified source
// (e.g. object_get_class on a false-positive array slot). Returns true only when
// mono_class_get_name yields a non-empty name without faulting. Mirrors
// IL2CPP::ProbeKlassValid; callers gate the element-field walk on this so a
// garbage class can't reach the (unguarded) class_get_parent / field-walk path
// and crash the game.
bool ProbeKlassValid(MonoClass* klass);

// Guarded accessors for a class of any origin. The caller holds a
// ThreadAttachGuard. "" / false / nullptr when the export is missing or faults.
std::string ClassLeafName(MonoClass* klass);
std::string ClassNamespace(MonoClass* klass);
bool        ClassIsValueType(MonoClass* klass);

// Whether `klass` is, or derives from, the class `ns`.`name`. Attaches the thread.
bool ClassDerivesFrom(MonoClass* klass, const std::string& ns, const std::string& name);

// Whether an object of exactly the class `klass` starts at `address`. Only reads
// memory, so any address may be asked about.
bool IsObjectOfClass(std::uintptr_t address, MonoClass* klass);

// mono_class_vtable in the root domain. Creates the vtable when the class has
// none yet, which must not be done for thousands of classes in a row (see
// ReadClassInfo). A fault latches RuntimeHealth. nullptr for a class with an open
// type parameter, which has none; `error` says which it was.
MonoVTable* ClassVTable(MonoClass* klass, std::string* error = nullptr);

// --- runtime ops -----------------------------------------------------------

struct StaticFieldAddress {
    bool          ok      = false;
    void*         address = nullptr;   // base + field offset, ready to dereference
    std::int32_t  offset  = -1;        // normalized offset (-1 for thread-static / unresolved)
    std::string   typeName;
    std::uint32_t flags   = 0;
    std::string   reason;              // populated when !ok ("not_static" / "literal" / "thread_static" / ...)
};

// Resolves the in-process address of a static field. Returns ok=false if the
// field is not declared on `klass` or it is not actually static.
StaticFieldAddress ResolveStaticFieldAddress(MonoClass* klass, const std::string& fieldName);

// A class's static storage base: `mono_class_vtable(domain, klass)` +
// `mono_vtable_get_static_data(vt)` exactly ONCE per class. Per-static-field
// addresses are `base + f.offset`, using offsets already in hand from
// `ReadClassInfo`. A snapshot over every class must not go through
// `ResolveStaticFieldAddress(k, name)` instead: that is one mono_class_vtable
// call per static field, and the BDWGC pressure can freeze the game. Returns
// nullptr when the class has no static storage or vtable resolution fails.
void* ResolveStaticBaseAddress(MonoClass* klass);

struct CompiledMethodAddress {
    bool          ok         = false;
    bool          ambiguous  = false;  // true when >1 overload shares `methodName`
    std::size_t   matchCount = 0;
    void*         address    = nullptr;   // native code pointer after JIT
    std::string   reason;                 // why there is no address; empty when no method has the name
    std::string   name;
    std::uint32_t token      = 0;
};

// JIT-compiles the uniquely-named method and returns its native entry-point.
// Overload ambiguity is checked before anything is compiled. Failure logs and
// returns ok=false; see MonoMethodCompiler.h for what is refused.
CompiledMethodAddress CompileMethodByName(MonoClass* klass, const std::string& methodName);

// --- enum decode ------------------------------------------------------------

struct LiteralFieldEntry {
    std::string name;
    std::string typeName;        // e.g. "System.Int32"
    const void* data = nullptr;  // mono_field_get_data result; nullptr on failure
};

// Iterate every LITERAL (`const`) field on `klass`, returning each one's
// name, declared type, and the raw constant blob pointer (per ECMA-335:
// raw little-endian bytes of the appropriate width — no type prefix, no
// length prefix for non-string defaults). Empty vector if the runtime is
// unavailable, the class is null, or `mono_field_get_data` is unbound.
std::vector<LiteralFieldEntry> EnumerateLiteralFields(MonoClass* klass);

}  // namespace Discrete::Mono
