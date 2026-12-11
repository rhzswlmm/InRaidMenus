using System;
using System.Collections.Generic;
using System.Linq;
using Comfort.Common;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;

namespace InRaidMenus.Patches;

/// <summary>
/// EFT empties the stash references when the raid starts (TarkovApplication.LocalGameCreate,
/// right before the first await):
///
///     Profile profile = Session.Profile;
///     profile.Inventory.Stash = null;
///     profile.Inventory.QuestStashItems = null;
///     profile.Inventory.HideoutAreaStashes = null;
///     profile.Inventory.HideoutCustomizationStash = null;
///
/// The whole raid then runs on a profile whose Inventory.Stash is null, which has two effects:
///   * the raid inventory has nothing to bind the stash panel to, so the right-side panel cannot
///     be built (this mod's feature is dead on arrival);
///   * InventoryDescriptor.OnJSONSerializing only serializes non-null roots, so the raid-end
///     payload has no stash tree and the server can never merge stash edits.
///
/// Inventory.Stash is a public field (EFT.InventoryLogic.Inventory.cs:142), so it cannot be
/// patched. Instead we cache the stash reference before the game clears it and write it back as
/// soon as the game has cleared it. The profile object - and therefore its Inventory - is the one
/// the whole raid uses (LocalGame.Create receives `Session.Profile`), so the panel and the raid-end
/// payload both see the stash again.
///
/// Two independent restore points are used, both idempotent:
///   1. postfix of LocalGameCreate. It is an async method; the clearing happens synchronously
///      before the first await, so the postfix (which runs when the method returns its Task at
///      that first await) sees the cleared field and puts the stash back;
///   2. prefix of LocalGame.Create. Synchronous and called after the raid-settings round-trips,
///      still before the player is created - which matters because PlayerInventoryController's
///      constructor assigns Inventory.Stash.CurrentAddress to the raid controller. If this
///      happens, the cloned stash panel's item context belongs to the raid controller.
/// </summary>
internal static class StashRestore
{
    private static Stash _cache;
    private static Stash _questCache;
    private static System.Collections.Generic.Dictionary<EAreaType, CompoundItem> _areaStashCache;
    private static CompoundItem _customizationStashCache;
    private static string _cacheOwnerId;
    private static bool _missingStashLogged;

    private static void LogInfo(string message)
    {
        var log = InRaidMenusPlugin.Log;
        if (log != null)
        {
            log.LogInfo("[InRaidMenus] " + message);
        }
    }

    private static void LogWarning(string message)
    {
        var log = InRaidMenusPlugin.Log;
        if (log != null)
        {
            log.LogWarning("[InRaidMenus] " + message);
        }
    }

    private static void LogError(string message, Exception e)
    {
        var log = InRaidMenusPlugin.Log;
        if (log != null)
        {
            log.LogError("[InRaidMenus] " + message + ": " + e);
        }
    }

    /// <summary>Remember the stash (and quest-item stash) of the profile that is about to enter a raid.</summary>
    public static void Cache(Profile profile, string reason)
    {
        try
        {
            var stash = profile?.Inventory?.Stash;
            if (stash == null)
            {
                LogWarning($"stash cache ({reason}): the profile has no stash to cache (will not restore).");
                return;
            }

            if (!ReferenceEquals(_cache, stash))
            {
                _cache = stash;
                _cacheOwnerId = profile.Id;
                _missingStashLogged = false;
                LogInfo($"stash cache ({reason}): cached stash {stash.Id} of profile {_cacheOwnerId}.");
            }

            var questStash = profile.Inventory.QuestStashItems;
            if (questStash != null && !ReferenceEquals(_questCache, questStash))
            {
                _questCache = questStash;
                LogInfo($"stash cache ({reason}): cached quest-item stash {questStash.Id} ({questStash.GetAllItems().Count()} item(s)).");
            }

            // The hideout area stashes and the customization stash are cleared together with the
            // stash. They must be restored too:
            //   * InteractionContextHelper.GetAvailableActions reads HideoutAreaStashes - without
            //     it the details of an already built facility throw and never open;
            //   * ProfileUpdatesHandler.ManageNewItems iterates HideoutAreaStashes.Values when it
            //     applies server profile changes - with a null dictionary every purchase / quest
            //     reward / hand-in that adds items to the profile throws before the item is added
            //     (the money was already removed, so a purchase looked like it did nothing).
            var areaStashes = profile.Inventory.HideoutAreaStashes;
            if (areaStashes != null && !ReferenceEquals(_areaStashCache, areaStashes))
            {
                _areaStashCache = areaStashes;
                LogInfo($"stash cache ({reason}): cached hideout area stashes ({areaStashes.Count} container(s)).");
            }

            var customizationStash = profile.Inventory.HideoutCustomizationStash;
            if (customizationStash != null && !ReferenceEquals(_customizationStashCache, customizationStash))
            {
                _customizationStashCache = customizationStash;
                LogInfo($"stash cache ({reason}): cached hideout customization stash {customizationStash.Id}.");
            }
        }
        catch (Exception e)
        {
            LogError("stash cache failed", e);
        }
    }

    /// <summary>Put the cached stash back into the raid profile if the game cleared it.</summary>
    public static void Restore(Profile profile, string reason)
    {
        try
        {
            if (profile == null || profile.Inventory == null)
            {
                return;
            }

            if (_cache == null)
            {
                LogWarning($"stash restore ({reason}): no cached stash.");
                return;
            }

            if (!string.IsNullOrEmpty(_cacheOwnerId)
                && !string.Equals(_cacheOwnerId, profile.Id, StringComparison.OrdinalIgnoreCase))
            {
                LogWarning($"stash restore ({reason}): cached stash belongs to profile {_cacheOwnerId}, not {profile.Id}; skipped.");
                return;
            }

            if (profile.Inventory.Stash == null)
            {
                profile.Inventory.Stash = _cache;
                _missingStashLogged = false;
                LogInfo($"stash restore ({reason}): rebound stash {_cache.Id} ({_cache.GetAllItems().Count()} item(s)) to profile {profile.Id}.");
            }

            // TarkovApplication clears QuestStashItems together with Stash; the quest-items panel
            // and the menu inventory's quest items section need it, so restore it as well.
            if (_questCache != null && profile.Inventory.QuestStashItems == null)
            {
                profile.Inventory.QuestStashItems = _questCache;
                LogInfo($"stash restore ({reason}): rebound quest-item stash {_questCache.Id} ({_questCache.GetAllItems().Count()} item(s)).");
            }

            // Restore the hideout area stashes and customization stash as well (see Cache() for
            // why they are required). The vanilla raid-end processing ignores them, they are only
            // used by the client-side UI and by ProfileUpdatesHandler while the raid runs.
            if (profile.Inventory.HideoutAreaStashes == null)
            {
                profile.Inventory.HideoutAreaStashes = _areaStashCache
                    ?? new System.Collections.Generic.Dictionary<EAreaType, CompoundItem>();
                LogInfo($"stash restore ({reason}): rebound hideout area stashes ({profile.Inventory.HideoutAreaStashes.Count} container(s)).");
            }

            if (_customizationStashCache != null && profile.Inventory.HideoutCustomizationStash == null)
            {
                profile.Inventory.HideoutCustomizationStash = _customizationStashCache;
                LogInfo($"stash restore ({reason}): rebound hideout customization stash {_customizationStashCache.Id}.");
            }
        }
        catch (Exception e)
        {
            LogError("stash restore failed", e);
        }
    }

    /// <summary>True once a raid-end descriptor was seen without a stash (used to log only once).</summary>
    public static bool TryMarkMissingStashOnce()
    {
        if (_missingStashLogged)
        {
            return false;
        }

        _missingStashLogged = true;
        return true;
    }
}

/// <summary>
/// LocalGameCreate caches the stash in the prefix (it is still present at that point) and restores
/// it in the postfix, which HarmonyX runs when the async stub returns its Task - i.e. right after
/// the clearing statements above.
/// </summary>
[HarmonyPatch(typeof(TarkovApplication), nameof(TarkovApplication.LocalGameCreate))]
internal static class LocalGameCreateStashPatch
{
    [HarmonyPrefix]
    private static void Prefix(TarkovApplication __instance)
    {
        try
        {
            // The raid-start MainMenuShowOperation.Unsubscribe() call (which disposes the menu
            // quest/prestige/dialog controllers the kept-alive screens still need) runs later in
            // this same method; remember that the next Unsubscribe belongs to the raid start.
            MenuUnsubscribeKeeper.BeginRaidStartShield();
            StashRestore.Cache(__instance.Session?.Profile, "LocalGameCreate prefix");
        }
        catch (Exception e)
        {
            var log = InRaidMenusPlugin.Log;
            if (log != null)
            {
                log.LogError("[InRaidMenus] LocalGameCreate stash prefix failed: " + e);
            }
        }
    }

    [HarmonyPostfix]
    private static void Postfix(TarkovApplication __instance)
    {
        try
        {
            StashRestore.Restore(__instance.Session?.Profile, "LocalGameCreate postfix");
        }
        catch (Exception e)
        {
            var log = InRaidMenusPlugin.Log;
            if (log != null)
            {
                log.LogError("[InRaidMenus] LocalGameCreate stash postfix failed: " + e);
            }
        }
    }
}

/// <summary>
/// Second restore point: LocalGame.Create is called after the raid was registered and right before
/// the player / inventory controller is created, which is the last moment where the stash can be
/// put back before PlayerInventoryController assigns the stash address to the raid controller.
/// The profile is located among the arguments by type so the parameter order cannot break this.
/// </summary>
[HarmonyPatch(typeof(LocalGame), nameof(LocalGame.Create))]
internal static class LocalGameCreateStashRestorePatch
{
    [HarmonyPrefix]
    private static void Prefix(object[] __args)
    {
        try
        {
            var profile = __args != null ? __args.OfType<Profile>().FirstOrDefault() : null;
            if (profile != null)
            {
                StashRestore.Restore(profile, "LocalGame.Create prefix");

                // 0.1.45: preload the prefab bundles of the whole stash here, at raid start, instead
                // of waiting for the raid stash screen to open. The loading runs in the background
                // during the raid load / deployment countdown, so a discard never has to wait for
                // its world model. The tokens are kept until the raid ends (RaidHandsBundles.Tick).
                RaidHandsBundles.PreloadStash(profile.Inventory, "raid start");

                // 0.1.52: remember what the server profile contains. Items created later on the
                // client are unknown to the server and cannot be used as flea payment.
                RaidItemSnapshot.Capture(profile.Inventory);
                InRaidMenusPlugin.Log?.LogInfo(
                    "[InRaidMenus] captured the raid-start item snapshot (" + RaidItemSnapshot.Count + " item id(s)).");
            }
        }
        catch (Exception e)
        {
            var log = InRaidMenusPlugin.Log;
            if (log != null)
            {
                log.LogError("[InRaidMenus] LocalGame.Create stash prefix failed: " + e);
            }
        }
    }
}

/// <summary>
/// Evidence patch: when the raid-end ProfileDescriptor is serialized, log whether the payload
/// really carries the stash tree. OnJSONSerializing serializes Equipment/Stash/QuestRaidItems/...
/// and everything below them, so a non-null stash here means the server will receive the tree.
/// </summary>
[HarmonyPatch(typeof(InventoryDescriptor), nameof(InventoryDescriptor.OnJSONSerializing))]
internal static class RaidEndStashPayloadProbe
{
    [HarmonyPrefix]
    private static void Prefix(InventoryDescriptor __instance)
    {
        try
        {
            // AbstractGame is created right before the raid runs and released when it unloads,
            // so it tells us "a game (raid) is currently running" without the obsolete
            // InGameStatus.InRaid flag.
            if (!Singleton<AbstractGame>.Instantiated)
            {
                return;
            }

            var inventory = __instance != null ? __instance._inventory : null;
            var stash = inventory != null ? inventory.Stash : null;
            var questStash = inventory != null ? inventory.QuestStashItems : null;
            if (stash != null)
            {
                var questDescription = questStash != null
                    ? $"quest-item stash {questStash.Id} present ({questStash.GetAllItems().Count()} item(s))"
                    : "no quest-item stash";
                InRaidMenusPlugin.Log.LogInfo(
                    $"[InRaidMenus] in-raid profile payload: stash {stash.Id} present ({stash.GetAllItems().Count()} item(s)), {questDescription}; the trees are sent to the server.");
                return;
            }

            if (StashRestore.TryMarkMissingStashOnce() && InRaidMenusPlugin.Log != null)
            {
                InRaidMenusPlugin.Log.LogWarning(
                    "[InRaidMenus] in-raid profile payload: NO stash in the raid inventory; stash edits will not be merged.");
            }
        }
        catch (Exception e)
        {
            var log = InRaidMenusPlugin.Log;
            if (log != null)
            {
                log.LogError("[InRaidMenus] raid-end payload probe failed: " + e);
            }
        }
    }
}

/// <summary>
/// Keeps the found-in-raid (SpawnedInSession) flags of the stash items.
///
/// When the raid player is created, BaseLocalGame.vmethod_3 calls
/// profile.SetSpawnedInSession(false) to mark the profile as "not spawned in this session"
/// (for a scav raid the call passes true). Profile.SetSpawnedInSession walks
/// Inventory.GetPlayerItems(), and that enumeration includes the stash when it is not null
/// (Inventory.cs:287-292). This mod restores the stash into the raid profile, so the call would
/// clear (or in a scav raid set) the flag of every stash item; the raid-end payload then carries
/// the stash with those wrong flags and the server merge makes that permanent.
///
/// The flags are vanilla state that the raid never touches (in vanilla the stash is not part of
/// the raid profile at all), so the exact per-item values are snapshotted before the call and
/// re-applied afterwards. Equipment and the raid quest items keep the vanilla behaviour.
/// </summary>
[HarmonyPatch(typeof(Profile), nameof(Profile.SetSpawnedInSession))]
internal static class StashSpawnedInSessionKeeper
{
    private static Item[] _snapshotItems;
    private static bool[] _snapshotFlags;

    [HarmonyPrefix]
    private static void Prefix(Profile __instance)
    {
        _snapshotItems = null;
        _snapshotFlags = null;

        try
        {
            if (__instance?.Inventory?.Stash == null)
            {
                return;
            }

            var items = new List<Item>();
            Collect(__instance.Inventory.Stash, items);
            Collect(__instance.Inventory.QuestStashItems, items);
            if (items.Count == 0)
            {
                return;
            }

            var flags = new bool[items.Count];
            for (var i = 0; i < items.Count; i++)
            {
                flags[i] = items[i].SpawnedInSession;
            }

            _snapshotItems = items.ToArray();
            _snapshotFlags = flags;
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] found-in-raid snapshot failed: " + e);
        }
    }

    [HarmonyPostfix]
    private static void Postfix()
    {
        if (_snapshotItems == null || _snapshotFlags == null)
        {
            return;
        }

        try
        {
            var restored = 0;
            for (var i = 0; i < _snapshotItems.Length; i++)
            {
                var item = _snapshotItems[i];
                if (item != null && item.SpawnedInSession != _snapshotFlags[i])
                {
                    item.SpawnedInSession = _snapshotFlags[i];
                    restored++;
                }
            }

            if (restored > 0)
            {
                InRaidMenusPlugin.Log?.LogInfo(
                    $"[InRaidMenus] kept the found-in-raid flags of the stash ({restored} item(s) put back); " +
                    "the raid player creation rewrites SpawnedInSession for the whole profile.");
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] found-in-raid restore failed: " + e);
        }
        finally
        {
            _snapshotItems = null;
            _snapshotFlags = null;
        }
    }

    private static void Collect(Item root, List<Item> into)
    {
        if (root == null)
        {
            return;
        }

        foreach (var item in root.GetAllItems())
        {
            if (item != null)
            {
                into.Add(item);
            }
        }
    }
}
