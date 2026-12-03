using AgentIsland.Core;
using AgentIsland.Localization;

namespace AgentIsland.Model;

/// Result of aggregating routed sessions across hosts for a single drawer poll.
public sealed record RoutedEvaluation(
    DrawerActivityFrame Frame,
    IReadOnlyDictionary<DisplayProvider, string> LeadSessions);

/// Pure routing & aggregation helpers for ByModel / ByHost desktop character driving.
/// Keeps ProviderVisibilityStore.IsShown / IsDetected untouched so usage probes for
/// uninstalled or hidden native hosts are never triggered by cross-host routing.
public static class RoutedActivity
{
    /// How long an Idle routed session keeps its target character visible / awake
    /// while its host app remains open (matches SessionScanner.ColdAge).
    public static readonly TimeSpan RoutedIdleHold = TimeSpan.FromHours(1);

    /// Computes drawer-level character visibility requests without altering
    /// ProviderVisibilityStore.IsShown or IsDetected.
    /// In ByModel mode, a character that is not explicitly hidden by the user enters
    /// the drawer whenever an active routed session (or a recent routed session whose
    /// source host is currently Open) maps to it, and leaves naturally once gone.
    public static Dictionary<DisplayProvider, bool> VisibleCharacters(
        IEnumerable<DisplayProvider> providers,
        PetRoutingMode mode,
        Func<DisplayProvider, bool> isNativeShown,
        Func<DisplayProvider, bool> isHidden,
        IEnumerable<ScannedSession> sessions,
        IReadOnlyDictionary<TriggerTool, AgentPresence> presence,
        DateTimeOffset? now = null) =>
        VisibleCharacters(providers, mode, isNativeShown, isHidden, sessions, presence, now,
            hasLinkedQuotaPool: null, isModelPinned: null);

    /// Model-First 抽屉显现规则（严格解耦宿主探针）：
    /// ByModel 下，任意 HasCharacter() 模型槽位满足：
    ///   !isHidden && (原生宿主已安装显示 || 有活跃/1h 余热会话 || 有可用跨宿主额度池如 AGY 3P || 用户手动固定)
    /// 即在抽屉常驻显示；ProviderVisibilityStore.IsShown / IsDetected 绝不被触碰。
    public static Dictionary<DisplayProvider, bool> VisibleCharacters(
        IEnumerable<DisplayProvider> providers,
        PetRoutingMode mode,
        Func<DisplayProvider, bool> isNativeShown,
        Func<DisplayProvider, bool> isHidden,
        IEnumerable<ScannedSession> sessions,
        IReadOnlyDictionary<TriggerTool, AgentPresence> presence,
        DateTimeOffset? now,
        Func<DisplayProvider, bool>? hasLinkedQuotaPool,
        Func<DisplayProvider, bool>? isModelPinned = null)
    {
        var requested = new Dictionary<DisplayProvider, bool>();
        HashSet<DisplayProvider>? routedActive = null;

        if (mode == PetRoutingMode.ByModel)
        {
            routedActive = new HashSet<DisplayProvider>();
            foreach (var session in ActivityMonitor.LatestSessions(sessions))
            {
                if (!IsSessionPresentForRouting(session, presence, now)) continue;
                var target = ModelFamilyRouter.Route(session.Tool, session.Model, PetRoutingMode.ByModel);
                routedActive.Add(target);
            }
        }

        foreach (var provider in providers)
        {
            if (mode == PetRoutingMode.ByHost || !provider.HasCharacter())
            {
                requested[provider] = isNativeShown(provider);
                continue;
            }
            var nativeShown = isNativeShown(provider);
            var hidden = isHidden(provider);
            var linkedQuota = hasLinkedQuotaPool?.Invoke(provider) ?? false;
            var pinned = isModelPinned?.Invoke(provider) ?? false;
            var dynamicShown = !hidden && (routedActive!.Contains(provider) || linkedQuota || pinned);
            requested[provider] = (!hidden && nativeShown) || dynamicShown;
        }
        return requested;
    }

    /// Computes why an idle character rests, or null while any contributing host is Open.
    /// In ByModel mode, the contributing host set is the native host(s) unioned with
    /// the real host tool of every active/recent session routed to this character, so
    /// an uninstalled or closed native host never forces a live cross-host model pet to sleep.
    public static AgentPresence? Away(
        DisplayProvider character,
        PetRoutingMode mode,
        IEnumerable<ScannedSession> sessions,
        IReadOnlyDictionary<TriggerTool, AgentPresence> presence,
        DateTimeOffset? now = null) =>
        Away(character, mode, sessions, presence, now,
            hasLinkedQuotaPool: null, isNativeDetected: null, isModelPinned: null);

    /// 扩展版 Away：ByModel 下，未安装原生宿主但因关联跨宿主额度池（如 AGY 3P）或用户固定常驻抽屉的
    /// 模型宠物，空闲时呈现正常 Idle（返回 null），绝不被原生 AgentPresence 压睡或显示 "App closed"。
    public static AgentPresence? Away(
        DisplayProvider character,
        PetRoutingMode mode,
        IEnumerable<ScannedSession> sessions,
        IReadOnlyDictionary<TriggerTool, AgentPresence> presence,
        DateTimeOffset? now,
        Func<DisplayProvider, bool>? hasLinkedQuotaPool,
        Func<DisplayProvider, bool>? isNativeDetected = null,
        Func<DisplayProvider, bool>? isModelPinned = null)
    {
        var canonical = character.Character();
        if (mode == PetRoutingMode.ByModel
            && isNativeDetected is not null
            && !isNativeDetected(canonical)
            && ((hasLinkedQuotaPool?.Invoke(canonical) ?? false) || (isModelPinned?.Invoke(canonical) ?? false)))
        {
            return null;
        }

        var tools = new HashSet<TriggerTool>();
        if (canonical == DisplayProvider.Grok)
        {
            tools.Add(TriggerTool.Grok);
            tools.Add(TriggerTool.Cursor);
        }
        else
        {
            tools.Add(canonical.ToTriggerTool());
        }

        if (mode == PetRoutingMode.ByModel)
        {
            foreach (var session in ActivityMonitor.LatestSessions(sessions))
            {
                if (ModelFamilyRouter.Route(session.Tool, session.Model, PetRoutingMode.ByModel) != canonical)
                    continue;
                if (!IsSessionEligibleForPresence(session, now)) continue;
                tools.Add(session.Tool);
            }
        }

        var most = tools.Select(tool => presence.TryGetValue(tool, out var p) ? p : AgentPresence.Open).Min();
        return most == AgentPresence.Open ? null : most;
    }

    /// Aggregates multi-host sessions into a DrawerActivityFrame under ByModel routing.
    /// Each host represented inside a target character's bucket is classified using its
    /// own real TriggerTool, combined via AgentPhases.Combine, then reduced across hosts
    /// by AgentPhases.Priority (ties broken by newest Modified). Running counts sum only
    /// top-level ScannedSessions (never subtasks).
    public static RoutedEvaluation EvaluateByModel(
        IEnumerable<ScannedSession> sessions,
        DateTimeOffset now,
        bool isOffline,
        Func<TriggerTool, string, DateTimeOffset, PhaseReading?>? classify = null)
    {
        var classifier = classify ?? AgentPhaseClassifier.Classify;
        var latest = ActivityMonitor.LatestSessions(sessions).ToList();
        var byCharacter = new Dictionary<DisplayProvider, List<ScannedSession>>();
        foreach (var session in latest)
        {
            var target = ModelFamilyRouter.Route(session.Tool, session.Model, PetRoutingMode.ByModel);
            if (!byCharacter.TryGetValue(target, out var list)) byCharacter[target] = list = new List<ScannedSession>();
            list.Add(session);
        }

        var entries = new List<(DisplayProvider Provider, AgentPhase Phase, string? Detail, int Running)>();
        var leads = new Dictionary<DisplayProvider, string>();

        foreach (var provider in DisplayProviders.All)
        {
            if (!provider.HasCharacter())
            {
                // Cursor sessions are already bucketed into DisplayProvider.Grok above;
                // keep Cursor Idle in the frame so DrawerActivityFrame.ForCharacter(Grok)
                // never double-counts Cursor's running tasks.
                entries.Add((provider, AgentPhase.Idle, null, 0));
                continue;
            }

            if (!byCharacter.TryGetValue(provider, out var bucket) || bucket.Count == 0)
            {
                entries.Add((provider, AgentPhase.Idle, null, 0));
                continue;
            }

            var running = bucket.Count(s =>
                s.Status == ActivityState.Working
                || (s.Status == ActivityState.NetworkTrouble && !s.TurnEnded));

            (AgentPhase Phase, string? Detail, DateTimeOffset Modified, string LeadId)? winner = null;

            foreach (var hostGroup in bucket.GroupBy(s => s.Tool))
            {
                var top = hostGroup
                    .OrderByDescending(ActivityMonitor.SelectionPriority)
                    .ThenByDescending(s => s.Modified)
                    .First();
                if (top.Status == ActivityState.Idle) continue;

                var reading = top.PendingPrompt ?? (
                    top.Status is ActivityState.Working or ActivityState.NetworkTrouble or ActivityState.NeedsYou
                    && top.TranscriptPath is { } path
                        ? classifier(top.Tool, path, now)
                        : null);
                var phase = AgentPhases.Combine(top.Status, reading, top.TurnFailed);
                var detail = reading is { } r && r.Phase == phase ? r.Detail : null;
                if (phase == AgentPhase.NetworkTrouble && isOffline && (detail is null || top.TurnEnded))
                {
                    detail = L10n.Tr("No internet connection");
                }
                else if (top.Tool == TriggerTool.Antigravity && top.TurnEnded && phase == AgentPhase.NetworkTrouble)
                {
                    detail = L10n.Tr("Connection dropped");
                }

                if (winner is null
                    || AgentPhases.Priority(phase) < AgentPhases.Priority(winner.Value.Phase)
                    || (AgentPhases.Priority(phase) == AgentPhases.Priority(winner.Value.Phase)
                        && top.Modified > winner.Value.Modified))
                {
                    winner = (phase, detail, top.Modified, top.Id);
                }
            }

            if (winner is { } best)
            {
                entries.Add((provider, best.Phase, best.Detail, running));
                leads[provider] = best.LeadId;
            }
            else
            {
                entries.Add((provider, AgentPhase.Idle, null, running));
            }
        }

        return new RoutedEvaluation(new DrawerActivityFrame(entries), leads);
    }

    /// True when a character card under ByModel currently shows only cross-host routed
    /// tasks (no active/displayed native-host task) AND its native host is either not
    /// detected or has no valid live quota reading — so native login/error/stale banners
    /// would only mislead the user.
    public static bool ShouldSuppressNativeQuotaNoise(
        PetRoutingMode mode,
        IReadOnlyList<StatusTaskRow> taskRows,
        bool nativeDetected,
        StatusQuota? nativeQuota)
    {
        if (mode != PetRoutingMode.ByModel) return false;
        var hasCrossHostMain = false;
        var hasNativeMain = false;
        foreach (var row in taskRows)
        {
            if (!row.IsMain) continue;
            if (row.IsCrossHost || row.SourceBadge is not null) hasCrossHostMain = true;
            else hasNativeMain = true;
        }
        // Uninstalled native hosts never show native quota/login/token noise under ByModel
        // (including during the 15m~60m RoutedIdleHold window after cross-host rows age off).
        if (!nativeDetected && !hasNativeMain) return true;
        if (!hasCrossHostMain || hasNativeMain) return false;
        return !HasValidQuota(nativeQuota);
    }

    /// Applies cross-host noise suppression to a StatusCard so uninstalled or unauthenticated
    /// native hosts never attach misleading quota errors, stale warnings or login prompts to
    /// cross-host routed conversations — while ALWAYS preserving valid cross-host quota pools
    /// (such as AGY 3P attached to Claude / GPT cards).
    public static StatusCard SanitizeCardForRouting(
        StatusCard card,
        PetRoutingMode mode,
        bool nativeDetected)
    {
        if (mode != PetRoutingMode.ByModel) return card;

        var nativeSources = card.Quota?.Sources.Where(s => s.IsNativeDirect).ToList() ?? new List<StatusQuotaSource>();
        var crossHostSources = card.Quota?.Sources.Where(s => !s.IsNativeDirect && s.HasReading).ToList() ?? new List<StatusQuotaSource>();
        var nativeQuotaOnly = StatusQuota.FromSources(nativeSources);

        if (!ShouldSuppressNativeQuotaNoise(mode, card.TaskRows, nativeDetected, nativeQuotaOnly))
            return card;

        var preservedQuota = StatusQuota.FromSources(crossHostSources);
        // Preserve cross-host model-attributed Tokens even when the native host is not installed
        // (e.g. AGY ran claude-opus-5-5), while keeping "Not scanned yet" / all-zero placeholders hidden.
        var tokens = nativeDetected || HasRealModelTokens(card.Tokens) ? card.Tokens : null;

        return card with
        {
            Quota = preservedQuota,
            Plan = null,
            Warnings = Array.Empty<string>(),
            Note = Array.Empty<StatusPhrase>(),
            Tokens = tokens,
        };
    }

    private static bool HasRealModelTokens(StatusTokens? tokens) =>
        tokens is not null
        && (IsPositiveTokenNumber(tokens.TodayNumber) || IsPositiveTokenNumber(tokens.MonthNumber));

    private static bool IsPositiveTokenNumber(string? number) =>
        !string.IsNullOrWhiteSpace(number) && number != "0" && number != "—";

    /// Partitions waiting event keys by target character so SpeechQueue.Reconcile on a
    /// former host character immediately drops queued items and retracts stale bubbles
    /// as soon as a session's model routes it to another character.
    public static Dictionary<DisplayProvider, HashSet<string>> WaitingKeysByCharacter(
        IEnumerable<SessionEvent> waiting,
        PetRoutingMode mode)
    {
        var map = new Dictionary<DisplayProvider, HashSet<string>>();
        foreach (var item in waiting)
        {
            var character = ModelFamilyRouter.Route(item.Tool, item.Model, mode);
            if (!map.TryGetValue(character, out var set))
                map[character] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(item.Key);
        }
        return map;
    }

    private static bool HasValidQuota(StatusQuota? quota) =>
        quota is not null && !quota.Stale && quota.Windows.Any(w => w.Used is { } u && double.IsFinite(u));

    private static bool IsSessionPresentForRouting(
        ScannedSession session,
        IReadOnlyDictionary<TriggerTool, AgentPresence> presence,
        DateTimeOffset? now)
    {
        if (session.Status != ActivityState.Idle || session.UnreadMail.Count > 0) return true;
        if (now is { } current && current - session.Modified > RoutedIdleHold) return false;
        return presence.TryGetValue(session.Tool, out var p) && p == AgentPresence.Open;
    }

    private static bool IsSessionEligibleForPresence(ScannedSession session, DateTimeOffset? now) =>
        session.Status != ActivityState.Idle
        || session.UnreadMail.Count > 0
        || now is not { } current
        || current - session.Modified <= RoutedIdleHold;
}
