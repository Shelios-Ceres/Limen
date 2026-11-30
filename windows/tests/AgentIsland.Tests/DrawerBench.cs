using System.Diagnostics;
using AgentIsland.Model;
using AgentIsland.WinUI.Drawer;

namespace AgentIsland.Tests;

/// `AgentIsland.Tests.exe drawerbench [seconds]`: the drawer's loop before and
/// after its pacing change, simulated on an exact clock against the shipped
/// engines in V8 — a diagnostic, not a test. Every character of the drawer is
/// shown and the pointer stays away. "events" pokes a random character every
/// 0.3-2.3 s, as phase changes, fidgets, clicks and bubbles' hops do: each
/// restarts its schedule and is a frame of its own, as a wake is.
///
/// Before: the loop ticks at 30 fps, every character steps every tick, and
/// every tick presents. After: each character steps at DrawerPacing's rate on
/// the timed loop's grid, and only a changed frame presents. Classic keeps its
/// vsync loop; its row shows how many of its 30 calm frames a second change.
/// Counted per simulated second: loop frames, engine Tick calls, presents,
/// frames that differ from the last presented one, and the wall time in Tick.
public static class DrawerBench
{
    private sealed class Bot
    {
        public string State = "idle";
        public string? Svg;
        public double NextStep;
        public double LastStep;
        public double Interval = 0.1;
        public double StirUntil = DrawerPacing.StirSeconds;
    }

    private sealed record Result(double Frames, double Ticks, double Presents, double Changed, double TickMs);

    public static int Run(double seconds)
    {
        Console.WriteLine($"{DisplayProviders.All.Length} characters shown, {seconds:F0} s simulated, pointer away, no fidgets beyond the events");
        Console.WriteLine();
        Console.WriteLine("| set | scenario | policy | loop frames/s | V8 Tick/s | Present/s | frames that changed/s | Tick ms per s |");
        Console.WriteLine("|---|---|---|---|---|---|---|---|");
        var scenarios = new (string Name, int Busy, bool Events)[]
        {
            ("idle", 0, false),
            ("one busy (writing)", 1, false),
            ("three busy, events", 3, true),
        };
        foreach (var (name, busy, events) in scenarios)
        {
            foreach (var old in new[] { true, false })
            {
                Print(CharacterTheme.Pixel, name, old, Simulate(CharacterTheme.Pixel, old, busy, events, seconds));
            }
        }
        Print(CharacterTheme.Classic, "idle", old: true, Simulate(CharacterTheme.Classic, old: true, 0, false, seconds));
        return 0;
    }

    private static void Print(CharacterTheme theme, string name, bool old, Result r) =>
        Console.WriteLine($"| {theme} | {name} | {(theme == CharacterTheme.Classic ? "before = after (vsync 30)" : old ? "before (5a75a99)" : "after")} | {r.Frames:F1} | {r.Ticks:F1} | {r.Presents:F1} | {r.Changed:F1} | {r.TickMs:F1} |");

    private static Result Simulate(CharacterTheme theme, bool old, int busy, bool events, double seconds)
    {
        using var engine = V8CharacterEngine.Create(theme, CharacterHostTests.EngineDirectory());
        var providers = DisplayProviders.All;
        var bots = new List<Bot>();
        for (var i = 0; i < providers.Length; i++)
        {
            var provider = providers[i];
            engine.AddBot(provider, DrawerLooks.TempoOf(provider), 1000 + i * 7919, LookCatalog.Of(theme, provider).Id);
            var bot = new Bot();
            if (i < busy) bot.State = "writing";
            engine.SetState(i, bot.State, -1);
            bots.Add(bot);
        }
        var random = new Random(11);
        var eventAt = events ? 0.3 + random.NextDouble() * 2 : double.PositiveInfinity;
        var drawn = new string?[bots.Count];
        int frames = 0, ticks = 0, presents = 0, changed = 0;
        var tickTime = 0.0;
        var dts = new double[bots.Count];
        var grid = 0.1;
        var now = 0.0;
        while (now < seconds)
        {
            frames++;
            Array.Fill(dts, double.NaN);
            var any = false;
            var slack = DrawerPacing.Slack(timed: !old, grid);
            for (var i = 0; i < bots.Count; i++)
            {
                var bot = bots[i];
                if (!DrawerPacing.IsDue(now, bot.NextStep, slack)) continue;
                var calm = DrawerLooks.IsCalm(bot.State, theme);
                var fps = old ? 30 : DrawerPacing.StepFps(theme, calm, near: false, stirred: now < bot.StirUntil, reduced: false, cap: 60);
                var interval = bot.Interval = 1.0 / fps;
                dts[i] = Math.Min(now - bot.LastStep, Math.Max(0.1, 1.5 * interval));
                any = true;
                bot.LastStep = now;
                bot.NextStep = DrawerPacing.Advance(now, bot.NextStep, interval);
            }
            if (any)
            {
                var started = Stopwatch.GetTimestamp();
                var result = engine.Tick(dts, 44);
                tickTime += Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                ticks++;
                for (var i = 0; i < bots.Count; i++)
                {
                    if (result[i] is not var (state, svg)) continue;
                    bots[i].State = state;
                    bots[i].Svg = svg;
                }
            }
            var differs = DrawerPacing.NeedsDraw(false, false, bots.Select((b, i) => (b.Svg, drawn[i])));
            if (differs) changed++;
            if (old || differs)
            {
                presents++;
                for (var i = 0; i < bots.Count; i++) drawn[i] = bots[i].Svg;
            }
            double next;
            if (old) next = frames / 30.0;
            else
            {
                grid = DrawerPacing.Grid(bots.Select(b => (b.Interval, false)));
                next = DrawerPacing.NextWake(now, grid, bots.Select(b => (b.NextStep, false)));
            }
            if (eventAt <= next)
            {
                // A poke: the bot hops, its schedule starts over, and the loop wakes at once.
                var index = random.Next(bots.Count);
                engine.Poke(index);
                bots[index].NextStep = 0;
                bots[index].StirUntil = eventAt + DrawerPacing.StirSeconds;
                if (!old) next = eventAt;
                eventAt += 0.3 + random.NextDouble() * 2;
            }
            now = next;
        }
        return new Result(frames / seconds, ticks / seconds, presents / seconds, changed / seconds, tickTime / seconds);
    }
}
