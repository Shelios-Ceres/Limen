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
    /// How long an Idle routed session keeps its target character visible in the drawer
    /// while its host app remains open (matches SessionScanner.ColdAge).
    public static readonly TimeSpan RoutedIdleHold = TimeSpan.FromHours(1);

    /// How long an Idle cross-host session keeps its target character awake after finishing
    /// (strictly half-open: now - session.Modified < CrossHostAwakeHold) while its host is Open.
    public static readonly TimeSpan CrossHostAwakeHold = TimeSpan.FromMinutes(15);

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

    /// 扩展版 Away（方案 A：跟供电宿主在场走 + 15 分钟跨宿主清醒余热）：
    /// ByModel 下全部 6 个模型槽位统一规则——手动 isModelPinned 仅保抽屉可见，绝不无条件撑醒宠物。
    /// 在场供电宿主集合 effectiveHosts =
    ///   (原生宿主已检测 ? { 原生宿主 } : ∅)
    ///   ∪ (hasLinkedQuotaPool(canonical) ? { Antigravity } : ∅)
    ///   ∪ { 路由到该模型的活跃或 <15 分钟余热跨宿主会话的真实宿主 }。
    /// 1) effectiveHosts 中任一宿主窗口为 Open → 返回 null（清醒 Idle）；
    /// 2) effectiveHosts 非空但全非 Open → 返回最在场的离场态（Minimized < Hidden < Closed）；
    /// 3) effectiveHosts 为空 → 返回 AgentPresence.Closed 驱动宠物进入休眠（Zzz）。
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
        var tools = EffectiveHosts(canonical, mode, sessions, now, hasLinkedQuotaPool, isNativeDetected);
        if (tools.Count == 0) return AgentPresence.Closed;
        var most = tools.Select(tool => presence.TryGetValue(tool, out var p) ? p : AgentPresence.Open).Min();
        return most == AgentPresence.Open ? null : most;
    }

    /// True when the character has at least one supplying host in its effective host set
    /// (installed native host, linked cross-host quota pool host, or active / <15m cross-host session host).
    public static bool HasEffectiveHost(
        DisplayProvider character,
        PetRoutingMode mode,
        IEnumerable<ScannedSession> sessions,
        DateTimeOffset? now,
        Func<DisplayProvider, bool>? hasLinkedQuotaPool,
        Func<DisplayProvider, bool>? isNativeDetected = null) =>
        EffectiveHosts(character.Character(), mode, sessions, now, hasLinkedQuotaPool, isNativeDetected).Count > 0;

    private static HashSet<TriggerTool> EffectiveHosts(
        DisplayProvider canonical,
        PetRoutingMode mode,
        IEnumerable<ScannedSession> sessions,
        DateTimeOffset? now,
        Func<DisplayProvider, bool>? hasLinkedQuotaPool,
        Func<DisplayProvider, bool>? isNativeDetected)
    {
        var tools = new HashSet<TriggerTool>();

        if (mode == PetRoutingMode.ByHost)
        {
            if (canonical == DisplayProvider.Grok)
            {
                tools.Add(TriggerTool.Grok);
                tools.Add(TriggerTool.Cursor);
            }
            else
            {
                tools.Add(canonical.ToTriggerTool());
            }
            return tools;
        }

        // ByModel: 6 个模型槽位完全统一，不再硬编码把 Cursor 绑死到 Grok，也不因 pinned 无条件永醒。
        var nativeTool = canonical.ToTriggerTool();
        var nativeInstalled = isNativeDetected is null || isNativeDetected(canonical);
        if (nativeInstalled)
        {
            tools.Add(nativeTool);
        }

        if (hasLinkedQuotaPool?.Invoke(canonical) == true)
        {
            tools.Add(TriggerTool.Antigravity);
        }

        foreach (var session in ActivityMonitor.LatestSessions(sessions))
        {
            if (session.Tool == nativeTool) continue;
            if (ModelFamilyRouter.Route(session.Tool, session.Model, PetRoutingMode.ByModel) != canonical)
                continue;
            if (!IsSessionEligibleForAwakeHold(session, now)) continue;
            tools.Add(session.Tool);
        }

        return tools;
    }

    /// True when a character under ByModel is backed by an active cross-host quota pool
    /// (currently Antigravity Claude/GPT pool) whose host app (Antigravity) is currently Open.
    public static bool HasOnlineCrossHostQuotaPool(
        DisplayProvider character,
        PetRoutingMode mode,
        IReadOnlyDictionary<TriggerTool, AgentPresence> presence,
        Func<DisplayProvider, bool>? hasLinkedQuotaPool)
    {
        if (mode != PetRoutingMode.ByModel || hasLinkedQuotaPool is null) return false;
        var canonical = character.Character();
        if (!hasLinkedQuotaPool(canonical)) return false;
        return presence.TryGetValue(TriggerTool.Antigravity, out var agy) && agy == AgentPresence.Open;
    }

    /// Localized reason why a resting character is asleep (Plan A).
    /// Under ByModel, Closed characters with no effective supplying host (e.g. manually pinned
    /// uninstalled model with no quota pool and no recent cross-host session) show neutral
    /// "Sleeping" / "休眠中"; otherwise Closed reflects the supplying host app being closed.
    public static string RestDetail(
        AgentPresence rest,
        DisplayProvider character,
        PetRoutingMode mode,
        bool hasEffectiveHost,
        bool grokBotInstalled) => L10n.Tr(rest switch
    {
        AgentPresence.Closed when mode == PetRoutingMode.ByModel && !hasEffectiveHost
            => "Resting (dormant)",
        AgentPresence.Closed => AgentPresences.ClosedLine(character, grokBotInstalled),
        AgentPresence.Minimized => "Minimized",
        _ => "In the tray",
    });

    /// Backward-compatible overload forwarding to the Plan A RestDetail contract.
    public static string RestDetail(
        AgentPresence rest,
        DisplayProvider character,
        PetRoutingMode mode,
        bool nativeDetected,
        bool hasOnlineCrossHostQuotaPool,
        bool grokBotInstalled) =>
        RestDetail(rest, character, mode, hasEffectiveHost: nativeDetected || hasOnlineCrossHostQuotaPool, grokBotInstalled);

    /// Whether a rest-detail caption adds non-redundant context next to CardPhase in Settings' ModelSection.
    /// Avoids duplicate wording such as "睡觉中 · 休眠中" or "Sleeping · Sleeping".
    public static bool ShouldAppendRestDetail(string phaseLabel, string? restDetail) =>
        !string.IsNullOrWhiteSpace(restDetail)
        && !string.Equals(restDetail, phaseLabel, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(restDetail, L10n.Tr("Resting (dormant)"), StringComparison.OrdinalIgnoreCase);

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

    private static bool IsSessionEligibleForAwakeHold(ScannedSession session, DateTimeOffset? now) =>
        session.Status != ActivityState.Idle
        || session.UnreadMail.Count > 0
        || now is not { } current
        || current - session.Modified < CrossHostAwakeHold;
}
