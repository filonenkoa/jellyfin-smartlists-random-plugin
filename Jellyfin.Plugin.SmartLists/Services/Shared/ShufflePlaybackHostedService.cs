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
                    try
                    {
                        var upcoming = await shuffleService.GetUpcomingAsync(dto, targets.User, _cts.Token).ConfigureAwait(false);

                        await PushAsync(
                            pusher,
                            e.Session,
                            targets.Facts,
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

                if (targets.User is null || targets.MappedPlaylists.Count == 0 || sessionResults.Count == 0)
                {
                    // Either nothing is mapped to this session's user, or the session user was
                    // not part of the stop event, so there is no consumed window to push.
                    return;
                }

                var inSyncPlayGroup = IsInSyncPlayGroup(targets.User.Id);

                foreach (var (dto, result) in sessionResults)
                {
                    try
                    {
                        await PushAsync(
                            pusher,
                            e.Session,
                            targets.Facts,
                            inSyncPlayGroup,
                            dto,
                            result.RoundNumber,
                            result.Window,
                            ShufflePushTrigger.EndOfQueue,
                            startedItemIsUpcoming: true,
                            e.PlayedToCompletion).ConfigureAwait(false);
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
        /// Every reason that rules a push out is logged at <c>Information</c> so the Jellyfin log
        /// explains why playback stopped on its own. The consumption fan-out over
        /// <see cref="BuildUsers"/> still uses <see cref="SessionTargets.RoundPlaylists"/> when
        /// the session itself is unusable.
        /// </remarks>
        private async Task<SessionTargets> ResolveSessionTargetsAsync(SessionInfo? session, Guid itemId, ShufflePushTrigger trigger)
        {
            var playlistStore = _serviceProvider.GetRequiredService<PlaylistStore>();
            var playlists = await playlistStore.GetAllAsync().ConfigureAwait(false);
            var roundPlaylists = playlists.Where(dto => dto.Enabled && dto.ShuffleMode == ShuffleMode.RoundBased).ToList();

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

            var userManager = _serviceProvider.GetRequiredService<IUserManager>();
            var user = userManager.GetUserById(session.UserId);
            if (user is null)
            {
                SkipPush(null, trigger, $"session user {session.UserId} no longer exists");
                return new SessionTargets(roundPlaylists, null, [], facts);
            }

            var mapped = roundPlaylists.Where(dto => IsUserMappedToPlaylist(dto, user)).ToList();
            if (mapped.Count == 0)
            {
                SkipPush(null, trigger, $"no round-based shuffle playlist is mapped to session user {user.Id}");
            }

            return new SessionTargets(roundPlaylists, user, mapped, facts);
        }

        private async Task PushAsync(
            ShuffleQueuePusher pusher,
            SessionInfo? session,
            ShuffleSessionFacts facts,
            bool inSyncPlayGroup,
            SmartPlaylistDto dto,
            int roundNumber,
            IReadOnlyList<Guid> upcoming,
            ShufflePushTrigger trigger,
            bool startedItemIsUpcoming,
            bool playedToCompletion)
        {
            if (session is null)
            {
                SkipPush(dto.Name, trigger, "the playback event carried no session to push into");
                return;
            }

            // The end-of-queue net only fires once the client has nothing left to play; pushing
            // earlier would duplicate what the client already queued itself.
            if (trigger == ShufflePushTrigger.EndOfQueue && facts.QueueRemaining != 0)
            {
                SkipPush(dto.Name, trigger, $"session queue still has {facts.QueueRemaining} items left");
                return;
            }

            if (!Guid.TryParse(dto.Id, out var playlistId))
            {
                SkipPush(dto.Name, trigger, "the playlist identifier is invalid");
                return;
            }

            await pusher.PushAsync(
                new ShufflePushRequest(
                    session.Id,
                    playlistId,
                    dto.Name,
                    roundNumber,
                    trigger,
                    facts,
                    upcoming,
                    dto.ShuffleAutoContinue,
                    inSyncPlayGroup,
                    session.SupportsMediaControl,
                    startedItemIsUpcoming,
                    playedToCompletion),
                _cts.Token).ConfigureAwait(false);
        }

        private void SkipPush(string? playlistName, ShufflePushTrigger trigger, string reason)
        {
            if (playlistName is not null)
            {
                _logger.LogInformation("Skipped shuffle push for playlist '{PlaylistName}': {Reason}.", playlistName, reason);
                return;
            }

            _logger.LogInformation("Skipped shuffle push for the {Trigger} trigger: {Reason}.", trigger, reason);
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
                var userManager = _serviceProvider.GetRequiredService<IUserManager>();
                var sessionUser = userManager.GetUserById(e.Session.UserId);
                if (sessionUser is not null)
                {
                    users.Add(sessionUser);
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
