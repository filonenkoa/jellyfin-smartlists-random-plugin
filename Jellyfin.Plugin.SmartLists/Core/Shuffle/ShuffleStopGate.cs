using System;

namespace Jellyfin.Plugin.SmartLists.Core.Shuffle
{
    /// <summary>
    /// Pure decision unit that decides whether a playback stop should push the next round items.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The consuming handler owns the round state, so the three facts below are all it can know about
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
        /// <param name="consumed">Whether the stopped item was consumed from the round.</param>
        /// <param name="playedToCompletion">Whether the item played to its end.</param>
        /// <param name="reason">When <c>false</c>: why nothing should be pushed. When <c>true</c>: empty.</param>
        /// <returns><c>true</c> when the round's window should be pushed into the session.</returns>
        public static bool ShouldPushOnStop(ShuffleSessionFacts facts, bool consumed, bool playedToCompletion, out string reason)
        {
            // An item the round never contained must not drag the round into another session's queue:
            // the window of an untouched round is still the whole round.
            if (!consumed)
            {
                reason = "the stopped item is not part of the current shuffle round";
                return false;
            }

            if (!playedToCompletion)
            {
                reason = "playback did not complete";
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
