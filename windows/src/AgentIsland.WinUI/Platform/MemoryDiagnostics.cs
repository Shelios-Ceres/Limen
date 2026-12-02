using System.Diagnostics;
using System.Globalization;
using AgentIsland.Core;
using AgentIsland.WinUI.Drawer;

namespace AgentIsland.WinUI.Platform;

/// 内存诊断（M1，2026-12-01）：默认关闭；设置环境变量 `LIMEN_MEMDIAG=1` 后按需启用，
/// 每 5 分钟把进程内存、.NET GC 堆和每个 V8 引擎的堆写一行到缓存目录的 memory-diag.log。
/// 只有数字，不写任何路径、标题或对话内容。文件超过 MaxLines 行就只留后一半。
internal static class MemoryDiagnostics
{
    internal const string EnableVariable = "LIMEN_MEMDIAG";
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5);
    private const int MaxLines = 2000;
    private static Timer? _timer;

    internal static string LogPath => Path.Combine(IslandPaths.CacheDir, "memory-diag.log");

    internal static bool IsEnabled() => IsEnabled(Environment.GetEnvironmentVariable(EnableVariable));

    internal static bool IsEnabled(string? value) => string.Equals(value, "1", StringComparison.Ordinal);

    public static void Start()
    {
        if (!IsEnabled() || _timer is not null) return;
        _timer = new Timer(_ => Write(), null, TimeSpan.FromSeconds(30), Every);
    }

    internal static string Line()
    {
        var c = CultureInfo.InvariantCulture;
        using var process = Process.GetCurrentProcess();
        var gc = GC.GetGCMemoryInfo();
        string Mb(double bytes) => (bytes / (1024 * 1024)).ToString("F1", c);
        var parts = new List<string>
        {
            DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", c),
            "pid=" + Environment.ProcessId.ToString(c),
            "ws=" + Mb(process.WorkingSet64),
            "private=" + Mb(process.PrivateMemorySize64),
            "handles=" + process.HandleCount.ToString(c),
            "gcHeap=" + Mb(gc.HeapSizeBytes),
            "gcCommitted=" + Mb(gc.TotalCommittedBytes),
            "gcFragmented=" + Mb(gc.FragmentedBytes),
            "gen2=" + Mb(gc.GenerationInfo[2].SizeAfterBytes),
            "loh=" + Mb(gc.GenerationInfo[3].SizeAfterBytes),
            "gcCount=" + GC.CollectionCount(0).ToString(c) + "/" + GC.CollectionCount(1).ToString(c) + "/" + GC.CollectionCount(2).ToString(c),
        };
        var engines = V8CharacterEngine.HeapInfos();
        parts.Add("v8engines=" + engines.Count.ToString(c));
        for (var i = 0; i < engines.Count; i++)
        {
            var (name, used, total, physical, limit, external) = engines[i];
            parts.Add($"v8[{name}]=used {Mb(used)} total {Mb(total)} physical {Mb(physical)} external {Mb(external)} limit {Mb(limit)}");
        }
        return string.Join(" ", parts);
    }

    private static void Write()
    {
        try
        {
            var path = LogPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.AppendAllText(path, Line() + Environment.NewLine);
            var lines = File.ReadAllLines(path);
            if (lines.Length > MaxLines) File.WriteAllLines(path, lines[(lines.Length - MaxLines / 2)..]);
        }
        catch (Exception error)
        {
            CoreLog.Error(error, "Memory diagnostics");
        }
    }
}
