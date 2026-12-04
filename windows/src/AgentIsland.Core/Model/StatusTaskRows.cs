using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using AgentIsland.Core;
using AgentIsland.Cost;
using AgentIsland.Localization;
using AgentIsland.Usage;

namespace AgentIsland.Model;

/// 卡上一行任务的视觉状态（设计稿 §3.1）：只有等你、出错、刚完成上色。
public enum StatusTaskState
{
    Running,
    NeedsYou,
    Error,
    Done,
}

public enum StatusRowKind
{
    Task,
    /// 折叠行：“+3 个子任务 · 2 个在跑”。
    MoreSubtasks,
    /// 主对话超过上限：“+2 个对话”。
    MoreConversations,
    /// ByModel 多宿主或纯跨宿主自适应分组的宿主组头（如 "Antigravity"、"Claude"、"Cursor"）。
    HostGroupHeader,
}

/// 悬浮卡任务列表里的一行。Depth 0 是主对话（占两行：名字，和 Activity），1、2 是子任务
/// （名字和右侧的短状态词 Word）。折叠行和宿主组头只有 Name。
public sealed record StatusTaskRow(string Id, StatusRowKind Kind, int Depth, string Name, StatusTaskState State, string Word)
{
    /// 主对话第二行的完整说法；放不下时界面改用 Word（短词）。
    public string? Activity { get; init; }

    /// 主对话第二行的对象（工具名、重连第几次），接在说法后面，从末尾截断。
    public string? Object { get; init; }

    /// 主对话第二行右侧的缓存率和速度（设计稿 §4）；没有可显示的就是 null。只有在跑的主对话有。
    public StatusMetrics? Metrics { get; init; }

    public bool IsMain => Kind == StatusRowKind.Task && Depth == 0;

    /// “+N 个对话”这一行：被收起的对话里有几个在等你、出错、在跑，面板头的汇总要算上它们。
    public StatusTally Hidden { get; init; }

    /// 行内跨宿主来源微标（阶段 2 起由宿主分组头取代，分组启用或原生平铺时均为 null）。
    public string? SourceBadge { get; init; }

    /// ByModel 下该主对话是否来自非当前卡片原生直属的宿主（保留真实宿主判断，Cursor 对 Grok 视为跨宿主）。
    /// 供跨宿主噪声抑制在去行内 SourceBadge 后依然准确识别纯跨宿主任务。
    public bool IsCrossHost { get; init; }
}

/// 缓存率和速度，已经按 §4.3 判断过能显示的部分：CachePercent 是向下取整的 0–100，Speed 是写好的 tok/s
/// 数字（41、1.2k）。两项至少有一项，都没有时行上就是 null，不写占位。
public sealed record StatusMetrics(int? CachePercent, string? Speed, bool SpeedAveraged = false)
{
    /// 一个会话的读数按“现在”判断要不要显示：数据不足、速度太久没更新或低于 1 tok/s，都在 SessionMetrics.Shown 里。
    public static StatusMetrics? From(SessionMetrics? metrics, DateTimeOffset now)
    {
        if (metrics?.Shown(now) is not { } shown) return null;
        return new StatusMetrics(shown.CachePercent, shown.Speed is { } speed ? SpeedText(speed) : null, shown.Speed is not null && shown.SpeedAveraged);
    }

    /// 取整；1000 以上写 1.2k（一位小数，向下取）。
    internal static string SpeedText(double speed)
    {
        var whole = Math.Round(speed, MidpointRounding.AwayFromZero);
        return whole >= 1000
            ? (Math.Floor(whole / 100) / 10).ToString("0.0", CultureInfo.InvariantCulture) + "k"
            : whole.ToString("0", CultureInfo.InvariantCulture);
    }
}

/// 面板头汇总用的计数：等你和出错的算所有层级，在跑的只算主对话。
public readonly record struct StatusTally(int Waiting, int Errors, int Running)
{
    public static StatusTally operator +(StatusTally a, StatusTally b) =>
        new(a.Waiting + b.Waiting, a.Errors + b.Errors, a.Running + b.Running);
}

/// 头部的紧凑额度：一个窗口的短标签和读数。Used 为 null 表示在等同步。
public sealed record StatusQuotaWindow(string Label, string Value, double? Used)
{
    /// 展示用的填充比例（0–1）：剩余模式下为 1 - Used，已用模式下为 Used，等同步时为 null。
    public double? Ratio { get; init; }

    /// 电池条填充比例回退：优先取显式有限 Ratio，否则按当前口径从有限 Used 推导。
    public double? DisplayRatio
    {
        get
        {
            if (Ratio is { } r && double.IsFinite(r)) return Math.Clamp(r, 0, 1);
            if (Used is { } used && double.IsFinite(used))
                return Math.Clamp(QuotaDisplayModeStore.DisplayValue(used, QuotaDisplayModeStore.Shared.ShowsRemaining) / 100.0, 0, 1);
            return null;
        }
    }

    public string Text => $"{Label} {Value}";
    /// Used 是 0–1 的比例（和 StatusMeter.Used 一样），剩余 <= 10% 时告警。
    public bool Warn => QuotaBatteryMath.IsCritical(Used);
}

/// 物理额度来源池固定 ID，用于跨模型去重（如 AGY 3P 同时挂在 Claude 与 GPT 卡上）和眉栏签名。
public static class QuotaPoolIds
{
    public const string AgyGemini = "agy-gemini";
    public const string AgyThirdParty = "agy-3p";
    public const string Claude = "claude";
    public const string Codex = "codex";
    public const string Kimi = "kimi";
}

/// 单个物理额度来源池（如 Claude、Codex、Kimi、AGY、AGY 3P）。
/// 每个来源池拥有独立的 PoolId、来源标签、原生直属标记、窗口列表、独立 Stale 与归属 Plan。
public sealed record StatusQuotaSource(
    string PoolId,
    string SourceLabel,
    bool IsNativeDirect,
    IReadOnlyList<StatusQuotaWindow> Windows,
    bool Stale,
    string? Plan = null)
{
    public string Text => string.Join(" · ", Windows.Select(w => w.Text));

    /// 放不下时只留用得更多的那个窗口（设计稿 §2.6）。
    public StatusQuotaWindow? Busiest => Windows.OrderByDescending(w => w.Used ?? -1).FirstOrDefault();

    /// 至少有一个窗口包含有效有限读数（区别于纯 syncing 占位态）。
    public bool HasReading => Windows.Any(w => w.Used is { } used && double.IsFinite(used));
}

/// 头部/眉栏额度，支持单一原生直属源或多源自适应堆叠（方案 C）。
/// 保留 2 参主构造向后兼容：旧构造自动包装为单一原生直属源。
public sealed record StatusQuota(IReadOnlyList<StatusQuotaWindow> Windows, bool Stale)
{
    private IReadOnlyList<StatusQuotaSource>? _sources;

    /// 全部物理额度来源池；通过旧 2 参构造创建时自动包装为单一原生直属源。
    public IReadOnlyList<StatusQuotaSource> Sources
    {
        get => _sources ?? (Windows.Count == 0
            ? Array.Empty<StatusQuotaSource>()
            : new[] { new StatusQuotaSource("default", "", IsNativeDirect: true, Windows, Stale, Plan: null) });
        init => _sources = value;
    }

    /// 方案 C 自适应来源头判定：
    /// 单一原生直属源省略来源小标题行（+0 DIP）；多源堆叠或跨宿主共享池显示来源小标题行。
    public bool ShowsSourceHeaders => Sources.Count > 1 || (Sources.Count == 1 && !Sources[0].IsNativeDirect);

    /// 从物理额度来源池列表构建多源 StatusQuota；无有效窗口源时返回 null。
    public static StatusQuota? FromSources(IEnumerable<StatusQuotaSource> sources)
    {
        var list = sources.Where(s => s.Windows.Count > 0).ToList();
        if (list.Count == 0) return null;
        return new StatusQuota(list[0].Windows, list.All(s => s.Stale))
        {
            Sources = list,
        };
    }

    public string Text => string.Join(" · ", Windows.Select(w => w.Text));

    /// 放不下时只留用得更多的那个窗口（设计稿 §2.6）。
    public StatusQuotaWindow? Busiest => Windows.OrderByDescending(w => w.Used ?? -1).FirstOrDefault();
}

/// 纯函数多源额度解析的不可变快照输入，便于离线单测完整覆盖且 0 拉起真实探针。
public sealed record QuotaPoolInput(
    Func<DisplayProvider, bool> IsHostShown,
    Func<DisplayProvider, bool> IsHostDetected,
    AppUsage ClaudeUsage,
    DateTimeOffset? ClaudeUpdatedAt,
    AppUsage CodexUsage,
    DateTimeOffset? CodexUpdatedAt,
    KimiUsageSnapshot? KimiSnapshot,
    string? KimiErrorCaption,
    DateTimeOffset? KimiUpdatedAt,
    string? KimiPlanBadge,
    AntigravityQuotaSnapshot? AgySnapshot,
    string? AgyErrorCaption,
    DateTimeOffset? AgyUpdatedAt,
    bool ShowsRemaining,
    DateTimeOffset Now,
    TimeSpan RefreshInterval)
{
    public static QuotaPoolInput FromStores(DateTimeOffset? now = null)
    {
        var visibility = ProviderVisibilityStore.Shared;
        var usage = UsageStore.Shared;
        var kimi = KimiUsageStore.Shared;
        var agy = AntigravityUsageStore.Shared;
        return new QuotaPoolInput(
            visibility.IsShown,
            visibility.IsCharacterDetected,
            usage.Claude,
            usage.ClaudeUpdatedAt,
            usage.Codex,
            usage.CodexUpdatedAt,
            kimi.Snapshot,
            kimi.ErrorCaption,
            kimi.Snapshot is not null ? kimi.LastUpdated : null,
            kimi.PlanBadge,
            agy.Snapshot,
            agy.ErrorCaption,
            agy.Snapshot is not null ? agy.LastUpdated : null,
            QuotaDisplayModeStore.Shared.ShowsRemaining,
            now ?? DateTimeOffset.Now,
            TimeSpan.FromSeconds(RefreshIntervalStore.Shared.Seconds));
    }
}

/// 全员卡面板头智能选取的钉住池结果。
public sealed record PinnedPanelQuota(DisplayProvider Provider, StatusQuota Quota, string Label);

public static class StatusTaskRows
{
    /// 子项不超过这么多就全部显示；超过时只露 FoldShown 条（等你和出错的一定露出）。
    public const int FoldAbove = 5;
    public const int FoldShown = 4;
    /// 刚完成的子任务显示多久。
    public static readonly TimeSpan DoneShownFor = TimeSpan.FromSeconds(60);
    /// 主对话的“等你回复”和出错显示多久（和 StatusWaitingList.ClassicFor 一致）。
    public static readonly TimeSpan EndedShownFor = StatusWaitingList.ClassicFor;

    /// 一个角色的任务列表。sessions 是这个角色名下的平铺会话；phases 是各会话（按 ScannedSession.Id）
    /// 此刻在做什么，角色自己的头号会话可以传角色正在演的 phase，好和动画一致。
    /// metrics 是各会话（按 ScannedSession.Id）最近算出的缓存率和速度，由后台读好再传进来
    /// （SessionMetricsStore.Snapshot），这里不读文件；只在跑的主对话上显示，等你、出错的不显示。
    public static IReadOnlyList<StatusTaskRow> Build(
        IEnumerable<ScannedSession> sessions, IReadOnlyDictionary<string, PhaseReading> phases, DateTimeOffset now, bool pixel,
        IReadOnlyDictionary<string, SessionMetrics>? metrics = null,
        DisplayProvider? targetCharacter = null,
        PetRoutingMode routingMode = PetRoutingMode.ByHost)
    {
        var latest = ActivityMonitor.LatestSessions(sessions).ToList();
        var canonicalTarget = targetCharacter?.Character();
        var mains = latest
            .Select(session => Main(session, phases.TryGetValue(session.Id, out var reading) ? reading : null, now, canonicalTarget, routingMode))
            .OfType<MainTask>()
            .Select(main => metrics is not null && main.Row.State == StatusTaskState.Running
                && metrics.TryGetValue(main.Session.Id, out var own) && StatusMetrics.From(own, now) is { } shown
                    ? main with { Row = main.Row with { Metrics = shown } }
                    : main)
            .ToList();
        // 挂在父会话下的侧边对话：状态取它在平铺列表里那一行（一轮做完是“等你回复”，D4），
        // 不用节点自己的“完成”。
        var conversations = mains.ToDictionary(main => main.Session.Id, main => main.Row, StringComparer.Ordinal);
        // 侧边会话已经挂在父会话下面，不再单列。
        var nested = mains
            .SelectMany(main => TaskTrees.Flatten(main.Session.Children))
            .Select(node => node.ConversationId)
            .OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        mains = mains.Where(main => !nested.Contains(main.Session.Id)).ToList();
        // 所有活跃/未过期主对话全部展开显示，按连同子任务里最紧急的状态 + 会话 Id 稳定排序；
        // 不再按旧的 3 条上限截断或按固定行数预算压扁子任务，超高时由悬浮卡的 78% 限高与滚动/分栏承载。
        var shown = mains
            .Select(main => new Tree(main, Visible(main.Session.Children, now, conversations, 1)))
            .OrderBy(tree => tree.Rank)
            .ThenBy(tree => tree.Main.Session.Id, StringComparer.Ordinal)
            .ToList();
        var rows = new List<StatusTaskRow>();
        if (shown.Count == 0) return rows;

        // ByModel 下按宿主自适应分组：
        // - 多宿主并存，或单一宿主但非卡片原生直属宿主（例如 Claude 卡仅 AGY、DeepSeek 卡仅 Kimi、Grok 卡仅 Cursor）→ 启用宿主分组头并去除行内 SourceBadge；
        // - 单一原生直属宿主（如 Gemini 仅 AGY、GPT 仅 Codex）或 ByHost 模式 → 极简平铺，无组头、无 SourceBadge。
        var distinctHosts = shown.Select(tree => tree.Host).Distinct().ToList();
        var groupByHost = routingMode == PetRoutingMode.ByModel
            && (distinctHosts.Count >= 2
                || (canonicalTarget is { } target && distinctHosts[0] != target));
        if (!groupByHost)
        {
            foreach (var tree in shown) rows.AddRange(tree.Rows());
            return rows;
        }

        // 跨组排序（防埋没铁律）：
        // 组内最紧急任务优先级升序 -> 组内紧急任务数降序 -> 组内活跃任务数降序 -> 原生直属宿主优先 -> 宿主枚举稳定序；
        // 组内保持原有 (tree.Rank, Session.Id) 稳定顺序。
        var groups = shown
            .GroupBy(tree => tree.Host)
            .OrderBy(group => group.Min(tree => tree.Rank))
            .ThenByDescending(group => group.Count(tree => tree.Rank <= 1))
            .ThenByDescending(group => group.Count(tree => tree.Rank <= 2))
            .ThenByDescending(group => canonicalTarget is { } t && group.Key == t)
            .ThenBy(group => (int)group.Key);
        foreach (var group in groups)
        {
            rows.Add(new StatusTaskRow(
                "host:" + group.Key.RawValue(),
                StatusRowKind.HostGroupHeader,
                0,
                ProviderIdentity.HostDisplayName(group.Key),
                StatusTaskState.Running,
                ""));
            foreach (var tree in group) rows.AddRange(tree.Rows());
        }
        return rows;
    }

    /// 汇总：等你和出错的算所有层级，在跑的只算主对话；收进“+N 个对话”的也算上。
    public static StatusTally Tally(IEnumerable<StatusTaskRow> rows)
    {
        var tally = default(StatusTally);
        foreach (var row in rows)
        {
            if (row.Kind == StatusRowKind.MoreConversations)
            {
                tally += row.Hidden;
                continue;
            }
            if (row.Kind != StatusRowKind.Task) continue;
            tally += new StatusTally(
                row.State == StatusTaskState.NeedsYou ? 1 : 0,
                row.State == StatusTaskState.Error ? 1 : 0,
                row.IsMain && row.State == StatusTaskState.Running ? 1 : 0);
        }
        return tally;
    }

    /// 面板头左边的汇总：“1 个在等你 · 1 个出错 · 2 个在跑”，都没有就“都空闲”。
    /// urgentOnly：放不下时只留等你和出错的（没有的话留在跑的）。
    public static string Summary(IEnumerable<StatusTaskRow> rows, bool urgentOnly = false)
    {
        var tally = Tally(rows);
        var urgent = new List<string>();
        if (tally.Waiting > 0) urgent.Add(L10n.TrFormat("{0} need you", tally.Waiting));
        if (tally.Errors > 0) urgent.Add(L10n.TrFormat("{0} failed (tasks)", tally.Errors));
        var running = tally.Running > 0 ? L10n.TrFormat("{0} running (tasks)", tally.Running) : null;
        if (urgent.Count == 0) return running ?? L10n.Tr("All idle");
        if (!urgentOnly && running is not null) urgent.Add(running);
        return string.Join(" · ", urgent);
    }

    /// 出错 > 等你 > 在跑 > 刚完成（设计稿 §2.3）。
    internal static int Rank(StatusTaskState state) => state switch
    {
        StatusTaskState.Error => 0,
        StatusTaskState.NeedsYou => 1,
        StatusTaskState.Running => 2,
        _ => 3,
    };

    private sealed record MainTask(ScannedSession Session, StatusTaskRow Row);

    /// 主对话一行：D4，主对话一轮做完算“等你回复”；出错和做完的留 15 分钟；有未读消息的算等你。
    private static MainTask? Main(
        ScannedSession session, PhaseReading? reading, DateTimeOffset now,
        DisplayProvider? targetCharacter, PetRoutingMode routingMode)
    {
        var isCrossHost = IsCrossHostFor(session, targetCharacter, routingMode);
        var prompt = session.PendingPrompt ?? reading;
        var phase = AgentPhases.Combine(session.Status, prompt, session.TurnFailed);
        var ended = now - session.Modified > EndedShownFor;
        StatusTaskState state;
        switch (phase)
        {
            case AgentPhase.Asking or AgentPhase.Approving:
                state = StatusTaskState.NeedsYou;
                break;
            case AgentPhase.Failed or AgentPhase.AuthRequired:
                if (ended) return session.UnreadMail.Count > 0 ? Mail(session, isCrossHost) : null;
                state = StatusTaskState.Error;
                break;
            case AgentPhase.NetworkTrouble:
                if (session.TurnEnded && ended) return session.UnreadMail.Count > 0 ? Mail(session, isCrossHost) : null;
                state = StatusTaskState.Error;
                break;
            case AgentPhase.Finished:
                if (ended) return session.UnreadMail.Count > 0 ? Mail(session, isCrossHost) : null;
                state = StatusTaskState.NeedsYou;
                break;
            case AgentPhase.Idle:
                return session.UnreadMail.Count > 0 ? Mail(session, isCrossHost) : null;
            default:
                state = StatusTaskState.Running;
                break;
        }
        var detail = prompt is { } r && r.Phase == phase ? r.Detail : null;
        if (session.Tool == TriggerTool.Antigravity && session.TurnEnded && phase == AgentPhase.NetworkTrouble
            && detail != L10n.Tr("No internet connection"))
        {
            detail = L10n.Tr("Connection dropped");
        }
        return new MainTask(session, new StatusTaskRow(session.Id, StatusRowKind.Task, 0, MainName(session.Label), state, Short(phase))
        {
            Activity = Full(phase),
            Object = string.IsNullOrWhiteSpace(detail) ? null : detail,
            SourceBadge = null,
            IsCrossHost = isCrossHost,
        });
    }

    private static bool IsCrossHostFor(ScannedSession session, DisplayProvider? targetCharacter, PetRoutingMode routingMode) =>
        routingMode == PetRoutingMode.ByModel
        && targetCharacter is { } target
        && session.Tool.ToDisplayProvider() != target;

    private static MainTask Mail(ScannedSession session, bool isCrossHost)
    {
        var count = session.UnreadMail.Count;
        return new MainTask(session, new StatusTaskRow(session.Id, StatusRowKind.Task, 0, MainName(session.Label), StatusTaskState.NeedsYou,
            L10n.Tr("Mail (short)"))
        {
            Activity = count > 1 ? L10n.TrFormat("{0} new messages", count) : L10n.Tr("New mail"),
            SourceBadge = null,
            IsCrossHost = isCrossHost,
        });
    }

    internal static string MainName(string label) => Clean(label) is { Length: > 0 } name ? name : L10n.Tr("Untitled conversation");

    private static string NodeName(TaskNode node)
    {
        if (Clean(node.Name) is { Length: > 0 } name) return name;
        var kind = node.AgentType is { Length: > 0 } type ? type : node.Kind.ToString();
        return L10n.TrFormat("Subtask · {0}", kind);
    }

    private static readonly Regex Space = new(@"\s+", RegexOptions.Compiled);

    /// 任务名只占一行：换行和连续空白并成一个空格，去掉开头的 / # > 和 Markdown 的 ** 与 `（设计稿 §2.1）。
    internal static string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var flat = Space.Replace(text.Replace("**", "", StringComparison.Ordinal).Replace("`", "", StringComparison.Ordinal), " ").Trim();
        return flat.TrimStart('/', '#', '>', ' ');
    }

    internal static StatusTaskState StateOf(TaskNodeState state) => state switch
    {
        TaskNodeState.WaitingOnYou => StatusTaskState.NeedsYou,
        TaskNodeState.Error => StatusTaskState.Error,
        TaskNodeState.Done => StatusTaskState.Done,
        _ => StatusTaskState.Running,
    };

    /// 一个子项（连同它的子树）还要不要显示：刚完成的只留 DoneShownFor，其余交给 Core 的保留规则。
    private static bool Shows(StatusTaskState state, TaskNode node, DateTimeOffset now) =>
        state != StatusTaskState.Done
        || (node.UpdatedAt ?? node.StartedAt) is not { } at
        || now - at <= DoneShownFor;

    /// 一个子项：它的状态和右侧的短状态词，露出来的子项，以及子树里最紧急的状态（折叠时按它挑）。
    private sealed record Node(TaskNode Task, StatusTaskState State, string Word, IReadOnlyList<Node> Kids, int EffectiveRank)
    {
        public int Size => 1 + Kids.Sum(kid => kid.Size);
        public int Running => (State == StatusTaskState.Running ? 1 : 0) + Kids.Sum(kid => kid.Running);
    }

    /// 露出来的子项。第 MaxLevels 层及更深的压平到第 MaxLevels 层（设计稿 §2.2）：Core 已经压过，
    /// 这里再兜一次底，界面无论拿到多深的树都不画第 3 层以下的缩进。
    private static List<Node> Visible(IReadOnlyList<TaskNode> nodes, DateTimeOffset now, IReadOnlyDictionary<string, StatusTaskRow> conversations, int level)
    {
        var output = new List<Node>();
        foreach (var task in level >= TaskTrees.MaxLevels ? Deep(nodes) : nodes)
        {
            var kids = level >= TaskTrees.MaxLevels ? new List<Node>() : Visible(task.Children, now, conversations, level + 1);
            var (state, word) = task.ConversationId is { } id && conversations.TryGetValue(id, out var flat)
                ? (flat.State, flat.Word)
                : Own(task);
            if (!Shows(state, task, now) && kids.Count == 0) continue;
            var rank = kids.Select(kid => kid.EffectiveRank).Append(Rank(state)).Min();
            output.Add(new Node(task, state, word, kids, rank));
        }
        return output
            .OrderBy(node => node.Task.StartedAt ?? DateTimeOffset.MaxValue)
            .ThenBy(node => node.Task.Id, StringComparer.Ordinal)
            .ToList();
    }

    private static IEnumerable<TaskNode> Deep(IReadOnlyList<TaskNode> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            foreach (var deeper in Deep(node.Children)) yield return deeper;
        }
    }

    private static (StatusTaskState State, string Word) Own(TaskNode node)
    {
        var state = StateOf(node.State);
        return (state, state switch
        {
            StatusTaskState.Done => L10n.Tr("Done (short)"),
            StatusTaskState.Error => Short(AgentPhase.Failed),
            StatusTaskState.NeedsYou => node.Phase?.Phase is AgentPhase.Asking ? Short(AgentPhase.Asking) : Short(AgentPhase.Approving),
            _ => node.Phase is { } reading && AgentPhases.IsWork(reading.Phase) ? Short(reading.Phase) : Short(AgentPhase.Working),
        });
    }

    /// 一个列表里露哪几条：不超过 limit 条全露；否则露 limit 条（等你和出错的一定露），
    /// 按“出错 > 等你 > 在跑 > 完成、同级开始早的优先”挑，再按开始时间排。
    /// 折叠行不只替代 1 条（设计稿 §2.3）：只藏下 1 条、又没有别的省掉的，就直接露出来。
    private static (List<Node> Shown, List<Node> Hidden) Fold(List<Node> nodes, int limit, int omitted)
    {
        var urgent = nodes.Count(node => node.EffectiveRank <= 1);
        if (nodes.Count <= limit) return (nodes, new List<Node>());
        var count = Math.Max(limit, urgent);
        if (nodes.Count - count == 1 && omitted == 0) return (nodes, new List<Node>());
        var picked = nodes
            .Select((node, index) => (node, index))
            .OrderBy(item => item.node.EffectiveRank)
            .ThenBy(item => item.index)
            .Take(count)
            .Select(item => item.node)
            .ToHashSet();
        return (nodes.Where(picked.Contains).ToList(), nodes.Where(node => !picked.Contains(node)).ToList());
    }

    private static int DefaultLimit(int count) => count <= FoldAbove ? count : FoldShown;

    /// 一个主对话和它露出来的子任务。每层按 FoldAbove / FoldShown 独立折叠，不再受总行数预算压扁。
    private sealed class Tree(MainTask main, List<Node> kids)
    {
        public MainTask Main => main;

        /// 真实宿主（保留 Cursor 不折叠为 Grok，便于在 Grok 卡下识别为独立/跨宿主组）。
        public DisplayProvider Host => main.Session.Tool.ToDisplayProvider();

        /// 这个对话连同子任务里最紧急的状态。
        public int Rank => kids.Select(kid => kid.EffectiveRank).Append(StatusTaskRows.Rank(main.Row.State)).Min();

        public IEnumerable<StatusTaskRow> Rows()
        {
            yield return main.Row;
            var session = main.Session;
            foreach (var row in List(session.Id, kids, DefaultLimit(kids.Count), 1, session.ChildrenOmitted, session.ChildrenOmittedRunning)) yield return row;
        }

        private static IEnumerable<StatusTaskRow> List(string parent, List<Node> nodes, int limit, int depth, int omitted, int omittedRunning)
        {
            // 第 2 层的节点下面被 Core 省掉的子项（已压平到这一层）并进这一层的折叠行。
            if (depth >= TaskTrees.MaxLevels)
            {
                omitted += nodes.Sum(node => node.Task.Omitted);
                omittedRunning += nodes.Sum(node => node.Task.OmittedRunning);
            }
            var (shown, hidden) = Fold(nodes, limit, omitted);
            foreach (var node in shown)
            {
                // 压平到第 2 层的更深节点用第 2 层的缩进。
                yield return new StatusTaskRow(node.Task.Id, StatusRowKind.Task, Math.Min(depth, TaskTrees.MaxLevels), NodeName(node.Task), node.State, node.Word);
                if (depth >= TaskTrees.MaxLevels) continue;
                var kids = node.Kids.ToList();
                foreach (var row in List(node.Task.Id, kids, DefaultLimit(kids.Count), depth + 1, node.Task.Omitted, node.Task.OmittedRunning)) yield return row;
            }
            var count = hidden.Sum(node => node.Size) + omitted;
            if (count <= 0) yield break;
            var running = hidden.Sum(node => node.Running) + omittedRunning;
            yield return new StatusTaskRow(parent + "/more", StatusRowKind.MoreSubtasks, depth,
                running > 0 ? L10n.TrFormat("+{0} subtasks · {1} running", count, running) : L10n.TrFormat("+{0} subtasks", count),
                StatusTaskState.Running, "");
        }
    }

    /// 状态词的完整说法（设计稿 §5.1 的完整列）：主对话第二行用。卡有自己的一套键，不动 Settings 等处的说法。
    public static string Full(AgentPhase phase) => L10n.Tr(phase switch
    {
        AgentPhase.Thinking => "Thinking (card)",
        AgentPhase.Streaming => "Writing (card)",
        AgentPhase.Reading => "Reading files (card)",
        AgentPhase.Searching => "Searching code (card)",
        AgentPhase.WebSearching => "Searching the web (card)",
        AgentPhase.Writing => "Editing code (card)",
        AgentPhase.Running => "Running commands (card)",
        AgentPhase.Controlling => "Operating apps (card)",
        AgentPhase.Spawning => "Starting a subagent (card)",
        AgentPhase.WaitingOnAgents => "Waiting on subagents (card)",
        AgentPhase.Sending => "Sending a message (card)",
        AgentPhase.Compacting => "Compacting context (card)",
        AgentPhase.Asking => "Asking you (card)",
        AgentPhase.Approving => "Waiting for your approval (card)",
        AgentPhase.Finished => "Waiting for your reply (card)",
        AgentPhase.Failed => "Something went wrong (card)",
        AgentPhase.NetworkTrouble => "Network trouble (card)",
        AgentPhase.AuthRequired => "Sign-in needed (card)",
        AgentPhase.Idle => "Idle",
        _ => "Working (card)",
    });

    /// 状态词的短形式（设计稿 §5.1 的短词列）：子任务行右侧和第二行放不下时用。
    public static string Short(AgentPhase phase) => L10n.Tr(phase switch
    {
        AgentPhase.Thinking => "Thinking (short)",
        AgentPhase.Streaming => "Writing (short)",
        AgentPhase.Reading => "Reading (short)",
        AgentPhase.Searching => "Searching (short)",
        AgentPhase.WebSearching => "Web (short)",
        AgentPhase.Writing => "Editing (short)",
        AgentPhase.Running => "Running commands (short)",
        AgentPhase.Controlling => "Apps (short)",
        AgentPhase.Spawning => "Spawning (short)",
        AgentPhase.WaitingOnAgents => "Waiting on subagents (short)",
        AgentPhase.Sending => "Sending (short)",
        AgentPhase.Compacting => "Compacting (short)",
        AgentPhase.Asking => "Asking you (short)",
        AgentPhase.Approving => "Needs OK (short)",
        AgentPhase.Finished => "Your turn (short)",
        AgentPhase.Failed => "Failed (short)",
        AgentPhase.NetworkTrouble => "Offline (short)",
        AgentPhase.AuthRequired => "Sign in (short)",
        AgentPhase.Idle => "Idle",
        _ => "Working (short)",
    });

    /// 眉栏额度：默认跟随当前 PetRoutingMode，支持多源自适应堆叠（方案 C）。
    public static StatusQuota? Quota(DisplayProvider provider) =>
        Quota(provider, DrawerStore.Shared.PetRoutingMode);

    /// 按路由模式解析单模型卡的额度池列表（ByModel 下含跨宿主共享池如 AGY 3P，原生池在前）。
    public static StatusQuota? Quota(DisplayProvider provider, PetRoutingMode mode) =>
        ResolveQuota(provider, mode, QuotaPoolInput.FromStores());

    /// 该模型槽位当前是否存在可用的跨宿主关联额度池（例如 AGY 3P 池对应 Claude / GPT）。
    public static bool HasLinkedCrossHostQuota(DisplayProvider provider) =>
        HasLinkedCrossHostQuota(provider, QuotaPoolInput.FromStores());

    /// 纯函数：判断模型槽位是否持有有效跨宿主关联额度池（用于 ByModel 抽屉显现与不压睡判断）。
    public static bool HasLinkedCrossHostQuota(DisplayProvider provider, QuotaPoolInput input) =>
        provider.Character() is DisplayProvider.Claude or DisplayProvider.Codex
        && BuildAgyThirdPartySource(input) is not null;

    /// 纯函数：按宿主可见/检测门控与独立 Stale 规则解析模型的多源额度。
    public static StatusQuota? ResolveQuota(DisplayProvider provider, PetRoutingMode mode, QuotaPoolInput input)
    {
        var canonical = provider.Character();
        var sources = new List<StatusQuotaSource>();
        switch (canonical)
        {
            case DisplayProvider.Antigravity:
                if (BuildAgyGeminiSource(input) is { } agyGemini) sources.Add(agyGemini);
                break;

            case DisplayProvider.Claude:
                if (BuildClaudeSource(input) is { } claude) sources.Add(claude);
                if (mode == PetRoutingMode.ByModel && BuildAgyThirdPartySource(input) is { } agy3pClaude)
                    sources.Add(agy3pClaude);
                break;

            case DisplayProvider.Codex:
                if (BuildCodexSource(input) is { } codex) sources.Add(codex);
                if (mode == PetRoutingMode.ByModel && BuildAgyThirdPartySource(input) is { } agy3pCodex)
                    sources.Add(agy3pCodex);
                break;

            case DisplayProvider.Kimi:
                if (BuildKimiSource(input) is { } kimi) sources.Add(kimi);
                break;

            default:
                // DeepSeek / Grok / Cursor 无官方额度池
                return null;
        }
        return StatusQuota.FromSources(sources);
    }

    /// 全员卡面板头智能选取钉住池：
    /// 1) 优先有活跃会话且有已就绪有效额度池的模型；
    /// 2) 否则优先取首个有原生直属已就绪有效池的模型（例如仅有 AGY 4 桶时优先钉住主力 Gemini · AGY）；
    /// 3) 再回退到首个跨宿主已就绪有效池；
    /// 4) 最后回退到首个有额度池（含同步中）的模型；
    /// 全员卡面板头只钉单个主池并清晰标出模型/池标签。
    public static PinnedPanelQuota? PickPinnedPanelQuota(
        IEnumerable<(DisplayProvider Provider, bool HasActiveSession, StatusQuota? Quota)> candidates,
        PetRoutingMode mode)
    {
        var list = candidates
            .Where(c => c.Quota is { Sources.Count: > 0 })
            .ToList();
        if (list.Count == 0) return null;

        static StatusQuotaSource? BestSource(StatusQuota quota) =>
            quota.Sources.FirstOrDefault(s => s.IsNativeDirect && s.HasReading)
            ?? quota.Sources.FirstOrDefault(s => s.HasReading)
            ?? quota.Sources.FirstOrDefault();

        var pick = list.FirstOrDefault(c => c.HasActiveSession && c.Quota!.Sources.Any(s => s.HasReading));
        if (pick.Quota is null) pick = list.FirstOrDefault(c => c.Quota!.Sources.Any(s => s.IsNativeDirect && s.HasReading));
        if (pick.Quota is null) pick = list.FirstOrDefault(c => c.Quota!.Sources.Any(s => s.HasReading));
        if (pick.Quota is null) pick = list[0];

        var source = BestSource(pick.Quota!);
        if (source is null) return null;

        var single = StatusQuota.FromSources(new[] { source });
        if (single is null) return null;

        var modelName = ProviderIdentity.CharacterDisplayName(pick.Provider, mode);
        var label = FormatPinnedLabel(modelName, source);
        return new PinnedPanelQuota(pick.Provider, single, label);
    }

    private static string FormatPinnedLabel(string modelName, StatusQuotaSource source)
    {
        if (string.IsNullOrWhiteSpace(source.SourceLabel)
            || string.Equals(modelName, source.SourceLabel, StringComparison.OrdinalIgnoreCase))
        {
            return modelName;
        }
        return $"{modelName} · {source.SourceLabel}";
    }

    private static StatusQuotaSource? BuildClaudeSource(QuotaPoolInput input)
    {
        if (!input.IsHostShown(DisplayProvider.Claude) || !input.IsHostDetected(DisplayProvider.Claude))
            return null;
        var awaiting = StatusCards.AwaitingText(DisplayProvider.Claude);
        var windows = BuildWindows(new[]
        {
            (L10n.Tr("5h (card)"), StatusCards.MeterFor(input.ClaudeUsage.FiveHour, L10n.Tr("5h"), input.ShowsRemaining, input.Now, awaiting)),
            (L10n.Tr("Wk"), StatusCards.MeterFor(input.ClaudeUsage.Weekly, L10n.Tr("Week"), input.ShowsRemaining, input.Now, awaiting)),
        });
        if (windows.Count == 0) return null;
        var stale = StatusCards.QuotaAges((input.ClaudeUsage, input.ClaudeUpdatedAt, false), input.Now, input.RefreshInterval, awaiting).Count > 0;
        var plan = string.IsNullOrWhiteSpace(input.ClaudeUsage.Plan) ? null : input.ClaudeUsage.Plan.ToUpperInvariant();
        return new StatusQuotaSource(QuotaPoolIds.Claude, "Claude", IsNativeDirect: true, windows, stale, plan);
    }

    private static StatusQuotaSource? BuildCodexSource(QuotaPoolInput input)
    {
        if (!input.IsHostShown(DisplayProvider.Codex) || !input.IsHostDetected(DisplayProvider.Codex))
            return null;
        var awaiting = StatusCards.AwaitingText(DisplayProvider.Codex);
        var raw = input.CodexUsage.SecondaryMissing
            ? new[] { (L10n.Tr("Wk"), StatusCards.MeterFor(input.CodexUsage.FiveHour, L10n.Tr("Week"), input.ShowsRemaining, input.Now, awaiting)) }
            : new[]
            {
                (L10n.Tr("5h (card)"), StatusCards.MeterFor(input.CodexUsage.FiveHour, L10n.Tr("5h"), input.ShowsRemaining, input.Now, awaiting)),
                (L10n.Tr("Wk"), StatusCards.MeterFor(input.CodexUsage.Weekly, L10n.Tr("Week"), input.ShowsRemaining, input.Now, awaiting)),
            };
        var windows = BuildWindows(raw);
        if (windows.Count == 0) return null;
        var stale = StatusCards.QuotaAges((input.CodexUsage, input.CodexUpdatedAt, false), input.Now, input.RefreshInterval, awaiting).Count > 0;
        var plan = string.IsNullOrWhiteSpace(input.CodexUsage.Plan) ? null : input.CodexUsage.Plan.ToUpperInvariant();
        return new StatusQuotaSource(QuotaPoolIds.Codex, "Codex", IsNativeDirect: true, windows, stale, plan);
    }

    private static StatusQuotaSource? BuildKimiSource(QuotaPoolInput input)
    {
        if (!input.IsHostShown(DisplayProvider.Kimi) || !input.IsHostDetected(DisplayProvider.Kimi))
            return null;
        if (input.KimiSnapshot is not { } snapshot) return null;
        var awaiting = StatusCards.AwaitingText(DisplayProvider.Kimi);
        WindowUsage Slot(KimiQuotaWindow? w, double period) => w is { } kw
            ? new WindowUsage(kw.UsedPercent, kw.ResetAt, input.KimiErrorCaption, period)
            {
                Kept = input.KimiErrorCaption is not null,
                Observed = true,
            }
            : WindowUsage.Unknown;

        var raw = new List<(string Label, StatusMeter Meter)>();
        if (snapshot.FiveHour is { } five)
            raw.Add((L10n.Tr("5h (card)"), StatusCards.MeterFor(Slot(five, 5 * 3600), L10n.Tr("5h"), input.ShowsRemaining, input.Now, awaiting)));
        if (snapshot.Weekly is { } week)
            raw.Add((L10n.Tr("Wk"), StatusCards.MeterFor(Slot(week, 7 * 86400), L10n.Tr("Week"), input.ShowsRemaining, input.Now, awaiting)));
        var windows = BuildWindows(raw);
        if (windows.Count == 0) return null;

        var longer = snapshot.Weekly is not null ? Slot(snapshot.Weekly, 7 * 86400) : Slot(snapshot.Month, 30 * 86400);
        var appUsage = new AppUsage(Slot(snapshot.FiveHour, 5 * 3600), longer, input.KimiPlanBadge?.ToLowerInvariant());
        var monthEnded = snapshot.Month?.ResetAt is { } monthReset && monthReset <= input.Now;
        var stale = StatusCards.QuotaAges((appUsage, input.KimiUpdatedAt, monthEnded), input.Now, input.RefreshInterval, awaiting).Count > 0;
        var plan = string.IsNullOrWhiteSpace(input.KimiPlanBadge) ? null : input.KimiPlanBadge.ToUpperInvariant();
        return new StatusQuotaSource(QuotaPoolIds.Kimi, "Kimi", IsNativeDirect: true, windows, stale, plan);
    }

    private static StatusQuotaSource? BuildAgyGeminiSource(QuotaPoolInput input)
    {
        if (!input.IsHostShown(DisplayProvider.Antigravity) || !input.IsHostDetected(DisplayProvider.Antigravity))
            return null;
        if (input.AgySnapshot is not { } snapshot) return null;
        return BuildAgyPoolSource(
            QuotaPoolIds.AgyGemini,
            "AGY",
            isNativeDirect: true,
            requireReading: false,
            snapshot.GeminiFiveHour,
            snapshot.GeminiWeekly,
            input);
    }

    private static StatusQuotaSource? BuildAgyThirdPartySource(QuotaPoolInput input)
    {
        if (!input.IsHostShown(DisplayProvider.Antigravity) || !input.IsHostDetected(DisplayProvider.Antigravity))
            return null;
        if (input.AgySnapshot is not { } snapshot) return null;
        if (snapshot.ThirdPartyFiveHour is null && snapshot.ThirdPartyWeekly is null) return null;
        // 严格要求 Antigravity 非 Gemini 池已有有效读数，避免 AGY 未登录或纯空白同步态刷到 Claude / GPT 卡上。
        return BuildAgyPoolSource(
            QuotaPoolIds.AgyThirdParty,
            "Antigravity",
            isNativeDirect: false,
            requireReading: true,
            snapshot.ThirdPartyFiveHour,
            snapshot.ThirdPartyWeekly,
            input);
    }

    private static StatusQuotaSource? BuildAgyPoolSource(
        string poolId,
        string sourceLabel,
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
        var raw = new List<(string Label, StatusMeter Meter)>();
        if (fiveHour is not null)
            raw.Add((L10n.Tr("5h (card)"), StatusCards.MeterFor(fiveUsage, L10n.Tr("5h"), input.ShowsRemaining, input.Now, awaiting)));
        if (weekly is not null)
            raw.Add((L10n.Tr("Wk"), StatusCards.MeterFor(weekUsage, L10n.Tr("Week"), input.ShowsRemaining, input.Now, awaiting)));

        var windows = BuildWindows(raw);
        if (windows.Count == 0) return null;
        if (requireReading && !windows.Any(w => w.Used is { } u && double.IsFinite(u))) return null;

        var poolUsage = new AppUsage(fiveUsage, weekUsage);
        var stale = StatusCards.QuotaAges((poolUsage, input.AgyUpdatedAt, false), input.Now, input.RefreshInterval, awaiting).Count > 0;
        return new StatusQuotaSource(poolId, sourceLabel, isNativeDirect, windows, stale, Plan: null);
    }

    /// 按窗口自己的标签认，不按位置：Kimi 缺 5 小时窗口时列表是“周、月”。
    internal static StatusQuota? QuotaOf(IEnumerable<StatusMeter> meters, bool stale)
    {
        var fiveHours = L10n.Tr("5h");
        var week = L10n.Tr("Week");
        var windows = new List<(string Label, StatusMeter Meter)>();
        foreach (var meter in meters)
        {
            if (meter.Label == fiveHours) windows.Add((L10n.Tr("5h (card)"), meter));
            else if (meter.Label == week) windows.Add((L10n.Tr("Wk"), meter));
        }
        return Quota(windows, stale);
    }

    /// 读不到的窗口不显示（不写“—”）；等同步的写“同步中”。
    internal static StatusQuota? Quota(IEnumerable<(string Label, StatusMeter Meter)> windows, bool stale)
    {
        var list = BuildWindows(windows);
        return list.Count == 0 ? null : new StatusQuota(list, stale);
    }

    private static List<StatusQuotaWindow> BuildWindows(IEnumerable<(string Label, StatusMeter Meter)> windows)
    {
        var list = new List<StatusQuotaWindow>();
        foreach (var (label, meter) in windows)
        {
            if (meter.Used is { } used && double.IsFinite(used))
            {
                var shownRatio = meter.Shown is { } r && double.IsFinite(r) ? Math.Clamp(r, 0, 1) : Math.Clamp(used, 0, 1);
                var compact = $"{Math.Round(shownRatio * 100, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)}%";
                list.Add(new StatusQuotaWindow(label, compact, used) { Ratio = shownRatio });
            }
            else if (meter.Resets is not null)
            {
                list.Add(new StatusQuotaWindow(label, L10n.Tr("syncing"), null) { Ratio = null });
            }
        }
        return list;
    }

    /// 全员卡的合计：各家今天和本月的 token 加起来。某家的数字停在昨天（或上个月），
    /// 这一项就不算它，免得一家过期把整行变成“—”；一家都没有当天的数字才写“—”。
    public static StatusTokens Total(IEnumerable<TokenTotals?> totals, TokenCountMode mode, DateTimeOffset now)
    {
        var list = totals.OfType<TokenTotals>().ToList();
        var label = L10n.Tr("Total");
        if (list.Count == 0) return new StatusTokens(label, L10n.Tr("Not scanned yet"), "", "—", "");
        var billable = mode == TokenCountMode.Billable;
        var local = now.ToLocalTime();
        var todays = list.Where(t => t.AsOf.ToLocalTime().Date == local.Date).ToList();
        var months = list.Where(t => t.AsOf.ToLocalTime() is var at && at.Year == local.Year && at.Month == local.Month).ToList();
        var today = todays.Count == 0 ? "—" : Formatting.CompactTokens(todays.Sum(t => billable ? t.TodayBillable : t.Today));
        var month = months.Count == 0 ? "—" : Formatting.CompactTokens(months.Sum(t => billable ? t.MonthBillable : t.Month));
        return new StatusTokens(label, $"{L10n.Tr("today")} {today}", today, L10n.TrFormat("{0} this month", month), month);
    }

    /// 一个角色的 token：ByModel 下直接读取互斥模型家族桶（不再手工把 Cursor 加到 Grok 上），
    /// ByHost 下保留 Grok 含 Cursor 的宿主口径。
    public static TokenTotals? Totals(DisplayProvider character) =>
        DrawerStore.Shared.PetRoutingMode == PetRoutingMode.ByModel
            ? CostStore.Shared.TotalsForModel(character.Character())
            : character == DisplayProvider.Grok
                ? TokenTotals.Sum(CostStore.Shared.Totals(DisplayProvider.Grok), CostStore.Shared.Totals(DisplayProvider.Cursor))
                : CostStore.Shared.Totals(character);

    /// 内容 key 用：行的全部可见文字和状态，不含时间。
    public static string Key(IEnumerable<StatusTaskRow> rows)
    {
        var key = new StringBuilder();
        foreach (var row in rows)
        {
            key.Append(row.Id).Append('|').Append((int)row.Kind).Append('|').Append(row.Depth.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(row.Name).Append('|').Append((int)row.State).Append('|').Append(row.Word)
                .Append('|').Append(row.Activity).Append('|').Append(row.Object).Append('|').Append(row.SourceBadge)
                // 只记有没有缓存率、有没有速度，不记数字：数字每 5 秒变一次，由卡原地更新，不重建。
                .Append('|').Append(row.Metrics?.CachePercent is not null ? 'c' : '-').Append(row.Metrics?.Speed is not null ? 's' : '-')
                .Append('\n');
        }
        return key.ToString();
    }
}
