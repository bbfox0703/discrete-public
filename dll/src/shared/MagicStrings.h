// MagicStrings.h
// Single source of truth for all literal strings shared across the DLL.
// Keep every magic string here so the DLL and UI stay in sync (mirror in C#
// ui/UnityDumpUI.Core/Constants.cs and ui/UnityDumpUI.Core/PipeCommands.cs).
// Full wire contracts live in docs/pipe-protocol.md.
#pragma once

namespace Discrete::MagicStrings {

// IPC ----------------------------------------------------------------------
// The process serves PipeNamePrefix + its own pid in decimal.
inline constexpr const wchar_t* PipeNamePrefix = L"\\\\.\\pipe\\DiscreteBfx_";
// Served as well while no other process owns it: saved tables and older scripts
// know this name.
inline constexpr const wchar_t* LegacyPipeName = L"\\\\.\\pipe\\DiscreteBfx";

// Logging ------------------------------------------------------------------
inline constexpr const wchar_t* LogRootEnvVar = L"LOCALAPPDATA";
// Log root: %LOCALAPPDATA%\discrete\Logs\ — matches the repo name. The UI
// migrates the user-state files of the older `Discrete_Dumper\Logs` folder and
// ages its logs out (see AppDataMigration.cs). Mirror const in
// `ui/UnityDumpUI.Core/Constants.cs`.
inline constexpr const wchar_t* LogRootSubpath = L"discrete\\Logs";

// DLL log categories (one subfolder each, per Archiutecture.md)
inline constexpr const wchar_t* LogCategoryInit     = L"init";
inline constexpr const wchar_t* LogCategoryScan     = L"scan";
inline constexpr const wchar_t* LogCategoryMetadata = L"metadata";
inline constexpr const wchar_t* LogCategoryPipe     = L"pipe";
inline constexpr const wchar_t* LogCategoryWalk     = L"walk";

// Log rotation + retention (same policy as the UI — Constants.cs; modelled on
// UE5CEDumper). The live file is always `current.log`. On reaching
// LogMaxFileBytes it is archived to `<YYYYMMDD-HHMMSS>.log`, stamped from the
// file's OWN last-write time. Retention is by AGE, not a file count: archives
// and whole per-PID folders whose newest file is older than LogRetentionDays
// are deleted.
inline constexpr const wchar_t* LogCurrentFileName = L"current.log";
inline constexpr unsigned long long LogMaxFileBytes = 8ull * 1024ull * 1024ull;  // 8 MB
inline constexpr int LogRetentionDays = 21;

// Unity module names (backend detection)
inline constexpr const wchar_t* ModuleMonoBdwgc   = L"mono-2.0-bdwgc.dll";
inline constexpr const wchar_t* ModuleMonoLegacy  = L"mono.dll";
inline constexpr const wchar_t* ModuleIL2CPP      = L"GameAssembly.dll";

// Mono: the folder of managed assemblies under <game>_Data
inline constexpr const wchar_t* DirManaged        = L"Managed";

// Pipe protocol commands (mirror in C# ui/UnityDumpUI.Core/PipeCommands.cs)
inline constexpr const char* CmdPing               = "ping";
inline constexpr const char* CmdHandshake          = "handshake";
inline constexpr const char* CmdScan               = "scan";
inline constexpr const char* CmdGetAssemblies      = "getAssemblies";
inline constexpr const char* CmdGetClasses         = "getClasses";
inline constexpr const char* CmdGetClassInfo       = "getClassInfo";
inline constexpr const char* CmdGetFieldInfo       = "getFieldInfo";
inline constexpr const char* CmdGetMethodInfo      = "getMethodInfo";
inline constexpr const char* CmdGetStaticFieldData = "getStaticFieldData";
inline constexpr const char* CmdGetMetadataStats   = "getMetadataStats";
inline constexpr const char* CmdFindInstances      = "findInstances";
inline constexpr const char* CmdReadMemory         = "readMemory";
inline constexpr const char* CmdWriteMemory        = "writeMemory";
inline constexpr const char* CmdRegisterSymbol     = "registerSymbol";
inline constexpr const char* CmdLookupSymbol       = "lookupSymbol";
inline constexpr const char* CmdListSymbols        = "listSymbols";
inline constexpr const char* CmdGetEnumValues      = "getEnumValues";
inline constexpr const char* CmdResolvePointer     = "resolvePointer";
inline constexpr const char* CmdWalkInstance       = "walkInstance";
inline constexpr const char* CmdWalkInstances      = "walkInstances";
inline constexpr const char* CmdWalkArray          = "walkArray";
inline constexpr const char* CmdMonoCompileMethod  = "monoCompileMethod";
inline constexpr const char* CmdMonoGetVTable      = "monoGetVTable";
inline constexpr const char* CmdIL2CPPGetMetadataStrings      = "il2cppGetMetadataStrings";
inline constexpr const char* CmdIL2CPPGetMetadataTypeFields   = "il2cppGetMetadataTypeFields";
inline constexpr const char* CmdIL2CPPGetMetadataRegistration = "il2cppGetMetadataRegistration";

// Address finder (reverse lookup): identify which managed instance + class an
// arbitrary process address belongs to. Inverse of findInstances.
inline constexpr const char* CmdWhatIsAt              = "whatIsAt";
inline constexpr const char* CmdGetClassRangeStats    = "getClassRangeStats";

// Reverse-property lookup. Given a class spec + a fixed byte offset from the
// instance base, scan the heap for live instances (same scan findInstances uses)
// and decode the field at each instance+offset. Inverse of walkInstance (one
// instance, all fields): this returns one field across all instances. Offset must
// already be the cumulative offset from instance base.
inline constexpr const char* CmdListFieldValuesAcrossInstances =
    "listFieldValuesAcrossInstances";

// Find method instances + AOB pattern generator.
// findMethodInstances enumerates every overload of a named method on a class and
// returns each one's native address + decoded signature + a symbol-safe
// human-readable suffix for AA script symbol naming.
// getMethodAobPattern reads N bytes at the supplied address and returns an AOB
// pattern string with rel32/RIP-relative byte slots wildcarded.
inline constexpr const char* CmdFindMethodInstances   = "findMethodInstances";
inline constexpr const char* CmdGetMethodAobPattern   = "getMethodAobPattern";

// Lua-callable Unity methods (managed invocation). callMethod resolves a method by
// class + name (+ optional signatureMatch to disambiguate overloads), marshals
// primitive / null / address / string / value-struct args into a void** params
// array, calls the runtime invoke entry point (static and instance methods, with
// optional main-thread marshaling), and returns the decoded return value plus any
// captured managed exception. See docs/pipe-protocol.md and docs/lua-invoke.md.
inline constexpr const char* CmdCallMethod            = "callMethod";

// Inspector field write-back. Given an instance address, a field offset
// (cumulative from the instance base), a type tag and a JSON-typed value, write
// sizeof(type) bytes to instance+offset via SEH-protected SafeWriteBytes.
// Backend-agnostic: a process memory write, no Mono/IL2CPP API calls. Primitives +
// raw address only: a reference-type write (System.String, object pointer) needs
// GC-root marshaling.
inline constexpr const char* CmdSetInstanceField      = "setInstanceField";

// Cross-class symbol finder: walks every class in scope, iterates its fields +
// methods, and returns rows whose name contains the supplied substring
// (case-insensitive). Wire shape: docs/pipe-protocol.md `searchSymbols`.
inline constexpr const char* CmdSearchSymbols         = "searchSymbols";

// Field → Methods cross-reference. Inverse of `searchSymbols`: given a Unity
// field, list every method that reads and/or writes it.
//
// Mono: walks the IL bytecode of every method declared in the target assembly and
// matches each operand against the target field's metadata token (0x04xxxxxx).
// Exact, no false positives. Generic methods are scanned once at the open-generic
// level — instantiated versions share the same IL so a token match counts for
// every instantiation (mirrors dnSpy).
//
// IL2CPP: scans GameAssembly.dll code. Static fields are matched by their storage
// address, directly or through the class-pointer chain; instance fields by
// displacement within the declaring class's own methods (heuristic).
//
// Wire shape: docs/pipe-protocol.md `findFieldReferences`.
inline constexpr const char* CmdFindFieldReferences   = "findFieldReferences";

// Diagnostic for a class the IL2CPP field-xref chain detector finds no slot for:
// reports every storage slot (GameAssembly.dll non-exec sections + committed RW
// heap regions) holding the Il2CppClass* and its static_fields pointer, with the
// surrounding bytes of each. Wire shape: docs/pipe-protocol.md
// `diagnoseClassReferences`.
inline constexpr const char* CmdDiagnoseClassReferences = "diagnoseClassReferences";

// Dump N sample lazy-init slot addresses with the raw bytes around each:
// diagnostics for the `lea reg, [rip+SLOT]; call rel32` codegen pattern.
//
// Request args:
//   limit       : int (default 32; cap on returned slots)
//   bytesBefore : int (default 16; bytes captured before the slot)
//   bytesAfter  : int (default 48; bytes captured starting at the slot)
//   onlyNonZero : bool (default false — when true, only emit slots whose
//                 current value at offset 0 is non-zero: a pointer, or a
//                 metadata token from v27 on)
// Response:
//   { ok, totalSlots, returned,
//     slots: [{ slotAddress, leaIP, callIP, callTarget, currentValue,
//               valueLocation, token: { raw, kind, kindName, index } | null,
//               contextHex, contextSlotOffset }] }
inline constexpr const char* CmdDumpLazyInitSlots       = "dumpLazyInitSlots";

// Unity-aware value scan (First Scan). Searches process memory (or, class-scoped,
// a single class's live instances) for values matching the request and filters
// non-Unity-managed hits via the whatIsAt class-range cache, so `limit` counts
// managed candidates. maxBackwardScan defaults higher than whatIsAt's: value-scan
// candidates can land deep inside very large MonoBehaviour subclasses. Wire shape:
// docs/pipe-protocol.md `scanFieldValue`.
inline constexpr const char* CmdScanFieldValue        = "scanFieldValue";

// Session-state RPCs for the CE-style First Scan / Next Scan workflow.
// `beginValueScan` takes the same args as `scanFieldValue` and also stores the
// candidate list server-side under a generated `sessionId` (a decimal string on
// the wire: JSON-safe uint64). `refineValueScan` re-reads each candidate's current
// value, compares it against the session's previous-value snapshot per the
// scanType, and prunes the session in place. `endValueScan` releases the session.
//
// Sessions are scoped to the creating pipe client (ownerClientId), drop
// immediately when that client disconnects (DropForOwner), and auto-expire
// 5 minutes after last use. See docs/pipe-protocol.md.
inline constexpr const char* CmdBeginValueScan        = "beginValueScan";
inline constexpr const char* CmdRefineValueScan       = "refineValueScan";
inline constexpr const char* CmdEndValueScan          = "endValueScan";
// Cooperative cancel of an in-flight value scan. Sent by the UI's Cancel button
// on a SECOND pipe connection (the scanning connection is busy). Instant.
inline constexpr const char* CmdCancelScan            = "cancelScan";

// Multiple-values group scan (CE "Group Scan", object-aware). Reuses the
// value-scan pipeline: one shared ReverseLookupIndex, ScanForValue per slot,
// then a System-of-Distinct-Representatives combine per instance (GroupMatch).
//   beginGroupScan:  { slots:[{dataType,scanType(exact|range),value,valueTo?,tolerance?}], parallel?, retainCap?, rawCap?, limit?, maxBackwardScan? }
//                    -> { ok, sessionId, mode:"group", count, totalCandidates, rawTruncated, truncated, candidates:[{instAddr,asm,ns,class,slots:[{slotIdx,matchedOffsets,locked,addr,field,fieldType,fieldOffset,currentValue}]}] }
//   refineGroupScan: { sessionId, slots:[{scanType,value?,valueTo?,tolerance?}], limit? }  (per-slot predicate; relative kinds re-check the SDR)
//   queryGroupCandidates: { sessionId, offset?, limit? } -> paged candidate view
//   endGroupScan:    { sessionId } -> { ok, sessionId, dropped }
// Same 5-minute idle expiry + cancellation contract as the value scan.
inline constexpr const char* CmdBeginGroupScan        = "beginGroupScan";
inline constexpr const char* CmdRefineGroupScan       = "refineGroupScan";
inline constexpr const char* CmdQueryGroupCandidates  = "queryGroupCandidates";
inline constexpr const char* CmdEndGroupScan          = "endGroupScan";

// Diagnostic snapshot of the main-thread dispatcher state.
// Args: (none).
// Returns: { initialized, hook_installed, main_thread_id, tick_count,
//            submit_count, drain_count, timeout_count, reject_count,
//            last_tick_age_ms, queue_depth, is_healthy }
inline constexpr const char* CmdGetDispatcherStats    = "getDispatcherStats";

// Debugger symbol dump (IL2CPP only). Walks every class in the supplied
// assembly list and emits one row per class (Il2CppClass*) and/or per
// compiled method (AOT methodPointer in GameAssembly.dll). Drives the
// UI's "Export Symbols → x64dbg / Ghidra / IDA" actions.
//   assemblies         : string[] (required)
//   kinds              : optional ["class"|"method"] — default both
//   computeHumanSuffix : optional bool — default true; appended to
//                        method rows so overloads disambiguate.
//   limit              : optional int — 0 / unset = unlimited; hard
//                        safety cap 1_000_000 rows.
// Returns:
//   { moduleName, moduleBase, moduleSize, rows:[...], count,
//     scanned_classes, truncated, missing_assemblies? }
inline constexpr const char* CmdDumpIl2cppSymbols     = "dumpIl2cppSymbols";

// Bulk getClassInfo across every user-assembly class in ONE pipe RPC: an
// N×getClassInfo client loop is far slower. Backend-symmetric: both Mono and
// IL2CPP register the same name; Mono methods carry null `address` because the JIT
// addr doesn't survive restart. Wire shape: docs/pipe-protocol.md `dumpClassInfo`.
inline constexpr const char* CmdDumpClassInfo         = "dumpClassInfo";

// "全抓" snapshot & diff. Three-RPC lifecycle (mirrors the value-scan session):
//
//   snapshotBegin — runs ONE wide heap walk on the active backend, groups every
//     live managed instance by its class pointer, and caches the (assembly, class,
//     instances[]) plan under a server-allocated snapshotId.
//     `arrayElementFields` captures each reference-type array element's own fields
//     one level deep, so the UI can pivot array elements by an inner field; on x86
//     targets, blanket capture (no `arrayElementTargets`) is refused for OOM
//     safety and the response echoes the effective value. `elementCaptureBudget`
//     caps element-set ATTEMPTS: a memory + object_get_class ceiling.
//   snapshotChunk — emits the next N classes' decoded data.
//   snapshotEnd — drops the session. Sessions also auto-expire after inactivity.
//
// Arguments, caps and wire shape: docs/pipe-protocol.md `snapshotBegin`.
inline constexpr const char* CmdSnapshotBegin         = "snapshotBegin";
inline constexpr const char* CmdSnapshotChunk         = "snapshotChunk";
inline constexpr const char* CmdSnapshotEnd           = "snapshotEnd";

// Keep-foreground (native run-in-background). Backend-agnostic Win32 hook
// (ForegroundHook) — keeps the game ticking while unfocused even when IL2CPP
// strips UnityEngine.Application.set_runInBackground. Args / returns:
//   setKeepForeground : { enable: bool }  -> { state: <1|0|negative> }
//   getKeepForeground : (none)            -> { state: <1|0> }
// state: 1 = enabled, 0 = disabled, negative = hook-install error.
inline constexpr const char* CmdSetKeepForeground     = "setKeepForeground";
inline constexpr const char* CmdGetKeepForeground     = "getKeepForeground";

}  // namespace Discrete::MagicStrings
