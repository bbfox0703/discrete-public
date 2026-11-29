# 姊妹 repo 對應清單（2026-11-29）

> **範圍**：本 repo 低活動期間（AOBMaker 自 2026-07-12、UE5CEDumper 的 CE 輸出自 2026-07-12 移植後）兩個 repo 的變動，對照本 repo
> `dev` @ `f74b793`。比對基準：AOBMaker `origin/dev` `d0fa0590`／`origin/main` `0de9ddcc`，UE5CEDumper `origin/dev` `fede6db0`。
> **方法**：兩個唯讀 reader 逐項讀兩邊程式碼；CE 行為對照本機 CE 7.5 原始碼與安裝版 `celua.txt`。全部沒有在 CE／遊戲內執行。
> **Checked** 欄：`✔` 表示彙整者另外自己讀過兩邊確認；`r` 表示只有 reader 確認。
> **Status**：`OPEN`／`FIXED`／`WONTFIX`（附理由）。修正時在這裡改狀態，經過寫 [dev-log.md](dev-log.md)。

## 結論

- **AOBMaker**：pipe 名稱、框架、10 MiB 上限、我們用到的指令與欄位都沒變，**沒有通訊協定破壞**。但有一個新的安全檢查會讓
  `GenerateAob` 在常見設定下失效，另有幾項新的回覆資訊我們沒用到。
- **UE5CEDumper**：CE 輸出有一批我們有相同缺陷的修正，其中幾項會寫壞遊戲記憶體或讓使用者以為已啟用。

## 必須對應

| ID | 來源 | 我們的位置 | 影響 | 大小 | Checked | Status |
|---|---|---|---|---|---|---|
| SYNC-01 | AOBMaker `54d47a51`（G2-MED-05，v20260910）：`GenerateAob` 要求呼叫端權限不低於 AOBMaker | `AobMakerAppClient`、`MethodOverloadsViewModel` | AOBMaker 以系統管理員執行、DiscreteUI 一般權限時，每次都被 `Rejected:`，靜默退回不唯一的 prologue pattern；燈號仍是綠色 | S | ✔ | FIXED |
| SYNC-02 | AOBMaker `c2ec0da3`／`567c4e0e`（EXT-4，v20260930）：`activated` 與原因 | `AobMakerBridge`（沒有這個欄位） | CE 沒有啟用腳本時仍顯示「已建立」 | S–M | ✔ | FIXED |
| SYNC-03 | AOBMaker `5777566`（K7-14）；UE `440fd459`、`55704aea` | `AobMakerBridge.ResponseTimeoutMs`（5 s）、各 ViewModel | 逾時、拒絕、忙碌都顯示「pipe unavailable」，使用者重試後 CE 出現重複項目；自動勾選的 mono 腳本可能超過 5 s | S–M | r | FIXED |
| SYNC-04 | AOBMaker `a5887962`；UE `2911801b`（R7-X5）：CE 的 Lua state 比重新嵌入活得久 | `AaLuaLoader`、`AobAaScriptGenerator`、`BootstrapAaScriptGenerator`（`package.loaded['utils']`） | 更新 DiscreteUI 後，CE 內仍跑舊 helper，直到 CE 重開；`docs/ce-bridge-integration.md` 的說法不成立 | S–M | r | FIXED |
| SYNC-05 | AOBMaker `fd5c1119`：`registerSymbol(…, true)` | `mono_registersymbol_helpers.lua` 5 處、`AobAaScriptGenerator`、`MethodOverloadsViewModel` | 勾選中存檔的 `.CT` 會把舊的絕對位址存進去，下次開啟先用到錯誤位址 | S | ✔ | FIXED |
| SYNC-06 | 查證時發現（非外部變動） | `AobMakerBridge.InjectTableFileAsync` 沒有取 `_pipeGate` | 注入途中按重新整理會切斷注入 | S | ✔ | FIXED |
| SYNC-07 | UE `de805132`、`691a797e`（A3-B30）：CE 換行程時不執行 [DISABLE] 就取消勾選 | `BootstrapAaScriptGenerator`（`discrete_bridgeLoaded`）、`unity_symbols.lua`（`cachedBackend`） | 遊戲重開後再勾選 bridge 會靜默 return：打勾了但沒有 DLL | S | ✔ | FIXED |
| SYNC-08 | UE `4adf4883`、`8731381a`、`c9828947`、`04d40803` | 同上；`unity_dump.lua` 的 `U.guard` 吞掉結果 | 沒有行程、注入失敗、pipe 衝突都會留下打勾狀態並設旗標；衝突時甚至對到**另一個遊戲** | S | ✔ | FIXED |
| SYNC-09 | UE `33f5950d`（CEXML-STRING-CAPACITY）：CE 會寫入整個字串再加 NUL | `CeXmlExporter.Live` `EmitStringDerefGroup` | 在 CE 輸入較長的字串會覆寫相鄰的 managed object | S | ✔ | FIXED |
| SYNC-10 | UE `d8b855fb`（R7-C-02）：`<Length>` 的單位是字元 | 同上（寫成 bytes，測試也鎖住） | CE 讀兩倍長度，靠近 region 尾端時可能顯示 `??` | S | ✔ | FIXED |
| SYNC-11 | UE 的輸出不會用 `Pointer` 這個 VariableType | `CeXmlExporter.Live` `EmitWalkedFieldLiveAsync`（leaf） | live 表格裡每個 null reference 都是 `Pointer`，依 CE 7.5 原始碼會顯示空白 | S | ✔ | FIXED |
| SYNC-12 | UE `5da7e0a3`、`e8dc38ea`、`186fee9a`、`48283ee0` | `CeXmlExporter.Live` ValueStruct（深度上限／opaque） | 1–4 byte 的 struct（例如 Color32）輸出成可編輯的 8 byte 紀錄，編輯會覆寫後面的欄位 | S | ✔ | FIXED |
| SYNC-13 | UE `00adb131`：剪貼簿真的收下才說 Copied | `MainWindow.axaml.cs`、`FieldAcrossInstancesWindow` | 剪貼簿被鎖時顯示「已複製」，使用者貼上舊 XML | S | ✔ | FIXED |
| SYNC-14 | UE `2b38f110`、`b45bcbb5`：`injectDLL` 走 LoadLibraryA | `utils.lua`、`unity_dump.lua` | `.CT`／DLL 放在中文路徑或中文帳號時注入失敗 | M | r | FIXED |
| SYNC-15 | UE `953f2c3b`（A2-METHODE-MANUALMAP） | `unity_dump.lua`、`ce_table_bootstrap.lua` | 注入較慢時誤報找不到 DLL；manual map 後下次會注入第二份 | S | r | FIXED |
| SYNC-16 | UE `aa92dae9`、`37d5b985` | `utils.lua` `_dllCandidateDirs` | 從最近檔案開啟 `.CT` 時找不到 DLL，或用到別處的舊 DLL | S–M | r | FIXED |
| SYNC-17 | UE `78d355ec`：CreateMemoryRecord 無法表達字串 | `AddressLookupAaScriptGenerator` | 把 System.String 欄位送到 CE 會得到空白紀錄 | M | r | FIXED |
| SYNC-18 | UE `904b25b9`、`828a5f3c`、`8b2824c8`、`eca2b5d9`、`57251ef7` | `Il2cppHeaderBatchExporter` | 整份 `il2cpp.h` 遇到重名、關鍵字或混淆名稱就無法編譯，struct offset 也不對 | M–L | r | FIXED |
| SYNC-19 | 同上 | `SdkHeaderExporter.AllocateMemberName` | `Color Color; Color tint;` 編譯錯誤 | S | r | FIXED |
| SYNC-20 | UE CeInjectScriptGenerator §0.5 | `ce_table_bootstrap.lua` | 同一遊戲第二次啟用會因檔案鎖定而失敗 | S | r | FIXED |
| SYNC-21 | UE `a95c0b08`（CE-LUA-FLOAT-LOCALE） | `unity_invoke.lua`、`unity_symbols.lua` | 其他腳本改過 locale 時，浮點數的 JSON 會壞 | S | r | FIXED |
| SYNC-22 | UE `98ba9459`、`002891e7` | `MonoRegisterSymbolAaScriptGenerator`、`AobAaScriptGenerator` 的註解 | 混淆名稱含換行時腳本壞掉 | S | r | FIXED |
| SYNC-23 | 查證時發現 | `mono_registersymbol_helpers.lua` `_discrete_ensure_attached` | `monopipe` 為 nil 時沒有訊息就回 false | S | r | FIXED |

## 修正後的獨立複檢

2026-11-29 由兩個沒參與修正的 reader 複檢：匯出器與 AOBMaker 端 7 筆、Lua 與 bridge 7 筆，全部 `FIXED`（dev-log
`SIBLING-SYNC-REVIEW-2026-11-29`）。仍存在的已知限制：沒有解析出型別的陣列元素與物件末端的 reference-like 欄位維持 pointer 寬度；pid
被系統重用時，舊的擁有紀錄可能殘留。

改進項（SYNC-30、32–41）另由兩個 reader 複檢：pipe 與 Lua 5 筆、匯出與 AOBMaker 9 筆，全部 `FIXED`（dev-log
`SIBLING-IMPROVE-REVIEW-2026-11-29`）。仍存在的限制：舊 DLL 或 `List<T>` 的同名 enum 以匯出類別的 assembly 先找到者為準；舊版已存檔的
列自己的 [DISABLE] 仍會移除 symbol；對舊 DLL 每次 RPC 都要先 handshake。

## 需要維護者決定

| ID | 項目 | 兩種做法 | Status |
|---|---|---|---|
| SYNC-24 | 取消勾選 bridge（UE `22a95b91`） | 現況：一律停掉 pipe（等於總開關）。UE：只關掉這一列自己啟動的東西 | FIXED：只關自己啟動的 |
| SYNC-25 | 推送 mono／AOB 腳本時是否自動勾選（UE `1f9cf2ef`） | 現況：自動勾選。UE：預設不勾選 | FIXED：預設不勾選 |

## 值得做的改進（不是缺陷）

| ID | 項目 | 價值 | 大小 | Status |
|---|---|---|---|---|
| SYNC-30 | CE XML 的 enum 下拉選單（`getEnumValues` 已經有） | 高 | M | FIXED |
| SYNC-31 | 產生的 Lua 在測試裡用 CE 自己的 VM 編譯執行 | 高（防回歸） | S–M | FIXED |
| SYNC-32 | AOBMaker 最低版本提示；「verified unique」要同時檢查 `MatchCount == 1` 與模組 | 中 | S | FIXED |
| SYNC-33 | 推送前確認 CE 附加的行程就是目前遊戲（`GetAttachedProcess`） | 中 | S | FIXED |
| SYNC-34 | CSX 的字串展開成可讀的 Unicode String | 中 | S–M | FIXED |
| SYNC-35 | 匯出說明截掉了什麼；大小上限防 OOM | 中 | S | FIXED |
| SYNC-36 | 直接把 CE XML 送進 CE（`ImportCheatTableXml`） | 中 | M | FIXED |
| SYNC-37 | 推送的項目收進同一個 CE 資料夾（`group`） | 低 | S | FIXED：腳本類進資料夾；record tree 與 CE XML 受協定限制留在根層 |
| SYNC-38 | 同一方法的兩列共用 symbol 時的引用計數 | 低 | S | FIXED |
| SYNC-39 | CallMethod 這類一次性的列自動取消勾選（必須延後執行） | 低 | S | FIXED |
| SYNC-40 | 匯出改用批次 walk | 速度 | M | FIXED |
| SYNC-41 | 每個行程一個 pipe 名稱 | 大改，範圍超出 CE 輸出 | M–L | FIXED |

## 已檢查、不用動

- AOBMaker：遠端 pipe 拒絕、JSON parser 改寫、錯誤回覆、5 s idle、table file 分段取代、長括號、顏色（BGR）、bulk 指令、CE 7.6 的
  `process` 覆寫、AOB／relocation／反組譯相關改動、uv／Python。
- UE5CEDumper：`executeCodeEx` 參數與逾時、`injectDLL` 的 false 判斷、睡眠時的 message pump、syntaxcheck guard、HAD_ERROR 重設、
  Lua Engine 自動關閉、XML 跳脫、Offsets 順序、enum 寬度與正負號、culture-invariant 數字、64-bit／NaN 字面值、LF 行尾。
- 不適用：UE 專屬型別與 mailbox、freeze／hotkey／trainer、bit field、code cave 與反組譯。

## 沒跑 CE 就無法確定

SYNC-01 的混合權限情境；SYNC-03 超過 5 s 的頻率；SYNC-05 在 7.6／7.7 的存檔行為；SYNC-11 與 SYNC-17 在 7.6／7.7 的顯示；SYNC-09 的唯讀
下拉選單能否擋住所有寫入途徑（UE 記錄了它擋不住的幾種）；SYNC-14／15 在 7.7 是否仍會 manual map。
