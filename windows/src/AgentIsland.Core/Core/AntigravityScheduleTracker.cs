using System.Globalization;
using System.Text.Json;

namespace AgentIsland.Core;

public enum AntigravityScheduledTaskKind
{
    Cron,
    Timer,
    BackgroundTask,
}

public enum AntigravityWakeupKind
{
    None,
    Scheduled,
    BackgroundTask,
}

/// Read-only snapshot of an Antigravity session's active scheduled/background
/// waiting tasks and its latest wakeup reply edge. Never carries message text,
/// paths, credentials, or user data.
public sealed record AntigravityScheduleSnapshot(
    int ActiveTaskCount,
    bool HasActiveTasks,
    string? WakeupReplyKey,
    DateTime? WakeupReplyAtUtc,
    AntigravityWakeupKind WakeupReplyKind)
{
    public static readonly AntigravityScheduleSnapshot Empty = new(0, false, null, null, AntigravityWakeupKind.None);
}

/// Incrementally parses Antigravity `transcript_full.jsonl` files using a
/// `(LastWriteTimeUtc, Length)` fingerprint plus `ByteOffset` tail cursor so
/// cold transcripts incur 0 disk reads and multi-megabyte active transcripts
/// only parse newly appended complete lines.
public static class AntigravityScheduleTracker
{
    private const int CacheBound = 5000;
    private const int EvictBatch = 512;
    private const int PendingQueueCap = 64;
    private const int ReadBufferBytes = 64 * 1024;
    private const int MaxLineBytes = 4 * 1024 * 1024;
    private static readonly long SweepIntervalMs = (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
    private static readonly TimeSpan TimerExpiryGrace = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan HostStartSkewGrace = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxBackgroundTaskLifetime = TimeSpan.FromHours(12);
    private static readonly TimeSpan MaxCronIdleLifetime = TimeSpan.FromHours(24);
    private const string BackgroundTaskPrefix = "Tool is running as a background task with task id:";
    private const string TaskDescriptionMarker = "Task Description:";
    private const string ServerRestartMarker = "All your subagents and background tasks have been stopped due to server restart";

    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, FileState> Cache = new(
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
    private static long? _sweptAt;

    /// Test seam: counts how many times a transcript file was actually opened for reading.
    private static long _diskReads;
    internal static long DiskReadCount => Interlocked.Read(ref _diskReads);

    internal static void ClearCache()
    {
        lock (CacheGate)
        {
            Cache.Clear();
            _sweptAt = null;
        }
    }

    internal static void ResetDiskReadCountForTests() => Interlocked.Exchange(ref _diskReads, 0);

    /// Observes a transcript file on disk directly (for tests or standalone callers).
    public static AntigravityScheduleSnapshot Observe(
        string sessionId,
        string path,
        DateTimeOffset nowUtc,
        DateTime? hostStartedAtUtc = null,
        bool hostRunning = true)
    {
        SessionScanner.FileFacts facts;
        try
        {
            var info = new FileInfo(path);
            facts = info.Exists ? new SessionScanner.FileFacts(true, info.LastWriteTimeUtc.Ticks, info.Length) : default;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return AntigravityScheduleSnapshot.Empty;
        }
        return Observe(sessionId, path, facts, nowUtc, hostStartedAtUtc, hostRunning);
    }

    /// Observes a transcript using already-collected FileFacts so unchanged cold
    /// files perform 0 disk I/O.
    internal static AntigravityScheduleSnapshot Observe(
        string sessionId,
        string path,
        SessionScanner.FileFacts facts,
        DateTimeOffset nowUtc,
        DateTime? hostStartedAtUtc = null,
        bool hostRunning = true)
    {
        if (!facts.Exists || string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(path))
            return AntigravityScheduleSnapshot.Empty;

        var key = NormalizeKey(path);
        var state = GetOrCreateState(key);

        lock (state)
        {
            var unchanged = state.Initialized
                && state.LastWriteTicksUtc == facts.WriteTicks
                && state.Length == facts.Length;
            if (!unchanged)
            {
                if (state.Initialized && (facts.Length < state.Length || facts.Length < state.ByteOffset))
                {
                    state.Reset();
                }

                if (facts.Length > state.ByteOffset || !state.Initialized)
                {
                    ReadIncremental(sessionId, path, facts, state, nowUtc);
                }
                else
                {
                    state.LastWriteTicksUtc = facts.WriteTicks;
                    state.Length = facts.Length;
                }
            }

            return BuildSnapshot(state, nowUtc, hostStartedAtUtc, hostRunning);
        }
    }

    private static string NormalizeKey(string path)
    {
        try { return Path.GetFullPath(path); }
        catch { return path; }
    }

    private static FileState GetOrCreateState(string key)
    {
        lock (CacheGate)
        {
            var tick = Environment.TickCount64;
            if (Cache.TryGetValue(key, out var existing))
            {
                existing.LastTouchedTick = tick;
                return existing;
            }
            if (Cache.Count >= CacheBound)
            {
                if (_sweptAt is not { } swept || tick - swept >= SweepIntervalMs)
                {
                    var cutoff = tick - SweepIntervalMs;
                    var stale = new List<string>();
                    foreach (var entry in Cache)
                    {
                        if (entry.Value.LastTouchedTick < cutoff) stale.Add(entry.Key);
                    }
                    foreach (var item in stale) Cache.Remove(item);
                    _sweptAt = tick;
                }
                if (Cache.Count >= CacheBound)
                {
                    var toDrop = Math.Min(EvictBatch, Cache.Count);
                    foreach (var oldest in Cache
                        .OrderBy(entry => entry.Value.LastTouchedTick)
                        .Take(toDrop)
                        .Select(entry => entry.Key)
                        .ToList())
                    {
                        Cache.Remove(oldest);
                    }
                }
            }
            var created = new FileState { LastTouchedTick = tick };
            Cache[key] = created;
            return created;
        }
    }

    private static void ReadIncremental(
        string sessionId, string path, SessionScanner.FileFacts facts, FileState state, DateTimeOffset nowUtc)
    {
        try
        {
            using var stream = SharedFile.Open(path);
            Interlocked.Increment(ref _diskReads);

            var streamLength = stream.Length;
            if (state.Initialized && streamLength < state.ByteOffset)
            {
                state.Reset();
            }

            if (state.ByteOffset > 0)
            {
                stream.Seek(state.ByteOffset, SeekOrigin.Begin);
            }

            var buffer = new byte[ReadBufferBytes];
            using var pending = new MemoryStream();
            var skippingOversized = false;
            long skippedBytes = 0;

            while (true)
            {
                var read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;

                var chunkStart = 0;
                if (skippingOversized)
                {
                    var nlInSkip = Array.IndexOf(buffer, (byte)'\n', 0, read);
                    if (nlInSkip < 0)
                    {
                        skippedBytes += read;
                        continue;
                    }
                    state.ByteOffset += skippedBytes + nlInSkip + 1;
                    skippingOversized = false;
                    skippedBytes = 0;
                    chunkStart = nlInSkip + 1;
                    if (chunkStart >= read) continue;
                }

                pending.Write(buffer, chunkStart, read - chunkStart);

                var raw = pending.GetBuffer();
                var total = (int)pending.Length;
                var consumed = 0;

                while (consumed < total)
                {
                    var nl = Array.IndexOf(raw, (byte)'\n', consumed, total - consumed);
                    if (nl < 0) break;

                    var lineStart = consumed;
                    var lineEnd = nl;
                    if (lineEnd > lineStart && raw[lineEnd - 1] == (byte)'\r') lineEnd--;

                    // Strip UTF-8 BOM at the very start of the file without altering raw ByteOffset accounting.
                    if (state.ByteOffset == 0 && lineEnd - lineStart >= 3
                        && raw[lineStart] == 0xEF && raw[lineStart + 1] == 0xBB && raw[lineStart + 2] == 0xBF)
                    {
                        lineStart += 3;
                    }

                    var lineLength = lineEnd - lineStart;
                    if (lineLength > 0 && lineLength <= MaxLineBytes)
                    {
                        ProcessLine(sessionId, new ReadOnlyMemory<byte>(raw, lineStart, lineLength), state, nowUtc);
                    }

                    var rawConsumed = (nl - consumed) + 1;
                    state.ByteOffset += rawConsumed;
                    consumed = nl + 1;
                }

                var remaining = total - consumed;
                if (remaining > MaxLineBytes)
                {
                    // Stream-skip oversized lines (> 4 MB) until '\n' without holding unbounded RAM.
                    skippingOversized = true;
                    skippedBytes = remaining;
                    pending.SetLength(0);
                }
                else if (consumed > 0)
                {
                    if (remaining > 0)
                    {
                        Buffer.BlockCopy(raw, consumed, raw, 0, remaining);
                    }
                    pending.SetLength(remaining);
                }
            }

            state.Initialized = true;
            state.LastWriteTicksUtc = facts.WriteTicks;
            state.Length = Math.Max(facts.Length, streamLength);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Tolerate transient sharing/rotation faults; next poll retries from ByteOffset.
        }
    }

    private static void ProcessLine(string sessionId, ReadOnlyMemory<byte> utf8Line, FileState state, DateTimeOffset nowUtc)
    {
        var span = utf8Line.Span;
        if (!ShouldParseLine(span, state)) return;

        JsonDocument? doc;
        try
        {
            doc = JsonDocument.Parse(utf8Line);
        }
        catch (JsonException)
        {
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;

            var source = Jsonl.GetString(root, "source");
            var type = Jsonl.GetString(root, "type");
            var status = Jsonl.GetString(root, "status");

            if (!state.FirstSourceChecked)
            {
                state.FirstSourceChecked = true;
                state.FirstSourceIsSystemSdk = string.Equals(source, "SYSTEM_SDK", StringComparison.Ordinal);
            }

            if (string.Equals(source, "USER_EXPLICIT", StringComparison.Ordinal)
                || string.Equals(type, "USER_INPUT", StringComparison.Ordinal))
            {
                state.SeenUserInput = true;
                // A fresh user turn supersedes any unanswered earlier wakeup and any
                // leftover tool-call slots, while preserving LastWakeupReplyKey intact.
                state.LastWakeupStep = null;
                state.PendingToolCalls.Clear();
                return;
            }

            var stepIndex = TryGetStepIndex(root);
            var createdAtUtc = TryGetCreatedAtUtc(root);

            if (string.Equals(source, "MODEL", StringComparison.Ordinal))
            {
                if (string.Equals(type, "PLANNER_RESPONSE", StringComparison.Ordinal))
                {
                    HandlePlannerResponse(sessionId, root, status, stepIndex, createdAtUtc, state, nowUtc);
                }
                else if (string.Equals(type, "GENERIC", StringComparison.Ordinal))
                {
                    HandleGenericStep(root, status, createdAtUtc, state, nowUtc);
                }
            }
            else if (string.Equals(source, "SYSTEM", StringComparison.Ordinal)
                && string.Equals(type, "SYSTEM_MESSAGE", StringComparison.Ordinal))
            {
                HandleSystemMessage(root, stepIndex, createdAtUtc, state, nowUtc);
            }
        }
    }

    private static bool ShouldParseLine(ReadOnlySpan<byte> line, FileState state)
    {
        if (!state.FirstSourceChecked) return true;
        if ((!state.SeenUserInput || state.LastWakeupStep is not null || state.PendingToolCalls.Count > 0)
            && (line.IndexOf("USER_EXPLICIT"u8) >= 0 || line.IndexOf("USER_INPUT"u8) >= 0))
        {
            return true;
        }
        if (line.IndexOf("PLANNER_RESPONSE"u8) >= 0) return true;
        if (line.IndexOf("SYSTEM_MESSAGE"u8) >= 0) return true;
        if (line.IndexOf("GENERIC"u8) >= 0)
        {
            if (state.PendingToolCalls.Count > 0) return true;
            if (line.IndexOf("background task with task id:"u8) >= 0) return true;
        }
        return false;
    }

    private static void HandlePlannerResponse(
        string sessionId,
        JsonElement root,
        string? status,
        int? stepIndex,
        DateTime? createdAtUtc,
        FileState state,
        DateTimeOffset nowUtc)
    {
        if (string.Equals(status, "ERROR", StringComparison.Ordinal)) return;

        var hasToolCalls = false;
        if (root.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array && calls.GetArrayLength() > 0)
        {
            hasToolCalls = true;
            var batchSlots = new List<PendingToolCall>();
            var batchHasKill = false;

            foreach (var call in calls.EnumerateArray())
            {
                if (call.ValueKind != JsonValueKind.Object) continue;
                var name = Jsonl.GetString(call, "name");
                if (string.IsNullOrEmpty(name)) continue;

                var callId = Jsonl.GetString(call, "id")
                    ?? Jsonl.GetString(call, "call_id")
                    ?? Jsonl.GetString(call, "tool_call_id");
                string? killTaskId = null;

                if (MatchesToolName(name, "schedule"))
                {
                    if (TryExtractScheduleArgs(call) is { } scheduleArgs)
                    {
                        if (scheduleArgs.HasCron) EnqueueBounded(state.PendingCronArgs, scheduleArgs);
                        else EnqueueBounded(state.PendingTimerArgs, scheduleArgs);
                    }
                }
                else if (MatchesToolName(name, "manage_task"))
                {
                    if (TryExtractKillTaskId(call) is { Length: > 0 } extractedKillId)
                    {
                        killTaskId = extractedKillId;
                        batchHasKill = true;
                    }
                }

                batchSlots.Add(new PendingToolCall(callId, killTaskId));
            }

            if (batchHasKill)
            {
                foreach (var slot in batchSlots)
                {
                    AddBounded(state.PendingToolCalls, slot);
                }
            }
        }

        if (!hasToolCalls && string.Equals(status, "DONE", StringComparison.Ordinal))
        {
            state.PendingToolCalls.Clear();
            if (state.LastWakeupStep is { } wakeupStep
                && stepIndex is { } replyStep
                && replyStep > wakeupStep
                && !string.IsNullOrWhiteSpace(Jsonl.GetString(root, "content")))
            {
                state.LastWakeupReplyStep = replyStep;
                state.LastWakeupReplyKey = $"ag-wakeup:{sessionId}:{wakeupStep}:{replyStep}";
                state.LastWakeupReplyAtUtc = createdAtUtc ?? nowUtc.UtcDateTime;
                state.LastWakeupReplyKind = state.LastWakeupKind;
                state.LastWakeupStep = null;
            }
        }
    }

    private static void HandleGenericStep(
        JsonElement root,
        string? status,
        DateTime? createdAtUtc,
        FileState state,
        DateTimeOffset nowUtc)
    {
        var content = Jsonl.GetString(root, "content");
        var stepCallId = Jsonl.GetString(root, "tool_call_id") ?? Jsonl.GetString(root, "call_id");

        if (string.Equals(status, "RUNNING", StringComparison.Ordinal))
        {
            if (state.PendingToolCalls.Count > 0)
            {
                ConsumePendingToolCall(state.PendingToolCalls, stepCallId, content, allowKillSlot: false);
            }

            if (string.IsNullOrEmpty(content)) return;
            var taskId = TryExtractBackgroundTaskId(content);
            if (string.IsNullOrEmpty(taskId)) return;

            var kind = ParseTaskKind(content);
            double? durationSeconds = null;
            int? maxIterations = null;
            var isDaemon = false;
            if (kind == AntigravityScheduledTaskKind.Cron && state.PendingCronArgs.Count > 0)
            {
                var cronArgs = state.PendingCronArgs.Dequeue();
                maxIterations = cronArgs.MaxIterations;
                isDaemon = cronArgs.IsDaemon;
            }
            else if (kind == AntigravityScheduledTaskKind.Timer && state.PendingTimerArgs.Count > 0)
            {
                var timerArgs = state.PendingTimerArgs.Dequeue();
                durationSeconds = timerArgs.DurationSeconds;
            }

            state.ActiveTasks[taskId] = new TrackedTask(
                taskId,
                kind,
                createdAtUtc ?? nowUtc.UtcDateTime,
                durationSeconds,
                maxIterations,
                isDaemon);
            return;
        }

        if (state.PendingToolCalls.Count == 0) return;

        if (string.Equals(status, "DONE", StringComparison.Ordinal))
        {
            var slot = ConsumePendingToolCall(state.PendingToolCalls, stepCallId, content, allowKillSlot: true);
            if (slot?.KillTaskId is { Length: > 0 } killId)
            {
                state.ActiveTasks.Remove(killId);
            }
        }
        else if (string.Equals(status, "ERROR", StringComparison.Ordinal))
        {
            // Discard only the matching/next tool-call slot; never remove ActiveTasks on ERROR.
            ConsumePendingToolCall(state.PendingToolCalls, stepCallId, content, allowKillSlot: true);
        }
    }

    private static PendingToolCall? ConsumePendingToolCall(
        List<PendingToolCall> slots, string? stepCallId, string? content, bool allowKillSlot)
    {
        if (slots.Count == 0) return null;

        // 1. Exact match by tool_call_id when available.
        if (!string.IsNullOrEmpty(stepCallId))
        {
            for (var i = 0; i < slots.Count; i++)
            {
                if (string.Equals(slots[i].CallId, stepCallId, StringComparison.Ordinal)
                    && (allowKillSlot || slots[i].KillTaskId is null))
                {
                    var matched = slots[i];
                    slots.RemoveAt(i);
                    return matched;
                }
            }
        }

        // 2. Exact match by KillTaskId mentioned inside step content (DONE/ERROR only).
        if (allowKillSlot && !string.IsNullOrEmpty(content))
        {
            for (var i = 0; i < slots.Count; i++)
            {
                if (slots[i].KillTaskId is { Length: > 0 } kid
                    && content.IndexOf(kid, StringComparison.Ordinal) >= 0)
                {
                    var matched = slots[i];
                    slots.RemoveAt(i);
                    return matched;
                }
            }
        }

        // 3. Fallback: consume earliest eligible slot in call order.
        for (var i = 0; i < slots.Count; i++)
        {
            if (allowKillSlot || slots[i].KillTaskId is null)
            {
                var matched = slots[i];
                slots.RemoveAt(i);
                return matched;
            }
        }

        return null;
    }

    private static void HandleSystemMessage(
        JsonElement root,
        int? stepIndex,
        DateTime? createdAtUtc,
        FileState state,
        DateTimeOffset nowUtc)
    {
        var content = Jsonl.GetString(root, "content");
        if (string.IsNullOrEmpty(content)) return;

        // 防线 2：AGY 语言服务器重启时会向会话写入清空通知，所有非 IsDaemon 任务与残留挂起项立即失效。
        // 仅在无 [Message] 信封或信封头无 sender= / sender=system 时触发，防止 subagent/swarm 消息正文引用误清空。
        if (IsSystemServerRestartNotice(content))
        {
            var toRemove = new List<string>();
            foreach (var kv in state.ActiveTasks)
            {
                if (!kv.Value.IsDaemon) toRemove.Add(kv.Key);
            }
            foreach (var id in toRemove) state.ActiveTasks.Remove(id);
            state.PendingCronArgs.Clear();
            state.PendingTimerArgs.Clear();
            state.PendingToolCalls.Clear();
            state.LastWakeupStep = null;
            state.LastWakeupKind = AntigravityWakeupKind.None;
        }

        if (content.IndexOf("[Message]", StringComparison.Ordinal) < 0)
        {
            return;
        }

        var pos = 0;
        while (pos < content.Length)
        {
            var msgIdx = content.IndexOf("[Message]", pos, StringComparison.Ordinal);
            if (msgIdx < 0) break;

            var headerStart = msgIdx + "[Message]".Length;
            var nextMsg = content.IndexOf("[Message]", headerStart, StringComparison.Ordinal);
            var blockEnd = nextMsg >= 0 ? nextMsg : content.Length;
            var contentField = content.IndexOf("content=", headerStart, blockEnd - headerStart, StringComparison.Ordinal);
            var headerEnd = contentField >= 0 ? contentField : blockEnd;
            pos = blockEnd;

            // Only extract sender= from the [Message] envelope header (before content=)
            // so quoted logs/code inside the message body can never spoof a task wakeup.
            var senderIdx = content.IndexOf("sender=", headerStart, headerEnd - headerStart, StringComparison.Ordinal);
            if (senderIdx < 0) continue;

            var start = senderIdx + "sender=".Length;
            var end = start;
            while (end < headerEnd && !char.IsWhiteSpace(content[end]) && content[end] is not (']' or ',' or ';'))
                end++;
            if (end <= start) continue;

            var senderId = content[start..end];
            AntigravityWakeupKind wakeupKind;
            if (state.ActiveTasks.TryGetValue(senderId, out var tracked))
            {
                var heartbeatAt = createdAtUtc ?? nowUtc.UtcDateTime;
                if (heartbeatAt > tracked.LastHeartbeatUtc)
                {
                    tracked.LastHeartbeatUtc = heartbeatAt;
                }

                wakeupKind = tracked.Kind is AntigravityScheduledTaskKind.Cron or AntigravityScheduledTaskKind.Timer
                    ? AntigravityWakeupKind.Scheduled
                    : AntigravityWakeupKind.BackgroundTask;

                if (tracked.Kind == AntigravityScheduledTaskKind.Cron)
                {
                    tracked.TriggerCount++;
                    if (tracked.MaxIterations is { } max && max > 0 && tracked.TriggerCount >= max)
                    {
                        state.ActiveTasks.Remove(senderId);
                    }
                }
                else
                {
                    state.ActiveTasks.Remove(senderId);
                }
            }
            else if (IsTaskSenderFormat(senderId))
            {
                var blockSlice = content.AsSpan(headerStart, blockEnd - headerStart);
                wakeupKind = blockSlice.IndexOf("Cron:", StringComparison.OrdinalIgnoreCase) >= 0
                    || blockSlice.IndexOf("Timer:", StringComparison.OrdinalIgnoreCase) >= 0
                    ? AntigravityWakeupKind.Scheduled
                    : AntigravityWakeupKind.BackgroundTask;
            }
            else
            {
                continue;
            }

            if (stepIndex is { } step)
            {
                state.LastWakeupStep = step;
                state.LastWakeupKind = wakeupKind;
            }
        }
    }

    private static int FindNextEnvelope(string content, int startIndex)
    {
        var search = startIndex;
        while (search < content.Length)
        {
            var idx = content.IndexOf("[Message]", search, StringComparison.Ordinal);
            if (idx < 0) return -1;
            var after = idx + "[Message]".Length;
            var atLineStart = idx == 0 || content[idx - 1] == '\n';
            if (atLineStart && after < content.Length)
            {
                var rest = content.AsSpan(after);
                if (rest.StartsWith(" timestamp=", StringComparison.Ordinal)
                    || rest.StartsWith(" sender=", StringComparison.Ordinal))
                {
                    return idx;
                }
            }
            search = after;
        }
        return -1;
    }

    private static bool IsSystemServerRestartNotice(string content)
    {
        if (content.IndexOf(ServerRestartMarker, StringComparison.OrdinalIgnoreCase) < 0)
            return false;

        var firstEnvelope = FindNextEnvelope(content, 0);
        if (firstEnvelope < 0)
            return true;

        // 首个真实信封之前的前导纯文本若含重启通知，同样生效。
        if (firstEnvelope > 0
            && content.IndexOf(ServerRestartMarker, 0, firstEnvelope, StringComparison.OrdinalIgnoreCase) >= 0)
        {
            return true;
        }

        var pos = firstEnvelope;
        while (pos >= 0 && pos < content.Length)
        {
            var headerStart = pos + "[Message]".Length;
            var nextEnvelope = FindNextEnvelope(content, headerStart);
            var blockEnd = nextEnvelope >= 0 ? nextEnvelope : content.Length;
            pos = nextEnvelope;

            // 真实信封块内严格 fail-closed：必须有 sender=system 且在 content= 正文内命中重启短语。
            var contentField = content.IndexOf("content=", headerStart, blockEnd - headerStart, StringComparison.Ordinal);
            if (contentField < 0) continue;

            var bodyStart = contentField + "content=".Length;
            if (content.IndexOf(ServerRestartMarker, bodyStart, blockEnd - bodyStart, StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            var senderIdx = content.IndexOf("sender=", headerStart, contentField - headerStart, StringComparison.Ordinal);
            if (senderIdx < 0) continue;

            var start = senderIdx + "sender=".Length;
            var end = start;
            while (end < contentField && !char.IsWhiteSpace(content[end]) && content[end] is not (']' or ',' or ';'))
                end++;
            if (end <= start) continue;

            if (string.Equals(content[start..end], "system", StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static AntigravityScheduleSnapshot BuildSnapshot(
        FileState state,
        DateTimeOffset nowUtc,
        DateTime? hostStartedAtUtc = null,
        bool hostRunning = true)
    {
        if (state.FirstSourceIsSystemSdk && !state.SeenUserInput)
        {
            return AntigravityScheduleSnapshot.Empty;
        }

        var activeCount = 0;
        var utcNow = nowUtc.UtcDateTime;
        foreach (var task in state.ActiveTasks.Values)
        {
            if (IsActiveAt(task, utcNow, hostStartedAtUtc, hostRunning)) activeCount++;
        }

        return new AntigravityScheduleSnapshot(
            ActiveTaskCount: activeCount,
            HasActiveTasks: activeCount > 0,
            WakeupReplyKey: state.LastWakeupReplyKey,
            WakeupReplyAtUtc: state.LastWakeupReplyAtUtc,
            WakeupReplyKind: state.LastWakeupReplyKind);
    }

    private static bool IsActiveAt(
        TrackedTask task,
        DateTime nowUtc,
        DateTime? hostStartedAtUtc = null,
        bool hostRunning = true)
    {
        if (!hostRunning) return false;

        // 防线 1：AGY 启动时间硬门禁，早于当前宿主启动时间（留 5s 精度/微偏容差）的非 IsDaemon 历史任务一律失效。
        if (!task.IsDaemon && hostStartedAtUtc is { } hostStart)
        {
            var hostStartUtc = hostStart.Kind == DateTimeKind.Local ? hostStart.ToUniversalTime() : hostStart;
            if (task.CreatedAtUtc < hostStartUtc - HostStartSkewGrace) return false;
        }

        // 防线 4：僵尸保鲜退场兜底，仅依据真实心跳时间，避免普通对话写入复活冷/已归档会话的死 Cron。
        switch (task.Kind)
        {
            case AntigravityScheduledTaskKind.Timer:
                if (task.DurationSeconds is { } duration && duration >= 0)
                {
                    var expiresAtUtc = task.CreatedAtUtc.AddSeconds(duration) + TimerExpiryGrace;
                    if (nowUtc > expiresAtUtc) return false;
                }
                else if (nowUtc - task.LastHeartbeatUtc > MaxBackgroundTaskLifetime)
                {
                    return false;
                }
                return true;

            case AntigravityScheduledTaskKind.BackgroundTask:
                return nowUtc - task.LastHeartbeatUtc <= MaxBackgroundTaskLifetime;

            case AntigravityScheduledTaskKind.Cron:
                return nowUtc - task.LastHeartbeatUtc <= MaxCronIdleLifetime;

            default:
                return true;
        }
    }

    private static void EnqueueBounded<T>(Queue<T> queue, T item)
    {
        while (queue.Count >= PendingQueueCap) queue.Dequeue();
        queue.Enqueue(item);
    }

    private static void AddBounded<T>(List<T> list, T item)
    {
        while (list.Count >= PendingQueueCap) list.RemoveAt(0);
        list.Add(item);
    }

    private static bool MatchesToolName(string actual, string expected) =>
        string.Equals(actual, expected, StringComparison.Ordinal)
        || actual.EndsWith(":" + expected, StringComparison.Ordinal);

    private static PendingScheduleArgs? TryExtractScheduleArgs(JsonElement call)
    {
        if (TryGetArgsObject(call, out var args, out var owned))
        {
            using (owned)
            {
                var cron = Jsonl.GetString(args, "CronExpression") ?? Jsonl.GetString(args, "cron_expression");
                var duration = Jsonl.GetDouble(args, "DurationSeconds") ?? Jsonl.GetDouble(args, "duration_seconds");
                var maxLong = Jsonl.GetLong(args, "MaxIterations") ?? Jsonl.GetLong(args, "max_iterations");
                var condition = Jsonl.GetString(args, "TimerCondition") ?? Jsonl.GetString(args, "timer_condition");
                var isDaemon = Jsonl.GetBool(args, "IsDaemon") ?? Jsonl.GetBool(args, "is_daemon") ?? false;
                var hasCron = !string.IsNullOrWhiteSpace(cron);
                return new PendingScheduleArgs(
                    HasCron: hasCron,
                    DurationSeconds: duration,
                    MaxIterations: maxLong is { } l and > 0 and <= int.MaxValue ? (int)l : null,
                    HasTimerCondition: !string.IsNullOrWhiteSpace(condition),
                    IsDaemon: hasCron && isDaemon);
            }
        }
        return null;
    }

    private static string? TryExtractKillTaskId(JsonElement call)
    {
        if (!TryGetArgsObject(call, out var args, out var owned)) return null;
        using (owned)
        {
            var action = Jsonl.GetString(args, "Action") ?? Jsonl.GetString(args, "action");
            if (!string.Equals(action, "kill", StringComparison.OrdinalIgnoreCase)) return null;
            var taskId = (Jsonl.GetString(args, "TaskId") ?? Jsonl.GetString(args, "task_id"))?.Trim();
            return string.IsNullOrEmpty(taskId) ? null : taskId;
        }
    }

    private static bool TryGetArgsObject(JsonElement call, out JsonElement args, out JsonDocument? owned)
    {
        owned = null;
        foreach (var prop in new[] { "args", "arguments" })
        {
            if (!call.TryGetProperty(prop, out var raw)) continue;
            if (raw.ValueKind == JsonValueKind.Object)
            {
                args = raw;
                return true;
            }
            if (raw.ValueKind == JsonValueKind.String && raw.GetString() is { Length: > 0 } json)
            {
                owned = Jsonl.TryParseLine(json);
                if (owned is not null && owned.RootElement.ValueKind == JsonValueKind.Object)
                {
                    args = owned.RootElement;
                    return true;
                }
                owned?.Dispose();
                owned = null;
            }
        }
        args = default;
        return false;
    }

    private static string? TryExtractBackgroundTaskId(string content)
    {
        var idx = content.IndexOf(BackgroundTaskPrefix, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var pos = idx + BackgroundTaskPrefix.Length;
        while (pos < content.Length && (content[pos] == ' ' || content[pos] == '\t' || content[pos] == '`' || content[pos] == '"'))
            pos++;
        var start = pos;
        while (pos < content.Length && !char.IsWhiteSpace(content[pos])
            && content[pos] is not (',' or ';' or ')' or ']' or '`' or '"'))
            pos++;
        var raw = content[start..pos].TrimEnd('.');
        return raw.Length > 0 ? raw : null;
    }

    private static AntigravityScheduledTaskKind ParseTaskKind(string content)
    {
        var idx = content.IndexOf(TaskDescriptionMarker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return AntigravityScheduledTaskKind.BackgroundTask;
        var rest = content.AsSpan(idx + TaskDescriptionMarker.Length).TrimStart();
        if (rest.StartsWith("Cron:", StringComparison.OrdinalIgnoreCase)) return AntigravityScheduledTaskKind.Cron;
        if (rest.StartsWith("Timer:", StringComparison.OrdinalIgnoreCase)) return AntigravityScheduledTaskKind.Timer;
        return AntigravityScheduledTaskKind.BackgroundTask;
    }

    internal static bool IsTaskSenderFormat(string senderId)
    {
        var marker = senderId.IndexOf("/task-", StringComparison.Ordinal);
        if (marker <= 0) return false;
        // Prefix must not contain another slash or whitespace.
        for (var i = 0; i < marker; i++)
        {
            if (senderId[i] == '/' || char.IsWhiteSpace(senderId[i])) return false;
        }
        var digitsStart = marker + "/task-".Length;
        if (digitsStart >= senderId.Length) return false;
        for (var i = digitsStart; i < senderId.Length; i++)
        {
            if (!char.IsAsciiDigit(senderId[i])) return false;
        }
        return true;
    }

    private static int? TryGetStepIndex(JsonElement root)
    {
        if (root.TryGetProperty("step_index", out var step) && step.ValueKind == JsonValueKind.Number && step.TryGetInt32(out var idx))
            return idx;
        return null;
    }

    private static DateTime? TryGetCreatedAtUtc(JsonElement root)
    {
        if (!root.TryGetProperty("created_at", out var created)) return null;
        if (created.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(created.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var iso))
        {
            return iso.UtcDateTime;
        }
        if (created.ValueKind == JsonValueKind.Number && created.TryGetDouble(out var seconds))
        {
            var dto = seconds > 100_000_000_000d
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)seconds)
                : DateTimeOffset.FromUnixTimeSeconds((long)seconds);
            return dto.UtcDateTime;
        }
        return null;
    }

    private sealed record PendingScheduleArgs(
        bool HasCron,
        double? DurationSeconds,
        int? MaxIterations,
        bool HasTimerCondition,
        bool IsDaemon);

    private sealed record PendingToolCall(string? CallId, string? KillTaskId);

    private sealed class TrackedTask(
        string taskId,
        AntigravityScheduledTaskKind kind,
        DateTime createdAtUtc,
        double? durationSeconds,
        int? maxIterations,
        bool isDaemon)
    {
        public string TaskId { get; } = taskId;
        public AntigravityScheduledTaskKind Kind { get; } = kind;
        public DateTime CreatedAtUtc { get; } = createdAtUtc;
        public double? DurationSeconds { get; } = durationSeconds;
        public int? MaxIterations { get; } = maxIterations;
        public bool IsDaemon { get; } = isDaemon;
        public DateTime LastHeartbeatUtc { get; set; } = createdAtUtc;
        public int TriggerCount { get; set; }
    }

    private sealed class FileState
    {
        public bool Initialized;
        public long LastTouchedTick;
        public long LastWriteTicksUtc;
        public long Length;
        public long ByteOffset;
        public readonly Dictionary<string, TrackedTask> ActiveTasks = new(StringComparer.Ordinal);
        public readonly Queue<PendingScheduleArgs> PendingCronArgs = new();
        public readonly Queue<PendingScheduleArgs> PendingTimerArgs = new();
        public readonly List<PendingToolCall> PendingToolCalls = new();
        public int? LastWakeupStep;
        public AntigravityWakeupKind LastWakeupKind;
        public int? LastWakeupReplyStep;
        public string? LastWakeupReplyKey;
        public DateTime? LastWakeupReplyAtUtc;
        public AntigravityWakeupKind LastWakeupReplyKind;
        public bool FirstSourceChecked;
        public bool FirstSourceIsSystemSdk;
        public bool SeenUserInput;

        public void Reset()
        {
            Initialized = false;
            LastWriteTicksUtc = 0;
            Length = 0;
            ByteOffset = 0;
            ActiveTasks.Clear();
            PendingCronArgs.Clear();
            PendingTimerArgs.Clear();
            PendingToolCalls.Clear();
            LastWakeupStep = null;
            LastWakeupKind = AntigravityWakeupKind.None;
            LastWakeupReplyStep = null;
            LastWakeupReplyKey = null;
            LastWakeupReplyAtUtc = null;
            LastWakeupReplyKind = AntigravityWakeupKind.None;
            FirstSourceChecked = false;
            FirstSourceIsSystemSdk = false;
            SeenUserInput = false;
        }
    }
}
