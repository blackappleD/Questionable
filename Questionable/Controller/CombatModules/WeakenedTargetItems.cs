// Authored with LLM assistance, changes must be reviewed and owned by a human.
// Initial version reviewed and owned by @jiahuli

using Questionable.Model.Questing;

namespace Questionable.Controller.CombatModules;

/// <summary>One combat step may require the same item on several spawns of the same NPC.</summary>
internal sealed class WeakenedTargetItems
{
    private readonly HashSet<ulong> _completed = [];
    private Progress? _beforeUse;
    private DateTime _retryAt;
    private DateTime _deadline;

    public ulong? TargetId { get; private set; }
    public bool IsUsingItem { get; private set; }
    public bool AwaitingResult => _beforeUse != null;
    public int Attempts { get; private set; }

    // Combat Evolved ends with data recovery, even if the aggressor is briefly still on the hate list.
    public bool IsCombatEvolved { get; private init; }
    public uint? ResultItemId => IsCombatEvolved ? 2003274u : null; // Beeping Level Checker Mini

    public static WeakenedTargetItems? ForStep(ElementId? questId, CombatItemUse? item, IReadOnlyList<uint> targets)
    {
        if (item?.Condition is not (ECombatItemUseCondition.HealthPercent or ECombatItemUseCondition.Incapacitated))
            return null;

        return new()
        {
            IsCombatEvolved = questId is QuestId { Value: 4354 } && targets is [14044] &&
                              item is { Condition: ECombatItemUseCondition.Incapacitated, ItemId: 2003273 }
        };
    }

    public bool IsReady(CombatItemUse item, uint hp, uint maxHp, bool incapacitated) =>
        item.Condition switch
        {
            ECombatItemUseCondition.HealthPercent => hp > 0 && maxHp > 0 && 100d * hp < (double)maxHp * item.Value,
            // The Omicron aggressor stops at exactly one HP. The actor flag can lag behind the HP update.
            ECombatItemUseCondition.Incapacitated => incapacitated || (IsCombatEvolved && hp == 1 && maxHp > 1),
            _ => false
        };

    public bool Completed(ulong objectId) => _completed.Contains(objectId);
    public bool IgnoreAfterUse(ulong objectId) => IsCombatEvolved && Completed(objectId);

    // Remember QST's choice even if another plugin clears the game target before the next frame.
    public void Track(ulong? objectId)
    {
        if (!IsUsingItem)
            TargetId = objectId is { } id && !_completed.Contains(id) ? id : null;
    }

    public void Begin(DateTime now)
    {
        IsUsingItem = true;
        _retryAt = now.AddMilliseconds(250);
        _deadline = now.AddSeconds(20);
    }

    public void RecordAttempt(DateTime now, Progress before, bool accepted)
    {
        ++Attempts;
        _beforeUse = accepted ? before : null;
        int confirmationSeconds = IsCombatEvolved ? 4 : 3;
        _retryAt = now.AddSeconds(accepted ? confirmationSeconds : 1);
    }

    public bool Confirm(Progress after, bool actionConfirmed)
    {
        if (_beforeUse is not { } before || TargetId is not { } id)
            return false;

        bool sequenceChanged = before.Sequence != null && after.Sequence != null && before.Sequence != after.Sequence;
        bool counterChanged = before.Sequence != null && after.Sequence != null &&
                              !before.Variables.SequenceEqual(after.Variables);
        bool inventoryChanged = after.Items < before.Items || after.Rewards > before.Rewards;
        // For the checker, wait for the item exchange or the hand-in sequence. Finishing the
        // cast or triggering the "weakened" notice alone does not prove that the data was recovered.
        if (!inventoryChanged && !sequenceChanged && (IsCombatEvolved || (!actionConfirmed && !counterChanged)))
            return false;

        _completed.Add(id);
        return true;
    }

    public bool CanAttempt(DateTime now) => IsUsingItem && now >= _retryAt;

    // Acquiring the target, getting into range or waiting for animation lock can fail
    // before the very first submission. Bound that wait as well as unconfirmed retries.
    public bool TimedOut(DateTime now) => CanAttempt(now) && (Attempts >= 5 || now >= _deadline);

    public void Release()
    {
        TargetId = null;
        IsUsingItem = false;
        _beforeUse = null;
        Attempts = 0;
    }

    internal readonly record struct Progress(int Items, int Rewards, byte? Sequence, IReadOnlyList<byte> Variables);
}
