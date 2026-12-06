using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.SmartLists.Core.Enums;
using Jellyfin.Plugin.SmartLists.Core.Models;
using Jellyfin.Plugin.SmartLists.Core.Shuffle;
using Jellyfin.Plugin.SmartLists.Services.Playlists;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Controller.SyncPlay;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SmartLists.Services.Shared
{
    /// <summary>
    /// Hosted service that keeps round-based shuffle playback going: it consumes the played
    /// item from the round and pushes the next items into the session's play queue.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Any playback stop of a round item counts, whether the item played to completion
    /// or was skipped, because Jellyfin does not expose the source playlist. Consumption
    /// is idempotent: a second stop event for the same item in the same round does nothing.
    /// </para>
    /// <para>
    /// Two events drive the push: <c>PlaybackStart</c> tops up a queue that is about to run
    /// out, and <c>PlaybackStopped</c> catches the queue-exhausted case. Both only push into
    /// the session that reported the event, and only for a user mapped to the playlist.
    /// </para>
    /// <para>
    /// The session event handler is fire-and-forget: it starts a background task with a
    /// full try/catch so it never blocks or crashes the session manager.
    /// </para>
    /// </remarks>
    public class ShufflePlaybackHostedService : IHostedService, IDisposable
    {
        private readonly IServiceProvider _serviceProvider;
        private readonly ILogger<ShufflePlaybackHostedService> _logger;
        private ISessionManager? _sessionManager;
        private readonly CancellationTokenSource _cts = new();
        private bool _disposed;

        /// <summary>
        /// How long the end-of-queue push waits before sending. The client is still tearing down its
        /// player when it reports the stop that ended the queue; a play command that arrives inside
        /// that window is resolved and then discarded with the teardown, so the stream silently dies
        /// at the round boundary. Waiting lets the client become idle, after which the append is
        /// accepted and playback restarts (spec 9).
        /// </summary>
        private static readonly TimeSpan EndOfQueueSettleDelay = TimeSpan.FromSeconds(2);

        /// <summary>
        /// How long a boundary push waits before checking whether the session actually started and,
        /// if it is still idle, repeating the command. Jellyfin Web can drop a play command that
        /// arrives while it switches from its player to the details page, leaving the session idle
        /// with the new round queued but not playing.
        /// </summary>
        private static readonly TimeSpan EndOfQueueRetryDelay = TimeSpan.FromSeconds(2);

        /// <summary>The number of times a boundary push is repeated while the session stays idle.</summary>
        private const int EndOfQueueRetryCount = 2;

        /// <summary>
        /// The round-based playlists of the last successful store read. A failed read only rules the
        /// push out, so consumption falls back to this snapshot; the snapshot is replaced as a whole,
        /// which keeps concurrent events on a consistent list.
        /// </summary>
        private SmartPlaylistDto[] _lastRoundPlaylists = [];

        /// <summary>
        /// Initializes a new instance of the <see cref="ShufflePlaybackHostedService"/> class.
        /// </summary>
        /// <param name="serviceProvider">The service provider used to resolve Jellyfin services.</param>
        /// <param name="logger">Logger for diagnostics.</param>
        public ShufflePlaybackHostedService(IServiceProvider serviceProvider, ILogger<ShufflePlaybackHostedService> logger)
        {
            _serviceProvider = serviceProvider;
            _logger = logger;
        }

        /// <summary>
        /// Starts the service and subscribes to session playback-start and playback-stop events.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A completed task.</returns>
        public Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                _logger.LogInformation("Starting SmartLists ShufflePlaybackHostedService...");

                _sessionManager = _serviceProvider.GetRequiredService<ISessionManager>();
                _sessionManager.PlaybackStart += OnPlaybackStart;
                _sessionManager.PlaybackStopped += OnPlaybackStopped;

                _logger.LogInformation("SmartLists ShufflePlaybackHostedService started successfully");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to start ShufflePlaybackHostedService");
            }

            return Task.CompletedTask;
        }

        /// <summary>
        /// Stops the service by disposing it.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A completed task.</returns>
        public Task StopAsync(CancellationToken cancellationToken)
        {
            Dispose();
            return Task.CompletedTask;
        }

        // Jellyfin 12 reports a playback start with PlaybackProgressEventArgs.
        private void OnPlaybackStart(object? sender, PlaybackProgressEventArgs e)
        {
            // Fire-and-forget: the session manager must never be blocked, and
            // HandlePlaybackStartedAsync catches all of its own exceptions.
            _ = Task.Run(() => HandlePlaybackStartedAsync(e));
        }

        private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
        {
            // Fire-and-forget: the session manager must never be blocked, and
            // HandlePlaybackStoppedAsync catches all of its own exceptions.
            _ = Task.Run(() => HandlePlaybackStoppedAsync(e));
        }

        private async Task HandlePlaybackStartedAsync(PlaybackProgressEventArgs e)
        {
            try
            {
                if (e.Item is null || _disposed)
                {
                    return;
                }

                var shuffleService = _serviceProvider.GetRequiredService<ShuffleService>();
                var pusher = _serviceProvider.GetRequiredService<ShuffleQueuePusher>();

                var targets = await ResolveSessionTargetsAsync(e.Session, e.Item.Id, ShufflePushTrigger.Start).ConfigureAwait(false);
                if (targets.User is null || targets.MappedPlaylists.Count == 0)
                {
                    // The reason is already logged by ResolveSessionTargetsAsync.
                    return;
                }

                // A start event never means "played to completion", and the planner decides
                // whether the started item and the queue length justify a top-up.
                var inSyncPlayGroup = IsInSyncPlayGroup(targets.User.Id);

                foreach (var dto in targets.MappedPlaylists)
                {
                    // Checked before GetUpcomingAsync, which takes the (playlist, user) lock and
                    // rebuilds the window: that work is wasted when keep-playing is off.
                    if (!dto.ShuffleAutoContinue)
                    {
                        SkipPush(dto.Name, ShufflePushTrigger.Start, "auto-continue disabled");
                        continue;
                    }

                    try
                    {
                        var upcoming = await shuffleService.GetUpcomingAsync(dto, targets.User, _cts.Token).ConfigureAwait(false);

                        await PushAsync(
                            pusher,
                            e.Session,
                            targets.Facts,
                            e.Item.Id,
                            inSyncPlayGroup,
                            dto,
                            upcoming.RoundNumber,
                            upcoming.ItemIds,
                            ShufflePushTrigger.Start,
                            upcoming.ItemIds.Contains(e.Item.Id),
                            playedToCompletion: false).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        // Server shutdown or cancellation: let the outer handler deal with it.
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to continue shuffle playback for playlist '{PlaylistName}' after playback started; continuing with the remaining playlists.", dto.Name);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Server shutdown or cancellation; nothing to do.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to continue shuffle playback after playback started for item {ItemId}.", e.Item?.Id);
            }
        }

        private async Task HandlePlaybackStoppedAsync(PlaybackStopEventArgs e)
        {
            try
            {
                if (e.Item is null || _disposed)
                {
                    return;
                }

                var shuffleService = _serviceProvider.GetRequiredService<ShuffleService>();
                var pusher = _serviceProvider.GetRequiredService<ShuffleQueuePusher>();

                var targets = await ResolveSessionTargetsAsync(e.Session, e.Item.Id, ShufflePushTrigger.EndOfQueue).ConfigureAwait(false);

                var users = BuildUsers(e);
                var sessionUserId = targets.User?.Id ?? Guid.Empty;
                var sessionResults = new List<(SmartPlaylistDto Dto, ShuffleConsumeResult Result)>();

                foreach (var dto in targets.RoundPlaylists)
                {
                    foreach (var user in users)
                    {
                        if (!IsUserMappedToPlaylist(dto, user))
                        {
                            continue;
                        }

                        try
                        {
                            // Consumption is not gated on PlayedToCompletion: a skipped item is
                            // still played from the round.
                            var result = await shuffleService.ConsumeAsync(dto, user, e.Item.Id, _cts.Token).ConfigureAwait(false);
                            if (result.Consumed)
                            {
                                _logger.LogInformation("Consumed shuffle item {ItemId} from playlist '{PlaylistName}' for user {UserId}.", e.Item.Id, dto.Name, user.Id);
                            }

                            // Remember the result of the session user only: the push must never
                            // consume the same item a second time.
                            if (user.Id == sessionUserId)
                            {
                                sessionResults.Add((dto, result));
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            // Server shutdown or cancellation: let the outer handler deal with it.
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to consume shuffle item {ItemId} from playlist '{PlaylistName}' for user {UserId}; continuing with the remaining playlists.", e.Item.Id, dto.Name, user.Id);
                        }
                    }
                }

                if (targets.User is null || targets.MappedPlaylists.Count == 0)
                {
                    // ResolveSessionTargetsAsync already logged the reason.
                    return;
                }

                if (sessionResults.Count == 0)
                {
                    SkipPush(null, ShufflePushTrigger.EndOfQueue, $"the playback-stop event did not report session user {targets.User.Id}, so no round window was consumed for them");
                    return;
                }

                var inSyncPlayGroup = IsInSyncPlayGroup(targets.User.Id);

                var pushes = new List<(SmartPlaylistDto Dto, ShuffleConsumeResult Result)>();
                foreach (var (dto, result) in sessionResults)
                {
                    // Only a round item that this stop consumed, or that this round already consumed,
                    // may extend the round: the window of an untouched round is still the whole round,
                    // and pushing it for an unrelated item would hijack the session. The already
                    // consumed case covers the duplicate stop of the round's last item, which Jellyfin
                    // reports when the session is torn down.
                    if (!ShuffleStopGate.ShouldPushOnStop(targets.Facts, result.Consumed, result.AlreadyConsumed, e.PlayedToCompletion, out var skipReason))
                    {
                        SkipPush(dto.Name, ShufflePushTrigger.EndOfQueue, skipReason);
                        continue;
                    }

                    if (!result.Consumed)
                    {
                        _logger.LogDebug(
                            "Shuffle item {ItemId} was already consumed from playlist '{PlaylistName}' for user {UserId}; continuing the round anyway.",
                            e.Item.Id,
                            dto.Name,
                            targets.User.Id);
                    }

                    pushes.Add((dto, result));
                }

                if (pushes.Count == 0)
                {
                    return;
                }

                // Jellyfin Web is still tearing down the player while it handles the stop that ended the
                // queue. A play command that arrives inside that window is resolved (the client fetches
                // the ids) and then discarded when the teardown completes, so the stream silently dies
                // at the boundary. Let the client become idle first: it then accepts the append and
                // restarts playback (spec 9). This wait is once per stopped event, not per playlist.
                await Task.Delay(EndOfQueueSettleDelay, _cts.Token).ConfigureAwait(false);

                var delivered = new List<(SmartPlaylistDto Dto, ShuffleConsumeResult Result)>();
                foreach (var (dto, result) in pushes)
                {
                    try
                    {
                        var sent = await PushAsync(
                            pusher,
                            e.Session,
                            targets.Facts,
                            e.Item.Id,
                            inSyncPlayGroup,
                            dto,
                            result.RoundNumber,
                            result.Window,
                            ShufflePushTrigger.EndOfQueue,
                            startedItemIsUpcoming: true,
                            e.PlayedToCompletion).ConfigureAwait(false);

                        if (sent)
                        {
                            delivered.Add((dto, result));
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // Server shutdown or cancellation: let the outer handler deal with it.
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to continue shuffle playback for playlist '{PlaylistName}' after playback stopped; continuing with the remaining playlists.", dto.Name);
                    }
                }

                if (delivered.Count == 0 || e.Session is null)
                {
                    return;
                }

                // A delivered command is not playback. Jellyfin Web can still discard it while it moves
                // from its player to the details page, leaving the session idle with the new round
                // queued but silent. Re-send the batch while the session stays idle; a session that is
                // already playing - our batch or the user's own choice - ends the retries.
                for (var attempt = 0; attempt < EndOfQueueRetryCount; attempt++)
                {
                    await Task.Delay(EndOfQueueRetryDelay, _cts.Token).ConfigureAwait(false);

                    if (!IsSessionIdle(e.Session.Id))
                    {
                        return;
                    }

                    foreach (var (dto, result) in delivered)
                    {
                        try
                        {
                            await PushAsync(
                                pusher,
                                e.Session,
                                targets.Facts,
                                e.Item.Id,
                                inSyncPlayGroup,
                                dto,
                                result.RoundNumber,
                                result.Window,
                                ShufflePushTrigger.EndOfQueue,
                                startedItemIsUpcoming: true,
                                e.PlayedToCompletion,
                                forceRetry: true).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            // Server shutdown or cancellation: let the outer handler deal with it.
                            throw;
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Failed to continue shuffle playback for playlist '{PlaylistName}' after playback stopped; continuing with the remaining playlists.", dto.Name);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Server shutdown or cancellation; nothing to do.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to consume shuffle item {ItemId} after playback stopped.", e.Item?.Id);
            }
        }

        /// <summary>
        /// Resolves the playlists a playback event may push into, from the session that reported it.
        /// </summary>
        /// <param name="session">The session of the event. Null when the event carries none.</param>
        /// <param name="itemId">The item the event is about, used to locate it in the session queue.</param>
        /// <param name="trigger">The trigger the caller is about to push with, for diagnostics.</param>
        /// <returns>The round-based playlists, the session user and the queue facts. Never null.</returns>
        /// <remarks>
        /// <para>
        /// Every reason that rules a push out is logged so the Jellyfin log explains why playback
        /// stopped on its own. The consumption fan-out over <see cref="BuildUsers"/> still uses
        /// <see cref="SessionTargets.RoundPlaylists"/> when the session itself is unusable.
        /// </para>
        /// <para>
        /// The playlist read is a push concern only: a failure reports "no push target" instead of
        /// throwing, and consumption falls back to the last successfully read round-based playlists,
        /// so a transient store failure never loses a played item.
        /// </para>
        /// </remarks>
        private async Task<SessionTargets> ResolveSessionTargetsAsync(SessionInfo? session, Guid itemId, ShufflePushTrigger trigger)
        {
            List<SmartPlaylistDto> roundPlaylists;
            try
            {
                var playlistStore = _serviceProvider.GetRequiredService<PlaylistStore>();
                var playlists = await playlistStore.GetAllAsync().ConfigureAwait(false);
                roundPlaylists = playlists.Where(dto => dto.Enabled && dto.ShuffleMode == ShuffleMode.RoundBased).ToList();
                _lastRoundPlaylists = roundPlaylists.ToArray();
            }
            catch (Exception ex)
            {
                // A failed read only removes the push target: consumption still runs against the last
                // snapshot, and ConsumeAsync re-reads the playlist itself before it changes any state.
                roundPlaylists = _lastRoundPlaylists.ToList();
                if (roundPlaylists.Count == 0)
                {
                    _logger.LogDebug(ex, "Failed to read the playlist configurations for the {Trigger} trigger; no shuffle target and no snapshot to consume from.", trigger);
                    return new SessionTargets([], null, [], ShuffleSessionFacts.Extract(session?.NowPlayingQueue, itemId));
                }

                _logger.LogWarning(ex, "Failed to read the playlist configurations for the {Trigger} trigger; consuming against the last known round-based playlists and skipping the push.", trigger);
                return new SessionTargets(roundPlaylists, null, [], ShuffleSessionFacts.Extract(session?.NowPlayingQueue, itemId));
            }

            // Without a round-based playlist there is no shuffle decision to explain, so plain
            // playback stays quiet here.
            if (roundPlaylists.Count == 0)
            {
                _logger.LogDebug("No enabled round-based shuffle playlist exists; nothing to push for the {Trigger} trigger.", trigger);
                return new SessionTargets(roundPlaylists, null, [], ShuffleSessionFacts.Extract(null, itemId));
            }

            if (session is null)
            {
                SkipPush(null, trigger, "the playback event carried no session to push into");
                return new SessionTargets(roundPlaylists, null, [], ShuffleSessionFacts.Extract(null, itemId));
            }

            var facts = ShuffleSessionFacts.Extract(session.NowPlayingQueue, itemId);

            if (session.UserId == Guid.Empty)
            {
                SkipPush(null, trigger, $"session {session.Id} has no user, so no playlist is mapped to it");
                return new SessionTargets(roundPlaylists, null, [], facts);
            }

            User? user = null;
            try
            {
                var userManager = _serviceProvider.GetRequiredService<IUserManager>();
                user = userManager.GetUserById(session.UserId);
            }
            catch (Exception ex)
            {
                // Consumption must not depend on this lookup: a user read failure only rules the
                // push out, so report it as "no push target" instead of throwing into the handler.
                _logger.LogDebug(ex, "Failed to read session user {UserId} for the {Trigger} trigger.", session.UserId, trigger);
            }

            if (user is null)
            {
                SkipPush(null, trigger, $"session user {session.UserId} is not available");
                return new SessionTargets(roundPlaylists, null, [], facts);
            }

            var mapped = roundPlaylists.Where(dto => IsUserMappedToPlaylist(dto, user)).ToList();
            if (mapped.Count == 0)
            {
                SkipPush(null, trigger, $"no round-based shuffle playlist is mapped to session user {user.Id}");
            }

            return new SessionTargets(roundPlaylists, user, mapped, facts);
        }

        private async Task<bool> PushAsync(
            ShuffleQueuePusher pusher,
            SessionInfo? session,
            ShuffleSessionFacts facts,
            Guid currentItemId,
            bool inSyncPlayGroup,
            SmartPlaylistDto dto,
            int roundNumber,
            IReadOnlyList<Guid> upcoming,
            ShufflePushTrigger trigger,
            bool startedItemIsUpcoming,
            bool playedToCompletion,
            bool forceRetry = false)
        {
            if (session is null)
            {
                SkipPush(dto.Name, trigger, "the playback event carried no session to push into");
                return false;
            }

            // The stop path has already run ShuffleStopGate over these facts, so the decision here
            // is only about what the event itself can address.
            if (!Guid.TryParse(dto.Id, out var playlistId))
            {
                SkipPush(dto.Name, trigger, "the playlist identifier is invalid");
                return false;
            }

            return await pusher.PushAsync(
                new ShufflePushRequest(
                    session.Id,
                    playlistId,
                    dto.Name,
                    roundNumber,
                    trigger,
                    facts,
                    currentItemId,
                    upcoming,
                    dto.ShuffleAutoContinue,
                    inSyncPlayGroup,
                    session.SupportsMediaControl,
                    startedItemIsUpcoming,
                    playedToCompletion,
                    forceRetry),
                _cts.Token).ConfigureAwait(false);
        }

        /// <summary>
        /// Whether the session exists and is not playing anything, which is the state in which a
        /// boundary push must be repeated.
        /// </summary>
        /// <param name="sessionId">The session to look up.</param>
        /// <returns><c>true</c> when the session is present and has no current item; <c>false</c> when it
        /// is playing something or has disappeared.</returns>
        private bool IsSessionIdle(string sessionId)
        {
            var session = _sessionManager?.Sessions
                .FirstOrDefault(candidate => string.Equals(candidate.Id, sessionId, StringComparison.OrdinalIgnoreCase));

            return session is not null && session.NowPlayingItem is null;
        }

        /// <summary>
        /// Reports why a push did not happen.
        /// </summary>
        /// <param name="playlistName">The playlist the push was meant for, or null when the session
        /// itself was not a push target.</param>
        /// <param name="trigger">The playback event that would have pushed.</param>
        /// <param name="reason">The decision text.</param>
        /// <remarks>
        /// A playlist-scoped skip stays at <c>Information</c> - that is one of the three decisions the
        /// log is meant to show. Session-level "not targeted" notes are routine on a household server
        /// and stay at <c>Debug</c>.
        /// </remarks>
        private void SkipPush(string? playlistName, ShufflePushTrigger trigger, string reason)
        {
            if (playlistName is not null)
            {
                _logger.LogInformation("Skipped shuffle push for playlist '{PlaylistName}': {Reason}.", playlistName, reason);
                return;
            }

            _logger.LogDebug("Skipped shuffle push for the {Trigger} trigger: {Reason}.", trigger, reason);
        }

        /// <summary>
        /// Reads whether the user belongs to a SyncPlay group, failing safe towards not pushing.
        /// </summary>
        /// <param name="userId">The session's user identifier.</param>
        /// <returns><c>true</c> when the user is in a group or the membership cannot be read.</returns>
        /// <remarks>
        /// A SyncPlay group owns its queue through <c>SyncPlayManager.HandleRequest</c>, so a play
        /// command here would fight it. The plugin never creates or joins a group.
        /// </remarks>
        private bool IsInSyncPlayGroup(Guid userId)
        {
            try
            {
                var syncPlayManager = _serviceProvider.GetService<ISyncPlayManager>();
                if (syncPlayManager is null)
                {
                    _logger.LogDebug("The SyncPlay manager is unavailable; assuming user {UserId} is in a SyncPlay group.", userId);
                    return true;
                }

                return syncPlayManager.IsUserActive(userId);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to read the SyncPlay state of user {UserId}; assuming they are in a SyncPlay group.", userId);
                return true;
            }
        }

        private List<User> BuildUsers(PlaybackStopEventArgs e)
        {
            var users = (e.Users ?? []).Where(static user => user is not null).ToList();

            if (users.Count == 0 && e.Session is not null && e.Session.UserId != Guid.Empty)
            {
                try
                {
                    var userManager = _serviceProvider.GetRequiredService<IUserManager>();
                    var sessionUser = userManager.GetUserById(e.Session.UserId);
                    if (sessionUser is not null)
                    {
                        users.Add(sessionUser);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Failed to read the session user of the stopped playback for item {ItemId}; consumption continues with the reported users.", e.Item?.Id);
                }
            }

            return users;
        }

        private static bool IsUserMappedToPlaylist(SmartPlaylistDto dto, User user)
        {
            if (dto.UserPlaylists is { Count: > 0 })
            {
                return dto.UserPlaylists.Any(mapping => Guid.TryParse(mapping.UserId, out var mappedUserId) && mappedUserId == user.Id);
            }

            if (Guid.TryParse(dto.UserId, out var ownerUserId))
            {
                return ownerUserId == user.Id;
            }

            return true;
        }

        /// <summary>
        /// The outcome of resolving a playback event against the stored playlists.
        /// </summary>
        /// <param name="RoundPlaylists">Every enabled round-based playlist, used for consumption.</param>
        /// <param name="User">The session's user, or null when the event cannot be attributed to one.</param>
        /// <param name="MappedPlaylists">The round-based playlists mapped to <paramref name="User"/>.</param>
        /// <param name="Facts">The session queue relative to the event's item.</param>
        private sealed record SessionTargets(
            List<SmartPlaylistDto> RoundPlaylists,
            User? User,
            List<SmartPlaylistDto> MappedPlaylists,
            ShuffleSessionFacts Facts);

        /// <summary>
        /// Disposes the hosted service: unsubscribes from session events first, then
        /// cancels and disposes the cancellation token source.
        /// </summary>
        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            if (_sessionManager is not null)
            {
                _sessionManager.PlaybackStart -= OnPlaybackStart;
                _sessionManager.PlaybackStopped -= OnPlaybackStopped;
                _sessionManager = null;
            }

            _cts.Cancel();
            _cts.Dispose();
        }
    }
}
