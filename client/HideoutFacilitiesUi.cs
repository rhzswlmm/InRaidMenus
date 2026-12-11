using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using Comfort.Common;
using EFT;
using EFT.Hideout;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.Screens;
using InRaidMenus.Patches;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace InRaidMenus;

/// <summary>
/// Hideout facilities window for the raid.
///
/// The real hideout screen cannot be opened in a raid (it loads the 3D hideout scene and replaces
/// Singleton&lt;GameWorld&gt;), so this window shows the game's own facilities UI instead.
///
/// The overlay instance under CommonUI is never activated in the menu, so its Awake has not run:
/// _areaSubstrate does not exist and Vertical Hideout's Awake postfix has not been applied. This
/// class therefore clones the whole overlay GameObject and activates the clone. Unity runs Awake
/// on the clone (instantiating the substrate and letting Vertical Hideout configure the clone's
/// AreasPanel) while the real overlay stays untouched. The clone is shown as a full-screen overlay
/// on top of the raid, i.e. the window is the vanilla hideout overlay UI itself - no custom frame,
/// title or background is drawn around it.
///
/// The vanilla control buttons that need the 3D hideout (enter hideout, night vision, generator,
/// customization, light switch) are hidden; the vanilla "return" button becomes the close button.
/// </summary>
internal static class HideoutFacilitiesUi
{
    private static GameObject _root;
    private static Sprite _whiteSprite;

    private static AreasPanel _areasPanel;
    private static AreaScreenSubstrate _substrate;
    private static bool _usingVanillaUi;
    private static bool _areaSelectedByUser;
    private static GameObject _overlayClone;

    // Return-to-hideout state machine: when a vanilla facility screen (ritual circle, item
    // transfer, mannequin) closes, the player must land back in the facilities window instead of
    // the HUD. 0 = idle, 1 = waiting for the facility screen to close, 2 = waiting for the menu
    // inventory to come back so the window can be rebuilt on top of it.
    private static int _reopenState;
    private static bool _sawFacilityScreen;
    private static bool _reopenRequestedInventory;
    private static float _reopenSince;

    private static void LogInfo(string message)
    {
        InRaidMenusPlugin.Log?.LogInfo("[InRaidMenus] " + message);
    }

    private static void LogWarning(string message)
    {
        InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] " + message);
    }

    private static void LogError(string message, Exception e)
    {
        InRaidMenusPlugin.Log?.LogError("[InRaidMenus] " + message + ": " + e);
    }

    public static bool IsOpen => _root != null;

    public static void Toggle()
    {
        if (_root != null)
        {
            Close();
            return;
        }

        Build();
    }

    public static void Tick()
    {
        TickReopen();

        if (_root == null)
        {
            return;
        }

        try
        {
            // The raid is gone: close the window (the clone is destroyed with it).
            if (!Singleton<GameWorld>.Instantiated)
            {
                Close();
                return;
            }

            // The screen that hosted the bottom bar was closed; do not leave the overlay over the HUD.
            var current = EftScreenManager.Instance.CurrentScreenController;
            if (current != null && current.ScreenType == EEftScreenType.BattleUI)
            {
                Close();
                return;
            }

            // The window belongs over the vanilla menu screens (the inventory/stash screen, the
            // trader, the flea market, ...) - the bottom bar opens it from all of them. Only a
            // screen that is not part of the menu (the sacrifice/transfer screen of a facility,
            // the escape menu, ...) is drawn behind our overlay canvas and must close the window
            // so the screen the player just asked for is actually visible.
            if (current != null && !IsMenuScreen(current.ScreenType))
            {
                CloseForVanillaScreen(current.GetType().Name + "/" + current.ScreenType);
                return;
            }

            if (Input.GetKeyDown(KeyCode.Escape))
            {
                Close();
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] hideout window tick failed: " + e.Message);
        }
    }

    private static bool IsMenuScreen(EEftScreenType screenType)
    {
        switch (screenType)
        {
            case EEftScreenType.Inventory:
            case EEftScreenType.Trader:
            case EEftScreenType.Traders:
            case EEftScreenType.FleaMarket:
            case EEftScreenType.EditBuild:
            case EEftScreenType.Handbook:
            case EEftScreenType.Settings:
                return true;
            default:
                return false;
        }
    }

    /// <summary>Close the window because a vanilla screen opened on top of the shared UI behind it.</summary>
    public static void CloseForVanillaScreen(string reason = null)
    {
        if (_root == null)
        {
            return;
        }

        LogInfo("closing the hideout window so the vanilla screen is visible" +
                (string.IsNullOrEmpty(reason) ? "" : " (" + reason + ")") + ".");
        _reopenState = 1;
        _sawFacilityScreen = false;
        _reopenRequestedInventory = false;
        _reopenSince = Time.realtimeSinceStartup;
        CloseInternal(false);
    }

    /// <summary>
    /// Brings the player back to the facilities window after a vanilla facility screen closed
    /// (donating to the ritual circle ends with ScreenController.CloseScreen(), which returns to the
    /// HUD in a raid - the player came from the window, so rebuild it over the menu inventory).
    /// </summary>
    private static void TickReopen()
    {
        if (_reopenState == 0)
        {
            return;
        }

        try
        {
            if (!Singleton<GameWorld>.Instantiated)
            {
                _reopenState = 0;
                return;
            }

            if (Time.realtimeSinceStartup - _reopenSince > 30f)
            {
                _reopenState = 0;
                return;
            }

            var current = EftScreenManager.Instance.CurrentScreenController;
            if (current == null)
            {
                return;
            }

            var screenType = current.ScreenType;
            if (_reopenState == 1)
            {
                if (screenType != EEftScreenType.BattleUI && !IsMenuScreen(screenType))
                {
                    _sawFacilityScreen = true;
                    return;
                }

                if (!_sawFacilityScreen)
                {
                    return;
                }

                _reopenState = 2;
                if (screenType == EEftScreenType.BattleUI && !_reopenRequestedInventory)
                {
                    _reopenRequestedInventory = true;
                    MenuBridge.OpenMenuInventory();
                }

                return;
            }

            if (IsMenuScreen(screenType) && !IsOpen)
            {
                _reopenState = 0;
                LogInfo("reopening the hideout window after the facility screen closed.");
                Build();
            }
        }
        catch (Exception e)
        {
            _reopenState = 0;
            LogWarning("the hideout window return failed: " + e.Message);
        }
    }


    /// <summary>
    /// AreaIcon components subscribe to the hideout production controllers and only unsubscribe in
    /// Close(). Destroying a hideout UI without closing it leaves dead delegates behind: the next
    /// StartProducing/CallWorkingStatusChanged runs them and throws NullReferenceException inside
    /// AreaIcon, which is what broke the ritual circle donation (and then spams
    /// ItemsProducerBase.Update with a duplicate key every frame, also when back in the menu).
    /// </summary>
    public static void CloseHideoutComponents(UnityEngine.GameObject root)
    {
        if (root == null)
        {
            return;
        }

        var closedIcons = 0;
        try
        {
            foreach (var icon in root.GetComponentsInChildren<EFT.Hideout.AreaIcon>(true))
            {
                try
                {
                    icon.Close();
                    closedIcons++;
                }
                catch
                {
                    // the icon is already gone
                }
            }
        }
        catch (Exception e)
        {
            LogWarning("closing the hideout area icons failed: " + e.Message);
        }

        try
        {
            foreach (var panel in root.GetComponentsInChildren<EFT.Hideout.AreasPanel>(true))
            {
                try { panel.Close(); } catch { }
            }
        }
        catch (Exception e)
        {
            LogWarning("closing the hideout areas panels failed: " + e.Message);
        }

        try
        {
            foreach (var substrate in root.GetComponentsInChildren<EFT.Hideout.AreaScreenSubstrate>(true))
            {
                try { substrate.Close(); } catch { }
            }
        }
        catch (Exception e)
        {
            LogWarning("closing the hideout substrates failed: " + e.Message);
        }

        if (closedIcons > 0)
        {
            LogInfo("unsubscribed " + closedIcons + " hideout area icon(s) before destroying the UI.");
        }
    }

    public static void Close()
    {
        CloseInternal(true);
    }

    private static void CloseInternal(bool clearReopen)
    {
        if (clearReopen)
        {
            _reopenState = 0;
            _sawFacilityScreen = false;
        }

        if (_root == null)
        {
            return;
        }

        _usingVanillaUi = false;

        try
        {
            CloseHideoutComponents(_root);
        }
        catch
        {
            // never let the cleanup stop the window from closing
        }

        _areasPanel = null;
        _substrate = null;
        _overlayClone = null;

        try
        {
            UnityEngine.Object.Destroy(_root);
        }
        catch (Exception e)
        {
            LogError("failed to destroy the hideout window", e);
        }

        _root = null;
        LogInfo("hideout facilities window closed.");
        RaidBottomBar.DeselectToggles();
    }

    private static void Build()
    {
        try
        {
            _areaSelectedByUser = false;
            BuildRoot();

            var vanilla = TrySetupVanillaUi();
            if (!vanilla)
            {
                BuildReadOnlyFallback();
            }

            LogInfo($"hideout facilities window opened (vanillaUI={vanilla}).");
        }
        catch (Exception e)
        {
            LogError("failed to build the hideout facilities window", e);
            Close();
        }
    }

    // -----------------------------------------------------------------
    // Window root (canvas + click-catcher)
    // -----------------------------------------------------------------

    private static void BuildRoot()
    {
        _root = new GameObject("InRaidMenus_HideoutFacilities", typeof(RectTransform));

        var canvas = _root.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        canvas.sortingOrder = 5000;

        var scaler = _root.AddComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;

        _root.AddComponent<GraphicRaycaster>();

        var dim = CreateImage(_root.transform, "Dim", new Color(0f, 0f, 0f, 0.55f));
        Stretch((RectTransform)dim.transform, Vector2.zero, Vector2.zero);
        var dimButton = dim.gameObject.AddComponent<Button>();
        dimButton.transition = Selectable.Transition.None;
        dimButton.onClick.AddListener(Close);
    }

    // -----------------------------------------------------------------
    // Vanilla overlay clone
    // -----------------------------------------------------------------

    private static bool TrySetupVanillaUi()
    {
        try
        {
            if (!MonoBehaviourSingleton<CommonUI>.Instantiated || !Singleton<HideoutRepresentation>.Instantiated)
            {
                LogWarning("CommonUI/HideoutRepresentation is not available; using the read-only list.");
                return false;
            }

            var source = MonoBehaviourSingleton<CommonUI>.Instance.HideoutScreenOverlay;
            if (source == null || source._areasPanel == null)
            {
                LogWarning("CommonUI has no hideout overlay; using the read-only list.");
                return false;
            }

            var operation = MenuBridge.GetMenuOperation();
            if (operation == null || operation.iEftSession == null || operation.InventoryController == null)
            {
                LogWarning("menu operation is not available; using the read-only list.");
                return false;
            }

            var representation = Singleton<HideoutRepresentation>.Instance;
            var areas = representation.AreaDatas?
                .Where(area => area != null && area.Template != null && area.Template.Enabled)
                .ToArray();
            if (areas == null || areas.Length == 0)
            {
                LogWarning("hideout representation has no enabled facilities; using the read-only list.");
                return false;
            }

            // Refresh the hideout's cached stash item list from the (restored) profile stash so
            // upgrade requirements resolve against the current stash contents.
            try
            {
                representation.method_24();
            }
            catch (Exception e)
            {
                LogWarning("hideout stash refresh failed: " + e.Message);
            }

            // The facility screens draw grids of these containers and throw on items without an
            // address, so make sure every restored hideout area stash is fully addressed.
            try
            {
                var repaired = 0;
                var areaStashes = operation.InventoryController.Inventory.HideoutAreaStashes;
                if (areaStashes != null)
                {
                    foreach (var stash in areaStashes.Values)
                    {
                        repaired += RepairAddresses(stash, operation.InventoryController);
                    }
                }

                if (repaired > 0)
                {
                    LogWarning("repaired " + repaired + " missing item address(es) in the hideout area stashes.");
                }
            }
            catch (Exception e)
            {
                LogWarning("repairing the hideout area stash addresses failed: " + e.Message);
            }

            var clone = CloneHideoutOverlay(source);
            if (clone == null)
            {
                LogWarning("could not clone the hideout overlay; using the read-only list.");
                return false;
            }

            var overlay = clone.GetComponent<HideoutScreenOverlay>();
            if (overlay == null)
            {
                LogWarning("the hideout overlay clone has no HideoutScreenOverlay component.");
                DestroyClone();
                return false;
            }

            var substrateField = typeof(HideoutScreenOverlay).GetField(
                "_areaSubstrate", BindingFlags.Instance | BindingFlags.NonPublic);
            var substrate = ReadSubstrate(overlay, substrateField);
            var areasPanel = overlay._areasPanel;
            if (substrate == null || areasPanel == null)
            {
                LogWarning(
                    $"the hideout overlay clone is incomplete (substrate={(substrate != null ? "found" : "missing")}, " +
                    $"areasPanel={(areasPanel != null ? "found" : "missing")}).");
                DestroyClone();
                return false;
            }

            // Make sure the substrate container is active (the vanilla overlay activates it in Show).
            if (overlay._areaScreenContainer != null && !overlay._areaScreenContainer.gameObject.activeSelf)
            {
                overlay._areaScreenContainer.gameObject.SetActive(true);
            }

            // The 3D-hideout controls (enter hideout / night vision / generator / customization /
            // light switch) make no sense over a raid and would throw: hide them. Only touch the
            // controls that really belong to the clone.
            HideControl(overlay, overlay._enterHideoutButtonSpawner);
            HideControl(overlay, overlay._nightVisionButton);
            HideControl(overlay, overlay._generatorButton);
            HideControl(overlay, overlay._customizationButton);
            HideControl(overlay, overlay._changeLightButton);
            HideControl(overlay, overlay._changeLightPanel);

            // The vanilla "return" button becomes this window's close button.
            var returnButton = overlay._returnToMenuButtonSpawner;
            if (returnButton != null && returnButton.transform.IsChildOf(clone.transform))
            {
                returnButton.OnClick.RemoveAllListeners();
                returnButton.OnClick.AddListener(Close);
            }

            _areasPanel = areasPanel;
            _substrate = substrate;
            _usingVanillaUi = true;

            _substrate.Init(operation.InventoryController, operation.iEftSession, OnUpgradeClicked, OnSubstrateClosed);
            _areasPanel.Show(areas, OnAreaPanelSelected);

            if (InRaidMenusPlugin.Instance != null)
            {
                InRaidMenusPlugin.Instance.StartCoroutine(SelectFirstAreaAfterLayout(areas));
            }

            LogInfo(
                $"clone-based hideout UI ready (substrate=found, areasPanel=clone, " +
                $"source overlay activeSelf={source.gameObject.activeSelf}).");
            return true;
        }
        catch (Exception e)
        {
            LogError("failed to set up the vanilla hideout UI", e);
            DestroyClone();
            return false;
        }
    }

    private static GameObject CloneHideoutOverlay(HideoutScreenOverlay source)
    {
        try
        {
            if (source == null || _root == null)
            {
                return null;
            }

            var clone = UnityEngine.Object.Instantiate(source.gameObject, _root.transform, false);
            clone.name = "InRaidMenus_HideoutOverlayClone";

            var rect = clone.transform as RectTransform;
            if (rect != null)
            {
                rect.anchorMin = Vector2.zero;
                rect.anchorMax = Vector2.one;
                rect.offsetMin = Vector2.zero;
                rect.offsetMax = Vector2.zero;
                rect.localScale = Vector3.one;
            }

            _overlayClone = clone;
            clone.SetActive(true);

            // The real overlay may have been soft-hidden in the menu (CanvasGroup alpha 0); the
            // clone inherits that state, so make every group of the copy visible/interactive.
            foreach (var group in clone.GetComponentsInChildren<CanvasGroup>(true))
            {
                group.alpha = 1f;
                group.interactable = true;
                group.blocksRaycasts = true;
            }

            return clone;
        }
        catch (Exception e)
        {
            LogError("failed to clone the hideout overlay", e);
            return null;
        }
    }

    private static void DestroyClone()
    {
        if (_overlayClone == null)
        {
            return;
        }

        try
        {
            // Close the clone's AreaIcons first: they are subscribed to the hideout's production
            // controllers. Destroying the clone without unsubscribing left dead delegates behind,
            // and the ritual circle's donation then died with a NullReferenceException inside
            // AreaIcon.ProducingStartedHandler.
            CloseHideoutComponents(_overlayClone);
        }
        catch
        {
            // best effort
        }

        try
        {
            _areasPanel?.Close();
        }
        catch (Exception e)
        {
            LogWarning("closing the cloned areas panel failed: " + e.Message);
        }

        try
        {
            _substrate?.Close();
        }
        catch (Exception e)
        {
            LogWarning("closing the cloned area substrate failed: " + e.Message);
        }

        try
        {
            UnityEngine.Object.Destroy(_overlayClone);
        }
        catch (Exception e)
        {
            LogWarning("destroying the hideout overlay clone failed: " + e.Message);
        }

        _overlayClone = null;
        _areasPanel = null;
        _substrate = null;
        _usingVanillaUi = false;
    }

    private static void HideControl(HideoutScreenOverlay clone, Component control)
    {
        if (control == null)
        {
            return;
        }

        try
        {
            if (clone != null && control.transform.IsChildOf(clone.transform))
            {
                control.gameObject.SetActive(false);
            }
        }
        catch (Exception e)
        {
            LogWarning("could not hide a hideout control: " + e.Message);
        }
    }

    private static AreaScreenSubstrate ReadSubstrate(HideoutScreenOverlay overlay, FieldInfo field)
    {
        try
        {
            return field?.GetValue(overlay) as AreaScreenSubstrate;
        }
        catch
        {
            return null;
        }
    }

    private static void OnAreaPanelSelected(AreaPanel panel)
    {
        try
        {
            if (panel == null || panel.Data == null || _substrate == null)
            {
                return;
            }

            _areaSelectedByUser = true;
            _substrate.SelectArea(panel.Data);
        }
        catch (Exception e)
        {
            LogError("failed to select a hideout facility", e);
        }
    }

    private static void OnUpgradeClicked(AreaData area)
    {
        try
        {
            if (area == null)
            {
                return;
            }

            // The facility screens build a grid view of the area stash and crash when an item in
            // it has no CurrentAddress ("Trying to get parent of an item that doesn't have a
            // parent"). The area stashes are restored into the raid profile, so their addresses
            // can be missing. Repair them before the vanilla screen is opened.
            var controller = RaidStashContext.MenuController
                             ?? MenuBridge.GetMenuOperation()?.InventoryController;
            if (controller != null)
            {
                RepairAreaStashes(area, controller);
            }

            LogInfo($"hideout facility '{area.Template?.Name}' action clicked (status={area.Status}).");
            HideoutScreenOverlay.ActionButtonClickedHandler(area);
        }
        catch (Exception e)
        {
            LogError("hideout facility action failed", e);
        }
    }

    /// <summary>
    /// Give every item of the area stash a valid address when it has none. The root container gets
    /// the controller's own address; an item sitting in a grid gets its real grid location and one
    /// in a slot gets the slot address. Existing addresses are never touched.
    /// </summary>
    private static void RepairAreaStashes(AreaData area, InventoryController controller)
    {
        try
        {
            var repaired = 0;
            var seen = new HashSet<CompoundItem>();
            foreach (var data in LinkedAreaDatas(area))
            {
                var stash = data != null && data.StashController != null ? data.StashController._areaStash : null;
                if (stash == null || !seen.Add(stash))
                {
                    continue;
                }

                repaired += RepairAddresses(stash, controller);
            }

            if (repaired > 0)
            {
                LogWarning("repaired " + repaired + " missing item address(es) in the hideout area stash before opening the facility.");
            }
        }
        catch (Exception e)
        {
            LogWarning("repairing the hideout area stash addresses failed: " + e.Message);
        }
    }

    private static IEnumerable<AreaData> LinkedAreaDatas(AreaData area)
    {
        yield return area;
        var parent = area.ParentAreaData;
        if (parent != null)
        {
            yield return parent;
            foreach (var child in parent.ChildAreasData ?? Enumerable.Empty<AreaData>())
            {
                yield return child;
            }
        }
    }

    private static int RepairAddresses(CompoundItem root, InventoryController controller)
    {
        if (root == null)
        {
            return 0;
        }

        var repaired = 0;
        if (root.CurrentAddress == null && controller != null)
        {
            root.CurrentAddress = controller.CreateItemAddress();
            repaired++;
        }

        var all = new List<Item> { root };
        all.AddRange(root.GetAllItems());
        foreach (var item in all)
        {
            if (!(item is CompoundItem compound))
            {
                continue;
            }

            foreach (var container in compound.Containers)
            {
                if (container is Grid grid)
                {
                    foreach (var child in grid.ItemCollection.Keys.ToList())
                    {
                        if (child == null || child.CurrentAddress != null)
                        {
                            continue;
                        }

                        try
                        {
                            child.CurrentAddress = grid.CreateItemAddress(grid.ItemCollection[child]);
                            repaired++;
                        }
                        catch (Exception e)
                        {
                            LogWarning("could not repair a grid item address: " + e.Message);
                        }
                    }
                }
                else if (container is Slot slot)
                {
                    var child = slot.ContainedItem;
                    if (child == null || child.CurrentAddress != null)
                    {
                        continue;
                    }

                    try
                    {
                        child.CurrentAddress = slot.CreateItemAddress();
                        repaired++;
                    }
                    catch (Exception e)
                    {
                        LogWarning("could not repair a slot item address: " + e.Message);
                    }
                }
            }
        }

        return repaired;
    }

    private static void OnSubstrateClosed()
    {
        // The vanilla area screen's close button ("关闭") only invokes this callback. In the menu
        // the hideout screen handles it; here the window itself is the hideout screen, so close it.
        LogInfo("hideout facility details closed; closing the window.");
        Close();
    }

    private static IEnumerator SelectFirstAreaAfterLayout(AreaData[] areas)
    {
        // AreasPanel.Show builds its AreaPanels over a few frames; wait a bit, then show the
        // first facility's details in the substrate.
        for (var frame = 0; frame < 60; frame++)
        {
            yield return null;
        }

        if (!_usingVanillaUi || _areasPanel == null || _substrate == null || areas == null || areas.Length == 0)
        {
            yield break;
        }

        // The player already picked a facility while we were waiting; do not override it.
        if (_areaSelectedByUser)
        {
            yield break;
        }

        try
        {
            _substrate.SelectArea(areas[0]);
        }
        catch (Exception e)
        {
            LogWarning("failed to preselect the first hideout facility details: " + e.Message);
        }
    }

    // -----------------------------------------------------------------
    // Read-only fallback (used only if the vanilla UI cannot be set up)
    // -----------------------------------------------------------------

    private static void BuildReadOnlyFallback()
    {
        if (_root == null)
        {
            return;
        }

        var panel = CreateImage(_root.transform, "Panel", new Color(0.08f, 0.09f, 0.10f, 0.98f));
        var panelRect = (RectTransform)panel.transform;
        panelRect.anchorMin = new Vector2(0.5f, 0.5f);
        panelRect.anchorMax = new Vector2(0.5f, 0.5f);
        panelRect.pivot = new Vector2(0.5f, 0.5f);
        panelRect.sizeDelta = new Vector2(1100f, 700f);
        panelRect.anchoredPosition = Vector2.zero;

        var templateLabel = FindTextTemplate();
        var title = CreateLabel(templateLabel, panel.transform, "Title", "藏身处设施（原版界面不可用时的只读列表）", 24f, TextAlignmentOptions.Left);
        if (title != null)
        {
            var titleRect = (RectTransform)title.transform;
            titleRect.anchorMin = new Vector2(0f, 1f);
            titleRect.anchorMax = new Vector2(1f, 1f);
            titleRect.pivot = new Vector2(0.5f, 1f);
            titleRect.offsetMin = new Vector2(24f, -52f);
            titleRect.offsetMax = new Vector2(-24f, -12f);
        }

        var body = CreateLabel(templateLabel, panel.transform, "ReadOnly", BuildFacilitiesText(), 16f, TextAlignmentOptions.TopLeft);
        if (body != null)
        {
            Stretch((RectTransform)body.transform, new Vector2(24f, 70f), new Vector2(-24f, -60f));
        }

        var button = CreateButton(panel.transform, "关闭");
        if (button != null)
        {
            var buttonRect = (RectTransform)button.transform;
            buttonRect.anchorMin = new Vector2(0.5f, 0f);
            buttonRect.anchorMax = new Vector2(0.5f, 0f);
            buttonRect.pivot = new Vector2(0.5f, 0f);
            buttonRect.sizeDelta = new Vector2(200f, 44f);
            buttonRect.anchoredPosition = new Vector2(0f, 14f);
            button.OnClick.AddListener(Close);
        }
    }

    private static string BuildFacilitiesText()
    {
        if (!Singleton<HideoutRepresentation>.Instantiated)
        {
            return "藏身处数据尚未初始化，无法显示设施。";
        }

        var areas = Singleton<HideoutRepresentation>.Instance.AreaDatas?
            .Where(area => area != null && area.Template != null && area.Template.Enabled)
            .OrderBy(area => area.Template.Type)
            .ToList();

        if (areas == null || areas.Count == 0)
        {
            return "没有可显示的藏身处设施。";
        }

        var builder = new StringBuilder();
        foreach (var area in areas)
        {
            string status = area.Status.ToString().Localized();
            string time = area.TimeLeft > TimeSpan.Zero ? "  " + area.TimeLeftFormatted : string.Empty;
            builder.Append("<color=#8fc7ff>").Append(area.Template.Name).Append("</color>")
                .Append("   等级 ").Append(area.CurrentLevel)
                .Append("   ").Append(status).Append(time)
                .AppendLine();
        }

        return builder.ToString();
    }

    // -----------------------------------------------------------------
    // Shared UI helpers
    // -----------------------------------------------------------------

    private static Sprite GetWhiteSprite()
    {
        if (_whiteSprite != null)
        {
            return _whiteSprite;
        }

        var texture = new Texture2D(1, 1, TextureFormat.RGBA32, false);
        texture.SetPixel(0, 0, Color.white);
        texture.Apply();
        _whiteSprite = Sprite.Create(texture, new Rect(0f, 0f, 1f, 1f), new Vector2(0.5f, 0.5f), 100f);
        _whiteSprite.name = "InRaidMenus_White";
        return _whiteSprite;
    }

    private static Image CreateImage(Transform parent, string name, Color color)
    {
        var go = new GameObject(name, typeof(RectTransform), typeof(Image));
        go.transform.SetParent(parent, false);
        var image = go.GetComponent<Image>();
        image.sprite = GetWhiteSprite();
        image.type = Image.Type.Simple;
        image.color = color;
        image.raycastTarget = true;
        return image;
    }

    private static TextMeshProUGUI CreateLabel(
        TextMeshProUGUI template,
        Transform parent,
        string name,
        string text,
        float fontSize,
        TextAlignmentOptions alignment)
    {
        if (template == null)
        {
            return null;
        }

        var go = UnityEngine.Object.Instantiate(template.gameObject, parent);
        go.name = name;
        go.SetActive(true);

        var label = go.GetComponent<TextMeshProUGUI>();
        label.text = text;
        label.fontSize = fontSize;
        label.alignment = alignment;
        label.color = Color.white;
        label.enableWordWrapping = true;
        label.richText = true;
        label.raycastTarget = false;
        label.overflowMode = TextOverflowModes.Overflow;

        var rect = (RectTransform)go.transform;
        rect.localScale = Vector3.one;
        return label;
    }

    private static TextMeshProUGUI FindTextTemplate()
    {
        var buttons = Resources.FindObjectsOfTypeAll<DefaultUIButton>();
        foreach (var button in buttons)
        {
            if (button != null && button._headerLabel != null)
            {
                return button._headerLabel;
            }
        }

        var labels = Resources.FindObjectsOfTypeAll<TextMeshProUGUI>();
        return labels != null ? labels.FirstOrDefault(label => label != null && label.font != null) : null;
    }

    private static DefaultUIButton CreateButton(Transform parent, string text)
    {
        var source = Resources.FindObjectsOfTypeAll<DefaultUIButton>()
            .FirstOrDefault(button => button != null && button.gameObject.scene.IsValid());

        if (source == null)
        {
            return null;
        }

        var go = UnityEngine.Object.Instantiate(source.gameObject, parent);
        go.name = "InRaidMenus_HideoutClose";
        go.SetActive(true);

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

            button.SetRawText(text, 18);
        }
        catch (Exception e)
        {
            LogWarning("hideout close button text failed: " + e.Message);
        }

        return button;
    }

    private static void Stretch(RectTransform rect, Vector2 offsetMin, Vector2 offsetMax)
    {
        rect.anchorMin = Vector2.zero;
        rect.anchorMax = Vector2.one;
        rect.pivot = new Vector2(0.5f, 0.5f);
        rect.offsetMin = offsetMin;
        rect.offsetMax = offsetMax;
    }
}
