using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentIsland.Bridge;
using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.Usage;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// Limen n05 离线回归单测：覆盖 Antigravity /schedule 与后台任务增量尾读、
/// 唤醒回复边沿去重、HoverCard 定时等待行与宿主关闭清零、以及 macOS bridge frame/card 契约。
/// 全程隔离在临时目录内，0 触碰真实 settings.json 与真实用户目录。
public static class N05ScheduleWakeupTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
    private const string ConvId = "11111111-2222-3333-4444-555555555555";

    public static void RunAll()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("incremental tail read tracks Cron, wakeup reply edge, re-schedule preservation, MaxIterations, and 0-IO cold reuse", TestTrackerCronAndZeroIo),
            ("incremental tail read handles concurrent Cron+Timer args, Timer expiry, BgTask kind, task-N fallback, and parallel manage_task kill/error", TestTrackerTimerBgTaskAndKill),
            ("incremental tail read handles half-line writes, file truncation reset, SYSTEM_SDK skip, [MEMORIA_SKIP], user-interrupt reset, envelope-only sender, and >4MB line skip", TestTrackerSafetyAndFilters),
            ("SessionEventDetector stays silent on prime, fires ScheduledUpdate once per wakeup edge, suppresses same-poll and cross-poll duplicate Done and stale replies", TestDetectorWakeupEdgeAndDedup),
            ("StatusTaskRows and ScanAntigravity surface ScheduledWaiting with report age, suppress Metrics in 15-20m fallback window, and clear ghosts when host closes", TestScannerStatusRowsAndHostClose),
            ("macOS bridge frame and card emit ScheduledUpdate speech (linger 6.5s, cue/hop, SpeechBubbles gate) and scheduled taskRow", TestBridgeFrameAndCardContract),
        };
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"PASS n05: {name}");
        }
        Console.WriteLine("N05ScheduleWakeupTests GREEN");
    }

    private static string Iso(DateTimeOffset at) =>
        at.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static string StepLine(
        int stepIndex,
        string source,
        string type,
        string status,
        DateTimeOffset createdAt,
        string? content = null,
        JsonArray? toolCalls = null,
        string? model = null)
    {
        var obj = new JsonObject
        {
            ["step_index"] = stepIndex,
            ["source"] = source,
            ["type"] = type,
            ["status"] = status,
            ["created_at"] = Iso(createdAt),
        };
        if (content is not null) obj["content"] = content;
        if (toolCalls is not null) obj["tool_calls"] = toolCalls;
        if (model is not null) obj["model"] = model;
        return obj.ToJsonString();
    }

    private static JsonArray ScheduleCall(string? cron = null, double? durationSeconds = null, int? maxIterations = null, string? timerCondition = null)
    {
        var args = new JsonObject { ["Prompt"] = "check status" };
        if (cron is not null) args["CronExpression"] = cron;
        if (durationSeconds is { } dur) args["DurationSeconds"] = dur;
        if (maxIterations is { } max) args["MaxIterations"] = max;
        if (timerCondition is not null) args["TimerCondition"] = timerCondition;
        return new JsonArray(new JsonObject { ["name"] = "schedule", ["args"] = args });
    }

    private static JsonArray KillCall(string taskId) =>
        new(new JsonObject
        {
            ["name"] = "manage_task",
            ["args"] = new JsonObject { ["Action"] = "kill", ["TaskId"] = taskId },
        });

    private static void RunInTempDir(string prefix, Action<string> body)
    {
        var dir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        AntigravityScheduleTracker.ClearCache();
        AntigravityScheduleTracker.ResetDiskReadCountForTests();
        try
        {
            body(dir);
        }
        finally
        {
            AntigravityScheduleTracker.ClearCache();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static void TestTrackerCronAndZeroIo()
    {
        RunInTempDir("limen-n05-cron-", dir =>
        {
            var path = Path.Combine(dir, "transcript_full.jsonl");
            var taskId = $"{ConvId}/task-1";

            File.WriteAllLines(path, new[]
            {
                StepLine(1, "USER_EXPLICIT", "USER_INPUT", "DONE", T0, content: "<USER_REQUEST>\nMonitor build every 5m\n</USER_REQUEST>"),
                StepLine(2, "MODEL", "PLANNER_RESPONSE", "DONE", T0.AddSeconds(2), toolCalls: ScheduleCall(cron: "*/5 * * * *", maxIterations: 2)),
                StepLine(3, "MODEL", "GENERIC", "RUNNING", T0.AddSeconds(3),
                    content: $"Tool is running as a background task with task id: {taskId}\nTask Description: Cron: */5 * * * *"),
                StepLine(4, "MODEL", "PLANNER_RESPONSE", "DONE", T0.AddSeconds(4), content: "Cron scheduled."),
            });

            var snap1 = AntigravityScheduleTracker.Observe(ConvId, path, T0.AddSeconds(10));
            Expect(snap1.ActiveTaskCount == 1 && snap1.HasActiveTasks, "Cron task registered as active");
            Expect(snap1.WakeupReplyKey is null, "no wakeup reply before first trigger");
            var readsAfterFirst = AntigravityScheduleTracker.DiskReadCount;
            Expect(readsAfterFirst == 1, $"initial scan opens file once (got {readsAfterFirst})");

            // Unchanged file must perform 0 disk reads.
            var snapCold = AntigravityScheduleTracker.Observe(ConvId, path, T0.AddSeconds(20));
            Expect(snapCold.ActiveTaskCount == 1 && snapCold.HasActiveTasks, "cached state preserved");
            Expect(AntigravityScheduleTracker.DiskReadCount == readsAfterFirst, "unchanged file performs 0 disk reads");

            // First Cron trigger + reply, followed immediately by another schedule tool call.
            var wakeupAt = T0.AddMinutes(5);
            var replyAt = T0.AddMinutes(5).AddSeconds(6);
            File.AppendAllLines(path, new[]
            {
                StepLine(5, "SYSTEM", "SYSTEM_MESSAGE", "DONE", wakeupAt,
                    content: $"[Message] timestamp={Iso(wakeupAt)} sender={taskId} priority=MESSAGE_PRIORITY_HIGH content=check status"),
                StepLine(6, "MODEL", "PLANNER_RESPONSE", "DONE", replyAt, content: "First check complete."),
                StepLine(7, "MODEL", "PLANNER_RESPONSE", "DONE", replyAt.AddSeconds(2), toolCalls: ScheduleCall(durationSeconds: 300)),
            });

            var snap2 = AntigravityScheduleTracker.Observe(ConvId, path, replyAt.AddSeconds(5));
            Expect(snap2.ActiveTaskCount == 1 && snap2.HasActiveTasks, "Cron stays active after trigger 1 of 2");
            Expect(snap2.WakeupReplyKey == $"ag-wakeup:{ConvId}:5:6", $"expected wakeup edge key, got '{snap2.WakeupReplyKey}'");
            Expect(snap2.WakeupReplyAtUtc == replyAt.UtcDateTime, "reply timestamp preserved");
            Expect(snap2.WakeupReplyKind == AntigravityWakeupKind.Scheduled, "Cron wakeup classified as Scheduled");

            // Second Cron trigger hits MaxIterations=2 -> task removed, new reply edge recorded.
            var wakeup2At = T0.AddMinutes(10);
            var reply2At = T0.AddMinutes(10).AddSeconds(4);
            File.AppendAllLines(path, new[]
            {
                StepLine(8, "SYSTEM", "SYSTEM_MESSAGE", "DONE", wakeup2At,
                    content: $"[Message] timestamp={Iso(wakeup2At)} sender={taskId} priority=MESSAGE_PRIORITY_HIGH content=check status"),
                StepLine(9, "MODEL", "PLANNER_RESPONSE", "DONE", reply2At, content: "Final check complete."),
            });

            var snap3 = AntigravityScheduleTracker.Observe(ConvId, path, reply2At.AddSeconds(2));
            Expect(snap3.ActiveTaskCount == 0 && !snap3.HasActiveTasks, "Cron removed after reaching MaxIterations=2");
            Expect(snap3.WakeupReplyKey == $"ag-wakeup:{ConvId}:8:9", $"second wakeup edge key updated (got '{snap3.WakeupReplyKey}')");
        });
    }

    private static void TestTrackerTimerBgTaskAndKill()
    {
        RunInTempDir("limen-n05-timer-", dir =>
        {
            var path = Path.Combine(dir, "transcript_full.jsonl");
            var cronId = $"{ConvId}/task-1";
            var timerId = $"{ConvId}/task-2";
            var bgId = $"{ConvId}/task-3";
            var killTargetId = $"{ConvId}/task-4";
            var failedKillTargetId = $"{ConvId}/task-5";

            // Same PLANNER_RESPONSE concurrently schedules 1 Cron (MaxIterations=1) + 1 Timer (DurationSeconds=60):
            // separate typed queues must preserve both parameter sets cleanly.
            var concurrentSchedules = new JsonArray(
                new JsonObject
                {
                    ["name"] = "schedule",
                    ["args"] = new JsonObject { ["Prompt"] = "cron check", ["CronExpression"] = "*/10 * * * *", ["MaxIterations"] = 1 },
                },
                new JsonObject
                {
                    ["name"] = "schedule",
                    ["args"] = new JsonObject { ["Prompt"] = "timer check", ["DurationSeconds"] = 60 },
                });

            File.WriteAllLines(path, new[]
            {
                StepLine(1, "USER_EXPLICIT", "USER_INPUT", "DONE", T0, content: "Run concurrent cron, timer and bg tasks"),
                StepLine(2, "MODEL", "PLANNER_RESPONSE", "DONE", T0.AddSeconds(1), toolCalls: concurrentSchedules),
                StepLine(3, "MODEL", "GENERIC", "RUNNING", T0.AddSeconds(2),
                    content: $"Tool is running as a background task with task id: {cronId}\nTask Description: Cron: */10 * * * *"),
                StepLine(4, "MODEL", "GENERIC", "RUNNING", T0.AddSeconds(3),
                    content: $"Tool is running as a background task with task id: {timerId}\nTask Description: Timer: 60s"),
                StepLine(5, "MODEL", "GENERIC", "RUNNING", T0.AddSeconds(4),
                    content: $"Tool is running as a background task with task id: {bgId}\nTask Description: Long build command"),
                StepLine(6, "MODEL", "GENERIC", "RUNNING", T0.AddSeconds(5),
                    content: $"Tool is running as a background task with task id: {killTargetId}\nTask Description: Cron: */15 * * * *"),
                StepLine(7, "MODEL", "GENERIC", "RUNNING", T0.AddSeconds(6),
                    content: $"Tool is running as a background task with task id: {failedKillTargetId}\nTask Description: Cron: */20 * * * *"),
            });

            var snap1 = AntigravityScheduleTracker.Observe(ConvId, path, T0.AddSeconds(30));
            Expect(snap1.ActiveTaskCount == 5, $"expected 5 active tasks (got {snap1.ActiveTaskCount})");

            // Timer keeps its DurationSeconds=60 (not clobbered by Cron) and expires after 60s + 5m grace -> 4 active at +7m.
            var snapExpired = AntigravityScheduleTracker.Observe(ConvId, path, T0.AddMinutes(7));
            Expect(snapExpired.ActiveTaskCount == 4, $"expired concurrent timer dropped from active count (got {snapExpired.ActiveTaskCount})");

            // Cron keeps its MaxIterations=1 (not clobbered by Timer) and is removed on its first wakeup.
            File.AppendAllLines(path, new[]
            {
                StepLine(8, "SYSTEM", "SYSTEM_MESSAGE", "DONE", T0.AddSeconds(35),
                    content: $"[Message] timestamp={Iso(T0.AddSeconds(35))} sender={cronId} priority=MESSAGE_PRIORITY_HIGH content=cron check"),
                StepLine(9, "MODEL", "PLANNER_RESPONSE", "DONE", T0.AddSeconds(36), content: "Cron single iteration done."),
            });
            var snapCronDone = AntigravityScheduleTracker.Observe(ConvId, path, T0.AddSeconds(37));
            Expect(snapCronDone.ActiveTaskCount == 4, $"Cron with MaxIterations=1 removed on 1st trigger (got {snapCronDone.ActiveTaskCount})");

            // Parallel tool batch [other_tool, manage_task(kill)]:
            // other_tool fails (ERROR) first, then manage_task(kill) succeeds (DONE) -> killTargetId MUST be removed.
            var parallelKillCalls = new JsonArray(
                new JsonObject { ["name"] = "run_command", ["args"] = new JsonObject { ["CommandLine"] = "false" } },
                new JsonObject { ["name"] = "manage_task", ["args"] = new JsonObject { ["Action"] = "kill", ["TaskId"] = killTargetId } });
            File.AppendAllLines(path, new[]
            {
                StepLine(10, "MODEL", "PLANNER_RESPONSE", "DONE", T0.AddSeconds(40), toolCalls: parallelKillCalls),
                StepLine(11, "MODEL", "GENERIC", "ERROR", T0.AddSeconds(41), content: "Command failed"),
                StepLine(12, "MODEL", "GENERIC", "DONE", T0.AddSeconds(42), content: "Task killed"),
            });
            var snapAfterParallelKill = AntigravityScheduleTracker.Observe(ConvId, path, T0.AddSeconds(43));
            Expect(snapAfterParallelKill.ActiveTaskCount == 3,
                $"parallel other_tool ERROR must not drop subsequent manage_task(kill) DONE (got {snapAfterParallelKill.ActiveTaskCount})");

            // manage_task(kill) itself returning ERROR must NOT remove failedKillTargetId.
            File.AppendAllLines(path, new[]
            {
                StepLine(13, "MODEL", "PLANNER_RESPONSE", "DONE", T0.AddSeconds(44), toolCalls: KillCall(failedKillTargetId)),
                StepLine(14, "MODEL", "GENERIC", "ERROR", T0.AddSeconds(45), content: "Kill failed"),
            });
            var snapAfterKillError = AntigravityScheduleTracker.Observe(ConvId, path, T0.AddSeconds(46));
            Expect(snapAfterKillError.ActiveTaskCount == 3,
                $"manage_task(kill) ERROR must leave target task active (got {snapAfterKillError.ActiveTaskCount})");

            // Background task wakes up and finishes -> consumed, classified as BackgroundTask.
            var bgReplyAt = T0.AddSeconds(55);
            File.AppendAllLines(path, new[]
            {
                StepLine(15, "SYSTEM", "SYSTEM_MESSAGE", "DONE", T0.AddSeconds(50),
                    content: $"[Message] timestamp={Iso(T0.AddSeconds(50))} sender=system content=noise\n[Message] timestamp={Iso(T0.AddSeconds(50))} sender={bgId} priority=MESSAGE_PRIORITY_HIGH content=build done"),
                StepLine(16, "MODEL", "PLANNER_RESPONSE", "DONE", bgReplyAt, content: "Background build succeeded."),
            });
            var snapBg = AntigravityScheduleTracker.Observe(ConvId, path, bgReplyAt.AddSeconds(1));
            Expect(snapBg.ActiveTaskCount == 2, $"timer + failedKillTarget remain after bg task consumed (got {snapBg.ActiveTaskCount})");
            Expect(snapBg.WakeupReplyKey == $"ag-wakeup:{ConvId}:15:16", "bg wakeup reply edge recorded");
            Expect(snapBg.WakeupReplyKind == AntigravityWakeupKind.BackgroundTask, "bg wakeup classified as BackgroundTask");

            // Unregistered <conv_uuid>/task-N sender still detected by format fallback.
            var fallbackId = $"{ConvId}/task-99";
            var fallbackReplyAt = T0.AddSeconds(65);
            File.AppendAllLines(path, new[]
            {
                StepLine(17, "SYSTEM", "SYSTEM_MESSAGE", "DONE", T0.AddSeconds(62),
                    content: $"[Message] timestamp={Iso(T0.AddSeconds(62))} sender={fallbackId} priority=MESSAGE_PRIORITY_HIGH content=done"),
                StepLine(18, "MODEL", "PLANNER_RESPONSE", "DONE", fallbackReplyAt, content: "Fallback task finished."),
            });
            var snapFallback = AntigravityScheduleTracker.Observe(ConvId, path, fallbackReplyAt.AddSeconds(1));
            Expect(snapFallback.WakeupReplyKey == $"ag-wakeup:{ConvId}:17:18", "task-N fallback format triggers wakeup edge");
        });
    }

    private static void TestTrackerSafetyAndFilters()
    {
        RunInTempDir("limen-n05-safety-", dir =>
        {
            // 1. Half-line safety + [MEMORIA_SKIP] must NOT filter main user session.
            var path = Path.Combine(dir, "main.jsonl");
            var taskId = $"{ConvId}/task-1";
            var line1 = StepLine(1, "USER_EXPLICIT", "USER_INPUT", "DONE", T0, content: "[MEMORIA_SKIP] please schedule a check");
            var line2 = StepLine(2, "MODEL", "GENERIC", "RUNNING", T0.AddSeconds(2),
                content: $"Tool is running as a background task with task id: {taskId}\nTask Description: Cron: */5 * * * *");
            var splitAt = line2.Length / 2;

            // Write line 1 + half of line 2 (no trailing newline).
            File.WriteAllText(path, line1 + "\n" + line2[..splitAt]);
            var halfSnap = AntigravityScheduleTracker.Observe(ConvId, path, T0.AddSeconds(5));
            Expect(!halfSnap.HasActiveTasks, "half-written line is not parsed prematurely");

            // Complete line 2 with trailing newline -> now parsed cleanly.
            File.AppendAllText(path, line2[splitAt..] + "\n");
            var fullSnap = AntigravityScheduleTracker.Observe(ConvId, path, T0.AddSeconds(6));
            Expect(fullSnap.HasActiveTasks && fullSnap.ActiveTaskCount == 1,
                "completed line parses cleanly and [MEMORIA_SKIP] session is never filtered out");

            // 2. File truncation/shrink resets state and re-scans from byte 0.
            File.WriteAllText(path, StepLine(1, "USER_EXPLICIT", "USER_INPUT", "DONE", T0.AddMinutes(1), content: "fresh") + "\n");
            var resetSnap = AntigravityScheduleTracker.Observe(ConvId, path, T0.AddMinutes(1).AddSeconds(2));
            Expect(!resetSnap.HasActiveTasks && resetSnap.WakeupReplyKey is null,
                "truncated/shrunk file resets cached active tasks and wakeup state");

            // 3. Pure SYSTEM_SDK sidecar with no USER_EXPLICIT/USER_INPUT is skipped.
            var sdkPath = Path.Combine(dir, "sdk.jsonl");
            File.WriteAllLines(sdkPath, new[]
            {
                StepLine(1, "SYSTEM_SDK", "SYSTEM_MESSAGE", "DONE", T0, content: "sdk bootstrap"),
                StepLine(2, "MODEL", "GENERIC", "RUNNING", T0.AddSeconds(1),
                    content: $"Tool is running as a background task with task id: {taskId}\nTask Description: Cron: */5 * * * *"),
                StepLine(3, "SYSTEM", "SYSTEM_MESSAGE", "DONE", T0.AddSeconds(10),
                    content: $"[Message] sender={taskId} content=tick"),
                StepLine(4, "MODEL", "PLANNER_RESPONSE", "DONE", T0.AddSeconds(12), content: "sdk reply"),
            });
            var sdkSnap = AntigravityScheduleTracker.Observe("sdk-conv", sdkPath, T0.AddSeconds(15));
            Expect(!sdkSnap.HasActiveTasks && sdkSnap.WakeupReplyKey is null,
                "pure SYSTEM_SDK sidecar session without user input is skipped");

            // 4. Wakeup interrupted by a 2nd user input must clear LastWakeupStep so the normal reply is NOT reported as ScheduledUpdate.
            var interruptPath = Path.Combine(dir, "interrupt.jsonl");
            File.WriteAllLines(interruptPath, new[]
            {
                StepLine(1, "USER_EXPLICIT", "USER_INPUT", "DONE", T0, content: "first prompt"),
                StepLine(2, "MODEL", "GENERIC", "RUNNING", T0.AddSeconds(2),
                    content: $"Tool is running as a background task with task id: {taskId}\nTask Description: Cron: */5 * * * *"),
                StepLine(3, "SYSTEM", "SYSTEM_MESSAGE", "DONE", T0.AddSeconds(10),
                    content: $"[Message] timestamp={Iso(T0.AddSeconds(10))} sender={taskId} priority=MESSAGE_PRIORITY_HIGH content=tick"),
                // Wakeup fails/aborts before replying, and user sends a 2nd prompt.
                StepLine(4, "MODEL", "PLANNER_RESPONSE", "ERROR", T0.AddSeconds(12), content: ""),
                StepLine(5, "USER_EXPLICIT", "USER_INPUT", "DONE", T0.AddSeconds(20), content: "never mind, answer this"),
                StepLine(6, "MODEL", "PLANNER_RESPONSE", "DONE", T0.AddSeconds(25), content: "Normal user reply."),
            });
            var interruptSnap = AntigravityScheduleTracker.Observe(ConvId, interruptPath, T0.AddSeconds(30));
            Expect(interruptSnap.WakeupReplyKey is null,
                $"user input after interrupted wakeup must clear LastWakeupStep (got '{interruptSnap.WakeupReplyKey}')");

            // 5. Quoted sender= inside content= body must NOT spoof a wakeup, and >4MB line is stream-skipped safely.
            var envelopePath = Path.Combine(dir, "envelope.jsonl");
            var bigPayload = new string('x', 4 * 1024 * 1024 + 8192);
            File.WriteAllLines(envelopePath, new[]
            {
                StepLine(1, "USER_EXPLICIT", "USER_INPUT", "DONE", T0, content: "hello"),
                StepLine(2, "SYSTEM", "SYSTEM_MESSAGE", "DONE", T0.AddSeconds(5),
                    content: $"[Message] timestamp={Iso(T0.AddSeconds(5))} sender=system priority=MESSAGE_PRIORITY_HIGH content=log snippet: sender={ConvId}/task-77"),
                StepLine(3, "MODEL", "PLANNER_RESPONSE", "DONE", T0.AddSeconds(6), content: "Not a wakeup reply."),
                StepLine(4, "MODEL", "GENERIC", "DONE", T0.AddSeconds(7), content: bigPayload),
                StepLine(5, "SYSTEM", "SYSTEM_MESSAGE", "DONE", T0.AddSeconds(10),
                    content: $"[Message] timestamp={Iso(T0.AddSeconds(10))} sender={ConvId}/task-88 priority=MESSAGE_PRIORITY_HIGH content=real wakeup"),
                StepLine(6, "MODEL", "PLANNER_RESPONSE", "DONE", T0.AddSeconds(12), content: "Real wakeup reply after >4MB line."),
            });
            var envSnap = AntigravityScheduleTracker.Observe(ConvId, envelopePath, T0.AddSeconds(15));
            Expect(envSnap.WakeupReplyKey == $"ag-wakeup:{ConvId}:5:6",
                $"quoted sender= ignored and real wakeup after >4MB line tracked (got '{envSnap.WakeupReplyKey}')");
        });
    }

    private static void TestDetectorWakeupEdgeAndDedup()
    {
        var detector = new SessionEventDetector((_, _, _) => null, () => Array.Empty<SkippedTask>());

        ScannedSession MakeSession(ActivityState status, string? replyKey, DateTime? replyAtUtc, bool isBg = false, string? turnKey = "ag:10") =>
            new(TriggerTool.Antigravity, ConvId, "/work", "Nightly monitor", T0, status, "/t/full.jsonl", turnKey, SessionLaunchTarget.Cli)
            {
                HasScheduledWaiting = status == ActivityState.Idle,
                ScheduledTaskCount = 1,
                ScheduledReplyKey = replyKey,
                ScheduledReplyAtUtc = replyAtUtc,
                ScheduledReplyIsBackground = isBg,
                Model = "gemini-3-pro",
            };

        // 1. Prime scan silently learns existing key without speaking.
        var prime = detector.Observe(new[] { MakeSession(ActivityState.Idle, $"ag-wakeup:{ConvId}:2:3", T0.AddSeconds(-10).UtcDateTime) }, T0);
        Expect(prime.Fresh.Count == 0, "first scan primes silently with 0 fresh events");

        // 2. Repeated poll with same key stays silent.
        var same = detector.Observe(new[] { MakeSession(ActivityState.Idle, $"ag-wakeup:{ConvId}:2:3", T0.AddSeconds(-10).UtcDateTime) }, T0.AddSeconds(6));
        Expect(same.Fresh.Count == 0, "unchanged ScheduledReplyKey emits 0 events");

        // 3. New wakeup reply edge (even when turn also reads NeedsYou) emits strictly 1 ScheduledUpdate and suppresses duplicate Done.
        var replyAt = T0.AddSeconds(20);
        var updatedSession = MakeSession(ActivityState.NeedsYou, $"ag-wakeup:{ConvId}:5:6", replyAt.UtcDateTime, isBg: false, turnKey: "ag:6") with
        {
            Modified = replyAt,
            TurnEnded = true,
        };
        var fired = detector.Observe(new[] { updatedSession }, replyAt.AddSeconds(3));
        Expect(fired.Fresh.Count == 1, $"wakeup reply emits strictly 1 event (got {fired.Fresh.Count})");
        Expect(fired.Fresh[0].Kind == SessionEventKind.ScheduledUpdate, "event kind is ScheduledUpdate");
        Expect(fired.Fresh[0].Key == $"ag-wakeup:{ConvId}:5:6", "event key carries wakeup reply key");
        Expect(!fired.Fresh[0].IsBackgroundTask, "scheduled wakeup sets IsBackgroundTask=false");

        // 4. Subsequent poll with same key + mtime jitter still emits 0 events.
        var jitter = detector.Observe(new[] { updatedSession with { Modified = replyAt.AddSeconds(5) } }, replyAt.AddSeconds(9));
        Expect(jitter.Fresh.Count == 0, "subsequent poll with mtime jitter never repeats ScheduledUpdate or suppressed Done");

        // 4b. Cross-poll race: Poll A sees Working + new ScheduledReplyKey (fires ScheduledUpdate),
        // Poll B sees NeedsYou + TurnKey "ag:12" with same ScheduledReplyKey "ag-wakeup:<id>:11:12" -> delayed Done suppressed;
        // Poll C sees a later normal user turn "ag:14" -> Done fires normally.
        var crossDetector = new SessionEventDetector((_, _, _) => null, () => Array.Empty<SkippedTask>());
        crossDetector.Observe(new[] { MakeSession(ActivityState.Working, null, null, turnKey: "ag:10") }, T0);
        var crossReplyAt = T0.AddSeconds(20);
        var pollA = crossDetector.Observe(new[]
        {
            MakeSession(ActivityState.Working, $"ag-wakeup:{ConvId}:11:12", crossReplyAt.UtcDateTime, turnKey: "ag:11") with { Modified = crossReplyAt },
        }, crossReplyAt.AddSeconds(1));
        Expect(pollA.Fresh.Count == 1 && pollA.Fresh[0].Kind == SessionEventKind.ScheduledUpdate, "poll A emits ScheduledUpdate");
        var pollB = crossDetector.Observe(new[]
        {
            MakeSession(ActivityState.NeedsYou, $"ag-wakeup:{ConvId}:11:12", crossReplyAt.UtcDateTime, turnKey: "ag:12") with { Modified = crossReplyAt, TurnEnded = true },
        }, crossReplyAt.AddSeconds(3));
        Expect(pollB.Fresh.Count == 0, $"poll B must suppress delayed Done for same wakeup reply step (got {pollB.Fresh.Count})");
        var pollC = crossDetector.Observe(new[]
        {
            MakeSession(ActivityState.NeedsYou, $"ag-wakeup:{ConvId}:11:12", crossReplyAt.UtcDateTime, turnKey: "ag:14") with { Modified = crossReplyAt.AddSeconds(10), TurnEnded = true },
        }, crossReplyAt.AddSeconds(12));
        Expect(pollC.Fresh.Count == 1 && pollC.Fresh[0].Kind == SessionEventKind.Done, "subsequent normal user turn still emits Done");

        // 5. Stale wakeup reply (>5m old) does not fire.
        var stale = detector.Observe(new[]
        {
            MakeSession(ActivityState.Idle, $"ag-wakeup:{ConvId}:9:10", T0.AddMinutes(-10).UtcDateTime),
        }, T0.AddSeconds(30));
        Expect(stale.Fresh.Count == 0, "wakeup reply older than 5 minutes does not fire");

        // 6. Bilingual BotLines for Scheduled vs BackgroundTask.
        var prevLang = L10n.Current;
        try
        {
            var bgEvt = new SessionEvent(TriggerTool.Antigravity, ConvId, "Build", SessionEventKind.ScheduledUpdate, "k-bg", T0)
            {
                IsBackgroundTask = true,
            };
            L10n.Current = L10n.Language.English;
            Expect(BotLines.For(fired.Fresh[0], new Random(1)) == "Scheduled check reported back", "EN scheduled bubble line");
            Expect(BotLines.For(bgEvt, new Random(1)) == "Background task reported back", "EN background bubble line");
            L10n.Current = L10n.Language.SimplifiedChinese;
            Expect(BotLines.For(fired.Fresh[0], new Random(1)) == "定时任务刚发来新汇报", "ZH scheduled bubble line");
            Expect(BotLines.For(bgEvt, new Random(1)) == "后台任务刚发来新汇报", "ZH background bubble line");
        }
        finally
        {
            L10n.Current = prevLang;
        }
    }

    private static void TestScannerStatusRowsAndHostClose()
    {
        var prevRoot = IslandPaths.RootOverride;
        var prevRunning = SessionScanner.AntigravityProgramRunning;
        var prevLang = L10n.Current;
        var tempRoot = Path.Combine(Path.GetTempPath(), "limen-n05-scan-" + Guid.NewGuid().ToString("N"));
        try
        {
            IslandPaths.RootOverride = tempRoot;
            SessionScanner.ClearTurnCache();
            bool? hostRunning = true;
            SessionScanner.AntigravityProgramRunning = _ => hostRunning;

            var agyRoot = Path.Combine(IslandPaths.Home, ".gemini", "antigravity");
            var transcript = Path.Combine(agyRoot, "brain", ConvId, ".system_generated", "logs", "transcript_full.jsonl");
            Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);

            var taskId = $"{ConvId}/task-1";
            var oldBase = T0.AddHours(-2);
            var replyAt = T0.AddMinutes(-2);
            File.WriteAllLines(transcript, new[]
            {
                StepLine(1, "USER_EXPLICIT", "USER_INPUT", "DONE", oldBase, content: "<USER_REQUEST>\nWatch deployments\n</USER_REQUEST>"),
                StepLine(2, "MODEL", "PLANNER_RESPONSE", "DONE", oldBase.AddSeconds(2), toolCalls: ScheduleCall(cron: "*/5 * * * *"), model: "gemini-3-pro"),
                StepLine(3, "MODEL", "GENERIC", "RUNNING", oldBase.AddSeconds(3),
                    content: $"Tool is running as a background task with task id: {taskId}\nTask Description: Cron: */5 * * * *"),
                StepLine(4, "SYSTEM", "SYSTEM_MESSAGE", "DONE", replyAt.AddSeconds(-5),
                    content: $"[Message] timestamp={Iso(replyAt.AddSeconds(-5))} sender={taskId} priority=MESSAGE_PRIORITY_HIGH content=check"),
                StepLine(5, "MODEL", "PLANNER_RESPONSE", "DONE", replyAt, content: "Still healthy.", model: "gemini-3-pro"),
                // Subsequent tool step older than attention window forces Status = Idle while Cron stays active.
                StepLine(6, "SYSTEM", "CHECKPOINT", "DONE", replyAt.AddSeconds(1)),
            });

            var scanned = SessionScanner.ScanAntigravity(T0, new Dictionary<string, DateTimeOffset>());
            Expect(scanned.Count == 1, $"expected 1 antigravity session (got {scanned.Count})");
            var session = scanned[0];
            Expect(session.Status == ActivityState.Idle, $"checkpoint session reads Idle (got {session.Status})");
            Expect(session.HasScheduledWaiting && session.ScheduledTaskCount == 1, "active Cron marks HasScheduledWaiting while host runs");
            Expect(session.ScheduledReplyKey == $"ag-wakeup:{ConvId}:4:5", "ScanAntigravity propagates ScheduledReplyKey");

            // StatusTaskRows keeps ScheduledWaiting row visible with relative report age (EN & ZH).
            L10n.Current = L10n.Language.English;
            var enRows = StatusTaskRows.Build(scanned, new Dictionary<string, PhaseReading>(), T0, pixel: false, targetCharacter: DisplayProvider.Antigravity);
            Expect(enRows.Count == 1, $"ScheduledWaiting session renders 1 HoverCard row (got {enRows.Count})");
            Expect(enRows[0].Activity == "Scheduled", $"EN activity is Scheduled (got '{enRows[0].Activity}')");
            Expect(enRows[0].Object == "2m ago", $"EN object shows relative report age (got '{enRows[0].Object}')");

            L10n.Current = L10n.Language.SimplifiedChinese;
            var zhRows = StatusTaskRows.Build(scanned, new Dictionary<string, PhaseReading>(), T0, pixel: false, targetCharacter: DisplayProvider.Antigravity);
            Expect(zhRows.Count == 1 && zhRows[0].Activity == "定时等待中" && zhRows[0].Object == "2 分钟前汇报",
                $"ZH scheduled row mismatch: activity='{zhRows[0].Activity}', object='{zhRows[0].Object}'");

            // 15m~20m IdleFallback window (Status == NeedsYou, ended == true, HasScheduledWaiting == false, ScheduledTaskCount == 1):
            // must NOT attach Metrics so "16m ago" Object is preserved.
            L10n.Current = L10n.Language.English;
            var agedNeedsYou = session with
            {
                Status = ActivityState.NeedsYou,
                Modified = T0.AddMinutes(-16),
                HasScheduledWaiting = false,
                ScheduledTaskCount = 1,
                ScheduledReplyAtUtc = T0.AddMinutes(-16).UtcDateTime,
            };
            var metricsMap = new Dictionary<string, SessionMetrics>(StringComparer.Ordinal)
            {
                [agedNeedsYou.Id] = new SessionMetrics(CachePercent: 90, Speed: 42.0, Requests: 4, LastOutputAt: T0.AddSeconds(-2), SpeedAveraged: true),
            };
            var fallbackRows = StatusTaskRows.Build(new[] { agedNeedsYou }, new Dictionary<string, PhaseReading>(), T0, pixel: false, metrics: metricsMap, targetCharacter: DisplayProvider.Antigravity);
            Expect(fallbackRows.Count == 1 && fallbackRows[0].Metrics is null && fallbackRows[0].Object == "16m ago",
                $"15-20m fallback scheduled row must suppress Metrics and keep report age (metrics={fallbackRows[0].Metrics is not null}, obj='{fallbackRows[0].Object}')");

            // When host process closes, ScanAntigravity clears HasScheduledWaiting & ScheduledTaskCount -> 0 ghost rows.
            hostRunning = false;
            var closedScan = SessionScanner.ScanAntigravity(T0, new Dictionary<string, DateTimeOffset>());
            Expect(closedScan.Count == 1 && !closedScan[0].HasScheduledWaiting && closedScan[0].ScheduledTaskCount == 0,
                "closed host clears HasScheduledWaiting and ScheduledTaskCount");
            var closedRows = StatusTaskRows.Build(closedScan, new Dictionary<string, PhaseReading>(), T0, pixel: false, targetCharacter: DisplayProvider.Antigravity);
            Expect(closedRows.Count == 0, "closed host produces 0 ghost scheduled rows");

            // ActivityMonitor.Settle also clears scheduled waiting if host process is gone.
            var settled = ActivityMonitor.Settle(new List<ScannedSession> { session }, new HashSet<TriggerTool> { TriggerTool.Antigravity }, offline: false);
            Expect(!settled[0].HasScheduledWaiting && settled[0].ScheduledTaskCount == 0,
                "ActivityMonitor.Settle clears scheduled waiting when host process is gone");
        }
        finally
        {
            L10n.Current = prevLang;
            SessionScanner.AntigravityProgramRunning = prevRunning;
            IslandPaths.RootOverride = prevRoot;
            SessionScanner.ClearTurnCache();
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestBridgeFrameAndCardContract()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "limen-n05-bridge-" + Guid.NewGuid().ToString("N"));
        var tempRoot = Path.Combine(tempDir, "world");
        var tempCache = Path.Combine(tempDir, "cache");
        var tempSettings = Path.Combine(tempDir, "settings.json");

        var prevRoot = IslandPaths.RootOverride;
        var prevCache = IslandPaths.CacheDirOverride;
        var prevPrefs = Preferences.FileOverride;
        var prevLang = L10n.Current;

        try
        {
            Directory.CreateDirectory(tempRoot);
            IslandPaths.RootOverride = tempRoot;
            IslandPaths.CacheDirOverride = tempCache;
            Preferences.FileOverride = tempSettings;
            L10n.Current = L10n.Language.English;
            Preferences.Forget();
            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
            ProviderVisibilityStore.Shared.RedetectGuests();
            AppModel.ResetForTests();

            var agyDir = Path.Combine(IslandPaths.Home, ".gemini", "antigravity");
            Directory.CreateDirectory(agyDir);
            ProviderVisibilityStore.Shared.RedetectGuests();
            DrawerStore.Shared.Theme = CharacterTheme.Classic;
            DrawerStore.Shared.SpeechBubbles = true;

            var replyAt = T0.AddMinutes(-2);
            var scheduledSession = new ScannedSession(
                TriggerTool.Antigravity,
                ConvId,
                "/work",
                "Cron watch",
                replyAt,
                ActivityState.Idle,
                null,
                null,
                SessionLaunchTarget.Cli)
            {
                Model = "gemini-3-pro",
                HasScheduledWaiting = true,
                ScheduledTaskCount = 1,
                ScheduledReplyKey = $"ag-wakeup:{ConvId}:4:5",
                ScheduledReplyAtUtc = replyAt.UtcDateTime,
            };

            AppModel.ClockOverride = () => T0;
            AppModel.HasScannedOverride = () => true;
            AppModel.PresenceOverride = () => new Dictionary<TriggerTool, AgentPresence>
            {
                [TriggerTool.Antigravity] = AgentPresence.Open,
            };
            AppModel.SessionsOverride = () => new[] { scheduledSession };
            AppModel.WaitingOverride = () => Array.Empty<SessionEvent>();

            var evt = new SessionEvent(
                TriggerTool.Antigravity,
                ConvId,
                "Cron watch",
                SessionEventKind.ScheduledUpdate,
                $"ag-wakeup:{ConvId}:4:5",
                T0.AddSeconds(-3))
            {
                Model = "gemini-3-pro",
                IsBackgroundTask = false,
            };
            AppModel.EnqueueEventsForTests(new[] { evt, evt });

            // 1. Frame outputs 1 ScheduledUpdate speech on Gemini (antigravity slot) with linger >= 6.5 and cue="done".
            using var frameDoc = JsonDocument.Parse(BridgeApi.Handle("""{"method":"frame","now":12.0,"shown":true,"cardOpen":false}"""));
            var bots = frameDoc.RootElement.GetProperty("bots").EnumerateArray().ToList();
            var gemini = bots.Single(b => b.GetProperty("id").GetString() == "antigravity");
            Expect(gemini.TryGetProperty("speech", out var speech), "Gemini emits ScheduledUpdate speech bubble in frame");
            Expect(speech.GetProperty("line").GetString() == "Scheduled check reported back",
                $"unexpected speech line: '{speech.GetProperty("line").GetString()}'");
            Expect(speech.GetProperty("kind").GetString() == "waiting", "ScheduledUpdate pop kind is waiting");
            Expect(speech.GetProperty("linger").GetDouble() >= 6.5, $"linger must be >= 6.5s (got {speech.GetProperty("linger").GetDouble()})");
            Expect(speech.GetProperty("cue").GetString() == "done", "Classic cue is gentle 'done'");

            // Second frame with same event key does not speak again.
            AppModel.EnqueueEventsForTests(new[] { evt });
            using var frame2Doc = JsonDocument.Parse(BridgeApi.Handle("""{"method":"frame","now":20.0,"shown":true,"cardOpen":false,"dismissed":["antigravity"]}"""));
            var gemini2 = frame2Doc.RootElement.GetProperty("bots").EnumerateArray().Single(b => b.GetProperty("id").GetString() == "antigravity");
            Expect(!gemini2.TryGetProperty("speech", out JsonElement _), "SpeechRoutingGuard blocks duplicate ScheduledUpdate speech");

            // 2. Respects SpeechBubbles = false.
            DrawerStore.Shared.SpeechBubbles = false;
            var evt2 = evt with { Key = $"ag-wakeup:{ConvId}:7:8" };
            AppModel.EnqueueEventsForTests(new[] { evt2 });
            using var mutedDoc = JsonDocument.Parse(BridgeApi.Handle("""{"method":"frame","now":25.0,"shown":true,"cardOpen":false}"""));
            var mutedGemini = mutedDoc.RootElement.GetProperty("bots").EnumerateArray().Single(b => b.GetProperty("id").GetString() == "antigravity");
            Expect(!mutedGemini.TryGetProperty("speech", out JsonElement _), "SpeechBubbles=false suppresses ScheduledUpdate speech");

            // 3. Card outputs the scheduled-waiting task row cleanly.
            using var cardDoc = JsonDocument.Parse(BridgeApi.Handle("""{"method":"card","id":"antigravity"}"""));
            var geminiCard = cardDoc.RootElement.GetProperty("cards")[0];
            var rows = geminiCard.GetProperty("taskRows").EnumerateArray().ToList();
            Expect(rows.Count == 1, $"expected 1 scheduled taskRow in card (got {rows.Count})");
            Expect(rows[0].GetProperty("kind").GetString() == "task", "row kind is task");
            Expect(rows[0].GetProperty("state").GetString() == "running", "row state is running");
            Expect(rows[0].GetProperty("activity").GetString() == "Scheduled", "row activity is Scheduled");
            Expect(rows[0].GetProperty("object").GetString() == "2m ago", "row object carries relative report age");
        }
        finally
        {
            AppModel.ResetForTests();
            L10n.Current = prevLang;
            IslandPaths.RootOverride = prevRoot;
            IslandPaths.CacheDirOverride = prevCache;
            Preferences.FileOverride = prevPrefs;
            Preferences.Forget();
            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
            ProviderVisibilityStore.Shared.RedetectGuests();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
