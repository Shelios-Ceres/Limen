using AgentIsland.Connectors;
using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Model;

namespace AgentIsland.Usage;

/// 统一额度协调器：协调全部已注册的 IQuotaSource，提供声明式 ServedFamilies 供池查询、
/// 全宿主 ResetEdge 边沿检测、唤醒/网络恢复/首轮进程面读取/活动心跳协同。
/// 底层仍 100% 委派 UsageStore / AntigravityUsageStore / KimiUsageStore，
/// 原样保留 AntigravityUsageProbe 7 件套隔离与 AntigravityUsageStore 5 条硬防线。
public sealed class QuotaCoordinator
{
    public static QuotaCoordinator Shared { get; } = new();

    private static readonly ModelFamilyId[] ClaudeServed = { ModelFamilyId.Claude };
    private static readonly ModelFamilyId[] GptServed = { ModelFamilyId.Gpt };
    private static readonly ModelFamilyId[] KimiServed = { ModelFamilyId.Kimi };
    private static readonly ModelFamilyId[] GeminiServed = { ModelFamilyId.Gemini };
    private static readonly ModelFamilyId[] AgyCrossHostServed = { ModelFamilyId.Claude, ModelFamilyId.Gpt };

    internal QuotaCoordinator() { }

    public void StartAutoRefresh() => UsageStore.Shared.StartAutoRefresh();

    public void StopAutoRefresh() => UsageStore.Shared.StopAutoRefresh();

    public void RefreshAll() => UsageStore.Shared.Refresh();

    public void RefreshHost(HostId host, bool manual = false)
    {
        if (!ProviderVisibilityStore.Shared.IsShown(host.ToDisplayProvider())) return;
        HostRegistry.For(host).QuotaSource?.Refresh(manual);
    }

    /// 随主轮询联动重探 guest 安装态并唤醒非主定时器额度源（Kimi / Antigravity）。
    public void KickGuestProviders()
    {
        ProviderVisibilityStore.Shared.RedetectGuests();
        foreach (var source in HostRegistry.QuotaSources)
        {
            if (source.HostId is HostId.Claude or HostId.Codex) continue;
            source.Refresh(manual: false);
        }
    }

    /// 首次进程入口面扫描完成后补拉受 SurfaceOpen 门控的宿主（Claude / Antigravity）。
    public void OnSurfacesFirstRead()
    {
        UsageStore.Shared.OnClaudeSurfacesRead();
        foreach (var source in HostRegistry.QuotaSources)
        {
            if (source.HostId is HostId.Claude or HostId.Codex) continue;
            if (source.HostId == HostId.Antigravity) source.Refresh(manual: false);
        }
    }

    /// 系统唤醒或网络恢复广播给全部已注册额度源（保留 Antigravity 2m 宽限与瞬态熔断复位）。
    public void NotifyWakeOrNetwork(bool networkRecovered)
    {
        foreach (var source in HostRegistry.QuotaSources)
        {
            source.NotifyWakeOrNetwork(networkRecovered);
        }
    }

    /// 取消已隐藏宿主的在途探测。
    public void CancelDisabledHosts()
    {
        foreach (var source in HostRegistry.QuotaSources)
        {
            source.CancelIfDisabled();
        }
    }

    /// 活动监控心跳通知（替代 ActivityMonitor 对 KimiUsageStore.Shared.NoticeSignIn 的硬编码）。
    public void OnActivityTick()
    {
        foreach (var source in HostRegistry.QuotaSources)
        {
            source.OnActivityTick();
        }
    }

    /// 纯函数：找出上一轮到当前时刻跨越了任一 ResetAt 边沿且当前启用的宿主集合。
    public static IReadOnlyList<HostId> HostsPassingResetBoundary(
        IEnumerable<(HostId Host, bool IsShown, IReadOnlyList<DateTimeOffset> Boundaries)> sources,
        DateTimeOffset previous,
        DateTimeOffset now)
    {
        var due = new List<HostId>();
        var seen = new HashSet<HostId>();
        foreach (var (host, isShown, boundaries) in sources)
        {
            if (!isShown || !seen.Add(host)) continue;
            foreach (var at in boundaries)
            {
                if (previous < at && at <= now)
                {
                    due.Add(host);
                    break;
                }
            }
        }
        return due;
    }

    /// 全宿主 30s ResetEdge 边沿巡检：覆盖 Claude、Codex、Kimi（5h/Weekly/Month）与 Antigravity（4 桶）。
    /// 各宿主仍严格走自身的防抖、冷却、在场门控与熔断状态机。
    public void CheckResetEdges(DateTimeOffset previous, DateTimeOffset now)
    {
        var visibility = ProviderVisibilityStore.Shared;
        var entries = HostRegistry.QuotaSources
            .Select(source => (source.HostId, visibility.IsShown(source.HostId.ToDisplayProvider()), source.ResetBoundaries()))
            .ToList();
        var due = HostsPassingResetBoundary(entries, previous, now);
        if (due.Count == 0) return;

        var claudeDue = due.Contains(HostId.Claude);
        var codexDue = due.Contains(HostId.Codex);
        if (claudeDue || codexDue)
        {
            UsageStore.Shared.Refresh(fetchClaude: claudeDue, fetchCodex: codexDue);
        }
        foreach (var host in due)
        {
            if (host is HostId.Claude or HostId.Codex) continue;
            HostRegistry.For(host).QuotaSource?.Refresh(manual: false);
        }
    }

    /// 读取全部已注册额度源当前的标准化池列表（单次构造 QuotaPoolInput 复用，避免重复采样）。
    public IReadOnlyList<QuotaPoolReading> CurrentPools(DateTimeOffset? now = null) =>
        EvaluatePools(QuotaPoolInput.FromStores(now));

    /// 纯函数：从不可变 QuotaPoolInput 快照求值全部声明式额度池（支持离线单测，0 触发真实探针）。
    public static IReadOnlyList<QuotaPoolReading> EvaluatePools(QuotaPoolInput input)
    {
        var pools = new List<QuotaPoolReading>(5);
        pools.AddRange(BuildClaudePools(input));
        pools.AddRange(BuildCodexPools(input));
        pools.AddRange(BuildKimiPools(input));
        pools.AddRange(BuildAntigravityPools(input));
        return pools;
    }

    /// 纯函数：声明式查询当前存在有效跨宿主额度池的供电宿主集合（彻底消除 Antigravity 硬编码）。
    public static IReadOnlyList<HostId> SupplyingHostsFor(
        ModelFamilyId family,
        IEnumerable<QuotaPoolReading> pools)
    {
        var hosts = new List<HostId>();
        var seen = new HashSet<HostId>();
        foreach (var pool in pools)
        {
            if (pool.IsNativeDirect || !pool.HasReading) continue;
            if (!pool.ServedFamilies.Contains(family)) continue;
            if (seen.Add(pool.SourceHost)) hosts.Add(pool.SourceHost);
        }
        return hosts;
    }

    public static IReadOnlyList<HostId> SupplyingHostsFor(ModelFamilyId family, QuotaPoolInput input) =>
        SupplyingHostsFor(family, EvaluatePools(input));

    public IReadOnlyList<HostId> SupplyingHostsFor(ModelFamilyId family, DateTimeOffset? now = null) =>
        SupplyingHostsFor(family, CurrentPools(now));

    public static IReadOnlyList<TriggerTool> SupplyingHostToolsFor(ModelFamilyId family, QuotaPoolInput input) =>
        SupplyingHostsFor(family, input).Select(h => h.ToTriggerTool()).ToArray();

    /// 从 HostRegistry 静态声明中查询向指定模型家族供电的跨宿主工具集合（仅作旧 bool 签名兼容桥）。
    internal static IReadOnlyList<TriggerTool> DeclaredCrossHostSupplyingTools(ModelFamilyId family) =>
        HostRegistry.QuotaSources
            .Where(s => s.DeclaredCrossHostFamilies.Contains(family))
            .Select(s => s.HostId.ToTriggerTool())
            .ToArray();

    /// 纯函数：按声明式 ServedFamilies 将池列表聚合为单个模型家族的 StatusQuota（原生直属池排在前）。
    public static StatusQuota? ResolveQuota(ModelFamilyId family, IEnumerable<QuotaPoolReading> pools)
    {
        var matched = pools
            .Where(pool => pool.ServedFamilies.Contains(family))
            .OrderByDescending(pool => pool.IsNativeDirect)
            .Select(pool => pool.ToStatusQuotaSource());
        return StatusQuota.FromSources(matched);
    }

    public static StatusQuota? ResolveQuota(ModelFamilyId family, QuotaPoolInput input) =>
        ResolveQuota(family, EvaluatePools(input));

    // MARK: - 声明式单宿主池构造（QuotaPoolInput -> QuotaPoolReading）

    internal static IReadOnlyList<QuotaPoolReading> BuildClaudePools(QuotaPoolInput input)
    {
        if (!input.IsHostShown(DisplayProvider.Claude) || !input.IsHostDetected(DisplayProvider.Claude))
            return Array.Empty<QuotaPoolReading>();
        var awaiting = StatusCards.AwaitingText(DisplayProvider.Claude);
        var windows = StatusTaskRows.BuildWindows(new[]
        {
            (L10n.Tr("5h (card)"), StatusCards.MeterFor(input.ClaudeUsage.FiveHour, L10n.Tr("5h"), input.ShowsRemaining, input.Now, awaiting)),
            (L10n.Tr("Wk"), StatusCards.MeterFor(input.ClaudeUsage.Weekly, L10n.Tr("Week"), input.ShowsRemaining, input.Now, awaiting)),
        });
        if (windows.Count == 0) return Array.Empty<QuotaPoolReading>();
        var notes = StatusCards.QuotaAges((input.ClaudeUsage, input.ClaudeUpdatedAt, false), input.Now, input.RefreshInterval, awaiting);
        var plan = string.IsNullOrWhiteSpace(input.ClaudeUsage.Plan) ? null : input.ClaudeUsage.Plan.ToUpperInvariant();
        var error = AgentReports.WindowError(input.ClaudeUsage);
        return new[]
        {
            new QuotaPoolReading(
                QuotaPoolIds.Claude,
                HostId.Claude,
                "Claude",
                ClaudeServed,
                IsNativeDirect: true,
                windows,
                notes.Count > 0,
                plan,
                input.ClaudeUpdatedAt,
                error,
                notes),
        };
    }

    internal static IReadOnlyList<QuotaPoolReading> BuildCodexPools(QuotaPoolInput input)
    {
        if (!input.IsHostShown(DisplayProvider.Codex) || !input.IsHostDetected(DisplayProvider.Codex))
            return Array.Empty<QuotaPoolReading>();
        var awaiting = StatusCards.AwaitingText(DisplayProvider.Codex);
        var raw = input.CodexUsage.SecondaryMissing
            ? new[] { (L10n.Tr("Wk"), StatusCards.MeterFor(input.CodexUsage.FiveHour, L10n.Tr("Week"), input.ShowsRemaining, input.Now, awaiting)) }
            : new[]
            {
                (L10n.Tr("5h (card)"), StatusCards.MeterFor(input.CodexUsage.FiveHour, L10n.Tr("5h"), input.ShowsRemaining, input.Now, awaiting)),
                (L10n.Tr("Wk"), StatusCards.MeterFor(input.CodexUsage.Weekly, L10n.Tr("Week"), input.ShowsRemaining, input.Now, awaiting)),
            };
        var windows = StatusTaskRows.BuildWindows(raw);
        if (windows.Count == 0) return Array.Empty<QuotaPoolReading>();
        var notes = StatusCards.QuotaAges((input.CodexUsage, input.CodexUpdatedAt, false), input.Now, input.RefreshInterval, awaiting);
        var plan = string.IsNullOrWhiteSpace(input.CodexUsage.Plan) ? null : input.CodexUsage.Plan.ToUpperInvariant();
        var error = AgentReports.WindowError(input.CodexUsage);
        return new[]
        {
            new QuotaPoolReading(
                QuotaPoolIds.Codex,
                HostId.Codex,
                "Codex",
                GptServed,
                IsNativeDirect: true,
                windows,
                notes.Count > 0,
                plan,
                input.CodexUpdatedAt,
                error,
                notes),
        };
    }

    internal static IReadOnlyList<QuotaPoolReading> BuildKimiPools(QuotaPoolInput input)
    {
        if (!input.IsHostShown(DisplayProvider.Kimi) || !input.IsHostDetected(DisplayProvider.Kimi))
            return Array.Empty<QuotaPoolReading>();
        if (input.KimiSnapshot is not { } snapshot) return Array.Empty<QuotaPoolReading>();
        var awaiting = StatusCards.AwaitingText(DisplayProvider.Kimi);
        WindowUsage Slot(KimiQuotaWindow? w, double period) => w is { } kw
            ? new WindowUsage(kw.UsedPercent, kw.ResetAt, input.KimiErrorCaption, period)
            {
                Kept = input.KimiErrorCaption is not null,
                Observed = true,
            }
            : WindowUsage.Unknown;

        var raw = new List<(string Label, StatusMeter Meter)>(2);
        if (snapshot.FiveHour is { } five)
            raw.Add((L10n.Tr("5h (card)"), StatusCards.MeterFor(Slot(five, 5 * 3600), L10n.Tr("5h"), input.ShowsRemaining, input.Now, awaiting)));
        if (snapshot.Weekly is { } week)
            raw.Add((L10n.Tr("Wk"), StatusCards.MeterFor(Slot(week, 7 * 86400), L10n.Tr("Week"), input.ShowsRemaining, input.Now, awaiting)));
        var windows = StatusTaskRows.BuildWindows(raw);
        if (windows.Count == 0) return Array.Empty<QuotaPoolReading>();

        var longer = snapshot.Weekly is not null ? Slot(snapshot.Weekly, 7 * 86400) : Slot(snapshot.Month, 30 * 86400);
        var appUsage = new AppUsage(Slot(snapshot.FiveHour, 5 * 3600), longer, input.KimiPlanBadge?.ToLowerInvariant());
        var monthEnded = snapshot.Month?.ResetAt is { } monthReset && monthReset <= input.Now;
        var notes = StatusCards.QuotaAges((appUsage, input.KimiUpdatedAt, monthEnded), input.Now, input.RefreshInterval, awaiting);
        var plan = string.IsNullOrWhiteSpace(input.KimiPlanBadge) ? null : input.KimiPlanBadge.ToUpperInvariant();
        return new[]
        {
            new QuotaPoolReading(
                QuotaPoolIds.Kimi,
                HostId.Kimi,
                "Kimi",
                KimiServed,
                IsNativeDirect: true,
                windows,
                notes.Count > 0,
                plan,
                input.KimiUpdatedAt,
                input.KimiErrorCaption,
                notes),
        };
    }

    internal static IReadOnlyList<QuotaPoolReading> BuildAntigravityPools(QuotaPoolInput input)
    {
        if (!input.IsHostShown(DisplayProvider.Antigravity) || !input.IsHostDetected(DisplayProvider.Antigravity))
            return Array.Empty<QuotaPoolReading>();
        if (input.AgySnapshot is not { } snapshot) return Array.Empty<QuotaPoolReading>();

        var list = new List<QuotaPoolReading>(2);
        if (BuildAgyPool(
            QuotaPoolIds.AgyGemini,
            "AGY",
            GeminiServed,
            isNativeDirect: true,
            requireReading: false,
            snapshot.GeminiFiveHour,
            snapshot.GeminiWeekly,
            input) is { } geminiPool)
        {
            list.Add(geminiPool);
        }
        if ((snapshot.ThirdPartyFiveHour is not null || snapshot.ThirdPartyWeekly is not null)
            && BuildAgyPool(
                QuotaPoolIds.AgyThirdParty,
                "Antigravity",
                AgyCrossHostServed,
                isNativeDirect: false,
                requireReading: true,
                snapshot.ThirdPartyFiveHour,
                snapshot.ThirdPartyWeekly,
                input) is { } crossHostPool)
        {
            list.Add(crossHostPool);
        }
        return list;
    }

    private static QuotaPoolReading? BuildAgyPool(
        string poolId,
        string sourceLabel,
        IReadOnlyList<ModelFamilyId> servedFamilies,
        bool isNativeDirect,
        bool requireReading,
        AntigravityQuotaBucket? fiveHour,
        AntigravityQuotaBucket? weekly,
        QuotaPoolInput input)
    {
        var awaiting = StatusCards.AwaitingText(DisplayProvider.Antigravity);
        WindowUsage Slot(AntigravityQuotaBucket? bucket, double period) => bucket is { } b
            ? new WindowUsage(b.UsedPercent, b.ResetAt, input.AgyErrorCaption, period)
            {
                Kept = input.AgyErrorCaption is not null,
                Observed = true,
            }
            : WindowUsage.Unknown;

        var fiveUsage = Slot(fiveHour, 5 * 3600);
        var weekUsage = Slot(weekly, 7 * 86400);
        var raw = new List<(string Label, StatusMeter Meter)>(2);
        if (fiveHour is not null)
            raw.Add((L10n.Tr("5h (card)"), StatusCards.MeterFor(fiveUsage, L10n.Tr("5h"), input.ShowsRemaining, input.Now, awaiting)));
        if (weekly is not null)
            raw.Add((L10n.Tr("Wk"), StatusCards.MeterFor(weekUsage, L10n.Tr("Week"), input.ShowsRemaining, input.Now, awaiting)));

        var windows = StatusTaskRows.BuildWindows(raw);
        if (windows.Count == 0) return null;
        if (requireReading && !windows.Any(w => w.Used is { } u && double.IsFinite(u))) return null;

        var poolUsage = new AppUsage(fiveUsage, weekUsage);
        var notes = StatusCards.QuotaAges((poolUsage, input.AgyUpdatedAt, false), input.Now, input.RefreshInterval, awaiting);
        return new QuotaPoolReading(
            poolId,
            HostId.Antigravity,
            sourceLabel,
            servedFamilies,
            isNativeDirect,
            windows,
            notes.Count > 0,
            Plan: null,
            input.AgyUpdatedAt,
            input.AgyErrorCaption,
            notes);
    }
}
