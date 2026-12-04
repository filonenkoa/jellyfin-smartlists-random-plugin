# Shuffle-Bag Playback for Smart Playlists

- Date: 2026-12-02
- Repository: `filonenkoa/jellyfin-smartlists-random-plugin`
- Status: design for approval
- Scope: smart playlists only (collections keep their current behavior)

## 1. Intent

The plugin advertises three shuffle modes, but none of them is a real playback-time
shuffle. They are refresh-time sort options that produce a fixed order. Users expect a
shuffle bag:

- start any media item from the playlist;
- each next item is randomly selected from the items that have not been played yet;
- no item repeats within a round;
- when every item has been played or skipped, the unplayed pool refills and a new
  round starts with a fresh random distribution.

The feature is primarily motivated by video playlists, but the implementation applies
to every playlist media type that reports playback events (see 8.9).

This design replaces the fake shuffle sort options with a real, persisted,
round-based shuffle that reacts to playback events.

## 2. What exists today (evidence)

- `Core/Orders/RoundBasedShuffleOrder.cs`, `ReshuffleOnOpenOrder.cs`, and
  `SimpleRandomNextOrder.cs` only shuffle the list during a refresh. Their state
  helper methods (`GetOrCreateSessionShuffle`, round helpers, etc.) are never called.
- `SmartList.FilterPlaylistItems()` runs `ApplyMultipleOrders()` and then
  `ApplyLimits()`. Nothing tracks playback.
- `SmartList.InitializeFromDto()` special-cases `"Round Based Shuffle"`,
  `"Reshuffle On Open"`, and `"Simple Random Next"`; `OrderFactory` maps them to the
  order classes above.
- `Configuration/config-core.js` lists the three modes in `SORT_OPTIONS`; the UI
  defaults new lists to `Name Ascending` as the first, non-removable sort, so a
  shuffle sort added as a second option is only a tiebreaker.
- `SmartListDto` has `Order`, `MaxItems`, and `MaxPlayTimeMinutes`;
  `SmartPlaylistDto` has `Public` and `UserPlaylists`. There is no playback mode.
- `PlaylistService` builds `LinkedChildren` and calls
  `UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit)`.
- `AutoRefreshService` subscribes only to `IUserDataManager.UserDataSaved`. There is
  no playback event subscription.
- Jellyfin's `PlaybackStopEventArgs` exposes `Users`, `Item`, `Session`, and
  `PlayedToCompletion`; it does not expose a source playlist ID.
- `SessionInfo.NowPlayingQueue` contains `QueueItem { Guid Id; string PlaylistItemId; }`.
  It does not identify the playlist either.
- `Playlist.FilterLinkedChildrenPerUser` only filters visibility. `LinkedChild` has no
  `UserId`, so one shared playlist cannot store a different order per viewer.
- Jellyfin has no API to insert or reorder items in an already-built client queue.
  `SendPlayCommand` can start playback with a new queue, but it interrupts the current
  playback.
- Version history: v1.0.2 and earlier silently fell back to `NoOrder` because of an
  `" Ascending"` suffix bug; the fix is commit `6c7a4af`, included in v1.0.3
  (tag `8f54cba`). v1.0.3 still only shuffles at refresh time.

## 3. Goals

1. A real round-based shuffle bag for smart playlists.
2. Per-playlist, per-user state that survives Jellyfin restarts.
3. Consume an item when playback stops, whether it completed or was skipped.
4. No repeats inside a round; automatic refill when the round is exhausted.
5. Reconcile state with rule changes and refreshes without resetting the round.
6. Make `MaxItems` and `MaxPlayTimeMinutes` a sliding window over the round, not the
   size of the round.
7. Update the UI, docs, and manifest so they describe the actual behavior.
8. Migrate legacy shuffle sort options automatically.

## 4. Non-goals

- Inserting or reordering items in a client queue that is already playing. The new
  order applies the next time the playlist is opened or played.
- A different order for each viewer of one shared public playlist. Jellyfin cannot
  store that.
- Distinct `ReshuffleOnOpen` and `SimpleRandomNext` behaviors. They were never
  implemented and conflict with the requested guarantees; they are removed.
- Shuffle playback for collections.
- Changes to Jellyfin clients or to the Jellyfin server.

## 5. Anti-goals

- A "shuffle" that only randomizes during a refresh and then plays in a fixed order.
- Repeats before the unplayed pool is exhausted.
- Resetting the round on every auto-refresh.
- Running a full rule evaluation on every playback stop.
- A shuffle playlist that becomes permanently empty because the next item does not
  fit a time limit.

## 6. User-facing behavior

### 6.1 New playlist option

A new playlist-only select, **Shuffle playback**, with two values:

- **Normal order** (`None`, default): current behavior; sort options define the order.
- **Shuffle (no repeats)** (`RoundBased`): round-based shuffle bag.

The option is available on both the admin page (`config.html`) and the user page
(`user-playlists.html`). It is hidden for collections.

### 6.2 How a round works

1. On the first refresh with shuffle enabled, all matching items are shuffled into a
   round. The playlist shows the first unplayed items, subject to limits.
2. The user starts an item. When playback stops (completed, skipped, or manually
   stopped), the item is marked as played for that user's playlist.
3. The playlist is rewritten to show the remaining unplayed items. The next unplayed
   item moves into the visible window.
4. When the last unplayed item is consumed, a new round starts: all currently matching
   items are shuffled again, the played set is cleared, and the playlist is rewritten
   with the first items of the new round.
5. The item that triggered the new round is not placed first in the new round when
   there is more than one item. It can appear anywhere else. This avoids an
   immediately visible repeat at the round boundary.

### 6.3 Refreshes and rule changes

- Auto-refresh and manual refresh reconcile the existing round instead of starting a
  new one.
- Items that no longer match are removed from the round and from the played set.
- Newly matching items are shuffled and appended to the remaining pool.
- The order of the remaining unplayed items is preserved across refreshes.
- If a successful refresh produces no matches, the playlist is empty and the state is
  empty. When items match again, a new round starts. A failed evaluation is different:
  it preserves the previous round (see 8.6).
- If every item in the round has been played and no new items were added, a new round
  starts.

### 6.4 Limits

`MaxItems` and `MaxPlayTimeMinutes` still limit what the playlist contains, but with
shuffle they define the **visible window**, not the round:

- `MaxItems = 10` with 100 matching items: the playlist shows 10 unplayed items. As
  they are consumed, the next unplayed items slide into view. The round still covers
  all 100 items, so there are no repeats until all 100 have been played.
- `MaxPlayTimeMinutes` limits the cumulative runtime of the visible window.
- The first item of the window is always included, even if it alone exceeds the time
  limit. Without this rule the playlist could become empty and the round could never
  advance.
- `MaxItems = 0` and `MaxPlayTimeMinutes = 0` mean no limit: the playlist shows every
  remaining item and shrinks as the round progresses.

### 6.5 Playback outside the playlist

Jellyfin does not tell plugins which playlist a playback came from. If an item is in
the current round and the user plays it from the library, a collection, or another
playlist, it is consumed for every one of that user's shuffle playlists that contains
it. This matches the intuitive meaning of "played": a watched item should not come up
again in the round.

### 6.6 Shared public playlists

Multi-user smart playlists create one Jellyfin playlist per user, so each user gets an
independent round. A single public playlist owned by one user has one shared order.
Only the owner's playback advances that order; other viewers do not have their own
state. This is a Jellyfin limitation, documented in the user guide.

### 6.7 Client queues

A client that has already loaded the playlist into a play queue keeps that queue. The
plugin cannot insert or reorder items in it. The rewritten order takes effect when the
client opens the playlist again or starts a new play action. This is documented as a
known limitation.

### 6.8 Turning shuffle off

Switching back to **Normal order** deletes the shuffle state for the playlist and
returns to the configured sort order on the next refresh.

## 7. Key decisions

### 7.1 One real shuffle mode

Add `ShuffleMode` to `SmartPlaylistDto`:

```csharp
public ShuffleMode ShuffleMode { get; set; } = ShuffleMode.None;
```

Reduce the existing enum to:

```csharp
public enum ShuffleMode
{
    None = 0,
    RoundBased = 1
}
```

Reasons for dropping `ReshuffleOnOpen` and `SimpleRandomNext`:

- Jellyfin does not emit a server-side "playlist opened" event, so "reshuffle on open"
  cannot be implemented reliably without client integration.
- "Simple random next" permits repeats and has no round semantics, which contradicts
  the requested behavior.
- Neither was implemented; keeping dead enum values would preserve a false promise.

Legacy configs that used the old sort names are migrated to `RoundBased` (see 8.10).

### 7.2 Shuffle is a playlist property, not a sort option

Sort options describe an ordering. Shuffle is a stateful playback behavior. Mixing the
two caused the current bug: shuffle was just one sort in a cascade, often a tiebreaker.
The three shuffle names are removed from the sort dropdown. `Random` stays as a
one-time random sort for non-shuffle lists.

When shuffle is enabled, the configured sorts are still saved but do not affect the
round order. They apply again if shuffle is turned off.

### 7.3 Per-playlist, per-user state

State is keyed by `(smartPlaylistId, userId)`. Multi-user playlists already create one
Jellyfin playlist per user, so this gives each user an independent bag. The state lives
inside the smart list's folder, so deleting the smart list deletes its state.

### 7.4 Consume on `PlaybackStopped`

- `PlaybackStopped` fires for completed playback and for skipped/stopped playback.
- The plugin consumes the item regardless of `PlayedToCompletion`; a skip is a
  consumed item by design.
- Consumption is idempotent: a second stop event for the same item in the same round
  does nothing.
- Consuming on `PlaybackStart` was considered but rejected: it would remove the item
  that is currently playing and would consume items on a failed start. Consuming on
  stop is closer to "played or skipped".
- If the server dies before the stop event, the item stays unplayed. This is an
  accepted edge case.

### 7.5 Rewrite the playlist on consumption

On stop, the plugin updates the state and rewrites the Jellyfin playlist's
`LinkedChildren` to the new visible window. It does **not** run a full rule
evaluation. This keeps playback handling cheap and makes the bag visible immediately.

The rewrite updates items only. It does not regenerate the playlist cover image or
other metadata; the next full refresh does that.

**Ordering guarantee.** A refresh and a playback stop can race. Without protection, a
refresh that started earlier could write an older window after a consumption has
already rewritten the playlist, temporarily reintroducing an item that is already in
`Played`. To prevent that, the per-`(playlistId, userId)` lock covers both the state
update and the Jellyfin `LinkedChildren` write:

- `ShuffleService` exposes an `AcquireLockAsync` primitive.
- `PlaylistService` holds the lock across `ReconcileCoreAsync`, the state save, and
  the playlist item write.
- `ConsumeAsync` acquires the same lock internally.
- The lock dictionary is an instance field on the singleton `ShuffleService`. Every
  `PlaylistService` instance must receive that same singleton; otherwise the lock is
  not global. This is why the spec requires updating all manual
  `new PlaylistService(...)` sites.
- Expensive metadata and cover-image work may run after the lock is released, because
  it does not affect item ordering.

### 7.6 Sliding window instead of truncating the round

The state stores the full round order and the runtime of every candidate. The visible
playlist is a window over the unplayed part of that order. This is what allows
`MaxItems` to limit the playlist without limiting which items can be played in the
round.

### 7.7 No immediate repeat at a round boundary

`ShuffleState` stores `LastPlayedItemId`. When a new round is created because the last
item was consumed, the first position is swapped with a random other position if it
would repeat that item. With one item, the item is allowed to repeat (there is no
alternative).

## 8. Architecture

### 8.1 New and changed files

New:

- `Core/Shuffle/ShuffleState.cs` — persisted state and candidate model.
- `Core/Shuffle/ShuffleRoundEngine.cs` — pure, testable round logic.
- `Services/Playlists/ShuffleStateStore.cs` — JSON persistence.
- `Services/Playlists/ShuffleService.cs` — reconciliation, consumption, playlist
  rewrite.
- `Services/Shared/ShufflePlaybackHostedService.cs` — playback event subscription.
- `docs/content/user-guide/shuffle.md` — user documentation.
- `tests/Jellyfin.Plugin.SmartLists.Tests/` — unit tests for the pure engine
  (optional but recommended; see section 12).

Changed:

- `Core/Enums/ShuffleMode.cs` — reduce to `None` and `RoundBased`.
- `Core/Models/SmartPlaylistDto.cs` — add `ShuffleMode`, migration helper.
- `Core/SmartList.cs` — add `applyGlobalLimits` parameter; remove legacy shuffle
  special cases.
- `Core/Orders/` — remove or alias the three legacy shuffle order classes.
- `Services/Playlists/PlaylistService.cs` — integrate reconciliation, skip global
  limits for shuffle, clear state when shuffle is off.
- `ServiceRegistrator.cs` — register `ShuffleService` and
  `ShufflePlaybackHostedService`; update `RefreshQueueService` construction.
- `Services/Shared/AutoRefreshHostedService.cs`, `ManualRefreshService.cs`,
  `RefreshQueueService.cs`, `Api/Controllers/SmartListController.cs` — pass the new
  service into `PlaylistService`.
- `Configuration/config-core.js`, `config-sorts.js`, `config-lists.js`,
  `config.html`, `user-playlists.html` — new option, remove legacy sort options.
- `docs/mkdocs.yml`, `docs/content/user-guide/sorting-and-limits.md`, `manifest.json`.

### 8.2 Persisted state

```csharp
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
```

`Candidates` is the full current rule-matched set. `RoundOrder` is the shuffled order
for the current round, including items that have already been played. `Played` is the
set of consumed item IDs in the current round. The remaining pool is
`RoundOrder.Where(id => !Played.Contains(id))`, in order.

### 8.3 State file

Path:

```
{DataPath}/smartlists/{smartPlaylistId}/shuffle/{userId:N}.json
```

- `smartPlaylistId` and `userId` are validated GUIDs.
- The `shuffle` directory is created on demand.
- Writes use a temporary file followed by `File.Replace` / `File.Move`, matching
  `PlaylistStore`.
- Serialization uses `SmartListFileSystem.SharedJsonOptions`.
- A corrupt or unsupported-version file is logged, ignored, and replaced by a new
  round.
- Deleting the smart list deletes the whole folder, including the `shuffle` directory.
- State files for users removed from `UserPlaylists` are left in place for now; they
  are small and are removed when the playlist is deleted. A future cleanup task can
  remove them.

### 8.4 Pure round engine

Keep the algorithm free of Jellyfin types so it can be unit tested:

```csharp
public static class ShuffleRoundEngine
{
    public static void Reconcile(
        ShuffleState state,
        IReadOnlyList<ShuffleCandidate> candidates,
        Random random);

    public static bool Consume(
        ShuffleState state,
        Guid itemId,
        Random random);

    public static IReadOnlyList<Guid> BuildWindow(
        ShuffleState state,
        int maxItems,
        int maxPlayTimeMinutes);
}
```

`Reconcile`:

1. If `state.Version != 1`, reset the state.
2. Store the new candidate list, deduplicated by `ItemId`.
3. Remove from `RoundOrder` any ID that is no longer a candidate.
4. Remove from `Played` any ID that is no longer a candidate.
5. Collect candidate IDs that are neither in `RoundOrder` nor in `Played`. Shuffle
   them and append them to `RoundOrder`.
6. If `RoundOrder` is empty and candidates exist, start a new round.
7. If every ID in `RoundOrder` is in `Played`, start a new round.
8. Update `UpdatedUtc`.

`StartNewRound`:

1. Increment `RoundNumber` (the first round becomes 1).
2. Set `RoundOrder` to a Fisher-Yates shuffle of all candidate IDs.
3. Clear `Played`.
4. If `LastPlayedItemId` is set and is the first item of the new order and there are
   at least two items, swap it with a random index greater than zero.

`Consume`:

1. Return `false` if the item is not in `Candidates`, is not in `RoundOrder`, or is
   already in `Played`.
2. Add the item to `Played`.
3. Set `LastPlayedItemId` to the item.
4. If every ID in `RoundOrder` is now in `Played`, start a new round.
5. Update `UpdatedUtc` and return `true`.

`BuildWindow`:

1. Iterate `RoundOrder` in order, skipping IDs in `Played`.
2. Stop when `maxItems > 0` and the window already has `maxItems` items.
3. For time limits, compute minutes from `RuntimeTicks`.
4. Always include the first item of the window, even if it exceeds the time limit.
5. For subsequent items, stop before adding an item that would push the cumulative
   runtime over `maxPlayTimeMinutes`.
6. Return the visible IDs.

Fisher-Yates:

```csharp
for (var i = list.Count - 1; i > 0; i--)
{
    var j = random.Next(i + 1);
    (list[i], list[j]) = (list[j], list[i]);
}
```

### 8.5 `ShuffleService`

Dependencies:

- `ISmartListFileSystem` for paths.
- `ILibraryManager` to resolve the Jellyfin playlist and items.
- `ILogger<ShuffleService>`.

Public methods:

```csharp
Task<IAsyncDisposable> AcquireLockAsync(
    Guid playlistId,
    Guid userId,
    CancellationToken cancellationToken);

Task<IReadOnlyList<Guid>> ReconcileCoreAsync(
    SmartPlaylistDto dto,
    User user,
    IReadOnlyList<Guid> candidateIds,
    IReadOnlyDictionary<Guid, BaseItem> mediaLookup,
    CancellationToken cancellationToken);

Task<bool> ConsumeAsync(
    SmartPlaylistDto dto,
    User user,
    Guid itemId,
    CancellationToken cancellationToken);

Task ClearAsync(string? smartPlaylistId, CancellationToken cancellationToken);
```

- All state access is serialized per `(playlistId, userId)` with an instance-level
  `ConcurrentDictionary<string, SemaphoreSlim>`. `ShuffleService` is a singleton, so
  the dictionary is global to the plugin.
- `AcquireLockAsync` returns a releaser. `PlaylistService` holds it across
  `ReconcileCoreAsync`, the state save, and the `LinkedChildren` write. This is the
  ordering guarantee described in 7.5.
- `ReconcileCoreAsync` assumes the caller already holds the lock. It filters candidate
  IDs to those present in `mediaLookup`, maps them to `ShuffleCandidate` with
  `RunTimeTicks ?? 0`, loads the state, runs `ShuffleRoundEngine.Reconcile`, saves the
  state, and returns `BuildWindow`.
- `ConsumeAsync` acquires the lock internally, loads the state, runs
  `ShuffleRoundEngine.Consume`, saves it, builds the new window, and rewrites the
  Jellyfin playlist. It returns `true` when the item was actually consumed. It does
  **not** update `dto.ItemCount` or `dto.TotalRuntimeMinutes`; see 8.8.
- `ClearAsync` deletes `shuffle/{userId}.json` files for the playlist. It is called
  when shuffle is turned off. It is best-effort and logs failures. A consume that is
  already in flight may recreate a state file; the next refresh clears it again.

### 8.6 Refresh integration

In `PlaylistService.ProcessPlaylistRefreshAsync`:

1. Determine `var shuffleEnabled = dto.ShuffleMode == ShuffleMode.RoundBased;`.
2. Build `mediaLookup` from `allUserMedia` before filtering.
3. Call
   `smartPlaylist.TryFilterPlaylistItems(..., applyGlobalLimits: !shuffleEnabled)`.
   The result carries `Items` and `Success`.
4. If shuffle is enabled and `Success == false`, do not reconcile. Keep the previous
   state and playlist, log a warning, and return a failed refresh. A transient rule or
   library error must not wipe the round.
5. If shuffle is enabled and `Success == true`, acquire the shuffle lock and call
   `await _shuffleService.ReconcileCoreAsync(dto, user, result.Items, mediaLookup, ct)`.
   Hold the lock through the playlist item write.
6. If shuffle is disabled, call `await _shuffleService.ClearAsync(dto.Id, ct)` and
   keep the existing behavior, using `result.Items` as today.
7. Build `newLinkedChildren` from the resulting IDs and `mediaLookup` as today.
8. Calculate `ItemCount` and `TotalRuntimeMinutes` from the visible window as today.

`SmartList.FilterPlaylistItems` gets a new optional parameter:

```csharp
bool applyGlobalLimits = true
```

Both global-limit call sites must honor it:

- the `IncludeCollectionOnly`/`IncludePlaylistOnly` early return around line 818;
- the normal return around line 1029.

Per-group limits stay enabled; they are part of the rule definition, not the visible
window.

**Failure signalling.** `FilterPlaylistItems` currently swallows exceptions and
returns an empty list, which is indistinguishable from "nothing matched." For shuffle
that would destroy the round on a transient failure. Introduce a small result type:

```csharp
public sealed class FilterPlaylistResult
{
    public IReadOnlyList<Guid> Items { get; init; } = [];
    public bool Success { get; init; }
}
```

- `TryFilterPlaylistItems` is the new core method.
- `FilterPlaylistItems` remains as a thin wrapper returning `result.Items`, so existing
  callers and non-shuffle behavior are unchanged.
- `Success = false` on every path that currently returns empty because of an error:
  null inputs, invalid or missing referenced users, rule compilation failure, partial
  chunk failures, and the outer critical catch.
- Genuine empty results (empty input library, no matching items) are
  `Success = true`.
- Sorting/limit failures are not evaluation failures: the candidate set is valid, so
  they return the unordered items with `Success = true`. For shuffle the order is
  irrelevant; for non-shuffle the current fallback behavior is preserved.

### 8.7 Playback integration

`ShufflePlaybackHostedService`:

1. On `StartAsync`, resolve `ISessionManager` and subscribe to `PlaybackStopped`.
2. On `StopAsync`/`Dispose`, unsubscribe.
3. The handler is synchronous and starts a fire-and-forget task with a full
   try/catch so it never blocks or crashes the session manager.

Handler logic:

1. If `e.Item` is null, return.
2. Build the user list from `e.Users`; if empty, resolve `e.Session.UserId` through
   `IUserManager`.
3. `var playlists = await playlistStore.GetAllAsync();`
4. For each playlist:
   - skip if `!dto.Enabled`;
   - skip if `dto.ShuffleMode != ShuffleMode.RoundBased`;
   - skip if the user is not in `dto.UserPlaylists` (when the array is present);
   - for the legacy single-user format, skip if `dto.UserId` is set and differs from
     the user;
   - call `await shuffleService.ConsumeAsync(dto, user, e.Item.Id, ct)`.
5. Log at debug level when an item is consumed and at warning level on failures.

Reading all playlists on every stop is acceptable for the expected number of smart
playlists. If profiling shows a problem, add an in-memory index of shuffle playlists
keyed by item ID later.

### 8.8 Playlist rewrite on consumption

`ShuffleService.ConsumeAsync` resolves the Jellyfin playlist ID:

1. For multi-user playlists, find the mapping whose `UserId` equals
   `user.Id.ToString("N")`.
2. Otherwise use `dto.JellyfinPlaylistId`.
3. `_libraryManager.GetItemById(playlistId) as Playlist`.
4. If the playlist is missing, log a warning and return; the state is still updated.
5. Build `LinkedChild[]` from the visible IDs, resolving each item through
   `_libraryManager.GetItemById` and using `item.Path`.
6. Set `playlist.LinkedChildren` and call
   `UpdateToRepositoryAsync(ItemUpdateType.MetadataEdit, ct)`.

The playlist's public flag, media type, and images are not touched here. They are
handled by the next full refresh.

**Statistics policy.** `ConsumeAsync` does not update `dto.ItemCount` or
`dto.TotalRuntimeMinutes`. Those remain refresh-time summary values for the visible
window of the last user processed by a full refresh. For multi-user playlists they are
a shared summary, not a live per-user counter; the next full refresh recomputes them.
This avoids last-writer-wins churn on every playback stop and keeps the playback path
free of DTO writes. If live per-user statistics are needed later, store them in
`ShuffleState` and expose them through a separate API field rather than overloading the
shared DTO values.

### 8.9 UI

Add to both HTML files, inside a `playlist-only-field` container near the sort/limit
section:

```html
<div class="selectContainer playlist-only-field" style="margin-bottom: 1em;">
    <label class="selectLabel" for="playlistShuffleMode">Shuffle playback</label>
    <select id="playlistShuffleMode" class="emby-select-withcolor emby-select">
        <option value="None">Normal order</option>
        <option value="RoundBased">Shuffle (no repeats)</option>
    </select>
    <div class="fieldDescription">
        Play items in random order. Each item plays once per round; when every item
        has been played or skipped, a new round starts with a fresh shuffle.
    </div>
</div>
```

JavaScript (`config-lists.js`):

- Collect: for playlists only,
  `playlistDto.ShuffleMode = SmartLists.getElementValue(page, '#playlistShuffleMode', 'None');`
- Edit and clone: set the select value from `playlist.ShuffleMode || 'None'`.
- Do not send the property for collections.

`handleListTypeChange` already hides `.playlist-only-field` for collections.

Remove `'Round Based Shuffle'`, `'Reshuffle On Open'`, and `'Simple Random Next'`
from `SORT_OPTIONS` and from the special-case arrays in `config-sorts.js`. Keep
`'Random'` and `'NoOrder'`.

**Media types.** Shuffle is available for every playlist media type, not just video.
`PlaybackStopped` is emitted for video and audio playback; some photo/book clients may
not report it, so those rounds may not advance automatically. The field description
states that automatic progress tracking depends on the client reporting playback
events. The user guide covers the limitation; no media-type gating is added to the
UI.

### 8.10 Migration

In `SmartListFileSystem.ApplyPostProcessing(SmartPlaylistDto)` (or a method called
from it):

1. If `Order.SortOptions` contains `"Round Based Shuffle"`, `"Reshuffle On Open"`, or
   `"Simple Random Next"`:
   - set `ShuffleMode = RoundBased` when it is currently `None`;
   - remove those sort options;
   - if no sort options remain, add `Name` ascending so the UI has a valid base sort.
2. If the legacy `Order.Name` is one of those three values:
   - set `ShuffleMode = RoundBased`;
   - replace `Order.Name` with `"Name Ascending"` (or clear it and add a default
     `SortOption`).

For collections, replace any legacy shuffle sort with `Random` instead, since
collections do not have playback state.

The migration is idempotent and runs on every load, so configs that are never saved
still behave correctly.

## 9. Algorithms

### 9.1 Reconcile

```
candidates = distinct(candidateIds ∩ mediaLookup)
state.Candidates = candidates with runtime
state.RoundOrder = state.RoundOrder ∩ candidateIds
state.Played = state.Played ∩ candidateIds

newIds = candidateIds - set(state.RoundOrder) - state.Played
shuffle(newIds)
state.RoundOrder += newIds

if state.RoundOrder is empty and candidates is not empty:
    startNewRound()
else if every id in state.RoundOrder is in state.Played:
    startNewRound()

save(state)
return buildWindow(state, maxItems, maxPlayTimeMinutes)
```

### 9.2 Consume

```
if itemId not in candidates or itemId not in state.RoundOrder:
    return false
if itemId in state.Played:
    return false

state.Played.add(itemId)
state.LastPlayedItemId = itemId

if every id in state.RoundOrder is in state.Played:
    startNewRound()

save(state)
return true
```

### 9.3 Build window

```
visible = []
totalMinutes = 0

for id in state.RoundOrder:
    if id in state.Played: continue
    if maxItems > 0 and visible.Count >= maxItems: break

    minutes = runtimeMinutes(id)

    if visible.Count > 0 and maxPlayTimeMinutes > 0
       and totalMinutes + minutes > maxPlayTimeMinutes:
        break

    visible.add(id)
    totalMinutes += minutes

return visible
```

### 9.4 New round

```
state.RoundNumber += 1
state.RoundOrder = shuffle(candidateIds)
state.Played.clear()

if state.LastPlayedItemId is first in state.RoundOrder
   and state.RoundOrder.Count > 1:
    swap first with random index in [1, Count)
```

## 10. Edge cases

| Case | Behavior |
|------|----------|
| Empty candidate set | Playlist is empty; state has no candidates. A later refresh starts a new round. |
| Candidate set shrinks | Removed IDs leave `RoundOrder` and `Played`; the remaining order is preserved. |
| Candidate set grows | New IDs are shuffled and appended to the remaining pool; existing unplayed order is preserved. |
| All round items played, new items added | New items are appended and the round continues; no reset. |
| All round items played, no new items | New round starts immediately. |
| Playlist disabled | Refresh returns early; playback handler skips it. State is kept. |
| Shuffle turned off | State is deleted; normal sorting applies on the next refresh. |
| Corrupt state file | Logged; a new round is created. |
| Jellyfin playlist missing on consume | State is updated; warning logged; next refresh recreates the playlist. |
| Playlist update fails on consume | Error logged; state is updated; next refresh corrects the playlist. |
| Rule evaluation fails transiently | Refresh is marked failed; the existing round and playlist are preserved. The round is not emptied. |
| Refresh races a playback stop | Both take the same per-`(playlist, user)` lock, so an older window cannot overwrite a newer one. |
| Same item in multiple shuffle playlists | It is consumed in every shuffle playlist for that user that contains it. |
| Playback outside the playlist | Consumed if the item is in the round. |
| Item runtime unknown | Treated as 0 minutes for the time limit. |
| First visible item exceeds time limit | It is included anyway, so the playlist cannot get stuck empty. |
| `MaxItems` smaller than the round | Sliding window; the round still covers all candidates. |
| Multi-user statistics | `ItemCount`/`TotalRuntimeMinutes` are refresh-time summaries, not live per-user values. |
| Photo/Book playlist | Shuffle is allowed; the round advances only if the client emits `PlaybackStopped`. |
| Public shared playlist | Only mapped users advance their state; other viewers share the owner's order. |
| Client queue already loaded | Not modified; the new order applies on the next open/play. |
| Server restart before stop event | Item stays unplayed and may reappear. |
| Last item of a round is consumed | New round starts; the same item is not placed first if there is an alternative. |
| Duplicate candidate IDs | Deduplicated by item ID. |
| Legacy shuffle sort config | Migrated to `RoundBased`; the legacy sort is removed. |

## 11. Documentation and manifest

- Add `docs/content/user-guide/shuffle.md` covering:
  - what shuffle playback does;
  - how rounds, played/skipped items, and refills work;
  - how `MaxItems` and `MaxPlayTimeMinutes` interact with the window;
  - per-user playlists vs. shared public playlists;
  - the client-queue limitation;
  - the media-type limitation for photo/book clients that do not report playback
    stops;
  - that playlist item count/runtime statistics are refresh-time summaries;
  - migration from the old shuffle sort options.
- Add the page to `docs/mkdocs.yml` under User Guide, after Sorting and Limits.
- Update `docs/content/user-guide/sorting-and-limits.md` to remove any shuffle sort
  option references and link to the new page.
- Update `manifest.json`:
  - description/overview: describe round-based shuffle playback instead of three
    modes;
  - the next release's changelog should mention the real shuffle implementation and
    the migration.
  - Do not rewrite the historical 1.0.3 entry.
- Add a short note to the configuration docs that shuffle is a playlist-only option.

## 12. Testing

### 12.1 Unit tests for the pure engine

Add `tests/Jellyfin.Plugin.SmartLists.Tests` (xUnit, net9.0) and reference the plugin
project. Tests:

1. A new state with N candidates produces round 1 with all N IDs, no duplicates.
2. `Reconcile` preserves the order of existing unplayed items.
3. `Reconcile` removes candidates that disappeared.
4. `Reconcile` appends new candidates without reshuffling existing items.
5. `Reconcile` does not reset the round when items are played but unplayed items
   remain.
6. `Reconcile` starts a new round when every round item is played and no new items
   exist.
7. `Consume` is idempotent.
8. `Consume` of the last item starts a new round and clears `Played`.
9. `BuildWindow` respects `MaxItems`.
10. `BuildWindow` respects `MaxPlayTimeMinutes` for items after the first.
11. `BuildWindow` always includes the first item even when it exceeds the time limit.
12. A new round does not put `LastPlayedItemId` first when there are at least two
    items.
13. `Consume` of an item that is not in the round returns `false` and changes nothing.
14. `Reconcile` with an empty candidate list empties candidates and round order.
15. Legacy sort migration sets `ShuffleMode` and removes the legacy sort.

### 12.2 Manual integration tests

1. Create a playlist with 5 movies, shuffle enabled, no limits.
2. Open it: 5 items in random order.
3. Play one to completion: it disappears; 4 remain.
4. Skip one: it disappears; 3 remain.
5. Play the rest: after the last stop, the playlist refills with all 5 in a new
   order.
6. Restart Jellyfin mid-round: the remaining items and played set survive.
7. Set `MaxItems = 2`: only 2 unplayed items are visible; consuming one pulls in the
   next.
8. Add a matching item via a rule change and refresh: it joins the current round.
9. Remove a matching item: it disappears without resetting the round.
10. Turn shuffle off: the playlist returns to the configured sort and the state file
    is gone.
11. Multi-user playlist: each user has a different order and independent progress.
12. Legacy config with `"Round Based Shuffle"`: loads as shuffle, no legacy sort in
    the UI.
13. Simulate a rule evaluation failure (for example, reference a deleted user) and
    refresh: the round is preserved, not emptied.
14. Audio playlist: playing a track advances the round.
15. Trigger a refresh while an item is being stopped: the playlist never shows an
    already-consumed item after the stop completes.

### 12.3 Build

The plugin targets `net9.0`. The local machine currently has .NET SDK 8.0.428 only;
building requires the .NET 9 SDK or CI. The implementation must at least pass
`dotnet build` in the release environment (`DOTNET_VERSION: 9.0.x`).

## 13. Rollout

- No database migration. State is new files.
- Legacy configs are normalized in memory on load; no explicit save is required.
- New state files are created on the first refresh after upgrading.
- The first refresh after upgrade starts a fresh round for existing shuffle lists.
- The release notes should explain:
  - shuffle is now a real playback mode, not a sort option;
  - the old shuffle sort options were removed and migrated;
  - a client queue that is already playing is not modified;
  - shared public playlists use the owner's order;
  - photo/book clients may not report playback stops, so those rounds may not advance
    automatically;
  - item count/runtime statistics are refresh-time summaries.

## 14. Success criteria

- With shuffle enabled, the playlist order is random and no item repeats until every
  matching item has been played or skipped.
- When the round is exhausted, the playlist refills automatically with a fresh
  shuffle.
- Playback progress survives Jellyfin restarts.
- Auto-refresh and rule changes reconcile the round without resetting it.
- A failed rule evaluation preserves the existing round instead of emptying it.
- A refresh and a playback stop cannot race to reintroduce a consumed item.
- `MaxItems` and `MaxPlayTimeMinutes` limit the visible window without preventing the
  rest of the round from playing.
- The UI, docs, and manifest describe the real behavior.
- Legacy shuffle configs migrate without user action.
- The plugin builds and the pure-engine tests pass.

## 15. Decisions left to the builder

These are minor and do not change the user-facing behavior:

- Exact class and file names inside the new `Core/Shuffle` and
  `Services/Playlists` areas.
- The exact shape of the lock API (async lease vs. callback) as long as it covers the
  state update and the `LinkedChildren` write.
- How to split expensive metadata/image work out of the lock in
  `UpdatePlaylistPublicStatusAsync`, if it is not already separable.
- Whether to delete the three legacy order classes or keep them as thin aliases to
  `RandomOrder`. Deleting is preferred once migration is in place.
- Whether to add the test project now or in a follow-up; the pure engine must be
  testable either way.
- Exact logging levels and message text.
- UI wording and placement of the new select, as long as it appears on both pages and
  is hidden for collections.
- Whether to add an in-memory index for playback lookup now or after profiling.
