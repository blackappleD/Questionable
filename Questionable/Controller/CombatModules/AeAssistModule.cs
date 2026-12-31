using System.Linq;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Microsoft.Extensions.Logging;
using Questionable.Functions;
using Questionable.Model.Common;

namespace Questionable.Controller.CombatModules;

[RegisterSingleton<ICombatModule, AeAssistModule>(Duplicate = DuplicateStrategy.Append)]
internal sealed class AeAssistModule
(
    ILogger<AeAssistModule> logger,
    ChatFunctions chatFunctions,
    IDalamudPluginInterface pluginInterface,
    Configuration configuration
) : ICombatModule
{
    private const string AeAssist4InternalName = "AEAssist4";
    private const string AeAssistV3InternalName = "AEAssistV3";

    private bool _active;
    private bool _isV4;
    private bool _suppressedForTravel;
    private bool _pausedForItem;
    private bool _targetSelectorDisabledForQuesting;

    public bool CanHandleFight(CombatController.CombatData combatData)
    {
        if (configuration.General.CombatModule != ECombatModule.AeAssist)
            return false;

        // AEAssist 4 (open source, https://github.com/AEAssistDev/AEAssist) is the supported version; AEAssist V3
        // is only kept as a fallback for users that have not migrated yet.
        if (IsLoaded(AeAssist4InternalName))
        {
            _isV4 = true;
            return true;
        }

        if (IsLoaded(AeAssistV3InternalName))
        {
            _isV4 = false;
            return true;
        }

        logger.LogWarning("AE Assist is selected but not loaded");
        return false;
    }

    public bool Start(CombatController.CombatData combatData)
    {
        if (_active)
            return true;

        if (_isV4)
        {
            // "/ae start" makes sure the rotation is enabled (not paused/stopped). Target selection is done by QST
            // itself (CombatController picks the enemies to fight); AE's own target selector is disabled while
            // questing, see DisableTargetSelectorWhileQuesting().
            logger.LogInformation("Starting combat with AE Assist 4");
            chatFunctions.ExecuteCommand("/ae start");
            _active = true;
            return true;
        }

        logger.LogInformation("Starting combat with AE Assist");
        chatFunctions.ExecuteCommand("/aepull on");
        chatFunctions.ExecuteCommand("/aeTargetSelector on");
        chatFunctions.ExecuteCommand("/aeTargetSelector mode6");
        chatFunctions.ExecuteCommand("/aeTargetSelector NoTargetOnly off");
        _active = true;
        return true;
    }

    // Stop() normally leaves AE4 running between fights. An item cast needs a real pause.
    public bool TryPauseForItem()
    {
        if (!_isV4 || !_active)
            return false;

        if (!_pausedForItem)
        {
            chatFunctions.ExecuteCommand("/ae stop");
            _pausedForItem = true;
        }

        return true;
    }

    public void ResumeAfterItem()
    {
        if (!_pausedForItem)
            return;

        _pausedForItem = false;
        if (!_suppressedForTravel)
            chatFunctions.ExecuteCommand("/ae start");
    }

    public bool Stop()
    {
        ResumeAfterItem();
        if (!_active)
            return true;

        if (_isV4)
        {
            // Auto target selection is a persisted user setting in AEAssist 4, and the rotation is shared with all
            // other content, so neither is disabled again once the quest fight is over.
            logger.LogInformation("Stopping combat with AE Assist 4");
            _active = false;
            return true;
        }

        logger.LogInformation("Stopping combat with AE Assist");
        chatFunctions.ExecuteCommand("/aeTargetSelector off");
        chatFunctions.ExecuteCommand("/aepull off");
        _active = false;
        return true;
    }

    public void Update(IGameObject nextTarget)
    {
    }

    public bool CanAttack(IBattleNpc target) => true;

    /// <summary>
    ///     Stops AE Assist's rotation while we're still travelling to the destination in combat - its casts root us
    ///     (stalling the movement) and pull us into fights before we've reached the quest target.
    /// </summary>
    public void SuppressWhileTravelling()
    {
        if (_suppressedForTravel ||
            configuration.General.CombatModule != ECombatModule.AeAssist ||
            !IsLoaded(AeAssist4InternalName))
            return;

        logger.LogInformation("Travelling in combat, stopping AE Assist rotation until we reach the destination");
        chatFunctions.ExecuteCommand("/ae stop");
        _suppressedForTravel = true;
    }

    public void ResumeAfterTravelling()
    {
        if (!_suppressedForTravel)
            return;

        logger.LogInformation("Resuming AE Assist rotation");
        chatFunctions.ExecuteCommand("/ae start");
        _suppressedForTravel = false;
    }

    /// <summary>
    ///     Turns off AE Assist's auto target selection while quest automation is running - QST controls the target
    ///     itself (quest objects / the enemies attacking us), AE's selector would keep switching it around.
    /// </summary>
    public void DisableTargetSelectorWhileQuesting()
    {
        if (_targetSelectorDisabledForQuesting ||
            configuration.General.CombatModule != ECombatModule.AeAssist ||
            !IsLoaded(AeAssist4InternalName))
            return;

        logger.LogInformation("Disabling AE Assist auto target selection while questing");
        chatFunctions.ExecuteCommand("/ae target off");
        _targetSelectorDisabledForQuesting = true;
    }

    public void RestoreTargetSelectorAfterQuesting()
    {
        if (!_targetSelectorDisabledForQuesting)
            return;

        logger.LogInformation("Restoring AE Assist auto target selection");
        chatFunctions.ExecuteCommand("/ae target on");
        _targetSelectorDisabledForQuesting = false;
    }

    private bool IsLoaded(string internalName)
        => pluginInterface.InstalledPlugins.Any(x => x.InternalName == internalName && x.IsLoaded);
}
