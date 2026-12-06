using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SmartLists.Core.Shuffle;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SmartLists.Services.Playlists
{
    /// <summary>
    /// Everything a playback event contributes to a queue push, expressed as plain values.
    /// </summary>
    /// <param name="SessionId">The session to push into.</param>
    /// <param name="PlaylistId">The playlist the round belongs to.</param>
    /// <param name="PlaylistName">The playlist name, used for diagnostics only.</param>
    /// <param name="RoundNumber">The round the upcoming items belong to. A new number clears the session's ledger.</param>
    /// <param name="Trigger">The playback event that triggered the push.</param>
    /// <param name="Facts">The session queue facts relative to the item currently playing.</param>
    /// <param name="CurrentItemId">Start trigger only: the item the session started playing. It is never
    /// queued again, because consumption happens on stop, so the item that just started is still in
    /// <paramref name="Upcoming"/> and <see cref="ShuffleSessionFacts.AheadIds"/> does not cover it.
    /// On the EndOfQueue trigger the reported item has already ended, so its identifier is ignored and
    /// it remains a candidate of the round it now belongs to.</param>
    /// <param name="Upcoming">The unplayed items of the current round, in round order.</param>
    /// <param name="AutoContinueEnabled">Whether the playlist keeps playing on its own.</param>
    /// <param name="InSyncPlayGroup">Whether the session's user belongs to a SyncPlay group.</param>
    /// <param name="SupportsMediaControl">Whether the session accepts play commands.</param>
    /// <param name="StartedItemIsUpcoming">Start trigger only: the item that just began is in <paramref name="Upcoming"/>.</param>
    /// <param name="PlayedToCompletion">EndOfQueue trigger only: the item played to its end.</param>
    /// <param name="ForceRetry">EndOfQueue retry only: send the batch again even though the ledger already
    /// holds its identifiers. A delivered command can still be dropped by a client that is switching
    /// away from its player; the retry is how the boundary push survives that window.</param>
    public sealed record ShufflePushRequest(
        string SessionId,
        Guid PlaylistId,
        string PlaylistName,
        int RoundNumber,
        ShufflePushTrigger Trigger,
        ShuffleSessionFacts Facts,
        Guid CurrentItemId,
        IReadOnlyList<Guid> Upcoming,
        bool AutoContinueEnabled,
        bool InSyncPlayGroup,
        bool SupportsMediaControl,
        bool StartedItemIsUpcoming,
        bool PlayedToCompletion,
        bool ForceRetry = false);

    /// <summary>
    /// Pushes shuffle batches into a live session's play queue, remembering per session and playlist
    /// what has already been sent in the current round so a round is never queued twice.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The decision itself belongs to <see cref="ShuffleQueuePlanner"/>; this class only adds the
    /// memory the planner cannot hold, plus the send. Identifiers are recorded after a delivered send
    /// only, so a failed or undelivered push is retried on the next playback event. Every step is
    /// serialized per session and playlist, and nothing escapes as an exception.
    /// </para>
    /// <para>
    /// A gate lives as long as it is needed: it is claimed before its semaphore is awaited, so a
    /// ledger trim can never hand a second event a fresh gate while a push is still inside its own.
    /// Gates that have neither a ledger entry nor a claimed push are removed and disposed, which keeps
    /// the bookkeeping bounded for sessions whose pushes keep being skipped.
    /// </para>
    /// </remarks>
    public sealed class ShuffleQueuePusher
    {
        /// <summary>Top up the queue once this many items are left.</summary>
        public const int TopUpThreshold = 5;

        /// <summary>The maximum number of identifiers to send in one command.</summary>
        public const int MaxBatchSize = 50;

        /// <summary>The maximum number of sessions to remember. Beyond it the least recently used are dropped.</summary>
        public const int MaxTrackedSessions = 100;

        // Jellyfin only expands a request of exactly one item, so a second candidate is enough to
        // keep a cartoons playlist moving instead of stalling the stream on a single episode.
        private const int EpisodeExtensionBatchSize = 2;

        private readonly IPlayCommandSender _sender;
        private readonly Func<Guid, bool> _isEpisode;
        private readonly ILogger<ShuffleQueuePusher> _logger;
        private readonly ConcurrentDictionary<string, LedgerEntry> _ledger = new();
        private readonly ConcurrentDictionary<string, PushGate> _gates = new();

        // Guards the gate dictionary itself: claiming and pruning must not interleave, or a pruned
        // gate could be handed to a push that then runs concurrently with another one.
        private readonly object _gateBookkeeping = new();

        /// <summary>
        /// Initializes a new instance of the <see cref="ShuffleQueuePusher"/> class.
        /// </summary>
        /// <param name="sender">The seam that sends the command to a session.</param>
        /// <param name="isEpisode">Whether an item identifier is an episode. A single episode would be expanded by Jellyfin into the rest of its series.</param>
        /// <param name="logger">Logger for diagnostics.</param>
        public ShuffleQueuePusher(
            IPlayCommandSender sender,
            Func<Guid, bool> isEpisode,
            ILogger<ShuffleQueuePusher> logger)
        {
            _sender = sender ?? throw new ArgumentNullException(nameof(sender));
            _isEpisode = isEpisode ?? throw new ArgumentNullException(nameof(isEpisode));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        }

        /// <summary>
        /// Plans and sends a batch for one playback event.
        /// </summary>
        /// <param name="request">The facts of the event. Never null.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns><c>true</c> when a batch reached a connected controller; <c>false</c> when the
        /// planner skipped, the send failed or delivery was not reported.</returns>
        /// <remarks>
        /// No exception escapes: the item lookup, the ledger and the send all run inside one guarded
        /// region, because playback events are fire-and-forget and a broken session is not an error.
        /// </remarks>
        public async Task<bool> PushAsync(ShufflePushRequest request, CancellationToken cancellationToken)
        {
            var key = string.Empty;
            PushGate? gate = null;
            var claimed = false;
            var acquired = false;

            try
            {
                key = LedgerKey(request.SessionId, request.PlaylistId);

                // The claim happens under the bookkeeping lock, so a pruner can never see this key
                // as unused while the push is about to enter, or after it entered, its gate.
                lock (_gateBookkeeping)
                {
                    gate = _gates.GetOrAdd(key, static _ => new PushGate());
                    gate.Claim();
                    claimed = true;
                }

                await gate.Semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;

                return await PushWithinGateAsync(request, key, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to push shuffle items to session {SessionId} for playlist '{PlaylistName}'.",
                    SafeSessionId(request),
                    SafePlaylistName(request));
                return false;
            }
            finally
            {
                // A cancelled wait owns nothing, so releasing would open the gate for two pushes.
                if (acquired)
                {
                    gate?.Semaphore.Release();
                }

                if (claimed)
                {
                    gate?.Unclaim();
                }

                if (claimed && gate is not null)
                {
                    PruneGate(key);
                }
            }
        }

        private static string LedgerKey(string sessionId, Guid playlistId)
            => $"{sessionId}:{playlistId:N}";

        private static string SafeSessionId(ShufflePushRequest request)
            => request?.SessionId ?? "unknown";

        private static string SafePlaylistName(ShufflePushRequest request)
            => request?.PlaylistName ?? "unknown";

        private async Task<bool> PushWithinGateAsync(
            ShufflePushRequest request,
            string key,
            CancellationToken cancellationToken)
        {
            // A retry of a command the client dropped must produce the same batch: the first attempt
            // already recorded the identifiers, and filtering on them would make the retry a no-op.
            var alreadyPushed = request.ForceRetry
                ? new HashSet<Guid>()
                : LoadLedger(key, request.RoundNumber);

            var input = new ShuffleQueuePlanInput(
                request.Trigger,
                request.Upcoming,
                request.Facts.AheadIds,
                request.CurrentItemId,
                alreadyPushed,
                request.Facts.QueueRemaining,
                request.Facts.QueueIds.Count,
                TopUpThreshold,
                Math.Max(1, MaxBatchSize),
                request.AutoContinueEnabled,
                request.InSyncPlayGroup,
                request.SupportsMediaControl,
                request.StartedItemIsUpcoming,
                request.PlayedToCompletion);

            var plan = ShuffleQueuePlanner.Plan(input);

            if (plan.SkipReason is not null)
            {
                _logger.LogInformation(
                    "Skipped shuffle push for playlist '{PlaylistName}': {Reason}.",
                    request.PlaylistName,
                    plan.SkipReason);
                return false;
            }

            // Jellyfin replaces a one-item request whose item is an episode with the rest of the
            // series, so the pushed item would not play in shuffle order. Rather than dropping the
            // batch, ask for a second candidate: cartoons playlists regularly narrow to one episode,
            // and skipping them would stall the stream. Two or more items are sent as requested.
            // The lookup can fail, so it stays inside the guarded region of PushAsync.
            if (plan.ItemIds.Count == 1 && _isEpisode(plan.ItemIds[0]))
            {
                plan = ShuffleQueuePlanner.Plan(input with { BatchSize = EpisodeExtensionBatchSize });

                if (plan.ItemIds.Count < EpisodeExtensionBatchSize)
                {
                    _logger.LogInformation(
                        "Skipped shuffle push for playlist '{PlaylistName}': single-episode batch would be expanded by Jellyfin.",
                        request.PlaylistName);
                    return false;
                }
            }

            // A top-up appends after whatever the user queued. The round boundary starts the new round
            // instead: the client's queue is exhausted, and once Jellyfin Web has left its player an
            // append is accepted but never plays (live reproduction: Pushed 6 logged, the session stayed
            // idle on the details page). PlayNow starts the batch in either state, at the cost of the
            // fullscreen restart that is intended at the boundary (spec 7.3).
            var playCommand = request.Trigger == ShufflePushTrigger.EndOfQueue
                ? PlayCommand.PlayNow
                : PlayCommand.PlayLast;

            var delivered = await _sender
                .SendAsync(request.SessionId, plan.ItemIds, playCommand, cancellationToken)
                .ConfigureAwait(false);

            // Any attempt that reached the send marks the entry as recently used, delivered or not: a
            // session that is playing but whose sends are not delivered must stay in the ledger, so
            // the trim does not evict its dedup memory first and re-push already played items.
            var merged = new HashSet<Guid>(alreadyPushed);
            if (delivered)
            {
                foreach (var itemId in plan.ItemIds)
                {
                    merged.Add(itemId);
                }
            }

            _ledger[key] = new LedgerEntry(request.RoundNumber, merged, DateTime.UtcNow);
            TrimLedger();

            if (!delivered)
            {
                // Nothing entered the queue, so the ids are not remembered and the next event retries
                // the batch; the recency bump above keeps the session in the ledger meanwhile.
                _logger.LogInformation(
                    "Skipped shuffle push for playlist '{PlaylistName}': session {SessionId} reported no delivery.",
                    request.PlaylistName,
                    request.SessionId);
                return false;
            }

            _logger.LogInformation(
                "Pushed {Count} shuffle items to session {SessionId} for playlist '{PlaylistName}'.",
                plan.ItemIds.Count,
                request.SessionId,
                request.PlaylistName);

            return true;
        }

        private HashSet<Guid> LoadLedger(string key, int roundNumber)
        {
            if (_ledger.TryGetValue(key, out var entry) && entry.RoundNumber == roundNumber)
            {
                // Read-only here: the caller merges into a copy, and the gate keeps other events away.
                return entry.Pushed;
            }

            // A missing entry or a new round means nothing has been pushed yet.
            return new HashSet<Guid>();
        }

        private void TrimLedger()
        {
            var excess = _ledger.Count - MaxTrackedSessions;
            if (excess <= 0)
            {
                PruneStaleGates();
                return;
            }

            lock (_gateBookkeeping)
            {
                foreach (var pair in _ledger
                    .OrderBy(entry => entry.Value.LastUsedUtc)
                    .ThenBy(entry => entry.Key, StringComparer.Ordinal)
                    .Where(entry => !IsInFlight(entry.Key))
                    .Take(excess)
                    .ToList())
                {
                    _ledger.TryRemove(pair.Key, out _);
                }

                PruneStaleGatesLocked();
            }
        }

        /// <summary>
        /// Drops the gate of a single key once that key has neither a ledger entry nor a claimed push.
        /// </summary>
        /// <param name="key">The ledger key whose gate may be retired.</param>
        private void PruneGate(string key)
        {
            lock (_gateBookkeeping)
            {
                if (_ledger.ContainsKey(key)
                    || !_gates.TryGetValue(key, out var gate)
                    || gate.InFlight > 0)
                {
                    return;
                }

                _gates.TryRemove(key, out _);
                gate.Semaphore.Dispose();
            }
        }

        /// <summary>
        /// Drops every gate that no longer has a ledger entry and no claimed push.
        /// </summary>
        private void PruneStaleGates()
        {
            lock (_gateBookkeeping)
            {
                PruneStaleGatesLocked();
            }
        }

        private void PruneStaleGatesLocked()
        {
            foreach (var entry in _gates.Where(pair => !_ledger.ContainsKey(pair.Key) && pair.Value.InFlight == 0).ToList())
            {
                if (_gates.TryRemove(entry.Key, out var gate))
                {
                    gate.Semaphore.Dispose();
                }
            }
        }

        /// <summary>
        /// Reports whether a key owns a push that has claimed its gate but has not finished yet.
        /// </summary>
        /// <param name="key">The ledger key to inspect.</param>
        /// <returns><c>true</c> when a push is inside or about to enter the key's gate.</returns>
        private bool IsInFlight(string key)
        {
            // Only reachable under the bookkeeping lock, where claims are made as well.
            return _gates.TryGetValue(key, out var gate) && gate.InFlight > 0;
        }

        private sealed record LedgerEntry(int RoundNumber, HashSet<Guid> Pushed, DateTime LastUsedUtc);

        /// <summary>
        /// The per-key serialization gate, plus the number of pushes that have claimed it.
        /// </summary>
        /// <remarks>
        /// The claim outlives the wait, so pruning can tell "nobody is using this" from "a push is
        /// queued behind the semaphore".
        /// </remarks>
        private sealed class PushGate
        {
            private int _inFlight;

            /// <summary>The semaphore that serializes the pushes of one session and playlist.</summary>
            public SemaphoreSlim Semaphore { get; } = new(1, 1);

            /// <summary>The number of pushes that have claimed this gate and not finished.</summary>
            public int InFlight => Volatile.Read(ref _inFlight);

            /// <summary>Registers a push that is about to wait on, or holds, the semaphore.</summary>
            public void Claim()
                => Interlocked.Increment(ref _inFlight);

            /// <summary>Removes the registration of a finished push.</summary>
            public void Unclaim()
                => Interlocked.Decrement(ref _inFlight);
        }
    }
}
