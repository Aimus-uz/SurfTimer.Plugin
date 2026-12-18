using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace SurfTimer;

public partial class SurfTimer
{
	private readonly Dictionary<string, long> _slowWarnedAt = new();

	/// <summary>Start of a timed main-thread section - pass to WarnIfSlow when it ends</summary>
	private static long SlowStart() => Stopwatch.GetTimestamp();

	/// <summary>
	/// Diagnostics (timer_settings.json: slow_handler_warning): logs a Warning when a main-thread handler took
	/// longer than slow_handler_threshold_ms (500 by default), so the next freeze shows who caused it.
	/// A handler is reported at most once a second (OnTick would flood the log).
	/// </summary>
	private void WarnIfSlow(string handler, long startTimestamp)
	{
		if (!Config.SlowHandlerWarning)
			return;

		var elapsed = Stopwatch.GetElapsedTime(startTimestamp);
		if (elapsed.TotalMilliseconds < Config.SlowHandlerThresholdMs)
			return;

		long now = Environment.TickCount64;
		if (_slowWarnedAt.TryGetValue(handler, out long last) && now - last < 1000)
			return;
		_slowWarnedAt[handler] = now;

		_logger.LogWarning("[{Prefix}] Slow main-thread handler: {Handler} took {Elapsed} ms (threshold {Threshold} ms)",
			Config.PluginName, handler, (int)elapsed.TotalMilliseconds, Config.SlowHandlerThresholdMs);
	}
}