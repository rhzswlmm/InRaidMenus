using System.Text.Json.Serialization;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Utils;

namespace InRaidMenus.Server.Models;

/// <summary>
/// POST /inraidmenus/stash/deposit
/// Body: { "items": [ ...EFT item JSON... ] }
/// Experimental fallback route; disabled by default (enableDepositRoute=false) because the
/// raid-end stash merge is now the main mechanism.
/// </summary>
public sealed class StashDepositRequest : IRequestData
{
    [JsonPropertyName("items")]
    public List<Item>? Items { get; set; }
}

public sealed class StashDepositResult
{
    [JsonPropertyName("success")]
    public bool Success { get; set; }

    [JsonPropertyName("stored")]
    public List<string>? Stored { get; set; }

    [JsonPropertyName("reason")]
    public string? Reason { get; set; }
}

public sealed class ModInfoResult
{
    [JsonPropertyName("mod")]
    public string Mod { get; set; } = "InRaidMenus.Server";

    [JsonPropertyName("version")]
    public string Version { get; set; } = "0.2.0";

    [JsonPropertyName("mergeClientStashAtRaidEnd")]
    public bool MergeClientStashAtRaidEnd { get; set; }

    [JsonPropertyName("depositRouteEnabled")]
    public bool DepositRouteEnabled { get; set; }

    [JsonPropertyName("depositEndpoint")]
    public string DepositEndpoint { get; set; } = "/inraidmenus/stash/deposit";
}
