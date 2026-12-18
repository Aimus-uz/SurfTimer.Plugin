using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Timers;
using Microsoft.Extensions.Logging;

namespace SurfTimer;

/// <summary>
/// "The character drifts" after joining: something (map, game, another plugin) leaves the pawn of a fresh spawn with
/// pitch / roll in its own rotation - turning the mouse then swings the tilted model / view until the next respawn.
/// After a spawn and after the first placement the pawn's rotation is checked; a tilted pawn is logged ("tilted pawn")
/// and levelled like !tele does it (Teleport with angles (0, yaw, 0), no position / velocity).
/// Only at those moments - never periodically: a Teleport with angles also resets the view's pitch.
/// timer_settings.json: level_tilted_pawns (default true).
/// </summary>
public partial class SurfTimer
{
	private const float TiltEpsilon = 0.01f;

	/// <summary>Checks the pawn of a human player after a delay (bots - replay bots - are never touched)</summary>
	private void ScheduleTiltCheck(CCSPlayerController controller, float delay, string when)
	{
		if (!Config.LevelTiltedPawns || controller.IsBot)
			return;

		AddTimer(delay, () => CheckTiltedPawn(controller, when), TimerFlags.STOP_ON_MAPCHANGE);
	}

	private void CheckTiltedPawn(CCSPlayerController controller, string when)
	{
		try
		{
			if (!controller.IsValid || controller.IsBot || !controller.PawnIsAlive)
				return;

			var pawn = controller.PlayerPawn.Value;
			var node = pawn?.CBodyComponent?.SceneNode;
			if (pawn == null || !pawn.IsValid || node == null)
				return;

			var rot = node.Rotation;
			var abs = node.AbsRotation;
			bool tilted = MathF.Abs(rot.X) > TiltEpsilon || MathF.Abs(rot.Z) > TiltEpsilon
				|| MathF.Abs(abs.X) > TiltEpsilon || MathF.Abs(abs.Z) > TiltEpsilon;
			if (!tilted)
				return;

			float yaw = pawn.EyeAngles.Y;
			_logger.LogWarning("[{Prefix}] Tilted pawn: {Name} on {Map}, found {When} - Rotation ({RX:0.##}, {RY:0.##}, {RZ:0.##}), " +
				"AbsRotation ({AX:0.##}, {AY:0.##}, {AZ:0.##}), eye yaw {Yaw:0.##} - levelled to (0, yaw, 0)",
				Config.PluginName, controller.PlayerName, Server.MapName, when,
				rot.X, rot.Y, rot.Z, abs.X, abs.Y, abs.Z, yaw);

			// Like !tele: only the angles - position and velocity stay as they are
			Extensions.Teleport(pawn, null, new QAngleT(0, yaw, 0), null);
		}
		catch (Exception ex)
		{
			_logger.LogWarning(ex, "[{Prefix}] Tilted pawn check failed ({When})", Config.PluginName, when);
		}
	}
}