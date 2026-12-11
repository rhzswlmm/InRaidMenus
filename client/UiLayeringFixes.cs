using System;
using System.Collections.Generic;
using Comfort.Common;
using EFT;
using EFT.Hideout;
using EFT.InventoryLogic;
using EFT.UI;
using EFT.UI.Screens;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace InRaidMenus.Patches;

/// <summary>
/// The hideout window is drawn on its own screen-space overlay canvas with a high sorting order so
/// it stays above the raid inventory screen. Everything the game draws in that same shared UI
/// (vanilla popups such as the item context menu) is under a lower canvas and would end up behind
/// the window. The context menu is therefore moved onto its own sorting layer while the hideout
/// window is open, so right-clicking the construction requirements behaves like the main menu.
/// </summary>
[HarmonyPatch(typeof(ItemUiContext), nameof(ItemUiContext.ShowContextMenu))]
internal static class ContextMenuAboveHideoutPatch
{
    private const int MenuSortingOrder = 9000;
    private static bool _logged;

    [HarmonyPostfix]
    private static void Postfix(ItemUiContext __instance, ItemContext itemContext)
    {
        if (!HideoutFacilitiesUi.IsOpen || __instance == null)
        {
            return;
        }

        try
        {
            var menu = __instance.ContextMenu;
            if (menu == null)
            {
                InRaidMenusPlugin.Log?.LogWarning(
                    "[InRaidMenus] the context menu request had no menu instance (view=" +
                    (itemContext != null ? itemContext.ViewType.ToString() : "null") + ").");
                return;
            }

            var go = menu.gameObject;
            var canvas = go.GetComponent<Canvas>();
            if (canvas == null)
            {
                canvas = go.AddComponent<Canvas>();
                go.AddComponent<GraphicRaycaster>();
            }

            canvas.overrideSorting = true;
            canvas.sortingOrder = MenuSortingOrder;

            if (!_logged)
            {
                _logged = true;
                InRaidMenusPlugin.Log?.LogInfo(
                    "[InRaidMenus] raised the item context menu above the hideout window " +
                    $"(view={(itemContext != null ? itemContext.ViewType.ToString() : "null")}, " +
                    $"active={go.activeInHierarchy}, sortingOrder={MenuSortingOrder}).");
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] raising the context menu failed: " + e.Message);
        }
    }
}

/// <summary>
/// The hideout interaction buttons (供奉 / 转移物品 / ...) open vanilla screens. Those screens are
/// drawn by the shared menu UI, i.e. behind our overlay canvas, which is why the sacrifice screen
/// looked like it never opened. Close the window right before the vanilla action runs so the
/// screen is visible; HideoutFacilitiesUi.Tick closes it as well when a foreign screen becomes
/// current.
/// </summary>
[HarmonyPatch(typeof(InteractionContextHelper), nameof(InteractionContextHelper.GetAvailableActions),
    new[] { typeof(AreaData), typeof(InventoryController) })]
internal static class HideoutInteractionClosesWindowPatch
{
    [HarmonyPostfix]
    private static void Postfix(AvailableInteractionState __result)
    {
        if (__result == null || __result.Actions == null || !HideoutFacilitiesUi.IsOpen)
        {
            return;
        }

        try
        {
            for (var i = 0; i < __result.Actions.Count; i++)
            {
                var action = __result.Actions[i];
                if (action == null || action.Action == null)
                {
                    continue;
                }

                var original = action.Action;
                action.Action = () =>
                {
                    try
                    {
                        HideoutFacilitiesUi.CloseForVanillaScreen();
                    }
                    catch
                    {
                        // the window may already be gone
                    }

                    original();
                };
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] wrapping the hideout interactions failed: " + e.Message);
        }
    }
}

/// <summary>
/// BackpackGunSlot (a third-party "ON PACK" slot mod) shows a hard-coded English "Fits: pistols,
/// SMGs, shotguns" tooltip. In the main menu it is at least consistent with the slot, but in the
/// raid screens it floats over the equipment panel and reads like a leftover. Hide that tooltip
/// while the game is in a raid; the menu is left untouched.
/// </summary>
[HarmonyPatch(typeof(Tooltip), nameof(Tooltip.Show))]
internal static class RaidFitsTooltipPatch
{
    [HarmonyPostfix]
    private static void Postfix(Tooltip __instance)
    {
        try
        {
            var simple = __instance as SimpleTooltip;
            var label = simple != null ? simple._label : null;
            if (label == null || string.IsNullOrEmpty(label.text))
            {
                return;
            }

            if (label.text.IndexOf("Fits:", StringComparison.OrdinalIgnoreCase) < 0)
            {
                return;
            }

            if (!IsInRaid())
            {
                return;
            }

            __instance.Close();
        }
        catch
        {
            // tooltips must never break the UI
        }
    }

    private static bool IsInRaid()
    {
        try
        {
            return Singleton<GameWorld>.Instantiated
                   && EftScreenManager.Instance != null
                   && EftScreenManager.Instance.RootScreenType == EEftScreenType.BattleUI;
        }
        catch
        {
            return false;
        }
    }
}
