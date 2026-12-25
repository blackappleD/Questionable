using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Questionable.Model.Questing;
namespace Questionable.Controller.Steps.Gathering;

internal static class TurnInDelivery
{
    internal sealed class Factory
    //(QuestController questController)
    : SimpleTaskFactory
    {
        public override ITask? CreateTask(Quest quest, QuestSequence sequence, QuestStep step)
        {
            if (quest.Id is not SatisfactionSupplyNpcId ||
                    sequence.Sequence != 1
                    //|| questController.AutomationType is QuestController.EAutomationType.GatheringOnly
                    )
                return null;

            return new Task();
        }
    }

    internal sealed record Task : ITask
    {
        public override string ToString() => "WeeklyDeliveryTurnIn";
    }

    internal sealed class SatisfactionSupplyTurnIn(IGameGuiAdapter gameGui, ILogger<SatisfactionSupplyTurnIn> logger) : TaskExecutor<Task>
    {
        private ushort? _remainingAllowances;
        private DateTime? _finishedAt;
        private bool _sawMenu;
        private DateTime _lastMenuCloseAttempt;

        protected override bool Start() => true;

        public override unsafe ETaskResult Update()
        {
            if (_finishedAt != null)
                return FinishTurnIn();

            AgentSatisfactionSupply* agentSatisfactionSupply = AgentSatisfactionSupply.Instance();
            if (agentSatisfactionSupply == null || !agentSatisfactionSupply->IsAgentActive())
            {
                if (_remainingAllowances == null)
                    return ETaskResult.StillRunning;
                _finishedAt = DateTime.Now;
                return FinishTurnIn();
            }

            uint addonId = agentSatisfactionSupply->GetAddonId();
            if (addonId == 0)
            {
                if (_remainingAllowances == null)
                    return ETaskResult.StillRunning;
                _finishedAt = DateTime.Now;
                return FinishTurnIn();
            }

            AtkUnitBase* addon = AddonUtils.GetAddonById(addonId);
            if (addon == null || !AddonUtils.IsAddonReady(addon))
                return ETaskResult.StillRunning;

            ushort remainingAllowances = agentSatisfactionSupply->NpcData.RemainingAllowances;
            if (remainingAllowances == 0)
            {
                logger.LogInformation("No remaining weekly allowances");
                addon->FireCallbackInt(0);
                _finishedAt = DateTime.Now;
                return FinishTurnIn();
            }

            if (InventoryManager.Instance()->GetInventoryItemCount(agentSatisfactionSupply->Items[1].Id,
                minCollectability: (short)agentSatisfactionSupply->Items[1].Collectability1) == 0)
            {
                logger.LogInformation("Inventory has no {ItemId}", agentSatisfactionSupply->Items[1].Id);
                addon->FireCallbackInt(0);
                _finishedAt = DateTime.Now;
                return FinishTurnIn();
            }

            // we should at least wait until we have less allowances
            if (_remainingAllowances == remainingAllowances)
                return ETaskResult.StillRunning;

            // try turning it in...
            logger.LogInformation("Attempting turn-in (remaining allowances: {RemainingAllowances})",
                remainingAllowances);
            _remainingAllowances = remainingAllowances;

            AtkValue* pickGatheringItem = stackalloc AtkValue[]
            {
                new() { Type = AtkValueType.Int, Int = 1 },
                new() { Type = AtkValueType.Int, Int = 1 }
            };
            addon->FireCallback(2, pickGatheringItem);
            return ETaskResult.StillRunning;
        }

        // after the trade window closes, the game often pops the NPC SelectString menu back open; close it before completing
        private unsafe ETaskResult FinishTurnIn()
        {
            if (IsLeftoverMenuOpen(out AtkUnitBase* menuAddon))
            {
                _sawMenu = true;
                if (DateTime.Now - _lastMenuCloseAttempt >= TimeSpan.FromSeconds(0.5))
                {
                    _lastMenuCloseAttempt = DateTime.Now;
                    menuAddon->FireCallbackInt(-1);
                }
            }
            else if (_sawMenu)
            {
                return ETaskResult.TaskComplete;
            }

            if (DateTime.Now - _finishedAt!.Value >= TimeSpan.FromSeconds(5))
                return ETaskResult.TaskComplete;

            return ETaskResult.StillRunning;
        }

        private unsafe bool IsLeftoverMenuOpen(out AtkUnitBase* menuAddon)
        {
            foreach (string name in new[] { "SelectString", "CutSceneSelectString", "SelectIconString" })
            {
                if (gameGui.TryGetAddonByName(name, out AtkUnitBase* addon) && addon != null && addon->IsVisible)
                {
                    menuAddon = addon;
                    return true;
                }
            }

            menuAddon = null;
            return false;
        }

        // not even sure if any turn-in npcs are NEAR mobs; but we also need to be on a gathering/crafting job
        public override bool ShouldInterruptOnDamage() => false;
    }
}
