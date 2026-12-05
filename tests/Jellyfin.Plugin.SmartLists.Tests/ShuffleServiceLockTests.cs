using Jellyfin.Plugin.SmartLists.Services.Playlists;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.SmartLists.Tests;

public class ShuffleServiceLockTests
{
    [Fact]
    public async Task AcquireLock_SerializesSamePlaylistAndUser()
    {
        var dir = Path.Combine(Path.GetTempPath(), "smartlists-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var fs = new TestSmartListFileSystem(dir);
            var store = new ShuffleStateStore(fs, NullLogger<ShuffleStateStore>.Instance);
            var playlistStore = new PlaylistStore(fs, NullLogger<PlaylistStore>.Instance);
            using var service = new ShuffleService(fs, store, playlistStore, null!, NullLogger<ShuffleService>.Instance);
            var playlistId = Guid.NewGuid();
            var userId = Guid.NewGuid();

            var first = await service.AcquireLockAsync(playlistId, userId, CancellationToken.None);
            var secondTask = service.AcquireLockAsync(playlistId, userId, CancellationToken.None);

            Assert.False(secondTask.IsCompleted);

            await first.DisposeAsync();
            var second = await secondTask;
            await second.DisposeAsync();
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
