using System.Runtime.Versioning;
using AgentIsland.Model;

namespace AgentIsland.Core;

/// 单次统一进程快照派生的完整视图：合并 Presence、Gone、DesktopGone、Surfaces 与 GrokBotRunning，
/// 消除多处重复扫描（Windows Toolhelp32 / Process.GetProcesses 与 macOS MacProcesses.Snapshot）。
internal sealed record ProcessSurfaceSnapshot(
    IReadOnlyDictionary<TriggerTool, AgentPresence> Presence,
    IReadOnlyDictionary<HostId, AgentPresence> PresenceByHost,
    IReadOnlySet<TriggerTool> Gone,
    IReadOnlySet<TriggerTool> DesktopGone,
    AgentSurfaces.Reading? Surfaces,
    bool GrokBotRunning);

/// 统一进程与入口面引擎：
/// - Windows 维护 2s Toolhelp32 原始进程快照复用（按需仅对 agent 相关进程补路径与命令行），
///   消费时动态执行 OwnProcesses.Without 排除 Limen 自身探测进程及子孙；
/// - macOS 维护 2s MacProcesses.Snapshot() 复用，消费时同样执行 OwnProcesses 排除，
///   并通过纯函数 ClassifyMac 补齐 Antigravity / agy / Claude / Codex / DeepSeek 等入口面判定。
internal static class ProcessSurfaceEngine
{
    private static readonly object WindowsGate = new();
    private static (List<AgentPresences.Running> List, long At)? _windowsCache;

    private static readonly object MacGate = new();
    private static (List<MacProcessEntry> List, long At)? _macCache;

    private static readonly string[] MacSurfaceWanted =
    {
        "claude", "codex", "ChatGPT", "Antigravity", "agy",
        "grok", GrokBot.ProcessName, "cursor", "Kimi Code", "kimi",
        "DeepSeek Harness", "node", "bun",
    };

    private static readonly string[] MacAntigravityWanted = { "Antigravity", "agy" };

    /// 进程快照复用窗口（与原 AgentPresences.ProcessesReuseFor 保持一致，默认 2s）。
    internal static TimeSpan ReuseFor { get; set; } = TimeSpan.FromSeconds(2);

    /// 测试缝：注入自定义 Windows 原始进程表，用于验证无状态 GrokBot.Installed 与快照派生（0 依赖真机进程）。
    internal static Func<IReadOnlyList<AgentPresences.Running>>? WindowsSnapshotOverride { get; set; }

    /// 测试缝：注入自定义 macOS 原始进程表。
    internal static Func<IReadOnlyList<MacProcessEntry>>? MacSnapshotOverride { get; set; }

    internal static void ForgetCache()
    {
        lock (WindowsGate) _windowsCache = null;
        lock (MacGate) _macCache = null;
    }

    // MARK: - 原始进程快照（2s 复用，未过滤 OwnProcesses）

    internal static List<AgentPresences.Running> RawWindowsProcesses()
    {
        if (WindowsSnapshotOverride is { } fake) return fake().ToList();
        var now = Environment.TickCount64;
        lock (WindowsGate)
        {
            if (_windowsCache is { } known && now - known.At < (long)ReuseFor.TotalMilliseconds)
                return new List<AgentPresences.Running>(known.List);
        }
        var list = AgentPresences.ReadProcessesRaw();
        lock (WindowsGate) _windowsCache = (list, Environment.TickCount64);
        return new List<AgentPresences.Running>(list);
    }

    [SupportedOSPlatform("macos")]
    internal static List<MacProcessEntry> RawMacProcesses()
    {
        if (MacSnapshotOverride is { } fake) return fake().ToList();
        var now = Environment.TickCount64;
        lock (MacGate)
        {
            if (_macCache is { } known && now - known.At < (long)ReuseFor.TotalMilliseconds)
                return new List<MacProcessEntry>(known.List);
        }
        var list = MacProcesses.Snapshot();
        lock (MacGate) _macCache = (list, Environment.TickCount64);
        return new List<MacProcessEntry>(list);
    }

    // MARK: - 动态 OwnProcesses 过滤后的进程表

    internal static IReadOnlyList<AgentPresences.Running> FilteredWindowsProcesses() =>
        OwnProcesses.Without(RawWindowsProcesses());

    internal static IReadOnlyList<MacProcessEntry> ExcludeOwnMacProcesses(IReadOnlyList<MacProcessEntry> entries)
    {
        if (entries.Count == 0 || OwnProcesses.Snapshot().Count == 0) return entries;
        var running = entries.Select(e => new AgentPresences.Running(e.Id, e.ParentId, e.Name, e.Path) { Started = e.Started }).ToList();
        var excluded = OwnProcesses.Excluded(() => running);
        return excluded.Count == 0 ? entries : entries.Where(e => !excluded.Contains(e.Id)).ToList();
    }

    [SupportedOSPlatform("macos")]
    internal static IReadOnlyList<MacProcessEntry> FilteredMacProcesses() =>
        ExcludeOwnMacProcesses(RawMacProcesses());

    // MARK: - 实时 GrokBot 运行态（无静态 _seen 污染）

    internal static bool IsGrokBotRunningNow()
    {
        try
        {
            if (WindowsSnapshotOverride is not null)
            {
                return FilteredWindowsProcesses().Any(p =>
                    string.Equals(p.Name, GrokBot.ProcessName, StringComparison.OrdinalIgnoreCase));
            }
            if (MacSnapshotOverride is not null)
            {
                return ExcludeOwnMacProcesses(MacSnapshotOverride()).Any(IsMacGrokBotEntry);
            }
            if (OperatingSystem.IsWindows())
            {
                return FilteredWindowsProcesses().Any(p =>
                    string.Equals(p.Name, GrokBot.ProcessName, StringComparison.OrdinalIgnoreCase));
            }
            if (OperatingSystem.IsMacOS())
            {
                return FilteredMacProcesses().Any(IsMacGrokBotEntry);
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static readonly string[] GrokBotWanted = { GrokBot.ProcessName };

    private static bool IsMacGrokBotEntry(MacProcessEntry entry)
    {
        if (string.Equals(entry.Name, GrokBot.ProcessName, StringComparison.OrdinalIgnoreCase)) return true;
        return MacAgentNames.Resolve(entry.Name, entry.Path, GrokBotWanted) is not null;
    }

    // MARK: - Gone / DesktopGone / Surfaces 统一读取（零 Process.GetProcesses 重复枚举）

    internal static IReadOnlySet<TriggerTool> ReadGone()
    {
        if (OperatingSystem.IsMacOS()) return ReadGoneOnMac();
        if (!OperatingSystem.IsWindows() && WindowsSnapshotOverride is null) return new HashSet<TriggerTool>();
        try
        {
            var filtered = FilteredWindowsProcesses();
            var running = new List<(string Name, string? Path)>();
            foreach (var process in filtered)
            {
                if (process.MemoryRun) continue;
                var known = AgentProcesses.Known.FirstOrDefault(k =>
                    string.Equals(k.Name, process.Name, StringComparison.OrdinalIgnoreCase));
                if (known.Name is null) continue;
                running.Add((process.Name, known.PathHint is null ? null : process.Path));
            }
            return AgentProcesses.Gone(running);
        }
        catch
        {
            return new HashSet<TriggerTool>();
        }
    }

    [SupportedOSPlatform("macos")]
    private static IReadOnlySet<TriggerTool> ReadGoneOnMac()
    {
        try
        {
            var running = new List<(string Name, string? Path)>();
            var wanted = AgentProcesses.Known.Select(k => k.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var entry in FilteredMacProcesses())
            {
                if (MacAgentNames.Resolve(entry.Name, entry.Path, wanted) is not { } match) continue;
                var name = match.Name;
                var known = AgentProcesses.Known.First(k => string.Equals(k.Name, name, StringComparison.OrdinalIgnoreCase));
                var path = known.PathHint is null ? null
                    : AgentProcesses.Hosts.Contains(name) ? AgentProcesses.CommandLineOf(entry.Id)
                    : entry.Path;
                if (AgentProcesses.KimiRunOf(entry.Id, name, path).MemoryRun) continue;
                running.Add((name, path));
            }
            return AgentProcesses.Gone(running);
        }
        catch
        {
            return new HashSet<TriggerTool>();
        }
    }

    internal static IReadOnlySet<TriggerTool> ReadDesktopGone()
    {
        if (OperatingSystem.IsMacOS()) return ReadDesktopGoneOnMac();
        if (!OperatingSystem.IsWindows() && WindowsSnapshotOverride is null) return new HashSet<TriggerTool>();
        try
        {
            var filtered = FilteredWindowsProcesses();
            var running = new List<(string Name, string? Path)>();
            foreach (var process in filtered)
            {
                if (!AgentProcesses.DesktopApps.Any(k =>
                    string.Equals(k.Name, process.Name, StringComparison.OrdinalIgnoreCase))) continue;
                running.Add((process.Name, process.Path));
            }
            return AgentProcesses.DesktopGone(running);
        }
        catch
        {
            return new HashSet<TriggerTool>();
        }
    }

    [SupportedOSPlatform("macos")]
    private static IReadOnlySet<TriggerTool> ReadDesktopGoneOnMac()
    {
        try
        {
            var running = FilteredMacProcesses()
                .Where(entry => AgentProcesses.DesktopApps.Any(k =>
                    string.Equals(k.Name, entry.Name, StringComparison.OrdinalIgnoreCase)))
                .Select(entry => (entry.Name, entry.Path))
                .ToList();
            return AgentProcesses.DesktopGone(running);
        }
        catch
        {
            return new HashSet<TriggerTool>();
        }
    }

    internal static AgentSurfaces.Reading? ReadSurfacesOnWindows()
    {
        try
        {
            var filtered = FilteredWindowsProcesses();
            return AgentSurfaces.Evaluate(filtered);
        }
        catch
        {
            return null;
        }
    }

    [SupportedOSPlatform("macos")]
    internal static AgentSurfaces.Reading? ReadSurfacesOnMac()
    {
        try
        {
            return ClassifyMac(FilteredMacProcesses(), MacProcesses.CommandLine);
        }
        catch
        {
            return null;
        }
    }

    /// 返回当前运行中的 Antigravity / agy 宿主进程最早启动时间（UTC）：
    /// - rootName 为 "antigravity-cli"（不区分大小写）时匹配 AgyCli，否则匹配 AntigravityApp；
    /// - 多个同类主进程取 Min(Started)，避免 Electron 后启子进程误杀当前 AGY 实例早先挂起的定时任务。
    internal static DateTime? AntigravityHostStartedAtUtc(string rootName)
    {
        var target = string.Equals(rootName, "antigravity-cli", StringComparison.OrdinalIgnoreCase)
            ? AgentSurface.AgyCli
            : AgentSurface.AntigravityApp;
        try
        {
            if (WindowsSnapshotOverride is not null)
                return AntigravityHostStartedAtUtcFromWindows(FilteredWindowsProcesses(), target);
            if (MacSnapshotOverride is not null)
                return AntigravityHostStartedAtUtcFromMac(ExcludeOwnMacProcesses(MacSnapshotOverride()), target, _ => null);
            if (OperatingSystem.IsWindows())
                return AntigravityHostStartedAtUtcFromWindows(FilteredWindowsProcesses(), target);
            if (OperatingSystem.IsMacOS())
                return AntigravityHostStartedAtUtcFromMac(FilteredMacProcesses(), target, MacProcesses.CommandLine);
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// 纯函数（Windows 侧）：从已过滤 OwnProcesses 的进程表中筛选归类为 target 的进程并取 Min(Started)。
    internal static DateTime? AntigravityHostStartedAtUtcFromWindows(
        IReadOnlyList<AgentPresences.Running> processes,
        AgentSurface target)
    {
        DateTime? earliest = null;
        foreach (var process in processes)
        {
            if (process.Started is not { } started) continue;
            var (surface, _) = AgentSurfaces.Classify(process);
            if (surface != target) continue;
            if (earliest is null || started < earliest.Value) earliest = started;
        }
        return earliest;
    }

    /// 纯函数（macOS 侧）：从已过滤 OwnProcesses 的进程表中筛选经 ClassifyMac 单条归类为 target 的进程并取 Min(Started)。
    internal static DateTime? AntigravityHostStartedAtUtcFromMac(
        IReadOnlyList<MacProcessEntry> processes,
        AgentSurface target,
        Func<int, string?> readCommandLine)
    {
        DateTime? earliest = null;
        var single = new MacProcessEntry[1];
        foreach (var entry in processes)
        {
            if (entry.Started is not { } started) continue;
            var normalizedPath = entry.Path?.Replace('\\', '/');
            if (normalizedPath is not null
                && normalizedPath.Contains(".app/Contents/Frameworks/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var fileName = ExtractPosixBaseName(normalizedPath);
            var maybeAntigravity =
                string.Equals(entry.Name, "agy", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, "agy", StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.Name, "Antigravity", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, "Antigravity", StringComparison.OrdinalIgnoreCase)
                || MacAgentNames.Resolve(entry.Name, normalizedPath, MacAntigravityWanted) is not null;
            if (!maybeAntigravity) continue;

            single[0] = entry;
            var reading = ClassifyMac(single, readCommandLine);
            if (!reading.Open.Contains(target)) continue;
            if (earliest is null || started < earliest.Value) earliest = started;
        }
        return earliest;
    }

    /// 同步产出完整统一快照（单次进程表复用）。
    internal static ProcessSurfaceSnapshot CaptureSnapshot()
    {
        var presence = AgentPresences.Now();
        var byHost = presence.ToDictionary(kv => kv.Key.ToHostId(), kv => kv.Value);
        return new ProcessSurfaceSnapshot(
            presence,
            byHost,
            ReadGone(),
            ReadDesktopGone(),
            AgentSurfaces.ReadNow(),
            IsGrokBotRunningNow());
    }

    // MARK: - macOS 纯函数入口面分类（跨平台可单测，衔接 Phase B2 完整 SurfaceOpen 门控）

    /// 纯函数：将已过滤 OwnProcesses 的 macOS 进程表分类为入口面 Reading（Open / Unknown）。
    /// - 首先排除 .app/Contents/Frameworks/ 下的 Electron/Chromium Helper 子进程；
    /// - agy CLI：仅当可执行文件名（basename / entry.Name）为 "agy"，或非 .app bundle 的 "antigravity"
    ///   且 Path 含 "/agy/" 时读命令行解析 CommandTraits，不可读记 Unknown，非 -p/--print/--prompt 记 AgyCli；
    /// - MacAgentNames.Resolve 命中 "Antigravity"（含 .app/Contents/MacOS/ 主可执行文件，排除 Helper / Frameworks）->
    ///   读命令行，不可读记 Unknown，排除 traits.Type || traits.Import 后记 AntigravityApp；
    /// - 同时识别 Claude / Codex / DeepSeek / Grok / Cursor / Kimi 对应入口面。
    internal static AgentSurfaces.Reading ClassifyMac(
        IReadOnlyList<MacProcessEntry> processes,
        Func<int, string?> readCommandLine)
    {
        var open = new HashSet<AgentSurface>();
        var unknown = new HashSet<AgentSurface>();

        foreach (var entry in processes)
        {
            var normalizedPath = entry.Path?.Replace('\\', '/');

            // 0. 优先排除 macOS .app/Contents/Frameworks/ 下的 Electron/Chromium Helper 子进程
            if (normalizedPath is not null && normalizedPath.Contains(".app/Contents/Frameworks/", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // 1. agy CLI 判定：仅当可执行文件名（basename / entry.Name）为 "agy"，
            //    或非 .app bundle 的 "antigravity" 且路径含 "/agy/" 时进入 AgyCli，
            //    避免 "/Users/agy/other-tool" 或 "/Users/agy/.../Antigravity.app/..." 路径误判。
            var fileName = ExtractPosixBaseName(normalizedPath);
            var isAgyCli =
                string.Equals(entry.Name, "agy", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fileName, "agy", StringComparison.OrdinalIgnoreCase)
                || (normalizedPath is not null
                    && normalizedPath.Contains("/agy/", StringComparison.OrdinalIgnoreCase)
                    && !normalizedPath.Contains(".app/", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(fileName ?? entry.Name, "antigravity", StringComparison.OrdinalIgnoreCase));
            if (isAgyCli)
            {
                var traits = AgentSurfaces.CommandTraits.Parse(readCommandLine(entry.Id));
                if (!traits.Read) unknown.Add(AgentSurface.AgyCli);
                else if (!traits.Print) open.Add(AgentSurface.AgyCli);
                continue;
            }

            var match = MacAgentNames.Resolve(entry.Name, normalizedPath, MacSurfaceWanted);
            if (match is null) continue;

            switch (match.Value.Name.ToLowerInvariant())
            {
                case "antigravity":
                {
                    if (normalizedPath is not null
                        && normalizedPath.Contains(".app/", StringComparison.OrdinalIgnoreCase)
                        && MacAgentNames.BundleName(normalizedPath) is null)
                    {
                        // .app/Contents/Resources/ 等 bundle 内非主入口可执行文件，不算桌面主进程也不算 CLI
                        break;
                    }
                    var traits = AgentSurfaces.CommandTraits.Parse(readCommandLine(entry.Id));
                    if (!traits.Read) unknown.Add(AgentSurface.AntigravityApp);
                    else if (!traits.Type && !traits.Import) open.Add(AgentSurface.AntigravityApp);
                    break;
                }
                case "claude":
                {
                    var traits = AgentSurfaces.CommandTraits.Parse(readCommandLine(entry.Id));
                    if (normalizedPath is null)
                    {
                        if (!traits.Read)
                        {
                            unknown.Add(AgentSurface.ClaudeApp);
                            unknown.Add(AgentSurface.ClaudeCode);
                        }
                        break;
                    }
                    var bundle = MacAgentNames.BundleName(normalizedPath);
                    if (string.Equals(bundle, "Claude", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!traits.Read) unknown.Add(AgentSurface.ClaudeApp);
                        else if (!traits.Type) open.Add(AgentSurface.ClaudeApp);
                    }
                    else if (!normalizedPath.Contains("/Claude-Data/", StringComparison.OrdinalIgnoreCase)
                        && !normalizedPath.Contains("/Application Support/Claude/claude-code/", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!traits.Read) unknown.Add(AgentSurface.ClaudeCode);
                        else if (!traits.Print) open.Add(AgentSurface.ClaudeCode);
                    }
                    break;
                }
                case "node":
                case "bun":
                {
                    var line = readCommandLine(entry.Id);
                    if (line is null)
                    {
                        unknown.Add(AgentSurface.ClaudeCode);
                    }
                    else if (line.Replace('/', '\\').Contains(@"@anthropic-ai\claude-code", StringComparison.OrdinalIgnoreCase))
                    {
                        var traits = AgentSurfaces.CommandTraits.Parse(line);
                        if (!traits.Print) open.Add(AgentSurface.ClaudeCode);
                    }
                    break;
                }
                case "chatgpt":
                {
                    var traits = AgentSurfaces.CommandTraits.Parse(readCommandLine(entry.Id));
                    if (!traits.Read) unknown.Add(AgentSurface.CodexApp);
                    else if (!traits.Type) open.Add(AgentSurface.CodexApp);
                    break;
                }
                case "codex":
                {
                    var bundle = normalizedPath is not null ? MacAgentNames.BundleName(normalizedPath) : null;
                    if (string.Equals(bundle, "Codex", StringComparison.OrdinalIgnoreCase))
                    {
                        var traits = AgentSurfaces.CommandTraits.Parse(readCommandLine(entry.Id));
                        if (!traits.Read) unknown.Add(AgentSurface.CodexApp);
                        else if (!traits.Type) open.Add(AgentSurface.CodexApp);
                    }
                    else if (normalizedPath is not null
                        && (normalizedPath.Contains("/.codex/packages/app-server-daemon/", StringComparison.OrdinalIgnoreCase)
                            || normalizedPath.Contains("ChatGPT.app/Contents/Resources/", StringComparison.OrdinalIgnoreCase)))
                    {
                        // 守护进程残留或 ChatGPT 内嵌辅助进程，不算独立 CLI
                    }
                    else
                    {
                        var traits = AgentSurfaces.CommandTraits.Parse(readCommandLine(entry.Id));
                        if (!traits.Read) unknown.Add(AgentSurface.CodexCli);
                        else if (!traits.Daemon && !traits.Exec) open.Add(AgentSurface.CodexCli);
                    }
                    break;
                }
                case "deepseek harness":
                {
                    var traits = AgentSurfaces.CommandTraits.Parse(readCommandLine(entry.Id));
                    if (!traits.Read) unknown.Add(AgentSurface.DeepSeekApp);
                    else if (!traits.Type) open.Add(AgentSurface.DeepSeekApp);
                    break;
                }
                case "grok bot":
                    open.Add(AgentSurface.GrokBot);
                    break;
                case "grok":
                {
                    var traits = AgentSurfaces.CommandTraits.Parse(readCommandLine(entry.Id));
                    if (!traits.Read) unknown.Add(AgentSurface.GrokCli);
                    else if (!traits.Update) open.Add(AgentSurface.GrokCli);
                    break;
                }
                case "cursor":
                {
                    var traits = AgentSurfaces.CommandTraits.Parse(readCommandLine(entry.Id));
                    if (!traits.Read) unknown.Add(AgentSurface.Cursor);
                    else if (!traits.Type) open.Add(AgentSurface.Cursor);
                    break;
                }
                case "kimi code":
                {
                    var traits = AgentSurfaces.CommandTraits.Parse(readCommandLine(entry.Id));
                    if (!traits.Read) unknown.Add(AgentSurface.KimiApp);
                    else if (!traits.Type) open.Add(AgentSurface.KimiApp);
                    break;
                }
                case "kimi":
                {
                    if (normalizedPath is null || !normalizedPath.Contains("/.kimi-code/", StringComparison.OrdinalIgnoreCase))
                        break;
                    var traits = AgentSurfaces.CommandTraits.Parse(readCommandLine(entry.Id));
                    if (!traits.Read) unknown.Add(AgentSurface.KimiCli);
                    else if (!traits.Print) open.Add(AgentSurface.KimiCli);
                    break;
                }
            }
        }

        unknown.ExceptWith(open);
        return new AgentSurfaces.Reading(open, unknown);
    }

    private static string? ExtractPosixBaseName(string? normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath)) return null;
        var trimmed = normalizedPath.TrimEnd('/');
        if (trimmed.Length == 0) return null;
        var slash = trimmed.LastIndexOf('/');
        return slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
    }
}
