using Jellyfin.Plugin.SmartLists.Core;
using Jellyfin.Plugin.SmartLists.Core.Models;
using MediaBrowser.Controller.Entities;
using Xunit;

namespace Jellyfin.Plugin.SmartLists.Tests;

public class FilterPlaylistResultTests
{
    private static SmartList CreateList() => new(new SmartPlaylistDto
    {
        Id = Guid.NewGuid().ToString(),
        Name = "Test"
    });

    [Fact]
    public void TryFilterPlaylistItems_NullItems_ReturnsFailure()
    {
        var result = CreateList().TryFilterPlaylistItems(null!, null!, null!, null!);

        Assert.False(result.Success);
        Assert.Empty(result.Items);
    }

    [Fact]
    public void TryFilterPlaylistItems_EmptyItems_ReturnsSuccess()
    {
        var result = CreateList().TryFilterPlaylistItems(Array.Empty<BaseItem>(), null!, null!, null!);

        Assert.True(result.Success);
        Assert.Empty(result.Items);
    }

    [Fact]
    public void FilterPlaylistItems_NullItems_ReturnsEmpty()
    {
        var result = CreateList().FilterPlaylistItems(null!, null!, null!, null!);

        Assert.Empty(result);
    }
}