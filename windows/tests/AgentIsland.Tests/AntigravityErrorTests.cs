using System.Globalization;
using System.Text.Json.Nodes;
using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Model;
using Microsoft.Data.Sqlite;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// Antigravity 错误展示全链路离线单元测试（0 读取真实 brain/、0 拉起 agy.exe）：
/// 1) 第 1 类平台执行中断（PLANNER_RESPONSE status: ERROR：400/404/503/空 content + 脱敏静态中英文 Detail）；
/// 2) 第 3 类额度耗尽 / 429 / 认证失效（RESOURCE_EXHAUSTED / 429 / MODEL_CAPACITY_EXHAUSTED / 401 / UNAUTHENTICATED）；
/// 3) SYSTEM/ERROR_MESSAGE 网络重试（attempt 1/2 静默、attempt 3 重连窗口、DB IDLE 晋升终止态 + 恢复清错）；
/// 4) 第 2 类工具/MCP 校验报错（MODEL/GENERIC status: ERROR）零误报；
/// 5) 第 4 类无报错静默断流（MODEL/GENERIC status: DONE / swarm_wait）零误报；
/// 6) 4 种清错闭环（USER_INPUT / CHECKPOINT / 新 PLANNER_RESPONSE DONE / NeedsYouCap 20m）+ DB 切回 RUNNING 不残哭脸；
/// 7) 多对话 1A 共存 + SessionEvents 抖动气泡 + ByModel/ByHost 路由与未安装原生噪声抑制。
public static class AntigravityErrorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 1, 0, 0, TimeSpan.Zero);
    private const string Running = "CASCADE_RUN_STATUS_RUNNING";
    private const string Idle = "CASCADE_RUN_STATUS_IDLE";

    public static void RunAll()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("class 1: PLANNER_RESPONSE ERROR (400/404/503/empty) surfaces sanitized error and survives DB IDLE", Class1PlannerResponseError),
            ("class 3: quota exhaustion / 429 / auth failures classify accurately", Class3QuotaAndAuthErrors),
            ("network retries: attempt 1-2 silent, attempt 3 reconnecting, DB IDLE promotes terminal, recovery clears", NetworkRetriesAndPromotion),
            ("class 2: MODEL/GENERIC ERROR (tool/MCP validation) produces zero false alarms", Class2GenericToolErrorZeroFalseAlarm),
            ("class 4: silent disconnect on GENERIC DONE / swarm_wait produces zero false alarms", Class4SilentDisconnectZeroFalseAlarm),
            ("error clearing: USER_INPUT, CHECKPOINT, PLANNER_RESPONSE DONE, NeedsYouCap, and DB RUNNING", FourClearingMechanismsAndRunningRecovery),
            ("multi-session 1A coexistence, SessionEvents error bubble, and ByModel/ByHost routing", MultiSession1ACoexistenceAndByModelRouting),
        };
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"PASS antigravity error: {name}");
        }
        Console.WriteLine("AntigravityErrorTests GREEN");
    }

    private static void Class1PlannerResponseError()
    {
        var prevLang = L10n.Current;
        try
        {
            const string raw400 = "transport error (InvalidArgument, HTTP 400): secret_path=C:\\Users\\alice\\token=sk-1234567890 https://internal.example.invalid/v1";
            const string raw404 = "HTTP 404 NotFound: unknown model gemini-99-secret at /private/route";
            const string raw503 = "HTTP 503 ServiceUnavailable: backend overloaded for tenant@corp.example";

            // 1. TroubleFrom 校验：400/404/503/Request failed HTTP 均归 Failed，纯传输层 EOF/dial tcp/tls handshake/broken pipe/context deadline exceeded 归 Network
            Expect(SessionTurnState.TroubleFrom(raw400) == TurnTrouble.Failed, "400 InvalidArgument -> Failed (not Network)");
            Expect(SessionTurnState.TroubleFrom(raw404) == TurnTrouble.Failed, "404 NotFound -> Failed");
            Expect(SessionTurnState.TroubleFrom(raw503) == TurnTrouble.Failed, "503 overloaded -> Failed");
            Expect(SessionTurnState.TroubleFrom("model output error: malformed json") == TurnTrouble.Failed, "model output error -> Failed");
            Expect(SessionTurnState.TroubleFrom("Request failed: 500 Internal Server Error") == TurnTrouble.Failed, "Request failed: 500 -> Failed (not Network)");
            Expect(SessionTurnState.TroubleFrom("Request failed: 503 ServiceUnavailable") == TurnTrouble.Failed, "Request failed: 503 -> Failed (not Network)");
            Expect(SessionTurnState.TroubleFrom("Request failed: 400 invalid_request_error") == TurnTrouble.Failed, "Request failed: 400 -> Failed (not Network)");
            Expect(SessionTurnState.TroubleFrom("API error (attempt 3): request failed: Post \"https://daily-cloudcode-pa.googleapis.com/v1internal:streamGenerateContent?alt=sse\": EOF") == TurnTrouble.Network,
                "Post ...: EOF -> Network");
            Expect(SessionTurnState.TroubleFrom("dial tcp 10.0.0.1:443: broken pipe") == TurnTrouble.Network, "dial tcp / broken pipe -> Network");
            Expect(SessionTurnState.TroubleFrom("tls handshake error") == TurnTrouble.Network, "tls handshake -> Network");
            Expect(SessionTurnState.TroubleFrom("context deadline exceeded") == TurnTrouble.Network, "context deadline exceeded -> Network");

            // camelCase gRPC 报错（无数字 HTTP 状态码）静态脱敏分类
            L10n.Current = L10n.Language.English;
            var grpc503 = AgentPhaseClassifier.Antigravity(new[] { Step(2, "MODEL", "PLANNER_RESPONSE", 10, status: "ERROR", error: "rpc error: code = ServiceUnavailable") }, Now);
            var grpc404 = AgentPhaseClassifier.Antigravity(new[] { Step(2, "MODEL", "PLANNER_RESPONSE", 10, status: "ERROR", error: "rpc error: code = NotFound") }, Now);
            Expect(grpc503.Phase == AgentPhase.Failed && grpc503.Detail == "Service overloaded", $"camelCase ServiceUnavailable detail: {grpc503.Detail}");
            Expect(grpc404.Phase == AgentPhase.Failed && grpc404.Detail == "Model unavailable", $"camelCase NotFound detail: {grpc404.Detail}");

            // 2. PLANNER_RESPONSE status: ERROR（即使带 tool_calls 且无 content）仍终止回合
            var err400Lines = new[]
            {
                Step(1, "USER_EXPLICIT", "USER_INPUT", 60, content: "run task"),
                Step(2, "MODEL", "PLANNER_RESPONSE", 10, status: "ERROR", error: raw400, model: "gemini-4-neon", calls: new[] { "run_command" }),
            };
            var turn400 = SessionTurnState.Antigravity(err400Lines);
            Expect(turn400.IsDone && turn400.Trouble == TurnTrouble.Failed && turn400.Model == "gemini-4-neon",
                $"PLANNER_RESPONSE ERROR ends turn with Failed and keeps model (done={turn400.IsDone}, trouble={turn400.Trouble}, model={turn400.Model})");

            // 3. 中英文脱敏静态 Detail（严禁透出原始路径/token/URL/邮箱）
            L10n.Current = L10n.Language.English;
            var en400 = AgentPhaseClassifier.Antigravity(err400Lines, Now);
            var en404 = AgentPhaseClassifier.Antigravity(new[] { Step(2, "MODEL", "PLANNER_RESPONSE", 10, status: "ERROR", error: raw404) }, Now);
            var en503 = AgentPhaseClassifier.Antigravity(new[] { Step(2, "MODEL", "PLANNER_RESPONSE", 10, status: "ERROR", error: raw503) }, Now);
            Expect(en400.Phase == AgentPhase.Failed && en400.Detail == "Execution interrupted", $"en 400 detail: {en400.Detail}");
            Expect(en404.Phase == AgentPhase.Failed && en404.Detail == "Model unavailable", $"en 404 detail: {en404.Detail}");
            Expect(en503.Phase == AgentPhase.Failed && en503.Detail == "Service overloaded", $"en 503 detail: {en503.Detail}");
            AssertSanitized(en400.Detail);
            AssertSanitized(en404.Detail);
            AssertSanitized(en503.Detail);

            L10n.Current = L10n.Language.SimplifiedChinese;
            var zh400 = AgentPhaseClassifier.Antigravity(err400Lines, Now);
            var zh404 = AgentPhaseClassifier.Antigravity(new[] { Step(2, "MODEL", "PLANNER_RESPONSE", 10, status: "ERROR", error: raw404) }, Now);
            var zh503 = AgentPhaseClassifier.Antigravity(new[] { Step(2, "MODEL", "PLANNER_RESPONSE", 10, status: "ERROR", error: raw503) }, Now);
            Expect(zh400.Phase == AgentPhase.Failed && zh400.Detail == "执行中断", $"zh 400 detail: {zh400.Detail}");
            Expect(zh404.Phase == AgentPhase.Failed && zh404.Detail == "模型暂不可用", $"zh 404 detail: {zh404.Detail}");
            Expect(zh503.Phase == AgentPhase.Failed && zh503.Detail == "服务过载", $"zh 503 detail: {zh503.Detail}");
            AssertSanitized(zh400.Detail);
            AssertSanitized(zh404.Detail);
            AssertSanitized(zh503.Detail);

            // 4. 磁盘扫描：DB 已 *_IDLE 时不被抹平，TurnFailed=true, TurnEnded=true
            using var world = new World();
            const string convId = "11111111-0000-0000-0000-000000000001";
            world.Transcript(convId, err400Lines);
            world.CreateDb((convId, Idle, 0, 0, "", ""));
            var sessions = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>());
            var session = sessions.Single(s => s.SessionId == convId);
            Expect(session.Status == ActivityState.NeedsYou && session.TurnEnded && session.TurnFailed,
                $"PLANNER_RESPONSE ERROR survives DB IDLE with TurnEnded & TurnFailed (status={session.Status}, ended={session.TurnEnded}, failed={session.TurnFailed})");
        }
        finally
        {
            L10n.Current = prevLang;
        }
    }

    private static void Class3QuotaAndAuthErrors()
    {
        var prevLang = L10n.Current;
        try
        {
            // RateLimited 变体
            foreach (var msg in new[]
            {
                "RESOURCE_EXHAUSTED: quota exceeded for project-123",
                "HTTP 429 Too Many Requests",
                "MODEL_CAPACITY_EXHAUSTED: try again later",
            })
            {
                Expect(SessionTurnState.TroubleFrom(msg) == TurnTrouble.RateLimited, $"RateLimited: {msg}");
                var lines = new[] { Step(2, "MODEL", "PLANNER_RESPONSE", 10, status: "ERROR", error: msg) };
                var turn = SessionTurnState.Antigravity(lines);
                Expect(turn.IsDone && turn.Trouble == TurnTrouble.RateLimited, $"turn RateLimited for {msg}");

                L10n.Current = L10n.Language.English;
                var en = AgentPhaseClassifier.Antigravity(lines, Now);
                Expect(en.Phase == AgentPhase.Failed && en.Detail == "Interrupted by a rate limit", $"en rate-limit detail: {en.Detail}");

                L10n.Current = L10n.Language.SimplifiedChinese;
                var zh = AgentPhaseClassifier.Antigravity(lines, Now);
                Expect(zh.Phase == AgentPhase.Failed && zh.Detail == "被限流打断", $"zh rate-limit detail: {zh.Detail}");
            }

            // AuthRequired 变体（permission_denied 不误判为 AuthRequired）
            Expect(SessionTurnState.TroubleFrom("PERMISSION_DENIED: tool sandbox blocked") == TurnTrouble.Failed,
                "permission_denied stays Failed, not AuthRequired");
            foreach (var msg in new[] { "HTTP 401 Unauthorized", "UNAUTHENTICATED: token expired" })
            {
                Expect(SessionTurnState.TroubleFrom(msg) == TurnTrouble.AuthRequired, $"AuthRequired: {msg}");
                var lines = new[] { Step(2, "MODEL", "PLANNER_RESPONSE", 10, status: "ERROR", error: msg) };
                var phase = AgentPhaseClassifier.Antigravity(lines, Now);
                Expect(phase.Phase == AgentPhase.AuthRequired && phase.Detail is null, $"AuthRequired phase for {msg}");

                using var world = new World();
                const string convId = "33333333-0000-0000-0000-000000000003";
                world.Transcript(convId, lines);
                world.CreateDb((convId, Idle, 0, 0, "", ""));
                var session = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == convId);
                Expect(session.Status == ActivityState.AuthRequired && session.TurnEnded,
                    $"AuthRequired propagates with TurnEnded=true (status={session.Status}, ended={session.TurnEnded})");
            }
        }
        finally
        {
            L10n.Current = prevLang;
        }
    }

    private static void NetworkRetriesAndPromotion()
    {
        var prevLang = L10n.Current;
        try
        {
            const string convId = "22222222-0000-0000-0000-000000000002";
            Expect(SessionTurnState.AntigravityErrorAttempt("API error (attempt 1): unexpected EOF") == 1, "parse attempt 1");
            Expect(SessionTurnState.AntigravityErrorAttempt("api error (attempt 3): stream reading error") == 3, "parse attempt 3 case-insensitive");
            Expect(SessionTurnState.AntigravityErrorAttempt("The stream was interrupted.") is null, "no attempt returns null");

            using var world = new World();

            // 1. attempt 1 / attempt 2（使用独立 convId 避开同刻度同长缓存）+ DB RUNNING -> Working（0 误报）
            foreach (var attempt in new[] { 1, 2 })
            {
                var attemptConv = $"22222222-0000-0000-0000-00000000001{attempt}";
                SessionScanner.ClearTurnCache();
                var path = world.Transcript(attemptConv,
                    Step(1, "USER_EXPLICIT", "USER_INPUT", 60, content: "work"),
                    Step(2, "SYSTEM", "ERROR_MESSAGE", 10, status: "DONE", error: $"API error (attempt {attempt}): request failed: Post \"https://example.invalid/v1\": EOF"));
                world.CreateDb((attemptConv, Running, 0, 0, "", ""));
                var session = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == attemptConv);
                Expect(session.Status == ActivityState.Working && !session.TurnEnded && !session.TurnFailed,
                    $"attempt {attempt} under RUNNING stays Working with 0 false alarm");
                var phase = AgentPhaseClassifier.Classify(TriggerTool.Antigravity, path, Now);
                Expect(phase is { Phase: AgentPhase.Thinking }, $"attempt {attempt} within RetryGrace classifies as Thinking (got {phase?.Phase})");

                // 2s~60s RetryGrace 窗内 DB 切 *_IDLE：attempt 1-2 晋升终止态，StatusTaskRows 与 RoutedActivity 立即显示 Connection dropped / 连接断开
                world.CreateDb((attemptConv, Idle, 0, 0, "", ""));
                var promoted12 = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == attemptConv);
                Expect(promoted12.Status == ActivityState.NetworkTrouble && promoted12.TurnEnded && promoted12.TurnFailed,
                    $"attempt {attempt} under DB IDLE promotes to terminal NetworkTrouble");
                L10n.Current = L10n.Language.English;
                var rows12En = StatusTaskRows.Build(new[] { promoted12 },
                    new Dictionary<string, PhaseReading>(StringComparer.Ordinal) { [promoted12.Id] = AgentPhaseClassifier.Classify(TriggerTool.Antigravity, path, Now)!.Value },
                    Now, pixel: false, targetCharacter: DisplayProvider.Antigravity, routingMode: PetRoutingMode.ByModel);
                Expect(rows12En.Single().Object == "Connection dropped", $"attempt {attempt} IDLE within 60s shows Connection dropped in StatusTaskRows (got '{rows12En.Single().Object}')");
                var eval12En = RoutedActivity.EvaluateByModel(new[] { promoted12 }, Now, isOffline: false, AgentPhaseClassifier.Classify);
                Expect(eval12En.Frame.ForCharacter(DisplayProvider.Antigravity).Detail == "Connection dropped",
                    $"attempt {attempt} IDLE within 60s shows Connection dropped in RoutedActivity");
                L10n.Current = L10n.Language.SimplifiedChinese;
                var rows12Zh = StatusTaskRows.Build(new[] { promoted12 },
                    new Dictionary<string, PhaseReading>(StringComparer.Ordinal) { [promoted12.Id] = AgentPhaseClassifier.Classify(TriggerTool.Antigravity, path, Now)!.Value },
                    Now, pixel: false, targetCharacter: DisplayProvider.Antigravity, routingMode: PetRoutingMode.ByModel);
                Expect(rows12Zh.Single().Object == "连接断开", $"attempt {attempt} IDLE within 60s shows 连接断开 (got '{rows12Zh.Single().Object}')");
            }

            // 1b. AntigravityDbLag 边界：quiet = 1s < 2s 不提前晋升，3s >= 2s 晋升
            const string lagConv = "22222222-0000-0000-0000-000000000019";
            SessionScanner.ClearTurnCache();
            world.Transcript(lagConv,
                Step(1, "USER_EXPLICIT", "USER_INPUT", 20, content: "work"),
                Step(2, "SYSTEM", "ERROR_MESSAGE", 1, status: "DONE", content: "The stream was interrupted."));
            world.CreateDb((lagConv, Idle, 0, 0, "", ""));
            var beforeLag = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == lagConv);
            Expect(beforeLag.Status == ActivityState.Working && !beforeLag.TurnEnded && !beforeLag.TurnFailed,
                $"quiet=1s < AntigravityDbLag (2s) must not promote early (status={beforeLag.Status})");
            var afterLag = SessionScanner.ScanAntigravity(Now.AddSeconds(2), new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == lagConv);
            Expect(afterLag.Status == ActivityState.NetworkTrouble && afterLag.TurnEnded && afterLag.TurnFailed,
                $"quiet=3s >= AntigravityDbLag (2s) promotes to terminal NetworkTrouble (status={afterLag.Status})");

            // 1c. ask_question 后跟 SYSTEM/ERROR_MESSAGE + DB *_IDLE 不被吞成 Asking
            const string askErrConv = "22222222-0000-0000-0000-000000000020";
            SessionScanner.ClearTurnCache();
            world.Transcript(askErrConv,
                Step(1, "MODEL", "PLANNER_RESPONSE", 30, calls: new[] { "ask_question" }),
                Step(2, "SYSTEM", "ERROR_MESSAGE", 10, status: "DONE", error: "API error (attempt 3): unexpected EOF"));
            world.CreateDb((askErrConv, Idle, 0, 0, "", ""));
            var askErrSession = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == askErrConv);
            Expect(askErrSession.Status == ActivityState.NetworkTrouble && askErrSession.TurnEnded && askErrSession.PendingPrompt is null,
                $"ask_question followed by SYSTEM/ERROR_MESSAGE must not be swallowed as Asking (status={askErrSession.Status}, prompt={askErrSession.PendingPrompt})");

            // 2. attempt 3 + DB RUNNING 在 RetryGrace (60s) 内 -> NetworkTrouble (TurnEnded=false) + Reconnecting · attempt 3
            SessionScanner.ClearTurnCache();
            var retry3Path = world.Transcript(convId,
                Step(1, "USER_EXPLICIT", "USER_INPUT", 90, content: "work"),
                Step(2, "SYSTEM", "ERROR_MESSAGE", 15, status: "DONE", error: "API error (attempt 3): request failed: Post \"https://daily-cloudcode-pa.googleapis.com/v1internal:streamGenerateContent?alt=sse\": EOF"));
            world.CreateDb((convId, Running, 0, 0, "", ""));
            var retryingSession = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == convId);
            Expect(retryingSession.Status == ActivityState.NetworkTrouble && !retryingSession.TurnEnded && !retryingSession.TurnFailed,
                $"attempt 3 under RUNNING reports active NetworkTrouble (TurnEnded=false), got status={retryingSession.Status}, ended={retryingSession.TurnEnded}");

            // 经 ActivityMonitor.PhasesOf（默认 ClassifyPhase）验证中/英语言切换与 60s 过窗刷新，绝不被冻结
            var monitor = new ActivityMonitor();
            L10n.Current = L10n.Language.English;
            var enPhaseMap = ActivityMonitor.PhasesOf(new[] { retryingSession }, Now, monitor.ClassifyPhase);
            Expect(enPhaseMap[retryingSession.Id] is { Phase: AgentPhase.NetworkTrouble, Detail: "Reconnecting · attempt 3" },
                $"PhasesOf en retry3 detail: {enPhaseMap[retryingSession.Id].Detail}");
            L10n.Current = L10n.Language.SimplifiedChinese;
            var zhPhaseMap = ActivityMonitor.PhasesOf(new[] { retryingSession }, Now, monitor.ClassifyPhase);
            Expect(zhPhaseMap[retryingSession.Id] is { Phase: AgentPhase.NetworkTrouble, Detail: "正在重连 · 第 3 次" },
                $"PhasesOf zh retry3 detail: {zhPhaseMap[retryingSession.Id].Detail}");

            // 3. attempt 3 停在末尾 + DB IDLE 超过 2s（同时覆盖 RetryGrace 内外）-> 晋升终止态 NetworkTrouble (TurnEnded=true) + Connection dropped
            // 并验证 SessionEventDetector：RUNNING (TurnEnded=false) -> IDLE (TurnEnded=true) -> 二次 IDLE 精确触发 1 次 Error 气泡
            var detector = new SessionEventDetector(AgentPhaseClassifier.Classify, () => Array.Empty<SkippedTask>());
            var obsRunning = detector.Observe(new[] { retryingSession }, Now);
            Expect(obsRunning.Fresh.Count == 0 && obsRunning.Waiting.Count == 0, "attempt 3 RUNNING emits no terminal Error bubble");

            world.CreateDb((convId, Idle, 0, 0, "", ""));
            var promotedEarly = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == convId);
            Expect(promotedEarly.Status == ActivityState.NetworkTrouble && promotedEarly.TurnEnded && promotedEarly.TurnFailed,
                $"attempt 3 with DB IDLE >= 2s promotes to terminal NetworkTrouble immediately (status={promotedEarly.Status}, ended={promotedEarly.TurnEnded}, failed={promotedEarly.TurnFailed})");

            var obsIdle1 = detector.Observe(new[] { promotedEarly }, Now.AddSeconds(2));
            Expect(obsIdle1.Fresh.Count == 1 && obsIdle1.Fresh[0].Kind == SessionEventKind.Error,
                $"attempt 3 RUNNING -> IDLE emits exactly 1 Error bubble (got {obsIdle1.Fresh.Count})");
            var obsIdle2 = detector.Observe(new[] { promotedEarly }, Now.AddSeconds(8));
            Expect(obsIdle2.Fresh.Count == 0 && obsIdle2.Waiting.Count == 1,
                "second IDLE scan does not duplicate Error bubble");

            // 2s~60s 窗内 DB 变 IDLE：StatusTaskRows 与 RoutedActivity 均显示 Connection dropped / 连接断开（不残留 Reconnecting · attempt 3）
            L10n.Current = L10n.Language.English;
            var earlyRowsEn = StatusTaskRows.Build(new[] { promotedEarly },
                ActivityMonitor.PhasesOf(new[] { promotedEarly }, Now, monitor.ClassifyPhase),
                Now, pixel: false, targetCharacter: DisplayProvider.Antigravity, routingMode: PetRoutingMode.ByModel);
            Expect(earlyRowsEn.Single().Object == "Connection dropped",
                $"attempt 3 IDLE within 60s shows Connection dropped in StatusTaskRows (got '{earlyRowsEn.Single().Object}')");
            var earlyEvalEn = RoutedActivity.EvaluateByModel(new[] { promotedEarly }, Now, isOffline: false, monitor.ClassifyPhase);
            Expect(earlyEvalEn.Frame.ForCharacter(DisplayProvider.Antigravity).Detail == "Connection dropped",
                $"attempt 3 IDLE within 60s shows Connection dropped in RoutedActivity (got '{earlyEvalEn.Frame.ForCharacter(DisplayProvider.Antigravity).Detail}')");
            var earlyEvalOffline = RoutedActivity.EvaluateByModel(new[] { promotedEarly }, Now, isOffline: true, monitor.ClassifyPhase);
            Expect(earlyEvalOffline.Frame.ForCharacter(DisplayProvider.Antigravity).Detail == "No internet connection",
                "system offline keeps priority over Connection dropped");

            var afterGrace = Now.AddSeconds(75); // 90s after error step
            var promotedAfterGrace = SessionScanner.ScanAntigravity(afterGrace, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == convId);
            Expect(promotedAfterGrace.Status == ActivityState.NetworkTrouble && promotedAfterGrace.TurnEnded && promotedAfterGrace.TurnFailed,
                "attempt 3 with DB IDLE past RetryGrace stays terminal NetworkTrouble");

            L10n.Current = L10n.Language.English;
            var enDroppedMap = ActivityMonitor.PhasesOf(new[] { promotedAfterGrace }, afterGrace, monitor.ClassifyPhase);
            Expect(enDroppedMap[promotedAfterGrace.Id] is { Phase: AgentPhase.NetworkTrouble, Detail: "Connection dropped" },
                $"PhasesOf past 60s refreshes to Connection dropped: {enDroppedMap[promotedAfterGrace.Id].Detail}");
            L10n.Current = L10n.Language.SimplifiedChinese;
            var zhDroppedMap = ActivityMonitor.PhasesOf(new[] { promotedAfterGrace }, afterGrace, monitor.ClassifyPhase);
            Expect(zhDroppedMap[promotedAfterGrace.Id] is { Phase: AgentPhase.NetworkTrouble, Detail: "连接断开" },
                $"PhasesOf past 60s refreshes to 连接断开: {zhDroppedMap[promotedAfterGrace.Id].Detail}");

            // 4. 无 attempt 的流中断（content 字段携带）：RUNNING 时不报、IDLE 后晋升终止态
            SessionScanner.ClearTurnCache();
            world.Transcript(convId,
                Step(1, "USER_EXPLICIT", "USER_INPUT", 60, content: "work"),
                Step(2, "SYSTEM", "ERROR_MESSAGE", 10, status: "DONE", content: "The stream was interrupted. Please continue the task you were working on."));
            world.CreateDb((convId, Running, 0, 0, "", ""));
            var streamRunning = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == convId);
            Expect(streamRunning.Status == ActivityState.Working && !streamRunning.TurnFailed, "stream interrupted under RUNNING stays Working");
            world.CreateDb((convId, Idle, 0, 0, "", ""));
            var streamIdle = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == convId);
            Expect(streamIdle.Status == ActivityState.NetworkTrouble && streamIdle.TurnEnded && streamIdle.TurnFailed,
                "stream interrupted under DB IDLE promotes to terminal NetworkTrouble");

            // 5. 后续新 PLANNER_RESPONSE DONE 恢复后彻底清错
            SessionScanner.ClearTurnCache();
            world.Transcript(convId,
                Step(1, "USER_EXPLICIT", "USER_INPUT", 90, content: "work"),
                Step(2, "SYSTEM", "ERROR_MESSAGE", 40, status: "DONE", error: "API error (attempt 3): unexpected EOF"),
                Step(3, "MODEL", "PLANNER_RESPONSE", 5, status: "DONE", content: "Recovered and finished."));
            world.CreateDb((convId, Idle, 0, 0, "", ""));
            var recovered = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == convId);
            Expect(recovered.Status == ActivityState.NeedsYou && recovered.TurnEnded && !recovered.TurnFailed,
                "new PLANNER_RESPONSE DONE completely clears prior network error");
        }
        finally
        {
            L10n.Current = prevLang;
        }
    }

    private static void Class2GenericToolErrorZeroFalseAlarm()
    {
        using var world = new World();
        const string convId = "44444444-0000-0000-0000-000000000004";
        var lines = new[]
        {
            Step(1, "USER_EXPLICIT", "USER_INPUT", 60, content: "call mcp tool"),
            Step(2, "MODEL", "PLANNER_RESPONSE", 30, calls: new[] { "mcp__notion__update" }),
            Step(3, "MODEL", "GENERIC", 15, status: "ERROR", error: "Input validation error: APIResponseError invalid property"),
        };

        var turn = SessionTurnState.Antigravity(lines);
        Expect(!turn.IsDone && turn.Trouble == TurnTrouble.None, "MODEL/GENERIC ERROR is not a turn error");
        var phase = AgentPhaseClassifier.Antigravity(lines, Now);
        Expect(phase.Phase == AgentPhase.Thinking, $"MODEL/GENERIC ERROR classifies as Thinking (got {phase.Phase})");

        world.Transcript(convId, lines);
        world.CreateDb((convId, Running, 0, 0, "", ""));
        var runningSession = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == convId);
        Expect(runningSession.Status == ActivityState.Working && !runningSession.TurnFailed && !runningSession.TurnEnded,
            "MODEL/GENERIC ERROR under RUNNING stays Working");

        world.CreateDb((convId, Idle, 0, 0, "", ""));
        var idleSession = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == convId);
        Expect(idleSession.Status == ActivityState.Idle && !idleSession.TurnFailed && !idleSession.TurnEnded,
            "MODEL/GENERIC ERROR under DB IDLE goes quietly Idle with 0 false alarm");
    }

    private static void Class4SilentDisconnectZeroFalseAlarm()
    {
        using var world = new World();
        const string convId = "55555555-0000-0000-0000-000000000005";
        var genericDoneLines = new[]
        {
            Step(1, "USER_EXPLICIT", "USER_INPUT", 60, content: "do work"),
            Step(2, "MODEL", "PLANNER_RESPONSE", 30, calls: new[] { "swarm_wait" }),
            Step(3, "MODEL", "GENERIC", 15, status: "DONE"),
        };
        world.Transcript(convId, genericDoneLines);
        world.CreateDb((convId, Idle, 0, 0, "", ""));
        var session = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == convId);
        Expect(session.Status == ActivityState.Idle && !session.TurnFailed && !session.TurnEnded,
            "silent stop on GENERIC DONE + DB IDLE stays Idle (never Failed)");
    }

    private static void FourClearingMechanismsAndRunningRecovery()
    {
        using var world = new World();
        const string convId = "66666666-0000-0000-0000-000000000006";
        var errStep = Step(2, "MODEL", "PLANNER_RESPONSE", 20, status: "ERROR", error: "HTTP 400 InvalidArgument", model: "gemini-4-neon");

        // ① 用户发 USER_EXPLICIT/USER_INPUT 清错
        SessionScanner.ClearTurnCache();
        var p1 = world.Transcript(convId, errStep, Step(3, "USER_EXPLICIT", "USER_INPUT", 5, content: "try again"));
        world.CreateDb((convId, Running, 0, 0, "", ""));
        var s1 = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == convId);
        Expect(s1.Status == ActivityState.Working && !s1.TurnFailed && !s1.TurnEnded, "USER_INPUT clears error");
        Expect(AgentPhaseClassifier.Classify(TriggerTool.Antigravity, p1, Now) is { Phase: AgentPhase.Thinking }, "USER_INPUT clears phase to Thinking");

        // ② /compact 写入 SYSTEM/CHECKPOINT 立刻清错回 Idle
        SessionScanner.ClearTurnCache();
        var p2 = world.Transcript(convId, errStep, Step(3, "SYSTEM", "CHECKPOINT", 5, status: "DONE"));
        world.CreateDb((convId, Idle, 0, 0, "", ""));
        var s2 = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == convId);
        Expect(s2.Status == ActivityState.Idle && !s2.TurnFailed && !s2.TurnEnded, "SYSTEM/CHECKPOINT clears error to Idle");
        Expect(AgentPhaseClassifier.Classify(TriggerTool.Antigravity, p2, Now) is { Phase: AgentPhase.Idle }, "SYSTEM/CHECKPOINT clears phase to Idle");

        // ③ 新 PLANNER_RESPONSE status: DONE 清错
        SessionScanner.ClearTurnCache();
        world.Transcript(convId, errStep, Step(3, "MODEL", "PLANNER_RESPONSE", 5, status: "DONE", content: "All good now."));
        world.CreateDb((convId, Idle, 0, 0, "", ""));
        var s3 = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == convId);
        Expect(s3.Status == ActivityState.NeedsYou && s3.TurnEnded && !s3.TurnFailed, "PLANNER_RESPONSE DONE clears TurnFailed");

        // ④ 超过 NeedsYouCap (20m) 自动归 Idle
        SessionScanner.ClearTurnCache();
        world.Transcript(convId, Step(2, "MODEL", "PLANNER_RESPONSE", 21 * 60, status: "ERROR", error: "HTTP 400 InvalidArgument"));
        world.CreateDb((convId, Idle, 0, 0, "", ""));
        var s4 = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == convId);
        Expect(s4.Status == ActivityState.Idle && !s4.TurnFailed, "error aged past 20m NeedsYouCap returns to Idle");

        // ⑤ DB 切回 *_RUNNING（新 USER_INPUT 尚未落盘）+ AgentPhases.Combine(Working, Failed) 立刻回 Working 不残哭脸
        SessionScanner.ClearTurnCache();
        var p5 = world.Transcript(convId, errStep);
        world.CreateDb((convId, Running, 0, 0, "", ""));
        var s5 = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>()).Single(s => s.SessionId == convId);
        Expect(s5.Status == ActivityState.Working && !s5.TurnFailed && !s5.TurnEnded, "DB RUNNING immediately clears stale TurnEnded error");
        var staleFailedReading = AgentPhaseClassifier.Classify(TriggerTool.Antigravity, p5, Now);
        Expect(staleFailedReading is { Phase: AgentPhase.Failed }, "transcript tail still reads Failed before USER_INPUT flushes");
        Expect(AgentPhases.Combine(s5.Status, staleFailedReading, s5.TurnFailed) == AgentPhase.Working,
            "Combine(Working, Failed) must return Working, never stale Failed");
    }

    private static void MultiSession1ACoexistenceAndByModelRouting()
    {
        var prevLang = L10n.Current;
        try
        {
            L10n.Current = L10n.Language.English;
            using var world = new World();
            const string failedConv = "77777777-0000-0000-0000-000000000007";
            const string workingConv = "88888888-0000-0000-0000-000000000008";
            const string claudeConv = "99999999-0000-0000-0000-000000000009";
            const string noModelConv = "aaaaaaaa-0000-0000-0000-000000000010";

            // A: 报错会话（gemini），B: 正常工作中会话（gemini）
            var failedPath = world.Transcript(failedConv,
                Step(1, "USER_EXPLICIT", "USER_INPUT", 30, content: "task A"),
                Step(2, "MODEL", "PLANNER_RESPONSE", 5, status: "ERROR", error: "HTTP 503 overloaded", model: "gemini-4-neon"));
            var workingPath = world.Transcript(workingConv,
                Step(1, "USER_EXPLICIT", "USER_INPUT", 20, content: "task B"),
                Step(2, "MODEL", "PLANNER_RESPONSE", 3, calls: new[] { "run_command" }, model: "gemini-4-neon"));

            world.CreateDb((failedConv, Idle, 0, 0, "", ""), (workingConv, Running, 0, 0, "", ""));
            var scanned = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>());
            var sessionA = scanned.Single(s => s.SessionId == failedConv);
            var sessionB = scanned.Single(s => s.SessionId == workingConv);

            // 1A 共存：Working (2) > NeedsYou/TurnFailed (1)，B 保持主导；单会话无 B 时 Hagemi 切 Failed
            Expect(ActivityMonitor.SelectionPriority(sessionB) > ActivityMonitor.SelectionPriority(sessionA),
                "1A priority: Working outranks NeedsYou/TurnFailed");
            var evalBoth = RoutedActivity.EvaluateByModel(new[] { sessionA, sessionB }, Now, isOffline: false, AgentPhaseClassifier.Classify);
            Expect(evalBoth.Frame.ForCharacter(DisplayProvider.Antigravity).Phase == AgentPhase.Running,
                $"coexistence keeps Hagemi working (got {evalBoth.Frame.ForCharacter(DisplayProvider.Antigravity).Phase})");
            var evalOnlyA = RoutedActivity.EvaluateByModel(new[] { sessionA }, Now, isOffline: false, AgentPhaseClassifier.Classify);
            Expect(evalOnlyA.Frame.ForCharacter(DisplayProvider.Antigravity).Phase == AgentPhase.Failed,
                $"solo failed session switches Hagemi to Failed (got {evalOnlyA.Frame.ForCharacter(DisplayProvider.Antigravity).Phase})");

            // SessionEvents：B 在跑时 A 仍正常触发 SessionEventKind.Error 抖动气泡，HoverCard 顶行标红
            var detector = new SessionEventDetector(AgentPhaseClassifier.Classify, () => Array.Empty<SkippedTask>());
            detector.Observe(new[] { sessionA with { Status = ActivityState.Working, TurnEnded = false, TurnFailed = false }, sessionB }, Now.AddSeconds(-10));
            var obs = detector.Observe(new[] { sessionA, sessionB }, Now);
            Expect(obs.Fresh.Count == 1 && obs.Fresh[0].Kind == SessionEventKind.Error && obs.Fresh[0].SessionId == failedConv,
                $"session A emits Error bubble even while sibling B works (fresh={obs.Fresh.Count})");

            var phases = new Dictionary<string, PhaseReading>(StringComparer.Ordinal)
            {
                [sessionA.Id] = AgentPhaseClassifier.Classify(TriggerTool.Antigravity, failedPath, Now)!.Value,
                [sessionB.Id] = AgentPhaseClassifier.Classify(TriggerTool.Antigravity, workingPath, Now)!.Value,
            };
            var rowsAB = StatusTaskRows.Build(new[] { sessionA, sessionB }, phases, Now, pixel: false,
                targetCharacter: DisplayProvider.Antigravity, routingMode: PetRoutingMode.ByModel);
            Expect(rowsAB[0].Id == sessionA.Id && rowsAB[0].State == StatusTaskState.Error && rowsAB[0].Object == "Service overloaded",
                $"HoverCard puts failed session A on top with Error state and sanitized reason (state={rowsAB[0].State}, obj={rowsAB[0].Object})");

            // ByModel 路由：AGY 跑 claude-opus-4-6 触发 PLANNER_RESPONSE ERROR（报错行自身不带 model，靠前序步骤找回）
            var claudePath = world.Transcript(claudeConv,
                Step(1, "MODEL", "PLANNER_RESPONSE", 40, content: "step 1", model: "claude-opus-4-6"),
                Step(2, "USER_EXPLICIT", "USER_INPUT", 20, content: "step 2"),
                Step(3, "MODEL", "PLANNER_RESPONSE", 5, status: "ERROR", error: "HTTP 400 InvalidArgument"));
            var noModelPath = world.Transcript(noModelConv,
                Step(1, "USER_EXPLICIT", "USER_INPUT", 15, content: "first turn"),
                Step(2, "MODEL", "PLANNER_RESPONSE", 4, status: "ERROR", error: "HTTP 400 InvalidArgument"));
            world.CreateDb((claudeConv, Idle, 0, 0, "", ""), (noModelConv, Idle, 0, 0, "", ""));
            SessionScanner.ClearTurnCache();
            var routedScanned = SessionScanner.ScanAntigravity(Now, new Dictionary<string, DateTimeOffset>());
            var claudeErr = routedScanned.Single(s => s.SessionId == claudeConv);
            var noModelErr = routedScanned.Single(s => s.SessionId == noModelConv);
            Expect(claudeErr.Model == "claude-opus-4-6", $"error line walks back to prior model (got '{claudeErr.Model}')");
            Expect(noModelErr.Model is null, "first-turn error without model stays null");

            // ByModel：claudeErr 路由到 Claude（不双播到 Hagemi），noModelErr 兜底回 Hagemi
            var evalClaude = RoutedActivity.EvaluateByModel(new[] { claudeErr }, Now, isOffline: false, AgentPhaseClassifier.Classify);
            Expect(evalClaude.Frame.ForCharacter(DisplayProvider.Claude).Phase == AgentPhase.Failed,
                "ByModel routes AGY claude error to Claude (Clawd)");
            Expect(evalClaude.Frame.ForCharacter(DisplayProvider.Antigravity).Phase == AgentPhase.Idle,
                "ByModel does not double-broadcast AGY claude error to Hagemi");

            var evalNoModel = RoutedActivity.EvaluateByModel(new[] { noModelErr }, Now, isOffline: false, AgentPhaseClassifier.Classify);
            Expect(evalNoModel.Frame.ForCharacter(DisplayProvider.Antigravity).Phase == AgentPhase.Failed,
                "first-turn error without model falls back to Hagemi");

            var claudePhases = new Dictionary<string, PhaseReading>(StringComparer.Ordinal)
            {
                [claudeErr.Id] = AgentPhaseClassifier.Classify(TriggerTool.Antigravity, claudePath, Now)!.Value,
            };
            var byModelRows = StatusTaskRows.Build(new[] { claudeErr }, claudePhases, Now, pixel: false,
                targetCharacter: DisplayProvider.Claude, routingMode: PetRoutingMode.ByModel);
            Expect(byModelRows.Count == 2
                && byModelRows[0].Kind == StatusRowKind.HostGroupHeader
                && byModelRows[0].Id == "host:antigravity"
                && byModelRows[0].Name == "Antigravity"
                && byModelRows[1].Kind == StatusRowKind.Task
                && byModelRows[1].State == StatusTaskState.Error
                && byModelRows[1].SourceBadge is null
                && byModelRows[1].IsCrossHost,
                $"ByModel Claude card shows Antigravity host header + Error row without inline badge (count={byModelRows.Count})");
            Expect(StatusTaskRows.Tally(byModelRows) == new StatusTally(0, 1, 0),
                "HostGroupHeader does not skew Tally error count");

            // 抑制未安装原生 Claude 的噪声
            var noisyClaudeCard = new StatusCard(
                DisplayProvider.Claude, "Claude", "Something went wrong", null, StatusCards.Tasks(0),
                Array.Empty<StatusMeter>(),
                new StatusTokens("Tokens", "Not scanned yet", "", "—", ""),
                new[] { new StatusPhrase("Not detected — install Claude Code and sign in", Array.Empty<string>()) })
            {
                TaskRows = byModelRows,
                Warnings = new[] { "Sign in to Claude Code" },
            };
            var sanitized = RoutedActivity.SanitizeCardForRouting(noisyClaudeCard, PetRoutingMode.ByModel, nativeDetected: false);
            Expect(sanitized.Warnings.Count == 0 && sanitized.Note.Count == 0 && sanitized.Tokens is null && sanitized.TaskRows.Count == 2,
                "uninstalled native Claude card suppresses noise while keeping grouped AGY header + error row");

            // ByHost：回 Hagemi 且无 via AGY
            var byHostRows = StatusTaskRows.Build(new[] { claudeErr }, claudePhases, Now, pixel: false,
                targetCharacter: DisplayProvider.Antigravity, routingMode: PetRoutingMode.ByHost);
            Expect(byHostRows.Count == 1 && byHostRows[0].State == StatusTaskState.Error && byHostRows[0].SourceBadge is null,
                "ByHost returns AGY claude error to Hagemi with no via AGY badge");
            _ = noModelPath;
        }
        finally
        {
            L10n.Current = prevLang;
        }
    }

    private static void AssertSanitized(string? detail)
    {
        Expect(!string.IsNullOrWhiteSpace(detail), "sanitized detail must be non-empty");
        Expect(!detail!.Contains("sk-", StringComparison.OrdinalIgnoreCase)
            && !detail.Contains("http", StringComparison.OrdinalIgnoreCase)
            && !detail.Contains("C:\\", StringComparison.OrdinalIgnoreCase)
            && !detail.Contains('@'),
            $"detail must never leak raw error text: '{detail}'");
    }

    private static string Step(
        int index, string source, string type, int agoSeconds,
        string status = "DONE", string? content = null, string? error = null,
        string? model = null, string[]? calls = null)
    {
        var step = new JsonObject
        {
            ["step_index"] = index,
            ["source"] = source,
            ["type"] = type,
            ["status"] = status,
            ["created_at"] = Now.AddSeconds(-agoSeconds).ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
        };
        if (content is not null) step["content"] = content;
        if (error is not null) step["error"] = error;
        if (model is not null) step["model"] = model;
        if (calls is not null)
        {
            step["tool_calls"] = new JsonArray(calls.Select(name => (JsonNode)new JsonObject
            {
                ["name"] = name,
                ["args"] = new JsonObject(),
            }).ToArray());
        }
        return step.ToJsonString();
    }

    private sealed class World : IDisposable
    {
        private readonly string? _previousRoot = IslandPaths.RootOverride;
        private readonly Func<string, bool?> _previousRunning = SessionScanner.AntigravityProgramRunning;
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "limen-agy-err-" + Guid.NewGuid().ToString("N"));
        public string Agy => Path.Combine(Root, "home", ".gemini", "antigravity");
        public string Db => Path.Combine(Agy, "conversation_summaries.db");

        public World()
        {
            SessionScanner.AntigravityProgramRunning = _ => false;
            IslandPaths.RootOverride = Root;
            Directory.CreateDirectory(Agy);
            SessionScanner.ClearTurnCache();
        }

        public string Transcript(string id, params string[] steps)
        {
            var path = Path.Combine(Agy, "brain", id, ".system_generated", "logs", "transcript_full.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path, steps);
            return path;
        }

        public void CreateDb(params (string Id, string Status, int NotFullyIdle, int Killed, string Parent, string AgentName)[] rows)
        {
            if (File.Exists(Db)) File.Delete(Db);
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Db, Pooling = false }.ToString());
            connection.Open();
            using (var create = connection.CreateCommand())
            {
                create.CommandText = "CREATE TABLE conversation_summaries (conversation_id text, title text NOT NULL DEFAULT '', preview text NOT NULL DEFAULT '', "
                    + "step_count integer NOT NULL DEFAULT 0, last_modified_time datetime NOT NULL, workspace_uris text NOT NULL, status text NOT NULL DEFAULT '', "
                    + "agent_name text NOT NULL DEFAULT '', parent_conversation_id text NOT NULL DEFAULT '', nesting_depth integer NOT NULL DEFAULT 0, "
                    + "not_fully_idle numeric NOT NULL DEFAULT false, killed numeric NOT NULL DEFAULT false, raw_summary blob, PRIMARY KEY (conversation_id))";
                create.ExecuteNonQuery();
            }
            foreach (var row in rows)
            {
                using var command = connection.CreateCommand();
                command.CommandText = "INSERT INTO conversation_summaries (conversation_id, title, preview, last_modified_time, workspace_uris, status, "
                    + "agent_name, parent_conversation_id, not_fully_idle, killed) VALUES ($id, $title, '', '0001-01-01 00:00:00+00:00', '[]', $status, "
                    + "$agent, $parent, $idle, $killed)";
                command.Parameters.AddWithValue("$id", row.Id);
                command.Parameters.AddWithValue("$title", "task " + row.Id[..8]);
                command.Parameters.AddWithValue("$status", row.Status);
                command.Parameters.AddWithValue("$agent", row.AgentName);
                command.Parameters.AddWithValue("$parent", row.Parent);
                command.Parameters.AddWithValue("$idle", row.NotFullyIdle);
                command.Parameters.AddWithValue("$killed", row.Killed);
                command.ExecuteNonQuery();
            }
        }

        public void Dispose()
        {
            IslandPaths.RootOverride = _previousRoot;
            SessionScanner.AntigravityProgramRunning = _previousRunning;
            SessionScanner.ClearTurnCache();
            try { Directory.Delete(Root, recursive: true); } catch { }
        }
    }
}
