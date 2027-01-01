// IL2CPPFieldXref.h — findFieldReferences backend (IL2CPP).
//
// Static fields: resolves the field's static-storage address via
// `il2cpp_class_get_static_data(klass) + field.offset`, then scans the
// executable sections of `GameAssembly.dll` via two paths:
//   - direct RIP-relative loads (`mov reg, [rip+disp32]`, `lea reg, [rip+disp32]`)
//     and stores (`mov [rip+disp32], reg` / `0x89`) targeting that address;
//   - indirect class-pointer chains (`slot -> klass -> static_fields -> +offset`),
//     where the slot holds the class pointer or still its metadata-usage token.
// Each hit is attributed to its enclosing method via `.pdata` function-start
// lookup (x64) + binary search against a sorted method-pointer index.
//
// Instance fields use a separate scanner — FindInstanceFieldReferences —
// which decodes the DECLARING CLASS's own methods looking for
// `[gpReg + fieldOffset]` accesses (base != rip/rsp/rbp). These are emitted
// with confidence="heuristic" because the displacement alone (no taint of
// `this`) can collide with unrelated objects touched in the same method.
//
// Confidence: static path = "exact" (RIP-relative) or "chain-exact" (the slot
// identifies the class, the chain the field); instance path =
// "heuristic" (displacement match within declaring-class scope, no taint).
#pragma once

#include "IL2CPPTypes.h"

#include <cstdint>
#include <string>
#include <vector>

namespace Discrete::IL2CPP {

enum class FieldRefKind : int {
    Any   = 0,   // read or write
    Read  = 1,   // mov reg, [rip+disp32] / lea reg, [rip+disp32]
    Write = 2,   // mov [rip+disp32], reg (0x89) / chain & instance write ops
};

struct FieldRefMatch {
    std::string   ns;
    std::string   className;
    std::string   methodName;
    std::uint32_t methodToken = 0;
    std::uint32_t methodFlags = 0;
    bool          isStatic    = false;
    bool          isMethodStatic = false;
    void*         methodAddress = nullptr;  // AOT entry of enclosing method
    void*         hitAddress    = nullptr;  // exact IP of the matching insn
    std::string   refKind;      // "read" | "write"
    std::string   confidence;   // "exact" | "chain-exact" | "heuristic"
};

struct FindFieldRefsResult {
    bool          ok = false;
    bool          cancelled = false;
    std::string   error;
    void*         staticAddress = nullptr;  // null for an instance field or a class without storage yet
    std::vector<FieldRefMatch> matches;
    std::size_t   scannedMethods = 0;
    bool          truncated = false;

    // User-facing: what a result without rows does and does not cover. Empty when
    // there is nothing to add.
    std::string   note;
};

// Resolves `(image, ns, className, fieldName)`, walks the .text section of
// GameAssembly.dll for RIP-relative references to the field's static
// storage, and attributes each hit to the enclosing method via the
// method-pointer index built from the image that declares the class.
//
// Returns ok=false + an `error` message when:
//   - field not found / not static (FindInstanceFieldReferences takes those)
//   - GameAssembly.dll not loaded
//   - il2cpp_class_get_static_data unbound
//   - nothing found because the scan could not run yet, or the class is an open
//     generic (StaticXrefEmptyResult.h)
FindFieldRefsResult FindStaticFieldReferences(const Il2CppImage* image,
                                              const std::string& ns,
                                              const std::string& className,
                                              const std::string& fieldName,
                                              FieldRefKind       kindFilter,
                                              std::size_t        limit);

// Instance path — scans the declaring class's own AOT methods for
// `[gpReg + fieldOffset]` accesses (base != rip/rsp/rbp, no index), emitting
// each as a confidence="heuristic" match classified read/write by the memory
// operand's action. Recall gaps: external-class access and cross-method
// inlining are missed; an rbp-spilled `this` is still matched by displacement. Returns ok=false + `error` when the field
// isn't found, is static (route to FindStaticFieldReferences), or the runtime
// isn't resolved.
FindFieldRefsResult FindInstanceFieldReferences(const Il2CppImage* image,
                                                const std::string& ns,
                                                const std::string& className,
                                                const std::string& fieldName,
                                                FieldRefKind       kindFilter,
                                                std::size_t        limit);

}  // namespace Discrete::IL2CPP
