# Endless Shuffle Playback (Auto-Continue)

Companion to [2026-12-02-shuffle-bag-design.md](2026-12-02-shuffle-bag-design.md). That spec made a round
play without repeats; this spec makes the round play **without user clicks**.

## 1. Intent

Pressing Play once on a round-based shuffle playlist starts an endless stream: Jellyfin keeps playing random
items from the shrinking pool of unplayed items, and when the pool is exhausted a new shuffled round starts
and the stream continues. The user never presses Play again. Stopping an item in the middle and leaving the
player is silence, not a new item.

## 2. What exists today (evidence)

- **Consumption works, the client queue does not follow it.** `ShuffleRoundEngine.Consume` (step 3) starts a
  new round when the last unplayed item is consumed, and `ShuffleService.ConsumeAsync` rewrites
  `Playlist.LinkedChildren` with the new window. The new items are on the server but the client never sees
  them.
- **The client queue is a snapshot.** jellyfin-web `playbackmanager.js` materializes the playlist at click
  time (`getItemsForPlayback`, limit 300) and `_playQueueManager.setPlaylist(items)`. At the last item
  `playqueuemanager.js#getNextItemInfo()` returns `null`, `onPlaybackStopped` calls
  `_playQueueManager.reset()` and destroys the player. Verified identical at tag `v12.4` and at `master`.
  This is why the last item plays nothing and why starting the *first* item is the only way to see everything.
- **A plugin can append to a live session queue.** `ISessionManager.SendPlayCommand(string controllingSessionId,
  string sessionId, PlayRequest command, CancellationToken)` exists in Jellyfin 12.4.0 (NuGet XML doc
  `M:MediaBrowser.Controller.Session.ISessionManager.SendPlayCommand(...)`). `SessionManager.SendPlayCommand`
  sends `SessionMessageType.Play` to the session's controllers, requires no active playback, and skips the
  remote-control permission check when `controllingSessionId` is empty. jellyfin-web
  `serverNotifications.js#onPlay` maps `PlayLast` → `playbackManager.queue({ ids })` and `PlayNext` →
  `queueNext({ ids })`.
- **Idle-session fallback.** `playbackmanager.js#queue`: `if (!player) { return self.play(options); }`. A
  `PlayLast` to a session with no player becomes a `PlayNow` with `fullscreen` defaulting to true.
- **Single-episode substitution.** `SessionManager.SendPlayCommand` replaces a one-item request whose item is
  an `Episode` with the rest of the series when `EnableNextNextEpisodeAutoPlay`/`EnableNextEpisodeAutoPlay` is
  on. Push two or more ids to avoid it.
- **SyncPlay owns the queue in a group.** `SyncPlayManager.HandleRequest` is the only queue API for group
  members; `SessionMessageType.Play` fights it. `ISyncPlayManager.IsUserActive(userId)` detects membership.
- **Stop events carry enough to tell "ended" from "abandoned".** `PlaybackStopEventArgs.PlayedToCompletion`
  exists in 12.x, and `SessionManager` fills `session.NowPlayingQueue` (`IReadOnlyList<QueueItem>` of
  `{ Id, PlaylistItemId }`) **before** publishing the event. The event itself has no playlist field.
- **No mocking library in the test project** (xunit only, hand-written fakes such as
  `TestSmartListFileSystem`), so the new logic needs a pure decision unit plus one narrow interface.
- **Shuffle logging is invisible.** `ShuffleService.ConsumeAsync` logs at `Debug`; Jellyfin defaults to
  `Information`, so a live server shows nothing about consumption.

## 3. Goals

- One Play click → continuous random playback across round boundaries, no user action needed.
- Manual stop in the middle of an item → silence until the user starts something again.
- Pushing never duplicates: an item enters a session's queue at most once per round.
- The push respects `Max Items` / `Max Playtime` (the visible window is the source of batches).
- Multi-device and multi-user safe: only the session that reported the event is touched.
- Turn-off switch on the playlist form, on by default for `RoundBased`.
- Shuffle decisions visible at `Information` log level.

## 4. Non-goals

- Playback for non-web clients on an idle session (unverified; the append path is what we rely on).
- SyncPlay support beyond "do not push into a group".
- Fixing the slow start of the last item (transcode of `.avi` plus thread-pool starvation) — separate bug.
- Marking items played in Jellyfin user data, or making the client queue reflect playlist removals.

## 5. Anti-goals

- Never create or join a SyncPlay group from the plugin.
- Never push to a session belonging to a user who is not mapped to the playlist.
- Never push after a stop that did not play to completion.
- Never push a batch with no bound (unbounded queue growth).
- Never let a push failure break consumption or throw into the session manager.

## 6. User-facing behavior

### 6.1 New playlist option

**Keep playing** (checkbox) next to **Shuffle playback** on the playlist create/edit form, on both the admin
page and the user page. Shown for playlists only, like **Shuffle playback**.

- Default **on** whenever **Shuffle playback** is **Shuffle (no repeats)**, including playlists created before
  this feature (their JSON has no field, and the default is on).
- Turning it off keeps today's behavior: the playlist shrinks on the server, the client queue is untouched.

### 6.2 What you see

- Play from the playlist (Play all) → the whole visible round plays, and as the queue runs out the plugin adds
  the next items, so playback never stops at the round boundary.
- Play a single item (from the playlist row, library, collection) → the plugin queues what comes next on that
  device right away, so one click also becomes a stream.
- The item that ended a round never opens the new round.
- Stop in the middle and leave → nothing is queued; the round is still consumed for that item.
- The visible playlist keeps shrinking; the client queue is independent of it.

### 6.3 One visible exception

If the queue has already ended *and* the last item played to completion, the plugin's push restarts playback
on the web client, which opens fullscreen. That is the intended "endless" behavior; it cannot happen for a
mid-item stop.

## 7. Key decisions

| # | Decision | Why |
|---|---|---|
| 7.1 | Push leaf item ids that the engine already ordered, never a playlist id | `SessionManager` expands folders itself and that order would ignore the round |
| 7.2 | Two trigger points: `PlaybackStart` top-up, `PlaybackStopped` end-of-queue net | Top-up keeps the queue live (clean append, no fullscreen); the net covers queue-exhausted and refresh-changed cases |
| 7.3 | `PlayCommand.PlayLast` for top-ups, `PlayCommand.PlayNow` at the round boundary | A top-up appends after anything the user queued. The boundary starts the new round after the client's queue was exhausted; once Jellyfin Web has left its player it accepts an append but never plays it, so the boundary push must start playback (live reproduction: `Pushed 6` was logged while the session stayed on its details page). The fullscreen restart is the intended boundary behavior (section 9) |
| 7.4 | Stop trigger requires `PlayedToCompletion == true` | That is the user's chosen "silence on manual stop" rule |
| 7.5 | Top-up trigger requires the started item to be in the upcoming window | Prevents hijacking playback that has nothing to do with the round |
| 7.6 | Batch source is `BuildWindow(state, MaxItems, MaxPlayTimeMinutes)` | Same truth as the visible playlist; empty window means silence |
| 7.7 | Threshold 5 unplayed items ahead, batch cap 50 | Top-up fires near the end of a full queue; 50 bounds the queue |
| 7.8 | Dedup ledger keyed by `(sessionId, playlistId)`, reset when the round number changes | One item per session per round, and a new round legitimately re-pushes everything |
| 7.9 | Filter against the ids **ahead** of the current item in the session queue, not the whole reported queue | The reported queue still lists items that already played; filtering on it would silence the round boundary, which is exactly the moment the feature exists for |
| 7.10 | Skip push when: option off, SyncPlay group, `!SupportsMediaControl` (**start trigger only**), session user unmapped, batch is a single `Episode`, batch empty | Each maps to a concrete failure in section 2. The capability gate is Start-only: Jellyfin Web reports `false` while it tears down the player that just ended the queue but still accepts the append; gating the boundary push on it silences the stream (live reproduction: round 4 ended, the push waited out the settle delay, then skipped "session does not support media control"). An undeliverable send is still caught by the delivery report (7.11) |
| 7.11 | Record pushed ids only when the send reports delivery | A `SendPlayCommand` to a session with no connected controller returns success and sends nothing; recording those ids would lose the batch for the rest of the round |
| 7.12 | All push errors caught and logged at `Warning`; consumption unaffected | Push is a bonus, not part of round integrity |
| 7.13 | The pusher serializes per ledger key and merges instead of overwriting | Session events arrive fire-and-forget; two overlapping calls would otherwise send the same batch twice and forget the loser's ids |
| 7.14 | Exclude the **currently playing item** from the batch, not just the ids ahead of it - on the `PlaybackStart` trigger only | Consumption happens on stop, so the item that just started is still in the unplayed window; pushing it would play it twice and keep the queue from ever reading as exhausted, killing the boundary push. On `PlaybackStopped` nothing is playing: the reported item has ended, and after a round reset it is an ordinary candidate of the new round. Excluding it there leaves the round one item short forever (live reproduction: round 2 queued 25 of 26, the 26th was never pushed, round 2 stalled with one item unplayed) |
| 7.15 | The boundary push also fires when the stopped item was already consumed in this round (`AlreadyConsumed`) | Jellyfin can report the final stop twice (session cleanup); requiring only `Consumed` would make the second event silence the stream. An unrelated item is neither consumed nor last-played, so 7.5 still holds |
| 7.16 | A single-`Episode` batch is extended to two ids when another candidate exists, instead of skipped | This deployment plays cartoons; a window narrowed to one episode would otherwise never continue |
| 7.17 | `Information` is reserved for the three decisions a user greps for (`Consumed`, `Pushed N`, `Skipped shuffle push`); "session not targeted" diagnostics are `Debug` | Per-event `Information` lines from every household member watching something else fill the log |
| 7.18 | The end-of-queue push waits ~2 s after the stop before sending | The client is still tearing down its player when it reports the stop that ended the queue; a play command inside that window is resolved and then discarded with the teardown (live reproduction: round 2 ended, the pusher sent round 3, the session stayed idle and silent). Waiting lets the client go idle, then the append is accepted and playback restarts |
| 7.19 | A delivered boundary command is repeated (up to 2 times, 2 s apart) while the session stays idle | Delivery is not playback: Jellyfin Web can still drop the command while it switches from its player to the details page, and the session stays idle with the new round queued (live reproduction: `Pushed 6` logged, four minutes of silence). Re-sending while idle recovers the stream; a session that is playing - our batch or the user's own choice - ends the retries, so a manual start is never hijacked |

## 8. Architecture

### 8.1 Files

| File | Responsibility |
|---|---|
| Create `Core/Shuffle/ShuffleQueuePlanner.cs` | Pure decision: given facts, which ids to push and why not |
| Create `Core/Shuffle/ShuffleQueuePlan.cs` | `ShuffleQueuePlanInput` and `ShuffleQueuePlan` records |
| Create `Services/Playlists/IPlayCommandSender.cs` | Single-method seam for the Jellyfin session call |
| Create `Services/Playlists/SessionPlayCommandSender.cs` | Thin adapter over `ISessionManager.SendPlayCommand` |
| Create `Services/Playlists/ShuffleQueuePusher.cs` | Ledger, planner call, send call, diagnostics |
| Create `Core/Shuffle/ShuffleSessionFacts.cs` | Pure extraction of queue position from `QueueItem` list |
| Modify `Services/Playlists/ShuffleService.cs` | `GetUpcomingAsync`, `ConsumeAsync` returns `ShuffleConsumeResult` |
| Modify `Services/Shared/ShufflePlaybackHostedService.cs` | `PlaybackStart` handler, stop trigger, session facts, push call |
| Modify `Core/Models/SmartPlaylistDto.cs` | `ShuffleAutoContinue` |
| Modify `Utilities/DtoMapper.cs`, `Api/Controllers/UserSmartListController.cs` | Carry the field through mapping and user edits |
| Modify `Configuration/config.html`, `Configuration/user-playlists.html`, `Configuration/config-lists.js`, `Configuration/config-init.js` | Checkbox on both pages, create/edit/display/default handling |
| Modify `ServiceRegistrator.cs` | Register `ShuffleQueuePusher` and `IPlayCommandSender` |
| Modify `docs/content/user-guide/shuffle.md`, `manifest.json` | Docs (Client Queues rewrite, Keep playing), version bump |

### 8.2 Interfaces

```csharp
// Core/Shuffle/ShuffleQueuePlan.cs
public enum ShufflePushTrigger { Start, EndOfQueue }

public sealed record ShuffleQueuePlanInput(
    ShufflePushTrigger Trigger,
    IReadOnlyList<Guid> Upcoming,        // unplayed round items, in round order
    IReadOnlyList<Guid> AheadIds,              // ids the client will still play after the current item
    Guid CurrentItemId,                  // the item the session is playing now - never re-queued
    IReadOnlySet<Guid> AlreadyPushed,    // ids already pushed to this session in this round
    int QueueRemaining,                  // items ahead of the current item in the session queue
    int QueueReported,                   // total ids in the session queue snapshot (0 = client reported nothing)
    int Threshold,                       // top-up when QueueRemaining <= Threshold
    int BatchSize,                       // cap, 50
    bool AutoContinueEnabled,
    bool InSyncPlayGroup,
    bool SupportsMediaControl,
    bool StartedItemIsUpcoming,          // Start trigger only: the item that just began is in Upcoming
    bool PlayedToCompletion);            // EndOfQueue trigger only

public sealed record ShuffleQueuePlan(
    IReadOnlyList<Guid> ItemIds,         // empty when nothing should be sent
    string? SkipReason);                 // non-null when ItemIds is empty

// Core/Shuffle/ShuffleQueuePlanner.cs
public static ShuffleQueuePlan Plan(ShuffleQueuePlanInput input);

// Core/Shuffle/ShuffleSessionFacts.cs
public sealed record ShuffleSessionFacts(
    IReadOnlyList<Guid> QueueIds,   // every id the session reported, in queue order
    IReadOnlyList<Guid> AheadIds,   // ids after the current item - what the client will still play
    int QueueRemaining)             // AheadIds.Count
{
    public static ShuffleSessionFacts Extract(IReadOnlyList<QueueItem>? nowPlayingQueue, Guid itemId);
}

// Services/Playlists/IPlayCommandSender.cs
public interface IPlayCommandSender
{
    // Returns true when the command reached at least one connected controller.
    // false means nothing was queued, so the caller must not record the ids as pushed.
    Task<bool> SendAsync(string sessionId, IReadOnlyList<Guid> itemIds, PlayCommand command, CancellationToken cancellationToken);
}

// Services/Playlists/ShuffleQueuePusher.cs
public sealed record ShufflePushRequest(
    string SessionId, Guid PlaylistId, string PlaylistName, int RoundNumber,
    ShufflePushTrigger Trigger, ShuffleSessionFacts Facts, IReadOnlyList<Guid> Upcoming,
    Guid CurrentItemId,
    bool AutoContinueEnabled, bool InSyncPlayGroup, bool SupportsMediaControl,
    bool StartedItemIsUpcoming, bool PlayedToCompletion);

public Task<bool> PushAsync(ShufflePushRequest request, CancellationToken cancellationToken);

// Core/Shuffle/ShuffleStopGate.cs - pure, primitives only, so the silence rules are testable
public static bool ShouldPushOnStop(
    ShuffleSessionFacts facts, bool consumed, bool alreadyConsumed, bool playedToCompletion, out string reason);

// Services/Playlists/ShuffleService.cs
public readonly record struct ShuffleUpcoming(int RoundNumber, IReadOnlyList<Guid> ItemIds);
// AlreadyConsumed: the item was already marked played in this round, so this stop is a duplicate report.
// It licenses the round-boundary push without letting an unrelated item start the round.
public readonly record struct ShuffleConsumeResult(
    bool Consumed, bool AlreadyConsumed, int RoundNumber, IReadOnlyList<Guid> Window);
public Task<ShuffleUpcoming> GetUpcomingAsync(SmartPlaylistDto dto, User user, CancellationToken cancellationToken);
public Task<ShuffleConsumeResult> ConsumeAsync(SmartPlaylistDto dto, User user, Guid itemId, CancellationToken cancellationToken);
```

### 8.3 Planner rules, in order

1. `!AutoContinueEnabled` → skip `"auto-continue disabled"`.
2. `InSyncPlayGroup` → skip `"session is in a SyncPlay group"`.
3. `Trigger == Start && !SupportsMediaControl` → skip `"session does not support media control"`. The boundary
   push goes to a session that was playing this round seconds earlier; the flag reads `false` during teardown even
   though the append still works (decision 7.10).
4. `Trigger == Start && QueueReported == 0` → skip `"session reported no queue snapshot"`. Without a snapshot
   there is no way to know what the client is about to play, and pushing could duplicate its own queue.
5. `Trigger == Start && !StartedItemIsUpcoming` → skip `"started item is not part of the current round"`.
6. `Trigger == Start && QueueRemaining > Threshold` → skip `"queue has N items left"`.
7. `Trigger == EndOfQueue && !PlayedToCompletion` → skip `"playback did not complete"`.
8. Candidates = `Upcoming` excluding `AheadIds`, the **currently playing item**, and `AlreadyPushed`, preserving round order.
   The current item must be excluded explicitly: consumption happens on stop, so the item that just started is still
   in the unplayed window, and `AheadIds` does not cover it. Without this the top-up re-queues the playing item and
   the duplicate keeps the queue from ever reaching the exhausted state the boundary push waits for.
   The exclusion applies to the `Start` trigger only. A stop has no playing item - the reported item has ended - and
   after a round reset that item is an ordinary candidate of the new round. Excluding it at the boundary would push
   25 of 26 items and leave the round permanently one item short: the remaining item is only ever a single candidate,
   so the single-episode guard skips it, the round never completes and playback stops (decision 7.14).
9. Take the first `BatchSize`.
10. Empty → skip `"no new items"`.
11. Otherwise return the batch.

`AheadIds` is only the part of the client queue **after** the current item. Filtering against the whole reported
queue would be wrong at the round boundary: round 1's queue still lists every item, so a new round would be
filtered down to nothing and the stream would stop exactly where the user expects it to continue.

The single-episode guard (7.10) lives in the pusher, after planning: a batch of exactly one id whose item
resolves to an `Episode` is dropped, because the pusher - not the planner - owns item resolution.

### 8.4 Ledger

`ShuffleQueuePusher` holds `ConcurrentDictionary<string, LedgerEntry>` keyed by `{sessionId:N}:{playlistId:N}`,
where `LedgerEntry` is `(int RoundNumber, HashSet<Guid> Pushed, DateTime LastUsedUtc)`. A lookup with a
different `RoundNumber` replaces the entry with an empty set. On a send that reported delivery, the batch ids
are merged into the set (never overwritten, so an overlapping call cannot lose ids), and `LastUsedUtc` is stamped
on any attempt that reaches the send, so a session that keeps skipping is not evicted and does not re-push what it
already played. Each key is serialized with its own `SemaphoreSlim` held across ledger read, planning, send, and
merge, because session events arrive fire-and-forget. The pusher also counts in-flight pushes per key: the ledger
trim never evicts a key whose push is inside its gate, and a gate is pruned and disposed only when its key has
neither a ledger entry nor an in-flight push. When the ledger exceeds 100 entries, the least recently used are
removed.

### 8.5 Hosted service flow

`ShufflePlaybackHostedService` subscribes to both `ISessionManager.PlaybackStart` and `PlaybackStopped`,
fire-and-forget with the existing full try/catch, and shares one private helper that, for each enabled
`RoundBased` playlist mapped to the session user:

- **Start:** `GetUpcomingAsync` → skip unless the started item is in `upcoming` → `PushAsync` with
  `facts = ShuffleSessionFacts.Extract(session.NowPlayingQueue, e.Item.Id)` and `CurrentItemId = e.Item.Id`.
- **Stop:** `ConsumeAsync` first (unchanged playlist rewrite), then the decision goes through the pure
  `ShuffleStopGate.ShouldPushOnStop(facts, result.Consumed, result.AlreadyConsumed, e.PlayedToCompletion, out reason)`,
  which requires: the session reported a queue at all, the item belongs to this round (`Consumed` or
  `AlreadyConsumed`), the stopped item was the last in the session queue (`facts.QueueRemaining == 0`), and playback
  completed. Push with the window and round number returned by `ConsumeAsync`; `CurrentItemId = e.Item.Id` is
  passed through, but the planner ignores it for this trigger - nothing is playing, and the item that just ended
  stays a candidate of the new round (decision 7.14).
  The round-membership gate is what keeps decision 7.5 true at the queue boundary: finishing an unrelated item
  must not append the round to that device.
  Once at least one playlist qualifies, wait `EndOfQueueSettleDelay` (~2 s) before the first push: the client is
  still tearing down the player it used for the queue, and a play command inside that window is discarded with the
  teardown (decision 7.18). The wait happens once per stop event, not per playlist. After the sends, wait
  `EndOfQueueRetryDelay` (~2 s) and re-send the delivered batches while the session reports no current item, up to
  `EndOfQueueRetryCount` (2) times: delivery is not playback, and a client switching to its details page can drop
  the command (decision 7.19). A playing session ends the retries.
- Session facts come from `e.Session` (`Id`, `UserId`, `SupportsMediaControl`, `NowPlayingQueue`). No session,
  empty session user, or unmapped user → no push, consumption still uses the existing `BuildUsers` path. A failure
  to read the playlist store or the session user removes the *push target* only - consumption must still run.
- `Information` logs: `Consumed shuffle item ...`, `Pushed N items to session ... for playlist '...'`,
  `Skipped shuffle push: <reason> ...`. Session-level "not targeted" notes are `Debug` (decision 7.17).

`inSyncPlayGroup` is read through `ISyncPlayManager.IsUserActive(sessionUser.Id)`; a resolution or call failure
is treated as `true` (do not push).

### 8.6 Configuration defaults

`ShuffleAutoContinue` is a `bool` defaulting to `true` and is serialized **unconditionally** - a
`JsonIgnore(Condition = WhenWritingDefault)` would drop `false` and silently turn the option back on at load.
Existing files simply omit the field and load as on. The user-page update path preserves it the same way it
preserves `ShuffleMode` when the request arrives as the non-polymorphic DTO.

## 9. Edge cases

| Case | Behavior |
|---|---|
| Queue already ended, last item played to completion | The boundary push uses `PlayNow` and restarts web playback (fullscreen) - intended |
| Stop in the middle of the last queue item | No push, silence; item still consumed |
| Session with no connected controller | `SendPlayCommand` sends nothing and returns success, so the sender reports `false`, nothing is recorded, and the next event retries |
| `MaxItems` smaller than the round | Batch = current window; new items arrive as the window slides |
| Empty window (rules matched nothing) | No push, silence |
| Two devices of the same user | Each session has its own ledger; both may receive the same item - allowed, they are different queues |
| Round item played from the library on another device | That device is pushed too: the round advanced, so continuing it there is the feature |
| Client reports no queue snapshot at `PlaybackStart` | No push at the start; the `PlaybackStopped` net still applies when the item completes |
| Client reports no queue snapshot at `PlaybackStopped` | No push: `QueueRemaining == 0` there means "unknown", not "exhausted", and appending would duplicate the client's own queue |
| Duplicate stop report for the round's last item | The second report consumes nothing new but still licenses the boundary push (`AlreadyConsumed`), so the stream survives it |
| Window narrowed to a single `Episode` | Extended to two ids when another candidate exists (decision 7.16); skipped only when there is no second candidate |
| Round boundary (last item of the round completed) | The new round's whole window is pushed, including the item that just stopped: nothing is playing at a stop, and excluding it would leave the round one item short (decision 7.14) |
| Multi-user playlist | Only the session's mapped user is pushed |
| Playlist switched to `Normal order` mid-playback | Existing bail in `ConsumeAsync` also stops pushes |
| Server shutdown | `_cts` cancellation propagates; `ObjectDisposedException` from disposed sender is caught and logged |

## 10. Testing

Unit tests (xunit, hand-written fakes, no mocking library):

- `ShuffleQueuePlannerTests` - every rule of 8.3, order preservation, batch cap, and that the **currently playing
  item is never in the batch**.
- `ShuffleSessionFactsTests` - missing item, current item at end, mid-queue.
- `ShuffleQueuePusherTests` - fake `IPlayCommandSender`: dedup per round, round rollover resets, LRU trim,
  ids not recorded on sender failure, exceptions from the sender do not escape, overlapping calls for one key send
  once. Fixtures model a realistic queue - played items plus the current item plus the ids ahead - so a queue of
  only-ahead items cannot hide a regression.
- `ShufflePushDecisionTests` - the silence rules: mid-item stop, exhausted queue on a foreign item, no snapshot,
  duplicate stop of the round's last item.
- `ShuffleServiceUpcomingTests` - `GetUpcomingAsync` returns the window without writing state and honors the
  lock; `ConsumeAsync` returns round number, window, and whether the item was already consumed.
- `SmartListDtoSerializationTests` - `ShuffleAutoContinue` written explicitly for both `true` and `false`, and
  absent from an old file loading as `true`.
- `DtoMapperTests` - field carried through `ToPlaylistDto`.

Manual integration checklist on the live server (the user's `TestCartoonReshuffle1Hour`):

1. Confirm the playlist loads as `ShuffleMode.RoundBased` (log line at refresh).
2. Play all → the last item is followed by a new round without a click.
3. Play a single item → next items are queued within seconds.
4. Stop mid-item and leave → silence.
5. Two rounds in a row → no item repeats inside a round, and the round's first item is not the previous one.
6. Turn **Keep playing** off → the playlist still shrinks, no push.

## 11. Rollout

Minor version bump to **1.2.0**, released by pushing a tag; `manifest.json`'s entry (with the real checksum and
`targetAbi 12.4.0`) is generated by `.github/workflows/release.yml`, so no manifest change is part of this work.
Behavior change is on by default for round-based shuffle playlists, so the changelog and `shuffle.md` must state it;
a playlist can opt out.

## 12. Success criteria

- No Play click needed to get past the last item of a round on the web client.
- No item plays twice inside one round on one device.
- A mid-item stop produces no new playback.
- `grep "Pushed\|Consumed\|Skipped shuffle push"` in the Jellyfin log shows the shuffle decisions.
