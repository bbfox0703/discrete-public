// il2cpp_runtime_test.cpp — the IL2CPP backend against games' own runtimes, started outside the game.
//
// A GameAssembly.dll runs its runtime without Unity once il2cpp_set_data_dir names the folder holding its
// metadata and il2cpp_init starts it. tools/verify/il2cpp_runtime_samples.py unpacks such a folder per game under
// out/il2cpp-runtime-samples/, with a sample.json of what the runtime reported when the sample was recorded. A
// runtime cannot be stopped and another started in its place, so each sample runs in a child process of this
// test executable.

#include "il2cpp_runtime_test.h"

#include "CallReturnValue.h"
#include "IL2CPPAddressFinder.h"
#include "IL2CPPClassPointerScanner.h"
#include "IL2CPPClassReferenceDiagnostic.h"
#include "IL2CPPClassWalker.h"
#include "IL2CPPDomain.h"
#include "IL2CPPFieldXref.h"
#include "IL2CPPMetadataRegistration.h"
#include "IL2CPPMethodInvoker.h"
#include "IL2CPPResolver.h"
#include "IL2CPPStaticFieldsOffset.h"
#include "IL2CPPThreadAttach.h"
#include "DictionaryWalk.h"
#include "ManagedLayout.h"
#include "ManagedString.h"
#include "Memory.h"
#include "MetadataUsageToken.h"
#include "RuntimeHealth.h"

#include <nlohmann/json.hpp>
#include <windows.h>

#include <algorithm>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <string>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace {

namespace IL2CPP = Discrete::IL2CPP;

constexpr int kChildOtherArchitecture = 3;
constexpr DWORD kChildTimeoutMs = 180000;

int g_childChecks = 0;
int g_childFailures = 0;

#define CHILD_CHECK(cond)                                                                     \
    do {                                                                                      \
        ++g_childChecks;                                                                      \
        if (!(cond)) {                                                                        \
            ++g_childFailures;                                                                \
            std::fprintf(stderr, "  FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);            \
        }                                                                                     \
    } while (0)

using StartFn = int (*)(const char*);
using DataDirFn = void (*)(const char*);
using ObjectNewFn = IL2CPP::Il2CppObject* (*)(IL2CPP::Il2CppClass*);
using ArrayNewFn  = IL2CPP::Il2CppObject* (*)(IL2CPP::Il2CppClass*, std::uintptr_t);

bool EndsWithDll(const std::string& s) {
    return s.size() >= 4 && s.compare(s.size() - 4, 4, ".dll") == 0;
}

void CheckImageLookups(const std::vector<std::string>& required, std::size_t expectedAssemblies) {
    CHILD_CHECK(IL2CPP::IsResolved());

    const auto all = IL2CPP::EnumerateAssemblies();
    CHILD_CHECK(all.size() == expectedAssemblies);
    std::unordered_map<std::string, const IL2CPP::Il2CppImage*> first;
    for (const auto& a : all) {
        CHILD_CHECK(!a.name.empty());
        CHILD_CHECK(!EndsWithDll(a.name));
        CHILD_CHECK(a.image != nullptr);
        first.emplace(a.name, a.image);
    }
    for (const auto& name : required) CHILD_CHECK(first.count(name) == 1);
    if (first.count(required.front()) == 0) return;

    // Every name the domain reports finds the image the domain reports for it.
    int wrong = 0;
    for (const auto& [name, image] : first) {
        if (IL2CPP::FindImageByName(name) != image) ++wrong;
    }
    CHILD_CHECK(wrong == 0);

    const auto map = IL2CPP::BuildImageMap();
    CHILD_CHECK(map == first);

    CHILD_CHECK(IL2CPP::FindImageByName("Discrete.NoSuchAssembly") == nullptr);
    CHILD_CHECK(IL2CPP::FindImageByName("") == nullptr);
    // A name with the ".dll" the runtime reports is not a short name.
    CHILD_CHECK(IL2CPP::FindImageByName(required.front() + ".dll") == nullptr);

    // Lookups from several threads at once agree with the domain.
    std::atomic<int> threadWrong{0};
    std::vector<std::thread> threads;
    for (int t = 0; t < 4; ++t) {
        threads.emplace_back([&] {
            for (const auto& [name, image] : first) {
                if (IL2CPP::FindImageByName(name) != image) threadWrong.fetch_add(1);
            }
        });
    }
    for (auto& t : threads) t.join();
    CHILD_CHECK(threadWrong.load() == 0);

    // A faulted runtime answers nothing, from the map or the domain; the map comes back once it is healthy.
    const auto* known = first.at(required.front());
    Discrete::RuntimeHealth::MarkRuntimeFault("il2cpp_runtime_test", EXCEPTION_ACCESS_VIOLATION);
    CHILD_CHECK(IL2CPP::FindImageByName(required.front()) == nullptr);
    CHILD_CHECK(IL2CPP::BuildImageMap().empty());
    CHILD_CHECK(IL2CPP::EnumerateAssemblies().empty());
    Discrete::RuntimeHealth::ResetForTests();
    CHILD_CHECK(IL2CPP::FindImageByName(required.front()) == known);
}

// An instance method runs only on an object of its own class: a String is refused as `this`
// for a StringBuilder method, a pointer with no class is refused for any, and neither call
// reaches the runtime, which stays healthy.
void CheckCallMethodThis() {
    const auto& r = IL2CPP::GetResolver();
    const IL2CPP::Il2CppImage* corlib = IL2CPP::FindImageByName("mscorlib");
    CHILD_CHECK(corlib != nullptr && r.class_from_name != nullptr && r.string_new != nullptr);
    if (corlib == nullptr || r.class_from_name == nullptr || r.string_new == nullptr) return;
    IL2CPP::Il2CppClass* stringClass  = r.class_from_name(corlib, "System", "String");
    IL2CPP::Il2CppClass* builderClass = r.class_from_name(corlib, "System.Text", "StringBuilder");
    IL2CPP::Il2CppClass* objectClass  = r.class_from_name(corlib, "System", "Object");
    CHILD_CHECK(stringClass != nullptr && builderClass != nullptr && objectClass != nullptr);
    if (stringClass == nullptr || builderClass == nullptr || objectClass == nullptr) return;

    std::uintptr_t text = 0;
    {
        const IL2CPP::ThreadAttachGuard guard(IL2CPP::GetDomain());
        IL2CPP::Il2CppString* made = r.string_new("hello");
        if (r.gchandle_new != nullptr) r.gchandle_new(reinterpret_cast<IL2CPP::Il2CppObject*>(made), true);
        text = reinterpret_cast<std::uintptr_t>(made);
    }
    CHILD_CHECK(text != 0);
    if (text == 0) return;

    const auto own = IL2CPP::CallMethod(stringClass, "get_Length", "()", text, {});
    CHILD_CHECK(own.ok);
    CHILD_CHECK(own.ret.i64 == 5);
    // A method of a base class takes a derived object.
    const auto inherited = IL2CPP::CallMethod(objectClass, "GetHashCode", "()", text, {});
    CHILD_CHECK(inherited.ok);

    const auto other = IL2CPP::CallMethod(builderClass, "get_Length", "()", text, {});
    CHILD_CHECK(!other.ok);
    CHILD_CHECK(other.error == "instance_class_mismatch");

    std::uint64_t noObject[8] = {};
    const auto none = IL2CPP::CallMethod(stringClass, "get_Length", "()",
                                         reinterpret_cast<std::uintptr_t>(noObject), {});
    CHILD_CHECK(!none.ok);
    CHILD_CHECK(none.error == "instance_not_an_object");

    // A returned string is its text, null, or a note that says why it is missing.
    IL2CPP::CallArg length;
    length.kind = IL2CPP::CallArgKind::Int32;
    const auto blank = [&](std::int64_t to) {
        length.i64 = to;
        auto made = IL2CPP::CallMethod(stringClass, "FastAllocateString", "(System.Int32)", 0, {length});
        // The name in the class library of the older runtimes.
        if (!made.ok) made = IL2CPP::CallMethod(stringClass, "InternalAllocateStr", "(System.Int32)", 0, {length});
        CHILD_CHECK(made.ok);
        return made.ret;
    };
    CHILD_CHECK(Discrete::Shared::CallReturnValueJson(blank(3)) == std::string(3, '\0'));
    CHILD_CHECK(Discrete::Shared::CallReturnValueJson(blank(70000)).is_null());
    CHILD_CHECK(blank(70000).note.find("70000") != std::string::npos);
    IL2CPP::CallArg name;
    name.kind = IL2CPP::CallArgKind::String;
    name.s = "DISCRETE_NO_SUCH_VARIABLE";
    IL2CPP::Il2CppClass* environment = r.class_from_name(corlib, "System", "Environment");
    const auto unset = IL2CPP::CallMethod(environment, "GetEnvironmentVariable", "(System.String)", 0, {name});
    CHILD_CHECK(unset.ok);
    CHILD_CHECK(Discrete::Shared::CallReturnValueJson(unset.ret).is_null() && unset.ret.note.empty());

    CHILD_CHECK(!Discrete::RuntimeHealth::HasFaulted());
}

// A string the runtime makes carries the class that is looked up for it, and a StringBuilder does not.
void CheckStringIdentity(HMODULE ga) {
    using namespace Discrete::ManagedString;
    const auto& r = IL2CPP::GetResolver();
    const auto objectNew = reinterpret_cast<ObjectNewFn>(::GetProcAddress(ga, "il2cpp_object_new"));
    const IL2CPP::Il2CppImage* corlib = IL2CPP::FindImageByName("mscorlib");
    CHILD_CHECK(corlib != nullptr && objectNew != nullptr && r.string_new != nullptr && r.gchandle_new != nullptr);
    if (corlib == nullptr || objectNew == nullptr || r.string_new == nullptr || r.gchandle_new == nullptr) return;
    IL2CPP::Il2CppClass* builderClass = r.class_from_name(corlib, "System.Text", "StringBuilder");
    CHILD_CHECK(builderClass != nullptr);
    if (builderClass == nullptr) return;

    std::uintptr_t text = 0, builder = 0;
    {
        const IL2CPP::ThreadAttachGuard guard(IL2CPP::GetDomain());
        auto* made = reinterpret_cast<IL2CPP::Il2CppObject*>(r.string_new("hello"));
        r.gchandle_new(made, true);
        text = reinterpret_cast<std::uintptr_t>(made);
        made = objectNew(builderClass);
        r.gchandle_new(made, true);
        builder = reinterpret_cast<std::uintptr_t>(made);
    }
    const auto rd = [](std::uintptr_t from, void* to, std::size_t n) {
        return Discrete::Memory::SafeReadBytes(reinterpret_cast<const void*>(from), to, n);
    };
    StringIdentity& id = IL2CPP::RuntimeString();
    CHILD_CHECK(id.Class() == reinterpret_cast<std::uintptr_t>(r.class_from_name(corlib, "System", "String")));
    CHILD_CHECK(id.Class() != 0);
    const StringRead s = ReadManagedString(text, id, rd);
    CHILD_CHECK(s.state == StringState::Text && s.text.utf8 == "hello");
    CHILD_CHECK(id.Confirmed());
    CHILD_CHECK(ReadManagedString(builder, id, rd).state == StringState::OtherClass);
    CHILD_CHECK(!Discrete::RuntimeHealth::HasFaulted());
}

// Every token computed for a class stands for that class and no other, as the runtime itself reads it,
// and code that has not run yet is found by it.
void CheckTypeInfoTokens(const std::string& assembly, std::int32_t metadataVersion) {
    const auto& r = IL2CPP::GetResolver();
    const auto types = IL2CPP::MetadataRegistration::TypesArray();
    CHILD_CHECK(types != nullptr);
    CHILD_CHECK(r.class_from_il2cpp_type != nullptr);
    if (types == nullptr || r.class_from_il2cpp_type == nullptr) return;
    // Unity 2018.1 exports no class list; the backend then reads one from global-metadata.dat.
    const bool listed = r.image_get_class_count != nullptr && r.image_get_class != nullptr;

    int asked = 0, without = 0, wrong = 0, waiting = 0;
    for (const auto& name : {std::string("mscorlib"), assembly}) {
        const IL2CPP::Il2CppImage* image = IL2CPP::FindImageByName(name);
        CHILD_CHECK(image != nullptr);
        if (image == nullptr) return;
        const auto walked = listed ? decltype(IL2CPP::EnumerateClasses(image)){} : IL2CPP::EnumerateClasses(image);
        const std::size_t count = listed ? r.image_get_class_count(image) : walked.size();
        for (std::size_t i = 1; i < count; i += count / 100 + 1) {
            auto* klass = const_cast<IL2CPP::Il2CppClass*>(listed ? r.image_get_class(image, i) : walked[i].klass);
            if (klass == nullptr) continue;
            ++asked;
            const auto tokens = IL2CPP::TypeInfoTokensOf(klass);
            if (tokens.empty()) ++without;
            if (IL2CPP::EnumerateClassPointerSlots(klass, tokens).size() >
                IL2CPP::EnumerateClassPointerSlots(klass, {}).size()) ++waiting;
            for (const std::uint64_t token : tokens) {
                const auto decoded = IL2CPP::DecodeUsageToken(token);
                const auto* type = static_cast<const IL2CPP::Il2CppType*>(types[decoded.index]);
                if (decoded.kind != IL2CPP::kUsageKindTypeInfo || r.class_from_il2cpp_type(type) != klass) ++wrong;
            }
        }
    }
    CHILD_CHECK(asked > 100);
    CHILD_CHECK(without == 0);
    CHILD_CHECK(wrong == 0);
    // Before v27 a slot is empty until its code runs, and no token stands in it.
    CHILD_CHECK((waiting > 0) == (metadataVersion >= 27));

    // Any class works as the source of the offset, and the walk needs none.
    const std::size_t sfo = IL2CPP::GetStaticFieldsOffsetInClass();
    // It is measured through this export, which Unity 2018.1 does not have.
    CHILD_CHECK((sfo != 0) == (r.class_get_static_data != nullptr));

    IL2CPP::Il2CppClass* stringClass = r.class_from_name(IL2CPP::FindImageByName("mscorlib"), "System", "String");
    CHILD_CHECK(stringClass != nullptr);
    if (stringClass == nullptr) return;
    // The runtime has set String up by now, so its slot holds the class itself.
    CHILD_CHECK(!IL2CPP::EnumerateClassPointerSlots(stringClass, {}).empty());
    std::printf("  type tokens (metadata v%d): %d classes, %d of them in a slot no code has filled in; "
                "static_fields at 0x%zX\n", metadataVersion, asked, waiting, sfo);
}

// The class list holds each class of an image once and every nested one, on a runtime without a
// class list of its own too: every image has a <Module>, and all of them are in the metadata's one
// table, where a nested class stands under a leaf name that others share.
void CheckClassList(const std::string& assembly) {
    const auto& r = IL2CPP::GetResolver();
    CHILD_CHECK(r.class_get_nested_types != nullptr);
    if (r.class_get_nested_types == nullptr) return;
    for (const auto& name : {std::string("mscorlib"), assembly}) {
        const auto classes = IL2CPP::EnumerateClasses(IL2CPP::FindImageByName(name));
        std::unordered_set<const IL2CPP::Il2CppClass*> distinct;
        for (const auto& c : classes) distinct.insert(c.klass);
        CHILD_CHECK(distinct.size() > 100);
        CHILD_CHECK(distinct.size() == classes.size());
        if (distinct.size() != classes.size()) {
            std::fprintf(stderr, "  %s: %zu rows for %zu classes\n", name.c_str(), classes.size(), distinct.size());
        }

        const IL2CPP::ThreadAttachGuard guard(IL2CPP::GetDomain());
        std::size_t nested = 0, missing = 0, unnamed = 0;
        for (const auto& c : classes) {
            if (c.name.find('/') != std::string::npos) ++nested;
            void* iter = nullptr;
            while (const IL2CPP::Il2CppClass* inner = r.class_get_nested_types(c.klass, &iter)) {
                if (distinct.count(inner) == 0) ++missing;
            }
        }
        // A nested class is found again by the name it is listed under.
        const auto* image = IL2CPP::FindImageByName(name);
        for (const auto& c : classes) {
            if (c.name.find('/') != std::string::npos && IL2CPP::FindClass(image, c.ns, c.name) == nullptr) ++unnamed;
        }
        CHILD_CHECK(nested > 10);
        CHILD_CHECK(missing == 0);
        CHILD_CHECK(unnamed == 0);
        std::printf("  class list of %s: %zu, %zu of them nested\n", name.c_str(), classes.size(), nested);
    }
}

// The list of an image holds the classes that image declares and no other, so a walk over all images
// meets each class once. UnityEngine.dll forwards the types of the UnityEngine modules: it still
// answers for them by name, with the class that stands in the list of its own image.
void CheckClassesOfEachImage() {
    const auto& r = IL2CPP::GetResolver();
    CHILD_CHECK(r.class_get_image != nullptr);
    if (r.class_get_image == nullptr) return;
    const IL2CPP::ThreadAttachGuard guard(IL2CPP::GetDomain());
    CHILD_CHECK(guard.Attached());

    std::unordered_map<const IL2CPP::Il2CppClass*, const IL2CPP::Il2CppImage*> listedIn;
    std::size_t rows = 0, foreign = 0;
    for (const auto& assembly : IL2CPP::EnumerateAssemblies()) {
        for (const auto& c : IL2CPP::EnumerateClasses(assembly.image)) {
            ++rows;
            if (r.class_get_image(c.klass) != assembly.image) ++foreign;
            listedIn.emplace(c.klass, assembly.image);
        }
    }
    CHILD_CHECK(foreign == 0);
    CHILD_CHECK(rows == listedIn.size());

    const IL2CPP::Il2CppImage* engine = IL2CPP::FindImageByName("UnityEngine");
    std::size_t byName = 0, forwarded = 0;
    for (const char* name : {"GameObject", "Transform", "Application", "Camera", "Object", "Vector3"}) {
        IL2CPP::Il2CppClass* k = IL2CPP::FindClass(engine, "UnityEngine", name);
        if (k == nullptr) continue;
        ++byName;
        const auto at = listedIn.find(k);
        CHILD_CHECK(at != listedIn.end() && at->second == IL2CPP::ClassImage(k));
        if (at == listedIn.end() || at->second == engine) continue;
        ++forwarded;
        CHILD_CHECK(IL2CPP::FindClass(at->second, "UnityEngine", name) == k);
    }
    // Where the runtime has no class list (Unity 2018.1), UnityEngine.dll forwards all of these.
    if (r.image_get_class == nullptr) CHILD_CHECK(byName == 6 && forwarded == 6);

    std::size_t uses = 0;
#if defined(_M_X64)
    // The methods that use a field are looked for where its class is, whichever image found it.
    IL2CPP::Il2CppClass* vector = IL2CPP::FindClass(engine, "UnityEngine", "Vector3");
    if (vector != nullptr) {
        const auto asked = IL2CPP::FindInstanceFieldReferences(engine, "UnityEngine", "Vector3", "y",
                                                               IL2CPP::FieldRefKind::Any, 200);
        const auto own = IL2CPP::FindInstanceFieldReferences(IL2CPP::ClassImage(vector), "UnityEngine", "Vector3", "y",
                                                             IL2CPP::FieldRefKind::Any, 200);
        uses = own.matches.size();
        CHILD_CHECK(own.ok && uses > 0);
        CHILD_CHECK(asked.ok && asked.matches.size() == uses && asked.scannedMethods == own.scannedMethods);
    }
#endif
    std::printf("  classes of all images: %zu, %zu of them in an image that does not declare them; UnityEngine.dll "
                "names %zu of 6, %zu forwarded; %zu uses of Vector3.y\n", rows, foreign, byName, forwarded, uses);
}

// A boxed struct is walked as the object it is, a struct inside something else from its first byte.
void CheckBoxedStruct(HMODULE ga) {
    const auto objectNew = reinterpret_cast<ObjectNewFn>(::GetProcAddress(ga, "il2cpp_object_new"));
    const auto& r = IL2CPP::GetResolver();
    const IL2CPP::Il2CppImage* corlib = IL2CPP::FindImageByName("mscorlib");
    IL2CPP::Il2CppClass* guid = IL2CPP::FindClass(corlib, "System", "Guid");
    IL2CPP::Il2CppClass* dateTime = IL2CPP::FindClass(corlib, "System", "DateTime");
    CHILD_CHECK(objectNew != nullptr && guid != nullptr && dateTime != nullptr);
    if (objectNew == nullptr || guid == nullptr || dateTime == nullptr) return;

    const IL2CPP::ThreadAttachGuard guard(IL2CPP::GetDomain());
    CHILD_CHECK(guard.Attached());
    IL2CPP::Il2CppObject* boxed = objectNew(guid);
    r.gchandle_new(boxed, true);
    const auto at = reinterpret_cast<std::uintptr_t>(boxed);
    const std::uintptr_t data = at + Discrete::ManagedLayout::kObjectHeader;
    CHILD_CHECK(IL2CPP::IsObjectOfClass(at, guid));
    CHILD_CHECK(!IL2CPP::IsObjectOfClass(data, guid) && !IL2CPP::IsObjectOfClass(at, dateTime));
    CHILD_CHECK(!IL2CPP::IsObjectOfClass(16, guid) && !IL2CPP::IsObjectOfClass(at, nullptr));

    // The first member is behind the header either way.
    const auto info = IL2CPP::ReadClassInfo(guid);
    std::uintptr_t lowest[2] = {UINTPTR_MAX, UINTPTR_MAX};
    for (const auto& f : info.info.fields) {
        if ((f.flags & 0x10u) != 0) continue;
        std::size_t i = 0;
        for (const std::uintptr_t from : {at, data}) {
            const long adjust = Discrete::ExportHelpers::WalkOffsetAdjust(IL2CPP::ClassIsValueType(guid),
                                                                          IL2CPP::IsObjectOfClass(from, guid));
            lowest[i] = std::min(lowest[i], from + static_cast<std::uintptr_t>(f.offset - adjust));
            ++i;
        }
    }
    CHILD_CHECK(lowest[0] == data && lowest[1] == data);

    CHILD_CHECK(IL2CPP::ClassDerivesFrom(guid, "System", "ValueType"));
    CHILD_CHECK(IL2CPP::ClassDerivesFrom(guid, "System", "Guid") && !IL2CPP::ClassDerivesFrom(guid, "UnityEngine", "Object"));
    const IL2CPP::Il2CppImage* core = IL2CPP::FindImageByName("UnityEngine.CoreModule");
    if (core == nullptr) core = IL2CPP::FindImageByName("UnityEngine");
    IL2CPP::Il2CppClass* behaviour = core != nullptr ? IL2CPP::FindClass(core, "UnityEngine", "MonoBehaviour") : nullptr;
    CHILD_CHECK(behaviour != nullptr && IL2CPP::ClassDerivesFrom(behaviour, "UnityEngine", "Object"));
    CHILD_CHECK(!Discrete::RuntimeHealth::HasFaulted());
}

// A scan for a class pointer keeps every object of the class and hardly anything else, and
// so do the sweep over all classes and the lookup of an address inside an object.
void CheckObjectHeaders(HMODULE ga) {
    const auto& r = IL2CPP::GetResolver();
    const auto objectNew = reinterpret_cast<ObjectNewFn>(::GetProcAddress(ga, "il2cpp_object_new"));
    const IL2CPP::Il2CppImage* corlib = IL2CPP::FindImageByName("mscorlib");
    CHILD_CHECK(corlib != nullptr && objectNew != nullptr && r.gchandle_new != nullptr);
    if (corlib == nullptr || objectNew == nullptr || r.gchandle_new == nullptr) return;
    IL2CPP::Il2CppClass* objectClass = r.class_from_name(corlib, "System", "Object");
    IL2CPP::Il2CppClass* stringClass = r.class_from_name(corlib, "System", "String");

    std::unordered_map<IL2CPP::Il2CppClass*, std::vector<std::uintptr_t>> made;
    {
        // A backend call detaches the thread when it returns, the one il2cpp_init attached
        // too, and the collector ends a process that allocates from a thread it does not know.
        const IL2CPP::ThreadAttachGuard guard(IL2CPP::GetDomain());
        CHILD_CHECK(guard.Attached());
        for (int i = 0; i < 20000; ++i) {
            for (IL2CPP::Il2CppObject* o : {objectNew(objectClass),
                     reinterpret_cast<IL2CPP::Il2CppObject*>(r.string_new(std::string(i % 97, 'x').c_str()))}) {
                r.gchandle_new(o, true);
                made[r.object_get_class(o)].push_back(reinterpret_cast<std::uintptr_t>(o));
            }
        }
    }
    CHILD_CHECK(made.size() == 2 && made[objectClass].size() == 20000 && made[stringClass].size() == 20000);

    auto scan = [](IL2CPP::Il2CppClass* k, bool filtered, Discrete::Memory::ScanStats& stats) {
        std::unordered_set<std::uintptr_t> found;
        for (const void* p : Discrete::Memory::ScanForPointer(
                 reinterpret_cast<std::uintptr_t>(k), 1u << 20, &stats,
                 filtered ? IL2CPP::MetadataHitFilter(k) : std::function<bool(std::uintptr_t)>{}, true)) {
            found.insert(reinterpret_cast<std::uintptr_t>(p));
        }
        return found;
    };
    auto missing = [](const std::vector<std::uintptr_t>& objects, const auto& found) {
        return std::count_if(objects.begin(), objects.end(), [&](std::uintptr_t o) { return found.count(o) == 0; });
    };
    CHILD_CHECK(static_cast<bool>(IL2CPP::MetadataHitFilter(objectClass)));
    for (const auto& [klass, objects] : made) {
        Discrete::Memory::ScanStats stats;
        CHILD_CHECK(missing(objects, scan(klass, true, stats)) == 0);
    }

    // Classes no one can make an object of: every hit is metadata, or a stray word of the process
    // heap. There are enough classes here that a stray word or two stay far below the limit.
    struct Static { const char* ns; const char* name; };
    const Static statics[] = {
        {"System", "Math"}, {"System", "Convert"}, {"System", "Environment"}, {"System", "BitConverter"},
        {"System", "GC"}, {"System", "Buffer"}, {"System", "Console"}, {"System", "Activator"},
        {"System", "Nullable"}, {"System.IO", "Path"}, {"System.IO", "File"}, {"System.IO", "Directory"},
        {"System.Threading", "Monitor"}, {"System.Threading", "Interlocked"}, {"System.Threading", "Volatile"},
        {"System.Threading", "ThreadPool"}, {"System.Threading", "Timeout"},
        {"System.Runtime.InteropServices", "Marshal"}, {"System.Runtime.CompilerServices", "RuntimeHelpers"},
        {"System.Diagnostics", "Debugger"},
    };
    std::size_t raw = 0, kept = 0, asked = 0;
    for (const Static& s : statics) {
        IL2CPP::Il2CppClass* k = r.class_from_name(corlib, s.ns, s.name);
        if (k == nullptr) continue;
        ++asked;
        Discrete::Memory::ScanStats stats;
        raw += scan(k, false, stats).size();
        kept += scan(k, true, stats).size();
        CHILD_CHECK(stats.excludedMatches > 0);
    }
    CHILD_CHECK(asked >= 12 && raw >= 60);
    // A runtime that says where its heap lies leaves none of them: metadata is outside it.
    const bool knowsHeap = r.gc_foreach_heap != nullptr && r.gc_get_used_size != nullptr;
    CHILD_CHECK(knowsHeap ? kept == 0 : kept * 20 <= raw);

    // Words outside the heap that pass for the header of an object in every other way.
    constexpr std::size_t kFakes = 64;
    auto* fake = static_cast<std::uintptr_t*>(::VirtualAlloc(nullptr, 4096, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    CHILD_CHECK(fake != nullptr);
    if (fake == nullptr) return;
    for (std::size_t i = 0; i < kFakes; ++i) fake[i * 4] = reinterpret_cast<std::uintptr_t>(objectClass);
    Discrete::Memory::ScanStats fakeStats;
    const auto withFakes = scan(objectClass, true, fakeStats);
    std::size_t fakesKept = 0;
    for (std::size_t i = 0; i < kFakes; ++i) fakesKept += withFakes.count(reinterpret_cast<std::uintptr_t>(fake + i * 4));
    CHILD_CHECK(fakesKept == (knowsHeap ? 0 : kFakes));

    // The sweep keeps the lowest addresses of a class up to its cap, and skips none of them.
    const auto all = IL2CPP::FindAllInstances(1u << 20);
    if (knowsHeap) {
        const auto it = all.byClass.find(objectClass);
        CHILD_CHECK(it != all.byClass.end() && std::none_of(it->second.begin(), it->second.end(), [&](std::uintptr_t o) {
            return o - reinterpret_cast<std::uintptr_t>(fake) < 4096u;
        }));
    }
    ::VirtualFree(fake, 0, MEM_RELEASE);
    for (const auto& [klass, objects] : made) {
        const auto it = all.byClass.find(klass);
        CHILD_CHECK(it != all.byClass.end());
        if (it == all.byClass.end()) continue;
        CHILD_CHECK(it->second.size() >= 1000);
        std::vector<std::uintptr_t> below = objects;
        std::erase_if(below, [&](std::uintptr_t o) { return o > it->second.back(); });
        CHILD_CHECK(below.size() >= 1000);
        CHILD_CHECK(missing(below, std::unordered_set<std::uintptr_t>(it->second.begin(), it->second.end())) == 0);
    }

    // The sweep and the lookup agree on what an object is. The process heap holds words that
    // pass for a header until the block they are in is used again, which can be between the
    // two; so a refusal counts when a new sweep still reports the address and a second lookup
    // still refuses it.
    using Found = std::pair<IL2CPP::Il2CppClass*, std::uintptr_t>;
    const auto refusedOf = [](const std::vector<Found>& asked) {
        std::vector<Found> refused;
        for (const Found& f : asked) {
            const auto at = IL2CPP::WhatIsAt(f.second, 8);
            if (!at.found || at.instance != f.second) refused.push_back(f);
        }
        return refused;
    };
    std::vector<Found> looked;
    for (const auto& [klass, found] : all.byClass) {
        for (std::size_t i = 0; i < found.size() && i < 4; ++i) looked.emplace_back(klass, found[i]);
    }
    CHILD_CHECK(looked.size() >= 8);   // four of each class made above
    std::vector<Found> refused = refusedOf(looked);
    // The objects made above are pinned: nothing about them changes.
    CHILD_CHECK(std::none_of(refused.begin(), refused.end(), [&](const Found& f) {
        const auto it = made.find(f.first);
        return it != made.end() && std::count(it->second.begin(), it->second.end(), f.second) != 0;
    }));
    if (!refused.empty()) {
        const std::size_t before = refused.size();
        const auto again = IL2CPP::FindAllInstances(1u << 20);
        std::erase_if(refused, [&](const Found& f) {
            const auto it = again.byClass.find(f.first);
            return it == again.byClass.end() ||
                   !std::binary_search(it->second.begin(), it->second.end(), f.second);
        });
        refused = refusedOf(refused);
        std::printf("  object headers: %zu of %zu addresses changed after the sweep\n",
                    before - refused.size(), looked.size());
    }
    for (const auto& [klass, at] : refused) {
        std::fprintf(stderr, "  %s at %p: the sweep reports it, the lookup says %s\n", r.class_get_name(klass),
                     reinterpret_cast<const void*>(at), IL2CPP::WhatIsAt(at, 8).reason.c_str());
    }
    CHILD_CHECK(refused.empty());

    const std::uintptr_t text = made[stringClass][90];
    const auto hit = IL2CPP::WhatIsAt(text + Discrete::ManagedLayout::kStringLengthOffset, 4096);
    CHILD_CHECK(hit.found && hit.instance == text && hit.field.scalarTypes == std::vector<std::string>{"System.Int32"});
    std::printf("  object headers: %zu objects made, %zu of %zu metadata hits left%s\n",
                made[objectClass].size() + made[stringClass].size(), kept, raw,
                knowsHeap ? "" : ", the runtime does not list its heap");
}

// An array says what it holds, and an address in it says which primitive starts there.
void CheckArrayElements(HMODULE ga) {
    const auto& r = IL2CPP::GetResolver();
    const auto arrayNew = reinterpret_cast<ArrayNewFn>(::GetProcAddress(ga, "il2cpp_array_new"));
    const IL2CPP::Il2CppImage* corlib = IL2CPP::FindImageByName("mscorlib");
    CHILD_CHECK(corlib != nullptr && arrayNew != nullptr);
    if (corlib == nullptr || arrayNew == nullptr) return;

    // One 64-bit word, or a TimeSpan and a DateTimeKind in the older class library.
    IL2CPP::Il2CppClass* dateTime = r.class_from_name(corlib, "System", "DateTime");
    const bool twoFieldDateTime = dateTime != nullptr && r.class_value_size != nullptr &&
                                  r.class_value_size(dateTime, nullptr) == 16;

    struct Row { const char* ns; const char* name; bool valueType; std::size_t size; const char* underlying; const char* scalar; };
    const Row rows[] = {
        {"System", "Int32", true, 4, "", "System.Int32"},
        {"System", "Byte", true, 1, "", "System.Byte"},
        {"System", "Double", true, 8, "", "System.Double"},
        {"System", "DayOfWeek", true, 4, "System.Int32", "System.Int32"},
        {"System", "DateTime", true, twoFieldDateTime ? 16u : 8u, "",
         twoFieldDateTime ? "System.Int64" : "System.UInt64"},
        {"System", "IntPtr", true, 8, "", ""},
        {"System", "String", false, 0, "", ""},
        {"System", "Object", false, 0, "", ""},
    };
    IL2CPP::ThreadAttachGuard guard(IL2CPP::GetDomain());
    int seen = 0;
    for (const Row& row : rows) {
        IL2CPP::Il2CppClass* k = r.class_from_name(corlib, row.ns, row.name);
        if (k == nullptr) continue;   // stripped from this game
        ++seen;
        IL2CPP::Il2CppObject* arr = arrayNew(k, 5);
        r.gchandle_new(arr, true);
        const auto at = reinterpret_cast<std::uintptr_t>(arr);
        Discrete::ExportHelpers::ArrayElementClass elem;
        CHILD_CHECK(IL2CPP::DescribeArrayElement(at, elem));
        CHILD_CHECK(elem.ns == row.ns && elem.name == row.name && elem.isValueType == row.valueType);
        CHILD_CHECK(elem.valueSize == row.size && elem.underlyingTypeName == row.underlying);
        CHILD_CHECK(elem.isEnum == (*row.underlying != '\0'));

        const std::size_t stride = row.valueType ? row.size : sizeof(void*);
        const std::uintptr_t second = at + Discrete::ManagedLayout::kArrayDataOffset + stride;
        IL2CPP::AddressLookup hit;
        IL2CPP::ResolveInstanceLookup(second, at, reinterpret_cast<std::uintptr_t>(r.object_get_class(arr)), hit);
        const auto& starts = hit.field.scalarTypes;
        const bool asExpected = *row.scalar == '\0' ? starts.empty() : starts.size() == 1 && starts[0] == row.scalar;
        CHILD_CHECK(hit.field.present && asExpected);
        if (!asExpected) std::fprintf(stderr, "  %s: %zu, first %s\n", row.name, starts.size(),
                                      starts.empty() ? "" : starts[0].c_str());
        if (stride > 1) {
            IL2CPP::AddressLookup inside;
            IL2CPP::ResolveInstanceLookup(second + 1, at,
                                          reinterpret_cast<std::uintptr_t>(r.object_get_class(arr)), inside);
            CHILD_CHECK(inside.field.present && inside.field.scalarTypes.empty());
            // A primitive or an enum has no member to name.
            const bool scalar = elem.isEnum || Discrete::ExportHelpers::IsBuiltinScalar(elem.FullName());
            if (scalar || !row.valueType) CHILD_CHECK(inside.field.name == "[1]" && inside.field.kind == "array-interior");
        }
    }
    CHILD_CHECK(seen >= 6);

    // A hit past the first member of a struct element names the member, by either way to the array.
    IL2CPP::Il2CppClass* guid = r.class_from_name(corlib, "System", "Guid");
    CHILD_CHECK(guid != nullptr);
    if (guid != nullptr) {
        IL2CPP::Il2CppObject* arr = arrayNew(guid, 3);
        r.gchandle_new(arr, true);
        const auto at = reinterpret_cast<std::uintptr_t>(arr);
        const std::uintptr_t second = at + Discrete::ManagedLayout::kArrayDataOffset + 16;
        for (const auto& [offset, name] : {std::pair<std::size_t, const char*>{0, "[1]"}, {4, "[1]._b"}, {6, "[1]._c"}}) {
            IL2CPP::AddressLookup hit;
            IL2CPP::ResolveInstanceLookup(second + offset, at, reinterpret_cast<std::uintptr_t>(r.object_get_class(arr)), hit);
            CHILD_CHECK(hit.field.name == name && hit.field.declaredIn == "len=3 idx=1");
            CHILD_CHECK(hit.field.offset == second + offset - at);
            CHILD_CHECK(IL2CPP::WhatIsAtAcceptingArrays(second + offset, 4096).field.name == name);
        }
    }

    Discrete::ExportHelpers::ArrayElementClass none;
    CHILD_CHECK(!IL2CPP::DescribeArrayElement(reinterpret_cast<std::uintptr_t>(r.string_new("no array")), none));
    std::uint64_t noObject[8] = {};
    CHILD_CHECK(!IL2CPP::DescribeArrayElement(reinterpret_cast<std::uintptr_t>(noObject), none));
    CHILD_CHECK(!IL2CPP::DescribeArrayElement(16, none));
    CHILD_CHECK(!Discrete::RuntimeHealth::HasFaulted());
}

// A class derived from Dictionary declares none of the fields the walk needs; its parent has them.
void CheckDerivedDictionaries() {
    namespace DW = Discrete::DictionaryWalk;
    const auto& r = IL2CPP::GetResolver();
    IL2CPP::ThreadAttachGuard guard(IL2CPP::GetDomain());
    const auto read = [](IL2CPP::Il2CppClass* c) { return IL2CPP::ReadClassInfo(c); };
    int derived = 0, found = 0;
    for (const auto& assembly : IL2CPP::EnumerateAssemblies()) {
        for (const auto& entry : IL2CPP::EnumerateClasses(assembly.image)) {
            // A definition over type parameters has no offsets.
            if (entry.klass == nullptr || entry.name.find('`') != std::string::npos) continue;
            IL2CPP::Il2CppClass* parent = r.class_get_parent(entry.klass);
            if (parent == nullptr || IL2CPP::ClassLeafName(parent) != "Dictionary`2") continue;
            ++derived;
            DW::FieldOffsets own, at;
            CHILD_CHECK(DW::FindFields(entry.klass, read,
                                       [](IL2CPP::Il2CppClass*) -> IL2CPP::Il2CppClass* { return nullptr; }, own));
            CHILD_CHECK(!own.Found());
            CHILD_CHECK(DW::FindFields(entry.klass, read,
                                       [&](IL2CPP::Il2CppClass* c) { return r.class_get_parent(c); }, at));
            if (at.Found() && at.entries >= static_cast<std::int32_t>(Discrete::ManagedLayout::kObjectHeader)) ++found;
        }
    }
    CHILD_CHECK(found == derived);
    std::printf("  derived dictionaries: %d, %d with entries and count\n", derived, found);
}

// The flag of a cut heap list: set whenever slots were left out, also when the list filled up with
// the last slot of a region.
void CheckHeapCapFlag() {
    const auto& r = IL2CPP::GetResolver();
    IL2CPP::ThreadAttachGuard guard(IL2CPP::GetDomain());
    IL2CPP::Il2CppClass* k = r.class_from_name(IL2CPP::FindImageByName("mscorlib"), "System", "Object");
    CHILD_CHECK(k != nullptr);
    if (k == nullptr) return;
    // One slot in a region of its own, so that the list can be full exactly at a region's end.
    std::uintptr_t* slots[2] = {};
    for (auto& slot : slots) {
        slot = static_cast<std::uintptr_t*>(::VirtualAlloc(nullptr, 4096, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
        CHILD_CHECK(slot != nullptr);
        if (slot == nullptr) return;
        *slot = reinterpret_cast<std::uintptr_t>(k);
    }
    const auto all = IL2CPP::DiagnoseClassReferences(k, "", true, 1u << 20);
    CHILD_CHECK(all.ok && !all.heapCapHit);
    const auto& found = all.heapClassPtrSlots;
    const auto first = std::find_if(found.begin(), found.end(), [&](const auto& s) {
        return s.address == reinterpret_cast<std::uintptr_t>((std::min)(slots[0], slots[1]));
    });
    CHILD_CHECK(first != found.end() && first + 1 != found.end());
    const auto upToFirst = static_cast<std::size_t>(first - found.begin()) + 1;
    const auto cut = IL2CPP::DiagnoseClassReferences(k, "", true, upToFirst);
    CHILD_CHECK(cut.heapClassPtrSlots.size() == upToFirst && cut.heapCapHit);
    for (auto* slot : slots) ::VirtualFree(slot, 0, MEM_RELEASE);
}

// The text of a dialog `pid` shows, empty when it shows none. The collector reports a fatal
// error in a message box, which would wait for a click nobody makes.
std::string DialogOf(DWORD pid) {
    struct Search { DWORD pid; HWND dialog; } search{pid, nullptr};
    ::EnumWindows([](HWND w, LPARAM p) -> BOOL {
        auto* s = reinterpret_cast<Search*>(p);
        DWORD owner = 0;
        ::GetWindowThreadProcessId(w, &owner);
        char cls[16] = {};
        ::GetClassNameA(w, cls, sizeof(cls));
        if (owner != s->pid || std::strcmp(cls, "#32770") != 0) return TRUE;
        s->dialog = w;
        return FALSE;
    }, reinterpret_cast<LPARAM>(&search));
    if (search.dialog == nullptr) return {};
    char title[256] = {};
    ::GetWindowTextA(search.dialog, title, sizeof(title));
    std::string text = std::string("\"") + title + "\"";
    for (HWND c = nullptr; (c = ::FindWindowExA(search.dialog, c, "Static", nullptr)) != nullptr; ) {
        char line[512] = {};
        ::GetWindowTextA(c, line, sizeof(line));
        if (line[0] != '\0') text += std::string(" ") + line;
    }
    return text;
}

// The test program stands where a game's would: the backend looks for the metadata under
// <program>_Data beside the program, so the sample's is there while its child runs.
class GameDataFolder {
public:
    GameDataFolder(const std::wstring& program, const std::wstring& runFolder)
        : root_(std::filesystem::path(program).replace_extension().wstring() + L"_Data") {
        const auto from = std::filesystem::path(runFolder) / "il2cpp_data" / "Metadata" / "global-metadata.dat";
        const auto to = root_ / "il2cpp_data" / "Metadata" / "global-metadata.dat";
        std::error_code ec;
        std::filesystem::remove_all(root_, ec);
        std::filesystem::create_directories(to.parent_path(), ec);
        std::filesystem::create_hard_link(from, to, ec);
        if (ec) std::filesystem::copy_file(from, to, ec);   // another volume, or no hard links
        ready_ = !ec;
    }
    ~GameDataFolder() {
        std::error_code ec;
        std::filesystem::remove_all(root_, ec);
    }
    GameDataFolder(const GameDataFolder&) = delete;
    GameDataFolder& operator=(const GameDataFolder&) = delete;
    bool Ready() const { return ready_; }

private:
    std::filesystem::path root_;
    bool ready_ = false;
};

}  // namespace

int RunIl2CppRuntimeChildMode(const char* folder) {
    ::SetErrorMode(SEM_NOGPFAULTERRORBOX | SEM_FAILCRITICALERRORS);
    char full[MAX_PATH] = {};
    if (::GetFullPathNameA(folder, MAX_PATH, full, nullptr) == 0) return 1;
    const std::string dir = full;

    // The folder first, so the runtime's own imports (baselib.dll) load from beside it.
    HMODULE ga = ::LoadLibraryExA((dir + "\\GameAssembly.dll").c_str(), nullptr, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (ga == nullptr) {
        if (::GetLastError() == ERROR_BAD_EXE_FORMAT) return kChildOtherArchitecture;
        std::fprintf(stderr, "  FAIL: GameAssembly.dll in %s did not load (error %lu)\n", dir.c_str(),
                     ::GetLastError());
        return 1;
    }

    std::ifstream in(dir + "\\sample.json");
    const nlohmann::json sample = nlohmann::json::parse(in, nullptr, false);
    CHILD_CHECK(!sample.is_discarded());
    if (sample.is_discarded()) return 1;
    const auto required = sample.value("required", std::vector<std::string>{});
    const auto assemblies = sample.value("assemblies", std::size_t{0});
    CHILD_CHECK(!required.empty());

    auto setDataDir = reinterpret_cast<DataDirFn>(::GetProcAddress(ga, "il2cpp_set_data_dir"));
    auto init = reinterpret_cast<StartFn>(::GetProcAddress(ga, "il2cpp_init"));
    CHILD_CHECK(setDataDir != nullptr && init != nullptr);
    if (setDataDir == nullptr || init == nullptr || required.empty()) return 1;
    setDataDir((dir + "\\il2cpp_data").c_str());
    const int started = init("IL2CPP Root Domain");
    CHILD_CHECK(started != 0);

    if (started != 0) CheckImageLookups(required, assemblies);
    if (started != 0) CheckCallMethodThis();
    if (started != 0) CheckStringIdentity(ga);
    std::int32_t metadataHeader[2] = {};   // magic, version
    std::ifstream(dir + "\\il2cpp_data\\Metadata\\global-metadata.dat", std::ios::binary)
        .read(reinterpret_cast<char*>(metadataHeader), sizeof(metadataHeader));
    CHILD_CHECK(metadataHeader[1] >= 24);
    if (started != 0) CheckTypeInfoTokens(required.back(), metadataHeader[1]);
    if (started != 0) CheckClassList(required.back());
    if (started != 0) CheckBoxedStruct(ga);
    if (started != 0) CheckArrayElements(ga);
    if (started != 0) CheckObjectHeaders(ga);
    if (started != 0) CheckDerivedDictionaries();
    if (started != 0) CheckHeapCapFlag();
    // Last: it leaves the pointer of every class on the process heap, where the scans above count hits.
    if (started != 0) CheckClassesOfEachImage();

    std::printf("  IL2CPP runtime %s: %zu assemblies, %d checks, %d failed\n",
                sample.value("game", std::string{"?"}).c_str(), assemblies, g_childChecks, g_childFailures);
    std::fflush(stdout);
    std::fflush(stderr);
    // The runtime's shutdown is not under test, and it waits on threads the game would have stopped.
    ::TerminateProcess(::GetCurrentProcess(), g_childFailures == 0 ? 0 : 1);
    return 1;
}

void RunIl2CppRuntimeSampleTests(std::atomic<int>& checks, std::atomic<int>& failures) {
    const std::wstring root = std::wstring(L"" DISCRETE_REPO_ROOT) + L"\\out\\il2cpp-runtime-samples";
    WIN32_FIND_DATAW fd{};
    HANDLE find = ::FindFirstFileW((root + L"\\*").c_str(), &fd);
    if (find == INVALID_HANDLE_VALUE) {
        std::printf("  IL2CPP runtime samples: none unpacked, skipped\n");
        return;
    }
    wchar_t self[MAX_PATH] = {};
    ::GetModuleFileNameW(nullptr, self, MAX_PATH);
    int ran = 0, otherArch = 0;
    do {
        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0 || fd.cFileName[0] == L'.') continue;
        std::wstring cmd = std::wstring(L"\"") + self + L"\" il2cpp-runtime \"" + root + L"\\" + fd.cFileName + L"\"";
        STARTUPINFOW si{};
        si.cb = sizeof(si);
        si.dwFlags = STARTF_USESTDHANDLES;
        si.hStdInput = ::GetStdHandle(STD_INPUT_HANDLE);
        si.hStdOutput = ::GetStdHandle(STD_OUTPUT_HANDLE);
        si.hStdError = ::GetStdHandle(STD_ERROR_HANDLE);
        PROCESS_INFORMATION pi{};
        std::fflush(stdout);
        const GameDataFolder data(self, root + L"\\" + fd.cFileName);
        ++checks;
        if (!data.Ready()) {
            ++failures;
            std::fprintf(stderr, "  FAIL: no metadata beside the test program for %ls\n", fd.cFileName);
            continue;
        }
        if (!::CreateProcessW(nullptr, cmd.data(), nullptr, nullptr, TRUE, 0, nullptr, nullptr, &si, &pi)) {
            ++failures;
            std::fprintf(stderr, "  FAIL: could not start the IL2CPP runtime child (error %lu)\n", ::GetLastError());
            continue;
        }
        DWORD code = 1;
        const ULONGLONG started = ::GetTickCount64();
        std::string dialog;
        bool ended = false;
        while (!(ended = ::WaitForSingleObject(pi.hProcess, 200) == WAIT_OBJECT_0) && dialog.empty() &&
               ::GetTickCount64() - started < kChildTimeoutMs) {
            dialog = DialogOf(pi.dwProcessId);
        }
        if (!ended) {
            ::TerminateProcess(pi.hProcess, 1);
            ::WaitForSingleObject(pi.hProcess, INFINITE);
            std::fprintf(stderr, "  FAIL: the IL2CPP runtime child %s\n",
                         dialog.empty() ? "timed out" : ("showed " + dialog).c_str());
        } else {
            ::GetExitCodeProcess(pi.hProcess, &code);
        }
        ::CloseHandle(pi.hThread);
        ::CloseHandle(pi.hProcess);
        if (code == kChildOtherArchitecture) {
            --checks;
            ++otherArch;
            continue;
        }
        if (code != 0) {
            ++failures;
            std::fprintf(stderr, "  FAIL: IL2CPP runtime sample %ls (exit %lu)\n", fd.cFileName, code);
        }
        ++ran;
    } while (::FindNextFileW(find, &fd));
    ::FindClose(find);
    std::printf("  IL2CPP runtime samples: %d run, %d of the other architecture\n", ran, otherArch);
}
