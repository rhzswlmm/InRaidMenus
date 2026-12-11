using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.DI;

namespace InRaidMenus.Server;

/// <summary>
/// Loads the config and enables the stash-merge patch before the server starts handling requests.
/// </summary>
[Injectable(InjectionType.Singleton, OnLoadOrder.Preload)]
public sealed class ModEntry : IOnLoad
{
    private readonly ISptLogger<ModEntry> _logger;
    private readonly ConfigService _configService;
    private readonly IEnumerable<IRuntimePatch> _patches;

    public ModEntry(
        ISptLogger<ModEntry> logger,
        ConfigService configService,
        IEnumerable<IRuntimePatch> patches)
    {
        _logger = logger;
        _configService = configService;
        _patches = patches;
    }

    public Task OnLoadAsync(CancellationToken cancellationToken)
    {
        _configService.Initialize(typeof(ModEntry).Assembly);

        var ownAssembly = typeof(ModEntry).Assembly;
        var enabled = 0;

        foreach (var patch in _patches)
        {
            if (patch.GetType().Assembly != ownAssembly)
            {
                continue;
            }

            try
            {
                patch.Enable();
                enabled++;
            }
            catch (Exception e)
            {
                _logger.Error($"[InRaidMenus] Failed to enable patch {patch.GetType().Name}: {e}");
            }
        }

        var version = typeof(ModEntry).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        _logger.Success(
            $"[InRaidMenus] Loaded v{version}; mergeClientStashAtRaidEnd={_configService.Current.MergeClientStashAtRaidEnd}, " +
            $"enableDepositRoute={_configService.Current.EnableDepositRoute}, {enabled} patch(es) enabled. Config: {_configService.ConfigPath}");

        return Task.CompletedTask;
    }
}
