// runtime_core_test.cpp — offline tests of the runtime-independent logic behind
// field xrefs, method invocation, the address finders and the runtime-fault
// gate. Linked into discrete_dll_test; see runtime_core_test.h.

#include "runtime_core_test.h"

#include "AddressBounds.h"
#include "DictionaryWalk.h"
#include "DynamicKlassMemo.h"
#include "ExportHelpers.h"
#include "FieldXrefHelpers.h"
#include "MagicStrings.h"
#include "ManagedLayout.h"
#include "Memory.h"
#include "MethodInvokeValidation.h"
#include "MetadataUsageToken.h"
#include "StaticXrefEmptyResult.h"
#include "OpenGenericGuard.h"
#include "OwnMemory.h"
#include "PagedSweep.h"
#include "RuntimeGate.h"
#include "RuntimeHealth.h"
#include "ScanCancel.h"
#include "ThrottledRetry.h"
#include "WalkBatch.h"

#include "../il2cpp/MetadataTypeMatch.h"

#include <nlohmann/json.hpp>

#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <functional>
#include <limits>
#include <map>
#include <memory_resource>
#include <new>
#include <set>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

namespace {

int g_checks   = 0;
int g_failures = 0;

void CheckImpl(bool cond, const char* expr, int line) {
    ++g_checks;
    if (!cond) {
        ++g_failures;
        std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, line, expr);
    }
}

#define CHECK(expr) CheckImpl(static_cast<bool>(expr), #expr, __LINE__)

// ----------------------------------------------------------------- unwind data

// A fake x64 image: an unwind table plus the UNWIND_INFO blobs it points at.
struct FakeImage {
    static constexpr std::uintptr_t kBase = 0x180000000ull & 0xFFFFFFFFu;

    std::vector<Discrete::FieldXref::RuntimeFunctionEntry> table;
    std::vector<std::uint8_t> blob = std::vector<std::uint8_t>(0x1000, 0);
    std::uint32_t blobRva = 0x10000u;

    // Writes UNWIND_INFO with `codes` unwind codes at `off`; a chained one carries
    // `parent` behind the padded codes. Returns its RVA.
    std::uint32_t Unwind(std::uint32_t off, std::uint8_t codes,
                         const Discrete::FieldXref::RuntimeFunctionEntry* parent) {
        const std::uint8_t flags = (parent != nullptr) ? 4u : 0u;
        blob[off]     = static_cast<std::uint8_t>(1u | (flags << 3));  // version 1
        blob[off + 2] = codes;
        if (parent != nullptr) {
            const std::uint32_t slots = (codes + 1u) & ~1u;
            std::memcpy(&blob[off + 4u + slots * 2u], parent, sizeof(*parent));
        }
        return blobRva + off;
    }

    bool Read(std::uint32_t rva, void* dst, std::size_t size) const {
        if (rva < blobRva || rva + size > blobRva + blob.size()) return false;
        std::memcpy(dst, &blob[rva - blobRva], size);
        return true;
    }

    bool Lookup(std::uintptr_t ip, Discrete::FieldXref::FunctionFragment& out) const {
        for (const auto& e : table) {
            if (ip < kBase + e.beginRva || ip >= kBase + e.endRva) continue;
            out.begin = kBase + e.beginRva;
            out.end   = kBase + e.endRva;
            Discrete::FieldXref::RuntimeFunctionEntry primary;
            auto read = [this](std::uint32_t rva, void* dst, std::size_t n) { return Read(rva, dst, n); };
            if (!Discrete::FieldXref::ResolvePrimaryFunction(e, read, primary)) primary = e;
            out.owner = kBase + primary.beginRva;
            return true;
        }
        return false;
    }
};

struct FakeMethod {
    std::uintptr_t address;
    const char*    name;
};

void Test_BR1_ChainedUnwindFragments() {
    using namespace Discrete::FieldXref;
    FakeImage img;

    // Method A: primary [0x1000,0x1040), shrink-wrapped fragment [0x1040,0x1100)
    // chained to it, and a fragment of the fragment [0x1100,0x1180).
    RuntimeFunctionEntry a0{0x1000u, 0x1040u, 0u};
    a0.unwindRva = img.Unwind(0x00u, 3u, nullptr);
    RuntimeFunctionEntry a1{0x1040u, 0x1100u, 0u};
    a1.unwindRva = img.Unwind(0x40u, 3u, &a0);      // odd code count: padded
    RuntimeFunctionEntry a2{0x1100u, 0x1180u, 0u};
    a2.unwindRva = img.Unwind(0x80u, 2u, &a1);
    // Another assembly's function directly behind it.
    RuntimeFunctionEntry other{0x1180u, 0x1200u, 0u};
    other.unwindRva = img.Unwind(0xC0u, 1u, nullptr);
    // Method B, with a cold fragment far away and an indirect table entry.
    RuntimeFunctionEntry b0{0x2000u, 0x2080u, 0u};
    b0.unwindRva = img.Unwind(0x100u, 0u, nullptr);
    RuntimeFunctionEntry bCold{0x9000u, 0x9040u, 0u};
    bCold.unwindRva = img.Unwind(0x140u, 0u, &b0);
    std::memcpy(&img.blob[0x200u], &b0, sizeof(b0));
    RuntimeFunctionEntry bIndirect{0x9100u, 0x9120u, (img.blobRva + 0x200u) | 1u};
    // A chain whose UNWIND_INFO cannot be read.
    RuntimeFunctionEntry broken{0x9200u, 0x9220u, 0x777000u};
    // A chain that loops back onto itself.
    RuntimeFunctionEntry loop{0x9300u, 0x9320u, img.blobRva + 0x240u};
    img.Unwind(0x240u, 0u, &loop);
    img.table = {a0, a1, a2, other, b0, bCold, bIndirect, broken, loop};

    auto read = [&img](std::uint32_t rva, void* dst, std::size_t n) { return img.Read(rva, dst, n); };
    auto lookup = [&img](std::uintptr_t ip, FunctionFragment& f) { return img.Lookup(ip, f); };

    RuntimeFunctionEntry p;
    CHECK(ResolvePrimaryFunction(a0, read, p) && p.beginRva == 0x1000u);
    CHECK(ResolvePrimaryFunction(a1, read, p) && p.beginRva == 0x1000u);
    CHECK(ResolvePrimaryFunction(a2, read, p) && p.beginRva == 0x1000u);
    CHECK(ResolvePrimaryFunction(bCold, read, p) && p.beginRva == 0x2000u);
    CHECK(ResolvePrimaryFunction(bIndirect, read, p) && p.beginRva == 0x2000u);
    CHECK(!ResolvePrimaryFunction(broken, read, p));
    CHECK(!ResolvePrimaryFunction(loop, read, p));

    const std::uintptr_t base = FakeImage::kBase;
    std::vector<FakeMethod> idx = {{base + 0x1000u, "A"}, {base + 0x2000u, "B"}};
    auto nameAt = [&](std::uintptr_t rva) -> std::string {
        const FakeMethod* m = FindEnclosingMethodExact(idx, base + rva, lookup);
        return (m != nullptr) ? m->name : "";
    };
    CHECK(nameAt(0x1010u) == "A");
    CHECK(nameAt(0x1050u) == "A");   // chained fragment
    CHECK(nameAt(0x1110u) == "A");   // chained twice
    CHECK(nameAt(0x1190u) == "");    // other assembly stays rejected
    CHECK(nameAt(0x9010u) == "B");   // cold fragment, not contiguous
    CHECK(nameAt(0x9110u) == "B");   // indirect entry
    CHECK(nameAt(0x9210u) == "");    // unreadable chain: never guessed

    // The instance scan decodes the whole method, not just its first fragment.
    CHECK(ContiguousFunctionEnd(base + 0x1000u, base + 0x4000u, lookup) == base + 0x1180u);
    CHECK(ContiguousFunctionEnd(base + 0x1000u, base + 0x1050u, lookup) == base + 0x1100u);
    CHECK(ContiguousFunctionEnd(base + 0x2000u, base + 0x4000u, lookup) == base + 0x2080u);
    CHECK(ContiguousFunctionEnd(base + 0x1040u, base + 0x4000u, lookup) == 0u);  // not an entry
    CHECK(ContiguousFunctionEnd(base + 0x5000u, base + 0x6000u, lookup) == 0u);  // no unwind data

    CHECK(!InstanceOffsetIsScannable(0u));
    CHECK(InstanceOffsetIsScannable(8u));
    CHECK(!InstanceOffsetIsScannable(0xFFFFFFFFu));
}

// -------------------------------------------------------------- MemberRef rows

struct FakeMetadata {
    std::map<int, std::vector<std::vector<std::uint32_t>>> tables;
    std::map<std::uint32_t, std::string>                   strings;
    std::map<std::uint32_t, std::vector<std::uint8_t>>     blobs;
    int cellReads = 0;

    std::uint32_t Rows(int t) { return static_cast<std::uint32_t>(tables[t].size()); }
    bool Cell(int t, std::uint32_t row1, int col, std::uint32_t& out) {
        ++cellReads;
        auto& rows = tables[t];
        if (row1 == 0u || row1 > rows.size()) return false;
        out = rows[row1 - 1u][static_cast<std::size_t>(col)];
        return true;
    }
    bool String(std::uint32_t i, std::string& out) {
        auto it = strings.find(i);
        if (it == strings.end()) return false;
        out = it->second;
        return true;
    }
    std::size_t Blob(std::uint32_t i, std::uint8_t* dst, std::size_t cap) {
        auto it = blobs.find(i);
        if (it == blobs.end()) return 0u;
        const std::size_t n = (std::min)(cap, it->second.size());
        std::memcpy(dst, it->second.data(), n);
        return n;
    }
};

// Identical methods share one body, so a method may be listed many times at one address.
void Test_NextMethodAddress() {
    struct Method { std::uintptr_t address; };
    const std::vector<Method> methods{{0x1000}, {0x1010}, {0x1010}, {0x1010}, {0x1040}};
    CHECK(Discrete::FieldXref::NextMethodAddress(methods, 0x1000) == 0x1010u);
    CHECK(Discrete::FieldXref::NextMethodAddress(methods, 0x1010) == 0x1040u);
    CHECK(Discrete::FieldXref::NextMethodAddress(methods, 0x1040) == 0u);
    CHECK(Discrete::FieldXref::NextMethodAddress(std::vector<Method>{}, 0x1000) == 0u);
}

void Test_DictionaryFields() {
    struct Field { std::string name; std::int32_t offset; std::uint32_t flags; };
    struct Info { std::vector<Field> fields; };
    struct Result { bool ok; Info info; };
    struct Klass { Result result; Klass* parent; };
    const auto read = [](Klass* k) { return k->result; };
    const auto parentOf = [](Klass* k) { return k->parent; };
    Discrete::DictionaryWalk::FieldOffsets at;
    const auto find = [&](Klass& k) { return Discrete::DictionaryWalk::FindFields(&k, read, parentOf, at); };

    Klass object{{true, {}}, nullptr};
    Klass dictionary{{true, {{{"_buckets", 16, 0}, {"_entries", 24, 0}, {"_count", 32, 0}, {"_freeCount", 44, 0}}}}, &object};
    CHECK(find(dictionary) && at.Found() && at.entries == 24 && at.count == 32 && at.freeCount == 44);

    Klass derived{{true, {{{"keys", 80, 0}}}}, &dictionary};
    CHECK(find(derived) && at.entries == 24 && at.count == 32 && at.freeCount == 44);
    Klass twice{{true, {}}, &derived};
    CHECK(find(twice) && at.entries == 24);
    // A list of its own beside the inherited one, as a serialized dictionary keeps.
    Klass shadowing{{true, {{{"entries", 80, 0}, {"count", 88, 0}}}}, &dictionary};
    CHECK(find(shadowing) && at.entries == 24 && at.count == 32);
    Klass halfOwn{{true, {{{"entries", 80, 0}}}}, &dictionary};
    CHECK(find(halfOwn) && at.entries == 24 && at.count == 32);

    Klass older{{true, {{{"table", 16, 0}, {"count", 24, 0}, {"entries", 0, 0x10u}}}}, &object};
    CHECK(find(older) && !at.Found());
    Klass unreadable{{false, {}}, &dictionary};
    CHECK(!find(unreadable) && !at.Found());
    Klass loop{{true, {}}, nullptr};
    loop.parent = &loop;
    CHECK(find(loop) && !at.Found());
}

void Test_DictionaryKeyLabel() {
    using nlohmann::json;
    using Discrete::DictionaryWalk::KeyLabel;
    const auto structOf = [](std::initializer_list<json> members) { return json{{"fields", json(json::array_t(members))}}; };
    json nan = json::object(), half = json::object();
    Discrete::ExportHelpers::PutFloatValue(nan, std::numeric_limits<float>::quiet_NaN());
    Discrete::ExportHelpers::PutFloatValue(half, 0.5f);

    CHECK(KeyLabel(json{{"string", "Sword"}, {"ptr", "0x10"}}, 3) == "Sword");
    CHECK(KeyLabel(json{{"value", 7}}, 3) == "7" && KeyLabel(nan, 3) == "nan");
    CHECK(KeyLabel(json{{"ptr", "0x10"}}, 3) == "0x10");

    const json two{{"value", 2}}, three{{"value", -3}};
    CHECK(KeyLabel(structOf({two, three}), 0) == "(2, -3)");
    CHECK(KeyLabel(structOf({structOf({two, three}), nan, half}), 0) == "((2, -3), nan, 0.500000)");
    CHECK(KeyLabel(structOf({json{{"string", ""}}, json{{"value", true}}, json{{"ptr", "0x10"}}}), 0) == "(, true, 0x10)");

    // No member, or a struct that could not be read.
    CHECK(KeyLabel(structOf({}), 5) == "#5" && KeyLabel(json{{"struct_error", "invalid struct class"}}, 6) == "#6");
    CHECK(KeyLabel(json::object(), 7) == "#7");

    // A long one is cut between members, and two with the same start stay apart.
    json::array_t many(200, json{{"value", 255}});
    const std::string cut = KeyLabel(json{{"fields", many}}, 8);
    CHECK(cut.size() < 200 && cut.size() > 160 && cut.substr(cut.size() - 7) == "... #8)");
    CHECK(cut != KeyLabel(json{{"fields", many}}, 9));
}

void Test_SnapshotCutReason() {
    using Discrete::ExportHelpers::SnapshotCutReason;
    CHECK(SnapshotCutReason(false, false) == nullptr);
    CHECK(std::string(SnapshotCutReason(false, true)) == "instance_budget");
    CHECK(std::string(SnapshotCutReason(true, true)) == "memory_budget");
}

void Test_BR2_MemberRefRows() {
    using namespace Discrete::FieldXref;
    FakeMetadata md;
    md.strings = {{1, "instance"}, {2, "other"}, {3, "Singleton`1"}, {4, "Game"},
                  {5, "Outer"}, {6, "Inner"}, {7, ""}};
    md.blobs = {
        // len, GENERICINST CLASS TypeDef(7)=7<<2|0, 1 arg, I4
        {10, {5, 0x15, 0x12, 0x1C, 0x01, 0x08}},
        // open self reference Singleton<!0>
        {11, {6, 0x15, 0x12, 0x1C, 0x01, 0x13, 0x00}},
        // another definition, TypeDef(9)
        {12, {5, 0x15, 0x12, 0x24, 0x01, 0x08}},
        // GENERICINST over TypeRef(1)
        {13, {5, 0x15, 0x12, 0x05, 0x01, 0x08}},
        // SZARRAY I4
        {14, {2, 0x1D, 0x08}},
        // two-byte coded token: TypeDef(0x100) = 0x400 -> 0x84 0x00
        {15, {6, 0x15, 0x12, 0x84, 0x00, 0x01, 0x08}},
        // truncated
        {16, {5, 0x15}},
    };
    // TypeSpec rows 1..7
    md.tables[kTableTypeSpec] = {{10}, {11}, {12}, {13}, {14}, {15}, {16}};
    // TypeRef: {scope, name, ns}. Scope tag 2 = AssemblyRef, 0 = Module, 3 = TypeRef.
    md.tables[kTableTypeRef] = {
        {(1u << 2) | 2u, 3, 4},   // 1: Game.Singleton`1 in another assembly
        {(1u << 2) | 0u, 3, 4},   // 2: Game.Singleton`1 in this module
        {(1u << 2) | 0u, 5, 4},   // 3: Game.Outer in this module
        {(3u << 2) | 3u, 6, 7},   // 4: Outer/Inner
    };
    // MemberRef: {class, name, sig}; class tag 1 = TypeRef, 4 = TypeSpec, 0 = TypeDef.
    auto spec = [](std::uint32_t r) { return (r << 3) | 4u; };
    auto ref  = [](std::uint32_t r) { return (r << 3) | 1u; };
    auto def  = [](std::uint32_t r) { return (r << 3) | 0u; };
    md.tables[kTableMemberRef] = {
        {spec(1), 1, 0},  // 1 Singleton<int>.instance
        {spec(2), 1, 0},  // 2 Singleton<!0>.instance
        {spec(1), 2, 0},  // 3 Singleton<int>.other
        {spec(3), 1, 0},  // 4 other generic definition, same field name
        {ref(1), 1, 0},   // 5 same names, other assembly
        {ref(2), 1, 0},   // 6 TypeRef into this module
        {ref(4), 1, 0},   // 7 nested TypeRef
        {def(7), 1, 0},   // 8 TypeDef parent
        {spec(4), 1, 0},  // 9 GENERICINST over a foreign TypeRef
        {spec(5), 1, 0},  // 10 array TypeSpec
        {spec(6), 1, 0},  // 11 two-byte coded token
        {spec(7), 1, 0},  // 12 truncated blob
        {spec(99), 1, 0}, // 13 TypeSpec row out of range
        {spec(1), 88, 0}, // 14 unreadable name
        {(1u << 3) | 2u, 1, 0},  // 15 ModuleRef parent
    };
    MemberRefTarget t;
    t.typeDefRow = 7u;
    t.ns         = "Game";
    t.className  = "Singleton`1";
    t.fieldName  = "instance";
    auto match = [&](std::uint32_t row) { return MatchMemberRefField(md, 0x0A000000u | row, t); };

    CHECK(match(1) == MemberRefMatch::Yes);
    CHECK(match(2) == MemberRefMatch::Yes);
    CHECK(match(3) == MemberRefMatch::No);
    CHECK(match(4) == MemberRefMatch::No);
    CHECK(match(5) == MemberRefMatch::No);
    CHECK(match(6) == MemberRefMatch::Yes);
    CHECK(match(7) == MemberRefMatch::No);
    CHECK(match(8) == MemberRefMatch::Yes);
    CHECK(match(9) == MemberRefMatch::No);
    CHECK(match(10) == MemberRefMatch::No);
    CHECK(match(11) == MemberRefMatch::No);
    CHECK(match(12) == MemberRefMatch::Unknown);
    CHECK(match(13) == MemberRefMatch::Unknown);
    CHECK(match(14) == MemberRefMatch::Unknown);
    CHECK(match(15) == MemberRefMatch::No);

    // The runtime's row decoder asserts on a bad row, so it must not be asked.
    md.cellReads = 0;
    CHECK(match(0) == MemberRefMatch::Unknown);
    CHECK(match(4000) == MemberRefMatch::Unknown);
    CHECK(md.cellReads == 0);
    CHECK(MatchMemberRefField(md, 0x04000001u, t) == MemberRefMatch::No);

    t.className = "Outer/Inner";
    CHECK(match(7) == MemberRefMatch::Yes);
    t.typeDefRow = 0u;   // runtime could not name the declaring row
    CHECK(match(8) == MemberRefMatch::Unknown);
    t.typeDefRow = 0x100u;
    CHECK(match(11) == MemberRefMatch::Yes);

    CHECK(IncompleteMemberRefNote(3u, true).find('3') != std::string::npos);
    CHECK(IncompleteMemberRefNote(1u, true) != IncompleteMemberRefNote(1u, false));
}

// ------------------------------------------------------------ static storage

void Test_BR3_ThreadStaticReread() {
    using namespace Discrete::ManagedLayout;
    StaticFieldFacts facts{kFieldAttrStatic, 0x18};
    auto read = [&]() { return facts; };

    // An ordinary static keeps its offset across the vtable creation.
    int prepared = 0;
    auto r = ResolveStaticStorage(read, [&]() { ++prepared; return true; });
    CHECK(r.kind == StaticFieldStorageKind::Regular && r.facts.offset == 0x18);
    CHECK(prepared == 1 && r.prepared);

    // Creating the vtable reveals a thread static: the old offset must not survive.
    r = ResolveStaticStorage(read, [&]() { facts.offset = -1; return true; });
    CHECK(r.kind == StaticFieldStorageKind::ThreadStatic);
    CHECK(r.facts.offset == -1);

    // Already known special: the vtable is not created at all.
    prepared = 0;
    r = ResolveStaticStorage(read, [&]() { ++prepared; return true; });
    CHECK(r.kind == StaticFieldStorageKind::ThreadStatic && prepared == 0);

    facts = {kFieldAttrStatic, 0x20};
    r = ResolveStaticStorage(read, []() { return false; });
    CHECK(!r.prepared);
}

// --------------------------------------------------------------- open generics

void Test_BR5_OpenGenericGuard() {
    using namespace Discrete::Shared;
    ClassGenericFacts f;
    f.name = "Singleton`1";
    f.isGeneric = ExportAnswer::Yes;
    CHECK(IsOpenGenericClass(f));
    f.isGeneric = ExportAnswer::No;
    CHECK(!IsOpenGenericClass(f));   // the export outranks the name

    // Without it: a closed instantiation has the definition's name.
    f.isGeneric = ExportAnswer::Unbound;
    CHECK(IsOpenGenericClass(f));
    f.isInflated = ExportAnswer::Yes;
    CHECK(!IsOpenGenericClass(f));
    f.isInflated  = ExportAnswer::Unbound;
    f.elementType = kElementTypeGenericInst;
    CHECK(!IsOpenGenericClass(f));
    f.isInflated  = ExportAnswer::No;
    f.elementType = 0x12;
    CHECK(IsOpenGenericClass(f));
    f.name = "Player";
    CHECK(!IsOpenGenericClass(f));

    // The runtime's answer decides over the fallbacks, except for a definition.
    const int cls = 0x12;
    CHECK(IsOpenConstructedClass(ExportAnswer::Yes, false, kElementTypeUnknown, false));
    CHECK(!IsOpenConstructedClass(ExportAnswer::No, false, kElementTypeUnknown, true));
    CHECK(IsOpenConstructedClass(ExportAnswer::No, true, kElementTypeUnknown, false));
    CHECK(IsOpenConstructedClass(ExportAnswer::Unbound, true, cls, false));
    CHECK(IsOpenConstructedClass(ExportAnswer::Unbound, false, kElementTypeVar, false));
    CHECK(IsOpenConstructedClass(ExportAnswer::Unbound, false, kElementTypeMVar, false));
    CHECK(IsOpenConstructedClass(ExportAnswer::Unbound, false, kElementTypeGenericInst, true));
    CHECK(!IsOpenConstructedClass(ExportAnswer::Unbound, false, kElementTypeGenericInst, false));
    CHECK(!IsOpenConstructedClass(ExportAnswer::Unbound, false, cls, false));

    // The runtime decides, then the method's metadata, then its bare parameters.
    CHECK(IsOpenGenericMethod(ExportAnswer::Yes, ExportAnswer::No, false));
    CHECK(!IsOpenGenericMethod(ExportAnswer::No, ExportAnswer::Yes, true));
    CHECK(IsOpenGenericMethod(ExportAnswer::Unbound, ExportAnswer::Yes, false));
    CHECK(!IsOpenGenericMethod(ExportAnswer::Unbound, ExportAnswer::No, true));
    CHECK(IsOpenGenericMethod(ExportAnswer::Unbound, ExportAnswer::Unbound, true));
    CHECK(!IsOpenGenericMethod(ExportAnswer::Unbound, ExportAnswer::Unbound, false));

    // static IEnumerable<T> Empty<T>(): the parameter is nested in the return type.
    const std::uint8_t empty[] = {0x07, 0x10, 0x01, 0x00, 0x15, 0x12};
    CHECK(MethodSignatureIsGeneric(empty, sizeof(empty)) == ExportAnswer::Yes);
    const std::uint8_t instanceGeneric[] = {0x04, 0x30, 0x01, 0x00, 0x01};
    CHECK(MethodSignatureIsGeneric(instanceGeneric, sizeof(instanceGeneric)) == ExportAnswer::Yes);
    const std::uint8_t instancePlain[] = {0x03, 0x20, 0x00, 0x01};
    CHECK(MethodSignatureIsGeneric(instancePlain, sizeof(instancePlain)) == ExportAnswer::No);
    // Two- and four-byte length prefixes; the second length byte is not the convention.
    const std::uint8_t two[] = {0x80, 0x90, 0x00, 0x10};
    CHECK(MethodSignatureIsGeneric(two, sizeof(two)) == ExportAnswer::No);
    const std::uint8_t four[] = {0xC0, 0x00, 0x40, 0x00, 0x10};
    CHECK(MethodSignatureIsGeneric(four, sizeof(four)) == ExportAnswer::Yes);
    CHECK(sizeof(four) == kMethodSignaturePrefix);
    // Too short to tell.
    CHECK(MethodSignatureIsGeneric(four, 4) == ExportAnswer::Unbound);
    CHECK(MethodSignatureIsGeneric(empty, 1) == ExportAnswer::Unbound);
    CHECK(MethodSignatureIsGeneric(empty, 0) == ExportAnswer::Unbound);
}

// ------------------------------------------------------ metadata usage tokens

void Test_MetadataUsageTokens() {
    using namespace Discrete::IL2CPP;
    static_assert(EncodeTypeInfoToken(0) == 0x20000001u);
    static_assert(EncodeTypeInfoToken(0x3E6B) == 0x20007CD7u);
    static_assert(EncodeTypeInfoToken(kUsageTokenMaxIndex) == 0x3FFFFFFFu);

    const UsageToken t = DecodeUsageToken(0x20007CD7u);
    CHECK(t.kind == kUsageKindTypeInfo && t.index == 0x3E6Bu);
    CHECK(DecodeUsageToken(0xA0000007u).kind == 5 && DecodeUsageToken(0xA0000007u).index == 3);
    CHECK(DecodeUsageToken(0xE0000003u).kind == 7);

    CHECK(DecodeUsageToken(0).kind == 0);                        // an empty slot
    CHECK(DecodeUsageToken(0x20007CD6u).kind == 0);              // low bit clear: initialised
    CHECK(DecodeUsageToken(0x00000003u).kind == 0);              // no kind
    CHECK(DecodeUsageToken(0x0000000120007CD7ull).kind == 0);    // a 64-bit value
    CHECK(DecodeUsageToken(0x000001F27FA1C320ull).kind == 0);    // a heap pointer
}

// ------------------------------------------------------- empty static xref

void Test_EmptyStaticXref() {
    using namespace Discrete::IL2CPP;
    const auto verdict = [](auto edit) {
        EmptyXrefFacts f;
        f.hasStorage = f.chainRan = f.classHasTokens = true;
        f.metadataVersion = 31;
        edit(f);
        return ClassifyEmptyStaticXref(f);
    };
    using F = EmptyXrefFacts;
    CHECK(UnlistedAccessesText(0).empty());
    CHECK(UnlistedAccessesText(1).rfind("1 access is not listed", 0) == 0);
    CHECK(UnlistedAccessesText(12).rfind("12 accesses are not listed", 0) == 0);
    CHECK(verdict([](F&) {}) == EmptyXref::AllCodeScanned);
    CHECK(verdict([](F& f) { f.hasStorage = false; }) == EmptyXref::AllCodeScanned);

    // Accesses of the other kind: the empty list is right, whatever else is true.
    CHECK(verdict([](F& f) { f.foundOtherKind = true; }) == EmptyXref::Answered);
    CHECK(verdict([](F& f) { f.foundOtherKind = true; f.hasStorage = false; f.metadataVersion = 24; }) == EmptyXref::Answered);
    CHECK(verdict([](F& f) { f.storageInModule = true; f.chainRan = false; }) == EmptyXref::Answered);

    // Before v27 a slot is empty until its code runs.
    CHECK(verdict([](F& f) { f.metadataVersion = 24; }) == EmptyXref::OnlyRunCode);
    CHECK(verdict([](F& f) { f.metadataVersion = 24; f.hasStorage = false; }) == EmptyXref::OnlyRunCode);
    CHECK(verdict([](F& f) { f.classHasTokens = false; }) == EmptyXref::OnlyRunCode);

    // Unreadable metadata file: a token in a slot answers the question instead.
    CHECK(verdict([](F& f) { f.metadataVersion = 0; f.sawTokenSlot = true; }) == EmptyXref::AllCodeScanned);
    CHECK(verdict([](F& f) { f.metadataVersion = 0; }) == EmptyXref::CoverageUnknown);

    CHECK(verdict([](F& f) { f.chainRan = false; f.hasStorage = false; }) == EmptyXref::NotReady);
    CHECK(verdict([](F& f) { f.chainRan = false; }) == EmptyXref::LayoutUnknown);
    CHECK(verdict([](F& f) { f.openGeneric = true; f.hasStorage = false; }) == EmptyXref::OpenGeneric);

    for (const auto e : {EmptyXref::Answered, EmptyXref::NotReady, EmptyXref::OpenGeneric, EmptyXref::LayoutUnknown,
                         EmptyXref::AllCodeScanned, EmptyXref::OnlyRunCode, EmptyXref::CoverageUnknown}) {
        CHECK((EmptyXrefText(e)[0] == '\0') == (e == EmptyXref::Answered));
        CHECK(IsError(e) == (e == EmptyXref::NotReady || e == EmptyXref::OpenGeneric));
    }
}

// ------------------------------------------------------- runtime-fault gate

// Every command constant of MagicStrings.h, read from the header itself so that
// a command added later is covered without touching this test.
std::vector<std::string> AllCommands() {
    std::vector<std::string> out;
    std::ifstream in(DISCRETE_MAGIC_STRINGS_H);
    std::string line, pending;
    while (std::getline(in, line)) {
        if (line.rfind("//", 0) == 0) continue;
        if (line.find("const char* Cmd") == std::string::npos && pending.empty()) continue;
        pending += line;
        if (pending.find(';') == std::string::npos) continue;
        const auto a = pending.find('"');
        const auto b = pending.find('"', a + 1);
        if (a != std::string::npos && b != std::string::npos) {
            out.push_back(pending.substr(a + 1, b - a - 1));
        }
        pending.clear();
    }
    return out;
}

void Test_BR6_RuntimeFaultGateOverHandlerTable() {
    using namespace Discrete;
    using Handler = std::function<nlohmann::json(const nlohmann::json&)>;
    const std::vector<std::string> cmds = AllCommands();
    CHECK(cmds.size() > 50u);

    // The commands that never enter the runtime. Anything else, including a
    // command nobody has written yet, must be refused.
    const std::set<std::string> safe = {
        "ping", "handshake", "cancelScan", "readMemory", "writeMemory", "resolvePointer",
        "registerSymbol", "lookupSymbol", "listSymbols", "getMethodAobPattern",
        "setInstanceField", "getDispatcherStats", "setKeepForeground", "getKeepForeground",
        "refineValueScan", "endValueScan", "refineGroupScan", "queryGroupCandidates",
        "endGroupScan", "snapshotEnd", "il2cppGetMetadataStrings",
        "il2cppGetMetadataTypeFields", "il2cppGetMetadataRegistration",
    };
    for (const auto& s : safe) CHECK(std::find(cmds.begin(), cmds.end(), s) != cmds.end());

    RuntimeHealth::ResetForTests();
    std::map<std::string, int> ran;
    std::map<std::string, Handler> table;
    std::vector<std::string> all = cmds;
    all.push_back("commandFromTheFuture");
    for (const auto& c : all) {
        Handler raw = [&ran, c](const nlohmann::json&) -> nlohmann::json {
            ++ran[c];
            return nlohmann::json{{"ran", true}};
        };
        table[c] = RuntimeGate::Wrap(c, raw);
    }

    // A healthy runtime runs everything.
    for (const auto& c : all) CHECK(table[c](nlohmann::json::object()).value("ran", false));

    // Latching after registration gates the already registered handlers.
    ran.clear();
    RuntimeHealth::MarkRuntimeFault("mono_assembly_foreach", EXCEPTION_ACCESS_VIOLATION);
    for (const auto& c : all) {
        const nlohmann::json r = table[c](nlohmann::json::object());
        const bool expectSafe = safe.count(c) != 0;
        if (r.value("ran", false) != expectSafe) std::fprintf(stderr, "  command %s\n", c.c_str());
        CHECK(r.value("ran", false) == expectSafe);
        CHECK(ran[c] == (expectSafe ? 1 : 0));
        if (!expectSafe) {
            CHECK(r.value("error", "") == "runtime_corrupted_restart_game");
            CHECK(r.value("reason", "").find("mono_assembly_foreach") != std::string::npos);
        }
    }
    RuntimeHealth::ResetForTests();
    CHECK(table["searchSymbols"](nlohmann::json::object()).value("ran", false));
}

// ------------------------------------------------------------- argument routes

void Test_BR8_NullableAndPointerRoutes() {
    using namespace Discrete::Shared;
    FormalParamDescriptor ptr{"System.Byte*", false, false, {}, 0, false, NullablePassing::NotNullable};
    auto r = ValidateCallArg(InvokeArgKind::Address, 0, 128u, ptr);
    CHECK(r.ok && r.route == MarshalRoute::DirectPointer);
    r = ValidateCallArg(InvokeArgKind::Null, 0, 128u, ptr);
    CHECK(r.ok && r.route == MarshalRoute::DirectPointer);
    CHECK(!ValidateCallArg(InvokeArgKind::Int64, 0, 128u, ptr).ok);

    FormalParamDescriptor n{"System.Nullable<System.Int32>", true, false, {}, 8, true,
                            NullablePassing::BoxedObject};
    CHECK(!ValidateCallArg(InvokeArgKind::ValueStruct, 8, 128u, n).ok);
    CHECK(!ValidateCallArg(InvokeArgKind::Int32, 0, 128u, n).ok);
    r = ValidateCallArg(InvokeArgKind::Null, 0, 128u, n);
    CHECK(r.ok && r.route == MarshalRoute::DirectPointer);
    r = ValidateCallArg(InvokeArgKind::Address, 0, 128u, n);
    CHECK(r.ok && r.route == MarshalRoute::DirectPointer);

    n.nullable = NullablePassing::RawStorage;
    r = ValidateCallArg(InvokeArgKind::ValueStruct, 8, 128u, n);
    CHECK(r.ok && r.route == MarshalRoute::ValueStructBuf);
    CHECK(!ValidateCallArg(InvokeArgKind::Address, 0, 128u, n).ok);
}

// ------------------------------------------------------------ dynamic klasses

void Test_BR4_BR7_DynamicKlassMemo() {
    using namespace Discrete::AddressBounds;
    DynamicKlassMemo memo(/*positiveCap=*/3u, /*negativeCap=*/4u);
    const KlassSpan span = KlassSpan::Around(0x100000u, 0x200000u, 0x1000u);
    CHECK(span.Contains(0xFF000u) && !span.Contains(0xFEFFFu));
    CHECK(span.Contains(0x201000u) && !span.Contains(0x201001u));
    CHECK(KlassSpan::Around(0x10u, UINTPTR_MAX - 8u, 0x1000u).lo == 0u);
    CHECK(KlassSpan::Around(0x10u, UINTPTR_MAX - 8u, 0x1000u).hi == UINTPTR_MAX);

    int probes = 0;
    std::map<std::uintptr_t, DynamicKlassKind> truth = {
        {0x150000u, DynamicKlassKind::Instance}, {0x150100u, DynamicKlassKind::Array},
        {0x900000u, DynamicKlassKind::Instance}};
    auto validate = [&](std::uintptr_t k) {
        ++probes;
        auto it = truth.find(k);
        return (it != truth.end()) ? it->second : DynamicKlassKind::NotAKlass;
    };
    auto exact = [&](std::uintptr_t k) { return memo.Classify(k, span, ProbeEffort::Exact, validate); };
    auto batch = [&](std::uintptr_t k) { return memo.Classify(k, span, ProbeEffort::Batch, validate); };

    CHECK(exact(0x150000u) == DynamicKlassKind::Instance);
    CHECK(exact(0x150000u) == DynamicKlassKind::Instance);
    CHECK(probes == 1);   // remembered
    CHECK(batch(0x150100u) == DynamicKlassKind::Array);

    // Batch never probes outside the span; Exact does.
    probes = 0;
    CHECK(batch(0x900000u) == DynamicKlassKind::NotAKlass && probes == 0);
    CHECK(exact(0x900000u) == DynamicKlassKind::Instance && probes == 1);
    CHECK(batch(0x900000u) == DynamicKlassKind::Instance && probes == 1);

    // Fill the negative side: each word is probed once, then unknown words stop
    // costing anything in a batch, however many there are.
    probes = 0;
    for (std::uintptr_t w = 0; w < 4u; ++w) CHECK(batch(0x160000u + w * 8u) == DynamicKlassKind::NotAKlass);
    CHECK(probes == 4);
    for (int round = 0; round < 3; ++round) {
        for (std::uintptr_t w = 0; w < 1000u; ++w) batch(0x170000u + w * 8u);
    }
    CHECK(probes == 4);
    CHECK(exact(0xA00000u) == DynamicKlassKind::NotAKlass && probes == 4);   // full + outside
    CHECK(exact(0x171000u) == DynamicKlassKind::NotAKlass && probes == 5);   // full + inside

    // A klass created after its address was judged empty is found by the seed.
    CHECK(!memo.Insert(0x160000u, DynamicKlassKind::Instance));   // positive cap reached
    DynamicKlassMemo roomy(3u, 4u);
    CHECK(roomy.Classify(0x160000u, span, ProbeEffort::Batch, validate) == DynamicKlassKind::NotAKlass);
    CHECK(roomy.Insert(0x160000u, DynamicKlassKind::Instance));
    CHECK(roomy.Classify(0x160000u, span, ProbeEffort::Batch, validate) == DynamicKlassKind::Instance);
    CHECK(roomy.Klasses().size() == 1u);

    CHECK(ComposeClosedGenericName("Outer/Pool`1", "Game.Outer.Pool<Game.Bullet>") ==
          "Outer/Pool`1<Game.Bullet>");
    CHECK(ComposeClosedGenericName("Map`2", "Game.Map<System.Int32,Game.Box<Game.A>>") ==
          "Map`2<System.Int32,Game.Box<Game.A>>");
    CHECK(ComposeClosedGenericName("<Run>d__1`1", "Game.<Run>d__1<System.Int32>") ==
          "<Run>d__1`1<System.Int32>");
    CHECK(ComposeClosedGenericName("List`1", "System.Collections.Generic.List`1[System.Int32]") ==
          "List`1[System.Int32]");
    CHECK(ComposeClosedGenericName("Plain", "Game.Plain").empty());
    CHECK(ComposeClosedGenericName("Broken", "Game.Broken>").empty());
}

void Test_BR10_PagedSweep() {
    using Discrete::PagedSweep::SweepWords;
    constexpr std::size_t kPage = 4096u;
    constexpr std::size_t kPages = 40u;
    auto* mem = static_cast<std::uint8_t*>(
        ::VirtualAlloc(nullptr, kPages * kPage, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    CHECK(mem != nullptr);
    if (mem == nullptr) return;
    for (std::size_t p = 0; p < kPages; ++p) {
        const std::uintptr_t marker = 0x5000u + p;
        std::memcpy(mem + p * kPage, &marker, sizeof(marker));
    }
    const std::set<std::size_t> bad = {14u, 20u, 21u};
    int copies = 0, skips = 0;
    auto copy = [&](std::uintptr_t* dst, const std::uint8_t* src, std::size_t n) {
        ++copies;
        const std::size_t first = static_cast<std::size_t>(src - mem) / kPage;
        const std::size_t last  = (static_cast<std::size_t>(src - mem) + n - 1u) / kPage;
        for (std::size_t p = first; p <= last; ++p) {
            if (bad.count(p) != 0) return false;
        }
        std::memcpy(dst, src, n);
        return true;
    };
    auto skip = [&](std::uintptr_t addr) -> std::size_t {
        ++skips;
        const std::size_t p = static_cast<std::size_t>(addr - reinterpret_cast<std::uintptr_t>(mem)) / kPage;
        return (p == 20u) ? 2u * kPage : kPage;   // a region of two bad pages
    };
    std::vector<std::uintptr_t> window(64u * 1024u / sizeof(std::uintptr_t));
    std::set<std::size_t> seen;
    const std::size_t words = SweepWords(mem, kPages * kPage, window.data(), 64u * 1024u, copy, skip,
        [&](std::uintptr_t addr, std::uintptr_t w) {
            if (w >= 0x5000u && w < 0x5000u + kPages) {
                const std::size_t p = static_cast<std::size_t>(w - 0x5000u);
                CHECK(addr == reinterpret_cast<std::uintptr_t>(mem) + p * kPage);
                seen.insert(p);
            }
        });
    CHECK(seen.size() == kPages - bad.size());
    for (std::size_t p : bad) CHECK(seen.count(p) == 0);
    CHECK(words == (kPages - bad.size()) * (kPage / sizeof(std::uintptr_t)));
    CHECK(skips == 2);

    // Exceptions pass through: the caller reports an incomplete sweep.
    bool threw = false;
    try {
        SweepWords(mem, kPage, window.data(), 64u * 1024u, copy, skip,
                   [](std::uintptr_t, std::uintptr_t) { throw std::bad_alloc(); });
    } catch (const std::bad_alloc&) {
        threw = true;
    }
    CHECK(threw);
    ::VirtualFree(mem, 0, MEM_RELEASE);
}

void Test_BR12_LongKlassNames() {
    using namespace Discrete::AddressBounds;
    // klass: image, element_class (self), name; a 200-byte name that ends right
    // before an unreadable page.
    constexpr std::size_t kPage = 4096u;
    auto* mem = static_cast<std::uint8_t*>(
        ::VirtualAlloc(nullptr, 2u * kPage, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    CHECK(mem != nullptr);
    if (mem == nullptr) return;
    DWORD old = 0;
    CHECK(::VirtualProtect(mem + kPage, kPage, PAGE_NOACCESS, &old) != FALSE);

    auto* words = reinterpret_cast<std::uintptr_t*>(mem);
    const auto klass = reinterpret_cast<std::uintptr_t>(mem);
    const std::uintptr_t image = 0x12340000u;
    KlassFieldOffsets off;
    off.imageOffset = 0;                             off.hasImageOffset = true;
    off.elemClassOffset = sizeof(std::uintptr_t);    off.hasElemOffset = true;
    off.nameOffset = 2u * sizeof(std::uintptr_t);    off.hasNameOffset = true;
    words[0] = image;
    words[1] = klass;

    auto readPtr = [](std::uintptr_t a, std::uintptr_t& out) {
        return Discrete::Memory::SafeReadBytes(reinterpret_cast<const void*>(a), &out, sizeof(out));
    };
    auto readBytes = [](std::uintptr_t a, void* dst, std::size_t n) {
        return Discrete::Memory::SafeReadBytes(reinterpret_cast<const void*>(a), dst, n);
    };
    auto isImage = [image](std::uintptr_t p) { return p == image; };
    auto isClass = [](std::uintptr_t) { return false; };
    auto accepted = [&](const std::string& name, bool terminate) {
        const std::size_t len = name.size() + (terminate ? 1u : 0u);
        std::uint8_t* at = mem + kPage - len;
        std::memcpy(at, name.c_str(), len);
        words[2] = reinterpret_cast<std::uintptr_t>(at);
        bool isArray = false;
        std::uintptr_t elem = 0;
        return ValidateDynamicKlassMemory(klass, off, readPtr, readBytes, isImage, isClass,
                                          isArray, elem);
    };
    CHECK(accepted("List`1", true));
    CHECK(accepted(std::string(200u, 'A'), true));
    std::string cjk;
    for (int i = 0; i < 40; ++i) cjk += "\xE8\xA7\x92";
    CHECK(accepted(cjk, true));
    CHECK(accepted(std::string(kMaxKlassNameBytes - 1u, 'B'), true));
    CHECK(!accepted(std::string(kMaxKlassNameBytes, 'C'), true));
    CHECK(!accepted("NoTerminator", false));   // runs into the unreadable page
    ::VirtualFree(mem, 0, MEM_RELEASE);
}

void Test_BR13_PublishOnce() {
    using Discrete::RetryPolicy::PublishOnce;
    struct Value { int a = 0; int b = 0; };
    PublishOnce<Value> slot;
    std::uint64_t now = 5000u;
    int attempts = 0;
    bool works = false;
    auto tick = [&]() { return now; };
    auto discover = [&](Value& v) {
        ++attempts;
        v.a = 1;
        if (!works) return false;
        v.b = 2;
        return true;
    };
    CHECK(slot.Get(tick, discover) == nullptr && attempts == 1);
    CHECK(slot.Get(tick, discover) == nullptr && attempts == 1);   // throttled
    works = true;
    now += 1000u;
    const Value* p = slot.Get(tick, discover);                     // not latched off
    CHECK(p != nullptr && p->a == 1 && p->b == 2 && attempts == 2);
    CHECK(slot.Get(tick, discover) == p && attempts == 2);

    // Concurrent first readers get the same complete value from one discovery.
    PublishOnce<Value> shared;
    std::atomic<int> runs{0};
    std::vector<const Value*> got(4u, nullptr);
    std::vector<std::thread> threads;
    for (std::size_t i = 0; i < got.size(); ++i) {
        threads.emplace_back([&, i]() {
            got[i] = shared.Get([]() { return std::uint64_t{1u}; }, [&](Value& v) {
                ++runs;
                v.a = 7;
                v.b = 8;
                return true;
            });
        });
    }
    for (auto& t : threads) t.join();
    CHECK(runs == 1);
    for (const Value* v : got) CHECK(v == got[0] && v != nullptr && v->b == 8);
}

bool Contains(const std::vector<const void*>& matches, const void* p) {
    return std::find(matches.begin(), matches.end(), p) != matches.end();
}

bool RegionListed(const void* p) {
    const auto* b = static_cast<const std::uint8_t*>(p);
    for (const auto& r : Discrete::Memory::EnumerateCommittedRegions()) {
        if (b >= r.base && b < r.base + r.size) return true;
    }
    return false;
}

// A word kept in OwnMemory must not be reported by a scan for it, the same word
// on the heap must be: the second half proves the scan would have seen it.
template <typename OwnContainer>
void CheckInvisible(const OwnContainer& own, const void* where, std::uintptr_t word) {
    std::vector<std::uintptr_t> heap(512u, 0u);
    heap[300] = word;
    Discrete::Memory::ScanStats stats;
    const auto matches = Discrete::Memory::ScanForPointer(word, 4096u, &stats);
    CHECK(Contains(matches, &heap[300]));
    if (!Contains(matches, &heap[300]) || stats.readFailureBytes != 0) {
        std::printf("  scan for a heap word: %zu hits, %zu bytes unreadable, %zu of %zu regions, %zu on %zu stacks\n",
                    matches.size(), stats.readFailureBytes, stats.regionsScanned, stats.regionsTotal,
                    stats.regionsSkipStack, stats.threadStacks);
    }
    CHECK(!Contains(matches, where));
    CHECK(!RegionListed(where));
    CHECK(RegionListed(heap.data()));
    CHECK(!own.empty());
    heap[300] = 0u;
}

// Header-word look-alike nothing else in this process holds.
std::uintptr_t UniqueWord() {
    static std::uint64_t n = ::GetTickCount64() * 2654435761u + ::GetCurrentProcessId();
    n = n * 6364136223846793005ull + 1442695040888963407ull;
    return (static_cast<std::uintptr_t>(n) | (std::uintptr_t{1} << (sizeof(void*) * 8u - 2u))) &
           ~std::uintptr_t{7};
}

void Test_AR15_OwnMemoryIsNotScanned() {
    namespace OM = Discrete::OwnMemory;
    {
        // Every size class, and the blocks of their own.
        for (const std::size_t count : {1u, 20u, 200u, 2000u, 4000u, 100000u}) {
            const std::uintptr_t word = UniqueWord();
            OM::Vector<std::uintptr_t> v(count, word);
            CheckInvisible(v, &v[count - 1u], word);
        }
        const std::uintptr_t word = UniqueWord();
        OM::Map<std::uintptr_t, std::uintptr_t> m;
        m.emplace(word, 1u);
        CheckInvisible(m, &m.begin()->first, word);

        OM::Set<std::uintptr_t> set{word};
        CheckInvisible(set, &*set.begin(), word);

        // A copy stays inside; with a polymorphic allocator it would not.
        const OM::Vector<std::uintptr_t> src(64u, word);
        const OM::Vector<std::uintptr_t> copy = src;
        CheckInvisible(copy, &copy[5], word);

        struct Holder { std::uintptr_t header = 0; std::uintptr_t size() const { return 1u; } bool empty() const { return false; } };
        auto* leaked = OM::NewLeaked<Holder>();
        leaked->header = word;
        CheckInvisible(*leaked, &leaked->header, word);
    }
    {
        // A walk's memory, with the std::pmr containers.
        const std::uintptr_t word = UniqueWord();
        OM::Arena arena;
        std::pmr::vector<std::uintptr_t> v(&arena);
        std::pmr::unordered_map<std::uintptr_t, std::uintptr_t> m(&arena);
        for (std::size_t i = 0; i < 5000u; ++i) {
            v.push_back(word);
            m[i] = word;
        }
        CheckInvisible(v, &v[4000], word);
        CheckInvisible(m, &m.begin()->second, word);
    }
}

void Test_AR15_OwnMemoryRegistry() {
    namespace OM = Discrete::OwnMemory;
    const OM::Usage before = OM::GetUsage();
    const void* base = nullptr;
    {
        OM::Arena arena;
        CHECK(OM::GetUsage().blocks == before.blocks);   // nothing until first use

        void* small = arena.allocate(24u, 8u);
        CHECK(OM::GetUsage().blocks == before.blocks + 1u);
        MEMORY_BASIC_INFORMATION mbi{};
        ::VirtualQuery(small, &mbi, sizeof(mbi));
        base = mbi.AllocationBase;
        CHECK(OM::RegistrySnapshot().Owns(base));
        CHECK(!OM::RegistrySnapshot().Owns(static_cast<const char*>(base) + 4096));

        // Freed pieces are used again, by size class.
        arena.deallocate(small, 24u, 8u);
        CHECK(arena.allocate(32u, 8u) == small);
        CHECK(arena.allocate(32u, 8u) != small);
        for (std::size_t n = 1u; n <= 40000u; n = n * 3u / 2u + 1u) {
            void* p = arena.allocate(n, 16u);
            CHECK((reinterpret_cast<std::uintptr_t>(p) & 15u) == 0u);
            std::memset(p, 0xA5, n);
            arena.deallocate(p, n, 16u);
        }

        // A large request has a block of its own and gives it back when freed.
        const OM::Usage mid = OM::GetUsage();
        void* big = arena.allocate(3u * 1024u * 1024u, 16u);
        CHECK(OM::GetUsage().blocks == mid.blocks + 1u);
        arena.deallocate(big, 3u * 1024u * 1024u, 16u);
        CHECK(OM::GetUsage().blocks == mid.blocks && OM::GetUsage().bytes == mid.bytes);

        bool threw = false;
        try {
            (void)arena.allocate((std::numeric_limits<std::size_t>::max)() / 2u, 16u);
        } catch (const std::bad_alloc&) {
            threw = true;
        }
        CHECK(threw);
        CHECK(OM::GetUsage().blocks == mid.blocks);
    }
    // The arena's blocks left the registry with it.
    CHECK(OM::GetUsage().blocks == before.blocks && OM::GetUsage().bytes == before.bytes);
    CHECK(!OM::RegistrySnapshot().Owns(base));

    // Concurrent use next to region walks.
    std::atomic<bool> bad{false};
    std::vector<std::thread> threads;
    for (int t = 0; t < 4; ++t) {
        threads.emplace_back([&bad, t]() {
            for (int i = 0; i < 400; ++i) {
                OM::Vector<std::uintptr_t> v(static_cast<std::size_t>(i * 37 % 9000 + 1), static_cast<std::uintptr_t>(t + 1));
                if (v.front() != static_cast<std::uintptr_t>(t + 1) ||
                    v.back()  != static_cast<std::uintptr_t>(t + 1)) bad = true;
            }
        });
    }
    for (int i = 0; i < 5; ++i) (void)Discrete::Memory::EnumerateCommittedRegions();
    for (auto& t : threads) t.join();
    CHECK(!bad.load());
}

// A scan for the start of a region does not find the lists of regions it works from.
void Test_ScanOmitsItsRegionLists() {
    constexpr std::size_t kPage = 4096;
    // The one page in use of a reservation, so that a region starts exactly there.
    auto* reserved = static_cast<std::uint8_t*>(::VirtualAlloc(nullptr, 3 * kPage, MEM_RESERVE, PAGE_NOACCESS));
    CHECK(reserved != nullptr);
    if (reserved == nullptr) return;
    void* page = ::VirtualAlloc(reserved + kPage, kPage, MEM_COMMIT, PAGE_READWRITE);
    CHECK(page != nullptr && RegionListed(page));

    const Discrete::Memory::RegionListScope scope;
    const auto word = reinterpret_cast<std::uintptr_t>(page);
    // In 32 bits the address may also equal a number: the thread snapshot a scan takes leaves
    // the memory use of every process behind, in whole pages. An entry of a region list goes
    // on with the region's size or end. It is looked at while the scan still has its lists.
    const auto isANumber = [&](std::uintptr_t at) {
        std::uintptr_t next = 0;
        if (at == word || !Discrete::Memory::SafeReadBytes(reinterpret_cast<const void*>(at + sizeof(word)),
                                                           &next, sizeof(next))) return false;
        return next != kPage && next != word + kPage;
    };
    CHECK(Discrete::Memory::ScanForPointer(word, 4096u, nullptr, isANumber).empty());
    if (page != nullptr) {
        *static_cast<std::uintptr_t*>(page) = word;
        const auto matches = Discrete::Memory::ScanForPointer(word, 4096u, nullptr, isANumber);
        CHECK(matches.size() == 1u && matches.front() == page);
    }
    ::VirtualFree(reserved, 0, MEM_RELEASE);
}

// The stack of a thread that ends while a scan makes its lists is not scanned: the next worker
// of that scan may be given the same addresses.
void Test_ScanOmitsAStackThatIsGone() {
    std::atomic<const void*> onStack{nullptr};
    std::atomic<bool> end{false};
    std::thread thread([&] {
        volatile int here = 0;
        onStack = const_cast<const int*>(&here);
        while (!end) ::Sleep(1);
    });
    while (onStack == nullptr) ::Sleep(1);
    CHECK(RegionListed(onStack));   // while it runs, its stack is a region like any other

    const auto memory = Discrete::Memory::ListScanMemory([&] { end = true; thread.join(); });
    const auto* at = static_cast<const std::uint8_t*>(onStack.load());
    bool listed = false;
    for (const auto& r : memory.regions) listed = listed || (at >= r.base && at < r.base + r.size);
    CHECK(!listed || Discrete::Memory::IsReadable(at, 1));   // or something else is there by now
}

// A heap that gives back the first page of a region meanwhile does not take the rest off the list.
void Test_ScanKeepsWhatIsLeftOfARegion() {
    constexpr std::size_t kPage = 4096;
    auto* block = static_cast<std::uint8_t*>(::VirtualAlloc(nullptr, 8 * kPage, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    CHECK(block != nullptr);
    if (block == nullptr) return;
    const auto memory = Discrete::Memory::ListScanMemory([&] { ::VirtualFree(block, 2 * kPage, MEM_DECOMMIT); });
    const auto listed = [&](const std::uint8_t* at) {
        for (const auto& r : memory.regions) if (at >= r.base && at < r.base + r.size) return true;
        return false;
    };
    CHECK(!listed(block) && !listed(block + 2 * kPage - 1));
    CHECK(listed(block + 2 * kPage) && listed(block + 8 * kPage - 1));
    ::VirtualFree(block, 0, MEM_RELEASE);
}

// When the start of a region is gone, what follows can be the stack of a thread that came since.
void Test_ScanDropsAStackThatTookARegionsPlace() {
    constexpr std::size_t kPage = 4096;
    auto* block = static_cast<std::uint8_t*>(::VirtualAlloc(nullptr, 8 * kPage, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    CHECK(block != nullptr);
    if (block == nullptr) return;
    DWORD old = 0;
    const auto memory = Discrete::Memory::ListScanMemory([&] {
        ::VirtualFree(block, 2 * kPage, MEM_DECOMMIT);
        ::VirtualProtect(block + 2 * kPage, kPage, PAGE_READWRITE | PAGE_GUARD, &old);
    });
    bool listed = false;
    for (const auto& r : memory.regions) listed = listed || (block < r.base + r.size && r.base < block + 8 * kPage);
    CHECK(!listed);
    ::VirtualFree(block, 0, MEM_RELEASE);
}

// Every stack of a thread is known, on 64-bit Windows also the one a 32-bit thread makes its system calls on.
void Test_EveryThreadStackIsListed() {
    std::atomic<const std::uint8_t*> onStack{nullptr};
    std::atomic<const std::uint8_t*> teb{nullptr};
    std::atomic<bool> end{false};
    std::thread thread([&] {
        volatile std::uint8_t here = 0;
        teb = reinterpret_cast<const std::uint8_t*>(::NtCurrentTeb());
        onStack = const_cast<const std::uint8_t*>(&here);
        while (!end) ::Sleep(1);
    });
    while (onStack == nullptr) ::Sleep(1);
    std::vector<const std::uint8_t*> in{onStack.load()};
    BOOL wow64 = FALSE;
    ::IsWow64Process(::GetCurrentProcess(), &wow64);
    if (wow64) {
        std::uint64_t base = 0;   // StackBase of the 64-bit TEB
        CHECK(Discrete::Memory::SafeReadBytes(teb.load() - 0x2000 + 8, &base, sizeof(base)) && base != 0);
        in.push_back(reinterpret_cast<const std::uint8_t*>(static_cast<std::uintptr_t>(base)) - 1);
    }
    const auto ranges = Discrete::Memory::CollectThreadStackRanges();
    for (const std::uint8_t* at : in) {
        const auto r = std::find_if(ranges.begin(), ranges.end(), [&](const auto& x) { return at >= x.low && at < x.high; });
        CHECK(r != ranges.end());
        if (r == ranges.end()) continue;
        MEMORY_BASIC_INFORMATION top{}, below{};
        CHECK(::VirtualQuery(r->high - 1, &top, sizeof(top)) != 0 && top.State == MEM_COMMIT && top.Type == MEM_PRIVATE);
        // A stack grows into its own reservation: what is below is not ordinary memory in use.
        CHECK(::VirtualQuery(r->low - 1, &below, sizeof(below)) != 0);
        CHECK(below.State != MEM_COMMIT || (below.Protect & PAGE_GUARD) != 0 || below.AllocationBase != top.AllocationBase);
    }
    end = true;
    thread.join();
}

void Test_RegionListScope() {
    using namespace Discrete::Memory;
    constexpr std::size_t kPage = 4096;
    auto* pages = static_cast<std::uint8_t*>(::VirtualAlloc(nullptr, 3 * kPage, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE));
    CHECK(pages != nullptr);
    if (pages == nullptr) return;
    DWORD old = 0;
    CHECK(::VirtualProtect(pages + 2 * kPage, kPage, PAGE_NOACCESS, &old) != 0);
    pages[kPage - 1] = 7;
    const auto image = reinterpret_cast<std::uintptr_t>(::GetModuleHandleW(nullptr));
    const auto heap = reinterpret_cast<std::uintptr_t>(pages);

    auto check = [&](bool firstPageThere) {
        std::uint8_t two[2] = {};
        CHECK(SafeReadBytes(pages + kPage - 1, two, 2) == firstPageThere);
        CHECK(!firstPageThere || two[0] == 7);
        CHECK(SafeReadBytes(pages + kPage, two, 2));
        CHECK(!SafeReadBytes(pages + 2 * kPage, two, 2));
        CHECK(!SafeReadBytes(pages + 2 * kPage - 1, two, 2));   // into the page behind
        CHECK(!SafeReadBytesSeq(pages + 2 * kPage - 1, two, 2));
        CHECK(!SafeReadBytes(reinterpret_cast<const void*>(UINTPTR_MAX), two, 2));
        CHECK(PointsIntoLoadedFile(image + 0x10));
        CHECK(!PointsIntoLoadedFile(heap + kPage));
        CHECK(!PointsIntoLoadedFile(0x10));
    };
    check(true);
    CHECK(MayBeReadable(heap + 2 * kPage, 1));              // no list to ask
    {
        RegionListScope outer;
        CHECK(MayBeReadable(heap, 2 * kPage) && !MayBeReadable(heap + kPage, kPage + 1));
        CHECK(!MayBeReadable(UINTPTR_MAX - 8, 8) && !MayBeReadable(0x10, 8));
        check(true);
        { RegionListScope inner; check(true); }
        check(true);                                           // still the outer list
        CHECK(::VirtualFree(pages, kPage, MEM_DECOMMIT) != 0);  // gone after the list was made
        check(false);
        void* later = ::VirtualAlloc(nullptr, kPage, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE);
        std::uint8_t b = 1;
        CHECK(later != nullptr && SafeReadBytes(later, &b, 1) && b == 0);
        ::VirtualFree(later, 0, MEM_RELEASE);
    }
    check(false);
    ::VirtualFree(pages, 0, MEM_RELEASE);
}

void Test_BR14_SystemEnum() {
    using Discrete::ExportHelpers::IsSystemEnum;
    CHECK(IsSystemEnum("System", "Enum"));
    CHECK(!IsSystemEnum("Game", "Enum"));
    CHECK(!IsSystemEnum("", "Enum"));
    CHECK(!IsSystemEnum("System", "ValueType"));
}

// -------------------------------------------------------------- walk batches

// A class is found by what it is, never by a name another type may carry too.
void Test_MetadataTypeIdentity() {
    namespace M = Discrete::IL2CPP::Metadata;
    struct FakeParser {
        struct TypeDefView { std::int32_t index; std::string ns, name; std::uint32_t token; };
        struct ImageView { std::string name; std::int32_t typeStart; std::uint32_t typeCount; };
        std::vector<TypeDefView>  types;
        std::vector<std::int32_t> parents;
        std::vector<ImageView>    images;
        void Add(std::string ns, std::string name, std::uint32_t token, std::int32_t parent = -1) {
            types.push_back({static_cast<std::int32_t>(types.size()), std::move(ns), std::move(name), token});
            parents.push_back(parent);
        }
        std::uint32_t TypeDefinitionCount() const { return static_cast<std::uint32_t>(types.size()); }
        std::uint32_t ImageCount() const { return static_cast<std::uint32_t>(images.size()); }
        std::int32_t GetDeclaringTypeIndex(std::int32_t i) const { return parents[static_cast<std::size_t>(i)]; }
        std::optional<TypeDefView> GetTypeDefinition(std::int32_t i) const {
            if (i < 0 || static_cast<std::size_t>(i) >= types.size()) return std::nullopt;
            return types[static_cast<std::size_t>(i)];
        }
        std::optional<ImageView> GetImage(std::int32_t i) const { return images[static_cast<std::size_t>(i)]; }
    } p;
    p.Add("", "<Module>", 0x02000001);               // 0  A
    p.Add("", "State", 0x02000002);                  // 1  a global enum
    p.Add("Game", "Hero", 0x02000003);               // 2
    p.Add("", "State", 0x02000004, 2);               // 3  Hero/State
    p.Add("Game", "Foe", 0x02000005);                // 4
    p.Add("", "State", 0x02000006, 4);               // 5  Foe/State
    p.Add("Game", "Outer`1", 0x02000007);            // 6
    p.Add("", "State", 0x02000008, 6);               // 7  Outer`1/State
    p.Add("", "<Module>", 0x02000001);               // 8  B
    p.Add("Game", "Hero", 0x02000002);               // 9  the same full name in B
    p.Add("", "State", 0x02000003, 9);               // 10
    p.images = {{"A", 0, 8}, {"B.dll", 8, 3}};

    auto find = [&p](std::string image, std::uint32_t token, std::string ns, const std::string& path, bool chainKnown = true,
                     bool required = false) {
        M::TypeIdentity id;
        id.image = std::move(image);
        id.imageRequired = required;
        id.token = token;
        id.ns = std::move(ns);
        id.chain = M::TypeIdentity::SplitChain(path);
        id.chainKnown = chainKnown;
        return M::FindTypeDefinition(p, id);
    };
    auto at = [&](auto... a) { auto m = find(a...); return m.type ? m.type->index : m.ambiguous ? -2 : -1; };

    // Image + token, with and without the name of the file's extension.
    CHECK(at("A.dll", 0x02000004u, "", "State", false) == 3);
    CHECK(at("A", 0x02000006u, "", "State", false) == 5);
    CHECK(at("b.DLL", 0x02000003u, "", "State", false) == -1);     // an image name is case-sensitive
    CHECK(at("B", 0x02000003u, "", "State", false) == 10);
    CHECK(at("A", 0x02000003u, "", "State", false) == -1);         // another type's token: never a name match
    CHECK(at("A", 0x02000099u, "", "State", false) == -1);
    // Declaring chain inside the image.
    CHECK(at("A", 0u, "Game", "Hero/State") == 3);
    CHECK(at("A", 0u, "Game", "Foe/State") == 5);
    CHECK(at("A", 0u, "Game", "Outer`1/State") == 7);
    CHECK(at("A", 0u, "", "State") == 1);                          // the global one, not a nested one
    CHECK(at("B", 0u, "", "State") == -1);                         // B has a nested State only
    CHECK(at("A", 0u, "", "Hero/State") == -1);                    // the namespace is the outermost type's
    CHECK(at("A", 0u, "Game", "State") == -1);
    CHECK(at("A", 0u, "", "State", false) == -1);                  // nothing but a leaf name
    // No image known: the chain alone, and a tie is refused.
    CHECK(at("", 0u, "Game", "Foe/State") == 5);
    CHECK(at("", 0u, "Game", "Hero/State") == -2);
    CHECK(at("", 0x02000004u, "Game", "Hero/State") == -2);        // a token means nothing without its image
    CHECK(at("Nowhere", 0u, "Game", "Foe/State") == 5);
    CHECK(at("Nowhere", 0u, "Game", "Foe/State", true, true) == -1);
    // An image table that says nothing (metadata v24.0 / v24.1).
    p.images.clear();
    CHECK(at("A", 0x02000006u, "Game", "Foe/State") == 5);
    CHECK(at("A", 0x02000004u, "Game", "Hero/State") == -2);
    CHECK(at("A", 0x02000004u, "", "State", false) == -1);
    CHECK(at("A", 0u, "Game", "Foe/State", true, true) == 5);      // no image table to look "A" up in
    CHECK(at("A", 0u, "Game", "Hero/State", true, true) == -2);
    CHECK(at("A", 0u, "", "") == -1);
    // Ranges from a damaged table stay inside the rows.
    p.images = {{"A", 5, 0xFFFFFFFFu}, {"B", -3, 4}};
    CHECK(at("A", 0x02000003u, "", "State", false) == 10);
    CHECK(at("B", 0u, "", "State") == 1);
}

void Test_WalkInstancesBatch() {
    using namespace Discrete;
    using nlohmann::json;
    int calls = 0;
    auto echo = [&calls](const json& item) -> json {
        ++calls;
        if (item.value("boom", false)) throw std::runtime_error("bad item");
        return json{{"address", item.value("address", "")}, {"fields", json::array()}};
    };
    auto never = []() { return false; };
    std::int64_t clock = 0;
    auto now = [&clock]() { return clock; };

    // One result per item, in order, an item's own failure included.
    json args{{"items", json::array({json{{"address", "0x1"}}, json{{"boom", true}}, 7, json{{"address", "0x4"}}})}};
    json r = WalkBatch::Run(args, echo, never, never, now);
    CHECK(!r.contains("error") && !r.contains("stop"));
    CHECK(r["requested"] == 4 && r["count"] == 4 && r["results"].size() == 4);
    CHECK(r["results"][0]["address"] == "0x1" && r["results"][3]["address"] == "0x4");
    CHECK(r["results"][1]["error"] == "bad item");
    CHECK(r["results"][2].contains("error"));
    CHECK(calls == 3);

    // Malformed and oversized requests walk nothing.
    calls = 0;
    CHECK(WalkBatch::Run(json::object(), echo, never, never, now).contains("error"));
    CHECK(WalkBatch::Run(json{{"items", "x"}}, echo, never, never, now).contains("error"));
    CHECK(WalkBatch::Run(json::array(), echo, never, never, now).contains("error"));
    json many = json::array();
    for (std::size_t i = 0; i < WalkBatch::kMaxItems; ++i) many.push_back(json{{"address", "0x1"}});
    json full{{"items", many}};
    CHECK(WalkBatch::Run(full, echo, never, never, now)["count"] == WalkBatch::kMaxItems);
    calls = 0;
    full["items"].push_back(json::object());
    CHECK(WalkBatch::Run(full, echo, never, never, now).contains("error"));
    CHECK(calls == 0);
    CHECK(WalkBatch::Run(json{{"items", json::array()}}, echo, never, never, now)["count"] == 0);

    // The time bound: the first item always runs, so resending the rest ends.
    json three{{"items", json::array({json::object(), json::object(), json::object()})}, {"timeLimitMs", 100}};
    auto slow = [&](const json& item) { clock += 1000; return echo(item); };
    r = WalkBatch::Run(three, slow, never, never, now);
    CHECK(r["count"] == 1 && r["requested"] == 3 && r["stop"] == "time");

    // The reply bound.
    auto big = [](const json&) -> json { return json{{"blob", std::string(50000, 'x')}}; };
    json bytesArgs{{"items", json::array({1, 2, 3, 4})}, {"byteLimit", 1}};
    for (auto& i : bytesArgs["items"]) i = json::object();
    r = WalkBatch::Run(bytesArgs, big, never, never, now);
    CHECK(r["count"] == 2 && r["stop"] == "bytes");   // the bound itself is clamped to kMinBytes
    CHECK(r.dump().size() < 3u * 50000u);

    // Cancelled before anything, and half way; a latched fault stops the rest.
    calls = 0;
    r = WalkBatch::Run(three, echo, []() { return true; }, never, now);
    CHECK(r["count"] == 0 && r["stop"] == "cancelled" && calls == 0);
    r = WalkBatch::Run(three, echo, [&calls]() { return calls >= 2; }, never, now);
    CHECK(r["count"] == 2 && r["stop"] == "cancelled");
    calls = 0;
    r = WalkBatch::Run(three, echo, never, [&calls]() { return calls >= 1; }, now);
    CHECK(r["count"] == 1 && r["stop"] == "runtime_faulted");

    // The real token: a cancel reaches a batch that owns a scope, and no later one.
    {
        ScanCancel::ClientToken token(4242u);
        ScanCancel::ClientSlotGuard slot(token);
        auto polled = []() { return ScanCancel::IsCancelRequested(); };
        {
            ScanCancel::Scope scope;
            auto cancelling = [&](const json& item) {
                (void)ScanCancel::RequestCancelForOwner(4242u);
                return echo(item);
            };
            CHECK(WalkBatch::Run(three, cancelling, polled, never, now)["stop"] == "cancelled");
        }
        ScanCancel::Scope next;
        CHECK(!WalkBatch::Run(three, echo, polled, never, now).contains("stop"));
    }

    // Out of memory fails the request: the rest of the batch would hide it.
    bool threw = false;
    try {
        (void)WalkBatch::Run(three, [](const json&) -> json { throw std::bad_alloc(); }, never, never, now);
    } catch (const std::bad_alloc&) {
        threw = true;
    }
    CHECK(threw);

    // Hostile bounds are clamped, not trusted.
    CHECK(WalkBatch::BoundArg(json{{"k", 18446744073709551615ull}}, "k", 5, 1, 9) == 9);
    CHECK(WalkBatch::BoundArg(json{{"k", -7}}, "k", 5, 1, 9) == 1);
    CHECK(WalkBatch::BoundArg(json{{"k", "9"}}, "k", 5, 1, 9) == 5);
    CHECK(WalkBatch::BoundArg(json{{"k", 2.5}}, "k", 5, 1, 9) == 5);
}

}  // namespace

void RunRuntimeCoreTests(std::atomic<int>& checks, std::atomic<int>& failures) {
    Test_BR1_ChainedUnwindFragments();
    Test_BR2_MemberRefRows();
    Test_NextMethodAddress();
    Test_DictionaryFields();
    Test_DictionaryKeyLabel();
    Test_SnapshotCutReason();
    Test_BR3_ThreadStaticReread();
    Test_BR4_BR7_DynamicKlassMemo();
    Test_BR5_OpenGenericGuard();
    Test_MetadataUsageTokens();
    Test_EmptyStaticXref();
    Test_BR6_RuntimeFaultGateOverHandlerTable();
    Test_BR8_NullableAndPointerRoutes();
    Test_BR10_PagedSweep();
    Test_BR12_LongKlassNames();
    Test_BR13_PublishOnce();
    Test_ScanOmitsItsRegionLists();
    Test_ScanOmitsAStackThatIsGone();
    Test_ScanKeepsWhatIsLeftOfARegion();
    Test_ScanDropsAStackThatTookARegionsPlace();
    Test_EveryThreadStackIsListed();
    Test_RegionListScope();
    Test_BR14_SystemEnum();
    Test_AR15_OwnMemoryIsNotScanned();
    Test_AR15_OwnMemoryRegistry();
    Test_MetadataTypeIdentity();
    Test_WalkInstancesBatch();
    checks   += g_checks;
    failures += g_failures;
}
