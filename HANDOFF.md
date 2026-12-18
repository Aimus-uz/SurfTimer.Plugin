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

## Verified in game (18.12, v1.4.5.7-gp.2)
- Player join: profile, `!rank`, panorama menus, HUD.
- 2 map changes with a player on the server (also through RTV).
- Reconnect for the Workshop addon download.

## v1.4.5.7-gp.3
- The false error `OnPlayerDisconnect -> playerList does NOT contain player.UserId` (client dropping before
  player_connect_full, e.g. NETWORK_DISCONNECT_LOOPSHUTDOWN for the addon download) is now a LogDebug.

## NOT verified
- Database unreachable (wrong host in database.json): server must not crash, players can join without a profile.
- Long run without crashes (watching for 2-3 days).
- Leaving 1-2 s after joining (no console errors, no open session left).
- If a retry succeeds after a partial failure, an orphan `player_sessions` row can remain (closed by the next start's stale-session cleanup).
- Console `css_*` commands typed directly (not through chat) are not blocked while loading; they just return silently / log an error.
- The ui_uz texts were written by hand (please check the Uzbek wording).

# Teleport fix - the character "drifts" after joining (v1.4.5.7-gp.4)

Symptom: after joining (a restored run on the first spawn) or after `!tele`, turning the mouse made the character / picture
"drift" until the next death (new pawn). Cause: `TeleportWithView` teleported the pawn with the saved pitch, so the
whole pawn was tilted; the levelling of the scene node afterwards didn't always reach the client.

## What changed
- `src/ST-UTILS/Extensions.cs`, `TeleportWithView`: the pawn is teleported with **(0, yaw, 0)** only - it never gets
  pitch or roll. There is no reliable server-side way to set the camera pitch without tilting the pawn, so after these
  teleports the view is **horizontal** (the saved pitch is dropped on purpose; the direction (yaw) is kept).
- `LevelPawnRotation` stays as a safety net, but only writes when the pawn is actually tilted, and if
  `SetStateChanged(m_CBodyComponent)` throws it logs a Warning once (it was swallowed silently before).
- Callers checked - all go through `TeleportWithView`: `Saveloc.ApplyPawn` (`!tele`, restored run on the first spawn
  via RunResume), `EndCommand` (`!end`), `ZoneEditor.EditorTeleport` (camera to a zone). Every other player teleport
  passes no angles (zones, `!r`/`!s`/`!b`, noclip, spectate target, velocity changes). Replay bots are unchanged.
- First spawn after the Watchdog fix: if the pawn is already alive when the Player is created
  (`FinishPlayerConnect`), it now does exactly what `OnPlayerSpawn` does - `BeginFirstSpawn` (guarded, placement is
  deferred by timers in RunResume.cs) and `ApplySelfVisibility` 0.1 s later (was immediate). Neither touches the pawn's
  rotation. Only difference left: the player may have moved for a few seconds before the placement happens.

## How to check in game
- Look far up, `!saveloc`, run away, `!tele`, move the mouse left/right: no drift (view comes out level).
- Rejoin with a saved run: after the run is restored, no drift.
- Join without dying: no drift.


# Tilted pawn after joining (v1.4.5.7-gp.5)

Symptom (checked in game on gp.4): right after joining - without dying and without commands - the character "drifts"
when turning the mouse. After `!saveloc` + `!tele` it is normal. So the tilt (pitch / roll in the pawn's own rotation) does
not come from our teleport but appears on join / spawn (map, game or another plugin - the same happened on the bhop
server with SharpTimer). The source itself is not found yet.

## What changed (`src/ST-Events/TiltedPawns.cs`)
- After the spawn of a living human (not bots - replay bots are never touched) the pawn's rotation (SceneNode
  `Rotation` and `AbsRotation`) is checked **0.5 s and 2 s after the spawn**, and 0.5 s **after the first-spawn
  placement** (map start) or **after a restored run**.
- Pitch or roll != 0 -> Warning in the log and the pawn is levelled like `!tele` does it: `Teleport` with angles
  `(0, eye yaw, 0)`, no position, no velocity.
- Only at those moments, never periodically during play (a Teleport with angles also resets the view's pitch).
- Switch: `timer_settings.json` -> `"level_tilted_pawns": true` (default on; off = no check, no fix).

## What to look for in the log (log-SurfTimer)
`Tilted pawn: <name> on <map>, found <when> - Rotation (x, y, z), AbsRotation (x, y, z), eye yaw ... - levelled to (0, yaw, 0)`
- `<when>`: `spawn +0.5s`, `spawn +2s`, `after first-spawn placement`, `after run restore` - shows when the tilt appears.
- No such line but the character still drifts -> the tilt isn't in the scene node rotation (look elsewhere, e.g. the view / eye angles).
- `Tilted pawn check failed` -> the check itself threw (CSS / gamedata change).

# Backlog
- `serverfiles/game/csgo/cfg/SurfTimer/server_settings.cfg`: `mp_roundtime_deployment` and `sv_holiday_mode` are
  obsolete (CS2 prints "Unknown command") - remove them the next time the configs are touched.
