using System.Text;

namespace AgentIsland.Core;

/// Discovers the sessions of Claude Code / Claude Desktop, Codex, Grok, Kimi
/// Code, DeepSeek Harness, Antigravity and Cursor from the local artifacts
/// those tools already write, and classifies each one through a conservative
/// state machine. Direct port of the macOS SessionScanner; the thresholds are
/// the tuned values from the shipping app. This file holds the entry point,
/// the state machine, the caches and the helpers; each agent's scanner is in
/// its own SessionScanner.<Agent>.cs.
public static partial class SessionScanner
{
    private static readonly TimeSpan NeedsYouCap = TimeSpan.FromMinutes(20);
    /// How long a guest transcript must sit unchanged, after visible
    /// activity, before quiet counts as turn-done.
    private const double GuestQuietAfterSeconds = 25;
    /// An open turn silent this long is presumed abandoned. Silence alone is
    /// never trouble: thinking and long commands write nothing for minutes.
    private static readonly TimeSpan AttentionWindow = TimeSpan.FromMinutes(30);
    /// Claude Desktop writes lastActivityAt 2.3-4.2s after the final assistant
    /// event as turn-completion bookkeeping; external activity inside this
    /// window must not suppress needsYou.
    private static readonly TimeSpan DesktopBookkeepingGrace = TimeSpan.FromSeconds(25);

    // MARK: - Entry points

    /// Monitoring scan: every Claude transcript (desktop-labelled when known),
    /// every recent Codex rollout with no project dedupe, plus every session
    /// of the other agents. Subagent / child threads never participate — machine
    /// fan-out finishes dozens of threads per prompt and a human is never "up"
    /// in any of them, so they are skipped outright rather than gated behind a
    /// toggle (owner call, 2026-08-08).
    public static List<ScannedSession> MonitoringScan(DateTimeOffset now, IReadOnlyDictionary<string, DateTimeOffset> lastWorking)
    {
        var output = CoreProfile.Time("scan claude", () => ScanClaudeTranscripts(now, lastWorking));
        output.AddRange(CoreProfile.Time("scan codex", () => ScanCodex(now, lastWorking)));
        output.AddRange(CoreProfile.Time("scan grok", () => ScanGrok(now, lastWorking)));
        output.AddRange(CoreProfile.Time("scan antigravity", () => ScanAntigravity(now, lastWorking)));
        output.AddRange(CoreProfile.Time("scan cursor", () => ScanCursor(now, lastWorking)));
        output.AddRange(CoreProfile.Time("scan kimi", () => ScanKimi(now, lastWorking)));
        output.AddRange(CoreProfile.Time("scan deepseek", () => ScanDeepSeek(now, lastWorking)));
        output.Sort((a, b) => b.Modified.CompareTo(a.Modified));
        return output;
    }

    /// A file's existence, write time and length, as one stat answers them.
    internal readonly record struct FileFacts(bool Exists, long WriteTicks, long Length);

    /// A file not written for ColdAge is stat-ed again only every ColdFileRecheck:
    /// the session trees hold hundreds of transcripts nobody has touched for
    /// hours, and stat-ing each a few times every scan was most of the scan's
    /// kernel time (2026-12-01). Everything downstream is cached by write time
    /// and length, so a cold file costs no file-system call at all between
    /// rechecks. A change the transcript watcher reports (MarkChanged) ends the
    /// wait at once. The recheck stays short because the watcher cannot be
    /// relied on alone: a write through a handle the agent keeps open raises no
    /// event until someone stats or closes the file (found 2026-12-01), and
    /// the scan's own stat used to be that someone; Antigravity's brain is not
    /// watched at all. So a cold session that comes back shows within
    /// ColdFileRecheck at worst. Test seams.
    internal static TimeSpan ColdAge { get; set; } = TimeSpan.FromHours(1);
    internal static TimeSpan ColdFileRecheck { get; set; } = TimeSpan.FromSeconds(15);

    private static readonly ScanCache<(FileFacts Facts, long CheckedAt)> ColdFiles = new(bound: 50_000);

    // Bumped by every MarkChanged, so a stat taken before a reported change is not stored after it.
    private static long _coldGeneration;

    /// The same file however its path was written: separators, ".." and case
    /// (a root from CODEX_HOME or GROK_HOME may use "/", the watcher's events then do too).
    private static string ColdKey(string path)
    {
        try { return Path.GetFullPath(path).ToUpperInvariant(); }
        catch { return path.ToUpperInvariant(); }
    }

    internal static FileFacts Facts(string path)
    {
        var key = ColdKey(path);
        var tick = Environment.TickCount64;
        if (ColdFiles.TryGet(key, out var known) && tick - known.CheckedAt < (long)ColdFileRecheck.TotalMilliseconds) return known.Facts;
        var generation = Interlocked.Read(ref _coldGeneration);
        FileFacts facts;
        try
        {
            var info = new FileInfo(path);
            facts = info.Exists ? new FileFacts(true, info.LastWriteTimeUtc.Ticks, info.Length) : default;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ColdFiles.Remove(key);
            return default;
        }
        if (facts.Exists && DateTime.UtcNow.Ticks - facts.WriteTicks >= ColdAge.Ticks && Interlocked.Read(ref _coldGeneration) == generation)
            ColdFiles.Set(key, (facts, tick));
        else ColdFiles.Remove(key);
        return facts;
    }

    /// A file the transcript watcher saw change: its next Facts reads the disk.
    internal static void MarkChanged(string path)
    {
        Interlocked.Increment(ref _coldGeneration);
        ColdFiles.Remove(ColdKey(path));
    }

    /// The watcher lost events (its buffer overflowed): every cold file is read again.
    internal static void ForgetColdFiles()
    {
        Interlocked.Increment(ref _coldGeneration);
        ColdFiles.Clear();
    }

    /// A file's write time and length, or nothing for a missing file.
    private static string FileStamp(string path)
    {
        var facts = Facts(path);
        return facts.Exists ? $"{facts.WriteTicks}:{facts.Length}" : "";
    }

    /// Recursively lists matching files, surviving a subdirectory that is
    /// inaccessible OR deleted mid-walk (Claude Code rotates project folders).
    /// Skips reparse points (files and folders) to avoid symlink loops, and
    /// walks breadth first, each folder in the order the file system lists it,
    /// as Directory.EnumerateFiles does.
    ///
    /// Each folder's listing is kept until the folder's own write time moves
    /// (it does when an entry is added, removed or renamed in it), so a scan
    /// costs one stat per folder instead of re-reading every listing: the
    /// session trees hold thousands of files and are walked every few seconds
    /// (2026-12-01: about 21 000 file-system calls a scan before this).
    internal static List<string> SafeEnumerateFiles(string root, string pattern)
    {
        var result = new List<string>();
        var pending = new Queue<string>();
        pending.Enqueue(root);
        while (pending.Count > 0)
        {
            if (ListingOf(pending.Dequeue()) is not { } listing) continue;
            foreach (var entry in listing.Entries)
            {
                if (entry.Reparse) continue;
                if (entry.Directory) pending.Enqueue(entry.Path);
                else if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(entry.Path), ignoreCase: !OperatingSystem.IsLinux())) result.Add(entry.Path);
            }
        }
        return result;
    }

    /// Immediate subdirectories only, tolerating a missing root and a
    /// directory that vanishes mid-walk (Grok and Kimi Code both rotate their
    /// per-project folders while the monitor is running). Reparse points are
    /// listed, as Directory.EnumerateDirectories lists them.
    internal static List<string> SafeEnumerateDirectories(string root) =>
        ListingOf(root) is { } listing
            ? listing.Entries.Where(entry => entry.Directory).Select(entry => entry.Path).ToList()
            : new List<string>();

    internal sealed record FolderEntry(string Path, bool Directory, bool Reparse);

    /// Settled: the folder's write time was already RacyWindow old when it was
    /// listed. A newer one is not trusted: the clock that stamps folders ticks
    /// in 1–15 ms steps, so a second entry made in the same tick as the first
    /// leaves the time unchanged, and a listing taken between the two would hide
    /// the second for good (git's "racy timestamp" problem).
    internal sealed record FolderListing(long Stamp, bool Settled, FolderEntry[] Entries);

    private static readonly TimeSpan RacyWindow = TimeSpan.FromSeconds(2);

    private static readonly ScanCache<FolderListing> Listings = new(bound: 50_000);

    /// A folder's entries, hidden ones included; null for a missing or
    /// unreadable folder. Read again only when the folder's write time moved.
    internal static FolderListing? ListingOf(string folder)
    {
        long stamp;
        bool settled;
        try
        {
            var info = new DirectoryInfo(folder);
            if (!info.Exists) return null;
            stamp = info.LastWriteTimeUtc.Ticks;
            // A junction or symlink carries its own time, not its target's: its listing is never trusted.
            settled = (info.Attributes & FileAttributes.ReparsePoint) == 0 && DateTime.UtcNow - info.LastWriteTimeUtc >= RacyWindow;
        }
        catch
        {
            return null;
        }
        if (Listings.TryGet(folder, out var known) && known.Stamp == stamp && known.Settled) return known;
        var entries = new List<FolderEntry>();
        try
        {
            // Not IgnoreInaccessible: a folder that cannot be read must fail here, not list as empty and be remembered so.
            var options = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 };
            using var walker = new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options).GetEnumerator();
            while (true)
            {
                try
                {
                    if (!walker.MoveNext()) break;
                }
                catch
                {
                    // The folder vanished or turned unreadable mid-listing: keep
                    // what was read, but do not remember a partial listing.
                    return new FolderListing(stamp, false, entries.ToArray());
                }
                var item = walker.Current;
                entries.Add(new FolderEntry(item.FullName, item is DirectoryInfo, (item.Attributes & FileAttributes.ReparsePoint) != 0));
            }
        }
        catch
        {
            return null;
        }
        var listing = new FolderListing(stamp, settled, entries.ToArray());
        Listings.Set(folder, listing);
        return listing;
    }

    // MARK: - State machine

    public static (ActivityState Status, string? TurnKey, DateTimeOffset Modified, bool TurnEnded) SessionState(
        string? path,
        DateTimeOffset now,
        IReadOnlyDictionary<string, DateTimeOffset> lastWorking,
        DateTimeOffset? externalActivityDate,
        Func<IReadOnlyList<string>, SessionTurnStatus> turnState,
        Func<string, List<string>>? tail = null,
        bool requireTurn = false,
        TimeSpan? externalGrace = null)
    {
        if (path is null)
            return (ActivityState.Idle, null, externalActivityDate ?? DateTimeOffset.MinValue, false);

        // Claude's transcripts can hold lines far bigger than the usual tail
        // read, so the scan that requires a turn looks further back for one.
        var (turn, fileModified) = ReadTurn(path, turnState, tail ?? (p => TailLines(p)), widen: requireTurn);
        // A transcript that shows no turn at all is working only while the
        // desktop says a turn began inside the attention window: the file's
        // write time alone proves nothing.
        if (requireTurn && turn.Key is null && externalActivityDate is null)
            return (ActivityState.Idle, null, fileModified, false);
        var semanticModified = LatestDate(turn.ActivityDate, externalActivityDate);
        var effectiveModified = semanticModified ?? fileModified;
        // For a finished turn, external activity inside the bookkeeping grace
        // is Claude Desktop's own post-turn write — not the user returning —
        // so it must not suppress needsYou. Genuine "user came back" activity
        // lands minutes later, far past the grace.
        var externalReference = turn.IsDone
            ? turn.ActivityDate?.Add(externalGrace ?? DesktopBookkeepingGrace)
            : turn.ActivityDate;
        var externalIsNewer = IsLater(externalActivityDate, externalReference);
        var age = now - effectiveModified;

        if (age > AttentionWindow || turn.Idle) return (ActivityState.Idle, turn.Key, effectiveModified, false);
        if (externalIsNewer) return (ActivityState.Working, turn.Key, effectiveModified, false);
        if (turn.IsDone)
        {
            if (age >= NeedsYouCap) return (ActivityState.Idle, turn.Key, effectiveModified, true);
            var ended = turn.Trouble switch
            {
                TurnTrouble.Network => ActivityState.NetworkTrouble,
                TurnTrouble.AuthRequired => ActivityState.AuthRequired,
                // Any other error, a rate-limit interruption included, is still
                // the user's move; the drawer reads the transcript and shows it
                // as an error.
                _ => ActivityState.NeedsYou,
            };
            return (ended, turn.Key, effectiveModified, true);
        }
        if (turn.RetryingUntil is { } until && now < until)
            return (ActivityState.NetworkTrouble, turn.Key, effectiveModified, false);
        return (ActivityState.Working, turn.Key, effectiveModified, false);
    }

    /// Whether Grok's latest turn is still open (its transcript has no
    /// turn_completed after the last conversation update).
    internal static bool HasOpenGrokTurn(string path)
    {
        var (turn, _) = ReadTurn(path, SessionTurnState.Grok, p => TailLines(p));
        return turn.Key is not null && !turn.IsDone && !turn.Idle;
    }

    internal static bool HasOpenClaudeTurn(string path)
    {
        // Widened like the scan's own read: both share the turn cache.
        var (turn, _) = ReadTurn(path, SessionTurnState.Claude, p => TailLines(p), widen: true);
        return turn.Key is not null && !turn.IsDone && !turn.Idle;
    }

    // MARK: - Turn parse cache

    private static readonly long[] WidenedTailBytes = { 1L << 20, 4L << 20 };

    /// A turn the scan reads as NeedsYou, but that ended on an error: read
    /// from the cached turn, so it costs no further IO after SessionState.
    internal static bool EndedInError(string? path, ActivityState status, Func<IReadOnlyList<string>, SessionTurnStatus> turnState,
        bool widen = false) =>
        status == ActivityState.NeedsYou && path is not null
        && ReadTurn(path, turnState, p => TailLines(p), widen).Turn.Trouble != TurnTrouble.None;

    private static readonly ScanCache<(long Ticks, long Size, SessionTurnStatus Turn, DateTimeOffset Modified)> TurnCache = new();
    private static readonly ScanCache<string> SessionModels = new();

    /// Remembers the latest valid model id observed for a session so a large
    /// tool output pushing the last model record out of the tail window never
    /// snaps the session back to its host character.
    internal static string? RememberSessionModel(string cacheKey, string? extracted)
    {
        var clean = extracted?.Trim();
        if (!string.IsNullOrEmpty(clean) && !ModelFamilyRouter.IsSynthetic(clean))
        {
            SessionModels.Set(cacheKey, clean);
            return clean;
        }
        return SessionModels.TryGet(cacheKey, out var cached) ? cached : null;
    }

    /// Reads the cached turn's model id (zero extra IO after SessionState) and
    /// falls back to the session-level model cache when the tail window has none.
    internal static string? SessionModel(
        string? path,
        Func<IReadOnlyList<string>, SessionTurnStatus> turnState,
        Func<string, List<string>>? tail = null,
        bool widen = false)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var (turn, _) = ReadTurn(path, turnState, tail ?? (p => TailLines(p)), widen);
        return RememberSessionModel(ColdKey(path), turn.Model);
    }

    /// The expensive half of SessionState — the tail read plus the JSON turn
    /// parse — depends only on file CONTENT, so it is cached on a (mtime, size)
    /// fingerprint. Transcripts are append-only: a byte written bumps Length,
    /// so an unchanged fingerprint provably means the parsed turn still holds.
    ///
    /// This is the fix for the monitor pegging a CPU core on a machine with
    /// many sessions: the file-event path kicks a FULL scan on every transcript
    /// write, and without this every kick re-read and re-parsed the tail of
    /// EVERY session. Now an idle session is a two-field stat, and only the one
    /// transcript actually being written gets re-parsed. The time-based state
    /// (working / needsYou / idle) is still computed fresh each scan from
    /// the cached turn, so nothing about detection changes — only redundant IO.
    private static (SessionTurnStatus Turn, DateTimeOffset Modified) ReadTurn(
        string path, Func<IReadOnlyList<string>, SessionTurnStatus> turnState, Func<string, List<string>> tail,
        bool widen = false)
    {
        try
        {
            var facts = Facts(path);
            if (!facts.Exists) throw new FileNotFoundException(null, path);
            var ticks = facts.WriteTicks;
            var size = facts.Length;
            if (TurnCache.TryGet(path, out var cached) && cached.Ticks == ticks && cached.Size == size)
                return (cached.Turn, cached.Modified);
            var modified = Mtime(path);
            var parsed = turnState(tail(path));
            // Huge lines (attachments) can push the last conversation line
            // out of the usual window; look further back before giving up.
            if (widen && parsed.Key is null)
            {
                foreach (var bytes in WidenedTailBytes)
                {
                    parsed = turnState(TailLines(path, bytes, keep: 4000));
                    if (parsed.Key is not null) break;
                }
            }
            TurnCache.Set(path, (ticks, size, parsed, modified));
            return (parsed, modified);
        }
        catch
        {
            // Stat/read raced a folder rotation — read directly, uncached.
            // A second failure means the file is unreadable right now, which
            // is "no turn yet", never a fault that takes the whole scan (and
            // with it every provider's state) down with it.
            try { return (turnState(tail(path)), Mtime(path)); }
            catch { return (default, Mtime(path)); }
        }
    }

    /// Test seam: drop the fingerprint caches so a suite that rewrites content
    /// behind a reused path never reads a stale parse.
    internal static void ClearTurnCache()
    {
        TurnCache.Clear();
        SessionModels.Clear();
        CodexMetas.Clear();
        TranscriptCwds.Clear();
        DesktopSessions.Clear();
        AntigravityTitles.Clear();
        AntigravityCalls.Clear();
        AntigravitySubFiles.Clear();
        Listings.Clear();
        ColdLogs.Clear();
        ColdFiles.Clear();
        AntigravityHistories.Clear();
        AntigravityScheduleTracker.ClearCache();
        GrokTitles.Clear();
        _codexTitles = new("", new());
        _kimiRoutedModels = new("", new());
        ClearTaskCaches();
    }

    // MARK: - Scan caches

    // Every scan used to re-read each Codex rollout's first line and parse
    // every Claude Desktop session file: most of a scan's cost, for data that
    // rarely changes.

    /// A path-keyed cache the scan keeps. Its working set is one entry per
    /// session on disk, and every scan touches all of them, so it is never
    /// cleared wholesale: past its bound it forgets only what no scan has used
    /// for a while (paths that vanished, as rotated project folders do), and a
    /// working set larger than the bound is kept whole rather than re-read on
    /// every scan.
    ///
    /// Scans can overlap on more than one worker, and all of them land here.
    /// An unsynchronized Dictionary written from two threads corrupts its
    /// bucket chain, and a corrupted chain makes the NEXT lookup spin forever:
    /// a hung scan thread, not an exception. Callers read files outside the
    /// lock, so one slow read never blocks the other scan.
    internal sealed class ScanCache<TValue>(int bound = 5000, Func<long>? clock = null)
    {
        private static readonly long UnusedMilliseconds = (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        private readonly Dictionary<string, (TValue Value, long UsedAt)> _entries = new(StringComparer.Ordinal);
        private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);
        private long? _sweptAt;

        public bool TryGet(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out TValue value)
        {
            lock (_entries)
            {
                if (_entries.TryGetValue(key, out var entry))
                {
                    _entries[key] = (entry.Value, _clock());
                    value = entry.Value;
                    return true;
                }
            }
            value = default;
            return false;
        }

        public void Set(string key, TValue value)
        {
            lock (_entries)
            {
                var now = _clock();
                if (_entries.Count >= bound && (_sweptAt is not { } swept || now - swept >= UnusedMilliseconds))
                {
                    foreach (var stale in _entries.Where(entry => now - entry.Value.UsedAt >= UnusedMilliseconds).Select(entry => entry.Key).ToList())
                    {
                        _entries.Remove(stale);
                    }
                    _sweptAt = now;
                }
                _entries[key] = (value, now);
            }
        }

        public void Clear()
        {
            lock (_entries) _entries.Clear();
        }

        public void Remove(string key)
        {
            lock (_entries) _entries.Remove(key);
        }
    }

    // MARK: - Helpers

    public static string Fallback(string cwd, string sid)
    {
        var trimmed = cwd.TrimEnd('\\', '/');
        // 两种分隔符都认：Mac 上的 Path.GetFileName 不认反斜杠。
        var basename = trimmed[(trimmed.LastIndexOfAny(['\\', '/']) + 1)..];
        if (string.IsNullOrEmpty(basename))
            return sid.Length <= 8 ? sid : sid[..8];
        return basename;
    }

    public static List<string> TailLines(string path, long bytes = 131_072, int keep = 200)
    {
        byte[] data;
        try
        {
            using var stream = SharedFile.Open(path);
            var size = stream.Length;
            if (size > bytes) stream.Seek(size - bytes, SeekOrigin.Begin);
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            data = memory.ToArray();
        }
        catch
        {
            return new List<string>();
        }
        var text = Encoding.UTF8.GetString(data);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var start = Math.Max(0, lines.Length - keep);
        var output = new List<string>(Math.Min(keep, lines.Length));
        for (var i = start; i < lines.Length; i++)
        {
            output.Add(lines[i].TrimEnd('\r'));
        }
        return output;
    }

    public static DateTimeOffset Mtime(string path)
    {
        try
        {
            var facts = Facts(path);
            if (!facts.Exists) return DateTimeOffset.MinValue;
            var utc = new DateTime(facts.WriteTicks, DateTimeKind.Utc);
            return utc.Year < 1700 ? DateTimeOffset.MinValue : new DateTimeOffset(utc);
        }
        catch
        {
            return DateTimeOffset.MinValue;
        }
    }

    private static DateTimeOffset? LatestDate(DateTimeOffset? lhs, DateTimeOffset? rhs)
    {
        if (lhs is { } l && rhs is { } r) return l > r ? l : r;
        return lhs ?? rhs;
    }

    private static bool IsLater(DateTimeOffset? lhs, DateTimeOffset? rhs)
    {
        if (lhs is not { } l) return false;
        if (rhs is not { } r) return true;
        return (l - r).TotalSeconds > 0.5;
    }
}
