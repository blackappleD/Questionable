using Dalamud.Game.ClientState.Objects.Enums;
using Questionable.Controller.Steps.Common;
using Questionable.Controller.Steps.Shared;
using Questionable.Model.Common;
using Questionable.Model.Questing;
namespace Questionable.Controller.Steps.Interactions;

internal static class Aetheryte
{
    internal sealed class Factory(AetheryteFunctions aetheryteFunctions) : ITaskFactory
    {
        public IEnumerable<ITask> CreateAllTasks(Quest quest, QuestSequence sequence, QuestStep step)
        {
            if (step.InteractionType != EInteractionType.AttuneAetheryte)
                return [];
            if (!step.Aetheryte.HasValue)
                throw new ArgumentNullException(nameof(step.Aetheryte));
            if (aetheryteFunctions.IsAetheryteUnlocked(step.Aetheryte.Value))
                return [];

            return [new MountStep.UnmountTask(BeforeInteraction: true), new Attune(step.Aetheryte.Value, step.SkipConditions?.StepIf)];
        }
    }

    internal sealed record Attune(EAetheryteLocation AetheryteLocation, SkipStepConditions? SkipStepConditions) : ITask
    {
        public bool ShouldRedoOnInterrupt() => true;
        public override string ToString() => $"AttuneAetheryte({AetheryteLocation})";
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
            if (!aetheryteFunctions.IsAetheryteUnlocked(Task.AetheryteLocation) || (Task.SkipStepConditions != null && Task.SkipStepConditions.Never))
            {
                logger.LogInformation("Attuning to aetheryte {Aetheryte}", Task.AetheryteLocation);
                TriggerAttune();
                return true;
            }

            logger.LogInformation("Already attuned to aetheryte {Aetheryte}", Task.AetheryteLocation);
            return false;
        }

        public override ETaskResult Update()
        {
            if (aetheryteFunctions.IsAetheryteUnlocked(Task.AetheryteLocation))
                return ETaskResult.TaskComplete;

            // the interaction can be rejected by the game (e.g. "unable to execute command while casting")
            if (DateTime.Now >= _retryAt)
            {
                logger.LogInformation("Still not attuned to aetheryte {Aetheryte}, retrying", Task.AetheryteLocation);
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
