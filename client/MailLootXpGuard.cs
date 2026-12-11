using System;
using System.Collections.Generic;
using ChatShared;
using Comfort.Common;
using EFT;
using EFT.HealthSystem;
using EFT.InventoryLogic;
using EFT.UI;
using HarmonyLib;

namespace InRaidMenus.Patches;

/// <summary>
/// Claiming a message attachment in a raid moves the items from the message into the stash, and
/// the stash is owned by the raid player's inventory controller. That move therefore runs through
/// Player.PlayerInventoryController.InProcess -> StatisticsManager.OnGrabLoot(item), which awards
/// the looting / search experience and the "item found" notification for items the player did not
/// find. The stash guard only marks the items that were in the stash when the raid started, and
/// the new-items guard only sees server profile diffs, so mail (and insurance) attachments slipped
/// through.
///
/// The transfer screen is the one place that knows those items before they enter the stash, so
/// every item of every transferred message is marked as already known there.
/// </summary>
[HarmonyPatch(typeof(TransferItemsScreen), nameof(TransferItemsScreen.Show),
    new[] { typeof(IEnumerable<DialogueChatMessage>), typeof(IHealthController), typeof(InventoryController), typeof(Stash), typeof(IEftSession), typeof(DateTime?) })]
internal static class MailAttachmentLootXpGuardPatch
{
    [HarmonyPostfix]
    private static void Postfix(IEnumerable<DialogueChatMessage> messages)
    {
        try
        {
            if (messages == null || !Singleton<GameWorld>.Instantiated)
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
            foreach (var message in messages)
            {
                var items = message != null && message.Items != null ? message.Items.Stash : null;
                if (items == null)
                {
                    continue;
                }

                foreach (var item in items.GetAllItems())
                {
                    if (item == null)
                    {
                        continue;
                    }

                    manager._lootedItemsIds.Add(item.Id);
                    manager._foundItemsIds.Add(item.Id);
                    marked++;
                }
            }

            if (marked > 0)
            {
                InRaidMenusPlugin.Log?.LogInfo(
                    $"[InRaidMenus] marked {marked} mail/insurance attachment item(s) as already known " +
                    "(claiming them must not award search or looting experience).");
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] mail attachment loot-xp guard failed: " + e.Message);
        }
    }
}
