// MonoMethodCompiler.h — JIT-compiles one method and gives back its native entry.
//
// mono_compile_method on an old mono.dll raises a managed exception (a method
// without a body, a static constructor that fails) and there is no managed caller to
// catch it, so the runtime ends the process. SEH does not see it. Call
// CompileMethod_Attached, never the export: it runs the compile inside
// mono_runtime_invoke, where the exception comes back as a value. A class library
// stripped of the managed entry point leaves the direct call, which is logged.
#pragma once

#include "MonoTypes.h"

#include <string>

namespace Discrete::Mono {

struct CompileOutcome {
    void*       address = nullptr;
    std::string reason;     // why `address` is null; empty when it is not
    std::string exception;  // `Type: message` when compiling raised a managed exception
};

// Refuses abstract methods and open generics without asking the runtime. `klass`
// declares `method`. Caller holds a ThreadAttachGuard.
CompileOutcome CompileMethod_Attached(MonoClass* klass, MonoMethod* method);

}  // namespace Discrete::Mono
