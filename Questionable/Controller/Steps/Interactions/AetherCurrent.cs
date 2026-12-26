using Dalamud.Game.ClientState.Objects.Enums;
using Questionable.Controller.Steps.Common;
using Questionable.Model.Questing;
using static Questionable.Utils.LocalizeShortcut;
namespace Questionable.Controller.Steps.Interactions;

internal static class AetherCurrent
{
    internal sealed class Factory
    (
        AetherCurrentData aetherCurrentData,
        GameFunctions gameFunctions,
        IChatGui chatGui) : ITaskFactory
    {
        public IEnumerable<ITask> CreateAllTasks(Quest quest, QuestSequence sequence, QuestStep step)
        {
            if (step.InteractionType != EInteractionType.AttuneAetherCurrent)
                return [];
            if (!step.DataId.HasValue)
                throw new ArgumentNullException(nameof(step.DataId));
            if (!step.AetherCurrentId.HasValue)
                throw new ArgumentNullException(nameof(step.AetherCurrentId));

            if (!aetherCurrentData.IsValidAetherCurrent(step.TerritoryId, step.AetherCurrentId.Value))
            {
                chatGui.PrintError(
                    _LF("Aether current with id {0} is referencing an invalid aether current, will skip attunement", step.AetherCurrentId),
                    CommandHandler.MessageTag, CommandHandler.TagColor);
                return [];
            }

            Attune attune = new(step.DataId.Value, step.AetherCurrentId.Value);
            if (gameFunctions.IsAetherCurrentUnlocked(step.AetherCurrentId.Value))
                return [attune];

            return [new MountStep.UnmountTask(BeforeInteraction: true), attune];
        }
    }

    internal sealed record Attune(uint DataId, uint AetherCurrentId) : ITask
    {
        public bool ShouldRedoOnInterrupt() => true;
        public override string ToString() => $"AttuneAetherCurrent({AetherCurrentId})";
    }

    internal sealed class DoAttune
    (
        GameFunctions gameFunctions,
        ILogger<DoAttune> logger) : TaskExecutor<Attune>
    {
        /// <summary>
        ///     Attuning takes ~5s, so the next attempt is only made after this delay to never interfere with an
        ///     attunement that is still in progress.
        /// </summary>
        private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(6);

        private DateTime _nextAttemptAt = DateTime.MinValue;

        protected override bool Start()
        {
            if (!gameFunctions.IsAetherCurrentUnlocked(Task.AetherCurrentId))
            {
                logger.LogInformation("Attuning to aether current {AetherCurrentId} / {DataId}", Task.AetherCurrentId,
                    Task.DataId);
                TryInteract();
                return true;
            }

            logger.LogInformation("Already attuned to aether current {AetherCurrentId} / {DataId}",
                Task.AetherCurrentId,
                Task.DataId);
            return false;
        }

        public override ETaskResult Update()
        {
            if (gameFunctions.IsAetherCurrentUnlocked(Task.AetherCurrentId))
                return ETaskResult.TaskComplete;

            // The interaction right after arriving can be rejected by the game (e.g. still in motion or the
            // recorded position overshoots), which previously left the step waiting forever because the
            // interaction was only ever triggered once in Start.
            if (DateTime.Now >= _nextAttemptAt)
            {
                logger.LogInformation("Aether current {AetherCurrentId} not attuned yet, trying interaction again",
                    Task.AetherCurrentId);
                TryInteract();
            }

            return ETaskResult.StillRunning;
        }

        public override bool ShouldInterruptOnDamage() => true;

        private void TryInteract()
        {
            ProgressContext =
                InteractionProgressContext.FromActionUseOrDefault(() =>
                    gameFunctions.InteractWith(Task.DataId, ObjectKind.EventObj));
            _nextAttemptAt = DateTime.Now + RetryInterval;
        }
    }
}
