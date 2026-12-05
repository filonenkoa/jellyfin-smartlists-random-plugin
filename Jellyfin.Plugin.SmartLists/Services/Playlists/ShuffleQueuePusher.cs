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
    /// <param name="Facts">The session's queue facts relative to the item currently playing.</param>
    /// <param name="Upcoming">The unplayed items of the current round, in round order.</param>
    /// <param name="AutoContinueEnabled">Whether the playlist keeps playing on its own.</param>
    /// <param name="InSyncPlayGroup">Whether the session's user belongs to a SyncPlay group.</param>
    /// <param name="SupportsMediaControl">Whether the session accepts play commands.</param>
    /// <param name="StartedItemIsUpcoming">Start trigger only: the item that just began is in <paramref name="Upcoming"/>.</param>
    /// <param name="PlayedToCompletion">EndOfQueue trigger only: the item played to its end.</param>
    public sealed record ShufflePushRequest(
        string SessionId,
        Guid PlaylistId,
        string PlaylistName,
        int RoundNumber,
        ShufflePushTrigger Trigger,
        ShuffleSessionFacts Facts,
        IReadOnlyList<Guid> Upcoming,
        bool AutoContinueEnabled,
        bool InSyncPlayGroup,
        bool SupportsMediaControl,
        bool StartedItemIsUpcoming,
        bool PlayedToCompletion);

    /// <summary>
    /// Pushes shuffle batches into a live session's play queue, remembering per session and playlist
    /// what has already been sent in the current round so a round is never queued twice.
    /// </summary>
    /// <remarks>
    /// The decision itself belongs to <see cref="ShuffleQueuePlanner"/>; this class only adds the
    /// memory the planner cannot hold, plus the send. Identifiers are recorded after a delivered send
    /// only, so a failed or undelivered push is retried on the next playback event. Every step is
    /// serialized per session and playlist, and nothing escapes as an exception.
    /// </remarks>
    public sealed class ShuffleQueuePusher
    {
        /// <summary>Top up the queue once this many items are left.</summary>
        public const int TopUpThreshold = 5;

        /// <summary>The maximum number of identifiers to send in one command.</summary>
        public const int MaxBatchSize = 50;

        /// <summary>The maximum number of sessions to remember. Beyond it the least recently used are dropped.</summary>
        public const int MaxTrackedSessions = 100;

        private readonly IPlayCommandSender _sender;
        private readonly Func<Guid, bool> _isEpisode;
        private readonly ILogger<ShuffleQueuePusher> _logger;
        private readonly ConcurrentDictionary<string, LedgerEntry> _ledger = new();
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new();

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
            var acquired = false;
            SemaphoreSlim? gate = null;

            try
            {
                var key = LedgerKey(request.SessionId, request.PlaylistId);
                gate = _gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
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
                if (acquired && gate is not null)
                {
                    gate.Release();
                }
            }
        }

        private static string LedgerKey(string sessionId, Guid playlistId)
            => $"{sessionId:N}:{playlistId:N}";

        private static string SafeSessionId(ShufflePushRequest request)
            => request?.SessionId ?? "unknown";

        private static string SafePlaylistName(ShufflePushRequest request)
            => request?.PlaylistName ?? "unknown";

        private async Task<bool> PushWithinGateAsync(
            ShufflePushRequest request,
            string key,
            CancellationToken cancellationToken)
        {
            var alreadyPushed = LoadLedger(key, request.RoundNumber);

            var plan = ShuffleQueuePlanner.Plan(new ShuffleQueuePlanInput(
                request.Trigger,
                request.Upcoming,
                request.Facts.AheadIds,
                alreadyPushed,
                request.Facts.QueueRemaining,
                request.Facts.QueueIds.Count,
                TopUpThreshold,
                Math.Max(1, MaxBatchSize),
                request.AutoContinueEnabled,
                request.InSyncPlayGroup,
                request.SupportsMediaControl,
                request.StartedItemIsUpcoming,
                request.PlayedToCompletion));

            if (plan.SkipReason is not null)
            {
                _logger.LogInformation(
                    "Skipped shuffle push for playlist '{PlaylistName}': {Reason}.",
                    request.PlaylistName,
                    plan.SkipReason);
                return false;
            }

            // Jellyfin replaces a one-item request whose item is an episode with the rest of the
            // series, so the pushed item would not play in shuffle order. Two or more items are sent
            // as requested. The lookup can fail, so it stays inside the guarded region of PushAsync.
            if (plan.ItemIds.Count == 1 && _isEpisode(plan.ItemIds[0]))
            {
                _logger.LogInformation(
                    "Skipped shuffle push for playlist '{PlaylistName}': single-episode batch would be expanded by Jellyfin.",
                    request.PlaylistName);
                return false;
            }

            var delivered = await _sender
                .SendAsync(request.SessionId, plan.ItemIds, PlayCommand.PlayLast, cancellationToken)
                .ConfigureAwait(false);

            if (!delivered)
            {
                // Nothing entered the queue, so nothing is recorded and the next event retries the batch.
                _logger.LogInformation(
                    "Skipped shuffle push for playlist '{PlaylistName}': session {SessionId} reported no delivery.",
                    request.PlaylistName,
                    request.SessionId);
                return false;
            }

            // Merged rather than overwritten: a concurrent round-2 event must not drop the identifiers
            // this round already pushed.
            var merged = new HashSet<Guid>(alreadyPushed);
            foreach (var itemId in plan.ItemIds)
            {
                merged.Add(itemId);
            }

            _ledger[key] = new LedgerEntry(request.RoundNumber, merged, DateTime.UtcNow);
            TrimLedger();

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
                return;
            }

            foreach (var pair in _ledger
                .OrderBy(entry => entry.Value.LastUsedUtc)
                .ThenBy(entry => entry.Key, StringComparer.Ordinal)
                .Take(excess)
                .ToList())
            {
                _ledger.TryRemove(pair.Key, out _);
            }

            // A gate is only needed while its ledger entry exists; dropping stale gates keeps the
            // per-session bookkeeping bounded as well.
            foreach (var gate in _gates.Where(entry => !_ledger.ContainsKey(entry.Key)).ToList())
            {
                _gates.TryRemove(gate.Key, out _);
            }
        }

        private sealed record LedgerEntry(int RoundNumber, HashSet<Guid> Pushed, DateTime LastUsedUtc);
    }
}
