using System.Collections.Concurrent;
using Jellyfin.Plugin.SmartLists.Core.Shuffle;
using Jellyfin.Plugin.SmartLists.Services.Playlists;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.SmartLists.Tests;

public class ShuffleQueuePusherTests
{
    private static List<QueueItem> QueueOf(IEnumerable<Guid> itemIds)
        => itemIds.Select(id => new QueueItem { Id = id }).ToList();

    private static ShufflePushRequest Request(
        string sessionId,
        Guid playlistId,
        IReadOnlyList<Guid> upcoming,
        int roundNumber = 1,
        ShufflePushTrigger trigger = ShufflePushTrigger.EndOfQueue,
        IReadOnlyList<Guid>? aheadIds = null,
        Guid currentItemId = default,
        bool autoContinueEnabled = true,
        bool inSyncPlayGroup = false,
        bool supportsMediaControl = true,
        bool startedItemIsUpcoming = true,
        bool playedToCompletion = true)
    {
        var current = currentItemId == Guid.Empty ? Guid.NewGuid() : currentItemId;
        var ahead = aheadIds ?? [];

        // A session reports the items it has already played, the item it is playing now and the items
        // still ahead of it, so the reported queue is larger than what is left to play.
        var queue = new List<Guid> { Guid.NewGuid(), current };
        queue.AddRange(ahead);

        return new ShufflePushRequest(
            sessionId,
            playlistId,
            "Test Playlist",
            roundNumber,
            trigger,
            ShuffleSessionFacts.Extract(QueueOf(queue), current),
            current,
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
    public async Task Push_StartSendsPlayLast()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => false);
        var playlistId = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        var sent = await pusher.PushAsync(
            Request("session-1", playlistId, [a, b], trigger: ShufflePushTrigger.Start),
            CancellationToken.None);

        Assert.True(sent);
        var call = Assert.Single(sender.Calls);
        Assert.Equal("session-1", call.SessionId);
        Assert.Equal(PlayCommand.PlayLast, call.Command);
        Assert.Equal(new[] { a, b }, call.ItemIds);
    }

    [Fact]
    public async Task Push_EndOfQueueSendsPlayNow()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => false);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        // The boundary push must start the new round: once Jellyfin Web is on its details page,
        // an append is delivered but never plays, and the stream stalls.
        var sent = await pusher.PushAsync(Request("session-1", Guid.NewGuid(), [a, b]), CancellationToken.None);

        Assert.True(sent);
        var call = Assert.Single(sender.Calls);
        Assert.Equal(PlayCommand.PlayNow, call.Command);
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
    public async Task Push_ForceRetryResendsTheBatchAfterTheClientDroppedIt()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => false);
        var playlistId = Guid.NewGuid();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var request = Request("session-1", playlistId, ids);

        Assert.True(await pusher.PushAsync(request, CancellationToken.None));
        Assert.False(await pusher.PushAsync(request, CancellationToken.None));

        // The delivered command can still be dropped while the client switches from its player to
        // the details page; the retry must send the same batch again instead of seeing "no new items".
        Assert.True(await pusher.PushAsync(request with { ForceRetry = true }, CancellationToken.None));

        Assert.Equal(2, sender.Calls.Count);
        Assert.Equal(ids, sender.Calls[1].ItemIds);
        Assert.Equal(PlayCommand.PlayNow, sender.Calls[1].Command);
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
    public async Task Push_ExcludesTheCurrentlyPlayingItem()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => false);
        var playlistId = Guid.NewGuid();
        var current = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();

        // The queue holds the playing item and two ahead of it, while the round window still lists the
        // playing item as unplayed because consumption happens on stop: only it may be pushed.
        var facts = ShuffleSessionFacts.Extract(QueueOf([current, a, b]), current);
        var request = new ShufflePushRequest(
            "session-1",
            playlistId,
            "Test Playlist",
            1,
            ShufflePushTrigger.Start,
            facts,
            current,
            [current, a, b, c],
            AutoContinueEnabled: true,
            InSyncPlayGroup: false,
            SupportsMediaControl: true,
            StartedItemIsUpcoming: true,
            PlayedToCompletion: false);

        var sent = await pusher.PushAsync(request, CancellationToken.None);

        Assert.True(sent);
        var call = Assert.Single(sender.Calls);
        Assert.Equal(new[] { c }, call.ItemIds);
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
    public async Task Push_EpisodeWithAnotherCandidate_SendsBoth()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => true);
        var episode = Guid.NewGuid();
        var other = Guid.NewGuid();

        // A cartoons playlist must not stall on a single episode when the round has another item:
        // Jellyfin only expands a request of exactly one identifier.
        var sent = await pusher.PushAsync(
            Request("session-1", Guid.NewGuid(), [episode, other]),
            CancellationToken.None);

        Assert.True(sent);
        var call = Assert.Single(sender.Calls);
        Assert.Equal(new[] { episode, other }, call.ItemIds);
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
    public async Task Push_GateSurvivesLedgerTrimWhilePushIsInFlight()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => false);
        var playlistId = Guid.NewGuid();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };

        // Fill the ledger so the next delivered push trims it.
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(2);
            await pusher.PushAsync(Request($"session-{i}", playlistId, new[] { Guid.NewGuid() }), CancellationToken.None);
        }

        // The live push is inside its gate and parked in the send, so it has no ledger entry yet.
        sender.Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        sender.BlockSessionId = "session-live";
        sender.Block = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var live = pusher.PushAsync(Request("session-live", playlistId, ids), CancellationToken.None);
        await sender.Started.Task;

        // Another session now exceeds the tracked limit and trims the ledger, which also prunes gates.
        Assert.True(await pusher.PushAsync(Request("session-trim", playlistId, new[] { Guid.NewGuid() }), CancellationToken.None));

        // The second event of the live session must queue behind the in-flight push. A gate that the
        // trim dropped would hand it a fresh semaphore and send the same batch twice.
        var second = pusher.PushAsync(Request("session-live", playlistId, ids), CancellationToken.None);
        await Task.Delay(50);
        Assert.Single(sender.Attempts, call => call.SessionId == "session-live");

        sender.Block!.SetResult();
        Assert.True(await live);
        Assert.False(await second);
        Assert.Single(sender.Attempts, call => call.SessionId == "session-live");
        Assert.Single(sender.Calls, call => call.SessionId == "session-live");
        Assert.Equal(1, sender.MaxInFlightBySession["session-live"]);
    }

    [Fact]
    public async Task Push_ActiveSessionKeepsItsLedgerWhileItOnlySkips()
    {
        var sender = new FakePlayCommandSender();
        var pusher = CreatePusher(sender, _ => false);
        var playlistId = Guid.NewGuid();
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };

        Assert.True(await pusher.PushAsync(Request("session-keep", playlistId, ids), CancellationToken.None));

        // Half of the tracked sessions are newer than the active one.
        for (var i = 0; i < 50; i++)
        {
            await Task.Delay(2);
            await pusher.PushAsync(Request($"session-{i}", playlistId, new[] { Guid.NewGuid() }), CancellationToken.None);
        }

        // The session is still playing: a send attempt that is not delivered records nothing, but it
        // keeps the entry recent so the trim does not evict its dedup memory first.
        sender.Delivered = false;
        Assert.False(await pusher.PushAsync(Request("session-keep", playlistId, new[] { Guid.NewGuid() }), CancellationToken.None));

        for (var i = 50; i < 100; i++)
        {
            await Task.Delay(2);
            await pusher.PushAsync(Request($"session-{i}", playlistId, new[] { Guid.NewGuid() }), CancellationToken.None);
        }

        sender.Delivered = true;

        // The remembered identifiers are still remembered, so they are not queued a second time.
        Assert.False(await pusher.PushAsync(Request("session-keep", playlistId, ids), CancellationToken.None));
        Assert.Equal(1, sender.Calls.Count(call => call.ItemIds.Contains(ids[0])));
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
        private readonly object _sync = new();
        private readonly ConcurrentDictionary<string, int> _inFlightBySession = new();
        private int _inFlight;

        public List<(string SessionId, IReadOnlyList<Guid> ItemIds, PlayCommand Command)> Calls { get; } = [];

        /// <summary>Every send that entered the sender, including the ones still parked or failed.</summary>
        public List<(string SessionId, IReadOnlyList<Guid> ItemIds, PlayCommand Command)> Attempts { get; } = [];

        public Exception? Failure { get; set; }

        public bool Delivered { get; set; } = true;

        public bool Slow { get; set; }

        public int MaxInFlight { get; private set; }

        /// <summary>Signalled once a send has been entered, so a test can park it there.</summary>
        public TaskCompletionSource? Started { get; set; }

        /// <summary>The session whose send waits for <see cref="Block"/>, so trimming overlaps it.</summary>
        public string? BlockSessionId { get; set; }

        public TaskCompletionSource? Block { get; set; }

        public ConcurrentDictionary<string, int> MaxInFlightBySession { get; } = new();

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

            var sessionInFlight = _inFlightBySession.AddOrUpdate(sessionId, 1, (_, value) => value + 1);
            MaxInFlightBySession.AddOrUpdate(sessionId, sessionInFlight, (_, best) => best >= sessionInFlight ? best : sessionInFlight);

            lock (_sync)
            {
                Attempts.Add((sessionId, itemIds.ToList(), command));
            }

            Started?.TrySetResult();

            try
            {
                if (Slow)
                {
                    // Let a competing push reach the same seam, so an unserialized pusher overlaps here.
                    await Task.Yield();
                    await Task.Yield();
                }

                if (BlockSessionId == sessionId && Block is not null)
                {
                    await Block.Task;
                }

                lock (_sync)
                {
                    Calls.Add((sessionId, itemIds.ToList(), command));
                }

                if (Failure is not null)
                {
                    throw Failure;
                }

                return Delivered;
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
                _inFlightBySession.AddOrUpdate(sessionId, 0, (_, value) => value - 1);
            }
        }
    }
}
