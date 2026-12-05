using Jellyfin.Plugin.SmartLists.Core.Enums;
using Jellyfin.Plugin.SmartLists.Core.Models;
using Jellyfin.Plugin.SmartLists.Utilities;
using Xunit;

namespace Jellyfin.Plugin.SmartLists.Tests;

public class DtoMapperTests
{
    [Fact]
    public void ToPlaylistDto_SourceIsSmartPlaylistDto_PreservesShuffleMode()
    {
        var source = new SmartPlaylistDto
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Test",
            ShuffleMode = ShuffleMode.RoundBased
        };

        var mapped = DtoMapper.ToPlaylistDto(source);

        Assert.Equal(ShuffleMode.RoundBased, mapped.ShuffleMode);
    }

    /// <summary>
    /// Identity path only: <see cref="DtoMapper.ToPlaylistDto"/> returns a playlist source unchanged, so the
    /// flag survives because the same instance comes back. This deliberately does not claim mapper coverage -
    /// it cannot detect a regression in the mapping initializer.
    /// </summary>
    [Fact]
    public void ToPlaylistDto_PlaylistSource_ReturnsSameInstance_SoShuffleAutoContinueIsUntouched()
    {
        var source = new SmartPlaylistDto { Name = "a", ShuffleAutoContinue = false };

        var target = DtoMapper.ToPlaylistDto(source);

        Assert.Same(source, target);
    }

    [Fact]
    public void ToPlaylistDto_FromNonPlaylistSource_InitializesShuffleAutoContinueToTrue()
    {
        // SmartListDto is abstract, so a collection is the reachable non-playlist source that actually runs
        // the mapper's initializer instead of the identity early return.
        var source = new SmartCollectionDto { Name = "b" };
        var target = DtoMapper.ToPlaylistDto(source);

        Assert.NotSame(source, target);
        Assert.Equal("b", target.Name);
        Assert.True(target.ShuffleAutoContinue);
    }
}
