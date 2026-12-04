using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.SmartLists.Core.Shuffle
{
    /// <summary>
    /// Pure, Jellyfin-free engine that maintains round-based shuffle state for a playlist.
    /// </summary>
    /// <remarks>
    /// The engine is stateless: all round state lives in <see cref="ShuffleState"/> instances
    /// supplied by callers. Randomness is injected so results can be made deterministic in tests.
    /// </remarks>
    public static class ShuffleRoundEngine
    {
        /// <summary>
        /// Reconciles persisted shuffle state with the current candidate set.
        /// </summary>
        /// <param name="state">The state to update. Never null.</param>
        /// <param name="candidates">The current candidate items. Null is treated as empty.</param>
        /// <param name="random">Random source used for shuffling. Not used for security purposes.</param>
        public static void Reconcile(ShuffleState state, IReadOnlyList<ShuffleCandidate> candidates, Random random)
        {
            // Step 1: reset state written by an incompatible version.
            if (state.Version != 1)
            {
                state.RoundNumber = 0;
                state.Candidates = [];
                state.RoundOrder = [];
                state.Played = [];
                state.LastPlayedItemId = null;
                state.Version = 1;
            }

            // Step 2: replace candidates, deduplicated by ItemId (first occurrence wins).
            var deduped = new List<ShuffleCandidate>();
            var seenCandidateIds = new HashSet<Guid>();
            foreach (var candidate in candidates ?? [])
            {
                if (candidate != null && seenCandidateIds.Add(candidate.ItemId))
                {
                    deduped.Add(candidate);
                }
            }

            state.Candidates = deduped;
            var candidateIdSet = new HashSet<Guid>(deduped.Select(candidate => candidate.ItemId));

            // Step 3: keep only round-order entries that are still candidates, preserving order and dropping duplicates.
            var keptOrder = new List<Guid>();
            var keptOrderIds = new HashSet<Guid>();
            foreach (var itemId in state.RoundOrder ?? [])
            {
                if (candidateIdSet.Contains(itemId) && keptOrderIds.Add(itemId))
                {
                    keptOrder.Add(itemId);
                }
            }

            state.RoundOrder = keptOrder;

            // Step 4: keep only played entries that are still candidates.
            state.Played = (state.Played ?? [])
                .Where(itemId => candidateIdSet.Contains(itemId))
                .ToHashSet();

            // Steps 5 and 6: start a fresh round when nothing is left to play,
            // otherwise append shuffled candidates that are new to this round.
            if (state.RoundOrder.Count == 0 && deduped.Count > 0)
            {
                StartNewRound(state, random);
            }
            else
            {
                var appended = deduped
                    .Where(candidate => !keptOrderIds.Contains(candidate.ItemId) && !state.Played.Contains(candidate.ItemId))
                    .Select(candidate => candidate.ItemId)
                    .ToList();

                Shuffle(appended, random);
                state.RoundOrder.AddRange(appended);
            }

            // Step 7: if every round-order entry has been played, start a fresh round.
            if (state.RoundOrder.All(itemId => state.Played.Contains(itemId)))
            {
                StartNewRound(state, random);
            }

            // Step 8: timestamp the update.
            state.UpdatedUtc = DateTime.UtcNow;
        }

        /// <summary>
        /// Marks an item as played in the current round, starting a new round when the last unplayed item is consumed.
        /// </summary>
        /// <param name="state">The state to update. Never null.</param>
        /// <param name="itemId">The identifier of the item that was played.</param>
        /// <param name="random">Random source used when starting a new round. Not used for security purposes.</param>
        /// <returns>true if the item was consumed; false if the state is incompatible or the item cannot be played.</returns>
        public static bool Consume(ShuffleState state, Guid itemId, Random random)
        {
            // Step 1: reject incompatible state and items that cannot be played.
            if (state.Version != 1)
            {
                return false;
            }

            var candidates = state.Candidates ?? [];
            if (!candidates.Any(candidate => candidate != null && candidate.ItemId == itemId))
            {
                return false;
            }

            var roundOrder = state.RoundOrder ?? [];
            if (!roundOrder.Contains(itemId))
            {
                return false;
            }

            var played = state.Played ?? [];
            if (played.Contains(itemId))
            {
                return false;
            }

            // Step 2: record the play.
            if (state.Played == null)
            {
                state.Played = [];
            }

            state.Played.Add(itemId);
            state.LastPlayedItemId = itemId;
            state.UpdatedUtc = DateTime.UtcNow;

            // Step 3: if every round-order entry has been played, start a fresh round.
            if (roundOrder.All(id => state.Played.Contains(id)))
            {
                StartNewRound(state, random);
            }

            // Step 4: the item was consumed.
            return true;
        }

        /// <summary>
        /// Builds the playback window: the upcoming unplayed items of the current round,
        /// capped by item count and total play time.
        /// </summary>
        /// <param name="state">The state to read. Never null.</param>
        /// <param name="maxItems">Maximum number of items to include. Zero or negative means unlimited.</param>
        /// <param name="maxPlayTimeMinutes">Maximum total play time in minutes. Zero or negative means unlimited.</param>
        /// <returns>The item identifiers for the window, in round order.</returns>
        public static IReadOnlyList<Guid> BuildWindow(ShuffleState state, int maxItems, int maxPlayTimeMinutes)
        {
            var window = new List<Guid>();

            // Build a runtime lookup defensively; last duplicate wins.
            var runtimes = new Dictionary<Guid, long>();
            foreach (var candidate in state.Candidates ?? [])
            {
                if (candidate != null)
                {
                    runtimes[candidate.ItemId] = candidate.RuntimeTicks;
                }
            }

            var maxRuntimeTicks = maxPlayTimeMinutes > 0 ? TimeSpan.FromMinutes(maxPlayTimeMinutes).Ticks : long.MaxValue;
            var remainingItems = maxItems > 0 ? maxItems : int.MaxValue;
            var cumulativeTicks = 0L;

            foreach (var itemId in state.RoundOrder ?? [])
            {
                if (state.Played != null && state.Played.Contains(itemId))
                {
                    continue;
                }

                if (remainingItems <= 0)
                {
                    break;
                }

                // Unknown or negative runtimes count as zero.
                var runtimeTicks = runtimes.TryGetValue(itemId, out var ticks) && ticks > 0 ? ticks : 0L;

                // The first visible item is always included, even when it exceeds the time limit.
                if (window.Count > 0 && cumulativeTicks + runtimeTicks > maxRuntimeTicks)
                {
                    break;
                }

                window.Add(itemId);
                cumulativeTicks += runtimeTicks;
                remainingItems--;
            }

            return window;
        }

        private static void StartNewRound(ShuffleState state, Random random)
        {
            state.RoundNumber++;

            var order = new List<Guid>();
            foreach (var candidate in state.Candidates ?? [])
            {
                if (candidate != null)
                {
                    order.Add(candidate.ItemId);
                }
            }

            Shuffle(order, random);
            state.RoundOrder = order;
            state.Played = [];

            // Avoid replaying the last played item first when a swap is possible.
            if (state.LastPlayedItemId.HasValue
                && order.Count > 1
                && order[0] == state.LastPlayedItemId.Value)
            {
                // Suppress CA5394: Random is acceptable here - we're not using it for security purposes, just for shuffling playlist items
#pragma warning disable CA5394
                var swapIndex = random.Next(1, order.Count);
#pragma warning restore CA5394
                (order[0], order[swapIndex]) = (order[swapIndex], order[0]);
            }
        }

        private static void Shuffle<T>(IList<T> list, Random random)
        {
            for (var i = list.Count - 1; i > 0; i--)
            {
                // Suppress CA5394: Random is acceptable here - we're not using it for security purposes, just for shuffling playlist items
#pragma warning disable CA5394
                var j = random.Next(i + 1);
#pragma warning restore CA5394
                (list[i], list[j]) = (list[j], list[i]);
            }
        }
    }
}