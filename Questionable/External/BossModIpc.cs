using System.Collections.ObjectModel;
using Dalamud.Plugin.Ipc;
using Questionable.Model.Questing;
using static Questionable.External.IPCUtils;
namespace Questionable.External;

[RegisterSingleton]
internal sealed class BossModIpc
(
    IDalamudPluginInterface pluginInterface,
    Configuration configuration,
    TerritoryData territoryData,
    ICommandManager commandManager,
    ILogger<BossModIpc> logger) : Ipc
{
    public override string InternalName => IsReborn ? RebornInternalName : PluginName;
    public override Version? GetVersion() => IsReborn
        ? pluginInterface.InstalledPlugins.FirstOrDefault(p => p.InternalName == RebornInternalName && p.IsLoaded)?.Version
        : IPCSubscriber.Version(PluginName);
    public override bool IsReady() => IpcInvoke.SafeFunc(() =>
        {
            var _ = _getActivePreset.InvokeFunc();
            return GetVersion() != null;
        }, fallback: false);
    public enum EPreset
    {
        Overworld,
        QuestBattle,
        NormalMovement
    }

    private const string PluginName = "BossMod";
    private const string RebornInternalName = "BossModReborn";
    private const string NormalMovementModule = "BossMod.Autorotation.MiscAI.NormalMovement";

    private static readonly ReadOnlyDictionary<EPreset, PresetDefinition> PresetDefinitions = new Dictionary<EPreset, PresetDefinition>
    {
        { EPreset.Overworld, new("Questionable", "Overworld") },
        { EPreset.QuestBattle, new("Questionable - Quest Battles", "QuestBattle") },
        { EPreset.NormalMovement, new("Questionable - Normal Movement", "NormalMovement") }
    }.AsReadOnly();
    private readonly ICallGateSubscriber<bool> _clearPreset = pluginInterface.GetIpcSubscriber<bool>($"{PluginName}.Presets.ClearActive");
    private readonly ICallGateSubscriber<bool> _obstacleMapClearTempMap =
        pluginInterface.GetIpcSubscriber<bool>($"{PluginName}.ObstacleMap.ClearTempMap");

    private readonly ICallGateSubscriber<string, bool, bool> _createPreset = pluginInterface.GetIpcSubscriber<string, bool, bool>($"{PluginName}.Presets.Create");
    private readonly ICallGateSubscriber<string?> _getActivePreset = pluginInterface.GetIpcSubscriber<string?>($"{PluginName}.Presets.GetActive");
    private readonly ICallGateSubscriber<string, string?> _getPreset = pluginInterface.GetIpcSubscriber<string, string?>($"{PluginName}.Presets.Get");
    private readonly ICallGateSubscriber<string, bool> _setPreset = pluginInterface.GetIpcSubscriber<string, bool>($"{PluginName}.Presets.SetActive");
    private readonly ICallGateSubscriber<string, bool> _deletePreset = pluginInterface.GetIpcSubscriber<string, bool>($"{PluginName}.Presets.Delete");
    private readonly ICallGateSubscriber<IReadOnlyList<string>, bool, IReadOnlyList<string>> _configuration =
        pluginInterface.GetIpcSubscriber<IReadOnlyList<string>, bool, IReadOnlyList<string>>($"{PluginName}.Configuration");

    private readonly ICallGateSubscriber<string, string, string, string, bool> _addTransientStrategy =
        pluginInterface.GetIpcSubscriber<string, string, string, string, bool>($"{PluginName}.Presets.AddTransientStrategy");
    private readonly ICallGateSubscriber<string, string, bool> _clearTransientModuleStrategies =
        pluginInterface.GetIpcSubscriber<string, string, bool>($"{PluginName}.Presets.ClearTransientModuleStrategies");

    private bool _soloDutyZoneConfigured;
    private bool _dodgeVariationFailureLogged;
    private bool _enableQuestBattlesOverridden;
    private bool _bossmodRebornDetected;
    private bool _bossmodDetected;
    private bool? _aiToggledByQuesting;

    public bool IsSupported() => IpcInvoke.SafeFunc(() => _getPreset.HasFunction, fallback: false);
    public bool BossModRebornDetected()
    {
        if (EzThrottler.Throttle("BossModRebornDetected", miliseconds: 1000))
        {
            _bossmodRebornDetected = IPCSubscriber.IsInstalled(RebornInternalName);
            _bossmodDetected = IPCSubscriber.IsInstalled(PluginName);
        }
        return _bossmodRebornDetected;
    }

    // BossMod Reborn exposes the same "BossMod.*" IPC as BossMod, only its chat commands differ
    public bool IsReborn => BossModRebornDetected() && !_bossmodDetected;

    // both register the same IPC names, so only one of them can actually serve Questionable
    public bool BothVariantsLoaded => BossModRebornDetected() && _bossmodDetected;

    private string Command => IsReborn ? "/bmr" : "/vbm";
    private string AiCommand => IsReborn ? "/bmrai" : "/vbmai";

    public PresetDefinition AddPreset(EPreset preset) => AddPreset(PresetDefinitions[preset]);
    public PresetDefinition AddPreset(PresetDefinition definition, bool bulk = false)
    {
        if (!bulk)
            ClearObstacleMaps();
        if (_getPreset.InvokeFunc(definition.Name) == null)
            _createPreset.InvokeFunc(definition.Content, true);
        return definition;
    }

    public void AddAllPresets(bool delete = false)
    {
        ClearObstacleMaps();
        foreach (PresetDefinition definition in PresetDefinitions.Values)
        {
            if (delete)
                DeletePreset(definition);
            AddPreset(definition, bulk: true);
        }
    }

    public bool DeletePreset(EPreset preset) => DeletePreset(PresetDefinitions[preset]);

    public bool DeletePreset(PresetDefinition definition) => _deletePreset.InvokeFunc(definition.Name);

    public void SetActivePreset(EPreset preset)
    {
        PresetDefinition definition = AddPreset(preset);
        commandManager.ProcessCommand($"{AiCommand} off");
        ApplyDodgeVariation(definition.Name);
        _setPreset.InvokeFunc(definition.Name);
    }

    // Re-applies the dodge variation settings to whichever Questionable presets BossMod currently has.
    public void ApplyDodgeVariation()
    {
        _dodgeVariationFailureLogged = false;
        foreach (PresetDefinition definition in PresetDefinitions.Values)
        {
            if (IpcInvoke.SafeFunc(() => _getPreset.InvokeFunc(definition.Name) != null, fallback: false))
                ApplyDodgeVariation(definition.Name);
        }
    }

    // BossMod rolls a fresh delay and cushion for every dodge when these tracks are set to Random; transient
    // strategies only live in memory, so they're re-applied every time a preset is activated.
    private void ApplyDodgeVariation(string presetName)
    {
        IpcInvoke.SafeFunc(() => _clearTransientModuleStrategies.InvokeFunc(presetName, NormalMovementModule), fallback: false);

        var general = configuration.General;
        if (!general.BossModDodgeVariation)
            return;

        // BossMod treats a max of 0 as "use the default", so keep it strictly positive
        float delayMax = Math.Clamp(general.BossModDodgeDelayMax, 0.1f, 3f);
        float delayMin = Math.Clamp(general.BossModDodgeDelayMin, 0f, delayMax);
        float cushionMax = Math.Clamp(general.BossModCushionMax, 0.1f, 5f);
        float cushionMin = Math.Clamp(general.BossModCushionMin, 0f, cushionMax);

        bool applied = IpcInvoke.SafeFunc(() =>
            AddTransientStrategy(presetName, "SeparateDodgeDelay", "Enabled") &&
            AddTransientStrategy(presetName, "DodgeDelayMovement", "Random") &&
            AddTransientStrategy(presetName, "ForbiddenZoneCushion", "Random") &&
            AddTransientStrategy(presetName, "RandomDelayMin", delayMin.ToString(CultureInfo.InvariantCulture)) &&
            AddTransientStrategy(presetName, "RandomDelayMax", delayMax.ToString(CultureInfo.InvariantCulture)) &&
            AddTransientStrategy(presetName, "RandomCushionMin", cushionMin.ToString(CultureInfo.InvariantCulture)) &&
            AddTransientStrategy(presetName, "RandomCushionMax", cushionMax.ToString(CultureInfo.InvariantCulture)),
            fallback: false);
        if (applied)
            return;

        // a partial set (e.g. Random cushion without its range) is worse than none
        IpcInvoke.SafeFunc(() => _clearTransientModuleStrategies.InvokeFunc(presetName, NormalMovementModule), fallback: false);
        if (!_dodgeVariationFailureLogged)
        {
            _dodgeVariationFailureLogged = true;
            logger.LogWarning("Could not apply BossMod dodge variation to preset '{Preset}', the installed BossMod probably lacks the NormalMovement Random options", presetName);
        }
    }

    private bool AddTransientStrategy(string presetName, string track, string value) =>
        _addTransientStrategy.InvokeFunc(presetName, NormalMovementModule, track, value);

    public void SetPresetForSoloDuty(EPreset preset)
    {
        UnsetBasicSettings();
        ConfigureZoneForQuestBattle();
        SetActivePreset(preset);
    }

    // i guess we're doing plugin subtweeting now
    public void UnsetBasicSettings()
    {
        if (configuration.Advanced.BMRestoreMovement)
            _configuration.InvokeFunc(["ActionTweaksConfig", "PreventMovingWhileCasting", "false"], false);
    }

    public void LoadPresets()
    {
        ClearActivePresets();
    }

    public void ClearActivePresets()
    {
        string? activePreset = _getActivePreset.InvokeFunc();
        if (activePreset == null)
            return;

        foreach (PresetDefinition definition in PresetDefinitions.Values)
        {
            if (definition.Name.Equals(activePreset, StringComparison.Ordinal))
            {
                _clearPreset.InvokeFunc();
                return;
            }
        }
    }

    public void DisableSoloDutyPreset()
    {
        ReleaseSoloDutyZone();
        ClearActivePresets();
    }

    public void Cleanup()
    {
        commandManager.ProcessCommand($"{AiCommand} off");
        ReleaseSoloDutyZone();
        ClearActivePresets();
    }

    /// <summary>
    ///     Keeps BossMod's AI out of the way while questing outside of duties (it would pick overworld mobs and
    ///     walk towards them instead of following the quest path). Inside a duty instance the AI is enabled again
    ///     as its mechanic dodging is needed there.
    /// </summary>
    public void UpdateAiForQuesting(uint territoryId, bool isFighting = false)
    {
        if (!IsSupported())
            return;

        bool inDuty = territoryData.IsDutyInstance(territoryId);
        if (inDuty || isFighting)
        {
            if (_aiToggledByQuesting == true)
                return;

            logger.LogInformation(isFighting && !inDuty
                ? "Quest combat started, enabling BossMod AI for dodging"
                : "Questing inside a duty instance, enabling BossMod AI");
            ProcessBossModCommand("/vbmai on", "/bmrai on");
            _aiToggledByQuesting = true;
        }
        else
        {
            if (_aiToggledByQuesting == false)
                return;

            logger.LogInformation("Questing outside of duties, disabling BossMod AI");
            ProcessBossModCommand("/vbmai off", "/bmrai off");
            _aiToggledByQuesting = false;
        }
    }

    public void RestoreAiAfterQuesting()
    {
        if (_aiToggledByQuesting != false)
            return;

        logger.LogInformation("Restoring BossMod AI after questing");
        ProcessBossModCommand("/vbmai on", "/bmrai on");
        _aiToggledByQuesting = null;
    }

    /// <summary>
    ///     BossMod (original) uses <c>/vbmai</c>; BossModReborn renamed its commands to <c>/bmrai</c> (and
    ///     <c>/bmr</c>). Sending the wrong one is silently ignored, so the AI would stay on and keep moving the
    ///     player towards enemies while QST is trying to pathfind - Navex then treats that movement as manual user
    ///     input and cancels the quest route.
    /// </summary>
    private void ProcessBossModCommand(string command, string rebornCommand) =>
        commandManager.ProcessCommand(IsReborn ? rebornCommand : command);

    public void ClearObstacleMaps()
    {
        if (IsReborn)
        {
            // BossModReborn has no "/bmr clear-maps" command; clearing the temporary obstacle map is exposed via IPC.
            IpcInvoke.SafeFunc(() => _obstacleMapClearTempMap.InvokeFunc(), fallback: false);
            return;
        }

        commandManager.ProcessCommand("/vbm clear-maps");
    }

    private void ConfigureZoneForQuestBattle()
    {
        if (!_soloDutyZoneConfigured)
        {
            commandManager.ProcessCommand($"{Command} cfg Autorotation ClearPresetOnCombatEnd false");
            _soloDutyZoneConfigured = true;
        }

        bool? enableQuestBattles = TryGetEnableQuestBattles();
        if (enableQuestBattles is not true)
            SetEnableQuestBattles(enabled: true);
        _enableQuestBattlesOverridden = enableQuestBattles == false;
    }

    private void ReleaseSoloDutyZone()
    {
        if (_enableQuestBattlesOverridden)
        {
            SetEnableQuestBattles(enabled: false);
            _enableQuestBattlesOverridden = false;
        }

        _soloDutyZoneConfigured = false;
    }

    private bool? TryGetEnableQuestBattles()
    {
        if (!_configuration.HasFunction)
            return null;

        return IpcInvoke.SafeFunc(() =>
        {
            IReadOnlyList<string> result = _configuration.InvokeFunc(
                ["cfg", "ZoneModuleConfig", "EnableQuestBattles"], false);
            if (result.Count == 0)
                return (bool?)null;

            return bool.TryParse(result[0], out bool value) ? value : null;
        }, fallback: null);
    }

    private void SetEnableQuestBattles(bool enabled) =>
        commandManager.ProcessCommand(enabled
            ? $"{Command} cfg ZoneModuleConfig EnableQuestBattles true"
            : $"{Command} cfg ZoneModuleConfig EnableQuestBattles false");

    public bool IsConfiguredToRunSoloInstance(ElementId questId, SinglePlayerDutyOptions? dutyOptions)
    {
        if (!IsSupported())
            return false;

        if (!configuration.SinglePlayerDuties.RunSoloInstancesWithBossMod)
            return false;

        dutyOptions ??= new();
        if (!territoryData.TryGetContentFinderConditionForSoloInstance(questId, dutyOptions.Index, out TerritoryData.ContentFinderConditionData? cfcData))
            return false;

        if (configuration.SinglePlayerDuties.BlacklistedSinglePlayerDutyCfcIds.Contains(cfcData.ContentFinderConditionId))
            return false;

        if (configuration.SinglePlayerDuties.WhitelistedSinglePlayerDutyCfcIds.Contains(cfcData.ContentFinderConditionId))
            return true;

        return dutyOptions.Enabled;
    }

    public sealed class PresetDefinition(string name, string fileName)
    {
        public string Name { get; } = name;
        public string Content { get; } = LoadPreset(fileName);

        public static string LoadPreset(string name)
        {
            Stream stream =
                typeof(BossModIpc).Assembly.GetManifestResourceStream(
                    $"Questionable.Controller.CombatModules.BossModPreset.{name}") ??
                throw new InvalidOperationException(_LF("Preset {0} was not found", name));
            using StreamReader reader = new(stream);
            return reader.ReadToEnd();
        }
    }
}
