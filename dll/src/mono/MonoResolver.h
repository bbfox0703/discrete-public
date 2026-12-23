// MonoResolver.h — resolves Mono runtime exports from mono-2.0-bdwgc.dll
// (or legacy mono.dll). Lazy bind: missing exports are logged but do not crash.
#pragma once

#include "MonoTypes.h"

#include <string>

namespace Discrete::Mono {

// Standard glib-style iterator callback used by Mono's *_foreach exports.
using GFunc = void (*)(void* item, void* user_data);

// Function pointer typedefs for every export we need.
// Add new ones at the bottom and bump RequiredCount() / Resolve() accordingly.
using fn_get_root_domain        = MonoDomain*    (*)();
using fn_domain_get             = MonoDomain*    (*)();
using fn_thread_attach          = MonoThread*    (*)(MonoDomain*);
using fn_thread_detach          = void           (*)(MonoThread*);
using fn_assembly_foreach       = void           (*)(GFunc, void*);
using fn_assembly_get_image     = MonoImage*     (*)(MonoAssembly*);
using fn_assembly_get_name      = MonoAssemblyName* (*)(MonoAssembly*);
using fn_assembly_name_get_name = const char*    (*)(MonoAssemblyName*);
using fn_image_get_name         = const char*    (*)(MonoImage*);
using fn_image_get_filename     = const char*    (*)(MonoImage*);

// --- class / field / method walking -----------------------------------------
struct MonoTableInfo;
using fn_image_get_table_info   = const MonoTableInfo* (*)(MonoImage*, int);
using fn_table_info_get_rows    = int            (*)(const MonoTableInfo*);
using fn_class_get              = MonoClass*     (*)(MonoImage*, std::uint32_t /*token*/);
using fn_class_from_name        = MonoClass*     (*)(MonoImage*, const char* /*ns*/, const char* /*name*/);
using fn_class_get_name         = const char*    (*)(MonoClass*);
using fn_class_get_namespace    = const char*    (*)(MonoClass*);
using fn_class_get_parent       = MonoClass*     (*)(MonoClass*);
using fn_class_get_image        = MonoImage*     (*)(MonoClass*);
using fn_class_get_nesting_type = MonoClass*     (*)(MonoClass*);
using fn_class_get_nested_types = MonoClass*     (*)(MonoClass*, void** /*iter*/);
using fn_class_get_fields       = MonoClassField*(*)(MonoClass*, void** /*iter*/);
using fn_class_get_methods      = MonoMethod*    (*)(MonoClass*, void** /*iter*/);
using fn_field_get_name         = const char*    (*)(MonoClassField*);
using fn_field_get_type         = MonoType*      (*)(MonoClassField*);
using fn_field_get_offset       = int            (*)(MonoClassField*);
using fn_field_get_flags        = std::uint32_t  (*)(MonoClassField*);
using fn_method_get_name        = const char*    (*)(MonoMethod*);
using fn_method_get_token       = std::uint32_t  (*)(MonoMethod*);
using fn_method_get_flags       = std::uint32_t  (*)(MonoMethod*, std::uint32_t* /*iflags*/);
// Method signature decoding. mono_method_signature returns the per-method
// signature handle; the *_signature_get_* family iterates params and returns the
// return type. mono_method_get_param_names is optional and fills a
// caller-supplied array of `const char*` (one slot per declared parameter) —
// older Mono builds may not export it.
using fn_method_signature       = MonoMethodSignature* (*)(MonoMethod*);
using fn_signature_get_param_count = std::uint32_t (*)(MonoMethodSignature*);
using fn_signature_get_params   = MonoType*      (*)(MonoMethodSignature*, void** /*iter*/);
using fn_signature_get_return_type = MonoType*   (*)(MonoMethodSignature*);
using fn_method_get_param_names = void           (*)(MonoMethod*, const char** /*names*/);
using fn_type_get_name          = char*          (*)(MonoType*);
using fn_free                   = void           (*)(void*);

// --- runtime ops ------------------------------------------------------------
using fn_class_vtable           = MonoVTable*    (*)(MonoDomain*, MonoClass*);
using fn_vtable_get_static_data = void*          (*)(MonoVTable*);
using fn_compile_method         = void*          (*)(MonoMethod*);
using fn_get_corlib             = MonoImage*     (*)();
using fn_class_get_method_from_name = MonoMethod* (*)(MonoClass*, const char* /*name*/, int /*param_count*/);
// Open-generic guards, see MonoGenericGuard.h. There `class_is_inflated` and
// `class_get_type` / `type_get_type` are the fallback for runtimes that lack the
// direct export.
using fn_class_is_generic       = int            (*)(MonoClass*);
using fn_class_is_inflated      = int            (*)(MonoClass*);
using fn_class_is_open_constructed = int         (*)(MonoClass*);
using fn_method_is_generic      = int            (*)(MonoMethod*);
using fn_class_get_type         = MonoType*      (*)(MonoClass*);
using fn_type_get_type          = int            (*)(MonoType*);

// --- Mono enum decode -------------------------------------------------------
using fn_field_get_data         = const char*    (*)(MonoClassField*);
using fn_class_is_enum          = int            (*)(MonoClass*);
using fn_class_enum_basetype    = MonoType*      (*)(MonoClass*);
// MonoType -> MonoClass bridge. Lets the field walker detect enum / value-type
// on a field's declared type without re-parsing the type name. Optional: when
// unbound, walkInstance falls back to its existing catch-all decode.
using fn_class_from_mono_type   = MonoClass*     (*)(MonoType*);

// --- Mono array element metadata --------------------------------------------
using fn_class_get_element_class = MonoClass*    (*)(MonoClass*);
using fn_class_get_rank         = int            (*)(MonoClass*);
using fn_class_value_size       = int            (*)(MonoClass*, std::uint32_t* /*align*/);
using fn_class_instance_size    = std::int32_t   (*)(MonoClass*);
using fn_class_is_valuetype     = int            (*)(MonoClass*);

// --- managed-method invocation ----------------------------------------------
// `mono_runtime_invoke` boxes the return value (or returns NULL for void) and
// captures any managed exception in `*exc`. `mono_object_unbox` returns a
// pointer to the unboxed bytes for value-type returns. `mono_object_get_class`
// bridges a boxed object to its class, which names the exception's type.
using fn_runtime_invoke         = MonoObject*    (*)(MonoMethod*, void* /*obj*/, void** /*params*/, MonoObject** /*exc*/);
using fn_object_unbox           = void*          (*)(MonoObject*);
using fn_object_get_class       = MonoClass*     (*)(MonoObject*);
using fn_string_new             = MonoString*    (*)(MonoDomain*, const char* /*utf8*/);
// GC handle pinning for managed objects allocated during callMethod argument
// marshaling (e.g. mono_string_new). Optional: falls back to stack rooting when
// unbound.
using fn_gchandle_new           = std::uint32_t  (*)(MonoObject*, int /*pinned*/);
using fn_gchandle_free          = void           (*)(std::uint32_t /*gchandle*/);
// Pointer-sized handles. Preferred whenever both are exported: PickMonoGcHandleApi.
using fn_gchandle_new_v2        = void*          (*)(MonoObject*, int /*pinned*/);
using fn_gchandle_free_v2       = void           (*)(void* /*gchandle*/);

// --- IL body access for findFieldReferences ----------------------------------
// `mono_method_get_header` returns the per-method IL header (callable on
// methods with a managed body — abstract / pinvoke / icall methods return
// null). `mono_method_header_get_code` extracts the IL byte pointer plus
// the bytecode length via the out-param. `mono_metadata_free_mh` releases
// headers created from inflated/instantiated methods — optional, the
// per-method leak is small. `mono_class_get_field_token` returns the
// metadata token (0x04xxxxxx) of a MonoClassField, which is what IL operand
// immediates name.
using fn_method_get_header      = MonoMethodHeader* (*)(MonoMethod*);
using fn_method_header_get_code = const unsigned char* (*)(MonoMethodHeader*, std::uint32_t* /*code_size*/, std::uint32_t* /*max_stack*/);
using fn_metadata_free_mh       = void           (*)(MonoMethodHeader*);
using fn_class_get_field_token  = std::uint32_t  (*)(MonoClassField*);
// Raw metadata rows: they decide MemberRef (0x0Axxxxxx) operands without
// loading the referenced type. `row` is 0-based. `metadata_heap` is the shape of
// both the string-heap and the blob-heap accessor.
using fn_metadata_decode_row_col = std::uint32_t (*)(const MonoTableInfo*, int /*row*/, std::uint32_t /*col*/);
using fn_metadata_heap          = const char*    (*)(MonoImage*, std::uint32_t /*index*/);
using fn_class_get_type_token   = std::uint32_t  (*)(MonoClass*);

// --- Disconnect-time GC drain -------------------------------------------------
// `mono_gc_collect(int generation)` triggers a Mono / BDWGC collection
// cycle. Generation -1 means "full collection (max generation)". Collecting
// after a heavy batch RPC runs the finalizers it queued early, instead of
// all-at-once at game shutdown. Optional binding — older Mono builds may not
// export it; the disconnect hook is then a no-op.
using fn_gc_collect             = void           (*)(int /*generation, -1 = full*/);

// --- Live-object enumeration (Unity Mono / bdwgc) -----------------------------
// `mono_gc_walk_heap(flags, callback, data)` is a public MONO_API profiler
// entry: it stops the world, walks every LIVE managed object, and invokes the
// callback once per object with the object pointer + its MonoClass*. It backs
// findInstances' opt-in `liveOnly` mode — it returns ONLY live objects, so
// it skips the dead/uncollected shells and runtime-bookkeeping false positives
// that the raw pointer scan picks up. Optional binding: non-Unity / older Mono
// builds may not export it, in which case liveOnly silently falls back to the
// raw scan. `mono_object_get_size` returns an object's allocated size.
using fn_gc_references_cb       = int            (*)(MonoObject* /*obj*/, MonoClass* /*klass*/,
                                                     std::uintptr_t /*size*/, std::uintptr_t /*num*/,
                                                     MonoObject** /*refs*/, std::uintptr_t* /*offsets*/,
                                                     void* /*data*/);
using fn_gc_walk_heap           = void           (*)(int /*flags*/, fn_gc_references_cb /*cb*/, void* /*data*/);
using fn_object_get_size        = std::uint32_t  (*)(MonoObject*);

// Metadata table numbers; pass to image_get_table_info.
inline constexpr int          MonoTableTypedef = 2;
inline constexpr int          MonoTableMethod  = 6;
// CLI metadata token bases of their rows.
inline constexpr std::uint32_t MonoTokenTypeDef   = 0x02000000;
inline constexpr std::uint32_t MonoTokenMethodDef = 0x06000000;

struct Resolver {
    bool         resolved = false;
    std::wstring moduleName;        // L"mono-2.0-bdwgc.dll" or L"mono.dll"

    fn_get_root_domain        get_root_domain        = nullptr;
    fn_domain_get             domain_get             = nullptr;
    fn_thread_attach          thread_attach          = nullptr;
    fn_thread_detach          thread_detach          = nullptr;
    fn_assembly_foreach       assembly_foreach       = nullptr;
    fn_assembly_get_image     assembly_get_image     = nullptr;
    fn_assembly_get_name      assembly_get_name      = nullptr;
    fn_assembly_name_get_name assembly_name_get_name = nullptr;
    fn_image_get_name         image_get_name         = nullptr;
    fn_image_get_filename     image_get_filename     = nullptr;

    // Class / field / method walking.
    fn_image_get_table_info   image_get_table_info   = nullptr;
    fn_table_info_get_rows    table_info_get_rows    = nullptr;
    fn_class_get              class_get              = nullptr;
    fn_class_from_name        class_from_name        = nullptr;
    fn_class_get_name         class_get_name         = nullptr;
    fn_class_get_namespace    class_get_namespace    = nullptr;
    fn_class_get_parent       class_get_parent       = nullptr;
    fn_class_get_image        class_get_image        = nullptr;
    fn_class_get_nesting_type class_get_nesting_type = nullptr;
    fn_class_get_nested_types class_get_nested_types = nullptr;
    fn_class_get_fields       class_get_fields       = nullptr;
    fn_class_get_methods      class_get_methods      = nullptr;
    fn_field_get_name         field_get_name         = nullptr;
    fn_field_get_type         field_get_type         = nullptr;
    fn_field_get_offset       field_get_offset       = nullptr;
    fn_field_get_flags        field_get_flags        = nullptr;
    fn_method_get_name        method_get_name        = nullptr;
    fn_method_get_token       method_get_token       = nullptr;
    fn_method_get_flags       method_get_flags       = nullptr;
    // Method signature decoding (param types + return type).
    fn_method_signature           method_signature           = nullptr;
    fn_signature_get_param_count  signature_get_param_count  = nullptr;
    fn_signature_get_params       signature_get_params       = nullptr;
    fn_signature_get_return_type  signature_get_return_type  = nullptr;
    fn_method_get_param_names     method_get_param_names     = nullptr;
    fn_type_get_name          type_get_name          = nullptr;
    fn_free                   free                   = nullptr;

    // Runtime ops.
    fn_class_vtable           class_vtable           = nullptr;
    fn_vtable_get_static_data vtable_get_static_data = nullptr;
    fn_compile_method         compile_method         = nullptr;
    fn_get_corlib             get_corlib             = nullptr;
    fn_class_get_method_from_name class_get_method_from_name = nullptr;
    fn_class_is_generic       class_is_generic       = nullptr;
    fn_class_is_inflated      class_is_inflated      = nullptr;
    fn_class_is_open_constructed class_is_open_constructed = nullptr;
    fn_method_is_generic      method_is_generic      = nullptr;
    fn_class_get_type         class_get_type         = nullptr;
    fn_type_get_type          type_get_type          = nullptr;

    // Enum decode.
    fn_field_get_data         field_get_data         = nullptr;
    fn_class_is_enum          class_is_enum          = nullptr;
    fn_class_enum_basetype    class_enum_basetype    = nullptr;
    fn_class_from_mono_type   class_from_mono_type   = nullptr;
    fn_class_get_element_class class_get_element_class = nullptr;
    fn_class_get_rank         class_get_rank         = nullptr;
    fn_class_value_size       class_value_size       = nullptr;
    fn_class_instance_size    class_instance_size    = nullptr;
    fn_class_is_valuetype     class_is_valuetype     = nullptr;

    // Managed-method invocation.
    fn_runtime_invoke         runtime_invoke         = nullptr;
    fn_object_unbox           object_unbox           = nullptr;
    fn_object_get_class       object_get_class       = nullptr;
    fn_string_new             string_new             = nullptr;
    fn_gchandle_new           gchandle_new           = nullptr;
    fn_gchandle_free          gchandle_free          = nullptr;
    fn_gchandle_new_v2        gchandle_new_v2        = nullptr;
    fn_gchandle_free_v2       gchandle_free_v2       = nullptr;

    // IL body access for findFieldReferences.
    fn_method_get_header      method_get_header      = nullptr;
    fn_method_header_get_code method_header_get_code = nullptr;
    fn_metadata_free_mh       metadata_free_mh       = nullptr;
    fn_class_get_field_token  class_get_field_token  = nullptr;
    fn_metadata_decode_row_col metadata_decode_row_col = nullptr;
    fn_metadata_heap          metadata_string_heap   = nullptr;
    fn_metadata_heap          metadata_blob_heap     = nullptr;
    fn_class_get_type_token   class_get_type_token   = nullptr;

    // Disconnect-time GC drain — see header comment on fn_gc_collect.
    fn_gc_collect             gc_collect             = nullptr;

    // Live-object enumeration (findInstances liveOnly mode).
    fn_gc_walk_heap           gc_walk_heap           = nullptr;
    fn_object_get_size        object_get_size        = nullptr;
};

// Singleton accessor. First call probes the loaded mono module and binds every
// export. Subsequent calls return the cached resolver. Always non-null.
const Resolver& GetResolver();

#if defined(DISCRETE_MONO_RESOLVER_TESTING)
// Makes GetResolver return `r`; null goes back to probing. `r` outlives its use.
void SetResolverForTests(const Resolver* r);
#endif

// Binds every export against the mono module loaded now and publishes nothing. GetResolver keeps its
// first success for the life of the process; a test that binds against several runtimes cannot use it.
Resolver ResolveNow();

// Returns true if every "must-have" export was bound. Currently all exports
// listed above are mandatory for assembly enumeration.
bool IsResolved();

}  // namespace Discrete::Mono
