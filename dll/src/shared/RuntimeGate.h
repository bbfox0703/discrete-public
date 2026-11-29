// RuntimeGate.h — refuses pipe commands that may enter a runtime that faulted.
//
// RuntimeHealth latches when a memory fault unwound out of a runtime call that
// may have held a runtime lock. From then on any call that takes the same lock
// blocks for ever, and with it one of the few pipe workers, so the refusal has
// to come before the handler runs.
//
// The rule fails closed: a command is gated unless it is listed in
// kCommandsSafeAfterFault, so a new command needs no entry to be protected.
#pragma once

#include "Logger.h"
#include "MagicStrings.h"
#include "RuntimeHealth.h"

#include <nlohmann/json.hpp>

#include <string>
#include <string_view>
#include <utility>

namespace Discrete::RuntimeGate {

// A command belongs here only if its handler neither calls the runtime nor waits
// for a lock that some other handler holds while it does. Raw memory access,
// session bookkeeping, the dispatcher, and the offline metadata file qualify.
// `handshake` qualifies because it skips its runtime parts after a fault.
inline constexpr const char* kCommandsSafeAfterFault[] = {
    MagicStrings::CmdPing,
    MagicStrings::CmdHandshake,
    MagicStrings::CmdCancelScan,
    MagicStrings::CmdReadMemory,
    MagicStrings::CmdWriteMemory,
    MagicStrings::CmdResolvePointer,
    MagicStrings::CmdRegisterSymbol,
    MagicStrings::CmdLookupSymbol,
    MagicStrings::CmdListSymbols,
    MagicStrings::CmdGetMethodAobPattern,
    MagicStrings::CmdSetInstanceField,
    MagicStrings::CmdGetDispatcherStats,
    MagicStrings::CmdSetKeepForeground,
    MagicStrings::CmdGetKeepForeground,
    MagicStrings::CmdRefineValueScan,
    MagicStrings::CmdEndValueScan,
    MagicStrings::CmdRefineGroupScan,
    MagicStrings::CmdQueryGroupCandidates,
    MagicStrings::CmdEndGroupScan,
    MagicStrings::CmdSnapshotEnd,
    MagicStrings::CmdIL2CPPGetMetadataStrings,
    MagicStrings::CmdIL2CPPGetMetadataTypeFields,
    MagicStrings::CmdIL2CPPGetMetadataRegistration,
};

inline bool IsSafeAfterFault(std::string_view cmd) noexcept {
    for (const char* c : kCommandsSafeAfterFault) {
        if (cmd == c) return true;
    }
    return false;
}

inline nlohmann::json RuntimeFaultError() {
    return nlohmann::json{
        {"ok",     false},
        {"error",  "runtime_corrupted_restart_game"},
        {"reason", RuntimeHealth::FormatReason()},
    };
}

// The handler to register for `cmd`: `handler` itself, or one that answers
// RuntimeFaultError() instead once the runtime has faulted.
template <typename Handler>
Handler Wrap(std::string_view cmd, Handler handler) {
    if (IsSafeAfterFault(cmd)) return handler;
    return [inner = std::move(handler), name = std::string(cmd)](
               const nlohmann::json& args) -> nlohmann::json {
        if (RuntimeHealth::HasFaulted()) {
            Log::Write(MagicStrings::LogCategoryWalk,
                       "WARN " + name + " rejected: " + RuntimeHealth::FormatReason());
            return RuntimeFaultError();
        }
        return inner(args);
    };
}

}  // namespace Discrete::RuntimeGate
