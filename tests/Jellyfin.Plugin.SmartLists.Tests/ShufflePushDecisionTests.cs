using Jellyfin.Plugin.SmartLists.Core.Shuffle;

namespace Jellyfin.Plugin.SmartLists.Tests;

public class ShufflePushDecisionTests
{
    private static ShuffleSessionFacts Facts(int queueRemaining)
    {
        var ahead = Enumerable.Range(0, queueRemaining).Select(_ => Guid.NewGuid()).ToList();
        return new ShuffleSessionFacts(ahead, ahead, queueRemaining);
    }

    [Fact]
    public void ShouldPushOnStop_MidItemStopOnLastQueueItem_DoesNotPush()
    {
        var shouldPush = ShuffleStopGate.ShouldPushOnStop(Facts(0), consumed: true, playedToCompletion: false, out var reason);

        Assert.False(shouldPush);
        Assert.Equal("playback did not complete", reason);
    }

    [Fact]
    public void ShouldPushOnStop_CompletedAndConsumedWithEmptyQueue_Pushes()
    {
        var shouldPush = ShuffleStopGate.ShouldPushOnStop(Facts(0), consumed: true, playedToCompletion: true, out var reason);

        Assert.True(shouldPush);
        Assert.Empty(reason);
    }

    [Fact]
    public void ShouldPushOnStop_CompletedButNotConsumed_DoesNotPush()
    {
        var shouldPush = ShuffleStopGate.ShouldPushOnStop(Facts(0), consumed: false, playedToCompletion: true, out var reason);

        Assert.False(shouldPush);
        Assert.Equal("the stopped item is not part of the current shuffle round", reason);
    }

    [Fact]
    public void ShouldPushOnStop_QueueStillHasItems_DoesNotPush()
    {
        var shouldPush = ShuffleStopGate.ShouldPushOnStop(Facts(3), consumed: true, playedToCompletion: true, out var reason);

        Assert.False(shouldPush);
        Assert.Equal("session queue still has 3 items left", reason);
    }

    [Fact]
    public void ShouldPushOnStop_UnconsumedMidItemStop_ReportsTheStoppedItemFirst()
    {
        // Several rules match; the reason is the first one in the fixed order, like the planner.
        var shouldPush = ShuffleStopGate.ShouldPushOnStop(Facts(2), consumed: false, playedToCompletion: false, out var reason);

        Assert.False(shouldPush);
        Assert.Equal("the stopped item is not part of the current shuffle round", reason);
    }
}
