using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using BepInEx.Bootstrap;
using EFT;
using EFT.InventoryLogic;
using EFT.UI;
using UnityEngine;

namespace InRaidMenus;

/// <summary>
/// Builds and manages the right-side panel of the raid inventory:
/// a small tab bar (Stash / Quest items / Nearby Items) plus vanilla menu screen entries.
///
/// How it is attached:
///   ItemsPanel.Show() is patched (postfix); when it runs in raid with no loot container open,
///   the vanilla SimpleStashPanel ("Stash Panel", a child of Items Panel) is not used, so we
///   clone it (same parent, same rect, cloned art) and bind it to the real stash with the raid
///   InventoryController. Loot In Vicinity uses the very same original SimpleStashPanel for its
///   nearby stash, so switching tabs is just SetActive on the panel objects.
/// </summary>
internal static class RightPaneUi
{
    private enum EPaneTab
    {
        Stash,
        QuestStash,
        Nearby
    }

    private const string StashCloneName = "InRaidMenus_StashPanel";
    private const string QuestCloneName = "InRaidMenus_QuestStashPanel";
    private const string BarName = "InRaidMenus_TabBar";
    private const string LivPluginGuid = "com.softwyx.lootinvicinity";

    private static readonly FieldInfo StashPanelItemField =
        typeof(SimpleStashPanel).GetField("_item", BindingFlags.Instance | BindingFlags.NonPublic);

    private static GameObject _bar;
    private static GameObject _stashCloneGo;
    private static SimpleStashPanel _stashClone;
    private static GameObject _questCloneGo;
    private static SimpleStashPanel _questClone;
    private static SimpleStashPanel _original;
    private static ItemsPanel _panel;
    private static InventoryController _raidController;
    private static CompoundItem _stash;
    private static CompoundItem _questStash;
    private static DefaultUIButton _stashTabButton;
    private static DefaultUIButton _questTabButton;
    private static DefaultUIButton _nearbyTabButton;
    private static EPaneTab _tab = EPaneTab.Stash;
    private static bool _built;
    private static bool _nearbyAvailable;
    private static CompoundItem _lastLootItem;
    private static string _originalGridNameText;
    private static string _originalContainerNameText;
    private static bool _labelsManaged;
    private static bool _barPlacementLogged;

    public static bool StashTabSelected => _tab == EPaneTab.Stash;

    private static void Log(string message)
    {
        if (ModSettings.Verbose)
        {
            InRaidMenusPlugin.Log.LogInfo("[InRaidMenus] " + message);
        }
    }

    private static void LogWarning(string message)
    {
        InRaidMenusPlugin.Log.LogWarning("[InRaidMenus] " + message);
    }

    private static void LogInfo(string message)
    {
        InRaidMenusPlugin.Log.LogInfo("[InRaidMenus] " + message);
    }

    // -----------------------------------------------------------------
    // Entry points from the Harmony patches
    // -----------------------------------------------------------------

    /// <summary>ItemsPanel.Show prefix: remember whether a world loot container is open.</summary>
    public static void OnItemsPanelShowing(CompoundItem lootItem)
    {
        _lastLootItem = lootItem;
    }

    /// <summary>ItemsPanel.Show postfix.</summary>
    public static void OnItemsPanelShown(
        ItemsPanel panel,
        Task showTask,
        bool inRaid,
        InventoryController controller,
        ItemContext sourceContext,
        CompoundItem lootItem,
        ItemsPanel.EItemsTab currentTab)
    {
        if (!ModSettings.EnableRightSidePanel)
        {
            Teardown("right-side panel disabled");
            return;
        }

        if (lootItem != null)
        {
            Teardown("loot container opened");
            return;
        }

        if (!ModSettings.Enabled || !inRaid)
        {
            Teardown("not enabled / not raid");
            return;
        }

        if (controller is not Player.PlayerInventoryController)
        {
            // Another screen (menu inventory, trader, ...) is showing an ItemsPanel with its own
            // controller; remove our clone/bar instead of leaving them floating over that screen.
            Teardown("non-raid inventory controller " + (controller == null ? "<null>" : controller.GetType().Name));
            return;
        }

        if (panel == null)
        {
            return;
        }

        var host = InRaidMenusPlugin.Instance;
        if (host != null)
        {
            host.StartCoroutine(AttachAfterShow(host, panel, showTask, controller, sourceContext, currentTab));
        }
    }

    private static System.Collections.IEnumerator AttachAfterShow(
        MonoBehaviour host,
        ItemsPanel panel,
        Task showTask,
        InventoryController controller,
        ItemContext sourceContext,
        ItemsPanel.EItemsTab currentTab)
    {
        if (showTask != null)
        {
            while (!showTask.IsCompleted)
            {
                yield return null;
            }
        }

        // ItemsPanel.Show builds its layout over a couple of frames (SplitInFrames).
        yield return null;
        yield return null;

        if (panel == null || !panel.gameObject.activeInHierarchy)
        {
            yield break;
        }

        Build(panel, controller, sourceContext, currentTab);
    }

    /// <summary>SimpleStashPanel.Show postfix: keep Loot In Vicinity from re-showing its panel over ours.</summary>
    public static void OnSimpleStashShown(SimpleStashPanel panel)
    {
        if (!_built || panel == null || _original == null || panel != _original)
        {
            return;
        }

        if (_tab == EPaneTab.Nearby)
        {
            return;
        }

        if (_stashClone == null && _questClone == null)
        {
            return;
        }

        // Do not hide the panel while it is showing a world loot container.
        var boundItem = StashPanelItemField != null ? StashPanelItemField.GetValue(panel) as CompoundItem : null;
        if (_lastLootItem != null && ReferenceEquals(boundItem, _lastLootItem))
        {
            return;
        }

        // Loot In Vicinity re-shows its panel (and rewrites the title) on data changes; keep the
        // title blank so it does not reappear under our tab bar.
        HidePanelLabels(panel);

        if (panel.gameObject.activeSelf)
        {
            Log("hiding Loot In Vicinity panel while another tab is active.");
            panel.gameObject.SetActive(false);
        }
    }

    /// <summary>InventoryScreen.Close postfix.</summary>
    public static void OnInventoryClosed()
    {
        Teardown("inventory closed");
    }

    // -----------------------------------------------------------------
    // Build / teardown
    // -----------------------------------------------------------------

    private static void Build(
        ItemsPanel panel,
        InventoryController controller,
        ItemContext sourceContext,
        ItemsPanel.EItemsTab currentTab)
    {
        Teardown("rebuild");

        _panel = panel;
        _raidController = controller;

        _original = panel._simpleStashPanel;
        if (_original == null)
        {
            LogWarning("ItemsPanel._simpleStashPanel is null, cannot attach the right-side panel.");
            return;
        }

        _stash = controller.Inventory?.Stash;
        _questStash = controller.Inventory?.QuestStashItems;
        if (_stash == null)
        {
            LogWarning("raid inventory has no stash, cannot bind the stash panel.");
            return;
        }

        LogInfo(
            $"right-side panel build: stash {_stash.Id}, quest stash {(_questStash == null ? "<none>" : _questStash.Id.ToString())}, " +
            $"controller {controller.GetType().Name}, loot item {(_lastLootItem == null ? "<none>" : _lastLootItem.Id.ToString())}.");

        // The vanilla stash header (grid title + nickname) would sit under our tab bar; keep the
        // header row for the bar and blank its texts instead of hiding the row (hiding it could
        // shrink the panel layout and pull the grid up into the bar).
        CaptureAndHideOriginalLabels();

        _nearbyAvailable = ModSettings.ShowNearbyTab && IsLootInVicinityInstalled();
        var stashAvailable = ModSettings.ShowStashTab && _stash != null;
        var questAvailable = ModSettings.ShowStashTab && _questStash != null;

        if (!stashAvailable && !questAvailable && !_nearbyAvailable && !ModSettings.EnableTraderFlea)
        {
            Log("nothing to show (all tabs disabled).");
            return;
        }

        _tab = ModSettings.DefaultToStash && stashAvailable
            ? EPaneTab.Stash
            : (_nearbyAvailable ? EPaneTab.Nearby : (questAvailable ? EPaneTab.QuestStash : EPaneTab.Stash));

        if (stashAvailable)
        {
            try
            {
                _stashClone = CreateStashClone(_stash, StashCloneName, out _stashCloneGo);
                if (_stashClone == null)
                {
                    LogWarning("failed to clone the stash panel.");
                }
            }
            catch (Exception e)
            {
                LogWarning("failed to build the stash panel clone: " + e);
                DestroyClone(ref _stashCloneGo, ref _stashClone);
            }
        }

        if (questAvailable)
        {
            try
            {
                _questClone = CreateStashClone(_questStash, QuestCloneName, out _questCloneGo, hideMoney: true);
                if (_questClone == null)
                {
                    LogWarning("failed to clone the quest-item stash panel.");
                }
            }
            catch (Exception e)
            {
                LogWarning("failed to build the quest-item stash panel clone: " + e);
                DestroyClone(ref _questCloneGo, ref _questClone);
            }
        }

        // --- tab bar -----------------------------------------------------------
        try
        {
            BuildTabBar();
        }
        catch (Exception e)
        {
            LogWarning("failed to build the tab bar: " + e);
        }

        _built = true;
        ApplyTab();
    }

    /// <summary>Clone the vanilla stash panel and bind it to a stash-like container.</summary>
    private static SimpleStashPanel CreateStashClone(CompoundItem container, string cloneName, out GameObject cloneGo, bool hideMoney = false)
    {
        cloneGo = null;

        var parent = _original.transform.parent;
        cloneGo = UnityEngine.Object.Instantiate(_original.gameObject, parent);
        cloneGo.name = cloneName;

        var clone = cloneGo.GetComponent<SimpleStashPanel>();
        if (clone == null)
        {
            LogWarning("cloned stash panel has no SimpleStashPanel component.");
            UnityEngine.Object.Destroy(cloneGo);
            cloneGo = null;
            return null;
        }

        // PlayerInventoryController reassigns Inventory.Stash.CurrentAddress to the raid controller
        // in its constructor, but InventoryController only assigns the quest-item stash address when
        // it is null - and it is not null, it still points at the menu controller. Re-point it at
        // the raid controller so operations on quest-stash items stay local in-raid operations
        // instead of being sent to the server by the menu's backend controller.
        if (_questStash != null && ReferenceEquals(container, _questStash))
        {
            container.CurrentAddress = _raidController.CreateItemAddress();
        }

        var context = new ReferenceItemContext(EItemViewType.Inventory, clone)
            .CreatePlayerSideChild(container, false);

        // Bind the real stash through the raid controller so moves are processed as in-raid
        // operations. (Profile.Inventory is the same Inventory object the controller was built
        // over; see InventoryController ctor + Profile.InventoryInfo.)
        clone.Show(
            container,
            _raidController,
            context,
            true,
            null,
            SimpleStashPanel.EStashSearchAvailability.Unavailable,
            _raidController,
            ItemsPanel.EItemsTab.Gear);

        // SimpleStashPanel.Show always binds its money display to the main stash; for the
        // quest-item stash that would be the wrong amount, so hide it on that clone.
        if (hideMoney && clone._moneyCountPanel != null)
        {
            clone._moneyCountPanel.gameObject.SetActive(false);
        }

        cloneGo.SetActive(false);
        HidePanelLabels(clone);
        Log($"panel {cloneName} bound to {container.Id} via raid controller {_raidController.GetType().Name}.");
        return clone;
    }

    private static void DestroyClone(ref GameObject cloneGo, ref SimpleStashPanel clone)
    {
        if (cloneGo != null)
        {
            UnityEngine.Object.Destroy(cloneGo);
            cloneGo = null;
        }

        clone = null;
    }

    private static void BuildTabBar()
    {
        var items = new List<(string Text, Action OnClick, Func<bool> IsActive, bool IsTab)>();

        if (_stashClone != null)
        {
            items.Add(("仓库", () => SetTab(EPaneTab.Stash), () => _tab == EPaneTab.Stash, true));
        }

        if (_questClone != null)
        {
            items.Add(("任务物品", () => SetTab(EPaneTab.QuestStash), () => _tab == EPaneTab.QuestStash, true));
        }

        if (_stash != null || _questStash != null)
        {
            items.Add(("搜索", () => MenuBridge.OpenStashSearch(_original, _raidController, ShownContainer()), null, false));
        }

        if (_nearbyAvailable)
        {
            items.Add(("附近战利品", () => SetTab(EPaneTab.Nearby), () => _tab == EPaneTab.Nearby, true));
        }

        if (ModSettings.EnableTraderFlea)
        {
            items.Add(("商人", () => MenuBridge.OpenTraderScreen(false), null, false));
            items.Add(("商人任务", () => MenuBridge.OpenTraderScreen(true), null, false));
            items.Add(("跳蚤", MenuBridge.OpenFleaMarket, null, false));
            items.Add(("完整仓库", MenuBridge.OpenMenuInventory, null, false));
        }

        items.Add(("藏身处", HideoutFacilitiesUi.Toggle, null, false));

        if (items.Count == 0)
        {
            return;
        }

        _bar = new GameObject(BarName, typeof(RectTransform));
        _bar.transform.SetParent(_original.transform, false);

        for (var i = 0; i < items.Count; i++)
        {
            var entry = items[i];
            var button = CloneButton(_bar.transform, entry.Text);
            if (button == null)
            {
                continue;
            }

            var onClick = entry.OnClick;
            button.OnClick.AddListener(() =>
            {
                try
                {
                    onClick();
                }
                catch (Exception e)
                {
                    InRaidMenusPlugin.Log.LogError("[InRaidMenus] button action failed: " + e);
                }
            });

            if (entry.IsTab)
            {
                switch (entry.Text)
                {
                    case "仓库":
                        _stashTabButton = button;
                        break;
                    case "任务物品":
                        _questTabButton = button;
                        break;
                    case "附近战利品":
                        _nearbyTabButton = button;
                        break;
                }
            }
        }

        LayoutButtons();
        LogInfo(
            $"tab bar built with {items.Count} button(s) (tab={_tab}, stash={_stashClone != null}, quest={_questClone != null}, nearby={_nearbyAvailable}).");
    }

    /// <summary>Spread the buttons evenly over the bar's width so they can never overflow the header.</summary>
    private static void LayoutButtons()
    {
        if (_bar == null)
        {
            return;
        }

        var buttons = _bar.GetComponentsInChildren<DefaultUIButton>(true);
        if (buttons.Length == 0)
        {
            return;
        }

        var count = buttons.Length;
        for (var i = 0; i < count; i++)
        {
            var rect = (RectTransform)buttons[i].transform;
            rect.anchorMin = new Vector2(i / (float)count, 0f);
            rect.anchorMax = new Vector2((i + 1) / (float)count, 1f);
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.offsetMin = new Vector2(2f, 1f);
            rect.offsetMax = new Vector2(-2f, -1f);
        }
    }

    private static DefaultUIButton CloneButton(Transform parent, string text)
    {
        var source = _panel != null ? _panel._backButton : null;
        if (source == null && _panel != null)
        {
            source = _panel.GetComponentsInChildren<DefaultUIButton>(true).FirstOrDefault();
        }

        if (source == null)
        {
            source = Resources.FindObjectsOfTypeAll<DefaultUIButton>()
                .FirstOrDefault(b => b != null && b.gameObject.activeInHierarchy);
        }

        if (source == null)
        {
            LogWarning("no DefaultUIButton template found, cannot create buttons.");
            return null;
        }

        var go = UnityEngine.Object.Instantiate(source.gameObject, parent);
        go.name = "InRaidMenus_Btn_" + text;
        go.SetActive(true);

        var rect = (RectTransform)go.transform;
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;

        var button = go.GetComponent<DefaultUIButton>();
        if (button == null)
        {
            UnityEngine.Object.Destroy(go);
            return null;
        }

        try
        {
            button.SetIcon(null);
            if (button._iconContainer != null)
            {
                button._iconContainer.SetActive(false);
            }

            if (button._sizeLabel != null)
            {
                button._sizeLabel.gameObject.SetActive(false);
            }

            button.SetRawText(text, 14);
        }
        catch (Exception e)
        {
            LogWarning("failed to set button text: " + e.Message);
        }

        return button;
    }

    private static CompoundItem ShownContainer()
    {
        return _tab == EPaneTab.QuestStash && _questStash != null ? _questStash : _stash;
    }

    private static void SetTab(EPaneTab tab)
    {
        if (tab == EPaneTab.Stash && _stashClone == null)
        {
            return;
        }

        if (tab == EPaneTab.QuestStash && _questClone == null)
        {
            return;
        }

        if (tab == EPaneTab.Nearby && !_nearbyAvailable)
        {
            return;
        }

        _tab = tab;
        ApplyTab();
    }

    private static void ApplyTab()
    {
        if (!_built)
        {
            return;
        }

        var showStash = _tab == EPaneTab.Stash && _stashCloneGo != null;
        var showQuest = _tab == EPaneTab.QuestStash && _questCloneGo != null;
        var showNearby = _tab == EPaneTab.Nearby && _nearbyAvailable && _original != null;

        if (_stashCloneGo != null)
        {
            _stashCloneGo.SetActive(showStash);
        }

        if (_questCloneGo != null)
        {
            _questCloneGo.SetActive(showQuest);
        }

        if (_original != null && _original.gameObject.activeSelf != showNearby)
        {
            _original.gameObject.SetActive(showNearby);
        }

        PlaceBar(showStash ? _stashClone : (showQuest ? _questClone : (showNearby ? _original : null)));

        SetTabButtonState(_stashTabButton, showStash);
        SetTabButtonState(_questTabButton, showQuest);
        SetTabButtonState(_nearbyTabButton, showNearby);
    }

    /// <summary>
    /// Parent the bar to the visible panel's header row and stretch it over that row, so it takes
    /// the place of the vanilla grid title instead of floating above the panel and overlapping it.
    /// </summary>
    private static void PlaceBar(SimpleStashPanel panel)
    {
        if (_bar == null)
        {
            return;
        }

        var target = panel ?? _original;
        if (target == null)
        {
            return;
        }

        // The panel root is the full-size rect; _header can be a tiny title box, so the bar is
        // parented to the panel and placed over the header strip explicitly.
        var parent = target.transform;

        var barRect = (RectTransform)_bar.transform;
        if (barRect.parent != parent)
        {
            barRect.SetParent(parent, false);
        }

        // The stash header's right end holds the money display; keep the bar off it.
        var rightReserve = 6f;
        if (target._moneyCountPanel != null && target._moneyCountPanel.gameObject.activeInHierarchy)
        {
            var moneyRect = target._moneyCountPanel.transform as RectTransform;
            if (moneyRect != null)
            {
                rightReserve = Mathf.Max(rightReserve, moneyRect.rect.width + 12f);
            }
        }

        barRect.SetAsLastSibling();
        barRect.anchorMin = new Vector2(0f, 1f);
        barRect.anchorMax = new Vector2(1f, 1f);
        barRect.pivot = new Vector2(0.5f, 1f);
        barRect.offsetMin = new Vector2(6f, -34f);
        barRect.offsetMax = new Vector2(-rightReserve, -2f);

        LayoutButtons();

        if (!_barPlacementLogged)
        {
            _barPlacementLogged = true;
            LogInfo($"tab bar placed: parent={parent.name}, size={barRect.rect.size}, moneyReserve={rightReserve}.");
        }
    }

    private static void SetTabButtonState(DefaultUIButton button, bool active)
    {
        if (button == null)
        {
            return;
        }

        try
        {
            button.Interactable = !active; // the selected tab is not clickable
        }
        catch (Exception e)
        {
            Log("failed to update tab button state: " + e.Message);
        }
    }

    public static void Teardown(string reason)
    {
        if (_bar != null)
        {
            UnityEngine.Object.Destroy(_bar);
            _bar = null;
        }

        DestroyClone(ref _stashCloneGo, ref _stashClone);
        DestroyClone(ref _questCloneGo, ref _questClone);

        if (_built)
        {
            Log("right-side panel removed: " + reason);
        }

        RestoreOriginalLabels();

        _stashTabButton = null;
        _questTabButton = null;
        _nearbyTabButton = null;
        _original = null;
        _panel = null;
        _raidController = null;
        _stash = null;
        _questStash = null;
        _built = false;
        _nearbyAvailable = false;
        _tab = EPaneTab.Stash;
        _barPlacementLogged = false;
    }

    // -----------------------------------------------------------------
    // Vanilla header text handling
    // -----------------------------------------------------------------

    private static void CaptureAndHideOriginalLabels()
    {
        if (_original == null || _labelsManaged)
        {
            return;
        }

        _originalGridNameText = _original._simpleGridName != null ? _original._simpleGridName.text : null;
        _originalContainerNameText = _original._containerName != null ? _original._containerName.text : null;
        _labelsManaged = true;
        HidePanelLabels(_original);
    }

    private static void HidePanelLabels(SimpleStashPanel panel)
    {
        if (panel == null)
        {
            return;
        }

        if (panel._simpleGridName != null)
        {
            panel._simpleGridName.text = string.Empty;
        }

        if (panel._containerName != null)
        {
            panel._containerName.text = string.Empty;
        }
    }

    private static void RestoreOriginalLabels()
    {
        if (!_labelsManaged)
        {
            return;
        }

        _labelsManaged = false;

        if (_original == null)
        {
            return;
        }

        if (_original._simpleGridName != null && _originalGridNameText != null)
        {
            _original._simpleGridName.text = _originalGridNameText;
        }

        if (_original._containerName != null && _originalContainerNameText != null)
        {
            _original._containerName.text = _originalContainerNameText;
        }

        _originalGridNameText = null;
        _originalContainerNameText = null;
    }

    // -----------------------------------------------------------------

    private static bool IsLootInVicinityInstalled()
    {
        try
        {
            return Chainloader.PluginInfos != null
                && Chainloader.PluginInfos.TryGetValue(LivPluginGuid, out var info)
                && info?.Instance != null;
        }
        catch
        {
            return false;
        }
    }
}
