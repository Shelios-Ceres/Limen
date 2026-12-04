using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.Usage;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// 方案 A（跟供电宿主在场走）+ 15 分钟跨宿主清醒余热 + 全仓零 3P 文案 + 缺陷 D/E + 探针隔离回归单测（0 拉起真实进程）。
internal static class PetSleepPlanBTests
{
    public static void RunAll()
    {
        TestUninstalledWithAgyPoolFollowsAgyPresenceAndKeepsBattery();
        TestUninstalledPinnedSleepsButStaysVisible();
        TestCrossHostSessionWorkingAnd15MinAwakeHold();
        TestInstalledClosedWithOnlineVsOfflineAgyPool();
        TestZeroUserFacing3PCopyAndPhysicalPoolDedup();
        TestDefectsDEAndModelSectionDeduplication();
        TestProbeIsolationAcrossFullPlanALifecycle();
        Console.WriteLine("GREEN PetSleepPlanBTests");
    }

    private static QuotaPoolInput BuildQuotaInput(
        DateTimeOffset now,
        AntigravityQuotaSnapshot? agySnapshot,
        DateTimeOffset? agyUpdatedAt,
        Func<DisplayProvider, bool>? isHostDetected = null,
        AppUsage? codexUsage = null,
        DateTimeOffset? codexUpdatedAt = null,
        string? agyError = null) =>
        new(
            p => p == DisplayProvider.Antigravity || (codexUsage is not null && p == DisplayProvider.Codex),
            isHostDetected ?? (p => p == DisplayProvider.Antigravity || (codexUsage is not null && p == DisplayProvider.Codex)),
            AppUsage.Empty,
            null,
            codexUsage ?? AppUsage.Empty,
            codexUpdatedAt,
            null,
            null,
            null,
            null,
            agySnapshot,
            agyError,
            agyUpdatedAt,
            true,
            now,
            TimeSpan.FromMinutes(15));

    /// 1 & 2. 原生未装 + 有 AGY 非 Gemini 池（含实时与 7 天缓存）：
    /// - AGY Open → Clawd / GPT 与 Hagemi 同步清醒（Away == null），抽屉可见；
    /// - AGY Minimized / Hidden / Closed → Clawd / GPT 与 Hagemi 同步入睡，返回对应离场态，
    ///   文案如实显示「已最小化」/「在托盘中」/「应用已关闭」，且 HoverCard 电池与模型 Tokens 完整保留。
    private static void TestUninstalledWithAgyPoolFollowsAgyPresenceAndKeepsBattery()
    {
        var now = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
        var agyOpen = new Dictionary<TriggerTool, AgentPresence>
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
            (Name: "live AGY pool", Input: BuildQuotaInput(now, snap, now.AddMinutes(-2))),
            (Name: "7-day cached AGY pool", Input: BuildQuotaInput(now, snap, now.AddDays(-3))),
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
                    agyOpen,
                    now,
                    p => StatusTaskRows.HasLinkedCrossHostQuota(p, input),
                    isModelPinned: _ => false);

                Expect(visible[DisplayProvider.Claude], $"{name}: uninstalled Claude stays visible in drawer");
                Expect(visible[DisplayProvider.Codex], $"{name}: uninstalled GPT stays visible in drawer");

                // AGY Open -> Hagemi, Clawd, GPT 全部同步清醒
                foreach (var model in new[] { DisplayProvider.Antigravity, DisplayProvider.Claude, DisplayProvider.Codex })
                {
                    var away = RoutedActivity.Away(
                        model, PetRoutingMode.ByModel,
                        Array.Empty<ScannedSession>(), agyOpen, now,
                        p => StatusTaskRows.HasLinkedCrossHostQuota(p, input),
                        isNativeDetected: p => p == DisplayProvider.Antigravity,
                        isModelPinned: _ => false);
                    Expect(away is null, $"{name}: {model} stays awake (null) while supplying host Antigravity is Open");
                }
            }

            // 7 天缓存 AGY 池 + AGY Minimized / Hidden / Closed -> Clawd / GPT 与 Hagemi 同步入睡，文案如实显示离场态，HoverCard 电池照常保留
            var cachedInput = BuildQuotaInput(now, snap, now.AddDays(-3));
            var departureCases = new[]
            {
                (State: AgentPresence.Minimized, Zh: "已最小化", En: "Minimized"),
                (State: AgentPresence.Hidden, Zh: "在托盘中", En: "In the tray"),
                (State: AgentPresence.Closed, Zh: "应用已关闭", En: "App closed"),
            };

            foreach (var (state, expectedZh, expectedEn) in departureCases)
            {
                var presence = new Dictionary<TriggerTool, AgentPresence>
                {
                    [TriggerTool.Claude] = AgentPresence.Closed,
                    [TriggerTool.Codex] = AgentPresence.Closed,
                    [TriggerTool.Antigravity] = state,
                };

                foreach (var model in new[] { DisplayProvider.Antigravity, DisplayProvider.Claude, DisplayProvider.Codex })
                {
                    var away = RoutedActivity.Away(
                        model, PetRoutingMode.ByModel,
                        Array.Empty<ScannedSession>(), presence, now,
                        p => StatusTaskRows.HasLinkedCrossHostQuota(p, cachedInput),
                        isNativeDetected: p => p == DisplayProvider.Antigravity,
                        isModelPinned: _ => false);
                    Expect(away == state, $"cached pool + AGY {state}: {model} sleeps synchronously as {state} (got {away})");

                    var hasEffectiveHost = RoutedActivity.HasEffectiveHost(
                        model, PetRoutingMode.ByModel,
                        Array.Empty<ScannedSession>(), now,
                        p => StatusTaskRows.HasLinkedCrossHostQuota(p, cachedInput),
                        isNativeDetected: p => p == DisplayProvider.Antigravity);
                    Expect(hasEffectiveHost, $"cached pool + AGY {state}: {model} has effective supplying host (Antigravity)");

                    L10n.Current = L10n.Language.SimplifiedChinese;
                    var zhDetail = RoutedActivity.RestDetail(away!.Value, model, PetRoutingMode.ByModel,
                        hasEffectiveHost, grokBotInstalled: false);
                    Expect(zhDetail == expectedZh, $"cached pool + AGY {state}: {model} zh rest detail is {expectedZh} (got {zhDetail})");

                    L10n.Current = L10n.Language.English;
                    var enDetail = RoutedActivity.RestDetail(away.Value, model, PetRoutingMode.ByModel,
                        hasEffectiveHost, grokBotInstalled: false);
                    Expect(enDetail == expectedEn, $"cached pool + AGY {state}: {model} en rest detail is {expectedEn} (got {enDetail})");

                    if (model is DisplayProvider.Claude or DisplayProvider.Codex)
                    {
                        var quota = StatusTaskRows.ResolveQuota(model, PetRoutingMode.ByModel, cachedInput);
                        Expect(quota is { Sources.Count: 1 } && quota.Sources[0].PoolId == QuotaPoolIds.AgyThirdParty,
                            $"AGY {state}: {model} resolves linked Antigravity battery");
                        var rawCard = StatusCards.For(model, AgentPhase.Idle, null, 0) with
                        {
                            Quota = quota,
                            Away = zhDetail,
                            Tokens = new StatusTokens("Tokens", "Today 12K", "12K", "Month 88K", "88K"),
                            Warnings = new[] { "native warning noise" },
                        };
                        var sanitized = RoutedActivity.SanitizeCardForRouting(rawCard, PetRoutingMode.ByModel, nativeDetected: false);
                        Expect(sanitized.Away == expectedZh, $"AGY {state}: Away caption preserved");
                        Expect(sanitized.Quota is { Sources.Count: 1 } && sanitized.Quota.Sources[0].PoolId == QuotaPoolIds.AgyThirdParty,
                            $"AGY {state}: linked Antigravity battery preserved while sleeping");
                        Expect(sanitized.Tokens is { TodayNumber: "12K" }, $"AGY {state}: real model tokens preserved while sleeping");
                        Expect(sanitized.Warnings.Count == 0, $"AGY {state}: uninstalled native warnings stripped");
                    }
                }
            }
        }
        finally { L10n.Current = saved; }
    }

    /// 4. 原生未装 + 手动 pinned + 无供电宿主（无池无会话，如 DeepSeek）→ 返回 Closed 正常入睡，
    ///    抽屉仍保持可见，文案中性「休眠中」/「Sleeping」（不再 24×7 睁眼）。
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
        Expect(away == AgentPresence.Closed, "pinned uninstalled DeepSeek sleeps (Closed) when no supplying host exists");

        var hasEffectiveHost = RoutedActivity.HasEffectiveHost(
            DisplayProvider.DeepSeek, PetRoutingMode.ByModel,
            Array.Empty<ScannedSession>(), now,
            hasLinkedQuotaPool: _ => false,
            isNativeDetected: _ => false);
        Expect(!hasEffectiveHost, "pinned uninstalled DeepSeek has empty effectiveHosts");

        var saved = L10n.Current;
        try
        {
            L10n.Current = L10n.Language.SimplifiedChinese;
            var zh = RoutedActivity.RestDetail(away!.Value, DisplayProvider.DeepSeek, PetRoutingMode.ByModel,
                hasEffectiveHost, grokBotInstalled: false);
            Expect(zh == "休眠中", $"pinned uninstalled DeepSeek shows 休眠中 (got {zh})");

            L10n.Current = L10n.Language.English;
            var en = RoutedActivity.RestDetail(away.Value, DisplayProvider.DeepSeek, PetRoutingMode.ByModel,
                hasEffectiveHost, grokBotInstalled: false);
            Expect(en == "Sleeping", $"pinned uninstalled DeepSeek shows Sleeping (got {en})");
        }
        finally { L10n.Current = saved; }
    }

    /// 5. AGY 跑 Claude 会话 → Clawd 进入 Working；
    ///    原生未装且无关联池时，跨宿主会话结束仍遵守 15m 跨宿主清醒余热（14m59s 醒、15m00s 睡、跨宿主退出立刻睡）。
    private static void TestCrossHostSessionWorkingAnd15MinAwakeHold()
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

        // 5a. AGY 跑 Claude 会话 → EvaluateByModel 驱动 Clawd 进入 Working，且 Away == null
        var workingSession = AgyClaudeSession(now.AddSeconds(-5), ActivityState.Working);
        var eval = RoutedActivity.EvaluateByModel(new[] { workingSession }, now, isOffline: false, classify: (_, _, _) => null);
        var claudeActivity = eval.Frame.ForCharacter(DisplayProvider.Claude);
        Expect(claudeActivity.Phase == AgentPhase.Working && claudeActivity.Running == 1,
            $"AGY running Claude session drives Clawd to Working (got {claudeActivity.Phase}, running={claudeActivity.Running})");

        var awayWorking = RoutedActivity.Away(
            DisplayProvider.Claude, PetRoutingMode.ByModel,
            new[] { workingSession },
            agyOpen, now,
            hasLinkedQuotaPool: _ => false,
            isNativeDetected: p => p == DisplayProvider.Antigravity,
            isModelPinned: _ => false);
        Expect(awayWorking is null, "active AGY Claude session wakes uninstalled Clawd immediately");

        // 5b. 结束 14m59s 且 AGY Open（无关联池）→ 严格半开 < 15m，仍清醒；未来时钟偏移也仍清醒
        var away14m59s = RoutedActivity.Away(
            DisplayProvider.Claude, PetRoutingMode.ByModel,
            new[] { AgyClaudeSession(now - TimeSpan.FromMinutes(14) - TimeSpan.FromSeconds(59), ActivityState.Idle) },
            agyOpen, now,
            hasLinkedQuotaPool: _ => false,
            isNativeDetected: p => p == DisplayProvider.Antigravity,
            isModelPinned: _ => false);
        Expect(away14m59s is null, "14m59s after cross-host session ended (AGY Open, no pool) stays awake (< 15m)");

        var awayFutureSkew = RoutedActivity.Away(
            DisplayProvider.Claude, PetRoutingMode.ByModel,
            new[] { AgyClaudeSession(now.AddMinutes(2), ActivityState.Idle) },
            agyOpen, now,
            hasLinkedQuotaPool: _ => false,
            isNativeDetected: p => p == DisplayProvider.Antigravity,
            isModelPinned: _ => false);
        Expect(awayFutureSkew is null, "future clock skew (Modified > now) with AGY Open stays awake");

        // 5c. 结束满 15 分钟且 AGY Open（无关联池）→ >= 15m，自动入睡（Closed）且无供电宿主显示中性「休眠中」
        var expiredSession = AgyClaudeSession(now.AddMinutes(-15), ActivityState.Idle);
        var away15m = RoutedActivity.Away(
            DisplayProvider.Claude, PetRoutingMode.ByModel,
            new[] { expiredSession },
            agyOpen, now,
            hasLinkedQuotaPool: _ => false,
            isNativeDetected: p => p == DisplayProvider.Antigravity,
            isModelPinned: _ => false);
        Expect(away15m == AgentPresence.Closed, "exact 15m boundary (>= 15m, no pool) puts Clawd to sleep (Closed)");
        Expect(!RoutedActivity.HasEffectiveHost(
            DisplayProvider.Claude, PetRoutingMode.ByModel,
            new[] { expiredSession }, now,
            hasLinkedQuotaPool: _ => false,
            isNativeDetected: p => p == DisplayProvider.Antigravity),
            "expired 15m session without pool leaves effectiveHosts empty");

        // 5d. 结束仅 2 分钟（<15m），但 AGY Closed / Minimized / Hidden → 立刻入睡并反映对应离场态与文案
        var saved = L10n.Current;
        try
        {
            var recentSession = AgyClaudeSession(now.AddMinutes(-2), ActivityState.Idle);
            var departureCases = new[]
            {
                (State: AgentPresence.Closed, Zh: "应用已关闭", En: "App closed"),
                (State: AgentPresence.Minimized, Zh: "已最小化", En: "Minimized"),
                (State: AgentPresence.Hidden, Zh: "在托盘中", En: "In the tray"),
            };
            foreach (var (hostState, expectedZh, expectedEn) in departureCases)
            {
                var departed = new Dictionary<TriggerTool, AgentPresence>
                {
                    [TriggerTool.Claude] = AgentPresence.Closed,
                    [TriggerTool.Antigravity] = hostState,
                };
                var awayDeparted = RoutedActivity.Away(
                    DisplayProvider.Claude, PetRoutingMode.ByModel,
                    new[] { recentSession },
                    departed, now,
                    hasLinkedQuotaPool: _ => false,
                    isNativeDetected: p => p == DisplayProvider.Antigravity,
                    isModelPinned: _ => false);
                Expect(awayDeparted == hostState, $"2m after session ended with AGY {hostState} sleeps immediately as {hostState} (got {awayDeparted})");

                var hasHost = RoutedActivity.HasEffectiveHost(
                    DisplayProvider.Claude, PetRoutingMode.ByModel,
                    new[] { recentSession }, now,
                    hasLinkedQuotaPool: _ => false,
                    isNativeDetected: p => p == DisplayProvider.Antigravity);
                Expect(hasHost, $"2m cross-host session contributes AGY to effectiveHosts");

                L10n.Current = L10n.Language.SimplifiedChinese;
                Expect(RoutedActivity.RestDetail(awayDeparted!.Value, DisplayProvider.Claude, PetRoutingMode.ByModel,
                    hasHost, grokBotInstalled: false) == expectedZh,
                    $"2m cross-host {hostState} zh rest detail is {expectedZh}");
                L10n.Current = L10n.Language.English;
                Expect(RoutedActivity.RestDetail(awayDeparted.Value, DisplayProvider.Claude, PetRoutingMode.ByModel,
                    hasHost, grokBotInstalled: false) == expectedEn,
                    $"2m cross-host {hostState} en rest detail is {expectedEn}");
            }
        }
        finally { L10n.Current = saved; }
    }

    /// 3. 原生已装但关闭（如 Codex / Claude Closed）+ AGY Open 有池 → 同步清醒（消灭缺陷 C 双重标准）；
    ///    AGY 也关闭 → 一起入睡并显示「应用已关闭」；原生已装且 Open（即使 AGY Closed）→ 保持清醒。
    private static void TestInstalledClosedWithOnlineVsOfflineAgyPool()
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
        var codexOpenAgyClosed = new Dictionary<TriggerTool, AgentPresence>
        {
            [TriggerTool.Codex] = AgentPresence.Open,
            [TriggerTool.Antigravity] = AgentPresence.Closed,
        };
        var codexMinimizedAgyClosed = new Dictionary<TriggerTool, AgentPresence>
        {
            [TriggerTool.Codex] = AgentPresence.Minimized,
            [TriggerTool.Antigravity] = AgentPresence.Closed,
        };

        var saved = L10n.Current;
        try
        {
            // 原生已装且 Open（即使 AGY Closed）→ 清醒
            var awayOpen = RoutedActivity.Away(
                DisplayProvider.Codex, PetRoutingMode.ByModel,
                Array.Empty<ScannedSession>(), codexOpenAgyClosed, now,
                p => StatusTaskRows.HasLinkedCrossHostQuota(p, input),
                isNativeDetected: _ => true,
                isModelPinned: _ => false);
            Expect(awayOpen is null, "installed native Codex stays awake while Codex app is Open even if AGY is Closed");

            // 原生已装但关闭 + AGY Open 有池 → 同步清醒（消灭缺陷 C 双重标准！）
            foreach (var model in new[] { DisplayProvider.Claude, DisplayProvider.Codex })
            {
                var awayWithOnlinePool = RoutedActivity.Away(
                    model, PetRoutingMode.ByModel,
                    Array.Empty<ScannedSession>(), agyOpenNativeClosed, now,
                    p => StatusTaskRows.HasLinkedCrossHostQuota(p, input),
                    isNativeDetected: _ => true,
                    isModelPinned: _ => false);
                Expect(awayWithOnlinePool is null,
                    $"Plan A: installed closed {model} stays awake while supplying AGY pool host is Open (eliminates Defect C)");
            }

            // 原生已装但关闭 + AGY Open 无池 → 正常入睡（Closed）且显示「应用已关闭」/ "App closed"
            var noPoolInput = BuildQuotaInput(now, agySnapshot: null, agyUpdatedAt: null,
                isHostDetected: p => p is DisplayProvider.Antigravity or DisplayProvider.Claude or DisplayProvider.Codex);
            foreach (var model in new[] { DisplayProvider.Claude, DisplayProvider.Codex })
            {
                var awayNoPool = RoutedActivity.Away(
                    model, PetRoutingMode.ByModel,
                    Array.Empty<ScannedSession>(), agyOpenNativeClosed, now,
                    p => StatusTaskRows.HasLinkedCrossHostQuota(p, noPoolInput),
                    isNativeDetected: _ => true,
                    isModelPinned: _ => false);
                Expect(awayNoPool == AgentPresence.Closed,
                    $"Plan A: installed closed {model} with AGY Open but NO linked pool sleeps as Closed (got {awayNoPool})");

                var hasNativeHost = RoutedActivity.HasEffectiveHost(
                    model, PetRoutingMode.ByModel,
                    Array.Empty<ScannedSession>(), now,
                    p => StatusTaskRows.HasLinkedCrossHostQuota(p, noPoolInput),
                    isNativeDetected: _ => true);
                Expect(hasNativeHost, $"installed {model} without linked pool still has native effectiveHost");

                L10n.Current = L10n.Language.SimplifiedChinese;
                var zhNoPoolClosed = RoutedActivity.RestDetail(awayNoPool!.Value, model,
                    PetRoutingMode.ByModel, hasNativeHost, grokBotInstalled: false);
                Expect(zhNoPoolClosed == "应用已关闭", $"installed closed {model} without pool shows 应用已关闭 (got {zhNoPoolClosed})");

                L10n.Current = L10n.Language.English;
                var enNoPoolClosed = RoutedActivity.RestDetail(awayNoPool.Value, model,
                    PetRoutingMode.ByModel, hasNativeHost, grokBotInstalled: false);
                Expect(enNoPoolClosed == "App closed", $"installed closed {model} without pool shows App closed (got {enNoPoolClosed})");
            }

            // 原生已装且 Minimized + AGY Closed → 取最在场离场态 Minimized
            var awayMin = RoutedActivity.Away(
                DisplayProvider.Codex, PetRoutingMode.ByModel,
                Array.Empty<ScannedSession>(), codexMinimizedAgyClosed, now,
                p => StatusTaskRows.HasLinkedCrossHostQuota(p, input),
                isNativeDetected: _ => true,
                isModelPinned: _ => false);
            Expect(awayMin == AgentPresence.Minimized, $"Minimized native + Closed AGY picks most-present Minimized (got {awayMin})");

            // 原生与 AGY 都关闭 → 一起入睡，且显示「应用已关闭」/ "App closed"
            foreach (var model in new[] { DisplayProvider.Claude, DisplayProvider.Codex })
            {
                var awayBothClosed = RoutedActivity.Away(
                    model, PetRoutingMode.ByModel,
                    Array.Empty<ScannedSession>(), allClosed, now,
                    p => StatusTaskRows.HasLinkedCrossHostQuota(p, input),
                    isNativeDetected: _ => true,
                    isModelPinned: _ => false);
                Expect(awayBothClosed == AgentPresence.Closed, $"installed closed {model} + AGY Closed sleeps together as Closed");

                var hasHost = RoutedActivity.HasEffectiveHost(
                    model, PetRoutingMode.ByModel,
                    Array.Empty<ScannedSession>(), now,
                    p => StatusTaskRows.HasLinkedCrossHostQuota(p, input),
                    isNativeDetected: _ => true);
                Expect(hasHost, $"installed {model} has effectiveHost");

                L10n.Current = L10n.Language.SimplifiedChinese;
                var zhClosed = RoutedActivity.RestDetail(awayBothClosed!.Value, model,
                    PetRoutingMode.ByModel, hasHost, grokBotInstalled: false);
                Expect(zhClosed == "应用已关闭", $"installed closed {model} + AGY Closed shows 应用已关闭 (got {zhClosed})");

                L10n.Current = L10n.Language.English;
                var enClosed = RoutedActivity.RestDetail(awayBothClosed.Value, model,
                    PetRoutingMode.ByModel, hasHost, grokBotInstalled: false);
                Expect(enClosed == "App closed", $"installed closed {model} + AGY Closed shows App closed (got {enClosed})");
            }
        }
        finally { L10n.Current = saved; }
    }

    /// 6. 零 3P / 3p 全覆盖断言：HoverCard 来源标题、全员卡 PinnedPanelQuota.Label、托盘 BuildTrayTooltip、
    ///    Settings StatusCards.Meters(Antigravity)、L10n 中英文输出均不含 3P/3p，且 agy-gemini 与 agy-3p
    ///    仍按独立物理 PoolId 正确去重与独立 Stale。
    private static void TestZeroUserFacing3PCopyAndPhysicalPoolDedup()
    {
        var now = new DateTimeOffset(2026, 12, 4, 12, 30, 0, TimeSpan.Zero);
        var snap = new AntigravityQuotaSnapshot(
            GeminiFiveHour: new AntigravityQuotaBucket(0.10, now.AddHours(4)),
            GeminiWeekly: new AntigravityQuotaBucket(0.20, now.AddDays(5)),
            ThirdPartyFiveHour: new AntigravityQuotaBucket(0.35, now.AddHours(3)),
            ThirdPartyWeekly: new AntigravityQuotaBucket(0.50, now.AddDays(4)));
        var codexLive = new AppUsage(
            new WindowUsage(0.25, now.AddHours(3), null, 5 * 3600) { Observed = true },
            new WindowUsage(0.30, now.AddDays(4), null, 7 * 86400) { Observed = true },
            "plus");
        var input = BuildQuotaInput(
            now,
            snap,
            agyUpdatedAt: now.AddHours(-2),
            isHostDetected: p => p is DisplayProvider.Antigravity or DisplayProvider.Codex,
            codexUsage: codexLive,
            codexUpdatedAt: now.AddMinutes(-1),
            agyError: "cached outage");

        var saved = L10n.Current;
        try
        {
            foreach (var lang in new[] { L10n.Language.English, L10n.Language.SimplifiedChinese })
            {
                L10n.Current = lang;

                var geminiQuota = StatusTaskRows.ResolveQuota(DisplayProvider.Antigravity, PetRoutingMode.ByModel, input);
                var claudeQuota = StatusTaskRows.ResolveQuota(DisplayProvider.Claude, PetRoutingMode.ByModel, input);
                var gptQuota = StatusTaskRows.ResolveQuota(DisplayProvider.Codex, PetRoutingMode.ByModel, input);

                // HoverCard 来源标题零 3P，且保留物理 PoolId 与独立 Stale
                Expect(geminiQuota is { Sources.Count: 1 } && geminiQuota.Sources[0].PoolId == QuotaPoolIds.AgyGemini,
                    $"{lang}: Gemini keeps physical PoolId agy-gemini");
                Expect(claudeQuota is { Sources.Count: 1 } && claudeQuota.Sources[0].PoolId == QuotaPoolIds.AgyThirdParty,
                    $"{lang}: Claude keeps physical PoolId agy-3p");
                Expect(claudeQuota!.Sources[0].SourceLabel == "Antigravity",
                    $"{lang}: Claude linked pool SourceLabel is Antigravity (got {claudeQuota.Sources[0].SourceLabel})");
                Expect(gptQuota is { Sources.Count: 2 } && !gptQuota.Sources[0].Stale && gptQuota.Sources[1].Stale,
                    $"{lang}: GPT keeps independent Stale (Codex fresh, AGY pool stale)");
                Expect(gptQuota!.Sources[1].SourceLabel == "Antigravity",
                    $"{lang}: GPT linked pool SourceLabel is Antigravity (got {gptQuota.Sources[1].SourceLabel})");

                foreach (var q in new[] { geminiQuota!, claudeQuota, gptQuota })
                {
                    foreach (var src in q.Sources)
                    {
                        Expect(!src.SourceLabel.Contains("3p", StringComparison.OrdinalIgnoreCase),
                            $"{lang}: SourceLabel has zero 3P ({src.SourceLabel})");
                        Expect(!src.Text.Contains("3p", StringComparison.OrdinalIgnoreCase),
                            $"{lang}: Source Text has zero 3P ({src.Text})");
                    }
                }

                // 全员卡 PinnedPanelQuota.Label 零 3P 且清晰区分
                var pinGemini = StatusTaskRows.PickPinnedPanelQuota(
                    new[] { (DisplayProvider.Antigravity, false, (StatusQuota?)geminiQuota) }, PetRoutingMode.ByModel);
                var pinClaude = StatusTaskRows.PickPinnedPanelQuota(
                    new[] { (DisplayProvider.Claude, false, (StatusQuota?)claudeQuota) }, PetRoutingMode.ByModel);
                var pinGpt = StatusTaskRows.PickPinnedPanelQuota(
                    new[] { (DisplayProvider.Codex, false, StatusQuota.FromSources(new[] { claudeQuota.Sources[0] })) }, PetRoutingMode.ByModel);
                Expect(pinGemini is not null && pinGemini.Label == "Gemini · AGY" && !pinGemini.Label.Contains("3p", StringComparison.OrdinalIgnoreCase),
                    $"{lang}: pinned Gemini label is Gemini · AGY (got {pinGemini?.Label})");
                Expect(pinClaude is not null && pinClaude.Label == "Claude · Antigravity" && !pinClaude.Label.Contains("3p", StringComparison.OrdinalIgnoreCase),
                    $"{lang}: pinned Claude label is Claude · Antigravity (got {pinClaude?.Label})");
                Expect(pinGpt is not null && pinGpt.Label == "GPT · Antigravity" && !pinGpt.Label.Contains("3p", StringComparison.OrdinalIgnoreCase),
                    $"{lang}: pinned GPT label is GPT · Antigravity (got {pinGpt?.Label})");

                // 托盘 BuildTrayTooltip：零 3P、agy-gemini 与 agy-3p 清晰区分、物理 PoolId 去重只出现一次
                var tooltip = StatusCards.BuildTrayTooltip(
                    new[]
                    {
                        (DisplayProvider.Claude, (StatusQuota?)claudeQuota),
                        (DisplayProvider.Codex, (StatusQuota?)gptQuota),
                        (DisplayProvider.Antigravity, (StatusQuota?)geminiQuota),
                    },
                    ActivityState.Idle,
                    showsRemaining: true,
                    PetRoutingMode.ByModel);
                Expect(!tooltip.Contains("3p", StringComparison.OrdinalIgnoreCase), $"{lang}: tray tooltip has zero 3P (got {tooltip})");
                Expect(tooltip.Contains("AGY Gemini 90%", StringComparison.Ordinal), $"{lang}: tray tooltip distinguishes AGY Gemini (got {tooltip})");
                Expect(tooltip.Contains("AGY Claude/GPT 65%", StringComparison.Ordinal), $"{lang}: tray tooltip shows AGY Claude/GPT (got {tooltip})");
                Expect(tooltip.Split("AGY Claude/GPT", StringSplitOptions.None).Length - 1 == 1,
                    $"{lang}: tray tooltip deduplicates physical agy-3p pool (got {tooltip})");

                // Settings StatusCards.Meters(Antigravity) 零 3P（走真实 AntigravityMeters 标签路径）
                foreach (var meter in StatusCards.Meters(DisplayProvider.Antigravity))
                {
                    Expect(!meter.Label.Contains("3p", StringComparison.OrdinalIgnoreCase), $"{lang}: meter Label has zero 3P ({meter.Label})");
                    Expect(!meter.CardLabel.Contains("3p", StringComparison.OrdinalIgnoreCase), $"{lang}: meter CardLabel has zero 3P ({meter.CardLabel})");
                }
                Expect(!L10n.Tr("Claude / GPT 5h").Contains("3p", StringComparison.OrdinalIgnoreCase), $"{lang}: Claude / GPT 5h L10n has zero 3P");
                Expect(!L10n.Tr("Claude / GPT Week").Contains("3p", StringComparison.OrdinalIgnoreCase), $"{lang}: Claude / GPT Week L10n has zero 3P");
            }

            // L10n 全表中英文输出零 3P
            foreach (var (key, zhValue) in L10n.ChineseEntries)
            {
                Expect(!zhValue.Contains("3p", StringComparison.OrdinalIgnoreCase), $"L10n zh value for '{key}' has zero 3P (got '{zhValue}')");
                L10n.Current = L10n.Language.English;
                var enValue = L10n.Tr(key);
                Expect(!enValue.Contains("3p", StringComparison.OrdinalIgnoreCase), $"L10n en value for '{key}' has zero 3P (got '{enValue}')");
            }
        }
        finally { L10n.Current = saved; }
    }

    /// 缺陷 D1 / D2 / E 与 ModelSection 防叠词断言。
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
        var grokHasHost = RoutedActivity.HasEffectiveHost(
            DisplayProvider.Grok, PetRoutingMode.ByModel,
            Array.Empty<ScannedSession>(), now,
            hasLinkedQuotaPool: null,
            isNativeDetected: p => p == DisplayProvider.Cursor);
        Expect(!grokHasHost, "uninstalled native Grok with open Cursor (no Grok session) has no effective host");
        var savedGrok = L10n.Current;
        try
        {
            L10n.Current = L10n.Language.SimplifiedChinese;
            Expect(RoutedActivity.RestDetail(awayUninstalledGrokCursorOpen!.Value, DisplayProvider.Grok,
                PetRoutingMode.ByModel, grokHasHost, grokBotInstalled: false) == "休眠中",
                "uninstalled native Grok with open Cursor shows neutral 休眠中");
            L10n.Current = L10n.Language.English;
            Expect(RoutedActivity.RestDetail(awayUninstalledGrokCursorOpen.Value, DisplayProvider.Grok,
                PetRoutingMode.ByModel, grokHasHost, grokBotInstalled: false) == "Sleeping",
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

    /// 7. 探针隔离守卫：全生命周期内未安装原生宿主的 ProviderVisibilityStore.IsShown 恒为 false，0 触发探针。
    private static void TestProbeIsolationAcrossFullPlanALifecycle()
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
            var agyOpen = new Dictionary<TriggerTool, AgentPresence>
            {
                [TriggerTool.Claude] = AgentPresence.Closed,
                [TriggerTool.Antigravity] = AgentPresence.Open,
            };
            var agyClosed = new Dictionary<TriggerTool, AgentPresence>
            {
                [TriggerTool.Claude] = AgentPresence.Closed,
                [TriggerTool.Antigravity] = AgentPresence.Closed,
            };
            var activeSession = new ScannedSession(
                TriggerTool.Antigravity, "agy-iso", @"D:\proj", "Task", now.AddMinutes(-1),
                ActivityState.Working, null, "ag:9", SessionLaunchTarget.Cli)
            {
                Model = "claude-sonnet-4-6",
            };

            // 供电池清醒 → AGY 关闭入睡 → 无池仅会话唤醒 → 15m 再次休眠
            Expect(RoutedActivity.Away(DisplayProvider.Claude, PetRoutingMode.ByModel, Array.Empty<ScannedSession>(), agyOpen, now,
                _ => true, ProviderVisibilityStore.Shared.IsCharacterDetected, DrawerStore.Shared.IsModelPinned) is null,
                "Plan A: awake while linked pool host AGY is Open");
            Expect(RoutedActivity.Away(DisplayProvider.Claude, PetRoutingMode.ByModel, Array.Empty<ScannedSession>(), agyClosed, now,
                _ => true, ProviderVisibilityStore.Shared.IsCharacterDetected, DrawerStore.Shared.IsModelPinned) == AgentPresence.Closed,
                "Plan A: sleeps when linked pool host AGY is Closed");
            Expect(RoutedActivity.Away(DisplayProvider.Claude, PetRoutingMode.ByModel, new[] { activeSession }, agyOpen, now,
                _ => false, ProviderVisibilityStore.Shared.IsCharacterDetected, DrawerStore.Shared.IsModelPinned) is null,
                "Plan A: wakes during cross-host session without pool");
            Expect(RoutedActivity.Away(DisplayProvider.Claude, PetRoutingMode.ByModel,
                new[] { activeSession with { Status = ActivityState.Idle, Modified = now.AddMinutes(-15) } }, agyOpen, now,
                _ => false, ProviderVisibilityStore.Shared.IsCharacterDetected, DrawerStore.Shared.IsModelPinned) == AgentPresence.Closed,
                "Plan A: returns to sleep at 15m without pool");

            Expect(!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Claude),
                "CRITICAL: ProviderVisibilityStore.IsShown(Claude) stays false across full Plan A lifecycle");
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
