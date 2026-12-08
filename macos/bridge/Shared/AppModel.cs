using System.Text;
using System.Text.Json;
using AgentIsland.Core;
using AgentIsland.Cost;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.Usage;

namespace AgentIsland.Bridge;

/// What the Mac drawer needs from Core, in one place: the Windows drawer's
/// poll, dwell, rest and speech rules (DrawerWindow.Phases, .Card and .Speech),
/// kept here so Swift only draws. Swift calls `frame` about twice a second with
/// the facts only it knows (the clock, which bubbles are open, whether the hover
/// card is up) and gets back each model-family character's state, any bubble it
/// should say, the tray tooltip, and the drawer's layout choices. Text is chosen
/// here, in the app's language, and a bubble only ever carries a stock line:
/// never a session's name, never anything an agent wrote.
public static class AppModel
{
    private const double MinDwellSeconds = 2;
    private const double SpeechGapSeconds = 20;
    private const double SpeechQuietAtStartSeconds = 8;
    private const double ResetEdgeCheckSeconds = 30;

    private sealed class Bot
    {
        public required DisplayProvider Provider { get; init; }
        public AgentPhase Phase { get; set; }
        public string? Detail { get; set; }
        public int Running { get; set; }
        public double PhaseSince { get; set; } = double.NegativeInfinity;
        public AgentPresence? Rest { get; set; }
        public double LastSpoke { get; set; } = double.NegativeInfinity;
        public SpeechQueue Speech { get; } = new();
        public bool PhaseLine { get; set; }
        // Bumped whenever the state Swift shows changes, so it need not diff.
        public int Seq { get; set; }
        // The phase just changed to one that has a whole-agent line.
        public bool PendingPhaseLine { get; set; }
        // The phase changed to one that no longer holds the line on screen.
        public bool TakeBack { get; set; }
    }

    private static readonly object Gate = new();
    // Six model-family characters only (no ghost Cursor Bot).
    private static readonly List<Bot> Bots = DisplayProviders.All
        .Where(p => p.HasCharacter())
        .Select(p => new Bot { Provider = p })
        .ToList();
    private static readonly Random Dice = new();
    private static readonly List<SessionEvent> Fresh = new();
    private static SpeechRoutingGuard _speechGuard = new();
    private static DrawerActivityFrame _activity = new(Array.Empty<(DisplayProvider, AgentPhase, string?, int)>());
    private static IReadOnlyDictionary<DisplayProvider, string> _leadSessions = new Dictionary<DisplayProvider, string>();
    private static bool _started;
    private static IReadOnlyDictionary<TriggerTool, AgentPresence> _presence = new Dictionary<TriggerTool, AgentPresence>();
    private static double _presenceAt = double.NegativeInfinity;
    private static double _metricsAt = double.NegativeInfinity;
    private static double _resetEdgeAt = double.NegativeInfinity;
    private static DateTimeOffset _lastResetCheck = DateTimeOffset.MinValue;
    private static double _clock;

    // Test seams (strictly internal, cleared by ResetForTests).
    internal static Func<IReadOnlyList<ScannedSession>>? SessionsOverride { get; set; }
    internal static Func<IReadOnlyDictionary<string, PhaseReading>>? PhasesOverride { get; set; }
    internal static Func<IReadOnlyDictionary<string, SessionMetrics>>? MetricsOverride { get; set; }
    internal static Func<IReadOnlyList<SessionEvent>>? WaitingOverride { get; set; }
    internal static Func<bool>? HasScannedOverride { get; set; }
    internal static Func<bool>? IsOfflineOverride { get; set; }
    internal static Func<QuotaPoolInput>? QuotaInputOverride { get; set; }
    internal static Func<IReadOnlyDictionary<TriggerTool, AgentPresence>>? PresenceOverride { get; set; }
    internal static Func<DateTimeOffset>? ClockOverride { get; set; }
    internal static Func<DisplayProvider, IReadOnlyList<string>>? WarningsOverride { get; set; }
    internal static Func<DisplayProvider, StatusTokens?>? TokensOverride { get; set; }
    internal static Func<IReadOnlyDictionary<string, string>>? ReplyPreviewsOverride { get; set; }
    private static int _previewRefreshInFlight;

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            foreach (var bot in Bots)
            {
                bot.Phase = AgentPhase.Idle;
                bot.Detail = null;
                bot.Running = 0;
                bot.PhaseSince = double.NegativeInfinity;
                bot.Rest = null;
                bot.LastSpoke = double.NegativeInfinity;
                bot.Speech.Clear();
                bot.Speech.Dismissed(0);
                bot.PhaseLine = false;
                bot.Seq = 0;
                bot.PendingPhaseLine = false;
                bot.TakeBack = false;
            }
            Fresh.Clear();
            _speechGuard = new SpeechRoutingGuard();
            _activity = new DrawerActivityFrame(Array.Empty<(DisplayProvider, AgentPhase, string?, int)>());
            _leadSessions = new Dictionary<DisplayProvider, string>();
            _started = false;
            _presence = new Dictionary<TriggerTool, AgentPresence>();
            _presenceAt = double.NegativeInfinity;
            _metricsAt = double.NegativeInfinity;
            _resetEdgeAt = double.NegativeInfinity;
            _lastResetCheck = DateTimeOffset.MinValue;
            _clock = 0;
            SessionsOverride = null;
            PhasesOverride = null;
            MetricsOverride = null;
            WaitingOverride = null;
            HasScannedOverride = null;
            IsOfflineOverride = null;
            QuotaInputOverride = null;
            PresenceOverride = null;
            ClockOverride = null;
            WarningsOverride = null;
            TokensOverride = null;
            ReplyPreviewsOverride = null;
        }
    }

    internal static void EnqueueEventsForTests(IEnumerable<SessionEvent> events)
    {
        lock (Gate) Fresh.AddRange(events);
    }

    internal static (AgentPhase Phase, string? Detail) PhaseOf(DisplayProvider provider)
    {
        lock (Gate)
        {
            return Find(provider.Character()) is { } bot ? (bot.Phase, bot.Detail) : (AgentPhase.Idle, null);
        }
    }

    internal static AgentPresence? RestOf(DisplayProvider provider)
    {
        lock (Gate)
        {
            return Find(provider.Character())?.Rest;
        }
    }

    internal static IReadOnlyDictionary<TriggerTool, AgentPresence> PresenceSnapshot()
    {
        lock (Gate)
        {
            if (PresenceOverride is not null) return PresenceOverride();
            return _presence.Count > 0 ? _presence : AgentPresences.Now();
        }
    }

    internal static DateTimeOffset NowUtc() => ClockOverride?.Invoke() ?? DateTimeOffset.UtcNow;

    internal static QuotaPoolInput CurrentQuotaInput(DateTimeOffset? now = null) =>
        QuotaInputOverride?.Invoke() ?? QuotaPoolInput.FromStores(now);

    internal static IReadOnlyList<ScannedSession> CurrentSessions() =>
        SessionsOverride is not null
            ? WaitingAckStore.Shared.ProjectAll(SessionsOverride())
            : ActivityMonitor.Shared.Sessions;

    private static IReadOnlyDictionary<string, string>? CurrentReplyPreviews()
    {
        if (!DrawerStore.Shared.ShowReplyPreview) return null;
        return ReplyPreviewsOverride?.Invoke() ?? ReplyPreviewStore.Shared.Snapshot();
    }

    private static void TriggerPreviewRefreshAsync(IReadOnlyList<ScannedSession> sessions)
    {
        if (!DrawerStore.Shared.ShowReplyPreview || ReplyPreviewsOverride is not null) return;
        if (Interlocked.Exchange(ref _previewRefreshInFlight, 1) != 0) return;
        var copy = sessions.ToList();
        _ = Task.Run(() =>
        {
            try { ReplyPreviewStore.Shared.Refresh(copy); }
            finally { Interlocked.Exchange(ref _previewRefreshInFlight, 0); }
        });
    }

    private static IReadOnlyDictionary<string, PhaseReading> CurrentPhases() =>
        PhasesOverride?.Invoke() ?? ActivityMonitor.Shared.Phases;

    private static IReadOnlyDictionary<string, SessionMetrics> CurrentMetrics() =>
        MetricsOverride?.Invoke() ?? SessionMetricsStore.Shared.Snapshot();

    private static IReadOnlyList<SessionEvent> CurrentWaiting() =>
        WaitingOverride?.Invoke() ?? ActivityMonitor.Shared.Waiting;

    private static bool CurrentHasScanned() =>
        HasScannedOverride?.Invoke() ?? ActivityMonitor.Shared.HasScanned;

    private static bool CurrentIsOffline() =>
        IsOfflineOverride?.Invoke() ?? ActivityMonitor.Shared.IsOffline;

    /// Starts Core's monitors, as the Windows app does at launch. Safe to call twice.
    public static string Start()
    {
        UiThread.UseSerialQueue();
        return UiThread.RunSerial(StartOnQueue);
    }

    private static string StartOnQueue()
    {
        lock (Gate)
        {
            if (_started) return Ok();
            _started = true;
        }
        AppDataMigration.Run();
        // The Mac app's hooks are `sh` (nothing is installed until the user flips a switch).
        ClaudeHooks.UseShell = true;
        GrokHooks.UseShell = true;
        CoreLog.Sink = (error, context) => AppLog.Write($"{context}: {error.GetType().Name}");
        Preferences.MigrateLegacyPrefix();
        Preferences.RemoveRetiredKeys();
        AppLanguageStore.ApplyAtStartup();
        ActivityMonitor.Shared.SessionEventsRaised += events =>
        {
            lock (Gate) Fresh.AddRange(events);
        };
        ActivityMonitor.Shared.Start();
        QuotaCoordinator.Shared.StartAutoRefresh();
        CostStore.Shared.StartAutoRefresh();
        return Ok();
    }

    private static string Ok() => Json.Write(json => json.WriteBoolean("ok", true));

    /// Drawer choices from Swift: {"method":"setDrawer", "side":"left", "offset":0.4, "locked":true,
    /// "pinnedTop":120 | null, "theme":"classic", "speech":false, "fps":60, "saveBattery":true,
    /// "order":["claude",…], "shown":{"id":"grok","on":false}, "look":{"id":"claude","theme":"pixel","look":"clawd"}}.
    public static string SetDrawer(JsonElement request)
    {
        var store = DrawerStore.Shared;
        foreach (var property in request.EnumerateObject())
        {
            switch (property.Name)
            {
                case "side": store.Side = property.Value.GetString() == "left" ? DrawerSide.Left : DrawerSide.Right; break;
                case "offset": store.Offset = property.Value.GetDouble(); break;
                case "locked": store.Locked = property.Value.GetBoolean(); break;
                case "pinnedTop": store.PinnedTop = property.Value.ValueKind == JsonValueKind.Null ? null : property.Value.GetDouble(); break;
                case "theme": store.Theme = property.Value.GetString() == "classic" ? CharacterTheme.Classic : CharacterTheme.Pixel; break;
                case "display": IslandTargetDisplayStore.Shared.Choice = property.Value.GetString() ?? "auto"; break;
                case "speech": store.SpeechBubbles = property.Value.GetBoolean(); break;
                case "showReplyPreview": store.ShowReplyPreview = property.Value.GetBoolean(); break;
                case "fps": store.FrameRate = property.Value.GetInt32(); break;
                case "saveBattery": store.SaveBattery = property.Value.GetBoolean(); break;
                case "overFullscreen": store.ShowOverFullscreen = property.Value.GetBoolean(); break;
                case "order":
                    store.SetOrder(property.Value.EnumerateArray().Select(v => DisplayProviders.Parse(v.GetString())).OfType<DisplayProvider>().ToList());
                    break;
                case "shown":
                    if (DisplayProviders.Parse(property.Value.GetProperty("id").GetString()) is { } who)
                    {
                        // Probe-isolation invariant: strictly toggle model drawer slot visibility
                        // without touching ProviderVisibilityStore host probes or cross-host quota pools.
                        store.SetModelShown(who, property.Value.GetProperty("on").GetBoolean());
                    }
                    break;
                case "look":
                    if (DisplayProviders.Parse(property.Value.GetProperty("id").GetString()) is { } owner)
                    {
                        var set = property.Value.GetProperty("theme").GetString() == "classic" ? CharacterTheme.Classic : CharacterTheme.Pixel;
                        store.SetLookId(set, owner, property.Value.GetProperty("look").GetString());
                    }
                    break;
            }
        }
        return Ok();
    }

    /// Locally acknowledges a waiting session watermark without mutating any host files,
    /// bypassing the 2s dwell so the character settles immediately.
    /// Request: {"method":"ackWaiting","ackKey":"host|sessionId|watermark"}
    public static string AckWaiting(JsonElement request)
    {
        var key = request.TryGetProperty("ackKey", out var ak) && ak.ValueKind == JsonValueKind.String
            ? ak.GetString()
            : request.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String
                ? k.GetString()
                : null;
        if (string.IsNullOrWhiteSpace(key))
            return Json.Write(json => json.WriteBoolean("ok", false));

        var acked = WaitingAckStore.Shared.Ack(key);
        lock (Gate)
        {
            foreach (var bot in Bots) bot.PhaseSince = double.NegativeInfinity;
            var utcNow = NowUtc();
            Poll(_clock, utcNow, cardOpen: true, CurrentQuotaInput(utcNow));
        }
        return Json.Write(json => json.WriteBoolean("ok", acked));
    }

    private static bool IsPixel => DrawerStore.Shared.Theme == CharacterTheme.Pixel;

    /// The poll plus the speech: one call per half second.
    /// Request: {"now":12.5,"shown":true,"cardOpen":false,"cardBot":"claude"|null,
    ///           "bubbles":["claude"],"dismissed":["claude"]}
    public static string Frame(JsonElement request)
    {
        lock (Gate)
        {
            var now = request.TryGetProperty("now", out var n) && n.TryGetDouble(out var seconds) ? seconds : _clock;
            _clock = now;
            var shown = !request.TryGetProperty("shown", out var s) || s.ValueKind != JsonValueKind.False;
            var cardOpen = request.TryGetProperty("cardOpen", out var c) && c.ValueKind == JsonValueKind.True;
            var cardBot = request.TryGetProperty("cardBot", out var cb) && cb.ValueKind == JsonValueKind.String ? DisplayProviders.Parse(cb.GetString())?.Character() : null;
            var open = Names(request, "bubbles");
            foreach (var name in Names(request, "dismissed"))
            {
                if (DisplayProviders.Parse(name) is { } who && Find(who.Character()) is { } gone) gone.Speech.Dismissed(now);
            }

            var pixel = IsPixel;
            var theme = DrawerStore.Shared.Theme;
            var utcNow = NowUtc();
            var quotaInput = CurrentQuotaInput(utcNow);
            CoreProfile.Time("frame: poll", () => Poll(now, utcNow, cardOpen, quotaInput));

            var sessions = CurrentSessions();
            var visible = VisibleCharacters(sessions, quotaInput, utcNow);
            var order = DrawerStore.Shared.Order.Where(p => p.HasCharacter()).ToList();
            var waitingList = CurrentWaiting();
            var waitingByCharacter = RoutedActivity.WaitingKeysByCharacter(waitingList);
            var allWaitingKeys = waitingList.Select(w => w.Key).ToHashSet(StringComparer.Ordinal);
            DispatchEvents(now, shown, cardOpen, cardBot, visible, allWaitingKeys);
            var rules = pixel ? SpeechRules.Pixel : SpeechRules.Classic;
            var trayTooltip = BuildTrayTooltip(order, visible, sessions, quotaInput);

            return Json.Write(json =>
            {
                var store = DrawerStore.Shared;
                json.WriteString("theme", pixel ? "pixel" : "classic");
                json.WriteString("side", store.Side == DrawerSide.Right ? "right" : "left");
                json.WriteNumber("offset", store.Offset);
                json.WriteBoolean("locked", store.Locked);
                if (store.PinnedTop is { } pin) json.WriteNumber("pinnedTop", pin);
                json.WriteNumber("fps", store.FrameRate);
                json.WriteBoolean("saveBattery", store.SaveBattery);
                json.WriteBoolean("overFullscreen", store.ShowOverFullscreen);
                json.WriteBoolean("speechBubbles", store.SpeechBubbles);
                json.WriteBoolean("showReplyPreview", store.ShowReplyPreview);
                json.WriteBoolean("chinese", L10n.IsChinese);
                json.WriteString("display", IslandTargetDisplayStore.Shared.Choice);
                json.WriteString("trayTooltip", trayTooltip);
                json.WriteStartArray("order");
                foreach (var provider in order) json.WriteStringValue(provider.RawValue());
                json.WriteEndArray();
                json.WriteStartArray("bots");
                foreach (var bot in Bots)
                {
                    var provider = bot.Provider;
                    var look = LookCatalog.Of(theme, provider);
                    var botWaiting = waitingByCharacter.TryGetValue(provider, out var set)
                        ? (IReadOnlySet<string>)set
                        : EmptyStringSet;
                    json.WriteStartObject();
                    json.WriteString("id", provider.RawValue());
                    json.WriteString("name", ProviderIdentity.ModelDisplayName(provider));
                    json.WriteString("kind", DrawerLooks.Kind(provider));
                    json.WriteBoolean("visible", visible[provider]);
                    json.WriteString("look", look.Id);
                    json.WriteNumber("swatch", look.Swatch);
                    json.WriteNumber("tempo", DrawerLooks.TempoOf(provider));
                    json.WriteString("phase", bot.Phase.ToString());
                    json.WriteString("entry", DrawerLooks.Entry(bot.Phase, theme));
                    json.WriteString("hold", bot.Phase == AgentPhase.Idle ? "idle" : DrawerLooks.Hold(bot.Phase, theme));
                    json.WriteBoolean("oneShot", DrawerLooks.IsOneShot(DrawerLooks.Entry(bot.Phase, theme), theme));
                    json.WriteBoolean("resting", bot.Rest is not null);
                    // The phase plays in a work group: the rotation (RotationApi) picks its state, not entry and hold.
                    json.WriteBoolean("grouped", bot.Rest is null && StateGroups.GroupOf(theme, DrawerLooks.Kind(provider), look.Id, bot.Phase) is not null);
                    json.WriteNumber("running", bot.Running);
                    json.WriteNumber("seq", bot.Seq);
                    if (bot.Detail is { } detail) json.WriteString("detail", detail);
                    WriteSpeech(json, bot, now, shown, cardOpen, cardBot, open.Contains(provider.RawValue()), rules, botWaiting, visible[provider], pixel);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            });
        }
    }

    private static readonly HashSet<string> EmptyStringSet = new(StringComparer.Ordinal);

    internal static IReadOnlyDictionary<DisplayProvider, bool> VisibleCharacters(
        IReadOnlyList<ScannedSession> sessions,
        QuotaPoolInput quotaInput,
        DateTimeOffset now)
    {
        var store = DrawerStore.Shared;
        var visibility = ProviderVisibilityStore.Shared;
        var presence = PresenceOverride?.Invoke() ?? _presence;
        var requested = RoutedActivity.VisibleCharacters(
            DisplayProviders.All,
            visibility.IsShown,
            store.IsModelHidden,
            sessions,
            presence,
            now,
            p => StatusTaskRows.HasLinkedCrossHostQuota(p, quotaInput),
            store.IsModelPinned);
        return DrawerVisibility.Characters(requested);
    }

    private static string BuildTrayTooltip(
        IReadOnlyList<DisplayProvider> order,
        IReadOnlyDictionary<DisplayProvider, bool> visible,
        IReadOnlyList<ScannedSession> sessions,
        QuotaPoolInput quotaInput)
    {
        var worst = ActivityState.Idle;
        foreach (var session in LatestSessions(sessions))
        {
            var target = ModelFamilyRouter.Route(session.Tool, session.Model);
            if (!visible.TryGetValue(target, out var isShown) || !isShown) continue;
            if (session.Status > worst) worst = session.Status;
        }
        var visibleModels = new List<(DisplayProvider Provider, StatusQuota? Quota)>();
        foreach (var provider in order)
        {
            if (!provider.HasCharacter() || !visible.TryGetValue(provider, out var isShown) || !isShown) continue;
            visibleModels.Add((provider, StatusTaskRows.ResolveQuota(provider, quotaInput)));
        }
        return StatusCards.BuildTrayTooltip(visibleModels, worst, quotaInput.ShowsRemaining);
    }

    internal static IEnumerable<ScannedSession> LatestSessions(IEnumerable<ScannedSession> sessions) =>
        sessions.Select((session, index) => (Session: session, Key: !string.IsNullOrWhiteSpace(session.SessionId)
                ? "id:" + session.SessionId
                : !string.IsNullOrWhiteSpace(session.TranscriptPath)
                    ? "path:" + session.TranscriptPath.Replace('/', '\\').ToUpperInvariant()
                    : "unknown:" + index))
            .GroupBy(item => (item.Session.Tool, item.Key))
            .Select(group => group.Select(item => item.Session)
                .OrderByDescending(s => s.Modified)
                .ThenByDescending(s => s.Status is ActivityState.Idle or ActivityState.NeedsYou or ActivityState.AuthRequired)
                .ThenByDescending(s => s.Status)
                .First());

    private static HashSet<string> Names(JsonElement request, string property)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (request.TryGetProperty(property, out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                if (item.GetString() is { } value) set.Add(value);
            }
        }
        return set;
    }

    private static Bot? Find(DisplayProvider provider) => Bots.FirstOrDefault(b => b.Provider == provider);

    /// The activity of every model family, with a phase held for its dwell unless a
    /// more urgent one outranks it.
    private static void Poll(double now, DateTimeOffset at, bool cardOpen, QuotaPoolInput quotaInput)
    {
        if (PresenceOverride is not null)
        {
            _presence = PresenceOverride();
            _presenceAt = now;
        }
        else if (now - _presenceAt >= 1)
        {
            _presence = CoreProfile.Time("frame: presence", () => AgentPresences.Now());
            _presenceAt = now;
        }

        if (_started && now - _resetEdgeAt >= ResetEdgeCheckSeconds)
        {
            var prev = _lastResetCheck;
            _lastResetCheck = at;
            _resetEdgeAt = now;
            if (prev != DateTimeOffset.MinValue)
            {
                QuotaCoordinator.Shared.CheckResetEdges(prev, at);
            }
        }

        var sessions = CurrentSessions();
        if (cardOpen && MetricsOverride is null && now - _metricsAt >= SessionMetricsStore.Interval.TotalSeconds)
        {
            _metricsAt = now;
            SessionMetricsStore.Shared.Refresh(sessions);
        }
        if (cardOpen) TriggerPreviewRefreshAsync(sessions);

        var evaluation = RoutedActivity.EvaluateByModel(sessions, at, CurrentIsOffline(), SafeClassify);
        _activity = evaluation.Frame;
        _leadSessions = evaluation.LeadSessions;

        foreach (var bot in Bots)
        {
            var activity = _activity.ForCharacter(bot.Provider);
            bot.Running = activity.Running;
            Offer(bot, activity.Phase, activity.Detail, now,
                activity.Phase == AgentPhase.Idle ? Away(bot, sessions, at, quotaInput) : null);
        }
    }

    private static PhaseReading? SafeClassify(TriggerTool tool, string path, DateTimeOffset at)
    {
        try { return AgentPhaseClassifier.Classify(tool, path, at); }
        catch { return null; }
    }

    private static void Offer(Bot bot, AgentPhase phase, string? detail, double now, AgentPresence? rest)
    {
        if (phase == bot.Phase)
        {
            bot.Detail = detail;
            if (rest != bot.Rest)
            {
                bot.Rest = rest;
                bot.Seq++;
            }
            return;
        }
        var dwellOver = now - bot.PhaseSince >= MinDwellSeconds;
        var outranks = AgentPhases.Priority(phase) < AgentPhases.Priority(bot.Phase);
        if (!dwellOver && !outranks) return;
        bot.Phase = phase;
        bot.Detail = detail;
        bot.Rest = rest;
        bot.PhaseSince = now;
        bot.Seq++;
        // A session's bubble stays through a change of the overall phase;
        // only a whole-agent line is taken back.
        if (bot.PhaseLine && !BotLines.Speaks(phase)) bot.TakeBack = true;
        if (!BotLines.Speaks(phase)) bot.PhaseLine = false;
        bot.PendingPhaseLine = BotLines.Speaks(phase);
    }

    private static AgentPresence? Away(
        Bot bot,
        IReadOnlyList<ScannedSession> sessions,
        DateTimeOffset now,
        QuotaPoolInput quotaInput) =>
        RoutedActivity.Away(
            bot.Provider,
            sessions,
            _presence,
            now,
            p => StatusTaskRows.SupplyingCrossHostTools(p, quotaInput),
            p => ProviderVisibilityStore.Shared.IsDetected(p.Character()),
            isModelPinned: null);

    internal static string RestDetail(
        AgentPresence rest,
        DisplayProvider character,
        QuotaPoolInput quotaInput,
        DateTimeOffset now)
    {
        var canonical = character.Character();
        var nativeDetected = ProviderVisibilityStore.Shared.IsDetected(canonical);
        var hasEffectiveHost = true;
        if (rest == AgentPresence.Closed)
        {
            hasEffectiveHost = RoutedActivity.HasEffectiveHost(
                canonical,
                CurrentSessions(),
                now,
                p => StatusTaskRows.SupplyingCrossHostTools(p, quotaInput),
                p => ProviderVisibilityStore.Shared.IsDetected(p.Character()));
        }
        return RoutedActivity.RestDetail(rest, canonical, hasEffectiveHost, GrokBot.Installed, nativeDetected);
    }

    /// Fresh session events route by model family with global cross-character deduplication
    /// via SpeechRoutingGuard, unless the target character may not speak right now.
    private static void DispatchEvents(double now, bool shown, bool cardOpen, DisplayProvider? cardBot,
        IReadOnlyDictionary<DisplayProvider, bool> visible, IReadOnlySet<string> activeWaitingKeys)
    {
        if (Fresh.Count > 0)
        {
            var rules = IsPixel ? SpeechRules.Pixel : SpeechRules.Classic;
            foreach (var item in Fresh)
            {
                _speechGuard.TryEnqueue(item, character =>
                {
                    if (Find(character) is not { } bot) return null;
                    if (!MaySpeak(bot, now, shown, cardOpen, cardBot, visible[bot.Provider])) return null;
                    bot.Speech.Rules = rules;
                    return bot.Speech;
                });
            }
            Fresh.Clear();
        }
        _speechGuard.Prune(activeWaitingKeys);
    }

    private static bool MaySpeak(Bot bot, double now, bool shown, bool cardOpen, DisplayProvider? cardBot, bool visible) =>
        DrawerStore.Shared.SpeechBubbles && shown && visible && now >= SpeechQuietAtStartSeconds
        && !(cardOpen && (cardBot is null || cardBot == bot.Provider));

    /// Writes "speech" when this bot should open a bubble now, and "takeBack"
    /// when the bubble it shows is no longer worth showing.
    private static void WriteSpeech(Utf8JsonWriter json, Bot bot, double now, bool shown, bool cardOpen, DisplayProvider? cardBot,
        bool bubbleOpen, SpeechRules rules, IReadOnlySet<string> waiting, bool visible, bool pixel)
    {
        bot.Speech.Rules = rules;
        var takeBack = bot.TakeBack;
        bot.TakeBack = false;
        if (!MaySpeak(bot, now, shown, cardOpen, cardBot, visible))
        {
            bot.Speech.Clear();
            bot.PendingPhaseLine = false;
            if (takeBack) json.WriteBoolean("takeBack", true);
            return;
        }
        if (bot.Speech.Reconcile(waiting) && bubbleOpen && !bot.PhaseLine) takeBack = true;
        if (takeBack) json.WriteBoolean("takeBack", true);

        // A whole-agent line (quota, sign-in, network) for a phase that needs you.
        if (bot.PendingPhaseLine)
        {
            bot.PendingPhaseLine = false;
            if (!bot.Speech.Holds(SessionEventKind.Error) && now - bot.LastSpoke >= SpeechGapSeconds
                && BotLines.For(bot.Phase, Dice) is { } line)
            {
                bot.LastSpoke = now;
                bot.PhaseLine = true;
                json.WriteStartObject("speech");
                json.WriteString("line", line);
                json.WriteString("kind", PhaseKind(bot.Phase));
                json.WriteBoolean("phaseLine", true);
                if (!pixel && bot.Phase == AgentPhase.NetworkTrouble) json.WriteString("cue", "error");
                json.WriteEndObject();
                return;
            }
        }
        if (bot.Speech.Next(now) is not { } speech) return;
        string text, kind, cue;
        if (speech.IsSummary)
        {
            text = BotLines.SummaryTitle(speech.Events.Count);
            kind = speech.NeedsAnswer ? "waiting" : PopOf(speech.Events[0].Kind);
            cue = CueOf(speech.Events[0].Kind);
        }
        else
        {
            text = BotLines.For(speech.First, Dice) ?? "";
            kind = PopOf(speech.First.Kind);
            cue = CueOf(speech.First.Kind);
        }
        bot.PhaseLine = false;
        var weight = text.Sum(ch => ch is >= '⺀' and <= '鿿' or >= '가' and <= '힯' or >= '＀' and <= '￯' ? 2 : 1);
        var isScheduledUpdate = !speech.IsSummary && speech.First.Kind == SessionEventKind.ScheduledUpdate;
        var linger = pixel
            ? (speech.IsSummary ? 7 : isScheduledUpdate ? 6.5 : 5.5)
            : speech.NeedsAnswer
                ? Math.Max(8, Math.Clamp(2 + 0.05 * weight, 4.5, 9))
                : isScheduledUpdate
                    ? Math.Max(6.5, Math.Clamp(2 + 0.05 * weight, 4.5, 9))
                    : Math.Clamp(2 + 0.05 * weight, 4.5, 9);
        json.WriteStartObject("speech");
        json.WriteString("line", text);
        json.WriteString("kind", kind);
        json.WriteNumber("linger", linger);
        json.WriteBoolean("phaseLine", false);
        if (cue.Length > 0 && !pixel) json.WriteString("cue", cue);
        // Mail moves nothing: its line shows and the character stays put.
        if (pixel && kind is not ("error" or "plain")) json.WriteBoolean("hop", now - bot.PhaseSince >= 1.5);
        json.WriteEndObject();
    }

    private static string PhaseKind(AgentPhase phase) => phase switch
    {
        AgentPhase.Finished => "done",
        AgentPhase.Failed or AgentPhase.NetworkTrouble => "error",
        _ => "waiting",
    };

    private static string PopOf(SessionEventKind kind) => kind switch
    {
        SessionEventKind.Done => "done",
        SessionEventKind.ScheduledUpdate => "waiting",
        SessionEventKind.Error or SessionEventKind.TaskSkipped => "error",
        SessionEventKind.Mail => "plain",
        _ => "waiting",
    };

    private static string CueOf(SessionEventKind kind) => kind switch
    {
        SessionEventKind.Done or SessionEventKind.ScheduledUpdate => "done",
        SessionEventKind.Question => "ask",
        SessionEventKind.Approval => "alert",
        SessionEventKind.Mail => "",
        _ => "error",
    };

    /// The hover card for one character, or for every shown one when id is
    /// null: {"method":"card","id":"claude"|null}.
    public static string Card(JsonElement request)
    {
        lock (Gate)
        {
            var only = request.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                ? DisplayProviders.Parse(id.GetString())?.Character()
                : null;
            var theme = DrawerStore.Shared.Theme;
            var pixel = theme == CharacterTheme.Pixel;
            var now = NowUtc();
            var quotaInput = CurrentQuotaInput(now);
            var sessions = CurrentSessions();
            TriggerPreviewRefreshAsync(sessions);
            var visible = VisibleCharacters(sessions, quotaInput, now);
            var order = DrawerStore.Shared.Order.Where(p => p.HasCharacter()).ToList();
            var sections = Bots
                .Where(b => visible[b.Provider] && (only is null || b.Provider == only))
                .OrderBy(b => order.IndexOf(b.Provider))
                .ToList();

            var built = sections
                .Select(bot => (Bot: bot, Card: BuildCard(bot, theme, sessions, quotaInput, now)))
                .ToList();

            return Json.Write(json =>
            {
                json.WriteBoolean("pixel", pixel);
                if (only is null)
                {
                    var allRows = built.SelectMany(entry => entry.Card.TaskRows).ToList();
                    var tally = StatusTaskRows.Tally(allRows);
                    json.WriteString("summary", StatusTaskRows.Summary(allRows, urgentOnly: false));
                    json.WriteString("urgentSummary", StatusTaskRows.Summary(allRows, urgentOnly: true));
                    json.WriteString("summaryState", TallyState(tally));

                    var candidates = built.Select(entry => (
                        entry.Card.Provider,
                        HasActiveSession: entry.Card.TaskRows.Count > 0 || entry.Bot.Running > 0 || entry.Bot.Phase != AgentPhase.Idle,
                        entry.Card.Quota));
                    if (StatusTaskRows.PickPinnedPanelQuota(candidates) is { } picked)
                    {
                        var pinnedLook = LookCatalog.Of(theme, picked.Provider);
                        json.WriteStartObject("pinnedQuota");
                        json.WriteString("provider", picked.Provider.RawValue());
                        json.WriteString("label", picked.Label);
                        json.WriteNumber("swatch", pinnedLook.Swatch);
                        json.WriteBoolean("defaultLook", pinnedLook == LookCatalog.For(theme, picked.Provider)[0]);
                        WriteQuotaSources(json, "quota", picked.Quota);
                        json.WriteEndObject();
                    }

                    var total = StatusTaskRows.Total(
                        CostStore.ModelFamilies.Select(CostStore.Shared.TotalsForModel),
                        TokenCountModeStore.Shared.Mode,
                        now);
                    WriteTokens(json, "totalTokens", total);
                }

                json.WriteStartArray("cards");
                foreach (var (bot, card) in built) WriteCard(json, bot, card, theme);
                json.WriteEndArray();
            });
        }
    }

    private static StatusCard BuildCard(
        Bot bot,
        CharacterTheme theme,
        IReadOnlyList<ScannedSession> sessions,
        QuotaPoolInput quotaInput,
        DateTimeOffset now)
    {
        var waitingEvents = CurrentWaiting().Where(w => ModelFamilyRouter.Route(w.Tool, w.Model) == bot.Provider);
        var waiting = theme == CharacterTheme.Pixel
            ? StatusWaitingList.Of(waitingEvents)
            : StatusWaitingList.ForClassic(waitingEvents, now);
        var warnings = WarningsOverride?.Invoke(bot.Provider)
            ?? (AgentReports.ForHost(bot.Provider).Warning is { } hostWarning ? new[] { hostWarning } : Array.Empty<string>());
        var tokens = TokensOverride is not null ? TokensOverride(bot.Provider) : StatusCards.TokensForModel(bot.Provider);
        var card = new StatusCard(
            bot.Provider,
            ProviderIdentity.ModelDisplayName(bot.Provider),
            DrawerLooks.CardPhase(bot.Phase, bot.Rest is not null, theme),
            bot.Detail,
            StatusCards.Tasks(bot.Running),
            Array.Empty<StatusMeter>(),
            tokens,
            Array.Empty<StatusPhrase>())
        {
            TaskRows = TasksFor(bot, theme, sessions, now),
            Quota = StatusTaskRows.ResolveQuota(bot.Provider, quotaInput),
            Loading = !CurrentHasScanned(),
            Warnings = warnings,
            Away = bot.Rest is { } rest ? RestDetail(rest, bot.Provider, quotaInput, now) : null,
            Waiting = waiting,
        };
        return RoutedActivity.SanitizeCardForRouting(
            card, ProviderVisibilityStore.Shared.IsDetected(bot.Provider.Character()));
    }

    private static IReadOnlyList<StatusTaskRow> TasksFor(
        Bot bot,
        CharacterTheme theme,
        IReadOnlyList<ScannedSession> sessions,
        DateTimeOffset now)
    {
        var routed = sessions.Where(s => ModelFamilyRouter.Route(s.Tool, s.Model) == bot.Provider);
        var phases = new Dictionary<string, PhaseReading>(CurrentPhases(), StringComparer.Ordinal);
        if (bot.Rest is null && bot.Phase != AgentPhase.Idle
            && _activity.ForCharacter(bot.Provider).Phase == bot.Phase
            && _leadSessions.TryGetValue(bot.Provider, out var leadId))
        {
            phases[leadId] = new PhaseReading(bot.Phase, bot.Detail, null);
        }
        return StatusTaskRows.Build(
            routed, phases, now, theme == CharacterTheme.Pixel,
            CurrentMetrics(), bot.Provider, CurrentReplyPreviews());
    }

    private static void WriteCard(Utf8JsonWriter json, Bot bot, StatusCard card, CharacterTheme theme)
    {
        var look = LookCatalog.Of(theme, bot.Provider);
        json.WriteStartObject();
        json.WriteString("id", bot.Provider.RawValue());
        json.WriteString("name", card.Name);
        json.WriteNumber("swatch", look.Swatch);
        json.WriteString("look", look.Id);
        json.WriteBoolean("defaultLook", look == LookCatalog.For(theme, bot.Provider)[0]);
        json.WriteString("phase", card.Phase);
        var detail = bot.Rest is not null ? card.Away : card.Detail;
        if (detail is not null) json.WriteString("detail", detail);
        if (card.Away is { } away) json.WriteString("away", away);
        json.WriteBoolean("loading", card.Loading);
        if (card.TaskRows.Count > 0)
        {
            var tally = StatusTaskRows.Tally(card.TaskRows);
            json.WriteString("taskSummary", StatusTaskRows.Summary(card.TaskRows, urgentOnly: true));
            json.WriteString("taskSummaryState", TallyState(tally));
        }

        json.WriteStartArray("taskRows");
        foreach (var row in card.TaskRows)
        {
            json.WriteStartObject();
            json.WriteString("id", row.Id);
            json.WriteString("kind", RowKindName(row.Kind));
            json.WriteNumber("depth", row.Depth);
            json.WriteString("name", row.Name);
            json.WriteString("state", TaskStateName(row.State));
            json.WriteString("word", row.Word);
            if (row.Activity is { } activity) json.WriteString("activity", activity);
            if (row.Object is { } obj) json.WriteString("object", obj);
            if (row.SourceBadge is { } badge) json.WriteString("sourceBadge", badge);
            if (row.CanAck) json.WriteBoolean("canAck", true);
            if (row.AckKey is { Length: > 0 } ackKey) json.WriteString("ackKey", ackKey);
            if (row.ReplyPreview is { Length: > 0 } replyPreview) json.WriteString("replyPreview", replyPreview);
            if (row.Metrics is { } metrics)
            {
                json.WriteStartObject("metrics");
                if (metrics.CachePercent is { } cache) json.WriteNumber("cache", cache);
                if (metrics.Speed is { } speed) json.WriteString("speed", speed);
                json.WriteBoolean("speedAveraged", metrics.SpeedAveraged);
                json.WriteEndObject();
            }
            json.WriteEndObject();
        }
        json.WriteEndArray();

        if (card.Quota is { Sources.Count: > 0 } quota)
        {
            WriteQuotaSources(json, "quotaSources", quota);
        }

        json.WriteStartArray("warnings");
        foreach (var warning in card.Warnings) json.WriteStringValue(warning);
        json.WriteEndArray();

        if (card.Tokens is { } tokens)
        {
            WriteTokens(json, "tokens", tokens);
        }

        json.WriteStartObject("waiting");
        json.WriteNumber("more", card.Waiting.More);
        json.WriteStartArray("rows");
        foreach (var row in card.Waiting.Rows)
        {
            json.WriteStartObject();
            json.WriteString("title", row.Title);
            json.WriteString("word", row.Word);
            json.WriteString("kind", row.Kind.ToString().ToLowerInvariant());
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void WriteQuotaSources(Utf8JsonWriter json, string propertyName, StatusQuota quota)
    {
        json.WriteStartObject(propertyName);
        json.WriteBoolean("showsSourceHeaders", quota.ShowsSourceHeaders);
        json.WriteBoolean("stale", quota.Stale);
        json.WriteStartArray("sources");
        foreach (var source in quota.Sources)
        {
            json.WriteStartObject();
            json.WriteString("poolId", source.PoolId);
            json.WriteString("sourceLabel", source.SourceLabel);
            if (source.Plan is { Length: > 0 } plan) json.WriteString("plan", plan);
            json.WriteBoolean("isNativeDirect", source.IsNativeDirect);
            json.WriteBoolean("stale", source.Stale);
            json.WriteStartArray("windows");
            foreach (var window in source.Windows)
            {
                json.WriteStartObject();
                json.WriteString("label", window.Label);
                json.WriteString("value", window.Value);
                if (window.DisplayRatio is { } ratio && double.IsFinite(ratio)) json.WriteNumber("ratio", ratio);
                if (window.Used is { } used && double.IsFinite(used)) json.WriteNumber("used", used);
                json.WriteBoolean("warn", window.Warn);
                json.WriteEndObject();
            }
            json.WriteEndArray();
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
    }

    private static void WriteTokens(Utf8JsonWriter json, string propertyName, StatusTokens tokens)
    {
        json.WriteStartObject(propertyName);
        json.WriteString("label", tokens.Label);
        json.WriteString("today", tokens.Today);
        json.WriteString("todayNumber", tokens.TodayNumber);
        json.WriteString("month", tokens.Month);
        json.WriteString("monthNumber", tokens.MonthNumber);
        json.WriteEndObject();
    }

    private static string TallyState(StatusTally tally) =>
        tally.Errors > 0 ? "error"
        : tally.Waiting > 0 ? "waiting"
        : tally.Running > 0 ? "running"
        : "idle";

    private static string RowKindName(StatusRowKind kind) => kind switch
    {
        StatusRowKind.MoreSubtasks => "moreSubtasks",
        StatusRowKind.MoreConversations => "moreConversations",
        StatusRowKind.HostGroupHeader => "hostGroupHeader",
        _ => "task",
    };

    private static string TaskStateName(StatusTaskState state) => state switch
    {
        StatusTaskState.NeedsYou => "needsYou",
        StatusTaskState.Error => "error",
        StatusTaskState.Done => "done",
        _ => "running",
    };

    /// A character's fidgets in a look: {"method":"look","id":"claude"} is answered by Swift's own
    /// engine; this only lists the catalog: {"method":"looks","id":"claude","theme":"pixel"}.
    public static string Looks(JsonElement request)
    {
        var provider = request.TryGetProperty("id", out var id) ? DisplayProviders.Parse(id.GetString()) : null;
        var theme = request.TryGetProperty("theme", out var t) && t.GetString() == "classic" ? CharacterTheme.Classic : CharacterTheme.Pixel;
        using var english = request.TryGetProperty("english", out var e) && e.ValueKind == JsonValueKind.True ? L10n.English() : null;
        return Json.Write(json =>
        {
            json.WriteStartArray("looks");
            foreach (var look in LookCatalog.For(theme, provider ?? DisplayProvider.Claude))
            {
                json.WriteStartObject();
                json.WriteString("id", look.Id);
                json.WriteString("name", L10n.Tr(look.Name));
                json.WriteNumber("swatch", look.Swatch);
                json.WriteEndObject();
            }
            json.WriteEndArray();
        });
    }
}

/// The one JSON writer the bridge's replies share.
internal static class Json
{
    public static string Write(Action<Utf8JsonWriter> body)
    {
        using var stream = new MemoryStream();
        using (var json = new Utf8JsonWriter(stream))
        {
            json.WriteStartObject();
            body(json);
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}

/// The app's own log, `crash.log` in its support folder: what failed and
/// where, by name only (a type, a context, a file name of the app's own),
/// never a message that could carry a path or any text of the user's. A
/// repeat of the same line is written once per launch; past 1 MB it starts again.
internal static class AppLog
{
    private static readonly HashSet<string> Seen = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    public static void Write(string line)
    {
        lock (Gate)
        {
            if (!Seen.Add(line)) return;
            try
            {
                var folder = IslandPaths.AppSupportDir;
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, "crash.log");
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Move(path, Path.Combine(folder, "crash.old.log"), overwrite: true);
                File.AppendAllText(path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
