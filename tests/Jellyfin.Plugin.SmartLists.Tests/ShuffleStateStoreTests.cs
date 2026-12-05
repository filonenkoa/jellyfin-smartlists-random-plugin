using Jellyfin.Plugin.SmartLists.Core.Shuffle;
using Jellyfin.Plugin.SmartLists.Services.Playlists;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.SmartLists.Tests;

public class ShuffleStateStoreTests
{
    private static string NewTempDir()
        => Path.Combine(Path.GetTempPath(), "smartlists-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SaveAndLoad_RoundTrips()
    {
        var dir = NewTempDir();
        try
        {
            var store = new ShuffleStateStore(new TestSmartListFileSystem(dir), NullLogger<ShuffleStateStore>.Instance);
            var playlistId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var state = new ShuffleState
            {
                PlaylistId = playlistId,
                UserId = userId,
                RoundNumber = 3,
                Candidates = [new ShuffleCandidate { ItemId = Guid.NewGuid(), RuntimeTicks = 123 }],
                RoundOrder = [Guid.NewGuid()],
                Played = [Guid.NewGuid()],
                LastPlayedItemId = Guid.NewGuid(),
            };

            await store.SaveAsync(state);
            var loaded = await store.LoadAsync(playlistId, userId);

            Assert.NotNull(loaded);
            Assert.Equal(3, loaded!.RoundNumber);
            Assert.Single(loaded.Candidates);
            Assert.Equal(state.Candidates[0].ItemId, loaded.Candidates[0].ItemId);
            Assert.Equal(123, loaded.Candidates[0].RuntimeTicks);
            Assert.Equal(state.RoundOrder, loaded.RoundOrder);
            Assert.True(loaded.Played.SetEquals(state.Played));
            Assert.Equal(state.LastPlayedItemId, loaded.LastPlayedItemId);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Load_CorruptFile_ReturnsNull()
    {
        var dir = NewTempDir();
        try
        {
            var fs = new TestSmartListFileSystem(dir);
            var store = new ShuffleStateStore(fs, NullLogger<ShuffleStateStore>.Instance);
            var playlistId = Guid.NewGuid();
            var userId = Guid.NewGuid();
            var path = fs.GetShuffleStatePath(playlistId.ToString(), userId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "{ not json");

            Assert.Null(await store.LoadAsync(playlistId, userId));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task DeleteAll_RemovesStateFiles()
    {
        var dir = NewTempDir();
        try
        {
            var fs = new TestSmartListFileSystem(dir);
            var store = new ShuffleStateStore(fs, NullLogger<ShuffleStateStore>.Instance);
            var playlistId = Guid.NewGuid();
            await store.SaveAsync(new ShuffleState { PlaylistId = playlistId, UserId = Guid.NewGuid() });
            await store.SaveAsync(new ShuffleState { PlaylistId = playlistId, UserId = Guid.NewGuid() });

            await store.DeleteAllAsync(playlistId);

            var shuffleFolder = fs.GetShuffleFolderPath(playlistId.ToString());
            Assert.True(!Directory.Exists(shuffleFolder) || Directory.GetFiles(shuffleFolder).Length == 0);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}