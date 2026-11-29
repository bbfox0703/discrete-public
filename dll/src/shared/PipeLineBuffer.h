// PipeLineBuffer.h — newline-delimited framing buffer for PipeServer.
//
// Byte-mode named pipes coalesce back-to-back writes into one ReadFile() chunk,
// so the bytes after a '\n' are kept for the next line: a pipelined request
// must not be dropped.
//
// A line longer than the cap is not stored. Its bytes are read and thrown away
// up to its '\n' and then reported as TooLarge, so the connection can answer
// with an error and carry on with the next request. Answering any earlier would
// be pointless: a client that is still blocked writing the rest of the line does
// not read, and closing the pipe would discard the answer. A client that keeps
// going past the discard cap is reported as Flooded, to be disconnected.

#pragma once

#include <cstddef>
#include <string>

namespace Discrete::PipeFraming {

class LineBuffer {
public:
    static constexpr std::size_t kMaxLineBytes    = 1024u * 1024u;         // 1 MiB
    static constexpr std::size_t kMaxDiscardBytes = 64u * 1024u * 1024u;   // 64 MiB

    enum class ExtractStatus {
        NeedMore,
        LineReady,
        TooLarge,
        Flooded,
    };

    explicit LineBuffer(std::size_t maxLineBytes    = kMaxLineBytes,
                        std::size_t maxDiscardBytes = kMaxDiscardBytes) noexcept
        : maxLineBytes_(maxLineBytes), maxDiscardBytes_(maxDiscardBytes) {}

    /// Append raw bytes read from the pipe.
    void Append(const char* data, std::size_t len) {
        if (data == nullptr || len == 0u) return;
        pending_.append(data, len);
    }

    /// Attempt to extract the next '\n'-delimited line (stripping '\r').
    /// Preserves all bytes after '\n' inside `pending_` for subsequent calls.
    ExtractStatus TryPopLine(std::string& out) {
        out.clear();
        // Everything before `scanned_` is known to hold no '\n', so a long line
        // that arrives in many small chunks is searched once, not per chunk.
        const std::size_t nl  = pending_.find('\n', scanned_);
        const std::size_t end = (nl == std::string::npos) ? pending_.size() : nl;
        for (std::size_t i = scanned_; i < end; ++i) {
            if (pending_[i] != '\r') ++contentLen_;
        }
        scanned_ = end;

        if (nl == std::string::npos) {
            if (contentLen_ > maxLineBytes_) {
                discarded_ += pending_.size();
                pending_.clear();
                scanned_ = 0u;
                if (discarded_ > maxDiscardBytes_) return ExtractStatus::Flooded;
            }
            return ExtractStatus::NeedMore;
        }

        const bool tooLarge = contentLen_ > maxLineBytes_;
        if (!tooLarge) {
            out.reserve(contentLen_);
            for (std::size_t i = 0u; i < nl; ++i) {
                if (pending_[i] != '\r') out.push_back(pending_[i]);
            }
        }
        pending_.erase(0, nl + 1u);
        scanned_    = 0u;
        contentLen_ = 0u;
        discarded_  = 0u;
        return tooLarge ? ExtractStatus::TooLarge : ExtractStatus::LineReady;
    }

    std::size_t PendingBytes() const noexcept { return pending_.size(); }

private:
    std::size_t maxLineBytes_;
    std::size_t maxDiscardBytes_;
    std::size_t scanned_    = 0u;   // prefix of pending_ already searched
    std::size_t contentLen_ = 0u;   // bytes of the current line without '\r', discarded ones included
    std::size_t discarded_  = 0u;   // raw bytes of the current line already thrown away
    std::string pending_;
};

}  // namespace Discrete::PipeFraming
