# Discrete — Development Plan

> **單一窗口**：build 狀態、待辦、文件整理紀錄、phase 一覽。出貨了什麼、為什麼，寫在 [dev-log.md](dev-log.md)。
>
> 找待辦只看本檔的 [Open Backlog / TODO](#open-backlog--todo)。其他文件不必重掃，見 [文件整理紀錄](#文件整理紀錄)。

## Current state

| 項目 | 值 |
|---|---|
| **Current build** | **#1647**（2027-01-01，publish 模式，修舊程式碼的 31 個 bug，`[OLD-CODE-BUGS-2027-01-01]`）；已發佈 release **v1640**（2026-12-24）|
| **Current phase** | 2026-11-23 稽核全數結案（118 筆 + 複檢殘留），狀態看 [control table](audit-2026-11-23-control.md)。目前沒有進行中的 phase。|
| **Toolchain** | Python 一律走 uv（`uv run python …`）；Lua 測試跑 CE 自己的 5.3 VM；Avalonia 12.2.2（SkiaSharp 3.119.4 / HarfBuzzSharp 8.3.1.3 / MicroCom 0.11.7）；xunit.v3 4.0.4 |
| **Branches** | `dev` |
| **Tests** | C# 2474、Rust 128（x64）/ 129（x86）、C++ 3107 / 3091、CE Lua 87 + 524、golden 2076 + 41、metadata-cli 型別名稱 38（遊戲檔只從 private repo 讀）|
| **Mid-flight** | 無 |

**Last updated**: 2027-01-01

---

## Open Backlog / TODO

> 這是**唯一**的待辦清單。每一項有固定編號，細節用連結指過去。
>
> - **新增**：取該類的下一號，寫一列（做什麼、怎樣算完成、細節在哪）。其他文件要提到未完成的事，就寫編號。
> - **完成或決定不做**：刪掉那一列，結果寫進 [dev-log.md](dev-log.md)（決定不做的移到 [決定不做](#決定不做)）。號碼不重複使用。
> - **下一號**：BUG-85、TEST-11、LIVE-49、WORK-23、IDEA-18。
>
> 「細節」欄：`[TAG]` 到 [dev-log.md](dev-log.md) 搜尋；「舊清單」是
> [archive/plan-backlog-until-2026-12-29.md](archive/plan-backlog-until-2026-12-29.md)，有完整步驟與背景；
> `A-…`～`E-…` 是 [control table](audit-2026-11-23-control.md#waiting-for-a-live-check) 的編號。

### 已知問題

| ID | 問題 | 細節 |
|---|---|---|
| BUG-2 | 遊戲已因失焦暫停時才開 Keep Foreground，要先切回遊戲一次才會繼續跑。**修正已進 #1646，等 LIVE-43 確認後結案** | `[BUG-FIXES-2026-12-29]` |
| BUG-6 | 舊 `mono.dll` 的 class library 若被 strip 掉 `GetFunctionPointer`，取方法位址仍可能讓遊戲關閉（log 警告一次）。還沒遇過這種遊戲。完整的修法會讓這種遊戲拿不到任何方法位址，也不能用 callMethod，所以等維護者決定或真的遇到 | `[MONO-COMPILE-GUARD-2026-12-23]` |
| BUG-11 | 擷取還在跑、還沒有完成的未存檔 snapshot 時關閉程式，那次擷取直接結束，不會先問。要先決定：等它跑完，還是取消 | `[BUG-FIXES-2026-12-29]` |
| BUG-12 | 修 31 項時看到、沒有動的小問題：Value Search「Current Value」與 snapshot diff 的 Old / New / 差值用文字排序（100 在 9 前面）；snapshot diff 的數值範圍與 value locator 的差值模式還沒有照 float 比；載入新類別時 Pivot 的 value 欄位留著上一個類別的；Scene 搜尋沒有 Cancel；IL2CPP 2018.1 同名的巢狀類別只列出一個 | `[OLD-CODE-BUGS-2027-01-01]` |

### 舊程式碼掃描的低度問題

2027-01-01 掃描確認、還沒修的 72 項，分兩批修。每一項的情境、依據與修法在
[archive/old-code-scan-2027-01-01.md](archive/old-code-scan-2027-01-01.md)，用同一個編號找。

**第 1 批：UI — Teleport 與書籤**

| ID | 問題 |
|---|---|
| BUG-13 | 動作後重讀位置失敗，會蓋掉動作本身的錯誤（包含「角色可能卡住」的警告） |
| BUG-14 | 書籤檔讀取失敗後再加書籤，會蓋掉原檔，舊書籤全部遺失 |
| BUG-15 | 標籤以 `#` 開頭的書籤，下次載入時消失 |
| BUG-16 | 設定熱鍵時按下已註冊的組合，會執行它的動作，而不是被記錄 |
| BUG-17 | 「Building the object pool...」在取樣失敗後一直留著 |
| BUG-18 | 讀位置失敗一次，Driver 那行就不再出現 |
| BUG-19 | Auto-detect 把有 2–4 個 instance 的類別評為 High |
| BUG-20 | 第一次註冊失敗的熱鍵，不能用同一組合重試 |
| BUG-21 | 熱鍵檔讀取失敗被當成全部清空，下次設定會蓋掉原本的熱鍵 |

**第 1 批：UI — Inspector、欄位視窗、Browser、匯出**

| ID | 問題 |
|---|---|
| BUG-22 | Field across instances：Vector3 / Quaternion / Color / Rect 的 Value 欄空白 |
| BUG-23 | float / double 是 NaN 或 Infinity 時顯示空白，Write value 預填 0 |
| BUG-24 | 整數欄位輸入小數，不提示就截斷 |
| BUG-25 | 關閉 Field references / Field across instances 視窗後，掃描還在跑並占住 bulk pipe |
| BUG-26 | Field references：`[ThreadStatic]` 欄位的 offset 顯示成 `+0xFFFFFFFFFFFFFFFF` |
| BUG-47 | Inspector 的排序在每次 re-walk 後消失，再點標題時方向相反 |
| BUG-48 | Inspector 與 Value Search 的數值用文字排序 |
| BUG-49 | walk 進行中展開或收合的列，walk 完成後被還原 |
| BUG-50 | Auto-refresh 在下一次更新時就清掉錯誤訊息 |
| BUG-51 | Filter builder 在 walk 之後換成另一個同名欄位 |
| BUG-52 | Filter builder 拒絕大於 Int64.MaxValue 的 UInt64 |
| BUG-53 | 展開失敗的列被當成已載入，不再重試 |
| BUG-54 | Symbol Finder 的 Search 在重新整理 assembly 清單後一直是灰色 |
| BUG-55 | 在 Browser 的篩選框打字，會取消目前的選取並清空內容 |
| BUG-56 | 較新的 assembly 還在載入時，進度列先消失 |
| BUG-57 | Method overloads 搜尋失敗後仍顯示「Searching overloads...」 |
| BUG-58 | 同一物件的兩個 Address Lookup 記錄共用一個 CE symbol，取消一個會弄壞另一個 |
| BUG-59 | IDA `.idc`：類別或 namespace 名稱含控制字元時，整份 script 無法執行 |

**第 1 批：UI — Snapshot**

| ID | 問題 |
|---|---|
| BUG-27 | 空字串顯示成指標，兩個空字串被當成不同 |
| BUG-28 | Assembly scope 用空白切開，名稱含空白的 assembly 擷取不到東西 |
| BUG-29 | Array cap 填 0，實際擷取 256 個元素 |
| BUG-30 | 「陣列元素欄位已由 DLL 關閉」的提示還沒看到就被蓋掉 |
| BUG-31 | 擷取途中改標籤，清單與資料庫不一致 |
| BUG-32 | Snapshot group scan 的 Run 在其他 bulk 工作結束後仍是灰色 |
| BUG-33 | 大於 2^53 的 64-bit 整數有變化時，差值顯示 0，並歸到 Other changed |
| BUG-34 | 改設定而清掉 snapshot 後，狀態列的資料庫大小沒有更新 |
| BUG-35 | Snapshot 卸載後，記憶體總量不下降 |
| BUG-36 | 換資料庫後，欄位統計、篩選結果與 cross-session 橫幅還留著 |
| BUG-37 | Snapshot 載入後，狀態仍是「saved (load on diff)」 |

**第 1 批：UI — Pivot、SPC、評分、Value Search**

| ID | 問題 |
|---|---|
| BUG-38 | Auto-hide engine noise 會藏掉遊戲自己的 `System*`、`Mono*`、`Spine*` 類別 |
| BUG-39 | 載入另一個類別後，Pivot 還留著上一個類別的欄位與建議 key |
| BUG-40 | 關鍵字評分不拆巢狀類別名稱，巢狀類別拿不到加分 |
| BUG-41 | SPC Range / Delta range 有一端無法解析時，直接忽略那一端 |
| BUG-42 | Browse classes 把 inline struct 欄位算成 null |
| BUG-43 | SPC group 的大型 64-bit 整數顯示成四捨五入的值 |
| BUG-44 | Array pivot 沒有結果時，一律叫使用者重新擷取 |
| BUG-45 | Value Search aggregate：值放不下的寬度只是隱藏，已排除的候選之後會回來 |
| BUG-46 | 掃描進行中改 type / scan / refine 選單，會改到正在跑的掃描 |

**第 2 批：DLL、Lua、工具 — DLL**

| ID | 問題 |
|---|---|
| BUG-60 | Dictionary 的 key 是 struct 時，顯示編號或假的指標 |
| BUG-61 | 欄位存的是 Dictionary 的子類別時，顯示「unsupported dict layout」 |
| BUG-62 | Snapshot 額度用完的那個類別只擷取一部分，卻沒有 `truncated` |
| BUG-63 | 命中 struct 陣列元素時，不再寫出成員名稱（只有 `[3]`） |
| BUG-64 | Instance field xref：相同方法共用位址時，會解碼到下一個方法 |
| BUG-65 | Class reference diagnostic 清單被截斷時，`heapCapHit` 仍是 false |
| BUG-66 | callMethod：回傳 null 的 string 變成文字 `0x0000000000000000` |
| BUG-67 | callMethod：超過 65536 字元或讀不到的字串，回傳空字串且 `ok:true` |
| BUG-68 | callMethod：回傳 Infinity / NaN 時顯示 null |
| BUG-69 | Mono：遊戲更新後 `game_build_id` 不變，cross-build 警告不會出現 |

**第 2 批：DLL、Lua、工具 — CE Lua**

| ID | 問題 |
|---|---|
| BUG-78 | `registerMethodOverloads`：humanSuffix 相同的 overload 互相覆蓋 |
| BUG-79 | JIT 失敗（位址 nil）時先註冊沒有位址的 symbol，再丟出格式錯誤 |
| BUG-80 | pipe 層級的錯誤顯示成 `table: 0x...` |

**第 2 批：DLL、Lua、工具 — metadata-cli、建置與部署**

| ID | 問題 |
|---|---|
| BUG-70 | `Inject-Dll.ps1`：沒有 x64 DLL 時直接失敗，32-bit 目標也不能注入 |
| BUG-71 | `build.cmd /?` 認不出來；接在其他參數後面會直接開始建置 |
| BUG-72 | `_Data` 路徑結尾有反斜線或是 `.` 時，找不到 `GameAssembly.dll` |
| BUG-73 | `Capture-DotnetDump`：最大型別清單漏掉 1,000 個以上 instance 的型別 |
| BUG-74 | `build il2cpp` 也會建置 x86 的 Mono DLL |
| BUG-75 | 離線 symbol 的 label 在不同 assembly 之間會重複 |
| BUG-76 | `build.cmd` 每次都印出半段「No arguments」提示 |
| BUG-77 | Steam library 超過 256 個資料夾時，漏掉沒有 manifest 的遊戲 |
| BUG-81 | `Install-CEScripts`：提權重新啟動時，script 路徑沒有加引號 |
| BUG-82 | `Install-CEScripts`：提權後的複製失敗，仍回報成功 |
| BUG-83 | `Install-CEScripts`：按 Enter 不會關閉提權視窗，部署一直等待 |
| BUG-84 | `Install-CEScripts`：沒有部署 32-bit 的 Mono DLL |

### 測試缺口

| ID | 缺什麼 | 細節 |
|---|---|---|
| TEST-1 | `ExportAPI.cpp` 的 handler 沒有單元測試（測試 host 不編譯它）| `[LOW-FINDINGS-2026-12-24]`、`[OWN-HITS-2026-12-24]` |
| TEST-2 | `MainWindowViewModel`：斷線時清空各分頁、Scene 分頁的接線、Export Symbols 送出的請求、C-R4 的兩個檢查 | `[UI-STATE-2026-12-24]`、`[ONE-ENGINE-DLL-2026-12-24]`、`[SYMBOL-METHODS-ONLY-2026-12-25]`、`[AUDIT-RESIDUAL-C-2026-11-29]` |
| TEST-3 | 串流擷取途中 snapshot 資料庫被換掉；IL2CPP 的 `layout_open` | `[TARGET-AND-FIELDS-2026-12-24]` |
| TEST-4 | enum 陣列的 Find 項目 | `[FIND-SKIP-FLAT-2026-12-13]` |
| TEST-5 | 在真的 runtime 上擷取 Dictionary | `[COUNT-RECORDS-2026-12-13]`、`[GCHANDLE-V2-2026-12-13]` |
| TEST-6 | metadata 的 golden 缺 v24.1、v27（Townscaper、廖添丁）、v35–37。五個 Steam library 都沒有這些版本（2026-12-29 掃過）；裝到時用 `golden_samples.py add` 收進 private repo 再錄 | [rust-core.md](rust-core.md) R1 gate；舊清單「Rust core」 |
| TEST-7 | v38 的 metadata 檔（列數 255 / 256、65535 / 65536）：沒有檔案 | `D-M3` |
| TEST-8 | 被混淆或部分 strip 的遊戲（Beebyte、Eazfuscator）：確認警告橫幅與 `getMetadataStats` 的 `partial_strip` | [test-matrix.md](test-matrix.md#phase-coverage-gaps) |
| TEST-9 | x86 的 proxy pre-CRT 測試：本機沒有 32-bit Python 直譯器 | [proxy-dlls.md](proxy-dlls.md)；`A-R11` |
| TEST-10 | 各版本 metadata 的公開 fixture：遊戲檔不能 commit，要另外合成 | [CONTRIBUTING.md](../CONTRIBUTING.md#what-we-dont-have-yet) |

### 待實機驗證

不擋任何工作。依需要的環境分組，開著那種遊戲時一次做完一組。

**Cheat Engine + AOBMaker**（LIVE-1 需要 app 與 plugin 都是 v20261227；本機裝的是 build 190）

| ID | 驗什麼 | 細節 |
|---|---|---|
| LIVE-1 | Send to CE：enum 有下拉選單、字串列鎖住、顏色還在。只更新 app 時，狀態列說 plugin 太舊。Address Lookup 第二次送出用同一個資料夾 | 舊清單第一項；`[AOBMAKER-V20261227-2026-12-28]` |
| LIVE-2 | CE XML 的 Find：對話框、選到的列保持選取並捲到、清單在遊戲裡變長後仍找得到、大集合的搜尋時間 | 舊清單第一項 ④；`[FIND-ENTRY-2026-12-13]` |
| LIVE-3 | 貼進 CE 的記錄：補齊格數的陣列與字典、`_size` / `_count` / 陣列長度、合併的字串、struct 成員名稱；對照 CE 的 Dictionary（整個 instance 的 Copy CE XML）| `[ARRAY-LENGTH-2026-12-13]`、`[COLLAPSE-STRINGS-2026-12-13]`、`[COUNT-RECORDS-2026-12-13]`、`[PAD-POWER-OF-TWO-2026-12-13]`、`[INSTANCE-CLASS-CHECK-2026-12-13]` |
| LIVE-4 | 從 app 推送之後 CE 視窗的提示；Copy 與 CE 動作的訊息 | `[COPY-CE-ACTIONS-2026-12-13]` |
| LIVE-5 | `Copy: aobscan` 在 app 連線時產生唯一的 AOB，含 `injectionOffset > 0`；app 沒開時改用一般模式 | 舊清單「CE bridge / AOBMaker line」 |
| LIVE-6 | 多個 overload 的方法：AA script 產生，以及 CE Lua 的 `registerMethodOverloads` | [test-matrix.md](test-matrix.md#phase-coverage-gaps) |
| LIVE-7 | CE 內：NaN 參數、generic 參數的註冊、註冊失敗的 AA 不打勾、含 Vector3 的 template `.CT`、Mono 簽章字串的格式 | `E-R4` `E-R6` `E-R7` `E-R12` `E-L5` `E-M5` |
| LIVE-8 | `unity_invoke.lua` 在 Mono 遊戲；`unity_symbols.lua` 在 Unity 6 的 Mono（Silksong）| [test-matrix.md](test-matrix.md#phase-coverage-gaps) |
| LIVE-46 | 「Copy CE field (relative root)」：陣列、`List<T>`、字典的元素貼到原本的群組下，位址正確；Send to CE 的呼叫在 main thread 執行；`registerClassSymbols` 的每個 overload 各有符號 | `[OLD-CODE-BUGS-2027-01-01]` |

**任何遊戲（Mono 或 IL2CPP）**

| ID | 驗什麼 | 細節 |
|---|---|---|
| LIVE-9 | 錯的參數與換遊戲：Inspector 的 base address、static 欄位點名、Recall 書籤、`List<T>` 展開、Call method 的 enum 清單、`settings.json` 被占用（② ～ ⑦ 的剩餘部分）| 舊清單「錯的參數與換遊戲會明說」；`[CALL-ARGS-AND-GAME-CHANGE-2026-12-24]` |
| LIVE-10 | 關掉遊戲後連到另一款：Scene、Teleport、重力、未存檔的 snapshot、取消擷取、SPC 全用 Any | 舊清單「換遊戲後的 UI 狀態」；`[UI-STATE-2026-12-24]` |
| LIVE-11 | 之後才載入的 assembly 查得到；static enum 是數字；Limit 欄位；關閉遊戲後各分頁清空；兩個遊戲時腳本要求指定 PID | 舊清單「低度問題收尾」①③④⑤；`[LOW-FINDINGS-2026-12-24]` |
| LIVE-12 | Find 進行中換類別；Find by value 找 struct 內的整數；巢狀類別的 `.csx` 與結構 XML；Detect by movement；舊 `mono.dll` | 舊清單「Inspector 換目標、snapshot 查詢與巢狀匯出」；`[TARGET-AND-FIELDS-2026-12-24]` |
| LIVE-13 | 群組掃描：負數、`rawTotal=` 不會越掃越大；數值掃描取消後繼續 Next Scan；展開 `Vector3[]` / `Color[]` / enum 陣列；繼承來的方法位址 | 舊清單「不再靜默漏掉」②③④⑤、「數值掃描不再找到自己」；`[SILENT-RESULTS-2026-12-24]` |
| LIVE-14 | Teleport：Refresh、Save / Recall、Undo、貼上座標、Forward / Back、遊戲聚焦時的熱鍵、旋轉還原 | [teleport.md](teleport.md) live-smoke 表 1–7 |
| LIVE-15 | Auto-detect 與 Detect by movement：第一名是玩家，不是相機 | [teleport.md](teleport.md)；舊清單「Teleport line」 |
| LIVE-16 | Keep Foreground 取消後恢復暫停、滑鼠釋放、重連後同步；重力倍率與還原 | [teleport.md](teleport.md) live-smoke 表 8–10（第 11 列見 LIVE-43）|
| LIVE-17 | Log：舊設定搬移、21 天清理、超過 8 MB 時封存 | 舊清單「Log 路徑」 |
| LIVE-18 | 兩個遊戲同時開：各自的 pipe，第二個在第一個關閉後接手；以系統管理員執行的遊戲 | `A-R1` `A-R2` `A-R14`；`[PIPE-PER-PROCESS-2026-11-29]` |
| LIVE-19 | 遊戲正常結束的 exit code；callMethod 除以零；暫停時的 main-thread 呼叫；進行中取消 findInstances；連續送出的請求；FreeLibrary | `A-R4` `A-R5` `E-M4` `C-M1` `A-M2` `A-H1` |
| LIVE-20 | 在 struct 內的位址（`Vector3.y`）反查，得到 `Class.field.y` | [value-type-structs.md](value-type-structs.md) §5–§6；舊清單 Phase 31-5 |
| LIVE-21 | Snapshot：`[ThreadStatic]`、generic 列的內容與成本、Begin 與 Chunk 之間失效的物件；元素評分與 interest 排序 | `C-R1` `C-R2` `B-R4` `C-M5`；舊清單 Phase 29i |
| LIVE-22 | 假的 instance 消失（OwnMemory）；非 ASCII 的類別名稱；`UserClass[]` 對照 CE | `A-R15` `B-M5` `C-H2` |
| LIVE-23 | 「Nothing found」的說明與 Kind 篩選在真的欄位上；泛型共用程式碼裡的參照 | `[OPEN-GENERIC-2026-12-23]` |
| LIVE-43 | BUG-2：遊戲已因失焦暫停時開 Keep Foreground，不點遊戲就會繼續跑，最前面的視窗不變；遊戲最小化時不會跳出來。Mono 與 IL2CPP 各一款 | [teleport.md](teleport.md) live-smoke 表 11；`[BUG-FIXES-2026-12-29]` |
| LIVE-44 | 有未存檔的 snapshot 時關閉程式：X、Alt+F4、最小化時從工作列關、Capture 視窗開著、存檔中再按一次、存檔失敗。標題列的提醒文字不再與 AOBMaker App 重疊 | `[BUG-FIXES-2026-12-29]` |
| LIVE-45 | **下次 release 前做**。字串辨識：string 欄位、`string[]`、string 為 key 的 Dictionary、`fieldFilter` 的 `contains` 都還有文字，沒有 `not a System.String object`；snapshot 時間沒變長。Mono x64、Mono x86、IL2CPP 各一款 | `[BUG-FIXES-2026-12-29]` |
| LIVE-47 | 按速度或重力按鈕時關掉遊戲，程式不關閉；遊戲暫停時搜尋場景；char 與 enum 欄位的寫入與凍結；AOT 版點欄位標題排序、雙擊標題不動作；Pivot 對話框顯示錯誤 | `[OLD-CODE-BUGS-2027-01-01]` |
| LIVE-48 | 沒有 namespace 的類別：snapshot 有陣列內容，時間與大小可接受；純 C# 類別用 Find instances 找得到；boxed struct 的欄位值正確；32-bit 遊戲的大型 snapshot 提早停止而不是讓遊戲關閉；Mono 的 snapshot 沒有少掉欄位 | `[OLD-CODE-BUGS-2027-01-01]` |

**Mono x64**

| ID | 驗什麼 | 細節 |
|---|---|---|
| LIVE-24 | 自訂的泛型定義（`Pair<K,V>`）按 Find instances 只顯示錯誤；generic static 的 xref；`int?` 與 `byte*` 參數 | `[OPEN-GENERIC-2026-12-23]`；`B-M8` `B-R8` |
| LIVE-25 | Silksong：Inspect → Related 之後遊戲能正常關閉；兩個 string 參數的呼叫；拒絕在別的類別的物件上呼叫 | `[GCHANDLE-V2-2026-12-13]`、`[INSTANCE-CLASS-CHECK-2026-12-13]`；`B-M2` |
| LIVE-26 | Copy CE XML 時 walk log 的 `EnumerateAssemblies` 約一秒最多一行（IL2CPP 也看一次）| `[IMAGE-MAP-CACHE-2026-12-13]` |
| LIVE-27 | x64 的舊版 `mono.dll`（例如 Endless Legend）：掃描、snapshot、open generic | `[OBJECT-HEADERS-2026-12-24]`；`B-L9`。init log 沒有 `missing export g_free` |

**Mono x86**（Cities in Motion 2、Kingdom: Classic、LEAVES、活俠傳、Ara Fell）

| ID | 驗什麼 | 細節 |
|---|---|---|
| LIVE-28 | 單一 `UnityEngine.dll` 的遊戲，UI 的 Teleport、速度與重力、Auto-detect、Scene → Inspect（Kingdom、LEAVES；Endless Legend 是 x64）| 舊清單「單一 `UnityEngine.dll`」①②③④；`[ONE-ENGINE-DLL-2026-12-24]` |
| LIVE-29 | 靜態建構式會失敗的類別：取方法位址只顯示原因，遊戲不關閉 | 舊清單「舊版 Mono 的方法編譯」；`[MONO-COMPILE-GUARD-2026-12-23]` |
| LIVE-30 | Rust core 在 Cities in Motion 2（注入執行中的遊戲）| [rust-core.md](rust-core.md)；舊清單「Rust core」 |
| LIVE-31 | AOB 在重開遊戲後仍找得到；`List<T>` 的 CE XML；`struct { long; int; }[]` 的位址；`Discrete_Shutdown` 的時間；object header 對齊；記憶體用量 | `D-H1` `D-R1` `E-H1` `E-R15` `A-M7` `B-H1` `A-R15` |
| LIVE-32 | 自訂 struct 的成員與 CE 逐 byte 相同（IL2CPP x64 也做一次）；活俠傳的 `GameStat._statAdditionData` | [value-type-structs.md](value-type-structs.md) §7；舊清單 29f-5 |
| LIVE-33 | Ara Fell：UI、CE、寫入、載入存檔後 | `[ARA-FELL-SMOKE-2026-12-26]` |

**IL2CPP**

| ID | 驗什麼 | 細節 |
|---|---|---|
| LIVE-34 | 匯出的符號匯入 x64dbg、Ghidra、IDA，標籤落在正確的函式 | `[SYMBOL-METHODS-ONLY-2026-12-25]` |
| LIVE-35 | field xref 的命中與 hitAddress；跨 assembly 的 static 欄位；v29、v39 的 static xref | `B-R1` `D-R8` `B-M9`；`[OPEN-GENERIC-2026-12-23]` |
| LIVE-36 | SaGa Frontier 2 重測 snapshot 與掃描 | `[OBJECT-HEADERS-2026-12-24]` |
| LIVE-37 | v29+ 的 byte 與負值 enum；Find instances 的假陽性（Phase 29h）| `C-R1` `C-R2`；舊清單「待補的 live-smoke」 |
| LIVE-38 | field-object 壓縮後的 UI 記憶體用量 | [snapshot-streaming-dedup.md](snapshot-streaming-dedup.md) §7 |

**Proxy 與安裝**

| ID | 驗什麼 | 細節 |
|---|---|---|
| LIVE-39 | `AcGenral.dll` 真的在 module list 裡的遊戲，裝 `version.dll` proxy 能啟動；x86 遊戲裝 winmm proxy | 舊清單「Proxy pre-CRT gate」；`A-R11` |
| LIVE-40 | Unity 的 crash handler 不載入 backend；有解析度對話框（超過 5 秒）的舊版 Unity | `[PROXY-HOST-FILTER-2026-11-29]`；`A-M5` |
| LIVE-41 | Proxy Deploy 移除遺留的 DLL（AOT 版、x86 遊戲、資源回收筒容量不足）| `[PROXY-LEFTOVER-2026-12-23]` |
| LIVE-42 | Proton / Wine 下的 proxy | [proxy-dlls.md](proxy-dlls.md) |

### 可以做的工作

| ID | 工作 | 細節 |
|---|---|---|
| WORK-1 | IL2CPP 的 snapshot 解碼平行化（估 42 s → 10–15 s）。中高風險，Mono 絕不平行化解碼 | 舊清單「Snapshot line」Item A |
| WORK-2 | Mono `FindAllInstances` 平行化（IL2CPP 已平行）| [Memory-Scanning-Internals.md](Memory-Scanning-Internals.md) §16 |
| WORK-3 | Mono 的 snapshot 串流解碼。高風險：BDWGC 凍結 | [snapshot-streaming-dedup.md](snapshot-streaming-dedup.md) |
| WORK-4 | Mono 擷取 static 欄位的值，由使用者選擇開啟。風險同上 | 舊清單「Snapshot line」 |
| WORK-5 | 數值掃描：反查索引收進 value-type 陣列（Option A），常見數值也能解出元素；含 Mono 的陣列元素 | 舊清單「Scan line」 |
| WORK-6 | 數值掃描的候選只留位址；更大的結果串流到 UI 或存到磁碟 | 同上 (a)(b) |
| WORK-7 | Snapshot 展開 `List<T>` 與其他集合的元素；群組掃描的陣列與容器元素（G8）| 同上 (c)；[group-scan-plan.md](group-scan-plan.md) |
| WORK-8 | 舊 mcs corlib 的 Dictionary（`keySlots` / `valueSlots`），目前回 `dict_error` | 舊清單「CE bridge / inspector」 |
| WORK-9 | Inspector 與 Scene 右鍵「Send to Teleport」 | [teleport.md](teleport.md#v2-backlog) |
| WORK-10 | Auto-detect：Cinemachine 的 `Follow`、相機跟隨腳本的欄位、由 DLL 批次讀座標 | [teleport.md](teleport.md#wave-b-still-backlog) |
| WORK-11 | Teleport：游標射線、相機視角、落地後歸零速度、場景名稱檢查、標記跨 session 保存 | [teleport.md](teleport.md#v2-backlog) |
| WORK-12 | 從 snapshot 開 Inspector 時，若那個 session 已結束就警告位址失效 | [class-pivot.md](class-pivot.md) §13 |
| WORK-13 | Pivot：參考型別陣列的異常值自動提示；欄位名稱預先載入 | [class-pivot.md](class-pivot.md) §11 |
| WORK-14 | 寫入參考型別的欄位（要先做 GC root）| [pipe-protocol.md](pipe-protocol.md) `setInstanceField` |
| WORK-15 | callMethod：`ref` / `out` 參數、delegate 參數、open generic 指定型別 | [lua-invoke.md](lua-invoke.md#future-surface-informational--not-implemented) |
| WORK-16 | 位址反查：static 欄位區塊；一次大量位址（Strategy B）| [address-finder.md](address-finder.md#open-questions) |
| WORK-17 | `metadata-cli`：型別名稱解析（完整的 `Il2CppType` 解碼）、參數預設值 | [metadata-cli.md](metadata-cli.md#still-index-only) |
| WORK-18 | 被混淆的 IL2CPP 遊戲（匯出被 strip、metadata 加密）。等到再有兩個樣本 | [lessons-learned.md](lessons-learned.md)「Obfuscated / packed IL2CPP」 |
| WORK-19 | winmm proxy 改用產生器轉發全部匯出（要同時支援 x64 與 x86）。現況 0 缺口 | [audit-2026-08-13.md](audit-2026-08-13.md) 批次 B |
| WORK-20 | `dxgi.dll` proxy。開始前先讀風險 | [lessons-learned.md](lessons-learned.md#if-you-add-a-dxgidll-proxy-this-stops-being-latent) |
| WORK-21 | Rust R3：`PipeServer` 的 framing（選配）| [rust-core.md](rust-core.md) |
| WORK-22 | 單次讀取的 `VirtualQuery` 成本：掃描已改用區段清單，IL2CPP instance xref 若很慢再查 | 舊清單「Rust core」；`[OBJECT-HEADERS-2026-12-24]` |

### 擱置：有需求才做

| ID | 項目 | 細節 |
|---|---|---|
| IDEA-1 | Unity DOTS / ECS 的資料走訪（2026-06-08 決議：不值得，需要時再查）| [lessons-learned.md](lessons-learned.md#unity-dots--ecs-targets--gameplay-data-is-not-in-managed-objects) |
| IDEA-2 | Snapshot 的 schema 去重：改動大、效益低 | [snapshot-streaming-dedup.md](snapshot-streaming-dedup.md) §3 |
| IDEA-3 | VirtualQuery 快取（掃描 P3）| [Memory-Scanning-Internals.md](Memory-Scanning-Internals.md) §16.3 |
| IDEA-4 | 直接走訪 libgc 的 heap 區段，不靠 Unity API | [lessons-learned.md](lessons-learned.md) Phase 20-MT |
| IDEA-5 | x86 的 snapshot 在 server 端逐塊產生（現有上限已夠用）| [lessons-learned.md](lessons-learned.md)「Option not taken」 |
| IDEA-6 | Process picker 標出 32-bit；Proxy Deploy 手動選 x86 / x64 | 舊清單 Phase 12d |
| IDEA-7 | 繼承超過 16 層就視為垃圾 class 的上限；遇到真的這麼深的類別再放寬 | 舊清單「CE bridge / inspector」 |
| IDEA-8 | 逐欄位的 walk log（因 IO 太重移除）；要查 `decodeField` 崩潰時暫時加回 | 同上 |
| IDEA-9 | 舊 `mono.dll`：執行期結構看起來像被鎖住的物件，仍會留下少數假命中 | `[OBJECT-HEADERS-2026-12-24]` Limit |
| IDEA-10 | `metadata-cli` 離線符號用參數型別當後綴（現在用 token）| [metadata-cli.md](metadata-cli.md) |
| IDEA-11 | Pivot 評分的抽樣上限（大量不同值時的成本）| [class-pivot.md](class-pivot.md) §12 |
| IDEA-12 | CSX 的 live 模式：依設計行不通，只能從 snapshot 產生 | [technical-notes.md](technical-notes.md#out-of-scope-features-drip-feed) |
| IDEA-13 | 斷線時依實際 client 數自動關閉 Keep Foreground | [teleport.md](teleport.md) |
| IDEA-14 | 視窗關閉時 `MainWindowViewModel.Dispose()`：目前不會執行；要多視窗才需要 | 舊清單「audit #3」不修 |
| IDEA-15 | 取消重複的 disconnect GC（省約 100 ms）| 舊清單「game-close 慢一點」 |
| IDEA-16 | `dumpClassInfo` 新增的大小查詢、`getClassInfo` 查詢、IL2CPP snapshot 多一趟的成本：感覺慢時再量 | `[SIBLING-SYNC-REVIEW-2026-11-29]`、`[AUDIT-RESIDUAL-B-2026-11-29]`、`[AUDIT-RESIDUAL-E-2026-11-29]` |
| IDEA-17 | 關閉時「Save and close」存的 snapshot 是否不受大小上限影響（現在會刪最舊的，對話框會說）；標題列控制項比視窗寬時改成換行 | `[BUG-FIXES-2026-12-29]` |

### 長期留意

- **渲染**：平常用 UI 時留意缺字、字距、文字裁切、DataGrid 畫不出來、繁中字串。當機就抓 WER dump，看 faulting module 是否為
  `libSkiaSharp`。
- **升 Avalonia**：`SkiaSharpVersion`、`HarfBuzzSharpVersion`、`MicroComVersion` 跟著 Avalonia 的 nuspec 走，不升到最新；填錯時 build
  會失敗並印出正確版本。步驟在 [ui/Directory.Build.props](../ui/Directory.Build.props)。

### 決定不做

| 項目 | 理由 |
|---|---|
| bdwgc 的 unity-liveness `liveOnly` | 依賴隨版本變動的 struct，可能讓遊戲當掉；`fieldFilter` 已夠用 |
| 關遊戲較慢（搜過全部 assembly 之後）| BDWGC 拆除 metadata 的成本；縮小搜尋範圍即可 |
| 依類別凍結時可能寫到已回收的物件 | 與 CE 自己的凍結相同；設計取捨 |
| `ulong` 寫入（I-1）的實機驗證 | 寫入再讀回，修沒修都一樣；以單元測試為準 |
| `dump.cs`、DummyDll、ELF / Mach-O / NSO | 用上游的 Il2CppDumper（[比較](il2cppdumper-comparison.md)）|
| AOBMaker 的 `ifExists:"skip"` 等三項 | [sibling-sync-2026-12-28.md](sibling-sync-2026-12-28.md)「不做」 |

---

## 文件整理紀錄

> 下次整理**只看上一列的 commit 之後有變動的文件**：`git diff --stat <commit> -- docs README.md CONTRIBUTING.md USAGE.md`。
> 新的 dev-log 條目看「Not verified」與「Open」兩種標籤，把還沒列入的編號加進待辦，然後在這裡加一列。

| 日期 | 掃到的 commit | 範圍 | 結果 |
|---|---|---|---|
| 2026-12-29 | `d5e5d80` | `docs/` 全部（archive 只看未勾選的項目）、README、CONTRIBUTING、USAGE、dev-log 的每個「Not verified」、control table | 待辦集中成上面的編號清單。過期的項目先對照程式碼再刪除。舊的待辦、phase 長表與批次紀錄原文移到 archive。`[DOC-TIDY-2026-12-29]` |

---

## Phase Overview

每個 phase 的長版狀態在 [archive/plan-backlog-until-2026-12-29.md](archive/plan-backlog-until-2026-12-29.md) 的同名表格，長篇寫作在
[0–16](archive/plan-archive-phases-0-16.md)、[17–28](archive/plan-archive-phases-17-28.md)、[29–30](archive/plan-archive-phases-29-30.md)。
Phase 之後的功能只記在 [dev-log.md](dev-log.md)。

| # | Phase | 有什麼 | 狀態 |
|---|---|---|---|
| 0–2 | Bootstrap、共用 C++、backend 偵測 | build script、log、pipe server、handshake | ✅ |
| 3 | Mono backend | domain → class → field / method | ✅ x64、x86 |
| 4–5 | IL2CPP backend（API + metadata）| 匯出函式走訪；`global-metadata.dat` v24 / 27 / 29 / 31–39 | ✅ x64 |
| 6–8 | Pipe 指令、UI 骨架與瀏覽 | assembly / class / field / method 瀏覽 | ✅ |
| 9–9.5 | Live inspection、picker + injector | instance、static 欄位、讀寫記憶體、選行程注入 | ✅ |
| 10 | 匯出 | CE XML、CSX、SDK header、`il2cpp.h`、x64dbg / Ghidra / IDA 符號 | ✅ |
| 11–11.5 | CE Lua bridge、Inspector 展開 | `unity_dump.lua`、`unity_symbols.lua`；指標 / 陣列 / struct | ✅ |
| 12（a–f）| Proxy DLL 與 32-bit | `version.dll`、`winmm.dll`、Proxy Deploy、`inject-x86.exe`、pre-CRT gate | ✅；`dxgi.dll` 見 WORK-20 |
| 13 | `metadata-cli` | 離線解析 metadata 與 PE | ✅ |
| 14–16 | Hardening、test matrix、文件 | [test-matrix.md](test-matrix.md) | ✅ |
| 17 | 位址反查 | `whatIsAt` | ✅ |
| 18 | 找方法的實例 | `findMethodInstances`、`getMethodAobPattern`、overload 視窗、到 CE disassembler | ✅ |
| 19 | 呼叫 Unity 方法 | `callMethod`、`unity_invoke.lua` | ✅ |
| 20 | Scene / GameObject | Scene 分頁、main-thread 派送 | ✅ |
| 21 | 寫入欄位 | `setInstanceField` | ✅；參考型別見 WORK-14 |
| 22 | 推送到 CE table | AOBMaker 的 pipe 指令 | ✅ |
| 25 | Symbol Finder | `searchSymbols`、interesting 評分 | ✅ |
| 26 | Anti-tamper | — | 🗑️ 2026-11-14 移除 |
| 27 | Value Search | First / Next Scan、群組掃描、字串 | ✅ |
| 28 | 欄位 → 方法 xref | `findFieldReferences`（Mono IL、IL2CPP static / instance）| ✅ |
| 29 | Snapshot、diff、SPC、Class Pivot | SQLite 跨 session、以值找欄位 | ✅ |
| 30 | Snapshot 記憶體與速度 | 串流、壓縮 | ✅ IL2CPP；Mono 見 WORK-3 |
| 31 | Value-type struct | Vector3 等與自訂 struct 的成員 | ✅ |
| 32 | `findInstances` 假陽性 | `validate`、`aliveOnly`、`sane`、`fieldFilter` | ✅ |
| R0–R2 | Rust core | metadata、AOB、群組比對、xref | ✅；R3 見 WORK-21 |
| — | Teleport、Keep Foreground、速度與重力 | [teleport.md](teleport.md) | ✅；驗證見 LIVE-14–16 |

---

## Documentation & archive map

| 文件 | 內容 |
|---|---|
| **plan.md**（本檔）| 狀態、待辦、文件整理紀錄、phase 一覽 |
| [dev-log.md](dev-log.md) | 出貨紀錄，最新在上；舊條目在 `archive/dev-log-*.md` |
| [archive/plan-backlog-until-2026-12-29.md](archive/plan-backlog-until-2026-12-29.md) | 整理前的狀態、待辦與 phase 長表（原文）|
| [archive/old-code-scan-2027-01-01.md](archive/old-code-scan-2027-01-01.md) | 2027-01-01 掃描的 72 筆低度問題（原文，用 BUG 編號找）|
| [archive/plan-batches-2026-06-to-2026-11.md](archive/plan-batches-2026-06-to-2026-11.md) | 2026-06-03 ～ 2026-11-19 的批次（原文）|
| [archive/status-history.md](archive/status-history.md)、[STATUS-archive](archive/STATUS-archive-2026-05-29.md) | 更早的批次與交接 |
| [audit-2026-11-23-control.md](audit-2026-11-23-control.md) | 最近一次稽核的狀態；[2026-08-13](audit-2026-08-13.md) 那次已結案 |
| [sibling-sync-2026-12-28.md](sibling-sync-2026-12-28.md) | 姊妹 repo 的對應，全數結案（前一份：[2026-11-29](sibling-sync-2026-11-29.md)）|

設計與參考文件從 [README.md](../README.md#documentation) 的文件表找起。

---

## Cross-PC Workflow

1. `git pull`，看 **Current state**，再讀 [dev-log.md](dev-log.md) 最上面幾則。
2. 從 **Open Backlog / TODO** 挑一項。
3. 做完：刪掉那一列、寫 dev-log、更新 **Current state** 與 **Last updated**，commit 並 push。

---

## Resolved Decisions

| Decision | Choice |
|----------|--------|
| Architecture support | Mono x86 / x64；IL2CPP 只有 x64 |
| Cheat Engine compat | **CE 7.5+** |
| UI theme | **Follow system** only — no in-app dark/light toggle |
| Proxy DLL variants | `version.dll` + `winmm.dll`；`dxgi.dll` 未做（WORK-20）|
| Offline metadata tool | `metadata-cli.exe` |
| Avalonia version | **v12** |
| xUnit version | **v3** (`xunit.v3`, not classic xUnit) |
| Native AOT | **Mandatory** — UI must compile under Native AOT, zero reflection. Use source generators (`[JsonSerializable]`, `[ObservableProperty]`, compiled bindings only). All `PublishAot=true` warnings must be resolved, not suppressed. |
