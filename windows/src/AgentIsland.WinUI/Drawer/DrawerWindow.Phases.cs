using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.Usage;

namespace AgentIsland.WinUI.Drawer;

// What each character is doing: the poll, its phase, its state and why it rests.
internal sealed partial class DrawerWindow
{
    private async void Poll()
    {
        if (_pollInFlight)
        {
            _pollAgain = true;
            return;
        }
        _pollInFlight = true;
        try
        {
            var now = DateTimeOffset.UtcNow;
            var monitor = ActivityMonitor.Shared;
            var mode = DrawerStore.Shared.PetRoutingMode;
            var isOffline = monitor.IsOffline;
            // Settings can show any provider, including one whose character is hidden.
            var jobs = mode == PetRoutingMode.ByHost
                ? _bots
                    .Select(b =>
                    {
                        var thread = monitor.ThreadFor(b.Tool);
                        return (Bot: b, Tool: b.Tool, State: monitor.StateFor(b.Tool), Path: thread?.TranscriptPath,
                            Running: monitor.RunningFor(b.Tool), Prompt: thread?.PendingPrompt, TurnFailed: thread?.TurnFailed ?? false);
                    })
                    .ToList()
                : null;
            // Tail reads stay off the UI thread. Working sessions are read for
            // how they work, network trouble for a prompt that may be open, and
            // finished turns for whether they ended on an error.
            // Whether each agent's app is open: every 3 s is soon enough for a "closed" line,
            // and each look is a process snapshot plus a window walk (2026-12-01: it was every second).
            var lookAround = _clock.Elapsed.TotalSeconds - _presenceAt >= 3;
            var sessions = monitor.Sessions;
            // 缓存率和速度只有卡上才显示：卡关着不读日志（卡打开时 OpenCard 会立刻补读一次）。
            var cardOpen = _card.IsOpen;
            var (evaluation, readings, presence, metricsChanged) = await Task.Run(() =>
            {
                RoutedEvaluation? routed = null;
                List<PhaseReading?>? hostReadings = null;
                if (mode == PetRoutingMode.ByModel)
                {
                    routed = RoutedActivity.EvaluateByModel(sessions, now, isOffline);
                }
                else
                {
                    hostReadings = jobs!
                        .Select(job => job.Prompt ?? (job.State is ActivityState.Working or ActivityState.NetworkTrouble or ActivityState.NeedsYou
                            && job.Path is { } path
                            ? AgentPhaseClassifier.Classify(job.Tool, path, now)
                            : null))
                        .ToList();
                }
                return (
                    routed,
                    hostReadings,
                    lookAround ? AgentPresences.Now() : null,
                    // 缓存率和速度也在这里读（本机日志尾部，每个会话最多 5 秒一次），不占 UI 线程。
                    cardOpen && SessionMetricsStore.Shared.Refresh(sessions));
            });
            if (_closed) return;
            var seconds = _clock.Elapsed.TotalSeconds;
            var presenceChanged = false;
            if (presence is not null)
            {
                presenceChanged = PresenceChanged(_presence, presence);
                _presence = presence;
                _presenceAt = seconds;
            }
            var recounted = false;
            if (evaluation is not null)
            {
                _activity = evaluation.Frame;
                _leadSessions = evaluation.LeadSessions;
            }
            else
            {
                var results = new List<(Bot Bot, AgentPhase Phase, string? Detail, int Running)>();
                for (var i = 0; i < jobs!.Count; i++)
                {
                    var (bot, tool, state, _, running, _, turnFailed) = jobs[i];
                    var reading = readings![i];
                    var phase = AgentPhases.Combine(state, reading, turnFailed);
                    var detail = reading is { } r && r.Phase == phase ? r.Detail : null;
                    if (phase == AgentPhase.NetworkTrouble && detail is null && isOffline)
                    {
                        detail = L10n.Tr("No internet connection");
                    }
                    results.Add((bot, phase, detail, running));
                }
                _activity = new DrawerActivityFrame(results.Select(r => (r.Bot.Provider, r.Phase, r.Detail, r.Running)));
                _leadSessions = new Dictionary<DisplayProvider, string>();
            }
            // ByModel 模式下动态路由宠物随会话出现/消失平滑入场与退场。
            if (RosterNeedsRelayout()) Layout();
            var anyRestToggled = false;
            var quotaInput = mode == PetRoutingMode.ByModel ? QuotaPoolInput.FromStores() : null;
            foreach (var bot in _bots)
            {
                var activity = _activity.ForCharacter(bot.Provider);
                recounted |= bot.Running != activity.Running && (_cardBot is null || _cardBot == bot);
                bot.Running = activity.Running;
                anyRestToggled |= Offer(bot, activity.Phase, activity.Detail, seconds,
                    activity.Phase == AgentPhase.Idle ? Away(bot, now, quotaInput) : null);
            }
            if (anyRestToggled) RestStateChanged?.Invoke();
            // A task can start or end without the shown phase changing, or a host's
            // presence can change a resting card's caption.
            if (recounted || presenceChanged) RefreshCard();
            // 卡开着时每 5 秒换一次缓存率和速度：读数变了，或者速度因为太久没有新输出该藏了。
            else if (_card.IsOpen && (metricsChanged || seconds - _metricsCardAt >= SessionMetricsStore.Interval.TotalSeconds))
            {
                _metricsCardAt = seconds;
                RefreshCard();
            }
            PumpSpeech(seconds);
        }
        catch (Exception error)
        {
            CrashLog.Write(error, "Drawer poll");
        }
        finally
        {
            _pollInFlight = false;
            if (_pollAgain && !_closed)
            {
                _pollAgain = false;
                Poll();
            }
        }
    }

    /// A shown phase stays at least MinDwellSeconds so quick tool bursts do
    /// not flicker, unless the new phase outranks it (asking, errors).
    /// Returns true when bot.Rest toggled between null and non-null.
    private bool Offer(Bot bot, AgentPhase phase, string? detail, double now, AgentPresence? rest)
    {
        if (phase == bot.Phase)
        {
            var changed = detail != bot.Detail;
            bot.Detail = detail;
            var restToggled = false;
            if (rest != bot.Rest)
            {
                // Its agent's app went out of sight or came back.
                restToggled = (rest is not null) != (bot.Rest is not null);
                bot.Rest = rest;
                DebugTrace.Write($"rest {bot.Provider} {rest?.ToString() ?? "over"}");
                Show(bot, "idle", "idle");
                changed = true;
            }
            if (changed) RefreshCardFor(bot.Provider);
            return restToggled;
        }
        var dwellOver = now - bot.PhaseSince >= MinDwellSeconds;
        var outranks = AgentPhases.Priority(phase) < AgentPhases.Priority(bot.Phase);
        if (!dwellOver && !outranks) return false;
        bot.Phase = phase;
        bot.Detail = detail;
        var restStateToggled = (rest is not null) != (bot.Rest is not null);
        if (rest != bot.Rest) DebugTrace.Write($"rest {bot.Provider} {rest?.ToString() ?? "over"}");
        bot.Rest = rest;
        bot.PhaseSince = now;
        Speak(bot, phase, now);
        var theme = _theme;
        Show(bot, DrawerLooks.Entry(phase, theme), phase == AgentPhase.Idle ? "idle" : DrawerLooks.Hold(phase, theme));
        RefreshCardFor(bot.Provider);
        return restStateToggled;
    }

    /// Puts a character into a state on the game loop. A resting one takes
    /// its set's resting state, or in a set without one idles, unfidgeting.
    /// The loop takes only the latest state per character, so a loop that
    /// rests (drawer hidden, displays off) does not pile up every change.
    private void Show(Bot bot, string entry, string hold)
    {
        Volatile.Write(ref _shows[bot.Index], new PendingShow(entry, hold, bot.Rest is not null, _theme, bot.Phase));
        Wake();
    }

    /// On the game loop: the states Show left since the last frame.
    private void TakeShows()
    {
        for (var index = 0; index < _shows.Length; index++)
        {
            if (Interlocked.Exchange(ref _shows[index], null) is not var (entry, hold, resting, theme, phase)) continue;
            var slot = _slots[index];
            if (resting && _engine?.Draws(Resting) == true) entry = hold = Resting;
            slot.Hold = hold;
            slot.Resting = resting;
            slot.Since = _clock.Elapsed.TotalSeconds;
            slot.StirUntil = slot.Since + DrawerPacing.StirSeconds;
            slot.Fidget = null;
            slot.NextFidget = slot.Since + FidgetGap * (0.5 + Random.Shared.NextDouble());
            slot.Phase = phase;
            // A phase in a work group plays the group's motion, and the rotation turns it;
            // a phase change inside the group keeps the motion playing.
            var wasGrouped = slot.Grouped;
            slot.Grouped = _engine is not null && !resting && StateGroups.GroupOf(theme, DrawerLooks.Kind(_bots[index].Provider), _bots[index].Look ?? "", phase) is not null;
            if (!wasGrouped || !slot.Grouped) slot.Playing = null;
            if (!slot.Grouped) slot.Rotation?.Leave();
            if (slot.Grouped)
            {
                slot.NextStep = 0;
                Rotate(index, slot, _clock.Elapsed.TotalSeconds, _reducedMotion);
                continue;
            }
            // Reduced motion rests in the settled pose (the loop's start), held still.
            if (_engine is not null) _engine.SetState(index, entry, DrawerLooks.IsOneShot(entry, theme) || DrawerLooks.HoldsStill(entry, theme, _reducedMotion, _bots[index].Look) ? 0 : -1);
            else slot.EngineState = hold;
            slot.NextStep = 0;
        }
    }

    /// On the game loop: a grouped character plays the motion its rotation
    /// names now, starting each new one at the start of its cycle so a
    /// segment ends on the cycle's boundary.
    private void Rotate(int index, Slot slot, double now, bool reduced)
    {
        var bot = _bots[index];
        var engine = _engine!;
        slot.Rotation ??= new GroupRotation(_loopTheme, DrawerLooks.Kind(bot.Provider), bot.Look ?? "", state => engine.CycleSeconds(index, state));
        var state = slot.Rotation.State(now, slot.Phase, reduced);
        if (state == slot.Playing) return;
        slot.Playing = slot.Hold = state;
        slot.Since = now;
        engine.SetState(index, state, 0);
    }

    private const string Resting = "resting";

    private static readonly bool DebugRest = Environment.GetEnvironmentVariable("AGENTISLAND_DEBUG_REST") == "1";

    private static bool PresenceChanged(
        IReadOnlyDictionary<TriggerTool, AgentPresence> previous,
        IReadOnlyDictionary<TriggerTool, AgentPresence> current)
    {
        if (previous.Count != current.Count) return true;
        foreach (var (tool, state) in current)
        {
            if (!previous.TryGetValue(tool, out var old) || old != state) return true;
        }
        return false;
    }

    /// Why an idle character rests: every supplying host app closed or out of sight;
    /// null while any is on screen. Under ByModel (Plan A), installed native hosts, linked
    /// cross-host quota pool hosts (e.g. Antigravity), and active or <15m cross-host sessions
    /// contribute their real host's presence; manually pinned models without any supplying host rest.
    /// AGENTISLAND_DEBUG_REST=1 rests every idle character.
    private AgentPresence? Away(Bot bot, DateTimeOffset now, QuotaPoolInput? quotaInput = null)
    {
        if (DebugRest) return AgentPresence.Minimized;
        var mode = DrawerStore.Shared.PetRoutingMode;
        Func<DisplayProvider, bool> isNativeDetected = mode == PetRoutingMode.ByModel
            ? p => ProviderVisibilityStore.Shared.IsDetected(p.Character())
            : ProviderVisibilityStore.Shared.IsCharacterDetected;
        Func<DisplayProvider, bool>? hasLinkedQuotaPool = mode == PetRoutingMode.ByModel
            ? (quotaInput is { } input
                ? p => StatusTaskRows.HasLinkedCrossHostQuota(p, input)
                : StatusTaskRows.HasLinkedCrossHostQuota)
            : null;
        return RoutedActivity.Away(
            bot.Provider,
            mode,
            ActivityMonitor.Shared.Sessions,
            _presence,
            now,
            hasLinkedQuotaPool,
            isNativeDetected,
            isModelPinned: null);
    }

    /// Why a character rests, in words; under ByModel (Plan A), Closed characters with no
    /// effective supplying host show neutral "Sleeping" / "休眠中", while those backed by a
    /// closed native host, linked quota pool host, or recent cross-host session show "App closed".
    public static string RestDetail(AgentPresence rest, DisplayProvider character) =>
        RestDetail(rest, character, App.Current.Drawer?.PresenceSnapshot());

    internal static string RestDetail(
        AgentPresence rest,
        DisplayProvider character,
        IReadOnlyDictionary<TriggerTool, AgentPresence>? presence)
    {
        var mode = DrawerStore.Shared.PetRoutingMode;
        var nativeDetected = mode == PetRoutingMode.ByModel
            ? ProviderVisibilityStore.Shared.IsDetected(character.Character())
            : ProviderVisibilityStore.Shared.IsCharacterDetected(character);
        var hasEffectiveHost = true;
        if (mode == PetRoutingMode.ByModel && rest == AgentPresence.Closed)
        {
            var quotaInput = QuotaPoolInput.FromStores();
            hasEffectiveHost = RoutedActivity.HasEffectiveHost(
                character,
                mode,
                ActivityMonitor.Shared.Sessions,
                DateTimeOffset.UtcNow,
                p => StatusTaskRows.HasLinkedCrossHostQuota(p, quotaInput),
                p => ProviderVisibilityStore.Shared.IsDetected(p.Character()));
        }
        return RoutedActivity.RestDetail(
            rest, character, mode, hasEffectiveHost, (mode == PetRoutingMode.ByHost || nativeDetected) && GrokBot.Installed);
    }
}
