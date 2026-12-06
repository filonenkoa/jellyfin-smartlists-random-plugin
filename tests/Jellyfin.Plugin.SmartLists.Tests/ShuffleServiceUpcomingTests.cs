using System.Text.Json;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.SmartLists.Core.Enums;
using Jellyfin.Plugin.SmartLists.Core.Models;
using Jellyfin.Plugin.SmartLists.Core.Shuffle;
using Jellyfin.Plugin.SmartLists.Services.Playlists;
using Jellyfin.Plugin.SmartLists.Services.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.SmartLists.Tests;

public class ShuffleServiceUpcomingTests
{
    // The Jellyfin User constructor rejects empty provider identifiers; the shuffle service only reads User.Id.
    private const string LocalAuthenticationProviderId = "SmartListsTestAuthenticationProvider";
    private const string FastPasswordResetProviderId = "SmartListsTestPasswordResetProvider";
    private static string NewTempDir()
        => Path.Combine(Path.GetTempPath(), "smartlists-tests", Guid.NewGuid().ToString("N"));

    private static User UserWithId(Guid userId)
        => new("Upcoming Tester", LocalAuthenticationProviderId, FastPasswordResetProviderId) { Id = userId };

    private static SmartPlaylistDto RoundPlaylist(Guid playlistId, int? maxItems = null)
        => new()
        {
            Id = playlistId.ToString(),
            Name = "Upcoming Test",
            ShuffleMode = ShuffleMode.RoundBased,
            MaxItems = maxItems
        };

    private static ShuffleState RoundState(Guid playlistId, Guid userId, int roundNumber, Guid[] roundOrder, Guid[] played, Guid? lastPlayed = null)
        => new()
        {
            PlaylistId = playlistId,
            UserId = userId,
            RoundNumber = roundNumber,
            Candidates = roundOrder.Select(id => new ShuffleCandidate { ItemId = id, RuntimeTicks = TimeSpan.FromMinutes(10).Ticks }).ToList(),
            RoundOrder = roundOrder.ToList(),
            Played = played.ToHashSet(),
            LastPlayedItemId = lastPlayed
        };

    [Fact]
    public async Task GetUpcoming_ReturnsWindowAndRoundNumber()
    {
        var dir = NewTempDir();
        try
        {
            var fs = new TestSmartListFileSystem(dir);
            var store = new ShuffleStateStore(fs, NullLogger<ShuffleStateStore>.Instance);
            var playlistStore = new PlaylistStore(fs, NullLogger<PlaylistStore>.Instance);
            using var service = new ShuffleService(fs, store, playlistStore, null!, NullLogger<ShuffleService>.Instance);
            var playlistId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            var c = Guid.NewGuid();
            await store.SaveAsync(RoundState(playlistId, userId, 4, [a, b, c], [a]));

            var upcoming = await service.GetUpcomingAsync(RoundPlaylist(playlistId, 2), UserWithId(userId), CancellationToken.None);

            Assert.Equal(4, upcoming.RoundNumber);
            Assert.Equal(new[] { b, c }, upcoming.ItemIds);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GetUpcoming_NoState_ReturnsEmptyRoundZero()
    {
        var dir = NewTempDir();
        try
        {
            var fs = new TestSmartListFileSystem(dir);
            var store = new ShuffleStateStore(fs, NullLogger<ShuffleStateStore>.Instance);
            var playlistStore = new PlaylistStore(fs, NullLogger<PlaylistStore>.Instance);
            using var service = new ShuffleService(fs, store, playlistStore, null!, NullLogger<ShuffleService>.Instance);

            var upcoming = await service.GetUpcomingAsync(RoundPlaylist(Guid.NewGuid(), 5), UserWithId(Guid.NewGuid()), CancellationToken.None);

            Assert.Equal(0, upcoming.RoundNumber);
            Assert.Empty(upcoming.ItemIds);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GetUpcoming_DoesNotWriteStateFile()
    {
        var dir = NewTempDir();
        try
        {
            var fs = new TestSmartListFileSystem(dir);
            var store = new ShuffleStateStore(fs, NullLogger<ShuffleStateStore>.Instance);
            var playlistStore = new PlaylistStore(fs, NullLogger<PlaylistStore>.Instance);
            using var service = new ShuffleService(fs, store, playlistStore, null!, NullLogger<ShuffleService>.Instance);
            var playlistId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            await store.SaveAsync(RoundState(playlistId, userId, 2, [a, b], []));

            var path = fs.GetShuffleStatePath(playlistId.ToString(), userId);
            var before = File.ReadAllText(path);
            var beforeWrite = File.GetLastWriteTimeUtc(path);

            var upcoming = await service.GetUpcomingAsync(RoundPlaylist(playlistId, 1), UserWithId(userId), CancellationToken.None);

            Assert.Equal(new[] { a }, upcoming.ItemIds);
            Assert.Equal(before, File.ReadAllText(path));
            Assert.Equal(beforeWrite, File.GetLastWriteTimeUtc(path));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task GetUpcoming_InvalidPlaylistId_ReturnsEmpty()
    {
        var dir = NewTempDir();
        try
        {
            var fs = new TestSmartListFileSystem(dir);
            var store = new ShuffleStateStore(fs, NullLogger<ShuffleStateStore>.Instance);
            var playlistStore = new PlaylistStore(fs, NullLogger<PlaylistStore>.Instance);
            using var service = new ShuffleService(fs, store, playlistStore, null!, NullLogger<ShuffleService>.Instance);

            var dto = RoundPlaylist(Guid.NewGuid(), 3);
            dto.Id = "not-a-guid";

            var upcoming = await service.GetUpcomingAsync(dto, UserWithId(Guid.NewGuid()), CancellationToken.None);

            Assert.Equal(0, upcoming.RoundNumber);
            Assert.Empty(upcoming.ItemIds);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Consume_ReturnsConsumedRoundAndWindow()
    {
        var dir = NewTempDir();
        try
        {
            var fs = new PlaylistScanningFileSystem(new TestSmartListFileSystem(dir));
            var store = new ShuffleStateStore(fs, NullLogger<ShuffleStateStore>.Instance);
            var playlistStore = new PlaylistStore(fs, NullLogger<PlaylistStore>.Instance);
            using var service = new ShuffleService(fs, store, playlistStore, null!, NullLogger<ShuffleService>.Instance);
            var playlistId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var a = Guid.NewGuid();
            await playlistStore.SaveAsync(RoundPlaylist(playlistId));
            await store.SaveAsync(RoundState(playlistId, userId, 1, [a], []));

            var result = await service.ConsumeAsync(RoundPlaylist(playlistId), UserWithId(userId), a, CancellationToken.None);

            Assert.True(result.Consumed);
            Assert.False(result.AlreadyConsumed);
            Assert.Equal(2, result.RoundNumber);
            Assert.Equal(new[] { a }, result.Window);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Consume_UnknownItem_ReturnsFalseWithCurrentWindow()
    {
        var dir = NewTempDir();
        try
        {
            var fs = new PlaylistScanningFileSystem(new TestSmartListFileSystem(dir));
            var store = new ShuffleStateStore(fs, NullLogger<ShuffleStateStore>.Instance);
            var playlistStore = new PlaylistStore(fs, NullLogger<PlaylistStore>.Instance);
            using var service = new ShuffleService(fs, store, playlistStore, null!, NullLogger<ShuffleService>.Instance);
            var playlistId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            await playlistStore.SaveAsync(RoundPlaylist(playlistId));
            await store.SaveAsync(RoundState(playlistId, userId, 1, [a, b], [a]));

            var result = await service.ConsumeAsync(RoundPlaylist(playlistId), UserWithId(userId), Guid.NewGuid(), CancellationToken.None);

            Assert.False(result.Consumed);
            Assert.False(result.AlreadyConsumed);
            Assert.Equal(1, result.RoundNumber);
            Assert.Equal(new[] { b }, result.Window);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Consume_ItemTheRoundAlreadyPlayed_ReportsAlreadyConsumed()
    {
        var dir = NewTempDir();
        try
        {
            var fs = new PlaylistScanningFileSystem(new TestSmartListFileSystem(dir));
            var store = new ShuffleStateStore(fs, NullLogger<ShuffleStateStore>.Instance);
            var playlistStore = new PlaylistStore(fs, NullLogger<PlaylistStore>.Instance);
            using var service = new ShuffleService(fs, store, playlistStore, null!, NullLogger<ShuffleService>.Instance);
            var playlistId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            await playlistStore.SaveAsync(RoundPlaylist(playlistId));
            await store.SaveAsync(RoundState(playlistId, userId, 1, [a, b], [a], lastPlayed: a));

            // Jellyfin can report the same stop twice. The second event changed nothing, but the item
            // is the one this round last recorded, which is what the boundary gate needs to know.
            var result = await service.ConsumeAsync(RoundPlaylist(playlistId), UserWithId(userId), a, CancellationToken.None);

            Assert.False(result.Consumed);
            Assert.True(result.AlreadyConsumed);
            Assert.Equal(1, result.RoundNumber);
            Assert.Equal(new[] { b }, result.Window);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// Test file system that also finds saved playlist configurations, so that
    /// <see cref="PlaylistStore.GetByIdAsync"/> can re-read a playlist under the shuffle lock.
    /// </summary>
    private sealed class PlaylistScanningFileSystem(TestSmartListFileSystem inner) : ISmartListFileSystem
    {
        public string BasePath => inner.BasePath;

        public string GetSmartListFolderPath(string smartListId) => inner.GetSmartListFolderPath(smartListId);

        public string GetSmartListConfigPath(string smartListId) => inner.GetSmartListConfigPath(smartListId);

        public string? GetSmartListFilePath(string smartListId) => inner.GetSmartListFilePath(smartListId);

        public string[] GetAllSmartListFilePaths() => inner.GetAllSmartListFilePaths();

        public string GetSmartListPath(string fileName) => inner.GetSmartListPath(fileName);

        public string GetLegacyPath(string fileName) => inner.GetLegacyPath(fileName);

        public string GetShuffleFolderPath(string smartListId) => inner.GetShuffleFolderPath(smartListId);

        public string GetShuffleStatePath(string smartListId, Guid userId) => inner.GetShuffleStatePath(smartListId, userId);

        public Task<(SmartPlaylistDto[] Playlists, SmartCollectionDto[] Collections)> GetAllSmartListsAsync()
        {
            var playlists = new List<SmartPlaylistDto>();
            if (Directory.Exists(BasePath))
            {
                foreach (var folder in Directory.GetDirectories(BasePath))
                {
                    var configPath = Path.Combine(folder, "config.json");
                    if (!File.Exists(configPath))
                    {
                        continue;
                    }

                    var dto = JsonSerializer.Deserialize<SmartPlaylistDto>(File.ReadAllText(configPath), SmartListFileSystem.SharedJsonOptions);
                    if (dto is not null && dto.Type == SmartListType.Playlist)
                    {
                        playlists.Add(dto);
                    }
                }
            }

            return Task.FromResult((playlists.ToArray(), Array.Empty<SmartCollectionDto>()));
        }
    }
}
