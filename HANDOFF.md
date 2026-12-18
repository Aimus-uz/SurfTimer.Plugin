# HANDOFF - Watchdog fix (no more waiting for MySQL on the main thread)

## What changed
- **src/ST-Events/Players.cs**: `OnPlayerConnectFull` no longer waits for the DB. The profile loads in the background
  (3 attempts, 5 s apart); `FinishPlayerConnect` then runs on the main thread (`Server.NextFrame`), checks the player is still
  the same connection (controller valid, same UserId/SteamID, same map) and only then creates the `Player` and adds it to
  `playerList`. Left early / map changed -> the opened DB session is closed (`CloseOrphanSession`). DB error -> logged,
  player gets a chat message (no profile). Bots are skipped. Until the profile is there the player is not in `playerList`.
  If the map or pawn isn't ready yet, finishing is retried every 1 s (max 2 min).
- GeoIP `DatabaseReader` is opened once in `Load` and reused (`TryCountry`, so unknown IPs don't throw).
- **src/SurfTimer.cs**: `OnMapStart` -> `LoadMapAsync`: zones/settings are read on a pool thread, then `Map` is created
  on the main thread (`NextWorldUpdateAsync`). `CurrentMap` is null until then (as during any map change). Stale loads
  (map changed meanwhile) are dropped via `_mapGeneration`. `Load`: migrations get their own 300 s command timeout and the
  whole setup a 120 s overall timeout (still synchronous - plugin load only).
- **PBs / saved run** (`StartMapDataLoad`) start once the map id is known (also for players who joined during map load).
- **src/ST-Data/Database.cs + Config.cs**: new `database.json` key `command_timeout` (seconds, default 10, 0 = 10).
  Existing values in your config are untouched; the key is optional.
- **Diagnostics** (`src/ST-Events/SlowHandlerGuard.cs`): Warning `Slow main-thread handler: <name> took N ms` for
  OnPlayerConnectFull, OnMapStart, OnTick (max 1/s per name). `timer_settings.json`: `slow_handler_warning` (default true),
  `slow_handler_threshold_ms` (default 500).
- **Chat commands** of this plugin while map/profile is loading: blocked with a message (texts in `lang/ui_uz.json`).
  `playerList[...]` indexers in PlayerCommands.cs replaced with `TryGetValue`.

## await audit (game objects after await, off the main thread)
No definite violations: every touch of controllers/pawns/entities after an await is inside `Server.NextFrame`.
Low-risk, data-only races (no game objects), left as is:
1. `ChatProcessor.QueueServerRankRefresh` enumerates `OnlinePlayers` after `Task.Delay` (ConcurrentDictionary, reads `Profile.ID`).
2. `CurrentRun.RefreshOtherRanksAsync` writes `pb.Rank/TotalCount` of online players from a pool thread.
3. `Map.LoadMapInfo` / `LoadMapRecordRuns` mutate WR dictionaries/settings from a pool thread while the tick may read them.
4. `PlayerStats.LoadPlayerMapTimesData` fills PB objects from a pool thread.

## NOT verified (no game server here - only `dotnet build` passed)
- In-game: join (profile, rank, HUD settings), 2-3 map changes with players, database with a wrong host, leaving 1-2 s after joining.
- If a retry succeeds after a partial failure, an orphan `player_sessions` row can remain (closed by the next start's stale-session cleanup).
- Console `css_*` commands typed directly (not through chat) are not blocked while loading; they just return silently / log an error.
- The ui_uz texts were written by hand (please check the Uzbek wording).
