using System.Diagnostics;
using System.Numerics;
using AgentIsland.Model;
using AgentIsland.WinUI.Platform;
using AgentIsland.WinUI.Shell;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;

namespace AgentIsland.WinUI.Drawer;

// The game loop: stepping the bots, the pointer gaze, the pacing and the drawing.
internal sealed partial class DrawerWindow
{
    /// What the last Draw put on screen, for a timed frame to compare with.
    private sealed record Drawn(Scene? Scene, DrawerMoment? Moment, float Tug, CharacterTheme Theme, CanvasDevice? Device, CanvasMetrics Metrics);

    /// The canvas's size in DIPs and its DPI: as a Draw saw them, or as the UI
    /// thread last heard of them (SizeChanged, the XamlRoot's scale).
    private sealed record CanvasMetrics(double Width, double Height, float Dpi)
    {
        public bool Matches(CanvasMetrics other) =>
            Math.Abs(Width - other.Width) < 0.5 && Math.Abs(Height - other.Height) < 0.5 && Math.Abs(Dpi - other.Dpi) < 0.5;
    }

    private void OnUpdate(ICanvasAnimatedControl sender, CanvasAnimatedUpdateEventArgs args)
    {
        _loopDevice = sender.Device;
        Frame(timed: false);
    }

    /// A frame the wake timer asked for while the control rests: drawn only
    /// when it differs from the one on screen. The running loop needs none.
    private void TimedFrame()
    {
        try
        {
            if (_closed || !_live || !_canvas.Paused) return;
            _loopDevice = _canvas.Device;
            Frame(timed: true);
        }
        catch (Exception error)
        {
            // The async action would swallow it, and with it the next wake;
            // Guard wakes the loop again within a second.
            CrashLog.Write(error, "Drawer timed frame");
        }
    }

    /// One step of the loop, on its thread: commands and states from the UI
    /// thread, the moment's actions, the rotation, the gaze and the due
    /// characters. Then the pace: vsync keeps (or starts) the control's loop;
    /// timed rests it, draws only a changed frame, and sets the wake timer for
    /// the next due character.
    private void Frame(bool timed)
    {
        var started = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref _wakeRequested, 0);
        while (_commands.TryDequeue(out var command)) command();
        TakeShows();
        var scene = _scene;
        var reduced = _reducedMotion;
        // Each character steps on its own schedule: on vsync with a few ms of
        // tolerance so callbacks landing early are not dropped, on a timed
        // loop at the grid tick nearest it (DrawerPacing).
        var now = _clock.Elapsed.TotalSeconds;
        var moment = _moment;
        var momentMs = moment is null ? 0 : (now - moment.Start) * 1000;
        moment?.RunDue(momentMs);
        _due.Clear();
        var slack = DrawerPacing.Slack(timed, _grid);
        foreach (var (index, _, _) in scene.Shown)
        {
            if (DrawerPacing.IsDue(now, _slots[index].NextStep, slack)) _due.Add(index);
        }
        if (_engine is not null)
        {
            foreach (var (index, _, _) in scene.Shown)
            {
                if (_slots[index].Grouped) Rotate(index, _slots[index], now, reduced);
            }
        }
        var near = !reduced && _engine is not null && UpdateGaze(scene);
        var ticked = _due.Count > 0 && Step(now, near, reduced);
        // A moment draws until its last frame is on screen (OnDraw marks it ended).
        var pace = Pace(scene, near, reduced, moment is { Ended: false });
        var drew = false;
        if (pace.Vsync)
        {
            SetVsync(pace.Fps);
            if (timed)
            {
                // The control's loop takes over; this frame is drawn at once
                // rather than a tick later. A hide that came meanwhile wins.
                _canvas.Paused = false;
                _canvas.Invalidate();
                drew = true;
                if (!_live) _canvas.Paused = true;
            }
        }
        else
        {
            // A pause asked for in Update still lets this tick's Draw run.
            if (!timed) _canvas.Paused = true;
            else if (NeedsDraw(scene, moment))
            {
                _canvas.Invalidate();
                drew = true;
            }
            ScheduleWake(now, scene, reduced);
        }
        _stats?.Frame(timed, _due.Count, ticked, drew, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    /// The rates are DrawerPacing's: Pixel's busy and gazing bots at 15, calm
    /// ones at 10 (15 for a moment after a gesture or a new state); Classic's
    /// busy ones on every vsync (or at the user's ceiling), 60 near the pointer
    /// and 30 calm. Reduced motion keeps 12 / 6. True when the engine stepped.
    private bool Step(double now, bool near, bool reduced)
    {
        var theme = _loopTheme;
        var cap = _activeCap;
        var dts = new double[_slots.Length];
        Array.Fill(dts, double.NaN);
        var any = false;
        foreach (var index in _due)
        {
            var slot = _slots[index];
            var fps = DrawerPacing.StepFps(theme, DrawerLooks.IsCalm(slot.EngineState, theme), near, now < slot.StirUntil, reduced, cap);
            var interval = slot.Interval = 1.0 / fps;
            // Under reduced motion a sleeping character holds still, once its
            // blend into the settled pose is done. A step covers the time since
            // the last one, so a bot stepped at 6 fps keeps its pace; only a
            // longer gap (the loop resting) is cut short.
            dts[index] = HoldsStill(index, slot, now, reduced)
                ? double.NaN
                : Math.Min(now - slot.LastStep, Math.Max(0.1, 1.5 * interval));
            any |= !double.IsNaN(dts[index]);
            slot.LastStep = now;
            slot.NextStep = DrawerPacing.Advance(now, slot.NextStep, interval);
        }
        if (_engine is null || !any) return false;
        var frames = _engine.Tick(dts, BotSize);
        _stats?.Ticked();
        foreach (var index in _due)
        {
            if (frames[index] is not var (engineState, svg)) continue;
            var slot = _slots[index];
            // Self-completing entries (finished, spawning…) fall back to
            // idle; keep playing the agent's phase instead.
            if (engineState == "idle" && slot.Hold != "idle")
            {
                _engine.SetState(index, slot.Hold, -1);
                Stir(slot, now);
            }
            slot.EngineState = engineState;
            slot.Svg = svg;
            Fidget(index, slot, now, reduced);
        }
        return true;
    }

    /// A character asleep under reduced motion, its blend into the settled pose done.
    private bool HoldsStill(int index, Slot slot, double now, bool reduced) =>
        DrawerLooks.HoldsStill(slot.EngineState, _loopTheme, reduced, _bots[index].Look) && now - slot.Since > 0.5;

    /// A calm Pixel character moves for a moment (a blend, a hop, a fidget's
    /// start): it steps at the stir rate meanwhile, from now.
    private static void Stir(Slot slot, double now)
    {
        slot.StirUntil = now + DrawerPacing.StirSeconds;
        slot.NextStep = 0;
    }

    /// Now and then an idle character does one of its own little things, on
    /// its own clock, and settles back.
    private void Fidget(int index, Slot slot, double now, bool reduced)
    {
        if (slot.Fidget is not null)
        {
            if (now < slot.FidgetUntil) return;
            slot.Fidget = null;
            slot.NextFidget = now + FidgetGap * (0.5 + Random.Shared.NextDouble());
            if (slot.Hold == "idle")
            {
                _engine!.SetState(index, "idle", -1);
                Stir(slot, now);
            }
            return;
        }
        if (reduced || slot.Resting || slot.Fidgets.Length == 0 || slot.Hold != "idle" || slot.EngineState != "idle" || now < slot.NextFidget) return;
        slot.Fidget = slot.Fidgets[Random.Shared.Next(slot.Fidgets.Length)];
        slot.FidgetUntil = now + 2.5 + Random.Shared.NextDouble() * 2;
        // Pixel's fidgets are one-shot gestures (a hop in its first 1.4 s), so
        // they play from their start; Classic's loop on short cycles of their own.
        _engine!.SetState(index, slot.Fidget, _loopTheme == CharacterTheme.Pixel ? 0 : -1);
        Stir(slot, now);
    }

    /// Feeds the pointer to the due characters; true when it is near any.
    private bool UpdateGaze(Scene scene)
    {
        if (!Win32.GetCursorPos(out var cursor)) return false;
        var x = (cursor.X - scene.Left) / scene.Scale;
        var y = (cursor.Y - scene.Top) / scene.Scale;
        var anyNear = false;
        foreach (var (index, left, top) in scene.Shown)
        {
            var dx = x - (left + BotSize / 2);
            var dy = y - (top + BotSize / 2);
            var near = Math.Sqrt(dx * dx + dy * dy) < GazeRange;
            anyNear |= near;
            if (!_due.Contains(index)) continue;
            var slot = _slots[index];
            if (near)
            {
                _engine!.SetGaze(index, left, top, BotSize, BotSize, x, y);
                slot.Gazing = true;
            }
            else if (slot.Gazing)
            {
                _engine!.ClearGaze(index);
                slot.Gazing = false;
            }
        }
        return anyNear;
    }

    /// The loop runs on vsync while a drawer moment plays to its last frame
    /// (Pixel's on its 30-tick clock) or Classic animates smoothly; otherwise
    /// it is timed (DrawerPacing.Loop).
    private DrawerPacing.LoopPace Pace(Scene scene, bool near, bool reduced, bool momentPlaying)
    {
        var theme = _loopTheme;
        var busy = false;
        foreach (var (index, _, _) in scene.Shown)
        {
            busy |= !DrawerLooks.IsCalm(_slots[index].EngineState, theme);
        }
        // A bot without an SVG (no engine, its engine bot failing, a new set's
        // first frame on its way) is drawn as the fallback disc, which pulses on the clock.
        var fallback = false;
        foreach (var (index, _, _) in _moment?.Bots ?? scene.Shown)
        {
            fallback |= _slots[index].Svg is null;
        }
        return DrawerPacing.Loop(theme, busy, near, momentPlaying, reduced, _activeCap, fallback);
    }

    private void SetVsync(int fps)
    {
        if (fps == _pace) return;
        _pace = fps;
        if (fps == 0)
        {
            _canvas.IsFixedTimeStep = false;
            return;
        }
        _canvas.TargetElapsedTime = TimeSpan.FromSeconds(1.0 / fps);
        _canvas.IsFixedTimeStep = true;
    }

    /// Whether a timed frame differs from the one on screen.
    private bool NeedsDraw(Scene scene, DrawerMoment? moment)
    {
        var forced = Interlocked.Exchange(ref _redraw, 0) != 0;
        var drawn = _drawn;
        var changed = drawn?.Scene is null || !scene.Shown.AsSpan().SequenceEqual(drawn.Scene.Shown) || moment != drawn.Moment || _tug != drawn.Tug
            || _loopTheme != drawn.Theme || _loopDevice != drawn.Device
            // A frame drawn before a new size or scale reached the swap chain is drawn again.
            || _metrics is { } metrics && !metrics.Matches(drawn.Metrics);
        return DrawerPacing.NeedsDraw(forced, changed,
            (moment?.Bots ?? scene.Shown).Select(b => (_slots[b.Index].Svg, _slots[b.Index].DrawnSvg)));
    }

    /// Sets the wake timer for the grid tick of the next due character, or
    /// none while every one holds still. A wake asked for meanwhile is not put off.
    private void ScheduleWake(double now, Scene scene, bool reduced)
    {
        var shown = scene.Shown.Select(b => (Slot: _slots[b.Index], Still: HoldsStill(b.Index, _slots[b.Index], now, reduced))).ToList();
        _grid = DrawerPacing.Grid(shown.Select(s => (s.Slot.Interval, s.Still)));
        if (!_live || _closed) return;
        var next = DrawerPacing.NextWake(now, _grid, shown.Select(s => (s.Slot.NextStep, s.Still)));
        Arm(double.IsPositiveInfinity(next) ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(Math.Max(0, next - now)));
        if (Volatile.Read(ref _wakeRequested) != 0) Arm(TimeSpan.Zero);
    }

    private void Arm(TimeSpan due)
    {
        try
        {
            _wake.Change(due, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Shutdown on the UI thread got there first.
        }
    }

    /// The wake timer fired: a frame on the loop's thread.
    private void OnWake(object? state)
    {
        if (_closed) return;
        // On a pool thread: nothing may escape, or the process goes down.
        try
        {
            _ = _canvas.RunOnGameLoopThreadAsync(TimedFrame);
        }
        catch (Exception error)
        {
            if (!_closed) CrashLog.Write(error, "Drawer wake");
        }
    }

    /// Anything the UI thread hands the loop, or that changes what it draws,
    /// wakes a resting loop; redraw draws the next frame even if no
    /// character changed. A running loop takes it on its next tick anyway.
    private void Wake(bool redraw = false)
    {
        if (redraw) Interlocked.Exchange(ref _redraw, 1);
        Interlocked.Exchange(ref _wakeRequested, 1);
        if (_closed || !_live) return;
        Arm(TimeSpan.Zero);
    }

    /// Hands the loop a command and wakes it.
    private void Post(Action command)
    {
        _commands.Enqueue(command);
        Wake();
    }

    /// Whether the loop may run: the drawer on screen (or a hide on its way
    /// out) and someone there to see it. A loop that may not run rests; one
    /// that may is woken, and picks its own pace.
    private void SetLive(bool live)
    {
        _live = live;
        if (!live) _canvas.Paused = true;
        else Wake(redraw: true);
    }

    /// A frame's SVG is rasterised once into a small bitmap at the display's
    /// DPI; every vsync then only blits. Calm characters change a few times
    /// a second, so most frames re-tessellate nothing.
    private void OnDraw(ICanvasAnimatedControl sender, CanvasAnimatedDrawEventArgs args)
    {
        var started = Stopwatch.GetTimestamp();
        var ds = args.DrawingSession;
        var time = _clock.Elapsed.TotalSeconds;
        var theme = _loopTheme;
        // Pixel frames stay hard-edged: drawn without antialiasing and blitted
        // whole-pixel, unfiltered, even at scalings like 125 %.
        var pixel = theme == CharacterTheme.Pixel;
        var scale = sender.Dpi / 96f;
        // A drawer moment draws its own bots, each in its pose.
        var scene = _scene;
        var moment = _moment;
        var ms = moment is null ? 0 : (time - moment.Start) * 1000;
        var pull = _tug;
        var tug = moment is { Tug: true } ? pull : 0;
        foreach (var (index, x, y) in moment?.Bots ?? scene.Shown)
        {
            var slot = _slots[index];
            var pose = moment?.Pose(index, ms) ?? BotPose.Rest;
            if (tug != 0) pose = pose with { Y = pose.Y + tug };
            var edge = moment?.Edge ?? 1;
            slot.DrawnSvg = slot.Svg;
            if (slot.Svg is not { } svg)
            {
                ds.Transform = BotPainter.Transform(x, y, pose, pixel, edge, scale);
                DrawFallback(ds, slot, time, theme);
                ds.Transform = Matrix3x2.Identity;
                continue;
            }
            if (slot.Rendered is null || slot.Rendered.Device != ds.Device || slot.Rendered.Dpi != sender.Dpi)
            {
                slot.Rendered?.Dispose();
                slot.Rendered = new CanvasRenderTarget(ds, (float)BotSize, (float)BotSize, sender.Dpi);
                slot.RenderedSvg = null;
            }
            if (svg != slot.RenderedSvg)
            {
                using (var session = slot.Rendered.CreateDrawingSession())
                {
                    session.Clear(Microsoft.UI.Colors.Transparent);
                    if (pixel) session.Antialiasing = CanvasAntialiasing.Aliased;
                    _svg.Render(svg, session);
                }
                slot.RenderedSvg = svg;
            }
            BotPainter.Draw(ds, slot.Rendered, svg, _svg, x, y, pose, pixel, moment?.Dark ?? false, edge, scale, circle: moment is not null);
        }
        _drawn = new Drawn(scene, moment, pull, theme, ds.Device, new CanvasMetrics(sender.Size.Width, sender.Size.Height, sender.Dpi));
        // The last frame is on screen: the UI thread can move on (hide the
        // window, cross the screen, give the circles back).
        if (moment is { Ended: false } && ms >= moment.DurationMs)
        {
            moment.Ended = true;
            _queue.TryEnqueue(() => EndMoment(moment));
        }
        _stats?.Drew(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    /// Without the engine: a disc in the character's colour with two eyes,
    /// breathing faster while its agent is busy.
    private static void DrawFallback(CanvasDrawingSession ds, Slot slot, double time, CharacterTheme theme)
    {
        var busy = !DrawerLooks.IsCalm(slot.EngineState, theme);
        var pulse = (float)Math.Sin(time * (busy ? 6 : 1.5)) * (busy ? 1.6f : 0.6f);
        var center = new Vector2((float)BotSize / 2, (float)BotSize / 2);
        var radius = (float)BotSize / 2 - 4 + pulse;
        ds.FillCircle(center, radius, Brand.Rgb(slot.Swatch));
        ds.DrawCircle(center, radius, Brand.Rgb(0xFFFFFF, 60), 1);
        var eye = Brand.Rgb(0xFFFFFF);
        ds.FillEllipse(center + new Vector2(-6, -2), 3.2f, 4.2f, eye);
        ds.FillEllipse(center + new Vector2(6, -2), 3.2f, 4.2f, eye);
    }
}
