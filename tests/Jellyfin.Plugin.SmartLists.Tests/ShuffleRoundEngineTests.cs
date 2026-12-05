using Jellyfin.Plugin.SmartLists.Core.Shuffle;
using Xunit;

namespace Jellyfin.Plugin.SmartLists.Tests;

public class ShuffleRoundEngineTests
{
    private static ShuffleCandidate C(Guid id, long ticks = 0) => new() { ItemId = id, RuntimeTicks = ticks };

    private static ShuffleState NewState(params Guid[] ids) => new()
    {
        PlaylistId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Candidates = ids.Select(id => C(id)).ToList(),
        RoundOrder = ids.ToList(),
    };

    [Fact]
    public void Reconcile_NewState_CreatesRoundWithAllCandidates()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var state = new ShuffleState();

        ShuffleRoundEngine.Reconcile(state, new[] { C(a), C(b), C(c) }, new Random(1));

        Assert.Equal(1, state.RoundNumber);
        Assert.Equal(3, state.RoundOrder.Count);
        Assert.Equal(3, state.RoundOrder.Distinct().Count());
        Assert.Empty(state.Played);
    }

    [Fact]
    public void Reconcile_PreservesExistingUnplayedOrder()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var d = Guid.NewGuid();
        var state = NewState(a, b, c);
        state.Played.Add(a);

        ShuffleRoundEngine.Reconcile(state, new[] { C(a), C(b), C(c), C(d) }, new Random(2));

        Assert.Equal(new[] { a, b, c }, state.RoundOrder.Take(3));
        Assert.Contains(d, state.RoundOrder.Skip(3));
    }

    [Fact]
    public void Reconcile_RemovesMissingCandidates()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var state = NewState(a, b, c);
        state.Played.Add(b);

        ShuffleRoundEngine.Reconcile(state, new[] { C(a), C(c) }, new Random(3));

        Assert.Equal(new[] { a, c }, state.RoundOrder);
        Assert.Empty(state.Played);
        Assert.Equal(new[] { a, c }, state.Candidates.Select(x => x.ItemId));
    }

    [Fact]
    public void Reconcile_AppendsNewCandidatesWithoutReshufflingExisting()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var state = NewState(a, b);

        ShuffleRoundEngine.Reconcile(state, new[] { C(a), C(b), C(c) }, new Random(4));

        Assert.Equal(new[] { a, b }, state.RoundOrder.Take(2));
        Assert.Equal(c, state.RoundOrder[2]);
    }

    [Fact]
    public void Reconcile_DoesNotResetRoundWhenUnplayedRemain()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var state = NewState(a, b);
        state.Played.Add(a);

        ShuffleRoundEngine.Reconcile(state, new[] { C(a), C(b) }, new Random(5));

        Assert.Equal(0, state.RoundNumber);
        Assert.Equal(new[] { a, b }, state.RoundOrder);
        Assert.Single(state.Played);
    }

    [Fact]
    public void Reconcile_StartsNewRoundWhenAllPlayed()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var state = NewState(a, b);
        state.RoundNumber = 1;
        state.Played.Add(a);
        state.Played.Add(b);

        ShuffleRoundEngine.Reconcile(state, new[] { C(a), C(b) }, new Random(6));

        Assert.Equal(2, state.RoundNumber);
        Assert.Empty(state.Played);
        Assert.Equal(2, state.RoundOrder.Count);
    }

    [Fact]
    public void Reconcile_EmptyCandidates_EmptiesState()
    {
        var a = Guid.NewGuid();
        var state = NewState(a);

        ShuffleRoundEngine.Reconcile(state, Array.Empty<ShuffleCandidate>(), new Random(7));

        Assert.Empty(state.Candidates);
        Assert.Empty(state.RoundOrder);
        Assert.Empty(state.Played);
    }

    [Fact]
    public void Consume_IsIdempotent()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var state = NewState(a, b);

        Assert.True(ShuffleRoundEngine.Consume(state, a, new Random(8)));
        Assert.False(ShuffleRoundEngine.Consume(state, a, new Random(8)));
        Assert.Single(state.Played);
    }

    [Fact]
    public void Consume_LastItem_StartsNewRoundAndClearsPlayed()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var state = NewState(a, b);
        state.RoundNumber = 1;
        state.Played.Add(a);

        Assert.True(ShuffleRoundEngine.Consume(state, b, new Random(9)));

        Assert.Equal(2, state.RoundNumber);
        Assert.Empty(state.Played);
        Assert.Equal(2, state.RoundOrder.Count);
    }

    [Fact]
    public void Consume_ItemNotInRound_ReturnsFalseAndChangesNothing()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var state = NewState(a);

        Assert.False(ShuffleRoundEngine.Consume(state, b, new Random(10)));

        Assert.Empty(state.Played);
        Assert.Equal(new[] { a }, state.RoundOrder);
    }

    [Fact]
    public void BuildWindow_RespectsMaxItems()
    {
        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        var state = NewState(ids);

        var window = ShuffleRoundEngine.BuildWindow(state, 2, 0);

        Assert.Equal(ids.Take(2), window);
    }

    [Fact]
    public void BuildWindow_RespectsMaxPlayTime()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var state = NewState(a, b, c);
        state.Candidates = new[]
        {
            C(a, TimeSpan.FromMinutes(60).Ticks),
            C(b, TimeSpan.FromMinutes(60).Ticks),
            C(c, TimeSpan.FromMinutes(60).Ticks)
        }.ToList();

        var window = ShuffleRoundEngine.BuildWindow(state, 0, 90);

        Assert.Equal(new[] { a }, window);
    }

    [Fact]
    public void BuildWindow_AlwaysIncludesFirstItemOverTimeLimit()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var state = NewState(a, b);
        state.Candidates = new[]
        {
            C(a, TimeSpan.FromMinutes(120).Ticks),
            C(b, TimeSpan.FromMinutes(10).Ticks)
        }.ToList();

        var window = ShuffleRoundEngine.BuildWindow(state, 0, 90);

        Assert.Equal(new[] { a }, window);
    }

    [Fact]
    public void BuildWindow_ZeroLimits_ReturnsAllUnplayed()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var state = NewState(a, b, c);
        state.Played.Add(b);

        var window = ShuffleRoundEngine.BuildWindow(state, 0, 0);

        Assert.Equal(new[] { a, c }, window);
    }

    [Fact]
    public void Consume_VersionMismatch_ReturnsFalse()
    {
        var a = Guid.NewGuid();
        var state = NewState(a);
        state.Version = 2;

        Assert.False(ShuffleRoundEngine.Consume(state, a, new Random(12)));
        Assert.Empty(state.Played);
    }

    [Fact]
    public void StartNewRound_WithFixedSeed_ProducesKnownPermutation()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var state = new ShuffleState();

        ShuffleRoundEngine.Reconcile(state, new[] { C(a), C(b), C(c) }, new Random(42));

        // Fisher-Yates with seed 42 on [a, b, c] yields [b, a, c]. A no-op shuffle
        // would return the input order and fail both assertions below.
        Assert.Equal(new[] { b, a, c }, state.RoundOrder);
        Assert.False(state.RoundOrder.SequenceEqual(new[] { a, b, c }));
    }

    [Fact]
    public void StartNewRound_SeedThatShufflesLastPlayedFirst_SwapsItAway()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var state = NewState(a, b, c);
        state.Version = 1;
        state.RoundNumber = 1;
        state.LastPlayedItemId = a;
        state.Played.Add(a);
        state.Played.Add(b);
        state.Played.Add(c);

        // Seed 7 shuffles [a, b, c] into [a, c, b], so the pre-swap order would
        // repeat the last-played item first. The swap must move it away.
        ShuffleRoundEngine.Reconcile(state, new[] { C(a), C(b), C(c) }, new Random(7));

        Assert.Equal(new[] { b, c, a }, state.RoundOrder);
        Assert.NotEqual(a, state.RoundOrder[0]);
    }

    [Fact]
    public void StartNewRound_NeverPutsLastPlayedFirst_MultiSeed()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();

        for (var seed = 0; seed < 60; seed++)
        {
            var state = NewState(a, b, c);
            state.Version = 1;
            state.RoundNumber = 1;
            state.LastPlayedItemId = a;
            state.Played.Add(a);
            state.Played.Add(b);
            state.Played.Add(c);

            ShuffleRoundEngine.Reconcile(state, new[] { C(a), C(b), C(c) }, new Random(seed));

            Assert.True(state.RoundOrder[0] != a, $"Seed {seed} placed the last-played item first.");
        }
    }
}