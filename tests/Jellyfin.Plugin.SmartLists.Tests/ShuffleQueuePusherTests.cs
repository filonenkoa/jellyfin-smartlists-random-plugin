using Jellyfin.Plugin.SmartLists.Core.Shuffle;
using Jellyfin.Plugin.SmartLists.Services.Playlists;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.SmartLists.Tests;

public class ShuffleQueuePusherTests
{
    private static ShufflePushRequest Request(
        string sessionId,
        Guid playlistId,
        IReadOnlyList<Guid> upcoming,
        int roundNumber = 1,
        ShufflePushTrigger trigger = ShufflePushTrigger.EndOfQueue,
        IReadOnlyList<Guid>? aheadIds = null,
        bool autoContinueEnabled = true,
        bool inSyncPlayGroup = false,
        bool supportsMediaControl = true,
        bool startedItemIsUpcoming = true,
        bool playedToCompletion = true)
    {
        var ahead = aheadIds ?? [];
        var queue = ahead.ToList();

        return new ShufflePushRequest(
            sessionId,
            playlistId,
            "Test Playlist",
            roundNumber,
            trigger,
            new ShuffleSessionFacts(queue, ahead, ahead.Count),
            upcoming,
            autoContinueEnabled,
            inSyncPlayGroup,
            supportsMediaControl,
            startedItemIsUpcoming,
            playedToCompletion);
    }

    private static ShuffleQueuePusher CreatePusher(FakePlayCommandSender sender, Func<Guid, bool> isEpisode)
        => new(sender, isEpisode, NullLogger<ShuffleQueuePusher>.Instance);

    [Fact]
    public async Task Push_SendsBatchWithPlayLast()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => false);
        var playlistId = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var sent = await pusher.PushAsync(Request("session-1", playlistId, [a, b]), CancellationToken.None);

        Assert.True(sent);
        var call = Assert.Single(sender.Calls);
        Assert.Equal("session-1", call.SessionId);
        Assert.Equal(PlayCommand.PlayLast, call.Command);
        Assert.Equal(new[] { a, b }, call.ItemIds);
    }

    [Fact]
    public async Task Push_SkippedWhenPlannerSkips_SendsNothing()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => false);

        var sent = await pusher.PushAsync(
            Request("session-1", Guid.NewGuid(), [Guid.NewGuid()], autoContinueEnabled: false),
            CancellationToken.None);

        Assert.False(sent);
        Assert.Empty(sender.Calls);
    }

    [Fact]
    public async Task Push_DeduplicatesAcrossCallsInSameRound()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => false);
        var playlistId = Guid.NewGuid();
        var request = Request("session-1", playlistId, [Guid.NewGuid(), Guid.NewGuid()]);

        Assert.True(await pusher.PushAsync(request, CancellationToken.None));
        Assert.False(await pusher.PushAsync(request, CancellationToken.None));

        Assert.Single(sender.Calls);
    }

    [Fact]
    public async Task Push_NewRoundResetsLedger()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => false);
        var playlistId = Guid.NewGuid();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };

        Assert.True(await pusher.PushAsync(Request("session-1", playlistId, ids, roundNumber: 1), CancellationToken.None));
        Assert.True(await pusher.PushAsync(Request("session-1", playlistId, ids, roundNumber: 2), CancellationToken.None));

        Assert.Equal(2, sender.Calls.Count);
        Assert.Equal(ids, sender.Calls[1].ItemIds);
    }

    [Fact]
    public async Task Push_ExcludesItemsTheClientWillStillPlay()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => false);
        var playlistId = Guid.NewGuid();
        var ahead = Guid.NewGuid();
        var fresh = Guid.NewGuid();

        var sent = await pusher.PushAsync(
            Request("session-1", playlistId, [ahead, fresh], aheadIds: [ahead]),
            CancellationToken.None);

        Assert.True(sent);
        var call = Assert.Single(sender.Calls);
        Assert.Equal(new[] { fresh }, call.ItemIds);
    }

    [Fact]
    public async Task Push_SingleEpisode_SkipsAndRecordsNothing()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => true);
        var playlistId = Guid.NewGuid();
        var episode = Guid.NewGuid();
        var request = Request("session-1", playlistId, [episode]);

        Assert.False(await pusher.PushAsync(request, CancellationToken.None));

        // Nothing was recorded, so the next event still sees the item as unpushed and skips again.
        Assert.False(await pusher.PushAsync(request, CancellationToken.None));
        Assert.Empty(sender.Calls);
    }

    [Fact]
    public async Task Push_TwoEpisodes_Sends()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => true);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var sent = await pusher.PushAsync(Request("session-1", Guid.NewGuid(), [a, b]), CancellationToken.None);

        Assert.True(sent);
        var call = Assert.Single(sender.Calls);
        Assert.Equal(new[] { a, b }, call.ItemIds);
    }

    [Fact]
    public async Task Push_SenderFailure_DoesNotThrowAndDoesNotRecord()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => false);
        var playlistId = Guid.NewGuid();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var request = Request("session-1", playlistId, ids);

        sender.Failure = new InvalidOperationException("session is gone");

        Assert.False(await pusher.PushAsync(request, CancellationToken.None));

        sender.Failure = null;
        Assert.True(await pusher.PushAsync(request, CancellationToken.None));

        Assert.Equal(2, sender.Calls.Count);
        Assert.Equal(ids, sender.Calls[1].ItemIds);
    }

    [Fact]
    public async Task Push_DeliveryNotReported_DoesNotRecordAndResends()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => false);
        var playlistId = Guid.NewGuid();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var request = Request("session-1", playlistId, ids);

        // A session without a connected controller receives nothing: Jellyfin reports success anyway,
        // so only the sender's delivery answer may record the batch.
        sender.Delivered = false;

        Assert.False(await pusher.PushAsync(request, CancellationToken.None));

        sender.Delivered = true;
        Assert.True(await pusher.PushAsync(request, CancellationToken.None));

        Assert.Equal(2, sender.Calls.Count);
        Assert.Equal(ids, sender.Calls[1].ItemIds);
    }

    [Fact]
    public async Task Push_EpisodeLookupThrows_DoesNotThrowAndSendsNothing()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => throw new InvalidOperationException("library lookup failed"));

        var sent = await pusher.PushAsync(Request("session-1", Guid.NewGuid(), [Guid.NewGuid()]), CancellationToken.None);

        Assert.False(sent);
        Assert.Empty(sender.Calls);
    }

    [Fact]
    public async Task Push_ConcurrentCallsForOneKey_SendsOnce()
    {
        var sender = new FakePlayCommandSender();
        sender.Slow = true;
        var pusher = CreatePusher(sender, _ => false);
        var playlistId = Guid.NewGuid();
        var request = Request("session-1", playlistId, [Guid.NewGuid(), Guid.NewGuid()]);

        var results = await Task.WhenAll(
            pusher.PushAsync(request, CancellationToken.None),
            pusher.PushAsync(request, CancellationToken.None));

        // The second event runs after the first has recorded its batch, so it plans nothing new.
        Assert.Single(sender.Calls);
        Assert.Equal(1, sender.MaxInFlight);
        Assert.Contains(true, results);
        Assert.Contains(false, results);
    }

    [Fact]
    public async Task Push_LedgerTrimsLeastRecentlyUsedBeyond100Sessions()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => false);
        var playlistId = Guid.NewGuid();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var oldestSession = "session-oldest";

        Assert.True(await pusher.PushAsync(Request(oldestSession, playlistId, ids), CancellationToken.None));

        // 100 newer sessions push the tracked count past the limit, so the oldest entry must go.
        var newestIds = new[] { Guid.NewGuid(), Guid.NewGuid() };
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(2);
            IReadOnlyList<Guid> sessionIds = i == 99 ? newestIds : [Guid.NewGuid()];
            Assert.True(await pusher.PushAsync(Request($"session-{i}", playlistId, sessionIds), CancellationToken.None));
        }

        // A recently used session keeps its ledger, so its items are not pushed twice.
        Assert.False(await pusher.PushAsync(Request("session-99", playlistId, newestIds), CancellationToken.None));

        // The evicted session is treated as fresh again and its items are pushed once more.
        Assert.True(await pusher.PushAsync(Request(oldestSession, playlistId, ids), CancellationToken.None));
        Assert.Equal(102, sender.Calls.Count);
    }

    private sealed class FakePlayCommandSender : IPlayCommandSender
    {
        private int _inFlight;

        public List<(string SessionId, IReadOnlyList<Guid> ItemIds, PlayCommand Command)> Calls { get; } = [];

        public Exception? Failure { get; set; }

        public bool Delivered { get; set; } = true;

        public bool Slow { get; set; }

        public int MaxInFlight { get; private set; }

        public async Task<bool> SendAsync(
            string sessionId,
            IReadOnlyList<Guid> itemIds,
            PlayCommand command,
            CancellationToken cancellationToken)
        {
            var inFlight = Interlocked.Increment(ref _inFlight);
            if (inFlight > MaxInFlight)
            {
                MaxInFlight = inFlight;
            }

            try
            {
                if (Slow)
                {
                    // Let a competing push reach the same seam, so an unserialized pusher overlaps here.
                    await Task.Yield();
                    await Task.Yield();
                }

                Calls.Add((sessionId, itemIds.ToList(), command));

                if (Failure is not null)
                {
                    throw Failure;
                }

                return Delivered;
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }
}
