using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.Usage;

namespace AgentIsland.Connectors;

/// Claude 官方额度数据源适配器（内部委派 UsageStore.Shared）。
internal sealed class ClaudeQuotaSource : IQuotaSource
{
    private static readonly ModelFamilyId[] NoCrossHost = Array.Empty<ModelFamilyId>();

    public HostId HostId => HostId.Claude;
    public IReadOnlyList<ModelFamilyId> DeclaredCrossHostFamilies => NoCrossHost;
    public string? PlanBadge => UsageStore.Shared.Claude.Plan?.ToUpperInvariant();
    public DateTimeOffset? LastUpdated => UsageStore.Shared.ClaudeUpdatedAt;
    public string? ErrorCaption => UsageStore.Shared.ClaudeReauthInProgress
        ? null
        : AgentReports.WindowError(UsageStore.Shared.Claude);
    public string AwaitingText => L10n.Tr("Awaiting sync");

    public IReadOnlyList<QuotaPoolReading> CurrentPools(DateTimeOffset now, TimeSpan refreshInterval, bool showsRemaining)
    {
        var input = QuotaPoolInput.FromStores(now) with { RefreshInterval = refreshInterval, ShowsRemaining = showsRemaining };
        return QuotaCoordinator.BuildClaudePools(input);
    }

    public IReadOnlyList<StatusMeter> Meters(DateTimeOffset now, bool showsRemaining)
    {
        var usage = UsageStore.Shared.Claude;
        var awaiting = AwaitingText;
        return new[]
        {
            StatusCards.MeterFor(usage.FiveHour, L10n.Tr("5h"), showsRemaining, now, awaiting),
            StatusCards.MeterFor(usage.Weekly, L10n.Tr("Week"), showsRemaining, now, awaiting),
        };
    }

    public AppUsage AppUsageSnapshot() => UsageStore.Shared.Claude;

    public IReadOnlyList<StatusPhrase> QuotaAgeParts(DateTimeOffset now, TimeSpan refreshInterval) =>
        StatusCards.QuotaAges((UsageStore.Shared.Claude, UsageStore.Shared.ClaudeUpdatedAt, false), now, refreshInterval, AwaitingText);

    public IReadOnlyList<StatusPhrase> NoteParts(DateTimeOffset now, TimeSpan refreshInterval) =>
        QuotaAgeParts(now, refreshInterval);

    public IReadOnlyList<DateTimeOffset> ResetBoundaries()
    {
        var usage = UsageStore.Shared.Claude;
        var list = new List<DateTimeOffset>(2);
        if (usage.FiveHour.ResetAt is { } five) list.Add(five);
        if (usage.Weekly.ResetAt is { } week) list.Add(week);
        return list;
    }

    public void Refresh(bool manual)
    {
        if (manual)
        {
            if (UsageStore.Shared.LastAttemptedAt is not { } lastClaude || DateTimeOffset.Now - lastClaude > TimeSpan.FromMinutes(1))
            {
                UsageStore.Shared.Refresh(fetchClaude: true, fetchCodex: false, manual: true);
            }
            return;
        }
        UsageStore.Shared.Refresh(fetchClaude: true, fetchCodex: false);
    }

    public void NotifyWakeOrNetwork(bool networkRecovered) { }

    public void CancelIfDisabled() { }

    public void OnActivityTick() { }
}

/// Codex 官方额度数据源适配器（内部委派 UsageStore.Shared）。
internal sealed class CodexQuotaSource : IQuotaSource
{
    private static readonly ModelFamilyId[] NoCrossHost = Array.Empty<ModelFamilyId>();

    public HostId HostId => HostId.Codex;
    public IReadOnlyList<ModelFamilyId> DeclaredCrossHostFamilies => NoCrossHost;
    public string? PlanBadge => UsageStore.Shared.Codex.Plan?.ToUpperInvariant();
    public DateTimeOffset? LastUpdated => UsageStore.Shared.CodexUpdatedAt;
    public string? ErrorCaption => AgentReports.WindowError(UsageStore.Shared.Codex);
    public string AwaitingText => L10n.Tr("Updates after you next use Codex");

    public IReadOnlyList<QuotaPoolReading> CurrentPools(DateTimeOffset now, TimeSpan refreshInterval, bool showsRemaining)
    {
        var input = QuotaPoolInput.FromStores(now) with { RefreshInterval = refreshInterval, ShowsRemaining = showsRemaining };
        return QuotaCoordinator.BuildCodexPools(input);
    }

    public IReadOnlyList<StatusMeter> Meters(DateTimeOffset now, bool showsRemaining)
    {
        var usage = UsageStore.Shared.Codex;
        var awaiting = AwaitingText;
        return usage.SecondaryMissing
            ? new[] { StatusCards.MeterFor(usage.FiveHour, L10n.Tr("Week"), showsRemaining, now, awaiting) }
            : new[]
            {
                StatusCards.MeterFor(usage.FiveHour, L10n.Tr("5h"), showsRemaining, now, awaiting),
                StatusCards.MeterFor(usage.Weekly, L10n.Tr("Week"), showsRemaining, now, awaiting),
            };
    }

    public AppUsage AppUsageSnapshot() => UsageStore.Shared.Codex;

    public IReadOnlyList<StatusPhrase> QuotaAgeParts(DateTimeOffset now, TimeSpan refreshInterval) =>
        StatusCards.QuotaAges((UsageStore.Shared.Codex, UsageStore.Shared.CodexUpdatedAt, false), now, refreshInterval, AwaitingText);

    public IReadOnlyList<StatusPhrase> NoteParts(DateTimeOffset now, TimeSpan refreshInterval) =>
        QuotaAgeParts(now, refreshInterval);

    public IReadOnlyList<DateTimeOffset> ResetBoundaries()
    {
        var usage = UsageStore.Shared.Codex;
        var list = new List<DateTimeOffset>(2);
        if (usage.FiveHour.ResetAt is { } five) list.Add(five);
        if (usage.Weekly.ResetAt is { } week) list.Add(week);
        return list;
    }

    public void Refresh(bool manual)
    {
        if (manual)
        {
            if (UsageStore.Shared.CodexAttemptedAt is not { } lastCodex || DateTimeOffset.Now - lastCodex > TimeSpan.FromMinutes(1))
            {
                UsageStore.Shared.Refresh(fetchClaude: false, fetchCodex: true);
            }
            return;
        }
        UsageStore.Shared.Refresh(fetchClaude: false, fetchCodex: true);
    }

    public void NotifyWakeOrNetwork(bool networkRecovered) { }

    public void CancelIfDisabled() { }

    public void OnActivityTick() { }
}

/// Kimi Code 官方额度数据源适配器（内部委派 KimiUsageStore.Shared）。
internal sealed class KimiQuotaSource : IQuotaSource
{
    private static readonly ModelFamilyId[] NoCrossHost = Array.Empty<ModelFamilyId>();

    public HostId HostId => HostId.Kimi;
    public IReadOnlyList<ModelFamilyId> DeclaredCrossHostFamilies => NoCrossHost;
    public string? PlanBadge => KimiUsageStore.Shared.PlanBadge;
    public DateTimeOffset? LastUpdated => KimiUsageStore.Shared.LastUpdated;
    public string? ErrorCaption => KimiUsageStore.Shared.ErrorCaption;
    public string AwaitingText => L10n.Tr("Awaiting sync");

    public IReadOnlyList<QuotaPoolReading> CurrentPools(DateTimeOffset now, TimeSpan refreshInterval, bool showsRemaining)
    {
        var input = QuotaPoolInput.FromStores(now) with { RefreshInterval = refreshInterval, ShowsRemaining = showsRemaining };
        return QuotaCoordinator.BuildKimiPools(input);
    }

    public IReadOnlyList<StatusMeter> Meters(DateTimeOffset now, bool showsRemaining)
    {
        var store = KimiUsageStore.Shared;
        var awaiting = AwaitingText;
        StatusMeter Meter(WindowUsage window, string label) =>
            StatusCards.MeterFor(window, L10n.Tr(label), showsRemaining, now, awaiting);
        if (store.Snapshot is not { } snapshot)
        {
            return store.ErrorCaption is null
                ? Array.Empty<StatusMeter>()
                : new[] { Meter(new WindowUsage(0, null, store.ErrorCaption), "Month") };
        }
        var meters = new List<StatusMeter>(3);
        void Add(KimiQuotaWindow? window, string label, double? period)
        {
            if (window is { } w) meters.Add(Meter(new WindowUsage(w.UsedPercent, w.ResetAt, store.ErrorCaption, period)
            {
                Kept = store.ErrorCaption is not null,
                Observed = true,
            }, label));
        }
        Add(snapshot.FiveHour, "5h", 5 * 3600);
        Add(snapshot.Weekly, "Week", 7 * 86400);
        Add(snapshot.Month, "Month", null);
        return meters;
    }

    public AppUsage AppUsageSnapshot()
    {
        var kimi = KimiUsageStore.Shared;
        var snapshot = kimi.Snapshot;
        WindowUsage Slot(KimiQuotaWindow? window, double period) => window is { } w
            ? new WindowUsage(w.UsedPercent, w.ResetAt, kimi.ErrorCaption, period) { Kept = kimi.ErrorCaption is not null, Observed = true }
            : snapshot is null ? new WindowUsage(0, null, kimi.ErrorCaption ?? "no data") : WindowUsage.Unknown;
        var longer = snapshot?.Weekly is { } week ? Slot(week, 7 * 86400) : Slot(snapshot?.Month, 30 * 86400);
        return new AppUsage(Slot(snapshot?.FiveHour, 5 * 3600), longer, kimi.PlanBadge?.ToLowerInvariant());
    }

    public IReadOnlyList<StatusPhrase> QuotaAgeParts(DateTimeOffset now, TimeSpan refreshInterval)
    {
        var store = KimiUsageStore.Shared;
        var monthEnded = store.Snapshot?.Month?.ResetAt is { } monthReset && monthReset <= now;
        var updatedAt = store.Snapshot is not null ? store.LastUpdated : null;
        return StatusCards.QuotaAges((AppUsageSnapshot(), updatedAt, monthEnded), now, refreshInterval, AwaitingText);
    }

    public IReadOnlyList<StatusPhrase> NoteParts(DateTimeOffset now, TimeSpan refreshInterval)
    {
        var parts = new List<StatusPhrase>(QuotaAgeParts(now, refreshInterval));
        parts.AddRange(StatusCards.KimiNote());
        return parts;
    }

    public IReadOnlyList<DateTimeOffset> ResetBoundaries()
    {
        var snapshot = KimiUsageStore.Shared.Snapshot;
        if (snapshot is null) return Array.Empty<DateTimeOffset>();
        var list = new List<DateTimeOffset>(3);
        if (snapshot.FiveHour?.ResetAt is { } five) list.Add(five);
        if (snapshot.Weekly?.ResetAt is { } week) list.Add(week);
        if (snapshot.Month?.ResetAt is { } month) list.Add(month);
        return list;
    }

    public void Refresh(bool manual) => KimiUsageStore.Shared.KickRefresh();

    public void NotifyWakeOrNetwork(bool networkRecovered) { }

    public void CancelIfDisabled()
    {
        if (!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Kimi))
        {
            KimiUsageStore.Shared.CancelPending();
        }
    }

    public void OnActivityTick() => KimiUsageStore.Shared.NoticeSignIn();
}

/// Antigravity 4 桶额度数据源适配器（100% 委派 AntigravityUsageStore.Shared，
/// 原样保留 7 件套隔离与 5 条硬防线，并声明两池 ServedFamilies：[Gemini] 与 [Claude, Gpt]）。
internal sealed class AntigravityQuotaSource : IQuotaSource
{
    private static readonly ModelFamilyId[] CrossHostFamilies =
        { ModelFamilyId.Claude, ModelFamilyId.Gpt };

    public HostId HostId => HostId.Antigravity;
    public IReadOnlyList<ModelFamilyId> DeclaredCrossHostFamilies => CrossHostFamilies;
    public string? PlanBadge => null;
    public DateTimeOffset? LastUpdated => AntigravityUsageStore.Shared.LastUpdated;
    public string? ErrorCaption => AntigravityUsageStore.Shared.ErrorCaption;
    public string AwaitingText => L10n.Tr("Awaiting sync");

    public IReadOnlyList<QuotaPoolReading> CurrentPools(DateTimeOffset now, TimeSpan refreshInterval, bool showsRemaining)
    {
        var input = QuotaPoolInput.FromStores(now) with { RefreshInterval = refreshInterval, ShowsRemaining = showsRemaining };
        return QuotaCoordinator.BuildAntigravityPools(input);
    }

    public IReadOnlyList<StatusMeter> Meters(DateTimeOffset now, bool showsRemaining)
    {
        var store = AntigravityUsageStore.Shared;
        var awaiting = AwaitingText;
        StatusMeter Meter(WindowUsage window, string label) =>
            StatusCards.MeterFor(window, L10n.Tr(label), showsRemaining, now, awaiting);
        if (store.Snapshot is not { } snapshot)
        {
            return store.ErrorCaption is null
                ? Array.Empty<StatusMeter>()
                : new[] { Meter(new WindowUsage(0, null, store.ErrorCaption), "5h") };
        }
        var meters = new List<StatusMeter>(4);
        void Add(AntigravityQuotaBucket? bucket, string label, double period)
        {
            if (bucket is { } b) meters.Add(Meter(new WindowUsage(b.UsedPercent, b.ResetAt, store.ErrorCaption, period)
            {
                Kept = store.ErrorCaption is not null,
                Observed = true,
            }, label));
        }
        Add(snapshot.GeminiFiveHour, "5h", 5 * 3600);
        Add(snapshot.GeminiWeekly, "Week", 7 * 86400);
        Add(snapshot.ThirdPartyFiveHour, "Claude / GPT 5h", 5 * 3600);
        Add(snapshot.ThirdPartyWeekly, "Claude / GPT Week", 7 * 86400);
        return meters;
    }

    public AppUsage AppUsageSnapshot()
    {
        var store = AntigravityUsageStore.Shared;
        var snapshot = store.Snapshot;
        WindowUsage Slot(AntigravityQuotaBucket? bucket, double period) => bucket is { } b
            ? new WindowUsage(b.UsedPercent, b.ResetAt, store.ErrorCaption, period) { Kept = store.ErrorCaption is not null, Observed = true }
            : snapshot is null ? new WindowUsage(0, null, store.ErrorCaption ?? "no data") : WindowUsage.Unknown;
        return new AppUsage(Slot(snapshot?.GeminiFiveHour, 5 * 3600), Slot(snapshot?.GeminiWeekly, 7 * 86400));
    }

    public IReadOnlyList<StatusPhrase> QuotaAgeParts(DateTimeOffset now, TimeSpan refreshInterval)
    {
        var store = AntigravityUsageStore.Shared;
        var updatedAt = store.Snapshot is not null ? store.LastUpdated : null;
        return StatusCards.QuotaAges((AppUsageSnapshot(), updatedAt, false), now, refreshInterval, AwaitingText);
    }

    public IReadOnlyList<StatusPhrase> NoteParts(DateTimeOffset now, TimeSpan refreshInterval) =>
        QuotaAgeParts(now, refreshInterval);

    public IReadOnlyList<DateTimeOffset> ResetBoundaries()
    {
        var snapshot = AntigravityUsageStore.Shared.Snapshot;
        if (snapshot is null) return Array.Empty<DateTimeOffset>();
        var list = new List<DateTimeOffset>(4);
        if (snapshot.GeminiFiveHour?.ResetAt is { } g5) list.Add(g5);
        if (snapshot.GeminiWeekly?.ResetAt is { } gw) list.Add(gw);
        if (snapshot.ThirdPartyFiveHour?.ResetAt is { } t5) list.Add(t5);
        if (snapshot.ThirdPartyWeekly?.ResetAt is { } tw) list.Add(tw);
        return list;
    }

    public void Refresh(bool manual)
    {
        if (manual) AntigravityUsageStore.Shared.RefreshManual();
        else AntigravityUsageStore.Shared.KickRefresh();
    }

    public void NotifyWakeOrNetwork(bool networkRecovered) =>
        AntigravityUsageStore.Shared.NotifyWakeOrNetworkRecovery(networkRecovered);

    public void CancelIfDisabled()
    {
        if (!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Antigravity))
        {
            AntigravityUsageStore.Shared.CancelPending();
        }
    }

    public void OnActivityTick() { }
}
