using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.Usage;
using AgentIsland.WinUI.Drawer;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// Limen Model-First 阶段 1 离线全量单测（0 拉起真实 agy.exe / claude）：
/// 1) 模型家族全员统一命名、宿主名保留兼容、Shown models & QuotaSection 双语文案；
/// 2) ModelFamilyRouter Kimi k3* 精确边界（含 k3s 等负例）；
/// 3) 多源额度模型、宿主可见/检测门控、池级独立 Stale、方案 C 自适应来源头判定与 AGY 3P 有效桶约束；
/// 4) AGY 3P 双挂 4 项安全闭环（SanitizeCardForRouting 保留跨宿主池、报错不串台、全员卡智能钉住池、ContentKey 敏感度）；
/// 5) 托盘 Tooltip 按物理 PoolId 去重、Remaining/Used 双向口径与 127 字符安全截断；
/// 6) 模型抽屉显现规则、未装宿主不压睡，以及右键隐藏/重新勾选固定时 ProviderVisibilityStore.IsShown 恒为 false 绝不唤醒探针。
public static class ModelFirstStage1Tests
{
    public static void RunAll()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("ModelDisplayName maps all families while preserving host DisplayName and L10n copy", TestModelNamingAndL10n),
            ("ModelFamilyRouter matches Kimi k3 boundaries without false positives like k3s", TestKimiK3RoutingBoundaries),
            ("Multi-source quota pools honor visibility gates, independent Stale, and Scheme C headers", TestMultiSourceQuotaAndSchemeC),
            ("AGY 3P safety loop: sanitize preservation, error isolation, smart panel pin, and ContentKey", TestAgy3pSafetyLoopAndPanelPin),
            ("Tray tooltip deduplicates physical PoolId, honors Remaining/Used mode, and caps at 127 chars", TestTrayTooltipDedupAndDisplayMode),
            ("Uninstalled model visibility & Away never flip ProviderVisibilityStore.IsShown or trip probes", TestProbeIsolationAndUninstalledModelLifecycle),
        };
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"PASS {name}");
        }
        Console.WriteLine("ModelFirstStage1Tests GREEN");
    }

    private static QuotaPoolInput BaseInput(
        DateTimeOffset now,
        Func<DisplayProvider, bool>? isHostShown = null,
        Func<DisplayProvider, bool>? isHostDetected = null,
        AppUsage? claudeUsage = null,
        DateTimeOffset? claudeUpdatedAt = null,
        AppUsage? codexUsage = null,
        DateTimeOffset? codexUpdatedAt = null,
        KimiUsageSnapshot? kimiSnapshot = null,
        string? kimiError = null,
        DateTimeOffset? kimiUpdatedAt = null,
        string? kimiPlan = null,
        AntigravityQuotaSnapshot? agySnapshot = null,
        string? agyError = null,
        DateTimeOffset? agyUpdatedAt = null,
        bool showsRemaining = true,
        TimeSpan? interval = null) =>
        new(
            isHostShown ?? (_ => true),
            isHostDetected ?? (_ => true),
            claudeUsage ?? AppUsage.Empty,
            claudeUpdatedAt,
            codexUsage ?? AppUsage.Empty,
            codexUpdatedAt,
            kimiSnapshot,
            kimiError,
            kimiUpdatedAt,
            kimiPlan,
            agySnapshot,
            agyError,
            agyUpdatedAt,
            showsRemaining,
            now,
            interval ?? TimeSpan.FromMinutes(15));

    private static AppUsage LiveUsage(double fiveHour, double weekly, DateTimeOffset now, string? plan = null) =>
        new(
            new WindowUsage(fiveHour, now.AddHours(3), null, 5 * 3600) { Observed = true },
            new WindowUsage(weekly, now.AddDays(4), null, 7 * 86400) { Observed = true },
            plan);

    private static void TestModelNamingAndL10n()
    {
        Expect(ProviderIdentity.ModelDisplayName(DisplayProvider.Antigravity), "Gemini");
        Expect(ProviderIdentity.ModelDisplayName(DisplayProvider.Claude), "Claude");
        Expect(ProviderIdentity.ModelDisplayName(DisplayProvider.Codex), "GPT");
        Expect(ProviderIdentity.ModelDisplayName(DisplayProvider.Kimi), "Kimi");
        Expect(ProviderIdentity.ModelDisplayName(DisplayProvider.DeepSeek), "DeepSeek");
        Expect(ProviderIdentity.ModelDisplayName(DisplayProvider.Grok), "Grok");
        Expect(ProviderIdentity.ModelDisplayName(DisplayProvider.Cursor), "Grok");

        // 宿主展示名保持不变（兼顾 Settings / macOS Bridge / 额度来源标签）
        Expect(ProviderIdentity.DisplayName(DisplayProvider.Antigravity), "Antigravity");
        Expect(ProviderIdentity.DisplayName(DisplayProvider.Codex), "Codex");
        Expect(ProviderIdentity.HostDisplayName(DisplayProvider.Antigravity), "Antigravity");
        Expect(ProviderIdentity.HostDisplayName(DisplayProvider.Codex), "Codex");

        Expect(ProviderIdentity.CharacterDisplayName(DisplayProvider.Antigravity, PetRoutingMode.ByModel), "Gemini");
        Expect(ProviderIdentity.CharacterDisplayName(DisplayProvider.Codex, PetRoutingMode.ByModel), "GPT");
        Expect(ProviderIdentity.CharacterDisplayName(DisplayProvider.Antigravity, PetRoutingMode.ByHost), "Antigravity");
        Expect(ProviderIdentity.CharacterDisplayName(DisplayProvider.Codex, PetRoutingMode.ByHost), "Codex");

        var saved = L10n.Current;
        try
        {
            const string emptyQuotaKey = "No quota to show yet. Claude, Codex, Kimi and Antigravity show theirs here once detected and synced.";
            L10n.Current = L10n.Language.English;
            Expect(L10n.Tr("Shown models"), "Shown models");
            Expect(L10n.Tr(emptyQuotaKey).Contains("Antigravity", StringComparison.Ordinal),
                "English empty quota copy includes Antigravity");

            L10n.Current = L10n.Language.SimplifiedChinese;
            Expect(L10n.Tr("Shown models"), "显示的模型");
            Expect(L10n.Tr(emptyQuotaKey).Contains("Antigravity", StringComparison.Ordinal),
                "Chinese empty quota copy includes Antigravity");
        }
        finally
        {
            L10n.Current = saved;
        }
    }

    private static void TestKimiK3RoutingBoundaries()
    {
        // 正例
        Expect(ModelFamilyRouter.FamilyOf("k3") == DisplayProvider.Kimi, "bare k3 -> Kimi");
        Expect(ModelFamilyRouter.FamilyOf("k3-agent") == DisplayProvider.Kimi, "k3-agent -> Kimi");
        Expect(ModelFamilyRouter.FamilyOf("k3-preview") == DisplayProvider.Kimi, "k3-preview -> Kimi");
        Expect(ModelFamilyRouter.FamilyOf("k3.5") == DisplayProvider.Kimi, "k3.5 -> Kimi");
        Expect(ModelFamilyRouter.FamilyOf("k3.0-turbo") == DisplayProvider.Kimi, "k3.0-turbo -> Kimi");
        Expect(ModelFamilyRouter.FamilyOf("k3_thinking") == DisplayProvider.Kimi, "k3_thinking -> Kimi");
        Expect(ModelFamilyRouter.FamilyOf("moonshot/k3-agent") == DisplayProvider.Kimi, "prefixed k3-agent -> Kimi");
        Expect(ModelFamilyRouter.FamilyOf("k3d1-agent") == DisplayProvider.Kimi, "k3d1-agent -> Kimi");

        // 负例：绝不误匹配 k3s / k300 / k3x 等无关词
        Expect(ModelFamilyRouter.FamilyOf("k3s") is null, "k3s must not match Kimi");
        Expect(ModelFamilyRouter.FamilyOf("k3s-cluster") is null, "k3s-cluster must not match Kimi");
        Expect(ModelFamilyRouter.FamilyOf("k300") is null, "k300 must not match Kimi");
        Expect(ModelFamilyRouter.FamilyOf("k3x") is null, "k3x must not match Kimi");
    }

    private static void TestMultiSourceQuotaAndSchemeC()
    {
        var now = new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);
        var saved = L10n.Current;
        try
        {
            L10n.Current = L10n.Language.English;

            // 1. 旧 2 参 StatusQuota 构造向后兼容：自动包装为单一原生直属源，不显示来源头
            var legacy = new StatusQuota(new[] { new StatusQuotaWindow("5h", "80%", 0.20) { Ratio = 0.80 } }, Stale: false);
            Expect(legacy.Sources.Count == 1 && legacy.Sources[0].IsNativeDirect, "legacy StatusQuota wraps into single native source");
            Expect(!legacy.ShowsSourceHeaders, "single native source hides source header (+0 DIP)");

            var agySnap = new AntigravityQuotaSnapshot(
                GeminiFiveHour: new AntigravityQuotaBucket(0.10, now.AddHours(4)),
                GeminiWeekly: new AntigravityQuotaBucket(0.25, now.AddDays(5)),
                ThirdPartyFiveHour: new AntigravityQuotaBucket(0.40, now.AddHours(3)),
                ThirdPartyWeekly: new AntigravityQuotaBucket(0.55, now.AddDays(4)));

            var kimiSnap = new KimiUsageSnapshot(
                Plan: "max",
                FiveHour: new KimiQuotaWindow(0.15, now.AddHours(2)),
                Weekly: new KimiQuotaWindow(0.30, now.AddDays(3)),
                Month: new KimiQuotaWindow(0.20, now.AddDays(20)),
                MonthCode: null,
                BoosterCents: null,
                BoosterCurrency: null);

            // 2. Codex 已装 + AGY 已装（带 3P），Claude 未装
            var input = BaseInput(
                now,
                isHostShown: p => p is DisplayProvider.Codex or DisplayProvider.Antigravity or DisplayProvider.Kimi,
                isHostDetected: p => p is DisplayProvider.Codex or DisplayProvider.Antigravity or DisplayProvider.Kimi,
                codexUsage: LiveUsage(0.20, 0.35, now, "plus"),
                codexUpdatedAt: now.AddMinutes(-2), // 新鲜
                kimiSnapshot: kimiSnap,
                kimiUpdatedAt: now.AddMinutes(-1),
                kimiPlan: "MAX",
                agySnapshot: agySnap,
                agyError: "temporary outage", // AGY 失败，旧快照保留 -> AGY 池独立 Stale=true！
                agyUpdatedAt: now.AddHours(-2));

            // Gemini 卡：单一原生直属源 AGY -> 省略来源头
            var gemini = StatusTaskRows.ResolveQuota(DisplayProvider.Antigravity, PetRoutingMode.ByModel, input);
            Expect(gemini is not null && gemini.Sources.Count == 1, "Gemini resolves single agy-gemini pool");
            Expect(gemini!.Sources[0].PoolId == QuotaPoolIds.AgyGemini && gemini.Sources[0].SourceLabel == "AGY", "agy-gemini metadata");
            Expect(gemini.Sources[0].IsNativeDirect && !gemini.ShowsSourceHeaders, "single native AGY pool hides header");
            Expect(gemini.Sources[0].Stale, "AGY pool reflects its own Stale state");

            // GPT (Codex) 卡：Codex 原生在前（新鲜、Plan=PLUS）+ AGY 3P 跨宿主在后（独立 Stale=true）
            var gpt = StatusTaskRows.ResolveQuota(DisplayProvider.Codex, PetRoutingMode.ByModel, input);
            Expect(gpt is not null && gpt.Sources.Count == 2, "GPT resolves Codex + AGY 3P dual sources");
            Expect(gpt!.ShowsSourceHeaders, "multi-source stack shows source headers");
            Expect(gpt.Sources[0].PoolId == QuotaPoolIds.Codex && gpt.Sources[0].IsNativeDirect, "native Codex pool comes first");
            Expect(gpt.Sources[0].Plan == "PLUS", "Codex plan sinks into Codex source");
            Expect(!gpt.Sources[0].Stale, "Codex pool stays fresh independently of stale AGY 3P");
            Expect(gpt.Sources[1].PoolId == QuotaPoolIds.AgyThirdParty && !gpt.Sources[1].IsNativeDirect, "cross-host AGY 3P comes second");
            Expect(gpt.Sources[1].Stale, "AGY 3P pool carries independent Stale=true");

            // Claude 卡（未装原生 Claude）：仅挂 AGY 3P，跨宿主单源必须显示来源小标题行
            var claude = StatusTaskRows.ResolveQuota(DisplayProvider.Claude, PetRoutingMode.ByModel, input);
            Expect(claude is not null && claude.Sources.Count == 1, "uninstalled Claude gets AGY 3P pool alone");
            Expect(claude!.Sources[0].PoolId == QuotaPoolIds.AgyThirdParty && !claude.Sources[0].IsNativeDirect, "Claude pool is AGY 3P");
            Expect(claude.ShowsSourceHeaders, "single cross-host AGY 3P pool shows source header");

            // ByHost 模式下不把 AGY 3P 挂到 Claude / Codex
            var claudeByHost = StatusTaskRows.ResolveQuota(DisplayProvider.Claude, PetRoutingMode.ByHost, input);
            Expect(claudeByHost is null, "ByHost does not attach AGY 3P to uninstalled Claude");
            var codexByHost = StatusTaskRows.ResolveQuota(DisplayProvider.Codex, PetRoutingMode.ByHost, input);
            Expect(codexByHost is not null && codexByHost.Sources.Count == 1 && codexByHost.Sources[0].PoolId == QuotaPoolIds.Codex,
                "ByHost keeps Codex native-only");

            // Kimi 卡：单一原生直属源，Plan=MAX，隐藏来源头
            var kimi = StatusTaskRows.ResolveQuota(DisplayProvider.Kimi, PetRoutingMode.ByModel, input);
            Expect(kimi is not null && kimi.Sources.Count == 1 && kimi.Sources[0].PoolId == QuotaPoolIds.Kimi
                && kimi.Sources[0].Plan == "MAX" && !kimi.ShowsSourceHeaders, "Kimi native pool with sunk Plan");

            // DeepSeek / Grok 无官方额度池 -> null
            Expect(StatusTaskRows.ResolveQuota(DisplayProvider.DeepSeek, PetRoutingMode.ByModel, input) is null, "DeepSeek has no quota pool");
            Expect(StatusTaskRows.ResolveQuota(DisplayProvider.Grok, PetRoutingMode.ByModel, input) is null, "Grok has no quota pool");

            // 3. AGY 未登录（snapshot == null）或仅有 Gemini 桶无 3P 桶，或 3P 桶全过期无有效读数 -> 绝不刷空白同步态到 Claude/GPT
            var noAgyLogin = input with { AgySnapshot = null };
            Expect(StatusTaskRows.ResolveQuota(DisplayProvider.Claude, PetRoutingMode.ByModel, noAgyLogin) is null,
                "AGY without snapshot never attaches blank syncing state to Claude");
            Expect(!StatusTaskRows.HasLinkedCrossHostQuota(DisplayProvider.Claude, noAgyLogin),
                "HasLinkedCrossHostQuota is false when AGY snapshot is null");

            var expired3pOnly = input with
            {
                AgySnapshot = new AntigravityQuotaSnapshot(
                    GeminiFiveHour: new AntigravityQuotaBucket(0.10, now.AddHours(4)),
                    GeminiWeekly: null,
                    ThirdPartyFiveHour: new AntigravityQuotaBucket(0.40, now.AddMinutes(-10)),
                    ThirdPartyWeekly: new AntigravityQuotaBucket(0.55, now.AddMinutes(-5))),
            };
            Expect(StatusTaskRows.ResolveQuota(DisplayProvider.Claude, PetRoutingMode.ByModel, expired3pOnly) is null,
                "fully expired 3P buckets without live reading do not attach syncing-only pool to Claude");

            // 3b. AGY 3P 满额重置（Used == 0 && ResetAt == null）仍产出有效 3P 池（剩余 100%）
            var fullReset3p = input with
            {
                AgyErrorCaption = null,
                AgyUpdatedAt = now.AddMinutes(-1),
                AgySnapshot = new AntigravityQuotaSnapshot(
                    GeminiFiveHour: new AntigravityQuotaBucket(0.0, null),
                    GeminiWeekly: new AntigravityQuotaBucket(0.0, null),
                    ThirdPartyFiveHour: new AntigravityQuotaBucket(0.0, null),
                    ThirdPartyWeekly: new AntigravityQuotaBucket(0.0, null)),
            };
            var claudeFullReset = StatusTaskRows.ResolveQuota(DisplayProvider.Claude, PetRoutingMode.ByModel, fullReset3p);
            Expect(claudeFullReset is { Sources.Count: 1 }
                && claudeFullReset.Sources[0].PoolId == QuotaPoolIds.AgyThirdParty
                && !claudeFullReset.Sources[0].Stale
                && claudeFullReset.Sources[0].Windows.Count == 2
                && claudeFullReset.Sources[0].Windows[0].Value == "100%",
                "AGY 3P full reset (Used=0, ResetAt=null) yields valid live 100% remaining pool");

            // 3c. AGY 3P 混合态（5h 已过期 syncing + Wk 仍有效）：保留池不丢且独立 Stale=true
            var mixed3p = input with
            {
                AgyErrorCaption = null,
                AgyUpdatedAt = now.AddMinutes(-1),
                AgySnapshot = new AntigravityQuotaSnapshot(
                    GeminiFiveHour: new AntigravityQuotaBucket(0.10, now.AddHours(4)),
                    GeminiWeekly: new AntigravityQuotaBucket(0.20, now.AddDays(5)),
                    ThirdPartyFiveHour: new AntigravityQuotaBucket(0.40, now.AddMinutes(-5)),
                    ThirdPartyWeekly: new AntigravityQuotaBucket(0.55, now.AddDays(4))),
            };
            var claudeMixed3p = StatusTaskRows.ResolveQuota(DisplayProvider.Claude, PetRoutingMode.ByModel, mixed3p);
            Expect(claudeMixed3p is { Sources.Count: 1 }
                && claudeMixed3p.Sources[0].Stale
                && claudeMixed3p.Sources[0].Windows.Count == 2
                && claudeMixed3p.Sources[0].Windows[0].Value == "syncing"
                && claudeMixed3p.Sources[0].Windows[1].Value == "45%",
                "AGY 3P mixed state (expired 5h + live Wk) keeps pool with syncing 5h, live Wk, and Stale=true");

            // 4. 宿主 Antigravity 隐藏时，agy-gemini 与 agy-3p 均不得产出
            var agyHidden = input with { IsHostShown = p => p == DisplayProvider.Codex };
            Expect(StatusTaskRows.ResolveQuota(DisplayProvider.Antigravity, PetRoutingMode.ByModel, agyHidden) is null,
                "hidden AGY host yields no agy-gemini pool");
            Expect(StatusTaskRows.ResolveQuota(DisplayProvider.Claude, PetRoutingMode.ByModel, agyHidden) is null,
                "hidden AGY host yields no agy-3p pool");
        }
        finally
        {
            L10n.Current = saved;
        }
    }

    private static void TestAgy3pSafetyLoopAndPanelPin()
    {
        var now = new DateTimeOffset(2026, 12, 3, 12, 30, 0, TimeSpan.Zero);
        var saved = L10n.Current;
        try
        {
            L10n.Current = L10n.Language.English;

            // 1. SanitizeCardForRouting：未装原生 Claude，但挂了有效 Antigravity 跨宿主池 -> 屏蔽原生噪声、完整保留 Antigravity 池
            var agy3pSource = new StatusQuotaSource(
                QuotaPoolIds.AgyThirdParty, "Antigravity", IsNativeDirect: false,
                new[] { new StatusQuotaWindow("5h", "60%", 0.40) { Ratio = 0.60 } }, Stale: false);
            var nativeSyncingSource = new StatusQuotaSource(
                QuotaPoolIds.Claude, "Claude", IsNativeDirect: true,
                new[] { new StatusQuotaWindow("5h", "syncing", null) { Ratio = null } }, Stale: true, Plan: "MAX");

            var card = new StatusCard(
                DisplayProvider.Claude, "Claude", "Idle", null, null,
                Array.Empty<StatusMeter>(),
                new StatusTokens("Tokens", "Not scanned yet", "", "—", ""),
                new[] { new StatusPhrase("Sign in required", Array.Empty<string>()) })
            {
                Plan = "MAX",
                Quota = StatusQuota.FromSources(new[] { nativeSyncingSource, agy3pSource }),
                Warnings = new[] { "Sign in to Claude Code" },
            };

            var sanitized = RoutedActivity.SanitizeCardForRouting(card, PetRoutingMode.ByModel, nativeDetected: false);
            Expect(sanitized.Warnings.Count == 0 && sanitized.Note.Count == 0 && sanitized.Plan is null && sanitized.Tokens is null,
                "uninstalled native Claude still suppresses native warnings, note, plan and empty tokens");
            Expect(sanitized.Quota is { Sources.Count: 1 } && sanitized.Quota.Sources[0].PoolId == QuotaPoolIds.AgyThirdParty,
                "SanitizeCardForRouting preserves valid cross-host AGY 3P quota pool");

            // 2. 探测错误去重：Antigravity 错误仅挂 Antigravity，绝不透传到 Claude / Codex
            // 测试隔离环境里 Claude/Codex 均无原生错误，即便 AGY 有故障文案也不应出现在 Claude/Codex Warnings
            Expect(AgentReports.Warnings(DisplayProvider.Claude).All(w => !w.Contains("Antigravity", StringComparison.OrdinalIgnoreCase)),
                "Claude warnings never contain Antigravity errors");
            Expect(AgentReports.Warnings(DisplayProvider.Codex).All(w => !w.Contains("Antigravity", StringComparison.OrdinalIgnoreCase)),
                "Codex warnings never contain Antigravity errors");

            // 3. 全员卡智能钉住池（解除硬编码钉死原生 Claude）
            var agyGeminiQuota = StatusQuota.FromSources(new[]
            {
                new StatusQuotaSource(QuotaPoolIds.AgyGemini, "AGY", IsNativeDirect: true,
                    new[] { new StatusQuotaWindow("5h", "90%", 0.10) { Ratio = 0.90 } }, Stale: false),
            });
            var codexQuota = StatusQuota.FromSources(new[]
            {
                new StatusQuotaSource(QuotaPoolIds.Codex, "Codex", IsNativeDirect: true,
                    new[] { new StatusQuotaWindow("5h", "75%", 0.25) { Ratio = 0.75 } }, Stale: false, Plan: "PLUS"),
                agy3pSource,
            });
            var claude3pOnlyQuota = StatusQuota.FromSources(new[] { agy3pSource });

            // 3a. 无原生 Claude、Codex 有活跃会话 -> 优先钉住活跃会话的 GPT · Codex
            var pickActive = StatusTaskRows.PickPinnedPanelQuota(new[]
            {
                (DisplayProvider.Antigravity, HasActiveSession: false, agyGeminiQuota),
                (DisplayProvider.Codex, HasActiveSession: true, codexQuota),
                (DisplayProvider.Claude, HasActiveSession: false, claude3pOnlyQuota),
            }, PetRoutingMode.ByModel);
            Expect(pickActive is not null && pickActive.Provider == DisplayProvider.Codex, "active session model wins panel pin");
            Expect(pickActive!.Label, "GPT · Codex");
            Expect(pickActive.Quota.Sources.Count == 1 && pickActive.Quota.Sources[0].PoolId == QuotaPoolIds.Codex,
                "panel pin picks single primary source for compact header");

            // 3b. 全员空闲且无原生 Claude，按默认顺序 Claude（仅跨宿主 Antigravity 池）排在 Antigravity（原生 AGY）之前 ->
            //     仍优先钉住原生直属主力池 Gemini · AGY，而非跨宿主 Claude · Antigravity！
            var pickIdle = StatusTaskRows.PickPinnedPanelQuota(new[]
            {
                (DisplayProvider.Claude, HasActiveSession: false, claude3pOnlyQuota),
                (DisplayProvider.DeepSeek, HasActiveSession: true, (StatusQuota?)null),
                (DisplayProvider.Antigravity, HasActiveSession: false, agyGeminiQuota),
            }, PetRoutingMode.ByModel);
            Expect(pickIdle is not null && pickIdle.Provider == DisplayProvider.Antigravity && pickIdle.Label == "Gemini · AGY",
                $"idle all-agents card prefers native direct pool Gemini · AGY over earlier cross-host Claude · Antigravity (got {pickIdle?.Label})");

            // 3c. 只有未装原生 Claude（挂 Antigravity 跨宿主池）-> 标出 "Claude · Antigravity"（零 3P）
            var pick3p = StatusTaskRows.PickPinnedPanelQuota(new[]
            {
                (DisplayProvider.Claude, HasActiveSession: false, claude3pOnlyQuota),
            }, PetRoutingMode.ByModel);
            Expect(pick3p is not null && pick3p.Label == "Claude · Antigravity", $"cross-host pin labels Claude · Antigravity (got {pick3p?.Label})");
            Expect(!pick3p!.Label.Contains("3p", StringComparison.OrdinalIgnoreCase), $"pinned label has zero 3P (got {pick3p.Label})");

            // 4. HoverCardContentKey 对多源来源名、Plan 与独立 Stale 敏感
            var c1 = new StatusCard(DisplayProvider.Codex, "GPT", "Idle", null, null,
                Array.Empty<StatusMeter>(), null, Array.Empty<StatusPhrase>())
            {
                Quota = codexQuota,
            };
            var c2 = c1 with
            {
                Quota = StatusQuota.FromSources(new[]
                {
                    codexQuota!.Sources[0] with { Plan = "PRO" },
                    codexQuota.Sources[1],
                }),
            };
            var c3 = c1 with
            {
                Quota = StatusQuota.FromSources(new[]
                {
                    codexQuota.Sources[0],
                    codexQuota.Sources[1] with { Stale = true },
                }),
            };
            var k1 = HoverCardContentKey.Create(new[] { (c1, 0x5AA8F0u) }, false, true, 1.0);
            var k2 = HoverCardContentKey.Create(new[] { (c2, 0x5AA8F0u) }, false, true, 1.0);
            var k3 = HoverCardContentKey.Create(new[] { (c3, 0x5AA8F0u) }, false, true, 1.0);
            Expect(k1 != k2, "changing sunk source Plan triggers HoverCard rebuild");
            Expect(k1 != k3, "changing independent source Stale triggers HoverCard rebuild");
        }
        finally
        {
            L10n.Current = saved;
        }
    }

    private static void TestTrayTooltipDedupAndDisplayMode()
    {
        var now = new DateTimeOffset(2026, 12, 3, 13, 0, 0, TimeSpan.Zero);
        var saved = L10n.Current;
        try
        {
            L10n.Current = L10n.Language.English;
            var agySnap = new AntigravityQuotaSnapshot(
                GeminiFiveHour: new AntigravityQuotaBucket(0.03, now.AddHours(4)),
                GeminiWeekly: new AntigravityQuotaBucket(0.20, now.AddDays(5)),
                ThirdPartyFiveHour: new AntigravityQuotaBucket(0.40, now.AddHours(3)),
                ThirdPartyWeekly: new AntigravityQuotaBucket(0.50, now.AddDays(4)));
            var input = BaseInput(
                now,
                isHostShown: p => p is DisplayProvider.Antigravity or DisplayProvider.Codex,
                isHostDetected: p => p is DisplayProvider.Antigravity or DisplayProvider.Codex,
                codexUsage: LiveUsage(0.25, 0.35, now, "plus"),
                codexUpdatedAt: now.AddMinutes(-1),
                agySnapshot: agySnap,
                agyUpdatedAt: now.AddMinutes(-1));

            var models = new[]
            {
                (DisplayProvider.Claude, StatusTaskRows.ResolveQuota(DisplayProvider.Claude, PetRoutingMode.ByModel, input)),
                (DisplayProvider.Codex, StatusTaskRows.ResolveQuota(DisplayProvider.Codex, PetRoutingMode.ByModel, input)),
                (DisplayProvider.Antigravity, StatusTaskRows.ResolveQuota(DisplayProvider.Antigravity, PetRoutingMode.ByModel, input)),
            };

            // Remaining 口径：AGY Claude/GPT 0.40 used -> 60%；Codex 0.25 used -> 75%；AGY Gemini 0.03 used -> 97%
            var tipRemaining = StatusCards.BuildTrayTooltip(models, ActivityState.Working, showsRemaining: true, PetRoutingMode.ByModel);
            Expect(tipRemaining.Contains("AGY Claude/GPT 60%", StringComparison.Ordinal), $"Remaining tooltip shows AGY Claude/GPT 60% (got: {tipRemaining})");
            Expect(tipRemaining.Contains("Codex 75%", StringComparison.Ordinal), $"Remaining tooltip shows Codex 75% (got: {tipRemaining})");
            Expect(tipRemaining.Contains("AGY Gemini 97%", StringComparison.Ordinal), $"Remaining tooltip shows AGY Gemini 97% (got: {tipRemaining})");
            Expect(tipRemaining.Split("AGY Claude/GPT", StringSplitOptions.None).Length - 1 == 1,
                $"AGY Claude/GPT appears at most once despite hanging on both Claude and GPT (got: {tipRemaining})");
            Expect(!tipRemaining.Contains("3p", StringComparison.OrdinalIgnoreCase), $"Remaining tooltip has zero 3P (got: {tipRemaining})");

            // Used 口径：AGY Claude/GPT -> 40%；Codex -> 25%；AGY Gemini -> 3%
            var tipUsed = StatusCards.BuildTrayTooltip(models, ActivityState.Idle, showsRemaining: false, PetRoutingMode.ByModel);
            Expect(tipUsed.Contains("AGY Claude/GPT 40%", StringComparison.Ordinal), $"Used tooltip shows AGY Claude/GPT 40% (got: {tipUsed})");
            Expect(tipUsed.Contains("Codex 25%", StringComparison.Ordinal), $"Used tooltip shows Codex 25% (got: {tipUsed})");
            Expect(tipUsed.Contains("AGY Gemini 3%", StringComparison.Ordinal), $"Used tooltip shows AGY Gemini 3% (got: {tipUsed})");
            Expect(!tipUsed.Contains("3p", StringComparison.OrdinalIgnoreCase), $"Used tooltip has zero 3P (got: {tipUsed})");

            // 兼容旧 2 参 StatusQuota 默认 PoolId="default"：不同模型不被互相误去重
            var legacyModels = new[]
            {
                (DisplayProvider.Claude, (StatusQuota?)new StatusQuota(new[] { new StatusQuotaWindow("5h", "80%", 0.20) }, Stale: false)),
                (DisplayProvider.Kimi, (StatusQuota?)new StatusQuota(new[] { new StatusQuotaWindow("5h", "70%", 0.30) }, Stale: false)),
            };
            var legacyTip = StatusCards.BuildTrayTooltip(legacyModels, ActivityState.Idle, showsRemaining: true, PetRoutingMode.ByModel);
            Expect(legacyTip.Contains("Claude 80%", StringComparison.Ordinal) && legacyTip.Contains("Kimi 70%", StringComparison.Ordinal),
                $"legacy 2-arg StatusQuota pools are scoped per model and never collide (got: {legacyTip})");

            // 超长输入严格截断 <= 127 字符
            var huge = Enumerable.Range(0, 12).Select(i =>
                (DisplayProvider.Claude, StatusQuota.FromSources(new[]
                {
                    new StatusQuotaSource($"pool-{i}", $"VeryLongPoolName-{i}", false,
                        new[] { new StatusQuotaWindow("5h", "50%", 0.5) }, Stale: false),
                })));
            var capped = StatusCards.BuildTrayTooltip(huge, ActivityState.NeedsYou, showsRemaining: true, PetRoutingMode.ByModel);
            Expect(capped.Length <= 127 && capped.EndsWith('…'), $"tooltip caps cleanly at 127 chars (len={capped.Length})");
        }
        finally
        {
            L10n.Current = saved;
        }
    }

    private static void TestProbeIsolationAndUninstalledModelLifecycle()
    {
        var now = new DateTimeOffset(2026, 12, 3, 14, 0, 0, TimeSpan.Zero);
        // 隔离前置测试（如 ClaudeUsageProbeTests / RuntimeBoundaryTests）在全局 Preferences 留下的显隐状态，
        // 模拟一台未安装原生 Claude / Codex、也未手动隐藏过它们的干净机器，并在 finally 中完整恢复。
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

        // 确认测试隔离环境里 Claude 原生未检测到且 IsShown == false
        Expect(!ProviderVisibilityStore.Shared.IsDetected(DisplayProvider.Claude), "Claude native undetected");
        Expect(!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Claude), "Claude native IsShown starts false");

        var agySnap = new AntigravityQuotaSnapshot(
            GeminiFiveHour: new AntigravityQuotaBucket(0.10, now.AddHours(4)),
            GeminiWeekly: new AntigravityQuotaBucket(0.20, now.AddDays(5)),
            ThirdPartyFiveHour: new AntigravityQuotaBucket(0.35, now.AddHours(3)),
            ThirdPartyWeekly: new AntigravityQuotaBucket(0.45, now.AddDays(4)));

        var quotaInput = BaseInput(
            now,
            isHostShown: p => p == DisplayProvider.Antigravity,
            isHostDetected: p => p == DisplayProvider.Antigravity,
            agySnapshot: agySnap,
            agyUpdatedAt: now.AddMinutes(-2));

        var presence = new Dictionary<TriggerTool, AgentPresence>
        {
            [TriggerTool.Claude] = AgentPresence.Closed,
            [TriggerTool.Codex] = AgentPresence.Closed,
            [TriggerTool.Antigravity] = AgentPresence.Open,
        };

        var visibilityEvents = 0;
        void OnVisibilityChanged(object? _, System.ComponentModel.PropertyChangedEventArgs __) => visibilityEvents++;
        ProviderVisibilityStore.Shared.PropertyChanged += OnVisibilityChanged;

        try
        {
            // 1. 初始状态：未装原生 Claude & GPT 因 Antigravity 关联池自动出现在抽屉；
            //    方案 A 下供电宿主 Antigravity Open 时同步清醒（null），Antigravity 离场则同步入睡。
            var visibleInitial = RoutedActivity.VisibleCharacters(
                DisplayProviders.All,
                PetRoutingMode.ByModel,
                ProviderVisibilityStore.Shared.IsShown,
                DrawerStore.Shared.IsModelHidden,
                Array.Empty<ScannedSession>(),
                presence,
                now,
                p => StatusTaskRows.HasLinkedCrossHostQuota(p, quotaInput),
                DrawerStore.Shared.IsModelPinned);

            Expect(visibleInitial[DisplayProvider.Claude], "uninstalled Claude enters drawer via linked Antigravity pool");
            Expect(visibleInitial[DisplayProvider.Codex], "uninstalled GPT enters drawer via linked Antigravity pool");
            Expect(!visibleInitial[DisplayProvider.DeepSeek], "uninstalled DeepSeek without pool or session stays hidden");

            var awayClaude = RoutedActivity.Away(
                DisplayProvider.Claude, PetRoutingMode.ByModel,
                Array.Empty<ScannedSession>(), presence, now,
                p => StatusTaskRows.HasLinkedCrossHostQuota(p, quotaInput),
                isNativeDetected: p => p == DisplayProvider.Antigravity,
                isModelPinned: DrawerStore.Shared.IsModelPinned);
            Expect(awayClaude is null, "Plan A: uninstalled Claude with linked Antigravity pool stays awake while AGY is Open");

            var awayGpt = RoutedActivity.Away(
                DisplayProvider.Codex, PetRoutingMode.ByModel,
                Array.Empty<ScannedSession>(), presence, now,
                p => StatusTaskRows.HasLinkedCrossHostQuota(p, quotaInput),
                isNativeDetected: p => p == DisplayProvider.Antigravity,
                isModelPinned: DrawerStore.Shared.IsModelPinned);
            Expect(awayGpt is null, "Plan A: uninstalled GPT with linked Antigravity pool stays awake while AGY is Open");

            // 2. 用户在抽屉右键菜单隐藏未装 Claude
            DrawerStore.Shared.SetModelShown(DisplayProvider.Claude, shown: false, nativeDetected: false);
            Expect(DrawerStore.Shared.IsModelHidden(DisplayProvider.Claude), "Claude marked hidden in model visibility");
            Expect(!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Claude), "native IsShown(Claude) remains false after hide");
            Expect(visibilityEvents == 0, $"hiding uninstalled model never fires ProviderVisibilityStore.PropertyChanged (got {visibilityEvents})");

            var visibleAfterHide = RoutedActivity.VisibleCharacters(
                DisplayProviders.All,
                PetRoutingMode.ByModel,
                ProviderVisibilityStore.Shared.IsShown,
                DrawerStore.Shared.IsModelHidden,
                Array.Empty<ScannedSession>(),
                presence,
                now,
                p => StatusTaskRows.HasLinkedCrossHostQuota(p, quotaInput),
                DrawerStore.Shared.IsModelPinned);
            Expect(!visibleAfterHide[DisplayProvider.Claude], "hidden Claude leaves drawer even with AGY 3P pool");

            // 3. 模拟历史旧版残留原生 _hidden，然后用户在右键菜单重新勾选固定显示未装 Claude
            Preferences.Set("AgentIsland.drawer.hidden", new List<string> { "claude" });
            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
            DrawerStore.Shared.SetModelShown(DisplayProvider.Claude, shown: true, nativeDetected: false);
            Expect(!DrawerStore.Shared.IsModelHidden(DisplayProvider.Claude), "re-checking clears both model and legacy native hidden flags");
            Expect(DrawerStore.Shared.IsModelPinned(DisplayProvider.Claude), "re-checking pins uninstalled model");
            Expect(!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Claude),
                "CRITICAL: re-checking uninstalled Claude MUST keep ProviderVisibilityStore.IsShown(Claude) == false!");
            Expect(visibilityEvents == 0,
                $"CRITICAL: re-checking uninstalled model MUST fire 0 ProviderVisibilityStore events (got {visibilityEvents})");

            // 哪怕此时没有 Antigravity 关联池且无会话，手动固定的未装模型仍常驻抽屉，
            // 方案 A 下无供电宿主（无原生、无池、无活跃/15m 会话）时自然入睡（Closed），同时原生 IsShown 恒为 false。
            var visiblePinnedWithoutPool = RoutedActivity.VisibleCharacters(
                DisplayProviders.All,
                PetRoutingMode.ByModel,
                ProviderVisibilityStore.Shared.IsShown,
                DrawerStore.Shared.IsModelHidden,
                Array.Empty<ScannedSession>(),
                presence,
                now,
                hasLinkedQuotaPool: _ => false,
                isModelPinned: DrawerStore.Shared.IsModelPinned);
            Expect(visiblePinnedWithoutPool[DisplayProvider.Claude], "manually pinned uninstalled Claude stays in drawer");

            var awayPinned = RoutedActivity.Away(
                DisplayProvider.Claude, PetRoutingMode.ByModel,
                Array.Empty<ScannedSession>(), presence, now,
                hasLinkedQuotaPool: _ => false,
                isNativeDetected: _ => false,
                isModelPinned: DrawerStore.Shared.IsModelPinned);
            Expect(awayPinned == AgentPresence.Closed, "Plan A: manually pinned uninstalled Claude with no supplying host sleeps (Closed)");

            // 4. 持久化往返校验（NativeAOT 源生成 List<string>）
            Preferences.Forget();
            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
            Expect(DrawerStore.Shared.IsModelPinned(DisplayProvider.Claude), "modelPinned persists and reloads from Preferences");
            Expect(!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Claude), "reloaded uninstalled Claude IsShown stays false");

            // 4b. 脏 settings.json 同时残留 _shown:["claude"] + _hidden:["claude"]（初始 IsShown == false）：
            //     重新勾选固定必须先清掉脏 _shown，绝不因清除 _hidden 反向将 ProviderVisibilityStore.IsShown(Claude) 翻成 true！
            Preferences.Set("AgentIsland.drawer.shown", new List<string> { "claude" });
            Preferences.Set("AgentIsland.drawer.hidden", new List<string> { "claude" });
            Preferences.Forget();
            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
            Expect(!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Claude),
                "dirty _shown+_hidden combo starts with native IsShown(Claude) == false");
            DrawerStore.Shared.SetModelShown(DisplayProvider.Claude, shown: true, nativeDetected: false);
            Expect(!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Claude),
                "CRITICAL: pinning uninstalled Claude with dirty _shown+_hidden MUST keep IsShown(Claude) == false");
            Preferences.Forget();
            var persistedShown = Preferences.Get<List<string>?>("AgentIsland.drawer.shown") ?? new List<string>();
            Expect(!persistedShown.Contains("claude"),
                "CRITICAL: dirty 'claude' entry is scrubbed from persisted AgentIsland.drawer.shown");
            Expect(DrawerStore.Shared.IsModelPinned(DisplayProvider.Claude), "Claude remains pinned after scrubbing dirty _shown");

            // 5. UsageStore 端到端探针隔离：当 ClaudeShown 绑定 ProviderVisibilityStore.Shared.IsShown 时 0 拉起探针
            var claudeProbes = 0;
            var usageStore = new UsageStore(restore: false)
            {
                ClaudeShown = () => ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Claude),
                CodexShown = () => ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Codex),
                ClaudeFetcher = _ => { Interlocked.Increment(ref claudeProbes); return Task.FromResult(AppUsage.Empty); },
                CodexFetcher = _ => Task.FromResult(AppUsage.Empty),
            };
            usageStore.Refresh();
            Expect(claudeProbes == 0, "UsageStore makes zero Claude probes while uninstalled Claude is pinned in drawer");
        }
        finally
        {
            ProviderVisibilityStore.Shared.PropertyChanged -= OnVisibilityChanged;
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
