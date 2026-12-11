using System;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using EFT.InventoryLogic.Operations;
using HarmonyLib;
using JsonType;

namespace InRaidMenus.Patches;

/// <summary>
/// The real stash is bound to the raid inventory controller, so every item the player drags out of
/// the in-raid stash panel into the backpack passes through
/// Player.PlayerInventoryController.InProcess -> StatisticsManager.OnGrabLoot(item), which awards
/// the "looting" experience / counters as if the item had been found in the raid. Vanilla never
/// hits this because the stash is detached from the profile for the whole raid.
///
/// BaseStatisticsManager.BeginStatisticsSession already marks the items that start the raid in the
/// player's Equipment as already known (MarkItemsAsFoundedAndLooted -> EPlayerItems.Equipment), so
/// rearranging your own gear does not award experience. We extend that marking to the items that
/// start the raid in the stash: their ids go into the same _lootedItemsIds / _foundItemsIds sets,
/// and OnLootItem returns early for them. Experience, session counters and the loot notification
/// are therefore skipped, while items actually found in the raid still award experience normally.
/// </summary>
[HarmonyPatch(typeof(BaseStatisticsManager), nameof(BaseStatisticsManager.BeginStatisticsSession))]
internal static class StashLootXpGuardPatch
{
    [HarmonyPostfix]
    private static void Postfix(BaseStatisticsManager __instance)
    {
        try
        {
            var player = __instance.Player;
            var inventory = player != null ? player.Profile?.Inventory : null;
            if (inventory == null)
            {
                return;
            }

            var marked = 0;
            marked += MarkContainer(__instance, inventory.Stash);
            marked += MarkContainer(__instance, inventory.QuestStashItems);

            var log = InRaidMenusPlugin.Log;
            if (log != null)
            {
                log.LogInfo(
                    $"[InRaidMenus] stash loot-xp guard: marked {marked} stash/quest-stash item(s) as already known for profile {player.Profile.Id}.");
            }
        }
        catch (Exception e)
        {
            var log = InRaidMenusPlugin.Log;
            if (log != null)
            {
                log.LogError("[InRaidMenus] stash loot-xp guard failed: " + e);
            }
        }
    }

    private static int MarkContainer(BaseStatisticsManager manager, CompoundItem container)
    {
        if (container == null)
        {
            return 0;
        }

        var marked = 0;
        foreach (var item in container.GetAllItems())
        {
            // Both sets are the ones OnLootItem checks (grab -> _lootedItemsIds,
            // search result -> _foundItemsIds); the fields are public on BaseStatisticsManager.
            manager._lootedItemsIds.Add(item.Id);
            manager._foundItemsIds.Add(item.Id);
            marked++;
        }

        return marked;
    }
}

/// <summary>
/// Items that are added to the profile DURING the raid (trader / flea market purchases, quest
/// rewards, ...) arrive through ProfileUpdatesHandler.ManageNewItems. They are not part of the
/// statistics sets that StashLootXpGuardPatch filled when the raid started, so dragging one of
/// them out of the in-raid stash into the backpack would run through PlayerInventoryController
/// -> StatisticsManager.OnGrabLoot and award looting experience as if the item had been found on
/// the map. Mark those ids as already known as well, right after the server change was applied.
/// </summary>
[HarmonyPatch(typeof(ProfileUpdatesHandler), nameof(ProfileUpdatesHandler.ManageNewItems))]
internal static class NewItemsLootXpGuardPatch
{
    [HarmonyPostfix]
    private static void Postfix(FlatItem[] newItems)
    {
        try
        {
            if (newItems == null || newItems.Length == 0 || !Singleton<GameWorld>.Instantiated)
            {
                return;
            }

            var player = Singleton<GameWorld>.Instance != null ? Singleton<GameWorld>.Instance.MainPlayer : null;
            var manager = player != null ? player.StatisticsManager as BaseStatisticsManager : null;
            if (manager == null)
            {
                return;
            }

            var marked = 0;
            foreach (var newItem in newItems)
            {
                if (newItem == null)
                {
                    continue;
                }

                var id = (string)newItem._id;
                manager._lootedItemsIds.Add(id);
                manager._foundItemsIds.Add(id);
                marked++;
            }

            if (marked > 0)
            {
                InRaidMenusPlugin.Log?.LogInfo(
                    $"[InRaidMenus] marked {marked} item(s) that were added during the raid as already known (no loot/search experience for purchases).");
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] new-item loot-xp guard failed: " + e);
        }
        finally
        {
            // The backend places delivered items at server-side locations that can overlap
            // client-side stash edits; move them to free space so a purchase is really there.
            RaidBackendDeliveryRescue.Rescue(newItems);
        }
    }
}

/// <summary>
/// Every item the player obtains through the main-menu features while in a raid (message and
/// insurance attachments, trader / flea purchases, quest rewards, hideout production, the cultist
/// circle, ...) ends up in, or is taken out of, one of the player's own storage containers: the
/// stash, the quest-item stash, a hideout facility stash or the sorting table. Those moves run
/// through Player.PlayerInventoryController.InProcess -> StatisticsManager.OnGrabLoot(item), which
/// is the same call the game uses for loot picked up on the map, so the items were awarding
/// in-raid looting / search experience.
///
/// Instead of chasing each source one by one, items that were not found in the raid and pass
/// through the player's own storage are marked as already known here, before the original
/// InProcess runs. Items found in the raid keep their search / looting experience, and items
/// leaving the storage are marked as already searched for the raid search controller.
/// </summary>
[HarmonyPatch(typeof(Player.PlayerInventoryController), nameof(Player.PlayerInventoryController.InProcess),
    new[] { typeof(ItemController), typeof(Item), typeof(ItemAddress), typeof(bool), typeof(IInventoryOperation), typeof(Callback) })]
internal static class StorageLootXpGuardPatch
{
    [HarmonyPrefix]
    private static void Prefix(Player.PlayerInventoryController __instance, Item item, ItemAddress to, bool succeed, IInventoryOperation operation)
    {
        try
        {
            if (!succeed || item == null || __instance == null)
            {
                return;
            }

            var player = __instance.Player;
            var inventory = player != null ? player.Profile?.Inventory : null;
            var manager = player != null ? player.StatisticsManager as BaseStatisticsManager : null;
            if (inventory == null || manager == null)
            {
                return;
            }

            var from = (operation as MoveOperation)?.From;
            if (!IsOwnStorage(inventory, to) && !IsOwnStorage(inventory, from))
            {
                return;
            }

            // 0.1.54: items found in the raid keep their search / looting experience. Dragging a
            // found item straight into the stash used to be marked as "already known" here, so its
            // experience was lost unless it first passed through the character inventory.
            var marked = 0;
            foreach (var sub in item.GetAllItems())
            {
                if (sub == null || sub.SpawnedInSession)
                {
                    continue;
                }

                manager._lootedItemsIds.Add(sub.Id);
                manager._foundItemsIds.Add(sub.Id);
                marked++;
            }

            // Items taken out of the stash into the player must not show "尚未搜索": the raid
            // search controller only knows what was uncovered in the raid. Mark the whole tree
            // as temporarily known, the same way the stash screen does for the stash itself.
            if (IsOwnStorage(inventory, from) && !IsOwnStorage(inventory, to))
            {
                if (__instance.SearchController is ActiveSearchController search)
                {
                    var known = 0;
                    foreach (var sub in item.GetAllItems())
                    {
                        if (sub == null)
                        {
                            continue;
                        }

                        search.SetItemAsTemporaryKnown(sub);
                        known++;
                    }

                    search.SetItemAsTemporaryKnown(item);
                    if (known > 0 && ModSettings.Verbose)
                    {
                        InRaidMenusPlugin.Log?.LogInfo(
                            $"[InRaidMenus] marked {known} item(s) leaving the storage as already searched.");
                    }
                }
            }

            if (marked > 0 && ModSettings.Verbose)
            {
                InRaidMenusPlugin.Log?.LogInfo(
                    $"[InRaidMenus] marked {marked} item(s) moved through the player storage as already known " +
                    "(main-menu acquisitions must not award raid looting experience).");
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] storage loot-xp guard failed: " + e.Message);
        }
    }

    private static bool IsOwnStorage(Inventory inventory, ItemAddress address)
    {
        if (address == null)
        {
            return false;
        }

        Item root;
        try
        {
            root = address.GetRootItem();
        }
        catch
        {
            return false;
        }

        if (root == null)
        {
            return false;
        }

        if (ReferenceEquals(root, inventory.Stash)
            || ReferenceEquals(root, inventory.QuestStashItems)
            || ReferenceEquals(root, inventory.SortingTable))
        {
            return true;
        }

        var hideoutStashes = inventory.HideoutAreaStashes;
        if (hideoutStashes != null)
        {
            foreach (var stash in hideoutStashes.Values)
            {
                if (ReferenceEquals(root, stash))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
