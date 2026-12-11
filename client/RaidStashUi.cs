using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.InputSystem;
using EFT.InventoryLogic;
using EFT.InventoryLogic.Operations;
using EFT.UI;
using EFT.UI.Screens;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace InRaidMenus.Patches;

/// <summary>
/// Gives the raid stash screen (the vanilla lobby inventory screen opened through 角色) the same
/// stash controls the main menu has:
///
///   * the search tab (filters the stash contents),
///   * the sorting-table tab (整理台) and the per-container sort button,
///   * the other "lobby only" elements of the stash panel.
///
/// Vanilla only enables those when the stash's owner is a BackEndInventoryController
/// (SimpleStashPanel.Show -> `owner is BackEndInventoryController`, InitSearch/InitSortingTable/
/// SetLobbyOnlyElementsStatus), and in a raid the stash is owned by the raid player's controller.
/// Instead of changing the owner (which would route the item moves back through the menu's backend
/// controller and break local raid operations again), the panel's own public API is driven here:
/// the tabs are switched on and wired to the vanilla handlers, and the sort panel is shown with the
/// raid controller. The item operations therefore stay local, like every other raid operation.
///
/// The sorting table itself is merged by the server mod at raid end (StashMergeService), so items
/// left on it are not lost when the raid ends.
/// </summary>
internal static class RaidStashUi
{
    public static bool IsActive { get; private set; }

    /// <summary>True only while our raid stash screen really is the current screen in a raid.</summary>
    public static bool IsShown
    {
        get
        {
            if (!IsActive || !Singleton<GameWorld>.Instantiated)
            {
                return false;
            }

            try
            {
                return EftScreenManager.Instance.RootScreenType == EEftScreenType.BattleUI
                       && EftScreenManager.Instance.CurrentScreenController is InventoryScreen.LobbyInventoryScreenController;
            }
            catch
            {
                return false;
            }
        }
    }

    private static SimpleStashPanel _boundPanel;
    private static Action _searchUnsubscribe;
    private static Action _sortingTableUnsubscribe;

    private static GameObject _switchCanvas;
    private static int _framesWithoutScreen;

    public static void Begin()
    {
        IsActive = true;
        _framesWithoutScreen = 0;
    }

    public static void End()
    {
        IsActive = false;
        Unbind();
        DestroyNearbySwitchButton();
        RaidStashContext.Unbind();
    }

    /// <summary>Watchdog: drop the UI if the screen never became current (failed show, etc.).</summary>
    public static void Tick()
    {
        if (!IsActive)
        {
            return;
        }

        if (IsShown)
        {
            _framesWithoutScreen = 0;
            return;
        }

        _framesWithoutScreen++;
        if (_framesWithoutScreen > 300)
        {
            End();
        }
    }


    private static UnityEngine.GameObject _dynamicMapCanvas;
    private static bool _dynamicMapResolved;
    private static bool _hidDynamicMap;

    /// <summary>
    /// DynamicMaps draws its raid map on its own canvas above the battle UI, so it covers every
    /// screen opened on top of the HUD (the raid backpack, traders, flea, hideout, ...). The user
    /// asked for it to stop covering the interface; hide the map canvas while any screen is open
    /// and give it back when the player is back on the HUD.
    /// </summary>
    public static void TickDynamicMap()
    {
        try
        {
            var manager = EftScreenManager.Instance;
            if (manager == null || manager.RootScreenType != EEftScreenType.BattleUI)
            {
                return;
            }

            var screen = manager.CurrentScreenController;
            var screenOpen = screen != null && screen.ScreenType != EEftScreenType.BattleUI;
            if (screenOpen)
            {
                HideDynamicMap();
            }
            else if (_hidDynamicMap)
            {
                ShowDynamicMap();
            }
        }
        catch (Exception e)
        {
            if (ModSettings.Verbose)
            {
                InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] dynamic map tick failed: " + e.Message);
            }
        }
    }

    private static void HideDynamicMap()
    {
        if (!_dynamicMapResolved)
        {
            _dynamicMapResolved = true;
            _dynamicMapCanvas = FindDynamicMapCanvas();
        }

        if (_dynamicMapCanvas == null)
        {
            return;
        }

        if (_dynamicMapCanvas.activeSelf)
        {
            _dynamicMapCanvas.SetActive(false);
            _hidDynamicMap = true;
            InRaidMenusPlugin.Log?.LogInfo("[InRaidMenus] hid the DynamicMaps overlay while a screen is open.");
        }
    }

    private static void ShowDynamicMap()
    {
        _hidDynamicMap = false;
        if (_dynamicMapCanvas == null)
        {
            return;
        }

        try
        {
            _dynamicMapCanvas.SetActive(true);
            InRaidMenusPlugin.Log?.LogInfo("[InRaidMenus] restored the DynamicMaps overlay after the screen closed.");
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] restoring the DynamicMaps overlay failed: " + e.Message);
        }
    }

    private static UnityEngine.GameObject FindDynamicMapCanvas()
    {
        try
        {
            var found = UnityEngine.GameObject.Find("DynamicMapsRaidCanvas");
            if (found != null)
            {
                return found;
            }
        }
        catch
        {
            // fall through to the component lookup
        }

        try
        {
            var type = Type.GetType("DynamicMaps.UI.Components.MapPeekComponent, DynamicMaps");
            if (type == null)
            {
                return null;
            }

            foreach (var candidate in UnityEngine.Resources.FindObjectsOfTypeAll(type))
            {
                if (candidate is UnityEngine.Component component && component.gameObject != null)
                {
                    var parent = component.transform.parent;
                    return parent != null ? parent.gameObject : component.gameObject;
                }
            }
        }
        catch
        {
            // DynamicMaps is not installed
        }

        return null;
    }

    /// <summary>
    /// Stash items belong to the player: taking one out of the stash must not show "尚未搜索".
    /// ActiveSearchController.IsItemKnown only knows what was uncovered at raid start (equipment),
    /// so register the whole stash subtree as temporarily known.
    /// </summary>
    public static void MarkStashItemsKnown(InventoryController controller)
    {
        try
        {
            var player = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance.MainPlayer : null;
            var inventory = controller != null ? controller.Inventory : player?.InventoryController?.Inventory;
            var search = player?.InventoryController?.SearchController as ActiveSearchController;
            if (inventory == null || search == null)
            {
                return;
            }

            var count = 0;
            if (inventory.Stash != null)
            {
                foreach (var item in inventory.Stash.GetAllItems())
                {
                    search.SetItemAsTemporaryKnown(item);
                    count++;
                }
            }

            if (inventory.QuestStashItems != null)
            {
                foreach (var item in inventory.QuestStashItems.GetAllItems())
                {
                    search.SetItemAsTemporaryKnown(item);
                    count++;
                }
            }

            if (count > 0)
            {
                InRaidMenusPlugin.Log?.LogInfo("[InRaidMenus] marked " + count + " stash item(s) as known.");
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] marking stash items known failed: " + e.Message);
        }
    }

    private static void DestroyNearbySwitchButton()
    {
        if (_switchCanvas == null)
        {
            return;
        }

        try
        {
            UnityEngine.Object.Destroy(_switchCanvas);
        }
        catch
        {
            // already gone
        }

        _switchCanvas = null;
    }

    /// <summary>Close the stash screen and open the raid backpack, where Loot In Vicinity shows its nearby items.</summary>

    /// <summary>True only inside a real raid (root screen BattleUI), like RaidBottomBar.</summary>
    private static float _backpackScreenSeenAt = -99f;
    private static bool _backpackScreenWasCurrent;

    /// <summary>True while the raid backpack screen has just been opened (a second or so).</summary>
    public static bool IsBackpackScreenJustOpened =>
        Time.realtimeSinceStartup - _backpackScreenSeenAt < 1.2f;

    public static bool IsRaidBattleUi()
    {
        try
        {
            return EftScreenManager.Instance != null && EftScreenManager.Instance.RootScreenType == EEftScreenType.BattleUI;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasNearbyItemsMod
    {
        get
        {
            try
            {
                return BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey("com.softwyx.lootinvicinity");
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Tab in a raid. The default view is the nearby-items view when Loot In Vicinity is installed,
    /// otherwise the stash (as the user specified). An already open inventory screen closes first.
    /// </summary>
    public static InputNode.ETranslateResult HandleTabCommand()
    {
        try
        {
            var current = EftScreenManager.Instance != null ? EftScreenManager.Instance.CurrentScreenController : null;
            InRaidMenusPlugin.Log?.LogInfo(
                $"[InRaidMenus] Tab pressed (current={(current == null ? "none" : current.ScreenType.ToString())}, nearbyMod={HasNearbyItemsMod}).");
            if (current is InventoryScreen.LobbyInventoryScreenController)
            {
                // The stash screen is open: Tab leads to the nearby-items view (the default view),
                // or simply closes the screen when Loot In Vicinity is not installed.
                if (HasNearbyItemsMod)
                {
                    SwitchToNearbyItems();
                }
                else
                {
                    _ = EftScreenManager.Instance.TryReturnToKeyScreen();
                }

                return InputNode.ETranslateResult.BlockAll;
            }

            if (current is InventoryScreen.InventoryScreenController)
            {
                _ = EftScreenManager.Instance.TryReturnToKeyScreen();
                return InputNode.ETranslateResult.BlockAll;
            }

            if (HasNearbyItemsMod)
            {
                SwitchToNearbyItems();
            }
            else
            {
                MenuBridge.OpenMenuInventory();
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] Tab routing failed: " + e);
        }

        return InputNode.ETranslateResult.BlockAll;
    }

    public static void SwitchToNearbyItems()
    {
        var cursorPosition = CursorKeeper.Capture();

        try
        {
            InRaidMenusPlugin.Log?.LogInfo("[InRaidMenus] switching from the stash screen to the nearby-items view.");
            End();
            _ = EftScreenManager.Instance.TryReturnToKeyScreen();
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] closing the stash screen for the nearby view failed: " + e);
        }

        if (InRaidMenusPlugin.Instance != null)
        {
            InRaidMenusPlugin.Instance.StartCoroutine(OpenRaidBackpackAfterFrames(cursorPosition));
        }
    }

    private static IEnumerator OpenRaidBackpackAfterFrames(Vector2 cursorPosition)
    {
        for (var frame = 0; frame < 8; frame++)
        {
            yield return null;
        }

        try
        {
            var player = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance.MainPlayer : null;
            if (player == null)
            {
                yield break;
            }

            var owner = player.GetComponent<EftGamePlayerOwner>();
            if (owner == null)
            {
                InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] no player owner found; cannot open the raid backpack.");
                yield break;
            }

            owner.ShowInventoryScreen(
                () => player.SetInventoryOpened(false),
                player.HealthController,
                player.InventoryController,
                player.QuestController,
                player.AchievementsController,
                player.PrestigeController,
                null,
                EInventoryTab.Unchanged);

            CursorKeeper.RestoreWhenUnlocked(cursorPosition);
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] opening the raid backpack failed: " + e);
        }
    }

    private static void Unbind()
    {
        if (_searchUnsubscribe != null)
        {
            try
            {
                _searchUnsubscribe();
            }
            catch
            {
                // the panel may already be destroyed
            }

            _searchUnsubscribe = null;
        }

        if (_sortingTableUnsubscribe != null)
        {
            try
            {
                _sortingTableUnsubscribe();
            }
            catch
            {
                // the panel may already be destroyed
            }

            _sortingTableUnsubscribe = null;
        }

        _boundPanel = null;
    }

    /// <summary>Switch the search tab on and wire it to the vanilla handler.</summary>
    public static void BindSearch(SimpleStashPanel panel)
    {
        if (panel == null || panel._searchTab == null)
        {
            return;
        }

        if (ReferenceEquals(_boundPanel, panel) && _searchUnsubscribe != null)
        {
            return;
        }

        Unbind();
        _boundPanel = panel;

        try
        {
            panel._searchTab.gameObject.SetActive(true);
            if (panel._header != null)
            {
                panel._header.SetActive(false);
            }

            _searchUnsubscribe = panel._searchTab.OnStateChange.Subscribe(panel.SearchHandler);
            panel._searchTab.Show(ToggleEFT.EToggleState.Off);
            InRaidMenusPlugin.Log?.LogInfo("[InRaidMenus] raid stash screen: search tab enabled.");
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] enabling the stash search tab failed: " + e.Message);
        }
    }

    /// <summary>Switch the sorting-table tab (整理台) on and wire it to the vanilla handler.</summary>
    public static void BindSortingTable(SimpleStashPanel panel)
    {
        if (panel == null || panel._sortingTableTab == null)
        {
            return;
        }

        if (ReferenceEquals(_boundPanel, panel) && _sortingTableUnsubscribe != null)
        {
            return;
        }

        Unbind();
        _boundPanel = panel;

        try
        {
            panel._sortingTableTab.gameObject.SetActive(true);
            _sortingTableUnsubscribe = panel._sortingTableTab.OnStateChange.Subscribe(panel.SortingTableTabSelectionChangedHandler);
            panel._sortingTableTab.Show(ToggleEFT.EToggleState.Off);
            InRaidMenusPlugin.Log?.LogInfo("[InRaidMenus] raid stash screen: sorting-table tab enabled.");
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] enabling the sorting-table tab failed: " + e.Message);
        }
    }

    /// <summary>Show the sort panel of the stash with the controller the panel was built with.</summary>
    public static void ShowSortPanel(SimpleStashPanel panel)
    {
        if (panel == null || panel._gridSortPanel == null)
        {
            return;
        }

        try
        {
            var item = ItemField?.GetValue(panel) as CompoundItem;
            var controller = ControllerField?.GetValue(panel) as InventoryController;
            if (item == null || controller == null)
            {
                return;
            }

            panel._gridSortPanel.Show(controller, item);
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] showing the stash sort panel failed: " + e.Message);
        }
    }

    private static readonly FieldInfo ItemField =
        typeof(SimpleStashPanel).GetField("_item", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>
    /// True when the stash is already owned by a backend controller (the normal lobby setup we use
    /// for the in-raid screen). In that case vanilla enables all the stash features itself and the
    /// forcing patches below must stay out of the way (a second subscription would open two search
    /// windows / two sorting tables).
    /// </summary>
    public static bool IsLobbyOwned(SimpleStashPanel panel)
    {
        try
        {
            var item = panel != null ? ItemField?.GetValue(panel) as CompoundItem : null;
            return item != null && item.Parent != null && item.Parent.GetOwner() is BackEndInventoryController;
        }
        catch
        {
            return false;
        }
    }

    private static readonly FieldInfo ControllerField =
        typeof(SimpleStashPanel).GetField("_inventoryController", BindingFlags.Instance | BindingFlags.NonPublic);

    // -----------------------------------------------------------------
    // "Stash" button in the raid backpack
    // -----------------------------------------------------------------

    private static GameObject _backpackCanvas;

    /// <summary>
    /// The stash screen has a "nearby items" button; the raid backpack needs the opposite one so
    /// the two views can be switched with a click. Shown only while the vanilla raid inventory
    /// screen (Tab) is the current screen.
    /// </summary>
    public static void TickBackpackButton()
    {
        try
        {
            if (!ModSettings.Enabled || !Singleton<GameWorld>.Instantiated)
            {
                DestroyBackpackButton();
                return;
            }

            var manager = EftScreenManager.Instance;
            if (manager == null
                || manager.RootScreenType != EEftScreenType.BattleUI
                || !(manager.CurrentScreenController is InventoryScreen.RaidInventoryScreenController))
            {
                _backpackScreenWasCurrent = false;
                DestroyBackpackButton();
                return;
            }

            if (!_backpackScreenWasCurrent)
            {
                _backpackScreenWasCurrent = true;
                _backpackScreenSeenAt = Time.realtimeSinceStartup;
            }

            CreateBackpackButton();
        }
        catch (Exception e)
        {
            if (ModSettings.Verbose)
            {
                InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] the raid backpack stash button failed: " + e.Message);
            }

            DestroyBackpackButton();
        }
    }

    private static void CreateBackpackButton()
    {
        if (_backpackCanvas != null)
        {
            return;
        }

        var source = Resources.FindObjectsOfTypeAll<DefaultUIButton>()
            .FirstOrDefault(button => button != null && button.gameObject.scene.IsValid());
        if (source == null)
        {
            return;
        }

        _backpackCanvas = new GameObject("InRaidMenus_StashSwitch", typeof(RectTransform));
        var canvas = _backpackCanvas.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 4000;

        var scaler = _backpackCanvas.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;

        _backpackCanvas.AddComponent<GraphicRaycaster>();

        var clone = UnityEngine.Object.Instantiate(source.gameObject, _backpackCanvas.transform);
        clone.name = "InRaidMenus_StashButton";
        clone.SetActive(true);

        var rect = (RectTransform)clone.transform;
        rect.anchorMin = new Vector2(1f, 1f);
        rect.anchorMax = new Vector2(1f, 1f);
        rect.pivot = new Vector2(1f, 1f);
        rect.sizeDelta = new Vector2(190f, 34f);
        rect.anchoredPosition = new Vector2(-450f, -14f);

        var button = clone.GetComponent<DefaultUIButton>();
        if (button == null)
        {
            UnityEngine.Object.Destroy(clone);
            DestroyBackpackButton();
            return;
        }

        button.SetIcon(null);
        if (button._iconContainer != null)
        {
            button._iconContainer.SetActive(false);
        }

        if (button._sizeLabel != null)
        {
            button._sizeLabel.gameObject.SetActive(false);
        }

        button.SetRawText("仓库", 16);
        button.OnClick.AddListener(OpenStashFromBackpack);

        InRaidMenusPlugin.Log?.LogInfo("[InRaidMenus] showing the stash button on the raid backpack.");
    }

    private static void DestroyBackpackButton()
    {
        if (_backpackCanvas == null)
        {
            return;
        }

        try
        {
            UnityEngine.Object.Destroy(_backpackCanvas);
        }
        catch
        {
            // already gone
        }

        _backpackCanvas = null;
    }

    private static void OpenStashFromBackpack()
    {
        try
        {
            InRaidMenusPlugin.Log?.LogInfo("[InRaidMenus] switching from the raid backpack to the stash screen.");
            DestroyBackpackButton();
            MenuBridge.OpenMenuInventory();
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] opening the stash screen from the raid backpack failed: " + e);
        }
    }
}

/// <summary>The stash panel hides its lobby-only elements in raid; switch them back on.</summary>
[HarmonyPatch(typeof(SimpleStashPanel), nameof(SimpleStashPanel.SetLobbyOnlyElementsStatus))]
internal static class StashPanelLobbyElementsPatch
{
    [HarmonyPostfix]
    private static void Postfix(SimpleStashPanel __instance)
    {
        if (!RaidStashUi.IsShown || RaidStashUi.IsLobbyOwned(__instance) || __instance?._lobbyOnlyElements == null)
        {
            return;
        }

        try
        {
            foreach (var element in __instance._lobbyOnlyElements)
            {
                if (element != null)
                {
                    element.SetActive(true);
                }
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] enabling the stash lobby elements failed: " + e.Message);
        }
    }
}

/// <summary>The search tab is gated on the stash owner being a backend controller; force it.</summary>
[HarmonyPatch(typeof(SimpleStashPanel), nameof(SimpleStashPanel.InitSearch))]
internal static class StashPanelSearchPatch
{
    [HarmonyPostfix]
    private static void Postfix(SimpleStashPanel __instance, ItemsPanel.EItemsTab tab)
    {
        if (!RaidStashUi.IsShown || RaidStashUi.IsLobbyOwned(__instance) || tab != ItemsPanel.EItemsTab.Gear)
        {
            return;
        }

        RaidStashUi.BindSearch(__instance);
    }
}

/// <summary>The sorting-table tab is gated the same way; force it.</summary>
[HarmonyPatch(typeof(SimpleStashPanel), nameof(SimpleStashPanel.InitSortingTable))]
internal static class StashPanelSortingTablePatch
{
    [HarmonyPostfix]
    private static void Postfix(SimpleStashPanel __instance, ItemsPanel.EItemsTab tab)
    {
        if (!RaidStashUi.IsShown || RaidStashUi.IsLobbyOwned(__instance) || tab != ItemsPanel.EItemsTab.Gear)
        {
            return;
        }

        RaidStashUi.BindSortingTable(__instance);
    }
}

/// <summary>The sort panel is only shown when the controller allows sorting; force it.</summary>
[HarmonyPatch(typeof(SimpleStashPanel), nameof(SimpleStashPanel.InitSorting))]
internal static class StashPanelSortPatch
{
    [HarmonyPostfix]
    private static void Postfix(SimpleStashPanel __instance, ItemsPanel.EItemsTab tab)
    {
        if (!RaidStashUi.IsShown || RaidStashUi.IsLobbyOwned(__instance) || tab != ItemsPanel.EItemsTab.Gear)
        {
            return;
        }

        RaidStashUi.ShowSortPanel(__instance);
    }
}

/// <summary>
/// The stash panel and the grid windows ask the controller whether sorting is allowed; only the
/// backend controller answers yes. While the raid stash screen is open the answer is forced to yes
/// (the sort operation itself still runs through the raid controller and therefore locally).
/// </summary>
[HarmonyPatch(typeof(InventoryController), nameof(InventoryController.IsAllowedToSort))]
internal static class StashSortAllowedPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref bool __result)
    {
        if (!__result && RaidStashUi.IsShown)
        {
            __result = true;
        }
    }
}

/// <summary>
/// Third-party stash tools (e.g. StashManagementHelper's sort) call
/// InventoryController.TryRunNetworkTransaction and expect the transaction to finish synchronously;
/// they skip it otherwise ("Inventory transaction did not complete synchronously"). The raid
/// player's controller defers every operation by one frame (SinglePlayerInventoryController.
/// ExecuteAsync -> await Task.Yield()) to keep the main thread free, so those tools silently break
/// in the raid stash screen. While our stash screen is open the operation is executed right away
/// (AbstractOperation.Execute is synchronous on the main thread; the callback runs immediately
/// because AsyncWorker.RunInMainTread executes inline on the main thread), which is exactly how the
/// controller behaves outside of raid. Large operations may cause a short hitch, which is why this
/// is limited to the stash screen.
/// </summary>
[HarmonyPatch(typeof(Player.SinglePlayerInventoryController), nameof(Player.SinglePlayerInventoryController.Execute))]
internal static class SynchronousRaidInventoryTransactionPatch
{
    [HarmonyPrefix]
    private static bool Prefix(Player.SinglePlayerInventoryController __instance, EFT.InventoryLogic.Operations.AbstractOperation operation, Callback callback)
    {
        if (!RaidStashUi.IsShown || __instance == null || operation == null)
        {
            return true;
        }

        // The backpack's own discard (Throwing into the raid) runs through the normal
        // SinglePlayerInventoryController.ExecuteAsync with its frame yield; running the throw
        // inline here changed the world spawn (the item left the stash but never appeared on the
        // ground). Keep the synchronous path for everything else (StashManagementHelper needs it).
        if (operation is EFT.InventoryLogic.Operations.ThrowOperation)
        {
            return true;
        }

        try
        {
            if (!__instance.CanExecute(operation))
            {
                // Let the controller handle the rejection as usual.
                return true;
            }

            operation.Execute(result =>
            {
                if (!result.Succeed)
                {
                    InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] synchronous stash operation failed: " + result.Error);
                }

                callback?.Invoke(result);
            });
            return false;
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] synchronous stash operation threw: " + e);
            return false;
        }
    }
}
