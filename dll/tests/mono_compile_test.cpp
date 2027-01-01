// mono_compile_test.cpp — MonoMethodCompiler, MonoGenericGuard, type names and the element layout of arrays against a
// stand-in runtime that binds what an old mono.dll exports: no *_method_is_generic, and a compile that must
// not be reached with a method the runtime raises on.

#include "mono_compile_test.h"

#include "CallReturnValue.h"
#include "ExportHelpers.h"
#include "ManagedLayout.h"
#include "MonoAddressFinder.h"
#include "MonoClassWalker.h"
#include "MonoExceptionText.h"
#include "MonoFieldXref.h"
#include "MonoMethodCompiler.h"
#include "MonoMethodInvoker.h"
#include "MonoResolver.h"
#include "MonoTypeParser.h"
#include "RuntimeHealth.h"

#include <windows.h>

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <limits>
#include <string>
#include <utility>
#include <vector>

namespace Discrete::Mono {

struct MonoImage { int id; };
struct MonoType { const char* name; MonoClass* klass; int element = 0x12; };
struct MonoClass {
    const char* ns; const char* name; MonoClass* parent; MonoClassField* fields; std::size_t fieldCount;
    int valueSize = 0;            // of a value type
    MonoClass* element = nullptr; // of an array
    bool isEnum = false;
};
struct MonoClassField { const char* name; int offset; MonoType* type = nullptr; std::uint32_t flags = 0; };
struct MonoMethod { std::uint32_t token; std::uint32_t flags; void* code; MonoObject* raises; bool faults; };
struct MonoObject { MonoClass* klass; void* sync; void* data[6]; };

}  // namespace Discrete::Mono

namespace {

using namespace Discrete::Mono;

int g_checks = 0;
int g_failures = 0;

#define CHECK(cond)                                                                \
    do {                                                                           \
        ++g_checks;                                                                \
        if (!(cond)) {                                                             \
            ++g_failures;                                                          \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);   \
        }                                                                          \
    } while (0)

constexpr std::uint32_t kStatic   = 0x0010u;
constexpr std::uint32_t kAbstract = 0x0400u;

MonoImage g_corlib{1};
MonoImage g_game{2};
MonoClass g_handleClass{"System", "RuntimeMethodHandle", nullptr, nullptr, 0};
MonoClass g_plainClass{"Game", "Player", nullptr, nullptr, 0};
MonoClass g_genericClass{"Game", "Pool`1", nullptr, nullptr, 0};
MonoMethod g_getFunctionPointer{0x06000001u, kStatic, nullptr, nullptr, false};

int g_directCompiles = 0;
int g_managedCompiles = 0;

// Rows of the stand-in MethodDef table, each the blob index of its signature.
const std::uint32_t kSignatureRows[] = {0, 3, 7, 14};
const std::uint8_t kBlobs[] = {
    0x02, 0x00, 0x01,                          // 0: static void ()
    0x03, 0x20, 0x00, 0x01,                    // 3: instance void ()
    0x06, 0x10, 0x01, 0x00, 0x1D, 0x1E, 0x00,  // 7: static T[] Empty<T>()
    0x03, 0x30, 0x01, 0x00, 0x01,              // 14: instance void Do<T>()
};

const MonoTableInfo* ImageTable(MonoImage*, int table) {
    return table == MonoTableMethod ? reinterpret_cast<const MonoTableInfo*>(kSignatureRows) : nullptr;
}
int TableRows(const MonoTableInfo*) { return static_cast<int>(std::size(kSignatureRows)); }
std::uint32_t RowCol(const MonoTableInfo*, int row, std::uint32_t col) {
    // The real decoder ends the process on a row the table does not have.
    CHECK(row >= 0 && row < TableRows(nullptr) && col == 4u);
    return kSignatureRows[row];
}
const char* BlobHeap(MonoImage*, std::uint32_t index) { return reinterpret_cast<const char*>(kBlobs + index); }

void* CompileDirect(MonoMethod* m) {
    ++g_directCompiles;
    CHECK(m->raises == nullptr);  // an old mono.dll ends the process here
    if (m->faults) *static_cast<volatile int*>(nullptr) = 1;
    return m->code;
}

MonoObject* Invoke(MonoMethod* m, void* self, void** params, MonoObject** exc) {
    ++g_managedCompiles;
    CHECK(m == &g_getFunctionPointer && self == nullptr);
    auto* target = *static_cast<MonoMethod**>(params[0]);
    if (target->faults) *static_cast<volatile int*>(nullptr) = 1;
    if (target->raises != nullptr) {
        *exc = target->raises;
        return nullptr;
    }
    static MonoObject boxed{};
    boxed.data[0] = target->code;
    return &boxed;
}

Resolver OldMono() {
    Resolver r;
    r.resolved = true;
    r.compile_method = CompileDirect;
    r.method_get_flags = [](MonoMethod* m, std::uint32_t*) { return m->flags; };
    r.method_get_token = [](MonoMethod* m) { return m->token; };
    r.class_get_name = [](MonoClass* k) { return k->name; };
    r.class_get_namespace = [](MonoClass* k) { return k->ns; };
    r.class_get_parent = [](MonoClass* k) { return k->parent; };
    r.class_get_image = [](MonoClass*) { return &g_game; };
    r.class_get_fields = [](MonoClass* k, void** iter) -> MonoClassField* {
        const auto i = reinterpret_cast<std::size_t>(*iter);
        *iter = reinterpret_cast<void*>(i + 1);
        return i < k->fieldCount ? &k->fields[i] : nullptr;
    };
    r.field_get_name = [](MonoClassField* f) { return f->name; };
    r.field_get_offset = [](MonoClassField* f) { return f->offset; };
    r.object_get_class = [](MonoObject* o) { return o->klass; };
    r.object_unbox = [](MonoObject* o) -> void* { return o->data; };
    r.image_get_table_info = ImageTable;
    r.table_info_get_rows = TableRows;
    r.metadata_decode_row_col = RowCol;
    r.metadata_blob_heap = BlobHeap;
    return r;
}

void BindManagedCompiler(Resolver& r) {
    r.runtime_invoke = Invoke;
    r.get_corlib = [] { return &g_corlib; };
    r.class_from_name = [](MonoImage* img, const char* ns, const char* name) -> MonoClass* {
        return img == &g_corlib && std::strcmp(ns, "System") == 0 && std::strcmp(name, "RuntimeMethodHandle") == 0
            ? &g_handleClass : nullptr;
    };
    r.class_get_method_from_name = [](MonoClass* k, const char* name, int params) -> MonoMethod* {
        return k == &g_handleClass && std::strcmp(name, "GetFunctionPointer") == 0 && params == 1
            ? &g_getFunctionPointer : nullptr;
    };
}

struct PublishedResolver {
    explicit PublishedResolver(const Resolver& r) { SetResolverForTests(&r); }
    ~PublishedResolver() { SetResolverForTests(nullptr); }
};

struct FakeString {
    alignas(void*) std::uint8_t bytes[128] = {};
    explicit FakeString(const char* text) {
        const auto len = static_cast<std::int32_t>(std::strlen(text));
        std::memcpy(bytes + Discrete::ManagedLayout::kStringLengthOffset, &len, sizeof(len));
        for (std::int32_t i = 0; i < len; ++i) {
            bytes[Discrete::ManagedLayout::kStringCharsOffset + static_cast<std::size_t>(i) * 2] =
                static_cast<std::uint8_t>(text[i]);
        }
    }
};

void Test_RefusedWithoutAskingTheRuntime() {
    int code = 0;
    Resolver r = OldMono();
    const PublishedResolver published(r);
    Discrete::RuntimeHealth::ResetForTests();
    g_directCompiles = 0;

    MonoMethod abstractMethod{0x06000002u, kAbstract, &code, nullptr, false};
    CHECK(CompileMethod_Attached(&g_plainClass, &abstractMethod).reason.starts_with("abstract"));
    // Its type parameter is nested in the return type (row 3), or used nowhere (row 4).
    for (const std::uint32_t token : {0x06000003u, 0x06000004u}) {
        MonoMethod generic{token, kStatic, &code, nullptr, false};
        const CompileOutcome o = CompileMethod_Attached(&g_plainClass, &generic);
        CHECK(o.address == nullptr && o.reason.starts_with("open generic"));
    }
    MonoMethod ofGenericClass{0x06000002u, 0, &code, nullptr, false};
    CHECK(CompileMethod_Attached(&g_genericClass, &ofGenericClass).reason.starts_with("open generic"));
    CHECK(!CompileMethod_Attached(&g_plainClass, nullptr).reason.empty());
    CHECK(g_directCompiles == 0);

    // Plain methods still compile, with a MethodDef row and without one.
    for (const std::uint32_t token : {0x06000001u, 0x06000002u, 0x06000005u, 0x06000000u, 0u}) {
        MonoMethod plain{token, 0, &code, nullptr, false};
        const CompileOutcome o = CompileMethod_Attached(&g_plainClass, &plain);
        CHECK(o.address == &code && o.reason.empty() && o.exception.empty());
    }
    CHECK(g_directCompiles == 5);

    MonoMethod noCode{0x06000002u, 0, nullptr, nullptr, false};
    CHECK(!CompileMethod_Attached(&g_plainClass, &noCode).reason.empty());

    Discrete::RuntimeHealth::ResetForTests();
    g_directCompiles = 0;
    MonoMethod faulting{0x06000002u, 0, nullptr, nullptr, true};
    const CompileOutcome faulted = CompileMethod_Attached(&g_plainClass, &faulting);
    CHECK(faulted.address == nullptr && faulted.reason.find("SEH fault") != std::string::npos);
    CHECK(g_directCompiles == 1);
    CHECK(Discrete::RuntimeHealth::GetSnapshot().faulted);
    // The fault may have left a runtime lock held: nothing else is compiled.
    MonoMethod next{0x06000002u, 0, &code, nullptr, false};
    const CompileOutcome refused = CompileMethod_Attached(&g_plainClass, &next);
    CHECK(refused.address == nullptr && refused.reason == Discrete::RuntimeHealth::FormatReason());
    CHECK(g_directCompiles == 1);
    Discrete::RuntimeHealth::ResetForTests();
}

void Test_ManagedExceptionComesBack() {
    int code = 0;
    Resolver r = OldMono();
    BindManagedCompiler(r);
    const PublishedResolver published(r);
    g_directCompiles = g_managedCompiles = 0;

    // `message` is the third field here, away from where newer class libraries keep `_message`.
    MonoClassField fields[] = {{"inner_exception", static_cast<int>(offsetof(MonoObject, data[1]))},
                               {"message", static_cast<int>(offsetof(MonoObject, data[2]))}};
    MonoClass exceptionClass{"System", "Exception", nullptr, fields, 2};
    MonoClass initClass{"System", "TypeInitializationException", &exceptionClass, nullptr, 0};
    FakeString text("static constructor failed");
    FakeString other("wrong field");
    MonoObject raised{&initClass, nullptr, {nullptr, &other, &text}};

    MonoMethod failing{0x06000002u, 0, &code, &raised, false};
    const CompileOutcome o = CompileMethod_Attached(&g_plainClass, &failing);
    CHECK(o.address == nullptr);
    CHECK(o.exception == "System.TypeInitializationException: static constructor failed");
    CHECK(o.reason.find(o.exception) != std::string::npos);
    CHECK(!Discrete::RuntimeHealth::GetSnapshot().faulted);

    MonoMethod plain{0x06000002u, 0, &code, nullptr, false};
    CHECK(CompileMethod_Attached(&g_plainClass, &plain).address == &code);
    CHECK(g_managedCompiles == 2 && g_directCompiles == 0);

    // A runtime whose message field has the usual name and place, and one that names no fields.
    fields[0] = {"_className", static_cast<int>(offsetof(MonoObject, data[0]))};
    fields[1] = {"_message", static_cast<int>(offsetof(MonoObject, data[1]))};
    CHECK(FormatException(&raised) == "System.TypeInitializationException: wrong field");
    exceptionClass.fieldCount = 0;
    CHECK(FormatException(&raised) == "System.TypeInitializationException: wrong field");
    raised.data[1] = nullptr;
    CHECK(FormatException(&raised) == "System.TypeInitializationException");
}

void Test_FaultInManagedCompilerIsRecorded() {
    Resolver r = OldMono();
    BindManagedCompiler(r);
    const PublishedResolver published(r);
    Discrete::RuntimeHealth::ResetForTests();
    g_directCompiles = g_managedCompiles = 0;
    MonoMethod faulting{0x06000002u, 0, nullptr, nullptr, true};
    const CompileOutcome faulted = CompileMethod_Attached(&g_plainClass, &faulting);
    CHECK(faulted.address == nullptr && faulted.reason.find("SEH fault") != std::string::npos);
    CHECK(g_managedCompiles == 1 && g_directCompiles == 0);
    CHECK(Discrete::RuntimeHealth::GetSnapshot().faulted);
    Discrete::RuntimeHealth::ResetForTests();
}

int g_invokes = 0;
MonoMethod* g_onlyMethod = nullptr;

// A method whose compile faulted is not invoked; one that got no address is.
void Test_NothingIsInvokedAfterACompileFault() {
    int code = 0;
    Resolver r = OldMono();
    BindManagedCompiler(r);
    r.get_root_domain = [] { return reinterpret_cast<MonoDomain*>(&g_corlib); };
    r.thread_attach = [](MonoDomain*) { return reinterpret_cast<MonoThread*>(&g_game); };
    r.runtime_invoke = [](MonoMethod* m, void* self, void** params, MonoObject** exc) -> MonoObject* {
        if (m == &g_getFunctionPointer) return Invoke(m, self, params, exc);
        ++g_invokes;
        return nullptr;
    };
    r.class_get_methods = [](MonoClass*, void** iter) -> MonoMethod* {
        if (*iter != nullptr) return nullptr;
        *iter = g_onlyMethod;
        return g_onlyMethod;
    };
    r.method_get_name = [](MonoMethod*) -> const char* { return "Go"; };
    const PublishedResolver published(r);
    Discrete::RuntimeHealth::ResetForTests();
    g_invokes = 0;

    MonoMethod plain{0x06000002u, kStatic, &code, nullptr, false};
    MonoMethod noAddress{0x06000002u, kStatic, nullptr, nullptr, false};
    MonoMethod faulting{0x06000002u, kStatic, nullptr, nullptr, true};
    g_onlyMethod = &plain;
    CHECK(CallMethod(&g_plainClass, "Go", "", 0, {}).ok && g_invokes == 1);
    g_onlyMethod = &noAddress;
    CHECK(CallMethod(&g_plainClass, "Go", "", 0, {}).ok && g_invokes == 2);
    g_onlyMethod = &faulting;
    const CallMethodResult stopped = CallMethod(&g_plainClass, "Go", "", 0, {});
    CHECK(!stopped.ok && stopped.error.find("SEH fault") != std::string::npos);
    CHECK(g_invokes == 2);
    g_onlyMethod = nullptr;
    Discrete::RuntimeHealth::ResetForTests();
}

MonoType* g_returnType = nullptr;
MonoObject* g_returned = nullptr;

// The value a method returned, as the reply carries it.
void Test_ReturnedStringsAndFloats() {
    int code = 0;
    Resolver r = OldMono();
    BindManagedCompiler(r);
    r.get_root_domain = [] { return reinterpret_cast<MonoDomain*>(&g_corlib); };
    r.thread_attach = [](MonoDomain*) { return reinterpret_cast<MonoThread*>(&g_game); };
    r.runtime_invoke = [](MonoMethod* m, void* self, void** params, MonoObject** exc) -> MonoObject* {
        return m == &g_getFunctionPointer ? Invoke(m, self, params, exc) : g_returned;
    };
    r.class_get_methods = [](MonoClass*, void** iter) -> MonoMethod* {
        if (*iter != nullptr) return nullptr;
        *iter = g_onlyMethod;
        return g_onlyMethod;
    };
    r.method_get_name = [](MonoMethod*) -> const char* { return "Go"; };
    r.method_signature = [](MonoMethod*) { return reinterpret_cast<MonoMethodSignature*>(&g_game); };
    r.signature_get_return_type = [](MonoMethodSignature*) { return g_returnType; };
    r.type_get_name = [](MonoType* t) { return const_cast<char*>(t->name); };
    const PublishedResolver published(r);
    Discrete::RuntimeHealth::ResetForTests();
    MonoMethod method{0x06000002u, kStatic, &code, nullptr, false};
    g_onlyMethod = &method;

    MonoClass stringClass{"System", "String", nullptr, nullptr, 0}, singleClass{"System", "Single", nullptr, nullptr, 0};
    const auto returned = [](const char* type, void* object) {
        MonoType formal{type, nullptr};
        g_returnType = &formal;
        g_returned = static_cast<MonoObject*>(object);
        const CallMethodResult called = CallMethod(&g_plainClass, "Go", "", 0, {});
        CHECK(called.ok && called.ret.typeName == type);
        g_returnType = nullptr;
        return std::pair{Discrete::Shared::CallReturnValueJson(called.ret).dump(), called.ret.note};
    };
    CHECK(returned("System.String", nullptr).first == "null");
    CHECK(returned("Game.Player", nullptr).first == "\"0x0000000000000000\"");

    FakeString text("hero");
    *reinterpret_cast<MonoClass**>(text.bytes) = &stringClass;
    CHECK(returned("System.String", &text) == std::pair(std::string("\"hero\""), std::string()));
    const std::int32_t tooLong = 70000;
    std::memcpy(text.bytes + Discrete::ManagedLayout::kStringLengthOffset, &tooLong, sizeof(tooLong));
    const auto refused = returned("System.String", &text);
    CHECK(refused.first == "null" && refused.second.find("70000") != std::string::npos);

    for (const auto& [value, sent] : {std::pair{1.5f, "1.5"}, {std::numeric_limits<float>::infinity(), "\"Infinity\""},
                                      {-std::numeric_limits<float>::infinity(), "\"-Infinity\""},
                                      {std::numeric_limits<float>::quiet_NaN(), "\"NaN\""}}) {
        MonoObject boxed{&singleClass, nullptr, {}};
        std::memcpy(boxed.data, &value, sizeof(value));
        CHECK(returned("System.Single", &boxed).first == sent);
    }
    g_onlyMethod = nullptr;
    g_returned = nullptr;
}

// The assemblies of the stand-in domain, and the two classes of each.
std::vector<MonoImage*> g_loadedImages;
alignas(16) MonoClass g_imageClasses[3][2];
int g_classGets = 0;

// An object whose assembly loaded after the class set was built is recognised, and the
// images known before are not walked again for it.
void Test_ClassesOfALateAssembly() {
    static MonoImage images[3] = {{0}, {1}, {2}};
    for (auto& image : g_imageClasses) {
        image[0] = {"Game", "First", nullptr, nullptr, 0};
        image[1] = {"Game", "Second", nullptr, nullptr, 0};
    }
    Resolver r = OldMono();
    r.get_root_domain = [] { return reinterpret_cast<MonoDomain*>(&g_corlib); };
    r.thread_attach = [](MonoDomain*) { return reinterpret_cast<MonoThread*>(&g_game); };
    r.assembly_foreach = [](GFunc each, void* user) {
        for (MonoImage* image : g_loadedImages) each(image, user);
    };
    r.assembly_get_image = [](MonoAssembly* a) { return reinterpret_cast<MonoImage*>(a); };
    r.image_get_table_info = [](MonoImage*, int) { return reinterpret_cast<const MonoTableInfo*>(kSignatureRows); };
    r.table_info_get_rows = [](const MonoTableInfo*) { return 3; };   // <Module> and two classes
    r.class_get = [](MonoImage* image, std::uint32_t token) -> MonoClass* {
        ++g_classGets;
        return &g_imageClasses[image->id][(token & 0x00FFFFFFu) - 2u];
    };
    const PublishedResolver published(r);
    Discrete::RuntimeHealth::ResetForTests();
    InvalidateClassRangeCache();
    ExpireImageRecheckForTests();
    g_classGets = 0;

    // The word behind the class is where a vtable keeps its domain.
    const auto domain = reinterpret_cast<std::uintptr_t>(&g_corlib);
    MonoClass& late = g_imageClasses[2][0];
    alignas(16) std::uintptr_t vtable[4] = {reinterpret_cast<std::uintptr_t>(&late), 0, domain, 0};
    alignas(16) std::uintptr_t object[4] = {reinterpret_cast<std::uintptr_t>(vtable), 0, 0, 0};
    const auto at = reinterpret_cast<std::uintptr_t>(object);

    g_loadedImages = {&images[0], &images[1]};
    CHECK(BuildClassRangeCache());
    CHECK(GetClassRangeStats().classCount == 4u && g_classGets == 4);
    CHECK(WhatIsAt(at, 8).klassPtr != reinterpret_cast<std::uintptr_t>(&late));

    ExpireImageRecheckForTests();
    CHECK(BuildClassRangeCache());                    // nothing new: nothing is walked
    CHECK(GetClassRangeStats().classCount == 4u && g_classGets == 4);

    g_loadedImages.push_back(&images[2]);
    ExpireImageRecheckForTests();
    CHECK(BuildClassRangeCache());
    CHECK(GetClassRangeStats().classCount == 6u && g_classGets == 6);
    const AddressLookup hit = WhatIsAt(at, 8);
    CHECK(hit.found && hit.instance == at && hit.klassPtr == reinterpret_cast<std::uintptr_t>(&late));

    // The same word in a list of vtables is no object, for a lookup and a scan alike.
    const auto rejects = RuntimeTableFilter(&late);
    CHECK(static_cast<bool>(rejects) && !rejects(at));
    object[1] = object[0];
    CHECK(rejects(at));
    CHECK(WhatIsAt(at, 8).instance != at);
    const auto listed = [&](const std::uintptr_t* slot) {
        const auto all = FindAllInstances(8192);
        const auto it = all.byClass.find(&late);
        return it != all.byClass.end() &&
               std::count(it->second.begin(), it->second.end(), reinterpret_cast<std::uintptr_t>(slot)) != 0;
    };
    // Off the stack, which no walk looks at.
    auto* heap = static_cast<std::uintptr_t*>(::VirtualAlloc(nullptr, 4096, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    CHECK(heap != nullptr);
    if (heap != nullptr) {
        heap[0] = heap[8] = heap[9] = object[0];
        CHECK(listed(heap));
        CHECK(!listed(heap + 8));
        ::VirtualFree(heap, 0, MEM_RELEASE);
    }

    // A list that cannot be read keeps the classes there are.
    g_loadedImages.clear();
    ExpireImageRecheckForTests();
    CHECK(BuildClassRangeCache());
    CHECK(GetClassRangeStats().classCount == 6u);
    InvalidateClassRangeCache();
}

// The class an array holds, its size and the primitive at an address inside, from the class alone.
void Test_ArrayElementLayout() {
    using Discrete::ManagedLayout::kArrayDataOffset;
    constexpr int kHeader = static_cast<int>(Discrete::ManagedLayout::kObjectHeader);
    Resolver r = OldMono();
    r.get_root_domain = [] { return reinterpret_cast<MonoDomain*>(&g_corlib); };
    r.thread_attach = [](MonoDomain*) { return reinterpret_cast<MonoThread*>(&g_game); };
    r.class_is_valuetype = [](MonoClass* k) { return k->valueSize > 0 ? 1 : 0; };
    r.class_value_size = [](MonoClass* k, std::uint32_t*) { return k->valueSize; };
    r.class_is_enum = [](MonoClass* k) { return k->isEnum ? 1 : 0; };
    r.class_enum_basetype = [](MonoClass* k) { return k->fields[0].type; };
    r.class_get_element_class = [](MonoClass* k) { return k->element != nullptr ? k->element : k; };
    r.class_get_rank = [](MonoClass* k) { return k->element != nullptr ? 1 : 0; };
    r.field_get_type = [](MonoClassField* f) { return f->type; };
    r.class_from_mono_type = [](MonoType* t) { return t->klass; };
    r.type_get_name = [](MonoType* t) { return const_cast<char*>(t->name); };
    const PublishedResolver published(r);

    MonoClass int32{"System", "Int32", nullptr, nullptr, 0, 4};
    MonoClass single{"System", "Single", nullptr, nullptr, 0, 4};
    MonoClass byte{"System", "Byte", nullptr, nullptr, 0, 1};
    MonoClass text{"System", "String", nullptr, nullptr, 0};
    MonoType int32Type{"System.Int32", &int32}, singleType{"System.Single", &single}, byteType{"System.Byte", &byte};
    MonoClassField int32Value{"m_value", kHeader, &int32Type}, byteValue{"m_value", kHeader, &byteType};
    int32.fields = &int32Value; int32.fieldCount = 1;
    byte.fields = &byteValue; byte.fieldCount = 1;
    MonoClassField rarityValue{"value__", kHeader, &byteType};
    MonoClass rarity{"Game", "Rarity", nullptr, &rarityValue, 1, 1, nullptr, true};
    MonoType rarityType{"Game.Rarity", &rarity};
    // An int over a float and two bytes, as `Color32` and hand-made unions are laid out.
    MonoClassField mixFields[] = {{"all", kHeader, &int32Type}, {"f", kHeader, &singleType},
                                  {"r", kHeader, &byteType}, {"g", kHeader + 1, &byteType}};
    MonoClass mix{"Game", "Mix", nullptr, mixFields, 4, 4};
    MonoClassField itemFields[] = {{"id", kHeader, &int32Type}, {"weight", kHeader + 4, &singleType},
                                   {"rarity", kHeader + 8, &rarityType}};
    MonoClass item{"Game", "Item", nullptr, itemFields, 3, 12};

    struct Row { MonoClass* element; bool valueType; std::size_t size; const char* underlying; };
    for (const Row& row : {Row{&int32, true, 4, ""}, Row{&rarity, true, 1, "System.Byte"},
                           Row{&item, true, 12, ""}, Row{&text, false, 0, ""}}) {
        MonoClass arrayClass{row.element->ns, "Any[]", nullptr, nullptr, 0, 0, row.element};
        MonoObject arr{&arrayClass, nullptr, {}};
        Discrete::ExportHelpers::ArrayElementClass elem;
        CHECK(DescribeArrayElement(reinterpret_cast<std::uintptr_t>(&arr), elem));
        CHECK(elem.ns == row.element->ns && elem.name == row.element->name);
        CHECK(elem.isValueType == row.valueType && elem.valueSize == row.size);
        CHECK(elem.isEnum == (*row.underlying != '\0') && elem.underlyingTypeName == row.underlying);
    }
    Discrete::ExportHelpers::ArrayElementClass none;
    MonoObject plain{&g_plainClass, nullptr, {}};
    CHECK(!DescribeArrayElement(reinterpret_cast<std::uintptr_t>(&plain), none));
    CHECK(!DescribeArrayElement(0, none));

    MonoClass items{"Game", "Item[]", nullptr, nullptr, 0, 0, &item};
    MonoObject arr{&items, nullptr, {}};
    const auto at = reinterpret_cast<std::uintptr_t>(&arr);
    using Names = std::vector<std::string>;
    const auto startAt = [&](MonoClass& klass, std::size_t offset) {
        AddressLookup hit;
        ResolveInstanceLookup(at + offset, at, 0, reinterpret_cast<std::uintptr_t>(&klass), hit);
        CHECK(hit.field.present);
        return hit.field.scalarTypes;
    };
    CHECK(startAt(items, kArrayDataOffset) == Names{"System.Int32"});
    CHECK(startAt(items, kArrayDataOffset + 12 + 4) == Names{"System.Single"});
    CHECK(startAt(items, kArrayDataOffset + 12 + 8) == Names{"System.Byte"});
    CHECK(startAt(items, kArrayDataOffset + 2).empty() && startAt(items, kArrayDataOffset + 12 + 10).empty());

    // A hit past the first member of a struct element names the member; the element keeps its own
    // name at its start, and so does a primitive or an enum anywhere inside.
    MonoClassField kindValue{"value__", kHeader, &int32Type};
    MonoClass kind{"Game", "Kind", nullptr, &kindValue, 1, 4, nullptr, true};
    MonoClass ints{"System", "Int32[]", nullptr, nullptr, 0, 0, &int32};
    MonoClass kinds{"Game", "Kind[]", nullptr, nullptr, 0, 0, &kind};
    struct Named { MonoClass* klass; std::size_t offset; const char* name; const char* kind; };
    for (const Named& n : {Named{&items, 12, "[1]", "array-element"}, Named{&items, 16, "[1].weight", "leaf"},
                           Named{&items, 18, "[1].weight", "interior"}, Named{&items, 20, "[1].rarity", "leaf"},
                           Named{&ints, 4, "[1]", "array-element"}, Named{&ints, 6, "[1]", "array-interior"},
                           Named{&kinds, 6, "[1]", "array-interior"}}) {
        AddressLookup hit;
        ResolveInstanceLookup(at + kArrayDataOffset + n.offset, at, 0,
                              reinterpret_cast<std::uintptr_t>(n.klass), hit);
        CHECK(hit.field.name == n.name && hit.field.kind == n.kind);
        CHECK(hit.field.declaredIn.rfind("len=", 0) == 0);
        CHECK(static_cast<std::ptrdiff_t>(hit.field.offset) + hit.field.interiorOffset == hit.fieldOffset);
    }

    // The same members in an array, in a struct field, and laid over each other in a class.
    const Names atFirst{"System.Int32", "System.Single", "System.Byte"}, atSecond{"System.Byte"};
    MonoClass mixes{"Game", "Mix[]", nullptr, nullptr, 0, 0, &mix};
    MonoType mixType{"Game.Mix", &mix};
    MonoClassField tint{"tint", kHeader + 8, &mixType};
    MonoClass actor{"Game", "Actor", nullptr, &tint, 1};
    MonoClass overlaid{"Game", "Overlaid", nullptr, mixFields, 4};
    for (const auto& [klass, base] : {std::pair<MonoClass*, std::size_t>{&mixes, kArrayDataOffset + 4},
                                      {&actor, kHeader + 8}, {&overlaid, kHeader}}) {
        Names first = startAt(*klass, base);
        std::sort(first.begin(), first.end());
        Names expected = atFirst;
        std::sort(expected.begin(), expected.end());
        CHECK(first == expected);
        CHECK(startAt(*klass, base + 1) == atSecond);
        CHECK(startAt(*klass, base + 2).empty());
    }
}

// The runtime allocates a type name for the caller: it is copied, then given back once.
char g_typeName[] = "Game.Player";
int g_namesFreed = 0;
void* g_lastFreed = nullptr;

void Test_TypeNameIsGivenBack() {
    MonoType type{"", &g_plainClass};
    g_namesFreed = 0;
    g_lastFreed = nullptr;
    Resolver r = OldMono();
    r.type_get_name = [](MonoType*) -> char* { return g_typeName; };
    r.free = [](void* p) { ++g_namesFreed; g_lastFreed = p; };
    {
        const PublishedResolver published(r);
        CHECK(TypeName(&type) == "Game.Player");
        CHECK(g_namesFreed == 1 && g_lastFreed == g_typeName);
    }
    r.type_get_name = [](MonoType*) -> char* { return nullptr; };
    {
        const PublishedResolver published(r);
        CHECK(TypeName(&type).empty() && g_namesFreed == 1);
    }
    // A runtime that exports no way to give it back.
    r.type_get_name = [](MonoType*) -> char* { return g_typeName; };
    r.free = nullptr;
    const PublishedResolver published(r);
    CHECK(TypeName(&type) == "Game.Player" && g_namesFreed == 1);
}

// Whether the offsets of a generic definition are those of its objects.
void Test_OpenLayout() {
    constexpr int kHeader = static_cast<int>(Discrete::ManagedLayout::kObjectHeader);
    Resolver r = OldMono();
    r.get_root_domain = [] { return reinterpret_cast<MonoDomain*>(&g_corlib); };
    r.thread_attach = [](MonoDomain*) { return reinterpret_cast<MonoThread*>(&g_game); };
    r.class_is_valuetype = [](MonoClass* k) { return k->valueSize > 0 ? 1 : 0; };
    r.field_get_type = [](MonoClassField* f) { return f->type; };
    r.field_get_flags = [](MonoClassField* f) { return f->flags; };
    r.class_from_mono_type = [](MonoType* t) { return t->klass; };
    r.type_get_name = [](MonoType* t) { return const_cast<char*>(t->name); };
    r.type_get_type = [](MonoType* t) { return t->element; };
    const PublishedResolver published(r);

    MonoClass single{"System", "Single", nullptr, nullptr, 0, 4};
    MonoClass parameter{"", "T", nullptr, nullptr, 0};
    MonoType singleType{"System.Single", &single, 0x0C}, parameterType{"T", &parameter, 0x13};
    MonoClassField held{"held", kHeader, &parameterType};
    MonoClass pair{"Game", "Pair`1", nullptr, &held, 1, 8};       // a struct over T
    MonoClass box{"Game", "Box`1", nullptr, &held, 1};            // a class over T
    MonoType pairType{"Game.Pair<T>", &pair, 0x15}, boxType{"Game.Box<T>", &box, 0x15};

    MonoClassField singleton[] = {{"_instance", 0, &parameterType, kStatic}, {"delay", kHeader, &singleType},
                                  {"box", kHeader + 8, &boxType}};
    MonoClassField pooled[] = {{"delay", kHeader, &singleType}, {"pair", kHeader + 8, &pairType}};
    MonoClass kept{"Game", "Singleton`1", nullptr, singleton, 3};
    MonoClass direct{"Game", "Slot`1", nullptr, &held, 1};
    MonoClass nested{"Game", "Pooled`1", nullptr, pooled, 2};
    MonoClass inherited{"Game", "Derived`1", &direct, &singleton[1], 1};
    MonoClass plain{"Game", "Boss", &direct, &singleton[1], 1};   // its base is closed by its own declaration
    struct Row { MonoClass* klass; bool open; };
    for (const Row& row : {Row{&kept, false}, Row{&direct, true}, Row{&nested, true}, Row{&inherited, true},
                           Row{&plain, false}}) {
        const ClassInfoResult info = ReadClassInfo(row.klass, /*forceSetup=*/false);
        CHECK(info.ok && info.info.layoutOpen == row.open);
    }
}

// A boxed struct is walked as the object it is, a struct inside something else from its first byte.
void Test_BoxedStruct() {
    Resolver r = OldMono();
    r.get_root_domain = [] { return reinterpret_cast<MonoDomain*>(&g_corlib); };
    r.thread_attach = [](MonoDomain*) { return reinterpret_cast<MonoThread*>(&g_game); };
    r.class_is_valuetype = [](MonoClass* k) { return k->valueSize > 0 ? 1 : 0; };
    const PublishedResolver published(r);

    alignas(8) MonoClass object{"System", "Object", nullptr, nullptr, 0};
    alignas(8) MonoClass valueType{"System", "ValueType", &object, nullptr, 0};
    alignas(8) MonoClass slot{"", "Slot", &valueType, nullptr, 0, 12};
    alignas(8) MonoClass other{"", "Other", &valueType, nullptr, 0, 12};
    alignas(8) MonoClass engineObject{"UnityEngine", "Object", &object, nullptr, 0};
    alignas(8) MonoClass player{"", "Player", &engineObject, nullptr, 0};
    alignas(8) const std::uintptr_t vtable[3] = {reinterpret_cast<std::uintptr_t>(&slot)};
    constexpr std::size_t kHeaderWords = Discrete::ManagedLayout::kObjectHeader / sizeof(std::uintptr_t);
    alignas(16) std::uintptr_t boxed[kHeaderWords + 2] = {reinterpret_cast<std::uintptr_t>(vtable)};
    boxed[kHeaderWords] = 7;
    const auto at = reinterpret_cast<std::uintptr_t>(boxed);
    const std::uintptr_t data = at + Discrete::ManagedLayout::kObjectHeader;

    CHECK(IsObjectOfClass(at, &slot) && !IsObjectOfClass(at, &other) && !IsObjectOfClass(at, nullptr));
    CHECK(!IsObjectOfClass(data, &slot) && !IsObjectOfClass(16, &slot) && !IsObjectOfClass(0, &slot));
    for (const std::uintptr_t from : {at, data}) {
        const long first = static_cast<long>(Discrete::ManagedLayout::kObjectHeader)   // as the runtime counts it
            - Discrete::ExportHelpers::WalkOffsetAdjust(ClassIsValueType(&slot), IsObjectOfClass(from, &slot));
        CHECK(from + static_cast<std::uintptr_t>(first) == data);
    }
    CHECK(Discrete::ExportHelpers::WalkOffsetAdjust(ClassIsValueType(&player), false) == 0);

    CHECK(ClassDerivesFrom(&player, "UnityEngine", "Object") && ClassDerivesFrom(&engineObject, "UnityEngine", "Object"));
    CHECK(!ClassDerivesFrom(&slot, "UnityEngine", "Object") && !ClassDerivesFrom(&object, "UnityEngine", "Object"));
    CHECK(!ClassDerivesFrom(nullptr, "UnityEngine", "Object"));
}

// A reader that goes through many classes may not give one of them a vtable.
void Test_BulkReadMakesNoVtable() {
    static int vtables = 0;
    vtables = 0;
    Resolver r = OldMono();
    r.get_root_domain = [] { return reinterpret_cast<MonoDomain*>(&g_corlib); };
    r.thread_attach = [](MonoDomain*) { return reinterpret_cast<MonoThread*>(&g_game); };
    r.class_vtable = [](MonoDomain*, MonoClass*) { ++vtables; return reinterpret_cast<MonoVTable*>(&g_game); };
    const PublishedResolver published(r);
    CHECK(ReadClassInfo(&g_plainClass, /*forceSetup=*/false).ok && vtables == 0);
    CHECK(ReadClassInfo(&g_plainClass).ok && vtables == 1);
}

// A class found through an assembly that only forwards it is used by the methods of the one that declares it.
void Test_FieldUsesOfAForwardedClass() {
    static MonoImage facade{3}, module{4};
    static MonoClassField y{"y", 0x14};
    static MonoClass vector{"UnityEngine", "Vector3", nullptr, &y, 1};
    static MonoMethod getLength{0x06000001u, 0, nullptr, nullptr, false};
    static const std::uint8_t il[] = {0x02, 0x7B, 0x07, 0x00, 0x00, 0x04, 0x2A};   // ldarg.0, ldfld 0x04000007, ret
    Resolver r = OldMono();
    r.get_root_domain = [] { return reinterpret_cast<MonoDomain*>(&g_corlib); };
    r.thread_attach = [](MonoDomain*) { return reinterpret_cast<MonoThread*>(&g_game); };
    r.class_from_name = [](MonoImage* img, const char*, const char* name) -> MonoClass* {
        return (img == &facade || img == &module) && std::strcmp(name, "Vector3") == 0 ? &vector : nullptr;
    };
    r.class_get_image = [](MonoClass*) { return &module; };
    r.image_get_table_info = [](MonoImage* img, int) -> const MonoTableInfo* {
        return img == &module ? reinterpret_cast<const MonoTableInfo*>(kSignatureRows) : nullptr;
    };
    r.table_info_get_rows = [](const MonoTableInfo* t) { return t != nullptr ? 2 : 0; };   // <Module> and the class
    r.class_get = [](MonoImage*, std::uint32_t) -> MonoClass* { return &vector; };
    r.class_get_field_token = [](MonoClassField*) -> std::uint32_t { return 0x04000007u; };
    r.class_get_methods = [](MonoClass*, void** iter) -> MonoMethod* {
        if (*iter != nullptr) return nullptr;
        *iter = &getLength;
        return &getLength;
    };
    r.method_get_header = [](MonoMethod* m) { return reinterpret_cast<MonoMethodHeader*>(m); };
    r.method_header_get_code = [](MonoMethodHeader*, std::uint32_t* size, std::uint32_t*) {
        *size = sizeof(il);
        return static_cast<const unsigned char*>(il);
    };
    r.method_get_name = [](MonoMethod*) { return "get_length"; };
    const PublishedResolver published(r);
    Discrete::RuntimeHealth::ResetForTests();
    for (MonoImage* asked : {&module, &facade}) {
        const auto found = FindFieldReferences(asked, "UnityEngine", "Vector3", "y", FieldRefKind::Any, 10);
        CHECK(found.ok && found.matches.size() == 1u);
        CHECK(!found.matches.empty() && found.matches.front().methodName == "get_length");
    }
}

}  // namespace

void RunMonoCompileTests(std::atomic<int>& checks, std::atomic<int>& failures) {
    // First: it needs the direct compile, and CompileMethod_Attached keeps the managed
    // compiler once it has found one.
    Test_RefusedWithoutAskingTheRuntime();
    Test_ManagedExceptionComesBack();
    Test_FaultInManagedCompilerIsRecorded();
    Test_NothingIsInvokedAfterACompileFault();
    Test_ReturnedStringsAndFloats();
    Test_ClassesOfALateAssembly();
    Test_ArrayElementLayout();
    Test_TypeNameIsGivenBack();
    Test_OpenLayout();
    Test_BoxedStruct();
    Test_BulkReadMakesNoVtable();
    Test_FieldUsesOfAForwardedClass();
    checks += g_checks;
    failures += g_failures;
}
