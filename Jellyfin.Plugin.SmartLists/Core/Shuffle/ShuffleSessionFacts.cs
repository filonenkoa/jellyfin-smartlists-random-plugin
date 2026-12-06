using System;
using System.Collections.Generic;
using System.Linq;
using MediaBrowser.Model.Session;

namespace Jellyfin.Plugin.SmartLists.Core.Shuffle
{
    /// <summary>
    /// Facts about a session's play queue, relative to the item currently playing.
    /// </summary>
    /// <param name="QueueIds">Every identifier the session reported, in queue order.</param>
    /// <param name="AheadIds">Identifiers after the current item, i.e. what the client will still play.
    /// When <c>itemId</c> is absent from the queue the whole queue is considered ahead, because nothing
    /// reported has been played yet.</param>
    /// <param name="QueueRemaining">The number of items still to play, equal to <see cref="AheadIds"/>.Count.</param>
    public sealed record ShuffleSessionFacts(
        IReadOnlyList<Guid> QueueIds,
        IReadOnlyList<Guid> AheadIds,
        int QueueRemaining)
    {
        /// <summary>
        /// Extracts queue facts from a session's now playing queue.
        /// </summary>
        /// <param name="nowPlayingQueue">The queue reported by the session. Null is treated as empty.</param>
        /// <param name="itemId">The identifier of the item currently playing.</param>
        /// <returns>The extracted facts. Never null.</returns>
        /// <remarks>
        /// Callers that queue further items must filter against <see cref="AheadIds"/> rather than
        /// <see cref="QueueIds"/>: the items before the current one have already been played, so
        /// re-queuing only them would silence playback exactly at the round boundary.
        /// </remarks>
        public static ShuffleSessionFacts Extract(IReadOnlyList<QueueItem>? nowPlayingQueue, Guid itemId)
        {
            var queueIds = (nowPlayingQueue ?? [])
                .Where(item => item != null)
                .Select(item => item.Id)
                .ToList();

            // The last occurrence wins so a repeated item does not leave stale items behind it.
            var currentIndex = -1;
            for (var i = queueIds.Count - 1; i >= 0; i--)
            {
                if (queueIds[i] == itemId)
                {
                    currentIndex = i;
                    break;
                }
            }

            // A copy keeps QueueIds and AheadIds independent objects: callers may sort or filter one
            // of them, and an aliased list would silently change the other.
            IReadOnlyList<Guid> aheadIds = currentIndex < 0
                ? queueIds.ToArray()
                : queueIds.Skip(currentIndex + 1).ToList();

            return new ShuffleSessionFacts(queueIds, aheadIds, aheadIds.Count);
        }
    }
}
