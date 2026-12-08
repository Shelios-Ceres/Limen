
namespace AgentIsland.Core;

// Cursor: the conversations in its globalStorage state.vscdb, read again when the db or its -wal journal changed.
public static partial class SessionScanner
{
    /// Cursor conversations, read from the same globalStorage db the cost
    /// reader opens through winsqlite3. Rows keyed `composerData:&lt;id&gt;` are
    /// the conversations; `bubbleId:&lt;composerId&gt;:&lt;bubbleId&gt;` rows are the
    /// messages, and a bubble's `type` is a REAL turn boundary — 1 user,
    /// 2 assistant. Same rule Claude gets: assistant spoke last and has gone
    /// quiet means it is your turn.
    ///
    /// Read again when the db or its -wal journal changed, or every few
    /// seconds anyway: a running Cursor writes the journal through a handle
    /// it keeps open, and Windows can leave an open file's write time behind.
    public static List<ScannedSession> ScanCursor(
        DateTimeOffset now,
        IReadOnlyDictionary<string, DateTimeOffset> lastWorking)
    {
        var path = CursorGlobalDbPath;
        if (!File.Exists(path)) return new List<ScannedSession>();
        var showPreview = Model.DrawerStore.Shared.ShowReplyPreview;
        var fingerprint = FileStamp(path) + "|" + FileStamp(path + "-wal") + "|" + (showPreview ? "p1" : "p0");

        List<CursorConversation>? cached = null;
        lock (CursorGate)
        {
            if (fingerprint == _cursorStamp && now - _cursorReadAt < CursorRereadAfter) cached = _cursorCache;
        }
        if (cached is not null)
        {
            // Status is NEVER cached — only the parsed conversation is. A
            // finished turn becomes "your turn" purely by the clock moving
            // past the quiet gap, and the db stops changing the moment the
            // assistant stops writing, so a cached status would freeze at
            // "working" and "your turn" would never arrive.
            return cached.ConvertAll(c => CursorSession(c, now));
        }

        // A store that could not be read whole says nothing new: what the last
        // read found stands, its reply clock with it, and the next scan reads
        // again.
        if (CursorConversations.NewestBubblePerConversation(path) is not { } bubbles)
        {
            List<CursorConversation> kept;
            lock (CursorGate) kept = _cursorCache;
            return kept.ConvertAll(c => CursorSession(c, now));
        }

        var parsed = new List<CursorConversation>();
        foreach (var (composerId, json) in bubbles)
        {
            var turn = SessionTurnState.Cursor(new[] { json });
            // No usable bubble timestamp means we cannot say WHEN this
            // conversation last moved. Falling back to the db mtime was the
            // bug behind a permanently spinning logo: Cursor rewrites that
            // file continuously while it is merely open.
            if (turn.ActivityDate is not { } createdAt) continue;
            DateTimeOffset stamp;
            lock (CursorGate) stamp = _cursorClock.Observe(composerId, turn.Key, json, createdAt, now);
            parsed.Add(new CursorConversation(
                composerId,
                CursorConversations.Title(json) ?? composerId[..Math.Min(8, composerId.Length)],
                turn.IsDone,
                turn.Key,
                stamp,
                showPreview ? CursorConversations.AssistantReplyText(json) : null));
        }
        parsed.Sort((a, b) => b.Stamp.CompareTo(a.Stamp));

        lock (CursorGate)
        {
            _cursorClock.Keep(parsed.ConvertAll(c => c.Id));
            _cursorStamp = fingerprint;
            _cursorReadAt = now;
            _cursorCache = parsed;
        }
        return parsed.ConvertAll(c => CursorSession(c, now));
    }

    private static readonly object CursorGate = new();
    private static string _cursorStamp = "";
    private static DateTimeOffset _cursorReadAt = DateTimeOffset.MinValue;
    private static List<CursorConversation> _cursorCache = new();
    private static readonly CursorBubbleClock _cursorClock = new();
    private static TimeSpan CursorRereadAfter => TimeSpan.FromSeconds(10);

    /// One parsed conversation. Deliberately holds no status: status is a
    /// function of the CURRENT clock and is recomputed on every scan.
    private readonly record struct CursorConversation(
        string Id, string Label, bool IsDone, string? TurnKey, DateTimeOffset Stamp, string? ReplyText = null);

    /// Returns the assistant reply text already parsed during ScanCursor (0 extra SQLite queries).
    internal static string? CursorReplyText(string sessionId)
    {
        lock (CursorGate)
        {
            foreach (var conversation in _cursorCache)
            {
                if (string.Equals(conversation.Id, sessionId, StringComparison.Ordinal))
                    return conversation.ReplyText;
            }
        }
        return null;
    }

    internal static void SetCursorReplyTextForTests(string sessionId, string? replyText)
    {
        lock (CursorGate)
        {
            var next = _cursorCache.Where(c => !string.Equals(c.Id, sessionId, StringComparison.Ordinal)).ToList();
            if (replyText is not null)
                next.Add(new CursorConversation(sessionId, sessionId, true, "test", DateTimeOffset.UtcNow, replyText));
            _cursorCache = next;
        }
    }

    private static ScannedSession CursorSession(CursorConversation conversation, DateTimeOffset now)
    {
        var key = "cursor:" + conversation.Id;
        var turn = new SessionTurnStatus(conversation.IsDone, conversation.TurnKey, conversation.Stamp);
        return new ScannedSession(
            TriggerTool.Cursor,
            conversation.Id,
            string.Empty,
            conversation.Label,
            conversation.Stamp,
            CursorStatus(turn, conversation.Stamp, now),
            key,
            conversation.TurnKey,
            SessionLaunchTarget.Cli);
    }

    private static string CursorGlobalDbPath => IslandPaths.CursorStateDb;

    /// Assistant-last plus a quiet gap means the turn finished; assistant-last
    /// while still streaming reads as working. A user bubble last means the
    /// agent is thinking.
    internal static ActivityState CursorStatus(SessionTurnStatus turn, DateTimeOffset stamp, DateTimeOffset now)
    {
        var age = now - stamp;
        if (turn.IsDone)
        {
            if (age.TotalSeconds <= GuestQuietAfterSeconds) return ActivityState.Working;
            return age < NeedsYouCap ? ActivityState.NeedsYou : ActivityState.Idle;
        }
        return age < AttentionWindow ? ActivityState.Working : ActivityState.Idle;
    }
}
