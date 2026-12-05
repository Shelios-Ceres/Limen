using AgentIsland.Core;
using AgentIsland.Cost;
using AgentIsland.Localization;
using AgentIsland.Model;
using Microsoft.Data.Sqlite;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// Limen Model-First 阶段 3（收官）离线全量单测（0 拉起真实 agy.exe / claude）：
/// 1) CostStore 同源双投影数学守恒（7 宿主混合事件 -> 6 互斥模型桶，Today/Month Tokens & Dollars 精确守恒，
///    Kimi 后台记忆与跨宿主路由准确归桶，合并 ModelNames 跨宿主不丢失友好名）；
/// 2) 全员卡 Total 不双算 Cursor（Grok + Cursor 均有非零 Token 时仅计一次）；
/// 3) SanitizeCardForRouting 未装原生宿主 + 跨宿主模型 Tokens 完整保留 Tokens（仍清除原生警告/噪声/Plan）；
/// 4) "CostStore.modelTotals.v1" 经 Preferences 源生成 JSON 往返读写零异常 + 旧 "PetRoutingMode" 键静默兼容；
/// 5) 双语 L10n 新键覆盖校验（Models / Sources / Busiest model / 参数化空日志提示等中英文非空且无未替换占位符）。
public static class ModelFirstStage3Tests
{
    public static void RunAll()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("CostStore dual projection conserves Today/Month tokens & dollars across 7 hosts and 6 model families", TestCostStoreDualProjectionConservation),
            ("CostStore.ResolveRoutingModel scopes kimiRoutes strictly to TriggerTool.Kimi", TestKimiRoutesScopedToKimiOnly),
            ("CostStore.Refresh commits & persists modelTotals.v1 without Cursor, and isolates Grok on Cursor failure", TestCostStoreRefreshWithoutCursorAndFailureGuard),
            ("CostStore.Refresh self-heals stale zero Cursor key from cardTotals.v1 and unfreezes modelTotals.v1", TestLiveReproStaleZeroCursorSelfHeal),
            ("CostStore.Refresh self-heals uninstalled Cursor even with prior non-zero history", TestCursorUninstalledWithPriorNonZeroHistorySelfHeals),
            ("CostStore.Refresh real Cursor failure isolates Grok without freezing the other 5 model families", TestCursorRealFailureIsolatesGrokWithoutFreezingOtherFamilies),
            ("CostStore single-instance multi-round: real Cursor -> corrupt db preserves in-memory Grok -> uninstall self-heals all 6", TestSingleInstanceMultiRoundCursorLifecycle),
            ("CostStore first-run upgrade with corrupt Cursor preserves legacy Grok+Cursor fallback while fresh install stays null", TestFirstRunUpgradePartialCommitPreservesLegacyGrokFallback),
            ("All-agents TotalModelTotals never double-counts Cursor alongside Grok", TestTotalModelTotalsNoCursorDoubleCount),
            ("Cold-start fallback (modelTotals.v1 vs legacy cardTotals.v1) and mixed cross-day AsOf filtering", TestColdStartFallbackAndMixedCrossDayAsOf),
            ("SanitizeCardForRouting preserves cross-host model Tokens when native host is uninstalled", TestSanitizePreservesCrossHostModelTokens),
            ("CostStore.modelTotals.v1 and legacy PetRoutingMode round-trip cleanly via source-gen Preferences JSON", TestModelTotalsAndLegacyPetRoutingPersistence),
            ("Bilingual L10n covers Stage 3 Models/Sources/Busiest model and parameterized empty-log copy", TestStage3BilingualL10n),
        };
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"PASS {name}");
        }
        Console.WriteLine("ModelFirstStage3Tests GREEN");
    }

    private static void TestCostStoreDualProjectionConservation()
    {
        var now = new DateTimeOffset(2026, 12, 15, 14, 30, 0, TimeSpan.FromHours(8));
        var today = now.AddHours(-2);
        var earlierMonth = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.FromHours(8));
        var zone = TimeZoneInfo.CreateCustomTimeZone("UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");

        var hostEvents = new Dictionary<DisplayProvider, IReadOnlyList<TokenEvent>>
        {
            [DisplayProvider.Claude] = new[]
            {
                new TokenEvent(TriggerTool.Claude, today, "claude-sonnet-5-5", 10_000, 4_000, 1_000, 50_000),
                // Unknown third-party model falls back to host default character (Claude)
                new TokenEvent(TriggerTool.Claude, earlierMonth, "glm-5.1", 8_000, 2_000, 0, 20_000),
            },
            [DisplayProvider.Codex] = new[]
            {
                new TokenEvent(TriggerTool.Codex, today, "gpt-6.1-sol", 15_000, 5_000, 0, 80_000),
                new TokenEvent(TriggerTool.Codex, earlierMonth, "gpt-6.1-sol", 12_000, 3_000, 0, 40_000),
            },
            [DisplayProvider.Antigravity] = new[]
            {
                new TokenEvent(TriggerTool.Antigravity, today, "gemini-4-neon", 20_000, 6_000, 0, 100_000),
                new TokenEvent(TriggerTool.Antigravity, today, "claude-opus-5-5", 18_000, 7_000, 0, 90_000),
                new TokenEvent(TriggerTool.Antigravity, today, AntigravityLogReader.UnknownModel, 3_000, 1_000, 0, 10_000),
                new TokenEvent(TriggerTool.Antigravity, earlierMonth, "MODEL_PLACEHOLDER_M26", 4_000, 1_500, 0, 12_000),
            },
            [DisplayProvider.Kimi] = new[]
            {
                new TokenEvent(TriggerTool.Kimi, today, "deepseek/deepseek-flash", 25_000, 8_000, 0, 60_000)
                {
                    PricedAs = "deepseek-flash",
                },
                // Kimi background memory run backed by DeepSeek -> must expand PricedAs into DeepSeek bucket
                new TokenEvent(TriggerTool.Kimi, today, KimiLogReader.MemoryModel, 5_000, 1_500, 0, 15_000)
                {
                    PricedAs = "deepseek/deepseek-flash",
                },
                // Kimi background memory run backed by Kimi K3.1 -> must route into Kimi bucket
                new TokenEvent(TriggerTool.Kimi, earlierMonth, KimiLogReader.MemoryModel, 6_000, 2_000, 0, 18_000)
                {
                    PricedAs = "kimi-code/k3.1-pro",
                },
                new TokenEvent(TriggerTool.Kimi, today, "kimi-code/k3.1-pro", 30_000, 9_000, 0, 120_000),
                // Custom alias in Kimi config.toml routing to Claude
                new TokenEvent(TriggerTool.Kimi, earlierMonth, "custom/my-claude-alias", 7_000, 2_500, 0, 14_000),
            },
            [DisplayProvider.DeepSeek] = new[]
            {
                new TokenEvent(TriggerTool.DeepSeek, today, "deepseek-flash", 14_000, 4_000, 0, 30_000),
            },
            [DisplayProvider.Cursor] = new[]
            {
                new TokenEvent(TriggerTool.Cursor, today, "cursor", 9_000, 3_000, 0, 25_000),
            },
            [DisplayProvider.Grok] = new[]
            {
                new TokenEvent(TriggerTool.Grok, today, "grok-4", 11_000, 3_500, 0, 40_000, SelfReportedCostUSD: 0.75),
                new TokenEvent(TriggerTool.Grok, earlierMonth, "grok-4", 13_000, 4_500, 0, 45_000, SelfReportedCostUSD: 0.95),
            },
        };

        var kimiRoutes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["custom/my-claude-alias"] = "claude-opus-5-5",
        };
        var kimiNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["kimi-code/k3.1-pro"] = "K3.1 Pro",
        };
        var agyNames = AntigravityLogReader.ModelNames();
        var hostNames = new Dictionary<DisplayProvider, IReadOnlyDictionary<string, string>>
        {
            [DisplayProvider.Antigravity] = agyNames,
            [DisplayProvider.Kimi] = kimiNames,
        };
        var mergedNames = CostStore.MergeModelNames(agyNames, kimiNames);

        var (hosts, models) = CostStore.Project(hostEvents, now, kimiRoutes, hostNames, mergedNames, zone);

        Expect(hosts.Count == 7, $"expected 7 host buckets (got {hosts.Count})");
        Expect(models.Count == 6, $"expected 6 mutually exclusive model buckets (got {models.Count})");
        Expect(!models.ContainsKey(DisplayProvider.Cursor), "Cursor is not an independent model-family bucket");

        // 1. Mathematical conservation: 6 model families == 7 hosts across Today & Month (Wire, Billable, Dollars)
        var hostTodayWire = hosts.Values.Sum(s => s.TodayTokens);
        var modelTodayWire = models.Values.Sum(s => s.TodayTokens);
        var hostTodayBillable = hosts.Values.Sum(s => s.TodayBillableTokens);
        var modelTodayBillable = models.Values.Sum(s => s.TodayBillableTokens);
        var hostMonthWire = hosts.Values.Sum(s => s.MonthTokens);
        var modelMonthWire = models.Values.Sum(s => s.MonthTokens);
        var hostMonthBillable = hosts.Values.Sum(s => s.MonthBillableTokens);
        var modelMonthBillable = models.Values.Sum(s => s.MonthBillableTokens);
        var hostTodayDollars = hosts.Values.Sum(s => s.TodayDollars);
        var modelTodayDollars = models.Values.Sum(s => s.TodayDollars);
        var hostMonthDollars = hosts.Values.Sum(s => s.MonthDollars);
        var modelMonthDollars = models.Values.Sum(s => s.MonthDollars);

        Expect(modelTodayWire == hostTodayWire, $"Today wire tokens conserve ({modelTodayWire} == {hostTodayWire})");
        Expect(modelTodayBillable == hostTodayBillable, $"Today billable tokens conserve ({modelTodayBillable} == {hostTodayBillable})");
        Expect(modelMonthWire == hostMonthWire, $"Month wire tokens conserve ({modelMonthWire} == {hostMonthWire})");
        Expect(modelMonthBillable == hostMonthBillable, $"Month billable tokens conserve ({modelMonthBillable} == {hostMonthBillable})");
        Expect(Math.Abs(modelTodayDollars - hostTodayDollars) < 1e-9, $"Today dollars conserve ({modelTodayDollars} == {hostTodayDollars})");
        Expect(Math.Abs(modelMonthDollars - hostMonthDollars) < 1e-9, $"Month dollars conserve ({modelMonthDollars} == {hostMonthDollars})");

        // 2. Exact bucket attribution checks:
        // Claude bucket = Claude native (sonnet today + glm earlier) + AGY claude-opus-5-5 (today) + Kimi custom alias (earlier)
        var expectedClaudeTodayWire = (10_000 + 4_000 + 1_000 + 50_000) + (18_000 + 7_000 + 90_000);
        var expectedClaudeMonthWire = expectedClaudeTodayWire + (8_000 + 2_000 + 20_000) + (7_000 + 2_500 + 14_000);
        Expect(models[DisplayProvider.Claude].TodayTokens == expectedClaudeTodayWire,
            $"Claude today tokens include AGY claude-opus-5-5 ({models[DisplayProvider.Claude].TodayTokens} == {expectedClaudeTodayWire})");
        Expect(models[DisplayProvider.Claude].MonthTokens == expectedClaudeMonthWire,
            $"Claude month tokens include glm fallback and Kimi alias ({models[DisplayProvider.Claude].MonthTokens} == {expectedClaudeMonthWire})");

        // DeepSeek bucket = DeepSeek native (today) + Kimi deepseek/deepseek-flash (today) + Kimi memory backed by deepseek (today)
        var expectedDsTodayWire = (14_000 + 4_000 + 30_000) + (25_000 + 8_000 + 60_000) + (5_000 + 1_500 + 15_000);
        Expect(models[DisplayProvider.DeepSeek].TodayTokens == expectedDsTodayWire,
            $"DeepSeek today tokens include Kimi deepseek + memory run ({models[DisplayProvider.DeepSeek].TodayTokens} == {expectedDsTodayWire})");

        // Kimi bucket = Kimi k3.1-pro (today) + Kimi memory backed by k3.1-pro (earlier)
        var expectedKimiTodayWire = 30_000 + 9_000 + 120_000;
        var expectedKimiMonthWire = expectedKimiTodayWire + (6_000 + 2_000 + 18_000);
        Expect(models[DisplayProvider.Kimi].TodayTokens == expectedKimiTodayWire, "Kimi today tokens keep only Kimi models");
        Expect(models[DisplayProvider.Kimi].MonthTokens == expectedKimiMonthWire, "Kimi month tokens include Kimi memory run");

        // Antigravity (Gemini) bucket = AGY gemini-4-neon (today) + antigravity-unknown (today) + MODEL_PLACEHOLDER_M26 (earlier)
        var expectedGeminiTodayWire = (20_000 + 6_000 + 100_000) + (3_000 + 1_000 + 10_000);
        var expectedGeminiMonthWire = expectedGeminiTodayWire + (4_000 + 1_500 + 12_000);
        Expect(models[DisplayProvider.Antigravity].TodayTokens == expectedGeminiTodayWire,
            "Antigravity bucket keeps Gemini + antigravity-unknown fallback");
        Expect(models[DisplayProvider.Antigravity].MonthTokens == expectedGeminiMonthWire,
            "Antigravity bucket keeps MODEL_PLACEHOLDER_* fallback");

        // Grok bucket = Grok (today + earlier) + Cursor (today)
        var expectedGrokTodayWire = (11_000 + 3_500 + 40_000) + (9_000 + 3_000 + 25_000);
        var expectedGrokMonthWire = expectedGrokTodayWire + (13_000 + 4_500 + 45_000);
        Expect(models[DisplayProvider.Grok].TodayTokens == expectedGrokTodayWire, "Grok bucket folds Cursor today tokens exactly once");
        Expect(models[DisplayProvider.Grok].MonthTokens == expectedGrokMonthWire, "Grok bucket folds Cursor month tokens exactly once");
        Expect(Math.Abs(models[DisplayProvider.Grok].MonthDollars - 1.70) < 1e-9, "Grok self-reported dollars preserved");

        // 3. Cross-host friendly model names preserved on all model buckets
        Expect(models[DisplayProvider.Claude].NameOf("claude-opus-5-5") == "Claude Opus 5.5",
            "Claude bucket keeps AGY friendly name for cross-host claude-opus-5-5");
        Expect(models[DisplayProvider.Kimi].NameOf("kimi-code/k3.1-pro") == "K3.1 Pro",
            "Kimi bucket keeps Kimi friendly name for kimi-code/k3.1-pro");
        Expect(models[DisplayProvider.Antigravity].NameOf("gemini-4-neon") == "Gemini 4 Neon",
            "Gemini bucket keeps AGY friendly name for gemini-4-neon");
    }

    private static void TestTotalModelTotalsNoCursorDoubleCount()
    {
        var now = DateTimeOffset.Now;
        var safeToday = new DateTimeOffset(now.Date, now.Offset).AddSeconds(1);
        if (safeToday > now) safeToday = now;
        var hostEvents = new Dictionary<DisplayProvider, IReadOnlyList<TokenEvent>>
        {
            [DisplayProvider.Grok] = new[]
            {
                new TokenEvent(TriggerTool.Grok, safeToday, "grok-4", 10_000, 2_000, 0, 5_000, SelfReportedCostUSD: 0.50),
            },
            [DisplayProvider.Cursor] = new[]
            {
                new TokenEvent(TriggerTool.Cursor, safeToday, "cursor", 20_000, 4_000, 0, 6_000),
            },
        };

        var (_, models) = CostStore.Project(hostEvents, now);
        var modelTotals = CostStore.SumDistinctTotals(
            CostStore.ModelFamilies.Select(f =>
            {
                var s = models[f];
                return s.AsOf is { } asOf
                    ? new TokenTotals(asOf, s.TodayTokens, s.TodayBillableTokens, s.MonthTokens, s.MonthBillableTokens)
                    : null;
            }));

        // Grok = 17,000 wire / 12,000 billable; Cursor = 30,000 wire / 24,000 billable -> exact sum = 47,000 / 36,000
        Expect(modelTotals is not null, "TotalModelTotals returns non-null aggregate");
        Expect(modelTotals!.Today == 47_000, $"Cursor is not double-counted in Today wire total (expected 47000, got {modelTotals.Today})");
        Expect(modelTotals.TodayBillable == 36_000, $"Cursor is not double-counted in Today billable total (expected 36000, got {modelTotals.TodayBillable})");
        Expect(modelTotals.Month == 47_000, $"Cursor is not double-counted in Month wire total (expected 47000, got {modelTotals.Month})");
        Expect(modelTotals.MonthBillable == 36_000, $"Cursor is not double-counted in Month billable total (expected 36000, got {modelTotals.MonthBillable})");

        // Also verify via CostStore.Shared.DebugCommitEvents + CostStore.Shared.TotalModelTotals()
        CostStore.Shared.DebugCommitEvents(hostEvents, now);
        var liveTotal = CostStore.Shared.TotalModelTotals();
        Expect(liveTotal is not null && liveTotal.Today == 47_000 && liveTotal.TodayBillable == 36_000,
            $"CostStore.Shared.TotalModelTotals() matches exact non-duplicated sum (got {liveTotal?.Today})");
        var rendered = StatusTaskRows.Total(new[] { liveTotal }, TokenCountMode.All, now);
        Expect(rendered.TodayNumber == Formatting.CompactTokens(47_000),
            $"StatusTaskRows.Total formats non-duplicated total cleanly (got '{rendered.TodayNumber}')");
    }

    private static void TestKimiRoutesScopedToKimiOnly()
    {
        var now = DateTimeOffset.Now;
        var kimiRoutes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["custom/shared-alias"] = "deepseek-flash",
        };

        var kimiEvent = new TokenEvent(TriggerTool.Kimi, now, "custom/shared-alias", 1_000, 500, 0, 0);
        var claudeEvent = new TokenEvent(TriggerTool.Claude, now, "custom/shared-alias", 2_000, 500, 0, 0);
        var agyEvent = new TokenEvent(TriggerTool.Antigravity, now, "custom/shared-alias", 3_000, 500, 0, 0);

        Expect(CostStore.ResolveRoutingModel(kimiEvent, kimiRoutes) == "deepseek-flash",
            "Kimi event resolves alias via kimiRoutes");
        Expect(CostStore.RouteEventFamily(kimiEvent, kimiRoutes) == DisplayProvider.DeepSeek,
            "Kimi event routes via kimiRoutes to DeepSeek");

        Expect(CostStore.ResolveRoutingModel(claudeEvent, kimiRoutes) == "custom/shared-alias",
            "Claude event ignores kimiRoutes even on matching alias key");
        Expect(CostStore.RouteEventFamily(claudeEvent, kimiRoutes) == DisplayProvider.Claude,
            "Claude event with unknown alias stays in Claude bucket without kimiRoutes pollution");

        Expect(CostStore.ResolveRoutingModel(agyEvent, kimiRoutes) == "custom/shared-alias",
            "Antigravity event ignores kimiRoutes even on matching alias key");
        Expect(CostStore.RouteEventFamily(agyEvent, kimiRoutes) == DisplayProvider.Antigravity,
            "Antigravity event with unknown alias stays in Antigravity bucket without kimiRoutes pollution");
    }

    private static void TestCostStoreRefreshWithoutCursorAndFailureGuard()
    {
        // 1. Pure truth-table check for IsCursorScanClean and ResolveCommittableModelFamilies
        var fnf = new AggregateException(new FileNotFoundException("missing"));
        var ioErr = new AggregateException(new IOException("locked"));
        Expect(CostStore.IsCursorScanClean(true, null, true, true, true, true), "succeeded cursor scan is always clean");
        Expect(CostStore.IsCursorScanClean(false, fnf, cursorDbExists: false, cursorStorageDirExists: false, everHadNonZeroCursor: false, hasSavedNonZeroCursorTotals: false),
            "never-installed Cursor (FileNotFoundException, no db, no storage dir) is clean");
        Expect(CostStore.IsCursorScanClean(false, fnf, cursorDbExists: false, cursorStorageDirExists: false, everHadNonZeroCursor: true, hasSavedNonZeroCursorTotals: true),
            "uninstalled Cursor (no storage dir, no db) is clean even with prior non-zero history");
        Expect(CostStore.IsCursorScanClean(false, fnf, cursorDbExists: false, cursorStorageDirExists: true, everHadNonZeroCursor: false, hasSavedNonZeroCursorTotals: false),
            "Cursor storage dir present with zero-only history and no db is clean");
        Expect(!CostStore.IsCursorScanClean(false, fnf, cursorDbExists: true, cursorStorageDirExists: true, everHadNonZeroCursor: false, hasSavedNonZeroCursorTotals: false),
            "FileNotFoundException when db exists is NOT clean");
        Expect(!CostStore.IsCursorScanClean(false, fnf, cursorDbExists: false, cursorStorageDirExists: true, everHadNonZeroCursor: true, hasSavedNonZeroCursorTotals: false),
            "FileNotFoundException when storage dir exists and everHadNonZeroCursor is true is NOT clean");
        Expect(!CostStore.IsCursorScanClean(false, fnf, cursorDbExists: false, cursorStorageDirExists: true, everHadNonZeroCursor: false, hasSavedNonZeroCursorTotals: true),
            "FileNotFoundException when storage dir exists and saved non-zero Cursor totals exist is NOT clean");
        Expect(!CostStore.IsCursorScanClean(false, ioErr, cursorDbExists: false, cursorStorageDirExists: false, everHadNonZeroCursor: false, hasSavedNonZeroCursorTotals: false),
            "non-FileNotFoundException (e.g. IOException/SqliteException) is NOT clean");

        var allSix = CostStore.ResolveCommittableModelFamilies(nonCursorClean: true, cursorClean: true);
        Expect(allSix.Count == 6 && allSix.Contains(DisplayProvider.Grok), "clean scan commits all 6 model families");
        var nonGrokFive = CostStore.ResolveCommittableModelFamilies(nonCursorClean: true, cursorClean: false);
        Expect(nonGrokFive.Count == 5 && !nonGrokFive.Contains(DisplayProvider.Grok)
            && nonGrokFive.Contains(DisplayProvider.Claude) && nonGrokFive.Contains(DisplayProvider.Antigravity),
            "Cursor-only failure commits the other 5 model families and skips only Grok");
        Expect(CostStore.ResolveCommittableModelFamilies(nonCursorClean: false, cursorClean: true).Count == 0,
            "non-Cursor reader failure skips model-family commit conservatively");

        // 2. End-to-end CostStore.RefreshAsync() in an isolated temp root with NO Cursor installed
        var tempDir = Path.Combine(Path.GetTempPath(), "limen-stage3-cost-refresh-" + Guid.NewGuid().ToString("N"));
        var tempRoot = Path.Combine(tempDir, "world");
        var tempSettings = Path.Combine(tempDir, "settings.json");
        var prevRoot = IslandPaths.RootOverride;
        var prevCacheDir = IslandPaths.CacheDirOverride;
        var prevPrefs = Preferences.FileOverride;
        try
        {
            Directory.CreateDirectory(tempRoot);
            IslandPaths.RootOverride = tempRoot;
            IslandPaths.CacheDirOverride = Path.Combine(tempDir, "cache");
            Preferences.FileOverride = tempSettings;
            Preferences.Forget();

            var localNow = DateTimeOffset.Now;
            var safeToday = new DateTimeOffset(localNow.Date, localNow.Offset).AddSeconds(1);
            if (safeToday > localNow) safeToday = localNow;
            var tsIso = safeToday.ToUniversalTime().ToString("O");
            var tsMs = safeToday.ToUnixTimeMilliseconds();

            // Write an Antigravity transcript running both gemini-4-neon and claude-opus-5-5
            var agyLog = Path.Combine(IslandPaths.Home, ".gemini", "antigravity", "brain", "conv-stage3", ".system_generated", "logs", "transcript_full.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(agyLog)!);
            File.WriteAllText(agyLog,
                $$$"""{"step_index":1,"source":"MODEL","type":"PLANNER_RESPONSE","created_at":"{{{tsIso}}}","model":"gemini-4-neon","input_tokens":4000,"cache_read_tokens":6000,"output_tokens":1000}""" + "\n"
                + $$$"""{"step_index":2,"source":"MODEL","type":"PLANNER_RESPONSE","created_at":"{{{tsIso}}}","model":"claude-opus-5-5","input_tokens":5000,"cache_read_tokens":10000,"output_tokens":2000}""" + "\n");

            // Write a Kimi wire.jsonl running deepseek/deepseek-flash
            var kimiLog = Path.Combine(IslandPaths.KimiSessionsRoot, "proj", "session_1", "agents", "main", "wire.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(kimiLog)!);
            File.WriteAllText(kimiLog,
                $$$"""{"type":"usage.record","time":{{{tsMs}}},"model":"deepseek/deepseek-flash","agentId":"a1","usageScope":"s1","usage":{"inputOther":3000,"output":500,"inputCacheRead":2000,"inputCacheCreation":0}}""" + "\n");

            // Verify Cursor database does not exist in temp root
            Expect(!File.Exists(IslandPaths.CursorStateDb), "Cursor db is absent in fresh temp root");

            var storeNoCursor = new CostStore();
            storeNoCursor.RefreshAsync().GetAwaiter().GetResult();

            Expect(storeNoCursor.LastModelUpdated is not null, "Refresh without Cursor advances LastModelUpdated");
            Expect(storeNoCursor.SummaryForModel(DisplayProvider.Antigravity).TodayTokens == 11_000,
                $"Refresh without Cursor commits Antigravity(Gemini) model summary (got {storeNoCursor.SummaryForModel(DisplayProvider.Antigravity).TodayTokens})");
            Expect(storeNoCursor.SummaryForModel(DisplayProvider.Claude).TodayTokens == 17_000,
                $"Refresh without Cursor commits cross-host Claude model summary (got {storeNoCursor.SummaryForModel(DisplayProvider.Claude).TodayTokens})");
            Expect(storeNoCursor.SummaryForModel(DisplayProvider.DeepSeek).TodayTokens == 5_500,
                $"Refresh without Cursor commits cross-host DeepSeek model summary (got {storeNoCursor.SummaryForModel(DisplayProvider.DeepSeek).TodayTokens})");

            Preferences.Forget();
            var persisted = Preferences.Get<Dictionary<string, TokenTotals>>(CostStore.ModelTotalsKey);
            Expect(persisted is not null && persisted.ContainsKey(nameof(DisplayProvider.Claude))
                && persisted[nameof(DisplayProvider.Claude)].Today == 17_000,
                "Refresh without Cursor persists CostStore.modelTotals.v1 to settings.json");

            // 3a. Corrupt Cursor state.vscdb present -> SqliteException preserves Grok sentinel while refreshing other 5 families
            var sentinel = new Dictionary<string, TokenTotals>
            {
                [nameof(DisplayProvider.Grok)] = new(localNow, 77_777, 11_111, 88_888, 22_222),
            };
            Preferences.Set(CostStore.ModelTotalsKey, sentinel);
            Preferences.Forget();

            var cursorDb = IslandPaths.CursorStateDb;
            Directory.CreateDirectory(Path.GetDirectoryName(cursorDb)!);
            File.WriteAllText(cursorDb, "NOT A VALID SQLITE DATABASE");

            var storeCorruptCursor = new CostStore();
            storeCorruptCursor.RefreshAsync().GetAwaiter().GetResult();

            Preferences.Forget();
            var afterCorrupt = Preferences.Get<Dictionary<string, TokenTotals>>(CostStore.ModelTotalsKey);
            Expect(afterCorrupt is not null
                && afterCorrupt.TryGetValue(nameof(DisplayProvider.Grok), out var grokSentinel)
                && grokSentinel.Today == 77_777
                && afterCorrupt.TryGetValue(nameof(DisplayProvider.Claude), out var claudeAfterCorrupt)
                && claudeAfterCorrupt.Today == 17_000,
                "corrupt Cursor db preserves Grok sentinel without freezing the other 5 model families");

            // 3b. Missing Cursor db when storage dir still exists and Cursor had prior non-zero history ->
            //     still preserves Grok sentinel while refreshing the other 5 families
            File.Delete(cursorDb);
            Preferences.Set(CostStore.ModelTotalsKey, sentinel);
            Preferences.Set("CostStore.cardTotals.v1", new Dictionary<string, TokenTotals>
            {
                [nameof(DisplayProvider.Cursor)] = new(localNow, 5_000, 5_000, 10_000, 10_000),
            });
            Preferences.Forget();

            var storeLostCursor = new CostStore();
            storeLostCursor.RefreshAsync().GetAwaiter().GetResult();

            Preferences.Forget();
            var afterLostHistory = Preferences.Get<Dictionary<string, TokenTotals>>(CostStore.ModelTotalsKey);
            Expect(afterLostHistory is not null
                && afterLostHistory.TryGetValue(nameof(DisplayProvider.Grok), out var grokSentinel2)
                && grokSentinel2.Today == 77_777
                && afterLostHistory.TryGetValue(nameof(DisplayProvider.Antigravity), out var agyAfterLost)
                && agyAfterLost.Today == 11_000,
                "missing Cursor db inside existing storage dir with prior non-zero history protects Grok without freezing other families");

            // 4. Regression: missing Cursor state.vscdb must NOT trigger TaskScheduler.UnobservedTaskException on GC
            AssertZeroUnobservedExceptions(() =>
            {
                var s = new CostStore();
                s.RefreshAsync().GetAwaiter().GetResult();
            });
        }
        finally
        {
            IslandPaths.RootOverride = prevRoot;
            IslandPaths.CacheDirOverride = prevCacheDir;
            Preferences.FileOverride = prevPrefs;
            Preferences.Forget();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void TestLiveReproStaleZeroCursorSelfHeal()
    {
        RunInIsolatedCostRoot("limen-stage3-stale-zero-cursor-", (localNow, safeToday) =>
        {
            var yesterday = localNow.AddDays(-1);
            var tsIso = safeToday.ToUniversalTime().ToString("O");
            var tsMs = safeToday.ToUnixTimeMilliseconds();

            // Pre-seed production repro state: stale all-zero "Cursor" in cardTotals.v1 + frozen yesterday modelTotals.v1
            Preferences.Set("CostStore.cardTotals.v1", new Dictionary<string, TokenTotals>
            {
                [nameof(DisplayProvider.Cursor)] = new(yesterday, 0, 0, 0, 0),
            });
            Preferences.Set(CostStore.ModelTotalsKey, new Dictionary<string, TokenTotals>
            {
                [nameof(DisplayProvider.Antigravity)] = new(yesterday, 1_234, 567, 99_000_000, 12_000_000),
                [nameof(DisplayProvider.Claude)] = new(yesterday, 2_345, 678, 50_000, 10_000),
            });
            Preferences.Forget();

            // Write live today logs; Cursor directory and state.vscdb do not exist on disk
            WriteSampleTodayLogs(tsIso, tsMs);
            Expect(!File.Exists(IslandPaths.CursorStateDb), "Cursor db is absent on disk");
            Expect(!Directory.Exists(Path.GetDirectoryName(IslandPaths.CursorStateDb)!), "Cursor globalStorage dir is absent on disk");

            CostStore? store = null;
            AssertZeroUnobservedExceptions(() =>
            {
                store = new CostStore();
                store.RefreshAsync().GetAwaiter().GetResult();
            });

            Expect(store!.LastModelUpdated is not null, "self-heal refresh sets LastModelUpdated");
            foreach (var family in CostStore.ModelFamilies)
            {
                Expect(store.SummaryForModel(family).AsOf is { } asOf && asOf.Date == localNow.Date,
                    $"all 6 model summaries refresh to today ({family})");
            }
            Expect(store.SummaryForModel(DisplayProvider.Antigravity).TodayTokens == 11_000,
                $"Antigravity today tokens refresh from live log (got {store.SummaryForModel(DisplayProvider.Antigravity).TodayTokens})");
            Expect(store.SummaryForModel(DisplayProvider.Claude).TodayTokens == 17_000,
                $"Claude today tokens refresh from live log (got {store.SummaryForModel(DisplayProvider.Claude).TodayTokens})");
            Expect(store.SummaryForModel(DisplayProvider.DeepSeek).TodayTokens == 5_500,
                $"DeepSeek today tokens refresh from live log (got {store.SummaryForModel(DisplayProvider.DeepSeek).TodayTokens})");

            Preferences.Forget();
            var persistedModels = Preferences.Get<Dictionary<string, TokenTotals>>(CostStore.ModelTotalsKey);
            Expect(persistedModels is not null && persistedModels.Count == 6,
                $"modelTotals.v1 persists all 6 model buckets (got {persistedModels?.Count})");
            Expect(persistedModels![nameof(DisplayProvider.Antigravity)].Today == 11_000
                && persistedModels[nameof(DisplayProvider.Antigravity)].AsOf.Date == localNow.Date,
                "frozen yesterday modelTotals.v1 is overwritten with live today totals");

            var persistedCards = Preferences.Get<Dictionary<string, TokenTotals>>("CostStore.cardTotals.v1");
            Expect(persistedCards is not null && !persistedCards.ContainsKey(nameof(DisplayProvider.Cursor)),
                "stale zero Cursor key is automatically pruned from CostStore.cardTotals.v1");
        });
    }

    private static void TestCursorUninstalledWithPriorNonZeroHistorySelfHeals()
    {
        RunInIsolatedCostRoot("limen-stage3-uninstalled-cursor-", (localNow, safeToday) =>
        {
            var yesterday = localNow.AddDays(-1);
            var tsIso = safeToday.ToUniversalTime().ToString("O");
            var tsMs = safeToday.ToUnixTimeMilliseconds();

            // Prior non-zero Cursor history in cardTotals.v1 + stale modelTotals.v1
            Preferences.Set("CostStore.cardTotals.v1", new Dictionary<string, TokenTotals>
            {
                [nameof(DisplayProvider.Cursor)] = new(yesterday, 5_000, 5_000, 50_000, 50_000),
            });
            Preferences.Set(CostStore.ModelTotalsKey, new Dictionary<string, TokenTotals>
            {
                [nameof(DisplayProvider.Grok)] = new(yesterday, 9_999, 1_111, 50_000, 50_000),
            });
            Preferences.Forget();

            WriteSampleTodayLogs(tsIso, tsMs);
            Expect(!Directory.Exists(Path.GetDirectoryName(IslandPaths.CursorStateDb)!),
                "Cursor globalStorage directory is completely removed (uninstalled)");

            CostStore? store = null;
            AssertZeroUnobservedExceptions(() =>
            {
                store = new CostStore();
                store.RefreshAsync().GetAwaiter().GetResult();
            });

            Expect(store!.LastModelUpdated is not null, "uninstalled Cursor refresh updates LastModelUpdated");
            foreach (var family in CostStore.ModelFamilies)
            {
                Expect(store.SummaryForModel(family).AsOf is { } asOf && asOf.Date == localNow.Date,
                    $"uninstalled Cursor does not lock model summaries ({family})");
            }
            Expect(store.SummaryForModel(DisplayProvider.Grok).TodayTokens == 0,
                "Grok bucket refreshes cleanly instead of freezing forever when Cursor is uninstalled");

            Preferences.Forget();
            var persistedModels = Preferences.Get<Dictionary<string, TokenTotals>>(CostStore.ModelTotalsKey);
            Expect(persistedModels is not null && persistedModels.Count == 6
                && persistedModels[nameof(DisplayProvider.Grok)].AsOf.Date == localNow.Date
                && persistedModels[nameof(DisplayProvider.Claude)].Today == 17_000,
                "all 6 model buckets persist fresh today values after Cursor uninstall");

            var persistedCards = Preferences.Get<Dictionary<string, TokenTotals>>("CostStore.cardTotals.v1");
            Expect(persistedCards is not null && !persistedCards.ContainsKey(nameof(DisplayProvider.Cursor)),
                "stale Cursor key is pruned from cardTotals.v1 after uninstall");
        });
    }

    private static void TestCursorRealFailureIsolatesGrokWithoutFreezingOtherFamilies()
    {
        RunInIsolatedCostRoot("limen-stage3-cursor-isolation-", (localNow, safeToday) =>
        {
            var yesterday = localNow.AddDays(-1);
            var tsIso = safeToday.ToUniversalTime().ToString("O");
            var tsMs = safeToday.ToUnixTimeMilliseconds();

            WriteSampleTodayLogs(tsIso, tsMs);
            // Also write a Kimi native k3.1-pro record so Kimi bucket has non-zero today tokens
            var kimiNativeLog = Path.Combine(IslandPaths.KimiSessionsRoot, "proj", "session_2", "agents", "main", "wire.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(kimiNativeLog)!);
            File.WriteAllText(kimiNativeLog,
                $$$"""{"type":"usage.record","time":{{{tsMs}}},"model":"kimi-code/k3.1-pro","agentId":"a2","usageScope":"s2","usage":{"inputOther":2000,"output":1000,"inputCacheRead":500,"inputCacheCreation":0}}""" + "\n");

            var grokSentinel = new TokenTotals(yesterday, 77_777, 11_111, 88_888, 22_222);
            Preferences.Set(CostStore.ModelTotalsKey, new Dictionary<string, TokenTotals>
            {
                [nameof(DisplayProvider.Grok)] = grokSentinel,
                [nameof(DisplayProvider.Antigravity)] = new(yesterday, 1, 1, 1, 1),
                [nameof(DisplayProvider.Claude)] = new(yesterday, 1, 1, 1, 1),
                [nameof(DisplayProvider.Codex)] = new(yesterday, 1, 1, 1, 1),
                [nameof(DisplayProvider.Kimi)] = new(yesterday, 1, 1, 1, 1),
                [nameof(DisplayProvider.DeepSeek)] = new(yesterday, 1, 1, 1, 1),
            });
            Preferences.Forget();

            // Case A: Corrupt state.vscdb inside existing Cursor globalStorage directory -> SqliteException
            var cursorDb = IslandPaths.CursorStateDb;
            Directory.CreateDirectory(Path.GetDirectoryName(cursorDb)!);
            File.WriteAllText(cursorDb, "NOT A VALID SQLITE DATABASE");

            CostStore? storeCorrupt = null;
            AssertZeroUnobservedExceptions(() =>
            {
                storeCorrupt = new CostStore();
                storeCorrupt.RefreshAsync().GetAwaiter().GetResult();
            });

            Expect(storeCorrupt!.LastModelUpdated is not null, "real Cursor failure still advances LastModelUpdated for the 5 unaffected families");
            Expect(storeCorrupt.SummaryForModel(DisplayProvider.Antigravity).TodayTokens == 11_000, "Antigravity refreshes despite Cursor failure");
            Expect(storeCorrupt.SummaryForModel(DisplayProvider.Claude).TodayTokens == 17_000, "Claude refreshes despite Cursor failure");
            Expect(storeCorrupt.SummaryForModel(DisplayProvider.Codex).AsOf is { } codexAsOf && codexAsOf.Date == localNow.Date, "Codex refreshes despite Cursor failure");
            Expect(storeCorrupt.SummaryForModel(DisplayProvider.Kimi).TodayTokens == 3_500, "Kimi refreshes despite Cursor failure");
            Expect(storeCorrupt.SummaryForModel(DisplayProvider.DeepSeek).TodayTokens == 5_500, "DeepSeek refreshes despite Cursor failure");
            Expect(storeCorrupt.SummaryForModel(DisplayProvider.Grok).AsOf is null, "Grok live summary is skipped on Cursor failure");
            Expect(storeCorrupt.TotalsForModel(DisplayProvider.Grok) == grokSentinel, "Grok keeps previous good cached totals on Cursor failure");

            Preferences.Forget();
            var persistedA = Preferences.Get<Dictionary<string, TokenTotals>>(CostStore.ModelTotalsKey);
            Expect(persistedA is not null && persistedA.Count == 6, "all 6 buckets exist in persisted modelTotals.v1");
            Expect(persistedA![nameof(DisplayProvider.Antigravity)].Today == 11_000, "Antigravity persisted live value");
            Expect(persistedA[nameof(DisplayProvider.Claude)].Today == 17_000, "Claude persisted live value");
            Expect(persistedA[nameof(DisplayProvider.Codex)].AsOf.Date == localNow.Date, "Codex persisted live value");
            Expect(persistedA[nameof(DisplayProvider.Kimi)].Today == 3_500, "Kimi persisted live value");
            Expect(persistedA[nameof(DisplayProvider.DeepSeek)].Today == 5_500, "DeepSeek persisted live value");
            Expect(persistedA[nameof(DisplayProvider.Grok)] == grokSentinel, "Grok persisted sentinel is preserved untouched");

            // Case B: Storage directory still exists + prior non-zero Cursor totals + db file missing
            File.Delete(cursorDb);
            Preferences.Set("CostStore.cardTotals.v1", new Dictionary<string, TokenTotals>
            {
                [nameof(DisplayProvider.Cursor)] = new(yesterday, 5_000, 5_000, 10_000, 10_000),
            });
            Preferences.Forget();

            CostStore? storeDirWithMissingDb = null;
            AssertZeroUnobservedExceptions(() =>
            {
                storeDirWithMissingDb = new CostStore();
                storeDirWithMissingDb.RefreshAsync().GetAwaiter().GetResult();
            });

            Expect(storeDirWithMissingDb!.LastModelUpdated is not null, "dir-present missing-db still updates LastModelUpdated for 5 unaffected families");
            Expect(storeDirWithMissingDb.SummaryForModel(DisplayProvider.Grok).AsOf is null, "Grok is conservatively skipped when storage dir exists with prior non-zero Cursor history");
            Expect(storeDirWithMissingDb.TotalsForModel(DisplayProvider.Grok) == grokSentinel, "Grok retains sentinel totals when storage dir exists with prior non-zero Cursor history");
            Expect(storeDirWithMissingDb.SummaryForModel(DisplayProvider.Claude).TodayTokens == 17_000, "Claude still refreshes when Cursor db temporarily disappears");

            Preferences.Forget();
            var persistedCardsB = Preferences.Get<Dictionary<string, TokenTotals>>("CostStore.cardTotals.v1");
            Expect(persistedCardsB is not null && persistedCardsB.ContainsKey(nameof(DisplayProvider.Cursor)),
                "non-zero Cursor history is NOT pruned while Cursor storage directory still exists");
        });
    }

    private static void TestSingleInstanceMultiRoundCursorLifecycle()
    {
        RunInIsolatedCostRoot("limen-stage3-multiround-cursor-", (localNow, safeToday) =>
        {
            var tsIso = safeToday.ToUniversalTime().ToString("O");
            var tsMs = safeToday.ToUnixTimeMilliseconds();
            WriteSampleTodayLogs(tsIso, tsMs);

            // Round 1: real non-zero Cursor SQLite ledger alongside AGY + Kimi logs
            var cursorDb = IslandPaths.CursorStateDb;
            var cursorStorageDir = Path.GetDirectoryName(cursorDb)!;
            Directory.CreateDirectory(cursorStorageDir);
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = cursorDb,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE cursorDiskKV (key TEXT PRIMARY KEY, value TEXT); "
                    + "INSERT INTO cursorDiskKV (key, value) VALUES ('bubbleId:1', $val);";
                cmd.Parameters.AddWithValue("$val",
                    $$$"""{"createdAt":{{{tsMs}}},"tokenCount":{"inputTokens":6000,"outputTokens":2000}}""");
                cmd.ExecuteNonQuery();
            }

            var store = new CostStore();
            AssertZeroUnobservedExceptions(() => store.RefreshAsync().GetAwaiter().GetResult());

            Expect(store.Summary(DisplayProvider.Cursor).TodayTokens == 8_000,
                $"Round 1 reads real Cursor SQLite ledger (got {store.Summary(DisplayProvider.Cursor).TodayTokens})");
            Expect(store.SummaryForModel(DisplayProvider.Grok).TodayTokens == 8_000,
                $"Round 1 folds real Cursor tokens into Grok model bucket (got {store.SummaryForModel(DisplayProvider.Grok).TodayTokens})");
            Expect(store.SummaryForModel(DisplayProvider.Claude).TodayTokens == 17_000, "Round 1 commits Claude");
            Expect(store.LastModelUpdated is not null, "Round 1 advances LastModelUpdated");

            // Round 2 (same CostStore instance): corrupt Cursor db + add new Claude tokens ->
            // in-memory SummaryForModel(Grok) and persisted Grok stay at 8_000 while other 5 families update live.
            File.WriteAllText(cursorDb, "CORRUPTED SQLITE BYTES");
            var agyLog = Path.Combine(IslandPaths.Home, ".gemini", "antigravity", "brain", "conv-stage3", ".system_generated", "logs", "transcript_full.jsonl");
            File.AppendAllText(agyLog,
                $$$"""{"step_index":3,"source":"MODEL","type":"PLANNER_RESPONSE","created_at":"{{{tsIso}}}","model":"claude-opus-5-5","input_tokens":1000,"cache_read_tokens":0,"output_tokens":500}""" + "\n");

            AssertZeroUnobservedExceptions(() => store.RefreshAsync().GetAwaiter().GetResult());

            Expect(store.SummaryForModel(DisplayProvider.Grok).TodayTokens == 8_000
                && store.SummaryForModel(DisplayProvider.Grok).AsOf is not null,
                $"Round 2 preserves in-memory Grok summary (got {store.SummaryForModel(DisplayProvider.Grok).TodayTokens})");
            Expect(store.SummaryForModel(DisplayProvider.Claude).TodayTokens == 18_500,
                $"Round 2 updates Claude live despite Cursor corruption (got {store.SummaryForModel(DisplayProvider.Claude).TodayTokens})");

            Preferences.Forget();
            var persistedR2 = Preferences.Get<Dictionary<string, TokenTotals>>(CostStore.ModelTotalsKey);
            Expect(persistedR2 is not null
                && persistedR2[nameof(DisplayProvider.Grok)].Today == 8_000
                && persistedR2[nameof(DisplayProvider.Claude)].Today == 18_500,
                "Round 2 persists updated Claude while keeping Grok intact");

            // Round 3 (same CostStore instance): uninstall Cursor by deleting globalStorage directory ->
            // self-heals all 6 buckets (including Grok), clears in-memory Cursor summary, and prunes cardTotals.v1["Cursor"].
            Directory.Delete(cursorStorageDir, recursive: true);
            AssertZeroUnobservedExceptions(() => store.RefreshAsync().GetAwaiter().GetResult());

            Expect(store.Summary(DisplayProvider.Cursor).AsOf is null,
                "Round 3 clears in-memory Cursor summary after uninstall");
            Expect(store.SummaryForModel(DisplayProvider.Grok).TodayTokens == 0
                && store.SummaryForModel(DisplayProvider.Grok).AsOf is { } grokAsOf && grokAsOf.Date == localNow.Date,
                "Round 3 refreshes Grok cleanly after Cursor uninstall");
            Expect(store.SummaryForModel(DisplayProvider.Claude).TodayTokens == 18_500,
                "Round 3 keeps Claude live totals");

            Preferences.Forget();
            var persistedR3Models = Preferences.Get<Dictionary<string, TokenTotals>>(CostStore.ModelTotalsKey);
            var persistedR3Cards = Preferences.Get<Dictionary<string, TokenTotals>>("CostStore.cardTotals.v1");
            Expect(persistedR3Models is not null && persistedR3Models[nameof(DisplayProvider.Grok)].Today == 0,
                "Round 3 persists refreshed Grok after uninstall");
            Expect(persistedR3Cards is not null && !persistedR3Cards.ContainsKey(nameof(DisplayProvider.Cursor)),
                "Round 3 prunes stale Cursor key from CostStore.cardTotals.v1 after same-process uninstall");
        });
    }

    private static void TestFirstRunUpgradePartialCommitPreservesLegacyGrokFallback()
    {
        // Branch 1: First-run upgrade (legacy cardTotals.v1 only, no modelTotals.v1) + corrupt Cursor db
        // -> other 5 families refresh live AND Grok preserves Sum(oldGrok, oldCursor) in memory & persisted modelTotals.v1.
        RunInIsolatedCostRoot("limen-stage3-upgrade-partial-grok-", (localNow, safeToday) =>
        {
            var yesterday = localNow.AddDays(-1);
            var older = localNow.AddDays(-2);
            var tsIso = safeToday.ToUniversalTime().ToString("O");
            var tsMs = safeToday.ToUnixTimeMilliseconds();
            WriteSampleTodayLogs(tsIso, tsMs);

            var oldGrok = new TokenTotals(yesterday, 12_000, 4_000, 30_000, 10_000);
            var oldCursor = new TokenTotals(older, 20_000, 8_000, 50_000, 15_000);
            var expectedGrokFallback = TokenTotals.Sum(oldGrok, oldCursor)!;

            Preferences.Set("CostStore.cardTotals.v1", new Dictionary<string, TokenTotals>
            {
                [nameof(DisplayProvider.Grok)] = oldGrok,
                [nameof(DisplayProvider.Cursor)] = oldCursor,
                [nameof(DisplayProvider.Claude)] = new(yesterday, 1_000, 500, 2_000, 1_000),
            });
            Preferences.Remove(CostStore.ModelTotalsKey);
            Preferences.Forget();

            var cursorDb = IslandPaths.CursorStateDb;
            Directory.CreateDirectory(Path.GetDirectoryName(cursorDb)!);
            File.WriteAllText(cursorDb, "CORRUPT CURSOR DB ON FIRST UPGRADE");

            var store = new CostStore();
            Expect(store.TotalsForModel(DisplayProvider.Grok) == expectedGrokFallback,
                "pre-scan upgrade cold start folds legacy Grok+Cursor");

            AssertZeroUnobservedExceptions(() => store.RefreshAsync().GetAwaiter().GetResult());

            Expect(store.SummaryForModel(DisplayProvider.Claude).TodayTokens == 17_000,
                "first-run upgrade with corrupt Cursor still refreshes Claude live");
            Expect(store.SummaryForModel(DisplayProvider.Antigravity).TodayTokens == 11_000,
                "first-run upgrade with corrupt Cursor still refreshes Antigravity live");
            Expect(store.SummaryForModel(DisplayProvider.DeepSeek).TodayTokens == 5_500,
                "first-run upgrade with corrupt Cursor still refreshes DeepSeek live");
            Expect(store.TotalsForModel(DisplayProvider.Grok) == expectedGrokFallback,
                $"first-run upgrade partial commit keeps legacy Sum(Grok, Cursor) instead of dropping to null (got {store.TotalsForModel(DisplayProvider.Grok)})");

            Preferences.Forget();
            var persisted = Preferences.Get<Dictionary<string, TokenTotals>>(CostStore.ModelTotalsKey);
            Expect(persisted is not null && persisted.Count == 6
                && persisted.TryGetValue(nameof(DisplayProvider.Grok), out var persistedGrok)
                && persistedGrok == expectedGrokFallback
                && persisted[nameof(DisplayProvider.Claude)].Today == 17_000,
                "first-run upgrade seeds legacy Sum(Grok, Cursor) into modelTotals.v1 alongside the 5 fresh families");

            // Restarting after partial commit still shows legacy Grok fallback, never null
            var restarted = new CostStore();
            Expect(restarted.TotalsForModel(DisplayProvider.Grok) == expectedGrokFallback,
                "restarted CostStore keeps seeded legacy Grok fallback until Cursor recovers");
        });

        // Branch 2: Fresh install (no cardTotals.v1, no modelTotals.v1) + corrupt Cursor db
        // -> other 5 families refresh live AND Grok stays honestly null (not fabricated as 0 from Grok CLI).
        RunInIsolatedCostRoot("limen-stage3-fresh-corrupt-cursor-", (_, safeToday) =>
        {
            var tsIso = safeToday.ToUniversalTime().ToString("O");
            var tsMs = safeToday.ToUnixTimeMilliseconds();
            WriteSampleTodayLogs(tsIso, tsMs);

            var cursorDb = IslandPaths.CursorStateDb;
            Directory.CreateDirectory(Path.GetDirectoryName(cursorDb)!);
            File.WriteAllText(cursorDb, "CORRUPT CURSOR DB ON FRESH INSTALL");

            var store = new CostStore();
            AssertZeroUnobservedExceptions(() => store.RefreshAsync().GetAwaiter().GetResult());

            Expect(store.SummaryForModel(DisplayProvider.Claude).TodayTokens == 17_000,
                "fresh install with corrupt Cursor still refreshes Claude live");
            Expect(store.TotalsForModel(DisplayProvider.Grok) is null,
                "fresh install with corrupt Cursor keeps TotalsForModel(Grok) honestly null");

            Preferences.Forget();
            var persisted = Preferences.Get<Dictionary<string, TokenTotals>>(CostStore.ModelTotalsKey);
            Expect(persisted is not null && !persisted.ContainsKey(nameof(DisplayProvider.Grok))
                && persisted.Count == 5
                && persisted[nameof(DisplayProvider.Claude)].Today == 17_000,
                "fresh install persists only the 5 clean families without fabricating Grok");
        });
    }

    private static void WriteSampleTodayLogs(string tsIso, long tsMs)
    {
        var agyLog = Path.Combine(IslandPaths.Home, ".gemini", "antigravity", "brain", "conv-stage3", ".system_generated", "logs", "transcript_full.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(agyLog)!);
        File.WriteAllText(agyLog,
            $$$"""{"step_index":1,"source":"MODEL","type":"PLANNER_RESPONSE","created_at":"{{{tsIso}}}","model":"gemini-4-neon","input_tokens":4000,"cache_read_tokens":6000,"output_tokens":1000}""" + "\n"
            + $$$"""{"step_index":2,"source":"MODEL","type":"PLANNER_RESPONSE","created_at":"{{{tsIso}}}","model":"claude-opus-5-5","input_tokens":5000,"cache_read_tokens":10000,"output_tokens":2000}""" + "\n");

        var kimiLog = Path.Combine(IslandPaths.KimiSessionsRoot, "proj", "session_1", "agents", "main", "wire.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(kimiLog)!);
        File.WriteAllText(kimiLog,
            $$$"""{"type":"usage.record","time":{{{tsMs}}},"model":"deepseek/deepseek-flash","agentId":"a1","usageScope":"s1","usage":{"inputOther":3000,"output":500,"inputCacheRead":2000,"inputCacheCreation":0}}""" + "\n");
    }

    private static void RunInIsolatedCostRoot(string prefix, Action<DateTimeOffset, DateTimeOffset> body)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        var tempRoot = Path.Combine(tempDir, "world");
        var tempSettings = Path.Combine(tempDir, "settings.json");
        var prevRoot = IslandPaths.RootOverride;
        var prevCacheDir = IslandPaths.CacheDirOverride;
        var prevPrefs = Preferences.FileOverride;
        try
        {
            Directory.CreateDirectory(tempRoot);
            IslandPaths.RootOverride = tempRoot;
            IslandPaths.CacheDirOverride = Path.Combine(tempDir, "cache");
            Preferences.FileOverride = tempSettings;
            Preferences.Forget();

            var localNow = DateTimeOffset.Now;
            var safeToday = new DateTimeOffset(localNow.Date, localNow.Offset).AddSeconds(1);
            if (safeToday > localNow) safeToday = localNow;
            body(localNow, safeToday);
        }
        finally
        {
            IslandPaths.RootOverride = prevRoot;
            IslandPaths.CacheDirOverride = prevCacheDir;
            Preferences.FileOverride = prevPrefs;
            Preferences.Forget();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void AssertZeroUnobservedExceptions(Action run)
    {
        var unobserved = new List<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> onUnobserved = (_, args) =>
        {
            lock (unobserved) unobserved.Add(args.Exception);
            args.SetObserved();
        };
        TaskScheduler.UnobservedTaskException += onUnobserved;
        try
        {
            run();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= onUnobserved;
        }
        Expect(unobserved.Count == 0,
            $"CostStore.Refresh raises zero UnobservedTaskException (got {unobserved.Count})");
    }

    private static void TestColdStartFallbackAndMixedCrossDayAsOf()
    {
        var now = new DateTimeOffset(2026, 12, 15, 14, 0, 0, TimeSpan.FromHours(8));
        var yesterday = now.AddDays(-1);

        var legacyHostTotals = new Dictionary<string, TokenTotals>
        {
            [DisplayProvider.Claude.ToString()] = new(now, 10_000, 4_000, 50_000, 20_000),
            [DisplayProvider.Grok.ToString()] = new(now, 15_000, 6_000, 30_000, 12_000),
            [DisplayProvider.Cursor.ToString()] = new(now, 25_000, 10_000, 40_000, 16_000),
        };
        var emptyModelTotals = new Dictionary<string, TokenTotals>();

        // 1. First-run upgrade (no modelTotals.v1 yet, legacy cardTotals.v1 present):
        //    falls back read-only to legacy host totals, folding Cursor into Grok exactly once.
        var fallbackClaude = CostStore.ResolveTotalsForModel(
            DisplayProvider.Claude, ProviderCostSummary.Empty, emptyModelTotals, legacyHostTotals);
        var fallbackGrok = CostStore.ResolveTotalsForModel(
            DisplayProvider.Grok, ProviderCostSummary.Empty, emptyModelTotals, legacyHostTotals);
        Expect(fallbackClaude is { Today: 10_000, Month: 50_000 }, "cold-start fallback reads Claude from legacy cardTotals.v1");
        Expect(fallbackGrok is { Today: 40_000, TodayBillable: 16_000, Month: 70_000, MonthBillable: 28_000 },
            $"cold-start fallback folds Cursor into Grok once (got Today={fallbackGrok?.Today}, Month={fallbackGrok?.Month})");
        var fallbackTotal = CostStore.SumDistinctTotals(
            CostStore.ModelFamilies.Select(f =>
                CostStore.ResolveTotalsForModel(f, ProviderCostSummary.Empty, emptyModelTotals, legacyHostTotals)));
        Expect(fallbackTotal is { Today: 50_000, Month: 120_000 },
            $"cold-start fallback 6-bucket sum equals 7-host sum with zero Cursor double-count (got Today={fallbackTotal?.Today})");

        // 2. When modelTotals.v1 already exists, modelTotals.v1 wins over legacy cardTotals.v1.
        var savedModelTotals = new Dictionary<string, TokenTotals>
        {
            [DisplayProvider.Claude.ToString()] = new(now, 88_000, 33_000, 188_000, 77_000),
            [DisplayProvider.Grok.ToString()] = new(now, 12_000, 5_000, 22_000, 9_000),
        };
        var modelClaude = CostStore.ResolveTotalsForModel(
            DisplayProvider.Claude, ProviderCostSummary.Empty, savedModelTotals, legacyHostTotals);
        var modelGrok = CostStore.ResolveTotalsForModel(
            DisplayProvider.Grok, ProviderCostSummary.Empty, savedModelTotals, legacyHostTotals);
        Expect(modelClaude is { Today: 88_000, Month: 188_000 }, "modelTotals.v1 takes precedence over legacy cardTotals.v1");
        Expect(modelGrok is { Today: 12_000, Month: 22_000 }, "modelTotals.v1 does not re-add legacy Cursor");

        // 3. Mixed cross-day AsOf across the 6 mutually exclusive buckets passed directly to StatusTaskRows.Total:
        //    one stale yesterday bucket MUST NOT turn the whole panel's Today into "—".
        var perBucket = new TokenTotals?[]
        {
            new(yesterday, Today: 99_000, TodayBillable: 50_000, Month: 200_000, MonthBillable: 90_000), // yesterday, same month
            new(now, Today: 18_000, TodayBillable: 7_000, Month: 40_000, MonthBillable: 15_000),        // today, same month
            null,
            null,
            null,
            null,
        };
        var mixedAll = StatusTaskRows.Total(perBucket, TokenCountMode.All, now);
        Expect(mixedAll.TodayNumber == Formatting.CompactTokens(18_000),
            $"mixed cross-day AsOf keeps today's fresh bucket instead of '—' (got '{mixedAll.TodayNumber}')");
        Expect(mixedAll.MonthNumber == Formatting.CompactTokens(240_000),
            $"mixed cross-day AsOf sums both same-month buckets (got '{mixedAll.MonthNumber}')");
    }

    private static void TestSanitizePreservesCrossHostModelTokens()
    {
        var now = DateTimeOffset.Now;
        var agy3p = new StatusQuotaSource(
            QuotaPoolIds.AgyThirdParty, "AGY 3P", IsNativeDirect: false,
            new[] { new StatusQuotaWindow("5h", "65%", 0.35) { Ratio = 0.65 } }, Stale: false);
        var nativeStale = new StatusQuotaSource(
            QuotaPoolIds.Claude, "Claude", IsNativeDirect: true,
            new[] { new StatusQuotaWindow("5h", "syncing", null) }, Stale: true, Plan: "MAX");

        var realModelTokens = StatusCards.TokensFrom(
            new TokenTotals(now, Today: 125_000, TodayBillable: 35_000, Month: 480_000, MonthBillable: 120_000),
            TokenCountMode.All,
            now);

        var card = new StatusCard(
            DisplayProvider.Claude, "Claude", "Working", null, StatusCards.Tasks(1),
            Array.Empty<StatusMeter>(),
            realModelTokens,
            new[] { new StatusPhrase("Sign in required", Array.Empty<string>()) })
        {
            Plan = "MAX",
            Quota = StatusQuota.FromSources(new[] { nativeStale, agy3p }),
            Warnings = new[] { "Sign in to Claude Code" },
        };

        // Uninstalled native Claude with real cross-host model Tokens (e.g. AGY ran claude-opus-5-5):
        // MUST preserve Tokens and AGY 3P pool while suppressing native warnings, note, and plan.
        var sanitized = RoutedActivity.SanitizeCardForRouting(card, PetRoutingMode.ByModel, nativeDetected: false);
        Expect(sanitized.Tokens == realModelTokens, "SanitizeCardForRouting preserves non-zero cross-host model Tokens for uninstalled native host");
        Expect(sanitized.Warnings.Count == 0 && sanitized.Note.Count == 0 && sanitized.Plan is null,
            "SanitizeCardForRouting still strips native warnings, note, and plan");
        Expect(sanitized.Quota is { Sources.Count: 1 } && sanitized.Quota.Sources[0].PoolId == QuotaPoolIds.AgyThirdParty,
            "SanitizeCardForRouting preserves valid cross-host AGY 3P quota pool");

        // All-zero model totals on uninstalled host still suppress empty token line
        var zeroTokens = StatusCards.TokensFrom(
            new TokenTotals(now, Today: 0, TodayBillable: 0, Month: 0, MonthBillable: 0),
            TokenCountMode.All,
            now);
        var sanitizedZero = RoutedActivity.SanitizeCardForRouting(card with { Tokens = zeroTokens }, PetRoutingMode.ByModel, nativeDetected: false);
        Expect(sanitizedZero.Tokens is null, "uninstalled host with zero model tokens keeps token row suppressed");
    }

    private static void TestModelTotalsAndLegacyPetRoutingPersistence()
    {
        var stamp = new DateTimeOffset(2026, 12, 15, 8, 0, 0, TimeSpan.Zero);
        var payload = new Dictionary<string, TokenTotals>
        {
            [DisplayProvider.Claude.ToString()] = new(stamp, 12_345, 4_567, 98_765, 32_100),
            [DisplayProvider.Antigravity.ToString()] = new(stamp, 54_321, 10_000, 200_000, 45_000),
            [DisplayProvider.Grok.ToString()] = new(stamp, 47_000, 36_000, 47_000, 36_000),
        };

        var prevModelTotals = Preferences.Get<Dictionary<string, TokenTotals>>(CostStore.ModelTotalsKey);
        var prevRouting = Preferences.Get<string?>(PetRouting.PreferenceKey);
        try
        {
            // 1. NativeAOT-safe source-generated JSON round-trip for CostStore.modelTotals.v1
            Preferences.Set(CostStore.ModelTotalsKey, payload);
            Preferences.Forget();
            var reloaded = Preferences.Get<Dictionary<string, TokenTotals>>(CostStore.ModelTotalsKey);
            Expect(reloaded is not null && reloaded.Count == 3, "CostStore.modelTotals.v1 reloads all 3 buckets");
            Expect(reloaded![DisplayProvider.Claude.ToString()] == payload[DisplayProvider.Claude.ToString()], "Claude model totals round-trip exactly");
            Expect(reloaded[DisplayProvider.Antigravity.ToString()] == payload[DisplayProvider.Antigravity.ToString()], "Antigravity model totals round-trip exactly");
            Expect(reloaded[DisplayProvider.Grok.ToString()] == payload[DisplayProvider.Grok.ToString()], "Grok model totals round-trip exactly");

            // 2. Legacy settings.json "PetRoutingMode" key silently deserializes without throwing
            Preferences.Set(PetRouting.PreferenceKey, "host");
            Preferences.Forget();
            Expect(DrawerStore.Shared.PetRoutingMode == PetRoutingMode.ByHost, "legacy PetRoutingMode='host' reads without error");

            Preferences.Set(PetRouting.PreferenceKey, "model");
            Preferences.Forget();
            Expect(DrawerStore.Shared.PetRoutingMode == PetRoutingMode.ByModel, "legacy PetRoutingMode='model' reads without error");

            Preferences.Set(PetRouting.PreferenceKey, "unknown-future-value");
            Preferences.Forget();
            Expect(DrawerStore.Shared.PetRoutingMode == PetRoutingMode.ByModel, "unknown PetRoutingMode falls back cleanly to ByModel");
        }
        finally
        {
            if (prevModelTotals is null) Preferences.Remove(CostStore.ModelTotalsKey);
            else Preferences.Set(CostStore.ModelTotalsKey, prevModelTotals);
            if (prevRouting is null) Preferences.Remove(PetRouting.PreferenceKey);
            else Preferences.Set(PetRouting.PreferenceKey, prevRouting);
            Preferences.Forget();
        }
    }

    private static void TestStage3BilingualL10n()
    {
        var keys = new[]
        {
            "Models",
            "Sources",
            "Busiest model",
            "Linked quota pools",
            "Manage in Sources",
            "Available via other hosts",
            "See its quota on the Sources page",
            "Not detected — run grok once",
            "Sign in with the grok CLI",
            "Show in the drawer and its menus",
        };
        const string noConvFormatKey = "{0} has no conversations to count yet.";

        var saved = L10n.Current;
        try
        {
            L10n.Current = L10n.Language.English;
            foreach (var key in keys)
            {
                var text = L10n.Tr(key);
                Expect(!string.IsNullOrWhiteSpace(text), $"English key '{key}' is non-empty");
                Expect(!text.Contains("{0}", StringComparison.Ordinal), $"English key '{key}' has no unreplaced placeholder");
            }
            var enEmpty = L10n.TrFormat(noConvFormatKey, "Gemini");
            Expect(enEmpty == "Gemini has no conversations to count yet.", $"English parameterized empty-log copy (got '{enEmpty}')");
            Expect(!enEmpty.Contains("{0}", StringComparison.Ordinal), "English formatted copy has no unreplaced placeholder");

            L10n.Current = L10n.Language.SimplifiedChinese;
            Expect(L10n.Tr("Models") == "模型", "zh Models");
            Expect(L10n.Tr("Sources") == "来源", "zh Sources");
            Expect(L10n.Tr("Busiest model") == "最忙的模型", "zh Busiest model");
            foreach (var key in keys)
            {
                var text = L10n.Tr(key);
                Expect(!string.IsNullOrWhiteSpace(text), $"Chinese key '{key}' is non-empty");
                Expect(text != key, $"Chinese key '{key}' is translated (not falling back to English)");
                Expect(!text.Contains("{0}", StringComparison.Ordinal), $"Chinese key '{key}' has no unreplaced placeholder");
            }
            var zhEmpty = L10n.TrFormat(noConvFormatKey, "Gemini");
            Expect(zhEmpty == "Gemini 还没有可统计的对话。", $"Chinese parameterized empty-log copy (got '{zhEmpty}')");
            Expect(!zhEmpty.Contains("{0}", StringComparison.Ordinal), "Chinese formatted copy has no unreplaced placeholder");
        }
        finally
        {
            L10n.Current = saved;
        }
    }
}
