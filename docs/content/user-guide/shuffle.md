# Shuffle Playback

Smart playlists can play items in a real random order: every item plays exactly once per round, and when the round is exhausted, a new round starts automatically with a fresh shuffle. This is controlled by the **Shuffle playback** option on a playlist.

## What Shuffle Playback Does

- **Random order, no repeats**: items play in a random order, and no item repeats within a round.
- **Automatic refill**: when every item in the round has been played or skipped, a new round starts with a fresh shuffle of all matching items.
- **A playlist setting, not a sort option**: **Shuffle playback** is a select on the playlist's Create/Edit form, available on both the admin page and the user page. It is hidden for collections.
- **Two values**:
    - **Normal order** (default): the sort options define the order, as before.
    - **Shuffle (no repeats)**: round-based shuffle playback, as described on this page.
- **Keep playing after an item ends**: a checkbox next to **Shuffle playback**, on playlists only. It is **on by default**, including for playlists created before the option existed. While it is on, the plugin adds the next unplayed items of the round to the play queue of the device that is playing, so one Play click becomes a stream that continues across round boundaries (see [Client Queues](#client-queues)). Turning it off gives the previous behavior: the playlist shrinks on the server and the client queue is left alone. It does nothing while **Shuffle playback** is **Normal order**.
- **Different from the Random sort**: the **Random** sort still randomizes the order once per refresh (see [Sorting and Limits](sorting-and-limits.md#random)). Shuffle tracks which items have been played and avoids repeats until the round is exhausted.
- **Your sorts are preserved**: while shuffle is on, your configured sort options are still saved but do not affect the round order. They apply again if you turn shuffle off.

## How a Round Works

1. On the first refresh with shuffle enabled, all matching items are shuffled into a **round**. The playlist shows the first unplayed items, subject to your limits.
2. When playback of an item stops — completed, skipped, or manually stopped — the item is marked as played.
3. The playlist is rewritten immediately to show the remaining unplayed items. The next unplayed item slides into the visible window.
4. When the last item of the round is consumed, a new round starts: all currently matching items are shuffled again and the playlist shows the first items of the new round. If there is more than one item, the item that triggered the new round is not placed first — it can appear anywhere in the new order.
5. Refreshes and rule changes reconcile the existing round instead of resetting it:
    - Items that no longer match your rules leave the round.
    - Newly matching items are shuffled and join the remaining pool.
    - The order of the remaining unplayed items is preserved.
    - If no items match anymore, the playlist is empty. When items match again, a new round starts.
6. Playback progress is saved to disk, so it survives Jellyfin restarts.

!!! note "Playback outside the playlist counts"
    Jellyfin does not tell the plugin which playlist a playback started from. If an item in your current round is played from the library, a collection, or another playlist, it counts as played for every one of your shuffle playlists that contains it. A watched item should not come up again in the round.

## Limits and the Visible Window

**Max Items** and **Max Playtime** still limit what the playlist contains, but with shuffle they define the **visible window**, not the size of the round:

- **Max Items** limits how many unplayed items are visible. As they are consumed, the next unplayed items slide into view. The round still covers all matching items, so there are no repeats until every one of them has been played.
- **Max Playtime** limits the cumulative runtime of the visible window.
- The first item of the window is **always shown**, even if it alone exceeds the time limit. Otherwise the playlist could become empty and the round could never advance.
- Setting a limit to `0` means no limit: the playlist shows every remaining item and shrinks as the round progresses.
- **Max Items for this OR block** limits still apply as usual; they are part of your rules, not the visible window.

See [Sorting and Limits](sorting-and-limits.md) for details on [Max Items](sorting-and-limits.md#max-items) and [Max Playtime](sorting-and-limits.md#max-playtime).

## Per-User Playlists and Public Playlists

- **Multi-user playlists** create one Jellyfin playlist per user, so each user gets an **independent round** and independent progress.
- **A single public playlist** has **one shared order**. Only the owner's playback advances that order; other viewers do not get their own state. This is a Jellyfin limitation: a shared playlist cannot store a different order per viewer.

## Client Queues

With **Keep playing after an item ends** on, the plugin adds the next unplayed items of the round to the play queue of the device that reported the playback, through Jellyfin's remote-control play command. One Play click therefore covers the whole round and continues into the next one:

- **Play all** loads the current visible window into the queue. As it runs low, the plugin appends more items: it tops up once **5 or fewer** unplayed items remain ahead of the one playing, and each batch is capped at **50 items**.
- **Playing a single item** works the same way: the plugin queues what comes next in the round on that device.
- **The visible playlist still shrinks** as items are consumed. The client queue is independent of it, so items the plugin has already pushed stay in the queue even after they leave the playlist.
- **No repeats on one device**: an item is pushed at most once per round per device, and the pushed order is the round order. A new round is pushed again, as expected.
- **A stop in the middle of an item is silence**: only playback that ran to its end continues the stream. The stopped item is still marked as played, so it does not come back in this round.
- **Finishing an item that is not part of the round** does nothing: the round is not started or extended on that device.
- **A queue that already ended** can be restarted: if the last item played to completion, the push starts playback again on the web client, which opens fullscreen. That is the intended endless behavior, and it cannot happen for a mid-item stop.

!!! note "Who gets pushed to, and who does not"
    Items are added only for the user mapped to the playlist and never to a session in a **SyncPlay** group — SyncPlay owns that queue. A top-up also requires the session to accept media control. At a round boundary the push goes to the session that just played the last item: the web client briefly reports that it no longer accepts commands while it closes its player, so the plugin waits a moment and retries while the session stays idle. Clients that ignore remote-control commands, which includes some TV and mobile apps, keep their own queue end: playback there still stops after the last item the client loaded. A failed push never disturbs the round — consumption happens regardless, and the next playback event retries.

## Media Types

Shuffle playback is available for every playlist media type:

- **Video and audio** playlists work fully: Jellyfin clients report when playback stops, whether completed or skipped, and the round advances.
- **Photo and book** clients may not report playback stops, so rounds in those playlists may not advance automatically.

## Statistics

The item count and runtime statistics for a playlist are **refresh-time summaries** of the visible window, not live per-user values:

- They are not updated on every playback stop.
- The next full refresh recomputes them.
- For multi-user playlists they are a shared summary, not a per-user counter.

## Turning Shuffle Off

Switching **Shuffle playback** back to **Normal order** deletes the saved round for the playlist. On the next refresh, the playlist returns to your configured sort order.

## Migrating from the Old Shuffle Sort Options

Earlier versions offered three shuffle sort options — **Round Based Shuffle**, **Reshuffle On Open**, and **Simple Random Next**. None of them tracked playback, and all three have been removed from the sort options. Existing lists are migrated automatically when their configuration loads; no action is required, and the migration is idempotent:

- **Playlists**: if any of the three legacy shuffle sorts is found, **Shuffle playback** is set to **Shuffle (no repeats)** (when it was previously **Normal order**) and the legacy sort options are removed. If no sort options remain, **Name** ascending is added so the list keeps a valid base sort.
- **Collections**: collections have no playback state, so any legacy shuffle sort becomes the **Random** sort.

## Examples

### Movie Night Without Repeats

- Create a playlist of 20 movies and set **Shuffle playback** to **Shuffle (no repeats)**.
- Every movie plays exactly once; skipping a movie still counts as played.
- After the last movie is played or skipped, the playlist refills with all 20 movies in a new random order.

### Workout Mix with a Time Limit

- Create an audio playlist of workout tracks, set **Shuffle playback** to **Shuffle (no repeats)**, and set **Max Playtime** to 45 minutes.
- The playlist shows about 45 minutes of unplayed tracks. As tracks are consumed, the next unplayed tracks slide in.
- The round still covers every matching track, so nothing repeats until all of them have played.

### Cartoons On Unattended

- Create a playlist of cartoons, set **Shuffle playback** to **Shuffle (no repeats)** and leave **Keep playing after an item ends** on.
- Press Play once: the cartoons play in random order, each one exactly once, and as the queue runs low the plugin adds the next unplayed cartoons.
- When the round is exhausted a fresh shuffle starts and the same queue keeps going — no second click, ever.
- Stop in the middle of an episode when you want it to end there, and the player stays silent until you press Play again.

### Discovery Playlist with Auto-Refresh

- Combine shuffle with a rule for recently added content and an auto-refresh mode.
- New items that match the rules join the current round without resetting it; items that stop matching leave the round.
- Your progress is preserved: the playlist keeps showing what you have not played yet.