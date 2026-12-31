// Authored with LLM assistance, changes must be reviewed and owned by a human.
// Initial version reviewed and owned by @jiahuli

using System.Text.Json;
using Questionable.Controller.CombatModules;
using Questionable.Model.Questing;
using Questionable.Tests.TestData;
using Xunit;

namespace Questionable.Tests.Steps;

public sealed class WeakenedTargetItemsTests
{
    private static readonly DateTime Now = DateTime.UnixEpoch;
    private static readonly WeakenedTargetItems.Progress Before = new(1, 0, 1, [0, 0, 0, 0, 0, 0]);

    [Theory]
    [InlineData(50, 50, 100, false)]
    [InlineData(50, 49, 100, true)]
    [InlineData(49, 49, 100, false)]
    [InlineData(1, 1, 1000, true)]
    [InlineData(1, 10, 1000, false)]
    [InlineData(60, 0, 100, false)]
    [InlineData(30, 1, 0, false)]
    [InlineData(40, 2_000_000, 6_000_000, true)]
    public void UsesQuestHealthThreshold(int percent, uint hp, uint maxHp, bool ready)
    {
        CombatItemUse item = new() { Condition = ECombatItemUseCondition.HealthPercent, Value = percent };
        WeakenedTargetItems state = new();
        Assert.Equal(ready, state.IsReady(item, hp, maxHp, incapacitated: false));
    }

    [Theory]
    [InlineData(4354, 2003273, ECombatItemUseCondition.Incapacitated, true)]
    [InlineData(4393, 2003231, ECombatItemUseCondition.Incapacitated, true)]
    [InlineData(4309, 2003268, ECombatItemUseCondition.HealthPercent, true)]
    [InlineData(4421, 2003232, ECombatItemUseCondition.HealthPercent, true)]
    [InlineData(727, 2000828, ECombatItemUseCondition.MissingStatus, false)]
    public void OnlyCaptureStepsUseTheNewFlow(int questId, uint itemId, ECombatItemUseCondition condition, bool applies)
    {
        string name = Assert.Single(typeof(EmbeddedQuest).Assembly.GetManifestResourceNames(),
            n => n.Contains($"/{questId}_", StringComparison.Ordinal));
        using Stream stream = new EmbeddedQuest(name).OpenStream();
        QuestRoot quest = JsonSerializer.Deserialize<QuestRoot>(stream)!;
        QuestStep step = quest.QuestSequence.SelectMany(x => x.Steps)
            .First(x => x.CombatItemUse != null && x.InteractionType == EInteractionType.Combat);
        CombatItemUse item = step.CombatItemUse!;
        Assert.Equal(condition, item.Condition);
        var state = WeakenedTargetItems.ForStep(new QuestId((ushort)questId), item, step.KillEnemyDataIds);
        Assert.Equal(applies, state != null);
        Assert.Null(WeakenedTargetItems.ForStep(null, null, []));
        Assert.Equal(itemId, item.ItemId);
        if (condition == ECombatItemUseCondition.Incapacitated)
        {
            Assert.Equal(questId == 4354, state!.IsReady(item, 1, 100, incapacitated: false));
            Assert.True(state.IsReady(item, 1, 100, incapacitated: true));
        }
    }

    [Theory]
    [InlineData(4354, 14044, 2003273, true)]
    [InlineData(4354, 14045, 2003273, false)]
    [InlineData(4354, 14044, 2003274, false)]
    [InlineData(4393, 14044, 2003273, false)]
    public void OneHpFallbackIsLimitedToTheOmicronEncounter(ushort quest, uint npc, uint itemId, bool expected)
    {
        CombatItemUse item = new() { Condition = ECombatItemUseCondition.Incapacitated, ItemId = itemId };
        var state = WeakenedTargetItems.ForStep(new QuestId(quest), item, [npc])!;
        Assert.False(state.IsReady(item, 4129, 110720, incapacitated: false));
        Assert.False(state.IsReady(item, 2, 110720, incapacitated: false));
        Assert.Equal(expected, state.IsReady(item, 1, 110720, incapacitated: false));
        Assert.False(state.IsReady(item, 0, 110720, incapacitated: false));
        Assert.False(state.IsReady(item, 1, 1, incapacitated: false));
    }

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(0, 0, 1)]
    [InlineData(1, 0, 255)]
    public void CheckerRequiresRecoveryThenIgnoresOnlyTheRecordedSpawn(int items, int rewards, byte sequence)
    {
        CombatItemUse item = new() { Condition = ECombatItemUseCondition.Incapacitated, ItemId = 2003273 };
        var state = WeakenedTargetItems.ForStep(new QuestId(4354), item, [14044])!;
        Assert.Equal(2003274u, state.ResultItemId);
        state.Track(0x400735A4);
        state.Begin(Now);
        state.RecordAttempt(Now, Before, accepted: true);
        Assert.False(state.CanAttempt(Now.AddSeconds(3)));
        Assert.False(state.Confirm(Before, actionConfirmed: true));
        Assert.False(state.Confirm(Before with { Variables = [1, 0, 0, 0, 0, 0] }, actionConfirmed: true));
        Assert.False(state.IgnoreAfterUse(0x400735A4));
        Assert.True(state.Confirm(Before with { Items = items, Rewards = rewards, Sequence = sequence },
            actionConfirmed: false));
        state.Release();
        Assert.True(state.IgnoreAfterUse(0x400735A4));
        Assert.False(state.IgnoreAfterUse(1074067816)); // The other attacker in the recording.
    }

    [Fact]
    public void TargetChangesCannotRedirectAPendingUse()
    {
        WeakenedTargetItems state = new();
        state.Track(0x400735A4);
        state.Begin(Now);
        for (int i = 0; i < 530; ++i)
            state.Track(i % 2 == 0 ? null : 0x400735A5UL);
        Assert.Equal(0x400735A4UL, state.TargetId);
        Assert.False(state.CanAttempt(Now));
        Assert.True(state.CanAttempt(Now.AddMilliseconds(250)));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 3)]
    public void RejectedOrUnconfirmedUseRetriesWithoutReleasing(bool accepted, int retrySeconds)
    {
        WeakenedTargetItems state = new();
        state.Track(7);
        state.Begin(Now);
        state.RecordAttempt(Now, Before, accepted);
        Assert.False(state.Confirm(Before, actionConfirmed: false));
        Assert.False(state.Confirm(Before with { Sequence = null, Variables = [] }, actionConfirmed: false));
        Assert.False(state.CanAttempt(Now.AddSeconds(retrySeconds).AddMilliseconds(-1)));
        Assert.True(state.CanAttempt(Now.AddSeconds(retrySeconds)));
        Assert.True(state.IsUsingItem);
        Assert.False(state.Completed(7));
        state.RecordAttempt(Now.AddSeconds(retrySeconds), Before, accepted: true);
        Assert.Equal(2, state.Attempts);
        Assert.True(state.Confirm(Before with { Items = 0 }, actionConfirmed: false));
    }

    [Fact]
    public void StuckApproachTimesOutEvenWithoutSubmittingAnItem()
    {
        WeakenedTargetItems state = new();
        state.Track(7);
        state.Begin(Now);
        Assert.False(state.TimedOut(Now.AddSeconds(19)));
        Assert.True(state.TimedOut(Now.AddSeconds(20)));
        Assert.False(state.Completed(7));
        state.Release();
        Assert.False(state.TimedOut(Now.AddSeconds(21)));
    }

    [Fact]
    public void LastAttemptStillGetsItsConfirmationWindow()
    {
        WeakenedTargetItems state = new();
        state.Track(7);
        state.Begin(Now);
        for (int i = 1; i <= 5; ++i)
            state.RecordAttempt(Now.AddSeconds(3 * i), Before, accepted: true);
        Assert.False(state.TimedOut(Now.AddSeconds(17)));
        Assert.True(state.TimedOut(Now.AddSeconds(18)));
        Assert.False(state.Completed(7));
        Assert.True(state.Confirm(Before with { Items = 0 }, actionConfirmed: false));
    }

    [Theory]
    [InlineData("consumed")]
    [InlineData("reward")]
    [InlineData("counter")]
    [InlineData("sequence")]
    [InlineData("cast")]
    public void ConfirmedSurvivorIsReleasedOncePerSpawn(string evidence)
    {
        WeakenedTargetItems state = new();
        state.Track(7);
        state.Begin(Now);
        state.RecordAttempt(Now, Before, accepted: true);
        var after = evidence switch
        {
            "consumed" => Before with { Items = 0 },
            "reward" => Before with { Rewards = 1 },
            "counter" => Before with { Variables = [0, 0, 0, 0, 0, 32] },
            "sequence" => Before with { Sequence = 2 },
            _ => Before
        };
        Assert.True(state.Confirm(after, actionConfirmed: evidence == "cast"));
        state.Release();
        Assert.False(state.IsUsingItem);
        Assert.False(state.AwaitingResult);
        Assert.Equal(0, state.Attempts);
        Assert.True(state.Completed(7));
        Assert.False(state.IgnoreAfterUse(7));
        state.Track(7);
        Assert.Null(state.TargetId);
        state.Track(8);
        Assert.Equal(8UL, state.TargetId);
        Assert.False(state.Completed(8));
        Assert.False(new WeakenedTargetItems().Completed(7));
    }
}
