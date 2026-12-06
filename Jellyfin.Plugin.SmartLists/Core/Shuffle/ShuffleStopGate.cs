using System;

namespace Jellyfin.Plugin.SmartLists.Core.Shuffle
{
    /// <summary>
    /// Pure decision unit that decides whether a playback stop should push the next round items.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The consuming handler owns the round state, so the four facts below are all it can know about
    /// a stop event. The rules are evaluated in a fixed order and the first matching one is returned
    /// as the reason, exactly like <see cref="ShuffleQueuePlanner"/>: a stop that is ruled out for
    /// several reasons reports the first one.
    /// </para>
    /// <para>
    /// Nothing here touches Jellyfin runtime types, so the behavior the feature exists for - a
    /// mid-item stop stays silent while a completed round continues - is testable with plain values.
    /// </para>
    /// </remarks>
    public static class ShuffleStopGate
    {
        /// <summary>
        /// Decides whether a playback stop should push the consumed round's window.
        /// </summary>
        /// <param name="facts">The session queue relative to the stopped item.</param>
        /// <param name="consumed">Whether the stopped item was consumed from the round by this event.</param>
        /// <param name="alreadyConsumed">Whether the stopped item had already been consumed for this user
        /// in the current round. Jellyfin can report the final stop twice, so this keeps the round
        /// boundary alive on the duplicate event while an unrelated item is neither flag.</param>
        /// <param name="playedToCompletion">Whether the item played to its end.</param>
        /// <param name="reason">When <c>false</c>: why nothing should be pushed. When <c>true</c>: empty.</param>
        /// <returns><c>true</c> when the round's window should be pushed into the session.</returns>
        public static bool ShouldPushOnStop(
            ShuffleSessionFacts facts,
            bool consumed,
            bool alreadyConsumed,
            bool playedToCompletion,
            out string reason)
        {
            // An item the round never contained must not drag the round into another session's queue:
            // the window of an untouched round is still the whole round. A duplicate stop of an item
            // this round already consumed still counts, because it is the round's own last item.
            if (!consumed && !alreadyConsumed)
            {
                reason = "the stopped item is not part of the current shuffle round";
                return false;
            }

            if (!playedToCompletion)
            {
                reason = "playback did not complete";
                return false;
            }

            // An empty snapshot tells nothing about the client's queue, so QueueRemaining == 0 here
            // means "we cannot see it" rather than "it is exhausted". Appending would write into a
            // queue this plugin cannot reason about, exactly as on the start trigger.
            if (facts.QueueIds.Count == 0)
            {
                reason = "session reported no queue snapshot";
                return false;
            }

            // Anything still ahead is the client's own queue; pushing now would duplicate it.
            if (facts.QueueRemaining != 0)
            {
                reason = $"session queue still has {facts.QueueRemaining} items left";
                return false;
            }

            reason = string.Empty;
            return true;
        }
    }
}
