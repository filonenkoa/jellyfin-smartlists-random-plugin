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

    [Fact]
    public void ToPlaylistDto_PreservesShuffleAutoContinue()
    {
        var source = new SmartPlaylistDto { Name = "a", ShuffleAutoContinue = false };
        var target = DtoMapper.ToPlaylistDto(source);
        Assert.False(target.ShuffleAutoContinue);

        var fromCollection = DtoMapper.ToPlaylistDto(new SmartCollectionDto { Name = "b" });
        Assert.True(fromCollection.ShuffleAutoContinue);
    }
}
