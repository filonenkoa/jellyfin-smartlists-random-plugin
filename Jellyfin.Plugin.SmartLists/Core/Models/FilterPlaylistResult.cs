using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.SmartLists.Core.Models
{
    /// <summary>
    /// Result of a playlist/collection filter evaluation run.
    /// Carries both the evaluated item IDs and whether the evaluation completed successfully,
    /// so callers can distinguish "nothing matched" from "evaluation failed".
    /// </summary>
    public sealed class FilterPlaylistResult
    {
        /// <summary>
        /// Gets the IDs of the items produced by the filter run.
        /// May be empty, and on failure may contain partially evaluated items.
        /// </summary>
        public IReadOnlyList<Guid> Items { get; init; } = [];

        /// <summary>
        /// Gets a value indicating whether the filter evaluation completed successfully.
        /// False when the run bailed out due to an error (null inputs, invalid referenced
        /// users, rule compilation failure, partial chunk failures, or a critical error).
        /// </summary>
        public bool Success { get; init; }

        /// <summary>
        /// Creates a successful result containing the given item IDs.
        /// </summary>
        /// <param name="items">The item IDs that matched the filter rules.</param>
        /// <returns>A successful filter result.</returns>
        public static FilterPlaylistResult Ok(IEnumerable<Guid> items)
            => new() { Items = items.ToList(), Success = true };

        /// <summary>
        /// Creates a failed result, optionally carrying the partially evaluated item IDs
        /// that were produced before the failure.
        /// </summary>
        /// <param name="items">Optional item IDs evaluated before the failure. Defaults to empty.</param>
        /// <returns>A failed filter result.</returns>
        public static FilterPlaylistResult Failed(IEnumerable<Guid>? items = null)
            => new() { Items = items?.ToList() ?? [], Success = false };
    }
}