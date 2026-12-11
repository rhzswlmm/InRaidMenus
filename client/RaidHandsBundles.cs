using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Comfort.Common;
using Diz.DependencyManager;
using Diz.Jobs;
using Diz.Resources;
using EFT;
using EFT.InventoryLogic;
using HarmonyLib;
using UnityEngine;

namespace InRaidMenus.Patches;

/// <summary>
/// Items that leave the in-raid stash screen need their asset bundles before the game builds their
/// 3D object:
///   * equipping an item into the hands (Player.TryProceed -> ObjectsFactory.CreateItemAsync), and
///   * throwing an item on the ground (ThrowOperation.Dispose -> GameWorld.ThrowItem ->
///     ObjectsFactory.CreateLootPrefab -> CreateItemAsync).
/// In a raid only the bundles of the gear that started the raid (plus the map loot that was
/// spawned) are loaded, so an item that sat in the stash has no bundle. Vanilla never hits this,
/// because the stash is not part of the raid and the game preloads loot bundles before creating
/// the objects. This class does the same for the raid stash.
///
/// Loading goes through the game's own API:
///     Singleton&lt;IEasyAssets&gt;.Instance.Retain(item.GetPrefabPathsWithChildren())
/// (the same call ItemExtensions.GetAllBundleTokens makes), so the dependency graph, the bundle
/// lock and the async loading behave exactly like the game's own preloading.
///
/// Two kinds of problems are reported instead of silently treated as "already loaded":
///   * a prefab path that is not in the asset manifest at all (the graph would fall back to the
///     default bundle), and
///   * a bundle that ended in the Failed state (the graph never retries it).
/// Both are logged with the real bundle paths, and the callers decide what to do: the hands path
/// lets the game try, the stash discard refuses to delete the item when its world object cannot
/// be created.
///
/// Preload: at raid start (LocalGame.Create) every prefab bundle path of the stash and the
/// quest-item stash is retained in the background (one token, kept until the raid ends), so the
/// loading happens while the raid is still on its loading screen / deployment countdown instead
/// of when the stash screen is opened. A discard that finds its bundles already loaded routes the
/// ThrowOperation synchronously with no wait. If the user discards an item before the preload
/// reached it, only the world spawn waits for the remaining bundles (never the discard itself).
/// </summary>
internal static class RaidHandsBundles
{
    private const float HandsLoadTimeoutSeconds = 30f;

    /// <summary>How long the fallback world spawn waits for its bundle before it runs anyway.</summary>
    public const float WorldSpawnLoadTimeoutSeconds = 60f;

    private static readonly List<DependencyGraph<IEasyBundle>.TokenBase> KeptTokens =
        new List<DependencyGraph<IEasyBundle>.TokenBase>();

    /// <summary>Bundle paths loaded or retained by this class during the current raid.</summary>
    private static readonly HashSet<string> KnownPaths = new HashSet<string>();

    /// <summary>Paths already reported as "not in the asset manifest" (log once per raid).</summary>
    private static readonly HashSet<string> MissingManifestPaths = new HashSet<string>();

    private static readonly List<PreloadJob> Preloads = new List<PreloadJob>();

    /// <summary>The background pool creation of the whole stash (raid start), if one is running.</summary>
    private static Task _stashPoolTask;

    /// <summary>Result of checking a list of prefab paths against the asset dependency graph.</summary>
    internal sealed class BundleCheck
    {
        public readonly List<string> NotLoaded = new List<string>();
        public readonly List<string> NotInManifest = new List<string>();
        public readonly List<string> Failed = new List<string>();

        public int Loaded;
        public int Total;

        public bool Ready => NotLoaded.Count == 0 && NotInManifest.Count == 0 && Failed.Count == 0;

        public int ProblemCount => NotLoaded.Count + NotInManifest.Count + Failed.Count;
    }

    private sealed class PreloadJob
    {
        public DependencyGraph<IEasyBundle>.TokenBase Token;
        public List<string> Paths;
        public string Reason;
        public float StartedAt;
    }

    private static void LogInfo(string message)
    {
        InRaidMenusPlugin.Log?.LogInfo("[InRaidMenus] " + message);
    }

    private static void LogWarning(string message)
    {
        InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] " + message);
    }

    // ------------------------------------------------------------------------------------------
    // Game API access
    // ------------------------------------------------------------------------------------------

    private static IEasyAssets Assets()
    {
        try
        {
            return Singleton<IEasyAssets>.Instantiated ? Singleton<IEasyAssets>.Instance : null;
        }
        catch
        {
            return null;
        }
    }

    private static DependencyGraph<IEasyBundle> Graph()
    {
        var assets = Assets();
        return assets != null ? assets.System : null;
    }

    private static IEnumerable<string> DistinctPaths(IEnumerable<string> paths)
    {
        return (paths ?? Enumerable.Empty<string>())
            .Where(path => !string.IsNullOrEmpty(path))
            .Distinct();
    }

    // ------------------------------------------------------------------------------------------
    // Inspection
    // ------------------------------------------------------------------------------------------

    /// <summary>The item plus every attached mod: all prefab bundles CreateItemAsync will touch.</summary>
    public static List<string> CollectPrefabPaths(Item item)
    {
        var paths = new List<string>();
        if (item == null)
        {
            return paths;
        }

        try
        {
            // Same list the game itself uses (ItemExtensions.GetAllBundleTokens / PlayerBody):
            // the item and every contained mod.
            var vanilla = item.GetPrefabPathsWithChildren();
            if (vanilla != null)
            {
                foreach (var path in vanilla)
                {
                    if (!string.IsNullOrEmpty(path))
                    {
                        paths.Add(path);
                    }
                }
            }
        }
        catch (Exception e)
        {
            LogWarning("collecting the item prefabs failed: " + e.Message);
        }

        return paths;
    }

    /// <summary>Human readable item name for the log (the short name is a localization key).</summary>
    public static string Describe(Item item)
    {
        if (item == null)
        {
            return "null item";
        }

        try
        {
            return item.LocalizedName() + " (" + item.TemplateId + ")";
        }
        catch
        {
            return item.TemplateId.ToString();
        }
    }

    /// <summary>
    /// Check every path against the game's dependency graph. Unknown paths and failed bundles are
    /// returned separately so callers can log the real bundle names instead of treating them as
    /// "already loaded".
    /// </summary>
    public static BundleCheck Inspect(IEnumerable<string> paths)
    {
        var check = new BundleCheck();
        var graph = Graph();
        if (graph == null)
        {
            return check;
        }

        foreach (var path in DistinctPaths(paths))
        {
            check.Total++;
            if (!graph.Nodes.TryGetValue(path, out var node) || node == null || node.Data == null)
            {
                check.NotInManifest.Add(path);
                continue;
            }

            switch (node.Data.LoadState.Value)
            {
                case ELoadState.Loaded:
                    check.Loaded++;
                    break;
                case ELoadState.Failed:
                    check.Failed.Add(path);
                    break;
                default:
                    check.NotLoaded.Add(path);
                    break;
            }
        }

        return check;
    }

    /// <summary>Log the real bundle names of every problem found by <see cref="Inspect"/>.</summary>
    public static void LogDifferences(string context, Item item, BundleCheck check)
    {
        if (check == null)
        {
            return;
        }

        var name = Describe(item);
        if (check.NotInManifest.Count > 0)
        {
            LogWarning(context + ": " + check.NotInManifest.Count + " bundle(s) are not in the asset manifest " +
                      "and cannot be loaded for " + name + ": " + string.Join(", ", check.NotInManifest));
        }

        if (check.Failed.Count > 0)
        {
            LogWarning(context + ": " + check.Failed.Count + " bundle(s) failed to load for " + name +
                      ": " + string.Join(", ", check.Failed));
        }

        if (check.NotLoaded.Count > 0)
        {
            LogInfo(context + ": " + check.NotLoaded.Count + " bundle(s) are not loaded yet for " + name +
                    ": " + string.Join(", ", check.NotLoaded));
        }
    }

    // ------------------------------------------------------------------------------------------
    // Retain / preload
    // ------------------------------------------------------------------------------------------

    /// <summary>
    /// Retain the loadable bundles of <paramref name="paths"/> through the game API and return the
    /// token that finishes when they are in memory (Failed counts as finished for the token, the
    /// caller has to inspect the states again). Null when there is nothing to wait for.
    /// </summary>
    public static DependencyGraph<IEasyBundle>.TokenBase Retain(IEnumerable<string> paths, string reason)
    {
        var assets = Assets();
        if (assets == null)
        {
            LogWarning("cannot load the bundle(s) for " + reason + ": the asset system is not available.");
            return null;
        }

        var graph = assets.System;
        if (graph == null)
        {
            return null;
        }

        var toLoad = new List<string>();
        var loaded = 0;
        var unknown = new List<string>();
        var failed = new List<string>();
        foreach (var path in DistinctPaths(paths))
        {
            if (!graph.Nodes.TryGetValue(path, out var node) || node == null || node.Data == null)
            {
                unknown.Add(path);
                continue;
            }

            switch (node.Data.LoadState.Value)
            {
                case ELoadState.Loaded:
                    loaded++;
                    break;
                case ELoadState.Failed:
                    failed.Add(path);
                    break;
                default:
                    toLoad.Add(path);
                    break;
            }
        }

        // Never let an unknown or failed bundle disappear into a count: name the real path.
        foreach (var path in unknown)
        {
            LogWarning("bundle path for " + reason + " is not in the asset manifest and can never be loaded: " + path);
        }

        foreach (var path in failed)
        {
            LogWarning("bundle path for " + reason + " already failed to load (the graph never retries it): " + path);
        }

        if (toLoad.Count == 0)
        {
            return null;
        }

        try
        {
            // The game's own loading API (EFT/EasyAssetsExtensions.cs:143).
            var token = assets.Retain(toLoad);
            if (token != null)
            {
                KeptTokens.Add(token);
                LogInfo("retaining " + toLoad.Count + " bundle(s) for " + reason + " (" + loaded +
                        " already loaded, " + unknown.Count + " not in the manifest, " + failed.Count + " failed).");
            }

            return token;
        }
        catch (Exception e)
        {
            LogWarning("retaining the bundle(s) for " + reason + " failed: " + e.Message);
            return null;
        }
    }

    /// <summary>
    /// Background-preload every prefab bundle of the stash and the quest-item stash (the item and
    /// all of its attached mods, exactly the list a throw needs). Called at raid start; the tokens
    /// are kept until the raid ends.
    /// </summary>
    public static void PreloadStash(Inventory inventory, string reason)
    {
        try
        {
            var keys = CollectInventoryKeys(inventory, out var count);
            var paths = new HashSet<string>();
            foreach (var key in keys)
            {
                if (key != null && !string.IsNullOrEmpty(key.path))
                {
                    paths.Add(key.path);
                }
            }

            if (paths.Count == 0)
            {
                return;
            }

            PreloadPaths(paths, reason + " (" + count + " stash/quest-stash item(s), " +
                                 paths.Count + " bundle path(s))");
        }
        catch (Exception e)
        {
            LogWarning("collecting the stash bundles failed: " + e.Message);
        }
    }

    /// <summary>
    /// Create the Raid loot pools for every stash/quest-stash prefab (the same call the game makes
    /// for the map loot at raid start). Without a pool the game falls back to
    /// InstantiateWithoutPool, which never adds ObservedLootItem: LootItem.CreateLoot then throws
    /// "No LootItem component" and the discarded item disappears without a world object.
    /// Runs in the background; the pools keep their bundles until the raid ends.
    /// </summary>
    public static void PreloadStashPools(Inventory inventory, string reason)
    {
        try
        {
            var keys = CollectInventoryKeys(inventory, out var count);
            if (keys.Count == 0)
            {
                return;
            }

            var task = CreatePools(keys, reason);
            if (task == null)
            {
                return;
            }

            _stashPoolTask = task;
            Observe(task, reason);
            LogInfo("creating the loot pools in the background for " + reason + " (" + count +
                    " stash/quest-stash item(s), " + keys.Count + " prefab key(s)).");
        }
        catch (Exception e)
        {
            LogWarning("creating the stash loot pools failed: " + e.Message);
        }
    }

    private static void Observe(Task task, string reason)
    {
        if (task == null)
        {
            return;
        }

        task.ContinueWith(t =>
        {
            try
            {
                if (t.IsFaulted)
                {
                    LogWarning("background task failed for " + reason + ": " +
                               t.Exception?.GetBaseException().Message);
                }
            }
            catch
            {
                // logging must never break the continuation
            }
        }, TaskContinuationOptions.ExecuteSynchronously);
    }

    private static HashSet<ResourceKey> CollectInventoryKeys(Inventory inventory, out int itemCount)
    {
        itemCount = 0;
        var keys = new HashSet<ResourceKey>();
        if (inventory == null)
        {
            return keys;
        }

        var stash = inventory.Stash;
        if (stash != null)
        {
            foreach (var item in stash.GetAllItems())
            {
                itemCount++;
                AddPrefabKeys(item, keys);
            }
        }

        var questStash = inventory.QuestStashItems;
        if (questStash != null)
        {
            foreach (var item in questStash.GetAllItems())
            {
                itemCount++;
                AddPrefabKeys(item, keys);
            }
        }

        return keys;
    }

    private static void AddPrefabKeys(Item item, HashSet<ResourceKey> keys)
    {
        if (item == null)
        {
            return;
        }

        try
        {
            var collected = CollectPrefabKeys(item);
            if (collected.Count == 0)
            {
                LogWarning("no prefab key for " + Describe(item) + "; its bundle cannot be preloaded.");
                return;
            }

            foreach (var key in collected)
            {
                keys.Add(key);
            }
        }
        catch (Exception e)
        {
            LogWarning("collecting the prefab keys of " + Describe(item) + " failed: " + e.Message);
        }
    }

    /// <summary>
    /// The item and every attached mod as ResourceKey (path + rcid). The rcid matters: the loot
    /// pool dictionary is keyed by the full ResourceKey, so a pool created without it would not
    /// be found by ObjectsFactory.PopOrCreate(item.Prefab).
    /// </summary>
    public static List<ResourceKey> CollectPrefabKeys(Item item)
    {
        var keys = new List<ResourceKey>();
        if (item == null)
        {
            return keys;
        }

        try
        {
            var prefab = item.Prefab;
            if (prefab != null && !string.IsNullOrEmpty(prefab.path))
            {
                keys.Add(prefab);
            }

            if (item is CompoundItem compound)
            {
                foreach (var child in compound.GetAllItemsFromCollection())
                {
                    var childPrefab = child?.Prefab;
                    if (childPrefab != null && childPrefab != ResourceKey.EmptyResourceKey
                        && !string.IsNullOrEmpty(childPrefab.path))
                    {
                        keys.Add(childPrefab);
                    }
                }
            }
        }
        catch (Exception e)
        {
            LogWarning("collecting the prefab keys of " + Describe(item) + " failed: " + e.Message);
        }

        return keys;
    }

    /// <summary>
    /// True when the Raid loot pool of the item's prefab exists and finished initializing. A
    /// missing pool means the game would take InstantiateWithoutPool, which lacks the
    /// ObservedLootItem component and makes the world spawn fail.
    /// </summary>
    public static bool IsPoolReady(Item item)
    {
        try
        {
            if (item == null || item.Prefab == null)
            {
                return true;
            }

            var factory = Singleton<ObjectsFactory>.Instantiated ? Singleton<ObjectsFactory>.Instance : null;
            var pools = factory != null ? factory.GetPools(ObjectsFactory.PoolsCategory.Raid) : null;
            if (pools == null)
            {
                return true;
            }

            if (!pools.PoolsDictionary.TryGetValue(item.Prefab, out var data) || data == null)
            {
                return false;
            }

            if (data.Source == null)
            {
                return false;
            }

            var task = data.Source.Task;
            return task.IsCompleted && !task.IsCanceled && !task.IsFaulted;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Make sure the loot pool of the item exists and is initialized; returns the task to wait
    /// for (null when there is nothing to wait for). Uses the game's own pool loader, so the
    /// pool object gets exactly the components vanilla loot has.
    /// </summary>
    public static Task EnsurePool(Item item)
    {
        try
        {
            if (item == null)
            {
                return null;
            }

            var factory = Singleton<ObjectsFactory>.Instantiated ? Singleton<ObjectsFactory>.Instance : null;
            var pools = factory != null ? factory.GetPools(ObjectsFactory.PoolsCategory.Raid) : null;
            if (factory == null || pools == null)
            {
                return null;
            }

            if (item.Prefab != null && pools.PoolsDictionary.TryGetValue(item.Prefab, out var data) && data != null)
            {
                if (data.Source != null)
                {
                    var existing = data.Source.Task;
                    // An initialization already running: wait for it instead of starting a
                    // second one (InitAndFillPools would block on the unfinished task).
                    return existing.IsCompleted ? null : existing;
                }
            }

            // Never race the raid-start pool preload: it covers this item too, so wait for it.
            if (_stashPoolTask != null && !_stashPoolTask.IsCompleted)
            {
                return _stashPoolTask;
            }

            var keys = CollectPrefabKeys(item);
            return CreatePools(keys, "the world spawn of " + Describe(item));
        }
        catch (Exception e)
        {
            LogWarning("preparing the loot pool for " + Describe(item) + " failed: " + e.Message);
            return null;
        }
    }

    private static Task CreatePools(IEnumerable<ResourceKey> keys, string reason)
    {
        var factory = Singleton<ObjectsFactory>.Instantiated ? Singleton<ObjectsFactory>.Instance : null;
        var pools = factory != null ? factory.GetPools(ObjectsFactory.PoolsCategory.Raid) : null;
        var graph = Graph();
        if (factory == null || pools == null || graph == null || keys == null)
        {
            LogWarning("cannot create the loot pools for " + reason + ": the raid pool system is not available.");
            return null;
        }

        var resources = new List<ResourceKey>();
        var seen = new HashSet<ResourceKey>();
        foreach (var key in keys)
        {
            if (key == null || string.IsNullOrEmpty(key.path) || !seen.Add(key))
            {
                continue;
            }

            if (!graph.Nodes.ContainsKey(key.path))
            {
                // Never hand an unknown key to the graph: it would silently load the default
                // bundle and create a pool with the wrong assets.
                LogWarning("bundle path for " + reason + " is not in the asset manifest, skipped for the loot pools: " + key.path);
                continue;
            }

            resources.Add(key);
        }

        if (resources.Count == 0)
        {
            return null;
        }

        return factory.LoadBundlesAndCreatePools(
            ObjectsFactory.PoolsCategory.Raid,
            ObjectsFactory.AssemblyType.Local,
            resources,
            JobYieldPriority.General);
    }

    /// <summary>Wait until the task finished (or the timeout elapsed).</summary>
    public static IEnumerator WaitForTask(Task task, float timeoutSeconds)
    {
        var waited = 0f;
        while (task != null && !task.IsCompleted && waited < timeoutSeconds)
        {
            waited += Time.unscaledDeltaTime;
            yield return null;
        }
    }

    private static void PreloadPaths(ICollection<string> paths, string reason)
    {
        var graph = Graph();
        if (graph == null || paths == null || paths.Count == 0)
        {
            return;
        }

        var missingManifest = new List<string>();
        var failed = new List<string>();
        var toRetain = new List<string>();
        var loaded = 0;

        foreach (var path in paths)
        {
            if (string.IsNullOrEmpty(path))
            {
                continue;
            }

            if (!graph.Nodes.TryGetValue(path, out var node) || node == null || node.Data == null)
            {
                if (MissingManifestPaths.Add(path))
                {
                    missingManifest.Add(path);
                }

                continue;
            }

            switch (node.Data.LoadState.Value)
            {
                case ELoadState.Loaded:
                    loaded++;
                    KnownPaths.Add(path);
                    break;
                case ELoadState.Failed:
                    failed.Add(path);
                    break;
                default:
                    if (!KnownPaths.Contains(path))
                    {
                        toRetain.Add(path);
                    }

                    break;
            }
        }

        // One line per problem path: an aggregate count is exactly how a missing bundle used to
        // look like "loaded" in the log.
        foreach (var path in missingManifest)
        {
            LogWarning("stash preload: bundle path is not in the asset manifest and can never be loaded: " + path);
        }

        foreach (var path in failed)
        {
            LogWarning("stash preload: bundle path already failed to load (the graph never retries it): " + path);
        }

        if (toRetain.Count == 0)
        {
            LogInfo("stash bundle preload: nothing new to load (" + loaded + " of " + paths.Count +
                    " path(s) already loaded, " + missingManifest.Count + " missing from the manifest).");
            return;
        }

        var token = Retain(toRetain, "preloading " + reason);
        if (token == null)
        {
            return;
        }

        // Remember the paths only after Retain accepted them, so a failed Retain is retried the
        // next time the preload runs.
        foreach (var path in toRetain)
        {
            KnownPaths.Add(path);
        }

        Preloads.Add(new PreloadJob
        {
            Token = token,
            Paths = new List<string>(paths),
            Reason = reason,
            StartedAt = Time.realtimeSinceStartup
        });

        LogInfo("preloading " + toRetain.Count + " bundle(s) in the background for " + reason + "; " +
                loaded + " of " + paths.Count + " path(s) were already loaded.");
    }

    // ------------------------------------------------------------------------------------------
    // Waiting
    // ------------------------------------------------------------------------------------------

    /// <summary>Wait until the token finished (or the timeout elapsed).</summary>
    public static IEnumerator WaitForLoad(DependencyGraph<IEasyBundle>.TokenBase token)
    {
        return WaitForLoad(token, HandsLoadTimeoutSeconds);
    }

    /// <summary>Wait until the token finished (or the timeout elapsed).</summary>
    public static IEnumerator WaitForLoad(DependencyGraph<IEasyBundle>.TokenBase token, float timeoutSeconds)
    {
        var waited = 0f;
        while (token != null && !token.Finished && waited < timeoutSeconds)
        {
            waited += Time.unscaledDeltaTime;
            yield return null;
        }
    }

    // ------------------------------------------------------------------------------------------
    // Per-frame bookkeeping
    // ------------------------------------------------------------------------------------------

    /// <summary>Release the bundles we retained when the raid is over; log preload results.</summary>
    public static void Tick()
    {
        if (!Singleton<GameWorld>.Instantiated)
        {
            // The raid is over (or not started yet): drop any pending spawn bookkeeping.
            RaidStashThrowWorldSpawnDelayPatch.Clear();
            _stashPoolTask = null;
            if (KeptTokens.Count > 0)
            {
                ReleaseAll("the raid ended");
                return;
            }
        }

        TickPreloads();
    }

    private static void TickPreloads()
    {
        if (Preloads.Count == 0)
        {
            return;
        }

        for (var i = Preloads.Count - 1; i >= 0; i--)
        {
            var job = Preloads[i];
            if (job.Token != null && !job.Token.Finished)
            {
                continue;
            }

            Preloads.RemoveAt(i);
            var check = Inspect(job.Paths);
            var seconds = Time.realtimeSinceStartup - job.StartedAt;
            var text = "preload finished for " + job.Reason + " in " + seconds.ToString("0.0") + "s: " +
                       check.Loaded + " of " + check.Total + " bundle path(s) loaded";

            if (check.Failed.Count > 0)
            {
                text += "; failed: " + string.Join(", ", check.Failed);
            }

            if (check.NotInManifest.Count > 0)
            {
                text += "; not in the manifest: " + string.Join(", ", check.NotInManifest);
            }

            if (check.NotLoaded.Count > 0)
            {
                text += "; still loading: " + string.Join(", ", check.NotLoaded);
            }

            if (check.ProblemCount > 0)
            {
                LogWarning(text);
            }
            else
            {
                LogInfo(text);
            }
        }
    }

    private static void ReleaseAll(string reason)
    {
        var released = 0;
        foreach (var token in KeptTokens)
        {
            try
            {
                token?.Release();
                released++;
            }
            catch
            {
                // the graph may already be gone with the raid
            }
        }

        KeptTokens.Clear();
        Preloads.Clear();
        KnownPaths.Clear();
        MissingManifestPaths.Clear();
        RaidStashThrowWorldSpawnDelayPatch.Clear();
        LogInfo("released " + released + " retained bundle token(s) (" + reason + ").");
    }

    /// <summary>True for items whose hands controller creates a 3D model.</summary>
    public static bool NeedsHandsModel(Item item)
    {
        if (item == null)
        {
            return false;
        }

        try
        {
            return item is Weapon
                   || item is Knife
                   || item is ThrowWeap
                   || item is Magazine
                   || item.UsePrefab != null;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// Starts creating the Raid loot pools for the stash when the deployment countdown begins: the
/// map loot pools are complete by then, so the stash pools can be created in the background
/// without racing the game's own pool loading. This is what lets a stash discard spawn its world
/// object immediately - a missing pool is why armor discards produced a prefab without LootItem.
/// </summary>
[HarmonyPatch(typeof(LocalGame), nameof(LocalGame.vmethod_2))]
internal static class RaidStartStashPoolPreloadPatch
{
    [HarmonyPrefix]
    private static void Prefix()
    {
        try
        {
            var player = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance.MainPlayer : null;
            var inventory = player != null ? player.Profile?.Inventory : null;
            if (inventory != null)
            {
                RaidHandsBundles.PreloadStashPools(inventory, "raid start");
            }
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] starting the stash pool preload failed: " + e.Message);
        }
    }
}

/// <summary>
/// Runs Player.TryProceed only after the item's prefab bundles are loaded. Only active while the
/// in-raid stash screen is open, so normal raid weapon switching is untouched.
/// </summary>
[HarmonyPatch(typeof(Player), nameof(Player.TryProceed))]
internal static class RaidHandsBundleRetryPatch
{
    private static readonly Dictionary<string, DependencyGraph<IEasyBundle>.TokenBase> _inFlight =
        new Dictionary<string, DependencyGraph<IEasyBundle>.TokenBase>();

    [HarmonyPrefix]
    private static bool Prefix(Player __instance, Item item, Callback<IHandsController> completeCallback, bool scheduled)
    {
        try
        {
            if (__instance == null || item == null || !RaidStashUi.IsActive)
            {
                return true;
            }

            if (!RaidHandsBundles.NeedsHandsModel(item))
            {
                return true;
            }

            var paths = RaidHandsBundles.CollectPrefabPaths(item);
            var check = RaidHandsBundles.Inspect(paths);
            if (check.NotLoaded.Count == 0)
            {
                // Either everything is in memory, or the only problems are bundles that cannot be
                // loaded at all. Name them (no more silent "already loaded") and let the game try,
                // exactly like before.
                if (!check.Ready)
                {
                    RaidHandsBundles.LogDifferences("equipping " + RaidHandsBundles.Describe(item), item, check);
                }

                return true;
            }

            DependencyGraph<IEasyBundle>.TokenBase token;
            if (_inFlight.TryGetValue(item.Id, out var pending))
            {
                // A previous attempt for the same item is still loading: wait for that one too
                // instead of dropping this callback (a dropped callback is a frozen item).
                token = pending;
            }
            else
            {
                token = RaidHandsBundles.Retain(paths, "equipping " + RaidHandsBundles.Describe(item));
                if (token == null)
                {
                    return true;
                }

                _inFlight[item.Id] = token;
            }

            if (InRaidMenusPlugin.Instance != null)
            {
                InRaidMenusPlugin.Instance.StartCoroutine(RetryWhenLoaded(__instance, item, completeCallback, scheduled, token, paths));
            }
            else
            {
                _inFlight.Remove(item.Id);
                return true;
            }

            return false;
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogWarning("[InRaidMenus] hands-bundle guard failed, letting the game proceed: " + e.Message);
            return true;
        }
    }

    private static IEnumerator RetryWhenLoaded(
        Player player,
        Item item,
        Callback<IHandsController> completeCallback,
        bool scheduled,
        DependencyGraph<IEasyBundle>.TokenBase token,
        List<string> paths)
    {
        yield return RaidHandsBundles.WaitForLoad(token);
        if (_inFlight.TryGetValue(item.Id, out var current) && ReferenceEquals(current, token))
        {
            _inFlight.Remove(item.Id);
        }

        if (player == null || player.HandsController == null || player.HealthController == null || !player.HealthController.IsAlive)
        {
            completeCallback?.Invoke(new Result<IHandsController>
            {
                Error = "the player is gone before the item assets finished loading"
            });
            yield break;
        }

        var stillMissing = RaidHandsBundles.Inspect(paths);
        if (!stillMissing.Ready)
        {
            RaidHandsBundles.LogDifferences("equipping " + RaidHandsBundles.Describe(item), item, stillMissing);
        }

        if (stillMissing.NotLoaded.Count > 0)
        {
            InRaidMenusPlugin.Log?.LogWarning(
                "[InRaidMenus] could not load " + stillMissing.NotLoaded.Count + " asset bundle(s) for " +
                RaidHandsBundles.Describe(item) +
                "; the item stays where it is instead of hanging in the processing state.");
            completeCallback?.Invoke(new Result<IHandsController>
            {
                Error = "the item assets are not available in this raid"
            });
            yield break;
        }

        // One more frame so the pool/graph state is committed.
        yield return null;

        try
        {
            player.TryProceed(item, completeCallback, scheduled);
        }
        catch (Exception e)
        {
            InRaidMenusPlugin.Log?.LogError("[InRaidMenus] retrying the hands controller failed: " + e);
            completeCallback?.Invoke(new Result<IHandsController> { Error = e.Message });
        }
    }
}
