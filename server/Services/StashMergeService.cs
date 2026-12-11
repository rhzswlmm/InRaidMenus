using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;

namespace InRaidMenus.Server.Services;

/// <summary>
/// Raid-end stash merge.
///
/// SPT's InRaidHelper.SetInventory only replaces the Equipment and QuestRaidItems subtrees with the
/// client's post-raid profile; the stash and quest-item stash subtrees are left untouched. That
/// makes in-raid stash edits (loot dragged into the stash, stash items moved into the raid
/// backpack) either lost or duplicated when the raid ends.
///
/// This service replaces the server stash / quest-item stash subtrees with the subtrees from the
/// client's post-raid InventoryDescriptor. The client profile is authoritative for them at raid
/// end, exactly like it already is for the equipment tree.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class StashMergeService(ISptLogger<StashMergeService> logger, ConfigService configService)
{
    /// <summary>
    /// SPT's InRaidHelper.RemoveFiRStatusFromItems strips the found-in-raid flag from every item of
    /// the post-raid profile when the player died. That is correct for the equipment and the raid
    /// loot, but the stash / quest-item-stash trees only exist in the payload because the client
    /// mod restores them - their flags must survive the raid. Capture the exact per-item values
    /// before SPT processes the profile.
    /// </summary>
    public Dictionary<string, bool> CaptureStashFirFlags(PmcData? postRaidProfile)
    {
        var flags = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var inventory = postRaidProfile?.Inventory;
            if (inventory?.Items is null)
            {
                return flags;
            }

            var items = inventory.Items;
            var byId = items.ToDictionary(i => i.Id.ToString(), StringComparer.OrdinalIgnoreCase);

            void Collect(string rootId)
            {
                foreach (var item in CollectDescendants(items, rootId))
                {
                    var id = item.Id.ToString();
                    if (byId.TryGetValue(id, out var source))
                    {
                        flags[id] = source.Upd?.SpawnedInSession == true;
                    }
                }
            }

            if (inventory.Stash is { } stashId)
            {
                Collect(stashId.ToString());
            }

            if (inventory.QuestStashItems is { } questStashId)
            {
                Collect(questStashId.ToString());
            }
        }
        catch (Exception e)
        {
            logger.Error($"[InRaidMenus] Could not capture the stash FIR flags: {e}");
        }

        return flags;
    }

    /// <summary>Put the exact FIR values of the stash trees back (see CaptureStashFirFlags).</summary>
    public void RestoreStashFirFlags(PmcData? postRaidProfile, Dictionary<string, bool>? flags)
    {
        if (flags is null || flags.Count == 0)
        {
            return;
        }

        try
        {
            var items = postRaidProfile?.Inventory?.Items;
            if (items is null)
            {
                return;
            }

            var restored = 0;
            foreach (var item in items)
            {
                if (!flags.TryGetValue(item.Id.ToString(), out var fir))
                {
                    continue;
                }

                if (item.Upd is null)
                {
                    continue;
                }

                if (item.Upd.SpawnedInSession != fir)
                {
                    item.Upd.SpawnedInSession = fir;
                    restored++;
                }
            }

            if (restored > 0)
            {
                logger.Info($"[InRaidMenus] Restored the found-in-raid flags of {restored} stash/quest-stash item(s) after SPT's post-raid processing.");
            }
        }
        catch (Exception e)
        {
            logger.Error($"[InRaidMenus] Could not restore the stash FIR flags: {e}");
        }
    }

    /// <summary>Called from the InRaidHelper.SetInventory postfix.</summary>
    public void MergeClientStash(MongoId sessionId, PmcData serverProfile, PmcData postRaidProfile, bool isSurvived, bool isTransfer)
    {
        configService.EnsureFresh();
        if (!configService.Current.MergeClientStashAtRaidEnd)
        {
            return;
        }

        try
        {
            MergeCore(sessionId, serverProfile, postRaidProfile, isSurvived);
        }
        catch (Exception e)
        {
            // Never break the raid-end flow because of the merge.
            logger.Error($"[InRaidMenus] Raid-end stash merge failed for {sessionId}: {e}");
        }
    }

    private void MergeCore(MongoId sessionId, PmcData serverProfile, PmcData postRaidProfile, bool isSurvived)
    {
        var serverInventory = serverProfile?.Inventory;
        var clientInventory = postRaidProfile?.Inventory;

        if (serverInventory?.Items is null)
        {
            if (configService.Current.VerboseLogging)
            {
                logger.Debug($"[InRaidMenus] Stash merge skipped for {sessionId}: server profile has no inventory items.");
            }

            return;
        }

        if (clientInventory?.Items is null)
        {
            if (configService.Current.VerboseLogging)
            {
                logger.Debug($"[InRaidMenus] Stash merge skipped for {sessionId}: client post-raid profile has no inventory items.");
            }

            return;
        }

        // Main stash.
        if (serverInventory.Stash is { } serverStashId && clientInventory.Stash is { } clientStashId)
        {
            MergeSubtree(sessionId, serverInventory, serverStashId, clientInventory, clientStashId, "stash", isSurvived);
        }
        else if (configService.Current.VerboseLogging)
        {
            logger.Debug($"[InRaidMenus] Stash merge skipped for {sessionId}: server or client profile has no stash.");
        }

        // Quest-item stash. The client mod restores Inventory.QuestStashItems at raid start (the
        // game clears it together with the stash), so the raid-end payload carries its tree too.
        if (serverInventory.QuestStashItems is { } serverQuestStashId && clientInventory.QuestStashItems is { } clientQuestStashId)
        {
            MergeSubtree(sessionId, serverInventory, serverQuestStashId, clientInventory, clientQuestStashId, "quest-item stash", isSurvived);
        }

        // Sorting table (整理台). The client mod enables it in the raid stash screen, so items can be
        // left on it; vanilla SetInventory ignores it, which would make them disappear at raid end.
        if (serverInventory.SortingTable is { } serverSortingTableId && clientInventory.SortingTable is { } clientSortingTableId)
        {
            MergeSubtree(sessionId, serverInventory, serverSortingTableId, clientInventory, clientSortingTableId, "sorting table", isSurvived);
        }
        else if (configService.Current.VerboseLogging)
        {
            logger.Debug($"[InRaidMenus] Quest-item stash merge skipped for {sessionId}: server or client profile has no quest-item stash.");
        }
    }

    private void MergeSubtree(
        MongoId sessionId,
        BotBaseInventory serverInventory,
        MongoId serverRootId,
        BotBaseInventory clientInventory,
        MongoId clientRootId,
        string label,
        bool isSurvived)
    {
        if (serverInventory.Items is null || clientInventory.Items is null)
        {
            return;
        }

        var serverItems = serverInventory.Items;
        var clientItems = clientInventory.Items;

        var serverChildren = CollectDescendants(serverItems, serverRootId.ToString());
        var clientChildren = CollectDescendants(clientItems, clientRootId.ToString());

        if (clientChildren.Count == 0 && serverChildren.Count > 0)
        {
            if (configService.Current.SkipMergeWhenClientStashEmpty)
            {
                logger.Warning(
                    $"[InRaidMenus] Raid-end {label} merge skipped for {sessionId}: client reported an empty {label} while the " +
                    $"server {label} has {serverChildren.Count} item(s). Set skipMergeWhenClientStashEmpty=false to apply it anyway.");
                return;
            }

            logger.Warning(
                $"[InRaidMenus] Raid-end {label} merge: client reported an empty {label} while the server {label} had " +
                $"{serverChildren.Count} item(s). Applying the client state for {sessionId}.");
        }

        // 1) Drop the whole server subtree. The container item itself is not a descendant, so it
        //    stays in place and keeps its id.
        var removed = 0;
        if (serverChildren.Count > 0)
        {
            var idsToRemove = new HashSet<MongoId>(serverChildren.Select(i => i.Id));
            removed = serverItems.RemoveAll(i => idsToRemove.Contains(i.Id));
        }

        // 2) Insert the client subtree, remapping the chain root onto the server container id.
        var existingIds = serverItems.Select(i => i.Id).ToHashSet();
        var clientRootIdText = clientRootId.ToString();
        var serverRootIdText = serverRootId.ToString();
        var added = 0;
        var skipped = 0;

        foreach (var item in clientChildren)
        {
            if (existingIds.Contains(item.Id))
            {
                // Should not happen for a valid client inventory (an id lives in exactly one tree).
                // The equipment/quest trees were merged by SPT just before us, so keep that copy.
                skipped++;
                if (configService.Current.VerboseLogging)
                {
                    logger.Debug($"[InRaidMenus] {label} merge skipped duplicate id {item.Id} for {sessionId}.");
                }

                continue;
            }

            if (string.IsNullOrEmpty(item.ParentId) || string.Equals(item.ParentId, clientRootIdText, StringComparison.OrdinalIgnoreCase))
            {
                item.ParentId = serverRootIdText;
                if (string.IsNullOrEmpty(item.SlotId))
                {
                    item.SlotId = "hideout";
                }
            }

            serverItems.Add(item);
            existingIds.Add(item.Id);
            added++;
        }

        if (isSurvived || removed > 0 || added > 0 || configService.Current.VerboseLogging)
        {
            logger.Info(
                $"[InRaidMenus] Raid-end {label} merge for {sessionId}: server {serverChildren.Count} item(s) -> " +
                $"client {clientChildren.Count} item(s); removed {removed}, added {added}, skipped {skipped}.");
        }
    }

    /// <summary>
    /// Returns every item below <paramref name="rootId"/> in the parent chain (the root item itself excluded).
    /// </summary>
    private static List<Item> CollectDescendants(List<Item> items, string rootId)
    {
        var childrenByParent = new Dictionary<string, List<Item>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            var parent = item.ParentId;
            if (string.IsNullOrEmpty(parent))
            {
                continue;
            }

            if (!childrenByParent.TryGetValue(parent, out var children))
            {
                children = new List<Item>();
                childrenByParent[parent] = children;
            }

            children.Add(item);
        }

        var result = new List<Item>();
        var visited = new HashSet<MongoId>();
        var queue = new Queue<string>();
        queue.Enqueue(rootId);

        while (queue.Count > 0)
        {
            var parentId = queue.Dequeue();
            if (!childrenByParent.TryGetValue(parentId, out var children))
            {
                continue;
            }

            foreach (var child in children)
            {
                // Guard against malformed trees with a cycle.
                if (!visited.Add(child.Id))
                {
                    continue;
                }

                result.Add(child);
                queue.Enqueue(child.Id.ToString());
            }
        }

        return result;
    }
}
