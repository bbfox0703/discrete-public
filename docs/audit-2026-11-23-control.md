# Audit 2026-11-23 — control table

本表是這批稽核問題**唯一的狀態來源**。分析內容在 [audit-2026-11-23-findings.md](audit-2026-11-23-findings.md)（範圍與區塊見
[audit-2026-11-23-plan.md](audit-2026-11-23-plan.md)），修正的經過在 [dev-log.md](dev-log.md)。

- **Verdict**：2026-11-29 對 `dev` @ `4746fc6` 的獨立複檢（只採信程式碼，不採信 FIXED 標記）。`VERIFIED` 修正正確；`PARTIAL` 只修了一
  部分；`REGRESSED` 修正引入新缺陷；`WONTFIX_OK` 刻意不修且合理。
- **State**：由工具推導，不手填。`CLOSED` = VERIFIED，或點名它的殘留問題全部結案。
- **Status**（殘留與新問題）：`OPEN`／`FIXED`（dev-log 有對應條目）／`WONTFIX`、`REFUTED`（附理由）。
- 檢查：`uv run python tools/check_audit_control.py`；改完列之後跑 `--update` 重算摘要與 State。

## Summary

<!-- derived: begin -->
- **Findings:** 118 — 79 VERIFIED, 33 PARTIAL, 6 REGRESSED · 118 CLOSED, 0 OPEN
- **Residual and new issues:** 77 — 77 FIXED
- **Open by severity:** none
<!-- derived: end -->

## Findings

| ID | Severity | Finding | Fixed in build | Verdict | State |
|---|---|---|---|---|---|
| A-H1 | High | FreeLibrary（`lpReserved == NULL`）收尾路徑在 loader lock 下必然卡住或在卸載後回跳進已 unmap 的程式碼 | 1539 | VERIFIED | CLOSED |
| A-H2 | High | `ScanForValue` / `ScanForString` 宣告 `noexcept`，但內部會配置記憶體、開 thread；在 32-bit 遊戲中失敗會 `std::terminate` 直接殺掉遊戲 | 1533 | VERIFIED | CLOSED |
| A-M1 | Medium | 某個 client 斷線時，可能取消另一個 client 正在跑的 scan | 1542 | PARTIAL | CLOSED |
| A-M2 | Medium | `ReadLine` 會丟掉同一次 `ReadFile` 中 `'\n'` 之後的位元組 | 1542 | VERIFIED | CLOSED |
| A-M3 | Medium | Named pipe 缺少遠端拒絕與 instance 擁有權保護，而且 pipe 名稱是全機共用 | 1555 | REGRESSED | CLOSED |
| A-M4 | Medium | 公開 export 繞過 per-PID single-init 閘門 | 1555 | VERIFIED | CLOSED |
| A-M5 | Medium | Proxy 的 backend 偵測 5 秒就放棄，而且不留任何 log | 1556 | VERIFIED | CLOSED |
| A-M6 | Medium | Memory.cpp 的掃描 helper 違反 SEH-leaf rule，把 `bad_alloc` 當成「讀取失敗」吞掉 | 1556 | PARTIAL | CLOSED |
| A-M7 | Medium | `MainThreadHook::Uninstall` 的 detour drain 有進入競態，而且實際上限是約 31 秒而不是 2 秒 | 1554 | VERIFIED | CLOSED |
| A-M8 | Medium | `Discrete_Shutdown` 的收尾順序讓卡在 `SubmitAndWait` 的 worker 拖垮 pipe drain | 1554 | VERIFIED | CLOSED |
| A-M9 | Medium | Proxy installer 的 Detect 與 Install 對「第三方 proxy 共存」的判斷互相矛盾 | 1549 | VERIFIED | CLOSED |
| A-M10 | Medium | ProxyDeploy 視窗：批次作業進行中仍然可以按 Refresh，會在 `foreach` 中途改動集合 | 1549 | VERIFIED | CLOSED |
| A-M11 | Medium | 字串掃描的 AVX2 fast-path 在 alignment 不整除 32 時，scalar tail 會偏離掃描格點 | 1544 | VERIFIED | CLOSED |
| A-M12 | Medium | `check_no_local_paths.py` 的 `SESSION_DIR_PATTERN` 有災難性回溯風險，可能讓每次 build 卡住（待驗證） | 1544 | VERIFIED | CLOSED |
| A-L1 | Low | per-PID mutex 用 `bInitialOwner=TRUE`，`ReleaseMutex` 由別的 thread 呼叫必然失敗（確認 AUDIT 訊號 4：無害雜訊） | 1539 | VERIFIED | CLOSED |
| A-L2 | Low | 文件與實作不一致 / 過時註解（含 AUDIT 訊號 2、3） | 1586 | VERIFIED | CLOSED |
| A-L3 | Low | `Discrete_StopPipe` → `Discrete_StartPipe` 會讓 disconnect hooks 永久消失 | 1554 | VERIFIED | CLOSED |
| A-L4 | Low | `WriteLine` 為了附加 `'\n'` 複製整份回應 | 1586 | VERIFIED | CLOSED |
| A-L5 | Low | `ReadLine` 超過 1 MiB 時直接斷線，不回錯誤 | 1542 | PARTIAL | CLOSED |
| A-L6 | Low | Stop / Start 循環的邊界狀況 | 1555 | PARTIAL | CLOSED |
| A-L7 | Low | `ScanCancel::RequestCancel` 的 check-then-store 有 TOCTOU | 1542 | VERIFIED | CLOSED |
| A-L8 | Low | 注入器的成功判定與權限 | 1587 | VERIFIED | CLOSED |
| A-L9 | Low | `inject-x86` 把 `IsWow64Process` 失敗回報成「目標是 x64」，非 ASCII 路徑會截斷 stdout | 1587 | VERIFIED | CLOSED |
| A-L10 | Low | Proxy 的小問題 | 1586 | PARTIAL | CLOSED |
| A-L11 | Low | Logger 跨模組併寫與 DllMain 內的例外風險 | 1586 | VERIFIED | CLOSED |
| A-L12 | Low | Magic string：`LogLoadedModules` 直接寫 `L"init"` | 1539 | VERIFIED | CLOSED |
| A-L13 | Low | `AOBScan` / `AOBScanModule` 是 dead code，而且沒有 SEH 保護 | 1556 | VERIFIED | CLOSED |
| A-L14 | Low | SEH 讀取會吞掉 `STATUS_GUARD_PAGE_VIOLATION` | 1556 | VERIFIED | CLOSED |
| A-L15 | Low | `g_scanThreadCap` 是全域狀態，多個 client 同時掃描時互相覆寫 | 1553 | VERIFIED | CLOSED |
| A-L16 | Low | `SubmitAndWait` 的 inline main-thread 路徑沒有設定 `t_inside_work_item` | 1554 | VERIFIED | CLOSED |
| A-L17 | Low | Proxy deploy 的批次作業會作用在被 filter 隱藏的已選列；安裝不是原子操作 | 1587 | PARTIAL | CLOSED |
| A-L18 | Low | Identity guard 的覆蓋與語意 | 1588 | VERIFIED | CLOSED |
| A-L19 | Low | `proxy_precrt_gate.py --all` 在兩個 proxy 都沒 build 時回報 PASS | 1588 | VERIFIED | CLOSED |
| A-L20 | Low | Disconnect hook 在每次 client 斷線都觸發 full GC（跨模組觀察） | 1586 | VERIFIED | CLOSED |
| B-H1 | High | x86 Mono：heap walker 與 `WhatIsAt` 用 `& 7` 過濾 vtable 指標，會丟掉所有「有實作 interface 的類別」的 instance（待驗證） | 1534 | VERIFIED | CLOSED |
| B-H2 | High | classSet 只有 TypeDef（沒有 generic instance、沒有 array），而且命中範圍不受 instance 大小限制：`WhatIsAt` / `ReverseLookupIndex` 會把 hit 歸到「隔壁的物件」 | 1541 | PARTIAL | CLOSED |
| B-M1 | Medium | `CallMethod` 不比對 arg kind 與形式參數型別，型別錯配時會讓 runtime 把 native 位址當成 managed object 使用（Mono / IL2CPP 共通） | 1559 | PARTIAL | CLOSED |
| B-M2 | Medium | 呼叫前配置的 managed string 參數沒有 GC root，可能在 `runtime_invoke` 之前就被回收（Mono / IL2CPP 共通） | 1559 | VERIFIED | CLOSED |
| B-M3 | Medium | 沒有 opt-in 的值型別回傳會被回報成「暫時性 boxed 物件的位址」；enum 回傳完全沒有解碼；與標頭文件不一致 | 1559 | VERIFIED | CLOSED |
| B-M4 | Medium | `ResolveStaticFieldAddress` 對 const（literal）與 thread-static 欄位回傳 `ok = true` 和錯誤的位址；兩個 backend 的 offset 型別不一致 | 1557 | PARTIAL | CLOSED |
| B-M5 | Medium | `SehNameLooksSane` 只接受可列印 ASCII，名稱含非 ASCII 字元的類別會讓 `ReadClassInfo` / `ProbeKlassValid` 整個失敗 | 1557 | VERIFIED | CLOSED |
| B-M6 | Medium | SEH leaf 在 runtime 呼叫內吞掉例外：持有中的 runtime lock 不會被釋放，C++ 例外也會被當成 AV 吞掉 | 1561 | PARTIAL | CLOSED |
| B-M7 | Medium | `IL2CPPMetadataRegistration` 直接解參考模組記憶體，沒有任何 SEH 保護 | 1561 | VERIFIED | CLOSED |
| B-M8 | Medium | Mono `findFieldReferences` 只比對 FieldDef token：泛型類別的欄位（以及跨 assembly 的存取）一律 0 筆，結果卻標成 `exact` | 1562 | REGRESSED | CLOSED |
| B-M9 | Medium | IL2CPP field xref 的 `FindEnclosing` 沒有上界，其他 image 的程式碼命中會被歸給目標 image 的方法，而且標成 `exact` | 1562 | REGRESSED | CLOSED |
| B-M10 | Medium | IL2CPP heap walker 的 thread pool：建立失敗會 `std::terminate`；`FindAllInstances` 不能取消，也不尊重「Parallel」開關 | 1553 | VERIFIED | CLOSED |
| B-M11 | Medium | Mono `WhatIsAt` 與 `ReverseLookupIndex` / `FindAllInstances` 的驗證規則不同，「byte-identical」的宣稱不成立 | 1561 | VERIFIED | CLOSED |
| B-L1 | Low | resolver / offset discovery 的「失敗即永久」與「無限重試」兩種極端並存（雙胞胎漂移） | 1581 | PARTIAL | CLOSED |
| B-L2 | Low | `ResolveInstanceLookup` 的陣列分支對「boxed enum」誤判；對真正的陣列則永遠到不了（實質 dead code） | 1583 | VERIFIED | CLOSED |
| B-L3 | Low | Dead code / 只寫不讀的狀態 | 1583 | PARTIAL | CLOSED |
| B-L4 | Low | `IsKnownNotArray` 的上限語意與註解相反，而且容器沒有比照 heap-leak 模式 | 1581 | PARTIAL | CLOSED |
| B-L5 | Low | chunk 讀取失敗時只前進 4 KB，會跳過壞頁之前的正常頁 | 1581 | VERIFIED | CLOSED |
| B-L6 | Low | IL2CPP 判斷 enum 只看 parent 的簡單名稱是否為 `"Enum"` | 1557 | PARTIAL | CLOSED |
| B-L7 | Low | IL2CPP instance field xref 的兩個 recall 缺口 | 1562 | PARTIAL | CLOSED |
| B-L8 | Low | 兩個 backend 的實作細節漂移 | 1583 | PARTIAL | CLOSED |
| B-L9 | Low | 方法解析：只取第一個 overload、先 JIT 再判斷是否歧義 | 1584 | PARTIAL | CLOSED |
| B-L10 | Low | `MethodSignatureFormat` 的 humanSuffix 碰撞 | 1584 | VERIFIED | CLOSED |
| B-L11 | Low | 小型邊界問題 | 1584 | VERIFIED | CLOSED |
| B-L12 | Low | 過時 / 錯誤的註解 | 1584 | PARTIAL | CLOSED |
| C-H1 | High | `[ThreadStatic]` 欄位的 offset 以 `SIZE_MAX` 傳到 UI 的 `int` 欄位，整個 `getClassInfo` / `dumpClassInfo` / `searchSymbols` 回應反序列化失敗（待驗證） | 1530 | REGRESSED | CLOSED |
| C-H2 | High | `walkArray` 指定 element class 時，用 `class_value_size` 覆寫了參考型別的 stride，第 1 個以後的元素全部讀錯位址（待驗證） | 1531 | VERIFIED | CLOSED |
| C-H3 | High | IL2CPP `getEnumValues` 的 FieldDefault 解碼和 `il2cppGetMetadataTypeFields` 不一致：在 v24/v27（Unity 2018–2020）的遊戲上，所有 ≤32-bit enum 的值都會解錯 | 1532 | PARTIAL | CLOSED |
| C-M1 | Medium | 長時間執行的 handler 沒有 `ScanCancel::Scope`：既不能取消，又會被其他 client 的 cancel 靜默截斷 | 1553 | VERIFIED | CLOSED |
| C-M2 | Medium | DLL 會送出 `"id": null` 的錯誤 envelope，但 UI 的 `RpcEnvelope.Id` 是不可為 null 的 `int`，錯誤訊息會變成 `JsonException` | 1550 | VERIFIED | CLOSED |
| C-M3 | Medium | `PipeClient` 沒有任何逾時；請求卡住時 `DisconnectAsync` / `DisposeAsync` 也會被 `_gate` 卡住 | 1550 | VERIFIED | CLOSED |
| C-M4 | Medium | Snapshot 的 `walkArrayElementsInline` 對 struct / enum 陣列用 pointer stride 讀取，把資料標成 `ptr`，還可能把 struct 的位元組交給 Layer-B capturer | 1566 | VERIFIED | CLOSED |
| C-M5 | Medium | IL2CPP streaming snapshot：instance 位址在 Begin 擷取、在 Chunk 才解碼，中間沒有重新驗證；decoder 不是 idempotent，而且在全域 mutex 內執行 GC 和 `Sleep(500)` | 1566 | VERIFIED | CLOSED |
| C-M6 | Medium | `searchSymbols` 單一 assembly 模式下 `truncated` 永遠是 false（兩個 backend 都一樣） | 1565 | VERIFIED | CLOSED |
| C-M7 | Medium | 錯誤有兩種管道（envelope `error` 與 result 內的 `"error"` 字串），而部分 UI DTO 沒有 `Error` 欄位，錯誤與截斷狀態會被靜默丟掉 | 1565 | PARTIAL | CLOSED |
| C-M8 | Medium | 數值掃描的值在 UI 端一律是 `double`：64-bit 整數失去精度，小數對整數型別被靜默截斷 | 1565 | REGRESSED | CLOSED |
| C-L1 | Low | Magic string 規則破口（確認 AUDIT 訊號 2）與 dead 常數 | 1580 | VERIFIED | CLOSED |
| C-L2 | Low | `pipe-protocol.md` 與程式碼的覆蓋率落差，以及其他文件 / 註解漂移 | 1580 | VERIFIED | CLOSED |
| C-L3 | Low | 次要的雙胞胎漂移（AUDIT 訊號 1 的實例） | 1579 | VERIFIED | CLOSED |
| C-L4 | Low | `parseAddr` 太寬鬆：接受尾端垃圾字元、在 x86 上靜默截斷、十進位字串會被當成 16 進位 | 1578 | VERIFIED | CLOSED |
| C-L5 | Low | 參數驗證的邊界 | 1578 | PARTIAL | CLOSED |
| C-L6 | Low | Session 管理的語意與資源 | 1579 | VERIFIED | CLOSED |
| C-L7 | Low | 32-bit OOM 閘門與 build id 的小問題 | 1578 | VERIFIED | CLOSED |
| C-L8 | Low | `PipeClient` / `BackendAdapter` 的小問題 | 1579 | VERIFIED | CLOSED |
| D-H1 | High | AOB pattern builder 是 x86-64 解碼器，卻直接套用在 32-bit Mono 遊戲的 JIT 程式碼上，產生錯誤的 pattern | 1537 | PARTIAL | CLOSED |
| D-M1 | Medium | Chain detector 和 RIP xref scan 碰到不可讀的 page 時，會連帶丟掉它前面最多 1 MiB 的可讀程式碼 | 1568 | VERIFIED | CLOSED |
| D-M2 | Medium | `discrete_core.h` 與 Rust `#[repr(C)]` 沒有任何編譯期對照，struct layout 漂移不會被抓到（audit-2026-11-23-plan.md 訊號 1） | 1568 | VERIFIED | CLOSED |
| D-M3 | Medium | v38 / v39 的可變寬度 index 推斷只驗證 TypeDef[0]，method / parameter / image / field 表的 stride 錯了也不會被發現 | 1568 | VERIFIED | CLOSED |
| D-M4 | Medium | Golden-hash 閘門沒有接進 build 或 CI；`cargo test` 也不是在出貨的編譯設定下執行（audit-2026-11-23-plan.md 訊號 3） | 1570 | VERIFIED | CLOSED |
| D-M5 | Medium | `release.yml` 遇到已存在的 release 時，會用 raw commit list 覆蓋維護者改寫過的 notes，並替換已發布 release 的 assets（§7 訊號確認） | 1570 | VERIFIED | CLOSED |
| D-M6 | Medium | `metadata-cli` 的 method → `methodPointers[]` 用「global method index − image.methodStart」定位，而 runtime 用的是 token RID（待驗證） | 1570 | PARTIAL | CLOSED |
| D-M7 | Medium | 出貨 UI 的 NuGet 相依仍有浮動版本，而且沒有 lock file；SDK 也是浮動的（§7 訊號確認） | 1570 | PARTIAL | CLOSED |
| D-L1 | Low | `Cargo.toml` 宣告 `rust-version = "1.85"`，但程式碼用了 Rust 1.88 才穩定的 let-chains | 1574 | VERIFIED | CLOSED |
| D-L2 | Low | 「v16–v39 accepted」的實際語意是「只有 24/27/29/31–39 能解析型別表」；log 訊息誤導，還有 dead 分支（audit-2026-11-23-plan.md 訊號 2） | 1575 | VERIFIED | CLOSED |
| D-L3 | Low | Rust 端大部分配置是 infallible，OOM 時會 abort 整個遊戲；legacy C++ 在這裡會丟 `bad_alloc`，可以被 pipe server 接住 | 1577 | PARTIAL | CLOSED |
| D-L4 | Low | `Parser::Get()` 在 process 生命週期內只載入一次：失敗不重試，成功則常駐整個檔案 | 1575 | VERIFIED | CLOSED |
| D-L5 | Low | `scan_rip` 在 chunk 邊界會重複回報，REX 前綴之後的 6-byte 形式會被歸到前一個 byte（待驗證呼叫端是否去重） | 1577 | PARTIAL | CLOSED |
| D-L6 | Low | Rust 的長時間掃描無法取消 | 1577 | VERIFIED | CLOSED |
| D-L7 | Low | 非建置類 target 也會遞增 build number，`dist\build_number.txt` 和 `dist\` 中的 binary 對不起來 | 1574 | VERIFIED | CLOSED |
| D-L8 | Low | 過時的變數、註解與文件 | 1574 | VERIFIED | CLOSED |
| D-L9 | Low | `release.yml` 的供應鏈與權限強化 | 1577 | VERIFIED | CLOSED |
| D-L10 | Low | `metadata_golden.py --record` 會直接覆蓋既有的 golden entry，不做任何比對 | 1574 | VERIFIED | CLOSED |
| D-L11 | Low | `CodeGenModulesFinder` 的小問題 | 1574 | VERIFIED | CLOSED |
| D-L12 | Low | `FindFieldDefault` / `FindTypeByName` / `FindImageContainingMethod` 每次呼叫都是 O(N) 線性掃描 | 1575 | VERIFIED | CLOSED |
| E-H1 | High | Live CE XML export 在 x86 讀 `List<T>._items` 固定讀 8 bytes，32-bit Mono 遊戲上每個非空的 `List<T>` 都匯出成「walk failed」的空群組 | 1528 | VERIFIED | CLOSED |
| E-H2 | High | Template 模式（Assembly Browser 的預設路徑）把 enum / 自訂 value struct 欄位當成 pointer 解參照，collection 的元素位址也是錯的 | 1538 | PARTIAL | CLOSED |
| E-M1 | Medium | CE XML / CSX exporter 吞掉所有例外（包括取消），按 Cancel 或被新的 export 取代時，會把截斷的表格當成成功結果複製到剪貼簿 | 1545 | VERIFIED | CLOSED |
| E-M2 | Medium | Address Lookup AA 把 `System.String` 欄位當成 inline UTF-16 讀，沒有解參照 | 1546 | VERIFIED | CLOSED |
| E-M3 | Medium | `ce_table_bootstrap.lua` 仍用 `injectDLL(...) == nil` 判斷失敗，與 CLAUDE.md 明列的 CE 回傳慣例相反 | 1546 | VERIFIED | CLOSED |
| E-M4 | Medium | CE Lua bridge 的 pipe RPC 在 CE 主執行緒上無逾時地阻塞讀取 | 1567 | VERIFIED | CLOSED |
| E-M5 | Medium | DLL-free 的 signature-match 註冊不檢查參數順序與個數，而且在 Mono 上可能永遠比對不到 primitive 參數（後者待驗證） | 1548 | PARTIAL | CLOSED |
| E-M6 | Medium | Assembly Browser 切換 class 後沒有清掉 `_currentChain`，載入完成前或載入失敗時，export 輸出的是上一個 class | 1545 | VERIFIED | CLOSED |
| E-M7 | Medium | SDK header 的 struct 內容與它自己的 offset 註解不一致，無法直接拿來存取記憶體 | 1547 | VERIFIED | CLOSED |
| E-L1 | Low | `AobAaScriptGenerator` 的 `[DISABLE] {$lua}` 沒有重設 `_G.DISCRETE_HAD_ERROR` | 1571 | VERIFIED | CLOSED |
| E-L2 | Low | 產生的 AA 在前置條件失敗時用 `print + return`，CE 仍會把該項目勾成「已啟用」 | 1571 | VERIFIED | CLOSED |
| E-L3 | Low | `CallMethodAaScriptGenerator` 的參數字面值邊界 | 1571 | PARTIAL | CLOSED |
| E-L4 | Low | x86 目標上多處仍寫死 8-byte pointer | 1547 | PARTIAL | CLOSED |
| E-L5 | Low | CE 匯出的 `VariableType` / `Vartype` 用了 CE 不認得的 `12 Bytes` / `16 Bytes` / `24 Bytes`（待驗證） | 1573 | PARTIAL | CLOSED |
| E-L6 | Low | XML 跳脫沒有過濾 XML 1.0 不允許的控制字元 | 1571 | PARTIAL | CLOSED |
| E-L7 | Low | Lua bridge 內嵌的 JSON 編解碼不完整 | 1573 | REGRESSED | CLOSED |
| E-L8 | Low | 錯誤只在 DEBUG 時才輸出，違反 lua-logging「錯誤一律輸出」的規則 | 1571 | PARTIAL | CLOSED |
| E-L9 | Low | `ce_table_bootstrap.lua` 的 lua-logging 細節 | 1546 | VERIFIED | CLOSED |
| E-L10 | Low | Backend-agnostic 規則的破口（audit-2026-11-23-plan.md 訊號 1） | 1573 | VERIFIED | CLOSED |
| E-L11 | Low | 早期版本遺留的 dead code 與過時註解 | 1573 | VERIFIED | CLOSED |

## Residual and new issues

複檢發現的殘留與新問題；`From` 是它所屬的原始發現，`NEW` 表示稽核沒有列過。

| ID | From | Severity | Issue | Status | Where / why |
|---|---|---|---|---|---|
| A-R1 | A-M3, A-L6 | High | acceptor 自行停止後再 `Start()`，對 joinable 的 `std::thread` 賦值 → `std::terminate` | FIXED | build 1592 |
| A-R2 | A-M3, A-L6 | Medium | FIRST_PIPE_INSTANCE 衝突後 pipe server 永久停擺，不重試 | FIXED | build 1592 |
| A-R3 | NEW | Medium | `ServeClient` 的 `monitor` thread 沒有 RAII，例外離開即 `std::terminate`（同 B-R16、C-R11） | FIXED | build 1592 |
| A-R4 | NEW | Medium | 行程結束時 static `g_worker` 解構 → fast-fail 0xC0000409 | FIXED | build 1592 |
| A-R5 | A-M6, A-L14 | Medium | runtime 呼叫 shim 也換成只攔記憶體錯誤的 SEH filter，整數除零／illegal instruction／C++ 例外會殺掉遊戲 | FIXED | build 1592 |
| A-R6 | A-M6 | Low | 掃描 worker 的 `bad_alloc` 仍靜默截斷結果 | FIXED | build 1592 |
| A-R7 | A-M1 | Low | 兩個 client 都在掃描時，一個斷線會取消另一個（同 C-R10） | FIXED | build 1592 |
| A-R8 | A-L5 | Low | `-32600 request too large` 的回應通常送不到 client | FIXED | build 1592 |
| A-R9 | A-M5 | Low | proxy loader thread／ntdll callback 留在沒有 pin 住的 proxy；每次 DLL load 都做檔案 I/O | FIXED | build 1592 |
| A-R10 | A-M6 | Low | 掃描器會掃到自己的 64 KB 複製視窗 | FIXED | build 1592 |
| A-R11 | A-L10 | Low | winmm proxy 缺少 RtMidi 等使用者需要的 export | FIXED | build 1592 |
| A-R12 | A-L8 | Low | 注入成功判定接受任何同檔名的 module | FIXED | build 1592 |
| A-R13 | A-L17 | Low | proxy 安裝的 rollback 缺口與 `.discrete.bak`／`.tmp` 殘留 | FIXED | build 1592 |
| A-R14 | NEW | Low | pipe 名稱被別的遊戲佔用時，`unity_dump.lua` 仍印 "Pipe ready" | FIXED | build 1593 |
| A-R15 | NEW | Low | Mono `FindAllInstances`／`ReverseLookupIndex` 的候選 vtable 存在 heap vector，會被同一次走訪掃到 | FIXED | build 1593 |
| A-R16 | NEW | Medium | 合併時 8 個 runtime shim 又換回只攔記憶體錯誤的 filter（A-R5 重開） | FIXED | dev-log AUDIT-REVIEW |
| A-R17 | NEW | Low | 兩個 static map 在行程結束時釋放到 OwnMemory arena，可能等到已被終止 thread 的鎖 | FIXED | dev-log AUDIT-REVIEW |
| A-R18 | NEW | Low | pipe slot 全滿時的重試最長 2 s，可能吃掉 cancel 連線的逾時 | FIXED | dev-log AUDIT-REVIEW |
| A-R19 | NEW | Low | `unity_dump.lua` 把「server 沒啟動」也說成 pipe 名稱衝突 | FIXED | build 1594 |
| B-R1 | B-M9 | High | IL2CPP field xref 丟掉 chained `.pdata` fragment 裡的所有命中（實測佔程式碼 3.5–24%） | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R2 | B-M8 | High | Mono `findFieldReferences` 對每個 MemberRef 呼叫會 assert 的 `mono_field_from_token`，可能 abort 遊戲 | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R3 | B-M4 | Medium | vtable 建立前 `[ThreadStatic]` 欄位未被識別，回傳 ok 與錯誤位址 | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R4 | B-H2, B-L12 | Medium | generic instance／array 仍不在 snapshot 與 IL2CPP bulk walk 中 | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R5 | B-L9 | Medium | open-generic method guard 在 Unity Mono 上綁不到（應為 `unity_mono_method_is_generic`） | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R6 | B-M6 | Medium | runtime-poisoned 閘門沒有涵蓋所有重型 RPC | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R7 | B-L4, B-H2 | Medium | IL2CPP `WhatIsAtAcceptingArrays` 失去成本上限，每次呼叫複製 class set | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R8 | B-M1 | Low | Mono `Nullable<T>` 與 `T*` 參數的傳遞方式錯誤 | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R9 | B-M10 | Low | IL2CPP heap sweep helper 仍是 `noexcept`，會 `std::terminate` | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R10 | B-M6, B-M11 | Low | Mono region sweep 遇壞頁時丟掉前面最多 64 KB 與其後整個 region | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R11 | B-L7, B-M8 | Low | field xref 有靜默漏報而沒有 note | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R12 | B-H2, B-M5 | Low | dynamic klass 驗證拒絕超過 63 bytes 的名稱 | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R13 | B-L1 | Low | klass offset 校正又是 `call_once`，而且非原子發布 | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R14 | B-L6 | Low | `getEnumValues` 仍只看 parent 簡單名稱 | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R15 | B-L8 | Low | 仍有未經 SEH 的 runtime accessor | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R16 | NEW | Medium | （與 A-R3 同一問題，由 B 區塊獨立發現） | FIXED | build 1592 |
| B-R17 | B-L3, B-L12 | Low | dead code（`ContainsKlass`、`ContainsVtable`、`SehGetVtable`、未用的 string binding）與過時註解 | FIXED | dev-log AUDIT-RESIDUAL-B |
| B-R18 | B-L8 | Low | `ExportAPI.cpp` 仍有未經 SEH 的 `class_vtable`／`class_is_valuetype`／`class_get_name` | FIXED | build 1593 |
| B-R19 | NEW | Low | Mono `FindAllInstances` OOM 時可能讀到 `slots` 之後一格 | FIXED | dev-log AUDIT-REVIEW |
| B-R20 | NEW | Low | IL2CPP generic class 上限把沒有 instance 的 klass 也算進去 | FIXED | dev-log AUDIT-REVIEW |
| C-R1 | C-H1 | High | snapshot 的 `SnapshotFieldEntry.Offset` 仍是 `ulong`，遇到 `[ThreadStatic]`（-1）整個 snapshot 失敗 | FIXED | dev-log AUDIT-RESIDUAL-C |
| C-R2 | C-H3 | High | v29+ FieldDefault 的 I1/U1/I2/U2/U4/負 I4 解碼全錯，測試鎖住錯誤值 | FIXED | dev-log AUDIT-RESIDUAL-C |
| C-R3 | C-M8 | High | Group scan 用預設資料型別（aggregateNoByte／aggregateAll）一律失敗 | FIXED | dev-log AUDIT-RESIDUAL-C |
| C-R4 | C-M7 | Low | UI 仍忽略 `GetAssembliesResult.Error` 與 per-class `Truncated` | FIXED | dev-log AUDIT-RESIDUAL-C |
| C-R5 | C-L5 | Low | callMethod `char` 截斷、scanFieldValue 字串 limit 重設、walkArray stride 夾到 4096 | FIXED | dev-log AUDIT-RESIDUAL-C |
| C-R6 | C-M8 | Low | setInstanceField／fieldFilter 仍有失真或未定義的數值轉換 | FIXED | dev-log AUDIT-RESIDUAL-C |
| C-R7 | C-L3 | Low | class-scoped `scanFieldValue` 沒有套用 instance set 對齊 | FIXED | dev-log AUDIT-RESIDUAL-C |
| C-R8 | C-L6 | Low | 5 分鐘 idle 過期現在也作用在 refine／view | FIXED | dev-log AUDIT-RESIDUAL-C |
| C-R9 | C-L2 | Low | `pipe-protocol.md` 數節仍與程式碼不符 | FIXED | dev-log AUDIT-RESIDUAL-C |
| C-R10 | C-M1 | Low | `cancelScan` 仍是 process-global（同 A-R7） | FIXED | build 1592 |
| C-R11 | NEW | Low | （與 A-R3 同一問題，由 C 區塊獨立發現） | FIXED | build 1592 |
| D-R1 | D-H1 | Medium | 32-bit AOB：絕對位址 imm32 仍是 literal | FIXED | build 1591 |
| D-R2 | D-M6, D-M4 | Medium | `metadata_golden.json` 沒有隨 D-M6 rebaseline，golden 閘門在有 fixture 的機器上失敗 | FIXED | build 1591 |
| D-R3 | D-M7 | Medium | SDK patch 浮動 + lock file 含 SDK 隱含套件，之後會讓 CI locked restore 失敗 | FIXED | build 1591 |
| D-R4 | D-L3 | Low | Rust 的 truncated 旗標沒有任何呼叫端；仍有 infallible 配置與永久快取的截斷結果 | FIXED | build 1591 |
| D-R5 | D-L4 | Low | `Parser::Get()` 對永久性失敗無節流重試 | FIXED | build 1591 |
| D-R6 | D-M4 | Low | `build test` 用過期的 harness 執行檔跑 golden | FIXED | build 1591 |
| D-R7 | D-M3 | Low | metadata-cli 不顯示 tablesDegraded | FIXED | build 1591 |
| D-R8 | D-L5 | Low | `0x40..0x4F` 後的 6-byte RIP 形式仍回報 ip-1 | FIXED | build 1591 |
| D-R9 | D-L8 | Low | 修正後留下的過時註解 | FIXED | build 1591 |
| D-R10 | D-L7 | Low | 非建置 target 仍會改寫 `dist\build_number.txt` | FIXED | build 1591 |
| D-R11 | NEW | Low | 註解閘門會掃到被 git 忽略的 vendored 原始碼；git 失敗時誤判通過 | FIXED | build 1594 |
| E-R1 | E-H2 | Medium | template CE XML／CSX 仍把 engine／BCL 的 enum 與 struct 當 pointer | FIXED | dev-log AUDIT-RESIDUAL-E |
| E-R2 | E-H2 | Low | inline struct stride 用 nested struct 的 size 當 alignment | FIXED | dev-log AUDIT-RESIDUAL-E |
| E-R3 | E-L8 | Low | `Discrete_Shutdown` 逾時仍回報成功（`callDLL` void 先於 nil 檢查） | FIXED | dev-log AUDIT-RESIDUAL-E |
| E-R4 | E-L7, E-L3 | Low | NaN／Infinity 參數現在會以 0.0 呼叫方法 | FIXED | dev-log AUDIT-RESIDUAL-E |
| E-R5 | E-L5, E-L4 | Low | live CE XML 三處 leaf 沒有 byteLength／pointer size | FIXED | dev-log AUDIT-RESIDUAL-E |
| E-R6 | E-M5 | Low | Mono 上 generic 參數型別比對不到 | FIXED | dev-log AUDIT-RESIDUAL-E |
| E-R7 | E-L8, E-M5 | Low | 同簽章的 generic sibling 讓註冊 AA 失敗 | FIXED | dev-log AUDIT-RESIDUAL-E |
| E-R8 | E-L6 | Low | name-map XML 註解未過濾 | FIXED | dev-log AUDIT-RESIDUAL-E |
| E-R9 | E-M4 | Low | `unity_symbols` 每次 RPC 至少 20 ms | FIXED | dev-log AUDIT-RESIDUAL-E |
| E-R10 | E-L3, E-L7 | Low | 64-bit 整數與 double 字面值失去精度 | FIXED | dev-log AUDIT-RESIDUAL-E |
| E-R11 | NEW | Low | live metadata fill 沒有扣掉 inline struct 的 boxed header | FIXED | dev-log AUDIT-RESIDUAL-E |
| E-R12 | E-L2 | Low | 產生的 AA 忽略註冊結果 | FIXED | dev-log AUDIT-RESIDUAL-E |
| E-R13 | E-M1 | Low | 匯出途中遊戲結束仍回報「已複製」截斷的表格 | FIXED | dev-log AUDIT-RESIDUAL-E |
| E-R14 | NEW | Low | 含 enum 參數的方法「Send to CE」一律失敗 | FIXED | dev-log AUDIT-RESIDUAL-E |
| E-R15 | E-H2 | Low | x86 上 8-byte 純量的對齊被夾成 4，template 匯出的 stride 錯誤 | FIXED | build 1594 |
| E-R16 | NEW | Low | 縮寫命名的 BCL enum（`IPStatus`）被當成 interface | FIXED | build 1594 |

## Waiting for a live check

程式碼已確認，但需要實機（或目前沒有的檔案）才能證明的項目；不影響上面的 State。依遊戲種類排好的清單在
[plan.md](plan.md#待實機驗證)（LIVE-7、18、22、27、31、35、39、40，TEST-7、9）；驗完時兩邊都更新。

| Finding | Check | State |
|---|---|---|
| `A-H1` | 對已注入的遊戲 FreeLibrary | 2027-01-02 實機通過（Ara Fell、Silksong；模組依設計留在記憶體） |
| `A-M2` | pipelined request 走真正的 kernel pipe | 2027-01-02 實機通過 |
| `A-M5` | 有 resolution dialog（>5 s）的舊版 Unity | 未實機 |
| `A-M7` | x86 Mono 上 `Discrete_Shutdown` 的時間 | 2027-01-02 實機通過：0.27 s |
| `B-H1` | x86 object header `% 8 == 4` | 兩種結果程式碼都正確；Ara Fell 的物件都對齊到 8，沒遇過 `% 8 == 4` |
| `B-M2` | 兩個 string 參數的 callMethod 壓力 | 2027-01-02 實機通過 |
| `B-M5` | 非 ASCII 類別名稱 | 單元測試；七款遊戲都沒有這種類別 |
| `B-M8` | Mono generic static 的 field xref | 2027-01-02 實機通過 |
| `B-M9` | IL2CPP 跨 assembly static 的 field xref | 2027-01-02 實機通過（v24/29/31/39）；轉送的 assembly 名稱未驗（LIVE-35） |
| `B-L9` | legacy `mono.dll` 的 open generic | 未實機 |
| `C-H2` | `UserClass[]` walkArray 對照 CE | 2027-01-02 對照記憶體相同；沒有開 CE 比對 |
| `C-M1` | findInstances 進行中取消 | 2027-01-02 實機通過 |
| `C-M5` | snapshot Begin 與 Chunk 之間失效的 instance | 2027-01-02 實機通過 |
| `D-H1` | 32-bit Mono AOB 在重開後重掃 | 2027-01-02 實機通過：40 個方法全部找到 |
| `D-M3` | v38 檔案（列數 255/256、65535/65536） | 沒有 v38 檔案 |
| `E-H1` | x86 Mono `List<T>` 的 CE XML | 2027-01-02 實機通過 |
| `E-M4` | 遊戲暫停時的 main-thread call | 2027-01-02 實機通過 |
| `E-M5` | Mono 簽章字串的實際格式 | 未實機 |
| `E-L5` | CE 載入含 Vector3 的 template `.CT` | 未實機 |
| `A-R1 / A-R2 / A-R14` | 兩個遊戲同時開：第二個在第一個關閉後接手 pipe，`unity_dump.lua` 說明衝突 | 2027-01-02 實機通過；以系統管理員執行的遊戲未驗（LIVE-18） |
| `A-R4` | 遊戲正常結束的 exit code 不是 0xC0000409 | 2027-01-02 實機通過：7 款都是 0 |
| `A-R5` | callMethod 除以零：回報例外，遊戲不崩 | 2027-01-02 實機通過 |
| `A-R11` | 裝 winmm proxy 的 x86 遊戲（pre-CRT 呼叫；本機沒有 32-bit 直譯器） | 未實機 |
| `A-R15` | OwnMemory：假 instance 消失、32-bit 遊戲的記憶體用量 | 2027-01-02 實機通過 |
| `B-R1 / D-R8` | IL2CPP field xref 的命中與 hitAddress | 2027-01-02 實機通過：四個版本的命中都解得出該欄位 |
| `B-R4` | snapshot 的 generic 列：內容、雜訊、額外掃描成本 | 2027-01-02 實機通過 |
| `B-R8` | Mono `int?`／`byte*` 參數 | 2027-01-02 實機通過 |
| `C-R1 / C-R2` | 含 `[ThreadStatic]` 的 snapshot、v29+ 的 byte／負值 enum | 2027-01-02 實機通過 |
| `D-R1` | 32-bit Mono AOB 重開後仍找得到 | 2027-01-02 實機通過 |
| `E-R4 / E-R6 / E-R7 / E-R12` | CE 內：NaN 參數、generic 參數註冊、失敗的註冊 AA 不打勾 | 未實機 |
| `E-R15` | x86 `struct { long; int; }[]` 的 template 匯出位址 | 未實機 |
