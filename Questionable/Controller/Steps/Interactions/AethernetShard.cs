using Questionable.Controller.Steps.Common;
using Questionable.Model.Common;
using Questionable.Model.Questing;
using ObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;

namespace Questionable.Controller.Steps.Interactions;

internal static class AethernetShard
{
    internal sealed class Factory(AetheryteFunctions aetheryteFunctions) : ITaskFactory
    {
        public IEnumerable<ITask> CreateAllTasks(Quest quest, QuestSequence sequence, QuestStep step)
        {
            if (step.InteractionType != EInteractionType.AttuneAethernetShard)
                return [];
            if (!step.AethernetShard.HasValue)
                throw new ArgumentNullException(nameof(step.AethernetShard));

            Attune attune = new(step.AethernetShard.Value);
            if (aetheryteFunctions.IsAetheryteUnlocked(step.AethernetShard.Value))
                return [attune];

            return [new MountStep.UnmountTask(BeforeInteraction: true), attune];
        }
    }

    internal sealed record Attune(EAetheryteLocation AetheryteLocation) : ITask
    {
        public bool ShouldRedoOnInterrupt() => true;
        public override string ToString() => $"AttuneAethernetShard({AetheryteLocation})";
    }

    internal sealed class DoAttune
    (
        AetheryteFunctions aetheryteFunctions,
        GameFunctions gameFunctions,
        ILogger<DoAttune> logger) : TaskExecutor<Attune>
    {
        private DateTime _retryAt;

        protected override bool Start()
        {
            if (!aetheryteFunctions.IsAetheryteUnlocked(Task.AetheryteLocation))
            {
                logger.LogInformation("Attuning to aethernet shard {AethernetShard}", Task.AetheryteLocation);
                TriggerAttune();
                return true;
            }

            logger.LogInformation("Already attuned to aethernet shard {AethernetShard}", Task.AetheryteLocation);
            return false;
        }

        public override ETaskResult Update()
        {
            if (aetheryteFunctions.IsAetheryteUnlocked(Task.AetheryteLocation))
                return ETaskResult.TaskComplete;

            // the interaction can be rejected by the game (e.g. "unable to execute command while casting")
            if (DateTime.Now >= _retryAt)
            {
                logger.LogInformation("Still not attuned to aethernet shard {AethernetShard}, retrying", Task.AetheryteLocation);
                TriggerAttune();
            }

            return ETaskResult.StillRunning;
        }

        private void TriggerAttune()
        {
            ProgressContext = InteractionProgressContext.FromActionUseOrDefault(() =>
                gameFunctions.InteractWith((uint)Task.AetheryteLocation, ObjectKind.Aetheryte));
            _retryAt = DateTime.Now.AddSeconds(5);
        }

        public override bool ShouldInterruptOnDamage() => true;
    }
}
