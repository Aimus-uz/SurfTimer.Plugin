using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Utils;
using MaxMind.GeoIP2;
using Microsoft.Extensions.Logging;

namespace SurfTimer;

public partial class SurfTimer
{
	private bool _customHudRecreatePending;

	// The last player left a hibernating server - the next one to connect reloads the map (OnClientConnect)
	private bool _reloadMapOnConnect;

	[GameEventHandler]
	public HookResult OnPlayerSpawn(EventPlayerSpawn @event, GameEventInfo info)
	{
		var controller = @event.Userid;
		if (controller == null || !controller.IsValid)
			return HookResult.Continue;

		if (!controller.IsBot)
		{
			// First spawn on this map: the saved run is restored, else the map start (RunResume.cs) - right away, so the
			// spawn point's start zone doesn't count until the player is placed
			if (playerList.TryGetValue(controller.UserId ?? 0, out var firstSpawn))
				BeginFirstSpawn(firstSpawn);

			// A pawn the spawn left tilted (pitch / roll) - logged and levelled (TiltedPawns.cs)
			ScheduleTiltCheck(controller, 0.5f, "spawn +0.5s");
			ScheduleTiltCheck(controller, 2f, "spawn +2s");

			// Re-apply the hide-legs option on every spawn - the game resets the pawn's render state.
			// Slight delay so the spawn has finished setting up the model/weapons first.
			AddTimer(0.1f, () =>
			{
				if (controller.IsValid && playerList.TryGetValue(controller.UserId ?? 0, out var spawnedPlayer))
					spawnedPlayer.ApplySelfVisibility();
			});
			return HookResult.Continue;
		}

		// No map during a map change / the replay nav reload
		if (CurrentMap == null)
			return HookResult.Continue;

		// A replay bot respawned (round restart) - playback puts it back in place, the spawn loadout goes
		if (CurrentMap.ReplayManager.IsControllerConnectedToReplayPlayer(controller))
		{
			AddTimer(0.1f, () =>
			{
				if (controller.IsValid && controller.PawnIsAlive)
					controller.RemoveWeapons();
			});
			return HookResult.Continue;
		}

		_logger.LogTrace("OnPlayerSpawn -> Player {Name} spawned.",
			controller.PlayerName
		);

		// Claim this newly-spawned bot for whichever pool slot is awaiting one
		foreach (var slot in CurrentMap.ReplayManager.Pool)
		{
			if (slot.Controller != null)
				continue;

			// The permanent map bot loops forever, requested ones play Config.ReplayRepeatCount times
			int repeat = slot.IsPermanent ? -1 : Config.ReplayRepeatCount;
			slot.SetController(controller, repeat);
			slot.LoadReplayData(repeat);
			slot.LastWatchedAt = DateTime.UtcNow; // Grace period for the requester to start watching

			// CS2 kicks bots without a pending spectator team when another player joins (cs2kz-metamod).
			// After SwitchTeam, which sets the pending team to its own team
			controller.SwitchTeam(CsTeam.Terrorist);
			controller.PendingTeamNum = 1;

			AddTimer(1.5f, () =>
			{
				if (slot.Controller == null || !slot.Controller.IsValid)
					return;

				slot.Controller.RemoveWeapons();
				slot.Start();
				slot.FormatBotName();
			});

			// Auto-spectate whoever requested this replay, if they're still around
			_logger.LogDebug("[{ClassName}] OnPlayerSpawn -> PendingSpectatorUserId = {PendingSpectatorUserId} for bot {BotName}",
				nameof(SurfTimer), slot.PendingSpectatorUserId, controller.PlayerName
			);
			if (slot.PendingSpectatorUserId.HasValue)
			{
				bool found = playerList.TryGetValue(slot.PendingSpectatorUserId.Value, out var requester);
				_logger.LogDebug("[{ClassName}] OnPlayerSpawn -> Auto-spectate lookup: found={Found} controllerValid={Valid}",
					nameof(SurfTimer), found, found && requester!.Controller.IsValid
				);

				if (found && requester!.Controller.IsValid)
					SpectateTarget(requester.Controller, controller);

				slot.PendingSpectatorUserId = null;
			}

			return HookResult.Continue;
		}

		return HookResult.Continue;
	}

	/// <summary>
	/// Joining T/CT mid-round doesn't spawn you (mp_respawn_on_death_* only fires on death, and
	/// round win conditions are ignored so no restart happens) - so respawn ourselves: humans
	/// rejoining from Spectator (M menu / jointeam), and freshly added bots a replay slot is
	/// waiting on (they're claimed in OnPlayerSpawn, which never fires if they stay dead).
	/// </summary>
	[GameEventHandler]
	public HookResult OnPlayerTeam(EventPlayerTeam @event, GameEventInfo info)
	{
		var controller = @event.Userid;
		if (controller == null || !controller.IsValid || @event.Disconnect)
			return HookResult.Continue;

		// Spectator and back (RunResume.cs): where they were is remembered, and coming back puts them there
		if (!controller.IsBot && playerList.TryGetValue(controller.UserId ?? 0, out var teamPlayer))
		{
			if (@event.Team == (int)CsTeam.Spectator)
				RememberSpecReturn(teamPlayer);
			else if ((@event.Team == (int)CsTeam.Terrorist || @event.Team == (int)CsTeam.CounterTerrorist)
				&& (@event.Oldteam == (int)CsTeam.Spectator || @event.Oldteam == (int)CsTeam.None))
				BeginReturnFromSpectator(teamPlayer);
		}

		if (@event.Team != (int)CsTeam.Terrorist && @event.Team != (int)CsTeam.CounterTerrorist)
			return HookResult.Continue;

		if (controller.IsBot)
		{
			_logger.LogDebug("[{ClassName}] OnPlayerTeam -> Bot {BotName} joined team {Team}",
				nameof(SurfTimer), controller.PlayerName, @event.Team
			);

			if (CurrentMap == null)
				return HookResult.Continue; // Map change - no replay slots

			bool slotAwaitingBot = CurrentMap.ReplayManager.Pool.Any(s => s.Controller == null);
			if (!slotAwaitingBot || CurrentMap.ReplayManager.IsControllerConnectedToReplayPlayer(controller))
				return HookResult.Continue;
		}

		AddTimer(0.1f, () =>
		{
			if (!controller.IsValid || controller.PawnIsAlive)
				return;

			if (controller.Team != CsTeam.Terrorist && controller.Team != CsTeam.CounterTerrorist)
				return;

			controller.Respawn();
		});

		return HookResult.Continue;
	}

	// Players whose profile is being read from the database (UserId -> token). They aren't in playerList yet.
	private readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> _profileLoading = new();
	private int _profileLoadToken;
	private const int ProfileLoadAttempts = 3;
	private const int ProfileLoadRetrySeconds = 5;

	private DatabaseReader? _geoIp;

	/// <summary>The GeoIP database is opened once at plugin load and reused (a missing file only costs the country)</summary>
	private void OpenGeoIp()
	{
		try
		{
			_geoIp = new DatabaseReader(Config.PluginPath + "data/GeoIP/GeoLite2-Country.mmdb");
		}
		catch (Exception ex)
		{
			_geoIp = null;
			_logger.LogWarning(ex, "[{Prefix}] GeoIP database couldn't be opened - countries stay unknown", Config.PluginName);
		}
	}

	private string LookupCountry(string? ipAddress)
	{
		if (string.IsNullOrEmpty(ipAddress))
			return "XX";
		if (Extensions.IsPrivateIP(ipAddress))
			return "LL"; // Local network

		try
		{
			return _geoIp != null && _geoIp.TryCountry(ipAddress, out var response) && response != null
				? response.Country.IsoCode ?? "XX"
				: "XX";
		}
		catch (Exception ex)
		{
			_logger.LogDebug(ex, "[{Prefix}] GeoIP lookup failed", Config.PluginName);
			return "XX";
		}
	}

	[GameEventHandler]
	public HookResult OnPlayerConnectFull(EventPlayerConnectFull @event, GameEventInfo info)
	{
		long started = SlowStart();
		try
		{
			BeginPlayerConnect(@event.Userid);
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "[{Prefix}] OnPlayerConnectFull failed", Config.PluginName);
		}
		finally
		{
			WarnIfSlow(nameof(OnPlayerConnectFull), started);
		}
		return HookResult.Continue;
	}

	/// <summary>
	/// Main thread: reads what's needed from the controller, then the profile is loaded in the background. The
	/// Player is created (FinishPlayerConnect) when it's there - until then the player isn't in playerList.
	/// </summary>
	private void BeginPlayerConnect(CCSPlayerController? controller)
	{
		// Bots have no profile (they never need one)
		if (controller == null || !controller.IsValid || controller.IsBot)
			return;

		if (DB == null)
		{
			_logger.LogCritical("OnPlayerConnect -> DB object is null, this shouldn't happen.");
			return;
		}

		int userId = controller.UserId ?? 0;
		ulong steamId = controller.SteamID;
		string name = controller.PlayerName;
		string country = LookupCountry(controller.IpAddress?.Split(':')[0]);
		int? mapId = CurrentMap != null && CurrentMap.ID > 0 ? CurrentMap.ID : null;
		int token = Interlocked.Increment(ref _profileLoadToken);
		_profileLoading[userId] = token;

		_ = LoadProfileAsync(controller, userId, token, steamId, name, country, mapId);
	}

	private async Task LoadProfileAsync(CCSPlayerController controller, int userId, int token, ulong steamId, string name, string country, int? mapId)
	{
		PlayerProfile? profile = null;
		try
		{
			for (int attempt = 1; ; attempt++)
			{
				try
				{
					profile = await Task.Run(() => PlayerProfile.CreateAsync(steamId, name, country, mapId));
					break;
				}
				catch (Exception ex) when (attempt < ProfileLoadAttempts)
				{
					_logger.LogWarning("[{Prefix}] Loading the profile of {Name} failed (attempt {Attempt}/{Max}): {Error}",
						Config.PluginName, name, attempt, ProfileLoadAttempts, ex.Message);
					await Task.Delay(TimeSpan.FromSeconds(ProfileLoadRetrySeconds));
					if (!IsProfileLoading(userId, token))
						return; // Left meanwhile - nothing was opened (the failed attempts opened no session we know of)
				}
			}
		}
		catch (Exception ex)
		{
			_logger.LogError(ex, "[{Prefix}] Loading the profile of {Name} ({SteamId}) failed - no profile for this connection (is the database reachable?)",
				Config.PluginName, name, steamId);
		}

		Server.NextFrame(() =>
		{
			try
			{
				FinishPlayerConnect(controller, userId, token, steamId, name, profile, 0);
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "[{Prefix}] Finishing the connect of {Name} failed", Config.PluginName, name);
				ReleaseProfileLoading(userId, token);
			}
		});
	}

	private bool IsProfileLoading(int userId, int token) => _profileLoading.TryGetValue(userId, out int current) && current == token;

	private void ReleaseProfileLoading(int userId, int token) =>
		((ICollection<KeyValuePair<int, int>>)_profileLoading).Remove(new KeyValuePair<int, int>(userId, token));

	/// <summary>The player left (or the map changed) before the profile arrived - its session is closed again</summary>
	private void CloseOrphanSession(PlayerProfile? profile)
	{
		if (profile == null || profile.SessionId <= 0)
			return;

		long sessionId = profile.SessionId;
		profile.SessionId = 0;
		_ = Task.Run(async () =>
		{
			try
			{
				await PlayerRepository.CloseSessionAsync(sessionId);
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "[{Prefix}] Closing session {Session} failed", Config.PluginName, sessionId);
			}
		});
	}

	/// <summary>Main thread: the profile is there - creates the Player if the player is still on the server</summary>
	private void FinishPlayerConnect(CCSPlayerController controller, int userId, int token, ulong steamId, string name, PlayerProfile? profile, int attempt)
	{
		long started = SlowStart();

		// Still the same connection? (left, map changed, or the slot got another player)
		if (!IsProfileLoading(userId, token) || !controller.IsValid || controller.UserId != userId || controller.SteamID != steamId)
		{
			ReleaseProfileLoading(userId, token);
			CloseOrphanSession(profile);
			return;
		}

		if (profile == null)
		{
			ReleaseProfileLoading(userId, token);
			controller.PrintToChat($"{Config.PluginPrefix} {UiText.Tr("Your profile could not be loaded - the timer is unavailable. Rejoin later.")}");
			return;
		}

		// The Player needs the map (its zones / courses) and the pawn's movement services - wait for them briefly
		var movementServices = controller.PlayerPawn.Value?.MovementServices;
		if (CurrentMap == null || movementServices == null)
		{
			if (attempt >= 120)
			{
				_logger.LogWarning("[{Prefix}] {Name}: no map / pawn after 2 minutes - the connect is dropped", Config.PluginName, name);
				ReleaseProfileLoading(userId, token);
				CloseOrphanSession(profile);
				return;
			}
			AddTimer(1f, () =>
			{
				try
				{
					FinishPlayerConnect(controller, userId, token, steamId, name, profile, attempt + 1);
				}
				catch (Exception ex)
				{
					_logger.LogError(ex, "[{Prefix}] Finishing the connect of {Name} failed", Config.PluginName, name);
					ReleaseProfileLoading(userId, token);
				}
			});
			return;
		}

		ReleaseProfileLoading(userId, token);
		var movement = new CCSPlayer_MovementServices(movementServices.Handle);

		// Options (legs, hiding, chat, HUD) come from the profile's stored settings
		var p = new Player(controller, movement, profile);

		// No lock - we use thread-safe method AddOrUpdate
		playerList.AddOrUpdate(userId, p, (_, _) => p);

		// First player on this map: the game mode config may have run after our map start apply
		if (!_serverSettingsAppliedForPlayers)
		{
			_serverSettingsAppliedForPlayers = true;
			ApplyServerSettings("first player joined");
		}

		// CS2 can drop custom HUD texts for existing players when someone joins - resend everyone's
		CustomHud.ResendAll();

		// The joining client only shows the HUD if the entity spawns while it's in game - re-create it
		// once its HUD has loaded (debounced, so several joins at once re-create it only once)
		if (Config.CustomHudEnabled && !_customHudRecreatePending)
		{
			_customHudRecreatePending = true;
			AddTimer(1.0f, () =>
			{
				_customHudRecreatePending = false;
				CustomHud.Recreate();
			});
		}

		// PBs and the saved run of this map (background) - or when the map is ready (LoadMapAsync)
		StartMapDataLoad(p);

		// Already spawned before the profile arrived: placed now
		// Same as OnPlayerSpawn: placement (deferred, RunResume.cs), and the hide-legs option a moment later
		if (controller.PawnIsAlive)
		{
			BeginFirstSpawn(p);
			AddTimer(0.1f, () =>
			{
				if (controller.IsValid && playerList.TryGetValue(userId, out var spawned) && ReferenceEquals(spawned, p))
					spawned.ApplySelfVisibility();
			});
		}

		// Print join messages
		ChatAnnounce.Send(ChatAnnounce.Kind.Connect, null, $"{Config.PluginPrefix} {LocalizationService.LocalizerNonNull["player_connected",
			name, profile.Country]}");
		_logger.LogTrace("[{Prefix}] {PlayerName} has connected from {Country}.", Config.PluginName, name, profile.Country);

		WarnIfSlow("OnPlayerConnectFull (finish)", started);
	}

	/// <summary>
	/// The player's PBs on this map and their saved run, read in the background - once, as soon as the map
	/// (its id) is known. The saved run is restored on the first spawn (RunResume.cs).
	/// </summary>
	private void StartMapDataLoad(Player p)
	{
		var map = CurrentMap;
		if (p.MapDataRequested || map == null || map.ID <= 0)
			return;
		p.MapDataRequested = true;

		_ = Task.Run(async () =>
		{
			try
			{
				await p.Stats.LoadPlayerMapTimesData(p);
			}
			catch (Exception ex)
			{
				_logger.LogError(ex, "[{Prefix}] Loading the PBs of {Name} failed", Config.PluginName, p.Profile.Name);
			}
		});

		PlayerStateService.BeginLoad(p);
	}
	[GameEventHandler] // Player Disconnect Event
	public HookResult OnPlayerDisconnect(EventPlayerDisconnect @event, GameEventInfo info)
	{
		var player = @event.Userid;

		if (player == null)
		{
			_logger.LogError("OnPlayerDisconnect -> 'player' is NULL ({IsNull})",
				player == null
			);
			return HookResult.Continue;
		}

		// Left before the profile arrived: the loader notices and closes the session it opened
		bool wasLoading = _profileLoading.TryRemove(player.UserId ?? 0, out _);

		// No map during a map change (players are disconnected after the old map is cleaned up)
		var pool = CurrentMap?.ReplayManager.Pool;
		for (int i = (pool?.Count ?? 0) - 1; i >= 0; i--)
		{
			if (pool![i].Controller != null && pool[i].Controller!.Equals(player))
			{
				pool[i].Reset();
				pool.RemoveAt(i);
			}
		}

		if (player.IsBot || !player.IsValid)
		{
			if (player.IsBot)
			{
				// Reason is the engine's disconnect reason code - a kick right after "Bot connected" means
				// something removed it (e.g. a map script)
				_logger.LogDebug("[{ClassName}] Bot disconnected: {Name} (reason {Reason})",
					nameof(SurfTimer), @event.Name, @event.Reason);
			}
			return HookResult.Continue;
		}
		else
		{
			if (DB == null)
			{
				_logger.LogCritical("OnPlayerDisconnect -> DB object is null, this shouldnt happen.");
				Exception ex = new("CS2 Surf ERROR >> OnPlayerDisconnect -> DB object is null, this shouldnt happen.");
				throw ex;
			}

			if (!playerList.ContainsKey(player.UserId ?? 0))
			{
				// Normal: a client dropping before player_connect_full (addon download, NETWORK_DISCONNECT_LOOPSHUTDOWN)
				if (!wasLoading)
				_logger.LogDebug("OnPlayerDisconnect -> playerList does not contain player.UserId (left before connect finished). Player: {PlayerName} ({UserId})",
					player.PlayerName, player.UserId
				);
			}
			else
			{
				int userId = player.UserId ?? 0;
				ChatPrompt.Forget(userId);
				ForgetChatSpam(userId);

				// Their replay bot stays until nobody watches it (OnTick upkeep)
				foreach (var slot in CurrentMap?.ReplayManager.Pool ?? [])
				{
					if (slot.RequesterUserId == userId)
						slot.RequesterUserId = null;
				}

				if (playerList.TryGetValue(userId, out var playerData))
				{
					// Release cursor mode, or whoever gets this slot next could start with it
					playerData.HUD.CloseMenu();
					playerData.ReplayRecorder.FlushPendingTrims(); // Saves of a just finished run keep their replay
					PlayerStateService.SaveFinal(playerData, "disconnect"); // The running run, to resume (any server)
					StatsService.Flush(playerData, final: true); // Also closes the session
					playerList.TryRemove(userId, out _);

					// Only players who were in count - clients dropping mid-connect (addon downloads) don't
					_reloadMapOnConnect = !playerList.Values.Any(p => p.Controller.IsValid && !p.Controller.IsBot)
						&& ConVar.Find("sv_hibernate_when_empty")?.GetPrimitiveValue<bool>() == true;
				}
			}
			return HookResult.Continue;
		}
	}

	/// <summary>
	/// Hibernation removes the replay bots and they don't come back - so the first player connecting to
	/// the emptied server reloads the map, and joins it fresh like after a map change.
	/// </summary>
	private void OnClientConnect(int playerSlot, string name, string ipAddress)
	{
		if (!_reloadMapOnConnect)
			return;

		_reloadMapOnConnect = false;
		_logger.LogInformation("[{Prefix}] First player ({Name}) after hibernation - reloading {Map}",
			Config.PluginName, name, Server.MapName);
		Server.NextFrame(() => ChangeLevelTo(Server.MapName));
	}
}
