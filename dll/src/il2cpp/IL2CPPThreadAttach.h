// IL2CPPThreadAttach.h — RAII guard around il2cpp_thread_attach / detach.
// IL2CPP also requires the calling thread to be attached for runtime APIs
// that touch managed state.
//
// While the dispatcher's Drain is invoking a work item on the Unity main
// thread, the guard MUST skip attach + detach: the main thread is already
// attached to the runtime, and a nested attach/detach tears down Unity's own
// thread handle.
#pragma once

#include "IL2CPPResolver.h"
#include "IL2CPPTypes.h"
#include "../shared/MainThreadDispatcher.h"

namespace Discrete::IL2CPP {

class ThreadAttachGuard {
public:
    explicit ThreadAttachGuard(Il2CppDomain* domain) {
        if (Discrete::MainThreadDispatcher::IsCurrentlyDrainingOnMainThread()) {
            mainThreadSkip_ = true;
            return;
        }
        // Reentrancy counter (as in the Mono guard). Every real attach leaves a
        // finalizable Il2CppThread behind that the GC runs at process shutdown,
        // so thousands of per-candidate attaches stall the exit. The outer
        // guard does ONE real attach; inner guards are counter-only.
        if (s_attach_depth > 0) {
            ++s_attach_depth;
            reentrant_ = true;
            return;
        }
        const auto& r = GetResolver();
        if (r.resolved && domain != nullptr && r.thread_attach != nullptr) {
            thread_ = r.thread_attach(domain);
            if (thread_ != nullptr) ++s_attach_depth;
        }
    }
    ~ThreadAttachGuard() {
        if (reentrant_) {
            --s_attach_depth;
            return;
        }
        if (thread_ != nullptr) {
            --s_attach_depth;
            const auto& r = GetResolver();
            if (r.thread_detach != nullptr) r.thread_detach(thread_);
            return;
        }
        // mainThreadSkip_ or failed-attach: nothing to do.
    }
    ThreadAttachGuard(const ThreadAttachGuard&)            = delete;
    ThreadAttachGuard& operator=(const ThreadAttachGuard&) = delete;
    /// True if the guard either successfully attached OR deliberately
    /// skipped because we're already on the main thread / outer-guard
    /// reentrant scope.
    bool Attached() const noexcept {
        return thread_ != nullptr || mainThreadSkip_ || reentrant_;
    }
private:
    Il2CppThread* thread_         = nullptr;
    bool          mainThreadSkip_ = false;
    bool          reentrant_      = false;
    inline static thread_local int s_attach_depth = 0;
};

}  // namespace Discrete::IL2CPP
