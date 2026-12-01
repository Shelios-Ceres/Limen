using AgentIsland.Core;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// 扫描的两个省 I/O 的缓存（2026-12-01）：文件夹列表按文件夹自己的修改时间缓存，
/// 一天以上没动的访客会话日志隔 ColdRecheck 才再看一次。
public static class ScanCacheTests
{
    public static void RunAll()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("a folder is listed again only after its write time moved, and the walk matches Directory.EnumerateFiles", ListingFollowsFolderTime),
            ("a cold guest log is looked at again only after the recheck, a fresh one every scan", ColdLogWaits),
        };
        foreach (var (name, test) in tests)
        {
            SessionScanner.ClearTurnCache();
            test();
            Console.WriteLine($"PASS scan cache: {name}");
        }
        SessionScanner.ClearTurnCache();
        Console.WriteLine("ScanCacheTests GREEN");
    }

    private static string NewRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "limen-scancache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void ListingFollowsFolderTime()
    {
        var root = NewRoot();
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj", "subagents")).Parent!.FullName;
            File.WriteAllText(Path.Combine(project, "a.jsonl"), "{}");
            File.WriteAllText(Path.Combine(project, "subagents", "agent-1.jsonl"), "{}");
            File.WriteAllText(Path.Combine(project, "notes.txt"), "x");
            File.WriteAllText(Path.Combine(root, "B.JSONL"), "{}");
            var expected = Directory.EnumerateFiles(root, "*.jsonl", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }).ToList();
            // 刚改过的文件夹（2 秒内）不信缓存：先把各文件夹的时间拨到一小时前，让列表可以缓存。
            var folderTime = DateTime.UtcNow.AddHours(-1);
            foreach (var folder in new[] { root, project, Path.Combine(project, "subagents") }) Directory.SetLastWriteTimeUtc(folder, folderTime);
            var walked = SessionScanner.SafeEnumerateFiles(root, "*.jsonl");
            // 结果和顺序都和 Directory.EnumerateFiles 一样（不排序比较）。
            Expect(string.Join("|", walked), string.Join("|", expected));
            Expect(walked.Count, 3);

            // 文件夹没变：用上次的列表。把文件夹时间改回原样来模拟“列表变了但时间没动”，结果仍是旧的，证明没有重新列。
            File.WriteAllText(Path.Combine(project, "c.jsonl"), "{}");
            Directory.SetLastWriteTimeUtc(project, folderTime);
            Expect(SessionScanner.SafeEnumerateFiles(root, "*.jsonl").Count, 3);

            // 文件夹时间动了（新建、删除、改名都会动）：重新列，看到新文件。
            Directory.SetLastWriteTimeUtc(project, folderTime.AddSeconds(1));
            Expect(SessionScanner.SafeEnumerateFiles(root, "*.jsonl").Count, 4);

            // 刚改过的文件夹不信缓存：时间离现在不到 2 秒，即使没再变，下一次也重新列。
            var fresh = Directory.CreateDirectory(Path.Combine(root, "fresh")).FullName;
            Directory.SetLastWriteTimeUtc(root, DateTime.UtcNow);
            File.WriteAllText(Path.Combine(fresh, "x.jsonl"), "{}");
            Expect(SessionScanner.SafeEnumerateFiles(root, "*.jsonl").Count, 5);
            var freshTime = Directory.GetLastWriteTimeUtc(fresh);
            File.WriteAllText(Path.Combine(fresh, "y.jsonl"), "{}");
            Directory.SetLastWriteTimeUtc(fresh, freshTime);
            Expect(SessionScanner.SafeEnumerateFiles(root, "*.jsonl").Count, 6);

            // 根是 junction（会话树被 mklink /J 迁到别的盘）：junction 的时间不随目标变，它的列表不缓存。
            var target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
            var link = Path.Combine(root, "linked");
            File.WriteAllText(Path.Combine(target, "t1.jsonl"), "{}");
            using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false }))
            {
                mklink!.WaitForExit();
            }
            if (Directory.Exists(link))
            {
                Directory.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddHours(-1));
                Expect(SessionScanner.SafeEnumerateFiles(link, "*.jsonl").Count, 1);
                File.WriteAllText(Path.Combine(target, "t2.jsonl"), "{}");
                Directory.SetLastWriteTimeUtc(target, DateTime.UtcNow.AddHours(-1));
                Expect(SessionScanner.SafeEnumerateFiles(link, "*.jsonl").Count, 2);
                Directory.Delete(link);
            }

            // 只列下一层的那个也走同一份列表；不存在的根是空的。
            Expect(string.Join(",", SessionScanner.SafeEnumerateDirectories(root).Select(Path.GetFileName).Order()), "fresh,proj,target");
            Expect(SessionScanner.SafeEnumerateDirectories(Path.Combine(root, "missing")).Count, 0);
            Expect(SessionScanner.SafeEnumerateFiles(Path.Combine(root, "missing"), "*.jsonl").Count, 0);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private static void ColdLogWaits()
    {
        var root = NewRoot();
        var previous = SessionScanner.ColdRecheck;
        var previousHome = Environment.GetEnvironmentVariable("KIMI_CODE_HOME");
        var previousRoot = IslandPaths.RootOverride;
        try
        {
            // 整个 home 移到临时目录：Kimi 桌面版的会话树也在里面，不会数到本机真实的会话。
            IslandPaths.RootOverride = root;
            Environment.SetEnvironmentVariable("KIMI_CODE_HOME", root);
            var now = DateTimeOffset.UtcNow;
            var session = Path.Combine(root, "sessions", "wd_proj", "session_s1");
            var wire = Path.Combine(session, "agents", "main", "wire.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(wire)!);
            File.WriteAllText(wire, "{}\n");
            File.SetLastWriteTimeUtc(wire, now.UtcDateTime.AddDays(-3));
            SessionScanner.ColdRecheck = TimeSpan.FromMinutes(10);
            Expect(SessionScanner.ScanKimi(now, new Dictionary<string, DateTimeOffset>()).Count, 0);

            // 日志又被写了，但还没到再看的时候：仍当它是冷的。
            File.SetLastWriteTimeUtc(wire, now.UtcDateTime);
            Expect(SessionScanner.ScanKimi(now, new Dictionary<string, DateTimeOffset>()).Count, 0);

            // 会话文件夹先建、日志后写：日志不存在时不算冷，一写出来下一次扫描就看到。
            var newSession = Path.Combine(root, "sessions", "wd_proj", "session_s2");
            var newWire = Path.Combine(newSession, "agents", "main", "wire.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(newWire)!);
            Expect(SessionScanner.ScanKimi(now, new Dictionary<string, DateTimeOffset>()).Count, 0);
            File.WriteAllText(newWire, "{}\n");
            Expect(SessionScanner.ScanKimi(now, new Dictionary<string, DateTimeOffset>()).Count, 1);
            File.Delete(newWire);

            // 到了再看的时候：看到它活了；之后每次都看。
            SessionScanner.ColdRecheck = TimeSpan.Zero;
            Expect(SessionScanner.ScanKimi(now, new Dictionary<string, DateTimeOffset>()).Count, 1);
            SessionScanner.ColdRecheck = TimeSpan.FromMinutes(10);
            Expect(SessionScanner.ScanKimi(now, new Dictionary<string, DateTimeOffset>()).Count, 1);
        }
        finally
        {
            SessionScanner.ColdRecheck = previous;
            Environment.SetEnvironmentVariable("KIMI_CODE_HOME", previousHome);
            IslandPaths.RootOverride = previousRoot;
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
