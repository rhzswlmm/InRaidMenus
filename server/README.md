# InRaidMenus.Server — 战局内菜单服务端支持

配套客户端 mod：战局中打开 Tab 背包时在右侧嵌入仓库网格，商人/跳蚤用按钮打开原版全屏界面。

主功能：**战局结束时把客户端上报的仓库树合并回服务端档案**，让战局内的仓库操作（战利品入库、仓库物品拖进战局背包、买卖/上架带来的仓库变化）在战局结束后正确落盘，不丢失、不复制。

## 为什么需要它

SPT 4.1.6 原版在战局结束时只做两件事（`InRaidHelper.SetInventory`，`SPTarkov.Server.Core.Helpers.InRaid/InRaidHelper.cs:36`）：

- 删除服务器档案里的 `Equipment`、`QuestRaidItems` 根（:59-60），再用客户端 postRaidProfile 的装备树/任务战利品树替换（:61-68）；
- **仓库（stash）完全不处理**。

而战局内的物品移动是客户端本地的（战局控制器是 `Player.PlayerInventoryController`，仓库与战局背包同属 `Profile.Inventory`），移动请求不会即时到服务端。结果就是：

- 战利品拖进仓库 → 战局结束被丢弃（服务端不知道）；
- 仓库物品拖进战局背包 → 服务端仓库仍留着旧副本，装备树又加了同一件 → 复制。

服务端对四类请求没有任何“战局中禁止”的分支（唯一相关错误码 `PlayerInRaid=503002` 从未使用），所以不需要“放行”校验；缺少的是战局结束时的仓库合并。

## 实现

- Patch：`InRaidHelper.SetInventory` 的 postfix（`Patches/StashMergePatch.cs`），SPT 完成装备/任务物品替换后执行。
- 合并：`Services/StashMergeService.cs`
  1. 以 `serverProfile.Inventory.Stash` 为根，删除服务器 stash 子树（保留 stash 容器本身）；
  2. 以 `postRaidProfile.Inventory.Stash` 为根，取出客户端 stash 子树（BFS，含嵌套容器内容）；
  3. 把客户端子树加入服务器 Items；子树根的 `parentId` 改指向服务器 stash id（客户端/服务端 stash id 不同时自动映射）；已存在的 id 跳过（防重复）；
  4. 任何异常只记日志，不打断战局结束流程。
- 死亡分支：合并发生在 `HandlePostRaidPmc` 的 `DeleteInventory` 之前，而 `DeleteInventory` 只删除装备/任务物品（`InRaidHelper.cs:132-158`），仓库保留。
- 配置热加载：每次战局结束检查 `config.json` 的 mtime。

## 配置（`config.json`，默认值）

```json
{
  "mergeClientStashAtRaidEnd": true,
  "enableDepositRoute": false,
  "verboseLogging": false
}
```

| 键 | 默认 | 说明 |
| --- | --- | --- |
| `mergeClientStashAtRaidEnd` | `true` | 主开关。关掉即原版行为：仓库不合并，战局内仓库操作不持久化 |
| `enableDepositRoute` | `false` | 实验性 `POST /inraidmenus/stash/deposit`，默认关闭，见下 |
| `verboseLogging` | `false` | 输出合并细节（跳过的重复 id 等） |

## 路由（辅助）

```
GET /inraidmenus/ping
```

返回版本与当前开关状态：

```json
{ "mod": "InRaidMenus.Server", "version": "0.2.0",
  "mergeClientStashAtRaidEnd": true, "depositRouteEnabled": false,
  "depositEndpoint": "/inraidmenus/stash/deposit" }
```

### 实验性：`POST /inraidmenus/stash/deposit`（默认关闭）

带完整 Item JSON 入库，供旧环境/调试使用。默认 `enableDepositRoute=false` 时直接返回
`{ "success": false, "reason": "Deposit route is disabled ..." }`。

> 不要与仓库合并同时使用：合并以客户端 stash 树为准，只经 deposit 入库、但不在客户端 stash 树里的物品会被覆盖删除。

## 构建

```powershell
cd D:\sptmod\mods\InRaidMenus\server
dotnet build -c Release
# bin\Release\InRaidMenus.Server\InRaidMenus.Server.dll + config.json
# ReleaseZip\sptmod-InRaidMenus.Server-0.2.0.zip
```

## 部署

```
SPT_Runtime/user/mods/InRaidMenus.Server/InRaidMenus.Server.dll
SPT_Runtime/user/mods/InRaidMenus.Server/config.json
```

服务端日志出现下面两行即生效：

```
[InRaidMenus] Config: mergeClientStashAtRaidEnd=True enableDepositRoute=False verbose=False
[InRaidMenus] Loaded v0.2.0; mergeClientStashAtRaidEnd=True, enableDepositRoute=False, 1 patch(es) enabled.
```

战局结束后日志（存活时总会打印）：

```
[InRaidMenus] Raid-end stash merge for <sessionId>: server stash N item(s) -> client stash M item(s); removed R, added A, skipped S.
```

## 已验证（临时档案 + 构造 /client/match/local/end）

- 存活：客户端 stash id 改映射、仓库物品移入装备背包、战利品加入仓库 → 服务端仓库 463 件与客户端一致、战利品在仓库、被移走物品只在装备树出现 1 次、`duplicates=[]`；
- 死亡：`KILLED` 时仓库仍合并（新增战利品保留），装备按原版 `DeleteInventory` 清空，仓库不受影响；
- 关闭开关：仓库存量不变、客户端新增物品不写入（回到原版）；
- deposit 路由默认返回 disabled。

验证脚本：`../research/endraid-stash-merge-test.py`；分析报告：`../research/server-inraid-menus-analysis.md`。

## 限制 / 风险

- 合并语义是“客户端 stash 树整体替换服务端 stash 树”。若客户端上报空 stash 而服务端有物品，会清空仓库（会打 Warning）；这是权威数据语义，必要时可加“空 stash 不覆盖”开关。
- 其他 mod 若也在战局结束阶段向仓库写物品，写入时机早于本 postfix 会被替换、晚于则保留，需联合测试。
- 未在真实游戏客户端里跑完整 UI 链路；客户端 payload 是否始终携带完整 `_items`（含 stash）需实机确认一次。
- 不修改任何原版文件；部署时只新增 `user/mods/InRaidMenus.Server` 目录。
