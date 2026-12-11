# In-Raid Menus

SPT 4.1.6 战局内菜单模组。把仓库与任务物品仓库并入 Tab 背包右侧面板，并复用游戏原版界面提供仓库搜索、商人、跳蚤市场、完整库存与藏身处设施入口。

## 组成

```
SPT_Runtime/user/mods/InRaidMenus.Server/
    InRaidMenus.Server.dll      服务端：战局结束时把客户端仓库、任务物品仓库树合并回服务端
    config.json
BepInEx/plugins/InRaidMenus/
    InRaidMenusClient.dll       客户端：右侧仓库面板、标签条、搜索、原版菜单入口
```

## 安装

1. 把压缩包解压到 SPT 根目录，即同时包含 `SPT_Runtime` 与 `BepInEx` 的那一层。
2. 启动服务端，再启动游戏。
3. 服务端日志出现 `[InRaidMenus] Loaded v0.3.0; mergeClientStashAtRaidEnd=True ...` 表示模组已加载。

## 用法

### 底部菜单任务栏

进入战局后按 Tab 打开背包，屏幕底部出现原版菜单任务栏：主菜单、藏身处、角色、商人、跳蚤市场、预设、手册、消息、设置、HISTORY。

- **角色**：打开主菜单的完整库存界面，左侧装备、右侧仓库、顶部搜索与整理、笔记页任务物品仓库。仓库物品拖出不再结算战利品或搜索经验。
- **商人、跳蚤市场、手册、预设、设置**：打开对应的原版界面。
- **藏身处**：打开“藏身处设施”窗口，复用原版设施列表与详情面板，显示等级、需求与升级按钮，可执行升级与安装。窗口关闭后原版设施界面归还藏身处，Vertical Hideout 的竖排设施与分类页签随原实例继续生效。
- **禁用项**：主菜单、退出、开始战局、重连在战局内不可用。

### 右侧面板

早期版本的自定义仓库与任务物品按钮条默认关闭，由 F12 的 `General/EnableRightSidePanel` 开启，开启后与 Loot In Vicinity 的“附近战利品”通过 SetActive 互斥切换。保持关闭时，Loot In Vicinity 的附近战利品面板沿用其原样显示。

## 原理

### 容器置空与缓存

游戏进图时会把 `Profile.Inventory.Stash`、`QuestStashItems` 等置空（`TarkovApplication.LocalGameCreate`）。客户端模组在置空前缓存、置空后写回，因此菜单库存界面、仓库搜索与战局结束时的上报都能看到真实容器。

### 仓库合并

战局内的物品移动是客户端本地行为：`Player.PlayerInventoryController` 直接修改同一份 `Profile.Inventory`，服务端在战局过程中看不到仓库变动。

SPT 原版战局结束只合并装备与任务物品（`InRaidHelper.SetInventory`），不合并仓库。本模组在服务端为 `SetInventory` 添加 postfix，用客户端战局结束时上报的仓库树与任务物品仓库树整体替换服务端对应子树。

客户端上报的 `InventoryDescriptor` 由 `OnJSONSerializing` 生成，包含 `Equipment`、`Stash`、`QuestRaidItems`、`QuestStashItems`、`SortingTable` 等整棵物品树。

### 战利品经验

原版 `StatisticsManager.OnGrabLoot` 对任何进入玩家背包的物品结算经验，而战局开始时只把装备树标记为已知。本模组在统计会话开始时把仓库与任务物品仓库内的物品一并标记为已知，避免从仓库拖出物品时误给经验。

### 底部任务栏与路由

任务栏复用 `PreloaderUI.MenuTaskBar`。该对象常驻（DontDestroyOnLoad），战局中仍然存在，只是被 BattleUI 隐藏。本模组在背包界面重新显示它，并拦截 `MainMenuShowOperation.ShowScreen` 做路由：角色走完整库存界面，商人、跳蚤市场、藏身处走本模组实现，手册、设置、消息、预设交给原版屏幕管理器，主菜单、退出、开始战局、重连被拦截。

### 菜单界面复用

客户端拦截进图时的 `DestroyImmediate(MenuUI)`（由 F12 开关控制），并恢复 `MainMenuShowOperation.Unsubscribe` 清空的菜单 health 控制器，之后用原版屏幕控制器显示界面；关闭界面后屏幕管理器恢复 BattleUI。

### 藏身处设施窗口

藏身处整屏入口会加载 3D 场景、创建 `HideoutGame` 并替换 `Singleton<GameWorld>`，战局内不可用。设施窗口改为把 `CommonUI.HideoutScreenOverlay` 中的原版 `AreasPanel` 与 `AreaScreenSubstrate` 实例临时搬进窗口，关闭时还原。

升级按钮沿用原版 `HideoutScreenOverlay.ActionButtonClickedHandler` → `AreaData.UpgradeAction()`，升级前调用 `HideoutRepresentation.method_24()` 刷新仓库材料缓存。搬运的是原实例而非新建副本，Vertical Hideout 的布局与页签组件因此随之生效。

## 行为

- 战局内捡到的战利品拖进仓库，战局结束后写入服务端仓库。
- 仓库物品拖进战局背包，服务端仓库同步移除，不会复制。
- 死亡时仓库内的物品保留，装备按原版清空。
- 关闭服务端 `mergeClientStashAtRaidEnd` 后完全回到原版行为，战局内的仓库改动不再持久化。

## 配置

### 客户端（F12）

| 项 | 默认 | 说明 |
| --- | --- | --- |
| `General/Enabled` | true | 总开关 |
| `General/EnableVanillaMenuBar` | true | 在战局背包界面显示原版底部菜单任务栏并路由按钮 |
| `General/EnableRightSidePanel` | false | 早期版本的右侧自定义仓库与任务物品按钮条 |
| `General/ShowStashTab` | true | 仅右侧面板启用时生效，显示仓库与任务物品标签 |
| `General/ShowNearbyTab` | true | 仅右侧面板启用时生效，显示附近战利品标签 |
| `General/DefaultToStash` | true | 仅右侧面板启用时生效，默认打开仓库页 |
| `Experimental/EnableInRaidTraderFlea` | false | 保活 MenuUI 并恢复菜单依赖，使原版菜单界面可用；使用底部任务栏前需开启 |
| `Debug/VerboseLogging` | false | 详细日志 |

### 服务端

配置文件：`SPT_Runtime/user/mods/InRaidMenus.Server/config.json`

| 项 | 默认 | 说明 |
| --- | --- | --- |
| `mergeClientStashAtRaidEnd` | true | 战局结束时合并客户端仓库树与任务物品仓库树，主功能 |
| `skipMergeWhenClientStashEmpty` | true | 客户端上报空容器而服务端有物品时跳过合并，避免误清空 |
| `enableDepositRoute` | false | 实验性 `/inraidmenus/stash/deposit` 路由，不要与合并同时使用 |
| `verboseLogging` | false | 详细日志 |

## 兼容性

### Loot In Vicinity

本模组不 patch Loot In Vicinity 的任何方法，也不修改其配置。右侧自定义面板默认关闭，Loot In Vicinity 的 Nearby Items 面板按原样显示在战局背包右侧。若手动开启 `General/EnableRightSidePanel`，本模组克隆同一个原版 Stash Panel 显示仓库，用 SetActive 互斥切换，并在 `SimpleStashPanel.Show` 的后置检查里防止它在仓库页重新显示。

### Vertical Hideout

目标版本见 sp-mod.com/mod/2530。藏身处设施窗口直接搬运 `HideoutScreenOverlay` 的原版 `AreasPanel` 与 `AreaScreenSubstrate` 实例，不新建、不替换这些组件，因此该模组的竖排布局与分类页签在窗口内同样生效。关闭窗口时两个实例被放回原父节点与 RectTransform，主菜单藏身处不受影响。

## 限制与风险

- 商人、角色、跳蚤市场、手册等原版界面采用“保活 MenuUI + 恢复菜单依赖”的实验方案，需开启 `Experimental/EnableInRaidTraderFlea`。可能出现输入冲突、菜单残留或返回后 HUD 异常；异常时用 Alt+F4 退出，档案不会损坏。
- 这些界面使用菜单自己的 `OfflineInventoryController` 操作物品。战局内新捡到、服务端尚不认识的物品，经菜单界面移动可能失败或回滚。
- 藏身处升级窗口属于实验功能：升级经菜单控制器扣除仓库材料并调用服务端 `UpgradeZone`，计时与完成后的等级更新沿用原版协程。建议先在便宜设施上小步验证，重要操作前备份档案。
- 底部任务栏与战局背包底部的快捷栏可能视觉重叠，原版任务栏位于屏幕最底部。影响使用时可在 F12 关闭 `General/EnableVanillaMenuBar`。
- 合并语义是“客户端容器整体替换服务端容器”。若其它模组在战局结束阶段同时写同一容器，早于本 postfix 的写入会被替换，晚于本 postfix 的写入保留。
- 空仓库保护默认开启：客户端上报空容器而服务端有物品时跳过合并并输出 Warning，防止异常 payload 清空仓库。

## 卸载

删除 `SPT_Runtime/user/mods/InRaidMenus.Server` 与 `BepInEx/plugins/InRaidMenus` 两个文件夹。模组不修改任何原版文件。

## 构建

需要 .NET 10 SDK 与 NuGet 源中的 `SPTushonka.*` 4.1.6。

```bash
cd server
dotnet build -c Release

cd ../client
dotnet build -c Release -p:GameDir="D:\game\Client.1.0.6.5.46221"
```
