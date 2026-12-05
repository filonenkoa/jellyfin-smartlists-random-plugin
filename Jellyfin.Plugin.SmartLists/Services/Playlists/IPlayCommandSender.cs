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
    /// Jellyfin's own <c>SendPlayCommand</c> returns no delivery information, so an implementation
    /// has to answer for delivery itself - typically by looking up the session's controllers before
    /// sending.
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
        /// <returns><c>true</c> when the command reached at least one connected controller;
        /// <c>false</c> when the session is unknown or has no controller to receive it.</returns>
        Task<bool> SendAsync(
            string sessionId,
            IReadOnlyList<Guid> itemIds,
            PlayCommand command,
            CancellationToken cancellationToken);
    }
}
