using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using EFT.InventoryLogic.Operations;
using EFT.UI;
using EFT.UI.Screens;
using HarmonyLib;
using UnityEngine;

namespace InRaidMenus.Patches;

/// <summary>
/// The vanilla stash panel only enables its real feature set when the stash is owned by a
/// BackEndInventoryController: the search tab/window, the sorting-table tab/window, the sort panel
/// (IsAllowedToSort), the pin/lock mode buttons, the quick lock/pin keys and the lobby-only
/// elements are all gated on `owner is BackEndInventoryController`. In a raid the stash is owned by
/// the player's controller, which is why every one of those features silently did nothing.
///
/// The screen therefore uses the menu's backend controller again (like the main menu), but that
/// controller's Execute is redirected to a local execution while the in-raid stash screen is open:
/// the operation is applied to the shared profile inventory directly instead of being sent to the
/// server in the middle of the raid. The UI therefore sees exactly the setup it was written for,
/// while item changes stay client-side until the raid-end merge.
/// </summary>
internal static class RaidStashContext
{
    public static InventoryController MenuController { get; private set; }

    public static InventoryController RaidController { get; private set; }

    public static void Bind(InventoryController menuController, InventoryController raidController)
    {
        MenuController = menuController;
        RaidController = raidController;

        // 0.1.50: the user wants the stash screen to be the raid character ("以战局内的角色为准").
        // The menu's backend controller can hold a different Profile/Inventory instance than the
        // raid player, which makes the stash screen show its own independent equipment set. Detect
        // that and re-bind the screen controller to the raid inventory.
        SynchronizeInventory(menuController, raidController);

        // The raid player's controller re-pointed the stash to itself when it was created; give the
        // containers back to the backend controller so the vanilla lobby code recognises them.
        Repoint(menuController);

        // Items taken out of the stash must not show "尚未搜索": the raid search controller only
        // knows the equipment it uncovered at raid start.
        RaidStashUi.MarkStashItemsKnown(menuController);

        // 0.1.48: the vanilla inventory screen is a reused screen and opens on the Gear tab. Its
        // character preview is only rebuilt when the Overall tab is selected, so in a raid it kept
        // the character model from the last menu show (old equipment) while the slots around it
        // were live. Rebuild the preview from the raid player's live profile and keep it in sync.
        RaidStashCharacterModel.Bind(raidController);
    }

    public static void Unbind()
    {
        RaidStashCharacterModel.Unbind();

        try
        {
            Repoint(RaidController);
        }
        catch
        {
            // the raid controller may already be gone
        }

        MenuController = null;
        RaidController = null;
    }

    public static bool IsMenuController(InventoryController controller)
    {
        return controller != null && ReferenceEquals(controller, MenuController);
    }

    /// <summary>
    /// True when the address is owned by the raid player's controller while the operation runs
    /// through the menu controller (the setup of the raid stash screen). Vanilla compares the two
    /// directly, which made special-slot moves look like "looting someone else's special slot".
    /// </summary>
    public static bool IsRaidOwnedByMenu(object owner, object controller)
    {
        return RaidController != null
               && MenuController != null
               && ReferenceEquals(owner, RaidController)
               && ReferenceEquals(controller, MenuController);
    }

    /// <summary>
    /// Make the stash screen use the raid player's inventory. In a raid the menu controller is a
    /// leftover from the menu session; when SPT replaced the profile for the raid, it kept the old
    /// Inventory object, so the screen showed (and edited) a second, independent equipment set.
    /// </summary>
    private static void SynchronizeInventory(InventoryController menuController, InventoryController raidController)
    {
        try
        {
            var menuInventory = menuController != null ? menuController.Inventory : null;
            var raidInventory = raidController != null ? raidController.Inventory : null;
            var menuProfile = menuController != null ? menuController.Profile : null;
            var raidProfile = raidController != null ? raidController.Profile : null;
            InRaidMenusPlugin.Log?.LogInfo(
                "[InRaidMenus] stash screen inventory check: menu=" + DescribeInventory(menuInventory) +
                ", raid=" + DescribeInventory(raidInventory) +
                ", same=" + ReferenceEquals(menuInventory, raidInventory) +
                ", sameProfile=" + ReferenceEquals(menuProfile, raidProfile) +
                ", menuProfile=" + (menuProfile != null ? menuProfile.ProfileId : "none") +
                ", raidProfile=" + (raidProfile != null ? raidProfile.ProfileId : "none") + ".");

            if (menuInventory == null || raidInventory == null || ReferenceEquals(menuInventory, raidInventory))
            {
                return;
            }

            // ReplaceInventory is the game's own way to point a controller at another inventory
            // (it also re-subscribes the weight events). The menu controller then edits exactly
            // the items the raid character carries.
            menuController.ReplaceInventory(raidInventory);
            InRaidMenusPlugin.Log?.LogInfo(
                "[InRaidMenus] re-bound the stash screen controller to the raid inventory " +
                "(the menu controller had a different one).");
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning(
                "[InRaidMenus] synchronizing the stash screen inventory failed: " + e.Message);
        }
    }

    private static string DescribeInventory(Inventory inventory)
    {
        if (inventory == null)
        {
            return "none";
        }

        try
        {
            var stash = inventory.Stash;
            var equipment = inventory.Equipment;
            var armor = equipment != null ? equipment.GetSlot(EquipmentSlot.ArmorVest)?.ContainedItem : null;
            var primary = equipment != null ? equipment.GetSlot(EquipmentSlot.FirstPrimaryWeapon)?.ContainedItem : null;
            return "stash=" + (stash != null ? stash.Id.ToString() : "none") +
                   ", armor=" + (armor != null ? armor.Id.ToString() : "none") +
                   ", primary=" + (primary != null ? primary.Id.ToString() : "none");
        }
        catch (Exception e)
        {
            return "unreadable (" + e.Message + ")";
        }
    }

    private static void Repoint(InventoryController controller)
    {
        var inventory = controller != null ? controller.Inventory : null;
        if (inventory == null)
        {
            return;
        }

        try
        {
            if (inventory.Stash != null)
            {
                inventory.Stash.CurrentAddress = controller.CreateItemAddress();
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] re-pointing the stash failed: " + e.Message);
        }

        try
        {
            if (inventory.QuestStashItems != null)
            {
                inventory.QuestStashItems.CurrentAddress = controller.CreateItemAddress();
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] re-pointing the quest-item stash failed: " + e.Message);
        }
    }
}

/// <summary>
/// Keeps the character preview of the raid stash screen identical to the raid player.
///
/// The screen is a reused vanilla UI and its character model is a MenuPlayerPoser created once
/// and then cached. In a raid it showed the character from the last menu show (menu equipment)
/// while the equipment slots next to it were live. Instead of guessing which tab owns the model,
/// this scans the loaded scene for every visible menu poser, rebuilds its owning PlayerModelView
/// from the raid player's live profile and puts the new model back at the exact same transform.
/// It runs when the stash screen opens and again whenever the raid equipment changes.
/// </summary>
internal static class RaidStashCharacterModel
{
    private static InventoryController _raid;
    private static bool _scheduled;
    private static int _refreshes;

    public static void Bind(InventoryController raid)
    {
        Unbind();
        _raid = raid;
        if (raid != null)
        {
            raid.AddItemEvent += OnItemEvent;
            raid.RemoveItemEvent += OnItemEvent;
        }

        Schedule("the stash screen opened");
    }

    public static void Unbind()
    {
        if (_raid != null)
        {
            _raid.AddItemEvent -= OnItemEvent;
            _raid.RemoveItemEvent -= OnItemEvent;
        }

        _raid = null;
    }

    private static void OnItemEvent(ItemEventArgs args)
    {
        try
        {
            if (args == null || _raid == null || !RaidStashUi.IsShown)
            {
                return;
            }

            var equipment = _raid.Inventory != null ? _raid.Inventory.Equipment : null;
            if (equipment == null)
            {
                return;
            }

            var root = args.Location != null ? args.Location.GetRootItem() : null;
            if (!ReferenceEquals(root, equipment))
            {
                return;
            }

            Schedule("the raid equipment changed");
        }
        catch
        {
            // an equipment event must never break the game
        }
    }

    private static void Schedule(string why)
    {
        if (_scheduled || InRaidMenusPlugin.Instance == null)
        {
            return;
        }

        _scheduled = true;
        InRaidMenusPlugin.Instance.StartCoroutine(Run(why));
    }

    private static IEnumerator Run(string why)
    {
        // Bind runs before the screen is queued: wait until it really is the current screen.
        for (var frame = 0; frame < 180 && !RaidStashUi.IsShown; frame++)
        {
            yield return null;
        }

        // Let the item operation and the slot views settle before the model is rebuilt.
        yield return null;
        _scheduled = false;

        yield return Guard(ReplaceVisibleModels(why));
    }

    private static IEnumerator Guard(IEnumerator inner)
    {
        while (true)
        {
            object current;
            try
            {
                if (!inner.MoveNext())
                {
                    yield break;
                }

                current = inner.Current;
            }
            catch (Exception e)
            {
                InRaidMenusPlugin.Log?.LogWarning(
                    "[InRaidMenus] refreshing the character preview failed: " + e.Message);
                yield break;
            }

            yield return current;
        }
    }

    private static IEnumerator ReplaceVisibleModels(string why)
    {
        var player = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance.MainPlayer : null;
        var profile = player != null ? player.Profile : null;
        var visual = profile != null ? profile.GetVisualEquipmentState(firstLevelItemsOnly: false) : null;
        if (visual == null || _raid == null)
        {
            InRaidMenusPlugin.Log?.LogWarning(
                "[InRaidMenus] no live profile for the character preview (" + why + ").");
            yield break;
        }

        // Evidence for the "independent equipment set" report: is the equipment build/preset
        // panel active (it shows a build, not the live character) and what does it display?
        try
        {
            var screen = EftScreenManager.Instance != null
                ? (EftScreenManager.Instance.CurrentScreenController as InventoryScreen.InventoryScreenController)?.Screen
                : null;
            var buildPanel = screen != null && screen._itemsPanel != null ? screen._itemsPanel._equipmentBuildPanel : null;
            if (buildPanel != null)
            {
                InRaidMenusPlugin.Log?.LogInfo(
                    "[InRaidMenus] equipment build panel: active=" + buildPanel.gameObject.activeInHierarchy +
                    ", preset=" + (buildPanel._lastPresetName != null ? buildPanel._lastPresetName.text : "?") + ".");
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] reading the equipment build panel failed: " + e.Message);
        }

        var views = Resources.FindObjectsOfTypeAll<PlayerModelView>()
            .Where(view => view != null && view.gameObject != null
                           && view.gameObject.scene.IsValid() && view.gameObject.scene.isLoaded)
            .ToArray();
        var posers = Resources.FindObjectsOfTypeAll<MenuPlayerPoser>()
            .Where(poser => poser != null && poser.gameObject != null
                            && poser.gameObject.scene.IsValid() && poser.gameObject.scene.isLoaded)
            .ToArray();

        InRaidMenusPlugin.Log?.LogInfo(
            "[InRaidMenus] character preview scan (" + why + "): " + views.Length +
            " model view(s), " + posers.Length + " menu poser(s).");
        foreach (var poser in posers)
        {
            InRaidMenusPlugin.Log?.LogInfo(
                "[InRaidMenus]   menu poser active=" + poser.gameObject.activeInHierarchy +
                " at " + poser.transform.position.ToString("F1") +
                " path=" + PathOf(poser.transform));
        }

        var replaced = 0;
        foreach (var view in views)
        {
            MenuPlayerPoser current = null;
            try
            {
                current = view.ModelPlayerPoser;
            }
            catch
            {
                // a view without a model
            }

            if (current == null || current.gameObject == null || !current.gameObject.activeInHierarchy)
            {
                // Only the model that is actually visible is replaced.
                continue;
            }

            var oldParent = current.transform.parent;
            var oldPosition = current.transform.position;
            var oldRotation = current.transform.rotation;

            Task task;
            try
            {
                view.Close();
                task = view.Show(visual, _raid, null, 0f, null, animateWeapon: true);
            }
            catch (Exception e)
            {
                InRaidMenusPlugin.Log?.LogWarning(
                    "[InRaidMenus] rebuilding a character model failed: " + e.Message);
                continue;
            }

            yield return RaidHandsBundles.WaitForTask(task, 30f);
            yield return null;

            try
            {
                var fresh = view.ModelPlayerPoser;
                if (fresh == null || fresh.gameObject == null)
                {
                    InRaidMenusPlugin.Log?.LogWarning(
                        "[InRaidMenus] the rebuilt character model did not appear (" + why + ").");
                    continue;
                }

                fresh.transform.SetParent(oldParent, worldPositionStays: true);
                fresh.transform.position = oldPosition;
                fresh.transform.rotation = oldRotation;
                fresh.gameObject.SetActive(true);
                replaced++;
            }
            catch (Exception e)
            {
                InRaidMenusPlugin.Log?.LogWarning(
                    "[InRaidMenus] replacing a character model failed: " + e.Message);
            }
        }

        _refreshes++;
        InRaidMenusPlugin.Log?.LogInfo(
            "[InRaidMenus] character preview refresh #" + _refreshes + " (" + why +
            "): replaced " + replaced + " visible model(s).");
    }

    private static string PathOf(Transform transform)
    {
        try
        {
            var parts = new List<string>();
            for (var t = transform; t != null; t = t.parent)
            {
                parts.Add(t.name);
            }

            parts.Reverse();
            return string.Join("/", parts);
        }
        catch
        {
            return "?";
        }
    }
}

/// <summary>
/// Runs the backend controller's operations locally while the in-raid stash screen is open, so the
/// vanilla stash features (search, sorting table, sort, pin/lock) work without sending inventory
/// transactions to the server mid-raid.
/// </summary>
[HarmonyPatch(typeof(BackEndInventoryController), nameof(BackEndInventoryController.Execute),
    new[] { typeof(EFT.InventoryLogic.Operations.AbstractOperation), typeof(Callback) })]
internal static class RaidStashBackendLocalPatch
{
    [HarmonyPrefix]
    private static bool Prefix(BackEndInventoryController __instance, EFT.InventoryLogic.Operations.AbstractOperation operation, Callback networkCallback)
    {
        if (operation == null || __instance == null || !RaidStashUi.IsShown)
        {
            return true;
        }

        if (!RaidStashContext.IsMenuController(__instance))
        {
            return true;
        }

        try
        {
            if (!__instance.CanExecute(operation))
            {
                operation.Dispose();
                networkCallback?.Fail($"Can't execute {operation}", 1);
                return false;
            }

            // Same as ItemController.Execute, but without the backend round-trip: the operation is
            // applied to the shared profile inventory right away (synchronously, which is also what
            // third-party stash tools such as StashManagementHelper expect).
            operation.Execute(result =>
            {
                if (!result.Succeed)
                {
                    InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] local stash operation failed: " + result.Error);
                }

                networkCallback?.Invoke(result);
            });
            return false;
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] local stash operation threw: " + e);
            return true;
        }
    }
}
