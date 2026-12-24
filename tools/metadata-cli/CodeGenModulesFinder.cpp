// CodeGenModulesFinder.cpp — see header for design rationale.
//
// Scan strategy: walk init-data sections, look for runs of 8-byte
// aligned pointer-shaped values where every entry dereferences to a
// struct whose first field is a pointer to a module name. A name that
// ends in ".dll" starts a run; the toolchain also emits modules that
// are no assembly file (`__Generated`), so the others need only be text.
// Code registration stores the entry count in front of its pointer to
// the array, and where that pointer is found it decides the length.
//
// Once the array is located, we read each module's first three
// fields (moduleName, methodPointerCount, methodPointers) — those
// have been stable across every version from v24.2 onwards. The
// tail (adjustorThunks / invokerIndices / rgctx / debuggerMetadata /
// moduleInitializer …) varies per version but we don't need those
// for D-4's purpose (method-pointer resolution).

#include "CodeGenModulesFinder.h"

#include <algorithm>
#include <cstring>

namespace Discrete::Phase_D::CodeGenModules {

namespace {

constexpr std::uint32_t kScn_Read     = 0x40000000u;
constexpr std::uint32_t kScn_Exec     = 0x20000000u;
constexpr std::uint32_t kScn_CntInit  = 0x00000040u;
constexpr std::uint32_t kScn_CntBss   = 0x00000080u;

constexpr std::uint64_t kMaxMethodCount = 1ull << 24;   // 16M methods is generous

bool ReadAt(const std::uint8_t* bytes, std::size_t size,
            std::uint64_t offset, void* dst, std::size_t n) noexcept {
    if (offset > size || offset + n > size) return false;
    std::memcpy(dst, bytes + offset, n);
    return true;
}

std::optional<std::uint64_t> VaToFileOffset(const PE::Image& img, std::uint64_t va) noexcept {
    if (va < img.imageBase) return std::nullopt;
    return img.RvaToFileOffset(va - img.imageBase);
}

// Read an ASCIIZ string at `fileOffset`. Returns empty on failure or
// if the string exceeds `maxLen` (defends against runaway reads into
// uninitialised .bss tail).
std::string ReadCString(const std::uint8_t* bytes, std::size_t size,
                         std::uint64_t fileOffset, std::size_t maxLen = 256) noexcept {
    std::string out;
    out.reserve(32);
    for (std::size_t i = 0; i < maxLen; ++i) {
        if (fileOffset + i >= size) return {};
        char c = static_cast<char>(bytes[fileOffset + i]);
        if (c == '\0') return out;
        // An assembly name may hold spaces and any UTF-8 text, never a control character.
        if (static_cast<unsigned char>(c) < 0x20 || c == 0x7F) return {};
        out.push_back(c);
    }
    // Hit maxLen without seeing NUL → reject.
    return {};
}

// Validate that `ptr` (a candidate Il2CppCodeGenModule* VA) points to
// a struct shaped like {ptr moduleName, i64 methodCount, ptr methodPtrs}
// where moduleName resolves to text, with `requireDll` to text ending in
// ".dll". Returns the parsed Module on success, std::nullopt on any
// structural rejection.
std::optional<Module> ProbeCodeGenModule(
    const std::uint8_t* bytes, std::size_t size,
    const PE::Image& img,
    std::uint64_t modulePtrVa,
    bool requireDll) noexcept {

    if (modulePtrVa == 0 || (modulePtrVa & 7ull) != 0) return std::nullopt;
    auto modFileOff = VaToFileOffset(img, modulePtrVa);
    if (!modFileOff) return std::nullopt;

    // First three fields: moduleName (ptr) / methodPointerCount (u32 + 4B pad) / methodPointers (ptr).
    // Read only the 4-byte uint32_t count so non-zero padding bytes never corrupt it.
    std::uint64_t moduleNameVa  = 0;
    std::uint32_t methodCount32 = 0;
    std::uint64_t methodPtrsVa  = 0;
    if (!ReadAt(bytes, size, *modFileOff + 0x00, &moduleNameVa,  8)) return std::nullopt;
    if (!ReadAt(bytes, size, *modFileOff + 0x08, &methodCount32, 4)) return std::nullopt;
    if (!ReadAt(bytes, size, *modFileOff + 0x10, &methodPtrsVa,  8)) return std::nullopt;
    const std::uint64_t methodCount = methodCount32;

    auto nameFileOff = VaToFileOffset(img, moduleNameVa);
    if (!nameFileOff) return std::nullopt;
    std::string name = ReadCString(bytes, size, *nameFileOff);
    if (name.empty()) return std::nullopt;
    if (requireDll && (name.size() < 5 || !name.ends_with(".dll"))) return std::nullopt;

    // methodCount sanity. v0.2: allow methodCount == 0 — real assemblies
    // (e.g. interface-only DLLs, attribute-only DLLs, some Unity bridge
    // assemblies) legitimately have zero AOT methods, and rejecting
    // those was terminating the codeGenModules run early.
    if (methodCount >= kMaxMethodCount) return std::nullopt;

    // methodPointers must lie in the image. A module whose methods all lack a
    // body has its table in the zero-filled end of .data, which the file does not
    // hold. With methodCount 0 it may be null (no array to point at).
    if (methodCount > 0) {
        if (methodPtrsVa == 0 || (methodPtrsVa & 7ull) != 0) return std::nullopt;
        if (methodPtrsVa < img.imageBase ||
            img.FindSectionByRva(methodPtrsVa - img.imageBase) == nullptr) return std::nullopt;
    } else if (methodPtrsVa != 0 && (methodPtrsVa & 7ull) != 0) {
        // methodCount==0 but a non-null mis-aligned ptr ⇒ not a real module.
        return std::nullopt;
    }

    Module m;
    m.name              = std::move(name);
    m.modulePtrVa       = modulePtrVa;
    if (auto rva = img.FileOffsetToRva(*modFileOff); rva) m.modulePtrRva = *rva;
    m.methodPointersVa  = methodPtrsVa;
    m.methodPointersRva = (methodPtrsVa >= img.imageBase) ? (methodPtrsVa - img.imageBase) : 0;
    m.methodCount       = methodCount;
    return m;
}

// The entry count code registration stores 8 bytes in front of its pointer to the
// array, when every slot it covers is null or a module. Replaces the modules and
// slots of `found`, whose own end is only where the slots stopped looking right.
void ApplyRegisteredCount(const std::uint8_t* bytes, std::size_t size, const PE::Image& img,
                          const std::vector<const PE::Section*>& sections,
                          std::size_t minModules, std::size_t maxModules, Found& found) {
    const auto arrayOff = img.RvaToFileOffset(found.arrayRva);
    if (!arrayOff) return;
    std::size_t best = 0;
    for (const PE::Section* sec : sections) {
        const std::uint64_t end = std::min<std::uint64_t>(sec->fileOffset + sec->rawSize, size);
        for (std::uint64_t off = sec->fileOffset + 8; off + 8 <= end; off += 8) {
            std::uint64_t ptr = 0;
            std::uint32_t count = 0;
            if (!ReadAt(bytes, size, off, &ptr, 8) || ptr != found.arrayVa) continue;
            if (!ReadAt(bytes, size, off - 8, &count, 4)) continue;
            if (count < minModules || count > maxModules || count <= best) continue;

            std::vector<Module> modules;
            bool plausible = true;
            for (std::size_t i = 0; i < count && plausible; ++i) {
                std::uint64_t slot = 0;
                plausible = ReadAt(bytes, size, *arrayOff + i * 8, &slot, 8);
                if (!plausible || slot == 0) continue;
                auto m = ProbeCodeGenModule(bytes, size, img, slot, /*requireDll=*/false);
                plausible = m.has_value();
                if (m) modules.push_back(std::move(*m));
            }
            if (!plausible || modules.size() < minModules) continue;
            best = count;
            found.modules     = std::move(modules);
            found.moduleCount = found.modules.size();
            found.arraySlots  = count;
        }
    }
}

}  // namespace

std::optional<Found> FindOffline(const std::uint8_t* bytes,
                                  std::size_t          size,
                                  const PE::Image&     img,
                                  std::size_t          minModules,
                                  std::size_t          maxModules,
                                  std::string*         errOut) {
    if (bytes == nullptr || size == 0) {
        if (errOut) *errOut = "empty file";
        return std::nullopt;
    }
    if (img.machine != PE::Machine::Amd64) {
        if (errOut) *errOut = "only x64 IL2CPP supported (x86 layout TBD)";
        return std::nullopt;
    }

    // Collect init-data sections — same set RegistrationFinder uses.
    std::vector<const PE::Section*> dataSections;
    for (const auto& s : img.sections) {
        std::uint32_t ch = s.characteristics;
        if (!(ch & kScn_Read))                     continue;
        if (ch & kScn_Exec)                        continue;
        if (!(ch & (kScn_CntInit | kScn_CntBss)))  continue;
        dataSections.push_back(&s);
    }
    if (dataSections.empty()) {
        if (errOut) *errOut = "no init-data sections to scan";
        return std::nullopt;
    }

    // Scan each data section for runs of valid codeGenModule pointers.
    // At each 8-byte aligned offset:
    //   1. Read a u64 there. If 0 or unaligned, skip.
    //   2. Probe — does it look like a valid Il2CppCodeGenModule*?
    //   3. If yes, keep extending the run by reading the next u64s and
    //      probing each. Stop when ProbeCodeGenModule fails.
    //   4. If the run reached >= minModules and <= maxModules, accept.

    Found best;

    for (const PE::Section* sec : dataSections) {
        if (sec->rawSize < 16) continue;
        std::uint64_t startFileOff = sec->fileOffset;
        std::uint64_t endFileOff   = std::min<std::uint64_t>(
            startFileOff + sec->rawSize, size);

        std::uint64_t off = startFileOff;
        while (off + 8 <= endFileOff) {
            std::uint64_t firstPtr = 0;
            if (!ReadAt(bytes, size, off, &firstPtr, 8) || firstPtr == 0 || (firstPtr & 7ull) != 0) {
                off += 8;
                continue;
            }

            auto firstModule = ProbeCodeGenModule(bytes, size, img, firstPtr, /*requireDll=*/true);
            if (!firstModule) {
                off += 8;
                continue;
            }

            // Extend the run. v0.2 fix: allow nulls within the run.
            // Real codeGenModules arrays carry null entries for assemblies
            // with no AOT methods (mscorlib / UnityEngine.* / similar). The
            // v0.1 scanner stopped at the first null and missed 10-65% of
            // entries per game (87/253 on Songs of Silence). Keep extending
            // through any number of nulls; stop only when we hit a non-null
            // pointer that does NOT probe as a codeGenModule (= we've fallen
            // off the array end into something else in .data). Cap of 512
            // consecutive nulls as a safety net against runs that disappear
            // into a BSS region.
            std::vector<Module> run;
            std::vector<std::size_t> nullIndices;  // run-positions where we inserted a sentinel
            // Modules without the suffix may also sort in front of the first with it.
            std::uint64_t runStart = off;
            while (runStart >= startFileOff + 8 && run.size() + 1 < maxModules) {
                std::uint64_t prevPtr = 0;
                if (!ReadAt(bytes, size, runStart - 8, &prevPtr, 8)) break;
                auto m = ProbeCodeGenModule(bytes, size, img, prevPtr, /*requireDll=*/false);
                if (!m) break;
                run.insert(run.begin(), std::move(*m));
                runStart -= 8;
            }
            run.push_back(*firstModule);
            std::uint64_t cursor = off + 8;
            std::size_t   consecutiveNulls = 0;
            constexpr std::size_t kMaxConsecutiveNulls = 512;
            while (run.size() + nullIndices.size() < maxModules && cursor + 8 <= endFileOff) {
                std::uint64_t nextPtr = 0;
                if (!ReadAt(bytes, size, cursor, &nextPtr, 8)) break;
                if (nextPtr == 0) {
                    if (++consecutiveNulls > kMaxConsecutiveNulls) break;
                    // Record a sentinel entry so module-index → moduleName
                    // mapping stays aligned with the on-disk array slot.
                    nullIndices.push_back(run.size() + nullIndices.size());
                    cursor += 8;
                    continue;
                }
                if ((nextPtr & 7ull) != 0) break;  // mis-aligned ⇒ end of array
                auto m = ProbeCodeGenModule(bytes, size, img, nextPtr, /*requireDll=*/false);
                if (!m) break;
                run.push_back(*m);
                consecutiveNulls = 0;
                cursor += 8;
            }
            // Trailing nulls after the last real module are not part of the
            // array; intermediate nulls between real modules ARE counted in
            // arraySlots.
            const std::size_t trailingNulls = std::min(consecutiveNulls, nullIndices.size());
            const std::size_t intermediateNulls = nullIndices.size() - trailingNulls;
            const std::size_t totalSlots = run.size() + intermediateNulls;

            if (run.size() < minModules) {
                // While-loop advance to `cursor` does not skip the slot
                // at `cursor` (guaranteed >= off + 8 so forward progress holds).
                off = cursor;
                continue;
            }

            // Found it. Keep the longest run we've seen so far — defends
            // against a small false-positive cluster appearing earlier in
            // a section than the real codeGenModules array.
            if (run.size() > best.modules.size()) {
                best.arrayRva = 0;
                if (auto rva = img.FileOffsetToRva(runStart); rva) best.arrayRva = *rva;
                best.arrayVa     = img.imageBase + best.arrayRva;
                best.moduleCount = run.size();
                best.arraySlots  = totalSlots;
                best.modules     = std::move(run);
                best.sectionName = sec->name;
            }
            // Advance directly to cursor (guaranteed >= off + 8).
            off = cursor;
        }
    }

    if (best.modules.empty()) {
        if (errOut) {
            *errOut = "no codeGenModules array matched (pre-v24.2 IL2CPP uses the "
                      "flat methodPointers path — not yet supported offline)";
        }
        return std::nullopt;
    }
    ApplyRegisteredCount(bytes, size, img, dataSections, minModules, maxModules, best);
    return best;
}

}  // namespace Discrete::Phase_D::CodeGenModules
