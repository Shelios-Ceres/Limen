using AgentIsland.Model;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// The drawer's pacing: each character's step rate, whether the loop runs on
/// vsync or a timer, when a resting loop wakes, and whether a timed frame is drawn.
public static class DrawerPacingTests
{
    private const CharacterTheme Pixel = CharacterTheme.Pixel;
    private const CharacterTheme Classic = CharacterTheme.Classic;

    public static void RunAll()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("Pixel steps busy and gazing bots at 15, calm ones at 10, a stirred calm one at 15", PixelRates),
            ("Pixel under reduced motion keeps 12 busy and 6 calm", PixelReduced),
            ("the user's ceiling caps Pixel's rates, and the offered ceilings leave them as they are", PixelCap),
            ("Classic keeps its rates: busy at the ceiling or every vsync, 60 near, 30 calm, 12 / 6 reduced", ClassicRates),
            ("Pixel's loop is timed except while a moment plays, at 30 on its tick clock", PixelLoop),
            ("Classic's loop stays on vsync at its rates, and is timed at or below 15 fps", ClassicLoop),
            ("the fallback discs pulse on the clock: their loop runs on vsync", FallbackLoop),
            ("a timed loop wakes on its fastest character's grid, for the soonest one that moves, never when all hold still", NextWake),
            ("15 and 10 fps characters restarting at random share one grid: at most 15 wakes a second", GridHoldsUnderRestarts),
            ("a timed frame is drawn only when asked, when the scene changed or an SVG differs", NeedsDraw),
        };
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"  PASS  {name}");
        }
    }

    private static void PixelRates()
    {
        Expect(DrawerPacing.StepFps(Pixel, calm: false, near: false, stirred: false, reduced: false, cap: 0), 15.0);
        Expect(DrawerPacing.StepFps(Pixel, calm: false, near: true, stirred: false, reduced: false, cap: 0), 15.0);
        Expect(DrawerPacing.StepFps(Pixel, calm: true, near: true, stirred: false, reduced: false, cap: 0), 15.0);
        Expect(DrawerPacing.StepFps(Pixel, calm: true, near: false, stirred: false, reduced: false, cap: 0), 10.0);
        Expect(DrawerPacing.StepFps(Pixel, calm: true, near: false, stirred: true, reduced: false, cap: 0), 15.0);
    }

    private static void PixelReduced()
    {
        Expect(DrawerPacing.StepFps(Pixel, calm: false, near: false, stirred: false, reduced: true, cap: 0), 12.0);
        Expect(DrawerPacing.StepFps(Pixel, calm: true, near: false, stirred: false, reduced: true, cap: 0), 6.0);
        Expect(DrawerPacing.StepFps(Pixel, calm: true, near: false, stirred: true, reduced: true, cap: 0), 6.0);
    }

    private static void PixelCap()
    {
        foreach (var cap in new[] { 0, 60, 120 })
        {
            Expect(DrawerPacing.StepFps(Pixel, calm: false, near: false, stirred: false, reduced: false, cap), 15.0);
            Expect(DrawerPacing.StepFps(Pixel, calm: true, near: false, stirred: false, reduced: false, cap), 10.0);
        }
        Expect(DrawerPacing.StepFps(Pixel, calm: false, near: false, stirred: false, reduced: false, cap: 12), 12.0);
        Expect(DrawerPacing.StepFps(Pixel, calm: true, near: false, stirred: false, reduced: false, cap: 8), 8.0);
        Expect(DrawerPacing.Loop(Pixel, busy: false, near: false, momentPlaying: true, reduced: false, cap: 24, fallback: false),
            new DrawerPacing.LoopPace(true, 24));
    }

    private static void ClassicRates()
    {
        Expect(DrawerPacing.StepFps(Classic, calm: false, near: false, stirred: false, reduced: false, cap: 0), double.PositiveInfinity);
        Expect(DrawerPacing.StepFps(Classic, calm: false, near: false, stirred: false, reduced: false, cap: 60), 60.0);
        Expect(DrawerPacing.StepFps(Classic, calm: false, near: false, stirred: false, reduced: false, cap: 120), 120.0);
        Expect(DrawerPacing.StepFps(Classic, calm: true, near: true, stirred: false, reduced: false, cap: 0), 60.0);
        Expect(DrawerPacing.StepFps(Classic, calm: true, near: false, stirred: false, reduced: false, cap: 0), 30.0);
        Expect(DrawerPacing.StepFps(Classic, calm: true, near: false, stirred: true, reduced: false, cap: 0), 30.0);
        Expect(DrawerPacing.StepFps(Classic, calm: false, near: false, stirred: false, reduced: true, cap: 0), 12.0);
        Expect(DrawerPacing.StepFps(Classic, calm: true, near: false, stirred: false, reduced: true, cap: 0), 6.0);
    }

    private static void PixelLoop()
    {
        foreach (var (busy, near) in new[] { (false, false), (true, false), (false, true), (true, true) })
        {
            Expect(DrawerPacing.Loop(Pixel, busy, near, momentPlaying: false, reduced: false, cap: 0, fallback: false), DrawerPacing.LoopPace.Timed);
            Expect(DrawerPacing.Loop(Pixel, busy, near, momentPlaying: false, reduced: true, cap: 0, fallback: false), DrawerPacing.LoopPace.Timed);
        }
        Expect(DrawerPacing.Loop(Pixel, busy: false, near: false, momentPlaying: true, reduced: false, cap: 0, fallback: false),
            new DrawerPacing.LoopPace(true, 30));
        Expect(DrawerPacing.Loop(Pixel, busy: true, near: false, momentPlaying: true, reduced: false, cap: 60, fallback: false),
            new DrawerPacing.LoopPace(true, 30));
    }

    private static void ClassicLoop()
    {
        Expect(DrawerPacing.Loop(Classic, busy: true, near: false, momentPlaying: false, reduced: false, cap: 0, fallback: false), new DrawerPacing.LoopPace(true, 0));
        Expect(DrawerPacing.Loop(Classic, busy: true, near: false, momentPlaying: false, reduced: false, cap: 60, fallback: false), new DrawerPacing.LoopPace(true, 60));
        Expect(DrawerPacing.Loop(Classic, busy: false, near: true, momentPlaying: false, reduced: false, cap: 0, fallback: false), new DrawerPacing.LoopPace(true, 60));
        Expect(DrawerPacing.Loop(Classic, busy: false, near: false, momentPlaying: false, reduced: false, cap: 0, fallback: false), new DrawerPacing.LoopPace(true, 30));
        Expect(DrawerPacing.Loop(Classic, busy: false, near: false, momentPlaying: true, reduced: false, cap: 0, fallback: false), new DrawerPacing.LoopPace(true, 0));
        Expect(DrawerPacing.Loop(Classic, busy: true, near: false, momentPlaying: false, reduced: true, cap: 0, fallback: false), DrawerPacing.LoopPace.Timed);
        Expect(DrawerPacing.Loop(Classic, busy: false, near: false, momentPlaying: false, reduced: true, cap: 0, fallback: false), DrawerPacing.LoopPace.Timed);
    }

    private static void FallbackLoop()
    {
        Expect(DrawerPacing.Loop(Pixel, busy: false, near: false, momentPlaying: false, reduced: false, cap: 0, fallback: true), new DrawerPacing.LoopPace(true, 30));
        Expect(DrawerPacing.Loop(Classic, busy: false, near: false, momentPlaying: false, reduced: false, cap: 0, fallback: true), new DrawerPacing.LoopPace(true, 30));
        Expect(DrawerPacing.Loop(Classic, busy: true, near: false, momentPlaying: false, reduced: false, cap: 0, fallback: true), new DrawerPacing.LoopPace(true, 0));
        Expect(DrawerPacing.Loop(Pixel, busy: true, near: false, momentPlaying: false, reduced: true, cap: 0, fallback: true), new DrawerPacing.LoopPace(true, 12));
    }

    private static void NextWake()
    {
        Expect(DrawerPacing.Grid(new[] { (0.1, false), (1 / 15.0, false) }), 1 / 15.0);
        Expect(DrawerPacing.Grid(new[] { (0.1, false), (1 / 15.0, true) }), 0.1);
        Expect(DrawerPacing.Grid(new[] { (0.1, true) }), double.PositiveInfinity);
        // The grid tick nearest the soonest step, after now.
        Expect(Near(DrawerPacing.NextWake(1.0, 0.1, new[] { (1.32, false), (1.5, false) }), 1.3), "nearest tick below");
        Expect(Near(DrawerPacing.NextWake(1.0, 0.1, new[] { (1.37, false), (1.5, false) }), 1.4), "nearest tick above");
        Expect(Near(DrawerPacing.NextWake(1.0, 0.1, new[] { (0.5, false) }), 1.1), "an overdue step wakes at the next tick");
        Expect(Near(DrawerPacing.NextWake(1.0, 0.1, new[] { (3.0, false), (1.5, true) }), 3.0), "a bot holding still is not waited for");
        Expect(DrawerPacing.NextWake(1.0, 0.1, new[] { (3.0, true), (1.5, true) }), double.PositiveInfinity);
        Expect(DrawerPacing.NextWake(1.0, double.PositiveInfinity, Array.Empty<(double, bool)>()), double.PositiveInfinity);
    }

    private static bool Near(double a, double b) => Math.Abs(a - b) < 1e-9;

    /// Characters on 15 and 10 fps whose schedules restart at random moments
    /// (new states, fidgets, pokes) still share one grid: never more wakes a
    /// second than the fastest rate, beyond the restarts' own frames, and each
    /// keeps its own rate.
    private static void GridHoldsUnderRestarts()
    {
        var random = new Random(7);
        var rates = new[] { 15.0, 15.0, 15.0, 10.0, 10.0, 10.0, 10.0 };
        var next = rates.Select(_ => random.NextDouble() * 0.2).ToArray();
        var steps = new int[rates.Length];
        const double seconds = 120;
        var now = 0.0;
        var grid = DrawerPacing.Grid(rates.Select(r => (1 / r, false)));
        var wakes = 0;
        var empty = 0;
        var restarts = 0;
        var restartAt = 0.7;
        while (now < seconds)
        {
            wakes++;
            var slack = DrawerPacing.Slack(timed: true, grid);
            var stepped = false;
            for (var i = 0; i < rates.Length; i++)
            {
                if (!DrawerPacing.IsDue(now, next[i], slack)) continue;
                steps[i]++;
                stepped = true;
                next[i] = DrawerPacing.Advance(now, next[i], 1 / rates[i]);
            }
            // Every wake is for someone: the slack reaches the grid tick each one was woken for.
            if (!stepped) empty++;
            var wake = DrawerPacing.NextWake(now, grid, next.Select(n => (n, false)));
            if (restartAt < wake)
            {
                // An event: a frame at once, and a schedule starting over.
                now = restartAt;
                next[random.Next(rates.Length)] = 0;
                restarts++;
                restartAt += 0.3 + random.NextDouble() * 2;
                continue;
            }
            now = wake;
        }
        Expect(empty == 0, $"{empty} of {wakes} wakes stepped nobody");
        var perSecond = (wakes - restarts) / seconds;
        Expect(perSecond <= 15.05, $"grid wakes {perSecond:F2}/s, above 15");
        for (var i = 0; i < rates.Length; i++)
        {
            var rate = steps[i] / seconds;
            Expect(rate >= rates[i] * 0.97 && rate <= rates[i] * 1.12, $"bot {i} at {rates[i]} fps stepped {rate:F2}/s");
        }
    }

    private static void NeedsDraw()
    {
        var a = "<svg>a</svg>";
        // A new string with the same text, as the engine hands back each tick.
        var same = new string(a.AsSpan());
        Expect(!DrawerPacing.NeedsDraw(false, false, new (string?, string?)[] { (same, a), (null, null) }), "an unchanged frame is not drawn");
        Expect(DrawerPacing.NeedsDraw(false, false, new (string?, string?)[] { (a, a), ("<svg>b</svg>", a) }), "one changed bot draws the frame");
        Expect(DrawerPacing.NeedsDraw(false, false, new (string?, string?)[] { (a, null) }), "a first SVG over the fallback disc is drawn");
        Expect(DrawerPacing.NeedsDraw(false, false, new (string?, string?)[] { (null, a) }), "a bot back to the fallback disc is drawn");
        Expect(DrawerPacing.NeedsDraw(true, false, new (string?, string?)[] { (a, a) }), "a forced frame is drawn");
        Expect(DrawerPacing.NeedsDraw(false, true, new (string?, string?)[] { (a, a) }), "a changed scene is drawn");
        Expect(!DrawerPacing.NeedsDraw(false, false, Array.Empty<(string?, string?)>()), "an empty drawer draws nothing");
    }
}
