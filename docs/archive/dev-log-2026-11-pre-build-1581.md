# Dev Log archive — builds 1562–1580 (2026-11-26 to 2026-11-27)

Moved unchanged from [../dev-log.md](../dev-log.md); relative links are repointed.

-----

## 2026-11-27 (build 1580) — Fix C-L1 + C-L2 (completes 100% of Block C: eliminate literal command names & dead `MagicStrings`, add UI `PipeCommands`, document all 17 missing RPCs in `pipe-protocol.md`)

- **Bug fixes (`C-L1`, `C-L2` — completes 100% of Block C Critical/High/Medium/Low findings):**
  - **`C-L1` (`dll/src/shared/MagicStrings.h`, `dll/src/shared/ExportAPI.cpp`, `ui/UnityDumpUI.Core/PipeCommands.cs`, `ui/UnityDumpUI.Core/Services/BackendAdapter.cs`, `docs/Archiutecture.md`):**
    - Added `CmdPing`, `CmdLookupSymbol`, `CmdListSymbols`, `CmdGetMetadataStats`, `CmdIL2CPPGetMetadataTypeFields`, and `CmdIL2CPPGetMetadataRegistration` to `MagicStrings.h` and migrated all 7 literal `PipeServer::RegisterHandler("...")` calls in `ExportAPI.cpp` (0 literal registrations remaining).
    - Removed the 4 unimplemented dead constants (`CmdExportCeXml`, `CmdExportCsx`, `CmdExportSdkHeader`, `CmdIL2CPPGetGenericInstances`) from `MagicStrings.h` and updated `docs/Archiutecture.md` to reflect actual commands + client-side exporters.
    - Added `UnityDumpUI.Core.PipeCommands` (53 constants mirroring `MagicStrings.h` 1-to-1) and migrated `BackendAdapter.BulkCommands` plus all 41 RPC dispatch sites in `BackendAdapter.cs` off raw string literals.
  - **`C-L2` (`docs/pipe-protocol.md`, `dll/src/shared/MagicStrings.h`, `ui/UnityDumpUI.Core/Services/BackendAdapter.cs`):**
    - Documented all 17 previously missing registered commands in `docs/pipe-protocol.md` (`scanFieldValue`, `beginValueScan`, `refineValueScan`, `endValueScan`, `cancelScan`, `beginGroupScan`, `refineGroupScan`, `queryGroupCandidates`, `endGroupScan`, `getDispatcherStats`, `dumpClassInfo`, `setKeepForeground`, `getKeepForeground`, `diagnoseClassReferences`, `dumpLazyInitSlots`, `il2cppGetMetadataRegistration`, `getMetadataStats`), fixed the broken dispatcher error table, and synced concurrency / strict address / `handshake.commands` / snapshot cap & OOM threshold specs.
    - Fixed stale comments & XML docs in `MagicStrings.h` (`scanFieldValue` class-scoped `namespace`/`name`, `callMethod` full Mono+IL2CPP scope, per-client disconnect cleanup) and `BackendAdapter.cs` (`WalkInstanceAsync` strict hex address note, `SnapshotBeginAsync` 8192 / 4096 hard caps).
  - Added C# unit test `PipeCommands_HasNoDuplicateOrEmptyCommandNames` in `ui/UnityDumpUI.Tests/PipeClientReliabilityTests.cs`.
  - Marked `C-L1` and `C-L2` as fixed in [audit-2026-11-23-findings.md](../audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1580) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1258 passed (0 failed, 0 skipped, locked mode); Rust core dev 118 (x64) / 119 (x86) + release `+crt-static` 118 (x64) / 119 (x86) passed; C++ `discrete_dll_test` 853 passed (x64) / 853 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1579) — Fix C-L3 + C-L6 + C-L8 (twin-handler alignment, per-client session ownership/off-lock snapshot slicing, atomic RPC telemetry, handshake `commands` list, dual-pipe `cancelScan` reuse)

- **Bug fixes (`C-L3`, `C-L6`, `C-L8`):**
  - **`C-L3` (`dll/src/shared/ExportAPI.cpp`):**
    - Aligned Mono `findInstances` and `listFieldValuesAcrossInstances` with IL2CPP's `skipMapped = true` default (and surfaced `regions_skip_mapped` in Mono `findInstances` logs + `scan_stats`).
    - Wired `filterMatches` post-scan header validation into `listFieldValuesAcrossInstances` on both Mono and IL2CPP so instance lists and per-field value listings match.
    - Reported `filter.live_walk = false` + `filter.live_walk_unavailable = true` in IL2CPP `findInstances` when `liveOnly = true` is requested.
    - Moved `r.class_is_valuetype(k)` inside Mono `walkInstance`'s existing `ThreadAttachGuard` (eliminating an unattached Mono runtime call), and wrapped Mono `getMetadataStats` in a single outer `ThreadAttachGuard`.
  - **`C-L6` (`dll/src/shared/PipeServer.{h,cpp}`, `dll/src/shared/{SnapshotSession,ValueScanSession,GroupScanSession}.{h,cpp}`, `dll/src/shared/ExportAPI.cpp`):**
    - Assigned every accepted pipe worker a unique `workerClientId` bound to `thread_local t_currentClientId` (accessible via `PipeServer::CurrentClientId()`) for the full lifetime of its RPCs and disconnect hooks.
    - Enforced per-client `ownerClientId` across `Snapshot`, `ValueScan`, and `GroupScan` `Begin` / `View` / `RefineWith` / `ViewWith` / `End` (with opportunistic expiry on every operation) and replaced the racy `ActiveClientCount() > 1` + `DropAll()` disconnect hook with per-owner `DropForOwner(cid)` + `ExpireOldSessions()`.
    - Released Mono `snapshotBegin`'s `session->plan` (`clear()` + `shrink_to_fit()`) right after decode, moved `session->classes` into immutable `std::shared_ptr<const std::vector<ClassPayload>> sharedClasses`, and moved `snapshotChunk` JSON slice copying outside `SessionManager`'s global mutex.
  - **`C-L8` (`dll/src/shared/PipeServer.{h,cpp}`, `dll/src/shared/ExportAPI.cpp`, `ui/UnityDumpUI.Core/Services/{PipeClient,BackendAdapter,ProtocolModels}.cs`):**
    - Added `PipeClient.SendWithTelemetryAsync<TResult>` returning `(RpcEnvelope<TResult>, RpcTelemetry)` captured atomically inside `_gate`, and switched `BackendAdapter.SnapshotChunkAsync` to consume it instead of reading mutable `LastReadMs` / `LastParseMs` / `LastResponseChars` properties off-gate.
    - Updated `BackendAdapter.CancelScanAsync` to prefer the already-open interactive `_pipe` in dual-pipe mode (falling back to a short-lived connection if single-pipe or busy) to avoid spawning a new pipe + triggering the DLL disconnect GC hook on every cancel.
    - Added `PipeServer::RegisteredCommands()`, emitted `"commands"` in `BuildHandshakeJson`, and exposed `HandshakeResult.Commands` + `SupportsCommand(string)` on the UI side.
    - Skipped negative `relOff < 0` struct member offsets in `CaptureMonoStructFields` and `CaptureIl2cppStructFields` so torn class metadata cannot emit negative numbers into `SnapshotFieldEntry.Offset` (`ulong`).
  - Added C++ unit test suite `Test_CL6_SessionOwnershipAndSharedClasses` in `dll/tests/dll_core_test.cpp` (linked `ValueScanSession.cpp` + `GroupScanSession.cpp`, +26 checks on x64 and x86) and C# unit tests `SendWithTelemetryAsync_ReturnsCallScopedTelemetryInsideGate` & `HandshakeResult_DeserializesCommandsAndSupportsCommand` in `ui/UnityDumpUI.Tests/PipeClientReliabilityTests.cs`.
  - Marked `C-L3`, `C-L6`, and `C-L8` as fixed in [audit-2026-11-23-findings.md](../audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1579) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1257 passed (0 failed, 0 skipped, locked mode); Rust core dev 118 (x64) / 119 (x86) + release `+crt-static` 118 (x64) / 119 (x86) passed; C++ `discrete_dll_test` 853 passed (x64) / 853 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1578) — Fix C-L4 + C-L5 + C-L7 (strict `ParseAddress`, RPC parameter bounds/UTF-16 char/null args hardening, dynamic 32-bit OOM threshold & `ComputeGameBuildId` module fallback)

- **Bug fixes (`C-L4`, `C-L5`, `C-L7`):**
  - **`C-L4` (`dll/src/shared/ExportHelpers.h`, `dll/src/shared/ExportAPI.cpp`):**
    - Replaced `_strtoui64`-based `parseAddr` with `ExportHelpers::ParseAddressStrict` / `ParseAddress`: requires full hex string consumption via `std::from_chars(..., 16)` (rejecting trailing garbage, empty/sign/whitespace strings, and 64-bit overflow), rejects negative signed JSON integers and floats, and rejects values exceeding `UINTPTR_MAX` (preventing silent x86 truncation).
  - **`C-L5` (`dll/src/shared/ExportHelpers.h`, `dll/src/shared/ExportAPI.cpp`, `dll/src/shared/PipeServer.cpp`):**
    - Normalized omitted, `null`, or non-object `"args"` to `json::object()` in `PipeServer::Dispatch` so handlers never throw `nlohmann::json::type_error 306` (`-32000`).
    - Added `ClampRpcLimit` so `refineValueScan` / `refineGroupScan` / `queryGroupCandidates` / `beginGroupScan` clamp `limit > 50000` to `50000` (instead of resetting to default), `walkInstance` clamps `dictLimit` to `4096`, `snapshotBegin` clamps `structMemberCap` to `256`, and `walkArray` clamps `elementSize` to `4096`.
    - Rejected negative `offset` in `queryGroupCandidates` with overflow-safe `[offset, end)` bounds; rejected negative values in `setInstanceField`'s `asU64` and `snapshotBegin`'s `memHeadroomMB`; removed unreachable integer branches in `setInstanceField` float/double; decoded `char` / `System.Char` via UTF-8 -> first UTF-16 code unit (`DecodeFirstUtf16CodeUnit`) in both `setInstanceField` and `callMethod` (Mono + IL2CPP).
  - **`C-L7` (`dll/src/shared/ExportHelpers.h`, `dll/src/shared/ExportAPI.cpp`, `dll/src/shared/SnapshotSession.{h,cpp}`):**
    - Replaced fixed 3 GB `kX86PrivateUsageRefuseThreshold` with `QueryX86PrivateUsageRefuseThreshold()` (`75%` of `GlobalMemoryStatusEx().ullTotalVirtual`, protecting both 2 GB non-LAA and 4 GB WOW64 LAA 32-bit games).
    - Changed `ComputeGameBuildId(moduleName)` to return empty when an explicit `moduleName` is not loaded (host EXE is hashed only when `moduleName == nullptr`), unifying handshake and `snapshotBegin` on `CurrentGameBuildId()` so legacy `mono.dll` fallback works on Unity < 5.4.
  - Added C++ unit test suite `Test_CL4_CL5_CL7_ValidationAndBuildId` in `dll/tests/dll_core_test.cpp` (+38 checks on x64 and x86).
  - Marked `C-L4`, `C-L5`, and `C-L7` as fixed in [audit-2026-11-23-findings.md](../audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1578) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1255 passed (0 failed, 0 skipped, locked mode); Rust core dev 118 (x64) / 119 (x86) + release `+crt-static` 118 (x64) / 119 (x86) passed; C++ `discrete_dll_test` 827 passed (x64) / 827 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1577) — Fix D-L3 + D-L5 + D-L6 + D-L9 (completes 100% of Block D: Rust fallible allocation & stack panic log, `scan_rip` chunk-boundary dedup, Rust cooperative scan cancellation, `release.yml` SHA-pinned split build/release jobs)

- **Bug fixes (`D-L3`, `D-L5`, `D-L6`, `D-L9` — completes 100% of Block D Critical/High/Medium/Low findings):**
  - **`D-L3` (`dll/rust/src/{ffi,chain/mod,xref/mod,metadata/parser,metadata/ffi}.rs`, `dll/rust/include/discrete_core.h`):**
    - Replaced heap-allocating `format!` in `ffi::guard` and the Rust panic hook with a zero-alloc fixed-capacity UTF-8-safe `StackBuf<512>`.
    - Added fallible `try_push` / `try_insert` helpers and converted result vectors / sets in `chain::detect_cancellable`, `xref::scan_rip_cancellable`, `xref::scan_inst_cancellable`, `metadata::Parser` enumerators & lazy maps, and `dc_md_try_decode_string_default` to use fallible reservations so OOM truncates gracefully instead of aborting the host game process; exposed `dc_*_result_truncated()` accessors.
  - **`D-L5` (`dll/rust/src/xref/mod.rs`, `tools/verify/r2_golden.json`):**
    - Carried the last owned byte `(end_va, last_byte)` across contiguous spans in `scan_rip_cancellable` so `p == 0` at a chunk boundary still sees a trailing REX prefix at `CHUNK_SIZE - 1` and suppresses the duplicate 6-byte hit; rebaselined `rip-synthetic` in `tools/verify/r2_golden.json` via `r2_golden.py --record --rebaseline --no-images` (`1970913 -> 1970879` bytes, removing the 2 boundary duplicates).
  - **`D-L6` (`dll/rust/src/{ffi,chain/mod,xref/mod}.rs`, `dll/rust/include/discrete_core.h`, `dll/src/il2cpp/{IL2CPPChainDetector.h,IL2CPPChainDetectorRs.cpp,IL2CPPFieldXrefScan.h,IL2CPPFieldXrefScanRs.cpp,IL2CPPFieldXref.cpp}`):**
    - Added optional `dc_cancel_fn` cooperative cancellation callback polled at every chunk start, page-fallback step, and instance-scan method; exported `dc_chain_detect_cancellable`, `dc_xref_rip_scan_cancellable`, `dc_xref_inst_scan_cancellable`, and `dc_*_result_cancelled()` accessors.
    - Wired `Discrete::ScanCancel::IsCancelRequested()` into all three Rust scan kernels through C++ wrappers and surfaced `bool* cancelled` to `IL2CPPFieldXref.cpp`.
  - **`D-L9` (`.github/workflows/release.yml`):**
    - Pinned all GitHub Actions (`actions/checkout`, `actions/setup-dotnet`, `actions/upload-artifact`, `actions/download-artifact`) to full commit SHAs.
    - Split the workflow into `build` (`permissions: contents: read`) and `release` (`needs: build`, `permissions: contents: write`, verifies artifact `.sha256` before creating/updating the draft release), and guarded `rustup self update` behind a `< 1.28.0` version check.
  - Added Rust unit tests (`stack_buf_truncates_on_utf8_boundary_without_alloc`, `rip_rex_at_chunk_boundary_is_not_duplicated_in_next_chunk`, `rip_and_inst_support_cooperative_cancellation`, and chain cancellation FFI test).
  - Marked `D-L3`, `D-L5`, `D-L6`, and `D-L9` as fixed in [audit-2026-11-23-findings.md](../audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1577) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1255 passed (0 failed, 0 skipped, locked mode); Rust core dev 118 (x64) / 119 (x86) + release `+crt-static` 118 (x64) / 119 (x86) passed; C++ `discrete_dll_test` 789 passed (x64) / 789 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1575) — Fix D-L2 + D-L4 + D-L12 (metadata version warnings & `typeTablesSupported`, `Parser::Get()` retry + Windows read-only file mapping, lazy `OnceLock` metadata lookup indices)

- **Bug fixes (`D-L2`, `D-L4`, `D-L12`):**
  - **`D-L2` (`dll/rust/src/metadata/{parser,ffi}.rs`, `dll/rust/include/discrete_core.h`, `dll/src/il2cpp/{MetadataParser.h,MetadataParserRs.cpp}`, `dll/src/shared/ExportAPI.cpp`, `ui/UnityDumpUI.Core/Services/ProtocolModels.cs`, `CLAUDE.md`):**
    - Split the non-verified metadata soft warning in `Parser::load_header()` into an explicit strings-only warning for versions with no `TypeDefinition` layout (v16–23/25/26/28/30) vs an unverified v31-layout warning for v32–34.
    - Removed dead v30 match arms in `method_def_sizeof` and `get_method_definition`.
    - Added `Parser::type_tables_supported()` / `dc_md_type_tables_supported()` / `Parser::typeTablesSupported()`, surfaced `typeTablesSupported` in `getMetadataStats` (both IL2CPP and Mono) and `MetadataStatsResult.TypeTablesSupported`, and clarified `CLAUDE.md` to distinguish strings acceptance (v16–v39) from type-table support (v24/27/29/31–39).
  - **`D-L4` (`dll/src/il2cpp/MetadataParserHostPath.cpp`, `dll/rust/src/metadata/parser.rs`):**
    - Replaced the one-shot magic static in `Parser::Get()` with a mutex-guarded retry loader publishing an immutable `Parser*` atomically once loaded (lock-free steady state, zero data race, retries cleanly if an earlier load failed before `BackendDetector` resolved `gameDataDir` or while the file was locked).
    - Replaced whole-file heap copying in `Parser::load_from_path` on Windows with a read-only `CreateFileMappingW` + `MapViewOfFile` (`PAGE_READONLY` / `FILE_MAP_READ`) backing (`MetadataBacking::Mapped`) with automatic fallback to `ReadFile` and clean `UnmapViewOfFile` on drop.
  - **`D-L12` (`dll/rust/src/metadata/parser.rs`):**
    - Added lazy `OnceLock` indices for `find_type_by_name` (FNV-1a `(ns, 0xFF, name)` -> ascending TypeDef indices), `get_image` / `find_image_containing_method` (cached per-image `(method_start, method_end)` ranges), and `find_field_default` (`global_field_index` -> first matching row index), preserving exact linear-scan first-match semantics while eliminating O(N) / O(types) rescans per lookup.
  - Added Rust unit tests (`version_type_tables_supported_and_split_warnings`, `load_from_path_uses_readonly_file_mapping_and_releases_on_drop`, `lazy_indices_preserve_first_match_semantics`) and C# DTO deserialization test (`MetadataStatsResult_DeserializesTypeTablesSupportedAndDegradedFlags`).
  - Marked `D-L2`, `D-L4`, and `D-L12` as fixed in [audit-2026-11-23-findings.md](../audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1575) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1255 passed (0 failed, 0 skipped, locked mode); Rust core dev 115 (x64) / 116 (x86) + release `+crt-static` 115 (x64) / 116 (x86) passed; C++ `discrete_dll_test` 789 passed (x64) / 789 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1574) — Fix D-L1 + D-L7 + D-L8 + D-L10 + D-L11 (Rust MSRV 1.88, build-only `build_number.txt` bump, stale comments/vars cleanup, golden `--rebaseline` guard, `CodeGenModulesFinder` u32 count + loop/slots fix)

- **Bug fixes (`D-L1`, `D-L7`, `D-L8`, `D-L10`, `D-L11`):**
  - **`D-L1` (`dll/rust/Cargo.toml`):** Updated `rust-version` from `"1.85"` to `"1.88"` to accurately match let-chains in `chain/decode.rs`.
  - **`D-L7` (`build.ps1`):** Restricted `Bump-BuildNumber` to actual binary-producing targets (`DLL`, `ProxyDLL`, `MetadataCli`, `UI`, `All`) so `Test`, `CppTest`, `Deploy`, and `DeployScripts` leave `build_number.txt` aligned with the binaries in `dist\`.
  - **`D-L8` (`build.ps1`, `CMakeLists.txt`, `tools/metadata-cli/CMakeLists.txt`, `dll/rust/src/metadata/layout.rs`):** Removed unused `$SLN` pointing to non-existent `ui\Discrete.sln`, updated Zydis-era include comments to reflect current MinHook-only `dll/vendor/`, and clarified that `layout.rs`'s `Il2CppDumperV35plus` line citations correspond to commit `bbd9c0c2`.
  - **`D-L10` (`tools/verify/metadata_golden.py`, `tools/verify/r2_golden.py`):** Changed `--record` to add missing keys only and refuse overwriting changed existing golden entries unless `--rebaseline` is also passed (printing a per-check diff summary on rebaseline; rejecting `--rebaseline` without `--record`).
  - **`D-L11` (`tools/metadata-cli/CodeGenModulesFinder.{h,cpp}`, `tools/metadata-cli/main.cpp`):** Read `Il2CppCodeGenModule::methodPointerCount` as 4-byte `uint32_t` (ignoring x64 alignment padding), guarded `methodPointersRva` against underflow when `methodPtrsVa == 0`, replaced the fragile `for` loop with an explicit `while` advance (`off = cursor`), and exposed `Found::arraySlots` (`array_slots` in `CmdCodeModules`) including intermediate null slots.
  - Marked `D-L1`, `D-L7`, `D-L8`, `D-L10`, and `D-L11` as fixed in [audit-2026-11-23-findings.md](../audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1574) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1254 passed (0 failed, 0 skipped, locked mode); Rust core dev 112/113 + release `+crt-static` 112/113 passed; C++ `discrete_dll_test` 789 passed (x64) / 789 passed (x86); `r2_golden.py --no-images` 7/7 passed; verified `--rebaseline` guard on both golden scripts.

-----

## 2026-11-27 (build 1573) — Fix E-L5 + E-L7 + E-L10 + E-L11 (completes 100% of Block E: CE math-struct expansion, Lua UTF-16 surrogate & JSON hardening, handshake capability flag, dead-code & doc cleanup + tests)

- **Bug fixes (`E-L5`, `E-L7`, `E-L10`, `E-L11` — completes 100% of Block E Critical/High/Medium/Low findings):**
  - **`E-L5` (`UnityTypeMap.cs`, `CeXmlExporter.cs`, `CsxExporter.cs`):**
    - Replaced non-standard CE keywords (`12 Bytes` / `16 Bytes` / `24 Bytes`) in `UnityTypeMap.Resolve` with `Array of byte` (with `<ByteLength>` emission in `CeXmlExporter.EmitLeaf`) and added `UnityTypeMap.TryGetKnownMathComponents` covering `Vector2`/`Vector3`/`Vector4`/`Quaternion`/`Color`/`Color32`/`Rect`/`Bounds`.
    - Expanded known Unity math structs into typed `Float` / `Byte` sub-fields across `CeXmlExporter` (fields & arrays) and `CsxExporter` (`Render`, `RenderAsync`, and arrays).
  - **`E-L7` (`scripts/unity_symbols.lua`, `scripts/unity_invoke.lua`):**
    - Upgraded `unity_symbols.lua` with full JSON string escaping (`escapeStr` covering `\`, `"`, `\b`/`\f`/`\n`/`\r`/`\t`, control chars `< 0x20`), full JSON unescaping including UTF-16 surrogate pairs (`\uD800-\uDBFF` + `\uDC00-\uDFFF` -> 4-byte UTF-8), strict malformed-token errors, `resp == nil` / `pcall(parseValue)` guards, and `null` encoding for non-finite numbers.
    - Upgraded `unity_invoke.lua` to decode UTF-16 surrogate pairs into valid 4-byte UTF-8 (fixing CESU-8 output), decode `\b`/`\f`, and serialize `NaN`/`Infinity`/`-Infinity` as JSON `null`.
  - **`E-L10` (`dll/src/shared/ExportAPI.cpp`, `ProtocolModels.cs`, `MainWindowViewModel.cs`, `MainWindow.axaml.cs`, `SnapshotViewModel.cs`):**
    - Added `stable_module_relative_methods` capability flag to DLL handshake (`HandshakeResult.StableModuleRelativeMethods`), wired `MainWindowViewModel.CanExportSymbols()` to `SupportsStableMethodSymbols` (with fallback for older DLLs), simplified `MainWindow.axaml.cs` `supportsSignatureMatch` to `vm.IsConnected`, and checked `gameassembly`/`userassembly`/`il2cpp` before `mono` in `SnapshotViewModel.GuessBackend()`.
  - **`E-L11` (`CeXmlExporter.cs`, `CeXmlExporter.Live.cs`, `MonoRegisterSymbolAaScriptGenerator.cs`, `AaLuaLoader.cs`, `UnityTypeMap.cs`, `SdkHeaderExporter.cs`, `docs/ui-spec.md`):**
    - Deduplicated `MonoRegisterSymbolAaScriptGenerator`'s CT Lua loader onto `AaLuaLoader.AppendSelfLoad` (with optional `missingHint`), rejected multi-parameter generics in `UnityTypeMap.ExtractElementClass`, fell back to a pointer leaf in `CeXmlExporter.Live.cs` when legacy DLL dictionary pairs omit `Index`, removed the duplicate obsolete `<summary>` in `CeXmlExporter.cs`, fixed `docs/Architecture.md` -> `docs/Archiutecture.md` comments, and updated `docs/ui-spec.md` line reference (`MainWindow.axaml:3804`).
  - **Tests:** Added 6 new xUnit tests across `CeXmlAndCsxTemplateExporterTests`, `CeXmlExporterLiveTests`, `BridgeLuaResourcesTests`, and `ValueScanWireAndDtoContractTests`, plus verified `unity_symbols.lua` and `unity_invoke.lua` codecs with a real `lua.EXE` behavioral test (`EL7_EL8_LUA_TESTS_PASSED`).
  - Marked `E-L5`, `E-L7`, `E-L10`, and `E-L11` as fixed in [audit-2026-11-23-findings.md](../audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1573) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1254 passed (0 failed, 0 skipped, locked mode); Rust core dev 112/113 + release `+crt-static` 112/113 passed; C++ `discrete_dll_test` 789 passed (x64) / 789 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1571) — Fix E-L1 + E-L2 + E-L3 + E-L6 + E-L8 (AA error()/HAD_ERROR/literal hardening, XML 1.0 control-char escaping, unconditional Lua error reporting + tests)

- **Branch milestone:** Merged all High & Medium audit fixes from `dev` into `main` via PR #3 (`143154b`).
- **Bug fixes (`E-L1`, `E-L2`, `E-L3`, `E-L6`, `E-L8`):**
  - **`E-L1` (`ui/UnityDumpUI.Core/Services/Export/AobAaScriptGenerator.cs`):**
    - Added `AaLuaLoader.AppendHadErrorReset(sb)` to `[DISABLE] {$lua}` so a prior failed `[ENABLE]` does not keep CE's Lua Engine open on subsequent clean disables.
  - **`E-L2` (`AaLuaLoader.cs`, `AobAaScriptGenerator.cs`, `MonoRegisterSymbolAaScriptGenerator.cs`, `CallMethodAaScriptGenerator.cs`, `AddressLookupAaScriptGenerator.cs`):**
    - Replaced `print + return` with `error('[Discrete] ...')` (keeping `_G.DISCRETE_HAD_ERROR = true`) on AA precondition failures (missing CT Lua file, parse error, bridge not loaded) so Cheat Engine rejects enabling the entry instead of ticking its checkbox.
    - Removed the unnecessary Lua bridge check from `AddressLookupAaScriptGenerator` (pure `{$asm}` `alloc`/`registersymbol`/`dq` needs no bridge and never pops Lua Engine).
  - **`E-L3` (`ui/UnityDumpUI.Core/Services/Export/CallMethodAaScriptGenerator.cs`):**
    - Escaped embedded NUL in Lua single-quoted strings as `\000` (3 decimal digits) so adjacent digits cannot form `\012` etc.
    - Emitted `0/0`, `1/0`, `-1/0` for `NaN`/`Infinity`/`-Infinity` float/double arguments instead of bare undefined Lua globals.
    - Threw `ArgumentException` on unparseable boolean/integer/float/char argument strings (caught and surfaced by `MethodCallViewModel`) instead of silently substituting `0`.
  - **`E-L6` (`TemplateExportHelpers.cs`, `CeXmlExporter.cs`, `CsxExporter.cs`):**
    - Unified XML escaping in `TemplateExportHelpers.XmlEscape`, sanitizing XML 1.0 illegal control characters (`< 0x20` except `\t`/`\n`/`\r`), unpaired UTF-16 surrogates, and `0xFFFE`/`0xFFFF` as `\uXXXX` while preserving valid CJK and surrogate-pair emoji.
  - **`E-L8` (`scripts/unity_dump.lua`, `scripts/unity_symbols.lua`, `BootstrapAaScriptGenerator.cs`):**
    - Upgraded `discreteShutdown` failure logging from `U.warn` to unconditional `U.err`, checked `pcall(discreteShutdown)`'s return value in `BootstrapAaScriptGenerator` `[DISABLE]` (flagging `_G.DISCRETE_HAD_ERROR = true` on failure), and changed `registerMethodSymbol`'s ambiguous `sigFilter` branch to report via `err()` and return `false` instead of silently picking the first overload.
  - **Tests:** Added 19 new xUnit tests across `AobAaScriptGeneratorTests`, `AddressLookupAaScriptGeneratorTests`, `CallMethodAaScriptGeneratorTests`, `BootstrapAaScriptGeneratorTests`, `MonoRegisterSymbolAaScriptGeneratorTests`, `CeXmlAndCsxTemplateExporterTests`, and `BridgeLuaResourcesTests`; verified Lua syntax with `lua.EXE`.
  - Marked `E-L1`, `E-L2`, `E-L3`, `E-L6`, and `E-L8` as fixed in [audit-2026-11-23-findings.md](../audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1571) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1248 passed (0 failed, 0 skipped, locked mode); Rust core dev 112/113 + release `+crt-static` 112/113 passed; C++ `discrete_dll_test` 789 passed (x64) / 789 passed (x86); `r2_golden.py --no-images` 7/7 passed.

-----

## 2026-11-27 (build 1570) — Fix D-M4 + D-M5 + D-M6 + D-M7 (Rust release `+crt-static` & golden-hash build gates, `release.yml` draft/published guard, `metadata-cli` token-RID method indexing, pinned NuGet/SDK + locked-mode restores)

- **Bug fixes (`D-M4`, `D-M5`, `D-M6`, `D-M7` — completes 100% of High & Medium audit findings across all 5 blocks A–E):**
  - **`D-M4` (`build.ps1`, `dll/rust/src/metadata/tests.rs`, `tools/verify/r2_golden.json`):**
    - Updated `Run-RustTests` in `build.ps1` to also run `cargo test --release --locked` with `CARGO_ENCODED_RUSTFLAGS=-Ctarget-feature=+crt-static` for both `x86_64-pc-windows-msvc` and `i686-pc-windows-msvc` in `Publish` mode (verifying unwinding and ABI under the exact shipping profile + static CRT).
    - Reordered `-Target All` to run `Build-MetadataCli` before `Run-Tests` and added `Run-GoldenTests`: runs `metadata_golden.py` + `r2_golden.py` when fixtures are configured (`exit 1` = build failure, `exit 2` = warning), and runs `r2_golden.py --no-images` synthetic checks even when no game fixtures are present (e.g. CI).
    - Updated `real_metadata_fixtures` (`dll/rust/src/metadata/tests.rs`) to emit `SKIPPED` to stderr when `DISCRETE_METADATA_FIXTURES` is unset/empty, and surfaced `Fixtures:` and `Golden:` status lines in `build.ps1`'s Build Summary.
    - Rebaselined `rip-synthetic` in `tools/verify/r2_golden.json` for the `D-M1` unreadable-page recovery fix (all 4 other synthetic suites unchanged; 7/7 synthetic runs pass).
  - **`D-M5` (`.github/workflows/release.yml`):**
    - Hardened the `Create / update GitHub Release` step to inspect `gh release view $tag --json isDraft,body` first: refuses to overwrite an already-published release (`isDraft == false`), preserves maintainer-rewritten notes on existing drafts (uploading assets only), and checks `$LASTEXITCODE` on every `gh` invocation.
  - **`D-M6` (`dll/src/shared/MethodTokenIndex.h`, `tools/metadata-cli/SymbolPipeline.{h,cpp}`, `tools/metadata-cli/main.cpp`, `dll/tests/dll_core_test.cpp`):**
    - Switched `SymbolPipeline` `methodPointers[]` lookup from `m.index - image.methodStart` to ECMA-335 token RID `(m.token & 0x00FFFFFF) - 1` (rejecting RID 0 and overflow-safe slot bounds), matching IL2CPP's runtime `GetTokenRowId(method.token) - 1`.
    - Added `PipelineResult::methodsIndexMismatch` comparing token-RID vs legacy offset formulas (printed to stderr in `CmdSymbols` when non-zero) and added `Test_DM6_MethodTokenPointerIndex` to `discrete_dll_test`.
  - **`D-M7` (`ui/Directory.Build.props`, `ui/global.json`, `ui/UnityDumpUI/UnityDumpUI.csproj`, `ui/UnityDumpUI.Core/UnityDumpUI.Core.csproj`, `ui/UnityDumpUI.Tests/UnityDumpUI.Tests.csproj`, `build.ps1`, `.github/workflows/release.yml`, `ui/*/packages*.lock.json`):**
    - Pinned `CommunityToolkit.Mvvm` (`8.4.2`), `xunit.v3` (`$(XunitV3Version)` = `3.2.2`), and `xunit.runner.visualstudio` (`3.1.5`).
    - Enabled `RestorePackagesWithLockFile=true` with `RestoreLockedMode=true` on CI (`CI=true`), using `packages.aot.lock.json` when `PublishAot=true` and declaring `RuntimeIdentifiers=win-x64` on `UnityDumpUI.Core` so AOT publish, single-file publish, and `dotnet test` all pass locked restore cleanly without `NU1004`.
    - Tightened `ui/global.json` to `10.0.404` with `rollForward: latestPatch`, updated `release.yml` `setup-dotnet` to `global-json-file: ui/global.json`, and made `build.ps1` run `dotnet --version` and `dotnet publish` from `ui/` so `ui/global.json` governs all .NET invocations.
  - Marked `D-M4`, `D-M5`, `D-M6`, and `D-M7` as fixed in [audit-2026-11-23-findings.md](../audit-2026-11-23-findings.md).
- **Tests & build:** `$env:CI='true'; .\build.cmd publish` (build #1570) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`, locked mode), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1229 passed (0 failed, 0 skipped, locked mode); Rust core dev tests 112 passed (x64) / 113 passed (i686) + release `+crt-static` tests 112 passed (x64) / 113 passed (i686); C++ `discrete_dll_test` 789 checks passed (x64) / 789 checks passed (x86); `r2_golden.py --no-images` 7/7 passed (5 matched golden, 0 failed).

-----

## 2026-11-27 (build 1568) — Fix D-M1 + D-M2 + D-M3 (page-by-page readable-span fallback for Rust chain/xref scans, compile-time x64/x86 ABI layout checks for all 14 FFI structs, v38/v39 per-table stride/count validation + `tablesDegraded` + tests)

- **Bug fixes (`D-M1`, `D-M2`, `D-M3`):**
  - **`D-M1` (`dll/rust/src/ffi.rs`, `dll/rust/src/chain/mod.rs`, `dll/rust/src/xref/mod.rs`):**
    - Added `Reader::scan_readable_spans` in `ffi.rs` and wired both `chain::detect` and `xref::scan_rip` through it: keeps the single-read 1 MiB + overlap fast path bit-for-bit identical on fully readable sections, and falls back to 4 KiB page-by-page coalesced readable spans when an anti-cheat stripped (`PAGE_NOACCESS` / `PAGE_GUARD`) page fails a chunk read — preserving all readable code before and after the bad page with chunk-boundary overlap and counting `failed_reads` per unreadable page instead of dropping up to 1 MiB of preceding code.
  - **`D-M2` (`dll/rust/src/lib.rs`, `dll/src/shared/RustCore.cpp`):**
    - Added compile-time `size_of` / `align_of` / `offset_of!` assertions on the Rust side (`lib.rs`) mirrored identically by C++ `static_assert(sizeof/alignof/offsetof)` in `RustCore.cpp` for all 14 `#[repr(C)]` FFI structs in `discrete_core.h` (`DcBytes`, `DcTypeDef`, `DcFieldDef`, `DcMethodDef`, `DcParameterDef`, `DcImageDef`, `DcFieldDefault`, `DcAobResult`, `DcChainMatch`, `DcChainStats`, `DcXrefSection`, `DcXrefRipHit`, `DcXrefRange`, `DcXrefInstHit`) under both 64-bit and 32-bit pointer widths.
  - **`D-M3` (`dll/rust/src/metadata/parser.rs`, `dll/rust/src/metadata/ffi.rs`, `dll/rust/include/discrete_core.h`, `dll/src/il2cpp/MetadataParser.h`, `dll/src/il2cpp/MetadataParserRs.cpp`, `dll/src/shared/ExportAPI.cpp`, `ui/UnityDumpUI.Core/Services/ProtocolModels.cs`):**
    - Added per-table v38/v39 validation (`section.size == section.count * stride` and `section.size % stride == 0`) after bounds checks for `typeDefinitions`, `fields`, `fieldDefaults`, `methods`, `parameters`, and `images`: any mismatched table is zeroed, logged with `WARN`, and sets `tables_degraded = true`.
    - Logged `WARN` and set `tables_degraded = true` when v38+ `type_index_size` inference from `parameters` fails (instead of silently falling back to 4), and when `validate_type_table` demotes a file to strings-only.
    - Exported `dc_md_tables_degraded` through `Parser::tablesDegraded()` to IL2CPP `getMetadataStats` (`tablesDegraded`) and `MetadataStatsResult.TablesDegraded`.
  - **Tests:**
    - Added `unreadable_middle_page_preserves_preceding_and_following_chains` (`chain/tests.rs`), updated `rip_unreadable_page_preserves_preceding_and_following_readable_pages` (`xref/tests.rs`), and added `v38_mismatched_method_and_image_table_strides_zero_only_corrupt_tables` (`metadata/tests.rs`).
  - Marked `D-M1`, `D-M2`, and `D-M3` as fixed in [audit-2026-11-23-findings.md](../audit-2026-11-23-findings.md).
- **Tests & build:** `.\build.cmd publish` (build #1568) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1229 passed (0 failed, 0 skipped); Rust core tests 112 passed (x64) / 113 passed (i686); C++ `discrete_dll_test` 778 checks passed (x64) / 778 checks passed (x86).

-----

## 2026-11-27 (build 1567) — Fix E-M4 (bounded-timeout CE Lua bridge pipe RPC via `connectToPipe` + `createThread`/`pump` + tests)

- **Bug fixes (`E-M4` — completes 100% of Block E High & Medium findings, 2/2 High + 7/7 Medium):**
  - **`E-M4` (`scripts/utils.lua`, `scripts/unity_symbols.lua`, `scripts/unity_invoke.lua`, `ui/UnityDumpUI.Core/Services/Export/BootstrapAaScriptGenerator.cs`):**
    - Replaced unbounded blocking `io.open([[\\.\pipe\DiscreteBfx]], "r+b")` + `f:read("*l")` on CE's GUI thread with a bounded-timeout pipe transaction (`M.pipeRpcRaw` in `utils.lua`, mirrored standalone in `unity_symbols.lua` and `unity_invoke.lua`):
      - Prefers Cheat Engine's native `connectToPipe("DiscreteBfx", timeoutMs)` (`LuaPipeClient`, `FILE_FLAG_OVERLAPPED` + `CancelIo` + `OnTimeout`) inside `createThread`, while the calling GUI thread polls with `sleep(20); pump()` and enforces a wall-clock deadline that tears down the pipe handle once (`_closePipeOnce`) on expiry.
      - Falls back cleanly to `io.open` when running outside CE (or on old CE builds without `connectToPipe`), and rejects truncated EOF responses before `\n` (also preventing `unity_symbols.lua`'s `parseValue(nil)` crash).
    - Scaled `unity_invoke.lua`'s `callUnityMethod` RPC timeout dynamically when `opts.mainThread = true` (`math.max(10000, clamp(mainThreadTimeoutMs, 1, 60000) + 5000)`, plus optional `opts.rpcTimeoutMs`).
    - Switched `BootstrapAaScriptGenerator.cs`'s `[ENABLE]` smoke handshake to `pcall(U.pipeRpcRaw, ..., 5000)` so a stalled DLL cannot freeze CE on table enable.
  - **Tests:**
    - Added `PipeRpcScripts_UseBoundedTimeout_ConnectToPipe_AndWorkerThreadPump` (3 theory cases), `UnityInvoke_ScalesRpcTimeout_WithMainThreadTimeoutMs` to `ui/UnityDumpUI.Tests/BridgeLuaResourcesTests.cs`, and `Build_SmokeHandshake_UsesBoundedTimeoutPipeRpcRawUnderPcall` to `ui/UnityDumpUI.Tests/BootstrapAaScriptGeneratorTests.cs`.
    - Verified all 3 modified Lua files parse cleanly (`lua.EXE` exit 0) and pass 5/5 behavioral mock tests (normal CRLF read, `OnTimeout` single-destroy timeout, truncated EOF rejection, `callUnityMethod` `mainThreadTimeoutMs` scaling, and `unity_symbols.lua` timeout error).
  - Marked `E-M4` as fixed in [audit-2026-11-23-findings.md](../audit-2026-11-23-findings.md).
- **Tests & build:** `.\build.cmd publish` (build #1567) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1229 passed (0 failed, 0 skipped); Rust core tests 110 passed (x64) / 111 passed (i686); C++ `discrete_dll_test` 778 checks passed (x64) / 778 checks passed (x86).

-----

## 2026-11-27 (build 1566) — Fix C-M4 + C-M5 (snapshot array struct/enum element layout resolution, IL2CPP streaming instance header revalidation, idempotent cursor replay & lock-free SessionManager decode + tests)

- **Bug fixes (`C-M4`, `C-M5` — completes 100% of Block C High & Medium findings, 3/3 High + 8/8 Medium):**
  - **`C-M4` (`dll/src/shared/ExportHelpers.h`, `MonoClassWalker.{h,cpp}`, `IL2CPPClassWalker.{h,cpp}`, `ExportAPI.cpp`, `ProtocolModels.cs`, `SnapshotViewModel.cs`, `SnapshotValueLocatorEngine.cs`):**
    - Populated per-field 1D array element layout metadata (`arrayElemLayoutKnown`, `arrayElemIsValueType`, `arrayElemIsEnum`, `arrayElemSize`, `arrayElemUnderlyingTypeName`) once during `ReadClassInfo` on both Mono and IL2CPP via `class_get_element_class` (guarded `ec != fc`) + `class_is_valuetype` + `class_value_size` + enum underlying type detection.
    - Added `ResolveSnapshotArrayElementPlan` in `ExportHelpers.h` and wired it into `walkArrayElementsInline`: primitives and enums decode at their exact underlying width (`decodeType = underlyingTypeName`), named Unity math structs (`Vector3[]`, `Color[]`, etc.) fan out via `decodeField` at exact struct stride, custom value-type structs emit raw `hex` blobs at `class_value_size` stride (never `ptr` and never handed to Layer-B `elementFieldCapturer`), reference classes use pointer stride + optional Layer-B capture, and unresolved layouts return `arrayError: "unknown_element_layout"` instead of guessing pointer stride.
    - Added lazy `SnapshotArrayElement.Hex` (`ElementExtras`) in `ProtocolModels.cs` and rendered `hex=…` in `SnapshotViewModel.FormatArrayElement` / `SnapshotValueLocatorEngine.RenderElement`.
  - **`C-M5` (`dll/src/shared/SnapshotSession.h`, `dll/src/shared/ExportHelpers.h`, `dll/src/shared/ExportAPI.cpp`, `ProtocolModels.cs`):**
    - Revalidated every IL2CPP streaming instance's live object header word (`SafeReadBytesSeq(instAddr) == expectedKlass`) before decoding fields in `Il2cppStreamDecoder::DecodeOneClass`, skipping GC-freed/repurposed slots and tracking `staleInstances` in `decodeStats` (surfaced on `SnapshotDecodeStats.StaleInstances`).
    - Made `Il2cppStreamDecoder::DecodeRange` idempotent via `highWaterCursor_` (`ShouldChargeStreamingPlanRow`): replayed cursor ranges still decode payloads without double-counting stats or prematurely exhausting instance/element budgets.
    - Changed `Session::streamDecoder` from `std::unique_ptr` to `std::shared_ptr` so IL2CPP `CmdSnapshotChunk` releases `SessionManager::mu_` immediately after grabbing the `shared_ptr` — running `DecodeRange`, `gc_collect(0)`, and `Sleep(500)` outside the global lock (serialized per-session by `Il2cppStreamDecoder::decodeMu_`, released prior to GC drain and sleep) so concurrent `snapshotBegin` / `snapshotEnd` / disconnect `DropAll()` are never stalled and mid-chunk teardown never causes UAF. Also rejected `domain == nullptr` directly in IL2CPP `CmdSnapshotBegin`.
  - **Tests:**
    - Linked `SnapshotSession.cpp` into `discrete_dll_test` and added `Test_CM4_CM5_SnapshotArrayLayoutAndStreamingSafety` (+40 checks on x64 and x86) verifying `ResolveSnapshotArrayElementPlan` across all element kinds, `IsLiveIl2CppInstanceHeader`, `ShouldChargeStreamingPlanRow` replay idempotency, and concurrent `SessionManager::End` while a mock streaming decoder blocks outside `View`.
    - Added `SnapshotChunk_CustomStructArrayHex_UnknownLayoutError_AndStaleInstances_RoundTrip` to `ui/UnityDumpUI.Tests/ValueScanWireAndDtoContractTests.cs`.
  - Marked `C-M4` and `C-M5` as fixed in [audit-2026-11-23-findings.md](../audit-2026-11-23-findings.md).
- **Tests & build:** `.\build.cmd publish` (build #1566) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1224 passed (0 failed, 0 skipped); Rust core tests 110 passed (x64) / 111 passed (i686); C++ `discrete_dll_test` 778 checks passed (x64) / 778 checks passed (x86).

-----

## 2026-11-27 (build 1565) — Fix C-M6 + C-M7 + C-M8 (`searchSymbols` single-assembly `truncated`, handler-level `result.error` & `SnapshotClassEntry.truncated` DTOs, lossless 64-bit value/group scans + tests)

- **Bug fixes (`C-M6`, `C-M7`, `C-M8`):**
  - **`C-M6` (`dll/src/shared/ExportHelpers.h`, `dll/src/shared/ExportAPI.cpp`):**
    - Added `RecordSearchSymbolsAsmCap` in `ExportHelpers.h` and wired it into both Mono and IL2CPP `CmdSearchSymbols`: when a single-assembly query hits the per-assembly match cap, it now sets `truncated: true` (leaving `truncated_assemblies` absent) instead of putting the assembly in `truncated_assemblies` with `truncated: false`. Multi-assembly queries continue to populate `truncated_assemblies`.
  - **`C-M7` (`ui/UnityDumpUI.Core/Services/ProtocolModels.cs`, `ui/UnityDumpUI/ViewModels/AssemblyBrowserViewModel.cs`, `ui/UnityDumpUI/ViewModels/SnapshotViewModel.cs`, `docs/pipe-protocol.md`):**
    - Added `[JsonPropertyName("error")]` (`Error`) to `GetAssembliesResult`, `ClassRangeStatsResult`, `HandshakeResult` (alongside `RuntimePoisoned` / `RuntimeFaultReason`), `PingResult`, and `CancelScanResult`, and added `[JsonPropertyName("truncated")]` (`Truncated`) to `SnapshotClassEntry` so `"memory_budget"` / `"instance_budget"` reasons are preserved.
    - Updated `AssemblyBrowserViewModel` and `SnapshotViewModel` to check `res.Error` after `GetAssembliesAsync` and surface/log backend faults instead of silently treating them as 0 assemblies.
    - Documented the handler-level `result.error` convention in [pipe-protocol.md](../pipe-protocol.md).
  - **`C-M8` (`dll/src/shared/ExportHelpers.h`, `dll/src/shared/ExportAPI.cpp`, `ui/UnityDumpUI.Core/Services/ValueScanWireEncoder.cs`, `ui/UnityDumpUI.Core/Services/ProtocolModels.cs`, `ui/UnityDumpUI.Core/Services/BackendAdapter.cs`, `ui/UnityDumpUI/ViewModels/ValueSearchViewModel.cs`, `ui/UnityDumpUI/ViewModels/ValueSearchViewModel.Group.cs`):**
    - Added strict non-truncating JSON numeric parsers (`ParseStrictJsonInt64`, `ParseStrictJsonUInt64`, `ParseStrictJsonDouble`, plus string/double helpers) in `ExportHelpers.h` and switched `PackJsonValueToBytes` in `ExportAPI.cpp` to use them — rejecting NaN/Inf, fractional doubles for integer widths (e.g. `3.7` for `int32`), out-of-range doubles (eliminating C++ UB), trailing string garbage, negative strings for `uint64`, and `> INT64_MAX` values for `int64`.
    - Added Native AOT-safe `ValueScanWireEncoder.TryEncodeNumericArg` encoding integer widths directly as `Int64`/`UInt64` JSON numbers (preserving full 64-bit precision above `2^53`, supporting `0x` hex, rejecting decimals and range overflows) and floating-point widths as `Double` (rejecting NaN/Infinity).
    - Changed `GroupSlotRequest.Value` / `ValueTo` to `JsonElement?`, added lossless `JsonElement` overloads of `BeginValueScanAsync` / `RefineValueScanAsync` in `BackendAdapter`, and updated single-width, aggregate, and group scan paths in `ValueSearchViewModel` to encode per concrete width.
  - **Tests:**
    - Added `Test_CM6_CM8_SearchSymbolsTruncAndStrictJsonNumerics` (+31 checks on x64 and x86) to `dll/tests/dll_core_test.cpp`.
    - Added `ui/UnityDumpUI.Tests/ValueScanWireAndDtoContractTests.cs` (+6 xUnit v3 tests covering single-assembly `searchSymbols` truncation, result-level `error` & `SnapshotClassEntry.Truncated` DTOs, 64-bit `ValueScanWireEncoder` precision, and exact JSON integer emission over a live named pipe).
  - Marked `C-M6`, `C-M7`, and `C-M8` as fixed in [audit-2026-11-23-findings.md](../audit-2026-11-23-findings.md).
- **Tests & build:** `.\build.cmd publish` (build #1565) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1223 passed (0 failed, 0 skipped); Rust core tests 110 passed (x64) / 111 passed (i686); C++ `discrete_dll_test` 738 checks passed (x64) / 738 checks passed (x86).

-----

## 2026-11-27 (build 1562) — Fix B-M8 + B-M9 (+ B-L7) (Mono MemberRef `0x0A` generic/cross-assembly field xref resolution, IL2CPP `.pdata`-bounded exact enclosing-method attribution via `RtlLookupFunctionEntry`, IL2CPP struct unboxed offset & `Il2CppClass*` nested-class matching + tests)

- **Bug fixes (`B-M8`, `B-M9`, `B-L7` + field-xref parts of `B-L11` & `B-L12` — completes 100% of Block B High & Medium findings, 2/2 High + 11/11 Medium):**
  - **`B-M8` (`dll/src/shared/FieldXrefHelpers.h`, `MonoResolver.{h,cpp}`, `MonoFieldXref.{h,cpp}`, `ExportAPI.cpp`):**
    - Added optional bindings for `mono_field_from_token` and `mono_field_get_parent` in `MonoResolver`.
    - Extended `MonoFieldXref.cpp` to resolve `0x0Axxxxxx` MemberRef operands (used by ECMA-335 for generic types like `Singleton<T>.instance` / `Pool<T>._items` and cross-assembly field accesses) once per unique token via `mono_field_from_token` with a per-walk memo cache, matching against target field pointer, same-image FieldDef token, or same-image canonical declaring definition `(ns, Outer/Inner)` + field name (`MatchesMonoFieldIdentity`).
    - Added `FindFieldRefsResult::note` (surfaced in `ExportAPI.cpp` `CmdFindFieldReferences`) to emit a clear advisory when the declaring class is generic and either `mono_field_from_token` is unbound or unresolved open-generic MemberRef tokens exist with 0 matches.
    - Fixed x86 `size_t` overflow in IL `switch` operand advance (`SafeIlSwitchAdvance`), guarded `limit == 0`, and wrapped all Mono metadata accessors in `MonoFieldXref.cpp` in SEH leaves.
  - **`B-M9` (`dll/src/shared/FieldXrefHelpers.h`, `dll/src/il2cpp/IL2CPPFieldXref.{h,cpp}`):**
    - Replaced unbounded `upper_bound - 1` enclosing-method attribution in `IL2CPPFieldXref.cpp` with `FindEnclosingMethodExact` backed by Win64 `RtlLookupFunctionEntry` (PE `.pdata` unwind table): when `.pdata` knows `[funcBegin, funcEnd)` for `ip`, `methodIndex` must match `entry.address == funcBegin` exactly, cleanly dropping hits inside interleaved functions from other assemblies instead of misattributing them to the target image as `exact`.
    - Added a bounded leaf-function fallback (`< 256 B`) that still rejects hits falling past a preceding `.pdata`-bounded method's `EndAddress`, and clamped per-method decode ranges in `FindInstanceFieldReferences` to `.pdata`'s `EndAddress`.
    - Guarded `limit == 0` and updated the stale `FieldRefKind::Write` comment in `IL2CPPFieldXref.h` (`B-L12`).
  - **`B-L7` (`dll/src/shared/FieldXrefHelpers.h`, `dll/src/il2cpp/IL2CPPFieldXref.cpp`):**
    - Adjusted `FindInstanceFieldReferences` to subtract `ManagedLayout::kObjectHeader` when the declaring class is a value type (`struct`, where AOT `this` is unboxed; `ComputeIl2CppInstanceScanOffset`).
    - Recorded `Il2CppClass* klass` in `MethodIndexEntry` and matched declaring-class methods by pointer equality (`m.klass == target.klass`) instead of `(ns, className)` strings, fixing 0-match recalls on nested classes resolved via dot-fallback (`Ns.Outer` + `Inner` vs `Ns` + `Outer/Inner`).
  - **Tests:**
    - Added `Test_BM8_BM9_BL7_FieldXrefMemberRefPdataAndStructOffset` (+35 checks x64 / +32 checks x86) to `dll/tests/dll_core_test.cpp` verifying token classification, generic `MatchesMonoFieldIdentity` (direct/token/name/cross-image/mismatch), x86-safe `SafeIlSwitchAdvance` overflow guards, `FindEnclosingMethodExact` across interleaved other-assembly functions & leaf fallbacks plus live Win64 `RtlLookupFunctionEntry`, and `ComputeIl2CppInstanceScanOffset`.
  - Marked `B-M8`, `B-M9`, and `B-L7` as fixed in [audit-2026-11-23-findings.md](../audit-2026-11-23-findings.md).
- **Tests & build:** `.\build.cmd publish` (build #1562) passed with 0 errors and 0 warnings across x64 + x86 DLLs, Proxy DLLs, Native AOT UI (`DiscreteUI.exe`), and `metadata-cli.exe`; identity guard passed; C# xUnit v3 tests 1217 passed (0 failed, 0 skipped); Rust core tests 110 passed (x64) / 111 passed (i686); C++ `discrete_dll_test` 707 checks passed (x64) / 707 checks passed (x86).

-----
