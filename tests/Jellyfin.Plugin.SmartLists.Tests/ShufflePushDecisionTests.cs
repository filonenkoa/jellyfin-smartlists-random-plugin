using Jellyfin.Plugin.SmartLists.Core.Shuffle;
using MediaBrowser.Model.Session;

namespace Jellyfin.Plugin.SmartLists.Tests;

public class ShufflePushDecisionTests
{
    /// <summary>
    /// A stop event reports the items that already played, the item that stopped and what is still
    /// ahead of it, so a queue with nothing left is still a queue the plugin can see.
    /// </summary>
    private static ShuffleSessionFacts Facts(int queueRemaining)
    {
        var played = Guid.NewGuid();
        var current = Guid.NewGuid();
        var ahead = Enumerable.Range(0, queueRemaining).Select(_ => Guid.NewGuid()).ToList();

        var queue = new List<Guid> { played, current };
        queue.AddRange(ahead);

        return ShuffleSessionFacts.Extract(queue.Select(id => new QueueItem { Id = id }).ToList(), current);
    }

    [Fact]
    public void ShouldPushOnStop_MidItemStopOnLastQueueItem_DoesNotPush()
    {
        var shouldPush = ShuffleStopGate.ShouldPushOnStop(Facts(0), consumed: true, alreadyConsumed: false, playedToCompletion: false, out var reason);

        Assert.False(shouldPush);
        Assert.Equal("playback did not complete", reason);
    }

    [Fact]
    public void ShouldPushOnStop_CompletedAndConsumedWithExhaustedQueue_Pushes()
    {
        var shouldPush = ShuffleStopGate.ShouldPushOnStop(Facts(0), consumed: true, alreadyConsumed: false, playedToCompletion: true, out var reason);

        Assert.True(shouldPush);
        Assert.Empty(reason);
    }

    [Fact]
    public void ShouldPushOnStop_CompletedButNotConsumed_DoesNotPush()
    {
        var shouldPush = ShuffleStopGate.ShouldPushOnStop(Facts(0), consumed: false, alreadyConsumed: false, playedToCompletion: true, out var reason);

        Assert.False(shouldPush);
        Assert.Equal("the stopped item is not part of the current shuffle round", reason);
    }

    [Fact]
    public void ShouldPushOnStop_DuplicateStopOfAlreadyConsumedItem_Pushes()
    {
        // Jellyfin can report the stop of the round's last item twice. The second event consumed
        // nothing, but it is the round's own item, so the boundary push must still happen.
        var shouldPush = ShuffleStopGate.ShouldPushOnStop(Facts(0), consumed: false, alreadyConsumed: true, playedToCompletion: true, out var reason);

        Assert.True(shouldPush);
        Assert.Empty(reason);
    }

    [Fact]
    public void ShouldPushOnStop_NoQueueSnapshot_DoesNotPush()
    {
        // An empty report tells nothing about the client's queue: appending would write up to a full
        // batch into a queue this plugin cannot reason about.
        var facts = new ShuffleSessionFacts([], [], 0);

        var shouldPush = ShuffleStopGate.ShouldPushOnStop(facts, consumed: true, alreadyConsumed: false, playedToCompletion: true, out var reason);

        Assert.False(shouldPush);
        Assert.Equal("session reported no queue snapshot", reason);
    }

    [Fact]
    public void ShouldPushOnStop_QueueStillHasItems_DoesNotPush()
    {
        var shouldPush = ShuffleStopGate.ShouldPushOnStop(Facts(3), consumed: true, alreadyConsumed: false, playedToCompletion: true, out var reason);

        Assert.False(shouldPush);
        Assert.Equal("session queue still has 3 items left", reason);
    }

    [Fact]
    public void ShouldPushOnStop_UnconsumedMidItemStop_ReportsTheStoppedItemFirst()
    {
        // Several rules match; the reason is the first one in the fixed order, like the planner.
        var shouldPush = ShuffleStopGate.ShouldPushOnStop(Facts(2), consumed: false, alreadyConsumed: false, playedToCompletion: false, out var reason);

        Assert.False(shouldPush);
        Assert.Equal("the stopped item is not part of the current shuffle round", reason);
    }
}
