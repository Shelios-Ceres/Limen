using AgentIsland.Core;
using AgentIsland.Model;
using AgentIsland.WinUI.Drawer;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

public static class DrawerPresentationTests
{
    public static void RunAll()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("Grok's character carries Cursor's work, each provider keeps its own", TestIndependentActivity),
            ("Grok's character follows the latest frame of both apps", TestActivityChanges),
            ("Cursor never gets a character of its own", TestVisibilityChoices),
            ("empty drawer fallback does not overwrite visibility choices", TestVisibilityFallback),
            ("one switch per character, none for Cursor", TestSwitches),
            ("the Agents page lists the shown in order, the rest below", TestLineup),
            ("pixel card rebuilds across DPI changes", TestPixelScale),
            ("glass card keeps its DPI-independent content cache", TestGlassScale),
            ("the card rebuilds for its task rows, not for notes it no longer shows", TestTaskKey),
            ("hover card caps height at 78% of work area and enables scroll only when overflowed", TestHoverCardHeightAndScroll),
            ("hover card clamps vertically and horizontally inside the work area without overflowing bottom", TestHoverCardClampPosition),
            ("metrics wrap memory rebounds to inline once speed disappears, while staying stable within the same shape", TestMetricsWrapMemory),
        };
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"PASS {name}");
        }
        Console.WriteLine("DrawerPresentationTests GREEN");
    }

    private static DrawerActivityFrame Frame(AgentPhase cursor, string? detail, int running) => new(new[]
    {
        (DisplayProvider.Grok, AgentPhase.Idle, (string?)null, 0),
        (DisplayProvider.Cursor, cursor, detail, running),
    });

    private static void TestIndependentActivity()
    {
        var frame = Frame(AgentPhase.Writing, "Edit", 2);
        Expect(frame.ForCharacter(DisplayProvider.Grok) == new DrawerActivity(AgentPhase.Writing, "Edit", 2),
            "Grok's character follows Cursor, without naming it");
        Expect(frame.ForProvider(DisplayProvider.Grok) == DrawerActivity.Idle, "Grok's own reading stays idle");
        Expect(frame.ForProvider(DisplayProvider.Cursor) == new DrawerActivity(AgentPhase.Writing, "Edit", 2),
            "Cursor keeps its own phase, detail and running count");
    }

    private static void TestActivityChanges()
    {
        var finished = Frame(AgentPhase.Finished, null, 0);
        Expect(finished.ForCharacter(DisplayProvider.Grok) == new DrawerActivity(AgentPhase.Finished, null, 0),
            "next frame replaces activity without stale tasks");
        var grokWorks = new DrawerActivityFrame(new[]
        {
            (DisplayProvider.Grok, AgentPhase.Running, (string?)"Bash", 1),
            (DisplayProvider.Cursor, AgentPhase.Idle, (string?)null, 0),
        });
        Expect(grokWorks.ForCharacter(DisplayProvider.Grok) == new DrawerActivity(AgentPhase.Running, "Bash", 1),
            "Grok's own work needs no app name");
        Expect(finished.ForProvider(DisplayProvider.Claude) == DrawerActivity.Idle, "missing observation is safely idle");
    }

    private static void TestVisibilityChoices()
    {
        var requested = new Dictionary<DisplayProvider, bool>
        {
            [DisplayProvider.Claude] = true,
            [DisplayProvider.Grok] = true,
            [DisplayProvider.Cursor] = true,
        };
        var shown = DrawerVisibility.Characters(requested);
        Expect(shown[DisplayProvider.Grok] && !shown[DisplayProvider.Cursor], "Cursor shows as Grok's character");
        requested[DisplayProvider.Grok] = false;
        requested[DisplayProvider.Cursor] = false;
        var hidden = DrawerVisibility.Characters(requested);
        Expect(!hidden[DisplayProvider.Grok] && !hidden[DisplayProvider.Cursor] && hidden[DisplayProvider.Claude],
            "Grok's choice hides the character");
    }

    private static void TestVisibilityFallback()
    {
        var requested = DisplayProviders.All.ToDictionary(provider => provider, _ => false);
        var shown = DrawerVisibility.Characters(requested);
        Expect(shown.Count(pair => pair.Value) == 1 && shown[DisplayProvider.Claude], "fallback leaves one reachable character");
        Expect(requested.All(pair => !pair.Value), "fallback does not masquerade as a saved preference");
    }

    private static void TestLineup()
    {
        var order = new[] { DisplayProvider.Codex, DisplayProvider.Claude, DisplayProvider.Cursor, DisplayProvider.Kimi, DisplayProvider.DeepSeek, DisplayProvider.Grok };
        var lineup = DrawerVisibility.Lineup(order, provider => provider is not (DisplayProvider.Claude or DisplayProvider.DeepSeek));
        Expect(lineup.Select(e => e.Provider).SequenceEqual(new[]
            {
                DisplayProvider.Codex, DisplayProvider.Kimi, DisplayProvider.Grok, DisplayProvider.Claude, DisplayProvider.DeepSeek,
            }), "the shown keep the order, the rest follow in it");
        Expect(lineup.Select(e => e.Shown).SequenceEqual(new[] { true, true, true, false, false }), "each says whether it shows");
        Expect(lineup.All(e => e.Provider != DisplayProvider.Cursor), "Cursor is on Grok's card, not its own");
    }

    private static void TestSwitches()
    {
        var requested = new (DisplayProvider Provider, bool Requested)[]
        {
            (DisplayProvider.Claude, true), (DisplayProvider.Grok, false), (DisplayProvider.Cursor, false),
        };
        var switches = DrawerVisibility.Switches(requested);
        Expect(switches.Select(s => s.Provider).SequenceEqual(new[] { DisplayProvider.Claude, DisplayProvider.Grok }),
            "one switch per character, Grok's standing for Cursor");
        Expect(DisplayProvider.Cursor.Character() == DisplayProvider.Grok && !DisplayProvider.Cursor.HasCharacter()
            && DisplayProvider.Kimi.HasCharacter(), "Cursor works under Grok's character");
    }

    private static readonly (StatusCard Card, uint Swatch)[] Sections =
    {
        (new StatusCard(DisplayProvider.Cursor, "Cursor", "Idle", null, null,
            Array.Empty<StatusMeter>(), null, Array.Empty<StatusPhrase>()), 0x3388FF),
    };

    private static void TestPixelScale()
    {
        var first = HoverCardContentKey.Create(Sections, false, true, 1);
        var moved = HoverCardContentKey.Create(Sections, false, true, 1.5);
        Expect(first != moved, "identical data at a new DPI cannot reuse old pixel fonts and measurements");
        Expect(first == HoverCardContentKey.Create(Sections, false, true, 1), "returning to the original DPI is stable");
    }

    /// 任务行的状态一变卡就重建；卡上已不显示的 note（“N 分钟前更新”）变了不重建。
    private static void TestTaskKey()
    {
        var card = Sections[0].Card with
        {
            TaskRows = new[] { new StatusTaskRow("a", StatusRowKind.Task, 0, "Refactor", StatusTaskState.Running, "Editing") { Activity = "Editing code" } },
        };
        string Key(StatusCard c, HoverCardPanel? panel = null) => HoverCardContentKey.Create(new[] { (c, 0x3388FFu) }, false, false, 1, panel);
        var before = Key(card);
        Expect(before != Key(card with { TaskRows = new[] { card.TaskRows[0] with { State = StatusTaskState.NeedsYou } } }), "a row that changes state rebuilds");
        Expect(before == Key(card with { Note = new[] { new StatusPhrase("Quota updated 3 min ago", Array.Empty<string>()) } }), "a note the card no longer shows does not rebuild");
        Expect(before != Key(card, new HoverCardPanel(null, "Claude", null)), "the all-agents panel is part of the key");
    }

    private static void TestGlassScale() =>
        Expect(HoverCardContentKey.Create(Sections, false, false, 1) == HoverCardContentKey.Create(Sections, false, false, 1.5),
            "system-font content does not rebuild solely for scale");

    private static void TestHoverCardHeightAndScroll()
    {
        // 标准 1080p 工作区（1040 DIP）：Math.Floor((1040 - 12) * 0.78) = 801
        Expect(HoverCardLayout.MaxCardHeight(1040), 801.0);
        // 150% DPI 常见工作区高度（693 DIP）：Math.Floor((693 - 12) * 0.78) = 531
        Expect(HoverCardLayout.MaxCardHeight(693), 531.0);
        // 超矮窗口触发最小限高保护 120 DIP
        Expect(HoverCardLayout.MaxCardHeight(120), 120.0);
        Expect(HoverCardLayout.MaxCardHeight(0), 120.0);

        // 未超限：精准贴合内容、关闭滚动
        var fits = HoverCardLayout.ResolveHeight(naturalBodyHeight: 300, paddingTop: 13, paddingBottom: 14, areaHeight: 1040);
        Expect(!fits.Scrollable, "content under 78% cap must not scroll");
        Expect(fits.CardHeight, 327.0);
        Expect(fits.ViewportHeight, 300.0);

        // 恰好等于限高：仍不滚动
        var exact = HoverCardLayout.ResolveHeight(naturalBodyHeight: 774, paddingTop: 13, paddingBottom: 14, areaHeight: 1040);
        Expect(!exact.Scrollable, "exact cap fits without scroll");
        Expect(exact.CardHeight, 801.0);
        Expect(exact.ViewportHeight, 774.0);

        // 超过限高：锁定 78% 上限、启用滚动，视口高度扣除上下内边距
        var overflow = HoverCardLayout.ResolveHeight(naturalBodyHeight: 1200, paddingTop: 14, paddingBottom: 14, areaHeight: 1040);
        Expect(overflow.Scrollable, "overflowing content enables vertical scroll");
        Expect(overflow.CardHeight, 801.0);
        Expect(overflow.ViewportHeight, 773.0);
    }

    private static void TestHoverCardClampPosition()
    {
        // 靠底部机器人瞄准时，卡片底边不超过 areaBottom - 6
        var topBottom = HoverCardLayout.ClampTop(aim: 1000, cardHeight: 801, areaTop: 0, areaBottom: 1040);
        Expect(topBottom, 233.0);
        Expect(topBottom + 801 <= 1040 - 6, "card must not overflow work area bottom");

        // 靠顶部机器人瞄准时，卡片顶边不小于 areaTop + 6
        var topTop = HoverCardLayout.ClampTop(aim: 40, cardHeight: 400, areaTop: 20, areaBottom: 1040);
        Expect(topTop, 26.0);

        // 中部瞄准时居中对齐
        var topMid = HoverCardLayout.ClampTop(aim: 500, cardHeight: 200, areaTop: 0, areaBottom: 1040);
        Expect(topMid, 400.0);

        // 水平方向限制在安全边距内
        Expect(HoverCardLayout.ClampLeft(preferredLeft: -50, cardWidth: 336, areaLeft: 0, areaRight: 1920), 6.0);
        Expect(HoverCardLayout.ClampLeft(preferredLeft: 1800, cardWidth: 336, areaLeft: 0, areaRight: 1920), 1578.0);
    }

    private static void TestMetricsWrapMemory()
    {
        var memory = new MetricsWrapMemory();
        var calls = 0;

        // 1) 带速度时放不下 → 折到第 3 行并记住 (id, hasSpeed=true)
        Expect(memory.ShouldPlaceBelow("row-1", hasSpeed: true, () => { calls++; return false; }), "wraps when speed does not fit");
        Expect(calls, 1);

        // 2) 同态（仍带速度）即使状态词短暂变短也不回弹，防止来回跳动
        Expect(memory.ShouldPlaceBelow("row-1", hasSpeed: true, () => { calls++; return true; }), "stays wrapped in same speed state");
        Expect(calls, 1);

        // 3) 2 分钟后速度消失（只剩 Cache XX%，hasSpeed=false）→ 重新测量并回弹回单行
        Expect(!memory.ShouldPlaceBelow("row-1", hasSpeed: false, () => { calls++; return true; }), "rebounds inline when speed disappears and cache fits");
        Expect(calls, 2);

        // 4) 如果速度重新出现（hasSpeed=true）→ 稳定回到第 3 行
        Expect(memory.ShouldPlaceBelow("row-1", hasSpeed: true, () => { calls++; return true; }), "remains wrapped when speed returns");
        Expect(calls, 2);

        // 5) 关闭卡片 Clear() 后完全重置
        memory.Clear();
        Expect(!memory.ShouldPlaceBelow("row-1", hasSpeed: true, () => { calls++; return true; }), "clear resets wrap memory");
        Expect(calls, 3);
    }
}
