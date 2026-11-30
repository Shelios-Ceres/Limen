using System.Diagnostics;

namespace AgentIsland.WinUI.Drawer;

// AGENTISLAND_DEBUG_DRAWER_STATS: game-loop rate and process CPU for verifying the pacing.
internal sealed partial class DrawerWindow
{
    /// AGENTISLAND_DEBUG_DRAWER_STATS: game-loop rate and process CPU, once a
    /// second, for verifying the pacing: vsync ticks (each one presents),
    /// timed frames and the ones of them drawn, the draws (Presents) in all,
    /// the engine's Tick calls and the characters stepped.
    private sealed class DrawerStats(string path)
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Process _process = Process.GetCurrentProcess();
        private TimeSpan _cpu = Process.GetCurrentProcess().TotalProcessorTime;
        private double _windowStart;
        private int _vsync;
        private int _timed;
        private int _timedDrawn;
        private int _draws;
        private int _ticks;
        private int _steps;
        private double _updateMs;
        private double _drawMs;

        public void Drew(double ms)
        {
            _draws++;
            _drawMs += ms;
        }

        public void Ticked() => _ticks++;

        public void Frame(bool timed, int steps, bool ticked, bool drawn, double updateMs)
        {
            if (timed) _timed++;
            else _vsync++;
            if (drawn) _timedDrawn++;
            _steps += steps;
            _updateMs += updateMs;
            var now = _clock.Elapsed.TotalSeconds;
            if (now - _windowStart < 1) return;
            _process.Refresh();
            var cpu = _process.TotalProcessorTime;
            var span = now - _windowStart;
            var frames = Math.Max(1, _vsync + _timed);
            try
            {
                File.AppendAllText(path,
                    $"{now:F1}s vsync={_vsync / span:F0}/s timed={_timed / span:F0}/s timedDrawn={_timedDrawn / span:F0}/s draws={_draws / span:F0}/s ticks={_ticks / span:F0}/s steps={_steps / span:F0}/s update={_updateMs / frames:F2}ms draw={_drawMs / Math.Max(1, _draws):F2}ms cpu={(cpu - _cpu).TotalSeconds / span * 100:F1}%core{Environment.NewLine}");
            }
            catch (IOException)
            {
            }
            _vsync = _timed = _timedDrawn = _draws = _ticks = _steps = 0;
            _updateMs = _drawMs = 0;
            _windowStart = now;
            _cpu = cpu;
        }
    }
}
