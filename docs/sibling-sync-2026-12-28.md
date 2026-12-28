# 姊妹 repo 對應清單（2026-12-28）

> **範圍**：接續 [sibling-sync-2026-11-29.md](sibling-sync-2026-11-29.md)（SYNC-01–41 全數 FIXED）。比對基準：AOBMaker `d0fa0590` → `9f01cd2b`
> （release **v20261227**，build 201），UE5CEDumper `fede6db0` → `68f3b9e9`，本 repo `dev` @ `7186469`。
> **方法**：五個唯讀 reader 逐項讀兩邊程式碼，各由另一個 agent 嘗試推翻。全部沒有在 CE／遊戲內執行。
> **Status**：`FIXED`／`WONTFIX`（附理由）。經過寫在 [dev-log.md](dev-log.md) `[AOBMAKER-V20261227-2026-12-28]`。

## 對應

| ID | 來源 | 影響 | Status |
|---|---|---|---|
| SYNC-42 | AOBMaker `1ece04f3`（v20261227）：`ImportCheatTableXml` 帶下拉選單、顏色、code page | Send to CE 一律拆掉 enum 清單、把字串列標成 *view only*，新版明明做得到 | FIXED：先問 app 的檔案版本與 plugin 的 `bulk.dropDown`，兩邊都夠新才原樣送出 |
| SYNC-43 | 同上，record tree 的 `dropDown`／`dropDownReadOnly` | Address Lookup 的字串列沒有鎖，CE 會寫超過字串尾端 | FIXED |
| SYNC-44 | 同上，`CreateRecordTreeBegin` 的 `parentId`，加上 `FindRecords` | 含字串或 struct 的 Address Lookup 進不了推送資料夾（SYNC-37 留下的限制） | FIXED |
| SYNC-45 | AOBMaker `GenerateAob` 的 `Warning:`（v20261223） | 位址的程式碼已被改過，仍標成 *verified unique* | FIXED |
| SYNC-46 | AOBMaker `GetCapabilities`（v20261227） | 「沒有版本指令」的說法過時 | FIXED：app 仍然沒有，用檔案版本 |
| SYNC-47 | AOBMaker `4a3e77f7`（v20261224）：`InjectTableFile` 逐位元組寫入 | 我們文件記的根因是錯的（不是 CE 的 stream，是 Lua 長括號把 CRLF 讀成 LF） | FIXED（文件） |
| SYNC-48 | UE5CEDumper `e90f71e1`（CEXML-ROOT-CYCLE） | 指回根物件的指標把根再展開一次 | FIXED |
| SYNC-49 | UE5CEDumper `e90f71e1`、`503687be`（CEXML-FIND-ENTRY） | Find 選到的列立刻被 CE 的點擊處理蓋掉；清單重新配置後，收合的群組用舊位址找 | FIXED |

## 不做

| 項目 | 理由 |
|---|---|
| `ifExists:"skip"` | AOBMaker 只比對 description；同名而內容已變的腳本會被當成已存在 |
| UE5CEDumper `c36cac28`（CEXML-DROPDOWN-SELF-LINK） | 我們的清單擁有者是獨立的列（`enum list: …`），不會撞到 CE 不查的名稱 |
| UE5CEDumper `da0139b5`（CEXML-ENUM-VALUE-WIDTH） | 逐寬度、正負號比過，我們的值文字本來就一致 |

## 沒跑 CE 就無法確定

SYNC-42–44 需要 AOBMaker v20261227 的 app 與 plugin：下拉選單與鎖在 CE 裡的樣子、資料夾的重用與新建。
SYNC-49 需要在 CE 裡實際點 Find。
