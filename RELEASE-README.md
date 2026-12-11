# In-Raid Menus 0.1.35（SPT 4.1.6）

在战局里直接使用主菜单的界面：完整仓库、商人、跳蚤市场、藏身处设施、手册、武器预设。所有界面复用游戏原版预制体与控制器，操作手感和主菜单一致。

## 安装

1. 退出游戏和服务端。
2. 把压缩包解压到 SPT 根目录（能看到 `SPT_Runtime` 和 `BepInEx` 的那一层），合并文件夹。
3. 启动服务端，再启动游戏。

解压后应当是这样：

```
BepInEx/plugins/InRaidMenus/InRaidMenusClient.dll
SPT_Runtime/user/mods/InRaidMenus.Server/InRaidMenus.Server.dll
SPT_Runtime/user/mods/InRaidMenus.Server/config.json
```

服务端日志出现 `[InRaidMenus] Loaded` 表示服务端生效；客户端日志出现 `com.sptmod.inraidmenus ... loaded; patches applied` 表示客户端生效。

## 环境与依赖

- SPT 4.1.6（EFT 0.16.9.40743）、BepInEx 5.4.x。
- 推荐安装 Loot In Vicinity（附近物品）。装了它：按 Tab 默认打开“附近物品”视图；没装：按 Tab 默认打开仓库。
- 可选兼容：StashManagementHelper（仓库整理策略，右键菜单保持它原本的样子）、Vertical Hideout（藏身处竖排布局会沿用）。

## 使用

- 按 Tab：打开库存界面，底部出现游戏原版菜单栏。Tab 在仓库界面会切到附近物品视图（装了 Loot In Vicinity 时），在背包界面会关闭界面。
- 底部栏：
  - 附近物品：切到战局背包的附近物品视图。
  - 角色：打开完整仓库界面（左侧装备、右侧仓库、顶部搜索页签与整理台页签、整理按钮、锁定/置顶按钮、特殊装备栏）。
  - 商人 / 跳蚤市场 / 手册 / 武器预设 / 设置 / 消息 / 历史：打开对应的游戏原版界面。
  - 藏身处：打开“藏身处设施”窗口，可查看等级、需求并执行升级/安装；点击需要原版屏幕的设施（例如仪式圈）会先关闭窗口，供奉完成后自动回到设施窗口。
- 仓库：搜索、整理台、自动整理（会弹原版确认框）、锁定/置顶（按钮、右键菜单、快捷键）、特殊装备栏都可正常使用。
- 从仓库往背包拖物品不会结算“战利品搜索经验”。
- 撤离/结束战局时，客户端仓库与任务物品仓库的变化会合并回服务端档案。

## 设置

配置文件：`BepInEx/config/com.sptmod.inraidmenus.cfg`（也可在游戏内 F12 菜单里改）。

- `General/Enabled`：总开关。
- `General/EnableVanillaMenuBar`：在战局里显示原版底部菜单栏。
- `Experimental/EnableInRaidTraderFlea`：**需要手动打开**才会启用商人、跳蚤、藏身处、手册、预设等原版菜单界面（通过战局期间保留菜单 UI 实现）。默认关闭。
- `Debug/VerboseLogging`：详细日志。

服务端配置：`SPT_Runtime/user/mods/InRaidMenus.Server/config.json`

- `mergeClientStashAtRaidEnd`：战局结束时合并客户端仓库（默认 true）。
- `verboseLogging`：服务端详细日志。

## 已知限制

- 仓库/任务仓库的改动在战局结束时才写回服务端；战局中途异常退出可能丢失尚未合并的改动。
- 仓库界面里禁用了“丢弃”（防止在战局中把物品本地删除且服务端不知情）。
- 需要游戏原版菜单 UI 存在；部分菜单美化 mod 会打印 `EnvironmentUISceneFactory GameObject not found` 的警告，不影响使用。
- 本包同时包含服务端和客户端，版本需要成对使用。

## 版本

- 客户端：0.1.35
- 服务端：0.3.2
