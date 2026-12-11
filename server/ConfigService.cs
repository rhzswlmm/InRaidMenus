using System.Reflection;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Utils;

namespace InRaidMenus.Server;

/// <summary>
/// Loads <c>config.json</c> from the mod folder and re-reads it when the file changes.
/// </summary>
[Injectable(InjectionType.Singleton)]
public sealed class ConfigService
{
    private readonly ISptLogger<ConfigService> _logger;
    private readonly ModHelper _modHelper;
    private readonly FileUtil _fileUtil;
    private readonly JsonUtil _jsonUtil;

    private string _path = string.Empty;
    private DateTime _lastWriteUtc = DateTime.MinValue;
    private bool _initialized;

    public ConfigService(
        ISptLogger<ConfigService> logger,
        ModHelper modHelper,
        FileUtil fileUtil,
        JsonUtil jsonUtil)
    {
        _logger = logger;
        _modHelper = modHelper;
        _fileUtil = fileUtil;
        _jsonUtil = jsonUtil;
    }

    public ModConfig Current { get; private set; } = new();

    public string ConfigPath => _path;

    public void Initialize(Assembly modAssembly)
    {
        var folder = _modHelper.GetAbsolutePathToModFolder(modAssembly);
        Directory.CreateDirectory(folder);
        _path = Path.Combine(folder, "config.json");
        _initialized = true;
        Reload(announce: true);
    }

    public void EnsureFresh()
    {
        if (!_initialized)
        {
            return;
        }

        try
        {
            if (!File.Exists(_path))
            {
                Reload(announce: false);
                return;
            }

            if (File.GetLastWriteTimeUtc(_path) != _lastWriteUtc)
            {
                Reload(announce: true);
            }
        }
        catch (Exception e)
        {
            _logger.Error($"[InRaidMenus] Failed to refresh config.json: {e.Message}");
        }
    }

    private void Reload(bool announce)
    {
        try
        {
            if (!File.Exists(_path))
            {
                Current = new ModConfig();
                File.WriteAllText(_path, _jsonUtil.Serialize(Current, indented: true) ?? "{}");
                _lastWriteUtc = File.GetLastWriteTimeUtc(_path);
                if (announce)
                {
                    _logger.Info($"[InRaidMenus] Created default config at {_path}");
                }

                return;
            }

            var parsed = _jsonUtil.Deserialize<ModConfig>(_fileUtil.ReadFile(_path)) ?? new ModConfig();
            Current = parsed;
            _lastWriteUtc = File.GetLastWriteTimeUtc(_path);

            if (announce)
            {
                _logger.Info(
                    $"[InRaidMenus] Config: mergeClientStashAtRaidEnd={parsed.MergeClientStashAtRaidEnd} " +
                    $"enableDepositRoute={parsed.EnableDepositRoute} verbose={parsed.VerboseLogging}");
            }
        }
        catch (Exception e)
        {
            _logger.Error($"[InRaidMenus] Failed to load config.json, keeping previous values: {e}");
        }
    }
}
