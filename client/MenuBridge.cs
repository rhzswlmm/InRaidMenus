using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.HealthSystem;
using EFT.InventoryLogic;
using EFT.Trading;
using EFT.UI;
using EFT.UI.Ragfair;
using EFT.UI.Screens;
using HarmonyLib;
using UnityEngine;

namespace InRaidMenus;

/// <summary>
/// Bridge to the vanilla menu screens (trader / flea market / menu inventory stash).
///
/// The vanilla screens live under MenuUI, which TarkovApplication destroys with
/// DestroyImmediate(MenuUI.gameObject) when a local raid starts (TarkovApplication.cs:3074).
/// MenuUiKeepAlive keeps that object alive (experimental switch), so the screens stay registered in
/// EftScreenManager and can be shown again from inside the raid.
///
/// The screen controllers are built with the menu's own dependencies (MainMenuShowOperation's
/// InventoryController / quest / achievement controllers), exactly like the menu builds them; the
/// only field TarkovApplication clears before the raid is MainMenuShowOperation._healthController
/// (Unsubscribe), so MenuUnsubscribeKeeper puts it back: the inventory screen's health panels and
/// the trader services tab need it.
///
/// Stash notes: the menu screens bind the profile's stash, which this mod restores at raid start
/// (StashRestore), so the screens see the real stash instead of null.
/// </summary>
internal static class MenuBridge
{
    private static FieldInfo _menuOperationField;

    /// <summary>
    /// The menu's OfflineHealthController, captured before MainMenuShowOperation.IsInSession sets
    /// it to null. Vanilla menu screens kept alive for the raid need it (health panels, services).
    /// </summary>
    public static OfflineHealthController CachedMenuHealth { get; private set; }

    public static void CacheMenuHealth(OfflineHealthController health)
    {
        if (health != null)
        {
            CachedMenuHealth = health;
        }
    }

    private static void LogInfo(string message)
    {
        var log = InRaidMenusPlugin.Log;
        if (log != null)
        {
            log.LogInfo("[InRaidMenus] " + message);
        }
    }

    private static void LogWarning(string message)
    {
        var log = InRaidMenusPlugin.Log;
        if (log != null)
        {
            log.LogWarning("[InRaidMenus] " + message);
        }
    }

    private static void LogError(string message, Exception e)
    {
        var log = InRaidMenusPlugin.Log;
        if (log != null)
        {
            log.LogError("[InRaidMenus] " + message + ": " + e);
        }
    }

    public static MainMenuShowOperation GetMenuOperation()
    {
        try
        {
            var app = SPT.Reflection.Utils.ClientAppUtils.GetMainApp();
            if (app == null)
            {
                LogWarning("TarkovApplication not found.");
                return null;
            }

            _menuOperationField ??= typeof(TarkovApplication).GetField(
                "_menuOperation", BindingFlags.Instance | BindingFlags.NonPublic);
            var operation = _menuOperationField?.GetValue(app) as MainMenuShowOperation;
            if (operation == null)
            {
                LogWarning("_menuOperation is null or unreadable.");
            }

            return operation;
        }
        catch (Exception e)
        {
            LogError("could not read the menu operation", e);
            return null;
        }
    }

    /// <summary>
    /// Every screen this mod opens from the bottom bar must sit directly on the BattleUI (key)
    /// screen in a raid. If it is queued on another menu screen instead (e.g. 角色 clicked while
    /// the trader screen is open), closing it - Tab and Escape both close the inventory screen -
    /// shows that previous screen again, so Tab appears to toggle between 角色 and 商人 instead of
    /// returning to the game. This helper closes the current menu screens down to BattleUI first.
    /// </summary>
    private static void ShowAtKeyScreen(string what, Action show)
    {
        try
        {
            var manager = EftScreenManager.Instance;
            var current = manager.CurrentScreenController;
            if (InRaidMenusPlugin.Instance == null
                || current == null
                || current.ScreenType == EEftScreenType.BattleUI)
            {
                show();
                return;
            }

            LogInfo($"returning to the game HUD before opening {what}.");
            var cursorPosition = InRaidMenus.Patches.CursorKeeper.Capture();
            InRaidMenusPlugin.Instance.StartCoroutine(CloseToBattleUiThenShow(show, cursorPosition));
        }
        catch (Exception e)
        {
            LogError($"could not prepare the screen for {what}", e);
            try
            {
                show();
            }
            catch (Exception inner)
            {
                LogError($"could not open {what}", inner);
            }
        }
    }

    private static IEnumerator CloseToBattleUiThenShow(Action show, Vector2 cursorPosition)
    {
        var manager = EftScreenManager.Instance;
        for (var frame = 0; frame < 240; frame++)
        {
            var atBattleUi = true;
            try
            {
                var current = manager.CurrentScreenController;
                atBattleUi = current == null || current.ScreenType == EEftScreenType.BattleUI;
                if (!atBattleUi)
                {
                    _ = current.TryCloseScreen();
                }
            }
            catch (Exception e)
            {
                LogError("closing a screen before opening the menu screen failed", e);
                break;
            }

            if (atBattleUi)
            {
                break;
            }

            yield return null;
        }

        // One more frame so the BattleUI screen has the input and the task bar state settled.
        yield return null;

        try
        {
            show();
        }
        catch (Exception e)
        {
            LogError("failed to open the requested menu screen", e);
        }

        // The HUD hop locked (and recentered) the cursor; put it back once the new screen shows it.
        InRaidMenus.Patches.CursorKeeper.RestoreWhenUnlocked(cursorPosition);
    }

    /// <summary>Vanilla trader screens (traders group). Optionally switches to the Tasks tab.</summary>
    public static void OpenTraderScreen(bool tasksMode)
    {
        ShowAtKeyScreen("the trader screen", () => OpenTraderScreenNow(tasksMode));
    }

    private static void OpenTraderScreenNow(bool tasksMode)
    {
        try
        {
            var operation = GetMenuOperation();
            if (operation == null)
            {
                return;
            }

            var session = operation.iEftSession;
            if (session == null)
            {
                LogWarning("session is null, cannot open the trader screen.");
                return;
            }

            var traders = session.Traders?
                .Where(trader => !trader.Settings.AvailableInRaid)
                .ToArray();
            if (traders == null || traders.Length == 0)
            {
                LogWarning("no menu traders available; cannot open the trader screen.");
                return;
            }

            var trader = traders[0];
            LogInfo($"opening vanilla trader screen (trader={trader.Id}, tasks={tasksMode}).");

            // Evidence for the in-raid quest reports: is the kept-alive quest controller bound to
            // the same Profile instance the raid player uses?
            try
            {
                var raidPlayer = GetRaidPlayer();
                var questController = operation._questController;
                var questProfile = questController != null ? questController.Profile : null;
                var raidProfile = raidPlayer != null ? raidPlayer.Profile : null;
                LogInfo("quest controller profile check: sameAsRaidProfile=" +
                        ReferenceEquals(questProfile, raidProfile) +
                        ", questProfile=" + (questProfile != null ? questProfile.Id : "none") +
                        ", raidProfile=" + (raidProfile != null ? raidProfile.Id : "none") + ".");
            }
            catch (Exception e)
            {
                LogWarning("quest controller profile check failed: " + e.Message);
            }

            var controller = new TraderScreensGroup.TraderScreenController(
                trader,
                traders,
                session.Profile,
                operation.InventoryController,
                operation._healthController,
                operation._questController,
                operation.achievementsController,
                session);

            controller.ShowScreen(EScreenState.Queued);

            if (tasksMode && InRaidMenusPlugin.Instance != null)
            {
                InRaidMenusPlugin.Instance.StartCoroutine(SwitchTraderScreenToTasks());
            }
        }
        catch (Exception e)
        {
            LogError("failed to open the trader screen", e);
        }
    }

    /// <summary>Vanilla flea market screen.</summary>
    public static void OpenFleaMarket()
    {
        ShowAtKeyScreen("the flea market", OpenFleaMarketNow);
    }

    private static void OpenFleaMarketNow()
    {
        try
        {
            var operation = GetMenuOperation();
            if (operation == null)
            {
                return;
            }

            var session = operation.iEftSession;
            if (session == null)
            {
                LogWarning("session is null, cannot open the flea market.");
                return;
            }

            LogInfo("opening vanilla flea market screen.");
            var controller = new TradingScreen.RagfairScreenController(
                session,
                operation._healthController,
                operation.InventoryController,
                operation._questController,
                operation.achievementsController,
                operation._ragfairSearch);

            controller.ShowScreen(EScreenState.Queued);
        }
        catch (Exception e)
        {
            LogError("failed to open the flea market", e);
        }
    }

    /// <summary>
    /// Vanilla menu inventory screen (stash + search + sorting + character tabs + quest items).
    /// Constructed directly instead of ShowScreen(EMenuType.Player): that entry uses
    /// ToggleScreen(EEftScreenType.Inventory), and while the in-raid Tab inventory is open the
    /// current screen already is Inventory, so ToggleScreen would simply close it.
    /// Showing the controller directly queues it on top of the raid inventory controller and
    /// returns to it when the screen is closed.
    /// </summary>
    public static void OpenMenuInventory()
    {
        ShowAtKeyScreen("the menu inventory", OpenMenuInventoryNow);
    }

    private static void OpenMenuInventoryNow()
    {
        try
        {
            var operation = GetMenuOperation();
            if (operation == null)
            {
                return;
            }

            var session = operation.iEftSession;
            if (session == null)
            {
                LogWarning("session is null, cannot open the menu inventory.");
                return;
            }

            // The vanilla stash features (search window, sorting table, sort panel, pin/lock mode
            // and the quick lock keys) are all gated on `stash owner is BackEndInventoryController`.
            // The screen therefore uses the menu's backend controller again, and its Execute is
            // redirected to a local execution while this screen is open (RaidStashBackendLocalPatch):
            // the UI sees the setup it was written for, the item changes stay client-side.
            InventoryController inventoryController = operation.InventoryController;
            IHealthController healthController = operation._healthController;

            var raidPlayer = GetRaidPlayer();
            if (raidPlayer != null && raidPlayer.HealthController != null)
            {
                healthController = raidPlayer.HealthController;
            }

            if (inventoryController?.Inventory == null || healthController == null)
            {
                LogWarning("no usable inventory/health controller, cannot open the stash screen.");
                return;
            }

            // Bind first: it may re-point the menu controller at the raid inventory (0.1.50), so
            // the stash has to be read afterwards or the panel would still get the old one.
            // Hand the stash/quest-item stash over to the backend controller for the time the
            // screen is open; RaidStashUi.End gives them back to the raid controller.
            InRaidMenus.Patches.RaidStashContext.Bind(
                inventoryController,
                raidPlayer != null ? raidPlayer.InventoryController : null);

            var stash = inventoryController.Inventory.Stash;
            if (stash == null)
            {
                LogWarning("the inventory has no stash, cannot open the stash screen.");
                return;
            }

            LogInfo(
                "opening vanilla lobby inventory screen (menu stash) as a queued screen " +
                $"(controller={inventoryController.GetType().Name}, health={healthController.GetType().Name}).");
            var controller = new RaidStashInventoryScreenController(
                session,
                healthController,
                inventoryController,
                operation._questController,
                operation.achievementsController,
                operation._prestigeController,
                stash,
                EInventoryTab.Gear);

            InRaidMenus.Patches.RaidStashUi.Begin();
            controller.OnClose += InRaidMenus.Patches.RaidStashUi.End;
            controller.LastSelectedTab = EInventoryTab.Gear;
            controller.ShowScreen(EScreenState.Queued);
        }
        catch (Exception e)
        {
            LogError("failed to open the menu inventory", e);
        }
    }

    private static Player GetRaidPlayer()
    {
        try
        {
            if (!Singleton<GameWorld>.Instantiated || Singleton<GameWorld>.Instance == null)
            {
                return null;
            }

            return Singleton<GameWorld>.Instance.MainPlayer;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Vanilla weapon preset screen. MainMenuShowOperation.ShowWeaponBuildScreen refuses to run
    /// while InGameStatus.InRaid is set, so the bottom bar button is routed here and the
    /// controller is built directly (same arguments as the vanilla method).
    /// </summary>
    public static void OpenEditBuildScreen()
    {
        ShowAtKeyScreen("the presets screen", OpenEditBuildScreenNow);
    }

    private static void OpenEditBuildScreenNow()
    {
        try
        {
            var operation = GetMenuOperation();
            if (operation == null)
            {
                return;
            }

            var session = operation.iEftSession;
            if (session == null)
            {
                LogWarning("session is null, cannot open the presets screen.");
                return;
            }

            if (operation.InventoryController == null)
            {
                LogWarning("menu inventory controller is missing, cannot open the presets screen.");
                return;
            }

            // ItemObserveScreen.Show turns every enabled scene light off (it expects the menu
            // lighting rig); in a raid that would darken the whole world. Remember them and put
            // them back once the screen is up.
            var lights = UnityEngine.Object.FindObjectsOfType<Light>()
                .Where(light => light != null && light.enabled)
                .ToArray();

            LogInfo("opening vanilla weapon preset screen (bypassing the in-raid guard).");
            var controller = new EditBuildScreen.EditBuildScreenController(
                null, operation.InventoryController, session);
            controller.OnClose += () =>
            {
                _ = session.FlushOperationQueue();
            };
            controller.ShowScreen(EScreenState.Queued);

            if (InRaidMenusPlugin.Instance != null && lights.Length > 0)
            {
                InRaidMenusPlugin.Instance.StartCoroutine(RestoreSceneLights(lights));
            }
        }
        catch (Exception e)
        {
            LogError("failed to open the presets screen", e);
        }
    }

    private static IEnumerator RestoreSceneLights(Light[] lights)
    {
        // The screen disables the lights while it is being prepared/shown.
        for (var frame = 0; frame < 5; frame++)
        {
            yield return null;
        }

        var restored = 0;
        foreach (var light in lights)
        {
            if (light != null && !light.enabled)
            {
                light.enabled = true;
                restored++;
            }
        }

        if (restored > 0)
        {
            LogInfo($"restored {restored} scene light(s) after the presets screen disabled them.");
        }

        // Safety net: if the presets screen never became visible it would still be the current
        // screen and block all input, i.e. look like a frozen game. Close it in that case.
        yield return null;
        try
        {
            if (EftScreenManager.Instance.CheckCurrentScreen(EEftScreenType.EditBuild)
                && EftScreenManager.Instance.TryGetScreen(EEftScreenType.EditBuild, out var screen)
                && (screen == null || !screen.gameObject.activeInHierarchy))
            {
                LogWarning("the presets screen is current but not visible in the raid; closing it to unblock input.");
                _ = EftScreenManager.Instance.TryReturnToKeyScreen();
            }
        }
        catch (Exception e)
        {
            LogError("checking the presets screen visibility failed", e);
        }
    }

    /// <summary>
    /// Vanilla stash search window (StashSearchWindow) over the given stash-like container. The
    /// raid ItemUiContext's own ShowStashSearchWindow hard-codes the profile's main Stash, so the
    /// window is opened directly with the container the right-side panel currently shows; it is
    /// still registered/queued in ItemUiContext so its close/escape behaviour matches vanilla.
    /// Drag operations use the raid controller, i.e. they are local in-raid operations.
    /// </summary>
    public static void OpenStashSearch(SimpleStashPanel hostPanel, InventoryController controller, CompoundItem stash)
    {
        try
        {
            if (hostPanel == null || controller == null || stash == null)
            {
                LogWarning("stash search: missing panel/controller/stash.");
                return;
            }

            var itemUiContext = ItemUiContext.Instance;
            if (itemUiContext == null)
            {
                LogWarning("stash search: ItemUiContext is null.");
                return;
            }

            var window = itemUiContext._stashSearchWindow;
            if (window == null)
            {
                LogWarning("stash search: StashSearchWindow prefab is not configured on ItemUiContext.");
                return;
            }

            var context = new ReferenceItemContext(EItemViewType.Inventory, hostPanel)
                .CreatePlayerSideChild(stash, false);
            var equipment = controller.Inventory != null ? controller.Inventory.Equipment : null;

            LogInfo($"opening vanilla stash search for {(stash.Template != null ? stash.Template.Name : stash.Id)} (stash {stash.Id}).");
            var windowContext = window.Show(stash, equipment, controller.Profile, controller, context);
            itemUiContext.RegisterWindow(window, windowContext);
        }
        catch (Exception e)
        {
            LogError("failed to open the stash search window", e);
        }
    }

    private static IEnumerator SwitchTraderScreenToTasks()
    {
        // ShowScreen is asynchronous (it first closes the current BattleUI screen), so wait until
        // the trader screen is the current screen, then one more frame so its tabs are initialized.
        var ready = false;
        for (var frame = 0; frame < 300 && !ready; frame++)
        {
            yield return null;
            ready = IsTraderScreenCurrent();
        }

        if (!ready)
        {
            LogWarning("trader screen did not become current in time; Tasks tab not selected.");
            yield break;
        }

        yield return null;
        SelectTasksTab();
    }

    private static bool IsTraderScreenCurrent()
    {
        try
        {
            return EftScreenManager.Instance.CheckCurrentScreen(EEftScreenType.Trader)
                   && EftScreenManager.Instance.TryGetScreen(EEftScreenType.Trader, out var screen)
                   && screen is TraderScreensGroup group
                   && group.gameObject.activeInHierarchy;
        }
        catch (Exception e)
        {
            LogError("while checking the trader screen", e);
            return false;
        }
    }

    private static void SelectTasksTab()
    {
        try
        {
            if (EftScreenManager.Instance.TryGetScreen(EEftScreenType.Trader, out var screen)
                && screen is TraderScreensGroup group)
            {
                group.SetMode(TraderScreensGroup.ETraderMode.Tasks);
                LogInfo("trader screen switched to the Tasks tab.");
            }
        }
        catch (Exception e)
        {
            LogError("failed while switching the trader screen to Tasks", e);
        }
    }
}

/// <summary>
/// TarkovApplication calls MainMenuShowOperation.Unsubscribe() when the local raid starts; it nulls
/// _healthController (and disposes the quest/prestige/dialog controllers). The vanilla screens kept
/// alive for in-raid use still need all of them: the inventory health panels, the trader services
/// tab, the trader Tasks tab (quest controller; a disposed controller no longer receives
/// conditional-status events, which is why the trader "!" badges stayed stale after accepting a
/// task), the tasks tab quest-item stash and the trader dialogs.
///
/// Only the Unsubscribe call that belongs to the raid start is shielded: the controllers are moved
/// out of the instance before the original method runs (it then sees null and skips the Dispose)
/// and put back afterwards. The later Unsubscribe in ComebackToMainMenu (raid end, menu rebuild)
/// runs normally and disposes them there, so nothing leaks into the next menu session.
/// </summary>
[HarmonyPatch(typeof(MainMenuShowOperation), nameof(MainMenuShowOperation.Unsubscribe))]
internal static class MenuUnsubscribeKeeper
{
    private static OfflineHealthController _cachedHealth;
    private static bool _raidStartPending;

    private static object _shieldedQuests;
    private static object _shieldedPrestige;
    private static object _shieldedDialog;

    /// <summary>Called from the LocalGameCreate prefix (raid start).</summary>
    public static void BeginRaidStartShield()
    {
        _raidStartPending = true;
    }

    [HarmonyPrefix]
    private static void Prefix(MainMenuShowOperation __instance)
    {
        try
        {
            _cachedHealth = __instance._healthController;
            MenuBridge.CacheMenuHealth(__instance._healthController);
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] menu unsubscribe prefix failed: " + e);
        }

        try
        {
            // The raid-start Unsubscribe runs while the menu is kept alive; the guard keeps a
            // stray later call (e.g. after the world was released) from being shielded.
            var raidStart = _raidStartPending && MenuUiKeepAlive.Held;
            _raidStartPending = false;
            if (!raidStart)
            {
                return;
            }

            _shieldedQuests = __instance._questController;
            _shieldedPrestige = __instance._prestigeController;
            _shieldedDialog = __instance._dialogController;
            __instance._questController = null;
            __instance._prestigeController = null;
            __instance._dialogController = null;

            if (_shieldedQuests != null || _shieldedPrestige != null || _shieldedDialog != null)
            {
                InRaidMenusPlugin.Log?.LogInfo(
                    "[InRaidMenus] kept the menu quest/prestige/dialog controllers alive for the raid " +
                    "(the vanilla menu screens use them; they are disposed when the menu is rebuilt after the raid).");
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] menu controller shield failed: " + e);
        }
    }

    [HarmonyPostfix]
    private static void Postfix(MainMenuShowOperation __instance)
    {
        try
        {
            if (__instance._healthController == null)
            {
                var health = _cachedHealth ?? MenuBridge.CachedMenuHealth;
                if (health != null)
                {
                    __instance._healthController = health;
                    InRaidMenusPlugin.Log?.LogInfo(
                        "[InRaidMenus] restored the menu health controller after Unsubscribe (vanilla menu screens need it in raid).");
                }
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] menu unsubscribe postfix failed: " + e);
        }

        try
        {
            if (_shieldedQuests != null && __instance._questController == null)
            {
                __instance._questController = (EFT.Quests.QuestControllerClientBackend)_shieldedQuests;
            }

            if (_shieldedPrestige != null && __instance._prestigeController == null)
            {
                __instance._prestigeController = (EFT.Prestige.PrestigeController)_shieldedPrestige;
            }

            if (_shieldedDialog != null && __instance._dialogController == null)
            {
                __instance._dialogController = (EFT.Dialogs.ClientDialogController)_shieldedDialog;
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] menu controller restore failed: " + e);
        }
        finally
        {
            _shieldedQuests = null;
            _shieldedPrestige = null;
            _shieldedDialog = null;
        }
    }
}

/// <summary>
/// MainMenuShowOperation.IsInSession = true (set by TarkovApplication.GamePrepare right before a
/// raid) nulls _healthController. Capture it before the setter runs so MenuUnsubscribeKeeper has
/// something to restore; the menu keeps its own health controller object for the kept-alive screens.
/// </summary>
[HarmonyPatch(typeof(MainMenuShowOperation), "set_IsInSession")]
internal static class MenuIsInSessionHealthCachePatch
{
    [HarmonyPrefix]
    private static void Prefix(MainMenuShowOperation __instance)
    {
        try
        {
            MenuBridge.CacheMenuHealth(__instance._healthController);
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] menu health cache failed: " + e);
        }
    }
}

/// <summary>
/// The raid variant of the menu stash screen: the same vanilla components, but built on the
/// raid player's local InventoryController. Item moves are then applied in the client only, the
/// same way the raid's own backpack screen applies them, instead of being sent to the server as
/// live transactions in the middle of the raid (which desyncs the server's in-raid profile and
/// the client's second controller).
///
/// The item context is EItemViewType.Inventory, exactly like the lobby stash screen. That is what
/// makes the vanilla search tab, the sorting-table tab and the real player-equipment layout (dogtag
/// slot hidden, secured-container slots visible) appear. The discard interaction is hidden again by
/// RaidStashDiscardGuardPatch, because a local discard in a raid would destroy the item for good.
/// </summary>
internal sealed class RaidStashInventoryScreenController : InventoryScreen.LobbyInventoryScreenController
{
    private readonly ItemContext _raidItemContext;

    public RaidStashInventoryScreenController(
        IEftSession session,
        IHealthController healthController,
        InventoryController inventoryController,
        EFT.Quests.QuestController questController,
        EFT.Achievements.AchievementsController achievementsController,
        EFT.Prestige.PrestigeController prestigeController,
        CompoundItem lootItem,
        EInventoryTab inventoryTab)
        : base(session, healthController, inventoryController, questController, achievementsController,
            prestigeController, lootItem, inventoryTab)
    {
        _raidItemContext = new InventorySelectableItemContext(EItemViewType.Inventory);
    }

    public override ItemContext ItemContext => _raidItemContext;

    public override bool ShowSortingTable => true;
}
