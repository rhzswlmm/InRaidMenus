using System.Text.Json.Serialization;

namespace InRaidMenus.Server;

/// <summary>
/// Server-side settings, read from <c>config.json</c> next to the mod DLL.
/// </summary>
public sealed class ModConfig
{
    /// <summary>
    /// Raid-end stash merge (main feature). When true, the server replaces the stash subtree of the
    /// PMC profile with the stash tree the client reports in EndLocalRaidRequestData.Results.Profile.
    /// When false the server behaves exactly like vanilla SPT (stash untouched by raid-end).
    /// </summary>
    [JsonPropertyName("mergeClientStashAtRaidEnd")]
    public bool MergeClientStashAtRaidEnd { get; set; } = true;

    /// <summary>
    /// Safety net: if the client reports an empty stash while the server stash has items, skip the
    /// merge instead of wiping the server stash. A normal client always reports the full stash tree,
    /// so this only triggers on malformed / unexpected payloads.
    /// </summary>
    [JsonPropertyName("skipMergeWhenClientStashEmpty")]
    public bool SkipMergeWhenClientStashEmpty { get; set; } = true;

    /// <summary>
    /// Experimental: the additive /inraidmenus/stash/deposit route from the first iteration.
    /// Disabled by default; when enabled while the raid-end merge is also enabled, items that only
    /// exist in the deposit path can be dropped by the merge (the client stash tree wins).
    /// </summary>
    [JsonPropertyName("enableDepositRoute")]
    public bool EnableDepositRoute { get; set; }

    [JsonPropertyName("verboseLogging")]
    public bool VerboseLogging { get; set; }
}
