using System.Globalization;
using System.Text.Json;

namespace AgentIsland.Core;

internal sealed class AckWatermarkStoreDto
{
    public int Version { get; set; } = 1;
    public List<AckWatermarkEntry> Entries { get; set; } = new();
}

internal sealed class AckWatermarkEntry
{
    public string Key { get; set; } = "";
    public DateTimeOffset AckedAtUtc { get; set; }
}

/// 本地零侵入已阅水印存储：仅在 Limen 自己的数据目录记录已勾选的等待水印
/// （`host|sessionId|watermark`），绝不写入任何宿主的会话文件或数据库。
/// 水印随新一轮回复/新唤醒严格变化，因此自动解除已阅状态。
public sealed class WaitingAckStore
{
    public const int MaxEntries = 256;
    public static readonly TimeSpan EntryTtl = TimeSpan.FromDays(14);

    public static WaitingAckStore Shared { get; } = new();

    /// Test seam: explicit override file path. When unset while Preferences.FileOverride is set,
    /// automatically colocates beside the overridden settings file to prevent tests from touching real AppData.
    internal static string? FileOverride;

    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly string? _instanceFileOverride;
    private Dictionary<string, DateTimeOffset> _entries = new(StringComparer.Ordinal);
    private string? _loadedPath;
    private long _generation;

    public event Action? Changed;

    private WaitingAckStore()
        : this(null, null)
    {
    }

    internal WaitingAckStore(Func<DateTimeOffset>? clock = null, string? fileOverride = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _instanceFileOverride = fileOverride;
    }

    internal long Generation => Interlocked.Read(ref _generation);

    /// Test seam: drops cached entries on Shared so the next call reloads from disk.
    internal static void Forget() => Shared.ResetCache();

    internal void ResetCache()
    {
        lock (_gate)
        {
            _entries = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            _loadedPath = null;
            Interlocked.Increment(ref _generation);
        }
    }

    internal string ResolveFilePath()
    {
        if (!string.IsNullOrWhiteSpace(_instanceFileOverride)) return _instanceFileOverride;
        if (!string.IsNullOrWhiteSpace(FileOverride)) return FileOverride;
        if (Preferences.FileOverride is { Length: > 0 } pf && Path.GetDirectoryName(pf) is { Length: > 0 } dir)
            return Path.Combine(dir, "ack-watermarks.v1.json");
        return IslandPaths.AckWatermarksFile;
    }

    /// Computes a stable watermark string for a session that can be locally acknowledged.
    /// Returns null for errors (`TurnFailed` / NetworkTrouble / AuthRequired) and plain `Working` / `Idle` sessions.
    public static string? ComputeWatermark(ScannedSession session)
    {
        if (session.Status is ActivityState.Working or ActivityState.NetworkTrouble
            && session.PendingPrompt is { Phase: AgentPhase.Asking or AgentPhase.Approving } pp)
        {
            return PromptWatermark(session, pp);
        }
        if (session.Status == ActivityState.NeedsYou && !session.TurnFailed)
            return TurnWatermark(session);
        if (session.Status == ActivityState.Idle)
        {
            if (session.UnreadMail.Count > 0) return MailWatermark(session);
            if (session.HasScheduledWaiting || session.ScheduledTaskCount > 0) return ScheduledWatermark(session);
        }
        return null;
    }

    /// Encodes the full ack key `hostId|sessionId|watermarkKey` for UI / bridge round-tripping.
    public static string? AckKeyFor(ScannedSession session)
    {
        var watermark = ComputeWatermark(session);
        return string.IsNullOrEmpty(watermark) ? null : FormatAckKey(session, watermark);
    }

    /// Explicit ack key for a ScheduledWaiting fallback row (even when the underlying session
    /// still carries an aged NeedsYou / TurnFailed / AuthRequired status).
    public static string? ScheduledAckKeyFor(ScannedSession session) =>
        session.HasScheduledWaiting || session.ScheduledTaskCount > 0
            ? FormatAckKey(session, ScheduledWatermark(session))
            : null;

    /// Explicit ack key for a Mail fallback row (even when the underlying session
    /// still carries an aged NeedsYou / TurnFailed / AuthRequired status).
    public static string? MailAckKeyFor(ScannedSession session) =>
        session.UnreadMail.Count > 0
            ? FormatAckKey(session, MailWatermark(session))
            : null;

    internal static string FormatAckKey(ScannedSession session, string watermark) =>
        $"{session.Tool.RawValue()}|{session.SessionId}|{watermark}";

    internal static string TurnWatermark(ScannedSession session) =>
        $"turn:{session.TurnKey ?? session.Modified.UtcTicks.ToString(CultureInfo.InvariantCulture)}";

    internal static string ScheduledWatermark(ScannedSession session) =>
        session.ScheduledReplyKey is { Length: > 0 } key
            ? $"sched:{key}"
            : $"sched:{session.TurnKey ?? session.Modified.UtcTicks.ToString(CultureInfo.InvariantCulture)}:{session.ScheduledTaskCount.ToString(CultureInfo.InvariantCulture)}";

    internal static string MailWatermark(ScannedSession session)
    {
        var last = session.UnreadMail[^1];
        return $"mail:{session.UnreadMail.Count.ToString(CultureInfo.InvariantCulture)}:{last.Name}:{last.At.UtcTicks.ToString(CultureInfo.InvariantCulture)}";
    }

    internal static string PromptWatermark(ScannedSession session, PhaseReading prompt)
    {
        var ticks = prompt.At is { } at ? at.UtcTicks.ToString(CultureInfo.InvariantCulture) : "0";
        return $"prompt:{prompt.Phase}:{ticks}:{session.TurnKey ?? ""}";
    }

    /// Marks an ack key as read, persisting atomically and notifying listeners.
    public bool Ack(string? ackKey)
    {
        if (string.IsNullOrWhiteSpace(ackKey)) return false;
        var key = ackKey.Trim();
        var now = _clock();
        lock (_gate)
        {
            EnsureLoadedLocked(now);
            PruneLocked(now);
            _entries[key] = now;
            TrimToCapLocked();
            SaveLocked();
            Interlocked.Increment(ref _generation);
        }
        Changed?.Invoke();
        return true;
    }

    /// True when the given ack key has been acknowledged and is still within EntryTtl.
    public bool IsAcked(string? ackKey)
    {
        if (string.IsNullOrWhiteSpace(ackKey)) return false;
        var key = ackKey.Trim();
        var now = _clock();
        lock (_gate)
        {
            EnsureLoadedLocked(now);
            if (!_entries.TryGetValue(key, out var ackedAt)) return false;
            if (now - ackedAt > EntryTtl)
            {
                _entries.Remove(key);
                return false;
            }
            return true;
        }
    }

    public bool IsAcked(ScannedSession session) =>
        AckKeyFor(session) is { } key && IsAcked(key);

    /// Losslessly projects a raw session by downgrading any acknowledged waiting dimension
    /// without disturbing active Working/Thinking sessions or Error/TurnFailed states.
    public ScannedSession Project(ScannedSession session)
    {
        var current = session;
        if (current.Status is ActivityState.Working or ActivityState.NetworkTrouble
            && current.PendingPrompt is { Phase: AgentPhase.Asking or AgentPhase.Approving } pp)
        {
            if (IsAcked(FormatAckKey(current, PromptWatermark(current, pp))))
                current = current with { PendingPrompt = null, PromptAcked = true };
        }

        if (current.Status == ActivityState.NeedsYou && !current.TurnFailed)
        {
            if (IsAcked(FormatAckKey(current, TurnWatermark(current))))
                current = current with { Status = ActivityState.Idle };
        }

        if (current.UnreadMail.Count > 0 && IsAcked(FormatAckKey(current, MailWatermark(current))))
            current = current with { UnreadMail = Array.Empty<MailFile>() };
        if ((current.HasScheduledWaiting || current.ScheduledTaskCount > 0)
            && IsAcked(FormatAckKey(current, ScheduledWatermark(current))))
        {
            current = current with { HasScheduledWaiting = false, ScheduledTaskCount = 0 };
        }

        return current;
    }

    public List<ScannedSession> ProjectAll(IReadOnlyList<ScannedSession> sessions)
    {
        var output = new List<ScannedSession>(sessions.Count);
        for (var i = 0; i < sessions.Count; i++) output.Add(Project(sessions[i]));
        return output;
    }

    internal int CountForTests()
    {
        var now = _clock();
        lock (_gate)
        {
            EnsureLoadedLocked(now);
            PruneLocked(now);
            return _entries.Count;
        }
    }

    private void EnsureLoadedLocked(DateTimeOffset now)
    {
        var path = ResolveFilePath();
        if (string.Equals(_loadedPath, path, StringComparison.Ordinal)) return;
        _loadedPath = path;
        _entries = LoadFromDisk(path, now);
    }

    private static Dictionary<string, DateTimeOffset> LoadFromDisk(string path, DateTimeOffset now)
    {
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        try
        {
            if (!File.Exists(path)) return result;
            var raw = File.ReadAllText(path);
            var dto = JsonSerializer.Deserialize(raw, CoreJson.Default.AckWatermarks);
            if (dto?.Entries is not { Count: > 0 } entries) return result;
            foreach (var entry in entries)
            {
                if (string.IsNullOrWhiteSpace(entry.Key)) continue;
                if (now - entry.AckedAtUtc > EntryTtl) continue;
                if (!result.TryGetValue(entry.Key, out var existing) || entry.AckedAtUtc > existing)
                    result[entry.Key] = entry.AckedAtUtc;
            }
            if (result.Count > MaxEntries)
            {
                var kept = result
                    .OrderByDescending(kv => kv.Value)
                    .Take(MaxEntries)
                    .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                return kept;
            }
            return result;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            // Corrupted or unreadable ack store gracefully degrades to empty.
            return new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        }
    }

    private void PruneLocked(DateTimeOffset now)
    {
        if (_entries.Count == 0) return;
        List<string>? expired = null;
        foreach (var (key, at) in _entries)
        {
            if (now - at > EntryTtl) (expired ??= new List<string>()).Add(key);
        }
        if (expired is not null)
        {
            foreach (var key in expired) _entries.Remove(key);
        }
    }

    private void TrimToCapLocked()
    {
        if (_entries.Count <= MaxEntries) return;
        var toRemove = _entries
            .OrderBy(kv => kv.Value)
            .Take(_entries.Count - MaxEntries)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var key in toRemove) _entries.Remove(key);
    }

    private void SaveLocked()
    {
        var tmp = string.Empty;
        try
        {
            var path = ResolveFilePath();
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            var dto = new AckWatermarkStoreDto
            {
                Version = 1,
                Entries = _entries
                    .OrderByDescending(kv => kv.Value)
                    .Select(kv => new AckWatermarkEntry { Key = kv.Key, AckedAtUtc = kv.Value })
                    .ToList(),
            };
            using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, dto, CoreJson.Default.AckWatermarks);
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception error)
        {
            CoreLog.Error(error, "Ack watermarks save");
            try { if (tmp.Length > 0) File.Delete(tmp); } catch { }
        }
    }
}
