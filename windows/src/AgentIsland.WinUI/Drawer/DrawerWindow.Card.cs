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
        ReadPreviewsNow();
    }

    /// 卡片打开后在后台提取末条回复脱敏预览，避免阻塞 UI 线程；隐私开关关闭时短路 0 I/O。
    private async void ReadPreviewsNow()
    {
        if (!DrawerStore.Shared.ShowReplyPreview) return;
        try
        {
            var sessions = ActivityMonitor.Shared.Sessions;
            var changed = await Task.Run(() => ReplyPreviewStore.Shared.Refresh(sessions));
            if (changed && !_closed) RefreshCard();
        }
        catch (Exception error)
        {
            CrashLog.Write(error, "Drawer previews");
        }
    }

    private void OnCardAckRequested(string ackKey)
    {
        if (_closed) return;
        WaitingAckStore.Shared.Ack(ackKey);
    }

    /// 本地已阅投影后立即绕过 2s MinDwellSeconds 同步宠物状态、收回气泡并刷新卡片。
    private void OnAckProjected()
    {
        if (_closed) return;
        _queue.TryEnqueue(() =>
        {
            if (_closed) return;
            foreach (var bot in _bots) bot.PhaseSince = double.NegativeInfinity;
            PumpSpeech(_clock.Elapsed.TotalSeconds);
            Poll();
            RefreshCard();
        });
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
    /// 直接构造 StatusCard，跳过不再渲染的 StatusCards.Meters / CardNotes / Plan 浪费计算。
    private StatusCard CardFor(Bot bot, CharacterTheme theme, QuotaPoolInput quotaInput)
    {
        var card = new StatusCard(
            bot.Provider,
            ProviderIdentity.ModelDisplayName(bot.Provider),
            DrawerLooks.PhaseLabel(bot.Phase),
            bot.Detail,
            StatusCards.Tasks(bot.Running),
            Array.Empty<StatusMeter>(),
            StatusCards.TokensForModel(bot.Provider),
            Array.Empty<StatusPhrase>())
        {
            TaskRows = TasksFor(bot, theme),
            Quota = StatusTaskRows.ResolveQuota(bot.Provider, quotaInput),
            Loading = !ActivityMonitor.Shared.HasScanned,
            Warnings = AgentReports.Warnings(bot.Provider),
            Away = bot.Rest is { } rest ? RestDetail(rest, bot.Provider, quotaInput) : null,
        };
        return RoutedActivity.SanitizeCardForRouting(
            card, ProviderVisibilityStore.Shared.IsDetected(bot.Provider.Character()));
    }

    /// 这个角色名下各会话的任务列表。角色自己的头号会话用角色正在演的 phase，好和动画说的一致。
    private IReadOnlyList<StatusTaskRow> TasksFor(Bot bot, CharacterTheme theme)
    {
        var monitor = ActivityMonitor.Shared;
        var sessions = monitor.Sessions.Where(s => ModelFamilyRouter.Route(s.Tool, s.Model) == bot.Provider);
        var phases = new Dictionary<string, PhaseReading>(monitor.Phases, StringComparer.Ordinal);
        if (bot.Rest is null && bot.Phase != AgentPhase.Idle
            && _activity.ForCharacter(bot.Provider).Phase == bot.Phase
            && _leadSessions.TryGetValue(bot.Provider, out var leadId))
        {
            phases[leadId] = new PhaseReading(bot.Phase, bot.Detail, null);
        }
        return StatusTaskRows.Build(
            sessions, phases, DateTimeOffset.UtcNow, theme == CharacterTheme.Pixel,
            SessionMetricsStore.Shared.Snapshot(), bot.Provider,
            DrawerStore.Shared.ShowReplyPreview ? ReplyPreviewStore.Shared.Snapshot() : null);
    }

    /// 全员卡的面板：智能选取当前钉住额度池（优先有活跃会话且有有效池的模型，否则取首个已就绪有效池），
    /// 底部一行是所有检测到的角色（含收起、隐藏的）的 token 合计（D2）。
    private HoverCardPanel PanelFor(IReadOnlyList<Bot> bots, IReadOnlyList<(StatusCard Card, uint Swatch)> sections)
    {
        var candidates = bots.Zip(sections, (bot, section) => (
            section.Card.Provider,
            HasActiveSession: section.Card.TaskRows.Count > 0 || bot.Running > 0 || bot.Phase != AgentPhase.Idle,
            section.Card.Quota));
        var picked = StatusTaskRows.PickPinnedPanelQuota(candidates);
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
        var quotaInput = QuotaPoolInput.FromStores();
        var sections = bots
            .Select(b => (CardFor(b, _theme, quotaInput), Brand.Readable(SwatchOf(b), dark)))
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
