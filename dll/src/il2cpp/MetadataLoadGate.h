// MetadataLoadGate.h — when a failed global-metadata.dat load may be tried again.
//
// A load fails for good when the file was read and its header rejected: an
// encrypted file or an unsupported version stays what it is while the game runs.
// Anything else (game directory not resolved yet, file missing or locked) may
// clear up, so it is retried, at most once per interval: every attempt reads
// files and writes log lines, and one RPC can ask for the parser many times.
#pragma once

#include "../shared/ThrottledRetry.h"

#include <cstdint>

namespace Discrete::IL2CPP::Metadata {

// Not thread-safe; the owner serialises calls.
class LoadGate {
public:
    static constexpr std::uint64_t kRetryIntervalMs = 5000u;

    bool ShouldTry(std::uint64_t nowTickMs) const noexcept {
        return !rejected_ && RetryPolicy::CanRetryNow(lastFailTickMs_, nowTickMs, kRetryIntervalMs);
    }

    // `fileRead`: whether the failed attempt got as far as reading the file.
    void NoteFailure(bool fileRead, std::uint64_t nowTickMs) noexcept {
        rejected_       = fileRead;
        lastFailTickMs_ = RetryPolicy::NonZeroTick(nowTickMs);
    }

private:
    bool          rejected_       = false;
    std::uint64_t lastFailTickMs_ = 0;
};

}  // namespace Discrete::IL2CPP::Metadata
