using System;
using System.Reflection;
using EFT;
using EFT.UI;
using EFT.UI.Screens;
using UnityEngine;

namespace InRaidMenus;

/// <summary>
/// Opens the vanilla full-screen trader / flea screens.
///
/// In stock 4.1.6 SPT these screens do not exist during a raid: MenuUI (which owns the
/// Trader Screens Group / Trading Screen / Ragfair Screen children, all under "Menu UI/UI")
/// is destroyed by TarkovApplication.LocalGameCreate (EFT/TarkovApplication.cs ~3074) right
/// after localGame.Run(), and MenuUI.OnDestroy unregisters them from EftScreenManager.
/// MenuUiKeepAlive can keep that hierarchy alive (experimental F12 switch); this launcher
/// logs exactly what happened so the behaviour can be verified in game.
/// </summary>
internal static class TraderFleaLauncher
{
    private static FieldInfo _menuOperationField;

    public static void Open(EMenuType type)
    {
        try
        {
            if (!MenuUiKeepAlive.Held)
            {
                InRaidMenusPlugin.Log.LogWarning(
                    "[InRaidMenus] trader/flea requested but MenuUI is gone. Enable 'EnableInRaidTraderFlea' " +
                    "(experimental) and restart the game; vanilla destroys MenuUI at raid start.");
            }

            var app = SPT.Reflection.Utils.ClientAppUtils.GetMainApp();
            if (app == null)
            {
                InRaidMenusPlugin.Log.LogWarning("[InRaidMenus] TarkovApplication not found.");
                return;
            }

            _menuOperationField ??= typeof(TarkovApplication).GetField(
                "_menuOperation", BindingFlags.Instance | BindingFlags.NonPublic);

            var menuOperation = _menuOperationField?.GetValue(app) as MainMenuShowOperation;
            if (menuOperation == null)
            {
                InRaidMenusPlugin.Log.LogWarning("[InRaidMenus] _menuOperation is null or unreadable.");
                return;
            }

            var manager = EftScreenManager.Instance;
            InRaidMenusPlugin.Log.LogInfo(
                $"[InRaidMenus] opening {type}; MenuUI alive={MenuUiKeepAlive.Held} " +
                $"Traders={HasScreen(EEftScreenType.Traders)} Trader={HasScreen(EEftScreenType.Trader)} " +
                $"FleaMarket={HasScreen(EEftScreenType.FleaMarket)} " +
                $"current={manager.CurrentBaseScreenController?.ScreenType}");

            // Do not close the inventory manually: ScreenManager.PrepareShow queues the current
            // screen as PreviousScreen and closes it, so closing the trader/flea screen returns
            // the player to the raid inventory.
            menuOperation.ShowScreen(type, true);

            InRaidMenusPlugin.Log.LogInfo($"[InRaidMenus] ShowScreen({type}) called; current={manager.CurrentBaseScreenController?.ScreenType}");
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log.LogError("[InRaidMenus] failed to open trader/flea screen: " + e);
        }
    }

    private static bool HasScreen(EEftScreenType screenType)
    {
        try
        {
            return EftScreenManager.Instance.TryGetScreen(screenType, out _);
        }
        catch
        {
            return false;
        }
    }
}
