using System.Text;
using AgentIsland.Core;
using AgentIsland.Cost;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.Usage;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// 方案 A（按实际模型家族驱动桌面宠物 / 可切换按宿主）离线全量单元测试：
/// 1) ModelFamilyRouter 全家族与前缀/合成/未知/ByHost 路由与 HostBadge；
/// 2) 6 宿主尾段模型提取 + 会话级缓存防闪回 + 中途切模型 + Kimi config.toml 映射 + 子任务不拆树；
/// 3) 解耦不误睡与不误触未安装宿主额度探针；
/// 4) 多宿主同模型聚合（真实宿主分类、优先级选态、仅顶层 Running 累加、全量任务树合并）；
/// 5) HoverCard 跨宿主微标、ByHost 隐藏、纯跨宿主噪声抑制与 Antigravity 4 桶额度不串台；
/// 6) SpeechRoutingGuard 跨宠物去重与旧宿主队列/气泡收敛；
/// 7) PetRoutingMode 持久化默认 ByModel 与往返读写。
public static class ModelRoutingTests
{
    public static void RunAll()
    {
        RouterMapsAllFamiliesAndFallbacks();
        TailExtractionCachingSwitchingAndTaskTrees();
        DecoupledPresenceAndVisibilityNeverTripUninstalledProbes();
        MultiHostSameModelAggregation();
        HoverCardSourceBadgesNoiseSuppressionAndQuotaIsolation();
        SpeechGuardDedupAndOldHostReconcile();
        PetRoutingModePersistenceAndL10n();
        Console.WriteLine("ModelRoutingTests GREEN");
    }

    private static void RouterMapsAllFamiliesAndFallbacks()
    {
        // Gemini -> Antigravity
        Expect(ModelFamilyRouter.FamilyOf("gemini-2.5-pro") == DisplayProvider.Antigravity, "gemini-2.5-pro -> Antigravity");
        Expect(ModelFamilyRouter.FamilyOf("gemini-4-neon") == DisplayProvider.Antigravity, "gemini-4-neon -> Antigravity");
        Expect(ModelFamilyRouter.FamilyOf("gemini") == DisplayProvider.Antigravity, "bare gemini -> Antigravity");
        Expect(ModelFamilyRouter.FamilyOf("models/gemini-2.5-pro") == DisplayProvider.Antigravity, "models/gemini-* -> Antigravity");
        Expect(ModelFamilyRouter.FamilyOf("google/gemini-3.8-flash") == DisplayProvider.Antigravity, "google/gemini-* -> Antigravity");

        // Claude -> Claude
        Expect(ModelFamilyRouter.FamilyOf("claude-opus-4-6") == DisplayProvider.Claude, "claude-opus-4-6 -> Claude");
        Expect(ModelFamilyRouter.FamilyOf("  Anthropic/Claude-Sonnet-5-5  ") == DisplayProvider.Claude, "provider-prefixed mixed-case claude -> Claude");
        Expect(ModelFamilyRouter.FamilyOf("openrouter/anthropic/claude-3.7-sonnet") == DisplayProvider.Claude, "nested prefix claude -> Claude");

        // OpenAI / Codex -> Codex
        Expect(ModelFamilyRouter.FamilyOf("gpt-5.4") == DisplayProvider.Codex, "gpt-* -> Codex");
        Expect(ModelFamilyRouter.FamilyOf("openai/gpt-5") == DisplayProvider.Codex, "openai/gpt-* -> Codex");
        Expect(ModelFamilyRouter.FamilyOf("o1") == DisplayProvider.Codex, "o1 -> Codex");
        Expect(ModelFamilyRouter.FamilyOf("o1-pro") == DisplayProvider.Codex, "o1-* -> Codex");
        Expect(ModelFamilyRouter.FamilyOf("o3") == DisplayProvider.Codex, "o3 -> Codex");
        Expect(ModelFamilyRouter.FamilyOf("openai/o3-mini") == DisplayProvider.Codex, "openai/o3-* -> Codex");
        Expect(ModelFamilyRouter.FamilyOf("o4") == DisplayProvider.Codex, "o4 -> Codex");
        Expect(ModelFamilyRouter.FamilyOf("o4-mini") == DisplayProvider.Codex, "o4-* -> Codex");
        Expect(ModelFamilyRouter.FamilyOf("codex-mini-latest") == DisplayProvider.Codex, "codex* -> Codex");

        // DeepSeek -> DeepSeek
        Expect(ModelFamilyRouter.FamilyOf("deepseek-chat") == DisplayProvider.DeepSeek, "deepseek-chat -> DeepSeek");
        Expect(ModelFamilyRouter.FamilyOf("deepseek/deepseek-reasoner") == DisplayProvider.DeepSeek, "prefixed deepseek -> DeepSeek");
        Expect(ModelFamilyRouter.FamilyOf("kimi-code/deepseek-flash") == DisplayProvider.DeepSeek, "leaf deepseek wins over host prefix");

        // Kimi / Moonshot / k2 / k3d1 -> Kimi
        Expect(ModelFamilyRouter.FamilyOf("kimi-k2-thinking") == DisplayProvider.Kimi, "kimi-* -> Kimi");
        Expect(ModelFamilyRouter.FamilyOf("kimi-code/kimi-for-coding") == DisplayProvider.Kimi, "kimi-code/kimi-for-coding -> Kimi");
        Expect(ModelFamilyRouter.FamilyOf("moonshot-v1-128k") == DisplayProvider.Kimi, "moonshot-* -> Kimi");
        Expect(ModelFamilyRouter.FamilyOf("k2d8-preview") == DisplayProvider.Kimi, "k2* -> Kimi");
        Expect(ModelFamilyRouter.FamilyOf("k3d1-agent") == DisplayProvider.Kimi, "k3d1* -> Kimi");

        // Grok -> Grok
        Expect(ModelFamilyRouter.FamilyOf("grok-4") == DisplayProvider.Grok, "grok-* -> Grok");
        Expect(ModelFamilyRouter.FamilyOf("xai/grok-3-mini") == DisplayProvider.Grok, "xai/grok-* -> Grok");

        // Synthetic / blank / unknown / cursor -> null (fallback to host)
        Expect(ModelFamilyRouter.FamilyOf(null) is null, "null -> null");
        Expect(ModelFamilyRouter.FamilyOf("") is null, "empty -> null");
        Expect(ModelFamilyRouter.FamilyOf("   ") is null, "whitespace -> null");
        Expect(ModelFamilyRouter.FamilyOf("<synthetic>") is null, "<synthetic> -> null");
        Expect(ModelFamilyRouter.FamilyOf("synthetic-2026") is null, "synthetic* -> null");
        Expect(ModelFamilyRouter.FamilyOf("anthropic/<synthetic>") is null, "prefixed <synthetic> -> null");
        Expect(ModelFamilyRouter.FamilyOf("cursor") is null, "cursor -> null");
        Expect(ModelFamilyRouter.FamilyOf("llama-4-scout") is null, "unknown model -> null");

        // Route in ByModel vs ByHost
        Expect(ModelFamilyRouter.Route(TriggerTool.Antigravity, "claude-opus-4-6", PetRoutingMode.ByModel) == DisplayProvider.Claude,
            "ByModel routes AGY running claude to Claude");
        Expect(ModelFamilyRouter.Route(TriggerTool.Antigravity, "claude-opus-4-6", PetRoutingMode.ByHost) == DisplayProvider.Antigravity,
            "ByHost keeps AGY running claude on Antigravity");
        Expect(ModelFamilyRouter.Route(TriggerTool.Cursor, null, PetRoutingMode.ByModel) == DisplayProvider.Grok,
            "Cursor with null model falls back to Grok character");
        Expect(ModelFamilyRouter.Route(TriggerTool.Antigravity, "unknown-model", PetRoutingMode.ByModel) == DisplayProvider.Antigravity,
            "unknown model falls back to host");

        // HostBadge
        Expect(ModelFamilyRouter.HostBadge(TriggerTool.Antigravity) == "via AGY", "AGY badge");
        Expect(ModelFamilyRouter.HostBadge(TriggerTool.Claude) == "via Claude", "Claude badge");
        Expect(ModelFamilyRouter.HostBadge(TriggerTool.Codex) == "via Codex", "Codex badge");
        Expect(ModelFamilyRouter.HostBadge(TriggerTool.DeepSeek) == "via DeepSeek", "DeepSeek badge");
        Expect(ModelFamilyRouter.HostBadge(TriggerTool.Kimi) == "via Kimi", "Kimi badge");
        Expect(ModelFamilyRouter.HostBadge(TriggerTool.Grok) == "via Grok", "Grok badge");
        Expect(ModelFamilyRouter.HostBadge(TriggerTool.Cursor) == "via Cursor", "Cursor badge");

        Console.WriteLine("PASS router: all model families, prefixes, synthetic/unknown fallback, ByHost override, and HostBadge");
    }

    private static void TailExtractionCachingSwitchingAndTaskTrees()
    {
        // 1. Antigravity: PLANNER_RESPONSE + SYSTEM_MESSAGE / CHECKPOINT / USER_EXPLICIT at tail
        var agyDone = SessionTurnState.Antigravity(new[]
        {
            """{"step_index":1,"source":"USER_EXPLICIT","type":"USER_INPUT","created_at":"2026-12-03T01:00:00Z","content":"hi"}""",
            """{"step_index":2,"source":"MODEL","type":"PLANNER_RESPONSE","created_at":"2026-12-03T01:00:05Z","model":"claude-opus-4-6","content":"done"}""",
            """{"step_index":3,"source":"SYSTEM","type":"SYSTEM_MESSAGE","created_at":"2026-12-03T01:00:06Z","model":"gemini-4-neon"}""",
        });
        Expect(agyDone.IsDone && agyDone.Model == "gemini-4-neon", $"AGY extracts latest root model (got '{agyDone.Model}')");

        var agyCheckpoint = SessionTurnState.Antigravity(new[]
        {
            """{"step_index":2,"source":"MODEL","type":"PLANNER_RESPONSE","created_at":"2026-12-03T01:00:05Z","model":"claude-opus-4-6","content":"done"}""",
            """{"step_index":3,"source":"SYSTEM","type":"CHECKPOINT","created_at":"2026-12-03T01:00:06Z","model":"gemini-4-neon"}""",
        });
        Expect(agyCheckpoint.Idle && agyCheckpoint.Model == "gemini-4-neon", $"AGY CHECKPOINT clears turn to Idle while preserving latest model (got '{agyCheckpoint.Model}')");

        var agyNewTurn = SessionTurnState.Antigravity(new[]
        {
            """{"step_index":2,"source":"MODEL","type":"PLANNER_RESPONSE","created_at":"2026-12-03T01:00:05Z","model":"claude-opus-4-6","content":"done"}""",
            """{"step_index":3,"source":"USER_EXPLICIT","type":"USER_INPUT","created_at":"2026-12-03T01:01:00Z","content":"next"}""",
        });
        Expect(!agyNewTurn.IsDone && agyNewTurn.Model == "claude-opus-4-6",
            $"AGY open turn walks back past USER_EXPLICIT to find prior model (got '{agyNewTurn.Model}')");

        // 2. Claude Code: skips <synthetic>, extracts real assistant message.model
        var claude = SessionTurnState.Claude(new[]
        {
            """{"type":"assistant","uuid":"a1","timestamp":"2026-12-03T01:00:00Z","message":{"model":"claude-sonnet-4-5","stop_reason":"tool_use"}}""",
            """{"type":"assistant","uuid":"a2","timestamp":"2026-12-03T01:00:05Z","isApiErrorMessage":true,"message":{"model":"<synthetic>","stop_reason":"stop_sequence","content":"Rate limit"}}""",
        });
        Expect(claude.IsDone && claude.Trouble == TurnTrouble.RateLimited && claude.Model == "claude-sonnet-4-5",
            $"Claude filters <synthetic> and keeps real model (got '{claude.Model}')");

        var claudeOpen = SessionTurnState.Claude(new[]
        {
            """{"type":"assistant","uuid":"a1","timestamp":"2026-12-03T01:00:00Z","message":{"model":"deepseek-reasoner","stop_reason":"end_turn"}}""",
            """{"type":"user","uuid":"u-meta","timestamp":"2026-12-03T01:00:05Z","isMeta":true,"message":{"role":"user","content":"caption"}}""",
            """{"type":"user","uuid":"u1","timestamp":"2026-12-03T01:00:10Z","message":{"role":"user","content":"continue"}}""",
            """{"type":"user","uuid":"u-compact","timestamp":"2026-12-03T01:00:12Z","isCompactSummary":true,"message":{"role":"user","content":"summary"}}""",
        });
        Expect(!claudeOpen.IsDone && claudeOpen.Model == "deepseek-reasoner",
            $"Claude open turn skips isMeta/isCompactSummary and finds prior assistant model (got '{claudeOpen.Model}')");

        // 3. Codex: turn_context payload.model
        var codex = SessionTurnState.Codex(new[]
        {
            """{"type":"turn_context","timestamp":"2026-12-03T01:00:00Z","payload":{"model":"gpt-5.4"}}""",
            """{"type":"event_msg","timestamp":"2026-12-03T01:00:02Z","payload":{"type":"task_started","turn_id":"t1"}}""",
            """{"type":"response_item","timestamp":"2026-12-03T01:00:05Z","payload":{"type":"message","role":"assistant"}}""",
            """{"type":"event_msg","timestamp":"2026-12-03T01:00:10Z","payload":{"type":"task_complete","turn_id":"t1"}}""",
        });
        Expect(codex.IsDone && codex.Model == "gpt-5.4", $"Codex extracts turn_context payload.model (got '{codex.Model}')");

        // 4. DeepSeek: request/header data.header.config.model
        var ds = SessionTurnState.DeepSeek(new[]
        {
            """{"type":"turn/start","time":1796260000000}""",
            """{"type":"request/header","time":1796260001000,"data":{"header":{"config":{"model":"deepseek-chat"}}}}""",
            """{"type":"assistant/message","time":1796260005000}""",
            """{"type":"turn/end","time":1796260006000}""",
        });
        Expect(ds.IsDone && ds.Model == "deepseek-chat", $"DeepSeek extracts request/header model (got '{ds.Model}')");

        // 5. Kimi: usage.record model + config.toml mapping + k3d1* internal codename
        var kimi = SessionTurnState.Kimi(new[]
        {
            """{"type":"agent.turn.started","time":1796260000000}""",
            """{"type":"usage.record","time":1796260003000,"model":"custom/opus-alias","usage":{"inputOther":10,"output":20}}""",
            """{"type":"agent.turn.ended","time":1796260004000}""",
        });
        Expect(kimi.IsDone && kimi.Model == "custom/opus-alias", $"Kimi extracts usage.record model (got '{kimi.Model}')");

        const string sampleToml = """
        [providers."secret"]
        api_key = "should-never-be-read"

        [models."custom/opus-alias"]
        provider = "anthropic"
        model = "claude-opus-4-6"

        [models."provider-only-anthropic"]
        provider = "anthropic"

        [models."provider-only-openai"]
        provider = "openai"

        [models."provider-only-google"]
        provider = "google"

        [models."provider-only-xai"]
        provider = "xai"

        [models."provider-only-deepseek"]
        provider = "deepseek"

        [models."opaque-model-with-provider"]
        provider = "anthropic"
        model = "my-custom-endpoint"

        [models."kimi-code/kimi-for-coding"]
        provider = "managed:kimi-code"
        model = "kimi-for-coding"
        """;
        var kimiMap = KimiLogReader.RoutedModels(sampleToml);
        Expect(SessionScanner.ResolveKimiModel("custom/opus-alias", kimiMap) == "claude-opus-4-6",
            "Kimi config.toml maps custom alias to underlying claude-opus-4-6");
        Expect(ModelFamilyRouter.FamilyOf(SessionScanner.ResolveKimiModel("provider-only-anthropic", kimiMap)) == DisplayProvider.Claude,
            "Kimi provider-only anthropic maps to Claude");
        Expect(ModelFamilyRouter.FamilyOf(SessionScanner.ResolveKimiModel("provider-only-openai", kimiMap)) == DisplayProvider.Codex,
            "Kimi provider-only openai maps to Codex");
        Expect(ModelFamilyRouter.FamilyOf(SessionScanner.ResolveKimiModel("provider-only-google", kimiMap)) == DisplayProvider.Antigravity,
            "Kimi provider-only google maps to Antigravity");
        Expect(ModelFamilyRouter.FamilyOf(SessionScanner.ResolveKimiModel("provider-only-xai", kimiMap)) == DisplayProvider.Grok,
            "Kimi provider-only xai maps to Grok");
        Expect(ModelFamilyRouter.FamilyOf(SessionScanner.ResolveKimiModel("provider-only-deepseek", kimiMap)) == DisplayProvider.DeepSeek,
            "Kimi provider-only deepseek maps to DeepSeek");
        Expect(ModelFamilyRouter.FamilyOf(SessionScanner.ResolveKimiModel("opaque-model-with-provider", kimiMap)) == DisplayProvider.Claude,
            "Kimi opaque model falls back to normalized provider family hint");
        Expect(SessionScanner.ResolveKimiModel("k3d1-agent", kimiMap) == "k3d1-agent"
            && ModelFamilyRouter.FamilyOf("k3d1-agent") == DisplayProvider.Kimi,
            "Kimi internal k3d1-agent preserved and routed to Kimi");

        // 6. Grok: turn_completed update.usage.modelUsage; first turn in progress -> null
        var grokFirst = SessionTurnState.Grok(new[]
        {
            """{"timestamp":1796260000,"params":{"update":{"sessionUpdate":"user_message_chunk"}}}""",
            """{"timestamp":1796260002,"params":{"update":{"sessionUpdate":"tool_call"}}}""",
        });
        Expect(!grokFirst.IsDone && grokFirst.Model is null, "Grok first turn in progress stays null (falls back to Grok)");

        var grokDone = SessionTurnState.Grok(new[]
        {
            """{"timestamp":1796260000,"params":{"update":{"sessionUpdate":"turn_completed","usage":{"modelUsage":{"grok-4":{"inputTokens":10,"outputTokens":20}}}}}}""",
            """{"timestamp":1796260010,"params":{"update":{"sessionUpdate":"tool_call"}}}""",
        });
        Expect(!grokDone.IsDone && grokDone.Model == "grok-4", $"Grok open follow-up turn reads prior turn_completed modelUsage (got '{grokDone.Model}')");

        // 7. 会话级模型缓存防大段工具输出冲出闪回 + 中途切模型及时切换
        var tempRoot = Path.Combine(Path.GetTempPath(), "limen-model-cache-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var prevRoot = IslandPaths.RootOverride;
        var prevProgramRunning = SessionScanner.AntigravityProgramRunning;
        try
        {
            SessionScanner.ClearTurnCache();
            var rollout = Path.Combine(tempRoot, "codex-rollout.jsonl");
            var now = DateTimeOffset.UtcNow;
            var ts1 = now.AddSeconds(-30).ToString("O");
            var ts2 = now.AddSeconds(-20).ToString("O");
            var ts3 = now.AddSeconds(-10).ToString("O");

            // 初始写入 turn_context = gpt-5.4
            File.WriteAllText(rollout,
                $$$"""{"type":"turn_context","timestamp":"{{{ts1}}}","payload":{"model":"gpt-5.4"}}""" + "\n"
                + $$$"""{"type":"event_msg","timestamp":"{{{ts1}}}","payload":{"type":"task_started","turn_id":"t1"}}""" + "\n");
            var m1 = SessionScanner.SessionModel(rollout, SessionTurnState.Codex);
            Expect(m1 == "gpt-5.4", $"initial Codex model cached as gpt-5.4 (got '{m1}')");

            // 写入 >150KB 工具输出把 turn_context 冲出 128KB 尾窗
            var bigBlob = new string('x', 4000);
            var filler = new StringBuilder();
            for (var i = 0; i < 45; i++)
            {
                filler.Append($$$"""{"type":"response_item","timestamp":"{{{ts2}}}","payload":{"type":"function_call_output","output":"{{{bigBlob}}}"}}""").Append('\n');
            }
            File.AppendAllText(rollout, filler.ToString());
            // 确保 mtime / size 变化触发重新解析尾段
            var rawTurn = SessionTurnState.Codex(SessionScanner.TailLines(rollout));
            Expect(rawTurn.Model is null, "large tool output genuinely pushed turn_context out of 128KB tail");
            var m2 = SessionScanner.SessionModel(rollout, SessionTurnState.Codex);
            Expect(m2 == "gpt-5.4", $"session model cache prevented snap-back when tail rolled over (got '{m2}')");

            // 中途切换模型为 claude-opus-4-6，立即更新缓存
            File.AppendAllText(rollout,
                $$$"""{"type":"turn_context","timestamp":"{{{ts3}}}","payload":{"model":"claude-opus-4-6"}}""" + "\n"
                + $$$"""{"type":"event_msg","timestamp":"{{{ts3}}}","payload":{"type":"task_started","turn_id":"t2"}}""" + "\n");
            var m3 = SessionScanner.SessionModel(rollout, SessionTurnState.Codex);
            Expect(m3 == "claude-opus-4-6", $"mid-session model switch updated promptly (got '{m3}')");

            // 8. Antigravity 磁盘扫描 + 子任务不拆树（父会话保留 TriggerTool.Antigravity，子任务挂在 Children 下）
            IslandPaths.RootOverride = tempRoot;
            SessionScanner.AntigravityProgramRunning = _ => false;
            SessionScanner.ClearTurnCache();
            var brain = Path.Combine(tempRoot, "home", ".gemini", "antigravity", "brain");
            var parentLog = Path.Combine(brain, "parent-conv", ".system_generated", "logs", "transcript_full.jsonl");
            var subMetaDir = Path.Combine(brain, "parent-conv", ".system_generated", "subagents");
            var childLog = Path.Combine(brain, "child-conv", ".system_generated", "logs", "transcript_full.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(parentLog)!);
            Directory.CreateDirectory(subMetaDir);
            Directory.CreateDirectory(Path.GetDirectoryName(childLog)!);

            var recent = now.AddSeconds(-5).ToString("O");
            File.WriteAllText(parentLog,
                $$$"""{"step_index":1,"source":"USER_EXPLICIT","type":"USER_INPUT","created_at":"{{{recent}}}","content":"<USER_REQUEST>Build feature</USER_REQUEST>"}""" + "\n"
                + $$$"""{"step_index":2,"source":"MODEL","type":"PLANNER_RESPONSE","created_at":"{{{recent}}}","model":"claude-opus-4-6","tool_calls":[{"name":"invoke_subagent"}]}""" + "\n");
            File.WriteAllText(Path.Combine(subMetaDir, "child.json"),
                """{"conversationId":"child-conv","state":"SUBAGENT_STATE_ALIVE","subagentDescriptor":{"typeName":"worker","role":"builder"}}""");
            File.WriteAllText(childLog,
                $$$"""{"step_index":1,"source":"MODEL","type":"PLANNER_RESPONSE","created_at":"{{{recent}}}","model":"gemini-4-neon","tool_calls":[{"name":"run_command"}]}""" + "\n");

            var scanned = SessionScanner.ScanAntigravity(now, new Dictionary<string, DateTimeOffset>());
            Expect(scanned.Count == 1, $"subagent stays attached under parent (expected 1 top-level session, got {scanned.Count})");
            Expect(scanned[0].Tool == TriggerTool.Antigravity, "ScannedSession.Tool remains true host TriggerTool.Antigravity");
            Expect(scanned[0].Model == "claude-opus-4-6", $"parent session carries extracted model (got '{scanned[0].Model}')");
            Expect(scanned[0].Children.Count == 1 && scanned[0].Children[0].Id == "child-conv",
                "child task stays in parent's Children tree without splitting");
            Expect(scanned[0].Children[0].Model == "gemini-4-neon", "child TaskNode records its own model metadata");
        }
        finally
        {
            SessionScanner.AntigravityProgramRunning = prevProgramRunning;
            IslandPaths.RootOverride = prevRoot;
            SessionScanner.ClearTurnCache();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }

        Console.WriteLine("PASS extraction & cache: 6 hosts, rollover cache, mid-session switch, Kimi toml, and intact task trees");
    }

    private static void DecoupledPresenceAndVisibilityNeverTripUninstalledProbes()
    {
        var now = new DateTimeOffset(2026, 12, 3, 2, 0, 0, TimeSpan.Zero);
        // 测试隔离世界里没有 ~/.claude 目录，因此 Claude 原生未检测到
        Expect(!ProviderVisibilityStore.Shared.IsDetected(DisplayProvider.Claude), "Claude is not detected in isolated test home");
        Expect(!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Claude), "Claude native IsShown stays false");

        var agyRunningClaude = new ScannedSession(
            TriggerTool.Antigravity, "agy-1", @"D:\proj", "Fix bug", now.AddSeconds(-10),
            ActivityState.Working, null, "ag:2", SessionLaunchTarget.Cli)
        {
            Model = "claude-opus-4-6",
        };
        var sessions = new[] { agyRunningClaude };
        var presence = new Dictionary<TriggerTool, AgentPresence>
        {
            [TriggerTool.Claude] = AgentPresence.Closed,
            [TriggerTool.Antigravity] = AgentPresence.Open,
        };

        // 1. ByModel 下：未安装/已关闭的 Claude 宠物由 AGY 在场支撑，清醒不睡！
        var awayModel = RoutedActivity.Away(DisplayProvider.Claude, PetRoutingMode.ByModel, sessions, presence, now);
        Expect(awayModel is null, "ByModel: Clawd stays awake while AGY running claude-opus is Open");

        // 切回 ByHost 后：严格按原生 Claude 判定 -> Closed
        var awayHost = RoutedActivity.Away(DisplayProvider.Claude, PetRoutingMode.ByHost, sessions, presence, now);
        Expect(awayHost == AgentPresence.Closed, "ByHost: Clawd rests as Closed when Claude app is closed");

        // 2. 抽屉动态可见性：未安装 Claude 动态入场；原生 ProviderVisibilityStore 绝不被篡改！
        var visible = RoutedActivity.VisibleCharacters(
            DisplayProviders.All,
            PetRoutingMode.ByModel,
            p => p == DisplayProvider.Antigravity,
            _ => false,
            sessions,
            presence,
            now);
        Expect(visible[DisplayProvider.Claude], "ByModel: uninstalled Claude enters drawer dynamically when AGY runs claude-opus");
        Expect(visible[DisplayProvider.Antigravity], "native Antigravity stays visible");
        Expect(!visible[DisplayProvider.DeepSeek], "unrelated uninstalled DeepSeek stays out");

        // 右键菜单「Shown agents」勾选语义：动态入场未安装宠物在开关列表里为 On，
        // 点击一次即下发 SetShown(Claude, false) 写入 _hidden 立即隐藏，绝不把原生 IsShown 翻 true。
        var switches = DrawerVisibility.Switches(DisplayProviders.All.Select(p => (p, visible[p])).ToList());
        Expect(switches.Single(s => s.Provider == DisplayProvider.Claude).On,
            "right-click Shown agents shows dynamically entered uninstalled Claude as checked");

        // 用户显式隐藏 Claude 时尊重隐藏
        var hiddenByUser = RoutedActivity.VisibleCharacters(
            DisplayProviders.All,
            PetRoutingMode.ByModel,
            p => p == DisplayProvider.Antigravity,
            p => p == DisplayProvider.Claude,
            sessions,
            presence,
            now);
        Expect(!hiddenByUser[DisplayProvider.Claude], "explicit user hide overrides dynamic ByModel entry");
        var switchesAfterHide = DrawerVisibility.Switches(DisplayProviders.All.Select(p => (p, hiddenByUser[p])).ToList());
        Expect(!switchesAfterHide.Single(s => s.Provider == DisplayProvider.Claude).On,
            "after hiding once, Shown agents reflects Claude as unchecked");

        // 路由会话消失后自然退场
        var afterGone = RoutedActivity.VisibleCharacters(
            DisplayProviders.All,
            PetRoutingMode.ByModel,
            p => p == DisplayProvider.Antigravity,
            _ => false,
            Array.Empty<ScannedSession>(),
            presence,
            now);
        Expect(!afterGone[DisplayProvider.Claude], "uninstalled Claude leaves drawer once routed session disappears");

        // 原生可见性与检测状态铁律不变（不误触未安装宿主额度探针）
        Expect(!ProviderVisibilityStore.Shared.IsDetected(DisplayProvider.Claude), "IsDetected(Claude) remains false");
        Expect(!ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Claude), "IsShown(Claude) remains false");

        Console.WriteLine("PASS decoupling: uninstalled host stays awake & visible in ByModel without flipping ProviderVisibilityStore");
    }

    private static void MultiHostSameModelAggregation()
    {
        var now = new DateTimeOffset(2026, 12, 3, 2, 10, 0, TimeSpan.Zero);
        var childTask = new TaskNode("sub-1", "Worker", TaskNodeKind.Subagent, TaskNodeState.Running, now.AddMinutes(-2));

        var agySession = new ScannedSession(
            TriggerTool.Antigravity, "agy-c1", @"D:\repo", "AGY Claude work", now.AddSeconds(-5),
            ActivityState.Working, @"D:\fake\agy.jsonl", "ag:5", SessionLaunchTarget.Cli)
        {
            Model = "claude-opus-4-6",
            Children = new[] { childTask },
        };
        var codexSession = new ScannedSession(
            TriggerTool.Codex, "codex-c1", @"D:\repo", "Codex Claude ask", now.AddSeconds(-15),
            ActivityState.Working, @"D:\fake\codex.jsonl", "cx:2", SessionLaunchTarget.Cli)
        {
            Model = "anthropic/claude-sonnet-4-6",
            Children = new[] { childTask },
        };
        var agyGemini = new ScannedSession(
            TriggerTool.Antigravity, "agy-g1", @"D:\repo", "AGY Gemini", now.AddSeconds(-3),
            ActivityState.Working, @"D:\fake\agy-g.jsonl", "ag:9", SessionLaunchTarget.Cli)
        {
            Model = "gemini-4-neon",
        };

        var classifiedTools = new List<(TriggerTool Tool, string Path)>();
        PhaseReading? FakeClassify(TriggerTool tool, string path, DateTimeOffset at)
        {
            classifiedTools.Add((tool, path));
            return path switch
            {
                @"D:\fake\agy.jsonl" => new PhaseReading(AgentPhase.Writing, "edit_file", at),
                @"D:\fake\codex.jsonl" => new PhaseReading(AgentPhase.Asking, "ask_question", at),
                @"D:\fake\agy-g.jsonl" => new PhaseReading(AgentPhase.Thinking, null, at),
                _ => null,
            };
        }

        var eval = RoutedActivity.EvaluateByModel(
            new[] { agySession, codexSession, agyGemini }, now, isOffline: false, FakeClassify);

        // 1. 每个宿主必须以自身真实 TriggerTool 传给分类器
        Expect(classifiedTools.Any(x => x.Tool == TriggerTool.Antigravity && x.Path == @"D:\fake\agy.jsonl"),
            "AGY session classified using TriggerTool.Antigravity");
        Expect(classifiedTools.Any(x => x.Tool == TriggerTool.Codex && x.Path == @"D:\fake\codex.jsonl"),
            "Codex session classified using TriggerTool.Codex");
        Expect(!classifiedTools.Any(x => x.Tool == TriggerTool.Claude),
            "classifier never misrouted with TriggerTool.Claude");

        // 2. Claude 桶合并 AGY + Codex：Asking (priority 0) 胜过 Writing (priority 3)；Running 仅计顶层 = 2（不含子任务）
        var claudeActivity = eval.Frame.ForCharacter(DisplayProvider.Claude);
        Expect(claudeActivity.Phase == AgentPhase.Asking, $"Asking outranks Writing across hosts (got {claudeActivity.Phase})");
        Expect(claudeActivity.Running == 2, $"top-level Running sums across AGY + Codex without subtasks (got {claudeActivity.Running})");
        Expect(eval.LeadSessions[DisplayProvider.Claude] == codexSession.Id, "LeadSessions tracks winning multi-host session");

        // 3. Antigravity 桶只有自己的 gemini 会话
        var agyActivity = eval.Frame.ForCharacter(DisplayProvider.Antigravity);
        Expect(agyActivity.Phase == AgentPhase.Thinking && agyActivity.Running == 1,
            $"AGY bucket keeps only its own Gemini session (phase={agyActivity.Phase}, running={agyActivity.Running})");

        // 4. 任务树全量合并（两个跨宿主主对话 + 各自子任务 + 阶段 2 宿主自适应分组头、去行内 via 微标）
        var claudeBucket = new[] { agySession, codexSession };
        var rows = StatusTaskRows.Build(claudeBucket, new Dictionary<string, PhaseReading>(), now, pixel: false,
            metrics: null, targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);
        Expect(rows.Count(r => r.Kind == StatusRowKind.HostGroupHeader) == 2, "multi-host Claude card emits two HostGroupHeader rows");
        Expect(rows.Any(r => r.Kind == StatusRowKind.HostGroupHeader && r.Id == "host:antigravity" && r.Name == "Antigravity"), "Antigravity group header emitted");
        Expect(rows.Any(r => r.Kind == StatusRowKind.HostGroupHeader && r.Id == "host:codex" && r.Name == "Codex"), "Codex group header emitted");
        Expect(rows.Count(r => r.IsMain) == 2, "both cross-host conversations appear under Claude card");
        Expect(rows.Count(r => r.Depth == 1) == 2, "both conversations keep their subtasks intact");
        Expect(rows.All(r => r.SourceBadge is null), "stage 2 removes inline SourceBadge when grouped by host");
        Expect(rows.Single(r => r.Id == agySession.Id).IsCrossHost, "AGY row tracks IsCrossHost");
        Expect(rows.Single(r => r.Id == codexSession.Id).IsCrossHost, "Codex row tracks IsCrossHost");

        Console.WriteLine("PASS multi-host aggregation: true host classification, priority selection, top-level running count, and merged trees");
    }

    private static void HoverCardSourceBadgesNoiseSuppressionAndQuotaIsolation()
    {
        var now = new DateTimeOffset(2026, 12, 3, 2, 20, 0, TimeSpan.Zero);
        var agyClaude = new ScannedSession(
            TriggerTool.Antigravity, "s-agy", @"D:\repo", "Cross-host task", now.AddSeconds(-5),
            ActivityState.Working, null, "ag:1", SessionLaunchTarget.Cli)
        {
            Model = "claude-opus-4-6",
        };
        var nativeClaude = new ScannedSession(
            TriggerTool.Claude, "s-native", @"D:\repo", "Native task", now.AddSeconds(-10),
            ActivityState.Working, null, "cl:1", SessionLaunchTarget.Cli)
        {
            Model = "claude-opus-4-6",
        };

        // 1. ByModel 宿主自适应分组（去行内 via 微标）vs ByHost 平铺 + Key 变化检测
        var modelRows = StatusTaskRows.Build(new[] { agyClaude, nativeClaude }, new Dictionary<string, PhaseReading>(), now,
            pixel: false, metrics: null, targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);
        var hostRows = StatusTaskRows.Build(new[] { agyClaude, nativeClaude }, new Dictionary<string, PhaseReading>(), now,
            pixel: false, metrics: null, targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByHost);

        Expect(modelRows.Count(r => r.Kind == StatusRowKind.HostGroupHeader) == 2, "ByModel groups multi-host Claude card into two host headers");
        Expect(modelRows.All(r => r.SourceBadge is null), "ByModel grouped rows omit inline SourceBadge");
        Expect(modelRows.Single(r => r.Id == agyClaude.Id).IsCrossHost, "ByModel marks cross-host AGY row as IsCrossHost");
        Expect(!modelRows.Single(r => r.Id == nativeClaude.Id).IsCrossHost, "ByModel marks native Claude row as non-cross-host");
        Expect(hostRows.All(r => r.Kind != StatusRowKind.HostGroupHeader && r.SourceBadge is null), "ByHost stays flat with no group headers or badges");
        Expect(StatusTaskRows.Key(modelRows) != StatusTaskRows.Key(hostRows), "StatusTaskRows.Key incorporates HostGroupHeader rows");

        // 2. 纯跨宿主路由卡抑制未安装/无效额度原生宿主的报错、过期与登录提示
        var crossHostOnlyRows = StatusTaskRows.Build(new[] { agyClaude }, new Dictionary<string, PhaseReading>(), now,
            pixel: false, metrics: null, targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);
        var noisyCard = new StatusCard(
            DisplayProvider.Claude, "Claude", "Working", null, StatusCards.Tasks(1),
            Array.Empty<StatusMeter>(),
            new StatusTokens("Tokens", "Not scanned yet", "", "—", ""),
            new[] { new StatusPhrase("Sign in required", Array.Empty<string>()) })
        {
            Plan = "MAX",
            TaskRows = crossHostOnlyRows,
            Quota = new StatusQuota(new[] { new StatusQuotaWindow("5h", "syncing", null) }, Stale: true),
            Warnings = new[] { "Sign in to Claude Code" },
        };

        var sanitizedUninstalled = RoutedActivity.SanitizeCardForRouting(noisyCard, PetRoutingMode.ByModel, nativeDetected: false);
        Expect(sanitizedUninstalled.Warnings.Count == 0 && sanitizedUninstalled.Note.Count == 0
            && sanitizedUninstalled.Quota is null && sanitizedUninstalled.Plan is null && sanitizedUninstalled.Tokens is null,
            "uninstalled native host card suppresses warnings, stale quota, plan and empty tokens for cross-host-only tasks");

        // 15m~60m RoutedIdleHold 空任务窗口：跨宿主任务已过 15m 从 TaskRows 消失，但未安装宠物仍清醒留在抽屉，
        // 依然必须抑制原生未安装噪声，不能突然露出 "Tokens: Not scanned yet" 或未登录报错。
        var idleHoldCard = noisyCard with { TaskRows = Array.Empty<StatusTaskRow>() };
        var sanitizedIdleHold = RoutedActivity.SanitizeCardForRouting(idleHoldCard, PetRoutingMode.ByModel, nativeDetected: false);
        Expect(sanitizedIdleHold.Warnings.Count == 0 && sanitizedIdleHold.Note.Count == 0
            && sanitizedIdleHold.Quota is null && sanitizedIdleHold.Plan is null && sanitizedIdleHold.Tokens is null,
            "uninstalled native host suppresses native noise even during 15m~60m RoutedIdleHold empty-task window");

        // 已安装的原生宿主在空任务窗口仍正常保留其自身卡片信息
        var keptInstalledIdle = RoutedActivity.SanitizeCardForRouting(idleHoldCard, PetRoutingMode.ByModel, nativeDetected: true);
        Expect(keptInstalledIdle.Warnings.Count == 1 && keptInstalledIdle.Quota is not null,
            "detected native host with empty task list preserves its own warnings and quota");

        var sanitizedStale = RoutedActivity.SanitizeCardForRouting(noisyCard, PetRoutingMode.ByModel, nativeDetected: true);
        Expect(sanitizedStale.Warnings.Count == 0 && sanitizedStale.Quota is null && sanitizedStale.Tokens is not null,
            "detected native host with only stale/syncing error suppresses misleading banner while keeping local tokens");

        var validQuotaCard = noisyCard with
        {
            Quota = new StatusQuota(new[] { new StatusQuotaWindow("5h", "32%", 0.32) }, Stale: false),
        };
        var keptValid = RoutedActivity.SanitizeCardForRouting(validQuotaCard, PetRoutingMode.ByModel, nativeDetected: true);
        Expect(keptValid.Quota is not null && keptValid.Warnings.Count == 1,
            "detected native host with valid live quota keeps its own quota card untouched");

        var mixedCard = noisyCard with { TaskRows = modelRows };
        var keptMixed = RoutedActivity.SanitizeCardForRouting(mixedCard, PetRoutingMode.ByModel, nativeDetected: true);
        Expect(keptMixed.Warnings.Count == 1, "card with native active tasks keeps native warnings");

        var keptByHost = RoutedActivity.SanitizeCardForRouting(noisyCard, PetRoutingMode.ByHost, nativeDetected: false);
        Expect(keptByHost.Warnings.Count == 1 && keptByHost.Quota is not null, "ByHost never suppresses card fields");

        // 3. Antigravity 4 桶额度不串台到 Claude / Codex
        var agyMeters = StatusCards.Meters(DisplayProvider.Antigravity);
        var claudeMeters = StatusCards.Meters(DisplayProvider.Claude);
        Expect(!claudeMeters.Any(m => m.Label.Contains("Claude / GPT", StringComparison.Ordinal)),
            "Antigravity 3P bucket never leaks into Claude card meters");
        Expect(agyMeters.All(m => !string.IsNullOrEmpty(m.Label)), "Antigravity meters remain isolated to Antigravity");

        Console.WriteLine("PASS hover card: host group headers, ByHost hiding, cross-host noise suppression, and quota isolation");
    }

    private static void SpeechGuardDedupAndOldHostReconcile()
    {
        var now = new DateTimeOffset(2026, 12, 3, 2, 30, 0, TimeSpan.Zero);
        var detector = new SessionEventDetector((_, _, _) => null, () => Array.Empty<SkippedTask>());

        // Prime detector
        detector.Observe(Array.Empty<ScannedSession>(), now);

        // 首轮事件先以 Model = null 到达（尚未落盘模型）
        var firstScanSession = new ScannedSession(
            TriggerTool.Antigravity, "conv-1", @"D:\repo", "First turn", now,
            ActivityState.Working, null, "ag:1", SessionLaunchTarget.Cli)
        {
            PendingPrompt = new PhaseReading(AgentPhase.Asking, "ask_question", now),
            Model = null,
        };
        var obs1 = detector.Observe(new[] { firstScanSession }, now);
        Expect(obs1.Fresh.Count == 1 && obs1.Fresh[0].Model is null, "first-turn event starts with null model");

        var guard = new SpeechRoutingGuard();
        var agyQueue = new SpeechQueue();
        var claudeQueue = new SpeechQueue();
        SpeechQueue? QueueOf(DisplayProvider p) => p switch
        {
            DisplayProvider.Antigravity => agyQueue,
            DisplayProvider.Claude => claudeQueue,
            _ => null,
        };

        var enqueuedOnHost = guard.TryEnqueue(obs1.Fresh[0], PetRoutingMode.ByModel, QueueOf);
        Expect(enqueuedOnHost && agyQueue.Count == 1 && claudeQueue.Count == 0,
            "initial event routes onto host Antigravity queue");
        var popped = agyQueue.Next(now: 10);
        Expect(popped is not null && agyQueue.Shown is not null, "Antigravity pops initial bubble");

        // 2 秒后首块 claude-opus-4-6 落盘，同一事件键切到 Claude
        var routedEvent = obs1.Fresh[0] with { Model = "claude-opus-4-6" };
        var duplicateOnModel = guard.TryEnqueue(routedEvent, PetRoutingMode.ByModel, QueueOf);
        Expect(!duplicateOnModel && claudeQueue.Count == 0,
            "SpeechRoutingGuard blocks duplicate speech for the same event key after model switch");

        // 最新 Waiting 集合里该事件已带上 claude-opus-4-6：按角色切分 waitingKeys 后，旧宿主 Antigravity 立即收回旧气泡
        var obs2 = detector.Observe(new[] { firstScanSession with { Model = "claude-opus-4-6" } }, now.AddSeconds(2));
        Expect(obs2.Fresh.Count == 0 && obs2.Waiting.Count == 1 && obs2.Waiting[0].Model == "claude-opus-4-6",
            "SessionEventDetector preserves Model on waiting event without re-emitting Fresh");

        var waitingByChar = RoutedActivity.WaitingKeysByCharacter(obs2.Waiting, PetRoutingMode.ByModel);
        var agyWaiting = waitingByChar.TryGetValue(DisplayProvider.Antigravity, out var a)
            ? a : new HashSet<string>(StringComparer.Ordinal);
        var claudeWaiting = waitingByChar.TryGetValue(DisplayProvider.Claude, out var c)
            ? c : new HashSet<string>(StringComparer.Ordinal);

        Expect(!agyWaiting.Contains(routedEvent.Key) && claudeWaiting.Contains(routedEvent.Key),
            "waiting keys move cleanly from Antigravity to Claude");
        Expect(agyQueue.Reconcile(agyWaiting), "old host Antigravity reconciles and retracts stale bubble");

        // SpeechRoutingGuard.Prune：超过 4000 上限后淘汰非活跃 key，同时保留活跃 waiting key 防重
        var pruneGuard = new SpeechRoutingGuard();
        const string activeKey = "question:antigravity:live:1";
        const string staleKey = "done:antigravity:old:0";
        Expect(pruneGuard.TryClaim(activeKey), "claim active key");
        Expect(pruneGuard.TryClaim(staleKey), "claim stale key");
        for (var i = 0; i < 4005; i++)
        {
            Expect(pruneGuard.TryClaim($"done:codex:bulk:{i}"), $"claim bulk key {i}");
        }
        pruneGuard.Prune(new HashSet<string>(StringComparer.Ordinal) { activeKey });
        Expect(!pruneGuard.TryClaim(activeKey), "Prune preserves active waiting key to keep dedup");
        Expect(pruneGuard.TryClaim(staleKey), "Prune evicts inactive key past Limit");

        Console.WriteLine("PASS speech routing: cross-character dedup guard, old-host bubble retraction, and Prune bounds");
    }

    private static void PetRoutingModePersistenceAndL10n()
    {
        Preferences.Remove(PetRouting.PreferenceKey);
        Preferences.Forget();
        Expect(DrawerStore.Shared.PetRoutingMode == PetRoutingMode.ByModel,
            "PetRoutingMode defaults to ByModel when unset");

        var changes = new List<string?>();
        void OnChanged(object? _, System.ComponentModel.PropertyChangedEventArgs e) => changes.Add(e.PropertyName);
        DrawerStore.Shared.PropertyChanged += OnChanged;
        try
        {
            DrawerStore.Shared.PetRoutingMode = PetRoutingMode.ByHost;
            Expect(changes.Contains(nameof(DrawerStore.PetRoutingMode)), "changing PetRoutingMode raises PropertyChanged");
            Expect(Preferences.Get<string?>(PetRouting.PreferenceKey) == "host", "ByHost persists as plain string 'host'");
            Preferences.Forget();
            Expect(DrawerStore.Shared.PetRoutingMode == PetRoutingMode.ByHost, "ByHost survives reload from disk");

            DrawerStore.Shared.PetRoutingMode = PetRoutingMode.ByModel;
            Expect(Preferences.Get<string?>(PetRouting.PreferenceKey) == "model", "ByModel persists as plain string 'model'");
            Preferences.Forget();
            Expect(DrawerStore.Shared.PetRoutingMode == PetRoutingMode.ByModel, "ByModel survives reload from disk");
        }
        finally
        {
            DrawerStore.Shared.PropertyChanged -= OnChanged;
            Preferences.Remove(PetRouting.PreferenceKey);
            Preferences.Forget();
        }

        // L10n 中英文文案校验
        var prevLang = L10n.Current;
        try
        {
            L10n.Current = L10n.Language.SimplifiedChinese;
            Expect(L10n.Tr("Pet routing") == "宠物驱动方式", "zh Pet routing");
            Expect(L10n.Tr("By model") == "按实际模型", "zh By model");
            Expect(L10n.Tr("By host") == "按宿主 Agent", "zh By host");

            L10n.Current = L10n.Language.English;
            Expect(L10n.Tr("Pet routing") == "Pet routing", "en Pet routing");
            Expect(L10n.Tr("By model") == "By model", "en By model");
            Expect(L10n.Tr("By host") == "By host", "en By host");
        }
        finally
        {
            L10n.Current = prevLang;
        }

        Console.WriteLine("PASS persistence & L10n: PetRoutingMode defaults to ByModel, round-trips 'model'/'host', and localizes cleanly");
    }
}
