using System.Text.Json;
using AgentIsland.Bridge;
using AgentIsland.Core;
using AgentIsland.Cost;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.Usage;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// Phase B1 macOS Bridge 契约隔离单测：
/// 严格在临时目录内通过 RootOverride / CacheDirOverride / Preferences.FileOverride 隔离，
/// 测完完整恢复并调用 AppModel.ResetForTests / SettingsApi.ResetForTests，
/// 0 改动真实 settings.json，0 拉起外部 CLI。
public static class PhaseB1BridgeContractTests
{
    public static void RunAll()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("setDrawer.shown toggles model visibility without touching host probes", TestSetDrawerModelVisibilityDecoupled),
            ("frame exposes 6 model families, ModelDisplayName, deduplicated trayTooltip (zero 3P) and SpeechRoutingGuard", TestFrameModelFirstAndTrayTooltip),
            ("card outputs structured taskRows, multi-source quotaSources (zero 3P), warnings, away, pinnedQuota and totalTokens", TestCardStructuredContract),
            ("settings splits into 6 models and 7 sources with host capabilities", TestSettingsSplitModelsAndSources),
            ("usage uses SummaryForModel/LastModelUpdated, cold-start cachedOnly never fabricates $0.00, stale and zero-history explicit", TestUsageModelBucketsAndColdStart),
            ("diagnose reports antigravity status safely without spawning external processes", TestDiagnoseAntigravityField),
            ("DrawerStore one-time idempotent migration moves legacy shown/hidden into modelPinned/modelHidden", TestDrawerStoreIdempotentMigration),
            ("L10n tr covers all Phase B1 keys and retains legacy Shown agents key", TestPhaseB1LocalizationKeys),
        };
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"PASS {name}");
        }
        Console.WriteLine("PhaseB1BridgeContractTests GREEN");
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
        var prevLang = L10n.Current;

        try
        {
            Directory.CreateDirectory(tempRoot);
            IslandPaths.RootOverride = tempRoot;
            IslandPaths.CacheDirOverride = tempCache;
            Preferences.FileOverride = tempSettings;
            GrokBot.InstalledOverride = false;
            L10n.Current = L10n.Language.English;
            Preferences.Forget();
            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
            ProviderVisibilityStore.Shared.RedetectGuests();
            AppModel.ResetForTests();
            SettingsApi.ResetForTests();

            body(tempRoot);
        }
        finally
        {
            AppModel.ResetForTests();
            SettingsApi.ResetForTests();
            L10n.Current = prevLang;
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

    private static JsonDocument Call(string requestJson) => JsonDocument.Parse(BridgeApi.Handle(requestJson));

    private static void TestSetDrawerModelVisibilityDecoupled()
    {
        RunIsolated("limen-b1-drawer-shown-", _ =>
        {
            var agyDir = Path.Combine(IslandPaths.Home, ".gemini", "antigravity");
            Directory.CreateDirectory(agyDir);
            ProviderVisibilityStore.Shared.RedetectGuests();
            Expect(ProviderVisibilityStore.Shared.IsDetected(DisplayProvider.Antigravity), "Antigravity detected in temp root");
            Expect(ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Antigravity), "Antigravity host starts shown");

            var visibilityEvents = 0;
            void OnVisChanged(object? _, System.ComponentModel.PropertyChangedEventArgs __) => visibilityEvents++;
            ProviderVisibilityStore.Shared.PropertyChanged += OnVisChanged;

            try
            {
                using var reply = Call("""{"method":"setDrawer","shown":{"id":"antigravity","on":false}}""");
                Expect(reply.RootElement.GetProperty("ok").GetBoolean(), "setDrawer returned ok");

                Expect(DrawerStore.Shared.IsModelHidden(DisplayProvider.Antigravity), "Gemini marked hidden in DrawerStore model visibility");
                Expect(ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Antigravity),
                    "hiding Gemini pet via setDrawer.shown MUST keep Antigravity host probe enabled");
                Expect(visibilityEvents == 0,
                    $"setDrawer.shown MUST NOT fire ProviderVisibilityStore.PropertyChanged (got {visibilityEvents})");
            }
            finally
            {
                ProviderVisibilityStore.Shared.PropertyChanged -= OnVisChanged;
            }
        });
    }

    private static void TestFrameModelFirstAndTrayTooltip()
    {
        RunIsolated("limen-b1-frame-", _ =>
        {
            var agyDir = Path.Combine(IslandPaths.Home, ".gemini", "antigravity");
            Directory.CreateDirectory(agyDir);
            ProviderVisibilityStore.Shared.RedetectGuests();

            var now = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
            var agySnap = new AntigravityQuotaSnapshot(
                GeminiFiveHour: new AntigravityQuotaBucket(0.20, now.AddHours(3)),
                GeminiWeekly: new AntigravityQuotaBucket(0.10, now.AddDays(5)),
                ThirdPartyFiveHour: new AntigravityQuotaBucket(0.35, now.AddHours(4)),
                ThirdPartyWeekly: new AntigravityQuotaBucket(0.45, now.AddDays(6)));

            AppModel.ClockOverride = () => now;
            AppModel.PresenceOverride = () => new Dictionary<TriggerTool, AgentPresence>
            {
                [TriggerTool.Antigravity] = AgentPresence.Open,
                [TriggerTool.Claude] = AgentPresence.Closed,
                [TriggerTool.Codex] = AgentPresence.Closed,
            };
            AppModel.SessionsOverride = () => new[]
            {
                new ScannedSession(
                    Tool: TriggerTool.Antigravity,
                    SessionId: "agy-claude-1",
                    Cwd: "/tmp/proj",
                    Label: "Cross-host Claude work",
                    Modified: now.AddSeconds(-5),
                    Status: ActivityState.Working,
                    TranscriptPath: null,
                    TurnKey: "t1",
                    LaunchTarget: default)
                {
                    Model = "claude-opus-5-5",
                },
            };
            AppModel.QuotaInputOverride = () => new QuotaPoolInput(
                ProviderVisibilityStore.Shared.IsShown,
                p => ProviderVisibilityStore.Shared.IsDetected(p.Character()),
                AppUsage.Empty, null,
                AppUsage.Empty, null,
                null, null, null, null,
                agySnap, null, now.AddMinutes(-1),
                ShowsRemaining: true,
                now,
                TimeSpan.FromMinutes(15));
            AppModel.HasScannedOverride = () => true;

            // Enqueue duplicate cross-host speech event with same Key: only one bot may claim it.
            var evt = new SessionEvent(TriggerTool.Antigravity, "s-dup", "Dup session", SessionEventKind.Done, "dup-key-1", now)
            {
                Model = "claude-opus-5-5",
            };
            AppModel.EnqueueEventsForTests(new[] { evt, evt });

            using var frameDoc = Call("""{"method":"frame","now":12.0,"shown":true,"cardOpen":false}""");
            var root = frameDoc.RootElement;
            var bots = root.GetProperty("bots").EnumerateArray().ToList();
            Expect(bots.Count == 6, $"frame must expose exactly 6 model families (got {bots.Count})");
            Expect(bots.All(b => b.GetProperty("id").GetString() != "cursor"), "no ghost cursor bot in frame.bots");

            var namesById = bots.ToDictionary(b => b.GetProperty("id").GetString()!, b => b.GetProperty("name").GetString()!);
            Expect(namesById["antigravity"] == "Gemini", $"antigravity ModelDisplayName should be Gemini (got {namesById["antigravity"]})");
            Expect(namesById["codex"] == "GPT", $"codex ModelDisplayName should be GPT (got {namesById["codex"]})");
            Expect(namesById["claude"] == "Claude", "claude ModelDisplayName should be Claude");

            var tooltip = root.GetProperty("trayTooltip").GetString() ?? "";
            Expect(tooltip.Contains("Limen", StringComparison.Ordinal), $"trayTooltip starts with Limen: {tooltip}");
            Expect(tooltip.Contains("AGY Gemini", StringComparison.Ordinal), $"trayTooltip contains AGY Gemini: {tooltip}");
            Expect(tooltip.Contains("AGY Claude/GPT", StringComparison.Ordinal), $"trayTooltip contains AGY Claude/GPT: {tooltip}");
            Expect(!tooltip.Contains("3P", StringComparison.OrdinalIgnoreCase), $"trayTooltip must never contain 3P/3p: {tooltip}");
            // Verify AGY Claude/GPT appears at most once even though both Claude and GPT share the pool
            var firstIdx = tooltip.IndexOf("AGY Claude/GPT", StringComparison.Ordinal);
            var lastIdx = tooltip.LastIndexOf("AGY Claude/GPT", StringComparison.Ordinal);
            Expect(firstIdx >= 0 && firstIdx == lastIdx, $"AGY Claude/GPT pool must be deduplicated in trayTooltip: {tooltip}");

            var speakers = bots.Count(b => b.TryGetProperty("speech", out JsonElement _));
            Expect(speakers <= 1, $"SpeechRoutingGuard must prevent duplicate cross-character speech (got {speakers})");
        });
    }

    private static void TestCardStructuredContract()
    {
        RunIsolated("limen-b1-card-", _ =>
        {
            var agyDir = Path.Combine(IslandPaths.Home, ".gemini", "antigravity");
            Directory.CreateDirectory(agyDir);
            ProviderVisibilityStore.Shared.RedetectGuests();
            DrawerStore.Shared.SetModelShown(DisplayProvider.DeepSeek, shown: true); // pinned uninstalled model -> Plan A dormant sleep

            var now = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
            var agySnap = new AntigravityQuotaSnapshot(
                GeminiFiveHour: new AntigravityQuotaBucket(0.15, now.AddHours(4)),
                GeminiWeekly: new AntigravityQuotaBucket(0.25, now.AddDays(5)),
                ThirdPartyFiveHour: new AntigravityQuotaBucket(0.30, now.AddHours(3)),
                ThirdPartyWeekly: new AntigravityQuotaBucket(0.40, now.AddDays(4)));

            var child = new TaskNode("sub-1", "Inspect bridge", TaskNodeKind.Subagent, TaskNodeState.Running, now.AddMinutes(-1))
            {
                AgentType = "Explore",
                UpdatedAt = now,
            };
            AppModel.ClockOverride = () => now;
            AppModel.HasScannedOverride = () => true;
            AppModel.PresenceOverride = () => new Dictionary<TriggerTool, AgentPresence>
            {
                [TriggerTool.Antigravity] = AgentPresence.Open,
                [TriggerTool.Claude] = AgentPresence.Closed,
                [TriggerTool.DeepSeek] = AgentPresence.Closed,
            };
            var agyClaudeSession = new ScannedSession(
                Tool: TriggerTool.Antigravity,
                SessionId: "s-agy-claude",
                Cwd: "/tmp/limen",
                Label: "Phase B1 Mac bridge",
                Modified: now.AddSeconds(-3),
                Status: ActivityState.Working,
                TranscriptPath: null,
                TurnKey: "t1",
                LaunchTarget: default)
            {
                Model = "claude-opus-5-5",
                Children = new[] { child },
            };
            AppModel.SessionsOverride = () => new[] { agyClaudeSession };
            AppModel.MetricsOverride = () => new Dictionary<string, SessionMetrics>(StringComparer.Ordinal)
            {
                [agyClaudeSession.Id] = new SessionMetrics(CachePercent: 91, Speed: 48.2, Requests: 4, LastOutputAt: now.AddSeconds(-2), SpeedAveraged: true),
            };
            AppModel.QuotaInputOverride = () => new QuotaPoolInput(
                ProviderVisibilityStore.Shared.IsShown,
                p => ProviderVisibilityStore.Shared.IsDetected(p.Character()),
                AppUsage.Empty, null,
                AppUsage.Empty, null,
                null, null, null, null,
                agySnap, null, now.AddMinutes(-1),
                ShowsRemaining: true,
                now,
                TimeSpan.FromMinutes(15));
            AppModel.WarningsOverride = p => p == DisplayProvider.Antigravity ? new[] { "Sample AGY warning" } : Array.Empty<string>();

            // Poll once so bots compute Phase/Rest
            using (Call("""{"method":"frame","now":10.0,"shown":true}""")) { }

            // 1. Single Claude card (cross-host via Antigravity)
            using var claudeDoc = Call("""{"method":"card","id":"claude"}""");
            var claudeCard = claudeDoc.RootElement.GetProperty("cards")[0];
            Expect(claudeCard.GetProperty("name").GetString() == "Claude", "single card name is ModelDisplayName");
            var taskRows = claudeCard.GetProperty("taskRows").EnumerateArray().ToList();
            Expect(taskRows.Count >= 3, $"expected hostGroupHeader + main + subtask (got {taskRows.Count})");
            Expect(taskRows[0].GetProperty("kind").GetString() == "hostGroupHeader", "cross-host sole host emits hostGroupHeader");
            Expect(taskRows[0].GetProperty("name").GetString() == "Antigravity", "hostGroupHeader names Antigravity");
            Expect(taskRows[1].GetProperty("kind").GetString() == "task" && taskRows[1].GetProperty("depth").GetInt32() == 0, "main row depth 0");
            Expect(taskRows[1].TryGetProperty("metrics", out var metrics), "main running row carries metrics");
            Expect(metrics.GetProperty("cache").GetInt32() == 91, "metrics.cache == 91");
            Expect(metrics.GetProperty("speed").GetString() == "48", $"metrics.speed == 48 (got {metrics.GetProperty("speed").GetString()})");
            Expect(metrics.GetProperty("speedAveraged").GetBoolean(), "metrics.speedAveraged == true");
            Expect(taskRows[2].GetProperty("depth").GetInt32() == 1, "subtask row depth 1");

            var qs = claudeCard.GetProperty("quotaSources");
            Expect(qs.GetProperty("showsSourceHeaders").GetBoolean(), "cross-host AGY pool shows source header");
            var src = qs.GetProperty("sources")[0];
            Expect(src.GetProperty("poolId").GetString() == QuotaPoolIds.AgyThirdParty, "underlying poolId kept as agy-3p");
            var srcLabel = src.GetProperty("sourceLabel").GetString() ?? "";
            Expect(srcLabel == "Antigravity" && !srcLabel.Contains("3P", StringComparison.OrdinalIgnoreCase),
                $"user-visible sourceLabel must be Antigravity with zero 3P (got '{srcLabel}')");
            Expect(!src.GetProperty("isNativeDirect").GetBoolean(), "cross-host pool isNativeDirect == false");
            Expect(src.GetProperty("windows").GetArrayLength() == 2, "AGY cross-host pool has 2 windows");

            // 2. All-agents card: pinnedQuota, totalTokens, warnings on Gemini, Plan A away on DeepSeek
            using var allDoc = Call("""{"method":"card"}""");
            var allRoot = allDoc.RootElement;
            Expect(allRoot.TryGetProperty("pinnedQuota", out var pinned), "all-agents card has pinnedQuota");
            Expect(!(pinned.GetProperty("label").GetString() ?? "").Contains("3P", StringComparison.OrdinalIgnoreCase), "pinnedQuota label has zero 3P");
            Expect(allRoot.TryGetProperty("totalTokens", out var total), "all-agents card has totalTokens");
            Expect(total.GetProperty("label").GetString() == "Total", "totalTokens label is Total");

            var allCards = allRoot.GetProperty("cards").EnumerateArray().ToList();
            var geminiCard = allCards.First(c => c.GetProperty("id").GetString() == "antigravity");
            Expect(geminiCard.GetProperty("name").GetString() == "Gemini", "all-agents card uses ModelDisplayName Gemini");
            Expect(geminiCard.GetProperty("warnings").GetArrayLength() == 1, "Gemini card includes independent warnings[]");

            var deepSeekCard = allCards.First(c => c.GetProperty("id").GetString() == "deepseek");
            Expect(deepSeekCard.TryGetProperty("away", out var awayEl) && awayEl.GetString() == "Sleeping",
                $"pinned uninstalled DeepSeek must report Plan A dormant 'Sleeping' (got '{deepSeekCard.GetRawText()}')");
        });
    }

    private static void TestSettingsSplitModelsAndSources()
    {
        RunIsolated("limen-b1-settings-", _ =>
        {
            var agyDir = Path.Combine(IslandPaths.Home, ".gemini", "antigravity");
            Directory.CreateDirectory(agyDir);
            ProviderVisibilityStore.Shared.RedetectGuests();

            AppModel.PresenceOverride = () => new Dictionary<TriggerTool, AgentPresence>
            {
                [TriggerTool.Antigravity] = AgentPresence.Open,
            };

            using var doc = Call("""{"method":"settings","english":true}""");
            var root = doc.RootElement;
            var models = root.GetProperty("models").EnumerateArray().ToList();
            var sources = root.GetProperty("sources").EnumerateArray().ToList();

            Expect(models.Count == 6, $"settings.models must have 6 model families (got {models.Count})");
            Expect(sources.Count == 7, $"settings.sources must have 7 host apps (got {sources.Count})");
            Expect(models.Any(m => m.GetProperty("id").GetString() == "codex" && m.GetProperty("name").GetString() == "GPT"),
                "settings.models uses ModelDisplayName GPT for codex slot");
            Expect(sources.Any(s => s.GetProperty("id").GetString() == "codex" && s.GetProperty("name").GetString() == "Codex"),
                "settings.sources uses HostDisplayName Codex");
            Expect(sources.Any(s => s.GetProperty("id").GetString() == "cursor" && s.GetProperty("name").GetString() == "Cursor"),
                "settings.sources includes Cursor as an independent host");
            var claudeSrc = sources.First(s => s.GetProperty("id").GetString() == "claude");
            Expect(claudeSrc.GetProperty("canSignIn").GetBoolean(), "Claude source canSignIn == true");
            Expect(claudeSrc.GetProperty("canRefresh").GetBoolean(), "Claude source canRefresh == true");
            Expect(claudeSrc.GetProperty("hasHook").GetBoolean(), "Claude source hasHook == true");
            // Detected Antigravity must sort ahead of undetected hosts
            Expect(sources[0].GetProperty("id").GetString() == "antigravity" && sources[0].GetProperty("detected").GetBoolean(),
                "detected hosts sort first in settings.sources");
        });
    }

    private static void TestUsageModelBucketsAndColdStart()
    {
        RunIsolated("limen-b1-usage-", _ =>
        {
            var localNow = new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.FromHours(8));
            SettingsApi.ClockOverride = () => localNow;
            SettingsApi.LastModelUpdatedOverride = () => null;

            // 1. Cold start: disk cache only for Claude (today), nothing scanned yet -> cachedOnly=true, hasLiveSpend=false (NO $0.00!)
            SettingsApi.SummaryForModelOverride = _ => ProviderCostSummary.Empty;
            SettingsApi.TotalsForModelOverride = p => p == DisplayProvider.Claude
                ? new TokenTotals(localNow.AddMinutes(-10), Today: 250_000, TodayBillable: 100_000, Month: 1_200_000, MonthBillable: 500_000)
                : null;

            using var coldDoc = Call("""{"method":"usage","english":true}""");
            var coldRoot = coldDoc.RootElement;
            Expect(coldRoot.GetProperty("pricesAsOf").GetString() == Pricing.TableDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                "usage includes pricesAsOf");
            var coldModels = coldRoot.GetProperty("models").EnumerateArray().ToList();
            Expect(coldModels.Count == 6, $"usage.models has 6 model buckets (got {coldModels.Count})");
            var coldClaude = coldModels.First(m => m.GetProperty("id").GetString() == "claude");
            Expect(!coldClaude.GetProperty("scanned").GetBoolean(), "cold-start claude scanned == false");
            Expect(coldClaude.GetProperty("cachedOnly").GetBoolean(), "cold-start claude cachedOnly == true");
            Expect(!coldClaude.GetProperty("hasLiveSpend").GetBoolean(), "cold-start claude hasLiveSpend == false (never fabricates $0.00)");
            var coldToday = coldClaude.GetProperty("today");
            Expect(coldToday.GetProperty("cachedOnly").GetBoolean() && !coldToday.GetProperty("hasLiveSpend").GetBoolean(),
                "cold-start today period flags cachedOnly and suppresses live spend");
            Expect(coldToday.GetProperty("tokens").GetInt64() == 250_000, "cold-start today carries cached token count");
            var coldWeek = coldClaude.GetProperty("week");
            Expect(!coldWeek.GetProperty("cachedOnly").GetBoolean() && !coldWeek.GetProperty("hasLiveSpend").GetBoolean(),
                "cold-start week period must keep cachedOnly=false and hasLiveSpend=false (disk cache has Today/Month only)");
            Expect(coldWeek.GetProperty("tokens").GetInt64() == 0, "cold-start week carries 0 tokens");

            // 2. Cross-day stale scan for GPT + zero-history scanned for Kimi
            var yesterday = localNow.AddDays(-1);
            var staleSummary = CostSummarizer.Summarize(Array.Empty<TokenEvent>(), yesterday, TimeZoneInfo.Local) with { AsOf = yesterday };
            var zeroHistoryToday = CostSummarizer.Summarize(Array.Empty<TokenEvent>(), localNow, TimeZoneInfo.Local) with { AsOf = localNow };
            SettingsApi.LastModelUpdatedOverride = () => localNow.AddMinutes(-2);
            SettingsApi.TotalsForModelOverride = _ => null;
            SettingsApi.SummaryForModelOverride = p => p switch
            {
                DisplayProvider.Codex => staleSummary,
                DisplayProvider.Kimi => zeroHistoryToday,
                _ => ProviderCostSummary.Empty,
            };

            using var staleDoc = Call("""{"method":"usage","english":true}""");
            var staleModels = staleDoc.RootElement.GetProperty("models").EnumerateArray().ToList();
            var gpt = staleModels.First(m => m.GetProperty("id").GetString() == "codex");
            Expect(gpt.GetProperty("name").GetString() == "GPT", "usage.models uses ModelDisplayName GPT");
            Expect(gpt.GetProperty("stale").GetBoolean() && gpt.GetProperty("today").GetProperty("stale").GetBoolean(),
                "cross-day scan marks today stale for Awaiting sync");

            var kimi = staleModels.First(m => m.GetProperty("id").GetString() == "kimi");
            Expect(kimi.GetProperty("scanned").GetBoolean() && !kimi.GetProperty("hasHistory").GetBoolean(),
                "zero-history scanned model reports scanned=true, hasHistory=false for NoLogCard");
        });
    }

    private static void TestDiagnoseAntigravityField()
    {
        RunIsolated("limen-b1-diagnose-", _ =>
        {
            using var doc = Call("""{"method":"diagnose"}""");
            var root = doc.RootElement;
            Expect(root.GetProperty("sqlite").GetString()?.StartsWith("ok", StringComparison.Ordinal) == true, "diagnose SQLite ok");
            Expect(root.TryGetProperty("agents", out JsonElement _), "diagnose has agents");
            Expect(root.TryGetProperty("tokens30d", out JsonElement _), "diagnose has tokens30d");
            Expect(root.TryGetProperty("credentials", out JsonElement _), "diagnose has credentials");
            Expect(root.TryGetProperty("antigravity", out var agy), "diagnose has antigravity object");
            Expect(!string.IsNullOrWhiteSpace(agy.GetProperty("platform").GetString()), "antigravity.platform non-empty");
            Expect(!string.IsNullOrWhiteSpace(agy.GetProperty("circuit").GetString()), "antigravity.circuit non-empty");
            Expect(agy.TryGetProperty("probeEnabled", out JsonElement _), "antigravity.probeEnabled present");
            Expect(!string.IsNullOrWhiteSpace(agy.GetProperty("reason").GetString()), "antigravity.reason non-empty");
            if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            {
                Expect(agy.GetProperty("probeEnabled").GetBoolean(),
                    "Windows and macOS diagnose report antigravity.probeEnabled = true without spawning processes");
                Expect(agy.GetProperty("reason").GetString() != "PlatformUnsupported",
                    "Windows and macOS diagnose must not report PlatformUnsupported");
            }
        });
    }

    private static void TestDrawerStoreIdempotentMigration()
    {
        RunIsolated("limen-b1-migration-", _ =>
        {
            Preferences.Set("AgentIsland.drawer.shown", new List<string> { "deepseek" });
            Preferences.Set("AgentIsland.drawer.hidden", new List<string> { "antigravity" });
            Preferences.Remove(DrawerStore.ModelVisibilityMigratedKey);

            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
            Expect(DrawerStore.Shared.IsModelPinned(DisplayProvider.DeepSeek), "legacy shown migrated to modelPinned");
            Expect(DrawerStore.Shared.IsModelHidden(DisplayProvider.Antigravity), "legacy hidden migrated to modelHidden");
            Expect(!DrawerStore.Shared.IsHidden(DisplayProvider.Antigravity), "legacy host hidden cleared after migration");
            Expect(Preferences.Get<bool>(DrawerStore.ModelVisibilityMigratedKey), "migration flag persisted");

            // Second reload must be idempotent even if legacy keys are empty
            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
            Expect(DrawerStore.Shared.IsModelPinned(DisplayProvider.DeepSeek), "second reload keeps modelPinned");
            Expect(DrawerStore.Shared.IsModelHidden(DisplayProvider.Antigravity), "second reload keeps modelHidden");
        });
    }

    private static void TestPhaseB1LocalizationKeys()
    {
        RunIsolated("limen-b1-l10n-", _ =>
        {
            L10n.Current = L10n.Language.SimplifiedChinese;
            var requiredKeys = new[]
            {
                "Shown models", "Shown agents", "Models", "Sources",
                "Linked quota pools", "Manage in Sources", "Busiest model",
                "Prices as of {0}.", "Awaiting sync", "Resting (dormant)",
                "{0} has no conversations to count yet.", "See its quota on the Sources page",
            };
            var jsonKeys = string.Join(",", requiredKeys.Select(k => JsonSerializer.Serialize(k)));
            using var doc = Call($$"""{"method":"tr","keys":[{{jsonKeys}}]}""");
            var strings = doc.RootElement.GetProperty("strings");
            foreach (var key in requiredKeys)
            {
                var translated = strings.GetProperty(key).GetString() ?? "";
                Expect(!string.IsNullOrWhiteSpace(translated) && translated != key,
                    $"Chinese translation missing for L10n key '{key}' (got '{translated}')");
            }
        });
    }
}
