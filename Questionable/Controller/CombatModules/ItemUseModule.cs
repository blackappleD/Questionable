using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Questionable.Model.Common;
using Questionable.Model.Questing;
namespace Questionable.Controller.CombatModules;

[RegisterSingleton<ICombatModule, ItemUseModule>(Duplicate = DuplicateStrategy.Append)]
internal sealed class ItemUseModule(
    IServiceProvider serviceProvider,
    ICondition condition,
    IObjectTable objectTable,
    ITargetManager targetManager,
    MovementController movementController,
    ILogger<ItemUseModule> logger) : ICombatModule
{
    private InteractionProgressContext? _itemAction;
    private CombatController.CombatData? _combatData;
    private DateTime _continueAt;

    private ICombatModule? _delegate;
    private bool _isDoingRotation;

    public WeakenedTargetItems? WeakenedTargets { get; private set; }

    public bool CanHandleFight(CombatController.CombatData combatData)
    {
        if (combatData.CombatItemUse == null)
            return false;

        _delegate = serviceProvider.GetRequiredService<IEnumerable<ICombatModule>>()
            .FirstOrDefault(x => x is not ItemUseModule && x.CanHandleFight(combatData));
        logger.LogInformation("ItemUse delegate: {Delegate}", _delegate?.GetType().Name);
        return _delegate != null;
    }

    public bool Start(CombatController.CombatData combatData)
    {
        if (_delegate!.Start(combatData))
        {
            _combatData = combatData;
            WeakenedTargets = WeakenedTargetItems.ForStep(combatData.ElementId, combatData.CombatItemUse,
                combatData.KillEnemyDataIds);
            _isDoingRotation = true;
            _continueAt = DateTime.Now;
            return true;
        }

        return false;
    }

    public bool Stop()
    {
        if (WeakenedTargets is { IsUsingItem: true } state)
            FinishItemUse(state);

        if (_isDoingRotation)
            _delegate!.Stop();

        _isDoingRotation = false;
        _combatData = null;
        _delegate = null;
        WeakenedTargets = null;
        _itemAction = null;
        _continueAt = DateTime.Now;

        return true;
    }

    public void Update(IGameObject nextTarget)
    {
        if (_delegate == null)
            return;

        if (_continueAt > DateTime.Now)
            return;

        if (_combatData?.CombatItemUse == null)
        {
            _delegate.Update(nextTarget);
            return;
        }

        if (WeakenedTargets != null)
        {
            TrackTarget(nextTarget);
            _delegate.Update(nextTarget);
            return;
        }

        if (IsItemTarget(_combatData, nextTarget))
        {
            if (nextTarget.Position.DistanceTo_XZ(Svc.Objects[0]!.Position) > 3f)
            {
                logger.LogInformation("Too far from target, moving closer");
                movementController.NavigateTo(EMovementType.Combat, nextTarget.BaseId, nextTarget.Position, new() { StopDistance = 3f });
                EnsureRotationRunning();
                _continueAt = DateTime.Now.AddSeconds(1);
                return;
            }
            if (_isDoingRotation)
            {
                unsafe
                {
                    InventoryManager* inventoryManager = InventoryManager.Instance();
                    if (inventoryManager->GetInventoryItemCount(_combatData.CombatItemUse.ItemId) == 0)
                    {
                        _isDoingRotation = false;
                        _delegate.Stop();
                        return;
                    }
                }

                if (ShouldUseItem(nextTarget))
                {
                    _isDoingRotation = false;
                    _delegate.Stop();
                    unsafe
                    {
                        logger.LogInformation("Using item {ItemId}", _combatData.CombatItemUse.ItemId);
                        AgentInventoryContext.Instance()->UseItem(_combatData.CombatItemUse.ItemId);
                    }

                    _continueAt = DateTime.Now.AddSeconds(2);
                }
                else
                    _delegate.Update(nextTarget);
            }
            else if (condition[ConditionFlag.Casting])
            {
                // do nothing
                DateTime alternativeContinueAt = DateTime.Now.AddSeconds(0.5);
                if (alternativeContinueAt > _continueAt)
                    _continueAt = alternativeContinueAt;
            }
            else
            {
                _isDoingRotation = true;
                _delegate.Start(_combatData);
            }
        }
        else if (_isDoingRotation)
            _delegate.Update(nextTarget);
    }

    public void TrackTarget(IGameObject target)
    {
        if (WeakenedTargets != null && _combatData != null)
            WeakenedTargets.Track(IsItemTarget(_combatData, target) ? target.GameObjectId : null);
    }

    private static bool IsItemTarget(CombatController.CombatData data, IGameObject target) =>
        data.KillEnemyDataIds.Contains(target.BaseId) ||
        data.ComplexCombatDatas.Any(x => x.DataId == target.BaseId &&
            (x.NameId == null || (target is ICharacter character && x.NameId == character.NameId)));

    public unsafe bool TryUseOnWeakenedTarget()
    {
        if (WeakenedTargets is not { TargetId: { } id } state ||
            _combatData?.CombatItemUse is not { } item || _delegate == null)
            return false;

        if (objectTable.SearchById(id) is not IBattleNpc { IsDead: false } target ||
            !IsItemTarget(_combatData, target) || objectTable.LocalPlayer is not { } player)
        {
            ReleaseTarget(state);
            return false;
        }

        DateTime now = DateTime.UtcNow;
        if (state.AwaitingResult)
        {
            if (state.Confirm(ReadProgress(_combatData, target, state), ItemActionConfirmed()))
            {
                logger.LogInformation("{Message}", _LF("Item {0} confirmed on {1:X8}",
                    item.ItemId, id));
                ReleaseTarget(state);
                return false;
            }

            if (!state.CanAttempt(now) || condition[ConditionFlag.Casting])
                return true;
        }

        bool incapacitated = (((BattleChara*)target.Address)->ActorControlFlags & 0x40) != 0;
        if (!target.IsTargetable || !state.IsReady(item, target.CurrentHp, target.MaxHp, incapacitated))
        {
            if (state.IsUsingItem)
                ReleaseTarget(state);
            return false;
        }

        if (!state.IsUsingItem)
        {
            logger.LogInformation("{Message}", _LF("Pausing for item {0} on {1:X8} ({2}/{3}, {4})",
                item.ItemId, id, target.CurrentHp, target.MaxHp, item.Condition));
            state.Begin(now);
            if (_delegate is not AeAssistModule ae || !ae.TryPauseForItem())
            {
                _delegate.Stop();
                _isDoingRotation = false;
            }

            StopItemMovement();
        }

        UIState* ui = UIState.Instance();
        if (ui != null && ui->WeaponState.AutoAttackState.IsAutoAttacking && AutoAttackState.MemberFunctionPointers.Set != null)
            ui->WeaponState.AutoAttackState.Set(false);

        if (condition[ConditionFlag.Casting] || !state.CanAttempt(now))
            return true;

        float distance = player.Position.DistanceTo_XZ(target.Position);
        if (state.TimedOut(now))
        {
            if (targetManager.Target?.GameObjectId == id)
                targetManager.Target = null;
            throw new TaskException(_LF("Item {0} not confirmed on {1} ({2:X8}) after {3} attempts, distance {4:F1}.",
                item.ItemId, target.Name, id, state.Attempts, distance));
        }

        // Measure from the hitbox edge: the centre of a large NPC may be unreachable.
        float range = target.HitboxRadius + 3f;
        if (distance > range)
        {
            if (!movementController.IsPathfinding && !movementController.IsPathRunning)
                movementController.NavigateTo(EMovementType.Combat, target.BaseId, target.Position,
                    new() { StopDistance = range - 0.5f });
            return true;
        }

        StopItemMovement();
        if (ActionManager.Instance()->AnimationLock > 0)
            return true;

        // Re-select and submit in the SAME frame. Waiting for a stable target can starve this branch.
        if (targetManager.Target?.GameObjectId != id)
            targetManager.Target = target;
        WeakenedTargetItems.Progress before = ReadProgress(_combatData, target, state);
        if (before.Items == 0)
        {
            if (targetManager.Target?.GameObjectId == id)
                targetManager.Target = null;
            throw new TaskException(_LF("Missing quest item {0} for {1}.", item.ItemId, target.Name));
        }

        bool selected = targetManager.Target?.GameObjectId == id;
        bool accepted = false;
        _itemAction = InteractionProgressContext.FromActionUse(() =>
        {
            // Never send a context-menu item to a different target. If the selection did
            // not stick, use the event-item action with the original spawn ID explicitly.
            accepted = selected
                ? AgentInventoryContext.Instance()->UseItem(item.ItemId) is 0 or 1
                : ActionManager.Instance()->UseAction(ActionType.EventItem, item.ItemId, id);
            return accepted;
        });
        state.RecordAttempt(now, before, accepted);
        logger.LogInformation("{Message}", _LF("Using item {0} on {1:X8}, attempt {2}, selected={3}, accepted={4}",
            item.ItemId, id, state.Attempts, selected, accepted));
        return true;
    }

    private unsafe bool ItemActionConfirmed()
    {
        if (_itemAction == null)
            return false;

        // A cast may start and finish while QuestController is occupied. Instant items
        // have no elapsed cast time, but their own sequence must still be acknowledged.
        ActionManager* actions = ActionManager.Instance();
        return _itemAction.WasSuccessful() ||
               (actions->CastTimeTotal == 0 && actions->LastUsedActionSequence == _itemAction.CurrentSequence &&
                actions->LastHandledActionSequence == _itemAction.CurrentSequence);
    }

    private static unsafe WeakenedTargetItems.Progress ReadProgress(CombatController.CombatData data,
        IBattleNpc target, WeakenedTargetItems state)
    {
        InventoryManager* inventory = InventoryManager.Instance();
        uint? reward = state.ResultItemId ?? data.ComplexCombatDatas.FirstOrDefault(x =>
            x.DataId == target.BaseId && (x.NameId == null || x.NameId == target.NameId))?.RewardItemId;
        QuestProgressInfo? work = data.ElementId != null ? QuestFunctions.GetQuestProgressInfo(data.ElementId) : null;
        return new(inventory->GetInventoryItemCount(data.CombatItemUse!.ItemId),
            reward.HasValue ? inventory->GetInventoryItemCount(reward.Value) : 0,
            work?.Sequence, work?.Variables ?? []);
    }

    private void StopItemMovement()
    {
        if (movementController.Destination?.MovementType == EMovementType.Combat)
            movementController.Stop();
    }

    private void FinishItemUse(WeakenedTargetItems state)
    {
        StopItemMovement();
        // The sequence can advance while the item is being cast, before our next Update.
        // Drop only our own one-HP target before re-enabling AE, never another attacker.
        if (state.IsCombatEvolved && state.TargetId is { } id && targetManager.Target?.GameObjectId == id)
            targetManager.Target = null;
    }

    private void ReleaseTarget(WeakenedTargetItems state)
    {
        if (state.IsUsingItem)
            FinishItemUse(state);
        state.Release();
        _itemAction = null;
        if (_delegate is AeAssistModule ae)
            ae.ResumeAfterItem();
        if (!_isDoingRotation)
        {
            _isDoingRotation = _delegate!.Start(_combatData!);
            if (!_isDoingRotation)
                throw new TaskException(_L("Could not restart combat after using a quest item."));
        }
    }

    public bool CanAttack(IBattleNpc target) =>
        WeakenedTargets?.IgnoreAfterUse(target.GameObjectId) != true && _delegate!.CanAttack(target);

    /// <summary>
    ///     Makes sure the rotation keeps running while we're approaching the target (otherwise the player just
    ///     walks up to the mob without attacking). Assigned proactively in Start() as well, since the first Update()
    ///     may see a different target than the item-use target and never reach the branch that starts the rotation.
    /// </summary>
    private void EnsureRotationRunning()
    {
        if (_isDoingRotation || _combatData == null)
            return;

        _isDoingRotation = true;
        _delegate!.Start(_combatData);
    }

    private unsafe bool ShouldUseItem(IGameObject gameObject)
    {
        if (_combatData?.CombatItemUse == null)
            return false;

        if (gameObject is IBattleChara)
        {
            BattleChara* battleChara = (BattleChara*)gameObject.Address;
            if (_combatData.CombatItemUse.Condition == ECombatItemUseCondition.MissingStatus)
                return !battleChara->StatusManager.HasStatus((uint)_combatData.CombatItemUse.Value);
        }

        return false;
    }
}
