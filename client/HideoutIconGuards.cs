using System;
using EFT.Hideout;
using EFT.InventoryLogic;
using HarmonyLib;

namespace InRaidMenus.Patches;

/// <summary>
/// Safety net for the hideout area icons. AreaIcon subscribes to the hideout production controllers
/// and only unsubscribes in Close(); if an icon was destroyed without that (our own hideout clone,
/// the kept menu UI, or a vanilla teardown) its delegate still fires on production events and throws
/// NullReferenceException (GameObject.SetActive / Image.fillAmount). That is what killed the ritual
/// circle donation: StartProducing -> CallWorkingStatusChanged -> dead AreaIcon -> exception, so the
/// donation never reached the server call.
///
/// These prefixes simply skip the handler when the icon is really gone. They never change behaviour
/// for live icons.
/// </summary>
internal static class HideoutIconGuards
{
    private static bool IsGone(AreaIcon icon)
    {
        try
        {
            return icon == null || icon.gameObject == null;
        }
        catch
        {
            return true;
        }
    }

    [HarmonyPatch(typeof(AreaIcon), "ProducingStartedHandler")]
    internal static class ProducingStartedGuard
    {
        [HarmonyPrefix]
        private static bool Prefix(AreaIcon __instance)
        {
            return !IsGone(__instance);
        }
    }

    [HarmonyPatch(typeof(AreaIcon), "ProducingCompletedHandler")]
    internal static class ProducingCompletedGuard
    {
        [HarmonyPrefix]
        private static bool Prefix(AreaIcon __instance)
        {
            return !IsGone(__instance);
        }
    }

    [HarmonyPatch(typeof(AreaIcon), "WorkingStatusChangedHandler")]
    internal static class WorkingStatusChangedGuard
    {
        [HarmonyPrefix]
        private static bool Prefix(AreaIcon __instance)
        {
            return !IsGone(__instance);
        }
    }

    [HarmonyPatch(typeof(AreaIcon), "UpdateProducingTweeners")]
    internal static class UpdateProducingTweenersGuard
    {
        [HarmonyPrefix]
        private static bool Prefix(AreaIcon __instance)
        {
            return !IsGone(__instance);
        }
    }
}
