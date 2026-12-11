using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using HarmonyLib;
using UnityEngine;

namespace InRaidMenus;

/// <summary>
/// In-Raid Menus: adds a small tab bar to the right side of the vanilla raid inventory
/// (the area Loot In Vicinity uses for its "Nearby Items" panel) that switches between
/// the real stash and the nearby-items panel, plus optional trader/flea buttons.
///
/// All UI is cloned from the game's own prefabs (ItemsPanel._backButton, SimpleStashPanel);
/// no custom art is drawn.
/// </summary>
[BepInPlugin(PluginGuid, "In-Raid Menus", "0.1.54")]
[BepInDependency("com.SPT.core", BepInDependency.DependencyFlags.SoftDependency)]
public sealed class InRaidMenusPlugin : BaseUnityPlugin
{
    public const string PluginGuid = "com.sptmod.inraidmenus";

    internal static ManualLogSource Log = null!;
    internal static InRaidMenusPlugin Instance = null!;

    private ConfigEntry<bool> _enabled = null!;
    private ConfigEntry<bool> _showStashTab = null!;
    private ConfigEntry<bool> _showNearbyTab = null!;
    private ConfigEntry<bool> _defaultToStash = null!;
    private ConfigEntry<bool> _enableTraderFlea = null!;
    private ConfigEntry<bool> _enableRightSidePanel = null!;
    private ConfigEntry<bool> _useVanillaMenuBar = null!;
    private ConfigEntry<bool> _verbose = null!;

    private Harmony _harmony = null!;

    private void Awake()
    {
        Instance = this;
        Log = Logger;

        _enabled = Config.Bind("General", "Enabled", true,
            "Master switch for the in-raid right-side panel.");
        _showStashTab = Config.Bind("General", "ShowStashTab", true,
            "Show the Stash tab (real stash bound to the raid inventory).");
        _showNearbyTab = Config.Bind("General", "ShowNearbyTab", true,
            "Show the Nearby Items tab when Loot In Vicinity is installed.");
        _defaultToStash = Config.Bind("General", "DefaultToStash", true,
            "Open the Stash tab first. When off, Loot In Vicinity's Nearby panel is shown first.");
        _enableRightSidePanel = Config.Bind("General", "EnableRightSidePanel", false,
            "Show the custom right-side stash/quest-stash tab strip in the raid inventory. " +
            "Off by default: the vanilla bottom menu bar (EnableVanillaMenuBar) is the intended way to reach the stash.");
        _useVanillaMenuBar = Config.Bind("General", "EnableVanillaMenuBar", true,
            "Keep the game's own bottom menu task bar visible in raid and route its buttons " +
            "(character/traders/flea/hideout/handbook/settings/...) to the vanilla menu screens.");
        _enableTraderFlea = Config.Bind("Experimental", "EnableInRaidTraderFlea", false,
            "EXPERIMENTAL: keep MenuUI alive during the raid so the vanilla menu screens can be opened from the bottom bar. " +
            "This intercepts a MenuUI destroy performed at raid start and cleans it up after the raid; leave off unless testing.");
        _verbose = Config.Bind("Debug", "VerboseLogging", false,
            "Log every attach/detach and keep-alive decision.");

        ModSettings.Refresh(_enabled.Value, _showStashTab.Value, _showNearbyTab.Value, _defaultToStash.Value,
            _enableTraderFlea.Value, _enableRightSidePanel.Value, _useVanillaMenuBar.Value, _verbose.Value);

        Config.SettingChanged += (_, __) =>
        {
            ModSettings.Refresh(_enabled.Value, _showStashTab.Value, _showNearbyTab.Value, _defaultToStash.Value,
                _enableTraderFlea.Value, _enableRightSidePanel.Value, _useVanillaMenuBar.Value, _verbose.Value);
            if (!_enableTraderFlea.Value)
            {
                MenuUiKeepAlive.Release();
            }

            Log.LogInfo($"In-Raid Menus settings: {ModSettings.Describe()}");
        };

        try
        {
            _harmony = new Harmony(PluginGuid);

            // Apply patch classes one by one: if one of them cannot resolve its target method,
            // the others still work and the log names the failing patch.
            var patchTypes = new[]
            {
                typeof(Patches.ItemsPanelShowPatch),
                typeof(Patches.InventoryScreenClosePatch),
                typeof(Patches.SimpleStashPanelShowPatch),
                typeof(Patches.MenuUiKeepAlivePatch),
                typeof(Patches.LocalGameCreateStashPatch),
                typeof(Patches.LocalGameCreateStashRestorePatch),
                typeof(Patches.RaidEndStashPayloadProbe),
                typeof(Patches.StashLootXpGuardPatch),
                typeof(Patches.NewItemsLootXpGuardPatch),
                typeof(Patches.RagfairPurchasePaymentLogPatch),
                typeof(Patches.StashPanelLobbyElementsPatch),
                typeof(Patches.StashPanelSearchPatch),
                typeof(Patches.StashPanelSortingTablePatch),
                typeof(Patches.StashPanelSortPatch),
                typeof(Patches.StashSortAllowedPatch),
                typeof(Patches.SynchronousRaidInventoryTransactionPatch),
                typeof(Patches.StashSpawnedInSessionKeeper),
                typeof(MenuUnsubscribeKeeper),
                typeof(MenuIsInSessionHealthCachePatch),
                typeof(RaidBottomBar.RaidShowScreenPatch),
                typeof(Patches.RaidHandsBundleRetryPatch),
                typeof(Patches.RaidStartStashPoolPreloadPatch),
                typeof(Patches.MailAttachmentLootXpGuardPatch),
                typeof(Patches.StorageLootXpGuardPatch),
                typeof(Patches.RaidStashBackendLocalPatch),
                typeof(Patches.RaidTabRoutingPatch),
                typeof(Patches.RaidStashThrowRedirectPatch),
                typeof(Patches.RaidStashThrowWorldSpawnDelayPatch),
                typeof(Patches.StaleLootRegistryPatch),
                typeof(Patches.ThrowItemWorldLogPatch),
                typeof(Patches.RaidHideoutEscapePatch),
                typeof(Patches.RaidStashPinLockPatch),
                typeof(Patches.RaidStashEquipmentSlotsPatch),
                typeof(Patches.RaidStashContainerSlotsPatch),
                typeof(Patches.HideoutIconGuards.ProducingStartedGuard),
                typeof(Patches.HideoutIconGuards.ProducingCompletedGuard),
                typeof(Patches.HideoutIconGuards.WorkingStatusChangedGuard),
                typeof(Patches.HideoutIconGuards.UpdateProducingTweenersGuard),
                typeof(Patches.SpecialSlotsShownPatch),
                typeof(Patches.SpecialSlotMoveGuardPatch),
                typeof(Patches.RaidStashDialogPatch),
                typeof(Patches.RaidStashScreenRebuildPatch),
                typeof(Patches.ContextMenuAboveHideoutPatch),
                typeof(Patches.HideoutInteractionClosesWindowPatch),
                typeof(Patches.RaidFitsTooltipPatch)
            };

            var failures = 0;
            foreach (var patchType in patchTypes)
            {
                try
                {
                    _harmony.PatchAll(patchType);
                }
                catch (Exception e)
                {
                    failures++;
                    Log.LogError($"patch {patchType.Name} failed to apply: {e}");
                }
            }

            Log.LogInfo($"{PluginGuid} v0.1.54 loaded; patches applied ({patchTypes.Length - failures}/{patchTypes.Length}).");

        }
        catch (Exception e)
        {
            Log.LogError($"Failed to apply In-Raid Menus patches: {e}");
        }
    }

    private void Update()
    {
        try
        {
            MenuUiKeepAlive.Tick();
            InRaidMenus.Patches.RaidStashUi.Tick();
            InRaidMenus.Patches.RaidStashUi.TickBackpackButton();
            InRaidMenus.Patches.RaidStashUi.TickDynamicMap();
            InRaidMenus.Patches.RaidHandsBundles.Tick();
            InRaidMenus.Patches.CursorKeeper.Tick();
            InRaidMenus.Patches.BottomBarNearbyToggle.Tick();
            HideoutFacilitiesUi.Tick();
            RaidBottomBar.Tick();
        }
        catch (Exception e)
        {
            if (ModSettings.Verbose)
            {
                Log.LogWarning($"keep-alive tick failed: {e.Message}");
            }
        }
    }

    private void OnDestroy()
    {
        try
        {
            RightPaneUi.Teardown("plugin destroyed");
            HideoutFacilitiesUi.Close();
            MenuUiKeepAlive.Release();
            _harmony?.UnpatchSelf();
        }
        catch (Exception e)
        {
            Log.LogDebug($"OnDestroy cleanup failed: {e.Message}");
        }
    }
}

/// <summary>Snapshot of the F12 settings, read from the patch/UI code.</summary>
internal static class ModSettings
{
    public static bool Enabled { get; private set; }
    public static bool ShowStashTab { get; private set; }
    public static bool ShowNearbyTab { get; private set; }
    public static bool DefaultToStash { get; private set; }
    public static bool EnableTraderFlea { get; private set; }
    public static bool EnableRightSidePanel { get; private set; }
    public static bool UseVanillaMenuBar { get; private set; }
    public static bool Verbose { get; private set; }

    public static void Refresh(
        bool enabled,
        bool stash,
        bool nearby,
        bool defaultStash,
        bool traderFlea,
        bool rightSidePanel,
        bool useVanillaMenuBar,
        bool verbose)
    {
        Enabled = enabled;
        ShowStashTab = stash;
        ShowNearbyTab = nearby;
        DefaultToStash = defaultStash;
        EnableTraderFlea = traderFlea;
        EnableRightSidePanel = rightSidePanel;
        UseVanillaMenuBar = useVanillaMenuBar;
        Verbose = verbose;
    }

    public static string Describe()
    {
        return $"enabled={Enabled} stash={ShowStashTab} nearby={ShowNearbyTab} defaultStash={DefaultToStash} " +
               $"traderFlea={EnableTraderFlea} rightSidePanel={EnableRightSidePanel} vanillaMenuBar={UseVanillaMenuBar} verbose={Verbose}";
    }
}
