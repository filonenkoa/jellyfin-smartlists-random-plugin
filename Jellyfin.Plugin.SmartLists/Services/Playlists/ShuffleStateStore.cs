using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.SmartLists.Core.Shuffle;
using Jellyfin.Plugin.SmartLists.Services.Shared;
using Jellyfin.Plugin.SmartLists.Utilities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SmartLists.Services.Playlists
{
    /// <summary>
    /// Store for round-based shuffle state.
    /// Persists one JSON state file per playlist and user under the playlist's shuffle folder.
    /// </summary>
    public class ShuffleStateStore
    {
        private readonly ISmartListFileSystem _fileSystem;
        private readonly ILogger<ShuffleStateStore>? _logger;

        /// <summary>
        /// Initializes a new instance of the <see cref="ShuffleStateStore"/> class.
        /// </summary>
        /// <param name="fileSystem">The file system used to resolve shuffle state paths.</param>
        /// <param name="logger">Optional logger for diagnostics.</param>
        public ShuffleStateStore(
            ISmartListFileSystem fileSystem,
            ILogger<ShuffleStateStore>? logger = null)
        {
            _fileSystem = fileSystem;
            _logger = logger;
        }

        /// <summary>
        /// Loads the persisted shuffle state for a playlist and user.
        /// </summary>
        /// <param name="playlistId">The playlist identifier.</param>
        /// <param name="userId">The user identifier.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>The loaded state, or null if the file is missing, corrupt, or does not match the requested playlist/user.</returns>
        public async Task<ShuffleState?> LoadAsync(Guid playlistId, Guid userId, CancellationToken cancellationToken = default)
        {
            var path = _fileSystem.GetShuffleStatePath(playlistId.ToString(), userId);

            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }

                await using var stream = File.OpenRead(path);
                var state = await JsonSerializer.DeserializeAsync<ShuffleState>(stream, SmartListFileSystem.SharedJsonOptions, cancellationToken).ConfigureAwait(false);

                if (state == null || state.PlaylistId != playlistId || state.UserId != userId)
                {
                    return null;
                }

                // Normalize collections that JSON may have set to null
                state.Candidates ??= [];
                state.RoundOrder ??= [];
                state.Played ??= [];

                return state;
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or UnauthorizedAccessException or IOException)
            {
                // Corrupt or unreadable state must never throw; treat it as missing so a fresh round can start.
                // IOException also covers FileNotFoundException and DirectoryNotFoundException.
                _logger?.LogWarning(ex, "Failed to load shuffle state for playlist {PlaylistId}, user {UserId}", playlistId, userId);
                return null;
            }
        }

        /// <summary>
        /// Persists the shuffle state atomically, stamping it with the current UTC time.
        /// </summary>
        /// <param name="state">The state to save.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A task that completes when the state has been written.</returns>
        public async Task SaveAsync(ShuffleState state, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(state);

            state.UpdatedUtc = DateTime.UtcNow;

            var folderPath = _fileSystem.GetShuffleFolderPath(state.PlaylistId.ToString());
            var path = _fileSystem.GetShuffleStatePath(state.PlaylistId.ToString(), state.UserId);
            var tempPath = path + ".tmp";

            try
            {
                // Ensure folder exists
                Directory.CreateDirectory(folderPath);

                await using (var stream = File.Create(tempPath))
                {
                    await JsonSerializer.SerializeAsync(stream, state, SmartListFileSystem.SharedJsonOptions, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                if (File.Exists(path))
                {
                    try
                    {
                        // Replace is atomic on the same volume
                        File.Replace(tempPath, path, null);
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                    {
                        // A concurrent ClearAsync can delete the destination between Exists and
                        // Replace; fall back to a move that tolerates a missing destination.
                        File.Move(tempPath, path, overwrite: true);
                    }
                }
                else
                {
                    File.Move(tempPath, path);
                }
            }
            finally
            {
                // Clean up temp file if it still exists
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore cleanup errors */ }
            }
        }

        /// <summary>
        /// Deletes the persisted shuffle state for a playlist and user.
        /// Missing files are ignored.
        /// </summary>
        /// <param name="playlistId">The playlist identifier.</param>
        /// <param name="userId">The user identifier.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A task that completes when the state file has been removed.</returns>
        public Task DeleteAsync(Guid playlistId, Guid userId, CancellationToken cancellationToken = default)
        {
            var path = _fileSystem.GetShuffleStatePath(playlistId.ToString(), userId);

            // SafeDeleteFile ignores missing files and logs failures
            FileSystemHelper.SafeDeleteFile(path, _logger);

            return Task.CompletedTask;
        }

        /// <summary>
        /// Deletes all persisted shuffle state files for a playlist (all users).
        /// </summary>
        /// <param name="playlistId">The playlist identifier.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A task that completes when the state files have been removed.</returns>
        public Task DeleteAllAsync(Guid playlistId, CancellationToken cancellationToken = default)
        {
            var folderPath = _fileSystem.GetShuffleFolderPath(playlistId.ToString());

            try
            {
                if (Directory.Exists(folderPath))
                {
                    foreach (var file in Directory.GetFiles(folderPath, "*.json"))
                    {
                        FileSystemHelper.SafeDeleteFile(file, _logger);
                    }

                    // Sweep leftover temp files from interrupted writes.
                    foreach (var file in Directory.GetFiles(folderPath, "*.tmp"))
                    {
                        FileSystemHelper.SafeDeleteFile(file, _logger);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to delete shuffle state files for playlist {PlaylistId}", playlistId);
            }

            return Task.CompletedTask;
        }
    }
}