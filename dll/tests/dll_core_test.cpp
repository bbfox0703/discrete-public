// dll_core_test.cpp — offline C++ self-tests for the Discrete DLL core.
//
// Built and executed on BOTH x64 and x86 (under WOW64) by `build.cmd test` and
// `build.cmd publish`. Zero external test-framework dependencies; exits 0 when
// every check passes and 1 on the first failure (or summary failure).
//
// Areas covered (examples):
//   * NormalizeFieldOffset ([ThreadStatic] SIZE_MAX / uint32 max / negative / normal)
//   * PlanArraySlots (stride, pointer slots and decode type of an array's elements)
//   * DecodeIl2CppFieldDefaultByTag & ClrTypeNameToIl2CppTag (v24/v27 raw LE + v29+ compressed I4/U4)
//   * ScanForValue / ScanForString non-noexcept + RunWorkerPool spawn-failure & worker-exception safety
//     + live ScanForValue / ScanForString over VirtualAlloc RW pages
//   * CanBeIl2CppObjectHeader, HeapSections, the group-scan leaf rule, ScanForPointer's reject and skipDenormals
//   * ManagedString: a String object told by its header, the fields of a String slot, the text limit of a reply
//   * MonoVtableFilter x86 4-mod-8 IMT-prefixed vtable acceptance vs x64 8-byte alignment

#include "AddressBounds.h"
#include "AobPattern.h"
#include "CallReturnValue.h"
#include "ExportHelpers.h"
#include "FieldXrefHelpers.h"
#include "GroupCandidates.h"
#include "GroupProbeRule.h"
#include "GroupScanSession.h"
#include "GroupSlotProbes.h"
#include "HeapSections.h"
#include "LateImages.h"
#include "Logger.h"
#include "MainThreadDispatcher.h"
#include "ManagedLayout.h"
#include "ManagedString.h"
#include "Memory.h"
#include "../il2cpp/ClassTreeList.h"
#include "../il2cpp/MetadataLoadGate.h"
#include "../proxy/HostFilter.h"
#include "MethodInvokeValidation.h"
#include "MethodSignatureFormat.h"
#include "MethodTokenIndex.h"
#include "ModuleLifecycle.h"
#include "MonoResolver.h"
#include "MonoVtableFilter.h"
#include "ParallelScanDriver.h"
#include "PipeLineBuffer.h"
#include "PipeSecurity.h"
#include "RefineRange.h"
#include "InstanceClassCheck.h"
#include "RefreshingNameMap.h"
#include "ReuseCache.h"
#include "foreground_hook_test.h"
#include "il2cpp_runtime_test.h"
#include "mono_compile_test.h"
#include "RuntimeHealth.h"
#include "SafeChunkRead.h"
#include "ScanCancel.h"
#include "SehFilter.h"
#include "SnapshotSession.h"
#include "ThrottledRetry.h"
#include "ValueRefine.h"
#include "ValueScanSession.h"
#include "runtime_core_test.h"

#include <windows.h>

#include <algorithm>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <limits>
#include <new>
#include <set>
#include <stdexcept>
#include <string>
#include <string_view>
#include <system_error>
#include <thread>
#include <type_traits>
#include <vector>

#include <nlohmann/json.hpp>

#include "pipe_server_test.h"

namespace {
std::atomic<int> g_checks{0};
std::atomic<int> g_failures{0};
}  // namespace

void CheckImpl(bool cond, const char* expr, const char* file, int line) {
    ++g_checks;
    if (!cond) {
        ++g_failures;
        std::fprintf(stderr, "FAIL %s:%d: %s\n", file, line, expr);
    }
}

namespace {

// ============================================================================
// Field offset normalization ([ThreadStatic] SIZE_MAX -> -1)
// ============================================================================
void Test_CH1_NormalizeFieldOffset() {
    using Discrete::ExportHelpers::NormalizeFieldOffset;

    // Normal offsets stay intact across signed and unsigned types.
    CHECK(NormalizeFieldOffset(std::size_t{0}) == 0);
    CHECK(NormalizeFieldOffset(std::size_t{8}) == 8);
    CHECK(NormalizeFieldOffset(std::size_t{0x1C0}) == 0x1C0);
    CHECK(NormalizeFieldOffset(std::size_t{0x7FFFFFFFu}) == 0x7FFFFFFFLL);
    CHECK(NormalizeFieldOffset(0) == 0);
    CHECK(NormalizeFieldOffset(24) == 24);
    CHECK(NormalizeFieldOffset(INT32_MAX) == INT32_MAX);

    // Unsigned [ThreadStatic] sentinels normalize to -1 on both x64 and x86.
    CHECK(NormalizeFieldOffset(static_cast<std::size_t>(-1)) == -1);
    CHECK(NormalizeFieldOffset(static_cast<std::size_t>(0xFFFFFFFFu)) == -1);
    CHECK(NormalizeFieldOffset(static_cast<std::size_t>(0x80000000u)) == -1);
    CHECK(NormalizeFieldOffset(std::uint64_t{0xFFFFFFFFFFFFFFFFULL}) == -1);
    CHECK(NormalizeFieldOffset(std::uint64_t{0x00000000FFFFFFFFULL}) == -1);
    CHECK(NormalizeFieldOffset(std::uint64_t{0x0000000100000000ULL}) == -1);

    // Signed negative or oversized values normalize to -1.
    CHECK(NormalizeFieldOffset(-1) == -1);
    CHECK(NormalizeFieldOffset(-16) == -1);
    CHECK(NormalizeFieldOffset(INT32_MIN) == -1);
    CHECK(NormalizeFieldOffset(std::int64_t{-1}) == -1);
    CHECK(NormalizeFieldOffset(std::int64_t{0x80000000LL}) == -1);
}

// ============================================================================
// walkArray element layout (reference types never take class_value_size)
// ============================================================================
void Test_FieldShape() {
    using Discrete::ExportHelpers::AddFieldShape;
    using Discrete::ExportHelpers::PlausibleValueSize;
    struct Field {
        std::string typeName, underlyingTypeName;
        std::uint32_t flags = 0;
        bool isEnum = false, isValueType = false;
        std::size_t valueSize = 0;
        std::string enumAssembly, enumNs, enumName;
    };
    auto shape = [](Field f) { nlohmann::json j = nlohmann::json::object(); AddFieldShape(j, f); return j; };

    CHECK(shape({"UnityEngine.KeyCode", "System.Int32", 0, true, true, 4}) ==
          (nlohmann::json{{"is_enum", true}, {"is_value_type", true}, {"underlying_type", "System.Int32"}, {"value_size", 4}}));
    CHECK(shape({"Game.Hero.State", "System.Int32", 0, true, true, 4, "Asm", "Game", "Hero/State"})["enum_class"] ==
          (nlohmann::json{{"assembly", "Asm"}, {"namespace", "Game"}, {"name", "Hero/State"}}));
    CHECK(shape({"Game.State[]", "", 0, false, false, 0, "Asm", "Game", "State"}) ==
          (nlohmann::json{{"enum_class", {{"assembly", "Asm"}, {"namespace", "Game"}, {"name", "State"}}}}));
    CHECK(shape({"Game.Packed", "", 0, false, true, 5}) ==
          (nlohmann::json{{"is_value_type", true}, {"value_size", 5}}));
    CHECK(shape({"Game.Open", "", 0, false, true, 0}) == (nlohmann::json{{"is_value_type", true}}));
    CHECK(shape({"UnityEngine.Transform", "", 0, false, false, 0}).empty());   // a reference
    CHECK(shape({"System.Int32", "", 0, false, true, 4}).empty());             // its name says it
    CHECK(shape({"Game.Kind", "System.Int32", 0x10, true, true, 4}).empty());  // an enum constant

    CHECK(PlausibleValueSize(0) == 0);
    CHECK(PlausibleValueSize(-16) == 0);
    CHECK(PlausibleValueSize(1) == 1);
    CHECK(PlausibleValueSize(1 << 20) == (std::size_t{1} << 20));
    CHECK(PlausibleValueSize((1 << 20) + 1) == 0);
}

void Test_Il2CppObjectHeaderRule() {
    constexpr std::uintptr_t kAddr = 0x10000;
    constexpr std::uint64_t  kKlass = 0x30000, kInImage = 0x7FF600001000ull;
    auto can = [&](std::uintptr_t addr, std::uint64_t monitor) {
        return Discrete::AddressBounds::CanBeIl2CppObjectHeader(
            addr, monitor, [](std::uintptr_t a) { return a == 0x50000; },
            [&](std::uintptr_t w) { return w == kKlass; },
            [&](std::uintptr_t w) { return w == static_cast<std::uintptr_t>(kInImage); });
    };
    CHECK(can(kAddr, 0));                          // no monitor
    CHECK(can(kAddr, 0x1A2B3C4D50ull));            // a monitor in private memory
    CHECK(can(kAddr, 5));                          // lock state packed into the word
    CHECK(!can(kAddr + 8, 0));                     // between two granules
    CHECK(!can(0x50000, 0));                       // inside a class struct
    CHECK(!can(kAddr, kKlass));                    // two classes in a row: a table
    CHECK(!can(kAddr, 0x0400012300000018ull));     // a field's offset and token
    if constexpr (sizeof(void*) == 8) CHECK(!can(kAddr, kInImage));
}

void Test_HeapSections() {
    Discrete::HeapSections s;
    CHECK(s.Empty() && !s.Contains(0));
    s.Add(0x50000, 0x1000);
    s.Add(0x10000, 0x20);          // an object, and the rest of its block
    s.Add(0x10020, 0xFE0);
    s.Add(0x11010, 0x1000);        // a few bytes off: both pages it touches belong to it
    s.Add(0x20000, 0);
    s.Add(UINTPTR_MAX - 0xFFF, 0x2000);
    s.Seal();
    CHECK(s.Count() == 2 && s.Bytes() == 0x4000);
    CHECK(!s.Contains(0xFFFF) && s.Contains(0x10000) && s.Contains(0x12FFF) && !s.Contains(0x13000));
    CHECK(!s.Contains(0x20000));
    CHECK(s.Contains(0x50000) && s.Contains(0x50FFF) && !s.Contains(0x51000) && !s.Contains(UINTPTR_MAX));
}

void Test_MonoObjectHeaderRule() {
    using namespace Discrete::Mono;
    constexpr std::uintptr_t kPtr = sizeof(void*), kAddr = 0x40000, kVtable = 0x30000;
    const MonoObjectLayout bdwgc = MonoObjectLayout::Of(true), legacy = MonoObjectLayout::Of(false);
    std::uintptr_t inClass = 0;      // a pointer the class struct holds
    bool readable = true;
    auto can = [&](std::uintptr_t addr, std::uintptr_t sync, const MonoObjectLayout& layout) {
        return CanBeMonoObjectHeader(addr, sync, layout, [&](std::uintptr_t w) { return w == kVtable; },
            [&](std::uintptr_t (&head)[kMonoClassHeadWords]) {
                std::fill(std::begin(head), std::end(head), std::uintptr_t{0});
                head[26] = inClass;
                return readable;
            });
    };
    for (const MonoObjectLayout& layout : {bdwgc, legacy}) {
        inClass = 0;
        CHECK(can(kAddr, 0, layout));
        CHECK(can(kAddr, 0x1234, layout));                 // a lock held by a thread
        CHECK(!can(kAddr + 4, 0, layout));
        CHECK(!can(kAddr, kVtable, layout));               // two vtables in a row: a table
        inClass = kAddr - kPtr;                            // MonoClassRuntimeInfo, first domain
        CHECK(!can(kAddr, 0, layout));
        inClass = kAddr - 2 * kPtr;                        // and the second
        CHECK(!can(kAddr, 0, layout));
        inClass = kAddr;
        CHECK(can(kAddr, 0, layout));
        inClass = kAddr - 16 * kPtr;
        CHECK(can(kAddr, 0, layout));
        inClass = kAddr - kPtr;
        readable = false;                                  // nothing speaks against it
        CHECK(can(kAddr, 0, layout));
        readable = true;
    }
    inClass = 0;
    CHECK(can(kAddr + 8, 0, legacy));
    CHECK(can(kAddr + 8, 0, bdwgc) == (kPtr == 4));        // granules of two pointers
    if constexpr (sizeof(void*) == 8) {
        const auto plain = static_cast<std::uintptr_t>(0x1DBF63D00F0ull);
        CHECK(!can(kAddr, plain, bdwgc));                  // a bare pointer is no lock word
        CHECK(can(kAddr, plain | 2u, bdwgc));              // an inflated lock is
        CHECK(can(kAddr, plain, legacy));                  // there it is the monitor
        CHECK(!can(kAddr, static_cast<std::uintptr_t>(0x48FFFFFF60858B48ull), legacy));
    }
}

void Test_GroupProbeRule() {
    using namespace Discrete::GroupScan;
    using DT = Discrete::Memory::ValueDataType;
    DT leaf = DT::Double;
    const std::uint8_t seven[8] = {7};
    const std::uint8_t ones[8] = {0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF};
    CHECK(ProbeReadsScalar(DT::Int32, seven, "System.Int32", leaf) && leaf == DT::Int32);
    CHECK(ProbeReadsScalar(DT::Int32, seven, "System.UInt32", leaf) && leaf == DT::UInt32);
    CHECK(ProbeReadsScalar(DT::UInt8, seven, "System.Boolean", leaf) && leaf == DT::UInt8);
    CHECK(ProbeReadsScalar(DT::Float, seven, "System.Single", leaf) && leaf == DT::Float);
    CHECK(!ProbeReadsScalar(DT::Int16, seven, "System.Int32", leaf));    // the low half
    CHECK(!ProbeReadsScalar(DT::Float, seven, "System.Int32", leaf));    // the bits of an integer
    CHECK(!ProbeReadsScalar(DT::Int64, seven, "System.Double", leaf));
    CHECK(!ProbeReadsScalar(DT::Int64, seven, "System.IntPtr", leaf));
    CHECK(!ProbeReadsScalar(DT::Int32, seven, "", leaf));

    // -1 is not the 4294967295 an unsigned field holds, nor 36864 the -28672 of a signed one.
    const std::uint8_t high[8] = {0x00, 0x90};
    CHECK(ProbeReadsScalar(DT::Int32, ones, "System.Int32", leaf));
    CHECK(!ProbeReadsScalar(DT::Int32, ones, "System.UInt32", leaf));
    CHECK(!ProbeReadsScalar(DT::Int16, ones, "System.Char", leaf));
    CHECK(ProbeReadsScalar(DT::UInt16, high, "System.UInt16", leaf));
    CHECK(!ProbeReadsScalar(DT::UInt16, high, "System.Int16", leaf));
    CHECK(ProbeReadsScalar(DT::Float, ones, "System.Single", leaf));

    // A number read at any other size, or as the other kind, is never the field's.
    const struct { DT width; const char* name; } scalars[] = {
        {DT::Int8, "System.SByte"},   {DT::UInt8, "System.Byte"},    {DT::UInt8, "System.Boolean"},
        {DT::Int16, "System.Int16"},  {DT::UInt16, "System.UInt16"}, {DT::UInt16, "System.Char"},
        {DT::Int32, "System.Int32"},  {DT::UInt32, "System.UInt32"}, {DT::Float, "System.Single"},
        {DT::Int64, "System.Int64"},  {DT::UInt64, "System.UInt64"}, {DT::Double, "System.Double"},
    };
    for (const auto& probe : scalars) {
        for (const auto& field : scalars) {
            const bool alike = Discrete::Memory::ValueDataTypeSize(probe.width) ==
                                   Discrete::Memory::ValueDataTypeSize(field.width) &&
                               IsFloatWidth(probe.width) == IsFloatWidth(field.width);
            CHECK(ProbeReadsScalar(probe.width, seven, field.name, leaf) == alike && leaf == field.width);
        }
    }

    // Overlapping members: one that fits is enough.
    CHECK(ProbeReadsAnyScalar(DT::Float, seven, {"System.Int32", "System.Single"}, leaf) && leaf == DT::Float);
    CHECK(!ProbeReadsAnyScalar(DT::Int64, seven, {"System.Int32", "System.Single"}, leaf));
    CHECK(!ProbeReadsAnyScalar(DT::Int32, seven, {}, leaf));

    using Discrete::Memory::ValueScanType;
    auto req = [](DT t, auto lo, auto hi, ValueScanType type) {
        Discrete::Memory::ValueScanRequest r{};
        r.dataType = t;
        r.scanType = type;
        std::memcpy(r.lo, &lo, sizeof(lo));
        std::memcpy(r.hi, &hi, sizeof(hi));
        return r;
    };
    const auto exact = ValueScanType::Exact, range = ValueScanType::Range;
    CHECK(SameProbe(req(DT::Int32, 7, 0, exact), req(DT::UInt32, 7u, 9u, exact)));
    CHECK(!SameProbe(req(DT::Int32, 7, 0, exact), req(DT::Int32, 8, 0, exact)));
    CHECK(!SameProbe(req(DT::Int32, 7, 0, exact), req(DT::Int64, 7ll, 0ll, exact)));
    CHECK(!SameProbe(req(DT::Int32, 0, 0, exact), req(DT::Float, 0.0f, 0.0f, exact)));
    CHECK(SameProbe(req(DT::Int32, 1, 9, range), req(DT::UInt32, 1u, 9u, range)));
    CHECK(!SameProbe(req(DT::Int32, 1, 9, range), req(DT::UInt32, 1u, 8u, range)));
    CHECK(!SameProbe(req(DT::Int32, 1, 9, range), req(DT::Int32, 1, 9, exact)));
}

void Test_ScanRejectAndDenormals() {
    using namespace Discrete::Memory;
    auto* page = static_cast<std::uint8_t*>(
        ::VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    CHECK(page != nullptr);
    if (page == nullptr) return;
    const auto at = reinterpret_cast<std::uintptr_t>(page);
    auto onPage = [&](std::uintptr_t a) { return a >= at && a < at + 4096; };

    // Refused hits leave the whole limit to the one that counts, which lies behind them.
    const auto sentinel = static_cast<std::uintptr_t>(sizeof(void*) == 8 ? 0x1F3D5B7982A4C6E0ull : 0x1F3D5B78u);
    for (int i = 0; i < 100; ++i) std::memcpy(page + i * sizeof(void*), &sentinel, sizeof(sentinel));
    const std::uintptr_t wanted = at + 99 * sizeof(void*);
    ScanStats stats;
    const auto hits = ScanForPointer(sentinel, 4, &stats,
                                     [&](std::uintptr_t a) { return a != wanted; }, true);
    CHECK(hits.size() == 1 && reinterpret_cast<std::uintptr_t>(hits[0]) == wanted);
    CHECK(stats.excludedMatches >= 99);

    std::memset(page, 0x7F, 4096);
    const std::uint32_t smallInt = 0x00012345;   // a denormal when read as a float
    const float zero = 0.0f, near0 = 0.25f;
    std::memcpy(page + 64, &smallInt, 4);
    std::memcpy(page + 128, &zero, 4);
    std::memcpy(page + 192, &near0, 4);
    ValueScanRequest req{};
    req.dataType  = ValueDataType::Float;
    req.scanType  = ValueScanType::Exact;
    req.tolerance = 0.5;
    req.limit     = std::size_t{1} << 26;
    SetScanValueLo(req, 0.0f);
    for (const bool skip : {false, true}) {
        req.skipDenormals = skip;
        std::set<std::uintptr_t> found;
        for (const auto& h : ScanForValue(req, nullptr)) {
            const auto a = reinterpret_cast<std::uintptr_t>(h.addr);
            if (onPage(a)) found.insert(a - at);
        }
        CHECK(found == (skip ? std::set<std::uintptr_t>{128, 192} : std::set<std::uintptr_t>{64, 128, 192}));
    }
    ::VirtualFree(page, 0, MEM_RELEASE);
}

// What a value scan and its sessions keep of the value is not found by a later scan, nor by
// the one still running, whether it is held or already freed.
void Test_ValueScanDoesNotFindItsOwnHits() {
    using namespace Discrete::Memory;
    namespace VS = Discrete::ValueScan;
    namespace GS = Discrete::GroupScan;
    constexpr std::size_t kMiB = 1024u * 1024u, kSize = 4u * kMiB;
    auto* mem = static_cast<std::uint8_t*>(
        ::VirtualAlloc(nullptr, kSize, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    CHECK(mem != nullptr);
    if (mem == nullptr) return;
    std::memset(mem, 0xFF, kSize);
    // Many in the first block of work and few in the others: long and short hit lists.
    constexpr std::int32_t kValue = 0x5A3C71E9;
    std::vector<const void*> real;
    for (std::size_t at = 64; at < kSize; at += at < kMiB ? 64u : 16384u) {
        std::memcpy(mem + at, &kValue, sizeof(kValue));
        real.push_back(mem + at);
    }

    ValueScanRequest narrow{};
    narrow.dataType = ValueDataType::Int32;
    narrow.limit    = std::size_t{1} << 20;
    SetScanValueLo(narrow, kValue);
    // No real match: the word behind each one is not 0. A kept value is padded with zeros.
    ValueScanRequest wide{};
    wide.dataType = ValueDataType::Int64;
    wide.limit    = narrow.limit;
    SetScanValueLo(wide, static_cast<std::int64_t>(kValue));
    StringScanRequest text{};
    text.encoding = StringEncoding::Ascii;
    text.limit    = narrow.limit;
    // The needle is on the heap. The byte in front keeps its copy of the value off the grid
    // of the value scans.
    text.needle.assign(1u + sizeof(kValue), 0xFF);
    std::memcpy(text.needle.data() + 1, &kValue, sizeof(kValue));

    const auto scan = [&](const char* when) {
        auto hits = ScanForValue(narrow);
        const bool exact = std::equal(hits.begin(), hits.end(), real.begin(), real.end(),
                                      [](const ValueScanCandidate& h, const void* a) { return h.addr == a; });
        const std::size_t wideHits = ScanForValue(wide).size();
        // One more than the matches: the request's own needle.
        const std::size_t textHits = ScanForString(text).size();
        CHECK(exact);
        CHECK(wideHits == 0u);
        CHECK(textHits == real.size() + 1u);
        if (!exact || wideHits != 0u || textHits != real.size() + 1u) {
            std::printf("  own hits, %s: %zu matches, found %zu as Int32, %zu as Int64, %zu as text\n",
                        when, real.size(), hits.size(), wideHits, textHits);
        }
        return hits;
    };

    {
        std::vector<decltype(ScanForValue(narrow))> held;
        for (int i = 0; i < 6; ++i) {
            auto hits = scan("repeated");
            if (i % 2 == 0) held.push_back(std::move(hits));
        }
    }
    auto& values = VS::SessionManager::Instance();
    auto& groups = GS::SessionManager::Instance();
    {
        decltype(VS::Session::candidates) single(300);
        for (auto& c : single) std::memcpy(c.prevValue, &kValue, sizeof(kValue));
        decltype(GS::Session::candidates) grouped(300);
        for (auto& c : grouped) {
            c.leaves.resize(2);
            for (auto& leaf : c.leaves) std::memcpy(leaf.prevValue, &kValue, sizeof(kValue));
        }
        values.Begin(ValueDataType::Int32, std::move(single));
        groups.Begin(std::vector<GS::SlotSpec>(2), std::move(grouped));
    }
    scan("sessions open");
    values.DropAll();
    groups.DropAll();
    scan("sessions closed");
    ::VirtualFree(mem, 0, MEM_RELEASE);
}

// A page that goes away while a scan runs costs that page and nothing around it.
void Test_ScanGoesOnPastALostPage() {
    using namespace Discrete::Memory;
    constexpr std::size_t kPage = 4096, kSize = 64 * kPage;
    auto* mem = static_cast<std::uint8_t*>(
        ::VirtualAlloc(nullptr, kSize, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    CHECK(mem != nullptr);
    if (mem == nullptr) return;
    // One wanted word before the lost page, one right behind it, one windows later.
    std::uint8_t* const lost = mem + 20 * kPage;
    const std::size_t wanted[] = {0, 20 * kPage - 8, 21 * kPage, 60 * kPage + 8};
    const auto word = static_cast<std::uintptr_t>(sizeof(void*) == 8 ? 0x2E4C6A8193B5D7F0ull : 0x2E4C6A80u);
    for (const std::size_t at : wanted) std::memcpy(mem + at, &word, sizeof(word));

    const auto found = [&](const auto& hits, auto addressOf) {
        std::set<std::size_t> out;
        for (const auto& h : hits) {
            const auto* a = static_cast<const std::uint8_t*>(addressOf(h));
            if (a >= mem && a < mem + kSize) out.insert(static_cast<std::size_t>(a - mem));
        }
        return out;
    };
    const std::set<std::size_t> all(std::begin(wanted), std::end(wanted));

    DWORD old = 0;
    ScanStats stats;
    const auto pointers = ScanForPointer(word, 1000, &stats, [&](std::uintptr_t a) {
        if (a == reinterpret_cast<std::uintptr_t>(mem)) ::VirtualProtect(lost, kPage, PAGE_NOACCESS, &old);
        return false;
    });
    CHECK(old == PAGE_READWRITE);
    CHECK(found(pointers, [](const void* p) { return p; }) == all);
    CHECK(stats.readFailureBytes >= kPage);
    ::VirtualProtect(lost, kPage, PAGE_READWRITE, &old);

    // The other two scanners have no callback to do it from: another thread takes the
    // page away and gives it back all the time.
    std::atomic<bool> stop{false};
    std::thread flip([&] {
        DWORD was = 0;
        while (!stop) {
            ::VirtualProtect(lost, kPage, PAGE_NOACCESS, &was);
            ::VirtualProtect(lost, kPage, PAGE_READWRITE, &was);
        }
    });
    ValueScanRequest value{};
    value.dataType = sizeof(void*) == 8 ? ValueDataType::UInt64 : ValueDataType::UInt32;
    SetScanValueLo(value, word);
    StringScanRequest text{};
    text.encoding = StringEncoding::Ascii;
    text.needle.resize(sizeof(word));
    std::memcpy(text.needle.data(), &word, sizeof(word));
    value.limit = text.limit = 1000;
    int missedValues = 0, missedTexts = 0;
    std::size_t mostValues = 0, mostTexts = 0;
    for (int i = 0; i < 40; ++i) {
        const auto hits = ScanForString(text);
        mostTexts = std::max(mostTexts, hits.size());
        missedTexts += found(hits, [](const auto& c) { return c.addr; }) != all;
        const auto values = ScanForValue(value);
        mostValues = std::max(mostValues, values.size());
        missedValues += found(values, [](const auto& c) { return c.addr; }) != all;
    }
    stop = true;
    flip.join();
    CHECK(missedValues == 0);
    CHECK(missedTexts == 0);
    if (missedValues + missedTexts != 0) {
        std::printf("  lost page: incomplete %d value scans (up to %zu hits), %d text scans (up to %zu)\n",
                    missedValues, mostValues, missedTexts, mostTexts);
    }
    ::VirtualFree(mem, 0, MEM_RELEASE);
}

void Test_CH2_PlanArraySlots() {
    using Discrete::ExportHelpers::ArrayElementClass;
    using Discrete::ExportHelpers::PlanArraySlots;
    auto cls = [](const char* ns, const char* name, bool vt, std::size_t size,
                  const char* underlying = "") {
        ArrayElementClass e;
        e.ns = ns; e.name = name; e.isValueType = vt; e.valueSize = size;
        e.isEnum = *underlying != '\0'; e.underlyingTypeName = underlying;
        return e;
    };

    // A reference is a pointer slot whatever stride or struct name the caller gives.
    const auto user = cls("Game", "UserClass", false, 0);
    for (std::size_t ptr : {std::size_t{8}, std::size_t{4}}) {
        for (const char* type : {"", "Game.UserClass", "UnityEngine.Vector3"}) {
            const auto p = PlanArraySlots(type, &user, "runtime", 64, ptr);
            CHECK(p.isPointer && p.elemSize == ptr && p.decodeType.empty());
            CHECK(std::string(p.source) == "runtime");
        }
    }

    // A string is a pointer slot that is read as text, whether the array or the caller says so.
    const auto text = cls("System", "String", false, 0);
    for (std::size_t ptr : {std::size_t{8}, std::size_t{4}}) {
        auto p = PlanArraySlots("", &text, "runtime", 64, ptr);
        CHECK(p.isPointer && p.elemSize == ptr && p.decodeType == "System.String");
        CHECK(std::string(p.source) == "runtime");
        p = PlanArraySlots("System.String", nullptr, "", 64, ptr);
        CHECK(p.isPointer && p.elemSize == ptr && p.decodeType == "System.String");
        CHECK(std::string(p.source) == "name");
    }
    CHECK(PlanArraySlots("System.IntPtr", &text, "runtime", 0, 8).decodeType == "System.IntPtr");
    CHECK(PlanArraySlots("System.String", &user, "runtime", 0, 8).decodeType.empty());
    const auto object = cls("System", "Object", false, 0);
    CHECK(PlanArraySlots("System.String", &object, "runtime", 0, 8).decodeType.empty());

    // An enum is read as its own integer type, at that type's width.
    const auto tiny = cls("UnityEngine", "Tiny", true, 1, "System.Byte");
    auto e = PlanArraySlots("UnityEngine.Tiny", &tiny, "runtime", 0, 8);
    CHECK(!e.isPointer && e.elemSize == 1 && e.decodeType == "System.Byte");
    const auto unsized = cls("Game", "Kind", true, 0, "System.Int16");
    CHECK(PlanArraySlots("", &unsized, "class", 0, 8).elemSize == 2);

    // Structs: a known one decodes, any other is raw bytes at its real stride, one
    // wider than the per-element dump included.
    const auto vec = cls("UnityEngine", "Vector3", true, 12);
    e = PlanArraySlots("", &vec, "runtime", 0, 8);
    CHECK(!e.isPointer && e.elemSize == 12 && e.decodeType == "UnityEngine.Vector3");
    const auto wide = cls("Game", "Wide", true, 5000);
    e = PlanArraySlots("Game.Wide", &wide, "runtime", 8, 8);
    CHECK(!e.isPointer && e.elemSize == 5000 && e.decodeType.empty());

    // A primitive the caller names reads the slots when it has their width.
    const auto i32 = cls("System", "Int32", true, 4);
    CHECK(PlanArraySlots("System.Single", &i32, "runtime", 0, 8).decodeType == "System.Single");
    CHECK(PlanArraySlots("System.Int64", &i32, "runtime", 0, 8).decodeType == "System.Int32");
    CHECK(PlanArraySlots("System.IntPtr", &user, "runtime", 0, 8).decodeType == "System.IntPtr");

    // No class: the name, then the stride, then pointer slots marked as a guess.
    e = PlanArraySlots("System.Int32", nullptr, "", 24, 8);
    CHECK(!e.isPointer && e.elemSize == 4 && std::string(e.source) == "name");
    e = PlanArraySlots("UnityEngine.Vector3", nullptr, "", 0, 8);
    CHECK(!e.isPointer && e.elemSize == 12 && std::string(e.source) == "name");
    e = PlanArraySlots("Game.Foreign", nullptr, "", 24, 8);
    CHECK(!e.isPointer && e.elemSize == 24 && e.decodeType.empty() && std::string(e.source) == "caller");
    e = PlanArraySlots("Game.Foreign", nullptr, "", 0, 4);
    CHECK(e.isPointer && e.elemSize == 4 && std::string(e.source) == "assumed");
    // A value type of unknown size is not a pointer slot the runtime vouched for.
    const auto opaque = cls("Game", "Opaque", true, 0);
    CHECK(std::string(PlanArraySlots("Game.Opaque", &opaque, "runtime", 0, 8).source) == "assumed");
}

// ============================================================================
// IL2CPP FieldDefault decoder (v24/v27 raw LE vs v29+ compressed I4/U4)
// ============================================================================
void Test_CH3_Il2CppFieldDefaultDecoder() {
    using Discrete::ExportHelpers::ClrTypeNameToIl2CppTag;
    using Discrete::ExportHelpers::DecodeIl2CppFieldDefaultByTag;
    using nlohmann::json;

    // ClrTypeNameToIl2CppTag mapping.
    CHECK(ClrTypeNameToIl2CppTag("System.Boolean") == 0x02);
    CHECK(ClrTypeNameToIl2CppTag("System.Char")    == 0x03);
    CHECK(ClrTypeNameToIl2CppTag("System.SByte")   == 0x04);
    CHECK(ClrTypeNameToIl2CppTag("System.Byte")    == 0x05);
    CHECK(ClrTypeNameToIl2CppTag("System.Int16")   == 0x06);
    CHECK(ClrTypeNameToIl2CppTag("System.UInt16")  == 0x07);
    CHECK(ClrTypeNameToIl2CppTag("System.Int32")   == 0x08);
    CHECK(ClrTypeNameToIl2CppTag("System.UInt32")  == 0x09);
    CHECK(ClrTypeNameToIl2CppTag("System.Int64")   == 0x0A);
    CHECK(ClrTypeNameToIl2CppTag("System.UInt64")  == 0x0B);
    CHECK(ClrTypeNameToIl2CppTag("System.Single")  == 0x0C);
    CHECK(ClrTypeNameToIl2CppTag("System.Double")  == 0x0D);
    CHECK(ClrTypeNameToIl2CppTag("System.String")  == 0x00);
    CHECK(ClrTypeNameToIl2CppTag("Custom.Unknown") == 0x00);

    // ---- v24 / v27 raw little-endian (Unity 2018-2020) ----
    for (std::int32_t ver : {24, 27}) {
        // `01 00 00 00` for Int32 must decode as 1 (NOT -64).
        {
            const std::uint8_t blob[] = {0x01, 0x00, 0x00, 0x00};
            json out;
            CHECK(DecodeIl2CppFieldDefaultByTag(ver, 0x08, blob, sizeof(blob), out));
            CHECK(out["value"].get<std::int64_t>() == 1);
            CHECK(out["enc_bytes"].get<std::size_t>() == 4);
            CHECK(out["encoding"].get<std::string>() == "raw_le");
        }
        // `FF FF FF 7F` is Int32.MaxValue.
        {
            const std::uint8_t blob[] = {0xFF, 0xFF, 0xFF, 0x7F};
            json out;
            CHECK(DecodeIl2CppFieldDefaultByTag(ver, 0x08, blob, sizeof(blob), out));
            CHECK(out["value"].get<std::int64_t>() == 2147483647LL);
        }
        // Signed negative -1 (`FF FF FF FF`) vs unsigned max (`FF FF FF FF`).
        {
            const std::uint8_t blob[] = {0xFF, 0xFF, 0xFF, 0xFF};
            json outI4, outU4;
            CHECK(DecodeIl2CppFieldDefaultByTag(ver, 0x08, blob, sizeof(blob), outI4));
            CHECK(outI4["value"].get<std::int64_t>() == -1);
            CHECK(DecodeIl2CppFieldDefaultByTag(ver, 0x09, blob, sizeof(blob), outU4));
            CHECK(outU4["value"].get<std::uint64_t>() == 4294967295ULL);
        }
        // SByte (-1) and Byte (255) raw 1-byte LE.
        {
            const std::uint8_t blob[] = {0xFF};
            json outI1, outU1;
            CHECK(DecodeIl2CppFieldDefaultByTag(ver, 0x04, blob, sizeof(blob), outI1));
            CHECK(outI1["value"].get<std::int64_t>() == -1);
            CHECK(DecodeIl2CppFieldDefaultByTag(ver, 0x05, blob, sizeof(blob), outU1));
            CHECK(outU1["value"].get<std::uint64_t>() == 255ULL);
        }
        // Truncated raw-LE buffer fails cleanly.
        {
            const std::uint8_t blob[] = {0x01, 0x00};
            json out;
            CHECK(!DecodeIl2CppFieldDefaultByTag(ver, 0x08, blob, sizeof(blob), out));
        }
    }

    // ---- v29+: I1/U1/I2/U2 stay raw, I4/U4 use libil2cpp's compressed form ----
    // Blobs marked "real" are verbatim from a v31 global-metadata.dat.
    auto decode = [](std::int32_t ver, std::uint8_t tag, std::vector<std::uint8_t> blob,
                     json& out) {
        return DecodeIl2CppFieldDefaultByTag(ver, tag, blob.data(), blob.size(), out);
    };
    struct SignedCase   { std::uint8_t tag; std::vector<std::uint8_t> blob; std::int64_t  want; std::size_t bytes; };
    struct UnsignedCase { std::uint8_t tag; std::vector<std::uint8_t> blob; std::uint64_t want; std::size_t bytes; };
    const std::vector<SignedCase> signedCases = {
        {0x04, {0x01, 0x55}, 1, 1},
        {0x04, {0xFF}, -1, 1},
        {0x04, {0x80}, -128, 1},
        {0x06, {0x01, 0x00, 0x55}, 1, 2},
        {0x06, {0xFF, 0xFF}, -1, 2},
        {0x06, {0x00, 0x80}, -32768, 2},
        {0x08, {0x00}, 0, 1},
        {0x08, {0x02}, 1, 1},
        {0x08, {0x01}, -1, 1},                                   // real: SocketError.SocketError
        {0x08, {0x03}, -2, 1},
        {0x08, {0x7F}, -64, 1},
        {0x08, {0x80, 0x80}, 64, 2},
        {0x08, {0x80, 0x81}, -65, 2},
        {0x08, {0xC0, 0x00, 0x40, 0x00}, 0x2000, 4},
        {0x08, {0xF0, 0x00, 0x00, 0x00, 0x20}, 0x10000000, 5},   // real: SSRAsync (1 << 28)
        {0x08, {0xF0, 0x01, 0x00, 0x00, 0x20}, -0x10000001LL, 5},
        {0x08, {0xFE}, 2147483647LL, 1},
        {0x08, {0xFF}, -2147483647LL - 1, 1},
    };
    const std::vector<UnsignedCase> unsignedCases = {
        {0x05, {0x01, 0x55}, 1, 1},                                  // real: CorElementType.Void
        {0x05, {0x02}, 2, 1},                                        // real: CorElementType.Boolean
        {0x05, {0x03}, 3, 1},                                        // real: CorElementType.Char
        {0x05, {0xFE}, 254, 1},
        {0x05, {0xFF}, 255, 1},
        {0x07, {0x01, 0x00, 0x55}, 1, 2},                            // real: CalendarId.GREGORIAN
        {0x07, {0xFE, 0xFF}, 65534, 2},
        {0x09, {0x00}, 0, 1},
        {0x09, {0x01}, 1, 1},
        {0x09, {0x80, 0x80}, 128, 2},
        {0x09, {0xF0, 0x25, 0x02, 0x00, 0xC0}, 0xC0000225ULL, 5},    // real: NTSTATUS.STATUS_NOT_FOUND
        {0x09, {0xFE}, 0xFFFFFFFEULL, 1},
        {0x09, {0xFF}, 0xFFFFFFFFULL, 1},
    };
    for (std::int32_t ver : {29, 31, 39}) {
        for (const auto& c : signedCases) {
            json out;
            CHECK(decode(ver, c.tag, c.blob, out));
            CHECK(out["value"].get<std::int64_t>() == c.want);
            CHECK(out["enc_bytes"].get<std::size_t>() == c.bytes);
        }
        for (const auto& c : unsignedCases) {
            json out;
            CHECK(decode(ver, c.tag, c.blob, out));
            CHECK(out["value"].get<std::uint64_t>() == c.want);
            CHECK(out["enc_bytes"].get<std::size_t>() == c.bytes);
        }
        // Truncated and undefined forms fail.
        json out;
        CHECK(!decode(ver, 0x06, {0x01}, out));
        CHECK(!decode(ver, 0x08, {}, out));
        CHECK(!decode(ver, 0x08, {0x80}, out));
        CHECK(!decode(ver, 0x08, {0xC0, 0x00, 0x00}, out));
        CHECK(!decode(ver, 0x09, {0xF0, 0x25, 0x02, 0x00}, out));
        CHECK(!decode(ver, 0x09, {0xE0, 0x00, 0x00, 0x00, 0x00}, out));
        CHECK(!decode(ver, 0x08, {0xFC}, out));
    }

    // ---- Version-independent types: I8, U8, R4 NaN/Inf ----
    {
        std::int64_t v64 = -123456789012345LL;
        std::uint8_t buf[8];
        std::memcpy(buf, &v64, 8);
        json out;
        CHECK(DecodeIl2CppFieldDefaultByTag(27, 0x0A, buf, 8, out));
        CHECK(out["value"].get<std::int64_t>() == v64);
    }
    {
        float inf = std::numeric_limits<float>::infinity();
        std::uint8_t buf[4];
        std::memcpy(buf, &inf, 4);
        json out;
        CHECK(DecodeIl2CppFieldDefaultByTag(31, 0x0C, buf, 4, out));
        CHECK(out["value"].is_null());
        CHECK(out["value_kind"].get<std::string>() == "infinity");
    }
    {
        // A decoded float says what it is when JSON has no number for it.
        using Discrete::ExportHelpers::PutFloatValue;
        const auto put = [](auto v) { json o; PutFloatValue(o, v); return o.dump(); };
        CHECK(put(1.5f) == R"({"value":1.5})");
        CHECK(put(std::numeric_limits<float>::infinity()) == R"({"value":null,"value_kind":"infinity"})");
        CHECK(put(-std::numeric_limits<double>::infinity()) == R"({"value":null,"value_kind":"-infinity"})");
        CHECK(put(std::numeric_limits<double>::quiet_NaN()) == R"({"value":null,"value_kind":"nan"})");
    }
}

// ============================================================================
// RPC operands: callMethod char codes, setInstanceField integers, fieldFilter
// ============================================================================
void Test_RpcNumericOperands() {
    using namespace Discrete::ExportHelpers;
    using nlohmann::json;

    // char: the literals are parsed, so a non-negative one is unsigned as on the wire.
    std::uint16_t ch = 0;
    CHECK(ParseJsonCharCode(json::parse("65535"), ch) && ch == 65535);
    CHECK(ParseJsonCharCode(json::parse("0"), ch) && ch == 0);
    CHECK(!ParseJsonCharCode(json::parse("70000"), ch));
    CHECK(!ParseJsonCharCode(json::parse("18446744073709551615"), ch));
    CHECK(!ParseJsonCharCode(json::parse("-1"), ch));
    CHECK(!ParseJsonCharCode(json::parse("65.5"), ch));

    // Field writes never truncate or wrap.
    std::int64_t  i = 0;
    std::uint64_t u = 0;
    CHECK(!ParseFieldWriteInt64(json::parse("3.7"), i));
    CHECK(!ParseFieldWriteInt64(json::parse("1e19"), i));
    CHECK(!ParseFieldWriteInt64(json::parse("18446744073709551615"), i));
    CHECK(ParseFieldWriteInt64(json::parse("-9223372036854775808"), i) && i == INT64_MIN);
    CHECK(ParseFieldWriteInt64(json::parse("5.0"), i) && i == 5);
    CHECK(ParseFieldWriteInt64(json::parse("true"), i) && i == 1);
    CHECK(!ParseFieldWriteUInt64(json::parse("-1"), u));
    CHECK(!ParseFieldWriteUInt64(json::parse("3.7"), u));
    CHECK(!ParseFieldWriteUInt64(json::parse("1e20"), u));
    CHECK(ParseFieldWriteUInt64(json::parse("18446744073709551615"), u) && u == UINT64_MAX);

    // A float field takes what rounds to a float, never an infinity made from a number.
    float narrowed = 0.0f;
    constexpr float kFloatMax = (std::numeric_limits<float>::max)();
    CHECK(NarrowToFloat(1.5, narrowed) && narrowed == 1.5f);
    CHECK(NarrowToFloat(3.4028235e38, narrowed) && narrowed == kFloatMax);
    CHECK(NarrowToFloat(-3.4028235e38, narrowed) && narrowed == -kFloatMax);
    CHECK(!NarrowToFloat(3.4028236e38, narrowed));
    CHECK(!NarrowToFloat(1e39, narrowed) && !NarrowToFloat(-1e300, narrowed));

    // callMethod integers: the marshaler cuts them, so any 64-bit pattern is taken.
    std::uint64_t bits = 0;
    CHECK(ParseCallIntArg(json::parse(R"({"value":-1})"), bits) && bits == UINT64_MAX);
    CHECK(ParseCallIntArg(json::parse(R"({"value":4294967295})"), bits) && bits == UINT32_MAX);
    CHECK(ParseCallIntArg(json::parse(R"({"value":18446744073709551615})"), bits) && bits == UINT64_MAX);
    CHECK(ParseCallIntArg(json::parse(R"({"value":5.0})"), bits) && bits == 5);
    CHECK(!ParseCallIntArg(json::parse(R"({"type":"int32"})"), bits));
    CHECK(!ParseCallIntArg(json::parse(R"({"value":null})"), bits));
    CHECK(!ParseCallIntArg(json::parse(R"({"value":5.5})"), bits));
    CHECK(!ParseCallIntArg(json::parse(R"({"value":"abc"})"), bits));

    bool flag = false;
    CHECK(ParseCallBoolArg(json::parse(R"({"value":true})"), flag) && flag);
    CHECK(ParseCallBoolArg(json::parse(R"({"value":0})"), flag) && !flag);
    CHECK(ParseCallBoolArg(json::parse(R"({"value":-1})"), flag) && flag);
    CHECK(!ParseCallBoolArg(json::parse(R"({"type":"bool"})"), flag));
    CHECK(!ParseCallBoolArg(json::parse(R"({"value":"true"})"), flag));
    CHECK(!ParseCallBoolArg(json::parse(R"({"value":null})"), flag));

    // A string predicate compares text beyond ASCII. U+52C7 U+8005, "?" and U+1F600.
    const std::uint16_t hero[] = {0x52C7, 0x8005, 0x003F, 0xD83D, 0xDE00};
    const Utf16Text text = DecodeUtf16(hero, 5);
    CHECK(text.utf8 == "\xE5\x8B\x87\xE8\x80\x85?\xF0\x9F\x98\x80");
    CHECK(text.nulCount == 0 && text.ctrlCount == 0 && text.replCount == 0);
    const std::uint16_t noise[] = {0x0041, 0x0000, 0x0001, 0x0009, 0xD800, 0x0042, 0xDC00};
    const Utf16Text bad = DecodeUtf16(noise, 7);
    CHECK(bad.nulCount == 1 && bad.ctrlCount == 1 && bad.replCount == 2);
    CHECK(bad.utf8 == std::string("A\0\x01\t\xEF\xBF\xBD" "B\xEF\xBF\xBD", 11));
    CHECK(DecodeUtf16(nullptr, 0).utf8.empty());
    CHECK(EvalStringFieldPredicate("==", true, text.utf8, json::parse(R"("\u52c7\u8005?\ud83d\ude00")").get<std::string>()));
    CHECK(EvalStringFieldPredicate("contains", true, text.utf8, "\xE8\x80\x85"));
    CHECK(!EvalStringFieldPredicate("==", true, text.utf8, "?????"));
    CHECK(!EvalStringFieldPredicate("contains", true, "\xE5\x8B\x87", "?"));
    CHECK(EvalStringFieldPredicate("!=", true, "a", "b") && EvalStringFieldPredicate("empty", false, "", ""));
    CHECK(EvalStringFieldPredicate("other", true, "", "") && !EvalStringFieldPredicate("other", false, "", ""));

    // fieldFilter compares 64-bit integers exactly.
    auto eval = [](const char* type, auto value, const char* op, const char* operand) {
        std::uint8_t bytes[8] = {};
        std::memcpy(bytes, &value, sizeof(value));
        if (operand == nullptr) return EvalNumericFieldPredicate(type, bytes, op, nullptr);
        const json j = json::parse(operand);
        return EvalNumericFieldPredicate(type, bytes, op, &j);
    };
    const std::int64_t ticks = 638000000000000001LL;  // above 2^53
    CHECK(eval("System.Int64", ticks, "==", "638000000000000001"));
    CHECK(!eval("System.Int64", ticks, "==", "638000000000000000"));
    CHECK(eval("System.Int64", ticks, "!=", "638000000000000002"));
    CHECK(eval("System.Int64", ticks, "==", "\"638000000000000001\""));
    CHECK(eval("System.Int64", ticks, "<", "638000000000000002"));
    CHECK(!eval("System.Int64", ticks, "<", "638000000000000001"));
    CHECK(eval("System.Int64", ticks, "<", "18446744073709551615"));
    CHECK(eval("System.UInt64", UINT64_MAX, "==", "18446744073709551615"));
    CHECK(!eval("System.UInt64", UINT64_MAX, "==", "18446744073709551614"));
    CHECK(!eval("System.UInt64", UINT64_MAX, "==", "-1"));
    CHECK(eval("System.UInt64", UINT64_MAX, ">", "-1"));
    CHECK(eval("System.UInt64", UINT64_MAX, "<", "18446744073709551616.0"));
    CHECK(eval("System.Int64", INT64_MIN, "==", "-9223372036854775808"));
    CHECK(eval("System.Int64", INT64_MIN, "<", "0"));
    CHECK(eval("System.Int32", std::int32_t{3}, "<", "3.5"));
    CHECK(eval("System.Int32", std::int32_t{-3}, ">", "-3.5"));
    CHECK(!eval("System.Int32", std::int32_t{3}, "==", "3.5"));
    CHECK(eval("System.Int32", std::int32_t{3}, "==", "3.0"));
    CHECK(eval("System.Boolean", std::uint8_t{1}, "==", "true"));
    CHECK(eval("System.SByte", std::int8_t{-5}, "<=", "-5"));
    CHECK(eval("System.Single", 1.5f, ">=", "1.5"));
    CHECK(!eval("System.Double", std::nan(""), "==", "0"));
    CHECK(eval("System.Double", std::nan(""), "!=", "0"));
    CHECK(eval("System.Int32", std::int32_t{0}, "zero", nullptr));
    CHECK(eval("System.Int32", std::int32_t{7}, "nonzero", nullptr));
    CHECK(eval("System.Int32", std::int32_t{0}, "==", nullptr));
    // A float field compares as the float nearest to the operand, at every operator.
    struct Boundary { float field; const char* typed; };
    for (const Boundary& b : {Boundary{0.1f, "0.1"}, Boundary{0.7f, "0.7"}, Boundary{3.3f, "3.3"},
                              Boundary{-0.1f, "-0.1"}, Boundary{0.7f, "\"0.7\""},
                              Boundary{16777216.0f, "16777217"}, Boundary{(std::numeric_limits<float>::max)(), "3.4028235e38"}}) {
        CHECK(eval("System.Single", b.field, "==", b.typed) && !eval("System.Single", b.field, "!=", b.typed));
        CHECK(eval("System.Single", b.field, "<=", b.typed) && eval("System.Single", b.field, ">=", b.typed));
        CHECK(!eval("System.Single", b.field, "<", b.typed) && !eval("System.Single", b.field, ">", b.typed));
        const float above = std::nextafter(b.field, INFINITY), below = std::nextafter(b.field, -INFINITY);
        CHECK(eval("System.Single", above, ">", b.typed) && eval("System.Single", above, "!=", b.typed));
        CHECK(eval("System.Single", below, "<", b.typed) && !eval("System.Single", below, ">=", b.typed));
    }
    // Beyond the float range, or too small for it, the operand stays what was typed.
    constexpr float kInf = std::numeric_limits<float>::infinity();
    CHECK(eval("System.Single", kInf, ">", "1e39") && !eval("System.Single", kInf, "==", "1e39"));
    CHECK(eval("System.Single", kFloatMax, "<", "1e39") && eval("System.Single", -kFloatMax, ">", "-1e39"));
    CHECK(eval("System.Single", 0.0f, "<", "1e-60") && !eval("System.Single", 0.0f, "==", "1e-60"));
    CHECK(eval("System.Single", 0.0f, "==", "0") && eval("System.Single", -0.0f, "==", nullptr));
    CHECK(eval("System.Single", std::nanf(""), "!=", "0.1") && !eval("System.Single", std::nanf(""), ">=", "0.1"));
    CHECK(eval("System.Single", 1.0f, "==", "true") && eval("System.Single", 0.1f, "nonzero", nullptr));
    CHECK(eval("System.Single", 0.0f, "zero", nullptr) && !eval("System.Single", 0.1f, "zero", nullptr));
    CHECK(eval("System.Single", 0.1f, "==", "\"abc\""));
    // A double or an integer field is not rounded with it.
    CHECK(!eval("System.Double", static_cast<double>(0.1f), "==", "0.1") && eval("System.Double", 0.1, "==", "0.1"));
    CHECK(eval("System.Int32", std::int32_t{16777216}, "<", "16777217"));

    // Malformed predicates keep the candidate.
    CHECK(eval("System.Int32", std::int32_t{7}, "==", "\"abc\""));
    CHECK(eval("Game.Custom", std::int32_t{7}, "==", "1"));

    // String scan limit: above the cap clamps to the cap, not to the default.
    CHECK(ClampRpcLimit(60000, 5000, 50000) == 50000);
    CHECK(ClampRpcLimit(0, 5000, 50000) == 5000);
}

// ============================================================================
// Non-noexcept scanners + RunWorkerPool exception / fallback safety
// ============================================================================
void Test_AH2_ScannerExceptionSafety() {
    using namespace Discrete::Memory;

    // Compile-time pin: ScanForValue and ScanForString MUST NOT be noexcept.
    static_assert(!noexcept(ScanForValue(std::declval<const ValueScanRequest&>(), nullptr)),
                  "ScanForValue must not be noexcept (A-H2)");
    static_assert(!noexcept(ScanForString(std::declval<const StringScanRequest&>(), nullptr)),
                  "ScanForString must not be noexcept (A-H2)");

    // 1. Normal parallel pool: all 64 work items processed exactly once.
    {
        constexpr int kItems = 64;
        std::atomic<int> next{0};
        std::atomic<int> seen[kItems];
        for (auto& s : seen) s.store(0);

        Detail::RunWorkerPool(
            4,
            [&]() {
                for (;;) {
                    int idx = next.fetch_add(1, std::memory_order_relaxed);
                    if (idx >= kItems) break;
                    seen[idx].fetch_add(1, std::memory_order_relaxed);
                }
            },
            [](auto fn) { return std::thread(fn); });

        for (int i = 0; i < kItems; ++i) CHECK(seen[i].load() == 1);
    }

    // 2. Thread creation fails mid-pool (after 2 real std::threads already started):
    //    must join started threads without std::terminate and drain remaining items inline.
    {
        constexpr int kItems = 100;
        std::atomic<int> next{0};
        std::atomic<int> seen[kItems];
        for (auto& s : seen) s.store(0);
        int spawnCalls = 0;

        Detail::RunWorkerPool(
            6,
            [&]() {
                for (;;) {
                    int idx = next.fetch_add(1, std::memory_order_relaxed);
                    if (idx >= kItems) break;
                    seen[idx].fetch_add(1, std::memory_order_relaxed);
                }
            },
            [&](auto fn) -> std::thread {
                if (spawnCalls++ == 2) {
                    throw std::system_error(std::make_error_code(std::errc::resource_unavailable_try_again));
                }
                return std::thread(fn);
            });

        CHECK(spawnCalls == 3);
        for (int i = 0; i < kItems; ++i) CHECK(seen[i].load() == 1);
    }

    // 3. Thread creation fails on the very first thread (pool empty):
    //    must fall back to inline single-threaded execution and finish all items.
    {
        constexpr int kItems = 32;
        std::atomic<int> next{0};
        std::atomic<int> count{0};

        Detail::RunWorkerPool(
            4,
            [&]() {
                for (;;) {
                    int idx = next.fetch_add(1, std::memory_order_relaxed);
                    if (idx >= kItems) break;
                    count.fetch_add(1, std::memory_order_relaxed);
                }
            },
            [](auto) -> std::thread { throw std::bad_alloc(); });

        CHECK(count.load() == kItems);
    }

    // 4. Worker throws std::bad_alloc inside a spawned std::thread: no
    //    std::terminate, every worker joined, and the caller is told.
    {
        std::atomic<int> runs{0};
        bool reported = false;
        try {
            Detail::RunWorkerPool(
                2,
                [&]() {
                    runs.fetch_add(1, std::memory_order_relaxed);
                    throw std::bad_alloc();
                },
                [](auto fn) { return std::thread(fn); });
        } catch (const std::exception&) {
            reported = true;
        }
        CHECK(runs.load() == 2);
        CHECK(reported);
    }

    // 5. Live end-to-end ScanForValue + ScanForString over a VirtualAlloc RW page.
    {
        void* page = ::VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        CHECK(page != nullptr);
        if (page != nullptr) {
            auto* bytes = static_cast<std::uint8_t*>(page);
            // Unique 64-bit integer sentinel unlikely to appear elsewhere in test process.
            const std::uint64_t magicVal = 0x5A3C9E17D4B2816FULL;
            std::memcpy(bytes + 64, &magicVal, sizeof(magicVal));

            // Unique ASCII needle at +256.
            const char needle[] = "DISCRETE_TEST_NEEDLE_7F42A91E";
            const std::size_t needleLen = sizeof(needle) - 1;
            std::memcpy(bytes + 256, needle, needleLen);

            // ScanForValue (UInt64 exact).
            ValueScanRequest vreq{};
            vreq.dataType  = ValueDataType::UInt64;
            vreq.scanType  = ValueScanType::Exact;
            vreq.limit     = 64;
            vreq.alignment = 8;
            SetScanValueLo(vreq, magicVal);

            ValueScanStats vstats{};
            auto vhits = ScanForValue(vreq, &vstats);
            bool foundVal = false;
            for (const auto& h : vhits) {
                if (h.addr == bytes + 64) { foundVal = true; break; }
            }
            CHECK(foundVal);
            CHECK(vstats.regionsScanned > 0);

            // ScanForString (ASCII exact, single-threaded cap path as well).
            StringScanRequest sreq{};
            sreq.encoding  = StringEncoding::Ascii;
            sreq.matchMode = StringMatchMode::Exact;
            sreq.needle.assign(reinterpret_cast<const std::uint8_t*>(needle),
                               reinterpret_cast<const std::uint8_t*>(needle) + needleLen);
            sreq.limit     = 64;
            sreq.alignment = 1;

            ValueScanStats sstats{};
            auto shits = ScanForString(sreq, &sstats);
            bool foundStr = false;
            for (const auto& h : shits) {
                if (h.addr == bytes + 256 && h.length == needleLen) { foundStr = true; break; }
            }
            CHECK(foundStr);

            ::VirtualFree(page, 0, MEM_RELEASE);
        }
    }
}

// ============================================================================
// x86 Mono vtable pointer alignment (IMT-prefixed 4-mod-8 vtables)
// ============================================================================
void Test_BH1_MonoVtableAlignment() {
    using Discrete::Mono::IsAlignedMonoVtablePtr;
    using Discrete::Mono::IsPlausibleMonoVtableCandidate;
    using Discrete::Mono::kMonoVtableAlignMask;

    // 8-byte-aligned mempool base + Mono's 19-slot IMT prefix.
    constexpr std::uintptr_t kMempoolBase = 0x10000000u;
    constexpr std::size_t    kMonoImtSize = 19u;
    constexpr std::uintptr_t kImtPrefixedVtable =
        kMempoolBase + kMonoImtSize * sizeof(void*);

    // Plain class (no interfaces): 8-byte aligned on both x86 and x64.
    CHECK(IsAlignedMonoVtablePtr(kMempoolBase));
    CHECK(IsPlausibleMonoVtableCandidate(kMempoolBase));

    // Interface-implementing class (T[], List<T>, Dictionary<K,V>, IComparable...):
    // MUST be accepted on both architectures.
    CHECK(IsAlignedMonoVtablePtr(kImtPrefixedVtable));
    CHECK(IsPlausibleMonoVtableCandidate(kImtPrefixedVtable));

#if defined(DISCRETE_ARCH_X86)
    // On 32-bit Mono, 19 * 4 = 76 bytes -> kImtPrefixedVtable % 8 == 4.
    CHECK(kMonoVtableAlignMask == 3u);
    CHECK((kImtPrefixedVtable & 7u) == 4u);
    CHECK(IsPlausibleMonoVtableCandidate(0x10000004u));
    CHECK(!IsAlignedMonoVtablePtr(0x10000001u));
    CHECK(!IsAlignedMonoVtablePtr(0x10000002u));
    CHECK(!IsAlignedMonoVtablePtr(0x10000003u));
#else
    // On 64-bit Mono, 19 * 8 = 152 bytes -> kImtPrefixedVtable % 8 == 0.
    CHECK(kMonoVtableAlignMask == 7u);
    CHECK((kImtPrefixedVtable & 7u) == 0u);
    CHECK(!IsAlignedMonoVtablePtr(0x10000004u));
#endif

    // Null and below-0x10000 small integers are always rejected.
    CHECK(!IsAlignedMonoVtablePtr(0));
    CHECK(!IsPlausibleMonoVtableCandidate(0));
    CHECK(!IsPlausibleMonoVtableCandidate(0x00000008u));
    CHECK(!IsPlausibleMonoVtableCandidate(0x0000FFF8u));
}

// ============================================================================
// Module pinning (GET_MODULE_HANDLE_EX_FLAG_PIN) & safe FreeLibrary
// ============================================================================
void Test_AH1_PinnedModuleSurvivesFreeLibrary() {
    using Discrete::ModuleLifecycle::PinModuleContaining;
    using Discrete::ModuleLifecycle::TryClaimProcessMutex;

    // 1. Null / empty input guard checks.
    CHECK(!PinModuleContaining(nullptr));
    CHECK(TryClaimProcessMutex(nullptr) == nullptr);
    CHECK(TryClaimProcessMutex(L"") == nullptr);

    // 2. Single-init mutex gate: first claim succeeds, duplicate fails,
    //    bInitialOwner=FALSE means another thread can acquire without
    //    WAIT_ABANDONED, and closing releases the name cleanly.
    {
        wchar_t mutexName[96];
        ::_snwprintf_s(mutexName, _countof(mutexName), _TRUNCATE,
                       L"Local\\Discrete-AH1-SelfTest-%lu", ::GetCurrentProcessId());
        HANDLE h1 = TryClaimProcessMutex(mutexName);
        CHECK(h1 != nullptr);
        HANDLE h2 = TryClaimProcessMutex(mutexName);
        CHECK(h2 == nullptr);

        // Because bInitialOwner is FALSE, another thread can immediately lock
        // and unlock the mutex without seeing WAIT_ABANDONED or timeout.
        DWORD waitResult = WAIT_FAILED;
        std::thread checker([h1, &waitResult]() {
            waitResult = ::WaitForSingleObject(h1, 200);
            if (waitResult == WAIT_OBJECT_0) {
                ::ReleaseMutex(h1);
            }
        });
        checker.join();
        CHECK(waitResult == WAIT_OBJECT_0);

        if (h1 != nullptr) ::CloseHandle(h1);

        // Once closed, the name is free to claim again.
        HANDLE h3 = TryClaimProcessMutex(mutexName);
        CHECK(h3 != nullptr);
        if (h3 != nullptr) ::CloseHandle(h3);
    }

    // 3. Real OS loader test via discrete_pin_probe.dll (same directory as exe):
    //    LoadLibraryW -> worker running -> 3x FreeLibrary() does not deadlock,
    //    does not fire DLL_PROCESS_DETACH, and keeps the DLL mapped -> explicit
    //    off-DllMain Probe_Shutdown() cleanly joins the worker thread.
    {
        wchar_t exePath[MAX_PATH] = {};
        DWORD len = ::GetModuleFileNameW(nullptr, exePath, MAX_PATH);
        CHECK(len > 0 && len < MAX_PATH);
        std::wstring probePath(exePath, len);
        std::size_t slash = probePath.find_last_of(L"\\/");
        CHECK(slash != std::wstring::npos);
        probePath = probePath.substr(0, slash + 1) + L"discrete_pin_probe.dll";

        HMODULE mod = ::LoadLibraryW(probePath.c_str());
        CHECK(mod != nullptr);
        if (mod == nullptr) return;

        using fn_int_t = int (*)();
        auto fnIsPinned      = reinterpret_cast<fn_int_t>(::GetProcAddress(mod, "Probe_IsPinned"));
        auto fnWorkerRunning = reinterpret_cast<fn_int_t>(::GetProcAddress(mod, "Probe_IsWorkerRunning"));
        auto fnDetachCount   = reinterpret_cast<fn_int_t>(::GetProcAddress(mod, "Probe_DetachCount"));
        auto fnShutdown      = reinterpret_cast<fn_int_t>(::GetProcAddress(mod, "Probe_Shutdown"));
        CHECK(fnIsPinned != nullptr);
        CHECK(fnWorkerRunning != nullptr);
        CHECK(fnDetachCount != nullptr);
        CHECK(fnShutdown != nullptr);
        if (!fnIsPinned || !fnWorkerRunning || !fnDetachCount || !fnShutdown) return;

        // Wait up to 1s for the probe's worker thread to reach its wait loop.
        for (int i = 0; i < 100 && fnWorkerRunning() == 0; ++i) {
            ::Sleep(10);
        }
        CHECK(fnIsPinned() == 1);
        CHECK(fnWorkerRunning() == 1);

        // Simulate aggressive external FreeLibrary calls (CE / Process Hacker).
        const ULONGLONG t0 = ::GetTickCount64();
        CHECK(::FreeLibrary(mod) != 0);
        CHECK(::FreeLibrary(mod) != 0);
        CHECK(::FreeLibrary(mod) != 0);
        const ULONGLONG elapsedMs = ::GetTickCount64() - t0;

        CHECK(elapsedMs < 1000);
        CHECK(::GetModuleHandleW(L"discrete_pin_probe.dll") == mod);
        CHECK(fnDetachCount() == 0);
        CHECK(fnWorkerRunning() == 1);

        // Explicit off-DllMain teardown (mirrors Discrete_Shutdown) joins cleanly.
        CHECK(fnShutdown() == 1);
        CHECK(fnWorkerRunning() == 0);
    }
}

// ============================================================================
// Object-extent bounds checking & pure-memory dynamic klass validation
// ============================================================================
void Test_BH2_AddressBoundsAndDynamicKlass() {
    using namespace Discrete::AddressBounds;

    // 1. ComputeObjectExtent + IsOffsetWithinExtent (regular, array, string).
    {
        ObjectExtentSpec reg64;
        reg64.instanceSize = 0x30;
        reg64.pointerSize  = 8;
        CHECK(ComputeObjectExtent(reg64) == 0x30u);
        CHECK(IsOffsetWithinExtent(0, 0x30u));
        CHECK(IsOffsetWithinExtent(0x2F, 0x30u));
        CHECK(!IsOffsetWithinExtent(0x30, 0x30u));
        CHECK(!IsOffsetWithinExtent(0x100, 0x30u));
        CHECK(!IsOffsetWithinExtent(-4, 0x30u));

        // Tiny instanceSize clamps up to object header (2*ptr); 0 stays unknown.
        ObjectExtentSpec tiny64;
        tiny64.instanceSize = 4;
        tiny64.pointerSize  = 8;
        CHECK(ComputeObjectExtent(tiny64) == 16u);

        ObjectExtentSpec unknown;
        unknown.instanceSize = 0;
        CHECK(ComputeObjectExtent(unknown) == 0u);
        CHECK(IsOffsetWithinExtent(0x120, 0u));
        CHECK(!IsOffsetWithinExtent(-1, 0u));

        // SZARRAY: int[10] on x64 (0x20 + 40 = 0x48) and x86 (0x10 + 40 = 0x38).
        ObjectExtentSpec arr64;
        arr64.isArray       = true;
        arr64.arrayLength   = 10;
        arr64.arrayElemSize = 4;
        arr64.pointerSize   = 8;
        CHECK(ComputeObjectExtent(arr64) == 0x48u);

        ObjectExtentSpec arr32 = arr64;
        arr32.pointerSize = 4;
        CHECK(ComputeObjectExtent(arr32) == 0x38u);

        // Corrupted huge array length bounds strictly to dataOff (header only).
        ObjectExtentSpec badArr;
        badArr.isArray       = true;
        badArr.arrayLength   = kMaxPlausibleArrayLen + 1u;
        badArr.arrayElemSize = 8;
        badArr.pointerSize   = 8;
        CHECK(ComputeObjectExtent(badArr) == 0x20u);

        // System.String: "Hello" (5 UTF-16 chars + NUL = 12 bytes).
        ObjectExtentSpec str64;
        str64.isString    = true;
        str64.stringChars = 5;
        str64.pointerSize = 8;
        CHECK(ComputeObjectExtent(str64) == 0x14u + 12u);

        ObjectExtentSpec str32 = str64;
        str32.pointerSize = 4;
        CHECK(ComputeObjectExtent(str32) == 0x0Cu + 12u);
    }

    // 2. IntersectCandidateOffsets convergence across samples.
    {
        std::vector<std::size_t> cand;
        bool seeded = false;
        IntersectCandidateOffsets(cand, seeded, {0, 16, 40});
        CHECK(cand.size() == 3u);
        IntersectCandidateOffsets(cand, seeded, {16, 40, 80});
        CHECK(cand.size() == 2u && cand[0] == 16u && cand[1] == 40u);
        IntersectCandidateOffsets(cand, seeded, {40});
        CHECK(cand.size() == 1u && cand[0] == 40u);
    }

    // 3. LooksLikePlausibleClassName (ASCII, UTF-8, and invalid inputs).
    {
        const char ascii[] = "List`1";
        CHECK(LooksLikePlausibleClassName(ascii, sizeof(ascii)));
        const char arr[] = "Enemy[]";
        CHECK(LooksLikePlausibleClassName(arr, sizeof(arr)));
        // Valid UTF-8 CJK class name ("\xE8\xA7\x92\xE8\x89\xB2" = "角色").
        const char utf8[] = "\xE8\xA7\x92\xE8\x89\xB2";
        CHECK(LooksLikePlausibleClassName(utf8, sizeof(utf8)));

        const char empty[] = "";
        CHECK(!LooksLikePlausibleClassName(empty, sizeof(empty)));
        const char noNul[4] = {'A', 'B', 'C', 'D'};
        CHECK(!LooksLikePlausibleClassName(noNul, sizeof(noNul)));
        const char ctrl[] = "Foo\x01" "Bar";
        CHECK(!LooksLikePlausibleClassName(ctrl, sizeof(ctrl)));
        const char badUtf8[] = "Foo\xFF\xFE";
        CHECK(!LooksLikePlausibleClassName(badUtf8, sizeof(badUtf8)));
    }

    // 4. ValidateDynamicKlassMemory against real in-memory fake klass layouts.
    {
        struct alignas(8) FakeKlass {
            std::uintptr_t image;
            std::uintptr_t elementClass;
            std::uintptr_t name;
            std::uintptr_t reserved;
        };
        KlassFieldOffsets offs;
        offs.imageOffset     = offsetof(FakeKlass, image);
        offs.hasImageOffset  = true;
        offs.elemClassOffset = offsetof(FakeKlass, elementClass);
        offs.hasElemOffset   = true;
        offs.nameOffset      = offsetof(FakeKlass, name);
        offs.hasNameOffset   = true;

        int fakeImageObj = 0;
        const auto knownImage = reinterpret_cast<std::uintptr_t>(&fakeImageObj);
        const char listName[64] = "List`1";
        const char arrName[64]  = "Enemy[]";
        const char elemName[64] = "Enemy";
        const char badName[64]  = "\x01\x02";

        FakeKlass elemKlass{knownImage, 0, reinterpret_cast<std::uintptr_t>(elemName), 0};
        elemKlass.elementClass = reinterpret_cast<std::uintptr_t>(&elemKlass);

        FakeKlass genericKlass{knownImage, 0, reinterpret_cast<std::uintptr_t>(listName), 0};
        genericKlass.elementClass = reinterpret_cast<std::uintptr_t>(&genericKlass);

        FakeKlass arrayKlass{knownImage, reinterpret_cast<std::uintptr_t>(&elemKlass),
                             reinterpret_cast<std::uintptr_t>(arrName), 0};

        // Jagged / generic array: List<T>[] whose element is genericKlass (not in TypeDef set,
        // but carries knownImage).
        FakeKlass genericArrayKlass{knownImage, reinterpret_cast<std::uintptr_t>(&genericKlass),
                                    reinterpret_cast<std::uintptr_t>(arrName), 0};

        FakeKlass badImageKlass{0xDEADBEEFu, 0, reinterpret_cast<std::uintptr_t>(listName), 0};
        badImageKlass.elementClass = reinterpret_cast<std::uintptr_t>(&badImageKlass);

        FakeKlass badNameKlass{knownImage, 0, reinterpret_cast<std::uintptr_t>(badName), 0};
        badNameKlass.elementClass = reinterpret_cast<std::uintptr_t>(&badNameKlass);

        auto readPtr = [](std::uintptr_t a, std::uintptr_t& out) -> bool {
            return Discrete::Memory::SafeReadBytes(reinterpret_cast<const void*>(a), &out, sizeof(out));
        };
        auto readBytes = [](std::uintptr_t a, void* dst, std::size_t n) -> bool {
            return Discrete::Memory::SafeReadBytes(reinterpret_cast<const void*>(a), dst, n);
        };
        auto containsImage = [knownImage](std::uintptr_t img) -> bool {
            return img == knownImage;
        };
        const auto elemAddr = reinterpret_cast<std::uintptr_t>(&elemKlass);
        auto containsClass = [elemAddr](std::uintptr_t k) -> bool {
            return k == elemAddr;
        };

        bool isArr = false;
        std::uintptr_t outElem = 0;

        // Generic instantiation (List<T>): accepted, isArray == false.
        CHECK(ValidateDynamicKlassMemory(
            reinterpret_cast<std::uintptr_t>(&genericKlass), offs,
            readPtr, readBytes, containsImage, containsClass, isArr, outElem));
        CHECK(!isArr);
        CHECK(outElem == reinterpret_cast<std::uintptr_t>(&genericKlass));

        // Array of TypeDef class (Enemy[]): accepted, isArray == true.
        CHECK(ValidateDynamicKlassMemory(
            reinterpret_cast<std::uintptr_t>(&arrayKlass), offs,
            readPtr, readBytes, containsImage, containsClass, isArr, outElem));
        CHECK(isArr);
        CHECK(outElem == elemAddr);

        // Array of generic class (List<T>[]): accepted, isArray == true.
        CHECK(ValidateDynamicKlassMemory(
            reinterpret_cast<std::uintptr_t>(&genericArrayKlass), offs,
            readPtr, readBytes, containsImage, containsClass, isArr, outElem));
        CHECK(isArr);
        CHECK(outElem == reinterpret_cast<std::uintptr_t>(&genericKlass));

        // Invalid image, control-char name, misaligned ptr, null ptr: all rejected.
        CHECK(!ValidateDynamicKlassMemory(
            reinterpret_cast<std::uintptr_t>(&badImageKlass), offs,
            readPtr, readBytes, containsImage, containsClass, isArr, outElem));
        CHECK(!ValidateDynamicKlassMemory(
            reinterpret_cast<std::uintptr_t>(&badNameKlass), offs,
            readPtr, readBytes, containsImage, containsClass, isArr, outElem));
        CHECK(!ValidateDynamicKlassMemory(
            reinterpret_cast<std::uintptr_t>(&genericKlass) + 4u, offs,
            readPtr, readBytes, containsImage, containsClass, isArr, outElem));
        CHECK(!ValidateDynamicKlassMemory(
            0u, offs, readPtr, readBytes, containsImage, containsClass, isArr, outElem));
    }

    // 5. SelectContainingEntry: rejects neighbor hits, backtracks over embedded headers.
    {
        struct FakeEntry {
            std::uintptr_t base;
            std::size_t    extent;
        };
        std::vector<FakeEntry> bases = {
            {0x1000u, 0x20u},   // small object A: [0x1000, 0x1020)
            {0x2000u, 0x200u},  // large object Q: [0x2000, 0x2200)
            {0x2080u, 0x18u},   // embedded false-positive header inside Q: [0x2080, 0x2098)
            {0x3000u, 0u},      // object with unknown extent (0)
        };
        auto extFn = [](const FakeEntry& e) { return e.extent; };

        // addr=0x1038 sits past object A's end (0x1020) -> MUST NOT match A!
        auto missNeighbor = SelectContainingEntry(bases, 0x1038u, 0x1038u, 0x0100u, extFn);
        CHECK(!missNeighbor.found);

        // Exact boundary of A: 0x101F hits A, 0x1020 misses A.
        auto hitEdge = SelectContainingEntry(bases, 0x101Fu, 0x1018u, 0x0100u, extFn);
        CHECK(hitEdge.found && hitEdge.entry.base == 0x1000u && hitEdge.nextBase == 0x2000u);
        auto missEdge = SelectContainingEntry(bases, 0x1020u, 0x1020u, 0x0100u, extFn);
        CHECK(!missEdge.found);

        // Embedded false-positive at 0x2080 (extent 0x18) does NOT hide enclosing Q at 0x2000
        // when querying 0x2100 -> backtracks to Q!
        auto hitEnclosing = SelectContainingEntry(bases, 0x2100u, 0x2100u, 0x1100u, extFn);
        CHECK(hitEnclosing.found && hitEnclosing.entry.base == 0x2000u && hitEnclosing.extent == 0x200u);

        // Unknown extent (0) still matches within the backward window.
        auto hitUnknown = SelectContainingEntry(bases, 0x3040u, 0x3040u, 0x2100u, extFn);
        CHECK(hitUnknown.found && hitUnknown.entry.base == 0x3000u);
    }
}

// ============================================================================
// Per-connection cancel tokens & atomic token state
// ============================================================================
void Test_AM1_PerClientScanCancelAndAtomicState() {
    namespace SC = Discrete::ScanCancel;

    CHECK(SC::CurrentToken().OwnerPid() == 0u);
    CHECK(SC::CurrentToken().ActiveCount() == 0ull);
    CHECK(!SC::IsCancelRequested());

    // With no scan running nothing is cancelled, and nothing stays armed.
    CHECK(SC::RequestCancelAll() == 0u);
    CHECK(!SC::IsCancelRequested());

    // Four connections: two of one client program, one each of two others.
    SC::ClientToken uiBulk(100u);
    SC::ClientToken uiInteractive(100u);
    SC::ClientToken bridge(200u);
    SC::ClientToken unknown(0u);

    std::atomic<int>  entered{0};
    std::atomic<bool> release{false};
    auto client = [&](SC::ClientToken& token, bool scans) {
        return std::thread([&, scans]() {
            SC::ClientSlotGuard slot(token);
            CHECK(&SC::CurrentToken() == &token);
            if (scans) {
                SC::Scope outer;
                SC::Scope inner;
                CHECK(token.ActiveCount() == 2ull);
                entered.fetch_add(1);
                while (!release.load()) ::Sleep(1);
            } else {
                entered.fetch_add(1);
                while (!release.load()) ::Sleep(1);
            }
            // The last scope clears the flag: it cannot leak into the next scan.
            CHECK(token.ActiveCount() == 0ull);
            CHECK(!SC::IsCancelRequested());
        });
    };
    std::thread t1 = client(uiBulk, true);
    std::thread t2 = client(uiInteractive, false);
    std::thread t3 = client(bridge, true);
    std::thread t4 = client(unknown, true);
    while (entered.load() < 4) ::Sleep(1);

    // A connection without a scan has nothing to cancel.
    CHECK(!uiInteractive.RequestCancel());

    // Cancel by program reaches its other connection and no other program.
    CHECK(SC::RequestCancelForOwner(uiInteractive.OwnerPid()) == 1u);
    CHECK(uiBulk.IsCancelRequested());
    CHECK(!bridge.IsCancelRequested());
    CHECK(!unknown.IsCancelRequested());

    // An unknown program does not match a known one.
    CHECK(SC::RequestCancelForOwner(0u) == 1u);
    CHECK(unknown.IsCancelRequested());
    CHECK(!bridge.IsCancelRequested());

    // Cancel by connection.
    CHECK(bridge.RequestCancel());
    CHECK(bridge.IsCancelRequested());
    CHECK(SC::RequestCancelForOwner(300u) == 0u);

    release.store(true);
    t1.join(); t2.join(); t3.join(); t4.join();

    // Connections that are gone are no longer reachable.
    CHECK(SC::RequestCancelAll() == 0u);

    // Pool threads poll the token of the thread that started the pool.
    {
        SC::ClientToken token(1u);
        SC::ClientSlotGuard slot(token);
        SC::Scope scope;
        CHECK(token.RequestCancel());
        std::atomic<int> sawCancel{0};
        Discrete::Memory::Detail::RunIndexedWorkerPool(3, [&](unsigned int) {
            if (SC::IsCancelRequested()) sawCancel.fetch_add(1);
        });
        CHECK(sawCancel.load() == 3);
    }

    // Race: concurrent Scope enter/exit vs RequestCancel must never leave an armed
    // cancel flag once all scopes have exited.
    std::atomic<bool> done{false};
    SC::ClientToken raced(1u);
    SC::ClientSlotGuard slot(raced);
    std::thread canceller([&]() {
        while (!done.load(std::memory_order_relaxed)) {
            raced.RequestCancel();
        }
    });
    for (int i = 0; i < 20000; ++i) {
        SC::Scope s;
    }
    done.store(true, std::memory_order_relaxed);
    canceller.join();
    CHECK(raced.ActiveCount() == 0ull);
    CHECK(!SC::IsCancelRequested());
}

// ============================================================================
// PipeLineBuffer preserves pipelined bytes & caps line size
// ============================================================================
void Test_AM2_PipeLineBufferPreservesPipelinedBytes() {
    using Discrete::PipeFraming::LineBuffer;

    // 1. Two pipelined JSON-RPC lines delivered in a single ReadFile chunk.
    {
        LineBuffer lb;
        const char chunk[] = "{\"id\":1,\"cmd\":\"a\"}\n{\"id\":2,\"cmd\":\"b\"}\n";
        lb.Append(chunk, sizeof(chunk) - 1u);

        std::string line;
        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::LineReady);
        CHECK(line == "{\"id\":1,\"cmd\":\"a\"}");
        CHECK(lb.PendingBytes() > 0u);

        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::LineReady);
        CHECK(line == "{\"id\":2,\"cmd\":\"b\"}");
        CHECK(lb.PendingBytes() == 0u);

        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::NeedMore);
    }

    // 2. Lines split arbitrarily across multiple ReadFile chunks + CRLF stripping.
    {
        LineBuffer lb;
        std::string line;

        const char p1[] = "{\"id\":1";
        lb.Append(p1, sizeof(p1) - 1u);
        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::NeedMore);

        const char p2[] = ",\"x\":10}\r\n{\"id\":2";
        lb.Append(p2, sizeof(p2) - 1u);
        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::LineReady);
        CHECK(line == "{\"id\":1,\"x\":10}");
        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::NeedMore);

        const char p3[] = ",\"x\":20}\r\n";
        lb.Append(p3, sizeof(p3) - 1u);
        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::LineReady);
        CHECK(line == "{\"id\":2,\"x\":20}");
        CHECK(lb.PendingBytes() == 0u);
    }

    // 3. Empty lines interspersed with real lines do not swallow following lines.
    {
        LineBuffer lb;
        const char chunk[] = "\n\r\n{\"id\":3}\n";
        lb.Append(chunk, sizeof(chunk) - 1u);

        std::string line;
        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::LineReady);
        CHECK(line.empty());
        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::LineReady);
        CHECK(line.empty());
        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::LineReady);
        CHECK(line == "{\"id\":3}");
        CHECK(lb.PendingBytes() == 0u);
    }

    // 4. Max-size cap: exact cap succeeds; cap + 1 reports TooLarge.
    {
        LineBuffer lb(16u);
        std::string line;
        const std::string exact = std::string(16u, 'A') + "\n";
        lb.Append(exact.data(), exact.size());
        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::LineReady);
        CHECK(line.size() == 16u);

        // Nothing is reported, and nothing is stored, before the oversized
        // line's own '\n' has arrived.
        const std::string overNoNl(17u, 'B');
        lb.Append(overNoNl.data(), overNoNl.size());
        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::NeedMore);
        CHECK(lb.PendingBytes() == 0u);

        const std::string tail = std::string(3u, 'C') + "\n{\"ok\":1}\n";
        lb.Append(tail.data(), tail.size());
        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::TooLarge);
        // The next line decodes cleanly, and the cap starts over for it.
        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::LineReady);
        CHECK(line == "{\"ok\":1}");

        const std::string overWithNl = std::string(17u, 'D') + "\n";
        lb.Append(overWithNl.data(), overWithNl.size());
        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::TooLarge);
        CHECK(lb.TryPopLine(line) == LineBuffer::ExtractStatus::NeedMore);
    }

    // 5. a line that never ends is given up on, not read forever.
    {
        LineBuffer lb(16u, 64u);
        std::string line;
        const std::string chunk(20u, 'E');
        auto st = LineBuffer::ExtractStatus::NeedMore;
        int appended = 0;
        while (st == LineBuffer::ExtractStatus::NeedMore && appended < 100) {
            lb.Append(chunk.data(), chunk.size());
            ++appended;
            st = lb.TryPopLine(line);
        }
        CHECK(st == LineBuffer::ExtractStatus::Flooded);
        CHECK(appended == 4);
    }
}

// ============================================================================
// AVX2 string-scan scalar tail preserves non-dividing stride grid
// ============================================================================
void Test_AM11_StringScanAvx2TailAlignment() {
    using namespace Discrete::Memory;

    // 1. Buffer of 60 bytes with stride=6 and needle="XY".
    //    AVX2 covers [0, 32) -> hits at 0, 6, 12, 18, 24, 30.
    //    Scalar tail MUST resume at 36 (NOT 32!), so:
    //      - unaligned decoy at 32 is NOT matched,
    //      - aligned hit at 36 and 48 ARE matched.
    {
        std::vector<std::uint8_t> buf(60, static_cast<std::uint8_t>('.'));
        const std::uint8_t needle[2] = {'X', 'Y'};
        // Place decoy at 32 (off stride=6 grid) and real hits at 30, 36, 48.
        buf[30] = 'X'; buf[31] = 'Y';
        buf[32] = 'X'; buf[33] = 'Y';  // off-grid!
        buf[36] = 'X'; buf[37] = 'Y';
        buf[48] = 'X'; buf[49] = 'Y';

        std::vector<StringScanCandidate> hits;
        CHECK(ScanStringSpan(buf.data(), buf.size(), needle, 2, /*stride=*/6, hits, 64));
        CHECK(hits.size() == 3u);
        if (hits.size() == 3u) {
            CHECK(static_cast<std::size_t>(
                static_cast<const std::uint8_t*>(hits[0].addr) - buf.data()) == 30u);
            CHECK(static_cast<std::size_t>(
                static_cast<const std::uint8_t*>(hits[1].addr) - buf.data()) == 36u);
            CHECK(static_cast<std::size_t>(
                static_cast<const std::uint8_t*>(hits[2].addr) - buf.data()) == 48u);
        }
    }

    // 2. Exhaustive oracle comparison across non-dividing and >32 strides
    //    and varied tail lengths (sizes 33..95).
    {
        const std::uint8_t needle[3] = {'A', 'B', 'C'};
        const std::size_t strides[] = {1, 2, 3, 4, 5, 6, 7, 8, 12, 16, 32, 33, 64};

        // Construct a dense buffer where "ABC" occurs at every possible offset
        // via overlapping/non-overlapping placements using a 1-byte needle and
        // 3-byte needle.
        std::vector<std::uint8_t> dense(96);
        for (std::size_t k = 0; k < dense.size(); ++k) {
            dense[k] = static_cast<std::uint8_t>((k % 3 == 0) ? 'A' : ((k % 3 == 1) ? 'B' : 'C'));
        }
        // Also test a buffer of all 'A's with needle "AA" so EVERY offset matches
        // the byte pattern — any grid drift immediately shows up!
        std::vector<std::uint8_t> allA(96, static_cast<std::uint8_t>('A'));
        const std::uint8_t aa[2] = {'A', 'A'};

        bool allMatchedOracle = true;
        for (std::size_t stride : strides) {
            for (std::size_t sz = 33; sz <= 95; sz += 7) {
                // Compare against scalar reference on `allA` with needle "AA".
                std::vector<std::size_t> expected;
                for (std::size_t i = 0; i + 2 <= sz; i += stride) expected.push_back(i);

                std::vector<StringScanCandidate> got;
                ScanStringSpan(allA.data(), sz, aa, 2, stride, got, 1024);
                if (got.size() != expected.size()) {
                    allMatchedOracle = false;
                } else {
                    for (std::size_t j = 0; j < got.size(); ++j) {
                        const auto off = static_cast<std::size_t>(
                            static_cast<const std::uint8_t*>(got[j].addr) - allA.data());
                        if (off != expected[j]) {
                            allMatchedOracle = false;
                            break;
                        }
                    }
                }

                // Compare against scalar reference on `dense` with needle "ABC".
                std::vector<std::size_t> exp3;
                for (std::size_t i = 0; i + 3 <= sz; i += stride) {
                    if (std::memcmp(dense.data() + i, needle, 3) == 0) exp3.push_back(i);
                }
                std::vector<StringScanCandidate> got3;
                ScanStringSpan(dense.data(), sz, needle, 3, stride, got3, 1024);
                if (got3.size() != exp3.size()) {
                    allMatchedOracle = false;
                } else {
                    for (std::size_t j = 0; j < got3.size(); ++j) {
                        const auto off = static_cast<std::size_t>(
                            static_cast<const std::uint8_t*>(got3[j].addr) - dense.data());
                        if (off != exp3[j]) {
                            allMatchedOracle = false;
                            break;
                        }
                    }
                }
            }
        }
        CHECK(allMatchedOracle);
    }
}

void Test_CM3_ClampMainThreadTimeoutMs() {
    using namespace Discrete::MainThreadDispatcher;
    CHECK(ClampMainThreadTimeoutMs((std::numeric_limits<std::int32_t>::min)()) == kMinMainThreadTimeoutMs);
    CHECK(ClampMainThreadTimeoutMs(-500)      == kMinMainThreadTimeoutMs);
    CHECK(ClampMainThreadTimeoutMs(-1)        == kMinMainThreadTimeoutMs);
    CHECK(ClampMainThreadTimeoutMs(0)         == kMinMainThreadTimeoutMs);
    CHECK(ClampMainThreadTimeoutMs(1)         == 1);
    CHECK(ClampMainThreadTimeoutMs(5000)      == 5000);
    CHECK(ClampMainThreadTimeoutMs(60000)     == kMaxMainThreadTimeoutMs);
    CHECK(ClampMainThreadTimeoutMs(60001)     == kMaxMainThreadTimeoutMs);
    CHECK(ClampMainThreadTimeoutMs((std::numeric_limits<std::int32_t>::max)()) == kMaxMainThreadTimeoutMs);
}

// ============================================================================
// Indexed worker pool exception safety, thread-local ScanThreadCapScope isolation,
// and cooperative ScanCancel abort on pointer scan
// ============================================================================
void Test_BM10_AL15_CM1_IndexedPoolThreadCapAndCancel() {
    using namespace Discrete::Memory;
    using namespace Discrete::Memory::Detail;

    // 1. RunIndexedWorkerPool: normal parallel run partitions all 200 items cleanly.
    {
        constexpr std::size_t kItems = 200;
        constexpr unsigned int kThreads = 4;
        std::vector<std::vector<std::size_t>> perThread(kThreads);
        std::vector<std::size_t> qScanned(kThreads, 0);
        std::atomic<std::size_t> next{0};

        RunIndexedWorkerPool(kThreads, [&](unsigned int tid) {
            std::size_t localCount = 0;
            for (;;) {
                const std::size_t idx = next.fetch_add(1, std::memory_order_relaxed);
                if (idx >= kItems) break;
                perThread[tid].push_back(idx);
                ++localCount;
            }
            qScanned[tid] += localCount;
        });

        std::size_t totalQ = 0;
        std::vector<std::size_t> merged;
        for (unsigned int t = 0; t < kThreads; ++t) {
            totalQ += qScanned[t];
            merged.insert(merged.end(), perThread[t].begin(), perThread[t].end());
        }
        std::sort(merged.begin(), merged.end());
        CHECK(totalQ == kItems);
        CHECK(merged.size() == kItems);
        bool allExact = (merged.size() == kItems);
        for (std::size_t i = 0; allExact && i < kItems; ++i) {
            if (merged[i] != i) allExact = false;
        }
        CHECK(allExact);
    }

    // 2. RunIndexedWorkerPool: mid-pool std::system_error joins started workers
    //    and drains remaining items inline on slot 0 without overwriting slot 0's
    //    earlier counts or calling std::terminate.
    {
        constexpr std::size_t kItems = 200;
        constexpr unsigned int kThreads = 4;
        std::vector<std::vector<std::size_t>> perThread(kThreads);
        std::vector<std::size_t> qScanned(kThreads, 0);
        std::atomic<std::size_t> next{0};
        std::atomic<bool> firstHasItems{false};
        unsigned int spawnCount = 0;

        RunIndexedWorkerPool(
            kThreads,
            [&](unsigned int tid) {
                std::size_t localCount = 0;
                // Slot 0 holds items of its own before the fallback drains into it too.
                while (tid != 0 && !firstHasItems) std::this_thread::yield();
                for (;;) {
                    const std::size_t idx = next.fetch_add(1, std::memory_order_relaxed);
                    if (idx >= kItems) break;
                    perThread[tid].push_back(idx);
                    ++localCount;
                    if (localCount == 10 && tid == 0) break;
                }
                firstHasItems = true;
                qScanned[tid] += localCount;
            },
            [&](auto&& fn) -> std::thread {
                if (spawnCount++ == 2) {
                    throw std::system_error(
                        std::make_error_code(std::errc::resource_unavailable_try_again),
                        "simulated x86 thread exhaustion");
                }
                return std::thread(std::forward<decltype(fn)>(fn));
            });

        std::size_t totalQ = 0;
        std::vector<std::size_t> merged;
        for (unsigned int t = 0; t < kThreads; ++t) {
            totalQ += qScanned[t];
            merged.insert(merged.end(), perThread[t].begin(), perThread[t].end());
        }
        std::sort(merged.begin(), merged.end());
        CHECK(totalQ == kItems);
        CHECK(merged.size() == kItems);
        CHECK(qScanned[0] >= 10u);
    }

    // 3. RunIndexedWorkerPool: first-thread std::bad_alloc falls back inline on slot 0.
    {
        std::vector<std::size_t> qScanned(4, 0);
        std::atomic<std::size_t> next{0};
        RunIndexedWorkerPool(
            4,
            [&](unsigned int tid) {
                std::size_t c = 0;
                while (next.fetch_add(1, std::memory_order_relaxed) < 50) ++c;
                qScanned[tid] += c;
            },
            [](auto&&) -> std::thread { throw std::bad_alloc(); });
        CHECK(qScanned[0] == 50u);
    }

    // 4. RunIndexedWorkerPool: a worker-body exception is reported once the other
    //    workers are done, on a pool thread and inline alike.
    for (unsigned int threads : {3u, 1u}) {
        std::atomic<unsigned int> completed{0};
        bool reported = false;
        try {
            RunIndexedWorkerPool(threads, [&](unsigned int tid) {
                if (tid == threads - 1) throw std::bad_alloc();
                completed.fetch_add(1, std::memory_order_relaxed);
            });
        } catch (const ScanWorkerFailed&) {
            reported = true;
        }
        CHECK(completed.load() == threads - 1);
        CHECK(reported);
    }

    // 5. ScanThreadCapScope is strictly thread-local and nests cleanly.
    {
        CHECK(GetScanThreadCap() == 0u);
        ScanThreadCapScope mainCap(1u);
        CHECK(GetScanThreadCap() == 1u);
        CHECK(EffectiveScanThreads() == 1u);

        bool otherSawUncapped = false;
        bool otherNestedOk    = false;
        std::thread other([&]() {
            otherSawUncapped = (GetScanThreadCap() == 0u) &&
                               (EffectiveScanThreads() == ScanThreadCount());
            {
                ScanThreadCapScope outer(2u);
                const bool s1 = (GetScanThreadCap() == 2u);
                {
                    ScanThreadCapScope inner(1u);
                    otherNestedOk = s1 && (GetScanThreadCap() == 1u) && (EffectiveScanThreads() == 1u);
                }
                otherNestedOk = otherNestedOk && (GetScanThreadCap() == 2u);
            }
            otherNestedOk = otherNestedOk && (GetScanThreadCap() == 0u);
        });
        other.join();

        CHECK(otherSawUncapped);
        CHECK(otherNestedOk);
        // Main thread's cap was untouched by the other thread's scopes.
        CHECK(GetScanThreadCap() == 1u);
        CHECK(EffectiveScanThreads() == 1u);
    }
    CHECK(GetScanThreadCap() == 0u);

    // 6. ScanForPointer honours a cancelled ScanCancel::Scope and recovers cleanly
    //    after the scope exits.
    {
        void* page = ::VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        CHECK(page != nullptr);
        if (page != nullptr) {
            const std::uintptr_t sentinel =
                static_cast<std::uintptr_t>(sizeof(void*) == 8 ? 0x13579BDF2468ACE0ull : 0x2468ACE0u);
            auto* slot = reinterpret_cast<std::uintptr_t*>(static_cast<std::uint8_t*>(page) + 64);
            *slot = sentinel;

            {
                Discrete::ScanCancel::Scope scope;
                Discrete::ScanCancel::CurrentToken().RequestCancel();
                CHECK(Discrete::ScanCancel::IsCancelRequested());
                auto cancelledMatches = ScanForPointer(sentinel, 16, nullptr, {}, true);
                CHECK(cancelledMatches.empty());
            }
            // Scope exit atomically clears cancel bit; subsequent uncancelled scan finds it.
            CHECK(!Discrete::ScanCancel::IsCancelRequested());
            {
                Discrete::ScanCancel::Scope scope;
                auto liveMatches = ScanForPointer(sentinel, 16, nullptr, {}, true);
                bool foundOurSlot = false;
                for (const void* p : liveMatches) {
                    if (p == static_cast<const void*>(slot)) { foundOurSlot = true; break; }
                }
                CHECK(foundOurSlot);
            }
            ::VirtualFree(page, 0, MEM_RELEASE);
        }
    }
}

// ============================================================================
// Wall-clock detour/client drain deadline, AbortPending & Shutdown waking stalled
// SubmitAndWait workers, and inline main-thread flag
// ============================================================================
void Test_AM7_AM8_AL16_TeardownAndMainThreadDispatcher() {
    using namespace Discrete::MainThreadDispatcher;

    // 1. WaitUntilZeroWithDeadline returns true immediately on zero, drains when a
    //    side thread decrements to 0, and respects the real wall-clock timeout when
    //    stuck (no timer-tick inflation).
    {
        std::atomic<int> zero{0};
        CHECK(WaitUntilZeroWithDeadline(zero, 2000, 1));

        std::atomic<int> busy{1};
        std::thread releaser([&busy]() {
            ::Sleep(30);
            busy.fetch_sub(1, std::memory_order_release);
        });
        const std::uint64_t t0 = ::GetTickCount64();
        CHECK(WaitUntilZeroWithDeadline(busy, 2000, 1));
        CHECK((::GetTickCount64() - t0) < 1000u);
        releaser.join();

        std::atomic<int> stuck{1};
        const std::uint64_t t1 = ::GetTickCount64();
        CHECK(!WaitUntilZeroWithDeadline(stuck, 80, 1));
        const std::uint64_t elapsed = ::GetTickCount64() - t1;
        CHECK(elapsed >= 60u && elapsed < 500u);
    }

    // 2. Inline main-thread SubmitAndWait sets and restores
    //    IsCurrentlyDrainingOnMainThread() on both normal return and exception.
    CHECK(Init());
    CHECK(IsInitialized());
    CHECK(GetMainThreadId() == ::GetCurrentThreadId());
    CHECK(!IsCurrentlyDrainingOnMainThread());
    {
        bool sawInside = false;
        DispatchResult dr = SubmitAndWait([&sawInside]() {
            sawInside = IsCurrentlyDrainingOnMainThread();
        }, 5000);
        CHECK(dr.ok);
        CHECK(dr.diagnostic_path == "inline_main_thread");
        CHECK(sawInside);
        CHECK(!IsCurrentlyDrainingOnMainThread());
    }
    {
        bool sawInside = false;
        DispatchResult dr = SubmitAndWait([&sawInside]() {
            sawInside = IsCurrentlyDrainingOnMainThread();
            throw std::runtime_error("boom");
        }, 5000);
        CHECK(!dr.ok);
        CHECK(dr.diagnostic_path == "inline_threw");
        CHECK(sawInside);
        CHECK(!IsCurrentlyDrainingOnMainThread());
    }

    // 3. AbortPending() wakes a worker blocked in SubmitAndWait(30000) immediately
    //    without disabling the dispatcher.
    {
        std::atomic<bool> workRan{false};
        DispatchResult workerResult{};
        std::uint64_t workerElapsed = 0;
        std::thread worker([&]() {
            const std::uint64_t start = ::GetTickCount64();
            workerResult = SubmitAndWait([&workRan]() { workRan.store(true); }, 30000);
            workerElapsed = ::GetTickCount64() - start;
        });

        const std::uint64_t waitStart = ::GetTickCount64();
        while (GetStats().queue_depth == 0 && (::GetTickCount64() - waitStart) < 2000u) {
            ::Sleep(1);
        }
        CHECK(GetStats().queue_depth == 1u);
        AbortPending();
        worker.join();

        CHECK(!workerResult.ok);
        CHECK(workerResult.timed_out);
        CHECK(!workRan.load());
        CHECK(workerElapsed < 2000u);
        CHECK(IsInitialized());
        CHECK(GetStats().queue_depth == 0u);
    }

    // 4. Shutdown() wakes a stalled worker immediately and rejects any subsequent
    //    SubmitAndWait with uninitialized; Init() can re-arm it.
    {
        std::atomic<bool> workRan{false};
        DispatchResult workerResult{};
        std::uint64_t workerElapsed = 0;
        std::thread worker([&]() {
            const std::uint64_t start = ::GetTickCount64();
            workerResult = SubmitAndWait([&workRan]() { workRan.store(true); }, 30000);
            workerElapsed = ::GetTickCount64() - start;
        });

        const std::uint64_t waitStart = ::GetTickCount64();
        while (GetStats().queue_depth == 0 && (::GetTickCount64() - waitStart) < 2000u) {
            ::Sleep(1);
        }
        CHECK(GetStats().queue_depth == 1u);
        Shutdown();
        worker.join();

        CHECK(!workerResult.ok);
        CHECK(workerResult.timed_out);
        CHECK(!workRan.load());
        CHECK(workerElapsed < 2000u);
        CHECK(!IsInitialized());

        DispatchResult afterShutdown = SubmitAndWait([]() {}, 5000);
        CHECK(!afterShutdown.ok);
        CHECK(afterShutdown.diagnostic_path == "uninitialized");
    }
}

// ============================================================================
// Named-pipe security (PIPE_REJECT_REMOTE_CLIENTS, protected user+SYSTEM DACL,
// FILE_FLAG_FIRST_PIPE_INSTANCE conflict) & module OwnsInit
// ============================================================================
void Test_AM3_AM4_PipeSecurityAndInitOwnership() {
    using namespace Discrete::PipeSecurity;

    // 1. Flags enforce remote rejection and first-instance ownership.
    CHECK((MakePipeMode() & PIPE_REJECT_REMOTE_CLIENTS) != 0u);
    CHECK((MakePipeOpenMode(true) & FILE_FLAG_FIRST_PIPE_INSTANCE) != 0u);
    CHECK((MakePipeOpenMode(false) & FILE_FLAG_FIRST_PIPE_INSTANCE) == 0u);

    // 2. SDDL restricts access to SYSTEM + current user (protected DACL).
    ScopedPipeSecurityAttributes pipeSec;
    CHECK(pipeSec.IsValid());
    CHECK(pipeSec.Get() != nullptr);
    CHECK(pipeSec.Sddl().rfind(L"D:P(A;;GA;;;SY)(A;;GA;;;", 0) == 0);
    CHECK(pipeSec.Sddl().find(L";;;WD)") == std::wstring::npos);
    CHECK(pipeSec.Sddl().find(L";;;AU)") == std::wstring::npos);

    // Verify protected DACL bit is set on the parsed SECURITY_DESCRIPTOR.
    SECURITY_DESCRIPTOR_CONTROL sdCtrl = 0;
    DWORD sdRev = 0;
    CHECK(::GetSecurityDescriptorControl(pipeSec.Get()->lpSecurityDescriptor, &sdCtrl, &sdRev) != FALSE);
    CHECK((sdCtrl & SE_DACL_PROTECTED) != 0);

    // 3. Real kernel pipe creation — first instance succeeds, duplicate
    //    FIRST_PIPE_INSTANCE fails with ERROR_ACCESS_DENIED, second regular
    //    instance succeeds, and a local same-user client connects cleanly.
    wchar_t pipeName[128];
    ::_snwprintf_s(pipeName, _countof(pipeName), _TRUNCATE,
                   L"\\\\.\\pipe\\DiscreteSecurityTest_%lu_%llu",
                   ::GetCurrentProcessId(),
                   static_cast<unsigned long long>(::GetTickCount64()));

    HANDLE hFirst = ::CreateNamedPipeW(
        pipeName,
        MakePipeOpenMode(/*firstInstance=*/true),
        MakePipeMode(),
        2, 4096, 4096, 0, pipeSec.Get());
    CHECK(hFirst != INVALID_HANDLE_VALUE);

    if (hFirst != INVALID_HANDLE_VALUE) {
        // Attempting another FIRST_PIPE_INSTANCE on the same name MUST fail with ERROR_ACCESS_DENIED.
        HANDLE hConflict = ::CreateNamedPipeW(
            pipeName,
            MakePipeOpenMode(/*firstInstance=*/true),
            MakePipeMode(),
            2, 4096, 4096, 0, pipeSec.Get());
        const DWORD conflictErr = ::GetLastError();
        CHECK(hConflict == INVALID_HANDLE_VALUE);
        CHECK(conflictErr == ERROR_ACCESS_DENIED);
        if (hConflict != INVALID_HANDLE_VALUE) ::CloseHandle(hConflict);

        // Subsequent instance without FIRST_PIPE_INSTANCE succeeds.
        HANDLE hSecond = ::CreateNamedPipeW(
            pipeName,
            MakePipeOpenMode(/*firstInstance=*/false),
            MakePipeMode(),
            2, 4096, 4096, 0, pipeSec.Get());
        CHECK(hSecond != INVALID_HANDLE_VALUE);

        // Same-user local client can connect to the secured pipe.
        HANDLE hClient = ::CreateFileW(
            pipeName, GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
        CHECK(hClient != INVALID_HANDLE_VALUE);
        if (hClient != INVALID_HANDLE_VALUE) ::CloseHandle(hClient);

        if (hSecond != INVALID_HANDLE_VALUE) ::CloseHandle(hSecond);
        ::CloseHandle(hFirst);
    }

    // 4. Module single-init ownership gate defaults false and toggles cleanly.
    CHECK(Discrete::ModuleLifecycle::kErrNotOwner != 0);
    CHECK(!Discrete::ModuleLifecycle::OwnsInit());
    Discrete::ModuleLifecycle::SetOwnsInit(true);
    CHECK(Discrete::ModuleLifecycle::OwnsInit());
    Discrete::ModuleLifecycle::SetOwnsInit(false);
    CHECK(!Discrete::ModuleLifecycle::OwnsInit());
}

// Raw SEH read leaf using our MemoryAccessExceptionFilter directly (without an
// IsReadable pre-check, simulating a TOCTOU / stale-cache hit on a PAGE_GUARD page
// or a C++ exception inside a guarded call).
#pragma warning(push)
#pragma warning(disable: 4509)
bool TestRawReadWithFilter(const void* src, void* dst, std::size_t n) noexcept {
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (Discrete::Seh::MemoryAccessExceptionFilter(
                    GetExceptionCode(), GetExceptionInformation())) {
        return false;
    }
}

enum class RuntimeFault { DivideByZero, IllegalInstruction, CppThrow, AccessViolation };
volatile int g_testZero = 0;

void RaiseRuntimeFault(RuntimeFault kind) {
    switch (kind) {
        case RuntimeFault::DivideByZero:
            g_testZero = 1 / g_testZero;
            break;
        case RuntimeFault::IllegalInstruction:
            ::RaiseException(static_cast<DWORD>(EXCEPTION_ILLEGAL_INSTRUCTION), 0, 0, nullptr);
            break;
        case RuntimeFault::CppThrow:
            throw 42;
        case RuntimeFault::AccessViolation:
            *static_cast<volatile int*>(nullptr) = 1;
            break;
    }
}

// Same shape as the runtime-call shims: noexcept, one call through a pointer.
bool TestRuntimeCall(void (*fn)(RuntimeFault), RuntimeFault kind) noexcept {
    __try {
        fn(kind);
        return true;
    } __except (Discrete::Seh::RuntimeCallExceptionFilter(
                    GetExceptionCode(), GetExceptionInformation())) {
        return false;
    }
}

void TestThrowInsideSehFilter() {
    __try {
        throw std::bad_alloc();
    } __except (Discrete::Seh::MemoryAccessExceptionFilter(
                    GetExceptionCode(), GetExceptionInformation())) {
        // Must NEVER execute for C++ exceptions (0xE06D7363).
    }
}
#pragma warning(pop)

// ============================================================================
// Targeted SEH filter (never swallows C++ bad_alloc, preserves PAGE_GUARD on TOCTOU
// hit) & 64 KiB window-boundary straddle scan parity
// ============================================================================
void Test_AM6_AL14_SehFilterGuardPageAndWindowStraddle() {
    using namespace Discrete::Memory;

    // 1. Filter classification.
    CHECK(Discrete::Seh::MemoryAccessExceptionFilter(EXCEPTION_ACCESS_VIOLATION, nullptr)
          == EXCEPTION_EXECUTE_HANDLER);
    CHECK(Discrete::Seh::MemoryAccessExceptionFilter(EXCEPTION_IN_PAGE_ERROR, nullptr)
          == EXCEPTION_EXECUTE_HANDLER);
    CHECK(Discrete::Seh::MemoryAccessExceptionFilter(0xE06D7363u /*MSVC C++*/, nullptr)
          == EXCEPTION_CONTINUE_SEARCH);
    CHECK(Discrete::Seh::MemoryAccessExceptionFilter(EXCEPTION_BREAKPOINT, nullptr)
          == EXCEPTION_CONTINUE_SEARCH);

    // A fault inside runtime or game code ends the call, not the process.
    for (RuntimeFault kind : {RuntimeFault::DivideByZero, RuntimeFault::IllegalInstruction,
                              RuntimeFault::CppThrow, RuntimeFault::AccessViolation}) {
        CHECK(!TestRuntimeCall(&RaiseRuntimeFault, kind));
    }
    CHECK(Discrete::Seh::RuntimeCallExceptionFilter(
              static_cast<unsigned long>(EXCEPTION_PRIV_INSTRUCTION), nullptr)
          == EXCEPTION_EXECUTE_HANDLER);
    CHECK(Discrete::Seh::RuntimeCallExceptionFilter(
              static_cast<unsigned long>(EXCEPTION_FLT_INVALID_OPERATION), nullptr)
          == EXCEPTION_EXECUTE_HANDLER);
    CHECK(Discrete::Seh::RuntimeCallExceptionFilter(
              static_cast<unsigned long>(EXCEPTION_STACK_OVERFLOW), nullptr)
          == EXCEPTION_CONTINUE_SEARCH);
    CHECK(Discrete::Seh::RuntimeCallExceptionFilter(
              static_cast<unsigned long>(EXCEPTION_BREAKPOINT), nullptr)
          == EXCEPTION_CONTINUE_SEARCH);
    // The memory-read filter must not widen with it.
    CHECK(Discrete::Seh::MemoryAccessExceptionFilter(
              static_cast<unsigned long>(EXCEPTION_INT_DIVIDE_BY_ZERO), nullptr)
          == EXCEPTION_CONTINUE_SEARCH);

    // 2. Real C++ std::bad_alloc propagates cleanly through the SEH filter.
    bool caughtBadAlloc = false;
    try {
        TestThrowInsideSehFilter();
    } catch (const std::bad_alloc&) {
        caughtBadAlloc = true;
    }
    CHECK(caughtBadAlloc);

    // 3. Touching a PAGE_GUARD page via our SEH filter returns false AND restores
    //    PAGE_GUARD on that exact page so guard semantics survive.
    {
        void* guardPage = ::VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE,
                                         PAGE_READWRITE | PAGE_GUARD);
        CHECK(guardPage != nullptr);
        if (guardPage != nullptr) {
            std::uint32_t out = 0;
            CHECK(!TestRawReadWithFilter(guardPage, &out, sizeof(out)));

            MEMORY_BASIC_INFORMATION mbi{};
            CHECK(::VirtualQuery(guardPage, &mbi, sizeof(mbi)) != 0);
            CHECK((mbi.Protect & PAGE_GUARD) != 0);

            ::VirtualFree(guardPage, 0, MEM_RELEASE);
        }
    }

    // 4. Multi-window ScanForValue & ScanForString (>128 KiB region) catch values and
    //    strings straddling the 64 KiB window seam with exact addresses and zero
    //    duplicates.
    {
        constexpr std::size_t kBufSize = 200u * 1024u;
        void* region = ::VirtualAlloc(nullptr, kBufSize, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        CHECK(region != nullptr);
        if (region != nullptr) {
            auto* bytes = static_cast<std::uint8_t*>(region);
            std::memset(bytes, 0x11, kBufSize);

            // Place a unique Int64 straddling the 64 KiB boundary (offset 65533,
            // stride=1) and another straddling the 128 KiB boundary (offset 131070).
            const std::int64_t magicVal = 0x5A3C6E91B2D47F05ll;
            const std::size_t valOff1 = 65533u;
            const std::size_t valOff2 = 131070u;
            std::memcpy(bytes + valOff1, &magicVal, sizeof(magicVal));
            std::memcpy(bytes + valOff2, &magicVal, sizeof(magicVal));

            ValueScanRequest vreq{};
            vreq.dataType  = ValueDataType::Int64;
            vreq.scanType  = ValueScanType::Exact;
            vreq.alignment = 1;
            vreq.limit     = 64;
            std::memcpy(vreq.lo, &magicVal, sizeof(magicVal));

            auto vhits = ScanForValue(vreq, nullptr);
            int found1 = 0, found2 = 0;
            for (const auto& h : vhits) {
                if (h.addr == bytes + valOff1) ++found1;
                if (h.addr == bytes + valOff2) ++found2;
            }
            CHECK(found1 == 1);
            CHECK(found2 == 1);

            // Place a unique 12-byte string straddling the 64 KiB boundary with
            // non-dividing stride=3 (65532 % 3 == 0, spans [65532, 65544) across 65536!).
            const char needleStr[] = "STRADDLE_64K";
            const std::size_t strOff = 65532u;
            std::memcpy(bytes + strOff, needleStr, 12u);

            StringScanRequest sreq{};
            sreq.needle.assign(reinterpret_cast<const std::uint8_t*>(needleStr),
                               reinterpret_cast<const std::uint8_t*>(needleStr) + 12u);
            sreq.alignment = 3;
            sreq.limit     = 64;

            auto shits = ScanForString(sreq, nullptr);
            int foundStr = 0;
            for (const auto& h : shits) {
                if (h.addr == bytes + strOff) ++foundStr;
            }
            CHECK(foundStr == 1);

            // A needle longer than the window overlap, straddling a window seam,
            // with a decoy that differs in its last byte only.
            std::vector<std::uint8_t> longNeedle(9000u);
            for (std::size_t i = 0; i < longNeedle.size(); ++i) {
                longNeedle[i] = static_cast<std::uint8_t>((i * 7u + i / 251u) & 0xFFu);
            }
            const std::size_t realOff  = 60000u;
            const std::size_t decoyOff = 140000u;
            std::memcpy(bytes + realOff, longNeedle.data(), longNeedle.size());
            std::memcpy(bytes + decoyOff, longNeedle.data(), longNeedle.size());
            bytes[decoyOff + longNeedle.size() - 1u] ^= 0xFFu;
            // The first bytes of the needle right before the region end: its tail
            // must not be looked for past the end.
            std::memcpy(bytes + kBufSize - 5000u, longNeedle.data(), 5000u);

            StringScanRequest lreq{};
            lreq.needle    = longNeedle;
            lreq.alignment = 1;
            lreq.limit     = 64;
            int foundReal = 0, foundOther = 0;
            for (const auto& h : ScanForString(lreq, nullptr)) {
                if (h.addr == bytes + realOff && h.length == longNeedle.size()) ++foundReal;
                else if (h.addr >= bytes && h.addr < bytes + kBufSize) ++foundOther;
            }
            CHECK(foundReal == 1);
            CHECK(foundOther == 0);

            ::VirtualFree(region, 0, MEM_RELEASE);
        }
    }

    // 5. the scanners never report their own copies of game memory. A
    //    region full of the target keeps every worker's window full of it too.
    {
        constexpr std::size_t kBufSize = 8u * 1024u * 1024u;
        void* region = ::VirtualAlloc(nullptr, kBufSize, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        CHECK(region != nullptr);
        if (region != nullptr) {
            const std::uintptr_t sentinel = static_cast<std::uintptr_t>(
                sizeof(void*) == 8 ? 0x1B2D3F4A5C6E7081ull : 0x1B2D3F4Aull);
            auto* words = static_cast<std::uintptr_t*>(region);
            const std::size_t wordCount = kBufSize / sizeof(std::uintptr_t);
            std::fill(words, words + wordCount, sentinel);
            std::size_t strays = 0;
            for (int round = 0; round < 8; ++round) {
                for (const void* p : ScanForPointer(sentinel, wordCount * 2u)) {
                    if (p < static_cast<const void*>(words) ||
                        p >= static_cast<const void*>(words + wordCount)) {
                        ++strays;
                    }
                }
            }
            CHECK(strays == 0u);
            ::VirtualFree(region, 0, MEM_RELEASE);
        }
    }
}

// ============================================================================
// Static field storage classification (const/literal & thread-static rejection,
// unified int32 offset) & strict UTF-8 class names
// ============================================================================
void Test_BM4_BM5_StaticFieldStorageAndUtf8Names() {
    using namespace Discrete::ManagedLayout;
    using namespace Discrete::AddressBounds;

    // 1. NormalizeFieldOffset32 produces identical int32_t sentinels on both signed
    //    Mono int and unsigned IL2CPP size_t inputs.
    CHECK(NormalizeFieldOffset32<int>(0) == 0);
    CHECK(NormalizeFieldOffset32<int>(0x18) == 0x18);
    CHECK(NormalizeFieldOffset32<int>(-1) == -1);
    CHECK(NormalizeFieldOffset32<std::size_t>(0u) == 0);
    CHECK(NormalizeFieldOffset32<std::size_t>(0x7FFFFFFFu) == 0x7FFFFFFF);
    CHECK(NormalizeFieldOffset32<std::size_t>(0x80000000u) == -1);
    CHECK(NormalizeFieldOffset32<std::size_t>(static_cast<std::size_t>(-1)) == -1);

    // 2. ClassifyStaticFieldStorage rejects non-static, literal (0x40), and
    //    thread-static (-1) while accepting normal static fields (incl. offset 0).
    CHECK(ClassifyStaticFieldStorage(0x00u, 0x10) == StaticFieldStorageKind::NotStatic);
    CHECK(std::strcmp(StaticFieldStorageReason(StaticFieldStorageKind::NotStatic), "not_static") == 0);

    CHECK(ClassifyStaticFieldStorage(kFieldAttrStatic | kFieldAttrLiteral, 0)
          == StaticFieldStorageKind::Literal);
    CHECK(ClassifyStaticFieldStorage(kFieldAttrStatic | kFieldAttrLiteral, -1)
          == StaticFieldStorageKind::Literal);
    CHECK(std::strcmp(StaticFieldStorageReason(StaticFieldStorageKind::Literal), "literal") == 0);

    CHECK(ClassifyStaticFieldStorage(kFieldAttrStatic, -1)
          == StaticFieldStorageKind::ThreadStatic);
    CHECK(ClassifyStaticFieldStorage(
              kFieldAttrStatic,
              NormalizeFieldOffset32(static_cast<std::size_t>(-1)))
          == StaticFieldStorageKind::ThreadStatic);
    CHECK(std::strcmp(StaticFieldStorageReason(StaticFieldStorageKind::ThreadStatic), "thread_static") == 0);

    CHECK(ClassifyStaticFieldStorage(kFieldAttrStatic, 0) == StaticFieldStorageKind::Regular);
    CHECK(ClassifyStaticFieldStorage(kFieldAttrStatic, 0x24) == StaticFieldStorageKind::Regular);
    CHECK(std::strcmp(StaticFieldStorageReason(StaticFieldStorageKind::Regular), "") == 0);

    // 3. LooksLikePlausibleClassName accepts printable ASCII + valid multibyte UTF-8
    //    (CJK, full-width, ConfuserEx Unicode, 4-byte emoji) and rejects control
    //    chars, malformed/overlong/surrogate UTF-8, and empty / unterminated buffers.
    CHECK(LooksLikePlausibleClassName("PlayerController", 64));
    CHECK(LooksLikePlausibleClassName("List`1<System.Int32>", 64));
    // UTF-8 CJK ("主角資料" = E4 B8 BB E8 A7 92 E8 B3 87 E6 96 99)
    const char cjkName[] = "\xE4\xB8\xBB\xE8\xA7\x92\xE8\xB3\x87\xE6\x96\x99";
    CHECK(LooksLikePlausibleClassName(cjkName, sizeof(cjkName)));
    // UTF-8 Japanese + ASCII ("プレイヤー_Mgr")
    const char jpName[] = "\xE3\x83\x97\xE3\x83\xAC\xE3\x82\xA4\xE3\x83\xA4\xE3\x83\xBC_Mgr";
    CHECK(LooksLikePlausibleClassName(jpName, sizeof(jpName)));
    // 2-byte UTF-8 ("Café")
    const char latin2[] = "Caf\xC3\xA9";
    CHECK(LooksLikePlausibleClassName(latin2, sizeof(latin2)));
    // 4-byte UTF-8 (U+1F600 = F0 9F 98 80)
    const char utf8Four[] = "Sym_\xF0\x9F\x98\x80";
    CHECK(LooksLikePlausibleClassName(utf8Four, sizeof(utf8Four)));

    // Rejections:
    CHECK(!LooksLikePlausibleClassName("", 1));
    const char noNul[4] = {'A', 'B', 'C', 'D'};
    CHECK(!LooksLikePlausibleClassName(noNul, 4));
    CHECK(!LooksLikePlausibleClassName("Bad\x01Name", 16));
    CHECK(!LooksLikePlausibleClassName("Bad\nName", 16));
    CHECK(!LooksLikePlausibleClassName("Bad\x7FName", 16));
    CHECK(!LooksLikePlausibleClassName("\x80" "bareCont", 16));        // stray continuation
    CHECK(!LooksLikePlausibleClassName("\xC0\xAF", 8));                // overlong 2-byte
    CHECK(!LooksLikePlausibleClassName("\xE0\x80\xAF", 8));            // overlong 3-byte
    CHECK(!LooksLikePlausibleClassName("\xED\xA0\x80", 8));            // UTF-16 surrogate U+D800
    CHECK(!LooksLikePlausibleClassName("\xF0\x80\x80\xAF", 8));        // overlong 4-byte
    CHECK(!LooksLikePlausibleClassName("\xF4\x90\x80\x80", 8));        // > U+10FFFF
    CHECK(!LooksLikePlausibleClassName("trunc\xE4\xB8", 16));          // truncated 3-byte
}

// ============================================================================
// MethodInvoker formal-type arg validation, RAII GC-root pinning for string args,
// and safe return classification (Bool / Enum / non-opt-in ValueType -> Unsupported)
// ============================================================================
void Test_BM1_BM2_BM3_MethodInvokeValidationAndGcRoots() {
    using namespace Discrete::Shared;
    constexpr std::uint32_t kMaxStruct = 128u;

    // --- 1. Primitive exact-width matching ---
    {
        FormalParamDescriptor pInt32{"System.Int32", true, false, {}, 4, true};
        auto rOk = ValidateCallArg(InvokeArgKind::Int32, 0, kMaxStruct, pInt32);
        CHECK(rOk.ok && rOk.route == MarshalRoute::ValueSlot);

        CHECK(!ValidateCallArg(InvokeArgKind::Int64, 0, kMaxStruct, pInt32).ok);
        CHECK(!ValidateCallArg(InvokeArgKind::UInt32, 0, kMaxStruct, pInt32).ok);
        CHECK(!ValidateCallArg(InvokeArgKind::Float, 0, kMaxStruct, pInt32).ok);
        CHECK(!ValidateCallArg(InvokeArgKind::Address, 0, kMaxStruct, pInt32).ok);
        CHECK(!ValidateCallArg(InvokeArgKind::Null, 0, kMaxStruct, pInt32).ok);
        CHECK(!ValidateCallArg(InvokeArgKind::String, 0, kMaxStruct, pInt32).ok);

        FormalParamDescriptor pBool{"System.Boolean", true, false, {}, 1, true};
        auto rBool = ValidateCallArg(InvokeArgKind::Bool, 0, kMaxStruct, pBool);
        CHECK(rBool.ok && rBool.route == MarshalRoute::ValueSlot);
        CHECK(!ValidateCallArg(InvokeArgKind::Byte, 0, kMaxStruct, pBool).ok);

        // IntPtr / UIntPtr are CLR value types -> ValueSlot (never DirectPointer)
        FormalParamDescriptor pIntPtr{"System.IntPtr", true, false, {}, static_cast<std::uint32_t>(sizeof(void*)), true};
        auto rPtrAddr = ValidateCallArg(InvokeArgKind::Address, 0, kMaxStruct, pIntPtr);
        CHECK(rPtrAddr.ok && rPtrAddr.route == MarshalRoute::ValueSlot);
        auto rPtrNull = ValidateCallArg(InvokeArgKind::Null, 0, kMaxStruct, pIntPtr);
        CHECK(rPtrNull.ok && rPtrNull.route == MarshalRoute::ValueSlot);
        CHECK(!ValidateCallArg(InvokeArgKind::Int64, 0, kMaxStruct, pIntPtr).ok);

        // Unmanaged pointer (*) -> the pointer itself for Address/Null
        FormalParamDescriptor pRawPtr{"System.Byte*", false, false, {}, 0, false};
        auto rRaw = ValidateCallArg(InvokeArgKind::Address, 0, kMaxStruct, pRawPtr);
        CHECK(rRaw.ok && rRaw.route == MarshalRoute::DirectPointer);
        CHECK(!ValidateCallArg(InvokeArgKind::Int32, 0, kMaxStruct, pRawPtr).ok);

        // By-ref (&) -> always rejected
        FormalParamDescriptor pByRef{"System.Int32&", false, false, {}, 0, false};
        CHECK(!ValidateCallArg(InvokeArgKind::Int32, 0, kMaxStruct, pByRef).ok);
        CHECK(!ValidateCallArg(InvokeArgKind::Address, 0, kMaxStruct, pByRef).ok);
    }

    // --- 2. System.String, System.Object, and reference types ---
    {
        FormalParamDescriptor pStr{"System.String", false, false, {}, 0, true};
        auto rStr = ValidateCallArg(InvokeArgKind::String, 0, kMaxStruct, pStr);
        CHECK(rStr.ok && rStr.route == MarshalRoute::ManagedString);
        auto rStrNull = ValidateCallArg(InvokeArgKind::Null, 0, kMaxStruct, pStr);
        CHECK(rStrNull.ok && rStrNull.route == MarshalRoute::DirectPointer);
        CHECK(!ValidateCallArg(InvokeArgKind::Address, 0, kMaxStruct, pStr).ok);
        CHECK(!ValidateCallArg(InvokeArgKind::Int32, 0, kMaxStruct, pStr).ok);

        FormalParamDescriptor pObj{"System.Object", false, false, {}, 0, true};
        CHECK(ValidateCallArg(InvokeArgKind::Address, 0, kMaxStruct, pObj).route == MarshalRoute::DirectPointer);
        CHECK(ValidateCallArg(InvokeArgKind::Null, 0, kMaxStruct, pObj).route == MarshalRoute::DirectPointer);
        CHECK(ValidateCallArg(InvokeArgKind::String, 0, kMaxStruct, pObj).route == MarshalRoute::ManagedString);
        // Scalar to System.Object must be rejected (would pass &slot as MonoObject*)
        auto rBadScalar = ValidateCallArg(InvokeArgKind::Int32, 0, kMaxStruct, pObj);
        CHECK(!rBadScalar.ok && rBadScalar.error == "arg_type_mismatch");
        CHECK(!ValidateCallArg(InvokeArgKind::ValueStruct, 12, kMaxStruct, pObj).ok);

        FormalParamDescriptor pTransform{"UnityEngine.Transform", false, false, {}, 0, true};
        CHECK(ValidateCallArg(InvokeArgKind::Address, 0, kMaxStruct, pTransform).route == MarshalRoute::DirectPointer);
        CHECK(ValidateCallArg(InvokeArgKind::Null, 0, kMaxStruct, pTransform).route == MarshalRoute::DirectPointer);
        CHECK(!ValidateCallArg(InvokeArgKind::Int32, 0, kMaxStruct, pTransform).ok);
        CHECK(!ValidateCallArg(InvokeArgKind::String, 0, kMaxStruct, pTransform).ok);
        CHECK(!ValidateCallArg(InvokeArgKind::ValueStruct, 12, kMaxStruct, pTransform).ok);
    }

    // --- 3. Enum & ValueStruct formal parameters ---
    {
        FormalParamDescriptor pEnum{"UnityEngine.FindObjectsInactive", true, true, "System.Int32", 4, true};
        auto rEnumOk = ValidateCallArg(InvokeArgKind::Int32, 0, kMaxStruct, pEnum);
        CHECK(rEnumOk.ok && rEnumOk.route == MarshalRoute::ValueSlot);
        auto rEnumStructOk = ValidateCallArg(InvokeArgKind::ValueStruct, 4, kMaxStruct, pEnum);
        CHECK(rEnumStructOk.ok && rEnumStructOk.route == MarshalRoute::ValueStructBuf);
        CHECK(!ValidateCallArg(InvokeArgKind::Byte, 0, kMaxStruct, pEnum).ok);
        CHECK(!ValidateCallArg(InvokeArgKind::Address, 0, kMaxStruct, pEnum).ok);
        CHECK(!ValidateCallArg(InvokeArgKind::Null, 0, kMaxStruct, pEnum).ok);

        FormalParamDescriptor pVec3{"UnityEngine.Vector3", true, false, {}, 12, true};
        auto rVecOk = ValidateCallArg(InvokeArgKind::ValueStruct, 12, kMaxStruct, pVec3);
        CHECK(rVecOk.ok && rVecOk.route == MarshalRoute::ValueStructBuf);
        auto rVecWrongSize = ValidateCallArg(InvokeArgKind::ValueStruct, 8, kMaxStruct, pVec3);
        CHECK(!rVecWrongSize.ok && rVecWrongSize.error == "arg_type_mismatch");
        auto rVecZero = ValidateCallArg(InvokeArgKind::ValueStruct, 0, kMaxStruct, pVec3);
        CHECK(!rVecZero.ok && rVecZero.error == "value_struct_arg_bad_size");
        auto rVecTooBig = ValidateCallArg(InvokeArgKind::ValueStruct, 256, kMaxStruct, pVec3);
        CHECK(!rVecTooBig.ok && rVecTooBig.error == "value_struct_arg_bad_size");
        // Address / scalar to struct must be rejected
        CHECK(!ValidateCallArg(InvokeArgKind::Address, 0, kMaxStruct, pVec3).ok);
        CHECK(!ValidateCallArg(InvokeArgKind::Float, 0, kMaxStruct, pVec3).ok);
        CHECK(!ValidateCallArg(InvokeArgKind::Null, 0, kMaxStruct, pVec3).ok);
    }

    // --- 4. ScopedGcPinList pins & LIFO-releases handles + stack fallback ---
    {
        static std::vector<std::uint32_t> sFreed;
        static std::uint32_t sNextHandle = 100u;
        sFreed.clear();
        sNextHandle = 100u;

        auto mockPin = [](void*) -> std::uint32_t { return ++sNextHandle; };
        auto mockFree = [](std::uint32_t h) { sFreed.push_back(h); };

        int dummy1 = 1, dummy2 = 2, dummy3 = 3;
        {
            ScopedGcPinList<std::uint32_t, decltype(mockPin), decltype(mockFree)> pins(mockPin, mockFree);
            CHECK(pins.Pin(&dummy1));
            CHECK(pins.Pin(&dummy2));
            CHECK(pins.Pin(&dummy3));
            CHECK(pins.HandleCount() == 3u);
            CHECK(pins.StackRootCount() == 3u);
            pins.KeepAlive();
        }
        // Released automatically in LIFO order on scope exit
        CHECK(sFreed.size() == 3u);
        CHECK(sFreed[0] == 103u && sFreed[1] == 102u && sFreed[2] == 101u);

        // Fallback mode (gchandle exports unbound): stack roots hold up to kMaxStackRoots
        using NullPin  = std::uint32_t (*)(void*);
        using NullFree = void (*)(std::uint32_t);
        ScopedGcPinList<std::uint32_t, NullPin, NullFree> stackOnly(nullptr, nullptr);
        int dummies[40] = {};
        bool all32Ok = true;
        for (std::size_t i = 0; i < ScopedGcPinList<std::uint32_t, NullPin, NullFree>::kMaxStackRoots; ++i) {
            if (!stackOnly.Pin(&dummies[i])) all32Ok = false;
        }
        CHECK(all32Ok);
        CHECK(stackOnly.HandleCount() == 0u);
        CHECK(stackOnly.StackRootCount() == 32u);
        // 33rd object without gchandle API must fail cleanly
        CHECK(!stackOnly.Pin(&dummies[33]));

        // Mono GC-handle pair: _v2 wins whenever both halves are bound; never a mixed pair.
        CHECK(PickMonoGcHandleApi(true,  true,  true,  true)  == MonoGcHandleApi::V2);
        CHECK(PickMonoGcHandleApi(true,  true,  false, false) == MonoGcHandleApi::V2);
        CHECK(PickMonoGcHandleApi(false, false, true,  true)  == MonoGcHandleApi::Legacy);
        CHECK(PickMonoGcHandleApi(true,  false, true,  true)  == MonoGcHandleApi::Legacy);
        CHECK(PickMonoGcHandleApi(false, true,  true,  false) == MonoGcHandleApi::None);
        CHECK(PickMonoGcHandleApi(false, false, false, false) == MonoGcHandleApi::None);
    }

    // --- 5. Return classification (Void, Bool/Primitive, Enum, ValueType, Ref) ---
    {
        auto pVoid = ClassifyReturnObject("System.Void", true, false, {}, false, false);
        CHECK(pVoid.action == ReturnDecodeAction::Void);

        auto pBool = ClassifyReturnObject("System.Boolean", false, false, {}, true, false);
        CHECK(pBool.action == ReturnDecodeAction::Primitive && pBool.primitiveType == "System.Boolean");

        auto pStr = ClassifyReturnObject("System.String", false, false, {}, false, false);
        CHECK(pStr.action == ReturnDecodeAction::String);

        // Enum return decodes via underlying integer even when wantStructReturn == false!
        auto pEnum = ClassifyReturnObject("MyNs.MyFlags", false, true, "System.UInt16", true, false);
        CHECK(pEnum.action == ReturnDecodeAction::Primitive && pEnum.primitiveType == "System.UInt16");

        auto pEnumFallback = ClassifyReturnObject("MyNs.MyEnum", false, true, "", true, false);
        CHECK(pEnumFallback.action == ReturnDecodeAction::Primitive && pEnumFallback.primitiveType == "System.Int32");

        // Non-opted-in struct/DateTime/Nullable MUST be Unsupported (never ReferenceAddr)
        auto pStructNoOptIn = ClassifyReturnObject("UnityEngine.Vector3", false, false, {}, true, false);
        CHECK(pStructNoOptIn.action == ReturnDecodeAction::Unsupported);

        auto pStructOptIn = ClassifyReturnObject("UnityEngine.Vector3", false, false, {}, true, true);
        CHECK(pStructOptIn.action == ReturnDecodeAction::ValueStruct);

        // Genuine reference type returns ReferenceAddr; null returns NullReference
        auto pRef = ClassifyReturnObject("UnityEngine.Transform", false, false, {}, false, false);
        CHECK(pRef.action == ReturnDecodeAction::ReferenceAddr);

        // An object-typed return is a reference whatever is in it: a boxed int, struct or enum
        // has an address of its own, and the declared type tells the caller to expect one.
        for (const char* holder : {"System.Object", "System.ValueType", "System.Enum"}) {
            CHECK(ClassifyReturnObject(holder, false, false, {}, true, false).action == ReturnDecodeAction::ReferenceAddr);
            CHECK(ClassifyReturnObject(holder, false, true, "System.Int32", true, true).action == ReturnDecodeAction::ReferenceAddr);
            CHECK(ClassifyReturnObject(holder, true, false, {}, false, false).action == ReturnDecodeAction::NullReference);
        }

        // The same for an interface, which the names cannot tell from a struct.
        CHECK(ClassifyReturnObject("System.IComparable", false, false, {}, true, false, true).action == ReturnDecodeAction::ReferenceAddr);
        CHECK(ClassifyReturnObject("System.IComparable", false, true, "System.Int32", true, true, true).action == ReturnDecodeAction::ReferenceAddr);
        CHECK(ClassifyReturnObject("System.IComparable", true, false, {}, false, false, true).action == ReturnDecodeAction::NullReference);
        CHECK(ClassifyReturnObject("System.String", false, false, {}, false, false, true).action == ReturnDecodeAction::String);

        auto pNullRef = ClassifyReturnObject("UnityEngine.Transform", true, false, {}, false, false);
        CHECK(pNullRef.action == ReturnDecodeAction::NullReference);
        // "0x0" is an address; as a string it would be text that the method never returned.
        CHECK(ClassifyReturnObject("System.String", true, false, {}, false, false).action ==
              ReturnDecodeAction::NullString);
    }
}

// ============================================================================
// RuntimeHealth fault latch, SEH-safe PE / stripped-page chunked scanning, and
// unified MonoVTable domain header validation
// ============================================================================
void Test_BM6_BM7_BM11_RuntimeHealthSafePeScanAndVtableValidation() {
    // 1. RuntimeHealth fault latch preserves first root-cause op, counts subsequent
    //    faults, formats actionable restart message, and resets cleanly.
    {
        using namespace Discrete::RuntimeHealth;
        ResetForTests();
        CHECK(!HasFaulted());
        CHECK(FormatReason().empty());

        // A C++ exception unwinds properly, so it never latches.
        MarkRuntimeFault("il2cpp_class_from_il2cpp_type", Discrete::Seh::kCppExceptionCode);
        CHECK(!HasFaulted());
        CHECK(GetSnapshot().faultCount == 0ul);

        MarkRuntimeFault("mono_class_vtable", EXCEPTION_ACCESS_VIOLATION);
        CHECK(HasFaulted());
        auto s1 = GetSnapshot();
        CHECK(s1.faulted);
        CHECK(std::strcmp(s1.operation, "mono_class_vtable") == 0);
        CHECK(s1.exceptionCode == EXCEPTION_ACCESS_VIOLATION);
        CHECK(s1.faultCount == 1ul);
        std::string reason = FormatReason();
        CHECK(reason.find("mono_class_vtable") != std::string::npos);
        CHECK(reason.find("restart the game") != std::string::npos);

        // Second fault increments count without clobbering the first root cause.
        MarkRuntimeFault("mono_runtime_invoke", EXCEPTION_IN_PAGE_ERROR);
        auto s2 = GetSnapshot();
        CHECK(std::strcmp(s2.operation, "mono_class_vtable") == 0);
        CHECK(s2.exceptionCode == EXCEPTION_ACCESS_VIOLATION);
        CHECK(s2.faultCount == 2ul);

        ResetForTests();
        CHECK(!HasFaulted());
    }

    // 2. SafePeScan reads current process PE header safely, rejects corrupt/unmapped
    //    bases without AV, and scans across PAGE_NOACCESS anti-cheat stripped pages
    //    without losing readable neighbor pages.
    {
        using namespace Discrete::SafePeScan;
        // Null and invalid/unmapped bases return empty without crashing.
        CHECK(ListInitDataSectionsSafe(nullptr).empty());
        CHECK(ListInitDataSectionsSafe(reinterpret_cast<const std::uint8_t*>(0x1000u)).empty());

        // Current test exe's own module base has readable data sections.
        auto* selfBase = reinterpret_cast<const std::uint8_t*>(::GetModuleHandleW(nullptr));
        auto selfSecs = ListInitDataSectionsSafe(selfBase);
        CHECK(!selfSecs.empty());

        // Allocate 3 pages: [RW page 0][PAGE_NOACCESS page 1][RW page 2].
        // Place markers on page 0 and page 2; verify ScanReadableSpans skips
        // page 1 cleanly (zero AV) and delivers BOTH readable pages.
        constexpr std::size_t kPage = 4096u;
        void* region = ::VirtualAlloc(nullptr, 3 * kPage, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        CHECK(region != nullptr);
        if (region != nullptr) {
            auto* base = static_cast<std::uint8_t*>(region);
            std::memset(base, 0x11, kPage);
            std::memset(base + 2 * kPage, 0x22, kPage);
            const std::uint64_t marker0 = 0xCAFEBABE11223344ull;
            const std::uint64_t marker2 = 0xDEADBEEF55667788ull;
            std::memcpy(base + 0x200, &marker0, sizeof(marker0));
            std::memcpy(base + 2 * kPage + 0x300, &marker2, sizeof(marker2));

            DWORD oldProt = 0;
            BOOL stripped = ::VirtualProtect(base + kPage, kPage, PAGE_NOACCESS, &oldProt);
            CHECK(stripped != 0);

            Discrete::OwnMemory::Vector<std::uint8_t> scratch;
            bool sawMarker0 = false;
            bool sawMarker2 = false;
            std::size_t spanCount = 0;
            std::size_t totalReadable = 0;
            ScanReadableSpans(
                base, 3 * kPage, 3 * kPage, 128u, scratch,
                [&](const std::uint8_t* local, const std::uint8_t* real, std::size_t len) -> bool {
                    ++spanCount;
                    totalReadable += len;
                    if (real == base && len == kPage) {
                        std::uint64_t v = 0;
                        std::memcpy(&v, local + 0x200, sizeof(v));
                        if (v == marker0) sawMarker0 = true;
                    }
                    if (real == base + 2 * kPage && len == kPage) {
                        std::uint64_t v = 0;
                        std::memcpy(&v, local + 0x300, sizeof(v));
                        if (v == marker2) sawMarker2 = true;
                    }
                    return true;
                });
            CHECK(spanCount == 2u);
            CHECK(totalReadable == 2 * kPage);
            CHECK(sawMarker0);
            CHECK(sawMarker2);

            ::VirtualProtect(base + kPage, kPage, PAGE_READWRITE, &oldProt);
            ::VirtualFree(region, 0, MEM_RELEASE);
        }
    }

    // 3. ValidateMonoVtableHeader enforces domain + alignment validation.
    {
        using namespace Discrete::Mono;
        const std::uintptr_t kDomain = 0x20000000u;
        const std::uintptr_t kKlass  = 0x20001000u;  // 8-byte aligned
        const std::uintptr_t kVt8    = 0x20002000u;  // 8-byte aligned
        const std::uintptr_t kVt4    = 0x20002004u;  // 4 mod 8 (x86 IMT-prefixed)

        // Valid vtable with matching rootDomain passes
        CHECK(ValidateMonoVtableHeader(kVt8, kKlass, kDomain, kDomain));
        // Wrong domain (e.g. MonoType or RuntimeTypeHandle whose +0 is MonoClass*
        // but +2*ptr is NOT rootDomain) MUST be rejected!
        CHECK(!ValidateMonoVtableHeader(kVt8, kKlass, 0u, kDomain));
        CHECK(!ValidateMonoVtableHeader(kVt8, kKlass, 0x12345678u, kDomain));
        // Null rootDomain rejected
        CHECK(!ValidateMonoVtableHeader(kVt8, kKlass, 0u, 0u));
        // Unaligned / low klass rejected
        CHECK(!ValidateMonoVtableHeader(kVt8, kKlass + 4u, kDomain, kDomain));
        CHECK(!ValidateMonoVtableHeader(kVt8, 0x1000u, kDomain, kDomain));
        // Architecture-specific vtable alignment (4 mod 8 valid on x86, rejected on x64)
        if constexpr (sizeof(void*) == 4) {
            CHECK(ValidateMonoVtableHeader(kVt4, kKlass, kDomain, kDomain));
        } else {
            CHECK(!ValidateMonoVtableHeader(kVt4, kKlass, kDomain, kDomain));
        }
    }
}

// ============================================================================
// Mono MemberRef matching, IL2CPP .pdata-bounded enclosing method attribution, and
// value-type offset
// ============================================================================
void Test_BM8_BM9_BL7_FieldXrefMemberRefPdataAndStructOffset() {
    using namespace Discrete::FieldXref;

    // 1. Token classification
    {
        CHECK(IsFieldDefToken(0x04000012u));
        CHECK(!IsFieldDefToken(0x0A000012u));
        CHECK(IsMemberRefToken(0x0A000042u));
        CHECK(!IsMemberRefToken(0x04000042u));
    }

    // 2. Overflow-safe IL switch advance (critical on 32-bit x86!)
    {
        CHECK(SafeIlSwitchAdvance(0u, 5u) == 5u);
        CHECK(SafeIlSwitchAdvance(3u, 17u) == 17u);
        CHECK(SafeIlSwitchAdvance(3u, 16u) == 0u);
        CHECK(SafeIlSwitchAdvance(0u, 4u) == 0u);
        // 0x40000001 * 4 wraps to 4 in 32-bit size_t — must NOT pass remaining==16!
        CHECK(SafeIlSwitchAdvance(0x40000001u, 16u) == 0u);
        CHECK(SafeIlSwitchAdvance(0xFFFFFFFFu, 1024u) == 0u);
    }

    // 3. FindEnclosingMethodExact with synthetic .pdata function table
    {
        struct FakeMethod {
            std::uintptr_t address;
            const char*    name;
        };
        // Target image owns methods at 0x1000 and 0x3000; another assembly owns
        // an interleaved function at 0x2000..0x2200, and a tiny leaf at 0x1100.
        std::vector<FakeMethod> idx = {
            {0x1000u, "TargetA"},
            {0x3000u, "TargetB"},
            {0x4000u, "TargetLeaf"},
        };
        auto fakePdata = [](std::uintptr_t ip, FunctionFragment& f) -> bool {
            if (ip >= 0x1000u && ip < 0x1080u) { f = {0x1000u, 0x1080u, 0x1000u}; return true; }
            if (ip >= 0x2000u && ip < 0x2200u) { f = {0x2000u, 0x2200u, 0x2000u}; return true; }
            if (ip >= 0x3000u && ip < 0x3100u) { f = {0x3000u, 0x3100u, 0x3000u}; return true; }
            return false;  // no .pdata (e.g. leaf function or gap)
        };

        // Inside TargetA [0x1000, 0x1080) -> exact hit TargetA
        const FakeMethod* h1 = FindEnclosingMethodExact(idx, 0x1040u, fakePdata);
        CHECK(h1 != nullptr && std::strcmp(h1->name, "TargetA") == 0);

        // Inside OTHER assembly's interleaved function [0x2000, 0x2200) -> REJECTED (NOT TargetA!)
        CHECK(FindEnclosingMethodExact(idx, 0x2050u, fakePdata) == nullptr);

        // Inside un-indexed leaf at 0x1100 (after TargetA's .pdata end 0x1080) -> REJECTED!
        CHECK(FindEnclosingMethodExact(idx, 0x1100u, fakePdata) == nullptr);

        // Inside TargetB [0x3000, 0x3100) -> exact hit TargetB
        const FakeMethod* h2 = FindEnclosingMethodExact(idx, 0x30F0u, fakePdata);
        CHECK(h2 != nullptr && std::strcmp(h2->name, "TargetB") == 0);

        // Inside TargetLeaf (no .pdata, within kLeafFallbackMaxBytes) -> accepted
        const FakeMethod* hLeaf = FindEnclosingMethodExact(idx, 0x4020u, fakePdata);
        CHECK(hLeaf != nullptr && std::strcmp(hLeaf->name, "TargetLeaf") == 0);

        // Way past TargetLeaf (> kLeafFallbackMaxBytes) -> REJECTED
        CHECK(FindEnclosingMethodExact(idx, 0x4500u, fakePdata) == nullptr);

        // Before first indexed method -> REJECTED
        CHECK(FindEnclosingMethodExact(idx, 0x0500u, fakePdata) == nullptr);

        // Also sanity-check live RtlLookupFunctionEntry on x64 with our own test function!
#if defined(_M_AMD64)
        DWORD64 imgBase = 0;
        const std::uintptr_t selfFn = reinterpret_cast<std::uintptr_t>(&Test_BM8_BM9_BL7_FieldXrefMemberRefPdataAndStructOffset);
        PRUNTIME_FUNCTION rf = ::RtlLookupFunctionEntry(static_cast<DWORD64>(selfFn), &imgBase, nullptr);
        CHECK(rf != nullptr && imgBase != 0);
        if (rf != nullptr) {
            CHECK(static_cast<std::uintptr_t>(imgBase + rf->BeginAddress) <= selfFn);
            CHECK(static_cast<std::uintptr_t>(imgBase + rf->EndAddress) > selfFn);
        }
#endif
    }

    // 4. Value-type struct unboxed instance offset adjustment
    {
        // Reference type: offset unchanged (includes 0x10 header on x64)
        CHECK(ComputeIl2CppInstanceScanOffset(0x18u, false, 0x10u) == 0x18u);
        // Value type (struct) on x64: boxed offset 0x10/0x14/0x18 -> unboxed 0x00/0x04/0x08
        CHECK(ComputeIl2CppInstanceScanOffset(0x10u, true, 0x10u) == 0x00u);
        CHECK(ComputeIl2CppInstanceScanOffset(0x14u, true, 0x10u) == 0x04u);
        CHECK(ComputeIl2CppInstanceScanOffset(0x18u, true, 0x10u) == 0x08u);
        // Value type on x86 (0x08 header): boxed 0x0C -> unboxed 0x04
        CHECK(ComputeIl2CppInstanceScanOffset(0x0Cu, true, 0x08u) == 0x04u);
        // Guard against underflow if a runtime already reports offset < header
        CHECK(ComputeIl2CppInstanceScanOffset(0x04u, true, 0x10u) == 0x04u);
    }
}

// ============================================================================
// SearchSymbols single-assembly truncation & strict lossless 64-bit integer /
// non-truncating float JSON parsing
// ============================================================================
void Test_CM6_CM8_SearchSymbolsTruncAndStrictJsonNumerics() {
    using namespace Discrete::ExportHelpers;
    using nlohmann::json;

    // 1. Single-assembly cap sets truncated=true and leaves truncatedAssemblies empty;
    //    multi-assembly cap appends to truncatedAssemblies and leaves global truncated=false.
    {
        bool trunc = false;
        std::vector<std::string> truncAsms;
        RecordSearchSymbolsAsmCap(/*multiAsm=*/false, /*thisAsmCapped=*/true,
                                  "Assembly-CSharp", trunc, truncAsms);
        CHECK(trunc);
        CHECK(truncAsms.empty());

        bool multiTrunc = false;
        std::vector<std::string> multiTruncAsms;
        RecordSearchSymbolsAsmCap(/*multiAsm=*/true, /*thisAsmCapped=*/true,
                                  "Assembly-CSharp", multiTrunc, multiTruncAsms);
        CHECK(!multiTrunc);
        CHECK(multiTruncAsms.size() == 1u && multiTruncAsms[0] == "Assembly-CSharp");
    }

    // 2. Full 64-bit integer precision (values > 2^53) via JSON int and string
    {
        std::int64_t iv = 0;
        const std::int64_t ticks = 638500000000000123LL;  // > 2^53 (loses bits in double!)
        CHECK(ParseStrictJsonInt64(json(ticks), iv) && iv == ticks);
        CHECK(ParseStrictJsonInt64(json("638500000000000123"), iv) && iv == ticks);
        CHECK(ParseStrictJsonInt64(json("-9223372036854775808"), iv) && iv == std::numeric_limits<std::int64_t>::min());
        CHECK(ParseStrictJsonInt64(json("0x7FFFFFFFFFFFFFFF"), iv) && iv == std::numeric_limits<std::int64_t>::max());

        // Exact integral doubles succeed; fractional / non-finite / out-of-range doubles fail!
        CHECK(ParseStrictJsonInt64(json(42.0), iv) && iv == 42);
        CHECK(!ParseStrictJsonInt64(json(3.7), iv));
        CHECK(!ParseStrictJsonInt64(json(-3.1), iv));
        CHECK(!ParseStrictInt64FromDouble(std::numeric_limits<double>::quiet_NaN(), iv));
        CHECK(!ParseStrictInt64FromDouble(std::numeric_limits<double>::infinity(), iv));
        CHECK(!ParseStrictInt64FromDouble(1e30, iv));
        CHECK(!ParseStrictInt64FromDouble(9223372036854775808.0, iv));  // 2^63 overflows int64

        // Strings with fractional or trailing garbage fail; > INT64_MAX unsigned fails
        CHECK(!ParseStrictJsonInt64(json("3.7"), iv));
        CHECK(!ParseStrictJsonInt64(json("123abc"), iv));
        CHECK(!ParseStrictJsonInt64(json(UINT64_MAX), iv));

        // Unsigned 64-bit precision (Steam IDs / full uint64 range)
        std::uint64_t uv = 0;
        const std::uint64_t steamId = 76561198012345679ULL;  // > 2^53
        CHECK(ParseStrictJsonUInt64(json(steamId), uv) && uv == steamId);
        CHECK(ParseStrictJsonUInt64(json("18446744073709551615"), uv) && uv == UINT64_MAX);
        CHECK(ParseStrictJsonUInt64(json("0xFFFFFFFFFFFFFFFF"), uv) && uv == UINT64_MAX);
        CHECK(ParseStrictJsonUInt64(json(100.0), uv) && uv == 100u);
        CHECK(!ParseStrictJsonUInt64(json(3.7), uv));
        CHECK(!ParseStrictJsonUInt64(json(-1), uv));
        CHECK(!ParseStrictJsonUInt64(json("-1"), uv));
        CHECK(!ParseStrictUInt64FromDouble(18446744073709551616.0, uv));  // 2^64 overflows uint64
        CHECK(!ParseStrictUInt64FromDouble(std::numeric_limits<double>::quiet_NaN(), uv));

        // Strict double parser
        double dv = 0.0;
        CHECK(ParseStrictJsonDouble(json(3.75), dv) && dv == 3.75);
        CHECK(ParseStrictJsonDouble(json("3.75"), dv) && dv == 3.75);
        CHECK(!ParseStrictJsonDouble(json("3.75xyz"), dv));
        CHECK(!ParseStrictJsonDouble(json("NaN"), dv));
    }
}

// ============================================================================
// Snapshot array element layout resolution (no pointer stride guessing for
// struct/enum arrays), IL2CPP streaming instance header revalidation, idempotent
// cursor replay, and lock-free SessionManager decode
// ============================================================================
void Test_CM4_CM5_SnapshotArrayLayoutAndStreamingSafety() {
    using namespace Discrete::ExportHelpers;
    using namespace Discrete::Snapshot;

    // 1. ResolveSnapshotArrayElementPlan across primitives, enums, named math structs,
    //    custom structs, reference types, jagged arrays, and unknown
    {
        const SnapshotArrayElemHint noHint{};

        // Primitives on x64 and x86 (including IntPtr pointer-width sensitivity)
        auto pInt32 = ResolveSnapshotArrayElementPlan("System.Int32[]", noHint, 8);
        CHECK(pInt32.kind == SnapshotArrayElemDecodeKind::Primitive);
        CHECK(pInt32.elemSize == 4u && !pInt32.isPointer);
        CHECK(pInt32.elementType == "System.Int32" && pInt32.decodeType == "System.Int32");

        auto pIntPtrX86 = ResolveSnapshotArrayElementPlan("System.IntPtr[]", noHint, 4);
        CHECK(pIntPtrX86.kind == SnapshotArrayElemDecodeKind::Primitive);
        CHECK(pIntPtrX86.elemSize == 4u && !pIntPtrX86.isPointer);

        // System.String / System.Object / jagged arrays always reference elements
        auto pStr = ResolveSnapshotArrayElementPlan("System.String[]", noHint, 8);
        CHECK(pStr.kind == SnapshotArrayElemDecodeKind::StringRef);
        CHECK(pStr.elemSize == 8u && pStr.isPointer);

        auto pJag = ResolveSnapshotArrayElementPlan("System.Int32[][]", noHint, 4);
        CHECK(pJag.kind == SnapshotArrayElemDecodeKind::ObjectRef);
        CHECK(pJag.elemSize == 4u && pJag.isPointer && pJag.elementType == "System.Int32[]");

        // Named Unity math structs never use pointer stride
        auto pVec3 = ResolveSnapshotArrayElementPlan("UnityEngine.Vector3[]", noHint, 8);
        CHECK(pVec3.kind == SnapshotArrayElemDecodeKind::NamedMathStruct);
        CHECK(pVec3.elemSize == 12u && !pVec3.isPointer);
        CHECK(pVec3.decodeType == "UnityEngine.Vector3");

        // Enum array with runtime hint -> Primitive using exact underlying width (NOT 8-byte ptr!)
        SnapshotArrayElemHint enumHint{};
        enumHint.layoutKnown = true;
        enumHint.isValueType = true;
        enumHint.isEnum = true;
        enumHint.valueSize = 4;
        enumHint.underlyingTypeName = "System.Int32";
        auto pEnum = ResolveSnapshotArrayElementPlan("Game.ElementKind[]", enumHint, 8);
        CHECK(pEnum.kind == SnapshotArrayElemDecodeKind::Primitive);
        CHECK(pEnum.elemSize == 4u && !pEnum.isPointer);
        CHECK(pEnum.elementType == "Game.ElementKind");
        CHECK(pEnum.decodeType == "System.Int32");

        SnapshotArrayElemHint byteEnumHint{};
        byteEnumHint.layoutKnown = true;
        byteEnumHint.isValueType = true;
        byteEnumHint.isEnum = true;
        byteEnumHint.underlyingTypeName = "System.Byte";
        auto pByteEnum = ResolveSnapshotArrayElementPlan("Game.TinyFlag[]", byteEnumHint, 8);
        CHECK(pByteEnum.kind == SnapshotArrayElemDecodeKind::Primitive);
        CHECK(pByteEnum.elemSize == 1u && !pByteEnum.isPointer && pByteEnum.decodeType == "System.Byte");

        // Custom value-type struct array -> RawValueStruct with exact stride, isPointer=false
        SnapshotArrayElemHint structHint{};
        structHint.layoutKnown = true;
        structHint.isValueType = true;
        structHint.isEnum = false;
        structHint.valueSize = 24;
        auto pStruct = ResolveSnapshotArrayElementPlan("Game.ItemSlot[]", structHint, 8);
        CHECK(pStruct.kind == SnapshotArrayElemDecodeKind::RawValueStruct);
        CHECK(pStruct.elemSize == 24u && !pStruct.isPointer);

        // Confirmed reference class -> ObjectRef with pointer stride & isPointer=true
        SnapshotArrayElemHint refHint{};
        refHint.layoutKnown = true;
        refHint.isValueType = false;
        refHint.valueSize = 0;
        // The name of the element class says nothing about whether it can be read: one
        // without a namespace is as good as any. Only the class that declares the field can.
        using Discrete::ExportHelpers::ClassifySnapshotArrayField;
        using Discrete::ExportHelpers::SnapshotArrayField;
        for (const char* name : {"Item[]", "A[]", "Game.Item[]", "Outer/Item[]", "System.Int32[][]", "T[]"}) {
            CHECK(ClassifySnapshotArrayField(name, false) == SnapshotArrayField::Walk);
            CHECK(ClassifySnapshotArrayField(name, true) == SnapshotArrayField::OpenLayout);
        }
        for (const char* name : {"Item", "Item[,]", "[]", "", "System.Collections.Generic.List<Item>"}) {
            CHECK(ClassifySnapshotArrayField(name, false) == SnapshotArrayField::None);
            CHECK(ClassifySnapshotArrayField(name, true) == SnapshotArrayField::None);
        }
        CHECK(ResolveSnapshotArrayElementPlan("SlotState[]", enumHint, 8).decodeType == enumHint.underlyingTypeName);
        CHECK(ResolveSnapshotArrayElementPlan("Item[]", refHint, 8).kind == SnapshotArrayElemDecodeKind::ObjectRef);

        auto pRef = ResolveSnapshotArrayElementPlan("Game.Enemy[]", refHint, 8);
        CHECK(pRef.kind == SnapshotArrayElemDecodeKind::ObjectRef);
        CHECK(pRef.elemSize == 8u && pRef.isPointer);

        // Unknown user type without runtime hint -> Unknown (NEVER guesses pointer stride!)
        auto pUnknown = ResolveSnapshotArrayElementPlan("Game.OpaqueStruct[]", noHint, 8);
        CHECK(pUnknown.kind == SnapshotArrayElemDecodeKind::Unknown);
        CHECK(pUnknown.elemSize == 0u && !pUnknown.isPointer);

        // Value type with invalid/oversized valueSize -> Unknown
        SnapshotArrayElemHint badStructHint{};
        badStructHint.layoutKnown = true;
        badStructHint.isValueType = true;
        badStructHint.valueSize = 0;
        CHECK(ResolveSnapshotArrayElementPlan("Game.ZeroStruct[]", badStructHint, 8).kind
              == SnapshotArrayElemDecodeKind::Unknown);

        badStructHint.valueSize = kMaxSnapshotArrayElemSize + 1u;
        CHECK(ResolveSnapshotArrayElementPlan("Game.GiantStruct[]", badStructHint, 8).kind
              == SnapshotArrayElemDecodeKind::Unknown);
    }

    // 2. Live IL2CPP object header validation
    {
        const std::uintptr_t klassA = static_cast<std::uintptr_t>(0x12345678u);
        const std::uintptr_t klassB = static_cast<std::uintptr_t>(0x12349999u);
        CHECK(IsLiveIl2CppInstanceHeader(klassA, klassA));
        CHECK(!IsLiveIl2CppInstanceHeader(klassB, klassA));
        CHECK(!IsLiveIl2CppInstanceHeader(0, klassA));
        CHECK(!IsLiveIl2CppInstanceHeader(0, 0));
    }
    CHECK(DecodedTypeName("Game.State", true, "System.Byte") == "System.Byte");
    CHECK(DecodedTypeName("Game.State", true, "") == "Game.State");
    CHECK(DecodedTypeName("Game.Stats", false, "System.Int32") == "Game.Stats");

    // 3. Idempotent streaming cursor tracking
    {
        std::size_t hwm = 0;
        CHECK(ShouldChargeStreamingPlanRow(0, hwm) && hwm == 1u);
        CHECK(ShouldChargeStreamingPlanRow(1, hwm) && hwm == 2u);
        // Replay indices 0 and 1 -> must NOT charge stats or regress hwm
        CHECK(!ShouldChargeStreamingPlanRow(0, hwm) && hwm == 2u);
        CHECK(!ShouldChargeStreamingPlanRow(1, hwm) && hwm == 2u);
        // Fresh index 2 charges and advances hwm to 3
        CHECK(ShouldChargeStreamingPlanRow(2, hwm) && hwm == 3u);
    }

    // 4. SessionManager::View releases global mutex before streaming decode / sleep;
    //    concurrent SessionManager::End completes immediately while the caller's local
    //    shared_ptr keeps the decoder alive cleanly.
    {
        struct BlockingMockDecoder final : public ISnapshotStreamDecoder {
            std::atomic<bool> entered{false};
            std::atomic<bool> release{false};
            std::atomic<int>* destroyedCounter = nullptr;

            explicit BlockingMockDecoder(std::atomic<int>* dc) : destroyedCounter(dc) {}
            ~BlockingMockDecoder() override {
                if (destroyedCounter != nullptr) ++(*destroyedCounter);
            }
            std::size_t DecodeRange(std::size_t cursor, std::size_t limit,
                                    nlohmann::json& out) override {
                entered.store(true, std::memory_order_release);
                while (!release.load(std::memory_order_acquire)) {
                    ::Sleep(5);
                }
                out.push_back(nlohmann::json{{"name", "MockClass"}});
                return cursor + limit;
            }
            std::size_t   PlanSize() const override          { return 1; }
            nlohmann::json DecodeStats() const override      { return nlohmann::json{{"staleInstances", 0}}; }
            bool          TruncatedByMemory() const override { return false; }
            bool          TruncatedByCount() const override  { return false; }
            std::uint64_t PeakPrivateUsage() const override  { return 0; }
        };

        std::atomic<int> destroyedCount{0};
        auto mock = std::make_shared<BlockingMockDecoder>(&destroyedCount);
        auto sess = std::make_unique<Session>();
        sess->streamDecoder = mock;
        const std::uint64_t sid = SessionManager::Instance().Begin(std::move(sess));

        // Simulate CmdSnapshotChunk: grab shared_ptr inside View, decode OUTSIDE View.
        std::shared_ptr<ISnapshotStreamDecoder> grabbed;
        const bool found = SessionManager::Instance().View(sid, [&](Session& s) {
            grabbed = s.streamDecoder;
        });
        CHECK(found && grabbed != nullptr);

        nlohmann::json chunkOut = nlohmann::json::array();
        std::thread decodeWorker([&]() {
            grabbed->DecodeRange(0, 1, chunkOut);
        });

        // Wait until decodeWorker is actively inside DecodeRange.
        while (!mock->entered.load(std::memory_order_acquire)) {
            ::Sleep(1);
        }

        // Now End() the session on this thread while decodeWorker is blocked:
        // must return immediately (not deadlocked on SessionManager::mu_) and
        // must NOT destroy the decoder while decodeWorker still holds `grabbed`!
        const bool ended = SessionManager::Instance().End(sid);
        CHECK(ended);
        CHECK(destroyedCount.load() == 0);

        mock->release.store(true, std::memory_order_release);
        decodeWorker.join();
        CHECK(chunkOut.size() == 1u);

        grabbed.reset();
        mock.reset();
        CHECK(destroyedCount.load() == 1);
    }
}

// ============================================================================
// IL2CPP CodeGenModule methodPointers[] token-RID indexing + mismatch count
// ============================================================================
void Test_DM6_MethodTokenPointerIndex() {
    using Discrete::Shared::ResolveMethodPointerIndex;

    // 1. Contiguous image where token RID - 1 matches (globalIdx - image.methodStart)
    {
        bool mismatch = true;
        auto idx = ResolveMethodPointerIndex(0x06000001u, 500, 500, 100u, mismatch);
        CHECK(idx.has_value() && *idx == 0u);
        CHECK(!mismatch);

        auto idx2 = ResolveMethodPointerIndex(0x0600002Au, 541, 500, 100u, mismatch);
        CHECK(idx2.has_value() && *idx2 == 41u);
        CHECK(!mismatch);
    }

    // 2. Non-contiguous / reordered metadata: token RID differs from globalIdx - methodStart
    //    Must return RID - 1 AND set outIndexMismatch = true.
    {
        bool mismatch = false;
        auto idx = ResolveMethodPointerIndex(0x0600000Au, 502, 500, 100u, mismatch);
        CHECK(idx.has_value() && *idx == 9u);
        CHECK(mismatch);
    }

    // 3. Zero RID (sentinel / invalid token): must return nullopt without underflow
    {
        bool mismatch = true;
        auto idx = ResolveMethodPointerIndex(0x06000000u, 500, 500, 100u, mismatch);
        CHECK(!idx.has_value());
        CHECK(!mismatch);

        auto idxZero = ResolveMethodPointerIndex(0u, 0, 0, 100u, mismatch);
        CHECK(!idxZero.has_value());
    }

    // 4. RID beyond module.methodCount: returns nullopt (and still flags mismatch if present)
    {
        bool mismatch = false;
        auto idx = ResolveMethodPointerIndex(0x06000065u, 500, 500, 100u, mismatch);
        CHECK(!idx.has_value());
        CHECK(mismatch);
    }
}

// ============================================================================
// Strict address parser, UTF-16 char decode, RPC limit clamp, 32-bit dynamic OOM
// threshold, and ComputeGameBuildId missing-module empty return
// ============================================================================
void Test_CL4_CL5_CL7_ValidationAndBuildId() {
    using Discrete::ExportHelpers::ClampRpcLimit;
    using Discrete::ExportHelpers::ComputeX86PrivateUsageRefuseThreshold;
    using Discrete::ExportHelpers::DecodeFirstUtf16CodeUnit;
    using Discrete::ExportHelpers::ParseAddress;
    using Discrete::ExportHelpers::ParseAddressStrict;

    // 1. Strict address parsing (hex strings + non-negative integers)
    {
        std::uint64_t out = 0;
        CHECK(ParseAddressStrict(nlohmann::json("0x1234ABCD"), out, 0xFFFFFFFFULL) && out == 0x1234ABCDULL);
        CHECK(ParseAddressStrict(nlohmann::json("0Xdeadbeef"), out, 0xFFFFFFFFULL) && out == 0xDEADBEEFULL);
        CHECK(ParseAddressStrict(nlohmann::json("CAFE"), out, 0xFFFFFFFFULL) && out == 0xCAFEULL);
        CHECK(ParseAddressStrict(nlohmann::json(0), out, 0xFFFFFFFFULL) && out == 0ULL);
        CHECK(ParseAddressStrict(nlohmann::json(4096), out, 0xFFFFFFFFULL) && out == 4096ULL);

        // Trailing garbage, empty, prefix-only, leading sign/space, overflow, x86 truncation, negative int
        CHECK(!ParseAddressStrict(nlohmann::json("0x1234zz"), out, 0xFFFFFFFFFFFFFFFFULL));
        CHECK(!ParseAddressStrict(nlohmann::json("1234 "), out, 0xFFFFFFFFFFFFFFFFULL));
        CHECK(!ParseAddressStrict(nlohmann::json(" 0x1234"), out, 0xFFFFFFFFFFFFFFFFULL));
        CHECK(!ParseAddressStrict(nlohmann::json(""), out, 0xFFFFFFFFFFFFFFFFULL));
        CHECK(!ParseAddressStrict(nlohmann::json("0x"), out, 0xFFFFFFFFFFFFFFFFULL));
        CHECK(!ParseAddressStrict(nlohmann::json("-0x10"), out, 0xFFFFFFFFFFFFFFFFULL));
        CHECK(!ParseAddressStrict(nlohmann::json("+0x10"), out, 0xFFFFFFFFFFFFFFFFULL));
        CHECK(!ParseAddressStrict(nlohmann::json("0x10000000000000000"), out, 0xFFFFFFFFFFFFFFFFULL));
        CHECK(!ParseAddressStrict(nlohmann::json("0x123456789"), out, 0xFFFFFFFFULL));  // x86 ceiling
        CHECK(!ParseAddressStrict(nlohmann::json(-1), out, 0xFFFFFFFFFFFFFFFFULL));
        CHECK(!ParseAddressStrict(nlohmann::json(1.5), out, 0xFFFFFFFFFFFFFFFFULL));
        CHECK(!ParseAddressStrict(nlohmann::json(true), out, 0xFFFFFFFFFFFFFFFFULL));
        CHECK(!ParseAddressStrict(nlohmann::json(nullptr), out, 0xFFFFFFFFFFFFFFFFULL));

        std::uintptr_t nativeOut = 0;
        CHECK(ParseAddress(nlohmann::json("0x1000"), nativeOut) && nativeOut == 0x1000u);
        if constexpr (sizeof(std::uintptr_t) == 4) {
            CHECK(!ParseAddress(nlohmann::json("0x100000000"), nativeOut));
        } else {
            CHECK(ParseAddress(nlohmann::json("0x100000000"), nativeOut) && nativeOut == 0x100000000ULL);
        }
    }

    // callMethod float / double `value`: numbers and the non-finite tags only.
    {
        using Discrete::ExportHelpers::ParseCallFloatArg;
        using nlohmann::json;
        double d = 5.0;
        CHECK(ParseCallFloatArg(json{{"value", 1.25}}, d) && d == 1.25);
        CHECK(ParseCallFloatArg(json{{"value", -3}}, d) && d == -3.0);
        CHECK(ParseCallFloatArg(json{{"value", "NaN"}}, d) && std::isnan(d));
        CHECK(ParseCallFloatArg(json{{"value", "Infinity"}}, d) && std::isinf(d) && d > 0);
        CHECK(ParseCallFloatArg(json{{"value", "-Infinity"}}, d) && std::isinf(d) && d < 0);

        d = 5.0;
        CHECK(!ParseCallFloatArg(json{{"type", "float"}}, d));     // missing
        CHECK(!ParseCallFloatArg(json{{"value", nullptr}}, d));
        CHECK(!ParseCallFloatArg(json{{"value", true}}, d));
        CHECK(!ParseCallFloatArg(json{{"value", "1.5"}}, d));
        CHECK(!ParseCallFloatArg(json{{"value", "inf"}}, d));
        CHECK(!ParseCallFloatArg(json{{"value", json::array({1.0})}}, d));
        CHECK(d == 5.0);                                           // refused: out untouched

        // A float argument beyond the float range would arrive as an infinity.
        using Discrete::ExportHelpers::CallFloatArgError;
        const auto why = [&d](const json& arg, bool single) {
            const char* e = CallFloatArgError(arg, single, d);
            return std::string{e != nullptr ? e : ""};
        };
        CHECK(why(json{{"value", 1e39}}, true) == "out of range for float");
        CHECK(why(json{{"value", -1e39}}, true) == "out of range for float");
        CHECK(why(json{{"type", "float"}}, true) == "not a number");
        CHECK(d == 5.0);
        CHECK(why(json{{"value", 1e39}}, false).empty() && d == 1e39);
        CHECK(why(json{{"value", 3.4e38}}, true).empty() && d == 3.4e38);
        CHECK(why(json{{"value", "Infinity"}}, true).empty() && std::isinf(d));
    }

    // 2. UTF-8 -> first UTF-16 code unit (System.Char)
    {
        std::uint16_t ch = 0;
        CHECK(DecodeFirstUtf16CodeUnit("A", ch) && ch == 0x0041u);
        // 2-byte UTF-8: U+00E9 ('é') = C3 A9
        CHECK(DecodeFirstUtf16CodeUnit("\xC3\xA9", ch) && ch == 0x00E9u);
        // 3-byte UTF-8: U+4E2D ('中') = E4 B8 AD
        CHECK(DecodeFirstUtf16CodeUnit("\xE4\xB8\xAD", ch) && ch == 0x4E2Du);
        // 4-byte UTF-8: U+1F600 ('😀') = F0 9F 98 80 -> high surrogate 0xD83D
        CHECK(DecodeFirstUtf16CodeUnit("\xF0\x9F\x98\x80", ch) && ch == 0xD83Du);
        // Reject empty, truncated, overlong, and surrogate code points
        CHECK(!DecodeFirstUtf16CodeUnit("", ch));
        CHECK(!DecodeFirstUtf16CodeUnit("\xC3", ch));
        CHECK(!DecodeFirstUtf16CodeUnit("\xC0\xAF", ch));
        CHECK(!DecodeFirstUtf16CodeUnit("\xED\xA0\x80", ch));
    }

    // 3. ClampRpcLimit clamps above max to max (not reset to default)
    {
        CHECK(ClampRpcLimit(0, 5000u, 50000u) == 5000u);
        CHECK(ClampRpcLimit(-10, 5000u, 50000u) == 5000u);
        CHECK(ClampRpcLimit(1234, 5000u, 50000u) == 1234u);
        CHECK(ClampRpcLimit(50000, 5000u, 50000u) == 50000u);
        CHECK(ClampRpcLimit(99999, 5000u, 50000u) == 50000u);
    }

    // 4. 32-bit OOM threshold scales with total virtual address space
    {
        constexpr std::uint64_t kGiB = 1024ULL * 1024 * 1024;
        CHECK(ComputeX86PrivateUsageRefuseThreshold(2ULL * kGiB) == (1536ULL * 1024 * 1024));
        CHECK(ComputeX86PrivateUsageRefuseThreshold(4ULL * kGiB) == (3ULL * kGiB));
        CHECK(ComputeX86PrivateUsageRefuseThreshold(0ULL) == (1536ULL * 1024 * 1024));

        // A snapshot stops before the address space of a 32-bit process ends, whatever
        // headroom the machine's memory would allow.
        using Discrete::ExportHelpers::ComputeSnapshotMemoryBudget;
        for (const std::uint64_t space : {0ULL, 2ULL * kGiB, 3ULL * kGiB, 4ULL * kGiB}) {
            const std::uint64_t real = space != 0 ? space : 2ULL * kGiB;
            const std::uint64_t allowed = ComputeX86PrivateUsageRefuseThreshold(space) - 1;
            const std::uint64_t budget = ComputeSnapshotMemoryBudget(allowed, 4ULL * kGiB, 4, space);
            CHECK(budget > allowed + real / 25 && budget < real - real / 8);
        }
        CHECK(ComputeSnapshotMemoryBudget(kGiB, 100, 4, 4ULL * kGiB) == kGiB + 100);

        // The address space can be full long before the private memory says so. One that lets a
        // snapshot start leaves it room before the decode has to stop.
        using namespace Discrete::ExportHelpers;
        for (const std::uint64_t space : {2ULL * kGiB, 4ULL * kGiB}) {
            CHECK(FreeShareBelow(space / 20, space, kSnapshotStopFreePercent));
            CHECK(FreeShareBelow(space / 8, space, kSnapshotRefuseFreePercent));
            CHECK(!FreeShareBelow(space / 8, space, kSnapshotStopFreePercent));
            CHECK(!FreeShareBelow(space / 4, space, kSnapshotRefuseFreePercent));
        }
        CHECK(!FreeShareBelow(0, 0, kSnapshotRefuseFreePercent));
        CHECK(ComputeSnapshotMemoryBudget(6ULL * kGiB, 4ULL * kGiB, 8, 128ULL * 1024 * kGiB) == 10ULL * kGiB);
        CHECK(ComputeSnapshotMemoryBudget(6ULL * kGiB, 4ULL * kGiB, 8, 0) == 10ULL * kGiB);
    }

    // 5. ComputeGameBuildId returns empty for a non-loaded module, non-empty for nullptr (host EXE)
    {
        CHECK(Discrete::Snapshot::ComputeGameBuildId(L"definitely_not_loaded_discrete_probe_12345.dll").empty());
        const std::string hostId = Discrete::Snapshot::ComputeGameBuildId(nullptr);
        CHECK(hostId.size() == 16u);
        CHECK(Discrete::Snapshot::ComputeModuleCodeId(L"definitely_not_loaded_discrete_probe_12345.dll").empty());
        CHECK(Discrete::Snapshot::ComputeModuleCodeId(nullptr).size() == 16u);
    }

    // 6. The fingerprint of a Mono game's own code
    {
        namespace fs = std::filesystem;
        using Discrete::Snapshot::ComputeManagedCodeId;
        const fs::path dir = fs::temp_directory_path() /
            ("discrete-code-id-" + std::to_string(::GetCurrentProcessId()));
        fs::create_directories(dir);
        const auto write = [&dir](const char* name, const char* text) { std::ofstream(dir / name) << text; };
        const auto id = [&dir] { return ComputeManagedCodeId(dir.wstring()); };
        CHECK(id().empty());
        CHECK(ComputeManagedCodeId((dir / "no-such-folder").wstring()).empty());

        write("Assembly-CSharp.dll", "1");
        write("Game.Core.dll", "1");
        const std::string first = id();
        CHECK(first.size() == 16u && id() == first);

        // Any of the assemblies may be the one with the game's code.
        for (const char* name : {"Assembly-CSharp.dll", "Game.Core.dll"}) {
            const auto written = fs::last_write_time(dir / name);
            fs::last_write_time(dir / name, written + std::chrono::hours(1));
            const std::string later = id();
            CHECK(later != first);
            write(name, "22");
            fs::last_write_time(dir / name, written);
            CHECK(id() != first && id() != later);
            write(name, "1");
            fs::last_write_time(dir / name, written);
            CHECK(id() == first);
        }
        write("Game.Ui.dll", "1");
        CHECK(id() != first);
        fs::remove(dir / "Game.Ui.dll");
        CHECK(id() == first);
        std::error_code ignored;
        fs::remove_all(dir, ignored);
    }
}

// ============================================================================
// Session ownership isolation, per-owner DropForOwner cleanup, and Snapshot
// sharedClasses off-lock payload lifetime
// ============================================================================
void Test_CL6_SessionOwnershipAndSharedClasses() {
    // 1. Snapshot::SessionManager owner enforcement + DropForOwner + sharedClasses survival
    {
        auto& mgr = Discrete::Snapshot::SessionManager::Instance();
        mgr.DropAll();

        auto s1 = std::make_unique<Discrete::Snapshot::Session>();
        std::vector<Discrete::Snapshot::ClassPayload> payloads;
        payloads.push_back(nlohmann::json{{"name", "Hero"}});
        payloads.push_back(nlohmann::json{{"name", "Enemy"}});
        s1->sharedClasses = std::make_shared<const std::vector<Discrete::Snapshot::ClassPayload>>(
            std::move(payloads));
        const std::uint64_t id1 = mgr.Begin(std::move(s1), /*ownerClientId=*/101u);

        auto s2 = std::make_unique<Discrete::Snapshot::Session>();
        const std::uint64_t id2 = mgr.Begin(std::move(s2), /*ownerClientId=*/202u);

        // Wrong owner cannot View or End session 1
        bool viewedWrong = mgr.View(id1, [](Discrete::Snapshot::Session&) {}, /*callerClientId=*/202u);
        CHECK(!viewedWrong);
        CHECK(!mgr.End(id1, /*callerClientId=*/202u));

        // Right owner grabs sharedClasses, then session is ended; local shared_ptr stays valid
        std::shared_ptr<const std::vector<Discrete::Snapshot::ClassPayload>> held;
        bool viewedRight = mgr.View(id1, [&](Discrete::Snapshot::Session& s) {
            held = s.sharedClasses;
        }, /*callerClientId=*/101u);
        CHECK(viewedRight);
        CHECK(held && held->size() == 2u);

        // DropForOwner(101) drops only id1, leaving id2 intact
        CHECK(mgr.DropForOwner(101u) == 1u);
        CHECK(mgr.DropForOwner(101u) == 0u);
        CHECK(held->at(0).at("name") == "Hero");
        CHECK(held->at(1).at("name") == "Enemy");
        CHECK(!mgr.View(id1, [](Discrete::Snapshot::Session&) {}, 101u));
        CHECK(mgr.View(id2, [](Discrete::Snapshot::Session&) {}, 202u));
        CHECK(mgr.End(id2, 202u));
        mgr.DropAll();
    }

    // 2. ValueScan::SessionManager owner enforcement + DropForOwner
    {
        auto& mgr = Discrete::ValueScan::SessionManager::Instance();
        mgr.DropAll();

        Discrete::OwnMemory::Vector<Discrete::ValueScan::Candidate> c1(1);
        c1[0].addr = 0x1000u;
        const std::uint64_t id1 = mgr.Begin(Discrete::Memory::ValueDataType::Int32, std::move(c1), 11u);
        const std::uint64_t id2 = mgr.Begin(Discrete::Memory::ValueDataType::Int32, {}, 22u);

        CHECK(!mgr.RefineWith(id1, [](Discrete::Memory::ValueDataType, Discrete::OwnMemory::Vector<Discrete::ValueScan::Candidate>&) {}, 22u));
        CHECK(!mgr.ViewWith(id1, [](Discrete::Memory::ValueDataType, const Discrete::OwnMemory::Vector<Discrete::ValueScan::Candidate>&) {}, 22u));
        CHECK(!mgr.End(id1, 22u));

        std::size_t seen = 0;
        CHECK(mgr.ViewWith(id1, [&](Discrete::Memory::ValueDataType, const Discrete::OwnMemory::Vector<Discrete::ValueScan::Candidate>& v) {
            seen = v.size();
        }, 11u));
        CHECK(seen == 1u);

        CHECK(mgr.DropForOwner(11u) == 1u);
        CHECK(!mgr.End(id1, 11u));
        CHECK(mgr.End(id2, 22u));
        mgr.DropAll();
    }

    // 3. GroupScan::SessionManager owner enforcement + DropForOwner
    {
        auto& mgr = Discrete::GroupScan::SessionManager::Instance();
        mgr.DropAll();

        std::vector<Discrete::GroupScan::SlotSpec> slots(2);
        const std::uint64_t id1 = mgr.Begin(slots, {}, 33u);
        const std::uint64_t id2 = mgr.Begin(slots, {}, 44u);

        CHECK(!mgr.RefineWith(id1, [](std::vector<Discrete::GroupScan::SlotSpec>&, std::vector<Discrete::GroupScan::Candidate>&) {}, 44u));
        CHECK(!mgr.ViewWith(id1, [](std::vector<Discrete::GroupScan::SlotSpec>&, std::vector<Discrete::GroupScan::Candidate>&) {}, 44u));
        CHECK(!mgr.End(id1, 44u));
        CHECK(mgr.ViewWith(id1, [](std::vector<Discrete::GroupScan::SlotSpec>&, std::vector<Discrete::GroupScan::Candidate>&) {}, 33u));

        CHECK(mgr.DropForOwner(33u) == 1u);
        CHECK(!mgr.End(id1, 33u));
        CHECK(mgr.End(id2, 44u));
        mgr.DropAll();
    }

    // Value / group sessions outlive a pause of play; the idle window still reaps them.
    {
        namespace VS = Discrete::ValueScan;
        namespace GS = Discrete::GroupScan;
        auto& vm = VS::SessionManager::Instance();
        auto& gm = GS::SessionManager::Instance();
        vm.DropAll();
        gm.DropAll();
        vm.Begin(Discrete::Memory::ValueDataType::Int32, {}, 77);
        gm.Begin({}, {}, 77);
        const auto now = std::chrono::steady_clock::now();
        vm.ExpireOldSessions(now + std::chrono::minutes(30));
        gm.ExpireOldSessions(now + std::chrono::minutes(30));
        CHECK(vm.GetStats().sessionCount == 1);
        CHECK(gm.GetStats().sessionCount == 1);
        vm.ExpireOldSessions(now + VS::SessionManager::kExpirySeconds + std::chrono::minutes(1));
        gm.ExpireOldSessions(now + GS::SessionManager::kExpirySeconds + std::chrono::minutes(1));
        CHECK(vm.GetStats().sessionCount == 0);
        CHECK(gm.GetStats().sessionCount == 0);
    }
}

// ============================================================================
// RetryPolicy throttle & SafePeScan::ScanReadableSpans page fallback preserving
// readable pages before AND after a PAGE_NOACCESS page
// ============================================================================
void Test_BL1_BL5_RetryThrottleAndPageFallback() {
    // 1. RetryPolicy::CanRetryNow & NonZeroTick
    {
        using Discrete::RetryPolicy::CanRetryNow;
        using Discrete::RetryPolicy::NonZeroTick;
        CHECK(NonZeroTick(0u) == 1u);
        CHECK(NonZeroTick(42u) == 42u);
        CHECK(CanRetryNow(0u, 100u, 1000u));
        CHECK(!CanRetryNow(1000u, 1000u, 1000u));
        CHECK(!CanRetryNow(1000u, 1999u, 1000u));
        CHECK(CanRetryNow(1000u, 2000u, 1000u));
        // Unsigned wraparound safety
        const std::uint64_t nearMax = (std::numeric_limits<std::uint64_t>::max)() - 100u;
        CHECK(!CanRetryNow(nearMax, 500u, 1000u));
        CHECK(CanRetryNow(nearMax, 950u, 1000u));
    }

    // 2. 4-page region with page 2 set to PAGE_NOACCESS; single 16 KiB chunk fails
    //    whole-chunk read, falls back to 4 KiB pages, visits pages 0+1 (8 KiB coalesced
    //    BEFORE bad page) and page 3 (4 KiB AFTER), and reports failedPages == 1.
    {
        constexpr std::size_t kPage = 4096u;
        constexpr std::size_t kTotal = 4u * kPage;
        auto* mem = static_cast<std::uint8_t*>(
            ::VirtualAlloc(nullptr, kTotal, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
        CHECK(mem != nullptr);
        if (mem != nullptr) {
            std::memset(mem, 0, kTotal);
            const std::uintptr_t needle = static_cast<std::uintptr_t>(0x12345678u);
            // Place needle in page 0, page 1 (before bad page), and page 3 (after bad page)
            std::memcpy(mem + 64u, &needle, sizeof(needle));
            std::memcpy(mem + kPage + 128u, &needle, sizeof(needle));
            std::memcpy(mem + 3u * kPage + 256u, &needle, sizeof(needle));

            DWORD oldProt = 0;
            CHECK(::VirtualProtect(mem + 2u * kPage, kPage, PAGE_NOACCESS, &oldProt) != FALSE);

            Discrete::OwnMemory::Vector<std::uint8_t> scratch;
            std::size_t failedPages = 0;
            std::size_t spanCount = 0;
            std::size_t totalReadBytes = 0;
            std::size_t needleHits = 0;
            Discrete::SafePeScan::ScanReadableSpans(
                mem, kTotal, /*chunkBytes=*/kTotal, /*overlapBytes=*/0u, scratch,
                [&](const std::uint8_t* local, const std::uint8_t*, std::size_t len) -> bool {
                    ++spanCount;
                    totalReadBytes += len;
                    for (std::size_t i = 0; i + sizeof(needle) <= len; i += sizeof(needle)) {
                        std::uintptr_t v = 0;
                        std::memcpy(&v, local + i, sizeof(v));
                        if (v == needle) ++needleHits;
                    }
                    return true;
                },
                &failedPages);

            CHECK(failedPages == 1u);
            CHECK(spanCount == 2u);
            CHECK(totalReadBytes == 3u * kPage);
            CHECK(needleHits == 3u);

            ::VirtualProtect(mem + 2u * kPage, kPage, PAGE_READWRITE, &oldProt);
            ::VirtualFree(mem, 0, MEM_RELEASE);
        }
    }
}

// ============================================================================
// MethodSignatureFormat humanSuffix disambiguation & ComputeBackwardScanRange
// near-zero clamping
// ============================================================================
void Test_BL10_BL11_MethodSignatureAndScanRange() {
    // 1. ShortenManagedTypeName + MakeHumanSuffix
    {
        using Discrete::Shared::ShortenManagedTypeName;
        using Discrete::Shared::MakeHumanSuffix;

        // Primitives + primitive arrays (strip [] BEFORE kMap lookup)
        CHECK(ShortenManagedTypeName("System.Int32") == "int");
        CHECK(ShortenManagedTypeName("System.Int32[]") == "intArr");
        CHECK(ShortenManagedTypeName("System.Single[,]") == "floatArr");
        CHECK(ShortenManagedTypeName("System.String[][]") == "stringArrArr");
        CHECK(ShortenManagedTypeName("UnityEngine.Vector3") == "Vector3");
        CHECK(ShortenManagedTypeName("") == "T");

        // Nested types under generic outer class must not collide on Outer
        CHECK(ShortenManagedTypeName("Ns.Outer`1/Inner") == "Inner");
        CHECK(ShortenManagedTypeName("Ns.Outer`1/Other") == "Other");
        CHECK(ShortenManagedTypeName("Ns.Outer`1<System.Int32>/Inner<System.String>") == "Inner_string");

        // Generic instantiations preserve shortened type arguments (both <...> and Mono [...])
        CHECK(ShortenManagedTypeName("System.Collections.Generic.List`1<System.Int32>") == "List_int");
        CHECK(ShortenManagedTypeName("System.Collections.Generic.List`1<System.String>") == "List_string");
        CHECK(ShortenManagedTypeName("System.Collections.Generic.List`1[System.Int32]") == "List_int");
        CHECK(ShortenManagedTypeName("System.Collections.Generic.List`1[System.Int32][]") == "List_intArr");
        CHECK(ShortenManagedTypeName("System.Collections.Generic.Dictionary`2<System.String, System.Int32>")
              == "Dictionary_string_int");
        CHECK(ShortenManagedTypeName(
                  "System.Collections.Generic.Dictionary`2<System.String, System.Collections.Generic.List`1<System.Single>>")
              == "Dictionary_string_List_float");

        // MakeHumanSuffix distinguishes overloaded generic parameters
        CHECK(MakeHumanSuffix({"System.Collections.Generic.List`1<System.Int32>"}) == "List_int");
        CHECK(MakeHumanSuffix({"System.Collections.Generic.List`1<System.String>"}) == "List_string");
        CHECK(MakeHumanSuffix({"System.Int32[]", "System.Single"}) == "intArr_float");
        CHECK(MakeHumanSuffix({"System.Single", "System.Single", "System.Single"}) == "3float");
        CHECK(MakeHumanSuffix({}) == "noargs");
    }

    // 2. ComputeBackwardScanRange never underflows near address 0 and keeps
    //    rangeStart == start - (maxSteps - 1) * stride and bufIdx == p - rangeStart.
    {
        using Discrete::AddressBounds::ComputeBackwardScanRange;
        constexpr std::size_t kStride = 8u;

        // Normal high address
        const auto hi = ComputeBackwardScanRange(0x100004u, 4096u, kStride);
        CHECK(hi.start == 0x100000u);
        CHECK(hi.maxSteps == 512u);
        CHECK(hi.bulkBytes == 4096u);
        CHECK(hi.rangeStart == hi.start - (hi.maxSteps - 1u) * kStride);
        CHECK(hi.scannedTo == hi.start + kStride);

        // Near-zero addresses: 0x0, 0x4, 0x8, 0x18, 0x24
        const std::uintptr_t nearZeroAddrs[] = {0x0u, 0x4u, 0x8u, 0x18u, 0x24u};
        for (std::uintptr_t a : nearZeroAddrs) {
            const auto r = ComputeBackwardScanRange(a, 4096u, kStride);
            CHECK(r.rangeStart == 0u);
            CHECK(r.maxSteps == static_cast<std::size_t>(r.start / kStride) + 1u);
            CHECK(r.bulkBytes == r.maxSteps * kStride);
            CHECK(r.start >= (r.maxSteps - 1u) * kStride);
            CHECK(r.rangeStart == r.start - (r.maxSteps - 1u) * kStride);
            for (std::size_t i = 0; i < r.maxSteps; ++i) {
                const std::uintptr_t p = r.start - i * kStride;
                const std::size_t bufIdx = (r.maxSteps - 1u - i) * kStride;
                CHECK(p >= r.rangeStart);
                CHECK(bufIdx == static_cast<std::size_t>(p - r.rangeStart));
                CHECK(bufIdx + kStride <= r.bulkBytes);
            }
        }
    }
}

// ============================================================================
// Logger atomic FILE_APPEND_DATA writes + FILE_SHARE_DELETE rotation
// ============================================================================
void Test_AL11_LoggerAtomicAppendAndConcurrentRename() {
    wchar_t prevLocalAppData[MAX_PATH * 2] = {};
    const DWORD prevLen = ::GetEnvironmentVariableW(
        L"LOCALAPPDATA", prevLocalAppData, static_cast<DWORD>(std::size(prevLocalAppData)));

    wchar_t tempDir[MAX_PATH] = {};
    const DWORD tmpLen = ::GetTempPathW(static_cast<DWORD>(std::size(tempDir)), tempDir);
    CHECK(tmpLen > 0 && tmpLen < std::size(tempDir));
    if (tmpLen == 0) return;

    const std::wstring pidStr = std::to_wstring(::GetCurrentProcessId());
    const std::wstring sandboxRoot = std::wstring(tempDir) + L"discrete_al11_test_" + pidStr;
    ::CreateDirectoryW(sandboxRoot.c_str(), nullptr);
    CHECK(::SetEnvironmentVariableW(L"LOCALAPPDATA", sandboxRoot.c_str()) != FALSE);

    Discrete::Log::Init();
    Discrete::Log::Write(L"init", "al11-line-alpha");
    Discrete::Log::Write(L"init", "al11-line-beta");

    const std::wstring logDir = sandboxRoot + L"\\discrete\\Logs\\" + pidStr + L"\\init";
    const std::wstring currentPath = logDir + L"\\current.log";
    const std::wstring rotatedPath = logDir + L"\\rotated.log";

    auto readAllUtf8 = [](const std::wstring& path) -> std::string {
        HANDLE h = ::CreateFileW(path.c_str(), GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (h == INVALID_HANDLE_VALUE) return {};
        std::string out;
        char buf[1024];
        DWORD got = 0;
        while (::ReadFile(h, buf, sizeof(buf), &got, nullptr) && got > 0) {
            out.append(buf, got);
        }
        ::CloseHandle(h);
        return out;
    };

    const std::string beforeRotate = readAllUtf8(currentPath);
    CHECK(beforeRotate.find("al11-line-alpha\n") != std::string::npos);
    CHECK(beforeRotate.find("al11-line-beta\n") != std::string::npos);

    // Simulate a second module holding an append handle with FILE_SHARE_DELETE
    // while another module rotates current.log -> rotated.log.
    HANDLE secondWriter = ::CreateFileW(
        currentPath.c_str(),
        FILE_APPEND_DATA,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        nullptr,
        OPEN_EXISTING,
        FILE_ATTRIBUTE_NORMAL,
        nullptr);
    CHECK(secondWriter != INVALID_HANDLE_VALUE);
    if (secondWriter != INVALID_HANDLE_VALUE) {
        CHECK(::MoveFileExW(currentPath.c_str(), rotatedPath.c_str(), MOVEFILE_REPLACE_EXISTING) != FALSE);
        // Subsequent Log::Write must create a fresh current.log without failing.
        Discrete::Log::Write(L"init", "al11-line-gamma");
        ::CloseHandle(secondWriter);
    }

    const std::string afterRotate = readAllUtf8(currentPath);
    CHECK(afterRotate.find("al11-line-gamma\n") != std::string::npos);
    CHECK(afterRotate.find("al11-line-alpha\n") == std::string::npos);

    Discrete::Log::Shutdown();

    // Restore environment & clean up sandbox files/directories.
    ::SetEnvironmentVariableW(L"LOCALAPPDATA", prevLen > 0 ? prevLocalAppData : nullptr);
    ::DeleteFileW(currentPath.c_str());
    ::DeleteFileW(rotatedPath.c_str());
    ::RemoveDirectoryW(logDir.c_str());
    ::RemoveDirectoryW((sandboxRoot + L"\\discrete\\Logs\\" + pidStr).c_str());
    ::RemoveDirectoryW((sandboxRoot + L"\\discrete\\Logs").c_str());
    ::RemoveDirectoryW((sandboxRoot + L"\\discrete").c_str());
    ::RemoveDirectoryW(sandboxRoot.c_str());
}

}  // namespace

// ============================================================================
// Address operands of a 32-bit AOB pattern: the caller's memory query decides
// which 4-byte operands are wildcarded.
// ============================================================================
void Test_DR1_AobAddressOperands() {
    using Discrete::Aob::PatternResult;
    using Discrete::Aob::WildcardAddressOperands;

    // push imm32; mov eax, imm32; ret
    const std::uint8_t code[] = {0x68, 0x10, 0x20, 0x30, 0x04, 0xB8, 0x05, 0x00, 0x00, 0x00, 0xC3};
    const auto build = [&code] {
        PatternResult r;
        r.length = sizeof(code);
        r.bytes.assign(code, code + sizeof(code));
        r.wildcardMask.assign(sizeof(code), false);
        r.pattern = "68 10 20 30 04 B8 05 00 00 00 C3";
        return r;
    };
    const std::size_t offsets[] = {1, 6};

    // Only the operand the predicate accepts is wildcarded.
    {
        PatternResult r = build();
        WildcardAddressOperands(r, r.bytes.data(), r.bytes.size(), offsets, 2,
                                [](std::uintptr_t v) noexcept { return v == 0x04302010u; });
        CHECK(r.pattern == "68 ?? ?? ?? ?? B8 05 00 00 00 C3");
        CHECK(r.absAddrCount == 1);
        for (std::size_t i = 0; i < r.wildcardMask.size(); ++i) {
            CHECK(r.wildcardMask[i] == (i >= 1 && i <= 4));
        }
        CHECK(r.bytes[1] == 0x10);  // the raw bytes stay literal
    }
    // A real memory query: an address of this process is taken, a small constant is not.
    {
        PatternResult r = build();
        static int target = 0;
        const std::uintptr_t addr = reinterpret_cast<std::uintptr_t>(&target);
        const std::uint32_t low = static_cast<std::uint32_t>(addr);
        std::memcpy(r.bytes.data() + 1, &low, sizeof(low));
        WildcardAddressOperands(r, r.bytes.data(), r.bytes.size(), offsets, 2, [](std::uintptr_t v) noexcept {
            return Discrete::Memory::IsReadable(reinterpret_cast<const void*>(v), 1);
        });
        CHECK(!r.wildcardMask[6]);
        // The operand is 4 bytes, so a 64-bit address does not survive in it.
        if (sizeof(void*) == 4) CHECK(r.wildcardMask[1] && r.absAddrCount == 1);
    }
    // A range that ends at or past the top of the address space is no address; the operand -1 asks for one.
    {
        const auto at = [](std::uintptr_t v) { return reinterpret_cast<const void*>(v); };
        CHECK(!Discrete::Memory::IsReadable(at(UINTPTR_MAX), 1));
        CHECK(!Discrete::Memory::IsReadable(at(UINTPTR_MAX - 7), 16));
        CHECK(!Discrete::Memory::IsWritable(at(UINTPTR_MAX), 1));
        static const int local = 0;
        CHECK(!Discrete::Memory::IsReadable(&local, SIZE_MAX));
    }
    // Out-of-range positions and a null predicate change nothing.
    {
        PatternResult r = build();
        const std::size_t bad[] = {8, 11, static_cast<std::size_t>(-1)};
        WildcardAddressOperands(r, r.bytes.data(), r.bytes.size(), bad, 3, [](std::uintptr_t) noexcept { return true; });
        WildcardAddressOperands(r, r.bytes.data(), r.bytes.size(), offsets, 2, nullptr);
        CHECK(r.pattern == build().pattern);
        CHECK(r.absAddrCount == 0);
        // The last four bytes are in range.
        const std::size_t last[] = {7};
        WildcardAddressOperands(r, r.bytes.data(), r.bytes.size(), last, 1,
                                [](std::uintptr_t) noexcept { return true; });
        CHECK(r.pattern == "68 10 20 30 04 B8 05 ?? ?? ?? ??");
    }
    // The window ends inside an instruction.
    {
        using Discrete::Aob::BuildPattern;
        const auto yes = [](std::uintptr_t v) noexcept { return v == 0x04302010u; };
        // The whole value comes from the bytes after the window; without them it stays literal.
        CHECK(BuildPattern(code, 3, true, 32, yes, sizeof(code) - 3).pattern == "68 ?? ??");
        CHECK(BuildPattern(code, 3, true, 32, yes, sizeof(code) - 3).absAddrCount == 1);
        CHECK(BuildPattern(code, 3, true, 32, yes).pattern == "68 10 20");
        CHECK(BuildPattern(code, 8, true, 32, yes, 3).pattern == "68 ?? ?? ?? ?? B8 05 00");
        // sub rsp, 28; call rel32
        const std::uint8_t call[] = {0x48, 0x83, 0xEC, 0x28, 0xE8, 0x8E, 0x2F, 0x01, 0x00};
        for (const std::size_t lookahead : {std::size_t{0}, std::size_t{1}, std::size_t{2}}) {
            const PatternResult r = BuildPattern(call, 7, true, 64, nullptr, lookahead);
            CHECK(r.pattern == "48 83 EC 28 E8 ?? ??");
            CHECK(!r.decoderBailed && r.relBranchCount == 1 && r.instructionCount == 1);
            CHECK(r.bytes.size() == 7 && r.requestedLength == 7);
        }
    }
}

// ============================================================================
// global-metadata.dat load retries: a rejected file is final, anything else is
// retried at most once per interval.
// ============================================================================
void Test_DR5_MetadataLoadGate() {
    using Discrete::IL2CPP::Metadata::LoadGate;
    constexpr std::uint64_t kInterval = LoadGate::kRetryIntervalMs;

    LoadGate transient;
    CHECK(transient.ShouldTry(0));
    transient.NoteFailure(/*fileRead=*/false, 1000);
    CHECK(!transient.ShouldTry(1000));
    CHECK(!transient.ShouldTry(1000 + kInterval - 1));
    CHECK(transient.ShouldTry(1000 + kInterval));
    // The file was readable on a later attempt, and rejected.
    transient.NoteFailure(/*fileRead=*/true, 1000 + kInterval);
    CHECK(!transient.ShouldTry(1000 + 100 * kInterval));

    LoadGate rejected;
    rejected.NoteFailure(/*fileRead=*/true, 0);
    CHECK(!rejected.ShouldTry(0));
    CHECK(!rejected.ShouldTry(std::numeric_limits<std::uint64_t>::max()));
}

static void Test_ProxyHostFilter() {
    using Discrete::Proxy::IsKnownNonGameHost;
    CHECK(IsKnownNonGameHost(L"C:\\Games\\Foo\\UnityCrashHandler64.exe"));
    CHECK(IsKnownNonGameHost(L"C:/Games/Foo/UnityCrashHandler32.exe"));
    CHECK(IsKnownNonGameHost(L"\\\\?\\C:\\Games\\Foo\\unitycrashhandler.EXE"));
    CHECK(IsKnownNonGameHost(L"C:\\dist\\DiscreteUI.exe"));
    CHECK(IsKnownNonGameHost(L"discreteui.exe"));

    // A game is never refused: only the whole file name counts, not a folder and not a part.
    CHECK(!IsKnownNonGameHost(L"C:\\Games\\Foo\\Foo.exe"));
    CHECK(!IsKnownNonGameHost(L"C:\\DiscreteUI.exe\\Foo.exe"));
    CHECK(!IsKnownNonGameHost(L"C:\\DiscreteUI.exe/Foo.exe"));
    CHECK(!IsKnownNonGameHost(L"C:\\Games\\UnityCrashHandler64.exe.exe"));
    CHECK(!IsKnownNonGameHost(L"C:\\Games\\MyDiscreteUI.exe"));
    CHECK(!IsKnownNonGameHost(L"C:\\Games\\UnityCrashHandler6.exe"));
    CHECK(!IsKnownNonGameHost(L"C:\\Games\\DiscreteUI"));
    CHECK(!IsKnownNonGameHost(L"C:\\Games\\DiscreteUI.exe\\\\"));
    CHECK(!IsKnownNonGameHost(L""));
    CHECK(!IsKnownNonGameHost(nullptr));
}

static void Test_InstanceClassCheck() {
    using Discrete::Shared::CheckInstanceClass;
    using Discrete::Shared::InstanceClassVerdict;
    struct Cls { const Cls* parent; const char* ns; const char* name; };
    const Cls object{nullptr, "System", "Object"};
    const Cls engineObject{&object, "UnityEngine", "Object"};
    const Cls component{&engineObject, "UnityEngine", "Component"};
    const Cls behaviour{&component, "UnityEngine", "MonoBehaviour"};
    const Cls player{&behaviour, "", "PlayerController"};
    const Cls playerData{&object, "", "PlayerData"};
    const Cls gameObject{&engineObject, "UnityEngine", "GameObject"};
    const Cls iface{nullptr, "System.Collections", "IEnumerable"};
    const Cls listDef{&object, "System.Collections.Generic", "List`1"};
    const Cls listInt{&object, "System.Collections.Generic", "List`1"};

    auto parent = [](const Cls* k) { return k->parent; };
    auto ident = [](const Cls* k) { return std::make_pair(std::string(k->ns), std::string(k->name)); };
    auto check = [&](const Cls* obj, const Cls* target, bool vt = false) {
        return CheckInstanceClass(obj, target, vt, parent, ident);
    };

    CHECK(check(&player, &component) == InstanceClassVerdict::Compatible);
    CHECK(check(&component, &component) == InstanceClassVerdict::Compatible);
    CHECK(check(&gameObject, &engineObject) == InstanceClassVerdict::Compatible);
    CHECK(check(&playerData, &object) == InstanceClassVerdict::Compatible);
    // Component.get_gameObject on a plain class, or on a GameObject, is refused.
    CHECK(check(&playerData, &component) == InstanceClassVerdict::Incompatible);
    CHECK(check(&gameObject, &component) == InstanceClassVerdict::Incompatible);
    // A method resolved on the generic definition accepts an instantiation of it.
    CHECK(check(&listInt, &listDef) == InstanceClassVerdict::Compatible);
    // Not judged: an interface target, a struct target, and a chain that never ends.
    CHECK(check(&playerData, &iface) == InstanceClassVerdict::Unchecked);
    CHECK(check(&playerData, &component, true) == InstanceClassVerdict::Unchecked);
    Cls loop{nullptr, "", "Loop"};
    loop.parent = &loop;
    CHECK(check(&loop, &component) == InstanceClassVerdict::Unchecked);
    // A pointer with no class is not an object.
    CHECK(check(nullptr, &component) == InstanceClassVerdict::NotAnObject);

    // Which classes have m_CachedPtr behind the header.
    auto unityObject = [&](const Cls* k) {
        return Discrete::Shared::DerivesFrom(k, "UnityEngine", "Object", parent, ident);
    };
    CHECK(unityObject(&player) && unityObject(&gameObject) && unityObject(&engineObject));
    CHECK(!unityObject(&playerData) && !unityObject(&object) && !unityObject(&iface) && !unityObject(&loop));
    CHECK(!unityObject(nullptr));

    // Names are copied only as far as they can be read.
    const char text[] = "Component";
    auto readAll = [](const char* q, char& c) { c = *q; return true; };
    auto readFour = [&](const char* q, char& c) { if (q >= text + 4) return false; c = *q; return true; };
    CHECK(Discrete::Shared::ReadBoundedName(text, readAll) == "Component");
    CHECK(Discrete::Shared::ReadBoundedName(text, readFour) == "Comp");
    CHECK(Discrete::Shared::ReadBoundedName(text, readAll, 3) == "Com");
    CHECK(Discrete::Shared::ReadBoundedName(nullptr, readAll).empty());
}

static void Test_ReuseCache() {
    using List = Discrete::OwnMemory::Vector<std::uint64_t>;
    Discrete::Shared::ReuseCache<List> cache;
    const List list(100000, 7u);
    List out;

    CHECK(!cache.TryCopy(out, 5000, 1000));
    cache.Keep(list, 0, 1000);                      // nobody asked for reuse
    CHECK(cache.KeptCapacity() == 0);

    cache.Keep(list, 5000, 1000);
    CHECK(cache.TryCopy(out, 5000, 6000) && out == list);
    CHECK(cache.KeptCapacity() >= list.size());     // stays for the rest of the run

    out.clear();
    CHECK(!cache.TryCopy(out, 5000, 6001) && out.empty());
    CHECK(cache.KeptCapacity() == 0);               // too old: given back, not only refused

    cache.Keep(list, 5000, 0xFFFFFFF0u);            // the tick count wraps
    CHECK(cache.TryCopy(out, 5000, 0x10));
    CHECK(!cache.TryCopy(out, 0, 0x10));            // a caller that wants a fresh one
    CHECK(cache.KeptCapacity() == 0);

    const std::size_t before = Discrete::OwnMemory::GetUsage().bytes;
    cache.Keep(list, 5000, 1000);
    CHECK(Discrete::OwnMemory::GetUsage().bytes > before);
    cache.Release();
    CHECK(Discrete::OwnMemory::GetUsage().bytes == before);
    CHECK(!cache.TryCopy(out, 5000, 1000));
}

static bool GuardedRead(std::uintptr_t from, void* dst, std::size_t n) {
    return Discrete::Memory::SafeReadBytes(reinterpret_cast<const void*>(from), dst, n);
}

// Three pages of address space of which the one in the middle can be read.
struct LoneReadablePage {
    static constexpr std::size_t kPage = 4096u;
    std::uint8_t* base = static_cast<std::uint8_t*>(
        ::VirtualAlloc(nullptr, 3 * kPage, MEM_RESERVE, PAGE_NOACCESS));
    std::uint8_t* page = base == nullptr ? nullptr : static_cast<std::uint8_t*>(
        ::VirtualAlloc(base + kPage, kPage, MEM_COMMIT, PAGE_READWRITE));

    LoneReadablePage() = default;
    LoneReadablePage(const LoneReadablePage&) = delete;
    LoneReadablePage& operator=(const LoneReadablePage&) = delete;
    ~LoneReadablePage() { if (base != nullptr) ::VirtualFree(base, 0, MEM_RELEASE); }
};

// A range that starts inside an unreadable page still gives what the next page holds.
static void Test_ReadRangeByPage() {
    const LoneReadablePage mem;
    CHECK(mem.page != nullptr);
    if (mem.page == nullptr) return;
    std::memset(mem.page, 0xAB, mem.kPage);

    constexpr std::size_t kStart = 0x18u;
    std::vector<std::uint8_t> got(2 * mem.kPage, 0x11);
    Discrete::AddressBounds::ReadRangeByPage(reinterpret_cast<std::uintptr_t>(mem.base) + kStart,
                                             got.data(), got.size(), GuardedRead);
    std::size_t wrong = 0;
    for (std::size_t i = 0; i < got.size(); ++i) {
        const std::size_t at = kStart + i;
        const bool readable = at >= mem.kPage && at < 2 * mem.kPage;
        if (got[i] != (readable ? 0xAB : 0x11)) ++wrong;
    }
    CHECK(wrong == 0u);
}

// ============================================================================
// System.String objects: what their header says, and the reply fields of a slot
// ============================================================================
namespace {

// As both runtimes lay it out, at either pointer width.
struct StringObject {
    std::uintptr_t header = 0;
    std::uintptr_t sync   = 0;
    std::int32_t   length = 0;
    char16_t       chars[30] = {};

    StringObject(std::uintptr_t headerWord, std::u16string_view text)
        : header(headerWord), length(static_cast<std::int32_t>(text.size())) {
        std::copy(text.begin(), text.end(), chars);
    }
    std::uintptr_t At() const { return reinterpret_cast<std::uintptr_t>(this); }
};
static_assert(offsetof(StringObject, length) == Discrete::ManagedLayout::kStringLengthOffset);
static_assert(offsetof(StringObject, chars) == Discrete::ManagedLayout::kStringCharsOffset);

// A String class, another one, and two vtables of the first as two domains have them.
struct HeaderWords {
    explicit HeaderWords(Discrete::ManagedString::HeaderWord word) {
        const bool direct = word == Discrete::ManagedString::HeaderWord::Class;
        string  = direct ? StringClass() : reinterpret_cast<std::uintptr_t>(stringVTable);
        string2 = direct ? StringClass() : reinterpret_cast<std::uintptr_t>(stringVTable2);
        other   = direct ? OtherClass() : reinterpret_cast<std::uintptr_t>(otherVTable);
        stringVTable[0] = stringVTable2[0] = StringClass();
        otherVTable[0]  = OtherClass();
    }
    HeaderWords(const HeaderWords&)            = delete;
    HeaderWords& operator=(const HeaderWords&) = delete;
    std::uintptr_t StringClass() const { return reinterpret_cast<std::uintptr_t>(&classes[0]); }
    std::uintptr_t OtherClass() const { return reinterpret_cast<std::uintptr_t>(&classes[1]); }

    std::uintptr_t classes[2] = {};
    std::uintptr_t stringVTable[2] = {}, stringVTable2[2] = {}, otherVTable[2] = {};
    std::uintptr_t string = 0, string2 = 0, other = 0;   // as an object's first word
};

}  // namespace

// What callMethod answers for a returned string and float.
static void Test_CallReturnValue() {
    using namespace Discrete::Shared;
    struct Ret {
        enum class Kind { Void, Bool, SignedInt, UnsignedInt, Float, Address, String, NullString, ValueStruct, Unsupported };
        Kind kind = Kind::Void;
        std::int64_t i64 = 0;
        std::uint64_t u64 = 0;
        double f = 0.0;
        std::string s, note;
    };
    const auto json = [](const Ret& r) { return CallReturnValueJson(r).dump(); };
    const auto of = [&json](double f) { Ret r; r.kind = Ret::Kind::Float; r.f = f; return json(r); };
    CHECK(of(1.5) == "1.5" && of(0.0) == "0.0");
    CHECK(of(std::numeric_limits<double>::infinity()) == "\"Infinity\"");
    CHECK(of(-std::numeric_limits<float>::infinity()) == "\"-Infinity\"");
    CHECK(of(std::numeric_limits<double>::quiet_NaN()) == "\"NaN\"");

    Ret r;
    CHECK(json(r) == "null");
    r.kind = Ret::Kind::NullString;  CHECK(json(r) == "null");
    r.kind = Ret::Kind::Address;     CHECK(json(r) == "\"0x0000000000000000\"");
    r.kind = Ret::Kind::String;      CHECK(json(r) == "\"\"");
    r.note = "why";                  CHECK(json(r) == "null");
    r = {}; r.kind = Ret::Kind::Bool; r.i64 = 1;              CHECK(json(r) == "true");
    r = {}; r.kind = Ret::Kind::SignedInt; r.i64 = -3;        CHECK(json(r) == "-3");
    r = {}; r.kind = Ret::Kind::UnsignedInt; r.u64 = ~0ull;   CHECK(json(r) == "18446744073709551615");

    const auto read = [](const StringObject& o) { return ReadStringText(o.At(), GuardedRead); };
    StringObject text(0x10, u"A\u6E2C");
    CHECK(read(text).utf8 == "A\xE6\xB8\xAC" && read(text).problem.empty());
    CHECK(read(StringObject(0x10, u"")).utf8.empty() && read(StringObject(0x10, u"")).problem.empty());
    // A NUL is part of the text here: the method says that it is a string.
    CHECK(read(StringObject(0x10, std::u16string_view(u"a\0b", 3))).utf8 == std::string("a\0b", 3));
    CHECK(!ReadStringText(0x10, GuardedRead).problem.empty());
    text.length = -1;
    CHECK(!read(text).problem.empty());

    constexpr std::int32_t kLimit = Discrete::ManagedString::kMaxStringChars;
    std::vector<std::uint16_t> big(Discrete::ManagedLayout::kStringCharsOffset / 2 + kLimit + 1, u'x');
    const auto at = reinterpret_cast<std::uintptr_t>(big.data());
    const auto sized = [&](std::int32_t length) {
        std::memcpy(reinterpret_cast<void*>(at + Discrete::ManagedLayout::kStringLengthOffset), &length, sizeof(length));
        return ReadStringText(at, GuardedRead);
    };
    CHECK(sized(kLimit).utf8.size() == static_cast<std::size_t>(kLimit) && sized(kLimit).problem.empty());
    const StringText over = sized(kLimit + 1);
    char hex[32];
    std::snprintf(hex, sizeof(hex), "0x%016llX", static_cast<unsigned long long>(at));
    CHECK(over.utf8.empty() && over.problem.find(std::to_string(kLimit + 1)) != std::string::npos &&
          over.problem.find(hex) != std::string::npos);
}

static void Test_StringIdentity() {
    using namespace Discrete::ManagedString;
    for (const HeaderWord word : {HeaderWord::Class, HeaderWord::VTable}) {
        const HeaderWords words(word);
        int reads = 0;
        const auto rd = [&reads](std::uintptr_t from, void* dst, std::size_t n) {
            ++reads;
            return GuardedRead(from, dst, n);
        };
        const auto now = [] { return std::uint64_t{1000}; };
        const StringObject hello(words.string, u"Hello"), again(words.string, u"World"),
            cjk(words.string2, u"\u6E2C\u8A66"), impostor(words.other, u"Hello"), oneChar(words.other, u"H"),
            noHeader(0, u"Hello"), wildHeader(0x10, u"Hello");

        StringIdentity id(word);
        const auto state = [&](const StringObject& o) { return ReadManagedString(o.At(), id, rd).state; };

        // Without a class, and before any object has carried it, the characters alone decide.
        CHECK(state(hello) == StringState::Text && state(impostor) == StringState::Text);
        CHECK(!id.Confirmed());
        id.Resolve(now, [&] { return words.StringClass(); });
        CHECK(id.Class() == words.StringClass());
        CHECK(state(impostor) == StringState::Text && !id.Confirmed());

        reads = 0;
        const StringRead first = ReadManagedString(hello.At(), id, rd);
        CHECK(first.state == StringState::Text && first.length == 5 && first.text.utf8 == "Hello");
        CHECK(id.Confirmed());
        CHECK(reads == (word == HeaderWord::VTable ? 3 : 2));
        reads = 0;
        CHECK(state(again) == StringState::Text);
        CHECK(reads == 2);                                 // a known vtable is not read again
        CHECK(ReadManagedString(cjk.At(), id, rd).text.utf8 == "\xE6\xB8\xAC\xE8\xA9\xA6");
        CHECK(state(hello) == StringState::Text);

        // From here on the header decides, however readable the characters are.
        for (const StringObject* o : {&impostor, &oneChar, &noHeader, &wildHeader}) {
            const StringRead s = ReadManagedString(o->At(), id, rd);
            CHECK(s.state == StringState::OtherClass && s.text.utf8.empty());
        }

        // A String whose contents cannot be right.
        CHECK(state(StringObject(words.string, u"")) == StringState::Text);
        CHECK(state(StringObject(words.string, std::u16string_view(u"a\0b", 3))) == StringState::NotText);
        CHECK(state(StringObject(words.string, u"ab\x01\xD800")) == StringState::NotText);
        StringObject odd(words.string, u"");
        for (const std::int32_t length : {-1, kMaxStringChars + 1}) {
            odd.length = length;
            const StringRead s = ReadManagedString(odd.At(), id, rd);
            CHECK(s.state == StringState::BadLength && s.length == length);
        }
        CHECK(ReadManagedString(0x10, id, rd).state == StringState::HeaderUnreadable);

        const LoneReadablePage mem;
        CHECK(mem.page != nullptr);
        if (mem.page == nullptr) return;
        const StringObject cut(words.string, u"Hello");    // its last characters lie in the next page
        const std::size_t inside = Discrete::ManagedLayout::kStringCharsOffset + 4u;
        std::memcpy(mem.page + mem.kPage - inside, &cut, inside);
        CHECK(ReadManagedString(reinterpret_cast<std::uintptr_t>(mem.page) + mem.kPage - inside, id, rd).state ==
              StringState::CharsUnreadable);

        // The wrong class never turns a real string into an error, and is reported once.
        StringIdentity wrong(word);
        wrong.Resolve(now, [&] { return reinterpret_cast<std::uintptr_t>(&reads); });
        std::uint32_t texts = 0;
        bool early = false;
        for (std::uint32_t i = 0; i < StringIdentity::kDoubtAfter; ++i) {
            early = wrong.TakeDoubt() || early;
            if (ReadManagedString(hello.At(), wrong, rd).state == StringState::Text) ++texts;
        }
        CHECK(texts == StringIdentity::kDoubtAfter && !wrong.Confirmed() && !early);
        CHECK(wrong.TakeDoubt() && !wrong.TakeDoubt());
        CHECK(!id.TakeDoubt());
    }

    // The class is asked for until there is one, and no more than once an interval.
    StringIdentity id(HeaderWord::Class);
    std::uint64_t  tick = 1000;
    std::uintptr_t answer = 0;
    int asked = 0;
    const auto resolve = [&] { id.Resolve([&] { return tick; }, [&] { ++asked; return answer; }); };
    resolve();
    resolve();
    CHECK(asked == 1 && id.Class() == 0);
    answer = 0x1234;
    tick += Discrete::RetryPolicy::kDefaultRetryIntervalMs - 1u;
    resolve();
    CHECK(asked == 1);
    ++tick;
    resolve();
    CHECK(asked == 2 && id.Class() == 0x1234);
    tick += 100000;
    resolve();
    CHECK(asked == 2);
}

static void Test_StringSlots() {
    using namespace Discrete::ManagedString;
    using nlohmann::json;
    const HeaderWords words(HeaderWord::VTable);
    const StringObject sword(words.string, u"Sword"), axe(words.string, u"Axe"), empty(words.string, u""),
        impostor(words.other, u"Sword"), noise(words.string, std::u16string_view(u"a\0b", 3));
    StringIdentity id(HeaderWord::VTable);
    id.Resolve([] { return std::uint64_t{1}; }, [&] { return words.StringClass(); });
    const auto hex = [](std::uintptr_t v) {
        char buf[32];
        std::snprintf(buf, sizeof(buf), "0x%016llX", static_cast<unsigned long long>(v));
        return std::string(buf);
    };
    const auto slot = [&](std::uintptr_t object, CharBudget* budget = nullptr) {
        return DecodeStringSlot(reinterpret_cast<std::uintptr_t>(&object), id, GuardedRead, budget);
    };

    CHECK(slot(sword.At()) == (json{{"ptr", hex(sword.At())}, {"string", "Sword"}, {"string_length", 5}}));
    CHECK(slot(0) == (json{{"ptr", hex(0)}, {"string", nullptr}}));
    CHECK(slot(empty.At()) == (json{{"ptr", hex(empty.At())}, {"string", ""}, {"string_length", 0}}));
    CHECK(slot(impostor.At()) ==
          (json{{"ptr", hex(impostor.At())}, {"string_error", "not a System.String object"}}));
    CHECK(slot(noise.At()) == (json{{"ptr", hex(noise.At())}, {"string_length", 3},
                                    {"string_error", "not text (pointer is not a real string)"}}));
    CHECK(slot(0x10) == (json{{"ptr", hex(0x10)}, {"string_error", "header unreadable"}}));
    CHECK(DecodeStringSlot(0x10, id, GuardedRead) == (json{{"error", "unreadable"}}));

    // A string that goes past what a reply may carry is named, not read; a shorter one after it still fits.
    CharBudget budget(9);
    CHECK(slot(sword.At(), &budget).contains("string"));
    CHECK(slot(sword.At(), &budget) == (json{{"ptr", hex(sword.At())}, {"string_length", 5},
                                             {"string_error", "not read (reply limit)"}}));
    CHECK(slot(axe.At(), &budget)["string"] == "Axe");
    CHECK(slot(impostor.At(), &budget)["string_error"] == "not a System.String object");
    CHECK(slot(axe.At(), &budget)["string_error"] == "not read (reply limit)");
    CHECK(slot(empty.At(), &budget)["string"] == "");

    // fieldFilter: the text of another object is none.
    const auto holds = [&](std::uintptr_t object, const char* op, const char* want) {
        return EvalStringSlotPredicate(reinterpret_cast<std::uintptr_t>(&object), id, GuardedRead, op, want);
    };
    CHECK(holds(sword.At(), "contains", "wor") && holds(sword.At(), "==", "Sword"));
    CHECK(!holds(impostor.At(), "contains", "wor") && !holds(impostor.At(), "==", "Sword"));
    CHECK(holds(sword.At(), "nonempty", "") && !holds(impostor.At(), "nonempty", ""));
    CHECK(holds(impostor.At(), "empty", "") && holds(0, "null", "") && !holds(sword.At(), "empty", ""));
    CHECK(!EvalStringSlotPredicate(0x10, id, GuardedRead, "empty", ""));
}

static void Test_ClassTreeList() {
    struct Klass { std::string name; std::vector<Klass*> nested; };
    struct Row { std::string name; Klass* klass = nullptr; };
    Klass state1{"Outer1/State", {}}, deep{"Outer2/State/Deep", {}}, state2{"Outer2/State", {&deep}};
    Klass outer1{"Outer1", {&state1}}, outer2{"Outer2", {&state2}};

    std::vector<Row> out;
    std::set<const Klass*> listed;
    const auto describe = [](Klass* k, Row& row) { row.name = k->name; row.klass = k; return true; };
    const auto next = [](Klass* outer, void** iter) -> Klass* {
        const auto i = reinterpret_cast<std::uintptr_t>(*iter);
        if (i >= outer->nested.size()) return nullptr;
        *iter = reinterpret_cast<void*>(i + 1);
        return outer->nested[i];
    };
    const auto names = [&] {
        std::vector<std::string> n;
        for (const Row& r : out) n.push_back(r.name);
        return n;
    };
    const auto append = [&](Klass* k) { Discrete::IL2CPP::AppendClassTree(k, out, listed, describe, next); };

    // Two nested classes of one leaf name are two classes.
    append(&outer1);
    append(&outer2);
    const std::vector<std::string> all{"Outer1", "Outer1/State", "Outer2", "Outer2/State", "Outer2/State/Deep"};
    CHECK(names() == all);
    // A class the runtime gives again is not.
    append(&outer1);
    append(&state2);
    append(nullptr);
    CHECK(names() == all);

    // An image that only forwards a type to the one that declares it does not list it.
    struct Image {};
    const Image engine{}, module{};
    using Discrete::IL2CPP::BelongsToImage;
    CHECK(BelongsToImage(&module, &module) && !BelongsToImage(&module, &engine));
    // Without the export that names a class's image nothing is left out.
    CHECK(BelongsToImage<Image>(nullptr, &engine));
}

// The assemblies that load after the class sets were built.
static void Test_LateImages() {
    using Discrete::Shared::kImageRecheckMs;
    Discrete::Shared::ImageRecheckTimer timer;
    CHECK(timer.Due(1000));
    CHECK(!timer.Due(1000));                          // one caller per interval
    CHECK(!timer.Due(1000 + kImageRecheckMs - 1));
    CHECK(timer.Due(1000 + kImageRecheckMs));
    timer.Stamp(90000);
    CHECK(!timer.Due(90000 + kImageRecheckMs - 1));
    timer.Expire();
    CHECK(timer.Due(90001));

    struct Image { int id; };
    struct Assembly { const Image* image; };
    struct Class { const Image* klass; };             // any address will do for a class
    using Words = Discrete::OwnMemory::Vector<std::uintptr_t>;
    static const Image kImages[4] = {{0}, {1}, {2}, {3}};
    const auto word = [](const Image& i) { return reinterpret_cast<std::uintptr_t>(&i); };
    const Words known{word(kImages[0]), word(kImages[1])};
    std::vector<const Image*> walked;
    const auto classesOf = [&](const Image* image) {
        walked.push_back(image);
        return std::vector<Class>{{image}, {nullptr}};
    };

    Words images, classes;
    const std::vector<Assembly> same{{&kImages[1]}, {nullptr}, {&kImages[0]}};
    CHECK(!Discrete::Shared::AppendNewImages(same, known, classesOf, images, classes));
    CHECK(walked.empty() && images.empty() && classes.empty());

    const std::vector<Assembly> grown{{&kImages[0]}, {&kImages[3]}, {&kImages[1]}, {&kImages[2]}};
    CHECK(Discrete::Shared::AppendNewImages(grown, known, classesOf, images, classes));
    CHECK((walked == std::vector<const Image*>{&kImages[3], &kImages[2]}));
    CHECK((images == Words{word(kImages[3]), word(kImages[2])}));
    CHECK(classes == images);
}

// An address the collector gave to an object of another class is not decoded.
static void Test_MonoInstanceCheck() {
    alignas(8) std::uintptr_t enemy[2] = {}, bullet[2] = {};    // two classes
    std::uintptr_t enemyVtable[3]  = {reinterpret_cast<std::uintptr_t>(enemy)};
    std::uintptr_t bulletVtable[3] = {reinterpret_cast<std::uintptr_t>(bullet)};
    const auto vtableAt = reinterpret_cast<std::uintptr_t>(enemyVtable);
    const std::uintptr_t live[2]   = {vtableAt};
    const std::uintptr_t reused[2] = {reinterpret_cast<std::uintptr_t>(bulletVtable)};
    const std::uintptr_t freed[2]  = {};
    const std::uintptr_t noVtable[2] = {reinterpret_cast<std::uintptr_t>(enemy)};

    int vtableReads = 0;
    const auto read = [&](std::uintptr_t from, void* dst, std::size_t n) {
        if (from == vtableAt) ++vtableReads;
        return GuardedRead(from, dst, n);
    };
    Discrete::Mono::MonoInstanceCheck check(reinterpret_cast<std::uintptr_t>(enemy));
    const auto isLive = [&](const std::uintptr_t* object) {
        return check.IsLive(reinterpret_cast<std::uintptr_t>(object), read);
    };
    CHECK(!isLive(freed));
    CHECK(!isLive(reused));
    CHECK(isLive(live));
    CHECK(!isLive(freed) && !isLive(reused) && !isLive(noVtable));
    CHECK(!check.IsLive(0x10, read));                 // unreadable
    CHECK(isLive(live));
    CHECK(vtableReads == 1);
}

static void Test_GroupCandidates() {
    using namespace Discrete::GroupScan;
    using Discrete::Memory::ValueDataType;
    NamePool names;
    CHECK(names.Intern("Game") == names.Intern(std::string("Game")));
    CHECK(names.Intern("Game") != names.Intern("game"));
    CHECK(names.Size() == 2u);
    // A 32-bit game has no room for names in every hit.
    static_assert(std::is_trivially_copyable_v<GroupScanHit>);

    Discrete::OwnMemory::Vector<GroupScanHit> hits;
    const auto add = [&](std::uintptr_t instance, std::int64_t offset, int slot) {
        GroupScanHit h;
        h.instance    = instance;
        h.addr        = instance + static_cast<std::uintptr_t>(offset);
        h.fieldOffset = offset;
        h.asmName     = names.Intern("Assembly-CSharp");
        h.ns          = names.Intern("Game");
        h.className   = names.Intern("Bag");
        h.field       = names.Intern("[" + std::to_string(offset) + "]");
        h.fieldType   = names.Intern("System.Int32");
        h.fieldKind   = names.Intern("array-element");
        h.slotIdx     = slot;
        hits.push_back(h);
    };
    constexpr std::uintptr_t kBag = 0x10000, kTwice = 0x20000, kHalf = 0x30000, kOneField = 0x40000;
    constexpr std::size_t kLeafCap = 4;               // of one slot in one object
    for (int i = 9; i >= 0; --i) add(kTwice, 0x20 + 4 * i, 0);
    // The first value fills an array; the second is there once.
    for (int i = 0; i < 100; ++i) add(kBag, 0x100 + 4 * i, 0);
    add(kHalf, 0x20, 0);
    add(kOneField, 0x20, 0);
    add(kBag, 0x18, 1);
    add(kOneField, 0x20, 1);
    // The same value in both slots: the fields the first slot brought in cost nothing.
    for (int i = 9; i >= 0; --i) add(kTwice, 0x20 + 4 * i, 1);

    std::size_t cut = 0;
    const auto cands = BuildGroupCandidates(hits, 2, 100, kLeafCap, &cut);
    CHECK(cut == 2u);
    CHECK(cands.size() == 2u);
    if (cands.size() == 2u) {
        const Candidate& bag = cands[0];
        CHECK(bag.instAddr == kBag && bag.asmName == "Assembly-CSharp" && bag.ns == "Game" && bag.className == "Bag");
        CHECK(bag.leaves.size() == 5u && bag.slotLeaves[0].size() == 4u);
        CHECK(bag.slotLeaves[1].size() == 1u);
        const Leaf& rare = bag.leaves.back();
        CHECK(rare.fieldOffset == 0x18 && rare.field == "[24]" && rare.fieldType == "System.Int32");
        CHECK(cands[1].instAddr == kTwice && cands[1].leaves.size() == 2u * kLeafCap);
        CHECK(cands[1].slotLeaves[0].size() == 4u && cands[1].slotLeaves[1].size() == 8u);
    }
    const auto capped = BuildGroupCandidates(hits, 2, 1, kLeafCap);
    CHECK(capped.size() == 1u && capped.front().instAddr == kBag);

    // The cap is each slot's own: a second slot takes nothing from the first.
    const auto all = BuildGroupCandidates(hits, 2, 100, 100, &cut);
    CHECK(cut == 0u && all.size() == 2u && all.front().slotLeaves[0].size() == 100u);

    // The last field before a page that cannot be read.
    const LoneReadablePage mem;
    CHECK(mem.page != nullptr);
    if (mem.page == nullptr) return;
    const std::int32_t seven = 7;
    std::memcpy(mem.page + mem.kPage - sizeof(seven), &seven, sizeof(seven));
    Leaf last;
    last.addr  = reinterpret_cast<std::uintptr_t>(mem.page) + mem.kPage - sizeof(seven);
    last.width = ValueDataType::Int32;
    std::uint8_t value[8];
    std::memset(value, 0xFF, sizeof(value));
    CHECK(ReadLeafValue(last, value));
    const std::uint8_t expected[8] = {7};
    CHECK(std::memcmp(value, expected, sizeof(value)) == 0);
    last.width = ValueDataType::Int64;
    CHECK(!ReadLeafValue(last, value));
}

// A range refine keeps a field by its value, whatever the width of the field.
static void Test_RefineRange() {
    using Discrete::Memory::ValueDataType;
    using nlohmann::json;
    auto inRange = [](ValueDataType dt, auto value, const char* lo, const char* hi) {
        std::uint8_t cur[8] = {}, prev[8] = {}, a[8] = {}, b[8] = {};
        std::memcpy(cur, &value, sizeof(value));
        return Discrete::RefineRange::Fit(json::parse(lo), json::parse(hi), dt, a, b) &&
               Discrete::ValueRefine::CompareCandidateForRefine(dt, "range", cur, prev, a, b, 0.0001);
    };
    const auto i16 = [&](std::int16_t v, const char* lo, const char* hi) { return inRange(ValueDataType::Int16, v, lo, hi); };
    const auto u8  = [&](std::uint8_t v, const char* lo, const char* hi) { return inRange(ValueDataType::UInt8, v, lo, hi); };
    const auto i64 = [&](std::int64_t v, const char* lo, const char* hi) { return inRange(ValueDataType::Int64, v, lo, hi); };
    const auto u64 = [&](std::uint64_t v, const char* lo, const char* hi) { return inRange(ValueDataType::UInt64, v, lo, hi); };
    const auto f32 = [&](float v, const char* lo, const char* hi) { return inRange(ValueDataType::Float, v, lo, hi); };

    // A bound the type cannot hold is no bound for it.
    CHECK(i16(150, "0", "50000") && i16(32767, "0", "50000") && !i16(-1, "0", "50000"));
    CHECK(i16(-32768, "-50000", "0") && !i16(1, "-50000", "0"));
    CHECK(u8(0, "-10", "200") && u8(200, "-10", "200") && !u8(201, "-10", "200"));
    CHECK(inRange(ValueDataType::UInt16, std::uint16_t{5}, "-10", "200"));
    CHECK(inRange(ValueDataType::UInt32, std::uint32_t{5}, "-10", "\"200\""));
    CHECK(inRange(ValueDataType::Int8, std::int8_t{-5}, "-1e30", "1e30"));
    CHECK(inRange(ValueDataType::Int32, std::int32_t{7}, "0", "18446744073709551615"));
    // Fractions round inwards.
    CHECK(i16(100, "99.5", "100.5") && !i16(99, "99.5", "100.5") && !i16(101, "99.5", "100.5"));
    CHECK(i16(-100, "-100.5", "-99.5") && !i16(-101, "-100.5", "-99.5") && !i16(-99, "-100.5", "-99.5"));
    CHECK(u8(0, "-0.5", "0.5") && !u8(1, "-0.5", "0.5"));
    CHECK(i16(100, "\"99.5\"", "\"100.5\""));
    // 64-bit bounds stay exact.
    CHECK(i64(638000000000000001LL, "638000000000000001", "638000000000000001"));
    CHECK(!i64(638000000000000000LL, "638000000000000001", "18446744073709551615"));
    CHECK(i64(INT64_MAX, "0", "18446744073709551615") && i64(INT64_MIN, "-1e19", "0"));
    CHECK(u64(UINT64_MAX, "18446744073709551615", "1e20") && !u64(UINT64_MAX - 1, "18446744073709551615", "1e20"));
    CHECK(u64(0, "-9223372036854775808", "0"));
    // Floats keep their rounding, and reach their own limits.
    CHECK(f32(0.1f, "0.1", "0.1") && f32(0.7f, "0.7", "1e39") && f32(-1.0f, "-1e39", "0"));
    CHECK(inRange(ValueDataType::Double, 0.1, "0.1", "1e300") && !inRange(ValueDataType::Double, 0.1, "0.2", "1e300"));

    // No value of the type lies in it.
    std::uint8_t a[8], b[8];
    const auto fits = [&](ValueDataType dt, const char* lo, const char* hi) {
        return Discrete::RefineRange::Fit(json::parse(lo), json::parse(hi), dt, a, b);
    };
    CHECK(!fits(ValueDataType::Int16, "40000", "50000") && !fits(ValueDataType::Int16, "-50000", "-40000"));
    CHECK(!fits(ValueDataType::UInt64, "-10", "-1") && !fits(ValueDataType::Int64, "1e19", "1e20"));
    CHECK(!fits(ValueDataType::Int32, "99.2", "99.8") && !fits(ValueDataType::Int32, "10", "5"));
    CHECK(!fits(ValueDataType::Float, "1e39", "1e40") && !fits(ValueDataType::Float, "-1e40", "-1e39"));
    // Not numbers.
    CHECK(!fits(ValueDataType::Int32, "\"abc\"", "5") && !fits(ValueDataType::Int32, "0", "true"));
    CHECK(!fits(ValueDataType::Float, "null", "5"));
}

// Which widths a slot of a group First Scan reads, and between which values.
static void Test_GroupSlotProbes() {
    using DT = Discrete::Memory::ValueDataType;
    using Discrete::Memory::ValueScanType;
    using nlohmann::json;
    const std::vector<DT> all = {DT::Int8, DT::UInt8, DT::Int16, DT::UInt16, DT::Int32, DT::UInt32,
                                 DT::Int64, DT::UInt64, DT::Float, DT::Double};
    // A number that is a value of the width as it stands.
    const auto pack = [](const json& v, DT width, std::uint8_t (&bytes)[8]) {
        std::uint8_t same[8];
        return Discrete::RefineRange::Fit(v, v, width, bytes, same);
    };
    Discrete::OwnMemory::Vector<Discrete::Memory::ValueScanRequest> out;
    std::string why;
    const auto scan = [&](const char* slot, ValueScanType type, const std::vector<DT>& widths) {
        out.clear();
        const char* error = Discrete::GroupScan::SlotProbes(json::parse(slot), type, widths, pack, out);
        why = error != nullptr ? error : "";
        return error == nullptr;
    };
    // Whether the slot finds `value` in a field of this width.
    const auto finds = [&](DT width, auto value) {
        std::uint8_t cur[8] = {};
        std::memcpy(cur, &value, sizeof(value));
        for (const auto& req : out) {
            std::uint8_t prev[8] = {};
            DT leaf{};
            for (const char* name : {"System.SByte", "System.Byte", "System.Int16", "System.UInt16", "System.Int32",
                                     "System.Int64", "System.Single", "System.Double"}) {
                DT named{};
                if (Discrete::GroupScan::ScalarWidth(name, named) && named == width &&
                    Discrete::GroupScan::ProbeReadsScalar(req.dataType, cur, name, leaf) &&
                    Discrete::ValueRefine::CompareCandidateForRefine(
                        req.dataType, req.scanType == ValueScanType::Range ? "range" : "exact", cur, prev, req.lo, req.hi, req.tolerance))
                    return true;
            }
        }
        return false;
    };

    // A bound beyond a width leaves the width in the scan.
    CHECK(scan(R"({"value":-10,"valueTo":40000})", ValueScanType::Range, all));
    CHECK(finds(DT::Int16, std::int16_t{150}) && finds(DT::Int16, std::int16_t{-10}) && !finds(DT::Int16, std::int16_t{-11}));
    CHECK(finds(DT::UInt16, std::uint16_t{40000}) && !finds(DT::UInt16, std::uint16_t{40001}));
    CHECK(finds(DT::UInt8, std::uint8_t{255}) && finds(DT::Int8, std::int8_t{-10}) && !finds(DT::Int8, std::int8_t{-11}));
    CHECK(finds(DT::Int32, 40000) && !finds(DT::Int32, 40001) && finds(DT::Double, 0.5));
    // A fraction rounds inwards.
    CHECK(scan(R"({"value":0.5,"valueTo":3.7})", ValueScanType::Range, all));
    CHECK(finds(DT::Int32, 1) && finds(DT::Int32, 3) && !finds(DT::Int32, 0) && !finds(DT::Int32, 4));
    CHECK(finds(DT::Float, 0.5f) && !finds(DT::Float, 0.25f));
    // A width without a value in the range is not read.
    CHECK(scan(R"({"value":3.2,"valueTo":3.7})", ValueScanType::Range, all));
    CHECK(out.size() == 2u && out[0].dataType == DT::Float && out[1].dataType == DT::Double);
    CHECK(scan(R"({"value":300,"valueTo":70000})", ValueScanType::Range, all));
    CHECK(out.front().dataType == DT::Int16);
    // The signed and the unsigned width read the same addresses between equal bounds.
    CHECK(scan(R"({"value":1,"valueTo":100})", ValueScanType::Range, all) && out.size() == 6u);
    CHECK(!scan(R"({"value":5,"valueTo":3})", ValueScanType::Range, all));
    CHECK(why == "no numeric width has a value from slot 'value' to 'valueTo'");

    // An exact value is never moved.
    CHECK(scan(R"({"value":300})", ValueScanType::Exact, all));
    CHECK(!finds(DT::UInt8, std::uint8_t{255}) && finds(DT::Int16, std::int16_t{300}) && finds(DT::Float, 300.0f));
    CHECK(!scan(R"({"value":"abc"})", ValueScanType::Exact, all) && why == "slot 'value' fits no numeric width");

    // A width asked for by name holds both bounds or is an error.
    CHECK(scan(R"({"value":0,"valueTo":50,"tolerance":0.5})", ValueScanType::Range, {DT::Int16}));
    CHECK(out.size() == 1u && out[0].tolerance == 0.5 && out[0].skipDenormals);
    for (const char* slot : {R"({"value":0,"valueTo":50000})", R"({"value":0.5,"valueTo":3})", R"({"value":-50000,"valueTo":0})"}) {
        CHECK(!scan(slot, ValueScanType::Range, {DT::Int16}));
        CHECK(why == "slot 'value' fits no numeric width");
    }
    CHECK(scan(R"({"value":5,"valueTo":3})", ValueScanType::Range, {DT::Int16}));

    CHECK(!scan("{}", ValueScanType::Exact, all) && why == "slot missing 'value'");
    CHECK(!scan(R"({"value":1})", ValueScanType::Range, all) && why == "slot scanType=range requires 'valueTo'");
}

// The rows of a scan carry a float as a JSON number, which a NaN or an infinity is not.
static void Test_ScansKeepFiniteFloatsOnly() {
    using namespace Discrete::Memory;
    const auto check = [](auto one, ValueDataType dt) {
        using T = decltype(one);
        constexpr T kMax = (std::numeric_limits<T>::max)(), kInf = std::numeric_limits<T>::infinity();
        auto* page = static_cast<T*>(::VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
        CHECK(page != nullptr);
        if (page == nullptr) return;
        const T values[] = {kInf, -kInf, std::numeric_limits<T>::quiet_NaN(), one};
        std::memcpy(page, values, sizeof(values));
        for (const auto type : {ValueScanType::Exact, ValueScanType::Range}) {
            ValueScanRequest req{};
            req.dataType  = dt;
            req.scanType  = type;
            req.tolerance = std::numeric_limits<double>::infinity();
            req.limit     = std::size_t{1} << 26;
            const T lo = type == ValueScanType::Range ? -kMax : one;
            std::memcpy(req.lo, &lo, sizeof(T));
            std::memcpy(req.hi, &kMax, sizeof(T));
            std::set<std::ptrdiff_t> found;
            for (const auto& h : ScanForValue(req, nullptr)) {
                const auto* at = static_cast<const T*>(h.addr);
                if (at >= page && at < page + std::size(values)) found.insert(at - page);
            }
            CHECK(found == std::set<std::ptrdiff_t>{3});
        }
        ::VirtualFree(page, 0, MEM_RELEASE);

        for (const T cur : {values[0], values[1], values[2]}) {
            for (const T prev : {cur, one}) {
                for (const char* mode : {"exact", "range", "newValue", "changed", "unchanged", "increased", "decreased"}) {
                    std::uint8_t c[8] = {}, p[8] = {}, lo[8] = {}, hi[8] = {};
                    std::memcpy(c, &cur, sizeof(T));
                    std::memcpy(p, &prev, sizeof(T));
                    const T low = -kInf;
                    std::memcpy(lo, &low, sizeof(T));
                    std::memcpy(hi, &kInf, sizeof(T));
                    CHECK(!Discrete::ValueRefine::CompareCandidateForRefine(dt, mode, c, p, lo, hi,
                                                                            std::numeric_limits<double>::infinity()));
                }
            }
        }
    };
    check(1.0f, ValueDataType::Float);
    check(1.0, ValueDataType::Double);
}

static void Test_AddDistinct() {
    std::vector<std::string> names;
    for (const char* n : {"Assembly-CSharp", "", "UI", "Assembly-CSharp", "assembly-csharp", "UI"})
        Discrete::ExportHelpers::AddDistinct(names, n);
    CHECK((names == std::vector<std::string>{"Assembly-CSharp", "UI", "assembly-csharp"}));
}

static void Test_RefreshingNameMap() {
    using Map = Discrete::Shared::RefreshingNameMap<int>;
    Map::Map source{{"Assembly-CSharp", 1}, {"mscorlib", 2}};
    bool readable = true;
    int builds = 0;
    auto build = [&](Map::Map& out) {
        ++builds;
        if (!readable) return false;
        out = source;
        return true;
    };

    Map m(1000);
    CHECK(m.Find("Assembly-CSharp", 5000, build) == 1);   // the first lookup reads the source
    CHECK(builds == 1);
    CHECK(m.Find("mscorlib", 5001, build) == 2);          // a hit reads nothing
    CHECK(m.Find("Assembly-CSharp", 99999, build) == 1);  // however long after
    CHECK(builds == 1);

    // A name the source gained is found by the first miss an interval after the last read,
    // and a miss inside the interval reads nothing.
    source["Mod"] = 3;
    CHECK(m.Find("Mod", 5500, build) == 0);
    CHECK(builds == 1);
    CHECK(m.Find("Mod", 6000, build) == 3);
    CHECK(builds == 2);
    CHECK(m.Find("Absent", 6999, build) == 0);
    CHECK(builds == 2);
    CHECK(m.Find("Absent", 7000, build) == 0);
    CHECK(builds == 3);

    // A source that cannot be read keeps the map and still waits out the interval.
    readable = false;
    CHECK(m.Find("Absent", 8000, build) == 0);
    CHECK(builds == 4);
    CHECK(m.Find("Mod", 8001, build) == 3);
    CHECK(m.Find("Absent", 8500, build) == 0);
    CHECK(builds == 4);

    // Snapshot reads only when the last read is an interval old.
    readable = true;
    source["Late"] = 4;
    CHECK(m.Snapshot(8999, build).count("Late") == 0);
    CHECK(builds == 4);
    CHECK(m.Snapshot(9000, build).count("Late") == 1);
    CHECK(builds == 5);

    // A clock that went backwards reads again rather than waiting.
    CHECK(m.Find("Absent", 100, build) == 0);
    CHECK(builds == 6);

    // Clear forgets the map; the next lookup reads, inside the interval or not.
    m.Clear();
    CHECK(m.Find("mscorlib", 101, build) == 2);
    CHECK(builds == 7);

    // A first read that fails leaves nothing, and the next one waits out the interval.
    Map cold(1000);
    readable = false;
    CHECK(cold.Find("mscorlib", 0, build) == 0);
    CHECK(cold.Find("mscorlib", 999, build) == 0);
    CHECK(builds == 8);
    readable = true;
    CHECK(cold.Find("mscorlib", 1000, build) == 2);
    CHECK(builds == 9);
}

// The resolver against the Mono runtimes games ship, which tools/verify/mono_runtime_samples.py
// unpacks under out/ (where there is no private repository there are none, and nothing is checked).
// Each is mapped without running it, so only its export table takes part. The sample.json beside it
// says which DLL it is and whether it has the v2 gchandle pair.
static void Test_MonoRuntimeSamplesBind() {
    using Discrete::Shared::MonoGcHandleApi;
    using Discrete::Shared::PickMonoGcHandleApi;
    const std::wstring root = std::wstring(L"" DISCRETE_REPO_ROOT) + L"/out/mono-runtime-samples";
    WIN32_FIND_DATAW fd{};
    HANDLE find = ::FindFirstFileW((root + L"/*").c_str(), &fd);
    if (find == INVALID_HANDLE_VALUE) {
        std::printf("  Mono runtime samples: none unpacked, skipped\n");
        return;
    }
    int bound = 0, otherArch = 0;
    do {
        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0 || fd.cFileName[0] == L'.') continue;
        const std::wstring dir = root + L"/" + fd.cFileName + L"/";
        std::ifstream in(dir + L"sample.json");
        const nlohmann::json sample = nlohmann::json::parse(in, nullptr, false);
        CHECK(sample.is_object());
        if (!sample.is_object()) continue;
        const std::string name = sample.value("dll", std::string{});
        const bool hasV2 = sample.value("gchandle_v2", false);
        const std::wstring dllName(name.begin(), name.end());
        const std::wstring dll = dir + dllName;
        HMODULE mod = ::LoadLibraryExW(dll.c_str(), nullptr, DONT_RESOLVE_DLL_REFERENCES);
        if (mod == nullptr) {
            if (::GetLastError() == ERROR_BAD_EXE_FORMAT) { ++otherArch; continue; }
            CHECK(mod != nullptr);
            continue;
        }
        const Discrete::Mono::Resolver r = Discrete::Mono::ResolveNow();
        CHECK(r.resolved);
        CHECK(r.moduleName == dllName);
        CHECK((r.gchandle_new_v2 != nullptr) == hasV2);
        CHECK((r.gchandle_free_v2 != nullptr) == hasV2);
        CHECK(PickMonoGcHandleApi(r.gchandle_new_v2 != nullptr, r.gchandle_free_v2 != nullptr,
                                  r.gchandle_new != nullptr, r.gchandle_free != nullptr)
              == (hasV2 ? MonoGcHandleApi::V2 : MonoGcHandleApi::Legacy));
        ::FreeLibrary(mod);
        ++bound;
    } while (::FindNextFileW(find, &fd));
    ::FindClose(find);
    std::printf("  Mono runtime samples: %d bound, %d of the other architecture\n", bound, otherArch);
}

int main(int argc, char** argv) {
    if (argc == 3 && std::strcmp(argv[1], "il2cpp-runtime") == 0) return RunIl2CppRuntimeChildMode(argv[2]);
    if (argc == 2) return RunPipeServerChildMode(argv[1]);

    Test_CH1_NormalizeFieldOffset();
    Test_FieldShape();
    Test_CH2_PlanArraySlots();
    Test_Il2CppObjectHeaderRule();
    Test_HeapSections();
    Test_MonoObjectHeaderRule();
    Test_GroupProbeRule();
    Test_ScanRejectAndDenormals();
    Test_ScanGoesOnPastALostPage();
    Test_ValueScanDoesNotFindItsOwnHits();
    Test_CH3_Il2CppFieldDefaultDecoder();
    Test_RpcNumericOperands();
    Test_AH2_ScannerExceptionSafety();
    Test_BH1_MonoVtableAlignment();
    Test_AH1_PinnedModuleSurvivesFreeLibrary();
    Test_BH2_AddressBoundsAndDynamicKlass();
    Test_AM1_PerClientScanCancelAndAtomicState();
    Test_AM2_PipeLineBufferPreservesPipelinedBytes();
    Test_AM11_StringScanAvx2TailAlignment();
    Test_CM3_ClampMainThreadTimeoutMs();
    Test_BM10_AL15_CM1_IndexedPoolThreadCapAndCancel();
    Test_AM7_AM8_AL16_TeardownAndMainThreadDispatcher();
    Test_AM3_AM4_PipeSecurityAndInitOwnership();
    Test_AM6_AL14_SehFilterGuardPageAndWindowStraddle();
    Test_BM4_BM5_StaticFieldStorageAndUtf8Names();
    Test_BM1_BM2_BM3_MethodInvokeValidationAndGcRoots();
    Test_BM6_BM7_BM11_RuntimeHealthSafePeScanAndVtableValidation();
    Test_BM8_BM9_BL7_FieldXrefMemberRefPdataAndStructOffset();
    Test_CM6_CM8_SearchSymbolsTruncAndStrictJsonNumerics();
    Test_CM4_CM5_SnapshotArrayLayoutAndStreamingSafety();
    Test_DM6_MethodTokenPointerIndex();
    Test_CL4_CL5_CL7_ValidationAndBuildId();
    Test_CL6_SessionOwnershipAndSharedClasses();
    Test_BL1_BL5_RetryThrottleAndPageFallback();
    Test_BL10_BL11_MethodSignatureAndScanRange();
    Test_AL11_LoggerAtomicAppendAndConcurrentRename();
    Test_DR1_AobAddressOperands();
    Test_DR5_MetadataLoadGate();
    Test_ProxyHostFilter();
    Test_MonoRuntimeSamplesBind();
    Test_InstanceClassCheck();
    Test_RefreshingNameMap();
    Test_ReuseCache();
    Test_AddDistinct();
    Test_RefineRange();
    Test_GroupSlotProbes();
    Test_ScansKeepFiniteFloatsOnly();
    Test_ReadRangeByPage();
    Test_ClassTreeList();
    Test_LateImages();
    Test_StringIdentity();
    Test_CallReturnValue();
    Test_StringSlots();
    Test_MonoInstanceCheck();
    Test_GroupCandidates();
    RunForegroundHookTests();
    RunIl2CppRuntimeSampleTests(g_checks, g_failures);
    RunPipeServerTests();
    RunMonoCompileTests(g_checks, g_failures);
    RunRuntimeCoreTests(g_checks, g_failures);

    const char* arch = (sizeof(void*) == 4) ? "x86" : "x64";
    if (g_failures == 0) {
        std::printf("discrete_dll_test (%s): %d checks passed, 0 failed\n", arch, g_checks.load());
        return 0;
    }
    std::fprintf(stderr, "discrete_dll_test (%s): %d/%d checks FAILED\n", arch, g_failures.load(), g_checks.load());
    return 1;
}
