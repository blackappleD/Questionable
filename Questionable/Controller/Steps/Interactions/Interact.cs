using System.Collections.ObjectModel;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using ECommons.ExcelServices;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Questionable.Controller.Steps.Common;
using Questionable.Controller.Steps.Shared;
using Questionable.Model.Common;
using Questionable.Model.Questing;
using ObjectKind = Dalamud.Game.ClientState.Objects.Enums.ObjectKind;

namespace Questionable.Controller.Steps.Interactions;

// TODO: refactor — heavy nesting (22 lines indented ≥6 levels, max indent ~12 levels).
internal static class Interact
{
    internal sealed class Factory(BossModIpc bossModIpc, Configuration configuration, RedoUtil redoUtil) : ITaskFactory
    {
        public IEnumerable<ITask> CreateAllTasks(Quest quest, QuestSequence sequence, QuestStep step)
        {
            if (step.InteractionType is EInteractionType.AcceptQuest or EInteractionType.CompleteQuest
                or EInteractionType.SinglePlayerDuty)
            {
                if (step.InteractionType == EInteractionType.SinglePlayerDuty &&
                    bossModIpc.IsConfiguredToRunSoloInstance(quest.Id, step.SinglePlayerDutyOptions))
                    yield return new SinglePlayerDuty.LeaveParty();

                if (step.InteractionType is EInteractionType.AcceptQuest && sequence.Sequence > 0 && redoUtil.IsRedoActive())
                {
                    // Can't accept other quests during NG+
                    yield break;
                }
                if (step.InteractionType is EInteractionType.CompleteQuest ||
                    (step.InteractionType is EInteractionType.AcceptQuest && quest.GetQuestInfo().CompletesInstantly)) // instant quest
                {
                    yield return new LogQuestCompletion.Task(quest);
                    if (configuration.Advanced.PreventQuestCompletion)
                    {
                        if (configuration.Advanced.AbandonQuestBeforeCompletion)
                            yield return new AbandonQuest.Task(quest);
                        yield break;
                    }
                }

                if (step.Emote != null)
                    yield break;

                if (step.ChatMessage != null)
                    yield break;

                if (step.ItemId != null)
                    yield break;

                if (step.DataId == null)
                    yield break;
            }
            else if (step.InteractionType == EInteractionType.PurchaseItem)
            {
                if (step.DataId == null)
                    yield break;
            }
            else if (step.InteractionType == EInteractionType.UnlockTaxiStand)
            {
                if (!configuration.Advanced.UnlockChocoboTaxiStands)
                    yield break;

                if (step.TaxiStandId == null)
                    yield break;
                var skip = false;
                unsafe
                {
                    skip = PlayerState.Instance()->CurrentLevel < 10 || UIState.Instance()->IsChocoboTaxiStandUnlocked(step.TaxiStandId.Value);
                }
                if (skip)
                    yield break;
            }
            else if (step.InteractionType is not (EInteractionType.Interact or EInteractionType.Snipe))
                yield break;
            if (!step.DataId.HasValue)
                throw new ArgumentNullException(nameof(step.DataId));

            // if we're fast enough, it is possible to get the smalltalk prompt
            if (sequence.Sequence == 0 && sequence.Steps.IndexOf(step) == 0)
                yield return new WaitAtEnd.WaitDelay();

            yield return new MountStep.UnmountTask(BeforeInteraction: true);
            yield return new Task(
                step.DataId.Value,
                quest,
                step.InteractionType,
                step.TargetTerritoryId != null || quest.Id is SatisfactionSupplyNpcId ||
                step.SkipConditions is { StepIf.Never: true } || step.InteractionType == EInteractionType.PurchaseItem || step.DataId == 1052475,
                step.PickUpItemId,
                step.TaxiStandId,
                step.SkipConditions?.StepIf,
                step.CompletionQuestVariablesFlags,
                step.TargetTerritoryId,
                step.Position);
        }
    }

    internal sealed record Task
    (
        uint DataId,
        Quest? Quest,
        EInteractionType InteractionType,
        bool SkipMarkerCheck = false,
        uint? PickUpItemId = null,
        uint? TaxiStandId = null,
        SkipStepConditions? SkipConditions = null,
        List<QuestWorkValue?>? CompletionQuestVariablesFlags = null,
        uint? TargetTerritoryId = null,
        Vector3? Position = null) : ITask
    {
        public List<QuestWorkValue?> CompletionQuestVariablesFlags { get; } = CompletionQuestVariablesFlags ?? [];

        public bool HasCompletionQuestVariablesFlags { get; } =
            Quest != null &&
            CompletionQuestVariablesFlags != null &&
            QuestWorkUtils.HasCompletionFlags(CompletionQuestVariablesFlags);

        public bool ShouldRedoOnInterrupt() => true;

        public override string ToString() => $"Interact{(HasCompletionQuestVariablesFlags ? "*" : "")}({DataId})";
    }

    internal sealed class DoInteract
    (
        GameFunctions gameFunctions,
        CameraFunctions cameraFunctions,
        Configuration configuration,
        IChatGui chatGui,
        ICondition condition,
        IObjectTable objectTable,
        ClassJobUtils classJobUtils,
        QuestController questController,
        IClientState clientState,
        MovementController movementController,
        //DalamudInitializer dalamudInitializer,
        ILogger<DoInteract> logger)
        : TaskExecutor<Task>, IConditionChangeAware
    {
        private DateTime _continueAt = DateTime.MinValue;
        private EInteractionState _interactionState = EInteractionState.None;
        private bool _needsFacing;
        private bool _needsUnmount;
        private bool _reportedGameObjNull;
        private bool _reportedWrongJob;
        private ushort _unequipItem;
        private int _interactionAttempts;
        private DateTime _noTargetSince = DateTime.MinValue;
        private DateTime _nextApproachAt = DateTime.MinValue;

        /// <summary>
        ///     A slight delay when we think an interaction has ended, to make sure that we're processing "Action cancelled"
        ///     prior to the next step (in case we're attacked).
        /// </summary>
        private bool delayedFinalCheck;

        public Quest? Quest => Task.Quest;
        public EInteractionType InteractionType { get; set; }

        public override ETaskResult Update()
        {
            // Zone-transition interactions may enter BetweenAreas without OccupiedInEvent and without a cast, so
            // reaching the target territory itself is proof that the interaction succeeded.
            if (Task.TargetTerritoryId is { } targetTerritoryId && clientState.TerritoryType == targetTerritoryId)
            {
                if (movementController.IsPathfinding || movementController.IsPathRunning)
                    movementController.Stop();
                logger.LogInformation("{Message}", _LF("Reached target territory {0} for interaction {1}", targetTerritoryId, Task.DataId));
                return ETaskResult.TaskComplete;
            }

            // While in combat the game rejects interactions, and forcing the target onto the quest object would
            // leave the target on the NPC while the enemies keep hitting us (and the interaction would be
            // treated as completed without ever happening). Resolve the fight first; the interrupted step is
            // re-queued afterwards and the interaction is retried once we're out of combat.
            // This has to happen before the _continueAt early-out: when the previous step left us in combat (e.g. a
            // mounted dismount in the middle of a fight) we'd otherwise sit here idle for the whole cooldown.
            // An interaction that is already confirmed (dialog opened) is allowed to finish.
            if (condition[ConditionFlag.InCombat] &&
                _interactionState != EInteractionState.InteractionConfirmed)
            {
                // Throttle queue insertion, never the guard against interacting during combat.
                if (!EzThrottler.Throttle("InteractInCombatInterrupt", 1000))
                    return ETaskResult.StillRunning;

                logger.LogInformation("In combat before interacting with {DataId}, resolving combat first", Task.DataId);
                questController.InterruptQueueWithCombat();
                return ETaskResult.StillRunning;
            }

            if (DateTime.Now <= _continueAt)
                return ETaskResult.StillRunning;

            if (_unequipItem != 0)
            {
                logger.LogDebug($"unequipping item {_unequipItem}");
                unsafe
                {
                    InventoryManager* inventoryManager = InventoryManager.Instance();
                    var armoryType = InventoryType.ArmorySoulCrystal;
                    ushort srcSlot = 13;
                    InventoryContainer* armoryContainer = inventoryManager->GetInventoryContainer(armoryType);
                    if (UnequipItem.DoUnequip.TryFindFirstEmptySlot(armoryContainer, out ushort targetSlot))
                    {
                        logger.LogDebug($"Moving {_unequipItem} to {targetSlot} in soul crystal inv");
                        _ = inventoryManager->MoveItemSlot(InventoryType.EquippedItems, srcSlot, armoryType, targetSlot, a6: true);
                        //if (result != 0)
                        //    throw new Exception($"UnequipItem failed to move {_unequipItem} to {targetSlot} in soul crystal inv");
                    }
                    else
                    {
                        logger.LogWarning("Armory container {ArmoryType} is full, cannot unequip item {ItemId}",
                            armoryType, _unequipItem);
                        throw new Exception("Unable to unequip gear - armory chest is full.");
                    }
                }
                _unequipItem = 0;
            }
            if (_needsUnmount)
            {
                if (condition[ConditionFlag.Mounted])
                {
                    gameFunctions.Unmount();
                    _continueAt = DateTime.Now.AddSeconds(1);
                    return ETaskResult.StillRunning;
                }

                _needsUnmount = false;
            }
            else if (Task.PickUpItemId is { } pickUpItemId)
            {
                logger.LogDebug("PickUpItemId {PickUpItemId}", pickUpItemId);
                unsafe
                {
                    InventoryManager* inventoryManager = InventoryManager.Instance();
                    if (inventoryManager->GetInventoryItemCount(pickUpItemId) > 0)
                        return ETaskResult.TaskComplete;
                }
            }
            else if (Task.TaxiStandId is { } taxiStandId)
            {
                logger.LogDebug("TaxiStandId {TaxiStandId}", taxiStandId);
                unsafe
                {
                    UIState* uiState = UIState.Instance();
                    if (uiState->IsChocoboTaxiStandUnlocked(taxiStandId))
                        return ETaskResult.TaskComplete;
                }
            }
            else if (InteractionType == EInteractionType.Gather && condition[ConditionFlag.Gathering])
                return ETaskResult.TaskComplete;
            else if (Quest != null && Task.HasCompletionQuestVariablesFlags)
            {
                QuestProgressInfo? questWork = QuestFunctions.GetQuestProgressInfo(Quest.Id);

                if (questWork != null && QuestWorkUtils.MatchesQuestWork(Task.CompletionQuestVariablesFlags, questWork))
                    return ETaskResult.TaskComplete;
            }
            else if (ProgressContext != null)
            {
                if (ProgressContext.WasInterrupted())
                {
                    // A stuck WasInterrupted() context never clears by itself while we keep returning here, which
                    // previously blocked any further interaction attempts forever.
                    logger.LogInformation("{Message}", _LF("Interaction with {0} was interrupted, will retry", Task.DataId));
                    ProgressContext = null;
                    _interactionState = EInteractionState.None;
                    _continueAt = DateTime.Now.AddSeconds(1);
                    return ETaskResult.StillRunning;
                }

                // started this, realised i don't have a good way to test it. in theory there's a way here to catch
                // 'unable to execute command while x' and recover to retry the interact
                //if (dalamudInitializer.FlagUnableExecuteCommand)
                //{
                //    logger.LogDebug("FlagUnableExecuteCommand");
                //    dalamudInitializer.FlagUnableExecuteCommand = false;
                //    // might just be landing, retry interaction
                //    _interactionState = EInteractionState.None;
                //    _continueAt = DateTime.Now.AddSeconds(1);
                //    return ETaskResult.StillRunning;
                //}

                if (ProgressContext.WasSuccessful() || _interactionState == EInteractionState.InteractionConfirmed)
                {
                    if (delayedFinalCheck)
                        return ETaskResult.TaskComplete;

                    _continueAt = DateTime.Now.AddSeconds(0.2);
                    delayedFinalCheck = true;
                    return ETaskResult.StillRunning;
                }
            }

            // (in-combat check is done at the top of Update, before the cooldown early-out)
            IGameObject? gameObject = gameFunctions.FindObjectByDataId(Task.DataId);
            //if (gameObject == null || !gameObject.IsTargetable || !HasAnyMarker(gameObject))
            if (gameObject == null)
            {
                if (!_reportedGameObjNull)
                {
                    logger.LogDebug("gameObject is null");
                    _reportedGameObjNull = true;
                }

                if (_noTargetSince == DateTime.MinValue)
                    _noTargetSince = DateTime.Now;

                if (DateTime.Now - _noTargetSince > TimeSpan.FromSeconds(30))
                    throw new TaskException(
                        _LF("Game object {0} still not found after 30s in territory {1}",
                            Task.DataId, clientState.TerritoryType));

                TryApproachTarget(null);
                return ETaskResult.StillRunning;
            }

            _reportedGameObjNull = false;

            if (_needsFacing)
            {
                logger.LogInformation("Facing target");
                cameraFunctions.Face(gameObject.Position);
                _continueAt = DateTime.Now.AddSeconds(0.2);
                _needsFacing = false;
                return ETaskResult.StillRunning;
            }

            if (!_reportedWrongJob &&
                objectTable[0] is IPlayerCharacter player &&
                Task.Quest != null &&
                InteractionType == EInteractionType.AcceptQuest)
            {
                var jobGearSets = classJobUtils.GetJobGearSets(combatOnly: false);
                List<Job> acceptableJobs = [.. Task.Quest.Info.ClassJobs.Where(x => jobGearSets.Count == 0 || jobGearSets.Any(v => v.ClassJob.Equals(x)))];
                logger.LogInformation($"{Task.Quest.Id} acceptableJobs: {string.Join(',', acceptableJobs)}");
                if (acceptableJobs.Count == 0)
                    throw new Exception(_LF("_JobGearsetError", Task.Quest.Info.ClassJobs[0].ToFriendlyString(), Task.Quest.Info.Name));

                Job playerJob = (Job)player.ClassJob.Value.RowId;
                // Reference first candidate to determine type of quest
                Job firstItem = acceptableJobs[0];
                Job candidate = firstItem;
                if (!acceptableJobs.Contains(playerJob))
                {
                    if (acceptableJobs.Count > 1)
                    {
                        if (!firstItem.IsCrafter() && !firstItem.IsGatherer())
                        {
                            candidate = configuration.General.CombatJob;
                            if (acceptableJobs.Contains(candidate))
                                acceptableJobs = [.. acceptableJobs.Prepend(candidate)];
                            else
                                logger.LogInformation("Normal quest, but configured job {CombatJob} is not valid for {QuestId}",
                                    candidate, Task.Quest.Id);
                        }
                        if (firstItem.IsCrafter() ||
                            (Task.Quest.Info.AlliedSociety.Equals(EAlliedSociety.Namazu) && configuration.Advanced.NamazuPreferCraft && !firstItem.IsCrafter()))
                        {
                            candidate = configuration.General.CraftingJob;
                            if (acceptableJobs.Contains(candidate))
                                acceptableJobs = [.. acceptableJobs.Prepend(candidate)];
                            else
                                logger.LogInformation("Crafting quest, but configured job {CraftingJob} is not valid for {QuestId}",
                                    candidate, Task.Quest.Id);
                        }
                        else if (firstItem.IsGatherer() ||
                            (Task.Quest.Info.AlliedSociety.Equals(EAlliedSociety.Namazu) && !configuration.Advanced.NamazuPreferCraft && !firstItem.IsGatherer()))
                        {
                            candidate = configuration.General.GatheringJob;
                            if (acceptableJobs.Contains(candidate))
                                acceptableJobs = [.. acceptableJobs.Prepend(candidate)];
                            else
                                logger.LogInformation("Gathering quest, but configured job {GatheringJob} is not valid for {QuestId}",
                                    candidate, Task.Quest.Id);
                        }
                    }
                    if (acceptableJobs.Count == 0)
                        throw new Exception(_LF("_JobGearsetError", firstItem.ToFriendlyString(), Task.Quest.Info.Name));
                    if (ClassJobUtils.ClassToJobStone(candidate) is (Job job, ushort item))
                    {
                        _unequipItem = item;
                        logger.LogInformation("Current job {ClassJob} is not valid for {QuestId}, changing to {AcceptableJob} via {MiddleJob}",
                            playerJob, Task.Quest.Id, candidate, job);
                        candidate = job;
                    }

                    if (!classJobUtils.SwitchClassJob(candidate) && !_reportedWrongJob)
                        throw new Exception(_LF("_JobGearsetError", candidate.ToFriendlyString(), Task.Quest.Info.Name));
                    logger.LogInformation($"Switched from {playerJob} to {candidate}");

                    _continueAt = DateTime.Now.AddSeconds(0.2);
                    return ETaskResult.StillRunning;
                }
            }

            // A class/job quest can only be progressed on the class it was accepted with — otherwise the game
            // blocks with "You cannot continue this quest until the following conditions are met: Required
            // Class/Job: X". Accepting a batch of quests (e.g. the accept-only flow) can leave a different
            // class active, so before interacting to progress/complete an accepted quest, switch back to its
            // accept class if needed. LookupQuestStartJob returns Job.ADV for quests with no such lock.
            // So, even if a user manually interferes this allows us to resume questing with the correct class type :)
            if (!_reportedWrongJob && Task.Quest != null &&
                InteractionType is EInteractionType.CompleteQuest or EInteractionType.Interact &&
                objectTable[0] is IPlayerCharacter completionPlayer &&
                configuration.General.SameJobThroughoutQuest)
            {
                Job requiredJob = classJobUtils.LookupQuestStartJob(Task.Quest.Id);
                if (requiredJob != Job.ADV && (Job)completionPlayer.ClassJob.Value.RowId != requiredJob)
                {
                    logger.LogInformation("Quest {QuestId} should be continued as {RequiredJob}, switching from {CurrentJob}",
                        Task.Quest.Id, requiredJob, (Job)completionPlayer.ClassJob.Value.RowId);
                    if (!classJobUtils.SwitchClassJob(requiredJob))
                    {
                        chatGui.PrintError(_LF(
                            "Quest {0} should be continued as {1}, but you do not have a gearset for that job.",
                            Task.Quest.Info.Name, requiredJob));
                        _reportedWrongJob = true;
                    }

                    _continueAt = DateTime.Now.AddSeconds(0.2);
                    return ETaskResult.StillRunning;
                }
            }

            bool isTargetable = gameObject.IsTargetable;
            bool hasAnyMarker = HasAnyMarker(gameObject);
            if (!isTargetable || !hasAnyMarker)
            {
                if (_noTargetSince == DateTime.MinValue)
                    _noTargetSince = DateTime.Now;

                if (DateTime.Now - _noTargetSince > TimeSpan.FromSeconds(30))
                    throw new TaskException(
                        _LF("Object {0} not targetable for 30s (isTargetable={1}, hasAnyMarker={2}, distance={3:F1})",
                            Task.DataId, isTargetable, hasAnyMarker,
                            Vector3.Distance(objectTable[0]?.Position ?? gameObject.Position, gameObject.Position)));

                if (!isTargetable)
                    TryApproachTarget(gameObject);

                if (EzThrottler.Throttle("skipTarget", miliseconds: 1000))
                    logger.LogDebug($"IsTargetable: {isTargetable} / HasAnyMarker: {hasAnyMarker}");
                return ETaskResult.StillRunning;
            }

            if (movementController.IsPathfinding || movementController.IsPathRunning)
                return ETaskResult.StillRunning;

            _noTargetSince = DateTime.MinValue;
            TriggerInteraction(gameObject);
            return ETaskResult.StillRunning;
        }

        public void OnConditionChange(ConditionFlag flag, bool value)
        {
            if (ProgressContext != null && (ProgressContext.WasInterrupted() || ProgressContext.WasSuccessful()))
                return;

            logger.LogDebug("Condition change: {Flag} = {Value}", flag, value);
            if (_interactionState == EInteractionState.InteractionTriggered &&
                flag is ConditionFlag.OccupiedInQuestEvent or ConditionFlag.OccupiedInEvent &&
                value)
            {
                logger.LogInformation("Interaction was most likely triggered");
                _interactionState = EInteractionState.InteractionConfirmed;
            }
        }

        public override bool ShouldInterruptOnDamage() => true;

        protected override bool Start()
        {
            InteractionType = Task.InteractionType;
            _interactionState = EInteractionState.None;
            ProgressContext = null;
            _interactionAttempts = 0;
            _noTargetSince = DateTime.MinValue;
            _nextApproachAt = DateTime.MinValue;
            _needsFacing = true;

            IGameObject? gameObject = gameFunctions.FindObjectByDataId(Task.DataId);
            if (gameObject == null)
            {
                // Returning false here skips the task permanently in MiniTaskController, leaving any following
                // WaitForTerritory hanging because nobody clicked the door. Keep the task and approach in Update.
                logger.LogWarning("{Message}", _LF("No game object with dataId {0} yet at start, will approach in Update", Task.DataId));
                if (condition[ConditionFlag.Mounted])
                    _needsUnmount = true;
                return true;
            }

            if (!gameObject.IsTargetable && Task.SkipConditions is { Never: false, NotTargetable: true })
            {
                logger.LogInformation("Not interacting with {DataId} because it is not targetable (but skippable)",
                    Task.DataId);
                return false;
            }

            // Doors and zone-transition objects reject interactions while mounted (and don't auto-dismount like NPCs).
            if (condition[ConditionFlag.Mounted] &&
                (Task.TargetTerritoryId != null || gameObject.ObjectKind == ObjectKind.EventObj || !gameObject.IsTargetable) &&
                gameObject.ObjectKind != ObjectKind.GatheringPoint)
            {
                logger.LogInformation("Preparing interaction for {DataId} by unmounting", Task.DataId);
                _needsUnmount = true;
                return true;
            }

            return true;
        }

        private void TryApproachTarget(IGameObject? gameObject)
        {
            if (DateTime.Now < _nextApproachAt || movementController.IsPathfinding || movementController.IsPathRunning)
                return;

            Vector3? targetPos = gameObject?.Position ?? Task.Position;
            if (targetPos == null)
                return;

            float stopDistance = gameObject?.ObjectKind == ObjectKind.EventNpc ? 2.5f : 1.5f;
            logger.LogInformation("{Message}", _LF("Approaching {0} to get into interaction range", Task.DataId));
            movementController.NavigateTo(EMovementType.Quest, Task.DataId, targetPos.Value,
                new MovementController.NavigationOptions { StopDistance = stopDistance, Fly = false });
            _nextApproachAt = DateTime.Now.AddSeconds(6);
        }

        private void TriggerInteraction(IGameObject gameObject)
        {
            if (_interactionAttempts >= 20)
                throw new TaskException(
                    _LF("Interaction with {0} did not take effect after {1} attempts (mounted={2}, territory={3}, position={4})",
                        Task.DataId, _interactionAttempts, condition[ConditionFlag.Mounted],
                        clientState.TerritoryType, objectTable[0]?.Position.ToString() ?? "-"));

            if (condition[ConditionFlag.Mounted] && gameObject.ObjectKind == ObjectKind.EventObj)
            {
                _needsUnmount = true;
                _continueAt = DateTime.Now.AddSeconds(1);
                return;
            }

            _interactionAttempts++;
            ProgressContext =
                InteractionProgressContext.FromActionUseOrDefault(() =>
                {
                    if (gameFunctions.InteractWith(gameObject))
                        _interactionState = EInteractionState.InteractionTriggered;
                    else
                        _interactionState = EInteractionState.None;
                    return _interactionState != EInteractionState.None;
                });
            _continueAt = DateTime.Now.AddSeconds(2);
        }

        private unsafe bool HasAnyMarker(IGameObject gameObject)
        {
            if (Task.SkipMarkerCheck || gameObject.ObjectKind != ObjectKind.EventNpc)
                return true;

            GameObject* gameObjectStruct = (GameObject*)gameObject.Address;
            return gameObjectStruct->NamePlateIconId != 0;
        }

        private enum EInteractionState
        {
            None,
            InteractionTriggered,
            InteractionConfirmed
        }
    }
}
