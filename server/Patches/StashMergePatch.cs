using System.Reflection;
using System.Collections.Generic;
using SPTarkov.DI.Annotations;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.Helpers.InRaid;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using InRaidMenus.Server.Services;

namespace InRaidMenus.Server.Patches;

/// <summary>
/// Runs after SPT merged the equipment / quest-raid-item trees, and merges the client's stash tree
/// into the server profile. This is the main mechanism that makes in-raid stash edits persistent.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class StashMergePatch : AbstractPatch
{
    private static StashMergeService _service = null!;

    public StashMergePatch(StashMergeService service) : base(nameof(StashMergePatch))
    {
        _service = service;
    }

    private static Dictionary<string, bool>? _stashFirSnapshot;

    protected override MethodBase? GetTargetMethod()
    {
        return typeof(InRaidHelper).GetMethod(
            nameof(InRaidHelper.SetInventory),
            BindingFlags.Instance | BindingFlags.Public);
    }

    /// <summary>
    /// Capture the stash FIR flags before SPT's SetInventory runs: on death it calls
    /// RemoveFiRStatusFromItems on the whole post-raid profile, which would also clear the flags
    /// of the stash trees this mod restores / sends to the server.
    /// </summary>
    [PatchPrefix]
    public static void Prefix(PmcData postRaidProfile)
    {
        _stashFirSnapshot = _service.CaptureStashFirFlags(postRaidProfile);
    }

    [PatchPostfix]
    public static void Postfix(MongoId sessionId, PmcData serverProfile, PmcData postRaidProfile, bool isSurvived, bool isTransfer)
    {
        _service.RestoreStashFirFlags(postRaidProfile, _stashFirSnapshot);
        _stashFirSnapshot = null;
        _service.MergeClientStash(sessionId, serverProfile, postRaidProfile, isSurvived, isTransfer);
    }
}
