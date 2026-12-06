using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.SmartLists.Core.Shuffle
{
    /// <summary>
    /// Pure decision unit that turns the facts of a playback event into the identifiers to push
    /// into the client's play queue, and explains why nothing should be pushed otherwise.
    /// </summary>
    /// <remarks>
    /// The planner holds no state and touches no Jellyfin runtime type, so every gate can be tested
    /// with plain values. Rules are evaluated in a fixed order: a session that fails several gates
    /// reports the first matching reason.
    /// </remarks>
    public static class ShuffleQueuePlanner
    {
        /// <summary>
        /// Decides what to push for a playback event.
        /// </summary>
        /// <param name="input">The facts of the event. Never null.</param>
        /// <returns>The batch to send, or an empty batch with a skip reason. Never null.</returns>
        public static ShuffleQueuePlan Plan(ShuffleQueuePlanInput input)
        {
            // Rules 1 to 3: the session is not one we may drive at all.
            if (!input.AutoContinueEnabled)
            {
                return Skip("auto-continue disabled");
            }

            if (input.InSyncPlayGroup)
            {
                return Skip("session is in a SyncPlay group");
            }

            if (!input.SupportsMediaControl)
            {
                return Skip("session does not support media control");
            }

            // Rules 4 to 6: the Start trigger only tops up a queue that is about to run out.
            if (input.Trigger == ShufflePushTrigger.Start)
            {
                // Without a snapshot there is no way to know what the client is about to play,
                // and pushing could duplicate its own queue.
                if (input.QueueReported == 0)
                {
                    return Skip("session reported no queue snapshot");
                }

                if (!input.StartedItemIsUpcoming)
                {
                    return Skip("started item is not part of the current round");
                }

                if (input.QueueRemaining > input.Threshold)
                {
                    return Skip($"queue has {input.QueueRemaining} items left");
                }
            }
            else if (!input.PlayedToCompletion)
            {
                // Rule 7: an interrupted item is not the end of the queue.
                return Skip("playback did not complete");
            }

            // Rule 8: candidates are the round items the client will not play on its own,
            // in round order, deduplicated. AheadIds deliberately covers only what is still ahead,
            // so the item that is playing now must be excluded separately.
            var ahead = new HashSet<Guid>(input.AheadIds ?? []);
            var pushed = input.AlreadyPushed ?? new HashSet<Guid>();
            var seen = new HashSet<Guid>();
            var batch = new List<Guid>();

            foreach (var itemId in input.Upcoming ?? [])
            {
                if (itemId == input.CurrentItemId
                    || ahead.Contains(itemId)
                    || pushed.Contains(itemId)
                    || !seen.Add(itemId))
                {
                    continue;
                }

                // Rule 9: cap the batch.
                if (batch.Count >= input.BatchSize)
                {
                    break;
                }

                batch.Add(itemId);
            }

            // Rules 10 and 11.
            if (batch.Count == 0)
            {
                return Skip("no new items");
            }

            return new ShuffleQueuePlan(batch, null);
        }

        private static ShuffleQueuePlan Skip(string reason) => new([], reason);
    }
}
