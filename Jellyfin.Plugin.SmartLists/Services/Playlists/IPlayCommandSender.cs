using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Session;

namespace Jellyfin.Plugin.SmartLists.Services.Playlists
{
    /// <summary>
    /// Seam for sending a batch of items to a Jellyfin session's play queue.
    /// </summary>
    /// <remarks>
    /// Implementations must not throw when the session is gone: a session disappears at any moment
    /// and the caller treats a failed push as a retry on the next playback event, not an error.
    /// </remarks>
    public interface IPlayCommandSender
    {
        /// <summary>
        /// Sends the given items to a session.
        /// </summary>
        /// <param name="sessionId">The session identifier to send to. Never null.</param>
        /// <param name="itemIds">The items to queue, in the order they should play. Never null.</param>
        /// <param name="command">How the items enter the queue, e.g. <see cref="PlayCommand.PlayLast"/>.</param>
        /// <param name="cancellationToken">Cancellation token.</param>
        /// <returns>A task representing the send.</returns>
        Task SendAsync(
            string sessionId,
            IReadOnlyList<Guid> itemIds,
            PlayCommand command,
            CancellationToken cancellationToken);
    }
}
