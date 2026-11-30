namespace AgentIsland.Model;

/// How fast the drawer's characters step and how its game loop runs.
///
/// The loop runs on vsync (Win2D's CanvasAnimatedControl, a Present every
/// tick) only while a drawer moment plays or Classic animates smoothly.
/// Otherwise the control rests and a timer steps the characters when the next
/// one is due; a frame is drawn and presented only when it differs from the
/// one on screen, and with nothing due at all the loop does not run.
///
/// A timed loop wakes on one grid, its period the fastest moving character's
/// step interval, anchored to the drawer's clock. Each character steps on the
/// grid tick nearest its own schedule, so characters on different rates, or
/// whose schedules restarted at odd moments (a new state, a fidget, a poke),
/// share wakes: never more of them a second than the fastest rate.
///
/// Pixel bots move a whole cell at a time and their props step at 6-10 fps
/// in the engine, so busy and gazing bots step at 15 fps. Calm ones breathe
/// at 10: a blink lasts 0.17 s of the bot's clock (about 0.15 s at the
/// fastest tempo), which 6 fps could miss. A calm bot that just changed state,
/// fidgeted, was poked or hopped steps at 15 for a moment (its blend and hop).
public static class DrawerPacing
{
    public const double PixelActiveFps = 15;
    public const double PixelGazeFps = 15;
    public const double PixelCalmFps = 10;
    public const double PixelStirFps = 15;
    /// Pixel's drawer moments are written on a 30-tick clock (Motion.TickMs).
    public const double PixelMomentFps = 30;
    /// How long a calm bot keeps the stir rate after a gesture or a new state.
    public const double StirSeconds = 1.5;
    /// At or below this a timer steps the loop and only changed frames are drawn.
    public const double TimedCeiling = 15;
    /// On vsync, callbacks landing a few ms early still step their characters.
    public const double VsyncSlack = 0.004;

    /// How the loop runs: on vsync at Fps (0 follows the display), or timed.
    public readonly record struct LoopPace(bool Vsync, int Fps)
    {
        public static readonly LoopPace Timed = new(false, 0);
    }

    /// The user's ceiling (0 follows the display) applied to a rate.
    public static double Capped(double fps, int cap) => cap > 0 ? Math.Min(fps, cap) : fps;

    /// The rate busy characters step at: Pixel's 15, Classic's ceiling (every
    /// vsync when it follows the display), 12 under reduced motion.
    public static double ActiveFps(CharacterTheme theme, int cap, bool reduced) =>
        reduced ? 12
        : theme == CharacterTheme.Pixel ? Capped(PixelActiveFps, cap)
        : cap == 0 ? double.PositiveInfinity : cap;

    /// One character's step rate. Classic keeps its rates: 60 while its eyes
    /// follow a nearby pointer, 30 when calm, 12 / 6 under reduced motion.
    public static double StepFps(CharacterTheme theme, bool calm, bool near, bool stirred, bool reduced, int cap)
    {
        if (!calm) return ActiveFps(theme, cap, reduced);
        if (theme != CharacterTheme.Pixel) return near ? (reduced ? 12 : 60) : reduced ? 6 : 30;
        if (near) return reduced ? 12 : Capped(PixelGazeFps, cap);
        if (reduced) return 6;
        return Capped(stirred ? PixelStirFps : PixelCalmFps, cap);
    }

    /// How the loop runs this frame. A moment still on its way to its last
    /// frame, and the fallback discs (which pulse on the clock), run on vsync;
    /// Classic keeps its vsync rates above TimedCeiling; everything else is timed.
    public static LoopPace Loop(CharacterTheme theme, bool busy, bool near, bool momentPlaying, bool reduced, int cap, bool fallback)
    {
        var pixel = theme == CharacterTheme.Pixel;
        if (momentPlaying) return new LoopPace(true, pixel ? (int)Capped(PixelMomentFps, cap) : cap);
        if (fallback) return new LoopPace(true, busy ? (reduced ? 12 : pixel ? (int)Capped(30, cap) : cap) : reduced ? 6 : 30);
        if (pixel) return LoopPace.Timed;
        var fps = busy ? (reduced ? 12 : cap) : near ? 60 : reduced ? 6 : 30;
        return fps != 0 && fps <= TimedCeiling ? LoopPace.Timed : new LoopPace(true, fps);
    }

    /// A timed loop's grid: the step interval of its fastest shown character
    /// that moves, or +inf when every one holds still.
    public static double Grid(IEnumerable<(double Interval, bool Still)> shown)
    {
        var grid = double.PositiveInfinity;
        foreach (var (interval, still) in shown)
        {
            if (!still && interval > 0 && interval < grid) grid = interval;
        }
        return grid;
    }

    /// How early a frame steps a character: half a grid on a timed loop, so
    /// each one lands on the grid tick nearest its schedule; a few ms on vsync.
    public static double Slack(bool timed, double grid) =>
        timed && double.IsFinite(grid) ? grid / 2 + 0.001 : VsyncSlack;

    public static bool IsDue(double now, double nextStep, double slack) => now >= nextStep - slack;

    /// A character's next step after one now: one interval on from its
    /// schedule, which keeps its rate when it steps a little early or late;
    /// one interval from now after a longer gap (the loop resting).
    public static double Advance(double now, double nextStep, double interval) =>
        now - nextStep > interval ? now + interval : nextStep + interval;

    /// When a timed loop wakes next: the grid tick nearest the soonest step of
    /// a shown character that moves (and after now), or never (+inf) when
    /// every one holds still.
    public static double NextWake(double now, double grid, IEnumerable<(double NextStep, bool Still)> shown)
    {
        var soonest = double.PositiveInfinity;
        foreach (var (nextStep, still) in shown)
        {
            if (!still && nextStep < soonest) soonest = nextStep;
        }
        if (double.IsPositiveInfinity(soonest) || !double.IsFinite(grid)) return double.PositiveInfinity;
        var tick = Math.Ceiling((soonest - grid / 2) / grid - 1e-9);
        var after = Math.Floor(now / grid + 1e-9) + 1;
        return Math.Max(tick, after) * grid;
    }

    /// Whether a timed frame has to be drawn: something asked for it (a new
    /// layout, the window shown again, a moment ended), the scene, pose or
    /// device changed, or a shown character's SVG differs from the one drawn.
    public static bool NeedsDraw(bool forced, bool sceneChanged, IEnumerable<(string? Svg, string? Drawn)> shown)
    {
        if (forced || sceneChanged) return true;
        foreach (var (svg, drawn) in shown)
        {
            if (!string.Equals(svg, drawn, StringComparison.Ordinal)) return true;
        }
        return false;
    }
}
