// SehFilter.h — Win32 SEH exception filters for the SEH leaf shims.
//
// Two filters, because the two kinds of leaf can fault in different ways:
//
//   * MemoryAccessExceptionFilter — leaves that do one raw memory access. It
//     handles memory faults and nothing else. A C++ exception (std::bad_alloc)
//     must not be mistaken for an unreadable page: that would truncate a scan
//     without a trace.
//   * RuntimeCallExceptionFilter — leaves that call into the Mono / IL2CPP
//     runtime or the game's own code. Those can also raise CPU traps (IL2CPP
//     emits no divide checks, so a managed division by zero is a hardware trap),
//     run a garbage pointer as code, or throw a C++ exception (IL2CPP's
//     Il2CppExceptionWrapper). The shim is noexcept and nothing above it handles
//     SEH, so whatever the filter lets through ends the game.
//
// Neither handles STATUS_STACK_OVERFLOW (the guard page would have to be reset
// before the thread can continue) nor breakpoints and single steps (they belong
// to a debugger).
//
// The OS clears PAGE_GUARD before it raises STATUS_GUARD_PAGE_VIOLATION. Both
// filters put it back on the faulting page: it may be another thread's stack
// guard, and a thread without one cannot grow its stack.
#pragma once

#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

namespace Discrete::Seh {

// The code MSVC raises a C++ exception with.
inline constexpr unsigned long kCppExceptionCode = 0xE06D7363ul;

inline int MemoryAccessExceptionFilter(unsigned long code,
                                       const EXCEPTION_POINTERS* ep) noexcept {
    if (code == EXCEPTION_ACCESS_VIOLATION || code == EXCEPTION_IN_PAGE_ERROR) {
        return EXCEPTION_EXECUTE_HANDLER;
    }
    if (code == STATUS_GUARD_PAGE_VIOLATION) {
        if (ep != nullptr && ep->ExceptionRecord != nullptr &&
            ep->ExceptionRecord->NumberParameters >= 2) {
            void* faultAddr = reinterpret_cast<void*>(
                ep->ExceptionRecord->ExceptionInformation[1]);
            MEMORY_BASIC_INFORMATION mbi{};
            if (::VirtualQuery(faultAddr, &mbi, sizeof(mbi)) != 0 &&
                mbi.State == MEM_COMMIT &&
                (mbi.Protect & PAGE_GUARD) == 0) {
                DWORD oldProt = 0;
                // Passing `faultAddr` with size 1 makes VirtualProtect act on
                // ONLY the single page containing `faultAddr`.
                ::VirtualProtect(faultAddr, 1, mbi.Protect | PAGE_GUARD, &oldProt);
            }
        }
        return EXCEPTION_EXECUTE_HANDLER;
    }
    return EXCEPTION_CONTINUE_SEARCH;
}

inline int RuntimeCallExceptionFilter(unsigned long code,
                                      const EXCEPTION_POINTERS* ep) noexcept {
    switch (code) {
        case EXCEPTION_INT_DIVIDE_BY_ZERO:
        case EXCEPTION_INT_OVERFLOW:
        case EXCEPTION_ILLEGAL_INSTRUCTION:
        case EXCEPTION_PRIV_INSTRUCTION:
        case EXCEPTION_DATATYPE_MISALIGNMENT:
        case EXCEPTION_ARRAY_BOUNDS_EXCEEDED:
        case EXCEPTION_FLT_DENORMAL_OPERAND:
        case EXCEPTION_FLT_DIVIDE_BY_ZERO:
        case EXCEPTION_FLT_INEXACT_RESULT:
        case EXCEPTION_FLT_INVALID_OPERATION:
        case EXCEPTION_FLT_OVERFLOW:
        case EXCEPTION_FLT_STACK_CHECK:
        case EXCEPTION_FLT_UNDERFLOW:
        case kCppExceptionCode:
            return EXCEPTION_EXECUTE_HANDLER;
        default:
            return MemoryAccessExceptionFilter(code, ep);
    }
}

}  // namespace Discrete::Seh
