using System.Text.Json;
using AgentIsland.Connectors;
using AgentIsland.Core;
using AgentIsland.Cost;
using AgentIsland.Model;
using AgentIsland.Usage;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// Phase A2（能力驱动 HostConnector / QuotaCoordinator / ProcessSurfaceEngine / ITokenLedgerSource / Grok LogParseCache）
/// 离线隔离回归单测：严格在临时目录内通过 RootOverride / CacheDirOverride / Preferences.FileOverride 隔离，
/// 测完完整恢复，0 污染真实 settings.json，0 拉起真实 agy.exe / claude，0 UnobservedTaskException。
public static class PhaseA2ArchitectureTests
{
    public static void RunAll()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("Orthogonal HostId/ModelFamilyId conversions, serialization compat & HostRegistry capability matrix", TestHostModelIdsAndRegistryMatrix),
            ("ProcessSurfaceEngine unified snapshot, DeepSeekApp, stateless GrokBot & macOS Antigravity/agy ClassifyMac", TestProcessSurfaceEngineAndMacClassify),
            ("QuotaCoordinator declarative ServedFamilies, all-host ResetEdge & AGY 7-piece/5-defense invariants", TestQuotaCoordinatorAndAgyInvariants),
            ("ITokenLedgerSource 3-state fault isolation, Grok LogParseCache round-trip & 0 UnobservedTaskException", TestLedgerIsolationAndGrokParseCache),
        };
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"PASS {name}");
        }
        Console.WriteLine("PhaseA2ArchitectureTests GREEN");
    }

    private static void RunIsolated(string prefix, Action<string, string> body)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        var tempRoot = Path.Combine(tempDir, "world");
        var tempCache = Path.Combine(tempDir, "cache");
        var tempSettings = Path.Combine(tempDir, "settings.json");

        var prevRoot = IslandPaths.RootOverride;
        var prevCache = IslandPaths.CacheDirOverride;
        var prevPrefs = Preferences.FileOverride;
        var prevGrokBot = GrokBot.InstalledOverride;
        var prevWinSnap = ProcessSurfaceEngine.WindowsSnapshotOverride;
        var prevMacSnap = ProcessSurfaceEngine.MacSnapshotOverride;

        try
        {
            Directory.CreateDirectory(tempRoot);
            Directory.CreateDirectory(tempCache);
            IslandPaths.RootOverride = tempRoot;
            IslandPaths.CacheDirOverride = tempCache;
            Preferences.FileOverride = tempSettings;
            GrokBot.InstalledOverride = false;
            ProcessSurfaceEngine.WindowsSnapshotOverride = null;
            ProcessSurfaceEngine.MacSnapshotOverride = null;
            ProcessSurfaceEngine.ForgetCache();
            Preferences.Forget();
            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
            ProviderVisibilityStore.Shared.RedetectGuests();

            body(tempRoot, tempCache);
        }
        finally
        {
            ProcessSurfaceEngine.WindowsSnapshotOverride = prevWinSnap;
            ProcessSurfaceEngine.MacSnapshotOverride = prevMacSnap;
            ProcessSurfaceEngine.ForgetCache();
            GrokBot.InstalledOverride = prevGrokBot;
            IslandPaths.RootOverride = prevRoot;
            IslandPaths.CacheDirOverride = prevCache;
            Preferences.FileOverride = prevPrefs;
            Preferences.Forget();
            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
            ProviderVisibilityStore.Shared.RedetectGuests();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    /// 1. 正交 HostId / ModelFamilyId 与 HostRegistry 7 宿主能力矩阵。
    private static void TestHostModelIdsAndRegistryMatrix()
    {
        Expect(HostIds.All.Length == 7, $"expected 7 HostIds (got {HostIds.All.Length})");
        Expect(ModelFamilyIds.All.Length == 6, $"expected 6 ModelFamilyIds (got {ModelFamilyIds.All.Length})");

        // 双向转换与 RawValue 序列化向后兼容
        foreach (var host in HostIds.All)
        {
            var tool = host.ToTriggerTool();
            var display = host.ToDisplayProvider();
            Expect(tool.ToHostId() == host, $"TriggerTool round-trip failed for {host}");
            Expect(display.ToHostId() == host, $"DisplayProvider round-trip failed for {host}");
            Expect(host.RawValue() == display.RawValue(), $"RawValue parity failed for {host}");
            Expect(HostIds.Parse(host.RawValue()) == host, $"HostIds.Parse round-trip failed for {host}");
        }
        // Legacy "gemini" -> HostId.Antigravity compatibility
        Expect(HostIds.Parse("gemini") == HostId.Antigravity, "legacy 'gemini' parses to HostId.Antigravity");
        Expect(HostIds.Parse("  GEMINI  ") == HostId.Antigravity, "trimmed case-insensitive 'gemini' parses to HostId.Antigravity");
        Expect(HostIds.Parse("unknown") is null, "unknown host string returns null");

        // ModelFamilyId <-> DisplayProvider & DisplayName
        Expect(DisplayProvider.Antigravity.ToModelFamilyId() == ModelFamilyId.Gemini, "Antigravity -> Gemini");
        Expect(DisplayProvider.Codex.ToModelFamilyId() == ModelFamilyId.Gpt, "Codex -> Gpt");
        Expect(DisplayProvider.Cursor.ToModelFamilyId() == ModelFamilyId.Grok, "Cursor -> Grok");
        Expect(ModelFamilyId.Gemini.ToDisplayProvider() == DisplayProvider.Antigravity, "Gemini -> Antigravity");
        Expect(ModelFamilyId.Gpt.ToDisplayProvider() == DisplayProvider.Codex, "Gpt -> Codex");
        Expect(ModelFamilyId.Claude.DisplayName() == "Claude", "Claude display name");
        Expect(ModelFamilyId.Gpt.DisplayName() == "GPT", "GPT display name");
        Expect(ModelFamilyId.Gemini.DisplayName() == "Gemini", "Gemini display name");
        Expect(ModelFamilyId.Grok.DisplayName() == "Grok", "Grok display name");
        Expect(ModelFamilyId.Kimi.DisplayName() == "Kimi", "Kimi display name");
        Expect(ModelFamilyId.DeepSeek.DisplayName() == "DeepSeek", "DeepSeek display name");

        // HostRegistry 完整能力矩阵
        Expect(HostRegistry.All.Count == 7, "HostRegistry registers all 7 hosts");
        Expect(HostRegistry.LedgerSources.Count == 7, "all 7 hosts expose ITokenLedgerSource");
        Expect(HostRegistry.InstallationProbes.Count == 7, "all 7 hosts expose IInstallationProbe");
        Expect(HostRegistry.QuotaSources.Count == 4, "4 hosts expose IQuotaSource (Claude/Codex/Antigravity/Kimi)");

        foreach (var host in HostIds.All)
        {
            var connector = HostRegistry.For(host);
            Expect(connector.Descriptor.HostId == host, $"connector descriptor matches {host}");
            Expect(connector.InstallationProbe is not null, $"{host} has InstallationProbe");
            Expect(connector.ProcessSurfaceSpec is not null, $"{host} has ProcessSurfaceSpec");
            Expect(connector.TokenLedger is not null, $"{host} has TokenLedger");
            Expect(ProviderIdentity.DisplayName(host.ToDisplayProvider()) == connector.Descriptor.DisplayName, $"ProviderIdentity.DisplayName delegates to HostRegistry for {host}");
            Expect(ProviderIdentity.Accent(host.ToDisplayProvider()) == connector.Descriptor.Accent, $"ProviderIdentity.Accent delegates to HostRegistry for {host}");
            Expect(ProviderIdentity.CliName(host.ToDisplayProvider()) == connector.Descriptor.CliName, $"ProviderIdentity.CliName delegates to HostRegistry for {host}");
            Expect(ModelFamilyRouter.HostBadge(host.ToTriggerTool()) == connector.Descriptor.HostBadge, $"ModelFamilyRouter.HostBadge delegates to HostRegistry for {host}");
        }

        Expect(HostRegistry.For(HostId.Claude).SignInCapability is not null, "Claude has ISignInCapability");
        Expect(HostRegistry.For(HostId.Codex).SignInCapability is not null, "Codex has ISignInCapability");
        Expect(HostRegistry.For(HostId.Antigravity).SignInCapability is null, "Antigravity SignInCapability is null");
        Expect(HostRegistry.For(HostId.Grok).QuotaSource is null, "Grok QuotaSource is null");
        Expect(HostRegistry.For(HostId.Cursor).QuotaSource is null, "Cursor QuotaSource is null");
        Expect(HostRegistry.For(HostId.DeepSeek).QuotaSource is null, "DeepSeek QuotaSource is null");
        Expect(HostRegistry.For(HostId.DeepSeek).ProcessSurfaceSpec!.Surfaces.Contains(AgentSurface.DeepSeekApp),
            "DeepSeek ProcessSurfaceSpec declares AgentSurface.DeepSeekApp");
    }

    /// 2. ProcessSurfaceEngine 统一快照 + DeepSeekApp + 无状态 GrokBot.Installed + macOS Antigravity/agy 纯函数分类。
    private static void TestProcessSurfaceEngineAndMacClassify()
    {
        RunIsolated("limen-a2-proc-", (_, _) =>
        {
            // (a) Windows DeepSeekApp 识别、--type= 排除、缺命令行返回 Unknown
            var dsMain = new AgentPresences.Running(100, 1, "DeepSeek Harness", @"C:\Apps\DeepSeek Harness\DeepSeek Harness.exe")
            {
                Traits = AgentSurfaces.CommandTraits.Parse("DeepSeek Harness.exe"),
            };
            var dsHelper = new AgentPresences.Running(101, 100, "DeepSeek Harness", @"C:\Apps\DeepSeek Harness\DeepSeek Harness.exe")
            {
                Traits = AgentSurfaces.CommandTraits.Parse("DeepSeek Harness.exe --type=renderer"),
            };
            var dsUnread = new AgentPresences.Running(102, 1, "DeepSeek Harness", null);

            Expect(AgentSurfaces.Evaluate(new[] { dsMain }).Open.Contains(AgentSurface.DeepSeekApp),
                "Windows DeepSeek Harness main process maps to AgentSurface.DeepSeekApp");
            Expect(!AgentSurfaces.Evaluate(new[] { dsHelper }).Open.Contains(AgentSurface.DeepSeekApp),
                "Windows DeepSeek Harness --type=renderer helper is excluded");
            Expect(AgentSurfaces.Evaluate(new[] { dsUnread }).Unknown.Contains(AgentSurface.DeepSeekApp),
                "Windows DeepSeek Harness with unreadable cmdline yields Unknown");

            // (b) 彻底清除 GrokBot._seen 静态污染：进程退出且无二进制时立刻回到 false
            ProcessSurfaceEngine.WindowsSnapshotOverride = () => new[]
            {
                new AgentPresences.Running(1, 0, "explorer"),
                new AgentPresences.Running(80, 1, GrokBot.ProcessName),
            };
            Expect(ProcessSurfaceEngine.IsGrokBotRunningNow(), "Grok Bot running in snapshot -> true");
            Expect(GrokBot.IsInstalled(ProcessSurfaceEngine.IsGrokBotRunningNow(), _ => false),
                "GrokBot reports installed while running");
            // 进程退出
            ProcessSurfaceEngine.WindowsSnapshotOverride = () => new[]
            {
                new AgentPresences.Running(1, 0, "explorer"),
            };
            Expect(!ProcessSurfaceEngine.IsGrokBotRunningNow(), "Grok Bot exited -> IsGrokBotRunningNow immediately false");
            Expect(!GrokBot.IsInstalled(ProcessSurfaceEngine.IsGrokBotRunningNow(), _ => false),
                "CRITICAL: stateless GrokBot immediately flips back to false after process exits without binary");

            // 统一快照驱动 Gone / DesktopGone / Surfaces
            ProcessSurfaceEngine.WindowsSnapshotOverride = () => new[]
            {
                new AgentPresences.Running(1, 0, "explorer"),
                new AgentPresences.Running(20, 1, "claude", @"C:\Users\me\.local\bin\claude.exe")
                {
                    Traits = AgentSurfaces.CommandTraits.Parse("claude"),
                },
                new AgentPresences.Running(30, 1, "Kimi", @"C:\Users\me\AppData\Local\kimi-desktop\Kimi.exe"),
                dsMain,
            };
            var gone = ProcessSurfaceEngine.ReadGone();
            var desktopGone = ProcessSurfaceEngine.ReadDesktopGone();
            var winSurfaces = ProcessSurfaceEngine.ReadSurfacesOnWindows();
            Expect(!gone.Contains(TriggerTool.Claude) && !gone.Contains(TriggerTool.DeepSeek),
                "unified snapshot Gone marks running Claude & DeepSeek alive");
            Expect(gone.Contains(TriggerTool.Codex), "unified snapshot Gone marks absent Codex gone");
            Expect(!desktopGone.Contains(TriggerTool.Kimi), "unified snapshot DesktopGone marks running Kimi desktop alive");
            Expect(winSurfaces is not null
                && winSurfaces.Open.Contains(AgentSurface.ClaudeCode)
                && winSurfaces.Open.Contains(AgentSurface.DeepSeekApp),
                "unified snapshot Surfaces detects ClaudeCode and DeepSeekApp");

            // (c) macOS ClassifyMac 纯函数测试（支持在 Windows 上 100% 离线验证）
            var macTable = new List<MacProcessEntry>
            {
                new(1, 0, "launchd", "/sbin/launchd"),
                new(10, 1, "Antigravity", "/Applications/Antigravity.app/Contents/MacOS/Antigravity"),
                new(11, 10, "Antigravity Helper (Renderer)", "/Applications/Antigravity.app/Contents/Frameworks/Antigravity Helper (Renderer).app/Contents/MacOS/Antigravity Helper (Renderer)"),
                new(12, 10, "Antigravity", "/Applications/Antigravity.app/Contents/MacOS/Antigravity"),
                new(13, 10, "Antigravity", "/Applications/Antigravity.app/Contents/MacOS/Antigravity"),
                new(20, 1, "agy", "/Users/me/.local/bin/agy"),
                new(21, 1, "antigravity", "/Users/me/.local/agy/bin/antigravity"),
                new(30, 1, "Claude", "/Applications/Claude.app/Contents/MacOS/Claude"),
                new(31, 1, "2.1.330", "/Users/me/.local/share/claude/versions/2.1.330"),
                new(40, 1, "Codex", "/Applications/Codex.app/Contents/MacOS/Codex"),
                new(41, 1, "codex", "/usr/local/bin/codex"),
                new(50, 1, "Electron", "/Applications/DeepSeek Harness.app/Contents/MacOS/Electron"),
            };
            var macCmds = new Dictionary<int, string?>
            {
                [10] = "/Applications/Antigravity.app/Contents/MacOS/Antigravity",
                [11] = "Antigravity Helper --type=renderer",
                [12] = "/Applications/Antigravity.app/Contents/MacOS/Antigravity --type=gpu-process",
                [13] = "/Applications/Antigravity.app/Contents/MacOS/Antigravity --import=file:///x/sidecar.js",
                [20] = "agy",
                [21] = "antigravity -p headless",
                [30] = "/Applications/Claude.app/Contents/MacOS/Claude",
                [31] = "claude",
                [40] = "/Applications/Codex.app/Contents/MacOS/Codex",
                [41] = "codex",
                [50] = "/Applications/DeepSeek Harness.app/Contents/MacOS/Electron",
            };
            var macReading = ProcessSurfaceEngine.ClassifyMac(macTable, pid => macCmds.GetValueOrDefault(pid));
            Expect(macReading.Open.Contains(AgentSurface.AntigravityApp), "macOS ClassifyMac detects Antigravity.app main process");
            Expect(macReading.Open.Contains(AgentSurface.AgyCli), "macOS ClassifyMac detects interactive agy CLI");
            Expect(macReading.Open.Contains(AgentSurface.ClaudeApp) && macReading.Open.Contains(AgentSurface.ClaudeCode),
                "macOS ClassifyMac detects ClaudeApp and ClaudeCode");
            Expect(macReading.Open.Contains(AgentSurface.CodexApp) && macReading.Open.Contains(AgentSurface.CodexCli),
                "macOS ClassifyMac detects CodexApp and CodexCli");
            Expect(macReading.Open.Contains(AgentSurface.DeepSeekApp), "macOS ClassifyMac detects DeepSeek Harness.app");
            Expect(macReading.Unknown.Count == 0, "no Unknown surfaces when all command lines are readable");

            // Electron Helper (--type=) / sidecar (--import=) / headless agy (-p/--print/--prompt) 必须排除
            var helpersOnly = new List<MacProcessEntry>
            {
                new(11, 10, "Antigravity Helper", "/Applications/Antigravity.app/Contents/Frameworks/Antigravity Helper.app/Contents/MacOS/Antigravity Helper"),
                new(12, 10, "Antigravity", "/Applications/Antigravity.app/Contents/MacOS/Antigravity"),
                new(13, 10, "Antigravity", "/Applications/Antigravity.app/Contents/MacOS/Antigravity"),
                new(20, 1, "agy", "/Users/me/.local/bin/agy"),
                new(21, 1, "agy", "/Users/me/.local/bin/agy"),
                new(22, 1, "antigravity", "/Users/me/.local/agy/bin/antigravity"),
            };
            var helperCmds = new Dictionary<int, string?>
            {
                [11] = "Antigravity Helper",
                [12] = "Antigravity --type=utility",
                [13] = "Antigravity --import=file:///sidecar.js",
                [20] = "agy -p usage",
                [21] = "agy --print",
                [22] = "antigravity --prompt=hello",
            };
            var helperReading = ProcessSurfaceEngine.ClassifyMac(helpersOnly, pid => helperCmds.GetValueOrDefault(pid));
            Expect(helperReading.Open.Count == 0 && helperReading.Unknown.Count == 0,
                "macOS ClassifyMac excludes Helpers, --type=, --import=, and headless agy (-p/--print/--prompt)");

            // 命令行不可读返回 Unknown（不误判为 Open，也不盲目关掉门控）
            var unreadableTable = new List<MacProcessEntry>
            {
                new(10, 1, "Antigravity", "/Applications/Antigravity.app/Contents/MacOS/Antigravity"),
                new(20, 1, "agy", "/Users/me/.local/bin/agy"),
            };
            var unreadReading = ProcessSurfaceEngine.ClassifyMac(unreadableTable, _ => null);
            Expect(unreadReading.Open.Count == 0
                && unreadReading.Unknown.Contains(AgentSurface.AntigravityApp)
                && unreadReading.Unknown.Contains(AgentSurface.AgyCli),
                "macOS ClassifyMac marks unreadable cmdline Antigravity/agy as Unknown");

            // OwnProcesses 排除防自唤醒（模拟 Limen 自身探测拉起 agy + 子进程）
            var prevStartOf = OwnProcesses.StartOf;
            try
            {
                var t0 = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
                OwnProcesses.StartOf = pid => pid switch
                {
                    900 => t0,
                    901 => t0.AddSeconds(1),
                    _ => t0.AddMinutes(-10),
                };
                var selfProbeTable = new List<MacProcessEntry>
                {
                    new(900, 1, "agy", "/Users/me/.local/bin/agy"),
                    new(901, 900, "Antigravity", "/Applications/Antigravity.app/Contents/MacOS/Antigravity"),
                };
                using (OwnProcesses.Register(900, t0))
                {
                    var filteredMac = ProcessSurfaceEngine.ExcludeOwnMacProcesses(selfProbeTable);
                    var selfReading = ProcessSurfaceEngine.ClassifyMac(filteredMac, _ => "agy");
                    Expect(selfReading.Open.Count == 0 && selfReading.Unknown.Count == 0,
                        "OwnProcesses exclusion prevents macOS self-probe from waking AntigravityApp or AgyCli");
                }
            }
            finally
            {
                OwnProcesses.StartOf = prevStartOf;
            }
        });
    }

    /// 3. QuotaCoordinator 声明式 ServedFamilies + 全宿主 ResetEdge + AGY 7 件套隔离与 5 硬防线不变量。
    private static void TestQuotaCoordinatorAndAgyInvariants()
    {
        var now = new DateTimeOffset(2026, 12, 7, 6, 0, 0, TimeSpan.Zero);

        // (a) 声明式 ServedFamilies 动态解析（真实 AGY 池）
        var agySnap = new AntigravityQuotaSnapshot(
            GeminiFiveHour: new AntigravityQuotaBucket(0.20, now.AddHours(4)),
            GeminiWeekly: new AntigravityQuotaBucket(0.30, now.AddDays(5)),
            ThirdPartyFiveHour: new AntigravityQuotaBucket(0.40, now.AddHours(3)),
            ThirdPartyWeekly: new AntigravityQuotaBucket(0.55, now.AddDays(4)));

        var input = new QuotaPoolInput(
            IsHostShown: p => p == DisplayProvider.Antigravity,
            IsHostDetected: p => p == DisplayProvider.Antigravity,
            AppUsage.Empty, null,
            AppUsage.Empty, null,
            null, null, null, null,
            agySnap, null, now.AddMinutes(-1),
            ShowsRemaining: true,
            now,
            TimeSpan.FromMinutes(15));

        var pools = QuotaCoordinator.EvaluatePools(input);
        Expect(pools.Count == 2, $"expected 2 AGY pools (got {pools.Count})");
        foreach (var pool in pools)
        {
            Expect(!pool.SourceLabel.Contains("3P", StringComparison.OrdinalIgnoreCase),
                $"zero user-visible '3P'/'3p' in SourceLabel (got '{pool.SourceLabel}')");
        }
        var claudeSuppliers = QuotaCoordinator.SupplyingHostsFor(ModelFamilyId.Claude, pools);
        var gptSuppliers = QuotaCoordinator.SupplyingHostsFor(ModelFamilyId.Gpt, pools);
        var geminiSuppliers = QuotaCoordinator.SupplyingHostsFor(ModelFamilyId.Gemini, pools);
        Expect(claudeSuppliers.Count == 1 && claudeSuppliers[0] == HostId.Antigravity,
            "SupplyingHostsFor(Claude) returns [Antigravity] from declarative ServedFamilies");
        Expect(gptSuppliers.Count == 1 && gptSuppliers[0] == HostId.Antigravity,
            "SupplyingHostsFor(Gpt) returns [Antigravity] from declarative ServedFamilies");
        Expect(geminiSuppliers.Count == 0,
            "SupplyingHostsFor(Gemini) excludes native-direct pool");

        // (b) 证明零 Antigravity 硬编码：任意其他宿主（如 Kimi）声明跨宿主池服务 Claude 时，
        //     SupplyingHostsFor 与 RoutedActivity.Away / HasOnlineCrossHostQuotaPool 全部动态跟随该宿主！
        var customPool = new QuotaPoolReading(
            PoolId: "kimi-shared-claude",
            SourceHost: HostId.Kimi,
            SourceLabel: "Kimi",
            ServedFamilies: new[] { ModelFamilyId.Claude },
            IsNativeDirect: false,
            Windows: new[] { new StatusQuotaWindow("5h", "80%", 0.20) { Ratio = 0.80 } },
            Stale: false,
            Plan: null,
            UpdatedAt: now,
            ErrorCaption: null,
            Notes: Array.Empty<StatusPhrase>());

        var customSuppliers = QuotaCoordinator.SupplyingHostsFor(ModelFamilyId.Claude, new[] { customPool });
        Expect(customSuppliers.Count == 1 && customSuppliers[0] == HostId.Kimi,
            "SupplyingHostsFor dynamically resolves non-Antigravity supplying host (Kimi)");

        var kimiOpenPresence = new Dictionary<TriggerTool, AgentPresence>
        {
            [TriggerTool.Claude] = AgentPresence.Closed,
            [TriggerTool.Antigravity] = AgentPresence.Closed,
            [TriggerTool.Kimi] = AgentPresence.Open,
        };
        var kimiClosedPresence = new Dictionary<TriggerTool, AgentPresence>
        {
            [TriggerTool.Claude] = AgentPresence.Closed,
            [TriggerTool.Antigravity] = AgentPresence.Open, // AGY 开着也不应影响由 Kimi 供电的池
            [TriggerTool.Kimi] = AgentPresence.Closed,
        };
        Func<DisplayProvider, IReadOnlyCollection<TriggerTool>> customLookup = p =>
            p == DisplayProvider.Claude ? new[] { TriggerTool.Kimi } : Array.Empty<TriggerTool>();

        Expect(RoutedActivity.HasOnlineCrossHostQuotaPool(DisplayProvider.Claude, kimiOpenPresence, customLookup),
            "RoutedActivity.HasOnlineCrossHostQuotaPool recognizes Kimi Open without Antigravity hardcoding");
        Expect(!RoutedActivity.HasOnlineCrossHostQuotaPool(DisplayProvider.Claude, kimiClosedPresence, customLookup),
            "RoutedActivity.HasOnlineCrossHostQuotaPool ignores unrelated Antigravity Open when supplier is Kimi Closed");
        Expect(RoutedActivity.Away(DisplayProvider.Claude, Array.Empty<ScannedSession>(), kimiOpenPresence, now,
            customLookup, isNativeDetected: _ => false) is null,
            "RoutedActivity.Away keeps Claude awake while dynamic supplier Kimi is Open");
        Expect(RoutedActivity.Away(DisplayProvider.Claude, Array.Empty<ScannedSession>(), kimiClosedPresence, now,
            customLookup, isNativeDetected: _ => false) == AgentPresence.Closed,
            "RoutedActivity.Away sleeps Claude when dynamic supplier Kimi is Closed (even if Antigravity is Open)");

        // (c) 全宿主 ResetEdge 边沿检测：覆盖 Claude / Codex / Kimi (5h/Weekly/Month) / Antigravity (4 桶)
        var prevCheck = now.AddSeconds(-30);
        var boundaries = new (HostId Host, bool IsShown, IReadOnlyList<DateTimeOffset> Boundaries)[]
        {
            (HostId.Claude, true, new[] { now.AddMinutes(10) }),
            (HostId.Codex, true, new[] { now.AddSeconds(-60) }), // 早于 previous，不重复触发
            (HostId.Antigravity, true, new[] { now.AddHours(2), now.AddSeconds(-5) }), // 3P 桶跨过重置边沿
            (HostId.Kimi, true, new[] { now.AddHours(1), now }), // Month 桶恰好在 now 跨过重置边沿
        };
        var due = QuotaCoordinator.HostsPassingResetBoundary(boundaries, prevCheck, now);
        Expect(due.Count == 2 && due.Contains(HostId.Antigravity) && due.Contains(HostId.Kimi),
            $"ResetEdge detects Antigravity and Kimi boundaries (got [{string.Join(",", due)}])");

        // 隐藏宿主不触发 ResetEdge
        var hiddenBoundaries = new (HostId Host, bool IsShown, IReadOnlyList<DateTimeOffset> Boundaries)[]
        {
            (HostId.Antigravity, false, new[] { now.AddSeconds(-5) }),
            (HostId.Kimi, false, new[] { now }),
        };
        Expect(QuotaCoordinator.HostsPassingResetBoundary(hiddenBoundaries, prevCheck, now).Count == 0,
            "ResetEdge skips hidden hosts");

        // (d) AGY 7 件套隔离 + 5 硬防线 + 受保护轮询档位完整不变量校验
        Expect(RefreshIntervalStore.Presets.SequenceEqual(new[] { 300, 900, 1800 }),
            "protected 5m/15m/30m polling presets remain intact");
        Expect(AntigravityUsageProbe.IsolatedKeys.SequenceEqual(new[]
        {
            "USERPROFILE", "HOME", "LOCALAPPDATA", "APPDATA", "TEMP", "TMP", "ANTIGRAVITY_GEMINI_DIR",
        }), "AntigravityUsageProbe preserves all 7 isolated environment keys");

        var fakeIso = Path.Combine(Path.GetTempPath(), "limen-a2-iso-check");
        var env = AntigravityUsageProbe.BuildEnvironment(fakeIso, key => key switch
        {
            "SystemRoot" => @"C:\Windows",
            "USERPROFILE" => @"C:\Users\real-user",
            "HOMEDRIVE" => "C:",
            "HOMEPATH" => @"\Users\real-user",
            "SECRET_API_KEY" => "sk-secret",
            _ => null,
        });
        foreach (var key in AntigravityUsageProbe.IsolatedKeys)
        {
            Expect(env.TryGetValue(key, out var val) && val.StartsWith(fakeIso, StringComparison.OrdinalIgnoreCase),
                $"isolated key {key} points inside isoRoot");
        }
        Expect(!env.ContainsKey("HOMEDRIVE") && !env.ContainsKey("HOMEPATH") && !env.ContainsKey("SECRET_API_KEY"),
            "HOMEDRIVE, HOMEPATH and non-whitelisted secrets are stripped");
        Expect(env["AGY_CLI_DISABLE_AUTO_UPDATE"] == "true"
            && env["AGY_CLI_NONINTERACTIVE_HEADLESS"] == "true"
            && env["NUNTIA_SKIP_HOOKS"] == "1"
            && env["MEMORIA_SKIP_HOOKS"] == "1"
            && env["BROWSER"].EndsWith("hostname.exe", StringComparison.OrdinalIgnoreCase),
            "all 5 forced defense environment variables remain intact");
        Expect(AntigravityUsageProbe.ChooseAgy(@"C:\fake\agy.cmd", "", _ => false) is null,
            "ChooseAgy still rejects .cmd shell wrappers");
        Expect(AntigravityUsageStore.ManualProbeFloor == TimeSpan.FromSeconds(60),
            "AntigravityUsageStore preserves 60s ManualProbeFloor");
    }

    /// 4. ITokenLedgerSource 三态隔离（单家族 Faulted 绝不连坐）+ Grok LogParseCache 往返 + 0 UnobservedTaskException。
    private static void TestLedgerIsolationAndGrokParseCache()
    {
        var unobserved = 0;
        void OnUnobserved(object? _, UnobservedTaskExceptionEventArgs e)
        {
            Interlocked.Increment(ref unobserved);
            e.SetObserved();
        }
        TaskScheduler.UnobservedTaskException += OnUnobserved;

        try
        {
            RunIsolated("limen-a2-ledger-", (tempRoot, tempCache) =>
            {
                var now = DateTimeOffset.Now;

                // (a) 构造 7 路模拟数据源：DeepSeek Faulted 仅跳过 DeepSeek，其余 5 桶全部正常提交
                var okEvents = new Dictionary<HostId, IReadOnlyList<TokenEvent>>
                {
                    [HostId.Claude] = new[] { new TokenEvent(TriggerTool.Claude, now.AddMinutes(-5), "claude-opus-4-6", 1000, 200, 0, 500) },
                    [HostId.Codex] = new[] { new TokenEvent(TriggerTool.Codex, now.AddMinutes(-5), "gpt-5.4", 1200, 300, 0, 400) },
                    [HostId.Antigravity] = new[] { new TokenEvent(TriggerTool.Antigravity, now.AddMinutes(-5), "gemini-4-neon", 800, 200, 0, 300) },
                    [HostId.Grok] = new[] { new TokenEvent(TriggerTool.Grok, now.AddMinutes(-5), "grok-4", 600, 150, 0, 200, SelfReportedCostUSD: 0.12) },
                    [HostId.Cursor] = Array.Empty<TokenEvent>(),
                    [HostId.Kimi] = new[] { new TokenEvent(TriggerTool.Kimi, now.AddMinutes(-5), "kimi-k2", 900, 100, 0, 100) },
                    [HostId.DeepSeek] = new[] { new TokenEvent(TriggerTool.DeepSeek, now.AddMinutes(-5), "deepseek-chat", 700, 100, 0, 100) },
                };

                IReadOnlyList<ITokenLedgerSource> BuildSources(HostId? faultedHost, HostId? unavailableHost = null) =>
                    HostIds.All.Select(host => (ITokenLedgerSource)new FakeLedgerSource(
                        host,
                        HostRegistry.For(host).TokenLedger!.AffectedFamilies,
                        () =>
                        {
                            if (host == faultedHost)
                                return new LedgerScanResult(LedgerScanStatus.Faulted, Array.Empty<TokenEvent>(), new IOException($"boom {host}"));
                            if (host == unavailableHost)
                                return new LedgerScanResult(LedgerScanStatus.Unavailable, Array.Empty<TokenEvent>(), PruneSavedHostTotals: true);
                            return new LedgerScanResult(LedgerScanStatus.Ok, okEvents[host]);
                        })).ToArray();

                // DeepSeek Faulted -> 仅跳过 DeepSeek
                var store = new CostStore();
                store.RefreshAsync(BuildSources(faultedHost: HostId.DeepSeek, unavailableHost: HostId.Cursor)).GetAwaiter().GetResult();
                Expect(store.SummaryForModel(DisplayProvider.DeepSeek).AsOf is null, "DeepSeek Faulted skips DeepSeek model bucket");
                foreach (var healthy in new[] { DisplayProvider.Claude, DisplayProvider.Codex, DisplayProvider.Antigravity, DisplayProvider.Grok, DisplayProvider.Kimi })
                {
                    Expect(store.SummaryForModel(healthy).AsOf is not null && store.SummaryForModel(healthy).TodayTokens > 0,
                        $"DeepSeek Faulted does NOT block healthy {healthy} bucket");
                }

                // Codex Faulted -> 仅跳过 Gpt (DisplayProvider.Codex)
                var storeCodex = new CostStore();
                storeCodex.RefreshAsync(BuildSources(faultedHost: HostId.Codex)).GetAwaiter().GetResult();
                Expect(storeCodex.SummaryForModel(DisplayProvider.Codex).AsOf is null, "Codex Faulted skips GPT model bucket");
                foreach (var healthy in new[] { DisplayProvider.Claude, DisplayProvider.Antigravity, DisplayProvider.Grok, DisplayProvider.Kimi, DisplayProvider.DeepSeek })
                {
                    Expect(storeCodex.SummaryForModel(healthy).AsOf is not null && storeCodex.SummaryForModel(healthy).TodayTokens > 0,
                        $"Codex Faulted does NOT block healthy {healthy} bucket");
                }

                // Grok Faulted -> 仅跳过 Grok
                var storeGrok = new CostStore();
                storeGrok.RefreshAsync(BuildSources(faultedHost: HostId.Grok)).GetAwaiter().GetResult();
                Expect(storeGrok.SummaryForModel(DisplayProvider.Grok).AsOf is null, "Grok Faulted skips Grok model bucket");
                foreach (var healthy in new[] { DisplayProvider.Claude, DisplayProvider.Codex, DisplayProvider.Antigravity, DisplayProvider.Kimi, DisplayProvider.DeepSeek })
                {
                    Expect(storeGrok.SummaryForModel(healthy).AsOf is not null && storeGrok.SummaryForModel(healthy).TodayTokens > 0,
                        $"Grok Faulted does NOT block healthy {healthy} bucket");
                }

                // Cursor Unavailable -> 所有 6 桶全部提交
                var storeCursorUnavail = new CostStore();
                storeCursorUnavail.RefreshAsync(BuildSources(faultedHost: null, unavailableHost: HostId.Cursor)).GetAwaiter().GetResult();
                foreach (var family in CostStore.ModelFamilies)
                {
                    Expect(storeCursorUnavail.SummaryForModel(family).AsOf is not null,
                        $"Cursor Unavailable commits {family} cleanly");
                }

                // (b) GrokLogReader + grok-parse-cache.v1.json 往返：保留 SelfReportedCostUSD 与 ResponseKey 跨文件去重
                var grokDirA = Path.Combine(IslandPaths.GrokSessionsRoot, "proj-a", "sess-1");
                var grokDirB = Path.Combine(IslandPaths.GrokSessionsRoot, "proj-b", "sess-2");
                Directory.CreateDirectory(grokDirA);
                Directory.CreateDirectory(grokDirB);
                var ts = DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds();
                var lineShared = JsonSerializer.Serialize(new
                {
                    timestamp = ts,
                    @params = new
                    {
                        update = new
                        {
                            sessionUpdate = "turn_completed",
                            prompt_id = "prompt-dup-1",
                            usage = new
                            {
                                inputTokens = 1000,
                                outputTokens = 50,
                                cachedReadTokens = 900,
                                cacheCreationTokens = 40,
                                costUsdTicks = 158_652_000L, // $0.0158652
                            },
                        },
                    },
                });
                var lineUnique = JsonSerializer.Serialize(new
                {
                    timestamp = ts + 5,
                    @params = new
                    {
                        update = new
                        {
                            sessionUpdate = "turn_completed",
                            prompt_id = "prompt-unique-2",
                            usage = new
                            {
                                inputTokens = 500,
                                outputTokens = 25,
                                cachedReadTokens = 400,
                                cacheCreationTokens = 0,
                                costUsdTicks = 42_000_000L, // $0.0042
                            },
                        },
                    },
                });
                var fileA = Path.Combine(grokDirA, "updates.jsonl");
                var fileB = Path.Combine(grokDirB, "updates.jsonl");
                File.WriteAllText(fileA, lineShared + "\n");
                // fileB 重复了 prompt-dup-1，并包含新 prompt-unique-2
                File.WriteAllText(fileB, lineShared + "\n" + lineUnique + "\n");

                var coldEvents = GrokLogReader.Scan(30);
                var cacheFile = Path.Combine(tempCache, GrokLogReader.CacheFileName);
                Expect(File.Exists(cacheFile), "GrokLogReader writes grok-parse-cache.v1.json into isolated CacheDir");
                Expect(coldEvents.Count == 2, $"cold Grok scan deduplicates cross-file prompt_id (expected 2, got {coldEvents.Count})");
                var totalDollars = coldEvents.Sum(e => e.Dollars);
                Expect(Math.Abs(totalDollars - (0.0158652 + 0.0042)) < 1e-10,
                    $"cold Grok scan preserves exact SelfReportedCostUSD (got {totalDollars})");

                // Warm reload from disk cache with throwing parser -> proves 100% cache hit & full field round-trip
                var reloadedCache = new LogParseCache(TriggerTool.Grok, GrokLogReader.CacheFileName, tempCache);
                var warmRaw = reloadedCache.Walk(
                    new[] { fileA, fileB },
                    DateTimeOffset.Now.AddDays(-30),
                    _ => throw new InvalidOperationException("warm Grok cache must not re-parse unchanged files"));
                var warmEvents = GrokLogReader.Deduplicate(warmRaw, DateTimeOffset.Now.AddDays(-30));
                Expect(warmEvents.Count == 2, $"warm Grok cache preserves ResponseKey cross-file dedup (got {warmEvents.Count})");
                Expect(warmEvents.All(e => e.SelfReportedCostUSD is not null && e.ResponseKey is not null),
                    "warm Grok cache round-trips SelfReportedCostUSD and ResponseKey");
                Expect(Math.Abs(warmEvents.Sum(e => e.Dollars) - totalDollars) < 1e-10,
                    "warm Grok cache preserves exact dollar totals");

                // 验证 5 份旧缓存文件名版本零改动（源码不变量检查）
                var repoCostDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "AgentIsland.Core", "Cost"));
                if (Directory.Exists(repoCostDir))
                {
                    Expect(File.ReadAllText(Path.Combine(repoCostDir, "ClaudeLogReader.cs")).Contains("claude-parse-cache.v3.json"), "claude v3 cache filename unchanged");
                    Expect(File.ReadAllText(Path.Combine(repoCostDir, "CodexLogReader.cs")).Contains("codex-parse-cache.v5.json"), "codex v5 cache filename unchanged");
                    Expect(File.ReadAllText(Path.Combine(repoCostDir, "AntigravityLogReader.cs")).Contains("antigravity-parse-cache.v2.json"), "antigravity v2 cache filename unchanged");
                    Expect(File.ReadAllText(Path.Combine(repoCostDir, "KimiLogReader.cs")).Contains("kimi-parse-cache.v5.json"), "kimi v5 cache filename unchanged");
                    Expect(File.ReadAllText(Path.Combine(repoCostDir, "DeepSeekLogReader.cs")).Contains("deepseek-parse-cache.v2.json"), "deepseek v2 cache filename unchanged");
                }
            });

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Expect(Volatile.Read(ref unobserved) == 0, $"expected 0 UnobservedTaskException after GC (got {unobserved})");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    private sealed class FakeLedgerSource(
        HostId hostId,
        IReadOnlySet<ModelFamilyId> affectedFamilies,
        Func<LedgerScanResult> scan) : ITokenLedgerSource
    {
        private static readonly IReadOnlyDictionary<string, string> Empty =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public HostId HostId => hostId;
        public IReadOnlySet<ModelFamilyId> AffectedFamilies => affectedFamilies;
        public LedgerScanResult Scan(int lookbackDays, LedgerScanContext context) => scan();
        public IReadOnlyDictionary<string, string> ModelNames() => Empty;
        public IReadOnlyDictionary<string, string>? RoutedModels() => null;
    }
}
