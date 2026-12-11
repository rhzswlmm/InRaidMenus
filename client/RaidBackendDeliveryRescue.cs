using System;
using System.Collections.Generic;
using System.Linq;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using EFT.UI.Ragfair;
using HarmonyLib;
using JsonType;
using UnityEngine;

namespace InRaidMenus.Patches;

/// <summary>
/// The item ids that existed when the raid started. The server profile is a copy of the profile
/// at that moment, so anything created later on the client (a split money stack, an item moved out
/// of the raid, ...) is unknown to the server. Used to explain rejected backend transactions.
/// </summary>
internal static class RaidItemSnapshot
{
    private static readonly HashSet<string> Ids = new HashSet<string>();

    public static int Count => Ids.Count;

    public static void Capture(Inventory inventory)
    {
        try
        {
            Ids.Clear();
            if (inventory == null)
            {
                return;
            }

            foreach (var root in Roots(inventory).Where(root => root != null))
            {
                foreach (var item in root.GetAllItems())
                {
                    if (item != null)
                    {
                        Ids.Add(item.Id);
                    }
                }
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] capturing the raid item snapshot failed: " + e.Message);
        }
    }

    public static bool Contains(string id)
    {
        return !string.IsNullOrEmpty(id) && Ids.Contains(id);
    }

    internal static IEnumerable<ContainerCollection> Roots(Inventory inventory)
    {
        yield return inventory.Stash;
        yield return inventory.Equipment;
        yield return inventory.QuestRaidItems;
        yield return inventory.QuestStashItems;
        yield return inventory.SortingTable;
        if (inventory.HideoutAreaStashes != null)
        {
            foreach (var stash in inventory.HideoutAreaStashes.Values)
            {
                yield return stash;
            }
        }
    }
}

/// <summary>
/// Logs the payment of a flea purchase together with whether the server can know each money item.
/// A payment item created during the raid is not in the server profile, and the backend rejects
/// the whole purchase with "Unable to pay with stack: ..., it does not exist in the players
/// inventory" - which is what made most flea offers unbuyable in raid.
/// </summary>
[HarmonyPatch(typeof(RagFair), nameof(RagFair.Purchase))]
internal static class RagfairPurchasePaymentLogPatch
{
    [HarmonyPrefix]
    private static void Prefix(CommoditiesToPurchase purchases)
    {
        try
        {
            if (purchases == null || !Singleton<GameWorld>.Instantiated)
            {
                return;
            }

            foreach (var purchase in purchases)
            {
                var items = purchase != null ? purchase.Items : null;
                if (items == null)
                {
                    continue;
                }

                foreach (var reference in items)
                {
                    if (reference == null)
                    {
                        continue;
                    }

                    InRaidMenusPlugin.Log?.LogInfo(
                        "[InRaidMenus] ragfair payment: " + reference.TemplateId + " id=" + reference.Id +
                        " required=" + reference.RequiredCount + " existing=" + reference.ExistingCount +
                        " knownAtRaidStart=" + RaidItemSnapshot.Contains(reference.Id) + ".");
                }
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] logging the ragfair payment failed: " + e.Message);
        }
    }
}

/// <summary>
/// The stash is edited client-side during a raid, while the server still has the stash from raid
/// start. When the server delivers something into the stash (a flea / trader purchase, mail,
/// insurance, ...), its location was computed against the server's stash and can overlap an item
/// that only exists on the client. The vanilla ProfileUpdatesHandler then force-adds the item at
/// that taken location (Grid.AddItemWithoutRestrictions logs "is taken by another item" and puts it
/// on top of the other item anyway), so the delivered item is hidden underneath and looks lost.
///
/// This runs after ManageNewItems and moves each newly delivered item that overlaps another item
/// to a free location of the same grid, so the purchase really shows up in the stash.
/// </summary>
internal static class RaidBackendDeliveryRescue
{
    public static void Rescue(FlatItem[] newItems)
    {
        try
        {
            if (newItems == null || newItems.Length == 0 || !Singleton<GameWorld>.Instantiated)
            {
                return;
            }

            var player = Singleton<GameWorld>.Instance.MainPlayer;
            var inventory = player != null ? player.Profile?.Inventory : null;
            var controller = player != null ? player.InventoryController : null;
            if (inventory == null || controller == null)
            {
                return;
            }

            var ids = new HashSet<string>();
            foreach (var flat in newItems)
            {
                if (flat != null)
                {
                    ids.Add((string)flat._id);
                }
            }

            if (ids.Count == 0)
            {
                return;
            }

            var found = new HashSet<string>();
            var rescued = 0;
            foreach (var root in RaidItemSnapshot.Roots(inventory).Where(root => root != null).Distinct())
            {
                foreach (var item in root.GetAllItems().ToList())
                {
                    if (item == null || !ids.Contains(item.Id))
                    {
                        continue;
                    }

                    found.Add(item.Id);
                    if (!(item.CurrentAddress is GridItemAddress address) || address.Grid == null)
                    {
                        continue;
                    }

                    var grid = address.Grid;
                    var location = address.LocationInGrid;
                    var registered = grid.ItemCollection.ContainsKey(item);
                    var size = item.CalculateRotatedSize(location.r);
                    var rect = new IntRect(location.x, location.y, size.X, size.Y);
                    var collides = grid.GetItemsInRect(rect).Any(pair => pair.Key != item);
                    LogInfo("delivered item " + Describe(item) + ": grid=" + grid.ID +
                            " registered=" + registered + " collides=" + collides + ".");
                    if (registered && !collides)
                    {
                        continue;
                    }

                    var free = grid.FindFreeSpace(item);
                    if (free == null)
                    {
                        LogWarning("no free space to rescue the delivered item " + Describe(item) + ".");
                        continue;
                    }

                    if (!registered)
                    {
                        // The vanilla add found the cell taken and only assigned CurrentAddress:
                        // the item is not actually inside the grid, so it can never be seen or
                        // picked up. Clear the fake address and add it at a real free cell.
                        item.CurrentAddress = null;
                        var add = ItemManipulator.AddWithoutRestrictions(
                            item, grid.CreateItemAddress(free), controller);
                        if (add.Failed)
                        {
                            LogWarning("could not rescue the delivered item " + Describe(item) + ": " + add.Error);
                            continue;
                        }

                        add.Value.RaiseEvents(controller, CommandStatus.Begin);
                        add.Value.RaiseEvents(controller, CommandStatus.Succeed);
                    }
                    else
                    {
                        var move = ItemManipulator.Move(item, grid.CreateItemAddress(free), controller);
                        if (move.Failed)
                        {
                            LogWarning("could not rescue the delivered item " + Describe(item) + ": " + move.Error);
                            continue;
                        }

                        move.Value.RaiseEvents(controller, CommandStatus.Begin);
                        move.Value.RaiseEvents(controller, CommandStatus.Succeed);
                    }

                    rescued++;
                    LogInfo("rescued the delivered item " + Describe(item) + " to a free cell " +
                            free + " (was registered=" + registered + ", collides=" + collides + ").");
                }
            }

            rescued += RescueMissing(newItems, ids, found, inventory, controller);

            if (rescued > 0)
            {
                LogInfo("rescued " + rescued + " delivered item(s) that the backend could not place correctly.");
            }
        }
        catch (Exception e)
        {
            LogWarning("the delivery rescue failed: " + e.Message);
        }
    }

    /// <summary>
    /// The items of this delivery that are nowhere in the inventory after the vanilla apply. The
    /// vanilla add can assign only a fake CurrentAddress when the target cell is taken, leaving
    /// the item outside every container (invisible and unpickable). Rebuild those items from the
    /// backend data and put them into their intended container at a free location.
    /// </summary>
    private static int RescueMissing(
        FlatItem[] newItems,
        HashSet<string> ids,
        HashSet<string> found,
        Inventory inventory,
        InventoryController controller)
    {
        var missing = newItems
            .Where(flat => flat != null && ids.Contains((string)flat._id) && !found.Contains((string)flat._id))
            .ToArray();
        if (missing.Length == 0)
        {
            return 0;
        }

        var factory = Singleton<ItemFactory>.Instantiated ? Singleton<ItemFactory>.Instance : null;
        if (factory == null)
        {
            return 0;
        }

        var containers = new Dictionary<string, Dictionary<string, IContainer>>();
        foreach (var root in RaidItemSnapshot.Roots(inventory).Where(root => root != null).Distinct())
        {
            containers[root.Id] = root.Containers.ToDictionary(container => container.ID, container => container);
        }

        var tree = factory.FlatItemsToTree(missing, silentMode: true);
        var rescued = 0;
        foreach (var item in tree.Items.Values.Where(item => item.CurrentAddress == null).ToList())
        {
            var flat = missing.FirstOrDefault(entry => (MongoID)entry._id == (MongoID)item.Id);
            if (flat == null || !flat.parentId.HasValue || string.IsNullOrEmpty(flat.slotId))
            {
                continue;
            }

            if (!containers.TryGetValue(flat.parentId.Value, out var bySlot)
                || !bySlot.TryGetValue(flat.slotId, out var container))
            {
                // The item does not belong to one of the player's own containers (mail, ...).
                continue;
            }

            ItemAddress to = null;
            if (container is Grid grid)
            {
                LocationInGrid location = null;
                try
                {
                    location = ItemDeserializer.CreateItemLocation<LocationInGrid>(flat.location);
                }
                catch
                {
                    // no usable location: find a free one
                }

                if (location == null || !grid.HasFreeSpace(item, location))
                {
                    location = grid.FindFreeSpace(item);
                }

                if (location != null)
                {
                    to = grid.CreateItemAddress(location);
                }
            }
            else if (container is Slot slot)
            {
                to = slot.CreateItemAddress();
            }

            if (to == null)
            {
                LogWarning("no place for the missing delivered item " + Describe(item) + ".");
                continue;
            }

            var add = ItemManipulator.AddWithoutRestrictions(item, to, controller);
            if (add.Failed)
            {
                LogWarning("could not add the missing delivered item " + Describe(item) + ": " + add.Error);
                continue;
            }

            add.Value.RaiseEvents(controller, CommandStatus.Begin);
            add.Value.RaiseEvents(controller, CommandStatus.Succeed);
            rescued++;
            LogInfo("added the missing delivered item " + Describe(item) + " at " + to + ".");
        }

        return rescued;
    }

    private static string Describe(Item item)
    {
        try
        {
            return item.LocalizedName() + " (" + item.TemplateId + ")";
        }
        catch
        {
            return item != null ? item.TemplateId.ToString() : "null item";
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
}
