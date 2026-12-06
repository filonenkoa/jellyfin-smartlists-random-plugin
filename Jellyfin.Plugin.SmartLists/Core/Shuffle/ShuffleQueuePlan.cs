using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.SmartLists.Core.Shuffle
{
    /// <summary>
    /// Which playback event should cause a queue push.
    /// </summary>
    public enum ShufflePushTrigger
    {
        /// <summary>An item just started playing.</summary>
        Start,

        /// <summary>An item stopped, at the end of the queue.</summary>
        EndOfQueue
    }

    /// <summary>
    /// Everything the planner needs to decide what to push, expressed as plain values.
    /// </summary>
    /// <param name="Trigger">The playback event that triggered the decision.</param>
    /// <param name="Upcoming">The unplayed items of the current round, in round order.</param>
    /// <param name="AheadIds">The identifiers the client will still play after the current item. Only the part
    /// of the reported queue <em>after</em> the current item: filtering against the whole queue would drop a
    /// new round exactly at the round boundary.</param>
    /// <param name="CurrentItemId">Start trigger only: the identifier the session started playing, never queued
    /// again. Consumption happens on stop, so the item that just started is still part of
    /// <paramref name="Upcoming"/> and <paramref name="AheadIds"/> does not cover it: without this the
    /// top-up would re-queue the playing item and its duplicate would keep the queue from ever
    /// reaching the exhausted state the round boundary waits for. On the EndOfQueue trigger nothing is
    /// playing - the reported item has ended - so its identifier is ignored and the item stays a
    /// candidate of the round it now belongs to.</param>
    /// <param name="AlreadyPushed">Identifiers already pushed to this session in this round.</param>
    /// <param name="QueueRemaining">The number of items still to play, i.e. <paramref name="AheadIds"/>.Count.</param>
    /// <param name="QueueReported">The total number of identifiers in the session queue snapshot. Zero means the
    /// client reported nothing.</param>
    /// <param name="Threshold">Top up when <paramref name="QueueRemaining"/> is at or below this value.</param>
    /// <param name="BatchSize">The maximum number of identifiers to push.</param>
    /// <param name="AutoContinueEnabled">Whether the playlist keeps playing on its own.</param>
    /// <param name="InSyncPlayGroup">Whether the session belongs to a SyncPlay group.</param>
    /// <param name="SupportsMediaControl">Whether the session accepts play commands.</param>
    /// <param name="StartedItemIsUpcoming">Start trigger only: the item that just began is in <paramref name="Upcoming"/>.</param>
    /// <param name="PlayedToCompletion">EndOfQueue trigger only: the item played to its end.</param>
    public sealed record ShuffleQueuePlanInput(
        ShufflePushTrigger Trigger,
        IReadOnlyList<Guid> Upcoming,
        IReadOnlyList<Guid> AheadIds,
        Guid CurrentItemId,
        IReadOnlySet<Guid> AlreadyPushed,
        int QueueRemaining,
        int QueueReported,
        int Threshold,
        int BatchSize,
        bool AutoContinueEnabled,
        bool InSyncPlayGroup,
        bool SupportsMediaControl,
        bool StartedItemIsUpcoming,
        bool PlayedToCompletion);

    /// <summary>
    /// The planner's decision: which identifiers to send, or why nothing should be sent.
    /// </summary>
    /// <param name="ItemIds">The identifiers to push, in round order. Empty when nothing should be sent.</param>
    /// <param name="SkipReason">Why nothing is pushed. Non-null exactly when <paramref name="ItemIds"/> is empty.</param>
    public sealed record ShuffleQueuePlan(
        IReadOnlyList<Guid> ItemIds,
        string? SkipReason);
}
