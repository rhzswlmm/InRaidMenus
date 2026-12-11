# In-Raid Menus (SPT 4.1.6)

战局内把仓库、任务物品仓库并入 Tab 背包右侧面板，与 Loot In Vicinity 的“附近战利品”互斥切换；提供原版仓库搜索窗口，以及商人、商人任务、跳蚤市场、完整仓库（主菜单库存界面）、藏身处设施（只读）入口。界面优先复用塔科夫原版预制体与控制器。

## 组成

```
SPT_Runtime/user/mods/InRaidMenus.Server/
    InRaidMenus.Server.dll      服务端：战局结束时把客户端仓库 / 任务物品仓库树合并回服务端
    config.json
BepInEx/plugins/InRaidMenus/
    InRaidMenusClient.dll       客户端：右侧仓库/任务物品面板 + 标签条 + 搜索 + 原版菜单入口
```

## 安装

把压缩包解到 SPT 根目录（含 `SPT_Runtime` 与 `BepInEx` 的那层），启动服务端与游戏。
服务端日志出现 `[InRaidMenus] Loaded v0.3.0; mergeClientStashAtRaidEnd=True ...` 表示生效。

## 使用

1. 进战局，按 Tab 打开背包；屏幕底部出现游戏原版菜单任务栏（主菜单 / 藏身处 / 角色 / 商人 / 跳蚤市场 / 预设 / 手册 / 消息 / 设置 / HISTORY）。
2. 角色：打开主菜单的完整库存界面（左侧装备、右侧仓库、顶部搜索/整理、笔记页任务物品仓库）。仓库物品拖出不再结算“战利品/搜索经验”。
3. 商人 / 跳蚤市场 / 手册 / 预设 / 设置：打开对应的游戏原版界面。
4. 藏身处：打开“藏身处设施”窗口，复用游戏原版设施列表与详情面板（等级、需求、升级按钮），可以执行升级/安装；窗口关闭后原版设施界面归还藏身处。Vertical Hideout 的竖排设施与分类页签随原实例继续生效。
5. 主菜单 / 退出 / 开始战局 / 重连 等按钮在战局内被禁用（无意义或危险）。
6. 早期版本的右侧自定义仓库/任务物品按钮条默认关闭（F12 `General/EnableRightSidePanel` 可重新开启）；关闭时 Loot In Vicinity 的附近战利品面板保持原样。

## 原理

- 游戏进图时会把 `Profile.Inventory.Stash`、`QuestStashItems` 等置空（`TarkovApplication.LocalGameCreate`）。客户端 mod 在置空前缓存、置空后写回，因此菜单库存界面、仓库搜索和战局结束 payload 都能看到真实容器。
- 战局内物品移动是客户端本地的（战局背包控制器 `Player.PlayerInventoryController` 直接改同一份 `Profile.Inventory`），服务端在战局中看不到仓库变动。
- SPT 原版战局结束只合并装备与任务物品（`InRaidHelper.SetInventory`），不合并仓库。因此本 mod 在服务端给 `SetInventory` 加 postfix：用客户端战局结束时上报的仓库树、任务物品仓库树整体替换服务端对应子树。
- 客户端战局结束上报的 `InventoryDescriptor` 由 `OnJSONSerializing` 生成，包含 Equipment / Stash / QuestRaidItems / QuestStashItems / SortingTable 等整棵物品树。
- 战利品经验：原版 `StatisticsManager.OnGrabLoot` 对任何进入玩家背包的物品结算经验，战局开始时只把装备树标记为“已知”。本 mod 在统计会话开始时把仓库/任务物品仓库里的物品也标记为已知，避免从仓库拖出物品时误给经验。
- 底部任务栏复用 `PreloaderUI.MenuTaskBar`（DontDestroyOnLoad，战局中仍存在但被 BattleUI 隐藏）。本 mod 在背包界面重新显示它，并拦截 `MainMenuShowOperation.ShowScreen` 做路由：角色→完整库存界面、商人、跳蚤、藏身处走本 mod 的实现，手册/设置/消息/预设交给原版屏幕管理器；主菜单/退出/开战/重连被拦截。
- 菜单界面复用：客户端拦截进图时 `DestroyImmediate(MenuUI)`（F12 开关控制），并恢复 `MainMenuShowOperation.Unsubscribe` 清空的菜单 health 控制器，然后用原版屏幕控制器显示界面；关闭后屏幕管理器恢复 BattleUI。
- 藏身处：整屏入口会加载 3D 场景、创建 HideoutGame 并替换 `Singleton<GameWorld>`，战局内不可用。设施窗口改为把 `CommonUI.HideoutScreenOverlay` 里的 **原版** `AreasPanel` 与 `AreaScreenSubstrate` 实例临时搬进窗口，关闭时还原；升级按钮沿用原版 `HideoutScreenOverlay.ActionButtonClickedHandler` → `AreaData.UpgradeAction()`，升级前调用 `HideoutRepresentation.method_24()` 刷新仓库材料缓存。因为是原实例，Vertical Hideout 的布局与页签组件随之生效。

由此得到的行为：

- 战局里捡到的战利品拖进仓库 → 战局结束写入服务端仓库；
- 仓库物品拖进战局背包 → 服务端仓库同步移除，不会复制；
- 死亡时仓库里存的东西保留（装备按原版清空）；
- 关闭服务端 `mergeClientStashAtRaidEnd` 则完全回到原版行为（战局内仓库改动不持久化）。

## F12 配置（客户端）

| 项 | 默认 | 说明 |
| --- | --- | --- |
| General/Enabled | true | 总开关 |
| General/EnableVanillaMenuBar | true | 在战局背包界面显示原版底部菜单任务栏并路由按钮 |
| General/EnableRightSidePanel | false | 早期版本的右侧自定义仓库/任务物品按钮条（默认关闭） |
| General/ShowStashTab | true | （仅右侧面板启用时）显示仓库/任务物品标签 |
| General/ShowNearbyTab | true | （仅右侧面板启用时）显示附近战利品标签 |
| General/DefaultToStash | true | （仅右侧面板启用时）默认打开仓库页 |
| Experimental/EnableInRaidTraderFlea | false | 保活 MenuUI 并恢复菜单依赖，使原版菜单界面可用（使用底部任务栏前请打开） |
| Debug/VerboseLogging | false | 详细日志 |

## 服务端配置（SPT_Runtime/user/mods/InRaidMenus.Server/config.json）

| 项 | 默认 | 说明 |
| --- | --- | --- |
| mergeClientStashAtRaidEnd | true | 战局结束合并客户端仓库树和任务物品仓库树（主功能） |
| skipMergeWhenClientStashEmpty | true | 客户端上报空容器而服务端有物品时跳过合并，避免误清空 |
| enableDepositRoute | false | 实验性 `/inraidmenus/stash/deposit` 路由，默认关闭，不要与合并同时使用 |
| verboseLogging | false | 详细日志 |

## 与 Loot In Vicinity 的兼容

- 本 mod 不 patch Loot In Vicinity 的任何方法、不改它的配置。
- 右侧自定义面板默认关闭，Loot In Vicinity 的 Nearby Items 面板按原样显示在战局背包右侧。
- 如果手动开启 `General/EnableRightSidePanel`：本 mod 克隆同一个原版 Stash Panel 显示仓库，并用 SetActive 互斥切换，同时在 `SimpleStashPanel.Show` 后置检查里防止它在仓库页重新显示。

## 与 Vertical Hideout (sp-mod.com/mod/2530) 的兼容

- 藏身处设施窗口直接搬运 `HideoutScreenOverlay` 的原版 `AreasPanel` / `AreaScreenSubstrate` 实例，不新建、不替换这些组件，所以 Vertical Hideout 的竖排布局与分类页签在窗口里同样生效。
- 关闭窗口时两个实例会被放回原来的父节点和 RectTransform，主菜单藏身处不受影响。

## 已知风险与未验证项

1. 商人/角色/跳蚤/手册等原版界面采用“保活 MenuUI + 恢复菜单依赖”的实验方案（`Experimental → EnableInRaidTraderFlea`）；可能出现输入冲突、菜单残留或返回后 HUD 异常。异常时 Alt+F4，档案不会损坏。
2. 这些菜单界面使用菜单自己的 `OfflineInventoryController`（后端控制器）操作物品：战局内新捡到、服务端尚不认识的物品，通过菜单界面移动可能失败或回滚。
3. 藏身处升级窗口属于实验功能：升级会通过菜单控制器扣仓库材料并调用服务端 `UpgradeZone`；升级计时/完成后等级更新沿用原版协程。建议先用便宜设施小步验证，重要操作前备份档案。
4. 底部任务栏与战局背包底部的快捷栏可能有视觉重叠（原版任务栏位置在屏幕最底部）；如果影响使用可在 F12 关闭 `General/EnableVanillaMenuBar`。
5. 战局结束合并语义是“客户端容器整体替换服务端容器”：若其它 mod 在战局结束阶段同时写同一容器，写入早于本 postfix 会被替换，晚于则保留。
6. 空仓库保护默认开启：客户端上报空容器时跳过合并（会打 Warning），防止异常 payload 清空。

## 卸载

删除 `SPT_Runtime/user/mods/InRaidMenus.Server` 与 `BepInEx/plugins/InRaidMenus` 两个文件夹即可；不修改任何原版文件。

## 构建

```powershell
cd server
dotnet build -c Release
cd ..\client
dotnet build -c Release -p:GameDir="D:\game\Client.1.0.6.5.46221"
```

需要 .NET 10 SDK 与 NuGet（`SPTushonka.*` 4.1.6）。
