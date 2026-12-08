using System.ComponentModel;
using AgentIsland.Usage;

namespace AgentIsland.Core;

/// Aggregates scanned sessions into one visible state per provider, mixing in
/// usage-fetch attention states. Poll every 6 seconds plus file-event kicks
/// throttled to ~2/s with a guaranteed trailing scan: a streaming transcript
/// writes many times per second, but the LAST write of a turn (end_turn /
/// task_complete) must never wait for the fallback poll.
public sealed class ActivityMonitor : INotifyPropertyChanged
{
    public static ActivityMonitor Shared { get; } = CreateShared();

    private static ActivityMonitor CreateShared()
    {
        var monitor = new ActivityMonitor(WaitingAckStore.Shared, subscribe: true);
        return monitor;
    }

    internal ActivityMonitor()
        : this(WaitingAckStore.Shared, subscribe: false)
    {
    }

    internal ActivityMonitor(WaitingAckStore ackStore, bool subscribe = true)
    {
        _ackStore = ackStore;
        if (subscribe) _ackStore.Changed += OnAckChanged;
    }

    public sealed record ActiveThread(
        string SessionId,
        string Label,
        string Cwd,
        DateTimeOffset Modified,
        string? TranscriptPath,
        string? TurnKey,
        SessionLaunchTarget LaunchTarget)
    {
        public PhaseReading? PendingPrompt { get; init; }

        /// See ScannedSession.TurnFailed.
        public bool TurnFailed { get; init; }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// Raised on the UI thread with what each scan found new in any session:
    /// a turn that ended, a question, a permission prompt, an error, a
    /// scheduled task that could not run. Each is raised once.
    public event Action<IReadOnlyList<SessionEvent>>? SessionEventsRaised;

    /// Everything that waits on the user right now, across every session.
    public IReadOnlyList<SessionEvent> Waiting { get; private set; } = Array.Empty<SessionEvent>();

    /// Raised on the UI thread when a scan finds a different set of sessions
    /// waiting (one more, one fewer, or one that changed kind), whether or
    /// not any agent's overall state moved with it.
    public event Action? WaitingChanged;

    /// Raised on the UI thread right after local waiting-ack projection updates
    /// Sessions, States, Threads, Phases and Waiting.
    public event Action? AckProjected;

    internal static bool SameWaiting(IReadOnlyList<SessionEvent> before, IReadOnlyList<SessionEvent> after) =>
        before.Count == after.Count
        && before.Select(item => (item.Key, item.Kind)).ToHashSet()
            .SetEquals(after.Select(item => (item.Key, item.Kind)));

    private readonly SessionEventDetector _events = new();
    private readonly WaitingAckStore _ackStore;
    private List<ScannedSession> _rawSessions = new();
    private IReadOnlyDictionary<string, PhaseReading> _rawPhases = new Dictionary<string, PhaseReading>();

    /// Providers whose session status is scanned. Cursor's comes from its
    /// globalStorage database, where a bubble's type marks a real turn
    /// boundary (SessionScanner.ScanCursor).
    private static readonly TriggerTool[] MonitoredProviders =
    {
        TriggerTool.Claude,
        TriggerTool.Codex,
        TriggerTool.Grok,
        TriggerTool.Antigravity,
        TriggerTool.Cursor,
        TriggerTool.Kimi,
        TriggerTool.DeepSeek,
    };

    // Per-provider maps rather than per-provider fields: with fields, every
    // provider past Codex silently read CODEX's state (the macOS 2.1.1 bug
    // this port fixes). Replaced wholesale on each scan, never mutated in
    // place, so a binding reading `States` can never see a half-built map.
    private Dictionary<TriggerTool, ActivityState> _states = new();
    private Dictionary<TriggerTool, ActiveThread> _threads = new();
    private Dictionary<TriggerTool, int> _running = new();
    private Dictionary<string, DateTimeOffset> _lastWorking = new();

    /// Visible state for every monitored provider. Raised as one change so
    /// five-wide surfaces refresh together.
    public IReadOnlyDictionary<TriggerTool, ActivityState> States => _states;

    public IReadOnlyDictionary<TriggerTool, ActiveThread> Threads => _threads;

    public ActivityState StateFor(TriggerTool provider) =>
        _states.TryGetValue(provider, out var state) ? state : ActivityState.Idle;

    public ActiveThread? ThreadFor(TriggerTool provider) =>
        _threads.TryGetValue(provider, out var thread) ? thread : null;

    /// Threads mid-turn, including ones held up by the network.
    public int RunningFor(TriggerTool provider) =>
        _running.TryGetValue(provider, out var count) ? count : 0;

    /// Windows has reported no internet for a while.
    public bool IsOffline { get; private set; }

    /// 上一次扫描得到的平铺会话（每个会话只留最新的一份），悬浮卡的任务列表从这里取。
    public IReadOnlyList<ScannedSession> Sessions { get; private set; } = Array.Empty<ScannedSession>();

    /// 没在空闲的会话此刻在做什么，按 ScannedSession.Id。
    public IReadOnlyDictionary<string, PhaseReading> Phases { get; private set; } = new Dictionary<string, PhaseReading>();

    /// 至少完成过一次扫描。
    public bool HasScanned { get; private set; }

    /// Test seams: the scan each tick runs, and the task that applies its result.
    internal Func<DateTimeOffset, IReadOnlyDictionary<string, DateTimeOffset>, List<ScannedSession>> Scanner { get; set; } =
        SessionScanner.MonitoringScan;
    /// 测试缝：哪些 agent 已经没有进程。默认读真实进程表；测试里换掉，免得结果取决于这台机器开着什么。
    internal Func<IReadOnlySet<TriggerTool>> GoneProcesses { get; set; } = AgentProcesses.Gone;
    internal Func<IReadOnlySet<TriggerTool>> GoneDesktopApps { get; set; } = AgentProcesses.DesktopGone;
    internal Func<TriggerTool, string, DateTimeOffset, PhaseReading?> ClassifyPhase { get; set; } = AgentPhaseClassifier.Classify;
    internal Task? LastScan { get; private set; }

    private UiTimer? _timer;
    // Held so the file watchers it owns stay alive (dropping it would let the
    // GC stop them), and so the poll can watch roots that appear later.
    private TranscriptEventStream? _eventStream;
    // Environment.TickCount64 when the last scan ended: a monotonic clock, so a
    // system clock set back cannot hold scans off for as long as it moved.
    private long? _lastScanEnded;
    private bool _kickPending;
    private bool _scanInFlight;
    private bool _rescanQueued;

    public void Start()
    {
        Tick();
        _timer = new UiTimer
        {
            Interval = TimeSpan.FromSeconds(6),
        };
        _timer.Tick += (_, _) =>
        {
            _eventStream?.WatchNewRoots();
            ScanSoon();
        };
        _timer.Start();

        var stream = new TranscriptEventStream(() =>
        {
            // File events arrive on watcher threads; hop to the UI thread.
            UiThread.Post(ScanSoon);
        });
        stream.Start();
        _eventStream = stream;
    }

    /// Minimum spacing between full scans, counted from the end of the last
    /// one, whatever asked for the next: a file event, the 6s timer, or a
    /// change that landed mid-scan. A marathon session (this repo's own
    /// development sessions hit 70MB+) writes its transcript several times a
    /// second, and at the old 0.5s spacing the monitor burned ~45% of a core
    /// purely on directory enumeration + a thousand stats per sweep. 2s keeps
    /// the your-turn state inside the "it just finished" moment (macOS lands
    /// at ~1.2s). Before 2026-12-01 only file events honoured it: the timer
    /// and the mid-scan follow-up did not, and scans often came 0.7–1.3s
    /// apart. Test seam: tests set it to zero.
    internal TimeSpan MinScanGap { get; set; } = TimeSpan.FromSeconds(2);

    /// Asks for a scan: now if the last one ended MinScanGap ago, else one
    /// deferred scan at that mark (never more than one waiting). A request
    /// that lands mid-scan queues the follow-up, which goes through here too.
    internal void ScanSoon()
    {
        if (_scanInFlight)
        {
            _rescanQueued = true;
            return;
        }
        var elapsed = _lastScanEnded is { } ended ? TimeSpan.FromMilliseconds(Environment.TickCount64 - ended) : TimeSpan.MaxValue;
        if (elapsed >= MinScanGap)
        {
            Tick();
            return;
        }
        if (_kickPending) return;
        _kickPending = true;
        var trailing = new UiTimer
        {
            Interval = TimeSpan.FromSeconds(Math.Max((MinScanGap - elapsed).TotalSeconds, 0.05)),
        };
        trailing.Tick += (_, _) =>
        {
            trailing.Dispose();
            _kickPending = false;
            ScanSoon();
        };
        trailing.Start();
    }

    internal void Tick()
    {
        QuotaCoordinator.Shared.OnActivityTick();
        // One scan at a time; a kick that lands mid-scan queues exactly one
        // follow-up so the trailing write of a turn is never dropped.
        if (_scanInFlight)
        {
            _rescanQueued = true;
            return;
        }
        _scanInFlight = true;
        var now = DateTimeOffset.UtcNow;
        // The comparer has to be restated: the copy constructor takes the
        // entries but NOT the source's comparer, and the scanner looks these
        // paths up again — Windows hands back whatever casing the directory
        // entry carries, so an ordinal snapshot would lose a session's
        // last-working stamp and keep a finished guest turn reading as work.
        var lastWorkingSnapshot = new Dictionary<string, DateTimeOffset>(
            _lastWorking, StringComparer.OrdinalIgnoreCase);
        var ackGen = _ackStore.Generation;
        LastScan = Task.Run(() =>
            {
                var gone = CoreProfile.Time("scan: process table", () => GoneProcesses());
                var desktopGone = CoreProfile.Time("scan: desktop apps", () => GoneDesktopApps());
                var offline = InternetStatus.IsOffline(now);
                var scanned = CoreProfile.Time("scan: all agents", () => Scanner(now, lastWorkingSnapshot));
                var rawSessions = CoreProfile.Time("scan: prepare and settle", () =>
                    AttachClassifiedPrompts(Settle(PrepareSessions(scanned, now), gone, offline, desktopGone), now, ClassifyPhase));
                var projected = _ackStore.ProjectAll(rawSessions);
                var surfaces = CoreProfile.Time("scan: entries", AgentSurfaces.ReadNow);
                var observed = CoreProfile.Time("scan: session events", () => _events.Observe(projected, now));
                return new Scan(rawSessions, projected, offline, observed, surfaces, CoreProfile.Time("scan: phases", () => PhasesOf(projected, now, ClassifyPhase)));
            })
            .ContinueWith(task =>
            {
                // Apply reaches every bound surface. A
                // throw there is swallowed by the continuation's own task, so
                // without the finally the in-flight flag would latch and the
                // monitor would silently never scan again.
                try
                {
                    if (task.IsCompletedSuccessfully)
                    {
                        var scan = task.Result;
                        IsOffline = scan.Offline;
                        if (scan.Surfaces is { } surfaces) AgentSurfaces.Shared.Observe(surfaces);
                        _rawSessions = scan.RawSessions;
                        _rawPhases = scan.Phases;
                        var ackChanged = _ackStore.Generation != ackGen;
                        var projected = ackChanged
                            ? _ackStore.ProjectAll(scan.RawSessions)
                            : scan.Sessions;
                        var phases = ackChanged
                            ? FilterPhases(scan.RawSessions, projected, scan.Phases)
                            : scan.Phases;
                        var nextWaiting = ackChanged
                            ? FilterEvents(scan.RawSessions, projected, scan.Observed.Waiting)
                            : scan.Observed.Waiting;
                        var nextFresh = ackChanged
                            ? FilterEvents(scan.RawSessions, projected, scan.Observed.Fresh)
                            : scan.Observed.Fresh;
                        Sessions = projected;
                        Phases = phases;
                        HasScanned = true;
                        Apply(projected, now);
                        var waitingChanged = !SameWaiting(Waiting, nextWaiting);
                        Waiting = nextWaiting;
                        if (waitingChanged) WaitingChanged?.Invoke();
                        if (nextFresh.Count > 0) SessionEventsRaised?.Invoke(nextFresh);
                    }
                    else
                    {
                        // A scan that failed says nothing about the agents: the
                        // states stay as they were, not all idle.
                        CoreLog.Error(task.Exception?.GetBaseException() ?? new OperationCanceledException(), "Activity scan");
                    }
                }
                finally
                {
                    _scanInFlight = false;
                    _lastScanEnded = Environment.TickCount64;
                }
                if (_rescanQueued)
                {
                    _rescanQueued = false;
                    ScanSoon();
                }
            }, UiThread.Scheduler);
    }

    private void OnAckChanged() => UiThread.RunOnUi(ReprojectFromAck);

    /// Re-projects the cached raw scan immediately on the UI thread when local ack
    /// watermarks change, with zero disk I/O and no host mutation.
    internal void ReprojectFromAck()
    {
        if (!HasScanned && _rawSessions.Count == 0) return;
        var now = DateTimeOffset.UtcNow;
        var projected = _ackStore.ProjectAll(_rawSessions);
        Sessions = projected;
        Phases = FilterPhases(_rawSessions, projected, _rawPhases);
        Apply(projected, now);
        var nextWaiting = FilterEvents(_rawSessions, projected, Waiting);
        var waitingChanged = !SameWaiting(Waiting, nextWaiting);
        Waiting = nextWaiting;
        if (waitingChanged) WaitingChanged?.Invoke();
        AckProjected?.Invoke();
    }

    private static IReadOnlyDictionary<string, PhaseReading> FilterPhases(
        IReadOnlyList<ScannedSession> raw,
        IReadOnlyList<ScannedSession> projected,
        IReadOnlyDictionary<string, PhaseReading> source)
    {
        if (source.Count == 0) return source;
        var byId = LatestById(projected);
        var rawById = LatestById(raw);
        var filtered = new Dictionary<string, PhaseReading>(StringComparer.Ordinal);
        foreach (var (id, reading) in source)
        {
            if (!byId.TryGetValue(id, out var current)) continue;
            if (current.Status is not (ActivityState.Working or ActivityState.NetworkTrouble or ActivityState.NeedsYou)) continue;
            if (reading.Phase is AgentPhase.Asking or AgentPhase.Approving
                && (current.PromptAcked
                    || (rawById.TryGetValue(id, out var before)
                        && before.PendingPrompt is not null
                        && current.PendingPrompt is null)))
            {
                continue;
            }
            filtered[id] = reading;
        }
        return filtered;
    }

    internal static IReadOnlyList<SessionEvent> FilterEvents(
        IReadOnlyList<ScannedSession> raw,
        IReadOnlyList<ScannedSession> projected,
        IReadOnlyList<SessionEvent> events)
    {
        if (events.Count == 0) return events;
        var byId = LatestById(projected);
        var rawById = LatestById(raw);
        var output = new List<SessionEvent>(events.Count);
        foreach (var item in events)
        {
            if (!byId.TryGetValue(item.SessionKey, out var current))
            {
                if (item.Kind == SessionEventKind.TaskSkipped) output.Add(item);
                continue;
            }
            var keep = item.Kind switch
            {
                SessionEventKind.Done => current.Status == ActivityState.NeedsYou && !current.TurnFailed,
                SessionEventKind.Mail => current.UnreadMail.Count > 0,
                SessionEventKind.ScheduledUpdate => current.HasScheduledWaiting || current.ScheduledTaskCount > 0,
                SessionEventKind.Question or SessionEventKind.Approval =>
                    !current.PromptAcked
                    && !(rawById.TryGetValue(item.SessionKey, out var before) && before.PendingPrompt is not null && current.PendingPrompt is null),
                _ => true,
            };
            if (keep) output.Add(item);
        }
        return output;
    }

    private static Dictionary<string, ScannedSession> LatestById(IEnumerable<ScannedSession> sessions)
    {
        var map = new Dictionary<string, ScannedSession>(StringComparer.Ordinal);
        foreach (var session in LatestSessions(sessions)) map[session.Id] = session;
        return map;
    }

    private sealed record Scan(
        List<ScannedSession> RawSessions,
        List<ScannedSession> Sessions,
        bool Offline,
        SessionObservation Observed,
        AgentSurfaces.Reading? Surfaces,
        IReadOnlyDictionary<string, PhaseReading> Phases);

    /// 每个没在空闲的会话此刻在做什么。读的是同一个按文件变动缓存的结果，
    /// “轮到你”的检测这一轮已经读过，所以几乎不花额外的读。
    internal static IReadOnlyDictionary<string, PhaseReading> PhasesOf(
        IEnumerable<ScannedSession> sessions, DateTimeOffset now, Func<TriggerTool, string, DateTimeOffset, PhaseReading?> classify)
    {
        var phases = new Dictionary<string, PhaseReading>(StringComparer.Ordinal);
        foreach (var session in sessions)
        {
            if (session.Status is not (ActivityState.Working or ActivityState.NetworkTrouble or ActivityState.NeedsYou)
                || session.TranscriptPath is not { } path) continue;
            if (classify(session.Tool, path, now) is not { } reading) continue;
            if (session.PromptAcked && reading.Phase is AgentPhase.Asking or AgentPhase.Approving) continue;
            phases[session.Id] = reading;
        }
        return phases;
    }

    /// Enriches Working/NetworkTrouble sessions whose transcript classifier reports an active
    /// Asking/Approving prompt (e.g. AGY ask_question, Claude AskUserQuestion, Codex request_user_input)
    /// so WaitingAckStore can compute and project a stable prompt watermark uniformly.
    internal static List<ScannedSession> AttachClassifiedPrompts(
        List<ScannedSession> sessions,
        DateTimeOffset now,
        Func<TriggerTool, string, DateTimeOffset, PhaseReading?> classify) =>
        sessions.ConvertAll(session =>
        {
            if (session.PendingPrompt is not null
                || session.Status is not (ActivityState.Working or ActivityState.NetworkTrouble)
                || session.TranscriptPath is not { } path)
            {
                return session;
            }
            var reading = classify(session.Tool, path, now);
            return reading is { Phase: AgentPhase.Asking or AgentPhase.Approving }
                ? session with { PendingPrompt = reading }
                : session;
        });

    internal static List<ScannedSession> PrepareSessions(IEnumerable<ScannedSession> sessions, DateTimeOffset now)
    {
        var current = LatestSessions(sessions).ToList();
        var prompts = ClaudeHooks.PendingFor(current
            .Where(s => s.Tool == TriggerTool.Claude && s.TranscriptPath is not null)
            .Select(s => s.TranscriptPath!), now);
        // Grok's opt-in hook marks a session by its id, the name of its folder.
        var grokPrompts = GrokHooks.PendingFor(current
            .Where(s => s.Tool == TriggerTool.Grok && s.TranscriptPath is not null)
            .Select(s => (s.SessionId, s.TranscriptPath!)), now);
        return current.ConvertAll(session =>
        {
            if (session.Tool == TriggerTool.Grok
                && session.TranscriptPath is { } grokPath
                && session.Status is not (ActivityState.NeedsYou or ActivityState.AuthRequired)
                && grokPrompts.TryGetValue(session.SessionId, out var grokPrompt)
                && SessionScanner.HasOpenGrokTurn(grokPath))
            {
                return session with { Status = ActivityState.Working, PendingPrompt = new(AgentPhase.Approving, null, grokPrompt.At) };
            }
            // Other agents' scanners report their own prompts (Kimi Code's desktop app).
            if (session.Tool != TriggerTool.Claude) return session;
            if (session.TranscriptPath is not { } path
                || session.Status is ActivityState.NeedsYou or ActivityState.AuthRequired
                || !prompts.TryGetValue(path, out var prompt) || !SessionScanner.HasOpenClaudeTurn(path))
            {
                return session with { PendingPrompt = null };
            }
            var phase = prompt.Type == ClaudeHooks.PermissionPrompt ? AgentPhase.Approving : AgentPhase.Asking;
            return session with { Status = ActivityState.Working, PendingPrompt = new(phase, null, prompt.At) };
        });
    }

    /// Evidence beyond the transcripts: a mid-task session whose agent has no
    /// process left was abandoned, and while Windows reports no internet a
    /// working agent cannot be getting anywhere.
    internal static List<ScannedSession> Settle(List<ScannedSession> sessions, IReadOnlySet<TriggerTool> gone, bool offline,
        IReadOnlySet<TriggerTool>? desktopGone = null) =>
        sessions.ConvertAll(session =>
        {
            var hostGone = session.DesktopHosted
                ? desktopGone is { } d && d.Contains(session.Tool)
                : gone.Contains(session.Tool);
            return session.Status switch
            {
                // A desktop-hosted session follows its app's process; every other follows its CLI's.
                ActivityState.Working or ActivityState.NetworkTrouble when hostGone =>
                    // 进程没了，会话已被放弃：它的子任务和定时等待也不再展示。
                    session with
                    {
                        Status = ActivityState.Idle,
                        PendingPrompt = null,
                        Children = Array.Empty<TaskNode>(),
                        ChildrenOmitted = 0,
                        ChildrenOmittedRunning = 0,
                        ScheduledTaskCount = 0,
                        HasScheduledWaiting = false,
                    },
                ActivityState.Working when offline => session with { Status = ActivityState.NetworkTrouble },
                _ when hostGone && (session.HasScheduledWaiting || session.ScheduledTaskCount > 0) =>
                    session with { ScheduledTaskCount = 0, HasScheduledWaiting = false },
                _ => session,
            };
        });

    private void Apply(List<ScannedSession> sessions, DateTimeOffset now)
    {
        UpdateLastWorking(sessions, now);
        var nextStates = new Dictionary<TriggerTool, ActivityState>();
        var nextThreads = new Dictionary<TriggerTool, ActiveThread>();
        var nextRunning = new Dictionary<TriggerTool, int>();
        foreach (var tool in MonitoredProviders)
        {
            nextRunning[tool] = RunningCount(sessions, tool);
            var result = BestSession(sessions, tool);
            if (result.Thread is { } thread) nextThreads[tool] = thread;
            nextStates[tool] = result.State;
        }
        _threads = nextThreads;
        _running = nextRunning;
        _states = nextStates;
        RaiseAll();
    }

    private void UpdateLastWorking(List<ScannedSession> sessions, DateTimeOffset now)
    {
        foreach (var session in sessions)
        {
            if (session.Status == ActivityState.Working && session.TranscriptPath is { } path)
                _lastWorking[path] = now;
        }
        var livePaths = sessions
            .Where(s => s.TranscriptPath is not null)
            .Select(s => s.TranscriptPath!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        _lastWorking = _lastWorking
            .Where(kv => livePaths.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// A running session outranks a finished one: nothing acknowledges a
    /// finished turn, so a needsYou ranked first would mask a genuinely
    /// running sibling until it ages out. Trouble a session
    /// wrote down stays above working so real anomalies surface.
    internal static int SelectionPriority(ScannedSession session) =>
        session.PendingPrompt is not null ? 4 : session.Status switch
        {
            ActivityState.NetworkTrouble or ActivityState.AuthRequired => 3,
            ActivityState.Working => 2,
            ActivityState.NeedsYou => 1,
            _ => 0,
        };

    /// Codex can spread one thread over several rollout files, so threads
    /// are counted by id, not by file. A turn that ended on a lost connection
    /// runs nothing any more.
    internal static int RunningCount(IEnumerable<ScannedSession> sessions, TriggerTool tool) =>
        LatestSessions(sessions)
            .Count(s => s.Tool == tool
                && (s.Status == ActivityState.Working || s.Status == ActivityState.NetworkTrouble && !s.TurnEnded));

    internal static IEnumerable<ScannedSession> LatestSessions(IEnumerable<ScannedSession> sessions) =>
        sessions.Select((session, index) => (Session: session, Key: !string.IsNullOrWhiteSpace(session.SessionId)
                ? "id:" + session.SessionId
                : !string.IsNullOrWhiteSpace(session.TranscriptPath)
                    ? "path:" + session.TranscriptPath.Replace('/', '\\').ToUpperInvariant()
                    : "unknown:" + index))
            .GroupBy(item => (item.Session.Tool, item.Key))
            .Select(group => group.Select(item => item.Session)
                .OrderByDescending(s => s.Modified)
                // A close can share its timestamp with the last work event.
                .ThenByDescending(s => s.Status is ActivityState.Idle or ActivityState.NeedsYou
                    or ActivityState.AuthRequired)
                .ThenByDescending(s => s.Status)
                .ThenBy(s => s.TranscriptPath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(s => s.TranscriptPath, StringComparer.Ordinal)
                .ThenBy(s => s.TurnKey, StringComparer.Ordinal)
                .First());

    internal static (ActivityState State, ActiveThread? Thread) BestSession(
        List<ScannedSession> sessions,
        TriggerTool tool)
    {
        var ranked = LatestSessions(sessions)
            .Where(s => s.Tool == tool)
            .Select(s => (Session: s, Priority: SelectionPriority(s)))
            .OrderByDescending(x => x.Priority)
            .ThenByDescending(x => x.Session.Modified)
            .ToList();
        if (ranked.Count == 0) return (ActivityState.Idle, null);
        var top = ranked[0].Session;
        var thread = top.Status == ActivityState.Idle ? null : MakeThread(top);
        return (top.Status, thread);
    }

    private static ActiveThread MakeThread(ScannedSession session) => new(
        session.SessionId,
        session.Label,
        session.Cwd,
        session.Modified,
        session.TranscriptPath,
        session.TurnKey,
        session.LaunchTarget) { PendingPrompt = session.PendingPrompt, TurnFailed = session.TurnFailed };

    /// Both maps are announced on every scan: a surface bound to one of them
    /// simply stops updating on screen if its notification is missing.
    private void RaiseAll()
    {
        Raise(nameof(States));
        Raise(nameof(Threads));
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
