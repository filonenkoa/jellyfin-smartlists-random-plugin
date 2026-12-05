using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.SmartLists.Core.Enums;
using Jellyfin.Plugin.SmartLists.Core.Models;
using Jellyfin.Plugin.SmartLists.Services.Playlists;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SmartLists.Services.Shared
{
    /// <summary>
    /// Hosted service that consumes round-based shuffle items when playback stops.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Any playback stop of a round item counts, whether the item played to completion
    /// or was skipped, because Jellyfin does not expose the source playlist. Consumption
    /// is idempotent: a second stop event for the same item in the same round does nothing.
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
        /// Starts the service and subscribes to session playback-stop events.
        /// </summary>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A completed task.</returns>
        public Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                _logger.LogInformation("Starting SmartLists ShufflePlaybackHostedService...");

                _sessionManager = _serviceProvider.GetRequiredService<ISessionManager>();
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

        private void OnPlaybackStopped(object? sender, PlaybackStopEventArgs e)
        {
            // Fire-and-forget: the session manager must never be blocked, and
            // HandlePlaybackStoppedAsync catches all of its own exceptions.
            _ = Task.Run(() => HandlePlaybackStoppedAsync(e));
        }

        private async Task HandlePlaybackStoppedAsync(PlaybackStopEventArgs e)
        {
            try
            {
                if (e.Item is null || _disposed)
                {
                    return;
                }

                var users = BuildUsers(e);
                if (users.Count == 0)
                {
                    return;
                }

                var playlistStore = _serviceProvider.GetRequiredService<PlaylistStore>();
                var shuffleService = _serviceProvider.GetRequiredService<ShuffleService>();
                var playlists = await playlistStore.GetAllAsync().ConfigureAwait(false);

                foreach (var dto in playlists)
                {
                    if (!dto.Enabled || dto.ShuffleMode != ShuffleMode.RoundBased)
                    {
                        continue;
                    }

                    foreach (var user in users)
                    {
                        if (!IsUserMappedToPlaylist(dto, user))
                        {
                            continue;
                        }

                        try
                        {
                            var result = await shuffleService.ConsumeAsync(dto, user, e.Item.Id, _cts.Token).ConfigureAwait(false);
                            if (result.Consumed)
                            {
                                _logger.LogDebug("Consumed shuffle item {ItemId} from playlist '{PlaylistName}' for user {UserId}.", e.Item.Id, dto.Name, user.Id);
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
                _sessionManager.PlaybackStopped -= OnPlaybackStopped;
                _sessionManager = null;
            }

            _cts.Cancel();
            _cts.Dispose();
        }
    }
}
