using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.Usage;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// Phase A1（解耦显隐 / 封探针裂口 / 退役 ByHost / P1 收口）隔离回归单测：
/// 严格在临时目录内通过 RootOverride / CacheDirOverride / Preferences.FileOverride 隔离，
/// 测完完整恢复，0 污染真实 settings.json，0 拉起真实 agy.exe / claude。
public static class PhaseA1RegressionTests
{
    public static void RunAll()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("P0-1 decoupling: hiding Gemini pet keeps Antigravity host shown and Claude/GPT cross-host quota intact", TestHidingGeminiKeepsAntigravitySourceAndCrossHostQuota),
            ("P0-1 migration: one-time idempotent migration moves legacy shown/hidden into modelPinned/modelHidden cleanly", TestLegacyVisibilityOneTimeIdempotentMigration),
            ("P0-2 probe isolation: Cursor-only install keeps Grok IsShown=false and suppresses Grok native noise", TestCursorOnlyInstallProbeIsolationAndGrokSanitize),
            ("P0-3 retirement: Preferences.RemoveRetiredKeys cleans legacy PetRoutingMode without harming other keys", TestRetiredPetRoutingModeCleanup),
            ("P1 fixes: CLAUDE_CONFIG_DIR/CODEX_HOME probe, undetected native active session awake, cross-host Grok closed copy", TestP1EnvProbesAndRoutedSleepCopy),
        };
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"PASS {name}");
        }
        Console.WriteLine("PhaseA1RegressionTests GREEN");
    }

    private static void RunIsolated(string prefix, Action<string> body)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        var tempRoot = Path.Combine(tempDir, "world");
        var tempCache = Path.Combine(tempDir, "cache");
        var tempSettings = Path.Combine(tempDir, "settings.json");

        var prevRoot = IslandPaths.RootOverride;
        var prevCache = IslandPaths.CacheDirOverride;
        var prevPrefs = Preferences.FileOverride;
        var prevGrokBot = GrokBot.InstalledOverride;

        try
        {
            Directory.CreateDirectory(tempRoot);
            IslandPaths.RootOverride = tempRoot;
            IslandPaths.CacheDirOverride = tempCache;
            Preferences.FileOverride = tempSettings;
            GrokBot.InstalledOverride = false;
            Preferences.Forget();
            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
            ProviderVisibilityStore.Shared.RedetectGuests();

            body(tempRoot);
        }
        finally
        {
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

    /// P0-1 解耦回归：已装 Antigravity 下隐藏 Gemini 宠物 ->
    /// IsModelHidden(Antigravity) == true、Gemini 离开 VisibleCharacters，
    /// 但 ProviderVisibilityStore.IsShown(Antigravity) 仍为 true（0 触发 PropertyChanged），
    /// StatusTaskRows.ResolveQuota(Claude) 完整保留 Antigravity 额度电池且 HasLinkedCrossHostQuota(Claude) == true。
    private static void TestHidingGeminiKeepsAntigravitySourceAndCrossHostQuota()
    {
        RunIsolated("limen-a1-p01-decouple-", _ =>
        {
            var agyDir = Path.Combine(IslandPaths.Home, ".gemini", "antigravity");
            Directory.CreateDirectory(agyDir);
            ProviderVisibilityStore.Shared.RedetectGuests();

            Expect(ProviderVisibilityStore.Shared.IsDetected(DisplayProvider.Antigravity), "Antigravity detected in isolated temp root");
            Expect(ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Antigravity), "Antigravity host starts shown");

            var visibilityEvents = 0;
            void OnVisChanged(object? _, System.ComponentModel.PropertyChangedEventArgs __) => visibilityEvents++;
            ProviderVisibilityStore.Shared.PropertyChanged += OnVisChanged;

            try
            {
                // 用户在 Models 页或抽屉右键隐藏 Gemini 宠物
                DrawerStore.Shared.SetModelShown(DisplayProvider.Antigravity, shown: false);

                Expect(DrawerStore.Shared.IsModelHidden(DisplayProvider.Antigravity), "Gemini marked hidden in model visibility");
                Expect(ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Antigravity),
                    "CRITICAL: hiding Gemini pet MUST keep ProviderVisibilityStore.IsShown(Antigravity) == true");
                Expect(visibilityEvents == 0,
                    $"CRITICAL: SetModelShown must NOT fire ProviderVisibilityStore.PropertyChanged (got {visibilityEvents})");

                var now = new DateTimeOffset(2026, 12, 7, 2, 0, 0, TimeSpan.Zero);
                var agySnap = new AntigravityQuotaSnapshot(
                    GeminiFiveHour: new AntigravityQuotaBucket(0.15, now.AddHours(4)),
                    GeminiWeekly: new AntigravityQuotaBucket(0.25, now.AddDays(5)),
                    ThirdPartyFiveHour: new AntigravityQuotaBucket(0.35, now.AddHours(3)),
                    ThirdPartyWeekly: new AntigravityQuotaBucket(0.50, now.AddDays(4)));

                var quotaInput = new QuotaPoolInput(
                    ProviderVisibilityStore.Shared.IsShown,
                    p => ProviderVisibilityStore.Shared.IsDetected(p.Character()),
                    AppUsage.Empty, null,
                    AppUsage.Empty, null,
                    null, null, null, null,
                    agySnap, null, now.AddMinutes(-1),
                    ShowsRemaining: true,
                    now,
                    TimeSpan.FromMinutes(15));

                var presence = new Dictionary<TriggerTool, AgentPresence>
                {
                    [TriggerTool.Antigravity] = AgentPresence.Open,
                    [TriggerTool.Claude] = AgentPresence.Closed,
                    [TriggerTool.Codex] = AgentPresence.Closed,
                };

                var visible = RoutedActivity.VisibleCharacters(
                    DisplayProviders.All,
                    ProviderVisibilityStore.Shared.IsShown,
                    DrawerStore.Shared.IsModelHidden,
                    Array.Empty<ScannedSession>(),
                    presence,
                    now,
                    p => StatusTaskRows.HasLinkedCrossHostQuota(p, quotaInput),
                    DrawerStore.Shared.IsModelPinned);

                Expect(!visible[DisplayProvider.Antigravity], "hidden Gemini is removed from drawer VisibleCharacters");
                Expect(visible[DisplayProvider.Claude], "Claude remains visible via Antigravity cross-host quota pool");
                Expect(visible[DisplayProvider.Codex], "GPT remains visible via Antigravity cross-host quota pool");

                Expect(StatusTaskRows.HasLinkedCrossHostQuota(DisplayProvider.Claude, quotaInput),
                    "HasLinkedCrossHostQuota(Claude) stays true while Gemini pet is hidden");
                var claudeQuota = StatusTaskRows.ResolveQuota(DisplayProvider.Claude, quotaInput);
                Expect(claudeQuota is { Sources.Count: 1 }
                    && claudeQuota.Sources[0].PoolId == QuotaPoolIds.AgyThirdParty
                    && claudeQuota.Sources[0].HasReading,
                    "StatusTaskRows.ResolveQuota(Claude) preserves Antigravity battery after hiding Gemini");

                // 方案 A：隐藏 Gemini 宠物后，AGY Open 仍继续给 Clawd 供电不误睡
                var claudeAway = RoutedActivity.Away(
                    DisplayProvider.Claude,
                    Array.Empty<ScannedSession>(),
                    presence,
                    now,
                    p => StatusTaskRows.HasLinkedCrossHostQuota(p, quotaInput),
                    p => ProviderVisibilityStore.Shared.IsDetected(p.Character()));
                Expect(claudeAway is null, "Plan A: hiding Gemini does not put AGY-supplied Clawd to sleep");
            }
            finally
            {
                ProviderVisibilityStore.Shared.PropertyChanged -= OnVisChanged;
            }
        });
    }

    /// P0-1 老配置一次性幂等迁移回归：
    /// 1) 预置 shown: ["antigravity", "claude", "grok"] + hidden: ["codex", "cursor", "deepseek", "kimi"] ->
    ///    迁入 modelPinned / modelHidden（过滤 cursor），清空 _shown / _hidden，未装宿主 IsShown 恒 false；
    /// 2) 预置 hidden: ["antigravity"]（已装 AGY 此前被隐藏）-> 迁移后 AGY IsShown 自动恢复 true 且抽屉保持隐藏；
    /// 3) 再次加载不重复迁移（幂等）。
    private static void TestLegacyVisibilityOneTimeIdempotentMigration()
    {
        RunIsolated("limen-a1-p01-migrate-", _ =>
        {
            // 安装 Antigravity 作为已装宿主，其余均为未装宿主
            Directory.CreateDirectory(Path.Combine(IslandPaths.Home, ".gemini", "antigravity"));
            ProviderVisibilityStore.Shared.RedetectGuests();

            // 场景 1：老配置混合 shown/hidden（含非字符槽位 cursor）
            Preferences.Set("AgentIsland.drawer.shown", new List<string> { "antigravity", "claude", "grok" });
            Preferences.Set("AgentIsland.drawer.hidden", new List<string> { "codex", "cursor", "deepseek", "kimi" });
            Preferences.Remove("AgentIsland.drawer.modelPinned");
            Preferences.Remove("AgentIsland.drawer.modelHidden");
            Preferences.Remove(DrawerStore.ModelVisibilityMigratedKey);
            Preferences.Forget();

            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();

            Expect(Preferences.Get<bool>(DrawerStore.ModelVisibilityMigratedKey), "migration flag persisted true");
            Expect((Preferences.Get<List<string>?>("AgentIsland.drawer.shown") ?? new List<string>()).Count == 0,
                "legacy shown list cleared on disk");
            Expect((Preferences.Get<List<string>?>("AgentIsland.drawer.hidden") ?? new List<string>()).Count == 0,
                "legacy hidden list cleared on disk");

            Expect(DrawerStore.Shared.IsModelPinned(DisplayProvider.Antigravity), "antigravity migrated to modelPinned");
            Expect(DrawerStore.Shared.IsModelPinned(DisplayProvider.Claude), "claude migrated to modelPinned");
            Expect(DrawerStore.Shared.IsModelPinned(DisplayProvider.Grok), "grok migrated to modelPinned (not blocked by cursor in hidden)");

            Expect(DrawerStore.Shared.IsModelHidden(DisplayProvider.Codex), "codex migrated to modelHidden");
            Expect(DrawerStore.Shared.IsModelHidden(DisplayProvider.DeepSeek), "deepseek migrated to modelHidden");
            Expect(DrawerStore.Shared.IsModelHidden(DisplayProvider.Kimi), "kimi migrated to modelHidden");
            var persistedModelHidden = Preferences.Get<List<string>?>("AgentIsland.drawer.modelHidden") ?? new List<string>();
            Expect(!persistedModelHidden.Contains("cursor"), "non-character 'cursor' is not migrated into modelHidden");

            // 未装宿主 IsShown 恒为 false，已装 Antigravity IsShown 为 true
            Expect(ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Antigravity), "installed Antigravity IsShown == true");
            foreach (var uninstalled in new[] { DisplayProvider.Claude, DisplayProvider.Codex, DisplayProvider.DeepSeek, DisplayProvider.Kimi, DisplayProvider.Grok })
            {
                Expect(!ProviderVisibilityStore.Shared.IsShown(uninstalled),
                    $"CRITICAL: uninstalled {uninstalled} IsShown stays false after migration");
            }

            // 幂等性验证：迁移标记为 true 后，即使外部写入 _hidden 并 reload，不再重复迁移
            DrawerStore.Shared.SetShown(DisplayProvider.Antigravity, false);
            Preferences.Forget();
            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
            Expect(!DrawerStore.Shared.IsModelHidden(DisplayProvider.Antigravity),
                "second load is idempotent and does not re-migrate _hidden into _modelHidden");
            Expect(!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Antigravity),
                "post-migration SetShown(false) still works independently for host-level control");

            // 场景 2：老配置曾隐藏已装 Antigravity（hidden: ["antigravity"]）
            Preferences.Set("AgentIsland.drawer.shown", new List<string>());
            Preferences.Set("AgentIsland.drawer.hidden", new List<string> { "antigravity" });
            Preferences.Remove("AgentIsland.drawer.modelPinned");
            Preferences.Remove("AgentIsland.drawer.modelHidden");
            Preferences.Remove(DrawerStore.ModelVisibilityMigratedKey);
            Preferences.Forget();

            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
            Expect(ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Antigravity),
                "migrating legacy hidden Antigravity restores host IsShown == true for AGY probes and cross-host pool");
            Expect(DrawerStore.Shared.IsModelHidden(DisplayProvider.Antigravity),
                "migrated Antigravity stays hidden in drawer without sudden jump");
        });
    }

    /// P0-2 探针隔离回归：仅装 Cursor、未装 Grok 时切换 Grok 模型显隐与渲染 Grok 卡 ->
    /// ProviderVisibilityStore.IsShown(Grok) 恒为 false，SanitizeCardForRouting 正确过滤 Grok 原生噪声。
    private static void TestCursorOnlyInstallProbeIsolationAndGrokSanitize()
    {
        RunIsolated("limen-a1-p02-cursor-grok-", _ =>
        {
            var cursorDb = IslandPaths.CursorStateDb;
            Directory.CreateDirectory(Path.GetDirectoryName(cursorDb)!);
            File.WriteAllText(cursorDb, "stub");
            ProviderVisibilityStore.Shared.RedetectGuests();

            Expect(ProviderVisibilityStore.Shared.IsDetected(DisplayProvider.Cursor), "Cursor detected");
            Expect(!ProviderVisibilityStore.Shared.IsDetected(DisplayProvider.Grok), "Grok native NOT detected");
            Expect(ProviderVisibilityStore.Shared.IsCharacterDetected(DisplayProvider.Grok), "legacy IsCharacterDetected(Grok) stays true for macOS bridge");

            Expect(!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Grok),
                "CRITICAL: Cursor-only install keeps ProviderVisibilityStore.IsShown(Grok) == false");
            Expect(ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Cursor),
                "Cursor host itself is shown when detected");

            // 反复切换 Grok 模型抽屉显隐，绝不翻转 ProviderVisibilityStore.IsShown(Grok)
            DrawerStore.Shared.SetModelShown(DisplayProvider.Grok, shown: true);
            Expect(DrawerStore.Shared.IsModelPinned(DisplayProvider.Grok), "Grok pinned in drawer");
            Expect(!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Grok),
                "CRITICAL: pinning Grok with Cursor-only install keeps IsShown(Grok) == false");

            DrawerStore.Shared.SetModelShown(DisplayProvider.Grok, shown: false);
            Expect(DrawerStore.Shared.IsModelHidden(DisplayProvider.Grok), "Grok hidden in drawer");
            Expect(!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Grok),
                "CRITICAL: hiding Grok with Cursor-only install keeps IsShown(Grok) == false");

            // DrawerWindow.Card.cs 传 IsDetected(bot.Provider.Character()) 给 SanitizeCardForRouting：
            // 仅装 Cursor、未装 Grok 时 nativeDetected == false，正确过滤 Grok 原生警告/提示噪声。
            var now = new DateTimeOffset(2026, 12, 7, 3, 0, 0, TimeSpan.Zero);
            var cursorSession = new ScannedSession(
                TriggerTool.Cursor, "cur-1", @"D:\repo", "Cursor task", now.AddSeconds(-5),
                ActivityState.Working, null, "cur:1", SessionLaunchTarget.Cli)
            {
                Model = "grok-4",
            };
            var rows = StatusTaskRows.Build(new[] { cursorSession }, new Dictionary<string, PhaseReading>(),
                now, pixel: false, targetCharacter: DisplayProvider.Grok);
            var noisyGrokCard = new StatusCard(
                DisplayProvider.Grok, "Grok", "Working", null, StatusCards.Tasks(1),
                Array.Empty<StatusMeter>(),
                new StatusTokens("Tokens", "Not scanned yet", "", "—", ""),
                new[] { new StatusPhrase("Not detected — run grok once", Array.Empty<string>()) })
            {
                TaskRows = rows,
                Warnings = new[] { "Sign in with the grok CLI" },
            };

            var nativeDetected = ProviderVisibilityStore.Shared.IsDetected(DisplayProvider.Grok.Character());
            Expect(!nativeDetected, "Grok nativeDetected uses pure IsDetected, false under Cursor-only install");
            var sanitized = RoutedActivity.SanitizeCardForRouting(noisyGrokCard, nativeDetected);
            Expect(sanitized.Warnings.Count == 0 && sanitized.Note.Count == 0 && sanitized.Tokens is null,
                "SanitizeCardForRouting strips Grok native noise when only Cursor is installed");
            Expect(sanitized.TaskRows.Count == 2 && sanitized.TaskRows[0].Kind == StatusRowKind.HostGroupHeader,
                "SanitizeCardForRouting keeps Cursor group header and task row intact");
        });
    }

    /// P0-3 退役回归：旧 settings.json 中残留 "PetRoutingMode": "host" 可安全加载，
    /// 且 Preferences.RemoveRetiredKeys() 自动清理该键而不影响普通偏好。
    private static void TestRetiredPetRoutingModeCleanup()
    {
        RunIsolated("limen-a1-p03-retire-", _ =>
        {
            const string retiredKey = "PetRoutingMode";
            const string normalKey = "AgentIsland.drawer.side";

            Preferences.Set(normalKey, "Left");
            Preferences.Set(retiredKey, "host");
            Preferences.Forget();

            Expect(Preferences.Has(retiredKey), "pre-seeded legacy PetRoutingMode present on disk");
            Preferences.RemoveRetiredKeys();
            Preferences.Forget();

            Expect(!Preferences.Has(retiredKey), "RemoveRetiredKeys deletes PetRoutingMode");
            Expect(Preferences.Get<string?>(normalKey) == "Left", "RemoveRetiredKeys keeps normal preferences intact");
        });
    }

    /// P1 回归：
    /// 1) CLAUDE_CONFIG_DIR / CODEX_HOME 环境变量探测生效（测完完整恢复环境变量）；
    /// 2) RoutedActivity 原生未检出但有活跃 / <15m 原生会话时不提前休眠；
    /// 3) 跨宿主 Grok 休眠（nativeDetected == false）即使 GrokBot.Installed == true 也不误报 "Grok and Grok Bot closed"。
    private static void TestP1EnvProbesAndRoutedSleepCopy()
    {
        RunIsolated("limen-a1-p1-", tempRoot =>
        {
            var prevClaudeDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            var prevCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
            var prevLang = L10n.Current;
            try
            {
                var customClaude = Path.Combine(tempRoot, "custom-claude-cfg");
                var customCodex = Path.Combine(tempRoot, "custom-codex-home");

                // 初始不存在 -> 探测为 false
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", customClaude);
                Environment.SetEnvironmentVariable("CODEX_HOME", customCodex);
                Expect(!ProviderVisibilityStore.Probe(DisplayProvider.Claude), "non-existent CLAUDE_CONFIG_DIR probes false");
                Expect(!ProviderVisibilityStore.Probe(DisplayProvider.Codex), "non-existent CODEX_HOME probes false");

                // 创建自定义目录 -> 探测立刻生效为 true
                Directory.CreateDirectory(customClaude);
                Directory.CreateDirectory(customCodex);
                Expect(ProviderVisibilityStore.Probe(DisplayProvider.Claude), "CLAUDE_CONFIG_DIR env override probes Claude true");
                Expect(ProviderVisibilityStore.Probe(DisplayProvider.Codex), "CODEX_HOME env override probes Codex true");

                // 2. 原生未检出（isNativeDetected == false）但有活跃或 <15m 会话（包括原生工具会话）时不提前休眠
                var now = new DateTimeOffset(2026, 12, 7, 4, 0, 0, TimeSpan.Zero);
                var openPresence = new Dictionary<TriggerTool, AgentPresence>
                {
                    [TriggerTool.Claude] = AgentPresence.Open,
                    [TriggerTool.Cursor] = AgentPresence.Closed,
                };
                var activeNativeSession = new ScannedSession(
                    TriggerTool.Claude, "cl-live", @"D:\repo", "Live Claude", now.AddSeconds(-10),
                    ActivityState.Working, null, "cl:1", SessionLaunchTarget.Cli)
                {
                    Model = "claude-opus-4-6",
                };
                var recentIdleNativeSession = activeNativeSession with
                {
                    Status = ActivityState.Idle,
                    Modified = now.AddMinutes(-10),
                };
                var expiredIdleNativeSession = activeNativeSession with
                {
                    Status = ActivityState.Idle,
                    Modified = now.AddMinutes(-15),
                };

                Expect(RoutedActivity.Away(DisplayProvider.Claude, new[] { activeNativeSession }, openPresence, now,
                    hasLinkedQuotaPool: _ => false, isNativeDetected: _ => false) is null,
                    "P1: undetected native host with active session does not sleep early");
                Expect(RoutedActivity.Away(DisplayProvider.Claude, new[] { recentIdleNativeSession }, openPresence, now,
                    hasLinkedQuotaPool: _ => false, isNativeDetected: _ => false) is null,
                    "P1: undetected native host with <15m idle session stays awake while Open");
                Expect(RoutedActivity.Away(DisplayProvider.Claude, new[] { expiredIdleNativeSession }, openPresence, now,
                    hasLinkedQuotaPool: _ => false, isNativeDetected: _ => false) == AgentPresence.Closed,
                    "P1: undetected native host sleeps once session reaches 15m");

                // 3. 跨宿主 Grok 休眠（hasEffectiveHost == true, nativeDetected == false, grokBotInstalled == true）
                //    绝不误报 "Grok and Grok Bot closed"，必须显示 "App closed" / "应用已关闭"；
                //    仅原生 Grok 已检出且 GrokBot 已安装时才显示双应用文案。
                L10n.Current = L10n.Language.English;
                var crossHostGrokClosedEn = RoutedActivity.RestDetail(
                    AgentPresence.Closed, DisplayProvider.Grok,
                    hasEffectiveHost: true, grokBotInstalled: true, nativeDetected: false);
                Expect(crossHostGrokClosedEn == "App closed",
                    $"P1: cross-host Grok closed (native undetected) shows 'App closed', not Grok Bot copy (got '{crossHostGrokClosedEn}')");

                var nativeGrokWithBotEn = RoutedActivity.RestDetail(
                    AgentPresence.Closed, DisplayProvider.Grok,
                    hasEffectiveHost: true, grokBotInstalled: true, nativeDetected: true);
                Expect(nativeGrokWithBotEn == "Grok and Grok\u00A0Bot closed",
                    $"P1: native detected Grok with Grok Bot shows dual-app closed copy (got '{nativeGrokWithBotEn}')");

                L10n.Current = L10n.Language.SimplifiedChinese;
                var crossHostGrokClosedZh = RoutedActivity.RestDetail(
                    AgentPresence.Closed, DisplayProvider.Grok,
                    hasEffectiveHost: true, grokBotInstalled: true, nativeDetected: false);
                Expect(crossHostGrokClosedZh == "应用已关闭",
                    $"P1: cross-host Grok closed zh shows '应用已关闭' (got '{crossHostGrokClosedZh}')");
            }
            finally
            {
                L10n.Current = prevLang;
                Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", prevClaudeDir);
                Environment.SetEnvironmentVariable("CODEX_HOME", prevCodexHome);
            }
        });
    }
}
