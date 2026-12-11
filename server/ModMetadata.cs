using SPTarkov.Server.Core.Models.Spt.Mod;

namespace InRaidMenus.Server;

public record ModMetadata : IModMetadata
{
    public string ModGuid { get; init; } = "com.sptmod.inraidmenus";
    public string Name { get; init; } = "In-Raid Menus Server";
    public string Author { get; init; } = "sptmod";
    public List<string>? Contributors { get; init; }
    public SemanticVersioning.Version Version { get; init; } = new("0.3.2");
    public SemanticVersioning.Range SptVersion { get; init; } = new("~4.1.6");
    public bool HasPrepatcher { get; init; }
    public List<string>? Incompatibilities { get; init; }
    public Dictionary<string, SemanticVersioning.Range>? ModDependencies { get; init; }
    public string? Url { get; init; }
    public string License { get; init; } = "MIT";
}
