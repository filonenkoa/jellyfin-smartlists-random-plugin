using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.SmartLists.Core.Shuffle
{
    /// <summary>
    /// Persisted state for a playlist's round-based shuffle.
    /// </summary>
    public sealed class ShuffleState
    {
        /// <summary>
        /// Gets or sets the state schema version. State written by an incompatible version is reset during reconciliation.
        /// </summary>
        public int Version { get; set; } = 1;

        /// <summary>
        /// Gets or sets the identifier of the playlist this state belongs to.
        /// </summary>
        public Guid PlaylistId { get; set; }

        /// <summary>
        /// Gets or sets the identifier of the user this state belongs to.
        /// </summary>
        public Guid UserId { get; set; }

        /// <summary>
        /// Gets or sets the current shuffle round number. Zero before the first round starts; incremented each time a new round begins.
        /// </summary>
        public int RoundNumber { get; set; }

        /// <summary>
        /// Gets or sets the candidate items available for shuffling.
        /// </summary>
        public List<ShuffleCandidate> Candidates { get; set; } = [];

        /// <summary>
        /// Gets or sets the order in which candidates are played during the current round.
        /// </summary>
        public List<Guid> RoundOrder { get; set; } = [];

        /// <summary>
        /// Gets or sets the set of item identifiers already played in the current round.
        /// </summary>
        public HashSet<Guid> Played { get; set; } = [];

        /// <summary>
        /// Gets or sets the identifier of the most recently played item, if any.
        /// </summary>
        public Guid? LastPlayedItemId { get; set; }

        /// <summary>
        /// Gets or sets the UTC timestamp of the last state update.
        /// </summary>
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// A candidate item eligible for shuffle rounds.
    /// </summary>
    public sealed class ShuffleCandidate
    {
        /// <summary>
        /// Gets or sets the identifier of the candidate media item.
        /// </summary>
        public Guid ItemId { get; set; }

        /// <summary>
        /// Gets or sets the runtime of the candidate item in ticks.
        /// </summary>
        public long RuntimeTicks { get; set; }
    }
}