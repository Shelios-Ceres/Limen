using System.Globalization;
using System.Text.Json;
using AgentIsland.Connectors;
using AgentIsland.Core;
using AgentIsland.Cost;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.Usage;

namespace AgentIsland.Bridge;

/// What the Mac Settings window reads and changes: the Windows five pages' data
/// (Models, Sources, Usage & cost, Drawer, General), as JSON. Every text is chosen
/// here, in the app's language, so the Swift side holds no copy of the strings.
public static class SettingsApi
{
    private static readonly DisplayProvider[] SourceOrder =
    {
        DisplayProvider.Antigravity,
        DisplayProvider.Claude,
        DisplayProvider.Codex,
        DisplayProvider.Kimi,
        DisplayProvider.DeepSeek,
        DisplayProvider.Grok,
        DisplayProvider.Cursor,
    };

    // Test seams (strictly internal, cleared by ResetForTests).
    internal static Func<DisplayProvider, ProviderCostSummary>? SummaryForModelOverride { get; set; }
    internal static Func<DisplayProvider, TokenTotals?>? TotalsForModelOverride { get; set; }
    internal static Func<DateTimeOffset?>? LastModelUpdatedOverride { get; set; }
    internal static Func<DateTimeOffset>? ClockOverride { get; set; }

    internal static void ResetForTests()
    {
        SummaryForModelOverride = null;
        TotalsForModelOverride = null;
        LastModelUpdatedOverride = null;
        ClockOverride = null;
    }

    private static ProviderCostSummary SummaryForModel(DisplayProvider provider) =>
        SummaryForModelOverride?.Invoke(provider) ?? CostStore.Shared.SummaryForModel(provider);

    private static TokenTotals? TotalsForModel(DisplayProvider provider) =>
        TotalsForModelOverride is not null ? TotalsForModelOverride(provider) : CostStore.Shared.TotalsForModel(provider);

    private static DateTimeOffset? LastModelUpdated() =>
        LastModelUpdatedOverride is not null ? LastModelUpdatedOverride() : CostStore.Shared.LastModelUpdated;

    private static DateTimeOffset NowLocal() => (ClockOverride?.Invoke() ?? DateTimeOffset.Now).ToLocalTime();

    private static IDisposable? English(JsonElement request) =>
        request.TryGetProperty("english", out var value) && value.ValueKind == JsonValueKind.True ? L10n.English() : null;

    /// {"method":"tr","keys":["Models",…],"english":false}: each key in the app's language.
    public static string Tr(JsonElement request)
    {
        using var english = English(request);
        return Json.Write(json =>
        {
            json.WriteStartObject("strings");
            if (request.TryGetProperty("keys", out var keys) && keys.ValueKind == JsonValueKind.Array)
            {
                foreach (var key in keys.EnumerateArray())
                {
                    if (key.GetString() is { } text) json.WriteString(text, L10n.Tr(text));
                }
            }
            json.WriteEndObject();
            json.WriteBoolean("chinese", L10n.IsChinese);
        });
    }

    public static string Settings(JsonElement request)
    {
        using var english = English(request);
        var store = DrawerStore.Shared;
        var visibility = ProviderVisibilityStore.Shared;
        var utcNow = AppModel.NowUtc();
        var quotaInput = AppModel.CurrentQuotaInput(utcNow);
        var sessions = AppModel.CurrentSessions();
        var presence = AppModel.PresenceSnapshot();
        var requested = RoutedActivity.VisibleCharacters(
            store.Order,
            visibility.IsShown,
            store.IsModelHidden,
            sessions,
            presence,
            utcNow,
            p => StatusTaskRows.HasLinkedCrossHostQuota(p, quotaInput),
            store.IsModelPinned);
        var lineup = DrawerVisibility.Lineup(store.Order, p => requested.TryGetValue(p, out var on) && on);
        var latestSessions = AppModel.LatestSessions(sessions).ToList();
        var orderedSources = SourceOrder.OrderByDescending(visibility.IsDetected).ToList();

        return Json.Write(json =>
        {
            json.WriteStartObject("drawer");
            json.WriteString("theme", store.Theme == CharacterTheme.Pixel ? "pixel" : "classic");
            json.WriteBoolean("speech", store.SpeechBubbles);
            json.WriteBoolean("showReplyPreview", store.ShowReplyPreview);
            json.WriteString("side", store.Side == DrawerSide.Right ? "right" : "left");
            json.WriteNumber("offset", store.Offset);
            json.WriteBoolean("locked", store.Locked);
            json.WriteNumber("fps", store.FrameRate);
            json.WriteBoolean("saveBattery", store.SaveBattery);
            json.WriteBoolean("overFullscreen", store.ShowOverFullscreen);
            json.WriteString("display", IslandTargetDisplayStore.Shared.Choice);
            json.WriteEndObject();

            json.WriteStartObject("quota");
            json.WriteNumber("interval", RefreshIntervalStore.Shared.Seconds);
            json.WriteStartArray("presets");
            foreach (var preset in RefreshIntervalStore.Presets) json.WriteNumberValue(preset);
            json.WriteEndArray();
            json.WriteBoolean("showsRemaining", QuotaDisplayModeStore.Shared.ShowsRemaining);
            json.WriteString("tokenMode", TokenCountModeStore.Shared.Mode == TokenCountMode.Billable ? "billable" : "all");
            json.WriteString("tokenModeLabel", TokenDisplayText.ModeLabel(TokenCountModeStore.Shared.Mode));
            json.WriteEndObject();

            json.WriteString("language", AppLanguageStore.Load() switch
            {
                L10n.Language.English => "en",
                L10n.Language.SimplifiedChinese => "zh",
                _ => "auto",
            });
            json.WriteBoolean("chinese", L10n.IsChinese);

            // Six model-family cards (Models page)
            json.WriteStartArray("models");
            foreach (var (provider, shown) in lineup)
            {
                WriteModelEntry(json, provider, shown, store.Theme, latestSessions, quotaInput, utcNow);
            }
            json.WriteEndArray();

            // Seven host source cards (Sources page)
            json.WriteStartArray("sources");
            foreach (var provider in orderedSources)
            {
                WriteSourceEntry(json, provider, store.Theme, visibility);
            }
            json.WriteEndArray();

            json.WriteStartObject("hooks");
            json.WriteBoolean("claude", ClaudeHooks.IsInstalled());
            json.WriteBoolean("grok", GrokHooks.IsInstalled());
            json.WriteBoolean("grokConflict", GrokHooks.Conflicts());
            json.WriteEndObject();

            json.WriteBoolean("kimiMail", true);
        });
    }

    private static void WriteModelEntry(
        Utf8JsonWriter json,
        DisplayProvider provider,
        bool shown,
        CharacterTheme theme,
        List<ScannedSession> latestSessions,
        QuotaPoolInput quotaInput,
        DateTimeOffset utcNow)
    {
        var canonical = provider.Character();
        var nativeDetected = ProviderVisibilityStore.Shared.IsDetected(canonical);
        var quota = StatusTaskRows.ResolveQuota(canonical, quotaInput);
        var linkedQuota = quota is { Sources.Count: > 0 } ? FormatQuotaSummary(quota) : null;
        var tokens = TotalsForModelOverride is not null
            ? FormatTokens(TotalsForModel(canonical), TokenCountModeStore.Shared.Mode, utcNow)
            : StatusCards.TokensForModel(canonical);
        var showTokens = tokens is not null && (nativeDetected || HasDisplayableTokens(tokens));

        var routed = latestSessions
            .Where(s => ModelFamilyRouter.Route(s.Tool, s.Model) == canonical)
            .OrderByDescending(SessionPriority)
            .ThenByDescending(s => s.Modified)
            .ToList();
        var (phase, detail) = AppModel.PhaseOf(canonical);
        var rest = AppModel.RestOf(canonical);
        var phaseLabel = DrawerLooks.CardPhase(phase, rest is not null, theme);
        var activityParts = new List<string> { phaseLabel };
        if (rest is { } why)
        {
            var restDetail = AppModel.RestDetail(why, canonical, quotaInput, utcNow);
            if (RoutedActivity.ShouldAppendRestDetail(phaseLabel, restDetail))
                activityParts.Add(restDetail);
        }
        else if (detail is { Length: > 0 } shownDetail)
        {
            activityParts.Add(shownDetail);
        }

        var lead = routed.FirstOrDefault();
        if (lead is not null)
        {
            activityParts.Add(ProviderIdentity.HostDisplayName(lead.Tool));
        }

        var costs = SummaryForModel(canonical);
        if (costs.RecentModels.FirstOrDefault(m =>
            m.Model != KimiLogReader.MemoryModel
            && !string.Equals(m.Model, "cursor", StringComparison.OrdinalIgnoreCase)) is { } recentModel)
        {
            activityParts.Add(costs.NameOf(recentModel.Model));
        }

        if (lead is not null)
        {
            if (Project(lead.Cwd) is { } project) activityParts.Add(project);
            activityParts.Add(L10n.TrFormat("active {0}", Formatting.RelativeAgo(utcNow - lead.Modified, L10n.IsChinese)));
        }
        var activity = string.Join("  ·  ", activityParts);

        var headerParts = new List<string>();
        if (phase != AgentPhase.Idle && rest is null)
        {
            headerParts.Add(phaseLabel);
            if (lead is not null) headerParts.Add(ProviderIdentity.HostDisplayName(lead.Tool));
        }
        if (linkedQuota is not null)
        {
            headerParts.Add(linkedQuota);
        }
        else if (headerParts.Count == 0)
        {
            if (tokens is not null && HasDisplayableTokens(tokens))
            {
                headerParts.Add($"{tokens.Today} · {tokens.Month}");
            }
            else
            {
                headerParts.Add(L10n.Tr(nativeDetected
                    ? "Local sessions only — no quota to sync"
                    : "Available via other hosts"));
            }
        }
        var status = string.Join("  ·  ", headerParts);

        var worn = LookCatalog.Of(theme, canonical);
        json.WriteStartObject();
        json.WriteString("id", canonical.RawValue());
        json.WriteString("name", ProviderIdentity.ModelDisplayName(canonical));
        json.WriteBoolean("shown", shown);
        json.WriteBoolean("nativeDetected", nativeDetected);
        json.WriteString("status", status);
        json.WriteString("activity", activity);
        if (linkedQuota is not null) json.WriteString("linkedQuota", linkedQuota);
        json.WriteNumber("accent", ProviderIdentity.Accent(canonical));
        json.WriteNumber("swatch", worn.Swatch);
        json.WriteBoolean("defaultLook", worn == LookCatalog.For(theme, canonical)[0]);
        json.WriteBoolean("hasMultipleLooks", LookCatalog.For(theme, canonical).Count > 1);
        if (showTokens && tokens is not null)
        {
            json.WriteStartObject("tokens");
            json.WriteString("label", tokens.Label);
            json.WriteString("today", tokens.Today);
            json.WriteString("todayNumber", tokens.TodayNumber);
            json.WriteString("month", tokens.Month);
            json.WriteString("monthNumber", tokens.MonthNumber);
            json.WriteEndObject();
        }
        json.WriteStartObject("look");
        json.WriteString("pixel", LookCatalog.Of(CharacterTheme.Pixel, canonical).Id);
        json.WriteString("classic", LookCatalog.Of(CharacterTheme.Classic, canonical).Id);
        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void WriteSourceEntry(
        Utf8JsonWriter json,
        DisplayProvider provider,
        CharacterTheme theme,
        ProviderVisibilityStore visibility)
    {
        var report = AgentReports.ForHost(provider);
        var connector = HostRegistry.For(provider);
        var canSignIn = connector.SignInCapability is not null;
        var canRefresh = connector.QuotaSource is not null;
        var worn = LookCatalog.Of(theme, provider.Character());

        json.WriteStartObject();
        json.WriteString("id", provider.RawValue());
        json.WriteString("name", ProviderIdentity.HostDisplayName(provider));
        json.WriteBoolean("detected", report.Detected);
        if (report.Plan is { } plan) json.WriteString("plan", plan);
        json.WriteString("status", report.Status);
        if (report.Warning is { } warning) json.WriteString("warning", warning);
        if (report.Note is { } note) json.WriteString("note", note);
        json.WriteBoolean("canSignIn", canSignIn);
        json.WriteBoolean("signedIn", report.Detected && report.SignIn != SignInOffer.Available);
        json.WriteString("signIn", report.SignIn.ToString().ToLowerInvariant());
        json.WriteString("signInHint", report.SignInHint);
        json.WriteBoolean("canRefresh", canRefresh);
        json.WriteBoolean("refreshEnabled", report.Detected && visibility.IsShown(provider));
        json.WriteBoolean("hasHook", provider is DisplayProvider.Claude or DisplayProvider.Grok);
        json.WriteBoolean("hookInstalled", provider == DisplayProvider.Claude ? ClaudeHooks.IsInstalled()
            : provider == DisplayProvider.Grok && GrokHooks.IsInstalled());
        json.WriteBoolean("hookConflict", provider == DisplayProvider.Grok && GrokHooks.Conflicts());
        json.WriteNumber("accent", ProviderIdentity.Accent(provider));
        json.WriteNumber("swatch", worn.Swatch);
        json.WriteBoolean("defaultLook", worn == LookCatalog.For(theme, provider.Character())[0]);
        WriteMeters(json, report.Meters);
        json.WriteEndObject();
    }

    private static void WriteMeters(Utf8JsonWriter json, IReadOnlyList<StatusMeter> meters)
    {
        json.WriteStartArray("meters");
        foreach (var meter in meters)
        {
            json.WriteStartObject();
            json.WriteString("label", meter.Label);
            json.WriteString("title", MeterTitle(meter.Label));
            json.WriteString("value", meter.Value);
            if (meter.Shown is { } fraction && double.IsFinite(fraction)) json.WriteNumber("shown", fraction);
            if (meter.Used is { } used && double.IsFinite(used)) json.WriteNumber("used", used);
            if (meter.Resets is { } resets) json.WriteString("resets", resets);
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }

    private static string FormatQuotaSummary(StatusQuota quota)
    {
        var entries = new List<string>(quota.Sources.Count);
        foreach (var source in quota.Sources)
        {
            var label = string.IsNullOrWhiteSpace(source.SourceLabel) ? "" : source.SourceLabel + " ";
            entries.Add($"{label}{source.Text}");
        }
        return string.Join("  ·  ", entries);
    }

    private static bool HasDisplayableTokens(StatusTokens? tokens) =>
        tokens is not null
        && (IsPositiveTokenNumber(tokens.TodayNumber) || IsPositiveTokenNumber(tokens.MonthNumber));

    private static bool IsPositiveTokenNumber(string? number) =>
        !string.IsNullOrWhiteSpace(number) && number != "0" && number != "—";

    private static int SessionPriority(ScannedSession session) =>
        session.PendingPrompt is not null ? 4 : session.Status switch
        {
            ActivityState.NetworkTrouble or ActivityState.AuthRequired => 3,
            ActivityState.Working => 2,
            ActivityState.NeedsYou => 1,
            _ => 0,
        };

    private static StatusTokens FormatTokens(TokenTotals? totals, TokenCountMode mode, DateTimeOffset now)
    {
        if (totals is null) return new StatusTokens(L10n.Tr("Tokens"), L10n.Tr("Not scanned yet"), "", "—", "");
        var billable = mode == TokenCountMode.Billable;
        var counted = totals.AsOf.ToLocalTime();
        var local = now.ToLocalTime();
        var today = counted.Date == local.Date
            ? Formatting.CompactTokens(billable ? totals.TodayBillable : totals.Today)
            : "—";
        var month = counted.Year == local.Year && counted.Month == local.Month
            ? Formatting.CompactTokens(billable ? totals.MonthBillable : totals.Month)
            : "—";
        return new StatusTokens(
            L10n.Tr("Tokens"),
            $"{L10n.Tr("today")} {today}", today,
            L10n.TrFormat("{0} this month", month), month);
    }

    private static string? Project(string cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return null;
        var trimmed = cwd.TrimEnd('\\', '/');
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? trimmed : name;
    }

    /// What a window is called on the Sources / Usage page (SourceSection.MeterTitle).
    private static string MeterTitle(string label) => label switch
    {
        _ when label == L10n.Tr("5h") => L10n.Tr("5-hour window"),
        _ when label == L10n.Tr("Week") => L10n.Tr("Weekly window"),
        _ when label == L10n.Tr("24h") => L10n.Tr("Daily window"),
        _ when label == L10n.Tr("Month") => L10n.Tr("Monthly window"),
        _ => label,
    };

    /// One change: {"method":"set", …}. Each present field is applied.
    ///   language: "auto" | "en" | "zh"; interval: 300 | 900 | 1800; showsRemaining: bool;
    ///   tokenMode: "all" | "billable"
    public static string Set(JsonElement request)
    {
        foreach (var property in request.EnumerateObject())
        {
            switch (property.Name)
            {
                case "language":
                    var language = property.Value.GetString() switch
                    {
                        "en" => L10n.Language.English,
                        "zh" => L10n.Language.SimplifiedChinese,
                        _ => L10n.Language.Auto,
                    };
                    AppLanguageStore.Save(language);
                    L10n.Current = language;
                    break;
                case "interval": RefreshIntervalStore.Shared.Seconds = property.Value.GetInt32(); break;
                case "showsRemaining": QuotaDisplayModeStore.Shared.ShowsRemaining = property.Value.GetBoolean(); break;
                case "tokenMode": TokenCountModeStore.Shared.Mode = property.Value.GetString() == "billable" ? TokenCountMode.Billable : TokenCountMode.All; break;
                case "showReplyPreview": DrawerStore.Shared.ShowReplyPreview = property.Value.GetBoolean(); break;
            }
        }
        return Json.Write(json => json.WriteBoolean("ok", true));
    }

    /// {"method":"agent","action":…,"id":"claude", …}
    ///   signIn · refresh · hook (on)
    public static string Agent(JsonElement request)
    {
        var action = request.TryGetProperty("action", out var a) ? a.GetString() : null;
        var provider = request.TryGetProperty("id", out var id) ? DisplayProviders.Parse(id.GetString()) : null;
        var on = request.TryGetProperty("on", out var o) && o.ValueKind == JsonValueKind.True;
        string? error = null;
        var done = true;
        switch (action)
        {
            case "signIn": done = provider is { } who && AgentReports.StartSignIn(who); break;
            case "refresh":
                if (provider is { } p) AgentReports.RefreshNow(p);
                else done = false;
                break;
            case "hook":
                error = provider == DisplayProvider.Claude ? ClaudeHooks.SetInstalled(on)
                    : provider == DisplayProvider.Grok ? GrokHooks.SetInstalled(on)
                    : "no hook for this agent";
                done = error is null;
                break;
            default: return Json.Write(json => json.WriteString("error", $"unknown action '{action}'"));
        }
        return Json.Write(json =>
        {
            json.WriteBoolean("ok", done);
            if (error is not null) json.WriteString("error", error);
        });
    }

    /// The Usage & cost page, six mutually exclusive model-family buckets from
    /// CostStore.SummaryForModel + LastModelUpdated (zero manual Cursor patching).
    public static string Usage(JsonElement request)
    {
        using var english = English(request);
        var billable = TokenCountModeStore.Shared.Mode == TokenCountMode.Billable;
        var localNow = NowLocal();
        var visibility = ProviderVisibilityStore.Shared;
        var order = DrawerStore.Shared.Order.Where(p => p.HasCharacter()).ToList();

        return Json.Write(json =>
        {
            json.WriteBoolean("billable", billable);
            if (LastModelUpdated() is { } updated)
            {
                json.WriteString("scannedAgo", Formatting.RelativeAgo(localNow - updated.ToLocalTime(), L10n.IsChinese));
            }
            json.WriteString("zone", TokenDisplayText.TimeZoneLabel(localNow));
            json.WriteString("pricesAsOf", Pricing.TableDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

            json.WriteStartArray("models");
            foreach (var provider in order)
            {
                WriteUsageModel(json, provider, billable, localNow);
            }
            json.WriteEndArray();

            // Official quota cards for detected hosts (matches Windows Usage & cost QuotaSection).
            json.WriteStartArray("quotas");
            var theme = DrawerStore.Shared.Theme;
            foreach (var host in SourceOrder)
            {
                if (HostRegistry.For(host).QuotaSource is null) continue;
                var report = AgentReports.ForHost(host);
                if (!report.Detected) continue;
                var worn = LookCatalog.Of(theme, host.Character());
                json.WriteStartObject();
                json.WriteString("id", host.RawValue());
                json.WriteString("name", ProviderIdentity.HostDisplayName(host));
                if (report.Plan is { } plan) json.WriteString("plan", plan);
                json.WriteString("status", report.Status);
                if (report.Warning is { } warning) json.WriteString("warning", warning);
                if (report.Note is { } note) json.WriteString("note", note);
                json.WriteNumber("swatch", worn.Swatch);
                json.WriteBoolean("defaultLook", worn == LookCatalog.For(theme, host.Character())[0]);
                WriteMeters(json, report.Meters);
                json.WriteEndObject();
            }
            json.WriteEndArray();
        });
    }

    private static void WriteUsageModel(Utf8JsonWriter json, DisplayProvider provider, bool billable, DateTimeOffset localNow)
    {
        var summary = SummaryForModel(provider);
        var cached = summary.AsOf is null ? TotalsForModel(provider) : null;
        var cachedLocal = cached?.AsOf.ToLocalTime();
        var cachedToday = cached is not null && cachedLocal!.Value.Date == localNow.Date;
        var cachedMonth = cached is not null && cachedLocal!.Value.Year == localNow.Year && cachedLocal.Value.Month == localNow.Month;
        var hasFreshCached = cached is not null && HasFreshCachedTokens(cached, localNow);

        var scanned = summary.AsOf is not null;
        var cachedOnly = !scanned && (cachedToday || cachedMonth);
        var staleToday = scanned && summary.AsOf!.Value.ToLocalTime().Date != localNow.Date;
        var staleMonth = scanned && (summary.AsOf!.Value.ToLocalTime().Year != localNow.Year
            || summary.AsOf!.Value.ToLocalTime().Month != localNow.Month);
        var hasHistory = scanned
            ? (summary.DailyHistory.Count > 0 || summary.MonthTokens > 0 || summary.TodayTokens > 0)
            : hasFreshCached;
        var hasLiveSpend = scanned && !staleToday;

        var shown = hasHistory
            || (!DrawerStore.Shared.IsModelHidden(provider)
                && (ProviderVisibilityStore.Shared.IsShown(provider) || DrawerStore.Shared.IsModelPinned(provider)));

        var wornLook = LookCatalog.Of(DrawerStore.Shared.Theme, provider);
        json.WriteStartObject();
        json.WriteString("id", provider.RawValue());
        json.WriteString("name", ProviderIdentity.ModelDisplayName(provider));
        json.WriteBoolean("shown", shown);
        json.WriteNumber("accent", ProviderIdentity.Accent(provider));
        json.WriteNumber("swatch", wornLook.Swatch);
        json.WriteBoolean("defaultLook", wornLook == LookCatalog.For(DrawerStore.Shared.Theme, provider)[0]);
        json.WriteString("look", wornLook.Id);
        json.WriteBoolean("dollars", true);
        json.WriteBoolean("scanned", scanned);
        json.WriteBoolean("cachedOnly", cachedOnly);
        json.WriteBoolean("stale", staleToday);
        json.WriteBoolean("hasLiveSpend", hasLiveSpend);
        json.WriteBoolean("hasHistory", hasHistory);

        // Today period
        if (scanned && !staleToday)
        {
            WritePeriod(json, "today", summary.TodayDollars, summary.TodayTokens, summary.TodayBillableTokens,
                summary.TodayModels, provider, summary, billable,
                hasLiveSpend: true, cachedOnly: false, stale: false);
        }
        else if (cachedToday)
        {
            WritePeriod(json, "today", 0, cached!.Today, cached.TodayBillable,
                Array.Empty<ModelSpend>(), provider, summary, billable,
                hasLiveSpend: false, cachedOnly: true, stale: false);
        }
        else
        {
            WritePeriod(json, "today", 0, 0, 0,
                Array.Empty<ModelSpend>(), provider, summary, billable,
                hasLiveSpend: false, cachedOnly: false, stale: staleToday);
        }

        // Last 7 days period
        if (scanned)
        {
            WritePeriod(json, "week", summary.LastSevenDays.Dollars,
                summary.LastSevenDays.DailyTokens.Sum(d => d.Tokens),
                summary.LastSevenDays.DailyTokens.Sum(d => d.BillableTokens),
                summary.LastSevenDays.ByModel, provider, summary, billable,
                hasLiveSpend: true, cachedOnly: false, stale: false);
        }
        else
        {
            WritePeriod(json, "week", 0, 0, 0,
                Array.Empty<ModelSpend>(), provider, summary, billable,
                hasLiveSpend: false, cachedOnly: false, stale: false);
        }

        // This month period
        if (scanned && !staleMonth)
        {
            WritePeriod(json, "month", summary.MonthDollars, summary.MonthTokens, summary.MonthBillableTokens,
                summary.MonthModels, provider, summary, billable,
                hasLiveSpend: true, cachedOnly: false, stale: false);
        }
        else if (cachedMonth)
        {
            WritePeriod(json, "month", 0, cached!.Month, cached.MonthBillable,
                Array.Empty<ModelSpend>(), provider, summary, billable,
                hasLiveSpend: false, cachedOnly: true, stale: false);
        }
        else
        {
            WritePeriod(json, "month", 0, 0, 0,
                Array.Empty<ModelSpend>(), provider, summary, billable,
                hasLiveSpend: false, cachedOnly: false, stale: staleMonth);
        }

        // Charts (empty during cold-start cache or stale period)
        json.WriteStartArray("hourly");
        if (scanned && !staleToday)
        {
            for (var hour = 0; hour < summary.TodayHourlyTokens.Count; hour++)
            {
                json.WriteNumberValue(billable ? summary.TodayHourlyBillableTokens[hour] : summary.TodayHourlyTokens[hour]);
            }
        }
        json.WriteEndArray();

        json.WriteStartArray("hourlyDollars");
        if (scanned && !staleToday)
        {
            foreach (var cumulative in summary.TodayCumulativeDollars) json.WriteNumberValue(cumulative);
        }
        json.WriteEndArray();

        WriteDays(json, "days", scanned ? summary.LastSevenDays.DailyTokens : Array.Empty<DailyTokenBucket>(), billable);
        bool ThisMonth(DailyTokenBucket day) => day.DayStart.Year == localNow.Year && day.DayStart.Month == localNow.Month;
        WriteDays(json, "monthDays", scanned && !staleMonth ? summary.DailyHistory.Where(ThisMonth).ToList() : Array.Empty<DailyTokenBucket>(), billable);

        json.WriteEndObject();
    }

    private static bool HasFreshCachedTokens(TokenTotals cached, DateTimeOffset localNow)
    {
        var local = cached.AsOf.ToLocalTime();
        return (local.Date == localNow.Date && (cached.Today > 0 || cached.TodayBillable > 0))
            || (local.Year == localNow.Year && local.Month == localNow.Month && (cached.Month > 0 || cached.MonthBillable > 0));
    }

    private static void WriteDays(Utf8JsonWriter json, string name, IReadOnlyList<DailyTokenBucket> own, bool billable)
    {
        var days = own
            .GroupBy(day => day.DayStart.Date)
            .OrderBy(group => group.Key)
            .Select(group => (
                Day: group.First().DayStart,
                Tokens: group.Sum(day => billable ? day.BillableTokens : day.Tokens),
                Dollars: group.Sum(day => day.Dollars)));
        json.WriteStartArray(name);
        foreach (var day in days)
        {
            json.WriteStartObject();
            json.WriteString("date", day.Day.ToString("MM-dd", CultureInfo.InvariantCulture));
            json.WriteNumber("tokens", day.Tokens);
            json.WriteNumber("dollars", day.Dollars);
            json.WriteEndObject();
        }
        json.WriteEndArray();
    }

    private static void WritePeriod(
        Utf8JsonWriter json,
        string name,
        double dollars,
        long tokens,
        long billableTokens,
        IReadOnlyList<ModelSpend> models,
        DisplayProvider provider,
        ProviderCostSummary summary,
        bool billable,
        bool hasLiveSpend,
        bool cachedOnly,
        bool stale)
    {
        var allUnpriced = hasLiveSpend && models.Count > 0 && ModelSpend.PricedDollars(models) is null;
        json.WriteStartObject(name);
        json.WriteNumber("dollars", dollars);
        json.WriteNumber("tokens", billable ? billableTokens : tokens);
        json.WriteBoolean("hasLiveSpend", hasLiveSpend);
        json.WriteBoolean("cachedOnly", cachedOnly);
        json.WriteBoolean("stale", stale);
        json.WriteBoolean("allUnpriced", allUnpriced);
        json.WriteStartArray("models");
        // Exclude internal placeholder model id "cursor" from displayed breakdown (matches CostPage.cs).
        var ranked = ModelSpend.Ranked(
            models.Where(m => !string.Equals(m.Model, "cursor", StringComparison.OrdinalIgnoreCase)),
            billable);
        var listed = provider == DisplayProvider.Kimi
            ? ranked.Where(m => !KimiLogReader.IsK2(m.Model, summary.ModelNames.GetValueOrDefault(m.Model))).ToList()
            : ranked.Take(3).ToList();
        foreach (var model in listed)
        {
            json.WriteStartObject();
            json.WriteString("name", summary.NameOf(model.Model));
            json.WriteNumber("tokens", billable ? model.BillableTokens : model.Tokens);
            json.WriteNumber("dollars", model.Dollars);
            json.WriteBoolean("unpriced", model.Dollars == 0 && model.Tokens > 0 && !Pricing.IsKnown(model.Model));
            json.WriteBoolean("free", Pricing.IsFree(model.Model));
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
    }

    /// A formatted number the way Windows shows it.
    public static string Format(JsonElement request)
    {
        var kind = request.TryGetProperty("kind", out var k) ? k.GetString() : "";
        var value = request.TryGetProperty("value", out var v) ? v.GetDouble() : 0;
        return Json.Write(json => json.WriteString("text", kind == "money" ? Formatting.Money(value) : Formatting.CompactTokens((long)value)));
    }

    /// Scan the logs now.
    public static string Rescan()
    {
        CostStore.Shared.Refresh();
        return Json.Write(json => json.WriteBoolean("ok", true));
    }
}
