// Authored with LLM assistance, changes must be reviewed and owned by a human.
// Initial version reviewed and owned by @blackappleD
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Questionable.Controller.Steps.Movement;
using Questionable.Controller.Steps.Shared;
using Questionable.Model.Common;
using Questionable.Model.Questing;
using AethernetShortcut = Questionable.Controller.Steps.Shared.AethernetShortcut;
namespace Questionable.Controller.Steps.Common;

/// <summary>
///     Repairs gear between quest steps once its condition drops to the configured threshold: first with
///     Dark Matter, then (depending on the repair mode) at the Grand Company mender or a custom repair NPC.
///     The step is retried afterwards so its tasks are rebuilt from wherever the repair left the character.
/// </summary>
internal static class Repair
{
    // A failed repair tends to fail the same way straight after (no Dark Matter, no gil), so it rests first.
    private static readonly TimeSpan RetryCooldown = TimeSpan.FromMinutes(10);
    private const float MenderStopDistance = 3f;
    private static DateTime _nextAttemptAt = DateTime.MinValue;

    internal static void ResetCooldown() => _nextAttemptAt = DateTime.MinValue;

    internal static List<ITask> CreateTasks(Configuration configuration, RepairController repairController, ICondition condition,
        IChatGui chatGui, ILogger logger)
    {
        if (!configuration.General.AutoRepair || DateTime.Now < _nextAttemptAt)
            return [];

        if (condition[ConditionFlag.BoundByDuty] || condition[ConditionFlag.BoundByDuty56] ||
            condition[ConditionFlag.BoundByDuty95] || condition[ConditionFlag.InCombat])
            return [];

        if (!repairController.NeedsRepair())
            return [];

        _nextAttemptAt = DateTime.Now + RetryCooldown;
        float lowest = RepairController.LowestEquippedConditionPercent();
        logger.LogInformation("Gear condition {Condition:F1}% is at or below {Threshold}%, repairing ({Mode})",
            lowest, configuration.General.AutoRepairThresholdPercent, configuration.General.RepairMode);
        chatGui.Print(_LF("Repairing gear (lowest condition {0}%).", (int)lowest), CommandHandler.MessageTag, CommandHandler.TagColor);

        List<ITask> tasks = [];
        if (configuration.General.RepairMode != Configuration.ERepairMode.NpcOnly && repairController.HasDarkMatterForAllEquipped())
        {
            tasks.Add(new MountStep.UnmountTask());
            tasks.Add(new SelfRepairTask());
        }
        else if (configuration.General.RepairMode != Configuration.ERepairMode.NpcOnly)
            logger.LogInformation("Skipping self-repair, missing the Dark Matter grade some equipped piece needs");

        if (configuration.General.RepairMode != Configuration.ERepairMode.SelfOnly)
            tasks.Add(new PlanNpcRepairTask());

        tasks.Add(new ResumeStepTask());
        return tasks;
    }

    internal sealed record SelfRepairTask : ITask
    {
        public override string ToString() => "SelfRepair";
    }

    internal sealed class SelfRepairExecutor(
        RepairController repairController,
        GameFunctions gameFunctions,
        ICondition condition,
        ILogger<SelfRepairExecutor> logger) : TaskExecutor<SelfRepairTask>, ITaskExecutor.IStoppableTaskExecutor
    {
        private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(30);
        private DateTime _giveUpAt;
        private bool _started;

        protected override bool Start()
        {
            if (!repairController.NeedsRepair())
                return false;

            _giveUpAt = DateTime.Now + GiveUpAfter;
            return true;
        }

        public override ETaskResult Update()
        {
            if (!_started)
            {
                if (DateTime.Now > _giveUpAt)
                {
                    logger.LogWarning("Self-repair: the character never became free to repair");
                    return ETaskResult.TaskComplete;
                }

                if (condition[ConditionFlag.Mounted] || condition[ConditionFlag.InCombat] || gameFunctions.IsOccupied())
                    return ETaskResult.StillRunning;

                repairController.BeginSelfRepair();
                _started = true;
                return ETaskResult.StillRunning;
            }

            return repairController.IsBusy ? ETaskResult.StillRunning : ETaskResult.TaskComplete;
        }

        public void StopNow() => repairController.Cancel();

        public override bool ShouldInterruptOnDamage() => false;
    }

    /// <summary>
    ///     Decides on the mender only once self-repair is over, so a successful self-repair skips the trip.
    /// </summary>
    internal sealed record PlanNpcRepairTask : ITask
    {
        public override string ToString() => "PlanNpcRepair";
    }

    internal sealed class PlanNpcRepairExecutor(
        RepairController repairController,
        AetheryteData aetheryteData,
        IClientState clientState,
        IChatGui chatGui,
        ILogger<PlanNpcRepairExecutor> logger) : TaskExecutor<PlanNpcRepairTask>, ITaskExecutor.IExtraTaskCreator
    {
        // City sub-zones without an aetheryte of their own, reached through the main city aetheryte's aethernet.
        private static readonly Dictionary<uint, (EAetheryteLocation From, EAetheryteLocation To)> CityRoutes = new()
        {
            { 128, (EAetheryteLocation.Limsa, EAetheryteLocation.LimsaAftcastle) },
            { 131, (EAetheryteLocation.Uldah, EAetheryteLocation.UldahGoldsmith) },
            { 133, (EAetheryteLocation.Gridania, EAetheryteLocation.GridaniaAmphitheatre) },
            { 419, (EAetheryteLocation.Ishgard, EAetheryteLocation.IshgardLastVigil) },
        };

        private List<ITask> _tasks = [];

        protected override bool Start()
        {
            if (!repairController.NeedsRepair())
                return false;

            if (repairController.ResolveMender() is not { } mender)
            {
                logger.LogWarning("NPC repair needs a Grand Company or a custom repair NPC");
                chatGui.PrintError(_L("NPC repair needs a Grand Company or a custom repair NPC."),
                    CommandHandler.MessageTag, CommandHandler.TagColor);
                return false;
            }

            QuestStep step = new(EInteractionType.Interact, mender.DataId, mender.Position, mender.TerritoryId)
            {
                StopDistance = MenderStopDistance
            };

            List<ITask> tasks = [];
            if (aetheryteData.NearestAetheryteTo(mender.TerritoryId, mender.Position) is { } aetheryte)
                tasks.Add(new AetheryteShortcut.Task(step, null, aetheryte, mender.TerritoryId));
            else if (CityRoutes.TryGetValue(mender.TerritoryId, out var route) &&
                     AetheryteFunctions.IsAetheryteUnlocked((uint)route.From, out _))
            {
                step.AethernetShortcut = new Questionable.Model.Common.AethernetShortcut { From = route.From, To = route.To };
                tasks.Add(new AetheryteShortcut.Task(step, null, route.From, aetheryteData.TerritoryIds[route.From]));
                tasks.Add(new WaitNavmesh.Task());
                tasks.Add(new AethernetShortcut.Task(route.From, route.To, new SkipAetheryteCondition { InSameTerritory = true }));
            }
            else if (clientState.TerritoryType != mender.TerritoryId)
            {
                logger.LogWarning("No unlocked aetheryte leads to {Mender} in {Territory}", mender.Name, mender.TerritoryId);
                chatGui.PrintError(_LF("Can't find a way to the repair NPC {0}.", mender.Name),
                    CommandHandler.MessageTag, CommandHandler.TagColor);
                return false;
            }

            tasks.Add(new WaitNavmesh.Task());
            tasks.Add(new MoveTask(mender.TerritoryId, mender.Position, StopDistance: MenderStopDistance, DataId: mender.DataId));
            tasks.Add(new MountStep.UnmountTask());
            tasks.Add(new NpcRepairTask(mender));
            _tasks = tasks;

            logger.LogInformation("Heading to {Mender} in {Territory} for repairs", mender.Name, mender.TerritoryId);
            return true;
        }

        public override ETaskResult Update() => ETaskResult.CreateNewTasks;

        public IEnumerable<ITask> CreateExtraTasks() => _tasks;

        public override bool ShouldInterruptOnDamage() => false;
    }

    internal sealed record NpcRepairTask(RepairController.Mender Mender) : ITask
    {
        public override string ToString() => $"NpcRepair({Mender.Name})";
    }

    internal sealed class NpcRepairExecutor(
        RepairController repairController,
        GameFunctions gameFunctions,
        ILogger<NpcRepairExecutor> logger) : TaskExecutor<NpcRepairTask>, ITaskExecutor.IStoppableTaskExecutor
    {
        private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan InteractInterval = TimeSpan.FromSeconds(1);
        private DateTime _giveUpAt;
        private DateTime _nextInteractAt;
        private bool _started;

        protected override bool Start()
        {
            if (!repairController.NeedsRepair())
                return false;

            _giveUpAt = DateTime.Now + GiveUpAfter;
            return true;
        }

        public override ETaskResult Update()
        {
            if (_started)
                return repairController.IsBusy ? ETaskResult.StillRunning : ETaskResult.TaskComplete;

            if (DateTime.Now > _giveUpAt)
            {
                logger.LogWarning("NPC repair: could not interact with {Mender} ({DataId})", Task.Mender.Name, Task.Mender.DataId);
                return ETaskResult.TaskComplete;
            }

            if (DateTime.Now < _nextInteractAt)
                return ETaskResult.StillRunning;

            _nextInteractAt = DateTime.Now + InteractInterval;
            IGameObject? npc = gameFunctions.FindObjectByDataId(Task.Mender.DataId);
            if (npc == null || !gameFunctions.InteractWith(npc))
                return ETaskResult.StillRunning;

            repairController.BeginNpcRepair();
            _started = true;
            return ETaskResult.StillRunning;
        }

        public void StopNow() => repairController.Cancel();

        public override bool ShouldInterruptOnDamage() => false;
    }

    internal sealed record ResumeStepTask : ITask
    {
        public override string ToString() => "ResumeAfterRepair";
    }

    internal sealed class ResumeStepExecutor(
        RepairController repairController,
        IChatGui chatGui) : TaskExecutor<ResumeStepTask>
    {
        protected override bool Start() => true;

        public override ETaskResult Update()
        {
            float lowest = RepairController.LowestEquippedConditionPercent();
            if (repairController.NeedsRepair())
                chatGui.PrintError(_LF("Repair failed, lowest condition is {0}%. Trying again in 10 minutes.", (int)lowest),
                    CommandHandler.MessageTag, CommandHandler.TagColor);
            else
                chatGui.Print(_LF("Repair done, lowest condition is {0}%.", (int)lowest), CommandHandler.MessageTag, CommandHandler.TagColor);

            return ETaskResult.RetryStep;
        }

        public override bool ShouldInterruptOnDamage() => false;
    }
}
