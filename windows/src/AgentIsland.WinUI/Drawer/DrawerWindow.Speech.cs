using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.WinUI.Shell;
using Microsoft.UI.Dispatching;

namespace AgentIsland.WinUI.Drawer;

// What the characters say: bubbles for a phase or a session, and the cues and hops that go with them.
internal sealed partial class DrawerWindow
{
    /// A line in a bubble when the agent needs you; a line that no longer
    /// holds (the agent went back to work) is taken back.
    private void Speak(Bot bot, AgentPhase phase, double now)
    {
        if (!BotLines.Speaks(phase))
        {
            // A session's bubble stays through a change of the overall phase;
            // only a whole-agent line is taken back.
            if (bot.PhaseLine) bot.Bubble?.Hide(animated: true);
            return;
        }
        if (!DrawerStore.Shared.SpeechBubbles || !_shown || !bot.Visible) return;
        // A turn that ended on this trouble says so per session; only that line speaks.
        if (bot.Speech.Holds(SessionEventKind.Error)) return;
        if (now < SpeechQuietAtStartSeconds || now - bot.LastSpoke < SpeechGapSeconds) return;
        if (_card.IsOpen && (_cardBot is null || _cardBot == bot)) return;
        var pixel = _theme == CharacterTheme.Pixel;
        string? line;
        line = BotLines.For(phase, _random);
        if (line is null) return;
        bot.LastSpoke = now;
        bot.PhaseLine = true;
        Say(bot, line, SpeechBubble.KindOf(phase));
        if (!pixel && phase == AgentPhase.NetworkTrouble) PlayCue(bot, "error");
    }

    private void Say(Bot bot, string line, LineKind kind, TimeSpan? linger = null)
    {
        if (bot.Bubble is null)
        {
            var bubble = bot.Bubble = new SpeechBubble(_root);
            bubble.Closed += () => bot.Speech.Dismissed(_clock.Elapsed.TotalSeconds);
        }
        var swatch = Brand.Readable(SwatchOf(bot), Brand.IsDark());
        bot.Bubble.Say(line, swatch, _theme == CharacterTheme.Pixel, DrawerStore.Shared.Side == DrawerSide.Right,
            bot.Bounds, WorkAreaDip(), _reducedMotion, kind, linger);
    }

    /// Whether a character may speak now: lines on, its bubble room free and
    /// its card shut, past the first seconds, when what already waits is not news.
    private bool MaySpeak(Bot bot, double now) =>
        DrawerStore.Shared.SpeechBubbles && _shown && bot.Visible && now >= SpeechQuietAtStartSeconds
        && !(_card.IsOpen && (_cardBot is null || _cardBot == bot));

    private static readonly HashSet<string> EmptyWaitingKeys = new(StringComparer.Ordinal);

    /// A scan found something new in a session: its target character says so,
    /// even while the character's overall phase stays Working.
    private void OnSessionEvents(IReadOnlyList<SessionEvent> events)
    {
        if (_closed || events.Count == 0) return;
        // ByModel 下新模型会话的首轮事件可能先于异步 Watch(ActivityMonitor) 触发；
        // 先同步刷新布局确保目标路由宠物的 bot.Visible 已置 true，再判定 MaySpeak。
        if (RosterNeedsRelayout()) Layout();
        var now = _clock.Elapsed.TotalSeconds;
        foreach (var item in events)
        {
            var character = ModelFamilyRouter.Route(item.Tool, item.Model);
            DebugTrace.Write($"session event {item.Kind} {item.Key} \"{item.Title}\" -> {character}");
            if (_bots.FirstOrDefault(b => b.Provider == character) is not { } bot || !MaySpeak(bot, now)) continue;
            if (!_speechGuard.TryClaim(item.Key)) continue;
            bot.Speech.Rules = _theme == CharacterTheme.Pixel ? SpeechRules.Pixel : SpeechRules.Classic;
            bot.Speech.Add(item);
        }
        PumpSpeech(now);
    }

    /// Takes back what the sessions have moved on from (or routed to another
    /// character) and pops the next bubble once a bot is free.
    private void PumpSpeech(double now)
    {
        var waiting = ActivityMonitor.Shared.Waiting;
        var allWaiting = waiting.Select(item => item.Key).ToHashSet(StringComparer.Ordinal);
        _speechGuard.Prune(allWaiting);
        var byCharacter = RoutedActivity.WaitingKeysByCharacter(waiting);
        foreach (var bot in _bots)
        {
            bot.Speech.Rules = _theme == CharacterTheme.Pixel ? SpeechRules.Pixel : SpeechRules.Classic;
            if (!MaySpeak(bot, now))
            {
                bot.Speech.Clear();
                continue;
            }
            var botWaiting = byCharacter.TryGetValue(bot.Provider, out var keys) ? keys : EmptyWaitingKeys;
            if (bot.Speech.Reconcile(botWaiting) && bot.Bubble is { IsOpen: true } open && !bot.PhaseLine) open.Hide(animated: true);
            if (bot.Speech.Next(now) is { } speech) SaySpeech(bot, speech, now);
        }
    }

    private void SaySpeech(Bot bot, Speech speech, double now)
    {
        var pixel = _theme == CharacterTheme.Pixel;
        string line;
        LineKind kind;
        string cue;
        // A bubble says only a stock line (never a session's name, never the
        // agent's own words); several waiting at once say how many.
        if (speech.IsSummary)
        {
            line = BotLines.SummaryTitle(speech.Events.Count);
            kind = speech.NeedsAnswer ? LineKind.Waiting : PopOf(speech.Events[0].Kind);
            cue = CueOf(speech.Events[0].Kind);
        }
        else
        {
            var item = speech.First;
            line = BotLines.For(item, _random) ?? "";
            kind = PopOf(item.Kind);
            cue = CueOf(item.Kind);
        }
        // A session's error takes the place of the network line that just played the same cue.
        var cued = bot.PhaseLine && bot.Bubble is { IsOpen: true } && bot.Phase == AgentPhase.NetworkTrouble && cue == "error";
        bot.PhaseLine = false;
        // Pixel: 5.5 s (4.5 s and a second for the heading), scheduled report 6.5 s, a summary 7 s.
        // Classic: by length, scheduled report at least 6.5 s, and a request at least eight seconds.
        var weight = Weight(line);
        var isScheduledUpdate = !speech.IsSummary && speech.First.Kind == SessionEventKind.ScheduledUpdate;
        var linger = pixel
            ? TimeSpan.FromSeconds(speech.IsSummary ? 7 : isScheduledUpdate ? 6.5 : 5.5)
            : TimeSpan.FromSeconds(speech.NeedsAnswer
                ? Math.Max(8, Math.Clamp(2 + 0.05 * weight, 4.5, 9))
                : isScheduledUpdate
                    ? Math.Max(6.5, Math.Clamp(2 + 0.05 * weight, 4.5, 9))
                    : Math.Clamp(2 + 0.05 * weight, 4.5, 9));
        Say(bot, line, kind, linger);
        if (pixel)
        {
            // Mail moves nothing: its line shows and the character stays put.
            if (kind is not (LineKind.Error or LineKind.Plain) && now - bot.PhaseSince >= 1.5) HopCharacter(bot);
        }
        else if (!cued)
        {
            PlayCue(bot, cue);
        }
    }

    /// The pop each kind of event gets.
    private static LineKind PopOf(SessionEventKind kind) => kind switch
    {
        SessionEventKind.Done => LineKind.Done,
        SessionEventKind.ScheduledUpdate => LineKind.Waiting,
        SessionEventKind.Error or SessionEventKind.TaskSkipped => LineKind.Error,
        SessionEventKind.Mail => LineKind.Plain,
        _ => LineKind.Waiting,
    };

    /// Classic's one-shot cue for an event (its engine's `cue`).
    private static string CueOf(SessionEventKind kind) => kind switch
    {
        SessionEventKind.Done or SessionEventKind.ScheduledUpdate => "done",
        SessionEventKind.Question => "ask",
        SessionEventKind.Approval => "alert",
        SessionEventKind.Mail => "",
        _ => "error",
    };

    /// How long a text is for the reader: a character counts one, a CJK one two.
    private static double Weight(string text) =>
        text.Sum(c => c is >= '\u2E80' and <= '\u9FFF' or >= '\uAC00' and <= '\uD7AF' or >= '\uFF00' and <= '\uFFEF' ? 2 : 1);

    /// Plays Classic's cue as a bubble pops, unless the bot's state already
    /// shows that (a lone session's change of state carries the motion).
    /// Reduced motion keeps the two emotes, which are information.
    private void PlayCue(Bot bot, string cue)
    {
        if (cue.Length == 0) return;
        // Nobody sees a cue while the game loop rests; it would only queue up.
        if (_away || !_shown) return;
        if (_reducedMotion && cue is not ("ask" or "alert")) return;
        var index = bot.Index;
        Post(() =>
        {
            var shows = (cue, _slots[index].EngineState) is ("done", "finished") or ("ask", "asking") or ("alert", "approving") or ("error", "failed");
            if (shows) return;
            _engine?.Cue(index, cue);
            Stir(_slots[index], _clock.Elapsed.TotalSeconds);
        });
    }

    /// Pixel: the character hops once, as a click would make it, as the
    /// bubble lands; its state stays the agent's overall one. Not when the
    /// phase just changed (the entry is the gesture), nor under reduced motion.
    private void HopCharacter(Bot bot)
    {
        if (_reducedMotion || _away || !_shown) return;
        bot.Hop ??= CreateHop(bot);
        bot.Hop.Stop();
        bot.Hop.Start();
    }

    private DispatcherQueueTimer CreateHop(Bot bot)
    {
        var timer = _queue.CreateTimer();
        timer.IsRepeating = false;
        timer.Interval = TimeSpan.FromMilliseconds(2 * Motion.TickMs);
        timer.Tick += (_, _) =>
        {
            var index = bot.Index;
            Post(() =>
            {
                if (DrawerLooks.HoldsStill(_slots[index].EngineState, _theme, _reducedMotion, _bots[index].Look)) return;
                _engine?.Poke(index);
                Stir(_slots[index], _clock.Elapsed.TotalSeconds);
            });
        };
        return timer;
    }

    /// A locked drawer turns a drag down out loud, with the way out; it is an
    /// answer to the drag, so it speaks even with character lines off.
    private void SayLocked(Bot bot)
    {
        _card.Hide();
        _cardBot = null;
        string line;
        line = L10n.Tr("Locked in place.\nRight-click to unlock.");
        Say(bot, line, LineKind.Plain);
    }

    private void Hush()
    {
        foreach (var bot in _bots) bot.Bubble?.Hide(animated: false);
    }
}
