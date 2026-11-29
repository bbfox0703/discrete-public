// MonoThreadAttach.h — RAII guard around mono_thread_attach / mono_thread_detach.
// Wrap any call into Mono runtime exports made from a thread that the runtime
// did not create (i.e. our pipe worker) with one of these. Forgetting this
// is the #1 source of crashes when calling Mono APIs from injected code.
//
// Policy:
//   - Every Mono helper function in dll/src/mono/ that calls into the
//     runtime opens its own ThreadAttachGuard internally.
//   - Code that calls resolver functions DIRECTLY (e.g. r.class_get_name,
//     r.class_value_size) holds its own guard around the batch of calls.
//   - Guards nest: only the outermost one on a thread attaches and detaches,
//     so a batch of helper calls belongs under one outer guard.
//   - A failed attach (Attached() == false) means "skip the runtime calls and
//     bail" — don't try to use the resolver pointer anyway.
//
// While the dispatcher's Drain is invoking a work item on the Unity main
// thread, the guard MUST skip attach + detach: the main thread is already
// attached to the runtime, and a nested attach/detach tears down Unity's own
// thread handle.
#pragma once

#include "MonoResolver.h"
#include "MonoTypes.h"
#include "../shared/MainThreadDispatcher.h"

namespace Discrete::Mono {

class ThreadAttachGuard {
public:
    explicit ThreadAttachGuard(MonoDomain* domain) {
        // Never attach on the Unity main thread inside a dispatcher work item.
        // The thread is already attached; another attach is at best a no-op, and
        // the matching detach unbinds Unity's own thread handle and kills the
        // process.
        if (Discrete::MainThreadDispatcher::IsCurrentlyDrainingOnMainThread()) {
            mainThreadSkip_ = true;
            return;
        }
        // Reentrancy counter. Every real attach leaves a finalizable MonoThread
        // behind that BDWGC processes at process shutdown, so thousands of
        // per-candidate guards in one scan would stall the game's exit. The outer
        // guard does the ONE real attach; inner guards see depth > 0 and skip the
        // runtime call.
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
            // Inner guard — just balance the counter, no detach.
            --s_attach_depth;
            return;
        }
        if (thread_ != nullptr) {
            // Outer guard that did the real attach — detach + balance.
            --s_attach_depth;
            const auto& r = GetResolver();
            if (r.thread_detach != nullptr) r.thread_detach(thread_);
            return;
        }
        // mainThreadSkip_ or failed-attach case: nothing to do.
    }

    ThreadAttachGuard(const ThreadAttachGuard&)            = delete;
    ThreadAttachGuard& operator=(const ThreadAttachGuard&) = delete;

    /// True if the guard either successfully attached the thread OR
    /// deliberately skipped attach because we're already on the main
    /// thread (in which case runtime calls are still safe to make).
    bool Attached() const noexcept {
        return thread_ != nullptr || mainThreadSkip_ || reentrant_;
    }

private:
    MonoThread* thread_         = nullptr;
    bool        mainThreadSkip_ = false;
    bool        reentrant_      = false;
    // Per-thread attach depth. C++17 inline variable so this header-only
    // class doesn't need a .cpp definition.
    inline static thread_local int s_attach_depth = 0;
};

}  // namespace Discrete::Mono
