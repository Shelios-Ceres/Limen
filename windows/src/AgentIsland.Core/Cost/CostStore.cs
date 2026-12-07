using System.Collections.Concurrent;
using System.ComponentModel;
using AgentIsland.Connectors;
using AgentIsland.Core;
using AgentIsland.Model;
using AgentIsland.Usage;

namespace AgentIsland.Cost;

/// A card's token figures and when they were counted. Saved after every scan
/// so a restart shows the last counts at once instead of nothing.
public sealed record TokenTotals(DateTimeOffset AsOf, long Today, long TodayBillable, long Month, long MonthBillable)
{
    /// Two agents' figures as one: the counts add up, dated by the older of
    /// the two, so a stale part never passes for today's.
    public static TokenTotals? Sum(TokenTotals? a, TokenTotals? b) => (a, b) switch
    {
        ({ } x, { } y) => new TokenTotals(x.AsOf < y.AsOf ? x.AsOf : y.AsOf,
            x.Today + y.Today, x.TodayBillable + y.TodayBillable, x.Month + y.Month, x.MonthBillable + y.MonthBillable),
        _ => a ?? b,
    };
}

/// Publishes per-provider cost rollups from the local logs. Scans run in
/// parallel off the UI thread on the shared poll cadence.
public sealed class CostStore : INotifyPropertyChanged
{
    /// The six mutually exclusive model-family buckets (HasCharacter providers).
    /// Declared before Shared so the singleton constructor sees the initialized array.
    public static readonly DisplayProvider[] ModelFamilies =
        DisplayProviders.All.Where(p => p.HasCharacter()).ToArray();

    public static CostStore Shared { get; } = new();

    // Replaced wholesale, never mutated: the drawer reads it from its own UI
    // thread while commits land on the app thread.
    private volatile Dictionary<DisplayProvider, ProviderCostSummary> _summaries = new();
    private volatile Dictionary<DisplayProvider, ProviderCostSummary> _modelSummaries = new();
    private const string TotalsKey = "CostStore.cardTotals.v1";
    internal const string ModelTotalsKey = "CostStore.modelTotals.v1";
    // The last saved figures by provider name, replaced wholesale like
    // _summaries; a provider's live summary wins once its first scan commits.
    private volatile Dictionary<string, TokenTotals> _savedTotals;
    private volatile Dictionary<string, TokenTotals> _savedModelTotals;
    private readonly ConcurrentDictionary<HostId, bool> _everHadNonZeroHost = new();
    private DateTimeOffset? _lastUpdated;
    private DateTimeOffset? _lastModelUpdated;
    private bool _scanning;
    private DateTimeOffset _scanStartedAt;
    private UiTimer? _pollTimer;

    public event PropertyChangedEventHandler? PropertyChanged;

    internal CostStore()
    {
        _summaries = DisplayProviders.All.ToDictionary(p => p, _ => ProviderCostSummary.Empty);
        _modelSummaries = ModelFamilies.ToDictionary(p => p, _ => ProviderCostSummary.Empty);
        _savedTotals = Preferences.Get<Dictionary<string, TokenTotals>>(TotalsKey) ?? new Dictionary<string, TokenTotals>();
        _savedModelTotals = Preferences.Get<Dictionary<string, TokenTotals>>(ModelTotalsKey) ?? new Dictionary<string, TokenTotals>();
        foreach (var host in HostIds.All)
        {
            var providerName = host.ToDisplayProvider().ToString();
            if (_savedTotals.TryGetValue(providerName, out var saved) && HasNonZeroTotals(saved))
            {
                _everHadNonZeroHost[host] = true;
            }
        }
    }

    /// The figures a card shows: the live scan's, or until a provider's first
    /// scan of this run commits, the ones the last run saved.
    public TokenTotals? Totals(DisplayProvider provider)
    {
        var summary = Summary(provider);
        if (summary.AsOf is { } asOf)
        {
            return new TokenTotals(asOf, summary.TodayTokens, summary.TodayBillableTokens,
                summary.MonthTokens, summary.MonthBillableTokens);
        }
        return _savedTotals.TryGetValue(provider.ToString(), out var saved) ? saved : null;
    }

    /// Model-family aggregated totals across all seven host logs (six mutually exclusive buckets).
    /// On a first-run upgrade where CostStore.modelTotals.v1 has not been written yet and the
    /// initial scan has not landed, falls back read-only to legacy CostStore.cardTotals.v1
    /// (folding Cursor into Grok once) so cards never flash "Not scanned yet".
    public TokenTotals? TotalsForModel(DisplayProvider family) =>
        ResolveTotalsForModel(family, SummaryForModel(family.Character()), _savedModelTotals, _savedTotals);

    internal static TokenTotals? ResolveTotalsForModel(
        DisplayProvider family,
        ProviderCostSummary liveSummary,
        IReadOnlyDictionary<string, TokenTotals> savedModelTotals,
        IReadOnlyDictionary<string, TokenTotals> savedHostTotals)
    {
        var canonical = family.Character();
        if (liveSummary.AsOf is { } asOf)
        {
            return new TokenTotals(asOf, liveSummary.TodayTokens, liveSummary.TodayBillableTokens,
                liveSummary.MonthTokens, liveSummary.MonthBillableTokens);
        }
        if (savedModelTotals.TryGetValue(canonical.ToString(), out var savedModel)) return savedModel;
        if (savedModelTotals.Count == 0 && savedHostTotals.Count > 0)
        {
            if (canonical == DisplayProvider.Grok)
            {
                savedHostTotals.TryGetValue(DisplayProvider.Grok.ToString(), out var grok);
                savedHostTotals.TryGetValue(DisplayProvider.Cursor.ToString(), out var cursor);
                return TokenTotals.Sum(grok, cursor);
            }
            return savedHostTotals.TryGetValue(canonical.ToString(), out var savedHost) ? savedHost : null;
        }
        return null;
    }

    /// Combined token totals across all six mutually exclusive model-family buckets.
    /// Guaranteed equal to the sum of the seven host buckets with zero double-counting of Cursor.
    public TokenTotals? TotalModelTotals() => SumDistinctTotals(ModelFamilies.Select(TotalsForModel));

    internal static TokenTotals? SumDistinctTotals(IEnumerable<TokenTotals?> totals)
    {
        TokenTotals? acc = null;
        foreach (var item in totals) acc = TokenTotals.Sum(acc, item);
        return acc;
    }

    private void SaveTotals(IReadOnlySet<DisplayProvider>? committableFamilies, IReadOnlySet<DisplayProvider>? prunedHosts = null)
    {
        // Capture legacy per-family fallback before overwriting _savedTotals, so a first-run upgrade
        // that partially commits healthy families on a single-family fault does not drop skipped families
        // to null while a fresh install with no prior cardTotals.v1 still keeps them honestly null.
        Dictionary<DisplayProvider, TokenTotals>? legacyFallbacks = null;
        if (_savedModelTotals.Count == 0
            && committableFamilies is { Count: > 0 }
            && committableFamilies.Count < ModelFamilies.Length)
        {
            foreach (var family in ModelFamilies)
            {
                if (committableFamilies.Contains(family)) continue;
                if (ResolveTotalsForModel(family, ProviderCostSummary.Empty, _savedModelTotals, _savedTotals) is { } fallback)
                {
                    legacyFallbacks ??= new Dictionary<DisplayProvider, TokenTotals>();
                    legacyFallbacks[family] = fallback;
                }
            }
        }

        var totals = new Dictionary<string, TokenTotals>(_savedTotals);
        var hostChanged = false;
        if (prunedHosts is { Count: > 0 })
        {
            foreach (var pruned in prunedHosts)
            {
                hostChanged |= totals.Remove(pruned.ToString());
            }
        }
        foreach (var provider in DisplayProviders.All)
        {
            if (prunedHosts is not null && prunedHosts.Contains(provider)) continue;
            if (Summary(provider).AsOf is not null && Totals(provider) is { } live)
            {
                var key = provider.ToString();
                if (!totals.TryGetValue(key, out var prev) || prev != live)
                {
                    totals[key] = live;
                    hostChanged = true;
                }
            }
        }
        if (hostChanged)
        {
            _savedTotals = totals;
            Preferences.Set(TotalsKey, totals);
        }

        if (committableFamilies is null || committableFamilies.Count == 0) return;
        var modelTotals = new Dictionary<string, TokenTotals>(_savedModelTotals);
        var modelChanged = false;
        if (legacyFallbacks is not null)
        {
            foreach (var (family, fallback) in legacyFallbacks)
            {
                var key = family.ToString();
                if (!modelTotals.ContainsKey(key))
                {
                    modelTotals[key] = fallback;
                    modelChanged = true;
                }
            }
        }
        foreach (var family in ModelFamilies)
        {
            if (!committableFamilies.Contains(family)) continue;
            if (SummaryForModel(family).AsOf is not null && TotalsForModel(family) is { } live)
            {
                var key = family.ToString();
                if (!modelTotals.TryGetValue(key, out var prev) || prev != live)
                {
                    modelTotals[key] = live;
                    modelChanged = true;
                }
            }
        }
        if (modelChanged)
        {
            _savedModelTotals = modelTotals;
            Preferences.Set(ModelTotalsKey, modelTotals);
        }
    }

    /// One provider's rollup, keyed by DisplayProvider. Empty until its first
    /// scan commits, so a caller never sees null and a provider with no local
    /// log reads as honest zeros rather than a fabricated $0.
    public ProviderCostSummary Summary(DisplayProvider provider) =>
        _summaries.TryGetValue(provider, out var summary) ? summary : ProviderCostSummary.Empty;

    /// One model family's rollup across all seven host logs, keyed by canonical HasCharacter() bucket.
    public ProviderCostSummary SummaryForModel(DisplayProvider family)
    {
        var canonical = family.Character();
        return _modelSummaries.TryGetValue(canonical, out var summary) ? summary : ProviderCostSummary.Empty;
    }

    public ProviderCostSummary Claude => Summary(DisplayProvider.Claude);
    public ProviderCostSummary Codex => Summary(DisplayProvider.Codex);
    public DateTimeOffset? LastUpdated { get => _lastUpdated; private set { _lastUpdated = value; Raise(nameof(LastUpdated)); } }
    public DateTimeOffset? LastModelUpdated { get => _lastModelUpdated; private set { _lastModelUpdated = value; Raise(nameof(LastModelUpdated)); } }

    private void SetSummary(DisplayProvider provider, ProviderCostSummary summary)
    {
        _summaries = new Dictionary<DisplayProvider, ProviderCostSummary>(_summaries) { [provider] = summary };
        // Keep the two named accessors' change notifications so existing
        // subscribers (OverviewPage, report cards) refresh exactly as before;
        // guest tiles ride the LastUpdated notification the commit also raises.
        if (provider == DisplayProvider.Claude) Raise(nameof(Claude));
        else if (provider == DisplayProvider.Codex) Raise(nameof(Codex));
    }

    private void SetModelSummaries(
        IReadOnlyDictionary<DisplayProvider, ProviderCostSummary> modelSummaries,
        IReadOnlySet<DisplayProvider>? families = null)
    {
        var next = new Dictionary<DisplayProvider, ProviderCostSummary>(_modelSummaries);
        foreach (var family in ModelFamilies)
        {
            if (families is not null && !families.Contains(family)) continue;
            if (modelSummaries.TryGetValue(family, out var summary)) next[family] = summary;
        }
        _modelSummaries = next;
    }

    /// Resolves the effective model identifier used to route a TokenEvent to its single
    /// mutually exclusive model family. Prefers PricedAs (expanding Kimi's background memory
    /// runs and connected external models to their real underlying model) and optionally
    /// normalizes Kimi config.toml aliases.
    internal static string ResolveRoutingModel(TokenEvent tokenEvent, IReadOnlyDictionary<string, string>? kimiRoutes = null)
    {
        var candidate = !string.IsNullOrEmpty(tokenEvent.PricedAs) ? tokenEvent.PricedAs : tokenEvent.Model;
        if (tokenEvent.Provider == TriggerTool.Kimi && kimiRoutes is { Count: > 0 })
        {
            if (kimiRoutes.TryGetValue(candidate, out var mapped) && !string.IsNullOrEmpty(mapped))
                return mapped;
            if (!string.IsNullOrEmpty(tokenEvent.Model)
                && !string.Equals(candidate, tokenEvent.Model, StringComparison.OrdinalIgnoreCase)
                && ModelFamilyRouter.FamilyOf(candidate) is null
                && kimiRoutes.TryGetValue(tokenEvent.Model, out var modelMapped)
                && !string.IsNullOrEmpty(modelMapped))
            {
                return modelMapped;
            }
        }
        return candidate;
    }

    /// Single-valued mutually exclusive family classifier: every TokenEvent lands in
    /// exactly one HasCharacter() bucket (Claude / Codex / Antigravity / Grok / Kimi / DeepSeek).
    internal static DisplayProvider RouteEventFamily(TokenEvent tokenEvent, IReadOnlyDictionary<string, string>? kimiRoutes = null)
    {
        var effectiveModel = ResolveRoutingModel(tokenEvent, kimiRoutes);
        return ModelFamilyRouter.Route(tokenEvent.Provider, effectiveModel);
    }

    /// Merges friendly model display names across hosts so cross-host models retain readable names.
    internal static IReadOnlyDictionary<string, string> MergeModelNames(params IReadOnlyDictionary<string, string>[] maps)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var map in maps)
        {
            foreach (var (key, value) in map)
            {
                if (!string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(value)) merged[key] = value;
            }
        }
        return merged;
    }

    /// Pure single-scan dual projection: produces both the 7 host-bucket summaries and
    /// the 6 mutually exclusive model-family summaries from the exact same TokenEvent lists,
    /// guaranteeing mathematical conservation across Today/Month tokens and dollars.
    internal static (Dictionary<DisplayProvider, ProviderCostSummary> HostSummaries, Dictionary<DisplayProvider, ProviderCostSummary> ModelSummaries) Project(
        IReadOnlyDictionary<DisplayProvider, IReadOnlyList<TokenEvent>> hostEvents,
        DateTimeOffset now,
        IReadOnlyDictionary<string, string>? kimiRoutes = null,
        IReadOnlyDictionary<DisplayProvider, IReadOnlyDictionary<string, string>>? hostModelNames = null,
        IReadOnlyDictionary<string, string>? mergedModelNames = null,
        TimeZoneInfo? zone = null)
    {
        var hosts = new Dictionary<DisplayProvider, ProviderCostSummary>();
        var familyBuckets = ModelFamilies.ToDictionary(f => f, _ => new List<TokenEvent>());

        foreach (var provider in DisplayProviders.All)
        {
            var events = hostEvents.TryGetValue(provider, out var list) ? list : Array.Empty<TokenEvent>();
            var summary = CostSummarizer.Summarize(events, now, zone);
            if (hostModelNames is not null && hostModelNames.TryGetValue(provider, out var names) && names.Count > 0)
            {
                summary = summary with { ModelNames = names };
            }
            hosts[provider] = summary;

            foreach (var tokenEvent in events)
            {
                var family = RouteEventFamily(tokenEvent, kimiRoutes);
                familyBuckets[family].Add(tokenEvent);
            }
        }

        var sharedNames = mergedModelNames ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var models = new Dictionary<DisplayProvider, ProviderCostSummary>();
        foreach (var family in ModelFamilies)
        {
            models[family] = CostSummarizer.Summarize(familyBuckets[family], now, zone) with { ModelNames = sharedNames };
        }
        return (hosts, models);
    }

    /// 拍片用（AGENTISLAND_DEBUG_USAGE_SHOTS）：直接放进几份假的汇总，不扫描日志、不存盘。
    internal void DebugCommit(IReadOnlyDictionary<DisplayProvider, ProviderCostSummary> summaries)
    {
        foreach (var (provider, summary) in summaries) SetSummary(provider, summary);
        var modelNext = new Dictionary<DisplayProvider, ProviderCostSummary>(_modelSummaries);
        foreach (var family in ModelFamilies)
        {
            if (summaries.TryGetValue(family, out var summary)) modelNext[family] = summary;
        }
        _modelSummaries = modelNext;
        var stamp = DateTimeOffset.Now;
        LastUpdated = stamp;
        LastModelUpdated = stamp;
    }

    /// 拍片用：用同一批原始事件走同源双投影提交宿主与模型家族汇总，不扫描日志、不存盘。
    internal void DebugCommitEvents(
        IReadOnlyDictionary<DisplayProvider, IReadOnlyList<TokenEvent>> hostEvents,
        DateTimeOffset now,
        IReadOnlyDictionary<DisplayProvider, IReadOnlyDictionary<string, string>>? hostModelNames = null,
        IReadOnlyDictionary<string, string>? kimiRoutes = null)
    {
        var merged = hostModelNames is null
            ? MergeModelNames(AntigravityLogReader.ModelNames())
            : MergeModelNames(hostModelNames.Values.Append(AntigravityLogReader.ModelNames()).ToArray());
        var (hosts, models) = Project(hostEvents, now, kimiRoutes, hostModelNames, merged);
        foreach (var (provider, summary) in hosts) SetSummary(provider, summary);
        SetModelSummaries(models);
        LastUpdated = now;
        LastModelUpdated = now;
    }

    public void StartAutoRefresh()
    {
        Refresh();
        _pollTimer?.Stop();
        _pollTimer = new UiTimer
        {
            Interval = TimeSpan.FromSeconds(RefreshIntervalStore.Shared.Seconds),
        };
        _pollTimer.Tick += (_, _) => Refresh();
        _pollTimer.Start();
        RefreshIntervalStore.Shared.PropertyChanged += (_, _) =>
        {
            if (_pollTimer is { } timer)
            {
                timer.Interval = TimeSpan.FromSeconds(RefreshIntervalStore.Shared.Seconds);
            }
        };
    }

    internal static bool HasNonZeroTotals(TokenTotals? totals) =>
        totals is not null && (totals.Today > 0 || totals.TodayBillable > 0 || totals.Month > 0 || totals.MonthBillable > 0);

    /// Distinguishes a benign "Cursor is not installed / was uninstalled / only ever had zero totals"
    /// (FileNotFoundException with no db on disk, and either no storage directory or no prior non-zero
    /// Cursor ledger) from a genuine read failure (SqliteException/IOException, db present on disk, or
    /// storage directory still present with previously recorded non-zero Cursor usage).
    internal static bool IsCursorScanClean(
        bool cursorSucceeded,
        Exception? cursorException,
        bool cursorDbExists,
        bool cursorStorageDirExists,
        bool everHadNonZeroCursor,
        bool hasSavedNonZeroCursorTotals)
    {
        if (cursorSucceeded) return true;
        if (cursorException?.GetBaseException() is not FileNotFoundException || cursorDbExists) return false;
        if (!cursorStorageDirExists) return true;
        return !everHadNonZeroCursor && !hasSavedNonZeroCursorTotals;
    }

    /// Determines which model-family buckets can be safely committed and persisted in this scan.
    /// Cursor events route exclusively to DisplayProvider.Grok, so a Cursor-only failure skips only
    /// Grok while allowing the other five model families to refresh normally.
    internal static IReadOnlySet<DisplayProvider> ResolveCommittableModelFamilies(bool nonCursorClean, bool cursorClean)
    {
        if (!nonCursorClean) return new HashSet<DisplayProvider>();
        if (cursorClean) return new HashSet<DisplayProvider>(ModelFamilies);
        return new HashSet<DisplayProvider>(ModelFamilies.Where(f => f != DisplayProvider.Grok));
    }

    /// Determines which model-family buckets can be safely committed and persisted from
    /// any set of ITokenLedgerSource scan results: ModelFamilyIds.All minus AffectedFamilies
    /// of every Faulted source, so a single-family fault never blocks unrelated buckets.
    internal static HashSet<ModelFamilyId> ResolveCommittableFamilies(
        IEnumerable<(ITokenLedgerSource Source, LedgerScanResult Result)> results)
    {
        var committable = new HashSet<ModelFamilyId>(ModelFamilyIds.All);
        foreach (var (source, result) in results)
        {
            if (result.Status == LedgerScanStatus.Faulted)
            {
                committable.ExceptWith(source.AffectedFamilies);
            }
        }
        return committable;
    }

    public void Refresh() => _ = RefreshAsync();

    internal Task RefreshAsync() => RefreshAsync(sources: null);

    internal Task RefreshAsync(IReadOnlyList<ITokenLedgerSource>? sources)
    {
        // The in-flight latch gets a 10-minute wedge escape (macOS 28c9b4c):
        // one scan that never completes must not freeze cost data for the
        // process lifetime — panel numbers were observed stuck six hours
        // behind a hung latch.
        if (_scanning && DateTimeOffset.Now - _scanStartedAt < TimeSpan.FromMinutes(10)) return Task.CompletedTask;
        _scanning = true;
        _scanStartedAt = DateTimeOffset.Now;
        var now = DateTimeOffset.Now;
        var lookback = CostSummarizer.YearHistoryDays(now);
        var activeSources = sources ?? HostRegistry.LedgerSources;

        var scanTasks = activeSources.Select(source =>
        {
            var providerKey = source.HostId.ToDisplayProvider().ToString();
            var hasSavedNonZero = _savedTotals.TryGetValue(providerKey, out var saved) && HasNonZeroTotals(saved);
            var context = new LedgerScanContext(
                _everHadNonZeroHost.TryGetValue(source.HostId, out var had) && had,
                hasSavedNonZero);
            var task = Task.Run(() => CoreProfile.Time(
                $"cost scan {source.HostId.RawValue()}",
                () => SafeScan(source, lookback, context)));
            return (Source: source, Task: task);
        }).ToArray();

        return Task.WhenAll(scanTasks.Select(item => item.Task)).ContinueWith(allTask =>
        {
            // Observe aggregate and individual task exceptions defensively so GC finalization
            // can never fire TaskScheduler.UnobservedTaskException.
            _ = allTask.Exception;
            var results = new List<(ITokenLedgerSource Source, LedgerScanResult Result)>(scanTasks.Length);
            foreach (var (source, task) in scanTasks)
            {
                var taskError = task.Exception;
                var result = task.IsCompletedSuccessfully
                    ? task.Result
                    : new LedgerScanResult(LedgerScanStatus.Faulted, Array.Empty<TokenEvent>(), taskError?.GetBaseException());
                results.Add((source, result));
            }

            var committableFamilies = ResolveCommittableFamilies(results)
                .Select(f => f.ToDisplayProvider())
                .ToHashSet();

            Dictionary<DisplayProvider, ProviderCostSummary>? hosts = null;
            Dictionary<DisplayProvider, ProviderCostSummary>? models = null;
            try
            {
                var hostEvents = DisplayProviders.All.ToDictionary(
                    p => p,
                    _ => (IReadOnlyList<TokenEvent>)Array.Empty<TokenEvent>());
                var hostNames = new Dictionary<DisplayProvider, IReadOnlyDictionary<string, string>>();
                var nameMaps = new List<IReadOnlyDictionary<string, string>>();
                IReadOnlyDictionary<string, string>? kimiRoutes = null;

                foreach (var (source, result) in results)
                {
                    var provider = source.HostId.ToDisplayProvider();
                    if (result.Status == LedgerScanStatus.Ok)
                    {
                        hostEvents[provider] = result.Events;
                    }
                    var names = source.ModelNames();
                    if (names.Count > 0)
                    {
                        hostNames[provider] = names;
                        nameMaps.Add(names);
                    }
                    if (source.HostId == HostId.Kimi && source.RoutedModels() is { } routes)
                    {
                        kimiRoutes = routes;
                    }
                }

                var mergedNames = MergeModelNames(nameMaps.ToArray());
                (hosts, models) = Project(hostEvents, now, kimiRoutes, hostNames, mergedNames);
            }
            catch (Exception error)
            {
                CoreLog.Error(error, "CostStore projection");
            }

            return UiThread.InvokeAsync(() =>
            {
                try
                {
                    if (hosts is not null)
                    {
                        var anyHostCommitted = false;
                        var prunedHosts = new HashSet<DisplayProvider>();
                        foreach (var (source, result) in results)
                        {
                            var provider = source.HostId.ToDisplayProvider();
                            if (result.Status == LedgerScanStatus.Ok)
                            {
                                SetSummary(provider, hosts[provider]);
                                if (result.Events.Count > 0) _everHadNonZeroHost[source.HostId] = true;
                                anyHostCommitted = true;
                            }
                            else if (result.Status == LedgerScanStatus.Unavailable && result.PruneSavedHostTotals)
                            {
                                SetSummary(provider, ProviderCostSummary.Empty);
                                _everHadNonZeroHost[source.HostId] = false;
                                prunedHosts.Add(provider);
                            }
                        }
                        var modelCommitted = committableFamilies.Count > 0 && models is not null;
                        if (modelCommitted) SetModelSummaries(models!, committableFamilies);
                        SaveTotals(modelCommitted ? committableFamilies : null, prunedHosts);
                        var committedAt = DateTimeOffset.Now;
                        if (modelCommitted) LastModelUpdated = committedAt;
                        if (anyHostCommitted || modelCommitted) LastUpdated = committedAt;
                    }
                }
                finally
                {
                    _scanning = false;
                }
            });
        }).Unwrap();
    }

    private static LedgerScanResult SafeScan(ITokenLedgerSource source, int lookbackDays, LedgerScanContext context)
    {
        try
        {
            return source.Scan(lookbackDays, context);
        }
        catch (Exception error)
        {
            return new LedgerScanResult(LedgerScanStatus.Faulted, Array.Empty<TokenEvent>(), error);
        }
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
