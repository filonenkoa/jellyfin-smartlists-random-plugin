using Jellyfin.Plugin.SmartLists.Core.Shuffle;
using Xunit;

namespace Jellyfin.Plugin.SmartLists.Tests;

public class ShuffleQueuePlannerTests
{
    private static ShuffleQueuePlanInput Input(
        ShufflePushTrigger trigger = ShufflePushTrigger.Start,
        IReadOnlyList<Guid>? upcoming = null,
        IReadOnlyList<Guid>? aheadIds = null,
        IReadOnlySet<Guid>? alreadyPushed = null,
        int queueRemaining = 0,
        int queueReported = 1,
        int threshold = 5,
        int batchSize = 50,
        bool autoContinueEnabled = true,
        bool inSyncPlayGroup = false,
        bool supportsMediaControl = true,
        bool startedItemIsUpcoming = true,
        bool playedToCompletion = true)
        => new(
            trigger,
            upcoming ?? [],
            aheadIds ?? [],
            alreadyPushed ?? new HashSet<Guid>(),
            queueRemaining,
            queueReported,
            threshold,
            batchSize,
            autoContinueEnabled,
            inSyncPlayGroup,
            supportsMediaControl,
            startedItemIsUpcoming,
            playedToCompletion);

    [Fact]
    public void Plan_AutoContinueDisabled_Skips()
    {
        var plan = ShuffleQueuePlanner.Plan(Input(autoContinueEnabled: false));

        Assert.Empty(plan.ItemIds);
        Assert.Equal("auto-continue disabled", plan.SkipReason);
    }

    [Fact]
    public void Plan_SyncPlayGroup_Skips()
    {
        var plan = ShuffleQueuePlanner.Plan(Input(inSyncPlayGroup: true));

        Assert.Empty(plan.ItemIds);
        Assert.Equal("session is in a SyncPlay group", plan.SkipReason);
    }

    [Fact]
    public void Plan_NoMediaControl_Skips()
    {
        var plan = ShuffleQueuePlanner.Plan(Input(supportsMediaControl: false));

        Assert.Empty(plan.ItemIds);
        Assert.Equal("session does not support media control", plan.SkipReason);
    }

    [Fact]
    public void Plan_StartTrigger_NoQueueSnapshot_Skips()
    {
        var plan = ShuffleQueuePlanner.Plan(Input(queueReported: 0));

        Assert.Empty(plan.ItemIds);
        Assert.Equal("session reported no queue snapshot", plan.SkipReason);
    }

    [Fact]
    public void Plan_StartTrigger_ItemNotInRound_Skips()
    {
        var plan = ShuffleQueuePlanner.Plan(Input(startedItemIsUpcoming: false));

        Assert.Empty(plan.ItemIds);
        Assert.Equal("started item is not part of the current round", plan.SkipReason);
    }

    [Fact]
    public void Plan_StartTrigger_QueueStillLong_Skips()
    {
        var plan = ShuffleQueuePlanner.Plan(Input(queueRemaining: 6));

        Assert.Empty(plan.ItemIds);
        Assert.Equal("queue has 6 items left", plan.SkipReason);
    }

    [Fact]
    public void Plan_StartTrigger_QueueLow_ReturnsBatch()
    {
        var a = Guid.NewGuid();

        var plan = ShuffleQueuePlanner.Plan(Input(
            upcoming: [a],
            queueRemaining: 5,
            queueReported: 6));

        Assert.Equal(new[] { a }, plan.ItemIds);
        Assert.Null(plan.SkipReason);
    }

    [Fact]
    public void Plan_EndOfQueue_NotPlayedToCompletion_Skips()
    {
        var a = Guid.NewGuid();

        var plan = ShuffleQueuePlanner.Plan(Input(
            trigger: ShufflePushTrigger.EndOfQueue,
            upcoming: [a],
            playedToCompletion: false));

        Assert.Empty(plan.ItemIds);
        Assert.Equal("playback did not complete", plan.SkipReason);
    }

    [Fact]
    public void Plan_EndOfQueue_Completed_ReturnsBatch()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var plan = ShuffleQueuePlanner.Plan(Input(
            trigger: ShufflePushTrigger.EndOfQueue,
            upcoming: [a, b]));

        Assert.Equal(new[] { a, b }, plan.ItemIds);
        Assert.Null(plan.SkipReason);
    }

    [Fact]
    public void Plan_EndOfQueue_PushesItemsThatAlreadyPlayedEarlierInQueue()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();

        // The reported queue still lists a, b and c, but they were all played before the current
        // item, so nothing of them is ahead: a fresh round must still be pushed.
        var plan = ShuffleQueuePlanner.Plan(Input(
            trigger: ShufflePushTrigger.EndOfQueue,
            upcoming: [a, b, c],
            aheadIds: [],
            queueRemaining: 0,
            queueReported: 3));

        Assert.Equal(new[] { a, b, c }, plan.ItemIds);
        Assert.Null(plan.SkipReason);
    }

    [Fact]
    public void Plan_PreservesRoundOrder()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();

        var plan = ShuffleQueuePlanner.Plan(Input(upcoming: [a, b, c]));

        Assert.Equal(new[] { a, b, c }, plan.ItemIds);
    }

    [Fact]
    public void Plan_ExcludesAheadItemsAndAlreadyPushed()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();

        var plan = ShuffleQueuePlanner.Plan(Input(
            upcoming: [a, b, c],
            aheadIds: [a],
            alreadyPushed: new HashSet<Guid> { b }));

        Assert.Equal(new[] { c }, plan.ItemIds);
    }

    [Fact]
    public void Plan_NoNewItems_Skips()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var plan = ShuffleQueuePlanner.Plan(Input(
            upcoming: [a, b],
            aheadIds: [a],
            alreadyPushed: new HashSet<Guid> { b }));

        Assert.Empty(plan.ItemIds);
        Assert.Equal("no new items", plan.SkipReason);
    }

    [Fact]
    public void Plan_CapsBatchSize()
    {
        var upcoming = Enumerable.Range(0, 60).Select(_ => Guid.NewGuid()).ToList();

        var plan = ShuffleQueuePlanner.Plan(Input(upcoming: upcoming, batchSize: 50));

        Assert.Equal(50, plan.ItemIds.Count);
        Assert.Equal(upcoming.Take(50), plan.ItemIds);
    }
}
