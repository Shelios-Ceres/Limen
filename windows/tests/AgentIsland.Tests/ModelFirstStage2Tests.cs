using AgentIsland.Core;
using AgentIsland.Model;
using AgentIsland.WinUI.Drawer;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// Limen Model-First 阶段 2 离线全量单测（0 拉起真实 agy.exe / claude）：
/// 1) 单一原生直属宿主（Gemini 仅 Antigravity、GPT 仅 Codex、Claude 仅 Claude）→ 无 HostGroupHeader、无 SourceBadge；
/// 2) 纯跨宿主（Claude 仅 Antigravity、DeepSeek 仅 Kimi、Grok 仅 Cursor）→ 出 1 个 HostGroupHeader、SourceBadge == null、Tally 不受干扰；
/// 3) 多宿主并存（Claude 下 Antigravity + Claude + Cursor）→ 按组拆分、SourceBadge == null、按最紧急任务置顶与全量稳定次级排序；
/// 4) 子任务折叠兼容（FoldAbove=5/FoldShown=4 + Error/NeedsYou 必露出）且顶层主对话无 3 条截断；
/// 5) ByHost 模式不分组保持原平铺行为；
/// 6) HoverCardContentKey 对宿主分组增减与重排敏感。
public static class ModelFirstStage2Tests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 14, 0, 0, TimeSpan.Zero);

    public static void RunAll()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("Single native-direct host stays flat without HostGroupHeader or SourceBadge", TestSingleNativeHostStaysFlat),
            ("Pure cross-host emits one HostGroupHeader, clears SourceBadge, preserves Cursor under Grok, and keeps Tally clean", TestPureCrossHostGroupingAndTally),
            ("Multi-host grouping sorts by urgency, urgent count, active count, native priority, and enum order", TestMultiHostGroupingAndPriorityOrder),
            ("Subtask folding (FoldAbove=5/FoldShown=4, Error/NeedsYou pinned) and uncapped main conversations work inside host groups", TestSubtaskFoldingAndUncappedMainsInGroups),
            ("ByHost mode stays flat with no HostGroupHeader or SourceBadge", TestByHostRemainsFlat),
            ("HoverCardContentKey reacts to host group header additions, removals, and reorders", TestHoverCardContentKeySensitivity),
            ("Adversarial cases: empty ByModel, Grok+Cursor split, Error tie-break determinism, and AGY 3P sanitize", TestAdversarialGroupingAndSanitize),
        };
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"PASS {name}");
        }
        Console.WriteLine("ModelFirstStage2Tests GREEN");
    }

    private static ScannedSession Session(
        TriggerTool tool,
        string id,
        string label,
        ActivityState status = ActivityState.Working,
        string? model = null,
        bool turnFailed = false,
        PhaseReading? pending = null,
        IReadOnlyList<TaskNode>? children = null) =>
        new(tool, id, @"D:\work\limen", label, Now.AddSeconds(-10), status, null, null, SessionLaunchTarget.Cli)
        {
            Model = model,
            TurnFailed = turnFailed,
            PendingPrompt = pending,
            Children = children ?? Array.Empty<TaskNode>(),
        };

    private static TaskNode Sub(string id, string name, TaskNodeState state, int startedSecondsAgo, AgentPhase? phase = null) =>
        new(id, name, TaskNodeKind.Subagent, state, Now.AddSeconds(-startedSecondsAgo))
        {
            Phase = phase is { } p ? new PhaseReading(p, null, Now) : null,
            UpdatedAt = Now.AddSeconds(-5),
        };

    private static StatusCard CardWith(DisplayProvider provider, string name, IReadOnlyList<StatusTaskRow> rows) =>
        new(provider, name, "", null, null, Array.Empty<StatusMeter>(), null, Array.Empty<StatusPhrase>())
        {
            TaskRows = rows,
        };

    private static void TestSingleNativeHostStaysFlat()
    {
        // Gemini 卡仅 Antigravity
        var agy1 = Session(TriggerTool.Antigravity, "g1", "整理设计稿", model: "gemini-2.5-pro");
        var agy2 = Session(TriggerTool.Antigravity, "g2", "补充单测", model: "gemini-4-neon");
        var geminiRows = StatusTaskRows.Build(
            new[] { agy1, agy2 }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Antigravity, routingMode: PetRoutingMode.ByModel);

        Expect(geminiRows.Count == 2, $"Gemini native-only should emit 2 flat rows (got {geminiRows.Count})");
        Expect(geminiRows.All(r => r.Kind == StatusRowKind.Task && r.IsMain), "Gemini native-only has no HostGroupHeader");
        Expect(geminiRows.All(r => r.SourceBadge is null && !r.IsCrossHost), "Gemini native-only has null SourceBadge and IsCrossHost=false");
        Expect(StatusTaskRows.Tally(geminiRows) == new StatusTally(0, 0, 2), "Gemini native-only tally counts 2 running");

        // GPT 卡仅 Codex
        var codex1 = Session(TriggerTool.Codex, "c1", "修复构建脚本", model: "gpt-5.4");
        var gptRows = StatusTaskRows.Build(
            new[] { codex1 }, new Dictionary<string, PhaseReading>(), Now, pixel: true,
            targetCharacter: DisplayProvider.Codex, routingMode: PetRoutingMode.ByModel);

        Expect(gptRows.Count == 1, $"GPT native-only should emit 1 flat row (got {gptRows.Count})");
        Expect(gptRows[0].Kind == StatusRowKind.Task && gptRows[0].SourceBadge is null && !gptRows[0].IsCrossHost,
            "GPT native-only has no HostGroupHeader or SourceBadge");

        // Claude 卡仅 Claude
        var claude1 = Session(TriggerTool.Claude, "cl1", "重构任务列表", model: "claude-opus-4-6");
        var claudeRows = StatusTaskRows.Build(
            new[] { claude1 }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);

        Expect(claudeRows.Count == 1 && claudeRows[0].Kind == StatusRowKind.Task && claudeRows[0].SourceBadge is null,
            "Claude native-only stays flat without header or badge");
    }

    private static void TestPureCrossHostGroupingAndTally()
    {
        // 1. Claude 卡仅运行 Antigravity
        var agyOnClaude = Session(TriggerTool.Antigravity, "ac1", "跨宿主长标题任务验证宽度归还", model: "claude-opus-4-6");
        var agyWaiting = Session(TriggerTool.Antigravity, "ac2", "等待确认合并", status: ActivityState.NeedsYou,
            model: "claude-sonnet-4-6", pending: new PhaseReading(AgentPhase.Approving, "run_command", Now));
        var claudeRows = StatusTaskRows.Build(
            new[] { agyOnClaude, agyWaiting }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);

        Expect(claudeRows.Count == 3, $"Claude pure cross-host should emit 1 header + 2 mains (got {claudeRows.Count})");
        Expect(claudeRows[0].Kind == StatusRowKind.HostGroupHeader
            && claudeRows[0].Id == "host:antigravity"
            && claudeRows[0].Depth == 0
            && claudeRows[0].Name == "Antigravity",
            "Claude pure AGY emits Antigravity HostGroupHeader");
        Expect(claudeRows[1].Id == agyWaiting.Id && claudeRows[1].State == StatusTaskState.NeedsYou,
            "within group, NeedsYou ranks before Running");
        Expect(claudeRows[2].Id == agyOnClaude.Id && claudeRows[2].State == StatusTaskState.Running,
            "within group, Running follows NeedsYou");
        Expect(claudeRows.All(r => r.SourceBadge is null), "all rows clear inline SourceBadge when grouped");
        Expect(claudeRows.Where(r => r.IsMain).All(r => r.IsCrossHost), "cross-host mains track IsCrossHost=true");
        Expect(StatusTaskRows.Tally(claudeRows) == new StatusTally(1, 0, 1),
            "Tally ignores HostGroupHeader and counts 1 waiting + 1 running");

        // 2. DeepSeek 卡仅运行 Kimi
        var kimiOnDs = Session(TriggerTool.Kimi, "kd1", "跑 DeepSeek 推理基准", model: "deepseek-reasoner");
        var dsRows = StatusTaskRows.Build(
            new[] { kimiOnDs }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.DeepSeek, routingMode: PetRoutingMode.ByModel);

        Expect(dsRows.Count == 2
            && dsRows[0].Kind == StatusRowKind.HostGroupHeader
            && dsRows[0].Id == "host:kimi"
            && dsRows[0].Name == "Kimi"
            && dsRows[1].SourceBadge is null
            && dsRows[1].IsCrossHost,
            "DeepSeek pure Kimi emits Kimi HostGroupHeader with null SourceBadge");
        Expect(StatusTaskRows.Tally(dsRows) == new StatusTally(0, 0, 1), "DeepSeek tally counts 1 running");

        // 3. Grok 卡仅运行 Cursor（Cursor 不折叠为 Grok，必须识别为跨宿主并显示 "Cursor" 组头）
        var cursorOnGrok = Session(TriggerTool.Cursor, "cg1", "在 Cursor 中调试 Grok", model: "grok-4");
        var grokRows = StatusTaskRows.Build(
            new[] { cursorOnGrok }, new Dictionary<string, PhaseReading>(), Now, pixel: true,
            targetCharacter: DisplayProvider.Grok, routingMode: PetRoutingMode.ByModel);

        Expect(grokRows.Count == 2
            && grokRows[0].Kind == StatusRowKind.HostGroupHeader
            && grokRows[0].Id == "host:cursor"
            && grokRows[0].Name == "Cursor"
            && grokRows[1].Id == cursorOnGrok.Id
            && grokRows[1].SourceBadge is null
            && grokRows[1].IsCrossHost,
            "Grok card with Cursor-only session preserves Cursor host identity and emits Cursor group header");
        Expect(StatusTaskRows.Tally(grokRows) == new StatusTally(0, 0, 1), "Grok+Cursor tally ignores HostGroupHeader");
    }

    private static void TestMultiHostGroupingAndPriorityOrder()
    {
        // 1. 紧急度置顶：Claude 卡下同时有 Antigravity (Error)、Cursor (NeedsYou)、Claude (Running)
        var agyErr = Session(TriggerTool.Antigravity, "a-err", "AGY 网络中断错误", status: ActivityState.NeedsYou,
            model: "claude-opus-4-6", turnFailed: true);
        var agyRun = Session(TriggerTool.Antigravity, "a-run", "AGY 正常编译", model: "claude-sonnet-4-6");
        var cursorWait = Session(TriggerTool.Cursor, "cu-wait", "Cursor 等你批准", status: ActivityState.Working,
            model: "claude-sonnet-4-6", pending: new PhaseReading(AgentPhase.Approving, "Bash", Now));
        var claudeRun = Session(TriggerTool.Claude, "cl-run", "Claude 原生在跑", model: "claude-opus-4-6");

        var rows = StatusTaskRows.Build(
            new[] { claudeRun, cursorWait, agyRun, agyErr },
            new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);

        var headers = rows.Where(r => r.Kind == StatusRowKind.HostGroupHeader).ToList();
        Expect(headers.Count == 3, $"expected 3 host group headers (got {headers.Count})");
        Expect(headers[0].Id == "host:antigravity" && headers[0].Name == "Antigravity", "Error group (Antigravity) ranks 1st");
        Expect(headers[1].Id == "host:cursor" && headers[1].Name == "Cursor", "NeedsYou group (Cursor) ranks 2nd");
        Expect(headers[2].Id == "host:claude" && headers[2].Name == "Claude", "Running group (Claude) ranks 3rd");
        Expect(rows.All(r => r.SourceBadge is null), "multi-host grouped rows all have null SourceBadge");

        // 组内顺序：Antigravity 组内 Error 排在 Running 之前
        var agyHeaderIdx = rows.ToList().FindIndex(r => r.Id == "host:antigravity");
        Expect(rows[agyHeaderIdx + 1].Id == agyErr.Id && rows[agyHeaderIdx + 2].Id == agyRun.Id,
            "within Antigravity group, Error precedes Running");

        // Tally 精确计数：1 Waiting (Cursor) + 1 Error (AGY) + 2 Running (AGY + Claude)
        Expect(StatusTaskRows.Tally(rows) == new StatusTally(1, 1, 2),
            $"multi-host tally should be (1, 1, 2), got {StatusTaskRows.Tally(rows)}");

        // 2. 同 groupRank 次级排序：
        // (a) 组内紧急任务数（Rank <= 1）降序：Cursor 有 2 个 NeedsYou vs Claude 有 1 个 NeedsYou → Cursor 在前
        var cuW1 = Session(TriggerTool.Cursor, "cu-w1", "Cursor 等 1", pending: new PhaseReading(AgentPhase.Asking, null, Now));
        var cuW2 = Session(TriggerTool.Cursor, "cu-w2", "Cursor 等 2", pending: new PhaseReading(AgentPhase.Approving, null, Now));
        var clW1 = Session(TriggerTool.Claude, "cl-w1", "Claude 等 1", pending: new PhaseReading(AgentPhase.Asking, null, Now));
        var urgentTieRows = StatusTaskRows.Build(
            new[] { clW1, cuW1, cuW2 }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);
        var urgentHeaders = urgentTieRows.Where(r => r.Kind == StatusRowKind.HostGroupHeader).Select(r => r.Id).ToList();
        Expect(urgentHeaders.SequenceEqual(new[] { "host:cursor", "host:claude" }),
            $"more urgent tasks wins tie at same groupRank (got {string.Join(", ", urgentHeaders)})");

        // (b) 紧急任务数相同，活跃任务数（Rank <= 2）降序：Antigravity 有 2 个 Running vs Claude 有 1 个 Running → Antigravity 在前
        var aR1 = Session(TriggerTool.Antigravity, "ar1", "AGY 1");
        var aR2 = Session(TriggerTool.Antigravity, "ar2", "AGY 2");
        var cR1 = Session(TriggerTool.Claude, "cr1", "Claude 1");
        var activeTieRows = StatusTaskRows.Build(
            new[] { cR1, aR1, aR2 }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);
        var activeHeaders = activeTieRows.Where(r => r.Kind == StatusRowKind.HostGroupHeader).Select(r => r.Id).ToList();
        Expect(activeHeaders.SequenceEqual(new[] { "host:antigravity", "host:claude" }),
            $"more active tasks wins tie when urgent counts match (got {string.Join(", ", activeHeaders)})");

        // (c) 紧急与活跃数均相同 → 原生直属宿主优先（Claude 优先于 Antigravity / Codex），其余按宿主枚举稳定序
        var codexR1 = Session(TriggerTool.Codex, "cx1", "Codex 1");
        var nativeTieRows = StatusTaskRows.Build(
            new[] { aR1, codexR1, cR1 }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);
        var nativeHeaders = nativeTieRows.Where(r => r.Kind == StatusRowKind.HostGroupHeader).Select(r => r.Id).ToList();
        Expect(nativeHeaders.SequenceEqual(new[] { "host:claude", "host:codex", "host:antigravity" }),
            $"native host ranks first on full tie, then enum order Codex < Antigravity (got {string.Join(", ", nativeHeaders)})");

        // (d) 子任务出错提升整棵树与所属宿主组的 groupRank（Running 主对话带 Error 子任务 → 组置顶）
        var agySubErr = Session(TriggerTool.Antigravity, "a-suberr", "AGY 子任务出错",
            children: new[] { Sub("sub-err", "核对接口返回", TaskNodeState.Error, 30) });
        var subErrRows = StatusTaskRows.Build(
            new[] { clW1, agySubErr }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);
        var subErrHeaders = subErrRows.Where(r => r.Kind == StatusRowKind.HostGroupHeader).Select(r => r.Id).ToList();
        Expect(subErrHeaders.SequenceEqual(new[] { "host:antigravity", "host:claude" }),
            "subtask Error elevates its host group above NeedsYou group");
    }

    private static void TestSubtaskFoldingAndUncappedMainsInGroups()
    {
        var heavySubs = new[]
        {
            Sub("s1", "子任务 1", TaskNodeState.Running, 90, AgentPhase.Reading),
            Sub("s2", "子任务 2", TaskNodeState.Running, 80, AgentPhase.Searching),
            Sub("s3", "子任务 3 等待批准", TaskNodeState.WaitingOnYou, 70, AgentPhase.Approving),
            Sub("s4", "子任务 4", TaskNodeState.Running, 60, AgentPhase.Running),
            Sub("s5", "子任务 5 报错", TaskNodeState.Error, 50),
            Sub("s6", "子任务 6", TaskNodeState.Running, 40, AgentPhase.Reading),
            Sub("s7", "子任务 7", TaskNodeState.Running, 30, AgentPhase.Searching),
        };
        var agyHeavy = Session(TriggerTool.Antigravity, "agy-heavy", "主对话带 7 个子任务", children: heavySubs);
        var claudeMains = Enumerable.Range(1, 5)
            .Select(i => Session(TriggerTool.Claude, $"cl-{i}", $"原生主对话 #{i}"))
            .ToArray();

        var all = new[] { agyHeavy }.Concat(claudeMains).ToList();
        var rows = StatusTaskRows.Build(
            all, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);

        // 2 个宿主组头（Antigravity 因 s5 Error 置顶，Claude 在后）
        var headers = rows.Where(r => r.Kind == StatusRowKind.HostGroupHeader).Select(r => r.Id).ToList();
        Expect(headers.SequenceEqual(new[] { "host:antigravity", "host:claude" }), "heavy AGY group with subtask Error ranks 1st");

        // 顶层主对话无 3 条截断（1 AGY + 5 Claude = 6 个主对话全量展示）
        Expect(rows.Count(r => r.IsMain) == 6, $"all 6 main conversations shown without 3-item cap (got {rows.Count(r => r.IsMain)})");
        Expect(rows.Count(r => r.Kind == StatusRowKind.MoreConversations) == 0, "no MoreConversations truncation row");

        // 子任务折叠：7 个子任务触发 FoldAbove=5 -> 露 FoldShown=4 条（含 s3 NeedsYou 与 s5 Error），加 1 条 MoreSubtasks
        var subRows = rows.Where(r => r.Kind == StatusRowKind.Task && r.Depth == 1).ToList();
        Expect(subRows.Count == StatusTaskRows.FoldShown, $"subtasks folded to FoldShown=4 (got {subRows.Count})");
        Expect(subRows.Any(r => r.Id == "s3" && r.State == StatusTaskState.NeedsYou), "NeedsYou subtask pinned visible");
        Expect(subRows.Any(r => r.Id == "s5" && r.State == StatusTaskState.Error), "Error subtask pinned visible");
        Expect(rows.Count(r => r.Kind == StatusRowKind.MoreSubtasks) == 1, "one MoreSubtasks fold row emitted");
        Expect(rows.All(r => r.SourceBadge is null), "no inline SourceBadge anywhere");
    }

    private static void TestByHostRemainsFlat()
    {
        var agy = Session(TriggerTool.Antigravity, "h-agy", "AGY 任务", model: "claude-opus-4-6");
        var claude = Session(TriggerTool.Claude, "h-cl", "Claude 任务", model: "claude-opus-4-6");
        var cursor = Session(TriggerTool.Cursor, "h-cu", "Cursor 任务", model: "grok-4");

        var multiByHost = StatusTaskRows.Build(
            new[] { agy, claude }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByHost);
        Expect(multiByHost.Count == 2, "ByHost emits 2 flat rows");
        Expect(multiByHost.All(r => r.Kind == StatusRowKind.Task && r.SourceBadge is null && !r.IsCrossHost),
            "ByHost never emits HostGroupHeader or SourceBadge");

        var cursorByHost = StatusTaskRows.Build(
            new[] { cursor }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Grok, routingMode: PetRoutingMode.ByHost);
        Expect(cursorByHost.Count == 1 && cursorByHost[0].Kind == StatusRowKind.Task && cursorByHost[0].SourceBadge is null,
            "ByHost keeps Grok+Cursor flat without group header");
    }

    private static void TestHoverCardContentKeySensitivity()
    {
        var claudeNative = Session(TriggerTool.Claude, "k-cl", "原生任务", model: "claude-opus-4-6");
        var agyCross = Session(TriggerTool.Antigravity, "k-agy", "跨宿主任务", model: "claude-opus-4-6");
        var agyCrossErr = Session(TriggerTool.Antigravity, "k-agy", "跨宿主任务", status: ActivityState.NeedsYou, model: "claude-opus-4-6", turnFailed: true);

        // 1. 单一原生平铺 vs 多宿主分组（增减组头）
        var flatRows = StatusTaskRows.Build(
            new[] { claudeNative }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);
        var groupedRows = StatusTaskRows.Build(
            new[] { claudeNative, agyCross }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);

        // 2. 相同两个任务：仅组顺序互换（手动构造重排 vs 真实状态引发重排）
        var agyFirstRows = StatusTaskRows.Build(
            new[] { claudeNative, agyCrossErr }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);
        var reorderedHeadersOnly = new[]
        {
            groupedRows[2], // host:antigravity
            groupedRows[3], // k-agy
            groupedRows[0], // host:claude
            groupedRows[1], // k-cl
        };

        // 3. 同一批会话：ByModel 分组 vs ByHost 平铺
        var byHostRows = StatusTaskRows.Build(
            new[] { claudeNative, agyCross }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByHost);

        string KeyFor(IReadOnlyList<StatusTaskRow> taskRows) =>
            HoverCardContentKey.Create(
                new[] { (CardWith(DisplayProvider.Claude, "Claude", taskRows), 0xCC785Cu) },
                dark: true, pixel: false, scale: 1.0);

        var kFlat = KeyFor(flatRows);
        var kGrouped = KeyFor(groupedRows);
        var kAgyFirst = KeyFor(agyFirstRows);
        var kReordered = KeyFor(reorderedHeadersOnly);
        var kByHost = KeyFor(byHostRows);

        Expect(kFlat != kGrouped, "HoverCardContentKey changes when host groups appear");
        Expect(kGrouped != kByHost, "HoverCardContentKey changes between ByModel grouped and ByHost flat");
        Expect(kGrouped != kReordered, "HoverCardContentKey changes when host groups reorder");
        Expect(kGrouped != kAgyFirst, "HoverCardContentKey changes when urgency promotes a host group");
    }

    private static void TestAdversarialGroupingAndSanitize()
    {
        // (a) ByModel 空会话列表返回空且无组头
        var emptyRows = StatusTaskRows.Build(
            Array.Empty<ScannedSession>(), new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);
        Expect(emptyRows.Count == 0, $"empty ByModel session list returns 0 rows (got {emptyRows.Count})");

        // (b) 同卡 Grok + Cursor 混合：拆出 host:grok（原生优先、IsCrossHost=false）与 host:cursor（IsCrossHost=true）
        var grokNative = Session(TriggerTool.Grok, "gr-1", "Grok 原生任务", model: "grok-4");
        var cursorPeer = Session(TriggerTool.Cursor, "cu-1", "Cursor 跨宿主任务", model: "grok-4");
        var grokMixed = StatusTaskRows.Build(
            new[] { cursorPeer, grokNative }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Grok, routingMode: PetRoutingMode.ByModel);
        var grokMixedHeaders = grokMixed.Where(r => r.Kind == StatusRowKind.HostGroupHeader).Select(r => r.Id).ToList();
        Expect(grokMixedHeaders.SequenceEqual(new[] { "host:grok", "host:cursor" }),
            $"Grok+Cursor split puts native Grok before Cursor on tie (got {string.Join(", ", grokMixedHeaders)})");
        Expect(!grokMixed.Single(r => r.Id == grokNative.Id).IsCrossHost, "Grok native row has IsCrossHost=false");
        Expect(grokMixed.Single(r => r.Id == cursorPeer.Id).IsCrossHost, "Cursor row under Grok card has IsCrossHost=true");
        Expect(grokMixed.All(r => r.SourceBadge is null), "Grok+Cursor grouped rows omit SourceBadge");

        // (c) 两宿主均有 Error（groupRank == 0）时正/反输入顺序下全量次级排序确定性
        var agyErr1 = Session(TriggerTool.Antigravity, "e-agy-1", "AGY 错误 1", status: ActivityState.NeedsYou, model: "claude-opus-4-6", turnFailed: true);
        var agyRun1 = Session(TriggerTool.Antigravity, "e-agy-2", "AGY 活跃 2", model: "claude-opus-4-6");
        var claudeErr1 = Session(TriggerTool.Claude, "e-cl-1", "Claude 错误 1", status: ActivityState.NeedsYou, model: "claude-opus-4-6", turnFailed: true);
        var codexErr1 = Session(TriggerTool.Codex, "e-cx-1", "Codex 错误 1", status: ActivityState.NeedsYou, model: "claude-opus-4-6", turnFailed: true);
        // AGY: groupRank=0, urgent=1, active=2; Claude: groupRank=0, urgent=1, active=1 (native); Codex: groupRank=0, urgent=1, active=1 (non-native)
        // 预期固定序：Antigravity (active=2) > Claude (native) > Codex (non-native)
        var forwardInput = new[] { codexErr1, claudeErr1, agyRun1, agyErr1 };
        var reverseInput = forwardInput.Reverse().ToArray();
        var forwardRows = StatusTaskRows.Build(forwardInput, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);
        var reverseRows = StatusTaskRows.Build(reverseInput, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);
        var forwardHeaders = forwardRows.Where(r => r.Kind == StatusRowKind.HostGroupHeader).Select(r => r.Id).ToList();
        var reverseHeaders = reverseRows.Where(r => r.Kind == StatusRowKind.HostGroupHeader).Select(r => r.Id).ToList();
        var expectedOrder = new[] { "host:antigravity", "host:claude", "host:codex" };
        Expect(forwardHeaders.SequenceEqual(expectedOrder),
            $"Error tie-break forward order should be AGY > Claude > Codex (got {string.Join(", ", forwardHeaders)})");
        Expect(reverseHeaders.SequenceEqual(expectedOrder),
            $"Error tie-break reverse order must be identical (got {string.Join(", ", reverseHeaders)})");
        Expect(StatusTaskRows.Key(forwardRows) == StatusTaskRows.Key(reverseRows),
            "forward and reverse input orders produce identical StatusTaskRows.Key");

        // (d) 未装原生 + AGY 3P 池 + 阶段 2 分组行（SourceBadge == null）端到端过 SanitizeCardForRouting：
        //     纯跨宿主：保留有效 AGY 3P，清空原生未装噪声；混合宿主（含原生主对话）：保留原生警告与额度。
        var agy3pPool = new StatusQuotaSource(
            QuotaPoolIds.AgyThirdParty, "AGY 3P", IsNativeDirect: false,
            new[] { new StatusQuotaWindow("5h", "76%", 0.24) { Ratio = 0.76 } }, Stale: false, Plan: null);
        var nativeStalePool = new StatusQuotaSource(
            QuotaPoolIds.Claude, "Claude", IsNativeDirect: true,
            new[] { new StatusQuotaWindow("5h", "syncing", null) }, Stale: true, Plan: "MAX");
        var combinedQuota = StatusQuota.FromSources(new[] { nativeStalePool, agy3pPool });

        var pureCrossRows = StatusTaskRows.Build(
            new[] { agyRun1 }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);
        Expect(pureCrossRows.All(r => r.SourceBadge is null), "pure cross-host grouped rows have null SourceBadge");
        var pureCrossCard = new StatusCard(
            DisplayProvider.Claude, "Claude", "Working", null, StatusCards.Tasks(1),
            Array.Empty<StatusMeter>(),
            new StatusTokens("Tokens", "Not scanned yet", "", "—", ""),
            new[] { new StatusPhrase("Not detected", Array.Empty<string>()) })
        {
            Plan = "MAX",
            TaskRows = pureCrossRows,
            Quota = combinedQuota,
            Warnings = new[] { "Sign in to Claude Code" },
        };
        var sanitizedPure = RoutedActivity.SanitizeCardForRouting(pureCrossCard, PetRoutingMode.ByModel, nativeDetected: false);
        Expect(sanitizedPure.Warnings.Count == 0 && sanitizedPure.Note.Count == 0 && sanitizedPure.Tokens is null && sanitizedPure.Plan is null,
            "uninstalled native Claude with Stage 2 grouped cross-host rows suppresses native noise");
        Expect(sanitizedPure.Quota is { Sources.Count: 1 } && sanitizedPure.Quota.Sources[0].PoolId == QuotaPoolIds.AgyThirdParty,
            "SanitizeCardForRouting preserves live AGY 3P pool without dropping it");

        var mixedRows = StatusTaskRows.Build(
            new[] { agyRun1, claudeErr1 }, new Dictionary<string, PhaseReading>(), Now, pixel: false,
            targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);
        var mixedCard = pureCrossCard with { TaskRows = mixedRows };
        var sanitizedMixed = RoutedActivity.SanitizeCardForRouting(mixedCard, PetRoutingMode.ByModel, nativeDetected: true);
        Expect(sanitizedMixed.Warnings.Count == 1 && sanitizedMixed.Quota is { Sources.Count: 2 },
            "mixed-host card with native main task preserves native warnings and both quota pools");
    }
}
