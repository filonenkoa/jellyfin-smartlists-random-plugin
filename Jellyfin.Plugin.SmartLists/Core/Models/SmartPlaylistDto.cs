using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Jellyfin.Plugin.SmartLists.Core.Enums;

namespace Jellyfin.Plugin.SmartLists.Core.Models
{
    /// <summary>
    /// DTO for user-specific smart playlists
    /// </summary>
    [Serializable]
    public class SmartPlaylistDto : SmartListDto
    {
        public SmartPlaylistDto()
        {
            Type = Core.Enums.SmartListType.Playlist;
        }

        // Playlist-specific properties
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? JellyfinPlaylistId { get; set; }  // Jellyfin playlist ID for reliable lookup (backwards compatibility - first user's playlist)
        public bool Public { get; set; } = false; // Default to private

        /// <summary>
        /// Multi-user playlist support: Array of user-playlist mappings.
        /// When multiple users are selected, one Jellyfin playlist is created per user.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<UserPlaylistMapping>? UserPlaylists { get; set; }

        /// <summary>
        /// Shuffle playback mode for this playlist.
        /// Set to RoundBased automatically when legacy shuffle sort options
        /// are migrated during config load.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public ShuffleMode ShuffleMode { get; set; } = ShuffleMode.None;

        /// <summary>
        /// When true (the default), playback continues automatically into the next
        /// unplayed round item once an item finishes on a controllable session.
        /// </summary>
        public bool ShuffleAutoContinue { get; set; } = true;

        /// <summary>
        /// Mapping between a user ID and their associated Jellyfin playlist ID
        /// </summary>
        [Serializable]
        public class UserPlaylistMapping
        {
            public required string UserId { get; set; }
            [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
            public string? JellyfinPlaylistId { get; set; }
        }
    }
}

