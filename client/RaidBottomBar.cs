using System;
using System.Linq;
using System.Reflection;
using System.Text;
using Comfort.Common;
using EFT;
using EFT.Hideout;
using EFT.UI;
using EFT.UI.Screens;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace InRaidMenus;

/// <summary>
/// Bottom menu task bar in raid.
///
/// PreloaderUI.MenuTaskBar (the vanilla bottom bar: main menu / hideout / character / traders /
/// flea market / presets / handbook / messages / settings ...) is DontDestroyOnLoad and stays alive
/// during a raid, but the BattleUI screen hides it. This module re-shows it while the raid
/// inventory is open and routes its button presses (MainMenuShowOperation.ShowScreen) to the
/// vanilla screens via MenuBridge instead of the menu's own root-screen logic.
/// </summary>
internal static class RaidBottomBar
{
    private static bool _shownForRaid;
    private static bool _buttonsEnabled;
    private static bool _subscribed;

    private static void OnScreenChangedHandler(EEftScreenType screenType)
    {
        // Every screen's PrepareEnvironment may (re)apply the task bar button availability;
        // re-apply ours on the next tick while the raid inventory is current.
        _buttonsEnabled = false;
    }

    /// <summary>
    /// True only for a real raid: the root screen is BattleUI. GameWorld alone is not enough -
    /// the menu hideout also runs its own (HideoutGame) world, and the bottom bar must keep its
    /// vanilla menu behaviour there.
    /// </summary>
    private static bool IsRaidRootScreen()
    {
        try
        {
            return EftScreenManager.Instance.RootScreenType == EEftScreenType.BattleUI;
        }
        catch
        {
            return false;
        }
    }

    private static void LogInfo(string message)
    {
        InRaidMenusPlugin.Log?.LogInfo("[InRaidMenus] " + message);
    }

    private static void LogWarning(string message)
    {
        InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] " + message);
    }

    /// <summary>
    /// The vanilla menu screens this bottom bar belongs to. The bar stays visible on all of them
    /// (like in the main menu); on BattleUI and on the raid's own screens (Escape menu, transfer
    /// windows, reconnect ...) it stays hidden so it does not leak into the raid HUD.
    /// </summary>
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

    /// <summary>Show the vanilla bottom bar while the raid (or menu inventory) screen is current.</summary>
    public static void Tick()
    {
        try
        {
            if (!ModSettings.UseVanillaMenuBar || !ModSettings.EnableTraderFlea)
            {
                // Without the MenuUI keep-alive the vanilla screens are gone; do not show a bar
                // whose buttons cannot work.
                return;
            }

            if (!IsRaidRootScreen())
            {
                _shownForRaid = false;
                _buttonsEnabled = false;
                return;
            }

            // EditBuildScreen's own input handler blocks Escape (it returns BlockAll), which
            // leaves the player stuck on the presets screen. Close it from here instead.
            var presetsScreen = EftScreenManager.Instance.CurrentScreenController;
            if (presetsScreen != null
                && presetsScreen.ScreenType == EEftScreenType.EditBuild
                && Input.GetKeyDown(KeyCode.Escape))
            {
                LogInfo("closing the presets screen with Escape (its own input handler blocks Escape).");
                _ = EftScreenManager.Instance.TryReturnToKeyScreen();
                return;
            }

            if (!MonoBehaviourSingleton<PreloaderUI>.Instantiated)
            {
                return;
            }

            if (!_subscribed)
            {
                EftScreenManager.Instance.OnScreenChanged += OnScreenChangedHandler;
                _subscribed = true;
            }

            var preloader = MonoBehaviourSingleton<PreloaderUI>.Instance;
            var bar = preloader.MenuTaskBar;
            if (bar == null)
            {
                return;
            }

            var current = EftScreenManager.Instance.CurrentScreenController;
            if (current == null || !IsMenuScreen(current.ScreenType))
            {
                // Not on one of the vanilla menu screens (e.g. the player closed the inventory and
                // the raid HUD is back): the bar belongs to the menu, so hide it again. The game
                // itself does not do this for us, so a bar left over from the inventory stayed on
                // top of the raid HUD.
                if (bar.gameObject.activeSelf)
                {
                    preloader.SetMenuTaskBarVisibility(false);
                    _shownForRaid = false;
                    _buttonsEnabled = false;
                    LogInfo("hid the vanilla bottom bar (not on a menu screen any more).");
                }

                return;
            }

            if (bar.gameObject.activeSelf)
            {
                if (!_buttonsEnabled)
                {
                    // BattleUI / the raid inventory screen declare TaskBarButtonsAvailability =
                    // Disabled, which dims and locks the task bar buttons. Re-enable them so the
                    // routed buttons are clickable inside the raid.
                    bar.SetButtonsInteractable(true);
                    _buttonsEnabled = true;
                    LogInfo("enabled the vanilla bottom bar buttons for the raid inventory.");
                }

                return;
            }

            preloader.SetMenuTaskBarVisibility(true);
            bar.SetButtonsInteractable(true);
            _buttonsEnabled = true;
            if (!_shownForRaid)
            {
                _shownForRaid = true;
                var rect = bar.transform as RectTransform;
                LogInfo(
                    $"showing the vanilla bottom menu bar in the raid (screen={current.ScreenType}, " +
                    $"parent={bar.transform.parent?.name}, rect={(rect != null ? rect.rect.ToString() : "<none>")}).");
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] bottom bar tick failed: " + e);
        }
    }

    public static void DeselectToggles()
    {
        try
        {
            if (!MonoBehaviourSingleton<PreloaderUI>.Instantiated)
            {
                return;
            }

            MonoBehaviourSingleton<PreloaderUI>.Instance.MenuTaskBar?.DeselectAllToggles();
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] deselect task bar toggles failed: " + e.Message);
        }
    }

    /// <summary>
    /// Routes the bottom bar's ShowScreen calls in raid: character/traders/flea/hideout are handled
    /// by this mod; settings/handbook/chat/presets keep their vanilla implementation (they work on
    /// CommonUI screens); main menu/exit/logout/raid-start are blocked, they make no sense in raid.
    /// </summary>
    [HarmonyPatch(typeof(MainMenuShowOperation), nameof(MainMenuShowOperation.ShowScreen))]
    internal static class RaidShowScreenPatch
    {
        [HarmonyPrefix]
        private static bool Prefix(object[] __args)
        {
            try
            {
                if (__args == null || __args.Length < 2)
                {
                    return true;
                }

                var screen = (EMenuType)__args[0];
                var turnOn = (bool)__args[1];

                if (!ModSettings.UseVanillaMenuBar || !ModSettings.EnableTraderFlea || !IsRaidRootScreen())
                {
                    return true;
                }

                switch (screen)
                {
                    case EMenuType.Player:
                        // Do not trust turnOn: MenuTaskBar maps the raid inventory screen to the
                        // Player toggle, so while the raid backpack is open the button reports
                        // "turn off" although the menu stash was never opened. Decide on the
                        // current screen instead: only our own menu inventory toggles off.
                        if (EftScreenManager.Instance.CurrentScreenController is InventoryScreen.LobbyInventoryScreenController)
                        {
                            _ = EftScreenManager.Instance.TryReturnToKeyScreen();
                        }
                        else if (EftScreenManager.Instance.CurrentScreenController is InventoryScreen.RaidInventoryScreenController
                                 && InRaidMenus.Patches.RaidStashUi.IsBackpackScreenJustOpened)
                        {
                            // The bottom bar maps the raid backpack screen to the Player toggle and
                            // reports a Player press as soon as the backpack opens; opening the
                            // stash from that would hijack the first Tab. A real click comes later.
                            LogInfo("ignored a Player press right after the raid backpack opened (bar sync).");
                        }
                        else
                        {
                            // MenuBridge returns to the BattleUI screen first: the raid inventory
                            // uses the same EEftScreenType.Inventory, and a menu screen queued on
                            // another menu screen would make Tab/Escape restore that screen.
                            MenuBridge.OpenMenuInventory();
                        }

                        return false;

                    case EMenuType.EditBuild:
                        if (EftScreenManager.Instance.CheckCurrentScreen(EEftScreenType.EditBuild))
                        {
                            _ = EftScreenManager.Instance.TryReturnToKeyScreen();
                        }
                        else
                        {
                            MenuBridge.OpenEditBuildScreen();
                        }

                        return false;

                    case EMenuType.Trade:
                        if (EftScreenManager.Instance.CheckCurrentScreen(EEftScreenType.Trader)
                            || EftScreenManager.Instance.CheckCurrentScreen(EEftScreenType.Traders))
                        {
                            _ = EftScreenManager.Instance.TryReturnToKeyScreen();
                        }
                        else
                        {
                            MenuBridge.OpenTraderScreen(false);
                        }

                        return false;

                    case EMenuType.RagFair:
                        if (EftScreenManager.Instance.CheckCurrentScreen(EEftScreenType.FleaMarket))
                        {
                            _ = EftScreenManager.Instance.TryReturnToKeyScreen();
                        }
                        else
                        {
                            MenuBridge.OpenFleaMarket();
                        }

                        return false;

                    case EMenuType.Hideout:
                        if (turnOn)
                        {
                            HideoutFacilitiesUi.Toggle();
                        }
                        else
                        {
                            HideoutFacilitiesUi.Close();
                        }

                        return false;

                    case EMenuType.MainMenu:
                        LogInfo("main menu button ignored during a raid.");
                        DeselectToggles();
                        return false;

                    case EMenuType.Exit:
                    case EMenuType.Logout:
                    case EMenuType.GoInRaid:
                    case EMenuType.Reconnect:
                    case EMenuType.ToggleGameMode:
                        LogInfo($"bottom bar menu '{screen}' is disabled during a raid.");
                        DeselectToggles();
                        return false;

                    default:
                        return true;
                }
            }
            catch (Exception e)
            {
                InRaidMenusPlugin.Log?.LogError("[InRaidMenus] bottom bar routing failed: " + e);
                return true;
            }
        }
    }
}
