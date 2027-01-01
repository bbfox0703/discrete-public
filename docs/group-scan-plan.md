# Group Scan (Multiple-Values Group Search) — Port Plan

> 把 **UE5CEDumper** 的 *Multiple Values Group Scan*(物件感知的 SDR matcher)移植到
> discrete 的 **Value Search(live)/ Snapshot / SPC Query** 三個 surface。
> 參考來源:`D:\Github\UE5CEDumper\docs\group-value-scan-spec.md` +
> `snapshot-group-match-spec.md`;核心 matcher `dll/src/Orden.h` /
> `ui/.../Services/GroupMatch.cs`。

## 0. 這功能是什麼

給 **2–4 個 slot**(每個是一條 numeric predicate + width scope),找出「不同欄位
**各自**滿足一個 slot」的物件 —— 一個 **System of Distinct Representatives (SDR)**,
用 Kuhn 二分匹配解。N 值同時比對的選擇性是乘法級的:單值上千筆命中,group 後常收斂到
個位數。matcher 寫一次(C++ live + C# DB),三個 surface 共用 leaf 來源不同的同一核心。

## 1. 鎖定決策(2026-06-29,使用者確認)

1. **建置順序** = *Matcher 先,再依序全做*:G1 → G2(IL2CPP live)→ G3(Mono live)
   → G4(C# wire)→ G5(Value Search UI)→ G6(Snapshot)→ G7(SPC)。
2. **v1 leaf 範圍** = *Object-block + value-struct*:物件直接 numeric 欄位 + 內嵌
   value-struct 成員(Vector3.x/y/z 等)。Deep(array/容器元素當 block)留到 **G8**;
   **cross-object 直接 drop**(Unity 無 UE GObject 的 Outer chain,不可直接移植)。
3. **live 含 Mono**(保守處理):Mono 端全程單緒、在單一 outer `ThreadAttachGuard` 內、
   worker 永不呼叫 `mono_class_vtable`(plan.md build #1152 凍機真凶)。IL2CPP 無此限制。

採用的預設(無需再問):共用 `GroupResultsControl` UserControl、inline 在 MainWindow
各 tab、wire 命名 camelCase(`beginGroupScan`,對齊既有 `beginValueScan`)、SPC group
維持 `ExperimentalEnabled` gating。

## 2. The seam — discrete 三個 leaf 來源(皆已存在)

leaf = `{ownerObject, fieldOffset, width, bytes/value}`。matcher 是純 SDR;每個 surface
自己產 leaf 並建 per-slot 命中清單,只共用 SDR 核心。

| Surface | discrete 既有 leaf 來源 | 層 |
|---|---|---|
| **Value Search (live)** | **重用既有 value-scan 管線**:`ReverseLookupIndex` 建**一次**共用,per slot 跑既有 `ScanForValue`→resolve(`WhatIsAt`/`revIndex.Lookup`)→ 把命中 tag 到 `(instance, fieldOffset)` leaf | DLL C++(Mono+IL2CPP) |
| **Snapshot** | `SnapshotEnvelope.FieldIndex`(已含 array/struct 展開)group by `(Assembly,ClassFqn,InstanceAddress)` | 純 C# |
| **SPC** | `SpcQueryEngine` 的 per-key `NumericValues[]` 序列 group by 物件 | 純 C# |

> **live 的「掃一次比對多值」(使用者 2026-06-29 指引)**:不照抄 UE5 的 per-object 全
> leaf walk。改成「既有單值掃描跑 N 次,共用同一個 `ReverseLookupIndex`」:slot 的
> *membership*(哪個欄位 == 哪個值)由既有 scanner 決定,matcher 只做 SDR。index build
> 是唯一碰 `mono_*` 的步驟,**建一次給 N 個 slot 共用 → `mono_*` 呼叫不增反減**,所以
> Mono BDWGC 風險不會擴大(同一條已 live-verified 的 scan+resolve 路徑)。

關鍵差異(vs UE5):discrete snapshot 數值是 **display-string 解析**(`ValueDisplay`→
`CapturedNumber`,SPC 也用它),**非 hex/byte 解碼**;且 **無
`FloatRoundMode`**。輸入值與 `System.Single` 欄位比較時兩邊都先轉成 `float`(capture 存的是
加寬後的 double,1.1f → 1.100000023841858),`System.Double` 用 `double`,整數欄位一律精確:
2^53 以上的擷取值存成整數,輸入值(`TypedNumber`)除了 `double` 也保留精確值,科學記號與小數點
寫法相同(6.38000000000000001e17 就是 638000000000000001)。規則在 `FieldNumber.cs`,
SPC 與 value locator 共用。欄位寬度只限制 Exact 的目標值,不限制 Bigger / Smaller / Between
的邊界。結果列顯示擷取時的原文,不經過 `double`。
`FieldType` 是 fully-qualified CLR 名
(`System.Int32` / `System.Single`…),width-scope gate 依此(對齊
`ClassInterestEngine.NumericTypes`)。

## 3. Matcher 雙生(已實作 — G1)

- **C++** `dll/src/shared/GroupMatch.h`(`namespace Discrete::GroupMatch`)—— live 用,**精簡
  純 SDR 核心**(只 `SlotMatches` + `HasDistinctAssignment` + `ResolveAssignment`,純 int
  組合、零 Memory/Mono 依賴)。membership 由既有 `ScanForValue` 決定、refine 由既有
  `CompareCandidateForRefine` 決定,所以 matcher 不需 per-width/predicate 機制(那些在
  C# 雙生 + DB 側才需要)。**G2 wiring 後隨 DLL build 驗證編譯。**
- **C#** `ui/UnityDumpUI/ViewModels/GroupMatch.cs`(`UnityDumpUI.ViewModels`)—— DB 用,
  數值以 `CapturedNumber` 存放。純 SDR 核心(`HasDistinctAssignment`/`Assignment`)+ Snapshot 風格
  predicate 評估(absolute Exact/Bigger/Smaller/Between + relative
  Changed/Unchanged/Increased/Decreased,over 每 leaf 的 value 序列)。SPC group 只重用
  SDR 核心、用自己的 `SpcPredicateKind` chain 建命中清單。
- **測試** `ui/UnityDumpUI.Tests/GroupMatchTests.cs`(xUnit)—— SDR distinctness /
  duplicate-value / augmenting-path / empty-slot reject、scope gate、width-fit guard
  (70000 不命中 Int16)、各 predicate、end-to-end Run。**本環境可直接 `build.cmd test`
  驗證(無需遊戲)。**

## 4. 分階段(每階段可獨立 build + 測,粗體 = 動 DLL)

| Phase | 範圍 | 驗證 | 狀態 |
|---|---|---|---|
| **G1** | C++ `GroupMatch.h` + C# `GroupMatch.cs` + xUnit | UI build + `build.cmd test` 綠 | ✅ 實作完成,待 build/test |
| **G2 (DLL)** | `GroupScanSession.h/.cpp` + 4 handlers(`beginGroupScan` IL2CPP + 共用 `refine/query/end`)+ `MagicStrings` + **IL2CPP** group scan = 既有 `ScanForValue` per slot 共用一個 `ReverseLookupIndex` → tag 到 leaf → SDR。value-struct leaf 由既有 reverse-lookup `field.kind` 免費取得 | ✅ **build-verified**(`build.cmd dll` 兩 backend clean、0 warning);IL2CPP 遊戲 live-smoke 待 G5 UI | ✅ 實作+編譯完成 |
| **G3 (DLL)** | **Mono** `beginGroupScan` 同 G2 路徑(既有 Mono value-scan 管線已 live-safe;index 單緒 by design、outer attach guard;raw scan 純 SafeReadBytes —— 不新增 `mono_*` 暴露) | ✅ **build-verified**(兩 backend clean、0 warning);**活俠傳 32-bit Mono live-smoke 待 G5 UI** | ✅ 實作+編譯完成 |
| G4 | C# models(`GroupSlotRequest/GroupSlotMatch/GroupCandidate` + 4 results)+ `ProtocolJson` AOT 註冊 + `BackendAdapter` 4 method + `BulkCommands` | ✅ **build + AOT publish 0-warning** | ✅ 完成 |
| G5 | Value Search Single/Group `ToggleSwitch` + `ValueSearchViewModel.Group.cs`(2-4 slot 輸入、per-slot refine predicate、master-detail 結果 + 🔒 locked-offset 表)+ MainWindow.axaml + 4 codebehind handler | ✅ **785 tests green、AOT publish SUCCESS、integrity hash 注入**;**兩 backend live-smoke 待實機** | ✅ 完成,待 live-smoke |
| G6 | `SnapshotGroupEngine` + 11 xUnit + **Snapshot Diff/Group `ToggleSwitch`**(`SnapshotViewModel.Group.cs`:A/B picker、2-4 slot scope/predicate/target 輸入、master-detail 結果、system filter) | ✅ 803 tests green、AOT publish 0-warning | ✅ done |
| G7 | `SpcGroupEngine` + 7 xUnit + **SPC Single/Group `ToggleSwitch`**(`SpcQueryViewModel.Group.cs`:重用 SelectionRows snapshot picker、per-slot compact chain = absolute first + relative rest、master-detail 結果) | ✅ 803 tests green、AOT publish 0-warning | ✅ done |

> **整個 group-scan 功能(G1-G7)完成 + AOT-verified。** live Value Search 已實機 live-smoke PASS(兩 backend)+ 三項回報修正;Snapshot/SPC group 為純 C#(本機驗證),UI read-only master-detail(無 handoff,結構發現即價值;位址跨 session 可能 stale)。
| G8(可選) | Deep:array-element / 容器 leaf(IL2CPP 再 Mono) | live-smoke | ⬜ deferred(WORK-7) |

## 5. 風險 / delta(UE GObjects vs Unity Mono/IL2CPP)

1. **物件識別**:UE 有 GObject index + Outer chain;discrete 用
   `(Assembly,ClassFqn,InstanceAddress)`、無 Outer → cross-object/Pivot **drop**。
2. **field-offset / object header**:沿用既有 value-scan handler 的 offset 慣例
   (`inst + field.offset`),**勿自創**;Mono header = `MonoVTable*`→deref→`MonoClass*`,
   IL2CPP qword0 = `Il2CppClass*`;`ManagedLayout::kPointerSize` 4/8 影響 32/64-bit。
   這是最易錯的 byte-offset 點 —— G2/G3 先對既有 `scanFieldValue` class-scoped 路徑驗證。
3. **BDWGC 單緒(Mono)**:整個 Mono group scan 在單一 outer-attached thread;worker 不
   碰 `mono_class_vtable`/`mono_*`;沿用 `ReverseLookupIndex` 的 `Sleep(1)` pacing。
   IL2CPP 不受限(`FindAllInstances` 平行)。**這是 THE 設計約束。**
4. **AOT-safety**:新 result/candidate 型別全進 `ProtocolJsonContext`(無反射);model 用
   `[ObservableProperty]`;無 `[JsonPropertyName]`(snake_case 在 `BackendAdapter` 套)。
   matcher 維持 pure/static。
5. **結果上限**:Snapshot / SPC group 每個物件都會測,但最多列出 500 個遊戲物件加 500 個引擎 / framework
   物件,狀態列給總數。live group scan 每個 slot 最多帶 256 個欄位進一個物件。
6. **數值路徑**:snapshot/SPC 無 hex→byte decoder → C# `Leaf.Num` 由
   `ValueDisplay` 解析(非 byte);live DLL 路徑用 bytes(它擁有記憶體)。

## 6. 檔案地圖

**新增**:`dll/src/shared/GroupMatch.h`(✅)、`GroupScanSession.h/.cpp`;
`ui/UnityDumpUI/ViewModels/GroupMatch.cs`(✅)、`SnapshotGroupEngine.cs`+models、
`SpcGroupEngine.cs`+models、`ValueSearchViewModel.Group.cs`、
`Views/GroupResultsControl.axaml(.cs)`;`ui/UnityDumpUI.Tests/GroupMatchTests.cs`(✅)。
**編輯**:`dll/src/shared/ExportAPI.cpp`(IL2CPP/Mono value-scan 區塊 + `RegisterCoreHandlers`)、
`MagicStrings.h`;`ui/UnityDumpUI.Core/Services/ProtocolModels.cs`+`ProtocolJson.cs`+
`BackendAdapter.cs`;`ui/UnityDumpUI/Views/MainWindow.axaml`(+`.axaml.cs`)、
`MainWindowViewModel.cs`。

## 7. 備註

不依賴 runtime 的 C++ 邏輯由 `dll/tests` 的 `discrete_dll_test` 覆蓋(`build.cmd test` 在 x64 與 x86 各跑
一次):probe 規則是 `Test_GroupProbeRule`,候選物件的組成是 `Test_GroupCandidates`。SDR 演算法另有 C# 雙生
`GroupMatchTests`(同演算法)。`ExportAPI.cpp` 裡的 handler 不在測試執行檔內(TEST-1),仍靠 live-smoke 驗證。

## 8. Fix log — wide-probe cross-field false match(2026-07-07)

**症狀**:aggregate 模式 group scan 找 `20,20,26,20`,某些列(StoryDemoScene /
MangaKomaPosition)slot #2(值 26)卻顯示 `20`,四個 slot 全是 value-20 的 array-element
leaf。

**根因(兩個互相依賴的 bug,缺一都無法修好那幾列)**:
1. **Wide-probe 越界比對** — aggregate `"numeric (no 1-byte)"` 展開含 **Float+Double**。
   `ScanChunk<double>` 從欄位位址讀 8 bytes,`MatchExactFloat`(±0.5)可用「窄欄位(值 20)
   ++ 相鄰欄位 bytes」湊出落在 `[25.5,26.5]` 的 double → value-26 probe 命中一個實際存 20 的
   窄欄位位址。leaf 以 **raw addr 去重、prevValue first-hit-wins**:slot-0 的窄 value-20
   hit 先建 leaf(prevValue=20),slot-2 的 Double value-26 hit 同址重用該 leaf 並掛進
   `slotLeaves[2]`,SDR 忠實地把這個 value-20 leaf 當 slot #2 代表 → 顯示 20。
2. **非陣列物件被誤判為陣列** — Mono/IL2CPP `class_get_element_class` 對「非陣列」class
   回傳 **class 自身**(非 null)。原本只用 `elemClass != nullptr` 當陣列判斷 → 每個普通物件
   都走 array-element 分支,欄位名變 `[N]`、`field.size=elemSize=pointerSize(8)`,並讓
   `field.present` 恆真而繞過 group scan 的 `droppedNoField` 剪枝。因為 `field.size` 被灌成
   8,單靠 #1 的越界檢查(`vSize>fieldSize` = `8>8`)不會觸發 → 必須先修 #2 露出真實 4-byte
   欄位大小。

**修法**:
- `MonoAddressFinder.cpp` / `IL2CPPAddressFinder.cpp`:array 分支加 `elemClass != k` guard
  (對齊既有 IL2CPP `!= ce.klass` idiom)。
- `ExportAPI.cpp` beginGroupScan Phase-3(Mono + IL2CPP):resolve 欄位後,
  `if (lookup.field.size != 0 && vSize > lookup.field.size) { droppedOverrun++; continue; }`
  —— 丟棄讀超出欄位儲存的 wide-probe 命中。log 加 `overrun=` 計數。這個檢查與計數後來由下一項的規則取代。
- 鏡像問題(**窄 probe 命中寬欄位子片段**)由 `GroupProbeRule.h` 解決 [SILENT-RESULTS-2026-12-24]:命中必須從
  一個純量欄位的起點開始,大小、浮點/整數種類都要與欄位相同,正負號也要相同(最高位元為 0 時除外)。不符的命中
  計入 log 的 `otherType=`。
