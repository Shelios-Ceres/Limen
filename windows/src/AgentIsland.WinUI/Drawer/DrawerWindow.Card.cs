using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.WinUI.Shell;
using Microsoft.UI.Dispatching;
using Windows.Foundation;

namespace AgentIsland.WinUI.Drawer;

// The hover card: opening, refreshing and closing it, and what it says.
internal sealed partial class DrawerWindow
{
    /// Hovering a character opens a card pointing at it; null stacks every
    /// character's status in one card.
    private void OpenCard(Bot? only)
    {
        _cardClose.Stop();
        _cardClose.Interval = TimeSpan.FromMilliseconds(250);
        _cardBot = only;
        // What the queue held is on the card's list.
        foreach (var bot in _bots.Where(b => only is null || b == only)) bot.Speech.Clear();
        if (only is null) Hush();
        else only.Bubble?.Hide(animated: false);
        ShowCard();
        ReadMetricsNow();
    }

    /// 卡关着时 Poll 不读日志；卡一打开就在后台补读一次，读数有了再刷新卡
    /// （第一帧先按已有的读数画，没有就先不写指标）。
    private async void ReadMetricsNow()
    {
        try
        {
            var sessions = ActivityMonitor.Shared.Sessions;
            var changed = await Task.Run(() => SessionMetricsStore.Shared.Refresh(sessions));
            if (changed && !_closed) RefreshCard();
        }
        catch (Exception error)
        {
            CrashLog.Write(error, "Drawer metrics");
        }
    }

    // 上次因为缓存率和速度刷新卡的时刻（秒，_clock）。
    private double _metricsCardAt;

    private void RefreshCard()
    {
        if (_closed || !_card.IsOpen || _cardRefreshPending) return;
        _cardRefreshPending = true;
        if (!_queue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _cardRefreshPending = false;
            if (!_closed && _card.IsOpen) ShowCard();
        })) _cardRefreshPending = false;
    }

    /// The card of the character the provider works under (Grok's for Cursor).
    private void RefreshCardFor(DisplayProvider provider)
    {
        if (_cardBot is null || _cardBot.Provider == provider.Character()) RefreshCard();
    }

    /// 卡上显示的：任务列表、多源紧凑额度、警告和 token。应用不在时头部右侧写它为什么不在。
    private StatusCard CardFor(Bot bot, CharacterTheme theme)
    {
        var mode = DrawerStore.Shared.PetRoutingMode;
        var card = StatusCards.For(bot.Provider, bot.Phase, bot.Detail, bot.Running) with
        {
            Name = ProviderIdentity.CharacterDisplayName(bot.Provider, mode),
            TaskRows = TasksFor(bot, theme, mode),
            Quota = StatusTaskRows.Quota(bot.Provider, mode),
            Loading = !ActivityMonitor.Shared.HasScanned,
            Warnings = AgentReports.Warnings(bot.Provider),
            Away = bot.Rest is { } rest ? RestDetail(rest, bot.Provider, _presence) : null,
        };
        return RoutedActivity.SanitizeCardForRouting(
            card, mode, ProviderVisibilityStore.Shared.IsCharacterDetected(bot.Provider));
    }

    /// 这个角色名下各会话的任务列表。角色自己的头号会话用角色正在演的 phase，好和动画说的一致。
    /// Grok 的角色演的可能是 Cursor 的 phase（SharedSubscription.Pick），那时不挂到 Grok 的会话上。
    private IReadOnlyList<StatusTaskRow> TasksFor(Bot bot, CharacterTheme theme, PetRoutingMode mode)
    {
        var monitor = ActivityMonitor.Shared;
        var sessions = monitor.Sessions.Where(s => ModelFamilyRouter.Route(s.Tool, s.Model, mode) == bot.Provider);
        var phases = new Dictionary<string, PhaseReading>(monitor.Phases, StringComparer.Ordinal);
        if (mode == PetRoutingMode.ByModel)
        {
            if (bot.Rest is null && bot.Phase != AgentPhase.Idle
                && _activity.ForCharacter(bot.Provider).Phase == bot.Phase
                && _leadSessions.TryGetValue(bot.Provider, out var leadId))
            {
                phases[leadId] = new PhaseReading(bot.Phase, bot.Detail, null);
            }
        }
        else if (bot.Rest is null && bot.Phase != AgentPhase.Idle
            && _activity.ForProvider(bot.Tool.ToDisplayProvider()).Phase == bot.Phase
            && monitor.ThreadFor(bot.Tool) is { } thread)
        {
            phases[bot.Tool.RawValue() + ":" + thread.SessionId] = new PhaseReading(bot.Phase, bot.Detail, null);
        }
        return StatusTaskRows.Build(
            sessions, phases, DateTimeOffset.UtcNow, theme == CharacterTheme.Pixel,
            SessionMetricsStore.Shared.Snapshot(), bot.Provider, mode);
    }

    /// 全员卡的面板：智能选取当前钉住额度池（优先有活跃会话且有有效池的模型，否则取首个已就绪有效池），
    /// 底部一行是所有检测到的角色（含收起、隐藏的）的 token 合计（D2）。
    private HoverCardPanel PanelFor(IReadOnlyList<Bot> bots, IReadOnlyList<(StatusCard Card, uint Swatch)> sections)
    {
        var mode = DrawerStore.Shared.PetRoutingMode;
        var candidates = bots.Zip(sections, (bot, section) => (
            section.Card.Provider,
            HasActiveSession: section.Card.TaskRows.Count > 0 || bot.Running > 0 || bot.Phase != AgentPhase.Idle,
            section.Card.Quota));
        var picked = StatusTaskRows.PickPinnedPanelQuota(candidates, mode);
        // Pass the six mutually exclusive model-family buckets individually so Cursor is never
        // double-counted AND StatusTaskRows.Total still filters stale per-bucket AsOf dates independently.
        var total = StatusTaskRows.Total(
            AgentIsland.Cost.CostStore.ModelFamilies.Select(AgentIsland.Cost.CostStore.Shared.TotalsForModel),
            TokenCountModeStore.Shared.Mode, DateTimeOffset.Now);
        if (picked is null) return new HoverCardPanel(null, "", total, 0);
        var pinnedSwatch = Brand.Readable(DrawerLooks.Swatch(picked.Provider, _theme), Brand.IsDark());
        return new HoverCardPanel(picked.Quota, picked.Label, total, pinnedSwatch);
    }

    private void ShowCard()
    {
        if (!_shown) return;
        var dark = Brand.IsDark();
        var pixel = _theme == CharacterTheme.Pixel;
        var bots = Ordered(_bots.Where(b => b.Visible && (_cardBot is null || b == _cardBot))).ToList();
        var sections = bots
            .Select(b => (CardFor(b, _theme), Brand.Readable(SwatchOf(b), dark)))
            .ToList();
        var height = WindowHeightDip(_bots.Count(b => b.Visible));
        var anchor = _cardBot?.Bounds ?? new Rect(InnerInset, height / 2 - BotSize / 2, BotSize, BotSize);
        _card.Show(sections, pixel, DrawerStore.Shared.Side == DrawerSide.Right, anchor,
            CardArea(), _reducedMotion, _cardBot is null ? PanelFor(bots, sections) : null);
    }

    /// Where the card may go: the screen's work area, or with
    /// AGENTISLAND_DEBUG_WORK_HEIGHT=<DIP> only that much of it, to check the
    /// all-agents card's columns as on a shorter screen.
    private Rect CardArea()
    {
        var area = WorkAreaDip();
        if (double.TryParse(Environment.GetEnvironmentVariable("AGENTISLAND_DEBUG_WORK_HEIGHT"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var height) && height > 0 && height < area.Height)
        {
            area.Height = height;
        }
        return area;
    }

    /// Closes the card once the pointer is off every character and off the card;
    /// the region clips the window, so leaving one circle for the next exits it first.
    private void CloseCardUnlessHovered()
    {
        _cardClose.Stop();
        // 指针停在卡片本体上时保持打开（支持单角色卡与全员卡滚轮浏览长任务列表）：
        // 全员卡沿用 D5 的 1 秒复查间隔，单角色卡按 250ms 周期复查，指针离开卡片和机器人后自动关闭不挂死。
        if (CursorOnCard())
        {
            _cardClose.Interval = _cardBot is null ? TimeSpan.FromSeconds(1) : TimeSpan.FromMilliseconds(250);
            _cardClose.Start();
            return;
        }
        if (BotUnderCursor() is { } bot && _cardBot is not null)
        {
            if (bot != _cardBot) OpenCard(bot);
            return;
        }
        _card.Hide(animated: true);
        _cardBot = null;
    }

    /// 按指针的屏幕位置换算成抽屉的 DIP 去比对卡片本体范围（与卡片是否可滚动命中解耦，离开后可靠关闭）。
    private bool CursorOnCard()
    {
        if (!Platform.Win32.GetCursorPos(out var cursor)) return false;
        var scene = _scene;
        return _card.Covers(new Point((cursor.X - scene.Left) / scene.Scale, (cursor.Y - scene.Top) / scene.Scale));
    }

    private void OpenCardIfStillHovered()
    {
        _cardIntent.Stop();
        if (_pressed is null && !_cardHeldBack && BotUnderCursor() is { } bot) OpenCard(bot);
    }
}
