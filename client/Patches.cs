using System;
using System.Threading.Tasks;
using EFT.InventoryLogic;
using EFT.UI;
using HarmonyLib;
using UnityEngine;

namespace InRaidMenus.Patches;

[HarmonyPatch(typeof(ItemsPanel), nameof(ItemsPanel.Show))]
internal static class ItemsPanelShowPatch
{
    [HarmonyPrefix]
    private static void Prefix(CompoundItem lootItem)
    {
        try
        {
            RightPaneUi.OnItemsPanelShowing(lootItem);
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log.LogError("[InRaidMenus] ItemsPanel.Show prefix failed: " + e);
        }
    }

    [HarmonyPostfix]
    private static void Postfix(
        ItemsPanel __instance,
        Task __result,
        ItemContext sourceContext,
        CompoundItem lootItem,
        InventoryController inventoryController,
        ItemsPanel.EItemsTab currentTab,
        bool inRaid)
    {
        try
        {
            RightPaneUi.OnItemsPanelShown(__instance, __result, inRaid, inventoryController, sourceContext, lootItem, currentTab);
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log.LogError("[InRaidMenus] ItemsPanel.Show postfix failed: " + e);
        }
    }
}

[HarmonyPatch(typeof(InventoryScreen), "Close")]
internal static class InventoryScreenClosePatch
{
    [HarmonyPostfix]
    private static void Postfix()
    {
        try
        {
            RightPaneUi.OnInventoryClosed();
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log.LogError("[InRaidMenus] InventoryScreen.Close postfix failed: " + e);
        }
    }
}

[HarmonyPatch(typeof(SimpleStashPanel), nameof(SimpleStashPanel.Show))]
internal static class SimpleStashPanelShowPatch
{
    [HarmonyPostfix]
    private static void Postfix(SimpleStashPanel __instance)
    {
        try
        {
            RightPaneUi.OnSimpleStashShown(__instance);
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log.LogError("[InRaidMenus] SimpleStashPanel.Show postfix failed: " + e);
        }
    }
}

/// <summary>
/// Experimental keep-alive of MenuUI (see MenuUiKeepAlive). Only active when the F12 switch
/// EnableInRaidTraderFlea is on; otherwise the prefix always returns true (normal destroy).
/// </summary>
[HarmonyPatch(typeof(UnityEngine.Object), nameof(UnityEngine.Object.DestroyImmediate), new[] { typeof(UnityEngine.Object) })]
internal static class MenuUiKeepAlivePatch
{
    [HarmonyPrefix]
    private static bool Prefix(UnityEngine.Object obj)
    {
        try
        {
            return !MenuUiKeepAlive.ShouldKeep(obj);
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log.LogError("[InRaidMenus] DestroyImmediate prefix failed: " + e);
            return true;
        }
    }
}
