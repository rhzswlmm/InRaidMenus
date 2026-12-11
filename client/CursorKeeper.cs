using System;
using System.Collections;
using System.Runtime.InteropServices;
using EFT.UI.Screens;
using UnityEngine;

namespace InRaidMenus.Patches;

/// <summary>
/// In a raid the game locks the cursor while the HUD has the mouse look (the OS cursor is pulled to
/// the middle of the screen), so any screen that opens afterwards - Tab, our buttons, a vanilla
/// screen - shows the cursor in the centre instead of where the player left it.
///
/// This keeps the last position the cursor had while a UI screen was open and puts it back as soon
/// as the next screen unlocks the cursor. It also only writes when the cursor is still near the
/// screen centre, so a player who already moved the mouse is never fought.
/// </summary>
internal static class CursorKeeper
{
    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    private static Vector2 _lastScreenPosition;
    private static bool _hasPosition;
    private static bool _restoring;
    private static bool _subscribed;
    private static bool _warned;

    /// <summary>Remember the cursor while a UI screen is open (the HUD has no usable position).</summary>
    public static void Tick()
    {
        try
        {
            Subscribe();

            if (_restoring || Cursor.lockState == CursorLockMode.Locked)
            {
                return;
            }

            var manager = EftScreenManager.Instance;
            var current = manager != null ? manager.CurrentScreenController : null;
            if (current == null || current.ScreenType == EEftScreenType.BattleUI)
            {
                return;
            }

            var position = Input.mousePosition;
            if (position.x <= 0f && position.y <= 0f)
            {
                return;
            }

            _lastScreenPosition = position;
            _hasPosition = true;
        }
        catch
        {
            // never break the update loop
        }
    }

    /// <summary>Position to restore when the current screen closes.</summary>
    public static Vector2 Capture()
    {
        try
        {
            return Input.mousePosition;
        }
        catch
        {
            return Vector2.zero;
        }
    }

    /// <summary>Restore the cursor once the game shows a cursor again (the next screen is up).</summary>
    public static void RestoreWhenUnlocked(Vector2 unityPosition)
    {
        if (InRaidMenusPlugin.Instance == null || (unityPosition.x <= 0f && unityPosition.y <= 0f))
        {
            return;
        }

        InRaidMenusPlugin.Instance.StartCoroutine(Restore(unityPosition));
    }

    private static void Subscribe()
    {
        if (_subscribed)
        {
            return;
        }

        var manager = EftScreenManager.Instance;
        if (manager == null)
        {
            return;
        }

        manager.OnScreenChanged += OnScreenChanged;
        _subscribed = true;
    }

    private static void OnScreenChanged(EEftScreenType screenType)
    {
        if (screenType == EEftScreenType.BattleUI || !_hasPosition)
        {
            return;
        }

        RestoreWhenUnlocked(_lastScreenPosition);
    }

    private static IEnumerator Restore(Vector2 target)
    {
        _restoring = true;

        var screenCenter = new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
        var applied = false;

        for (var frame = 0; frame < 120; frame++)
        {
            if (Cursor.lockState != CursorLockMode.Locked)
            {
                var current = (Vector2)Input.mousePosition;

                if (Vector2.Distance(current, target) <= 10f)
                {
                    break;
                }

                // The game just recentred the cursor: put it back. If it is somewhere else, the
                // player already moved it - leave it alone.
                if (Vector2.Distance(current, screenCenter) <= 60f)
                {
                    SetPosition(target);
                    applied = true;
                }
                else
                {
                    break;
                }
            }

            yield return null;
        }

        _restoring = false;

        if (applied)
        {
            InRaidMenusPlugin.Log?.LogInfo(
                $"[InRaidMenus] restored the cursor to ({Mathf.RoundToInt(target.x)}, {Mathf.RoundToInt(target.y)}) " +
                "after the screen switch.");
        }
    }

    private static void SetPosition(Vector2 unityPosition)
    {
        try
        {
            SetCursorPos(Mathf.RoundToInt(unityPosition.x), Mathf.RoundToInt(Screen.height - unityPosition.y));
        }
        catch (Exception e)
        {
            if (!_warned)
            {
                _warned = true;
                InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] restoring the cursor position failed: " + e.Message);
            }
        }
    }
}
