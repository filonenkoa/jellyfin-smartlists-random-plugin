using Jellyfin.Database.Implementations.Enums;
using Jellyfin.Plugin.SmartLists.Core.Enums;
using Jellyfin.Plugin.SmartLists.Core.Models;
using Jellyfin.Plugin.SmartLists.Services.Shared;
using Xunit;

namespace Jellyfin.Plugin.SmartLists.Tests;

public class ShuffleMigrationTests
{
    private static SmartPlaylistDto PlaylistWithSorts(params string[] sortNames) => new()
    {
        Id = Guid.NewGuid().ToString(),
        Name = "Test",
        Order = new OrderDto
        {
            SortOptions = sortNames
                .Select(name => new SortOption { SortBy = name, SortOrder = SortOrder.Ascending })
                .ToList()
        }
    };

    [Fact]
    public void ApplyPostProcessing_LegacyShuffleSort_SetsRoundBasedAndRemovesSort()
    {
        var dto = PlaylistWithSorts("Round Based Shuffle", "Name");

        SmartListFileSystem.ApplyPostProcessing(dto);

        Assert.Equal(ShuffleMode.RoundBased, dto.ShuffleMode);
        Assert.Single(dto.Order!.SortOptions!);
        Assert.Equal("Name", dto.Order.SortOptions![0].SortBy);
    }

    [Fact]
    public void ApplyPostProcessing_OnlyLegacyShuffleSort_AddsNameSort()
    {
        var dto = PlaylistWithSorts("Reshuffle On Open");

        SmartListFileSystem.ApplyPostProcessing(dto);

        Assert.Equal(ShuffleMode.RoundBased, dto.ShuffleMode);
        Assert.Single(dto.Order!.SortOptions!);
        Assert.Equal("Name", dto.Order.SortOptions![0].SortBy);
        Assert.Equal(SortOrder.Ascending, dto.Order.SortOptions![0].SortOrder);
    }

    [Fact]
    public void ApplyPostProcessing_LegacyShuffleOrderName_SetsRoundBased()
    {
        var dto = new SmartPlaylistDto
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Test",
            Order = new OrderDto { Name = "Simple Random Next" }
        };

        SmartListFileSystem.ApplyPostProcessing(dto);

        Assert.Equal(ShuffleMode.RoundBased, dto.ShuffleMode);
        Assert.Equal("Name Ascending", dto.Order!.Name);
    }

    [Fact]
    public void ApplyPostProcessing_CollectionLegacyShuffle_ReplacesWithRandom()
    {
        var dto = new SmartCollectionDto
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Test",
            Order = new OrderDto
            {
                SortOptions =
                [
                    new SortOption { SortBy = "Round Based Shuffle", SortOrder = SortOrder.Ascending }
                ]
            }
        };

        SmartListFileSystem.ApplyPostProcessing(dto);

        Assert.Single(dto.Order!.SortOptions!);
        Assert.Equal("Random", dto.Order.SortOptions![0].SortBy);
    }

    [Fact]
    public void ApplyPostProcessing_IsIdempotent()
    {
        var dto = PlaylistWithSorts("Round Based Shuffle");

        SmartListFileSystem.ApplyPostProcessing(dto);
        SmartListFileSystem.ApplyPostProcessing(dto);

        Assert.Equal(ShuffleMode.RoundBased, dto.ShuffleMode);
        Assert.Single(dto.Order!.SortOptions!);
        Assert.Equal("Name", dto.Order.SortOptions![0].SortBy);
    }
}
