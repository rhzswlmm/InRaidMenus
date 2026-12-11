using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Linq;
using System.Reflection;
using Comfort.Common;
using Diz.DependencyManager;
using Diz.Resources;
using EFT;
using EFT.InputSystem;
using Diz.LanguageExtensions;
using EFT.Interactive;
using EFT.InventoryLogic;
using EFT.InventoryLogic.Operations;
using EFT.UI;
using EFT.UI.DragAndDrop;
using HarmonyLib;
using UnityEngine;

namespace InRaidMenus.Patches;

/// <summary>
/// Tab inside a raid must not reopen the stash through the task bar: it closes an open inventory
/// screen, otherwise it opens the default view (nearby items with Loot In Vicinity, the stash
/// without it).
/// </summary>
[HarmonyPatch(typeof(MenuTaskBar), nameof(MenuTaskBar.TranslateCommand))]
internal static class RaidTabRoutingPatch
{
    [HarmonyPrefix]
    private static bool Prefix(ECommand command, ref InputNode.ETranslateResult __result)
    {
        if (!command.IsCommand(ECommand.ToggleInventory) || !RaidStashUi.IsRaidBattleUi())
        {
            return true;
        }

        __result = RaidStashUi.HandleTabCommand();
        return false;
    }
}

/// <summary>
/// Vanilla also hides the pin/lock interactions when InGameStatus.InRaid is true. If the Gameplay
/// patch above is bypassed (the getter can be inlined), this repeats the same decision here - the
/// only difference to vanilla is that the raid flag is ignored while the stash screen is open.
/// </summary>
[HarmonyPatch(typeof(ItemContextInteractionsSwitcher), nameof(ItemContextInteractionsSwitcher.IsActive))]
internal static class RaidStashPinLockPatch
{
    [HarmonyPrefix]
    private static bool Prefix(ItemContextInteractionsSwitcher __instance, EItemInfoButton button, ref bool __result)
    {
        if (!RaidStashUi.IsShown || __instance == null)
        {
            return true;
        }

        if (button != EItemInfoButton.SetPin && button != EItemInfoButton.SetLock
            && button != EItemInfoButton.SetUnPin && button != EItemInfoButton.SetUnLock)
        {
            return true;
        }

        if (!__instance.Gameplay)
        {
            // the Gameplay patch already made vanilla treat this as a lobby screen
            return true;
        }

        var item = __instance._item;
        var controller = __instance._itemController as InventoryController;
        if (item == null || controller == null)
        {
            return true;
        }

        if (!ItemManipulator.IsPinLockStateAllowed(EItemPinLockState.Pinned, item.Parent, controller))
        {
            return true;
        }

        bool allowed;
        switch (item.PinLockState)
        {
            case EItemPinLockState.Free:
                allowed = button == EItemInfoButton.SetLock || button == EItemInfoButton.SetPin;
                break;
            case EItemPinLockState.Pinned:
                allowed = button == EItemInfoButton.SetLock || button == EItemInfoButton.SetUnPin;
                break;
            case EItemPinLockState.Locked:
                allowed = button == EItemInfoButton.SetUnLock || button == EItemInfoButton.SetPin;
                break;
            default:
                return true;
        }

        if (!allowed)
        {
            return true;
        }

        __result = true;
        InRaidMenusPlugin.Log?.LogInfo(
            $"[InRaidMenus] pin/lock interaction {button} allowed by the raid bypass (Gameplay was still true).");
        return false;
    }
}

/// <summary>
/// The equipment panel decides "own equipment" versus "someone else's" by comparing the equipment
/// address owner with the controller that draws it. The stash screen draws the player's equipment
/// with the menu controller while the equipment address still belongs to the raid player, so the
/// panel fell back to the other-player layout (dogtag slot visible, secured-container slots hidden).
/// Force the own-equipment layout while the stash screen is open.
/// </summary>
[HarmonyPatch(typeof(InventoryController), nameof(InventoryController.IsAllowedToSeeEquipmentSlot))]
internal static class RaidStashEquipmentSlotsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref bool __result, Slot slot, EquipmentSlot slotName)
    {
        if (!RaidStashUi.IsShown || slot == null || slot.Deleted)
        {
            return;
        }

        __result = !InventoryController._hiddenFromSelf.Contains(slotName);
    }
}

/// <summary>
/// ContainersPanel (the pockets/rig/backpack/secured-container/dogtag column) decides the same
/// "own equipment or someone else's" question through IsAllowedToSeeSlot. The stash screen draws
/// the player's equipment with the menu controller while the slot address still belongs to the
/// raid player, so ContainersPanel fell back to the other-player layout: it showed the dogtag slot
/// and hid the secured-container (special equipment) slot. Force the own-equipment layout too.
/// </summary>
[HarmonyPatch(typeof(InventoryController), nameof(InventoryController.IsAllowedToSeeSlot))]
internal static class RaidStashContainerSlotsPatch
{
    [HarmonyPostfix]
    private static void Postfix(ref bool __result, Slot slot, EquipmentSlot slotName)
    {
        if (!RaidStashUi.IsShown || slot == null || slot.Deleted)
        {
            return;
        }

        __result = !InventoryController._hiddenFromSelf.Contains(slotName);
    }
}

/// <summary>
/// SearchableSlotView decides "show this container's special slots (特殊装备栏)" with
/// `_showSlots = itemController == slot.ParentItem.Owner`. The stash screen draws the player's
/// equipment with the menu controller while the equipment item is still owned by the raid player,
/// so that check failed and the special-slot panel was never created. While the stash screen is
/// open, create it anyway (the same one the lobby shows for the equipped rig/backpack).
/// </summary>
[HarmonyPatch(typeof(SearchableSlotView), nameof(SearchableSlotView.Show))]
internal static class SpecialSlotsShownPatch
{
    [HarmonyPostfix]
    private static void Postfix(SearchableSlotView __instance)
    {
        if (!RaidStashUi.IsShown || __instance == null)
        {
            return;
        }

        try
        {
            var traverse = Traverse.Create(__instance);
            if (traverse.Field<bool>("_showSlots").Value)
            {
                return;
            }

            traverse.Field("_showSlots").SetValue(true);
            var item = __instance.Slot != null ? __instance.Slot.ContainedItem : null;
            if (item != null)
            {
                __instance.CreateSlots(item);
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] creating the special slots panel failed: " + e.Message);
        }
    }
}

/// <summary>
/// ItemManipulator.CanModifyItem refuses to remove an item from a special slot when the slot's
/// owner is not the controller running the operation:
///     if (from.GetOwner() != controller && from.IsSpecialSlotAddress()) -> "cannot move during raid"
/// In the raid stash screen the address is owned by the raid player (RootItem address) while the
/// screen operates through the menu controller, so every item in the special equipment slots
/// (特殊装备栏) was reported as unmovable. Both controllers drive the same profile, so allow it
/// while the stash screen is open - exactly the vanilla situation (owner == controller).
/// </summary>
[HarmonyPatch(typeof(ItemManipulator), nameof(ItemManipulator.CanModifyItem))]
internal static class SpecialSlotMoveGuardPatch
{
    [HarmonyPostfix]
    private static void Postfix(ItemAddress from, ItemController controller, ref Error error, ref bool __result)
    {
        if (__result || error == null || from == null || controller == null || !RaidStashUi.IsShown)
        {
            return;
        }

        if (!(error is ItemManipulator.CantRemoveFromEquipmentSlotDuringRaid))
        {
            return;
        }

        try
        {
            if (RaidStashContext.IsRaidOwnedByMenu(from.GetOwner(), controller))
            {
                __result = true;
                error = null;
                InRaidMenusPlugin.Log?.LogInfo(
                    "[InRaidMenus] allowed a special-slot move (menu screen, raid-owned address).");
            }
        }
        catch
        {
            // leave the vanilla refusal
        }
    }
}

/// <summary>
/// The lobby inventory screen is a reused screen (EftScreenManager keeps one instance per screen
/// type). Its ItemsPanel keeps its own "already shown" flag and can keep the equipment panel and
/// the containers from the previous show (the menu character). When this mod opens the screen in a
/// raid, force the panel to rebuild so the character slots and containers are the raid player's.
/// </summary>
[HarmonyPatch(typeof(InventoryScreen), nameof(InventoryScreen.Show),
    new[] { typeof(InventoryScreen.InventoryScreenController) })]
internal static class RaidStashScreenRebuildPatch
{
    [HarmonyPrefix]
    private static void Prefix(InventoryScreen __instance, InventoryScreen.InventoryScreenController controller)
    {
        try
        {
            if (__instance == null || !(controller is RaidStashInventoryScreenController))
            {
                return;
            }

            if (__instance._itemsPanel != null)
            {
                __instance._itemsPanel.gameObject.SetActive(false);
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning(
                "[InRaidMenus] forcing the raid stash screen to rebuild failed: " + e.Message);
        }
    }
}

/// <summary>
/// The vanilla confirmation window is disabled during a raid: ItemUiContext.method_1 short-cuts
///     if (InGameStatus.InRaid && !forceShow) { acceptAction?.Invoke(); ... return; }
/// so the sort button's UI/Inventory/SortAcceptConfirmation is accepted immediately and the stash
/// sorts without ever showing a dialog (this is exactly what the raid sort button did). While the
/// raid stash screen is open the sort dialog is forced to show - the same dialog the main menu
/// shows. Only that one dialog is forced: forcing every message window also turned the discard
/// confirmation ("是否销毁") into a popup, while vanilla in a raid accepts it and throws the item
/// directly.
/// </summary>
[HarmonyPatch(typeof(ItemUiContext), "method_1")]
internal static class RaidStashDialogPatch
{
    [HarmonyPrefix]
    private static void Prefix(string description, ref bool forceShow)
    {
        if (forceShow || !RaidStashUi.IsShown)
        {
            return;
        }

        try
        {
            if (string.Equals(description, "UI/Inventory/SortAcceptConfirmation".Localized(), StringComparison.Ordinal))
            {
                forceShow = true;
            }
        }
        catch
        {
            // leave the vanilla behaviour
        }
    }
}

/// <summary>
/// 仓库界面的"丢弃"在原版里走的是界面所在控制器（菜单的 OfflineInventoryController）的
/// ThrowItem：它只做 RemoveOperation，把物品从容器里删掉，不会调用 GameWorld.ThrowItem
/// 生成地上的掉落物。所以从仓库丢东西只会"消失"，而角色身上（战局控制器）丢出去是正常的。
///
/// 这里不改变界面流程（确认框、右键菜单全是原版），只在真正执行丢弃时把操作交给战局玩家的
/// 控制器：用 ItemManipulator.Discard(ignoreRestrictions: true) 做一次模拟，再构造原版的
/// ThrowOperation 交给战局控制器执行。ThrowOperation 收尾时会调用 GameWorld.ThrowItem。
///
/// 0.1.45：这里回到 0.1.43 的同步改道，不再做任何 bundle 门禁。0.1.44 在丢弃前检查 bundle，
/// 没就绪就取消并把物品留在仓库，这改变了原版表现（确认框已经点过，物品却没丢出去）。
/// bundle 改由战局开局时的后台预载负责（RaidHandsBundles.PreloadStash）；万一丢弃时仍有
/// bundle 没就绪，只有世界生成会被推迟到加载完成（RaidStashThrowSpawnDelayPatch），
/// 绝不取消、绝不提示、物品照样立刻从仓库移除。
/// </summary>
[HarmonyPatch(typeof(ItemController), nameof(ItemController.ThrowItem))]
internal static class RaidStashThrowRedirectPatch
{
    [HarmonyPrefix]
    private static bool Prefix(ItemController __instance, Item item, bool downDirection, Callback callback)
    {
        if (item == null || !Singleton<GameWorld>.Instantiated || !RaidStashUi.IsRaidBattleUi())
        {
            return true;
        }

        var player = Singleton<GameWorld>.Instance.MainPlayer;
        var raid = player != null ? player.InventoryController : null;
        if (raid == null || ReferenceEquals(raid, __instance))
        {
            return true;
        }

        // 0.1.47: this used to require the stash screen. The trader/flea/mail screens opened over
        // the raid use the same backend menu controller, and a throw from there ran the vanilla
        // menu ThrowItem (RemoveOperation only): the item vanished without a world object. Any
        // throw handled by the backend controller while a raid is running is routed instead.
        if (!(__instance is BackEndInventoryController))
        {
            return true;
        }

        // No bundle gate. Whatever the asset state is, the discard is routed now - the
        // confirmation the user already accepted must never be turned into a cancellation.
        RouteThrow(item, raid, callback, downDirection);
        return false;
    }

    /// <summary>
    /// The proven 0.1.43 route: simulate the discard on the raid controller, build the vanilla
    /// ThrowOperation and let that controller execute it. ThrowOperation.Dispose then calls
    /// GameWorld.ThrowItem, which spawns the world object. If the item's prefab bundles are not
    /// in memory yet, <see cref="RaidStashThrowSpawnDelayPatch"/> holds only that world spawn
    /// until they are loaded - the operation itself (and the item removal) is never cancelled.
    /// </summary>
    private static void RouteThrow(Item item, InventoryController raid, Callback callback, bool downDirection)
    {
        var executed = false;
        try
        {
            // 战局控制器的搜索状态不认识仓库物品，先登记为已知，避免 CanModifyItem 抛出未知物品错误。
            if (raid.SearchController is ActiveSearchController search)
            {
                foreach (var child in item.GetAllItems())
                {
                    search.SetItemAsTemporaryKnown(child);
                }

                search.SetItemAsTemporaryKnown(item);
            }

            var discard = ItemManipulator.Discard(item, raid, ignoreRestrictions: true, simulate: true);
            if (discard.Failed)
            {
                InRaidMenusPlugin.Log?.LogWarning(
                    "[InRaidMenus] cannot discard " + RaidHandsBundles.Describe(item) + ": " + discard.Error);
                callback?.Invoke(discard.ToResult());
                return;
            }

            var throwResult = new ThrowResult(discard.Value, new IgnoreDiscardLimitsResult(), raid);
            // 交给战局控制器自己把结果转换成 ThrowOperation（它会带上玩家），
            // 这样也不用在插件里直接引用 ThrowOperation 这种带额外程序集依赖的类型。
            var operation = raid.ConvertOperationResultToOperation(throwResult);
            if (operation is ThrowOperation throwOperation)
            {
                throwOperation._downDirection = downDirection;
            }

            executed = true;
            raid.Execute(operation, callback);
            InRaidMenusPlugin.Log?.LogInfo(
                "[InRaidMenus] routed the stash discard through the raid player controller. Item: " +
                RaidHandsBundles.Describe(item));
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] routing the stash discard failed: " + e);
            if (!executed)
            {
                callback?.Invoke(new FailedInventoryResult(new RaidStashRoutingError(e.Message)));
            }
        }
    }
}

/// <summary>
/// Fallback for a throw whose prefab bundles or loot pool are still loading when the world object
/// would be created: only the GameWorld.ThrowItem call is held back until they are ready, then the
/// same vanilla call is made. The operation, its result and the item removal are not delayed,
/// nothing is cancelled and nothing is shown to the user.
/// </summary>
[HarmonyPatch(typeof(GameWorld), nameof(GameWorld.ThrowItem), new[] { typeof(Item), typeof(IPlayer), typeof(Vector3?) })]
internal static class RaidStashThrowWorldSpawnDelayPatch
{
    /// <summary>Items whose world spawn is being retried right now (stops the prefix from delaying its own retry).</summary>
    private static readonly HashSet<string> Retrying = new HashSet<string>();

    public static void Clear()
    {
        Retrying.Clear();
    }

    [HarmonyPrefix]
    private static bool Prefix(Item item, IPlayer player, Vector3? direction)
    {
        try
        {
            // 0.1.47: no longer limited to the stash screen or to one watched item. Any throw in a
            // raid whose prefab bundle / loot pool is not ready would silently produce no world
            // object (purchased items, items moved in from the stash, ...), so all get the same
            // silent retry.
            if (item == null || Retrying.Contains(item.Id) || !Singleton<GameWorld>.Instantiated
                || !RaidStashUi.IsRaidBattleUi())
            {
                return true;
            }

            var paths = RaidHandsBundles.CollectPrefabPaths(item);
            var check = RaidHandsBundles.Inspect(paths);
            var poolReady = RaidHandsBundles.IsPoolReady(item);
            if (check.Ready && poolReady)
            {
                return true;
            }

            if (check.Ready)
            {
                InRaidMenusPlugin.Log?.LogInfo(
                    "[InRaidMenus] the loot pool for " + RaidHandsBundles.Describe(item) +
                    " is not ready yet; delaying only the world spawn (the discard itself is not delayed).");
            }
            else
            {
                RaidHandsBundles.LogDifferences(
                    "delaying the world spawn of " + RaidHandsBundles.Describe(item), item, check);
            }

            var token = check.Ready
                ? null
                : RaidHandsBundles.Retain(paths, "the world spawn of " + RaidHandsBundles.Describe(item));
            if (InRaidMenusPlugin.Instance == null)
            {
                // The plugin is shutting down: spawn immediately, exactly like vanilla would.
                return true;
            }

            InRaidMenusPlugin.Instance.StartCoroutine(SpawnWhenLoaded(item, player, direction, token));
            return false;
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning(
                "[InRaidMenus] delaying the world spawn failed, spawning immediately: " + e.Message);
            return true;
        }
    }

    private static IEnumerator SpawnWhenLoaded(
        Item item,
        IPlayer player,
        Vector3? direction,
        DependencyGraph<IEasyBundle>.TokenBase token)
    {
        yield return RaidHandsBundles.WaitForLoad(token, RaidHandsBundles.WorldSpawnLoadTimeoutSeconds);

        // The bundle is in memory now; also make sure the loot pool exists (a missing pool is
        // what made armor discards create a prefab without a LootItem component).
        var pool = RaidHandsBundles.EnsurePool(item);
        if (pool != null)
        {
            yield return RaidHandsBundles.WaitForTask(pool, RaidHandsBundles.WorldSpawnLoadTimeoutSeconds);
        }

        try
        {
            if (item == null || !Singleton<IGameLevel>.Instantiated)
            {
                yield break;
            }

            // The same vanilla call ThrowOperation.Dispose would have made; the prefix lets it
            // through because this item is marked as being retried.
            Retrying.Add(item.Id);
            LootItem loot;
            try
            {
                loot = Singleton<IGameLevel>.Instance.ThrowItem(item, player, direction);
            }
            finally
            {
                Retrying.Remove(item.Id);
            }

            InRaidMenusPlugin.Log?.LogInfo(
                "[InRaidMenus] delayed world spawn for " + RaidHandsBundles.Describe(item) + ": " +
                (loot != null ? "created." : "still NOT created."));
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] the delayed world spawn failed: " + e);
        }
    }
}

/// <summary>
/// Keeps the loot registry usable when the same item is spawned again after its previous loot
/// object was destroyed without being unregistered. Loot In Vicinity deliberately skips the
/// vanilla GameWorld.DestroyLoot for an item that is already back in the player's inventory, so
/// the registry entry survives; the next throw of that item then fails with
/// "Key already been added" and its loot is never listed. Only a destroyed entry is removed -
/// a live duplicate is left to the game.
/// </summary>
[HarmonyPatch(typeof(LootItem), nameof(LootItem.Init))]
internal static class StaleLootRegistryPatch
{
    [HarmonyPrefix]
    private static void Prefix(Item item, GameWorld gameWorld)
    {
        try
        {
            if (item == null || gameWorld == null || gameWorld.LootItems == null)
            {
                return;
            }

            var netId = item.Id.GetHashCode();
            if (!gameWorld.LootItems.TryGetByKey(netId, out var existing) || existing != null)
            {
                // Not registered, or a live loot object: leave the vanilla behaviour.
                return;
            }

            gameWorld.LootItems.Remove(netId);
            InRaidMenusPlugin.Log?.LogWarning(
                "[InRaidMenus] removed a stale loot registry entry for " + RaidHandsBundles.Describe(item) +
                " (netId " + netId + ") before spawning it again.");
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] the stale loot registry check failed: " + e.Message);
        }
    }
}

/// <summary>Reported when the stash discard could not be routed through the raid player at all.</summary>
internal sealed class RaidStashRoutingError : InventoryError
{
    private readonly string _message;

    public RaidStashRoutingError(string message)
    {
        _message = message;
    }

    public override string GetLocalizedDescription()
    {
        return "In-Raid Menus: the discard could not be routed through the raid player: " + _message;
    }

    public override string ToString()
    {
        return GetLocalizedDescription();
    }
}

/// <summary>
/// 记录掉落物到底有没有生成。GameWorld.ThrowItem 内部会吞掉异常只打 Debug.LogError，
/// 返回 null 就说明地上什么都没有；返回非空则物品已经在世界里。这条日志就是验收依据：
/// 必须出现 "world spawn for &lt;物品&gt;: created at (x, y, z)"。
/// </summary>
[HarmonyPatch]
internal static class ThrowItemWorldLogPatch
{
    [HarmonyTargetMethod]
    private static MethodBase TargetMethod()
    {
        return typeof(GameWorld)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(m => m.Name == "ThrowItem" && m.GetParameters().Length == 3);
    }

    [HarmonyPostfix]
    private static void Postfix(Item item, object __result)
    {
        try
        {
            var text = "NOT created (null)";
            if (__result != null)
            {
                var component = __result as Component;
                text = component != null
                    ? "created at " + component.transform.position.ToString("F2")
                    : "created";
            }

            InRaidMenusPlugin.Log?.LogInfo(
                "[InRaidMenus] world spawn for " + RaidHandsBundles.Describe(item) + ": " + text + ".");
        }
        catch
        {
            // 日志失败不影响游戏
        }
    }
}

/// <summary>
/// Escape while the hideout facilities window is open must close only that window; vanilla
/// InventoryScreen.TranslateCommand closes the whole inventory screen for Escape.
/// </summary>
[HarmonyPatch(typeof(InventoryScreen), nameof(InventoryScreen.TranslateCommand))]
internal static class RaidHideoutEscapePatch
{
    [HarmonyPrefix]
    private static bool Prefix(ECommand command, ref InputNode.ETranslateResult __result)
    {
        if (!command.IsCommand(ECommand.Escape) || !HideoutFacilitiesUi.IsOpen)
        {
            return true;
        }

        HideoutFacilitiesUi.Close();
        __result = InputNode.ETranslateResult.BlockAll;
        return false;
    }
}
