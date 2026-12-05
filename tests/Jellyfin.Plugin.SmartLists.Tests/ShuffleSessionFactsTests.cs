using MediaBrowser.Model.Session;
using Jellyfin.Plugin.SmartLists.Core.Shuffle;
using Xunit;

namespace Jellyfin.Plugin.SmartLists.Tests;

public class ShuffleSessionFactsTests
{
    [Fact]
    public void Extract_SplitsQueueAtCurrentItem()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var queue = new[] { new QueueItem { Id = a }, new QueueItem { Id = b }, new QueueItem { Id = c } };

        var facts = ShuffleSessionFacts.Extract(queue, b);

        Assert.Equal(new[] { a, b, c }, facts.QueueIds);
        Assert.Equal(new[] { c }, facts.AheadIds);
        Assert.Equal(1, facts.QueueRemaining);
    }

    [Fact]
    public void Extract_CurrentItemLast_HasNoRemaining()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var queue = new[] { new QueueItem { Id = a }, new QueueItem { Id = b } };

        var facts = ShuffleSessionFacts.Extract(queue, b);

        Assert.Empty(facts.AheadIds);
        Assert.Equal(0, facts.QueueRemaining);
    }

    [Fact]
    public void Extract_ItemNotInQueue_TreatsWholeQueueAsAhead()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var queue = new[] { new QueueItem { Id = a }, new QueueItem { Id = b } };

        var facts = ShuffleSessionFacts.Extract(queue, Guid.NewGuid());

        Assert.Equal(new[] { a, b }, facts.AheadIds);
        Assert.Equal(2, facts.QueueRemaining);
    }

    [Fact]
    public void Extract_NullQueue_IsEmpty()
    {
        var facts = ShuffleSessionFacts.Extract(null, Guid.NewGuid());

        Assert.Empty(facts.QueueIds);
        Assert.Empty(facts.AheadIds);
        Assert.Equal(0, facts.QueueRemaining);
    }

    [Fact]
    public void Extract_DuplicateItemUsesLastOccurrence()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var queue = new[] { new QueueItem { Id = a }, new QueueItem { Id = b }, new QueueItem { Id = a } };

        Assert.Empty(ShuffleSessionFacts.Extract(queue, a).AheadIds);
    }
}
