// Authored with LLM assistance, changes must be reviewed and owned by a human.
// Initial version reviewed and owned by @QianChangUwU
using Dalamud.Plugin.Ipc;
using static Questionable.External.IPCUtils;

namespace Questionable.External;

[RegisterSingleton]
internal sealed class DailyRoutinesIpc : IDisposable
{
    private const string PluginName = "DailyRoutines";

    private readonly IFramework _framework;
    private readonly ILogger<DailyRoutinesIpc> _logger;
    private readonly IChatGui _chatGui;
    private readonly QuestController _questController;
    private readonly Configuration _configuration;

    private readonly ICallGateSubscriber<string, bool?> _isModuleEnabled;
    private readonly ICallGateSubscriber<string, bool, bool> _loadModule;
    private readonly ICallGateSubscriber<string, bool, bool, bool> _unloadModule;

    private readonly Dictionary<string, bool> _modulesEnabledByUs = new();

    /// <summary>Modules that must be turned OFF during automation (they conflict with QST).</summary>
    private static readonly string[] ModulesToDisable =
    [
        "m_3bfdc4dd",
        "m_166f835b",
        "m_d9a80fa2"
    ];

    private readonly Dictionary<string, bool> _conflictModulesDisabledByUs = new();

    private static readonly string[] ModulesToEnable =
    [
        "m_29ce6559",
        "m_3db1c7ab",
        "m_0cc9a41e",
        "m_e069f15e"
    ];

    private static readonly Dictionary<string, string> ModuleDisplayNames = new()
    {
        { "m_3bfdc4dd", "自动跳过对话" },
        { "m_166f835b", "自动跳过过场动画" },
        { "m_d9a80fa2", "游戏原生交互优化" },
        { "m_29ce6559", "自动完成观察任务" },
        { "m_3db1c7ab", "自动取消NPC情感动作播放" },
        { "m_0cc9a41e", "自动取消NPC淡入淡出等待" },
        { "m_e069f15e", "自动取消NPC转身及视线调整等待" }
    };

    private static string GetModuleDisplayName(string module) =>
        ModuleDisplayNames.TryGetValue(module, out string? name) ? name : module;

    private void NotifyUser(string message)
    {
        if (!_configuration.Notifications.DailyRoutinesModuleNotifications)
            return;

        _chatGui.Print(message, CommandHandler.MessageTag, CommandHandler.TagColor);
    }

    public DailyRoutinesIpc(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        ILogger<DailyRoutinesIpc> logger,
        IChatGui chatGui,
        QuestController questController,
        Configuration configuration)
    {
        _framework = framework;
        _logger = logger;
        _chatGui = chatGui;
        _questController = questController;
        _configuration = configuration;

        _isModuleEnabled = pluginInterface.GetIpcSubscriber<string, bool?>($"{PluginName}.IsModuleEnabled");
        _loadModule = pluginInterface.GetIpcSubscriber<string, bool, bool>($"{PluginName}.LoadModule");
        _unloadModule = pluginInterface.GetIpcSubscriber<string, bool, bool, bool>($"{PluginName}.UnloadModule");

        _framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        _framework.Update -= OnUpdate;
        RestoreModules();
    }

    private void OnUpdate(IFramework framework)
    {
        if (!IPCSubscriber.IsInstalled(PluginName))
            return;

        if (!EzThrottler.Throttle("DailyRoutinesIpc.Check", 1000))
            return;

        bool hasActiveQuest = _questController.IsRunning ||
                              _questController.AutomationType != QuestController.EAutomationType.Manual;

        if (hasActiveQuest)
        {
            HandleConflictModulesDisable();
            HandleHelperModulesEnable();
        }
        else
        {
            RestoreModules();
        }
    }

    private void HandleConflictModulesDisable()
    {
        foreach (string module in ModulesToDisable)
        {
            bool? enabled = IsModuleEnabled(module);
            if (enabled != true)
                continue;

            bool added = !_conflictModulesDisabledByUs.ContainsKey(module);
            _conflictModulesDisabledByUs[module] = true;
            UnloadModule(module);

            if (added)
            {
                NotifyUser(
                    _LF("DailyRoutines {0} has been temporarily disabled to avoid conflicts with Questionable.",
                        GetModuleDisplayName(module)));
                _logger.LogInformation("Disabled DailyRoutines {Module} module due to Questionable automation", module);
            }
        }
    }

    private void HandleHelperModulesEnable()
    {
        foreach (string module in ModulesToEnable)
        {
            bool? enabled = IsModuleEnabled(module);
            if (enabled != false)
                continue;

            bool added = !_modulesEnabledByUs.ContainsKey(module);
            _modulesEnabledByUs[module] = true;
            LoadModule(module);

            if (added)
            {
                NotifyUser(
                    _LF("DailyRoutines {0} has been temporarily enabled for Questionable.", GetModuleDisplayName(module)));
                _logger.LogInformation("Enabled DailyRoutines {Module} module for Questionable automation", module);
            }
        }
    }

    private void RestoreModules()
    {
        if (!IPCSubscriber.IsInstalled(PluginName))
            return;

        foreach (string module in _conflictModulesDisabledByUs.Keys.ToList())
        {
            if (IsModuleEnabled(module) == true)
            {
                _conflictModulesDisabledByUs.Remove(module);
                continue;
            }

            LoadModule(module);
            if (IsModuleEnabled(module) != true)
                continue;

            _conflictModulesDisabledByUs.Remove(module);
            NotifyUser(
                _LF("DailyRoutines {0} has been re-enabled.", GetModuleDisplayName(module)));
            _logger.LogInformation("Re-enabled DailyRoutines {Module} module", module);
        }

        foreach (string module in _modulesEnabledByUs.Keys.ToList())
        {
            if (IsModuleEnabled(module) == false)
            {
                _modulesEnabledByUs.Remove(module);
                continue;
            }

            UnloadModule(module);
            if (IsModuleEnabled(module) != false)
                continue;

            _modulesEnabledByUs.Remove(module);
            NotifyUser(
                _LF("DailyRoutines {0} has been disabled.", GetModuleDisplayName(module)));
            _logger.LogInformation("Disabled DailyRoutines {Module} module (restoring original state)", module);
        }
    }

    private bool? IsModuleEnabled(string module)
    {
        try
        {
            if (!_isModuleEnabled.HasFunction)
                return null;
            return _isModuleEnabled.InvokeFunc(module);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Failed to check DailyRoutines {Module} status", module);
            return null;
        }
    }

    private void UnloadModule(string module)
    {
        try
        {
            if (_unloadModule.HasFunction)
                _unloadModule.InvokeFunc(module, false, false);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Failed to disable DailyRoutines {Module}", module);
        }
    }

    private void LoadModule(string module)
    {
        try
        {
            if (_loadModule.HasFunction)
                _loadModule.InvokeFunc(module, false);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Failed to enable DailyRoutines {Module}", module);
        }
    }
}
