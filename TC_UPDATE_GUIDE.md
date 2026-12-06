# IINACT TC (Traditional Chinese) 版本更新指南

本文件說明台服改版（或要跟進 upstream IINACT 某些修補）時，維護 TC fork 需要確認的步驟。

---

## 一、二（歷史，已不適用）

> 這兩節原本是 PlusoneChiang fork 時期的流程：從 upstream 合併後把框架降到 Dalamud API 12／.NET 9，
> machina 走 PlusoneChiang/machina 的三個 remote 合併。**現在不要照做**——降到 API 12 或把語言預設改回英文，
> 插件會在現行 Dalamud 上載不起來、或解析語言變錯。現況：
>
> - repo 在 `ffxiv-tc-port` org，工作分支 `tc-7.30`；Dalamud API 13（`IINACT/IINACT.json` 的 `DalamudApiLevel`）、
>   `.NET 9`（`net9.0-windows`／`net9.0`）。
> - machina 子模組指向 `ffxiv-tc-port/machina` 的 `tc-7.30`（`.gitmodules`）。
> - 台服 opcode 由執行檔離線推導（4-3 節），不必等 upstream 合併。

---

## 三、TC 專屬程式碼修改（每次 upstream 更新後必須確認）

### 3-1. `IINACT/Plugin.cs` — 強制 TC 地區

```csharp
// 找到這行，確認存在：
OpcodeManager.Instance.SetRegion(GameRegion.TraditionalChinese);
```

若被 upstream 覆蓋，在 Plugin constructor 的 `Log = pluginLog;` 後一行加回。

### 3-2. `IINACT/FfxivActPluginWrapper.cs` — 地區與語言設定

確認以下兩處：

**語言映射**（`ClientLanguage` property）：

```csharp
private Language ClientLanguage =>
    dalamudClientLanguage switch
    {
        Dalamud.Game.ClientLanguage.Japanese => Language.Japanese,
        Dalamud.Game.ClientLanguage.English => Language.English,
        Dalamud.Game.ClientLanguage.German => Language.German,
        Dalamud.Game.ClientLanguage.French => Language.French,
        _ when dalamudClientLanguage.ToString().Contains("Simplified") => Language.Chinese,
        _ when dalamudClientLanguage.ToString().Contains("Traditional") => Language.TraditionalChinese,
        _ => Language.TraditionalChinese
    };
```

> **為何用 `.ToString()` 比較**：TC Dalamud fork 的 `ClientLanguage` 有簡繁中文值，標準 Dalamud SDK 沒有，
> 用字串比較可避免編譯期的 enum 衝突。預設落在 `TraditionalChinese`（台服 client 的語言值不一定落在前面幾個分支）。

**地區設定**（`SetupSettingsMediator` 方法，約第 165 行）：

```csharp
RegionID = Region.TraditionalChinese,
```

### 3-3. `IINACT/Network/ZoneDownHookManager.cs` — 核心封包解混淆

> 🔴 **2026-08-13 訂正**：本節舊版寫「TC binary 沒有靜態 `OpcodeKeyTable`，全域簽章
> `OpcodeKeyTableSignature` 不存在」，**兩句都是錯的**。照著它做出來的「把 Key0/Key1/Key2
> 當成三筆 opcodeKeyTable」實作會讓所有傷害數值被 XOR 成六萬多、DPS 差兩個數量級。
> 下面是離線反組譯 ＋ 實機封包向量驗證之後的正確版本。

**台服 `PacketDispatcher::OnReceivePacket` 與國際服 7.3 世代同構**（7.20、7.25、7.3 皆然）：

```
baseKey        = Key[opcode % 3] - GameSessionRandom - LastPacketRandom
opcodeBasedKey = opcodeKeyTable[(opcode + baseKey) % N]      // N＝表長，每版不同
ActionEffect   : *(int*)(ipc + 24)         -= baseKey
                 *(short*)(ipc + 64 + i*8) ^= (short)(baseKey + opcodeBasedKey)
```

- `opcodeKeyTable` 是 **`.rdata` 裡的 int32 靜態表**，長度＝取模數 N：7.20 是 96（`0x21A4510`）、
  7.25 是 233（`0x21B7BA0`，指令改成 `imul eax, eax, 0E9h`）、**7.3 是 248**（`0x21AD900`，`imul eax, eax, 0F8h`）。
  Unscrambler73 用 `% 表長`，所以表長必須精確。
- **IINACT 原有的 `OpcodeKeyTableSignature`（`?? ?? ?? 2B C8 ?? 8B ?? 8A ?? ?? ?? ?? 41 81`）
  在台服照樣命中**。⇒ **位址不要寫死**，走簽章掃描。
- 台服要用 **`Unscrambler73`**，不是 `Unscrambler72`（7.2 世代把 `opcodeBasedKey` 寫死成每個 opcode
  一個立即數，台服沒有那組常數）。

**Constructor 中的 TC 路徑**（2026-09-29 起）：

- 解混淆 opcode、金鑰初始化 opcode、取模數**逐遊戲版本**寫在 `TcObfuscationTables`
  （鍵＝`ffxivgame.ver` 全字串）。改版後新增一筆，舊版本的項目刪掉即可。
- 版本不在表上 ⇒ **不掛封包 hook、戰鬥解析暫停**＋Warning＋遊戲內通知（opcode 與金鑰都沒驗過，餵進去只會是錯的戰鬥資料）。
- 掃到的表長 ≠ 該版取模數 ⇒ 同樣不解混淆（fail-closed）。
- Machina 表與執行檔推導值不同時，解混淆以推導值為準並寫 Warning（代表 machina 子模組的表過期）。

**`UpdateKeys()` 不碰 `opcodeKeyTable`**：三把 session 金鑰與靜態表是兩件不同的東西。

**驗證工具**：
- `~/.claude/tools/sigscan/iinact_tc_opcodes_derive.py` —— 新版本一律先跑這支
  （見 4-3 節）；它同時印出取模數與表位址。
- `~/.claude/tools/sigscan/iinact_tc_unscramble_verify.py` —— 7.20 的實機封包向量重放
  （向量綁 7.20 的表，7.25 起只剩歷史意義）。

---

## 四、TC Opcode 更新（遊戲版本更新時）

**檔案**：`machina/Machina.FFXIV/Headers/Opcodes/TraditionalChinese.txt`

每次台服遊戲版本更新後需更新此檔案，值以 4-3 節從執行檔推導的結果為準（ravahn upstream 也有維護，但通常晚幾天，只當對照）。

### 4-1、4-2（歷史，已不適用）

> 原本是 machina 三個 remote（ravahn upstream、marzent xom、PlusoneChiang origin）的合併與降版步驟。現在 machina
> 子模組在 `ffxiv-tc-port/machina` 的 `tc-7.30`：`TraditionalChinese.txt` 照 4-3 節的推導結果直接改，
> 在子模組 commit 後再更新 IINACT 的 gitlink；不再合併 upstream／xom、也不降版。

### 4-3. 新版本的 opcode：離線從執行檔推（不必等上游，也不必看封包）

```bash
python ~/.claude/tools/sigscan/iinact_tc_opcodes_derive.py
```

它把四條互相獨立的證據都印出來：①`OnReceivePacket` 解混淆分支動到的欄位偏移 vs Unscrambler73 各型別
②主分派跳表每個 case 的「錄製函式」寫死的 payload 大小 ③內部追蹤 switch 的 vtable 槽序（BossMod OpcodeMap
的做法）對 BossMod `ServerIPC.cs` PacketID 的局部位移 ④用大小過濾候選。
輸出分三段：A＝解混淆 opcode（直接填 `TcObfuscationTables`）、D＝Machina `TraditionalChinese.txt` 與
OverlayPlugin `opcodes.jsonc` 的建議值。**`AUTO*` 列可直接採用；`MANUAL` 列要自己反組譯處理函式確認**
（7.25、7.3 都只剩 CEDirector 認不出來，所以 jsonc 刻意不放它）。
`--expect-725` 是回歸測試：改工具後拿 7.25 執行檔跑，必須 PASS（`--selftest` 會自動找封存的 7.25 執行檔跑它）。

第二條獨立證據（不經 BossMod）：拿上一版人工確認過、已提交的表，比對舊／新執行檔「同一個處理函式」：

```bash
python ~/.claude/tools/sigscan/iinact_tc_opcodes_crossver.py --old-exe <封存的舊版執行檔> \
    --old-ver <舊版 ffxivgame.ver> --new-derive <上面那支的輸出檔>
```

在**動表之前**跑（舊表從 repo HEAD 讀；動過表之後加 `--iinact-rev <改表前的 commit>`）。它同時模擬 IINACT
執行期的 opcodeKeyTable 長度偵測（必須＝取模數×4）與 ZoneDown 特徵碼第 3 個命中是否仍是同一支函式。

7.3（`2026.11.05.0000.0000`）的結果（2026-11-17 兩支工具逐筆一致、0 衝突；細節見 IINACT 該次 commit 訊息）：

| 名稱 | 7.3（7.25） | 名稱 | 7.3（7.25） |
|---|---|---|---|
| StatusEffectList | 0x353（0x300） | ActorControl | 0x399（0x325） |
| StatusEffectList2（博茲雅變體） | 0x17F（0x352） | ActorControlSelf | 0x20A（0x111） |
| StatusEffectList3 | 0x181（0x16E） | ActorControlTarget | 0x317（0x25A） |
| BossStatusEffectList | 0x29D（0x1EC） | UpdateHpMpTp | 0x24D（0x38F） |
| StatusEffectListForay3（新月島） | 0x295（0x19D） | PlayerSpawn | 0x09F（0x37C） |
| Ability1 / 8 / 16 | 0x368 / 0x14F / 0x0AF | NpcSpawn / NpcSpawn2 | 0x0C6 / 0x3D9 |
| Ability24 / 32 | 0x26B / 0x0BA | ActorMove / ActorSetPos | 0x0DE / 0x3A9 |
| ActorCast | 0x0A6（0x35D） | ActorGauge | 0x3DB（0x0FD） |
| EffectResult / EffectResultBasic | 0x3E2 / 0x118 | PresetWaymark / Waymark | 0x24A / 0x3C9 |
| SystemLogMessage | 0x1E8（0x2CF） | | |

只在解混淆表出現的：ActionEffect02 0x08E、ActionEffect04 0x093、Examine 0x330、UpdateGearset 0x1A4、
UpdateParty 0x088、UnknownEffect01 0x2E1、UnknownEffect16 0x1B6；金鑰初始化 opcode 0x394 / 0x3B0、模式位元組 0xFA
（這三個常數 IINACT 執行期不讀：只有 Unscrambler 的 KeyGenerator7x 讀模式位元組，而沒有任何呼叫端用 KeyGenerator）。

> ⚠️ NpcSpawn / NpcSpawn2 的解混淆分支位元組相同；名字靠 payload 大小分（0x290 → NpcSpawn、0x400 → NpcSpawn2）。
> 同理 EffectResult 1/4/8/16、SystemLogMessage 1/2/4/8/16 共用同一個 case 本體，只能靠大小分辨，
> Machina 要的是最小的那個變體。

### 上游來源（僅供對照）

1. ravahn/machina 也維護 TraditionalChinese.txt（7.20 在台服改版後約 6~7 天才更新）
2. FFXIVOpcodes 或 TC 社群的分析

---

## 五、Binary 簽章分析（opcodes 以外的底層問題）

若 TC 遊戲大改版（major patch）後 plugin 崩潰，需重新確認：

### 5-1. `GenericDownSignature` 是否仍有效

**簽章**：`E8 ?? ?? ?? ?? 4C 8B 4F 10 8B 47 1C 45`

用 binary 搜尋工具（如 010 Editor 或 Python）在新版 `ffxiv_dx11.exe` 確認仍有 **3 個** match。

```python
import re
with open("ffxiv_dx11.exe", "rb") as f:
    data = f.read()
pattern = bytes.fromhex("4C8B4F108B471C45")
matches = [m.start() for m in re.finditer(re.escape(pattern), data)]
print(f"找到 {len(matches)} 個 match")  # 預期 3 個，ZoneDownHook 用 index [2]
```

> ⚠️ 3 個命中呼叫的是**三個不同**的函式（同一份樣板的三種連線），不是呼叫點收斂；
> IINACT 靠位址順序取第 3 個＝區域連線。7.25 仍成立（實機 log 裡有只會走區域連線的封包進來），
> 但這是「順序剛好沒變」，改版後要重看：hook 錯連線的症狀是 ACT 完全沒有戰鬥行、也沒有任何錯誤。
> 7.3 用 `iinact_tc_opcodes_crossver.py` 的 G 段確認：仍 3 個命中，三個目標依序對回 7.25 同一支函式（.pdata 25/25）。

### 5-2. `PacketDispatcher` vtable 位移是否仍正確

TC 的 `PacketDispatcher` struct 關鍵欄位（FFXIVClientStructs 定義）：

| 欄位 | Offset | 用途 |
|---|---|---|
| Key0 | 0x20 | TC key table[0] |
| Key1 | 0x24 | TC key table[1] |
| Key2 | 0x28 | TC key table[2] |
| GameRandom | 0x18 | 解混淆計算 |
| LastPacketRandom | 0x1C | 解混淆計算 |

若 FFXIV 大版本更新更動了 CharacterStruct layout，需重新確認這些 offset。

---

## 六、建置與驗證

```bash
# 建置
dotnet build IINACT/IINACT.csproj -c Release

# 預期結果：0 errors（3 個 pre-existing warnings 可忽略）
```

啟動後在 Dalamud log 中確認以下訊息：

```
[ZoneDownHookManager] 台服 2026.11.05.0000.0000：opcodeKeyTable 模組位移 0x21AD900、248 筆 int32（與這個版本的取模數一致）
[效果解密診斷] 監看中：ActionEffect01=0x0368、…
[效果解密診斷] 判定：未用槽 N 個解密後全為 0 ✅ 解密正確（…）      ← 第一次有 ActionEffect 時出現
```

不應出現：`不在本版 IINACT 的解混淆表內`（版本沒支援）、`Machina 台服表寫 0x…`（machina 子模組的表過期）、
`🔴 殘留`（解混淆常數對不上）、OverlayPlugin 的 `找不到對應的 resource opcode`（opcodes.jsonc 沒這個版本）。

```
```

---

## 七、已知限制與待確認事項

| 項目 | 狀態 | 說明 |
|---|---|---|
| 解混淆正確性 | ✅ 2026-08-13 已驗證 | 台服＝Unscrambler73 演算法 ＋ `.rdata` 靜態 `opcodeKeyTable`（簽章掃描取址）。10 筆實機封包向量重放通過：未用效果槽解密後全為 0、型別 0x1B StartActionCombo 的值等於解出來的 actionId。工具見 3-3 節 |
| 7.25 opcode | ✅ 實機確認 | 2026-09-29 離線推導；10-26～11-15 實機 log 14 次 `✅ 解密正確`、0 次殘留 |
| 7.3 opcode | ⚠️ 離線推導、待實機 ✅ | 2026-11-17 兩支工具交叉驗證（4-3 節）；表長已由 7.3 實機 log 證實（`opcodeKeyTableSize 3E0`＝248 筆）；ActionEffect 解密要等實機出現 `✅ 解密正確` 才算閉環 |
| OverlayPlugin CEDirector（7.25、7.3） | ⚠️ 未辨識 | `opcodes.jsonc` 刻意不放，只有這條自訂 log line 停用 |
| PacketDispatcher 初始化時序 | ⚠️ 未驗證 | Plugin 載入早期 `GetInstance()` 可能回傳 null |
| TC locale 在 cactbot overlay | ℹ️ 設計決策 | TC 沒有獨立 locale → fallback 到 English intl（`FFXIVProcessIntl` offset 正確） |
| FetchDependencies CN URL | ℹ️ 無需修改 | TC 使用 Global FFXIV_ACT_Plugin（iinact.com），非 cninact.diemoe.net |

---

## 八、快速 Checklist

### IINACT 更新

台服改版或跟進 upstream 修補後，依序確認：

- [ ] machina 子模組指向 `tc-7.30` 上要用的那顆 commit
- [ ] `IINACT/IINACT.json`：`DalamudApiLevel` = 13
- [ ] 所有 `.csproj`：`TargetFramework` = `net9.0-windows` / `net9.0`
- [ ] `Plugin.cs`：`SetRegion(GameRegion.TraditionalChinese)` 存在
- [ ] `FfxivActPluginWrapper.cs`：`ClientLanguage` switch 有 `TraditionalChinese` case
- [ ] `FfxivActPluginWrapper.cs`：`RegionID = Region.TraditionalChinese`
- [ ] `ZoneDownHookManager.cs`：`TcObfuscationTables` 有目前遊戲版本那一筆（`iinact_tc_opcodes_derive.py` 的 A 段）
- [ ] `TraditionalChinese.txt`：若遊戲有更版，換成同一支工具 D 段的值（machina 子模組先 commit，再更新 IINACT 的 gitlink）
- [ ] `OverlayPlugin.Core/resources/opcodes.jsonc`：TraditionalChinese 換成新版本字串與新值
- [ ] `dotnet build` 0 errors
- [ ] 遊戲啟動後 log 顯示 TC 初始化訊息
