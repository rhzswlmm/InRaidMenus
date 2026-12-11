using System;
using BepInEx.Bootstrap;
using Comfort.Common;
using EFT.UI;
using EFT.UI.Screens;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace InRaidMenus.Patches;

/// <summary>
/// Adds the "nearby items" entry to the game's own bottom menu bar, immediately left of 角色, and
/// only when Loot In Vicinity (com.softwyx.lootinvicinity) is installed. The button is a clone of
/// the vanilla 角色 toggle, so it uses the native look, layout and animation; clicking it shows the
/// raid backpack where the nearby-items panel lives.
///
/// The toggle highlight is kept in sync with the screen that is actually open: the nearby toggle
/// is lit while the raid backpack is current and 角色 is lit while the stash screen is current
/// (the game itself always lights 角色 for every EEftScreenType.Inventory screen).
/// </summary>
internal static class BottomBarNearbyToggle
{
    private const string LivGuid = "com.softwyx.lootinvicinity";
    private const string Label = "附近物品";

    private static AnimatedToggle _toggle;
    private static AnimatedToggle _playerToggle;
    private static bool _missingLogged;
    private static bool _failedLogged;

    public static void Tick()
    {
        try
        {
            if (!ModSettings.UseVanillaMenuBar || !ModSettings.EnableTraderFlea)
            {
                SetVisible(false);
                return;
            }

            if (!LivInstalled() || !MonoBehaviourSingleton<PreloaderUI>.Instantiated)
            {
                SetVisible(false);
                return;
            }

            var bar = MonoBehaviourSingleton<PreloaderUI>.Instance.MenuTaskBar;
            if (bar == null)
            {
                SetVisible(false);
                return;
            }

            var inRaid = EftScreenManager.Instance.RootScreenType == EEftScreenType.BattleUI;
            if (!inRaid || !bar.gameObject.activeSelf)
            {
                SetVisible(false);
                return;
            }

            if (_toggle == null)
            {
                Create(bar);
            }

            if (_toggle == null)
            {
                SetVisible(false);
                return;
            }

            SetVisible(true);
            SyncSelection();
        }
        catch (Exception e)
        {
            SetVisible(false);
            if (!_failedLogged)
            {
                _failedLogged = true;
                InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] the bottom-bar nearby toggle failed: " + e);
            }
        }
    }

    private static bool LivInstalled()
    {
        try
        {
            return Chainloader.PluginInfos != null && Chainloader.PluginInfos.ContainsKey(LivGuid);
        }
        catch
        {
            return false;
        }
    }

    private static void Create(MenuTaskBar bar)
    {
        if (bar._toggleButtons == null
            || !bar._toggleButtons.TryGetValue(EMenuType.Player, out var playerToggle)
            || playerToggle == null)
        {
            if (!_missingLogged)
            {
                _missingLogged = true;
                InRaidMenusPlugin.Log?.LogWarning(
                    "[InRaidMenus] the vanilla 角色 toggle was not found; the nearby-items button is not added.");
            }

            return;
        }

        _playerToggle = playerToggle;

        // Dropping a dragged item on the 角色 button puts it into the stash (same move logic as
        // dropping it on the stash grid).
        try
        {
            if (playerToggle.GetComponent<InRaidMenus.Patches.StashDropTarget>() == null)
            {
                playerToggle.gameObject.AddComponent<InRaidMenus.Patches.StashDropTarget>();
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] could not add the stash drop target: " + e.Message);
        }

        var clone = UnityEngine.Object.Instantiate(playerToggle.gameObject, playerToggle.transform.parent, false);
        clone.name = "InRaidMenus_NearbyToggle";
        clone.transform.SetSiblingIndex(playerToggle.transform.GetSiblingIndex());

        var toggle = clone.GetComponent<AnimatedToggle>();
        if (toggle == null)
        {
            UnityEngine.Object.Destroy(clone);
            return;
        }

        // The vanilla toggles share one ToggleGroup: turning ours on would switch 角色 off, whose
        // onValueChanged(false) the task bar forwards as "close the inventory" - the screen then
        // bounced straight back to the stash. Give the clone its own group so it is independent;
        // the lit state is synced by SyncSelection.
        var ownGroup = clone.AddComponent<UnityEngine.UI.ToggleGroup>();
        ownGroup.allowSwitchOff = true;
        toggle.group = ownGroup;

        // The vanilla label is a LocalizedText that re-applies its key on enable; write the
        // caption through it and switch it off so the next locale refresh cannot overwrite it.
        var localizedLabels = clone.GetComponentsInChildren<LocalizedText>(true);
        if (localizedLabels.Length > 0)
        {
            foreach (var localized in localizedLabels)
            {
                localized.SetLabelText(Label);
                localized.enabled = false;
            }
        }
        else
        {
            var firstLabel = clone.GetComponentInChildren<TMP_Text>(true);
            if (firstLabel != null)
            {
                firstLabel.text = Label;
                firstLabel.SetAllDirty();
            }
        }

        toggle.onValueChanged.RemoveAllListeners();
        toggle.onValueChanged.AddListener(on =>
        {
            if (on)
            {
                OnClicked();
            }
        });

        clone.SetActive(true);
        _toggle = toggle;

        InRaidMenusPlugin.Log?.LogInfo(
            "[InRaidMenus] added the nearby-items toggle to the vanilla bottom bar (left of 角色).");
    }

    private static void OnClicked()
    {
        try
        {
            var current = EftScreenManager.Instance.CurrentScreenController;
            if (current is InventoryScreen.RaidInventoryScreenController)
            {
                // Already looking at the nearby items.
                return;
            }

            InRaidMenusPlugin.Log?.LogInfo("[InRaidMenus] nearby-items toggle pressed; opening the raid backpack.");
            RaidStashUi.SwitchToNearbyItems();
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] opening the nearby items from the bottom bar failed: " + e);
        }
    }

    private static void SyncSelection()
    {
        if (_toggle == null)
        {
            return;
        }

        var current = EftScreenManager.Instance.CurrentScreenController;
        var nearby = current is InventoryScreen.RaidInventoryScreenController;
        var stash = current is InventoryScreen.LobbyInventoryScreenController;

        if (_toggle.IsToggled != nearby)
        {
            _toggle.ToggleSilent(nearby);
        }

        if (_playerToggle != null && _playerToggle.IsToggled != stash)
        {
            _playerToggle.ToggleSilent(stash);
        }
    }

    private static void SetVisible(bool visible)
    {
        if (_toggle == null)
        {
            return;
        }

        try
        {
            if (_toggle.gameObject.activeSelf != visible)
            {
                _toggle.gameObject.SetActive(visible);
            }
        }
        catch
        {
            _toggle = null;
        }
    }
}
