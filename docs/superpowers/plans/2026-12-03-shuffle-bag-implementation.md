# Shuffle-Bag Playback Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace the three fake shuffle sort options with one persisted, round-based shuffle playback mode for smart playlists.

**Architecture:** A pure `ShuffleRoundEngine` owns reconcile/consume/window logic. `ShuffleStateStore` persists per-playlist/per-user JSON. `ShuffleService` serializes access with a per-`(playlist, user)` lock and rewrites the Jellyfin playlist. `PlaylistService` reconciles on refresh. A hosted service consumes an item on `PlaybackStopped`.

**Tech Stack:** C# 13 / .NET 9, Jellyfin 10.11 APIs, xUnit, System.Text.Json.

**Spec:** `docs/superpowers/specs/2026-12-02-shuffle-bag-design.md`

## Global Constraints

- Playlists only. Collections keep their current behavior; their legacy shuffle sorts become `Random`.
- `ShuffleMode` has exactly two values: `None = 0`, `RoundBased = 1`.
- Shuffle is a playlist property (`SmartPlaylistDto.ShuffleMode`), not a sort option.
- State path: `{DataPath}/smartlists/{smartPlaylistId}/shuffle/{userId:N}.json`.
- Consume on `ISessionManager.PlaybackStopped` regardless of `PlayedToCompletion`; a skip counts.
- The per-`(playlistId, userId)` lock covers the state update **and** the Jellyfin `LinkedChildren` write.
- `MaxItems` and `MaxPlayTimeMinutes` are a sliding window over the full round, not the round size. Always include the first unplayed item, even if it exceeds the time limit.
- A failed rule evaluation must preserve the existing round; a successful empty result empties it.
- No new JavaScript file is added, so `Plugin.cs` and `.csproj` need no embedded-resource changes.
- UI code must not use ES6 template literals and must not use `is="emby-input"`.
- Tests target `net9.0`; the local machine needs a .NET 9 SDK installed under `C:\Temp\opencode\dotnet9`.
- Follow existing file patterns: `ConfigureAwait(false)`, temp-file + `File.Replace`/`File.Move` persistence, `SmartListFileSystem.SharedJsonOptions`.
- The plugin builds with `GenerateDocumentationFile` and `TreatWarningsAsErrors`; add XML doc comments to every new public type and member, and keep StyleCop/analyzer warnings at zero.

## Review Focus

1. **Transient rule failure:** a refresh that cannot evaluate rules (missing referenced user, unexpected exception) must leave the current round and playlist untouched. Pinned by `TryFilterPlaylistItems_NullInputs_ReturnsFailure` in Task 5 and the `Success == false` branch in Task 7.
2. **Refresh/playback race:** a refresh that started before a playback stop must not write an older window after the stop. Pinned by `AcquireLock_SerializesSamePlaylistAndUser` in Task 6.
3. **Successful empty result:** a valid refresh that matches nothing must empty the round so a later refresh can start a new one. Pinned by `Reconcile_EmptyCandidates_EmptiesState` in Task 2.
4. **First item over the time limit:** the visible window must not become empty when the next unplayed item is longer than `MaxPlayTimeMinutes`. Pinned by `BuildWindow_AlwaysIncludesFirstItemOverTimeLimit` in Task 2.
5. **Legacy shuffle config:** a config with `"Round Based Shuffle"`, `"Reshuffle On Open"`, or `"Simple Random Next"` must load as shuffle without an empty sort list. Pinned by the migration tests in Task 4.

---

## File Structure

**New production files**

- `Jellyfin.Plugin.SmartLists/Core/Shuffle/ShuffleState.cs` — persisted state and candidate model.
- `Jellyfin.Plugin.SmartLists/Core/Shuffle/ShuffleRoundEngine.cs` — pure reconcile/consume/window logic.
- `Jellyfin.Plugin.SmartLists/Core/Models/FilterPlaylistResult.cs` — items plus evaluation-success flag.
- `Jellyfin.Plugin.SmartLists/Services/Playlists/ShuffleStateStore.cs` — JSON persistence and path handling.
- `Jellyfin.Plugin.SmartLists/Services/Playlists/ShuffleService.cs` — locking, reconciliation, consumption, playlist rewrite.
- `Jellyfin.Plugin.SmartLists/Services/Shared/ShufflePlaybackHostedService.cs` — `PlaybackStopped` subscription.

**New test files**

- `tests/Jellyfin.Plugin.SmartLists.Tests/Jellyfin.Plugin.SmartLists.Tests.csproj`
- `tests/Jellyfin.Plugin.SmartLists.Tests/ShuffleRoundEngineTests.cs`
- `tests/Jellyfin.Plugin.SmartLists.Tests/ShuffleStateStoreTests.cs`
- `tests/Jellyfin.Plugin.SmartLists.Tests/ShuffleMigrationTests.cs`
- `tests/Jellyfin.Plugin.SmartLists.Tests/FilterPlaylistResultTests.cs`
- `tests/Jellyfin.Plugin.SmartLists.Tests/ShuffleServiceLockTests.cs`
- `tests/Jellyfin.Plugin.SmartLists.Tests/TestSmartListFileSystem.cs`

**New documentation**

- `docs/content/user-guide/shuffle.md`

**Deleted files**

- `Jellyfin.Plugin.SmartLists/Core/Orders/RoundBasedShuffleOrder.cs`
- `Jellyfin.Plugin.SmartLists/Core/Orders/ReshuffleOnOpenOrder.cs`
- `Jellyfin.Plugin.SmartLists/Core/Orders/SimpleRandomNextOrder.cs`

**Modified production files**

- `Jellyfin.Plugin.SmartLists/Core/Enums/ShuffleMode.cs`
- `Jellyfin.Plugin.SmartLists/Core/Models/SmartPlaylistDto.cs`
- `Jellyfin.Plugin.SmartLists/Core/SmartList.cs`
- `Jellyfin.Plugin.SmartLists/Services/Shared/SmartListFileSystem.cs`
- `Jellyfin.Plugin.SmartLists/Services/Playlists/PlaylistService.cs`
- `Jellyfin.Plugin.SmartLists/ServiceRegistrator.cs`
- `Jellyfin.Plugin.SmartLists/Services/Shared/AutoRefreshHostedService.cs`
- `Jellyfin.Plugin.SmartLists/Services/Shared/ManualRefreshService.cs`
- `Jellyfin.Plugin.SmartLists/Services/Shared/RefreshQueueService.cs`
- `Jellyfin.Plugin.SmartLists/Api/Controllers/SmartListController.cs`
- `Jellyfin.Plugin.SmartLists/Configuration/config-core.js`
- `Jellyfin.Plugin.SmartLists/Configuration/config-sorts.js`
- `Jellyfin.Plugin.SmartLists/Configuration/config-lists.js`
- `Jellyfin.Plugin.SmartLists/Configuration/config.html`
- `Jellyfin.Plugin.SmartLists/Configuration/user-playlists.html`
- `docs/mkdocs.yml`
- `docs/content/user-guide/sorting-and-limits.md`
- `docs/content/user-guide/configuration.md`
- `manifest.json`
- `Jellyfin.Plugin.SmartLists.sln`
- `.github/workflows/release.yml`

---

### Task 1: Test Project and .NET 9 Toolchain

**Files:**
- Create: `tests/Jellyfin.Plugin.SmartLists.Tests/Jellyfin.Plugin.SmartLists.Tests.csproj`
- Modify: `Jellyfin.Plugin.SmartLists.sln`

**Interfaces:**
- Consumes: nothing.
- Produces: a runnable xUnit test project that references the plugin project.

- [ ] **Step 1: Install the .NET 9 SDK locally if it is missing**

Run:
```powershell
dotnet --list-sdks
if (-not (Test-Path "C:\Temp\opencode\dotnet9\dotnet.exe")) {
    Invoke-WebRequest -Uri https://dot.net/v1/dotnet-install.ps1 -OutFile C:\Temp\opencode\dotnet-install.ps1
    & C:\Temp\opencode\dotnet-install.ps1 -Channel 9.0 -InstallDir C:\Temp\opencode\dotnet9
}
C:\Temp\opencode\dotnet9\dotnet.exe --list-sdks
```
Expected: a `9.0.x` SDK is listed.

- [ ] **Step 2: Create the xUnit project and wire it into the solution**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe new xunit -n Jellyfin.Plugin.SmartLists.Tests -o tests/Jellyfin.Plugin.SmartLists.Tests --framework net9.0
C:\Temp\opencode\dotnet9\dotnet.exe sln Jellyfin.Plugin.SmartLists.sln add tests/Jellyfin.Plugin.SmartLists.Tests/Jellyfin.Plugin.SmartLists.Tests.csproj
C:\Temp\opencode\dotnet9\dotnet.exe add tests/Jellyfin.Plugin.SmartLists.Tests/Jellyfin.Plugin.SmartLists.Tests.csproj reference Jellyfin.Plugin.SmartLists/Jellyfin.Plugin.SmartLists.csproj
```
Expected: the solution contains both projects and the test project references the plugin.

Also add a `Run tests` step to `.github/workflows/release.yml` immediately after `Restore dependencies`:

```yaml
      - name: Run tests
        run: dotnet test Jellyfin.Plugin.SmartLists.sln --configuration Release --no-restore
```

- [ ] **Step 3: Run the template test**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe test Jellyfin.Plugin.SmartLists.sln --configuration Release
```
Expected: `Passed!` with 1 test.

- [ ] **Step 4: Commit**

```powershell
git add Jellyfin.Plugin.SmartLists.sln tests/Jellyfin.Plugin.SmartLists.Tests .github/workflows/release.yml
git commit -m "test: add shuffle test project"
```

---

### Task 2: Pure Shuffle Round Engine

**Files:**
- Create: `Jellyfin.Plugin.SmartLists/Core/Shuffle/ShuffleState.cs`
- Create: `Jellyfin.Plugin.SmartLists/Core/Shuffle/ShuffleRoundEngine.cs`
- Test: `tests/Jellyfin.Plugin.SmartLists.Tests/ShuffleRoundEngineTests.cs`

**Interfaces:**
- Consumes: nothing.
- Produces:
  - `ShuffleState` with `Version`, `PlaylistId`, `UserId`, `RoundNumber`, `Candidates`, `RoundOrder`, `Played`, `LastPlayedItemId`, `UpdatedUtc`.
  - `ShuffleCandidate` with `ItemId`, `RuntimeTicks`.
  - `ShuffleRoundEngine.Reconcile(ShuffleState, IReadOnlyList<ShuffleCandidate>, Random)`.
  - `ShuffleRoundEngine.Consume(ShuffleState, Guid, Random) -> bool`.
  - `ShuffleRoundEngine.BuildWindow(ShuffleState, int maxItems, int maxPlayTimeMinutes) -> IReadOnlyList<Guid>`.

- [ ] **Step 1: Write the failing engine tests**

Create `ShuffleRoundEngineTests.cs` with these tests. Use `using Jellyfin.Plugin.SmartLists.Core.Shuffle;`.

```csharp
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
    public void StartNewRound_DoesNotPutLastPlayedFirst()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var c = Guid.NewGuid();
        var state = NewState(a, b, c);
        state.RoundNumber = 1;
        state.LastPlayedItemId = a;
        state.Played.Add(a);
        state.Played.Add(b);
        state.Played.Add(c);

        ShuffleRoundEngine.Reconcile(state, new[] { C(a), C(b), C(c) }, new Random(11));

        Assert.NotEqual(a, state.RoundOrder[0]);
    }
}
```

- [ ] **Step 2: Run the tests to verify they fail**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe test tests/Jellyfin.Plugin.SmartLists.Tests/Jellyfin.Plugin.SmartLists.Tests.csproj --filter "FullyQualifiedName~ShuffleRoundEngineTests"
```
Expected: build fails because `ShuffleState` and `ShuffleRoundEngine` do not exist.

- [ ] **Step 3: Implement the state model**

Create `ShuffleState.cs`:

```csharp
using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.SmartLists.Core.Shuffle
{
    public sealed class ShuffleState
    {
        public int Version { get; set; } = 1;
        public Guid PlaylistId { get; set; }
        public Guid UserId { get; set; }
        public int RoundNumber { get; set; }
        public List<ShuffleCandidate> Candidates { get; set; } = [];
        public List<Guid> RoundOrder { get; set; } = [];
        public HashSet<Guid> Played { get; set; } = [];
        public Guid? LastPlayedItemId { get; set; }
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class ShuffleCandidate
    {
        public Guid ItemId { get; set; }
        public long RuntimeTicks { get; set; }
    }
}
```

- [ ] **Step 4: Implement the pure engine**

Create `ShuffleRoundEngine.cs`. Use this behavior:

- Make the engine null-safe: treat `null` `Candidates`, `RoundOrder`, or `Played` as empty collections. Add XML doc comments to every new public type and member (the plugin builds with `GenerateDocumentationFile` and `TreatWarningsAsErrors`).
- `Reconcile`:
  1. If `state.Version != 1`, clear `RoundNumber`, `Candidates`, `RoundOrder`, `Played`, `LastPlayedItemId`, then set `Version = 1`.
  2. Set `state.Candidates` to the input, deduplicated by `ItemId` (first occurrence wins).
  3. Keep only IDs in `RoundOrder` that are still candidates, preserving order and removing duplicates.
  4. Keep only IDs in `Played` that are still candidates.
  5. If `RoundOrder` is empty and candidates exist, call `StartNewRound`.
  6. Otherwise collect candidate IDs not in `RoundOrder` and not in `Played`; shuffle them; append to `RoundOrder`.
  7. If every `RoundOrder` ID is in `Played`, call `StartNewRound`.
  8. Set `UpdatedUtc = DateTime.UtcNow`.
- `Consume`:
  1. Return `false` if `state.Version != 1` or the item is not a candidate, not in `RoundOrder`, or already in `Played`.
  2. Add it to `Played`; set `LastPlayedItemId`; set `UpdatedUtc`.
  3. If every `RoundOrder` ID is in `Played`, call `StartNewRound`.
  4. Return `true`.
- `StartNewRound`: increment `RoundNumber`, set `RoundOrder` to a Fisher-Yates shuffle of all candidate IDs, clear `Played`, and if `LastPlayedItemId` is first and `RoundOrder.Count > 1`, swap first with `random.Next(1, Count)`.
- `BuildWindow`: treat `maxItems <= 0` and `maxPlayTimeMinutes <= 0` as unlimited. Build a runtime dictionary defensively (last duplicate wins). Iterate `RoundOrder`, skip `Played`, stop at `maxItems`, and stop before an item that would push cumulative runtime over `maxPlayTimeMinutes`. Always include the first visible item. Treat unknown or negative runtime as 0.
- Fisher-Yates loop:
```csharp
for (var i = list.Count - 1; i > 0; i--)
{
    var j = random.Next(i + 1);
    (list[i], list[j]) = (list[j], list[i]);
}
```
- Suppress CA5394 around `random.Next` with the same comment used in `RandomOrder.cs`.

- [ ] **Step 5: Run the tests to verify they pass**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe test tests/Jellyfin.Plugin.SmartLists.Tests/Jellyfin.Plugin.SmartLists.Tests.csproj --filter "FullyQualifiedName~ShuffleRoundEngineTests"
```
Expected: all 15 tests pass.

- [ ] **Step 6: Commit**

```powershell
git add Jellyfin.Plugin.SmartLists/Core/Shuffle tests/Jellyfin.Plugin.SmartLists.Tests/ShuffleRoundEngineTests.cs
git commit -m "feat: add pure shuffle round engine"
```

---

### Task 3: Shuffle State Persistence

**Files:**
- Modify: `Jellyfin.Plugin.SmartLists/Services/Shared/SmartListFileSystem.cs`
- Create: `Jellyfin.Plugin.SmartLists/Services/Playlists/ShuffleStateStore.cs`
- Test: `tests/Jellyfin.Plugin.SmartLists.Tests/TestSmartListFileSystem.cs`
- Test: `tests/Jellyfin.Plugin.SmartLists.Tests/ShuffleStateStoreTests.cs`

**Interfaces:**
- Consumes: `ShuffleState`, `ShuffleCandidate` from Task 2.
- Produces:
  - `ISmartListFileSystem.GetShuffleFolderPath(string smartListId) -> string`.
  - `ISmartListFileSystem.GetShuffleStatePath(string smartListId, Guid userId) -> string`.
  - `ShuffleStateStore.LoadAsync(Guid playlistId, Guid userId, CancellationToken) -> Task<ShuffleState?>`.
  - `ShuffleStateStore.SaveAsync(ShuffleState state, CancellationToken) -> Task`.
  - `ShuffleStateStore.DeleteAsync(Guid playlistId, Guid userId, CancellationToken) -> Task`.
  - `ShuffleStateStore.DeleteAllAsync(Guid playlistId, CancellationToken) -> Task`.

- [ ] **Step 1: Write the failing persistence tests**

Create `TestSmartListFileSystem.cs`:

```csharp
using Jellyfin.Plugin.SmartLists.Core.Models;
using Jellyfin.Plugin.SmartLists.Services.Shared;

namespace Jellyfin.Plugin.SmartLists.Tests;

internal sealed class TestSmartListFileSystem(string basePath) : ISmartListFileSystem
{
    public string BasePath { get; } = basePath;

    public string GetSmartListFolderPath(string smartListId) => Path.Combine(BasePath, smartListId);
    public string GetSmartListConfigPath(string smartListId) => Path.Combine(GetSmartListFolderPath(smartListId), "config.json");
    public string? GetSmartListFilePath(string smartListId) => null;
    public string[] GetAllSmartListFilePaths() => Array.Empty<string>();
    public string GetSmartListPath(string fileName) => Path.Combine(BasePath, fileName + ".json");
    public string GetLegacyPath(string fileName) => Path.Combine(BasePath, "legacy", fileName + ".json");

    public Task<(SmartPlaylistDto[] Playlists, SmartCollectionDto[] Collections)> GetAllSmartListsAsync()
        => Task.FromResult((Array.Empty<SmartPlaylistDto>(), Array.Empty<SmartCollectionDto>()));

    public string GetShuffleFolderPath(string smartListId) => Path.Combine(GetSmartListFolderPath(smartListId), "shuffle");
    public string GetShuffleStatePath(string smartListId, Guid userId) => Path.Combine(GetShuffleFolderPath(smartListId), userId.ToString("N") + ".json");
}
```

Create `ShuffleStateStoreTests.cs`:

```csharp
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
```

- [ ] **Step 2: Run the tests to verify they fail**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe test tests/Jellyfin.Plugin.SmartLists.Tests/Jellyfin.Plugin.SmartLists.Tests.csproj --filter "FullyQualifiedName~ShuffleStateStoreTests"
```
Expected: build fails because the interface methods and `ShuffleStateStore` do not exist.

- [ ] **Step 3: Add the shuffle paths to the file system**

In `SmartListFileSystem.cs`, add to `ISmartListFileSystem`:

```csharp
string GetShuffleFolderPath(string smartListId);
string GetShuffleStatePath(string smartListId, Guid userId);
```

Implement in `SmartListFileSystem`:

```csharp
public string GetShuffleFolderPath(string smartListId)
{
    return Path.Combine(GetSmartListFolderPath(smartListId), "shuffle");
}

public string GetShuffleStatePath(string smartListId, Guid userId)
{
    if (userId == Guid.Empty)
    {
        throw new ArgumentException("User ID cannot be empty", nameof(userId));
    }

    return Path.Combine(GetShuffleFolderPath(smartListId), $"{userId:N}.json");
}
```

- [ ] **Step 4: Implement `ShuffleStateStore`**

Create `ShuffleStateStore.cs` with the four public methods. Behavior:

- `LoadAsync`: return `null` if the file is missing. Deserialize with `SmartListFileSystem.SharedJsonOptions`. Return `null` if deserialization yields `null`, `PlaylistId`/`UserId` do not match the requested values, or the file is corrupt (catch `JsonException`, `NotSupportedException`, `FileNotFoundException`, and `DirectoryNotFoundException`; log a warning). Do not throw for corrupt state. Normalize `Candidates`, `RoundOrder`, and `Played` to empty collections when JSON sets them to `null`.
- `SaveAsync`: create the shuffle directory, serialize to `path + ".tmp"`, flush, then `File.Replace` when the destination exists and `File.Move` otherwise. Delete the temp file in `finally`. Set `UpdatedUtc = DateTime.UtcNow`.
- `DeleteAsync`: delete the user's state file if it exists; ignore missing files.
- `DeleteAllAsync`: delete all `*.json` files in the shuffle folder if it exists; catch and log failures.

Use `ILogger<ShuffleStateStore>` and `ConfigureAwait(false)`.

- [ ] **Step 5: Run the tests to verify they pass**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe test tests/Jellyfin.Plugin.SmartLists.Tests/Jellyfin.Plugin.SmartLists.Tests.csproj --filter "FullyQualifiedName~ShuffleStateStoreTests"
```
Expected: all 3 tests pass.

- [ ] **Step 6: Commit**

```powershell
git add Jellyfin.Plugin.SmartLists/Services/Shared/SmartListFileSystem.cs Jellyfin.Plugin.SmartLists/Services/Playlists/ShuffleStateStore.cs tests/Jellyfin.Plugin.SmartLists.Tests/TestSmartListFileSystem.cs tests/Jellyfin.Plugin.SmartLists.Tests/ShuffleStateStoreTests.cs
git commit -m "feat: persist shuffle round state"
```

---

### Task 4: Shuffle Mode, DTO, and Legacy Migration

**Files:**
- Modify: `Jellyfin.Plugin.SmartLists/Core/Enums/ShuffleMode.cs`
- Modify: `Jellyfin.Plugin.SmartLists/Core/Models/SmartPlaylistDto.cs`
- Modify: `Jellyfin.Plugin.SmartLists/Services/Shared/SmartListFileSystem.cs`
- Modify: `Jellyfin.Plugin.SmartLists/Core/SmartList.cs`
- Delete: `Jellyfin.Plugin.SmartLists/Core/Orders/RoundBasedShuffleOrder.cs`
- Delete: `Jellyfin.Plugin.SmartLists/Core/Orders/ReshuffleOnOpenOrder.cs`
- Delete: `Jellyfin.Plugin.SmartLists/Core/Orders/SimpleRandomNextOrder.cs`
- Test: `tests/Jellyfin.Plugin.SmartLists.Tests/ShuffleMigrationTests.cs`

**Interfaces:**
- Consumes: `ShuffleMode` from `Core.Enums`.
- Produces:
  - `ShuffleMode.None` and `ShuffleMode.RoundBased` only.
  - `SmartPlaylistDto.ShuffleMode`.
  - `SmartListFileSystem.ApplyPostProcessing` migration of legacy shuffle sort names.

- [ ] **Step 1: Write the failing migration tests**

Create `ShuffleMigrationTests.cs`:

```csharp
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
```

- [ ] **Step 2: Run the tests to verify they fail**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe test tests/Jellyfin.Plugin.SmartLists.Tests/Jellyfin.Plugin.SmartLists.Tests.csproj --filter "FullyQualifiedName~ShuffleMigrationTests"
```
Expected: build fails because `ShuffleMode` and `SmartPlaylistDto.ShuffleMode` are not available as specified.

- [ ] **Step 3: Reduce the enum and add the DTO property**

Replace `ShuffleMode.cs` body with:

```csharp
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.SmartLists.Core.Enums
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public enum ShuffleMode
    {
        None = 0,
        RoundBased = 1
    }
}
```

In `SmartPlaylistDto.cs`, add `using Jellyfin.Plugin.SmartLists.Core.Enums;` and:

```csharp
[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
public ShuffleMode ShuffleMode { get; set; } = ShuffleMode.None;
```

- [ ] **Step 4: Implement the migration in `SmartListFileSystem`**

Add `using Jellyfin.Database.Implementations.Enums;` to `SmartListFileSystem.cs` so the migration can construct `SortOrder.Ascending`.

Add a private static helper:

```csharp
private static readonly string[] LegacyShuffleSortNames =
[
    "Round Based Shuffle",
    "Reshuffle On Open",
    "Simple Random Next"
];
```

Call `MigrateShuffleSortOptions(playlist, isPlaylist: true)` at the end of `ApplyPostProcessing(SmartPlaylistDto)` and `MigrateShuffleSortOptions(collection, isPlaylist: false)` at the end of `ApplyPostProcessing(SmartCollectionDto)`.

Behavior:

- If `Order.SortOptions` is non-empty, remove entries whose `SortBy` matches a legacy name (ordinal, case-insensitive).
- If entries were removed and none remain, add `new SortOption { SortBy = isPlaylist ? "Name" : "Random", SortOrder = SortOrder.Ascending }`.
- If `Order.Name` matches a legacy name, replace it with `"Name Ascending"` for playlists and `"Random"` for collections.
- If this is a playlist and any legacy shuffle sort was found and `ShuffleMode == None`, set `ShuffleMode = RoundBased`.

- [ ] **Step 5: Remove the old order classes and mappings**

- Delete the three order files.
- In `SmartList.InitializeFromDto`, change the special case to only `"Random"` or `"NoOrder"`.
- In `OrderFactory.OrderMap`, remove the three legacy mappings.

- [ ] **Step 6: Run the tests and build**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe test tests/Jellyfin.Plugin.SmartLists.Tests/Jellyfin.Plugin.SmartLists.Tests.csproj --filter "FullyQualifiedName~ShuffleMigrationTests"
C:\Temp\opencode\dotnet9\dotnet.exe build Jellyfin.Plugin.SmartLists/Jellyfin.Plugin.SmartLists.csproj --configuration Release
```
Expected: all migration tests pass and the plugin builds.

- [ ] **Step 7: Commit**

```powershell
git add Jellyfin.Plugin.SmartLists/Core/Enums/ShuffleMode.cs Jellyfin.Plugin.SmartLists/Core/Models/SmartPlaylistDto.cs Jellyfin.Plugin.SmartLists/Services/Shared/SmartListFileSystem.cs Jellyfin.Plugin.SmartLists/Core/SmartList.cs tests/Jellyfin.Plugin.SmartLists.Tests/ShuffleMigrationTests.cs
git rm Jellyfin.Plugin.SmartLists/Core/Orders/RoundBasedShuffleOrder.cs Jellyfin.Plugin.SmartLists/Core/Orders/ReshuffleOnOpenOrder.cs Jellyfin.Plugin.SmartLists/Core/Orders/SimpleRandomNextOrder.cs
git commit -m "feat: add shuffle mode and migrate legacy sort options"
```

---

### Task 5: Filter Evaluation Result

**Files:**
- Create: `Jellyfin.Plugin.SmartLists/Core/Models/FilterPlaylistResult.cs`
- Modify: `Jellyfin.Plugin.SmartLists/Core/SmartList.cs`
- Test: `tests/Jellyfin.Plugin.SmartLists.Tests/FilterPlaylistResultTests.cs`

**Interfaces:**
- Consumes: existing `SmartList.FilterPlaylistItems`.
- Produces:
  - `FilterPlaylistResult { IReadOnlyList<Guid> Items; bool Success; }`.
  - `SmartList.TryFilterPlaylistItems(..., bool applyGlobalLimits = true) -> FilterPlaylistResult`.
  - `SmartList.FilterPlaylistItems(...)` remains as a wrapper returning `result.Items`.

- [ ] **Step 1: Write the failing result tests**

Create `FilterPlaylistResultTests.cs`:

```csharp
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
```

- [ ] **Step 2: Run the tests to verify they fail**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe test tests/Jellyfin.Plugin.SmartLists.Tests/Jellyfin.Plugin.SmartLists.Tests.csproj --filter "FullyQualifiedName~FilterPlaylistResultTests"
```
Expected: build fails because `TryFilterPlaylistItems` and `FilterPlaylistResult` do not exist.

- [ ] **Step 3: Add `FilterPlaylistResult`**

Create `FilterPlaylistResult.cs` (include XML doc comments on the type, properties, and both factory methods):

```csharp
using System;
using System.Collections.Generic;
using System.Linq;

namespace Jellyfin.Plugin.SmartLists.Core.Models
{
    public sealed class FilterPlaylistResult
    {
        public IReadOnlyList<Guid> Items { get; init; } = [];
        public bool Success { get; init; }

        public static FilterPlaylistResult Ok(IEnumerable<Guid> items)
            => new() { Items = items.ToList(), Success = true };

        public static FilterPlaylistResult Failed(IEnumerable<Guid>? items = null)
            => new() { Items = items?.ToList() ?? [], Success = false };
    }
}
```

- [ ] **Step 4: Refactor `SmartList.FilterPlaylistItems`**

Rename the existing method to:

```csharp
public FilterPlaylistResult TryFilterPlaylistItems(
    IEnumerable<BaseItem> items,
    ILibraryManager libraryManager,
    User user,
    RefreshQueueService.RefreshCache refreshCache,
    IUserDataManager? userDataManager = null,
    ILogger? logger = null,
    Action<int, int>? progressCallback = null,
    bool applyGlobalLimits = true)
```

Add the existing wrapper:

```csharp
public IEnumerable<Guid> FilterPlaylistItems(
    IEnumerable<BaseItem> items,
    ILibraryManager libraryManager,
    User user,
    RefreshQueueService.RefreshCache refreshCache,
    IUserDataManager? userDataManager = null,
    ILogger? logger = null,
    Action<int, int>? progressCallback = null)
    => TryFilterPlaylistItems(items, libraryManager, user, refreshCache, userDataManager, logger, progressCallback).Items;
```

Move the empty-input check before the `libraryManager`/`user` null checks:

```csharp
if (items == null) return FilterPlaylistResult.Failed();
var itemsArray = items as BaseItem[] ?? items.ToArray();
if (itemsArray.Length == 0) return FilterPlaylistResult.Ok([]);
if (libraryManager == null) return FilterPlaylistResult.Failed();
if (user == null) return FilterPlaylistResult.Failed();
```

Replace returns as follows:

| Existing return | New return |
|---|---|
| null `items` | `FilterPlaylistResult.Failed()` |
| null `libraryManager` | `FilterPlaylistResult.Failed()` |
| null `user` | `FilterPlaylistResult.Failed()` |
| empty item collection | `FilterPlaylistResult.Ok([])` |
| IncludeOnly limited results | `FilterPlaylistResult.Ok(limitedResults.Select(x => x.Id))` |
| IncludeOnly ordered results | `FilterPlaylistResult.Ok(orderedResults.Select(x => x.Id))` |
| IncludeOnly sort/limit catch | `FilterPlaylistResult.Ok(results.Select(x => x.Id))` |
| missing/invalid referenced user | `FilterPlaylistResult.Failed()` |
| rule compilation catch | `FilterPlaylistResult.Failed()` |
| compiled rules null | `FilterPlaylistResult.Failed()` |
| chunk missing-user return | `FilterPlaylistResult.Failed(results.Select(x => x.Id))` |
| normal limited results | `FilterPlaylistResult.Ok(limitedResults.Select(x => x.Id))` |
| normal unlimited results | `FilterPlaylistResult.Ok(orderedResults.Select(x => x.Id))` |
| normal sort/limit catch | `FilterPlaylistResult.Ok(expandedResults.Select(x => x.Id))` |
| outer critical catch | `FilterPlaylistResult.Failed()` |

For the generic chunk catch, add `var hadChunkFailure = false;` before the chunk loop, set it to `true` in the catch, and at both normal exits return `hadChunkFailure ? FilterPlaylistResult.Failed(ids) : FilterPlaylistResult.Ok(ids)`.

Honor `applyGlobalLimits` at both global-limit call sites:

```csharp
if (applyGlobalLimits && (MaxItems > 0 || MaxPlayTimeMinutes > 0))
```

- [ ] **Step 5: Run the tests to verify they pass**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe test tests/Jellyfin.Plugin.SmartLists.Tests/Jellyfin.Plugin.SmartLists.Tests.csproj --filter "FullyQualifiedName~FilterPlaylistResultTests"
```
Expected: all 3 tests pass.

- [ ] **Step 6: Commit**

```powershell
git add Jellyfin.Plugin.SmartLists/Core/Models/FilterPlaylistResult.cs Jellyfin.Plugin.SmartLists/Core/SmartList.cs tests/Jellyfin.Plugin.SmartLists.Tests/FilterPlaylistResultTests.cs
git commit -m "refactor: expose filter evaluation success"
```

---

### Task 6: Shuffle Service and Locking

**Files:**
- Create: `Jellyfin.Plugin.SmartLists/Services/Playlists/ShuffleService.cs`
- Test: `tests/Jellyfin.Plugin.SmartLists.Tests/ShuffleServiceLockTests.cs`

**Interfaces:**
- Consumes: `ShuffleStateStore`, `ShuffleRoundEngine`, `ISmartListFileSystem`, `ILibraryManager`.
- Produces:
  - `ShuffleService.AcquireLockAsync(Guid playlistId, Guid userId, CancellationToken) -> Task<IAsyncDisposable>`.
  - `ShuffleService.ReconcileCoreAsync(SmartPlaylistDto, User, IReadOnlyList<Guid>, IReadOnlyDictionary<Guid, BaseItem>, CancellationToken) -> Task<IReadOnlyList<Guid>>`.
  - `ShuffleService.ConsumeAsync(SmartPlaylistDto, User, Guid, CancellationToken) -> Task<bool>`.
  - `ShuffleService.ClearAsync(string? smartPlaylistId, CancellationToken) -> Task`.
  - `ShuffleService` is a singleton and implements `IDisposable`.

- [ ] **Step 1: Write the failing lock test**

Create `ShuffleServiceLockTests.cs`:

```csharp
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
            using var service = new ShuffleService(fs, store, null!, NullLogger<ShuffleService>.Instance);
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
```

- [ ] **Step 2: Run the test to verify it fails**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe test tests/Jellyfin.Plugin.SmartLists.Tests/Jellyfin.Plugin.SmartLists.Tests.csproj --filter "FullyQualifiedName~ShuffleServiceLockTests"
```
Expected: build fails because `ShuffleService` does not exist.

- [ ] **Step 3: Implement `ShuffleService`**

Create `ShuffleService.cs` with:

```csharp
public sealed class ShuffleService : IDisposable
{
    private readonly ISmartListFileSystem _fileSystem;
    private readonly ShuffleStateStore _stateStore;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<ShuffleService> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public ShuffleService(
        ISmartListFileSystem fileSystem,
        ShuffleStateStore stateStore,
        ILibraryManager libraryManager,
        ILogger<ShuffleService> logger)
}
```

Implementation requirements:

- `AcquireLockAsync`: key is `$"{playlistId:N}:{userId:N}"`; get or add a `SemaphoreSlim(1, 1)`; await it; return a releaser implementing `IAsyncDisposable`. Make the releaser idempotent with `Interlocked.Exchange` so a double dispose releases only once. Do not remove semaphores from the dictionary.
- `ReconcileCoreAsync`: assume the caller holds the lock. Parse `dto.Id`; if invalid, log an error and return the candidate IDs unchanged. Load state; if missing or `PlaylistId`/`UserId` mismatch, create `new ShuffleState { PlaylistId = playlistId, UserId = user.Id }`. Build candidates from `candidateIds` that exist in `mediaLookup`, deduplicated by ID, with `RuntimeTicks = mediaLookup[id].RunTimeTicks ?? 0`. Call `ShuffleRoundEngine.Reconcile(state, candidates, Random.Shared)`. Save state. Return `ShuffleRoundEngine.BuildWindow(state, dto.MaxItems ?? 0, dto.MaxPlayTimeMinutes ?? 0)`.
- `ConsumeAsync`: return `false` if `dto.ShuffleMode != RoundBased` or `itemId == Guid.Empty`. Acquire the lock. Load state; return `false` if missing. Call `ShuffleRoundEngine.Consume(state, itemId, Random.Shared)`; return `false` if not consumed. Save state. Build the window with the DTO limits. Resolve the Jellyfin playlist:
  1. If `dto.UserPlaylists` is non-empty, find the mapping whose `UserId` parses to `user.Id` (accept both dashed and `"N"` formats). If no mapping exists, log a warning and return `true` without touching a playlist; do not fall back to another user's playlist.
  2. Otherwise use `dto.JellyfinPlaylistId`.
  3. Parse the ID and resolve `_libraryManager.GetItemById(id) as Playlist`.
  4. If missing, log a warning and return `true` (state is already updated).
  5. Build `LinkedChild[]` from the window with `LinkedChild.Create(_libraryManager.GetItemById(id))`; skip items that no longer resolve. `LinkedChild.Create` handles items without a filesystem path via `LibraryItemId`.
  6. Set `playlist.LinkedChildren`, call `UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, cancellationToken)`. Catch and log update failures; still return `true`.
- `ClearAsync`: parse `smartPlaylistId`; if invalid, no-op. Call `_stateStore.DeleteAllAsync(playlistId, cancellationToken)` in a try/catch that logs warnings.
- `Dispose`: dispose all semaphores in `_locks`.

Use `Random.Shared` in production and suppress CA5394 with the same comment used in `RandomOrder.cs`. Add `using MediaBrowser.Controller.Entities;` for `LinkedChild` and `using MediaBrowser.Controller.Playlists;` for `Playlist`.

- [ ] **Step 4: Run the test to verify it passes**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe test tests/Jellyfin.Plugin.SmartLists.Tests/Jellyfin.Plugin.SmartLists.Tests.csproj --filter "FullyQualifiedName~ShuffleServiceLockTests"
```
Expected: 1 test passes.

- [ ] **Step 5: Commit**

```powershell
git add Jellyfin.Plugin.SmartLists/Services/Playlists/ShuffleService.cs tests/Jellyfin.Plugin.SmartLists.Tests/ShuffleServiceLockTests.cs
git commit -m "feat: add shuffle service and per-user locking"
```

---

### Task 7: Reconcile Shuffle During Playlist Refresh

**Files:**
- Modify: `Jellyfin.Plugin.SmartLists/Services/Playlists/PlaylistService.cs`
- Modify: `Jellyfin.Plugin.SmartLists/ServiceRegistrator.cs`
- Modify: `Jellyfin.Plugin.SmartLists/Services/Shared/AutoRefreshHostedService.cs`
- Modify: `Jellyfin.Plugin.SmartLists/Services/Shared/ManualRefreshService.cs`
- Modify: `Jellyfin.Plugin.SmartLists/Services/Shared/RefreshQueueService.cs`
- Modify: `Jellyfin.Plugin.SmartLists/Api/Controllers/SmartListController.cs`

**Interfaces:**
- Consumes: `ShuffleService` from Task 6, `TryFilterPlaylistItems` from Task 5.
- Produces: `PlaylistService` constructor with `ShuffleService shuffleService` before the optional `SmartListImageService? imageService`.

- [ ] **Step 1: Add the service to `PlaylistService`**

Add field `private readonly ShuffleService _shuffleService;`. Change the constructor to:

```csharp
public PlaylistService(
    IUserManager userManager,
    ILibraryManager libraryManager,
    IPlaylistManager playlistManager,
    IUserDataManager userDataManager,
    ILogger<PlaylistService> logger,
    IProviderManager providerManager,
    ShuffleService shuffleService,
    SmartListImageService? imageService = null)
```

- [ ] **Step 2: Hold the shuffle lock for the whole refresh of a shuffle playlist**

Put the lock inside `ProcessPlaylistRefreshAsync`, not in `ProcessPlaylistRefreshWithCachedMediaAsync`: both `ProcessPlaylistRefreshWithCachedMediaAsync` and `RefreshAsync` call `ProcessPlaylistRefreshAsync` directly, so this is the only place that covers every refresh path.

Acquire the lock **after** `TryFilterPlaylistItems` returns successfully and after the shuffle-failure check, so a long rule evaluation does not block playback. Then wrap the remainder of the method (state reconcile, stats, playlist write) in `try/finally`:

```csharp
IAsyncDisposable? shuffleLock = null;
try
{
    if (shuffleEnabled && Guid.TryParse(dto.Id, out var smartListId))
    {
        shuffleLock = await _shuffleService.AcquireLockAsync(smartListId, user.Id, cancellationToken).ConfigureAwait(false);
    }

    // ... mediaLookup, ReconcileCoreAsync/ClearAsync, newLinkedChildren, stats, playlist update ...
}
finally
{
    if (shuffleLock != null)
    {
        await shuffleLock.DisposeAsync().ConfigureAwait(false);
    }
}
```

The existing `try/catch` inside the method stays where it is; only add the `try/finally` around the post-filter section. This ensures the state update and the Jellyfin `LinkedChildren` write happen under the same lock that `ConsumeAsync` uses, while filtering remains lock-free.

- [ ] **Step 3: Reconcile instead of applying global limits**

In `ProcessPlaylistRefreshAsync`, replace the `FilterPlaylistItems` call and the following `newItems`/`mediaLookup` block with the code below. Place the `try/finally` lock block from Step 2 immediately after the `if (shuffleEnabled && !filterResult.Success)` block and before `var mediaLookup`.

```csharp
var shuffleEnabled = dto.ShuffleMode == ShuffleMode.RoundBased;
var filterResult = smartPlaylist.TryFilterPlaylistItems(
    allUserMedia,
    _libraryManager,
    user,
    refreshCache,
    _userDataManager,
    logger,
    progressCallback,
    applyGlobalLimits: !shuffleEnabled);

if (shuffleEnabled && !filterResult.Success)
{
    logger.LogWarning("Shuffle refresh for playlist '{PlaylistName}' skipped because rule evaluation failed.", dto.Name);
    return (false, "Rule evaluation failed; shuffle round left unchanged", string.Empty);
}

var mediaLookup = allUserMedia.ToDictionary(m => m.Id, m => m);
IReadOnlyList<Guid> window;
if (shuffleEnabled)
{
    window = await _shuffleService.ReconcileCoreAsync(dto, user, filterResult.Items, mediaLookup, cancellationToken).ConfigureAwait(false);
}
else
{
    await _shuffleService.ClearAsync(dto.Id, cancellationToken).ConfigureAwait(false);
    window = filterResult.Items;
}

var newItems = window.ToArray();
```

Keep the existing `newLinkedChildren` construction, statistics, playlist lookup, and update code unchanged after this block. `newItems` stays an array so the existing `newItems.Length` log line compiles unchanged.

- [ ] **Step 4: Register the services and update every construction site**

In `ServiceRegistrator.RegisterServices`, after `CollectionStore`:

```csharp
serviceCollection.AddSingleton<ShuffleStateStore>();
serviceCollection.AddSingleton<ShuffleService>();
```

In the `RefreshQueueService` factory, resolve `var shuffleService = sp.GetRequiredService<ShuffleService>();` and pass it to the constructor. Add `ShuffleService shuffleService` before `SmartListImageService? imageService = null` in the `RefreshQueueService` constructor; store it in `_shuffleService`; pass it in `GetPlaylistService()`.

In `ManualRefreshService` (primary constructor), add `ShuffleService shuffleService`, store `_shuffleService`, and pass it in `GetPlaylistService()`.

In `SmartListController` (primary constructor), add `ShuffleService shuffleService`, store `_shuffleService`, and pass it in `GetPlaylistService()`.

In `AutoRefreshHostedService.StartAsync`, resolve:

```csharp
var shuffleService = _serviceProvider.GetRequiredService<ShuffleService>();
```

and pass it to the manual `new PlaylistService(...)` call.

- [ ] **Step 5: Build the solution**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe build Jellyfin.Plugin.SmartLists.sln --configuration Release
```
Expected: build succeeds with no missing-constructor errors.

- [ ] **Step 6: Commit**

```powershell
git add Jellyfin.Plugin.SmartLists/Services/Playlists/PlaylistService.cs Jellyfin.Plugin.SmartLists/ServiceRegistrator.cs Jellyfin.Plugin.SmartLists/Services/Shared/AutoRefreshHostedService.cs Jellyfin.Plugin.SmartLists/Services/Shared/ManualRefreshService.cs Jellyfin.Plugin.SmartLists/Services/Shared/RefreshQueueService.cs Jellyfin.Plugin.SmartLists/Api/Controllers/SmartListController.cs
git commit -m "feat: reconcile shuffle rounds during playlist refresh"
```

---

### Task 8: Consume on Playback Stop

**Files:**
- Create: `Jellyfin.Plugin.SmartLists/Services/Shared/ShufflePlaybackHostedService.cs`
- Modify: `Jellyfin.Plugin.SmartLists/ServiceRegistrator.cs`

**Interfaces:**
- Consumes: `ShuffleService`, `PlaylistStore`, `IUserManager`, `ISessionManager`.
- Produces: a hosted service that consumes the stopped item for every matching shuffle playlist of every user in the event.

- [ ] **Step 1: Implement the hosted service**

Create `ShufflePlaybackHostedService.cs` implementing `IHostedService, IDisposable`:

- Fields: `IServiceProvider _serviceProvider`, `ILogger<ShufflePlaybackHostedService> _logger`, `ISessionManager? _sessionManager`, `CancellationTokenSource _cts`, `bool _disposed`.
- `StartAsync`: resolve `ISessionManager` from the provider and subscribe `PlaybackStopped += OnPlaybackStopped`.
- `OnPlaybackStopped`: start `_ = Task.Run(() => HandlePlaybackStoppedAsync(e));` so the session manager is never blocked.
- `HandlePlaybackStoppedAsync`:
  1. Return if `e.Item == null` or `_disposed`.
  2. Build `users` from `e.Users ?? []`, filtering out nulls. If empty and `e.Session != null`, resolve `e.Session.UserId` through `IUserManager.GetUserById` when the ID is not `Guid.Empty`.
  3. Return if no users.
  4. Load `await playlistStore.GetAllAsync()`.
  5. For each playlist, skip if `!dto.Enabled` or `dto.ShuffleMode != ShuffleMode.RoundBased`.
  6. For each user, skip if not mapped to the playlist:
     - If `dto.UserPlaylists` is non-empty, require a mapping whose `UserId` parses to `user.Id` (accept both dashed and `"N"` formats).
     - Otherwise, if `dto.UserId` parses to a GUID, require it to equal `user.Id`; if it does not parse, allow the user.
  7. Call `await shuffleService.ConsumeAsync(dto, user, e.Item.Id, _cts.Token)`. Any playback stop of a round item counts, whether completed or skipped, because Jellyfin does not expose the source playlist.
  8. Log debug on `true`; log warnings on failures.
  9. Catch `OperationCanceledException` silently and all other exceptions with a warning.
- `StopAsync`: call `Dispose`.
- `Dispose`: unsubscribe, cancel and dispose `_cts`.

Use `MediaBrowser.Controller.Session` for `ISessionManager` and `MediaBrowser.Controller.Library` for `PlaybackStopEventArgs`.

- [ ] **Step 2: Register the hosted service**

In `ServiceRegistrator.RegisterServices`, after `AutoRefreshHostedService`:

```csharp
serviceCollection.AddHostedService<ShufflePlaybackHostedService>();
```

- [ ] **Step 3: Build the solution**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe build Jellyfin.Plugin.SmartLists.sln --configuration Release
```
Expected: build succeeds.

- [ ] **Step 4: Commit**

```powershell
git add Jellyfin.Plugin.SmartLists/Services/Shared/ShufflePlaybackHostedService.cs Jellyfin.Plugin.SmartLists/ServiceRegistrator.cs
git commit -m "feat: consume shuffle items on playback stop"
```

---

### Task 9: Shuffle Playback UI

**Files:**
- Modify: `Jellyfin.Plugin.SmartLists/Configuration/config.html`
- Modify: `Jellyfin.Plugin.SmartLists/Configuration/user-playlists.html`
- Modify: `Jellyfin.Plugin.SmartLists/Configuration/config-core.js`
- Modify: `Jellyfin.Plugin.SmartLists/Configuration/config-sorts.js`
- Modify: `Jellyfin.Plugin.SmartLists/Configuration/config-lists.js`

**Interfaces:**
- Consumes: `SmartPlaylistDto.ShuffleMode` from Task 4.
- Produces: a playlist-only `#playlistShuffleMode` select that sends `ShuffleMode` on create/update and restores it on edit/clone.

- [ ] **Step 1: Add the select to both HTML pages**

Insert this block immediately after the `playlistMaxPlayTimeMinutes` container in both `config.html` and `user-playlists.html`:

```html
<div class="selectContainer playlist-only-field" style="margin-bottom: 1em; margin-top: 1em;">
    <label class="selectLabel" for="playlistShuffleMode">Shuffle playback</label>
    <select id="playlistShuffleMode" is="emby-select" class="emby-select-withcolor emby-select">
        <option value="None">Normal order</option>
        <option value="RoundBased">Shuffle (no repeats)</option>
    </select>
    <div class="fieldDescription">Play items in random order. Each item plays once per round; when every item has been played or skipped, a new round starts with a fresh shuffle.</div>
</div>
```

- [ ] **Step 2: Remove the legacy sort options**

In `config-core.js`, delete these three entries from `SORT_OPTIONS`:

```javascript
{ value: 'Round Based Shuffle', label: 'Round Based Shuffle' },
{ value: 'Reshuffle On Open', label: 'Reshuffle On Open' },
{ value: 'Simple Random Next', label: 'Simple Random Next' },
```

In both `config-sorts.js` arrays, change:

```javascript
const shuffleOptions = ['Random', 'Round Based Shuffle', 'Reshuffle On Open', 'Simple Random Next', 'NoOrder'];
```

to:

```javascript
const shuffleOptions = ['Random', 'NoOrder'];
```

- [ ] **Step 3: Collect the value on create/update**

In `config-lists.js`, inside the playlist branch that sets `playlistDto.UserPlaylists` and `playlistDto.Public`, add:

```javascript
playlistDto.ShuffleMode = SmartLists.getElementValue(page, '#playlistShuffleMode', 'None');
```

Do not send `ShuffleMode` for collections.

- [ ] **Step 4: Restore the value on edit and clone**

In the edit population block after the `MaxPlayTimeMinutes` block, add:

```javascript
const shuffleModeElement = page.querySelector('#playlistShuffleMode');
if (shuffleModeElement) {
    shuffleModeElement.value = playlist.ShuffleMode || 'None';
}
```

Add the same block to the clone population after its `MaxPlayTimeMinutes` block.

- [ ] **Step 5: Verify no legacy shuffle UI remains**

Run:
```powershell
rg "Round Based Shuffle|Reshuffle On Open|Simple Random Next" Jellyfin.Plugin.SmartLists/Configuration
```
Expected: no matches.

- [ ] **Step 6: Build the plugin**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe build Jellyfin.Plugin.SmartLists/Jellyfin.Plugin.SmartLists.csproj --configuration Release
```
Expected: build succeeds, confirming the embedded resources are valid.

- [ ] **Step 7: Commit**

```powershell
git add Jellyfin.Plugin.SmartLists/Configuration/config.html Jellyfin.Plugin.SmartLists/Configuration/user-playlists.html Jellyfin.Plugin.SmartLists/Configuration/config-core.js Jellyfin.Plugin.SmartLists/Configuration/config-sorts.js Jellyfin.Plugin.SmartLists/Configuration/config-lists.js
git commit -m "feat: add shuffle playback UI"
```

---

### Task 10: Documentation and Manifest

**Files:**
- Create: `docs/content/user-guide/shuffle.md`
- Modify: `docs/mkdocs.yml`
- Modify: `docs/content/user-guide/sorting-and-limits.md`
- Modify: `docs/content/user-guide/configuration.md`
- Modify: `manifest.json`

**Interfaces:**
- Consumes: the behavior implemented in Tasks 2-9.
- Produces: user documentation and an accurate plugin description.

- [ ] **Step 1: Write the shuffle user guide**

Create `docs/content/user-guide/shuffle.md` with these sections:

- **What shuffle playback does:** random order, no repeats within a round, automatic refill. Shuffle is a playlist setting, not a sort option; the **Random** sort still randomizes once per refresh.
- **How a round works:** first refresh creates the round; a stop (completed or skipped) marks the item played; the playlist rewrites immediately; the last item starts a new round. Any playback stop of a round item counts, even if it was started outside the playlist, because Jellyfin does not expose the source playlist.
- **Limits and the visible window:** `MaxItems` and `MaxPlayTimeMinutes` limit the visible playlist, not the round; the first item is always shown even if it exceeds the time limit.
- **Per-user playlists and public playlists:** multi-user playlists have independent rounds; a single public playlist has one shared order advanced only by its owner.
- **Client queues:** a queue already loaded by a client is not modified; the new order applies on the next open or play.
- **Media types:** shuffle works for video and audio; photo/book clients may not report playback stops, so those rounds may not advance automatically.
- **Statistics:** item count and runtime are refresh-time summaries, not live per-user values.
- **Turning shuffle off:** switches back to normal sorting and deletes the saved round.
- **Migrating from the old shuffle sort options:** `Round Based Shuffle`, `Reshuffle On Open`, and `Simple Random Next` are migrated automatically; the first is mapped to shuffle playback, and the other two are removed.

- [ ] **Step 2: Add the page to the navigation**

In `docs/mkdocs.yml`, add after `Sorting and Limits`:

```yaml
    - Shuffle Playback: user-guide/shuffle.md
```

- [ ] **Step 3: Update the sorting and configuration docs**

In `docs/content/user-guide/sorting-and-limits.md`, after the `Random` section, add:

```markdown
!!! note "Playback shuffle"
    The **Random** sort randomizes the order once per refresh. For a shuffle bag that tracks played items and avoids repeats, see [Shuffle Playback](shuffle.md).
```

In `docs/content/user-guide/configuration.md`, add to the Playlists list:

```markdown
- **Shuffle playback**: Optionally play items in a round-based random order where each item plays once before any repeats
```

- [ ] **Step 4: Update the manifest description**

In `manifest.json`, change the top-level `description` and `overview` to describe real round-based shuffle playback. Do not rewrite historical version entries and do not add a version entry by hand: `.github/workflows/release.yml` prepends the next release entry with its real checksum and changelog. Use:

```json
"description": "Create smart, rule-based playlists and collections in Jellyfin with real round-based shuffle playback.",
"overview": "Create smart, rule-based playlists and collections that automatically update based on configurable rules. Playlists can use round-based shuffle playback: every item plays once before any repeats, skipped items count as played, and a new round starts automatically when the list is exhausted. Works with all media types including movies, episodes, TV shows, and music.",
```

- [ ] **Step 5: Commit**

```powershell
git add docs/content/user-guide/shuffle.md docs/mkdocs.yml docs/content/user-guide/sorting-and-limits.md docs/content/user-guide/configuration.md manifest.json
git commit -m "docs: document shuffle playback"
```

---

### Task 11: Full Verification

**Files:**
- No production changes expected.

**Interfaces:**
- Consumes: all previous tasks.
- Produces: evidence that the solution builds and the tests pass.

- [ ] **Step 1: Run the full test suite**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe test Jellyfin.Plugin.SmartLists.sln --configuration Release
```
Expected: all tests pass (engine, persistence, migration, filter result, lock).

- [ ] **Step 2: Build the plugin in Release**

Run:
```powershell
C:\Temp\opencode\dotnet9\dotnet.exe build Jellyfin.Plugin.SmartLists/Jellyfin.Plugin.SmartLists.csproj --configuration Release
```
Expected: build succeeds with zero errors.

- [ ] **Step 3: Check for stale references**

Run:
```powershell
rg "Round Based Shuffle|Reshuffle On Open|Simple Random Next" Jellyfin.Plugin.SmartLists
```
Expected: matches only in the migration helper and the `ShuffleMigrationTests`; no order classes, no UI options, no `OrderFactory` mappings.

Run:
```powershell
rg "FilterPlaylistItems\(" Jellyfin.Plugin.SmartLists
```
Expected: the wrapper definition and existing callers; the shuffle refresh uses `TryFilterPlaylistItems`.

- [ ] **Step 4: Review the diff**

Run:
```powershell
git status --short
git diff --stat HEAD~10
```
Expected: only the files listed in this plan are changed.

- [ ] **Step 5: Commit any verification fixes**

If a build or test required a small fix, commit it:

```powershell
git add -A
git commit -m "chore: verify shuffle implementation"
```

If there are no changes, skip this step.

---

## Manual Integration Checklist

These require a running Jellyfin instance and are not automated by the unit tests. Run them after the build:

1. Create a playlist with 5 movies and shuffle enabled, no limits. Open it: 5 items in random order.
2. Play one to completion: it disappears and 4 remain.
3. Skip one: it disappears and 3 remain.
4. Play the rest: after the last stop, the playlist refills with all 5 in a new order.
5. Restart Jellyfin mid-round: the remaining items and played set survive.
6. Set `MaxItems = 2`: only 2 unplayed items are visible; consuming one pulls in the next.
7. Add a matching item through a rule change and refresh: it joins the current round without resetting.
8. Remove a matching item and refresh: it disappears without resetting the round.
9. Turn shuffle off: the playlist returns to the configured sort and the state file is gone.
10. Multi-user playlist: each user has a different order and independent progress.
11. Legacy config with `"Round Based Shuffle"`: loads as shuffle, and the legacy sort is absent from the UI.
