using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.SmartLists.Core.Enums;
using Jellyfin.Plugin.SmartLists.Core.Models;
using Jellyfin.Plugin.SmartLists.Core.Shuffle;
using Jellyfin.Plugin.SmartLists.Services.Shared;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SmartLists.Services.Playlists
{
    /// <summary>
    /// Service that serializes round-based shuffle state access per (playlist, user)
    /// and rewrites Jellyfin playlists after items are consumed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// All state access is serialized with a per-<c>(playlistId, userId)</c> lock so that a
    /// refresh and a playback stop cannot race to write an older window over a newer one.
    /// The lock dictionary is an instance field on the singleton service, which makes it
    /// global to the plugin; every consumer must share the same singleton instance.
    /// </para>
    /// <para>
    /// Refresh paths hold the lock across <see cref="ReconcileCoreAsync"/>, the state save,
    /// and the Jellyfin <c>LinkedChildren</c> write. <see cref="ConsumeAsync"/> acquires the
    /// same lock internally.
    /// </para>
    /// </remarks>
    public sealed class ShuffleService : IDisposable
    {
        private readonly ISmartListFileSystem _fileSystem;
        private readonly ShuffleStateStore _stateStore;
        private readonly PlaylistStore _playlistStore;
        private readonly ILibraryManager _libraryManager;
        private readonly ILogger<ShuffleService> _logger;
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

        /// <summary>
        /// Initializes a new instance of the <see cref="ShuffleService"/> class.
        /// </summary>
        /// <param name="fileSystem">The file system used to resolve shuffle state paths.</param>
        /// <param name="stateStore">The store used to persist shuffle state.</param>
        /// <param name="playlistStore">The store used to reload the current playlist configuration under the lock.</param>
        /// <param name="libraryManager">The Jellyfin library manager used to resolve playlists and items.</param>
        /// <param name="logger">Logger for diagnostics.</param>
        public ShuffleService(
            ISmartListFileSystem fileSystem,
            ShuffleStateStore stateStore,
            PlaylistStore playlistStore,
            ILibraryManager libraryManager,
            ILogger<ShuffleService> logger)
        {
            _fileSystem = fileSystem;
            _stateStore = stateStore;
            _playlistStore = playlistStore;
            _libraryManager = libraryManager;
            _logger = logger;
        }

        /// <summary>
        /// Acquires the shuffle lock for a playlist and user.
        /// </summary>
        /// <param name="playlistId">The smart playlist identifier.</param>
        /// <param name="userId">The user identifier.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>
        /// A releaser that must be disposed to release the lock. Disposing the releaser is
        /// idempotent: releasing more than once releases the lock only once.
        /// </returns>
        public async Task<IAsyncDisposable> AcquireLockAsync(Guid playlistId, Guid userId, CancellationToken cancellationToken)
        {
            var key = BuildLockKey(playlistId, userId);
            var semaphore = _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new LockReleaser(semaphore);
        }

        /// <summary>
        /// Reconciles the persisted shuffle state with the current candidate set and returns
        /// the visible window. This method assumes the caller already holds the lock for the
        /// same (playlist, user) pair; it never acquires the lock itself.
        /// </summary>
        /// <param name="dto">The smart playlist configuration.</param>
        /// <param name="user">The user whose shuffle state is reconciled.</param>
        /// <param name="candidateIds">The item identifiers matched by the playlist rules.</param>
        /// <param name="mediaLookup">Lookup of matched media items by identifier, used for runtimes.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The item identifiers for the visible window, in round order.</returns>
        public async Task<IReadOnlyList<Guid>> ReconcileCoreAsync(
            SmartPlaylistDto dto,
            User user,
            IReadOnlyList<Guid> candidateIds,
            IReadOnlyDictionary<Guid, BaseItem> mediaLookup,
            CancellationToken cancellationToken)
        {
            if (!Guid.TryParse(dto.Id, out var playlistId) || playlistId == Guid.Empty)
            {
                _logger.LogError("Cannot reconcile shuffle state for playlist '{PlaylistName}': invalid playlist identifier.", dto.Name);
                return candidateIds ?? [];
            }

            if (user is null || user.Id == Guid.Empty)
            {
                _logger.LogError("Cannot reconcile shuffle state for playlist '{PlaylistName}': user identifier is empty.", dto.Name);
                return candidateIds ?? [];
            }

            var state = await _stateStore.LoadAsync(playlistId, user.Id, cancellationToken).ConfigureAwait(false);
            if (state is null || state.PlaylistId != playlistId || state.UserId != user.Id)
            {
                state = new ShuffleState { PlaylistId = playlistId, UserId = user.Id };
            }

            // Build candidates from the identifiers that still resolve to media, deduplicated by ID.
            var candidates = new List<ShuffleCandidate>();
            if (candidateIds is not null && mediaLookup is not null)
            {
                var seenIds = new HashSet<Guid>();
                foreach (var itemId in candidateIds)
                {
                    if (seenIds.Add(itemId) && mediaLookup.TryGetValue(itemId, out var mediaItem))
                    {
                        candidates.Add(new ShuffleCandidate { ItemId = itemId, RuntimeTicks = mediaItem.RunTimeTicks ?? 0 });
                    }
                }
            }

            // Suppress CA5394: Random is acceptable here - we're not using it for security purposes, just for shuffling playlist items
#pragma warning disable CA5394
            ShuffleRoundEngine.Reconcile(state, candidates, Random.Shared);
#pragma warning restore CA5394

            await _stateStore.SaveAsync(state, cancellationToken).ConfigureAwait(false);

            return ShuffleRoundEngine.BuildWindow(state, dto.MaxItems ?? 0, dto.MaxPlayTimeMinutes ?? 0);
        }

        /// <summary>
        /// Reads the upcoming items of the current shuffle round without changing any state.
        /// The (playlist, user) lock is acquired internally so the read cannot observe a
        /// half-written save.
        /// </summary>
        /// <param name="dto">The smart playlist configuration.</param>
        /// <param name="user">The user whose shuffle state is read.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>
        /// The round number and the visible window of unplayed items, in round order.
        /// An invalid playlist identifier, an empty user identifier or missing state yield
        /// round zero with no items.
        /// </returns>
        public async Task<ShuffleUpcoming> GetUpcomingAsync(SmartPlaylistDto dto, User user, CancellationToken cancellationToken)
        {
            if (!Guid.TryParse(dto.Id, out var playlistId) || playlistId == Guid.Empty)
            {
                _logger.LogError("Cannot read upcoming shuffle items for playlist '{PlaylistName}': invalid playlist identifier.", dto.Name);
                return new ShuffleUpcoming(0, Array.Empty<Guid>());
            }

            if (user is null || user.Id == Guid.Empty)
            {
                _logger.LogError("Cannot read upcoming shuffle items for playlist '{PlaylistName}': user identifier is empty.", dto.Name);
                return new ShuffleUpcoming(0, Array.Empty<Guid>());
            }

            await using var lease = await AcquireLockAsync(playlistId, user.Id, cancellationToken).ConfigureAwait(false);

            var state = await _stateStore.LoadAsync(playlistId, user.Id, cancellationToken).ConfigureAwait(false);
            if (state is null)
            {
                return new ShuffleUpcoming(0, Array.Empty<Guid>());
            }

            return new ShuffleUpcoming(
                state.RoundNumber,
                ShuffleRoundEngine.BuildWindow(state, dto.MaxItems ?? 0, dto.MaxPlayTimeMinutes ?? 0));
        }

        /// <summary>
        /// Consumes an item from the shuffle round for a user, persists the updated state,
        /// and rewrites the user's Jellyfin playlist with the new visible window. The
        /// (playlist, user) lock is acquired internally and held across the state update and
        /// the playlist rewrite.
        /// </summary>
        /// <param name="dto">The smart playlist configuration.</param>
        /// <param name="user">The user whose playback stopped.</param>
        /// <param name="itemId">The identifier of the item that was played or skipped.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>
        /// Whether the item was consumed, together with the round number and the visible window
        /// after the consume. The playlist rewrite may still be skipped when the Jellyfin
        /// playlist is missing or the update fails, because the state is already updated;
        /// those paths still report the consumed round. Early returns and unrecognised items
        /// report <c>false</c>, and an item the round has already recorded reports
        /// <c>AlreadyConsumed</c>.
        /// </returns>
        public async Task<ShuffleConsumeResult> ConsumeAsync(SmartPlaylistDto dto, User user, Guid itemId, CancellationToken cancellationToken)
        {
            if (dto.ShuffleMode != ShuffleMode.RoundBased)
            {
                return new ShuffleConsumeResult(false, false, 0, Array.Empty<Guid>());
            }

            if (itemId == Guid.Empty)
            {
                return new ShuffleConsumeResult(false, false, 0, Array.Empty<Guid>());
            }

            if (user is null || user.Id == Guid.Empty)
            {
                _logger.LogWarning("Cannot consume shuffle item {ItemId}: user identifier is empty.", itemId);
                return new ShuffleConsumeResult(false, false, 0, Array.Empty<Guid>());
            }

            if (!Guid.TryParse(dto.Id, out var playlistId) || playlistId == Guid.Empty)
            {
                _logger.LogWarning("Cannot consume shuffle item for playlist '{PlaylistName}': invalid playlist identifier.", dto.Name);
                return new ShuffleConsumeResult(false, false, 0, Array.Empty<Guid>());
            }

            await using var lease = await AcquireLockAsync(playlistId, user.Id, cancellationToken).ConfigureAwait(false);

            // Re-read the persisted configuration under the lock. The caller's snapshot may
            // predate a shuffle-off refresh that has since rewritten the playlist with the
            // normal order, so it must not drive this rewrite.
            var currentDto = await _playlistStore.GetByIdAsync(playlistId).ConfigureAwait(false);
            if (currentDto is null)
            {
                _logger.LogDebug("Playlist {PlaylistId} no longer exists; nothing to consume.", playlistId);
                return new ShuffleConsumeResult(false, false, 0, Array.Empty<Guid>());
            }

            if (currentDto.ShuffleMode != ShuffleMode.RoundBased)
            {
                _logger.LogDebug("Shuffle was disabled for playlist {PlaylistId} since the playback stop was queued; nothing to consume.", playlistId);
                return new ShuffleConsumeResult(false, false, 0, Array.Empty<Guid>());
            }

            var state = await _stateStore.LoadAsync(playlistId, user.Id, cancellationToken).ConfigureAwait(false);
            if (state is null)
            {
                _logger.LogDebug("No shuffle state found for playlist {PlaylistId}, user {UserId}; nothing to consume.", playlistId, user.Id);
                return new ShuffleConsumeResult(false, false, 0, Array.Empty<Guid>());
            }

            // Suppress CA5394: Random is acceptable here - we're not using it for security purposes, just for shuffling playlist items
#pragma warning disable CA5394
            var consumed = ShuffleRoundEngine.Consume(state, itemId, Random.Shared);
#pragma warning restore CA5394

            if (!consumed)
            {
                _logger.LogDebug("Item {ItemId} is not part of the current shuffle round for playlist {PlaylistId}, user {UserId}.", itemId, playlistId, user.Id);

                // A duplicate stop of the item this round already consumed is reported as such: the
                // caller needs to tell "never part of the round" from "already played", because the
                // second event of the round's last item must still continue the round.
                var alreadyConsumed = state.LastPlayedItemId.HasValue && state.LastPlayedItemId.Value == itemId;

                // The save is skipped because nothing changed, but the caller still needs the
                // current window, so compute it exactly as the success path does.
                var unchangedWindow = ShuffleRoundEngine.BuildWindow(state, currentDto.MaxItems ?? 0, currentDto.MaxPlayTimeMinutes ?? 0);
                return new ShuffleConsumeResult(false, alreadyConsumed, state.RoundNumber, unchangedWindow);
            }

            await _stateStore.SaveAsync(state, cancellationToken).ConfigureAwait(false);

            var window = ShuffleRoundEngine.BuildWindow(state, currentDto.MaxItems ?? 0, currentDto.MaxPlayTimeMinutes ?? 0);

            // Resolve the Jellyfin playlist for this user. Multi-user playlists map one Jellyfin
            // playlist per user; a missing mapping must never fall back to another user's playlist.
            string? jellyfinPlaylistId;
            if (currentDto.UserPlaylists is { Count: > 0 })
            {
                var mapping = currentDto.UserPlaylists.FirstOrDefault(m => Guid.TryParse(m.UserId, out var mappedUserId) && mappedUserId == user.Id);
                if (mapping is null)
                {
                    _logger.LogWarning("User {UserId} has no Jellyfin playlist mapping for '{PlaylistName}'; shuffle state was updated but the playlist was not rewritten.", user.Id, currentDto.Name);
                    return new ShuffleConsumeResult(true, false, state.RoundNumber, window);
                }

                jellyfinPlaylistId = mapping.JellyfinPlaylistId;
            }
            else
            {
                jellyfinPlaylistId = currentDto.JellyfinPlaylistId;
            }

            if (!Guid.TryParse(jellyfinPlaylistId, out var jellyfinPlaylistItemId) || jellyfinPlaylistItemId == Guid.Empty)
            {
                _logger.LogWarning("No valid Jellyfin playlist identifier for '{PlaylistName}'; shuffle state was updated but the playlist was not rewritten.", currentDto.Name);
                return new ShuffleConsumeResult(true, false, state.RoundNumber, window);
            }

            var playlist = _libraryManager.GetItemById(jellyfinPlaylistItemId) as Playlist;
            if (playlist is null)
            {
                _logger.LogWarning("Jellyfin playlist {JellyfinPlaylistId} for '{PlaylistName}' was not found; shuffle state was updated but the playlist was not rewritten.", jellyfinPlaylistItemId, currentDto.Name);
                return new ShuffleConsumeResult(true, false, state.RoundNumber, window);
            }

            // LinkedChild.Create resolves items by library id, which also works for items without a filesystem path.
            var linkedChildren = new List<LinkedChild>();
            foreach (var windowItemId in window)
            {
                var item = _libraryManager.GetItemById(windowItemId);
                if (item is null)
                {
                    continue;
                }

                linkedChildren.Add(LinkedChild.Create(item));
            }

            playlist.LinkedChildren = linkedChildren.ToArray();

            try
            {
                await playlist.UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to update Jellyfin playlist {JellyfinPlaylistId} after consuming item {ItemId}; the next refresh will correct the playlist.", jellyfinPlaylistItemId, itemId);
            }

            return new ShuffleConsumeResult(true, false, state.RoundNumber, window);
        }

        /// <summary>
        /// Deletes all persisted shuffle state files for a playlist. Called when shuffle is
        /// turned off. Best-effort: failures are logged and never thrown.
        /// </summary>
        /// <param name="smartPlaylistId">The smart playlist identifier. Null or invalid identifiers are ignored.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A task that completes when the state files have been removed.</returns>
        public async Task ClearAsync(string? smartPlaylistId, CancellationToken cancellationToken)
        {
            if (!Guid.TryParse(smartPlaylistId, out var playlistId) || playlistId == Guid.Empty)
            {
                return;
            }

            try
            {
                await _stateStore.DeleteAllAsync(playlistId, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete shuffle state for playlist {PlaylistId}.", playlistId);
            }
        }

        /// <summary>
        /// Disposes all lock semaphores held by this service.
        /// </summary>
        public void Dispose()
        {
            foreach (var semaphore in _locks.Values)
            {
                semaphore.Dispose();
            }
        }

        private static string BuildLockKey(Guid playlistId, Guid userId)
            => $"{playlistId:N}:{userId:N}";

        /// <summary>
        /// Releases a shuffle lock when disposed. Disposing is idempotent.
        /// </summary>
        private sealed class LockReleaser(SemaphoreSlim semaphore) : IAsyncDisposable
        {
            private int _released;

            /// <summary>
            /// Releases the underlying semaphore, at most once.
            /// </summary>
            /// <returns>A completed value task.</returns>
            public ValueTask DisposeAsync()
            {
                // Interlocked.Exchange makes a double dispose release the semaphore only once.
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    semaphore.Release();
                }

                return ValueTask.CompletedTask;
            }
        }
    }

    /// <summary>
    /// The upcoming items of the current shuffle round, read without changing any state.
    /// </summary>
    /// <param name="RoundNumber">The current round number. Zero when no round exists.</param>
    /// <param name="ItemIds">The unplayed items of the current round, in round order. Empty when no round exists.</param>
    public sealed record ShuffleUpcoming(int RoundNumber, IReadOnlyList<Guid> ItemIds);

    /// <summary>
    /// The outcome of consuming a shuffle item, including the round that is now active.
    /// </summary>
    /// <param name="Consumed">Whether this call marked the item as played in the current round.</param>
    /// <param name="AlreadyConsumed">Whether the item had already been consumed for this user in the
    /// current round, i.e. it is the item the round last recorded. Jellyfin can report the stop of the
    /// round's final item twice; this is what tells that duplicate from an unrelated item.</param>
    /// <param name="RoundNumber">The round number after the consume. Zero when nothing was read.</param>
    /// <param name="Window">The visible window after the consume, in round order. Empty when nothing was read.</param>
    public sealed record ShuffleConsumeResult(bool Consumed, bool AlreadyConsumed, int RoundNumber, IReadOnlyList<Guid> Window);
}
