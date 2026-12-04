using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.Usage;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// 方案 B + 15 分钟跨宿主清醒余热 + 中性休眠文案 + 缺陷 D/E + 探针隔离回归单测（0 拉起真实进程）。
internal static class PetSleepPlanBTests
{
    public static void RunAll()
    {
        TestUninstalledWithAgy3PSleepsAndKeepsBattery();
        TestUninstalledPinnedSleepsButStaysVisible();
        TestCrossHostAwakeHold15MinBoundaryAndHostDeparture();
        TestInstalledClosedWithOnlineVsOfflineAgy3P();
        TestDefectsDEAndModelSectionDeduplication();
        TestProbeIsolationAcrossFullPlanBLifecycle();
        Console.WriteLine("GREEN PetSleepPlanBTests");
    }

    private static QuotaPoolInput BuildQuotaInput(
        DateTimeOffset now,
        AntigravityQuotaSnapshot? agySnapshot,
        DateTimeOffset? agyUpdatedAt,
        Func<DisplayProvider, bool>? isHostDetected = null) =>
        new(
            p => p == DisplayProvider.Antigravity,
            isHostDetected ?? (p => p == DisplayProvider.Antigravity),
            AppUsage.Empty,
            null,
            AppUsage.Empty,
            null,
            null,
            null,
            null,
            null,
            agySnapshot,
            null,
            agyUpdatedAt,
            true,
            now,
            TimeSpan.FromMinutes(15));

    /// 1. 原生未装 + 有 AGY 3P（含实时与 7 天缓存）+ AGY 开着无 Claude/GPT 会话：
    ///    Clawd / GPT 进休眠（Closed + 中性「休眠中」），抽屉仍可见，SanitizeCardForRouting 完整保留 AGY 3P 电池与 Tokens。
    private static void TestUninstalledWithAgy3PSleepsAndKeepsBattery()
    {
        var now = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        var presence = new Dictionary<TriggerTool, AgentPresence>
        {
            [TriggerTool.Claude] = AgentPresence.Closed,
            [TriggerTool.Codex] = AgentPresence.Closed,
            [TriggerTool.Antigravity] = AgentPresence.Open,
        };

        var snap = new AntigravityQuotaSnapshot(
            GeminiFiveHour: new AntigravityQuotaBucket(0.15, now.AddHours(4)),
            GeminiWeekly: new AntigravityQuotaBucket(0.25, now.AddDays(5)),
            ThirdPartyFiveHour: new AntigravityQuotaBucket(0.40, now.AddHours(3)),
            ThirdPartyWeekly: new AntigravityQuotaBucket(0.55, now.AddDays(4)));

        var scenarios = new[]
        {
            (Name: "live AGY 3P", Input: BuildQuotaInput(now, snap, now.AddMinutes(-2))),
            (Name: "7-day cached AGY 3P", Input: BuildQuotaInput(now, snap, now.AddDays(-3))),
        };

        var saved = L10n.Current;
        try
        {
            foreach (var (name, input) in scenarios)
            {
                var visible = RoutedActivity.VisibleCharacters(
                    DisplayProviders.All,
                    PetRoutingMode.ByModel,
                    isNativeShown: p => p == DisplayProvider.Antigravity,
                    isHidden: _ => false,
                    Array.Empty<ScannedSession>(),
                    presence,
                    now,
                    p => StatusTaskRows.HasLinkedCrossHostQuota(p, input),
                    isModelPinned: _ => false);

                Expect(visible[DisplayProvider.Claude], $"{name}: uninstalled Claude stays visible in drawer");
                Expect(visible[DisplayProvider.Codex], $"{name}: uninstalled GPT stays visible in drawer");

                foreach (var model in new[] { DisplayProvider.Claude, DisplayProvider.Codex })
                {
                    var away = RoutedActivity.Away(
                        model, PetRoutingMode.ByModel,
                        Array.Empty<ScannedSession>(), presence, now,
                        p => StatusTaskRows.HasLinkedCrossHostQuota(p, input),
                        isNativeDetected: p => p == DisplayProvider.Antigravity,
                        isModelPinned: _ => false);
                    Expect(away == AgentPresence.Closed, $"{name}: {model} sleeps (Closed) when no cross-host session is running");

                    var onlinePool = RoutedActivity.HasOnlineCrossHostQuotaPool(
                        model, PetRoutingMode.ByModel, presence, p => StatusTaskRows.HasLinkedCrossHostQuota(p, input));
                    Expect(onlinePool, $"{name}: {model} reports online AGY 3P pool while AGY is Open");

                    L10n.Current = L10n.Language.SimplifiedChinese;
                    var zhDetail = RoutedActivity.RestDetail(away!.Value, model, PetRoutingMode.ByModel,
                        nativeDetected: false, hasOnlineCrossHostQuotaPool: onlinePool, grokBotInstalled: false);
                    Expect(zhDetail == "休眠中", $"{name}: {model} zh rest detail is 休眠中 (got {zhDetail})");

                    L10n.Current = L10n.Language.English;
                    var enDetail = RoutedActivity.RestDetail(away.Value, model, PetRoutingMode.ByModel,
                        nativeDetected: false, hasOnlineCrossHostQuotaPool: onlinePool, grokBotInstalled: false);
                    Expect(enDetail == "Sleeping", $"{name}: {model} en rest detail is Sleeping (got {enDetail})");

                    // HoverCard 在 Away != null（休眠中）时，SanitizeCardForRouting 完整保留 AGY 3P 电池与跨宿主 Tokens
                    var quota = StatusTaskRows.ResolveQuota(model, PetRoutingMode.ByModel, input);
                    Expect(quota is { Sources.Count: 1 } && quota.Sources[0].PoolId == "agy-3p",
                        $"{name}: {model} resolves AGY 3P battery");
                    var rawCard = StatusCards.For(model, AgentPhase.Idle, null, 0) with
                    {
                        Quota = quota,
                        Away = zhDetail,
                        Tokens = new StatusTokens("Tokens", "Today 12K", "12K", "Month 88K", "88K"),
                        Warnings = new[] { "native warning noise" },
                    };
                    var sanitized = RoutedActivity.SanitizeCardForRouting(rawCard, PetRoutingMode.ByModel, nativeDetected: false);
                    Expect(sanitized.Away == "休眠中", $"{name}: Away caption preserved");
                    Expect(sanitized.Quota is { Sources.Count: 1 } && sanitized.Quota.Sources[0].PoolId == "agy-3p",
                        $"{name}: AGY 3P battery preserved while sleeping");
                    Expect(sanitized.Tokens is { TodayNumber: "12K" }, $"{name}: real model tokens preserved while sleeping");
                    Expect(sanitized.Warnings.Count == 0, $"{name}: uninstalled native warnings stripped");
                }
            }

            // 原生未装 + 7 天缓存 AGY 3P + AGY 本身也已 Closed：仍因原生未装显示中性「休眠中」/ Sleeping，绝不显示「应用已关闭」
            var agyClosed = new Dictionary<TriggerTool, AgentPresence>
            {
                [TriggerTool.Claude] = AgentPresence.Closed,
                [TriggerTool.Codex] = AgentPresence.Closed,
                [TriggerTool.Antigravity] = AgentPresence.Closed,
            };
            var cachedInput = BuildQuotaInput(now, snap, now.AddDays(-3));
            var awayCachedAgyClosed = RoutedActivity.Away(
                DisplayProvider.Claude, PetRoutingMode.ByModel,
                Array.Empty<ScannedSession>(), agyClosed, now,
                p => StatusTaskRows.HasLinkedCrossHostQuota(p, cachedInput),
                isNativeDetected: _ => false,
                isModelPinned: _ => false);
            Expect(awayCachedAgyClosed == AgentPresence.Closed, "uninstalled Claude with cached 3P and AGY Closed sleeps (Closed)");
            var cachedOnlinePool = RoutedActivity.HasOnlineCrossHostQuotaPool(
                DisplayProvider.Claude, PetRoutingMode.ByModel, agyClosed,
                p => StatusTaskRows.HasLinkedCrossHostQuota(p, cachedInput));
            Expect(!cachedOnlinePool, "AGY Closed does not count as online cross-host quota pool");
            L10n.Current = L10n.Language.SimplifiedChinese;
            Expect(RoutedActivity.RestDetail(awayCachedAgyClosed!.Value, DisplayProvider.Claude, PetRoutingMode.ByModel,
                nativeDetected: false, hasOnlineCrossHostQuotaPool: cachedOnlinePool, grokBotInstalled: false) == "休眠中",
                "uninstalled Claude with cached 3P and AGY Closed still shows neutral 休眠中");
            L10n.Current = L10n.Language.English;
            Expect(RoutedActivity.RestDetail(awayCachedAgyClosed.Value, DisplayProvider.Claude, PetRoutingMode.ByModel,
                nativeDetected: false, hasOnlineCrossHostQuotaPool: cachedOnlinePool, grokBotInstalled: false) == "Sleeping",
                "uninstalled Claude with cached 3P and AGY Closed still shows neutral Sleeping");
        }
        finally { L10n.Current = saved; }
    }

    /// 2. 原生未装 + 手动 pinned（无活跃会话）→ 返回 Closed 正常入睡，抽屉仍保持可见，文案中性「休眠中」。
    private static void TestUninstalledPinnedSleepsButStaysVisible()
    {
        var now = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        var presence = new Dictionary<TriggerTool, AgentPresence>
        {
            [TriggerTool.DeepSeek] = AgentPresence.Closed,
            [TriggerTool.Antigravity] = AgentPresence.Open,
        };

        var visible = RoutedActivity.VisibleCharacters(
            DisplayProviders.All,
            PetRoutingMode.ByModel,
            isNativeShown: _ => false,
            isHidden: _ => false,
            Array.Empty<ScannedSession>(),
            presence,
            now,
            hasLinkedQuotaPool: _ => false,
            isModelPinned: p => p == DisplayProvider.DeepSeek);
        Expect(visible[DisplayProvider.DeepSeek], "pinned uninstalled DeepSeek stays visible in drawer");

        var away = RoutedActivity.Away(
            DisplayProvider.DeepSeek, PetRoutingMode.ByModel,
            Array.Empty<ScannedSession>(), presence, now,
            hasLinkedQuotaPool: _ => false,
            isNativeDetected: _ => false,
            isModelPinned: p => p == DisplayProvider.DeepSeek);
        Expect(away == AgentPresence.Closed, "pinned uninstalled DeepSeek sleeps (Closed) when idle without sessions");

        var saved = L10n.Current;
        try
        {
            L10n.Current = L10n.Language.SimplifiedChinese;
            var zh = RoutedActivity.RestDetail(away!.Value, DisplayProvider.DeepSeek, PetRoutingMode.ByModel,
                nativeDetected: false, hasOnlineCrossHostQuotaPool: false, grokBotInstalled: false);
            Expect(zh == "休眠中", $"pinned uninstalled DeepSeek shows 休眠中 (got {zh})");
        }
        finally { L10n.Current = saved; }
    }

    /// 3. 原生未装 + AGY 跑起 Claude 会话：立刻醒来；结束 14m 且 AGY Open 仍清醒；满 15m 入睡；
    ///    结束仅 2m 但 AGY 退出/最小化/托盘 → 立刻入睡并反映对应离场态。
    private static void TestCrossHostAwakeHold15MinBoundaryAndHostDeparture()
    {
        var now = new DateTimeOffset(2026, 12, 4, 11, 0, 0, TimeSpan.Zero);
        Expect(RoutedActivity.CrossHostAwakeHold == TimeSpan.FromMinutes(15), "CrossHostAwakeHold is 15 minutes");

        var agyOpen = new Dictionary<TriggerTool, AgentPresence>
        {
            [TriggerTool.Claude] = AgentPresence.Closed,
            [TriggerTool.Antigravity] = AgentPresence.Open,
        };

        static ScannedSession AgyClaudeSession(DateTimeOffset modified, ActivityState status) =>
            new(TriggerTool.Antigravity, "agy-c1", @"D:\proj", "Work", modified, status, null, "ag:1", SessionLaunchTarget.Cli)
            {
                Model = "claude-opus-4-6",
            };

        // 3a. 活跃态 → 立刻醒来
        var awayWorking = RoutedActivity.Away(
            DisplayProvider.Claude, PetRoutingMode.ByModel,
            new[] { AgyClaudeSession(now.AddSeconds(-5), ActivityState.Working) },
            agyOpen, now,
            hasLinkedQuotaPool: _ => true,
            isNativeDetected: p => p == DisplayProvider.Antigravity,
            isModelPinned: _ => false);
        Expect(awayWorking is null, "active AGY Claude session wakes uninstalled Clawd immediately");

        // 3b. 结束 14m59s 且 AGY Open → 严格半开 < 15m，仍清醒；未来时钟偏移（Modified > now）也仍清醒
        var away14m59s = RoutedActivity.Away(
            DisplayProvider.Claude, PetRoutingMode.ByModel,
            new[] { AgyClaudeSession(now - TimeSpan.FromMinutes(14) - TimeSpan.FromSeconds(59), ActivityState.Idle) },
            agyOpen, now,
            hasLinkedQuotaPool: _ => true,
            isNativeDetected: p => p == DisplayProvider.Antigravity,
            isModelPinned: _ => false);
        Expect(away14m59s is null, "14m59s after cross-host session ended (AGY Open) stays awake (< 15m)");

        var awayFutureSkew = RoutedActivity.Away(
            DisplayProvider.Claude, PetRoutingMode.ByModel,
            new[] { AgyClaudeSession(now.AddMinutes(2), ActivityState.Idle) },
            agyOpen, now,
            hasLinkedQuotaPool: _ => true,
            isNativeDetected: p => p == DisplayProvider.Antigravity,
            isModelPinned: _ => false);
        Expect(awayFutureSkew is null, "future clock skew (Modified > now) with AGY Open stays awake");

        // 3c. 结束满 15 分钟且 AGY Open → >= 15m，自动入睡（Closed）
        var away15m = RoutedActivity.Away(
            DisplayProvider.Claude, PetRoutingMode.ByModel,
            new[] { AgyClaudeSession(now.AddMinutes(-15), ActivityState.Idle) },
            agyOpen, now,
            hasLinkedQuotaPool: _ => true,
            isNativeDetected: p => p == DisplayProvider.Antigravity,
            isModelPinned: _ => false);
        Expect(away15m == AgentPresence.Closed, "exact 15m boundary (>= 15m) puts Clawd to sleep (Closed)");

        // 3d. 结束仅 2 分钟，但 AGY Closed / Minimized / Hidden → 不保活，立刻入睡；
        //     且原生未装 + <15m 跨宿主 Minimized 时 RestDetail 显示「已最小化」/ Minimized
        var saved = L10n.Current;
        try
        {
            foreach (var hostState in new[] { AgentPresence.Closed, AgentPresence.Minimized, AgentPresence.Hidden })
            {
                var departed = new Dictionary<TriggerTool, AgentPresence>
                {
                    [TriggerTool.Claude] = AgentPresence.Closed,
                    [TriggerTool.Antigravity] = hostState,
                };
                var awayDeparted = RoutedActivity.Away(
                    DisplayProvider.Claude, PetRoutingMode.ByModel,
                    new[] { AgyClaudeSession(now.AddMinutes(-2), ActivityState.Idle) },
                    departed, now,
                    hasLinkedQuotaPool: _ => true,
                    isNativeDetected: p => p == DisplayProvider.Antigravity,
                    isModelPinned: _ => false);
                Expect(awayDeparted == hostState, $"2m after session ended with AGY {hostState} sleeps immediately as {hostState} (got {awayDeparted})");

                if (hostState == AgentPresence.Minimized)
                {
                    L10n.Current = L10n.Language.SimplifiedChinese;
                    Expect(RoutedActivity.RestDetail(awayDeparted!.Value, DisplayProvider.Claude, PetRoutingMode.ByModel,
                        nativeDetected: false, hasOnlineCrossHostQuotaPool: false, grokBotInstalled: false) == "已最小化",
                        "uninstalled Claude with <15m cross-host Minimized shows 已最小化");
                    L10n.Current = L10n.Language.English;
                    Expect(RoutedActivity.RestDetail(awayDeparted.Value, DisplayProvider.Claude, PetRoutingMode.ByModel,
                        nativeDetected: false, hasOnlineCrossHostQuotaPool: false, grokBotInstalled: false) == "Minimized",
                        "uninstalled Claude with <15m cross-host Minimized shows Minimized");
                }
            }
        }
        finally { L10n.Current = saved; }
    }

    /// 4. 原生已装但关闭 + AGY 开着有 AGY 3P（无 Claude/GPT 会话）→ 入睡且中性「休眠中」；
    ///    AGY 也关闭时原生已装槽位显示「应用已关闭」；原生已装且 Open 时保持清醒。
    private static void TestInstalledClosedWithOnlineVsOfflineAgy3P()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
        var snap = new AntigravityQuotaSnapshot(
            GeminiFiveHour: new AntigravityQuotaBucket(0.10, now.AddHours(4)),
            GeminiWeekly: new AntigravityQuotaBucket(0.20, now.AddDays(5)),
            ThirdPartyFiveHour: new AntigravityQuotaBucket(0.30, now.AddHours(3)),
            ThirdPartyWeekly: new AntigravityQuotaBucket(0.40, now.AddDays(4)));
        var input = BuildQuotaInput(now, snap, now.AddMinutes(-1),
            isHostDetected: p => p is DisplayProvider.Antigravity or DisplayProvider.Claude or DisplayProvider.Codex);

        var agyOpenNativeClosed = new Dictionary<TriggerTool, AgentPresence>
        {
            [TriggerTool.Claude] = AgentPresence.Closed,
            [TriggerTool.Codex] = AgentPresence.Closed,
            [TriggerTool.Antigravity] = AgentPresence.Open,
        };
        var allClosed = new Dictionary<TriggerTool, AgentPresence>
        {
            [TriggerTool.Claude] = AgentPresence.Closed,
            [TriggerTool.Codex] = AgentPresence.Closed,
            [TriggerTool.Antigravity] = AgentPresence.Closed,
        };
        var claudeOpen = new Dictionary<TriggerTool, AgentPresence>
        {
            [TriggerTool.Claude] = AgentPresence.Open,
            [TriggerTool.Antigravity] = AgentPresence.Closed,
        };

        var saved = L10n.Current;
        try
        {
            // 原生已装且 Open → 清醒
            var awayOpen = RoutedActivity.Away(
                DisplayProvider.Claude, PetRoutingMode.ByModel,
                Array.Empty<ScannedSession>(), claudeOpen, now,
                p => StatusTaskRows.HasLinkedCrossHostQuota(p, input),
                isNativeDetected: _ => true,
                isModelPinned: _ => false);
            Expect(awayOpen is null, "installed native Claude stays awake while Claude app is Open");

            // 原生已装但关闭 + AGY 开着有 AGY 3P → 入睡且中性「休眠中」
            var awayWithOnlinePool = RoutedActivity.Away(
                DisplayProvider.Claude, PetRoutingMode.ByModel,
                Array.Empty<ScannedSession>(), agyOpenNativeClosed, now,
                p => StatusTaskRows.HasLinkedCrossHostQuota(p, input),
                isNativeDetected: _ => true,
                isModelPinned: _ => false);
            Expect(awayWithOnlinePool == AgentPresence.Closed, "installed closed Claude sleeps under Plan B even with AGY 3P");

            var onlinePool = RoutedActivity.HasOnlineCrossHostQuotaPool(
                DisplayProvider.Claude, PetRoutingMode.ByModel, agyOpenNativeClosed,
                p => StatusTaskRows.HasLinkedCrossHostQuota(p, input));
            Expect(onlinePool, "online AGY 3P detected when AGY is Open");

            L10n.Current = L10n.Language.SimplifiedChinese;
            var zhDormant = RoutedActivity.RestDetail(awayWithOnlinePool!.Value, DisplayProvider.Claude,
                PetRoutingMode.ByModel, nativeDetected: true, hasOnlineCrossHostQuotaPool: onlinePool, grokBotInstalled: false);
            Expect(zhDormant == "休眠中", $"installed closed Claude with online AGY 3P shows 休眠中 (got {zhDormant})");

            // 原生已装且 Minimized + AGY Open 有 3P 池 → 仍如实显示「已最小化」而非「休眠中」
            var zhMinimizedWithPool = RoutedActivity.RestDetail(AgentPresence.Minimized, DisplayProvider.Claude,
                PetRoutingMode.ByModel, nativeDetected: true, hasOnlineCrossHostQuotaPool: onlinePool, grokBotInstalled: false);
            Expect(zhMinimizedWithPool == "已最小化", $"installed Minimized Claude with online AGY 3P shows 已最小化 (got {zhMinimizedWithPool})");

            // AGY 为 Minimized / Hidden 时也不算在线跨宿主池
            foreach (var nonOpen in new[] { AgentPresence.Minimized, AgentPresence.Hidden })
            {
                var nonOpenPresence = new Dictionary<TriggerTool, AgentPresence>
                {
                    [TriggerTool.Claude] = AgentPresence.Closed,
                    [TriggerTool.Antigravity] = nonOpen,
                };
                Expect(!RoutedActivity.HasOnlineCrossHostQuotaPool(
                    DisplayProvider.Claude, PetRoutingMode.ByModel, nonOpenPresence,
                    p => StatusTaskRows.HasLinkedCrossHostQuota(p, input)),
                    $"AGY {nonOpen} is not an online cross-host quota pool");
            }

            // AGY 也关闭时 → 原生已装槽位显示「应用已关闭」
            var offlinePool = RoutedActivity.HasOnlineCrossHostQuotaPool(
                DisplayProvider.Claude, PetRoutingMode.ByModel, allClosed,
                p => StatusTaskRows.HasLinkedCrossHostQuota(p, input));
            Expect(!offlinePool, "AGY 3P is not online when AGY itself is Closed");

            var zhClosed = RoutedActivity.RestDetail(AgentPresence.Closed, DisplayProvider.Claude,
                PetRoutingMode.ByModel, nativeDetected: true, hasOnlineCrossHostQuotaPool: offlinePool, grokBotInstalled: false);
            Expect(zhClosed == "应用已关闭", $"installed closed Claude with AGY Closed shows 应用已关闭 (got {zhClosed})");

            L10n.Current = L10n.Language.English;
            var enClosed = RoutedActivity.RestDetail(AgentPresence.Closed, DisplayProvider.Claude,
                PetRoutingMode.ByModel, nativeDetected: true, hasOnlineCrossHostQuotaPool: offlinePool, grokBotInstalled: false);
            Expect(enClosed == "App closed", $"installed closed Claude with AGY Closed shows App closed (got {enClosed})");
        }
        finally { L10n.Current = saved; }
    }

    /// 5. 缺陷 D1 / D2 / E 与 ModelSection 防叠词断言。
    private static void TestDefectsDEAndModelSectionDeduplication()
    {
        var now = new DateTimeOffset(2026, 12, 4, 13, 0, 0, TimeSpan.Zero);
        var saved = L10n.Current;
        try
        {
            // D1: 托盘菜单睡态文案不返回「空闲」
            L10n.Current = L10n.Language.SimplifiedChinese;
            var traySleepZh = DrawerLooks.TrayMenuPhaseLabel(AgentPhase.Idle, AgentPresence.Closed);
            Expect(traySleepZh == "休眠中" && traySleepZh != "空闲", $"tray sleeping zh is 休眠中 (got {traySleepZh})");
            Expect(DrawerLooks.TrayMenuPhaseLabel(AgentPhase.Idle, null) == "空闲", "tray awake idle zh is 空闲");
            Expect(DrawerLooks.TrayMenuPhaseLabel(AgentPhase.Thinking, AgentPresence.Closed) == "思考中", "active phase overrides rest");

            // ModelSection 防叠词：睡觉中/休息中 + 休眠中 不重复拼接，但具体离场原因（已最小化/应用已关闭）正常拼接
            var dormantZh = L10n.Tr("Resting (dormant)");
            Expect(!RoutedActivity.ShouldAppendRestDetail(DrawerLooks.CardPhase(AgentPhase.Idle, true, CharacterTheme.Pixel), dormantZh),
                "Pixel zh never duplicates 睡觉中 · 休眠中");
            Expect(!RoutedActivity.ShouldAppendRestDetail(DrawerLooks.CardPhase(AgentPhase.Idle, true, CharacterTheme.Classic), dormantZh),
                "Classic zh never duplicates 休息中 · 休眠中");
            Expect(RoutedActivity.ShouldAppendRestDetail(DrawerLooks.CardPhase(AgentPhase.Idle, true, CharacterTheme.Pixel), L10n.Tr("Minimized")),
                "Pixel zh appends 已最小化");
            Expect(RoutedActivity.ShouldAppendRestDetail(DrawerLooks.CardPhase(AgentPhase.Idle, true, CharacterTheme.Pixel), L10n.Tr("App closed")),
                "Pixel zh appends 应用已关闭");

            L10n.Current = L10n.Language.English;
            var traySleepEn = DrawerLooks.TrayMenuPhaseLabel(AgentPhase.Idle, AgentPresence.Minimized);
            Expect(traySleepEn == "Sleeping" && traySleepEn != "Idle", $"tray sleeping en is Sleeping (got {traySleepEn})");
            var dormantEn = L10n.Tr("Resting (dormant)");
            Expect(!RoutedActivity.ShouldAppendRestDetail(DrawerLooks.CardPhase(AgentPhase.Idle, true, CharacterTheme.Pixel), dormantEn),
                "Pixel en never duplicates Sleeping · Sleeping");
            Expect(!RoutedActivity.ShouldAppendRestDetail(DrawerLooks.CardPhase(AgentPhase.Idle, true, CharacterTheme.Classic), dormantEn),
                "Classic en never duplicates Resting · Sleeping");

            // D2: ClosedLine 不含旧称 Grok Build desktop
            foreach (var grokBot in new[] { false, true })
            {
                var raw = AgentPresences.ClosedLine(DisplayProvider.Grok, grokBot);
                Expect(!raw.Contains("Grok Build desktop", StringComparison.OrdinalIgnoreCase),
                    $"ClosedLine({grokBot}) has no 'Grok Build desktop' (got {raw})");
                L10n.Current = L10n.Language.SimplifiedChinese;
                var zh = L10n.Tr(raw);
                Expect(!zh.Contains("Grok Build", StringComparison.OrdinalIgnoreCase),
                    $"ClosedLine({grokBot}) zh has no 'Grok Build' (got {zh})");
                L10n.Current = L10n.Language.English;
            }
        }
        finally { L10n.Current = saved; }

        // E: ByModel 下 Cursor 开着但无路由到 Grok 会话时不撑醒 Grok；有路由会话且 Cursor Open 时才醒；ByHost 保持兼容
        var cursorOpenGrokClosed = new Dictionary<TriggerTool, AgentPresence>
        {
            [TriggerTool.Grok] = AgentPresence.Closed,
            [TriggerTool.Cursor] = AgentPresence.Open,
        };

        var awayGrokNoSession = RoutedActivity.Away(
            DisplayProvider.Grok, PetRoutingMode.ByModel,
            Array.Empty<ScannedSession>(), cursorOpenGrokClosed, now,
            hasLinkedQuotaPool: null, isNativeDetected: _ => true, isModelPinned: null);
        Expect(awayGrokNoSession == AgentPresence.Closed,
            "Defect E: open Cursor without Grok-routed session does NOT keep Grok awake in ByModel");

        // Blocker 回归：Grok 原生未装（isNativeDetected(Grok) == false，即使 Cursor 已装且 Open）且无 Grok 会话：
        // Away 返回 Closed，且 RestDetail 显示中性「休眠中」/ Sleeping（不误显「应用已关闭」）
        var awayUninstalledGrokCursorOpen = RoutedActivity.Away(
            DisplayProvider.Grok, PetRoutingMode.ByModel,
            Array.Empty<ScannedSession>(), cursorOpenGrokClosed, now,
            hasLinkedQuotaPool: null,
            isNativeDetected: p => p == DisplayProvider.Cursor,
            isModelPinned: null);
        Expect(awayUninstalledGrokCursorOpen == AgentPresence.Closed,
            "uninstalled native Grok with installed/open Cursor (no Grok session) sleeps as Closed");
        var savedGrok = L10n.Current;
        try
        {
            L10n.Current = L10n.Language.SimplifiedChinese;
            Expect(RoutedActivity.RestDetail(awayUninstalledGrokCursorOpen!.Value, DisplayProvider.Grok,
                PetRoutingMode.ByModel, nativeDetected: false, hasOnlineCrossHostQuotaPool: false, grokBotInstalled: false) == "休眠中",
                "uninstalled native Grok with open Cursor shows neutral 休眠中");
            L10n.Current = L10n.Language.English;
            Expect(RoutedActivity.RestDetail(awayUninstalledGrokCursorOpen.Value, DisplayProvider.Grok,
                PetRoutingMode.ByModel, nativeDetected: false, hasOnlineCrossHostQuotaPool: false, grokBotInstalled: false) == "Sleeping",
                "uninstalled native Grok with open Cursor shows neutral Sleeping");
        }
        finally { L10n.Current = savedGrok; }

        var cursorGrokSession = new ScannedSession(
            TriggerTool.Cursor, "cur-g1", @"D:\proj", "Grok chat", now.AddMinutes(-14),
            ActivityState.Idle, null, "cur:1", SessionLaunchTarget.Cli)
        {
            Model = "grok-4",
        };
        var awayGrokWith14mSession = RoutedActivity.Away(
            DisplayProvider.Grok, PetRoutingMode.ByModel,
            new[] { cursorGrokSession }, cursorOpenGrokClosed, now,
            hasLinkedQuotaPool: null, isNativeDetected: _ => true, isModelPinned: null);
        Expect(awayGrokWith14mSession is null,
            "Defect E: open Cursor with 14m Grok-routed session keeps Grok awake in ByModel");

        var cursorGrokExpired = cursorGrokSession with { Modified = now.AddMinutes(-15) };
        var awayGrokExpired = RoutedActivity.Away(
            DisplayProvider.Grok, PetRoutingMode.ByModel,
            new[] { cursorGrokExpired }, cursorOpenGrokClosed, now,
            hasLinkedQuotaPool: null, isNativeDetected: _ => true, isModelPinned: null);
        Expect(awayGrokExpired == AgentPresence.Closed,
            "Defect E: Grok sleeps once Cursor's Grok-routed session hits 15m");

        var awayGrokByHost = RoutedActivity.Away(
            DisplayProvider.Grok, PetRoutingMode.ByHost,
            Array.Empty<ScannedSession>(), cursorOpenGrokClosed, now);
        Expect(awayGrokByHost is null, "ByHost keeps legacy Cursor-Grok coupling intact");
    }

    /// 探针隔离守卫：全生命周期内未安装原生宿主的 ProviderVisibilityStore.IsShown 恒为 false，0 触发探针。
    private static void TestProbeIsolationAcrossFullPlanBLifecycle()
    {
        var now = new DateTimeOffset(2026, 12, 4, 14, 0, 0, TimeSpan.Zero);
        var prevShown = Preferences.Get<List<string>?>("AgentIsland.drawer.shown");
        var prevHidden = Preferences.Get<List<string>?>("AgentIsland.drawer.hidden");
        var prevModelPinned = Preferences.Get<List<string>?>("AgentIsland.drawer.modelPinned");
        var prevModelHidden = Preferences.Get<List<string>?>("AgentIsland.drawer.modelHidden");
        Preferences.Remove("AgentIsland.drawer.shown");
        Preferences.Remove("AgentIsland.drawer.hidden");
        Preferences.Remove("AgentIsland.drawer.modelPinned");
        Preferences.Remove("AgentIsland.drawer.modelHidden");
        Preferences.Forget();
        DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();

        var visibilityEvents = 0;
        void OnChanged(object? _, System.ComponentModel.PropertyChangedEventArgs __) => visibilityEvents++;
        ProviderVisibilityStore.Shared.PropertyChanged += OnChanged;

        try
        {
            Expect(!ProviderVisibilityStore.Shared.IsDetected(DisplayProvider.Claude), "Claude native undetected");
            Expect(!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Claude), "Claude native IsShown starts false");

            DrawerStore.Shared.SetModelShown(DisplayProvider.Claude, shown: true, nativeDetected: false);
            var presence = new Dictionary<TriggerTool, AgentPresence>
            {
                [TriggerTool.Claude] = AgentPresence.Closed,
                [TriggerTool.Antigravity] = AgentPresence.Open,
            };
            var activeSession = new ScannedSession(
                TriggerTool.Antigravity, "agy-iso", @"D:\proj", "Task", now.AddMinutes(-1),
                ActivityState.Working, null, "ag:9", SessionLaunchTarget.Cli)
            {
                Model = "claude-sonnet-4-6",
            };

            // 休眠 → 唤醒 → 15m 再次休眠
            Expect(RoutedActivity.Away(DisplayProvider.Claude, PetRoutingMode.ByModel, Array.Empty<ScannedSession>(), presence, now,
                _ => true, ProviderVisibilityStore.Shared.IsCharacterDetected, DrawerStore.Shared.IsModelPinned) == AgentPresence.Closed,
                "starts asleep");
            Expect(RoutedActivity.Away(DisplayProvider.Claude, PetRoutingMode.ByModel, new[] { activeSession }, presence, now,
                _ => true, ProviderVisibilityStore.Shared.IsCharacterDetected, DrawerStore.Shared.IsModelPinned) is null,
                "wakes during cross-host session");
            Expect(RoutedActivity.Away(DisplayProvider.Claude, PetRoutingMode.ByModel,
                new[] { activeSession with { Status = ActivityState.Idle, Modified = now.AddMinutes(-15) } }, presence, now,
                _ => true, ProviderVisibilityStore.Shared.IsCharacterDetected, DrawerStore.Shared.IsModelPinned) == AgentPresence.Closed,
                "returns to sleep at 15m");

            Expect(!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Claude),
                "CRITICAL: ProviderVisibilityStore.IsShown(Claude) stays false across full Plan B lifecycle");
            Expect(visibilityEvents == 0,
                $"CRITICAL: zero ProviderVisibilityStore.PropertyChanged events fired (got {visibilityEvents})");

            var claudeProbes = 0;
            var store = new UsageStore(restore: false)
            {
                ClaudeShown = () => ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Claude),
                CodexShown = () => ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Codex),
                ClaudeFetcher = _ => { Interlocked.Increment(ref claudeProbes); return Task.FromResult(AppUsage.Empty); },
                CodexFetcher = _ => Task.FromResult(AppUsage.Empty),
            };
            store.Refresh();
            Expect(claudeProbes == 0, "CRITICAL: zero Claude probes triggered");
        }
        finally
        {
            ProviderVisibilityStore.Shared.PropertyChanged -= OnChanged;
            static void RestoreList(string key, List<string>? value)
            {
                if (value is null) Preferences.Remove(key);
                else Preferences.Set(key, value);
            }
            RestoreList("AgentIsland.drawer.shown", prevShown);
            RestoreList("AgentIsland.drawer.hidden", prevHidden);
            RestoreList("AgentIsland.drawer.modelPinned", prevModelPinned);
            RestoreList("AgentIsland.drawer.modelHidden", prevModelHidden);
            Preferences.Forget();
            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
        }
    }
}
