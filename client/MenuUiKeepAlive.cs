using System;
using Comfort.Common;
using EFT;
using EFT.UI;
using UnityEngine;

namespace InRaidMenus;

/// <summary>
/// Experimental: prevents TarkovApplication from destroying MenuUI at raid start so the
/// vanilla trader/flea screens stay registered and usable inside the raid.
///
/// Hooked through the Harmony prefix on UnityEngine.Object.DestroyImmediate(Object); it only
/// matches the MenuUI root GameObject while a GameWorld is instantiated (raid), so every other
/// DestroyImmediate call in the game is untouched. On raid end (GameWorld released) the held
/// object is destroyed immediately so the normal MainMenu flow cannot create a duplicate singleton.
/// </summary>
internal static class MenuUiKeepAlive
{
    private static GameObject _held;
    private static bool _allowDestroy;
    private static int _errorCount;

    public static bool Held => _held != null;

    /// <summary>Returns true to skip the destroy (Harmony prefix semantics).</summary>
    public static bool ShouldKeep(UnityEngine.Object target)
    {
        try
        {
            if (!ModSettings.EnableTraderFlea || _allowDestroy)
            {
                return false;
            }

            // Unity objects can be "fake null" (destroyed native object with a live managed
            // wrapper); GetComponent on one throws NullReferenceException, so use Unity's
            // overloaded equality before touching it.
            if (!(target is GameObject go) || go == null)
            {
                return false;
            }

            // Only inside a raid; outside, the game must be able to replace the menu.
            if (!Singleton<GameWorld>.Instantiated)
            {
                return false;
            }

            if (go.GetComponent<MenuUI>() == null)
            {
                return false;
            }

            // Only keep it once. Any later attempt to destroy the same object (e.g. the
            // MainMenu rebuild after the raid) is allowed through so no duplicate singleton
            // can be created.
            if (ReferenceEquals(_held, go))
            {
                _held = null;
                return false;
            }

            if (_held == null)
            {
                _held = go;
                InRaidMenusPlugin.Log.LogWarning(
                    "[InRaidMenus] kept MenuUI alive during raid (experimental EnableInRaidTraderFlea). " +
                    "Trader/flea screens remain registered via EftScreenManager.");
            }

            return true;
        }
        catch (Exception e)
        {
            // DestroyImmediate is called very often; log the first few failures and then only
            // every 500th so a game-side edge case cannot flood the log.
            if (_errorCount < 3 || _errorCount % 500 == 0)
            {
                InRaidMenusPlugin.Log.LogError($"[InRaidMenus] keep-alive check failed (#{_errorCount}): {e}");
            }

            _errorCount++;
            return false;
        }
    }

    public static void Tick()
    {
        if (_held == null)
        {
            return;
        }

        // Raid has ended (GameWorld released): release the extra MenuUI before the menu rebuilds.
        if (!Singleton<GameWorld>.Instantiated)
        {
            InRaidMenusPlugin.Log.LogInfo("[InRaidMenus] raid ended, releasing the kept MenuUI.");
            Release();
        }
    }

    public static void Release()
    {
        if (_held == null)
        {
            return;
        }

        try
        {
            var go = _held;
            _held = null;

            // The kept menu UI may still hold the hideout screen overlay (the raid's hideout window
            // is cloned from it). Its AreaIcons subscribe to the hideout production controllers and
            // only unsubscribe in Close(); destroying the held UI without closing them leaves dead
            // delegates that throw on every production update - also after returning to the menu.
            try
            {
                InRaidMenus.HideoutFacilitiesUi.CloseHideoutComponents(go);
            }
            catch
            {
                // best effort
            }

            _allowDestroy = true;
            UnityEngine.Object.DestroyImmediate(go);
            _allowDestroy = false;
            InRaidMenusPlugin.Log.LogInfo("[InRaidMenus] kept MenuUI destroyed.");
        }
        catch (Exception e)
        {
            _allowDestroy = false;
            InRaidMenusPlugin.Log.LogError("[InRaidMenus] failed to destroy the kept MenuUI: " + e);
        }
    }
}
