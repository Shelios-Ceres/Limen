using System.Text;
using System.Text.Json;
using AgentIsland.Model;

namespace AgentIsland.Core;

/// 多宿主末条回复的后台按需尾读与指纹缓存：
/// - 严禁在 UI 线程 / UiThread.RunSerial 同步读盘：UI 仅读内存 Snapshot()；
/// - 按 (FilePath, WriteTicks, Length) 缓存（冷文件 0 I/O，容量上限 256）；
/// - 隐私开关 DrawerStore.ShowReplyPreview 关闭时立即短路清空缓存，0 磁盘 I/O；
/// - 严格有界尾读：.jsonl 最多 128 KB / 200 行，DeepSeek .zstd 最多 256 KB / 200 行，Cursor 零额外 SQLite 查询。
public sealed class ReplyPreviewStore
{
    public const int MaxCacheEntries = 256;
    private const long JsonlTailBytes = 131_072;
    private const long ZstdTailBytes = 262_144;
    private const int TailKeepLines = 200;
    private const int MaxSessionsPerRefresh = 32;

    public static ReplyPreviewStore Shared { get; } = new();

    private static readonly IReadOnlyDictionary<string, string> EmptySnapshot =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private sealed class CacheEntry
    {
        public required string Path { get; init; }
        public required long WriteTicks { get; init; }
        public required long Length { get; init; }
        public string? Preview { get; init; }
        public long UsedTick { get; set; }
    }

    private readonly object _gate = new();
    private readonly object _refreshGate = new();
    private readonly Func<bool> _isEnabled;
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
    private Dictionary<string, string> _snapshot = new(StringComparer.Ordinal);
    private long _useSeq;

    internal static long DiskReadCountForTests => Interlocked.Read(ref _diskReadCount);
    private static long _diskReadCount;
    internal static void ResetDiskReadCountForTests() => Interlocked.Exchange(ref _diskReadCount, 0);

    public ReplyPreviewStore(Func<bool>? isEnabled = null)
    {
        _isEnabled = isEnabled ?? (() => DrawerStore.Shared.ShowReplyPreview);
    }

    /// Immediately clears all cached previews (invoked when ShowReplyPreview is switched off).
    public void Clear()
    {
        lock (_gate)
        {
            _cache.Clear();
            _snapshot = new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    /// Fast in-memory snapshot for UI / bridge rendering (zero disk I/O).
    public IReadOnlyDictionary<string, string> Snapshot()
    {
        if (!_isEnabled()) return EmptySnapshot;
        lock (_gate)
        {
            if (_snapshot.Count == 0) return EmptySnapshot;
            return new Dictionary<string, string>(_snapshot, StringComparer.Ordinal);
        }
    }

    /// Background-thread refresh over active/visible sessions. Returns true when any preview changed.
    public bool Refresh(IEnumerable<ScannedSession> sessions)
    {
        if (!_isEnabled())
        {
            var hadAny = false;
            lock (_gate)
            {
                hadAny = _cache.Count > 0 || _snapshot.Count > 0;
                _cache.Clear();
                _snapshot = new Dictionary<string, string>(StringComparer.Ordinal);
            }
            return hadAny;
        }

        var wanted = ActivityMonitor.LatestSessions(sessions)
            .Where(IsCandidate)
            .OrderByDescending(s => s.Modified)
            .Take(MaxSessionsPerRefresh)
            .ToList();

        lock (_refreshGate)
        {
            if (!_isEnabled())
            {
                Clear();
                return false;
            }

            var next = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var session in wanted)
            {
                var preview = ResolveSessionPreview(session);
                if (!string.IsNullOrEmpty(preview)) next[session.Id] = preview;
            }

            lock (_gate)
            {
                if (!_isEnabled())
                {
                    _cache.Clear();
                    _snapshot = new Dictionary<string, string>(StringComparer.Ordinal);
                    return false;
                }
                if (SameMap(_snapshot, next)) return false;
                _snapshot = next;
                return true;
            }
        }
    }

    private static bool IsCandidate(ScannedSession session) =>
        session.Status != ActivityState.Idle
        || session.HasScheduledWaiting
        || session.ScheduledTaskCount > 0
        || session.UnreadMail.Count > 0;

    private string? ResolveSessionPreview(ScannedSession session)
    {
        // Cursor reuses text already parsed by ScanCursor (0 extra SQLite queries).
        if (session.Tool == TriggerTool.Cursor)
        {
            var raw = SessionScanner.CursorReplyText(session.SessionId);
            var redacted = ReplyPreviewRedactor.Redact(raw);
            return redacted.Length > 0 ? redacted : null;
        }

        var path = session.TranscriptPath;
        if (string.IsNullOrWhiteSpace(path)) return null;

        long writeTicks;
        long length;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            writeTicks = info.LastWriteTimeUtc.Ticks;
            length = info.Length;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var cacheKey = session.Tool.RawValue() + "|" + path;
        lock (_gate)
        {
            if (_cache.TryGetValue(cacheKey, out var cached)
                && cached.Path == path
                && cached.WriteTicks == writeTicks
                && cached.Length == length)
            {
                cached.UsedTick = ++_useSeq;
                return cached.Preview;
            }
        }

        var rawReply = ExtractFromDisk(session.Tool, path);
        var clean = ReplyPreviewRedactor.Redact(rawReply);
        var preview = clean.Length > 0 ? clean : null;

        lock (_gate)
        {
            if (_cache.Count >= MaxCacheEntries && !_cache.ContainsKey(cacheKey))
            {
                EvictOldestLocked();
            }
            _cache[cacheKey] = new CacheEntry
            {
                Path = path,
                WriteTicks = writeTicks,
                Length = length,
                Preview = preview,
                UsedTick = ++_useSeq,
            };
        }
        return preview;
    }

    private void EvictOldestLocked()
    {
        string? oldestKey = null;
        var oldestTick = long.MaxValue;
        foreach (var (key, entry) in _cache)
        {
            if (entry.UsedTick < oldestTick)
            {
                oldestTick = entry.UsedTick;
                oldestKey = key;
            }
        }
        if (oldestKey is not null) _cache.Remove(oldestKey);
    }

    private static string? ExtractFromDisk(TriggerTool tool, string path)
    {
        Interlocked.Increment(ref _diskReadCount);
        try
        {
            if (tool == TriggerTool.DeepSeek)
            {
                var zstdLines = ZstdLog.TailLines(path, ZstdTailBytes, TailKeepLines);
                return ExtractDeepSeek(zstdLines);
            }
            var lines = SessionScanner.TailLines(path, JsonlTailBytes, TailKeepLines);
            return tool switch
            {
                TriggerTool.Antigravity => ExtractAntigravity(lines),
                TriggerTool.Claude => ExtractClaude(lines),
                TriggerTool.Codex => ExtractCodex(lines),
                TriggerTool.Kimi => ExtractKimi(lines),
                TriggerTool.Grok => ExtractGrok(lines),
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    /// AGY: newest `MODEL` / `PLANNER_RESPONSE` with `status != "ERROR"` and no `tool_calls` → `content`.
    internal static string? ExtractAntigravity(IReadOnlyList<string> lines)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            using var doc = Jsonl.TryParseLine(lines[i]);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) continue;
            var root = doc.RootElement;
            var source = Jsonl.GetString(root, "source");
            if (source == "USER_EXPLICIT") return null;
            if (source != "MODEL") continue;
            if (Jsonl.GetString(root, "type") != "PLANNER_RESPONSE") continue;
            if (Jsonl.GetString(root, "status") == "ERROR") continue;
            if (HasNonEmptyArray(root, "tool_calls")) continue;
            if (Jsonl.GetString(root, "content") is { Length: > 0 } content && !string.IsNullOrWhiteSpace(content))
                return content;
        }
        return null;
    }

    /// Claude: newest non-sidechain `assistant` message with `block.type == "text"` only
    /// (skipping `thinking`, `redacted_thinking`, `tool_use`, and `isApiErrorMessage`).
    internal static string? ExtractClaude(IReadOnlyList<string> lines)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            using var doc = Jsonl.TryParseLine(lines[i]);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) continue;
            var root = doc.RootElement;
            if (Jsonl.GetBool(root, "isSidechain") == true) continue;
            var type = Jsonl.GetString(root, "type");
            if (type == "user")
            {
                if (Jsonl.GetBool(root, "isMeta") == true || Jsonl.GetBool(root, "isCompactSummary") == true) continue;
                if (IsClaudeToolResultUserLine(root)) continue;
                return null;
            }
            if (type != "assistant") continue;
            if (Jsonl.GetBool(root, "isApiErrorMessage") == true) continue;
            if (Jsonl.GetObject(root, "message") is not { } message) continue;
            var text = ExtractTextOnlyContent(message, "text");
            if (!string.IsNullOrWhiteSpace(text)) return text;
        }
        return null;
    }

    /// Codex: newest `response_item` assistant `output_text`/`text`, `response_item` `agent_message`,
    /// or `event_msg` `agent_message` / `task_complete.last_agent_message`.
    internal static string? ExtractCodex(IReadOnlyList<string> lines)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            using var doc = Jsonl.TryParseLine(lines[i]);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) continue;
            var root = doc.RootElement;
            var type = Jsonl.GetString(root, "type");
            if (Jsonl.GetObject(root, "payload") is not { } payload) continue;
            var ptype = Jsonl.GetString(payload, "type");
            if (type == "response_item")
            {
                if (ptype == "message")
                {
                    var role = Jsonl.GetString(payload, "role");
                    if (role == "user") return null;
                    if (role == "assistant")
                    {
                        var text = ExtractTextOnlyContent(payload, "output_text", "text");
                        if (!string.IsNullOrWhiteSpace(text)) return text;
                    }
                }
                else if (ptype == "agent_message")
                {
                    var text = Jsonl.GetString(payload, "message")
                        ?? Jsonl.GetString(payload, "text")
                        ?? ExtractTextOnlyContent(payload, "output_text", "text");
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
            }
            else if (type == "event_msg")
            {
                if (ptype == "user_message" || ptype?.EndsWith("/user_message", StringComparison.Ordinal) == true)
                    return null;
                if (ptype == "agent_message")
                {
                    var text = Jsonl.GetString(payload, "message") ?? Jsonl.GetString(payload, "text");
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
                else if (ptype is "task_complete" or "turn/completed")
                {
                    var text = Jsonl.GetString(payload, "last_agent_message");
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
            }
        }
        return null;
    }

    /// Kimi: newest assistant `agent.message.appended` text or `context.append_loop_event` `content.part` (`type == "text"`).
    internal static string? ExtractKimi(IReadOnlyList<string> lines)
    {
        var chunks = new List<string>();
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            using var doc = Jsonl.TryParseLine(lines[i]);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) continue;
            var root = doc.RootElement;
            var type = Jsonl.GetString(root, "type");
            if (type is "prompt.accepted" or "agent.turn.started" or "turn.prompt" or "turn.steer")
                break;

            if (type == "agent.message.appended"
                && Jsonl.GetObject(root, "message") is { } envelope
                && Jsonl.GetObject(envelope, "message") is { } message)
            {
                var role = Jsonl.GetString(message, "role");
                if (role == "user") break;
                if (role == "assistant")
                {
                    var text = ExtractTextOnlyContent(message, "text");
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
            }
            else if (type == "context.append_loop_event" && Jsonl.GetObject(root, "event") is { } loop)
            {
                var etype = Jsonl.GetString(loop, "type");
                if (etype == "content.part"
                    && Jsonl.GetObject(loop, "part") is { } part
                    && Jsonl.GetString(part, "type") == "text"
                    && Jsonl.GetString(part, "text") is { Length: > 0 } piece)
                {
                    chunks.Add(piece);
                }
                else if (etype is "step.begin" or "tool.call" or "tool.result" && chunks.Count > 0)
                {
                    break;
                }
            }
        }
        if (chunks.Count == 0) return null;
        chunks.Reverse();
        var joined = string.Concat(chunks);
        return string.IsNullOrWhiteSpace(joined) ? null : joined;
    }

    /// Grok: newest run of `agent_message_chunk` in `updates.jsonl`, or `assistant` entry in `chat_history.jsonl`.
    internal static string? ExtractGrok(IReadOnlyList<string> lines)
    {
        var chunks = new List<string>();
        var sawTurnEnd = false;
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            using var doc = Jsonl.TryParseLine(lines[i]);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) continue;
            var root = doc.RootElement;
            if (Jsonl.GetObject(root, "params") is { } parameters && Jsonl.GetObject(parameters, "update") is { } update)
            {
                var kind = Jsonl.GetString(update, "sessionUpdate");
                if (kind == "agent_message_chunk")
                {
                    var text = ExtractGrokChunkText(update);
                    if (!string.IsNullOrEmpty(text)) chunks.Add(text);
                }
                else if (kind == "turn_completed")
                {
                    if (chunks.Count > 0 || sawTurnEnd) break;
                    sawTurnEnd = true;
                }
                else if (kind is "user_message_chunk")
                {
                    break;
                }
                else if (kind is "tool_call" or "tool_call_update" or "agent_thought_chunk" && chunks.Count > 0)
                {
                    break;
                }
            }
            else if (Jsonl.GetString(root, "role") is { } role)
            {
                if (role == "user") break;
                if (role == "assistant")
                {
                    var text = ExtractTextOnlyContent(root, "text");
                    if (!string.IsNullOrWhiteSpace(text)) return text;
                }
            }
        }
        if (chunks.Count == 0) return null;
        chunks.Reverse();
        var joined = string.Concat(chunks);
        return string.IsNullOrWhiteSpace(joined) ? null : joined;
    }

    /// DeepSeek: newest `assistant/message` text content (skipping thinking/reasoning/tool calls).
    internal static string? ExtractDeepSeek(IReadOnlyList<string> lines)
    {
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            using var doc = Jsonl.TryParseLine(lines[i]);
            if (doc is null || doc.RootElement.ValueKind != JsonValueKind.Object) continue;
            var root = doc.RootElement;
            var type = Jsonl.GetString(root, "type");
            if (type is "user/message" or "turn/start") return null;
            if (type != "assistant/message") continue;
            if (Jsonl.GetObject(root, "data") is not { } data) continue;
            if (Jsonl.GetObject(data, "message") is { } msg)
            {
                var text = ExtractTextOnlyContent(msg, "text", "output_text");
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
            var direct = ExtractTextOnlyContent(data, "text", "output_text") ?? Jsonl.GetString(data, "text");
            if (!string.IsNullOrWhiteSpace(direct)) return direct;
        }
        return null;
    }

    private static string? ExtractGrokChunkText(JsonElement update)
    {
        if (update.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.String) return content.GetString();
            if (content.ValueKind == JsonValueKind.Object)
            {
                var ctype = Jsonl.GetString(content, "type");
                if (ctype is null or "text") return Jsonl.GetString(content, "text");
            }
        }
        return Jsonl.GetString(update, "text");
    }

    private static bool IsClaudeToolResultUserLine(JsonElement root)
    {
        if (Jsonl.GetObject(root, "message") is not { } message) return false;
        if (!message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array) return false;
        var sawAny = false;
        foreach (var block in content.EnumerateArray())
        {
            sawAny = true;
            if (block.ValueKind != JsonValueKind.Object || Jsonl.GetString(block, "type") != "tool_result")
                return false;
        }
        return sawAny;
    }

    private static string? ExtractTextOnlyContent(JsonElement container, params string[] allowedBlockTypes)
    {
        if (!container.TryGetProperty("content", out var content)) return null;
        if (content.ValueKind == JsonValueKind.String) return content.GetString();
        if (content.ValueKind != JsonValueKind.Array) return null;
        var sb = new StringBuilder();
        foreach (var block in content.EnumerateArray())
        {
            if (block.ValueKind != JsonValueKind.Object) continue;
            var btype = Jsonl.GetString(block, "type");
            if (btype is null || !MatchesAny(btype, allowedBlockTypes)) continue;
            if (Jsonl.GetString(block, "text") is { Length: > 0 } part)
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(part);
            }
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    private static bool MatchesAny(string value, string[] allowed)
    {
        for (var i = 0; i < allowed.Length; i++)
        {
            if (string.Equals(value, allowed[i], StringComparison.Ordinal)) return true;
        }
        return false;
    }

    private static bool HasNonEmptyArray(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.Array
        && value.GetArrayLength() > 0;

    private static bool SameMap(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (key, value) in a)
        {
            if (!b.TryGetValue(key, out var other) || !string.Equals(value, other, StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
