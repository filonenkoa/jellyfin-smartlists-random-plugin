using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.SmartLists.Core.Enums
{
    /// <summary>
    /// Defines the shuffle playback mode for SmartList playlists.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ShuffleMode
    {
        /// <summary>
        /// No shuffle - items are played in their defined order.
        /// </summary>
        None = 0,

        /// <summary>
        /// Round-based shuffle playback - each item plays once per round
        /// before any repeats, with progress persisted between sessions.
        /// </summary>
        RoundBased = 1
    }
}
