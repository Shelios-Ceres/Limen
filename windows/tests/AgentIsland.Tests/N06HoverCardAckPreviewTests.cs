using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentIsland.Bridge;
using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.Usage;
using ZstdSharp;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// Limen n06 离线单测套件：覆盖 WaitingAckStore 原子持久化/256上限/14d TTL/隔离保护、
/// ActivityMonitor 无损投影与宠物状态联动、ReplyPreviewRedactor 全量脱敏/清洗/截断/50ms fail-closed、
/// ReplyPreviewStore 七宿主有界尾读/冷文件 0 I/O/隐私开关 0 I/O，以及 macos/bridge 契约。
/// 全程隔离在临时目录内，绝不触碰真实 settings.json、ack-watermarks.v1.json 或外部 CLI。
public static class N06HoverCardAckPreviewTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    public static void RunAll()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("WaitingAckStore atomic write, reload, corrupt degradation, 256 cap, 14d TTL and Preferences isolation", TestWaitingAckStore),
            ("ActivityMonitor projection hides acked NeedsYou/Scheduled/Mail/Prompt, preserves Working/Error, and resets on new turn", TestActivityMonitorProjection),
            ("ReplyPreviewRedactor masks all secret patterns, preserves file paths, cleans Markdown, truncates <=280 and fails closed", TestReplyPreviewRedactor),
            ("ReplyPreviewStore extracts all 7 hosts with bounded tails, 0-IO cold cache reuse and 0-IO privacy toggle off", TestReplyPreviewStoreAllHostsAndZeroIo),
            ("macos/bridge ackWaiting, card canAck/ackKey/replyPreview, dwell bypass and showReplyPreview bidirectional contract", TestBridgeAckAndPreviewContract),
        };
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"PASS n06: {name}");
        }
        Console.WriteLine("N06HoverCardAckPreviewTests GREEN");
    }

    private static void RunIsolated(string prefix, Action<string> body)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        var tempRoot = Path.Combine(tempDir, "world");
        var tempCache = Path.Combine(tempDir, "cache");
        var tempSettings = Path.Combine(tempDir, "settings.json");

        var prevRoot = IslandPaths.RootOverride;
        var prevCache = IslandPaths.CacheDirOverride;
        var prevPrefs = Preferences.FileOverride;
        var prevAck = WaitingAckStore.FileOverride;
        var prevLang = L10n.Current;
        var prevRedactorHook = ReplyPreviewRedactor.TestBeforeRedactHook;

        try
        {
            Directory.CreateDirectory(tempRoot);
            IslandPaths.RootOverride = tempRoot;
            IslandPaths.CacheDirOverride = tempCache;
            Preferences.FileOverride = tempSettings;
            WaitingAckStore.FileOverride = null;
            Preferences.Forget();
            WaitingAckStore.Forget();
            ReplyPreviewStore.Shared.Clear();
            ReplyPreviewStore.ResetDiskReadCountForTests();
            L10n.Current = L10n.Language.English;
            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
            AppModel.ResetForTests();
            SettingsApi.ResetForTests();

            body(tempDir);
        }
        finally
        {
            ReplyPreviewRedactor.TestBeforeRedactHook = prevRedactorHook;
            ReplyPreviewStore.Shared.Clear();
            AppModel.ResetForTests();
            SettingsApi.ResetForTests();
            L10n.Current = prevLang;
            WaitingAckStore.FileOverride = prevAck;
            WaitingAckStore.Forget();
            Preferences.FileOverride = prevPrefs;
            Preferences.Forget();
            IslandPaths.RootOverride = prevRoot;
            IslandPaths.CacheDirOverride = prevCache;
            DrawerStore.Shared.ReloadVisibilityFromPreferencesForTests();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static void TestWaitingAckStore()
    {
        RunIsolated("limen-n06-ack-", dir =>
        {
            // 1. Isolation: when FileOverride is null and Preferences.FileOverride is set,
            //    WaitingAckStore colocates ack-watermarks.v1.json beside the temp settings.json.
            var resolved = WaitingAckStore.Shared.ResolveFilePath();
            var expectedColocated = Path.Combine(dir, "ack-watermarks.v1.json");
            Expect(string.Equals(resolved, expectedColocated, StringComparison.OrdinalIgnoreCase),
                $"expected colocated ack file '{expectedColocated}', got '{resolved}'");

            // 2. Atomic write & reload
            var now = T0;
            var storePath = Path.Combine(dir, "custom-ack.v1.json");
            var store = new WaitingAckStore(() => now, storePath);
            var changedCount = 0;
            store.Changed += () => changedCount++;

            Expect(store.Ack("claude|s1|turn:t1"), "Ack returns true for valid key");
            Expect(changedCount == 1, "Ack raises Changed");
            Expect(File.Exists(storePath), "ack file written atomically to disk");
            Expect(Directory.GetFiles(dir, "*.tmp-*").Length == 0, "no temp file left behind after atomic move");
            Expect(store.IsAcked("claude|s1|turn:t1"), "key reads as acked");
            Expect(store.IsAcked("  claude|s1|turn:t1  "), "IsAcked trims surrounding whitespace symmetrically with Ack");

            var reloaded = new WaitingAckStore(() => now, storePath);
            Expect(reloaded.IsAcked("claude|s1|turn:t1"), "reloaded store preserves acked watermark");

            // 3. Corrupted JSON gracefully degrades to empty without throwing
            var corruptPath = Path.Combine(dir, "corrupt-ack.v1.json");
            File.WriteAllText(corruptPath, "{ not valid json !!!");
            var corruptStore = new WaitingAckStore(() => now, corruptPath);
            Expect(!corruptStore.IsAcked("claude|s1|turn:t1"), "corrupt file degrades gracefully to empty");
            Expect(corruptStore.Ack("codex|s2|turn:t2"), "can still write fresh ack after corrupt load");
            Expect(corruptStore.IsAcked("codex|s2|turn:t2"), "fresh ack works after corrupt recovery");

            // 4. 256 cap evicts oldest by AckedAtUtc
            var capPath = Path.Combine(dir, "cap-ack.v1.json");
            var capClock = T0;
            var capStore = new WaitingAckStore(() => capClock, capPath);
            for (var i = 0; i < 270; i++)
            {
                capClock = T0.AddSeconds(i);
                capStore.Ack($"claude|s{i}|turn:t{i}");
            }
            Expect(capStore.CountForTests() == WaitingAckStore.MaxEntries,
                $"store caps at 256 entries, got {capStore.CountForTests()}");
            Expect(!capStore.IsAcked("claude|s0|turn:t0"), "oldest entry #0 evicted");
            Expect(!capStore.IsAcked("claude|s13|turn:t13"), "oldest entry #13 evicted");
            Expect(capStore.IsAcked("claude|s14|turn:t14"), "entry #14 retained");
            Expect(capStore.IsAcked("claude|s269|turn:t269"), "newest entry #269 retained");

            // 5. 14d TTL pruning
            var ttlPath = Path.Combine(dir, "ttl-ack.v1.json");
            var ttlClock = T0;
            var ttlStore = new WaitingAckStore(() => ttlClock, ttlPath);
            ttlStore.Ack("antigravity|c1|turn:ag:10");
            ttlClock = T0.AddDays(13).AddHours(23);
            Expect(ttlStore.IsAcked("antigravity|c1|turn:ag:10"), "entry within 14d TTL stays valid");
            ttlClock = T0.AddDays(14).AddMinutes(1);
            Expect(!ttlStore.IsAcked("antigravity|c1|turn:ag:10"), "entry older than 14d expires");

            var ttlReloaded = new WaitingAckStore(() => ttlClock, ttlPath);
            Expect(!ttlReloaded.IsAcked("antigravity|c1|turn:ag:10"), "expired entry pruned on reload");

            // 6. ComputeWatermark exclusions
            var failed = new ScannedSession(TriggerTool.Claude, "e1", "", "Err", T0, ActivityState.NeedsYou, null, "t-err", SessionLaunchTarget.Cli)
            {
                TurnFailed = true,
            };
            var working = new ScannedSession(TriggerTool.Claude, "w1", "", "Work", T0, ActivityState.Working, null, "t-work", SessionLaunchTarget.Cli);
            var netErr = new ScannedSession(TriggerTool.Claude, "n1", "", "Net", T0, ActivityState.NetworkTrouble, null, "t-net", SessionLaunchTarget.Cli);
            Expect(WaitingAckStore.ComputeWatermark(failed) is null, "TurnFailed cannot be acked");
            Expect(WaitingAckStore.ComputeWatermark(working) is null, "plain Working cannot be acked");
            Expect(WaitingAckStore.ComputeWatermark(netErr) is null, "NetworkTrouble cannot be acked");
        });
    }

    private static void TestActivityMonitorProjection()
    {
        RunIsolated("limen-n06-monitor-", dir =>
        {
            var ackPath = Path.Combine(dir, "ack.v1.json");
            var ackStore = new WaitingAckStore(() => DateTimeOffset.UtcNow, ackPath);
            var now = DateTimeOffset.UtcNow;

            var sNeeds = new ScannedSession(TriggerTool.Claude, "c-done", "", "Finished turn", now,
                ActivityState.NeedsYou, null, "turn-1", SessionLaunchTarget.Cli);
            var sWork = new ScannedSession(TriggerTool.Claude, "c-work", "", "Active build", now,
                ActivityState.Working, null, "turn-w1", SessionLaunchTarget.Cli);
            var sFailed = new ScannedSession(TriggerTool.Codex, "x-err", "", "Failed turn", now,
                ActivityState.NeedsYou, null, "turn-e1", SessionLaunchTarget.Cli) { TurnFailed = true };
            var sSched = new ScannedSession(TriggerTool.Antigravity, "ag-sched", "", "Cron monitor", now,
                ActivityState.Idle, null, "ag:5", SessionLaunchTarget.Cli)
            {
                HasScheduledWaiting = true,
                ScheduledTaskCount = 1,
                ScheduledReplyKey = "ag-wakeup:ag-sched:3:5",
                ScheduledReplyAtUtc = now.AddMinutes(-1).UtcDateTime,
            };
            var sPrompt = new ScannedSession(TriggerTool.Kimi, "k-prompt", "", "Needs approval", now,
                ActivityState.Working, null, "k-turn-1", SessionLaunchTarget.Cli)
            {
                PendingPrompt = new PhaseReading(AgentPhase.Approving, "Bash", now),
            };
            var sMail = new ScannedSession(TriggerTool.Kimi, "k-mail", "", "Mailbox session", now,
                ActivityState.Idle, null, null, SessionLaunchTarget.Cli)
            {
                UnreadMail = new[] { new MailFile("msg-1.json", now) },
            };

            var scanned = new List<ScannedSession> { sNeeds, sWork, sFailed, sSched, sPrompt, sMail };
            var monitor = new ActivityMonitor(ackStore, subscribe: true)
            {
                MinScanGap = TimeSpan.Zero,
                Scanner = (_, _) => scanned.ToList(),
                GoneProcesses = () => new HashSet<TriggerTool>(),
                GoneDesktopApps = () => new HashSet<TriggerTool>(),
                ClassifyPhase = (_, _, _) => null,
            };

            var ackProjectedCount = 0;
            var waitingChangedCount = 0;
            monitor.AckProjected += () => ackProjectedCount++;
            monitor.WaitingChanged += () => waitingChangedCount++;

            monitor.Tick();
            monitor.LastScan!.GetAwaiter().GetResult();

            Expect(monitor.Waiting.Any(w => w.SessionId == "c-done" && w.Kind == SessionEventKind.Done), "NeedsYou starts in Waiting");
            Expect(monitor.Waiting.Any(w => w.SessionId == "k-prompt" && w.Kind == SessionEventKind.Approval), "PendingPrompt starts in Waiting");
            Expect(monitor.Waiting.Any(w => w.SessionId == "k-mail" && w.Kind == SessionEventKind.Mail), "UnreadMail starts in Waiting");

            // Check StatusTaskRows CanAck / AckKey flags before ack
            var claudeRows = StatusTaskRows.Build(
                monitor.Sessions.Where(s => s.Tool == TriggerTool.Claude),
                monitor.Phases, now, pixel: false);
            var doneRow = claudeRows.First(r => r.Id == "claude:c-done");
            var workRow = claudeRows.First(r => r.Id == "claude:c-work");
            Expect(doneRow.CanAck && doneRow.AckKey == "claude|c-done|turn:turn-1", "NeedsYou row exposes CanAck and AckKey");
            Expect(!workRow.CanAck && workRow.AckKey is null, "plain Working row is NOT ackable");

            var codexRows = StatusTaskRows.Build(
                monitor.Sessions.Where(s => s.Tool == TriggerTool.Codex),
                monitor.Phases, now, pixel: false);
            var errRow = codexRows.First(r => r.Id == "codex:x-err");
            Expect(errRow.State == StatusTaskState.Error && !errRow.CanAck, "Error row is NOT ackable");

            var agyRows = StatusTaskRows.Build(
                monitor.Sessions.Where(s => s.Tool == TriggerTool.Antigravity),
                monitor.Phases, now, pixel: false);
            var schedRow = agyRows.First(r => r.Id == "antigravity:ag-sched");
            Expect(schedRow.CanAck && schedRow.AckKey == "antigravity|ag-sched|sched:ag-wakeup:ag-sched:3:5",
                "ScheduledWaiting row exposes CanAck and sched AckKey");

            // Ack NeedsYou -> disappears from Waiting & StatusTaskRows while Working remains untouched!
            ackStore.Ack(doneRow.AckKey);
            Expect(ackProjectedCount >= 1, "AckProjected fired immediately");
            Expect(waitingChangedCount >= 1, "WaitingChanged fired immediately");
            Expect(!monitor.Waiting.Any(w => w.SessionId == "c-done"), "acked NeedsYou removed from Waiting");
            Expect(monitor.Sessions.First(s => s.SessionId == "c-done").Status == ActivityState.Idle, "acked NeedsYou projected to Idle");
            Expect(monitor.Sessions.First(s => s.SessionId == "c-work").Status == ActivityState.Working, "Working sibling unaffected by ack");
            var afterClaudeRows = StatusTaskRows.Build(
                monitor.Sessions.Where(s => s.Tool == TriggerTool.Claude),
                monitor.Phases, now, pixel: false);
            Expect(StatusTaskRows.Tally(afterClaudeRows).Waiting == 0, "N need you decrements to 0 after ack");
            Expect(afterClaudeRows.Any(r => r.Id == "claude:c-work"), "Working row still shown");

            // Ack ScheduledWaiting -> clears HasScheduledWaiting and ScheduledTaskCount
            ackStore.Ack(schedRow.AckKey);
            var afterAgy = monitor.Sessions.First(s => s.SessionId == "ag-sched");
            Expect(!afterAgy.HasScheduledWaiting && afterAgy.ScheduledTaskCount == 0, "acked ScheduledWaiting cleared");
            var afterAgyRows = StatusTaskRows.Build(
                monitor.Sessions.Where(s => s.Tool == TriggerTool.Antigravity),
                monitor.Phases, now, pixel: false);
            Expect(afterAgyRows.Count == 0, "acked ScheduledWaiting row hidden from card");

            // Ack PendingPrompt -> clears prompt while keeping Kimi session Working
            var promptKey = WaitingAckStore.AckKeyFor(sPrompt);
            Expect(promptKey is not null, "PendingPrompt computes valid ackKey");
            ackStore.Ack(promptKey);
            var afterPrompt = monitor.Sessions.First(s => s.SessionId == "k-prompt");
            Expect(afterPrompt.Status == ActivityState.Working && afterPrompt.PendingPrompt is null,
                "acking PendingPrompt clears prompt without killing Working state");
            Expect(!monitor.Waiting.Any(w => w.SessionId == "k-prompt"), "acked PendingPrompt removed from Waiting");

            // Ack Mail -> clears UnreadMail
            var mailKey = WaitingAckStore.AckKeyFor(sMail);
            ackStore.Ack(mailKey);
            Expect(monitor.Sessions.First(s => s.SessionId == "k-mail").UnreadMail.Count == 0, "acked Mail cleared");
            Expect(!monitor.Waiting.Any(w => w.SessionId == "k-mail"), "acked Mail removed from Waiting");

            // Evaluate pet activity: acked Claude NeedsYou should NOT force Finished, and solo NeedsYou pet drops to Idle
            var soloRaw = new ScannedSession(TriggerTool.Grok, "g1", "", "Grok done", now,
                ActivityState.NeedsYou, null, "g-turn-1", SessionLaunchTarget.Cli);
            var beforeEval = RoutedActivity.EvaluateByModel(new[] { soloRaw }, now, false, (_, _, _) => null);
            Expect(beforeEval.Frame.ForCharacter(DisplayProvider.Grok).Phase == AgentPhase.Finished, "Grok pet starts Finished");
            ackStore.Ack(WaitingAckStore.AckKeyFor(soloRaw));
            var afterEval = RoutedActivity.EvaluateByModel(ackStore.ProjectAll(new[] { soloRaw }), now, false, (_, _, _) => null);
            Expect(afterEval.Frame.ForCharacter(DisplayProvider.Grok).Phase == AgentPhase.Idle, "Grok pet drops to Idle once acked");

            // New turn arrives -> watermark changes -> automatically un-acked!
            scanned[0] = sNeeds with { TurnKey = "turn-2", Modified = now.AddSeconds(5) };
            scanned[3] = sSched with { ScheduledReplyKey = "ag-wakeup:ag-sched:6:8" };
            monitor.Tick();
            monitor.LastScan!.GetAwaiter().GetResult();
            Expect(monitor.Sessions.First(s => s.SessionId == "c-done").Status == ActivityState.NeedsYou,
                "new TurnKey resurfaces NeedsYou automatically");
            Expect(monitor.Waiting.Any(w => w.SessionId == "c-done"), "new TurnKey re-enters Waiting");
            Expect(monitor.Sessions.First(s => s.SessionId == "ag-sched").HasScheduledWaiting,
                "new ScheduledReplyKey resurfaces ScheduledWaiting automatically");

            // Aged (>15m) NeedsYou + ScheduledWaiting and TurnFailed + UnreadMail fallback rows
            // MUST emit sched:/mail: AckKeys and disappear on a single Ack without touching TurnFailed!
            var agedTime = now - StatusTaskRows.EndedShownFor - TimeSpan.FromMinutes(2);
            var agedNeedsSched = new ScannedSession(TriggerTool.Antigravity, "ag-aged-sched", "", "Aged sched", agedTime,
                ActivityState.NeedsYou, null, "ag:old-turn", SessionLaunchTarget.Cli)
            {
                HasScheduledWaiting = true,
                ScheduledTaskCount = 1,
                ScheduledReplyKey = "ag-wakeup:aged:9",
                ScheduledReplyAtUtc = now.AddMinutes(-1).UtcDateTime,
            };
            var agedFailedMail = new ScannedSession(TriggerTool.Kimi, "k-aged-mail", "", "Aged fail mail", agedTime,
                ActivityState.NeedsYou, null, "k:old-fail", SessionLaunchTarget.Cli)
            {
                TurnFailed = true,
                UnreadMail = new[] { new MailFile("late.json", now) },
            };
            var agedSchedRows = StatusTaskRows.Build(new[] { agedNeedsSched }, new Dictionary<string, PhaseReading>(), now, pixel: false);
            Expect(agedSchedRows.Count == 1 && agedSchedRows[0].CanAck
                && agedSchedRows[0].AckKey == "antigravity|ag-aged-sched|sched:ag-wakeup:aged:9",
                $"aged NeedsYou+Scheduled fallback emits sched AckKey: {agedSchedRows.FirstOrDefault()?.AckKey}");
            ackStore.Ack(agedSchedRows[0].AckKey);
            var projectedAgedSched = ackStore.Project(agedNeedsSched);
            Expect(!projectedAgedSched.HasScheduledWaiting && projectedAgedSched.ScheduledTaskCount == 0,
                "single sched Ack clears HasScheduledWaiting even when raw Status is aged NeedsYou");
            Expect(StatusTaskRows.Build(new[] { projectedAgedSched }, new Dictionary<string, PhaseReading>(), now, pixel: false).Count == 0,
                "aged NeedsYou+Scheduled fallback row disappears after a single Ack");

            var agedMailRows = StatusTaskRows.Build(new[] { agedFailedMail }, new Dictionary<string, PhaseReading>(), now, pixel: false);
            Expect(agedMailRows.Count == 1 && agedMailRows[0].CanAck
                && agedMailRows[0].AckKey!.StartsWith("kimi|k-aged-mail|mail:", StringComparison.Ordinal),
                $"aged TurnFailed+Mail fallback emits mail AckKey: {agedMailRows.FirstOrDefault()?.AckKey}");
            ackStore.Ack(agedMailRows[0].AckKey);
            var projectedAgedMail = ackStore.Project(agedFailedMail);
            Expect(projectedAgedMail.UnreadMail.Count == 0 && projectedAgedMail.TurnFailed,
                "single mail Ack clears UnreadMail without mutating TurnFailed");
            Expect(StatusTaskRows.Build(new[] { projectedAgedMail }, new Dictionary<string, PhaseReading>(), now, pixel: false).Count == 0,
                "aged TurnFailed+Mail fallback row disappears after a single Ack");

            // ActivityMonitor.FilterEvents must drop ScheduledUpdate when HasScheduledWaiting was acked mid-scan
            var schedEvent = new SessionEvent(TriggerTool.Antigravity, "ag-aged-sched",
                "Aged sched", SessionEventKind.ScheduledUpdate, "sched-ev-1", agedTime);
            var keptEvents = ActivityMonitor.FilterEvents(new[] { agedNeedsSched }, new[] { projectedAgedSched }, new[] { schedEvent });
            Expect(keptEvents.Count == 0, "FilterEvents drops ScheduledUpdate once scheduled waiting is acked");

            // B4 regression: real TranscriptPath + AgentPhaseClassifier.Classify (AGY ask_question)
            // Acking prompt:... must immediately exit Asking on pet & card AND must NOT resurrect on Tick #2!
            var askTranscript = Path.Combine(dir, "ag-ask.jsonl");
            var askStamp = now.AddSeconds(-30);
            var askIso = askStamp.ToUniversalTime().ToString("O");
            File.WriteAllLines(askTranscript, new[]
            {
                $$"""{"step_index":1,"timestamp":"{{askIso}}","source":"USER_EXPLICIT","type":"USER_INPUT","status":"DONE","content":"Deploy it"}""",
                $$"""{"step_index":2,"timestamp":"{{askIso}}","source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{"name":"ask_question"}]}""",
            });
            var agAskRaw = new ScannedSession(TriggerTool.Antigravity, "ag-ask", "", "AGY question", now,
                ActivityState.Working, askTranscript, "ag:2", SessionLaunchTarget.Cli)
            {
                Model = "gemini-3-pro",
            };
            var askMonitor = new ActivityMonitor(ackStore, subscribe: true)
            {
                MinScanGap = TimeSpan.Zero,
                Scanner = (_, _) => new List<ScannedSession> { agAskRaw },
                GoneProcesses = () => new HashSet<TriggerTool>(),
                GoneDesktopApps = () => new HashSet<TriggerTool>(),
                ClassifyPhase = AgentPhaseClassifier.Classify,
            };

            askMonitor.Tick();
            askMonitor.LastScan!.GetAwaiter().GetResult();

            var askBeforeRows = StatusTaskRows.Build(askMonitor.Sessions, askMonitor.Phases, now, pixel: false);
            Expect(askBeforeRows.Count == 1 && askBeforeRows[0].State == StatusTaskState.NeedsYou
                && askBeforeRows[0].CanAck && askBeforeRows[0].AckKey is { Length: > 0 } askKey
                && askKey.StartsWith("antigravity|ag-ask|prompt:Asking:", StringComparison.Ordinal),
                $"AGY ask_question surfaces as ackable NeedsYou before ack: state={askBeforeRows.FirstOrDefault()?.State}, key={askBeforeRows.FirstOrDefault()?.AckKey}");
            Expect(askMonitor.Waiting.Any(w => w.SessionId == "ag-ask" && w.Kind == SessionEventKind.Question),
                "AGY ask_question enters Waiting");
            var petBeforeAsk = RoutedActivity.EvaluateByModel(askMonitor.Sessions, now, false, AgentPhaseClassifier.Classify);
            Expect(petBeforeAsk.Frame.ForCharacter(DisplayProvider.Antigravity).Phase == AgentPhase.Asking,
                $"AGY pet starts in Asking before ack (got {petBeforeAsk.Frame.ForCharacter(DisplayProvider.Antigravity).Phase})");

            // Ack the prompt watermark -> pet and card MUST drop to Working immediately!
            ackStore.Ack(askBeforeRows[0].AckKey);
            var petAfterAsk = RoutedActivity.EvaluateByModel(askMonitor.Sessions, now, false, AgentPhaseClassifier.Classify);
            Expect(petAfterAsk.Frame.ForCharacter(DisplayProvider.Antigravity).Phase == AgentPhase.Working,
                $"AGY pet exits Asking to Working immediately after ack (got {petAfterAsk.Frame.ForCharacter(DisplayProvider.Antigravity).Phase})");
            Expect(!askMonitor.Waiting.Any(w => w.SessionId == "ag-ask"), "AGY ask_question removed from Waiting after ack");
            var askAfterRows = StatusTaskRows.Build(askMonitor.Sessions, askMonitor.Phases, now, pixel: false);
            Expect(askAfterRows.Count == 1 && askAfterRows[0].State == StatusTaskState.Running && !askAfterRows[0].CanAck,
                $"AGY ask_question card row drops to Running after ack (got {askAfterRows.FirstOrDefault()?.State})");

            // Second Tick with the exact same transcript on disk MUST NOT resurrect Asking or lose checkbox!
            askMonitor.Tick();
            askMonitor.LastScan!.GetAwaiter().GetResult();
            var petTick2 = RoutedActivity.EvaluateByModel(askMonitor.Sessions, now, false, AgentPhaseClassifier.Classify);
            Expect(petTick2.Frame.ForCharacter(DisplayProvider.Antigravity).Phase == AgentPhase.Working,
                $"AGY pet stays Working on Tick #2 after ack (got {petTick2.Frame.ForCharacter(DisplayProvider.Antigravity).Phase})");
            Expect(!askMonitor.Waiting.Any(w => w.SessionId == "ag-ask"), "AGY ask_question does NOT re-enter Waiting on Tick #2");
            var askTick2Rows = StatusTaskRows.Build(askMonitor.Sessions, askMonitor.Phases, now, pixel: false);
            Expect(askTick2Rows.Count == 1 && askTick2Rows[0].State == StatusTaskState.Running && !askTick2Rows[0].CanAck,
                $"AGY ask_question does NOT resurrect as NeedsYou on Tick #2 (got {askTick2Rows.FirstOrDefault()?.State})");

            // Third Tick with a newer ask_question step -> new watermark automatically un-acks with CanAck=true!
            var askIso2 = now.AddSeconds(-5).ToUniversalTime().ToString("O");
            File.AppendAllLines(askTranscript, new[]
            {
                $$"""{"step_index":3,"timestamp":"{{askIso2}}","source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{"name":"ask_question"}]}""",
            });
            agAskRaw = agAskRaw with { TurnKey = "ag:3", Modified = now.AddSeconds(1) };
            askMonitor.Tick();
            askMonitor.LastScan!.GetAwaiter().GetResult();
            var askTick3Rows = StatusTaskRows.Build(askMonitor.Sessions, askMonitor.Phases, now, pixel: false);
            Expect(askTick3Rows.Count == 1 && askTick3Rows[0].State == StatusTaskState.NeedsYou && askTick3Rows[0].CanAck,
                $"newer ask_question resurfaces as ackable NeedsYou with checkbox (got {askTick3Rows.FirstOrDefault()?.State}, canAck={askTick3Rows.FirstOrDefault()?.CanAck})");
        });
    }

    private static void TestReplyPreviewRedactor()
    {
        // 1. Private key block (PEM & PGP)
        var pem = "Done.\n-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEAtoken12345\n-----END RSA PRIVATE KEY-----\nAll good.";
        var cleanPem = ReplyPreviewRedactor.Redact(pem);
        Expect(!cleanPem.Contains("MIIEow", StringComparison.Ordinal) && cleanPem.Contains("[redacted]", StringComparison.Ordinal),
            $"private key block redacted: {cleanPem}");

        var pgp = "Key:\n-----BEGIN PGP PRIVATE KEY BLOCK-----\nlQOYBFtestPGPpayload9999\n-----END PGP PRIVATE KEY BLOCK-----\nEnd.";
        var cleanPgp = ReplyPreviewRedactor.Redact(pgp);
        Expect(!cleanPgp.Contains("lQOYBF", StringComparison.Ordinal) && cleanPgp.Contains("[redacted]", StringComparison.Ordinal),
            $"PGP private key block redacted: {cleanPgp}");

        // 2. URL query secrets (including inside Markdown link)
        var mdUrl = "See [report](https://example.com/run?token=tok_secret99&api_key=key_secret88&code=abc999) and https://api.example.com?access_token=xyz123&sig=deadbeef&password=pw123";
        var cleanUrl = ReplyPreviewRedactor.Redact(mdUrl);
        Expect(!cleanUrl.Contains("tok_secret99", StringComparison.Ordinal)
            && !cleanUrl.Contains("key_secret88", StringComparison.Ordinal)
            && !cleanUrl.Contains("abc999", StringComparison.Ordinal)
            && !cleanUrl.Contains("xyz123", StringComparison.Ordinal)
            && !cleanUrl.Contains("deadbeef", StringComparison.Ordinal)
            && !cleanUrl.Contains("pw123", StringComparison.Ordinal),
            $"URL query secrets redacted: {cleanUrl}");
        Expect(cleanUrl.Contains("See report", StringComparison.Ordinal), $"Markdown link collapsed to label: {cleanUrl}");

        // 3. Auth headers vs normal prose
        var headers = "Authorization: Bearer super_secret_bearer_999 Basic dXNlcjpwYXNz Token tok_12345678";
        var cleanHeaders = ReplyPreviewRedactor.Redact(headers);
        Expect(!cleanHeaders.Contains("super_secret_bearer_999", StringComparison.Ordinal)
            && !cleanHeaders.Contains("dXNlcjpwYXNz", StringComparison.Ordinal)
            && !cleanHeaders.Contains("tok_12345678", StringComparison.Ordinal),
            $"auth headers redacted: {cleanHeaders}");

        var prose = "Token counting is fast and Basic usage works cleanly.";
        var cleanProse = ReplyPreviewRedactor.Redact(prose);
        Expect(cleanProse == prose, $"normal prose preserved: {cleanProse}");

        // 4. JWT with - and _
        var jwt = "Issued eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ1c2VyXzEyMyJ9.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw-c done.";
        var cleanJwt = ReplyPreviewRedactor.Redact(jwt);
        Expect(!cleanJwt.Contains("eyJ", StringComparison.Ordinal) && cleanJwt.Contains("[redacted]", StringComparison.Ordinal),
            $"JWT redacted: {cleanJwt}");

        // 5. All well-known key prefixes
        var prefixes = new[]
        {
            "sk-ant-test0000000001", "sk-proj-test0000000002", "sk-live-test0000000003", "sk-test0000000004",
            "pk_live_test0000000005", "rk_live_test0000000006", "AIzaSyTest00000000007", "xai-test0000000008",
            "ghp_test0000000009", "gho_test0000000010", "ghu_test0000000011", "ghs_test0000000012",
            "ghr_test0000000013", "github_pat_test00000014", "glpat-test0000000015", "xoxb-test0000000016",
            "AKIAIOSFODNN7EXAMPLE", "hf_test0000000018", "npm_test0000000019", "ARK_test0000000020",
        };
        foreach (var secret in prefixes)
        {
            var r = ReplyPreviewRedactor.Redact($"Key is {secret} ok");
            Expect(!r.Contains(secret, StringComparison.Ordinal) && r.Contains("[redacted]", StringComparison.Ordinal),
                $"prefix secret redacted ({secret}): {r}");
        }

        // 6. Env var KEY=VALUE
        var envText = "Set OPENAI_API_KEY=demo_value_12345 and DB_PASSWORD=\"myPass9876\" and CUSTOM_KEY=abcd1234";
        var cleanEnv = ReplyPreviewRedactor.Redact(envText);
        Expect(!cleanEnv.Contains("demo_value_12345", StringComparison.Ordinal)
            && !cleanEnv.Contains("myPass9876", StringComparison.Ordinal)
            && !cleanEnv.Contains("abcd1234", StringComparison.Ordinal),
            $"env secrets redacted: {cleanEnv}");

        // 7. Email -> <email>
        var cleanMail = ReplyPreviewRedactor.Redact("Contact alice.smith@example.com for details.");
        Expect(cleanMail == "Contact <email> for details.", $"email redacted: {cleanMail}");

        // 8. 40+ high-entropy token redacted, normal file paths preserved, 24+ '=' Base64 redacted,
        //    unpadded Base64 with slashes (AWS secret style) redacted, and CJK-adjacent secrets redacted
        var highEntropy = "a1b2c3d4e5f6g7h8i9j0k1l2m3n4o5p6q7r8s9t0u1v2";
        var b64 = "SGVsbG8gd29ybGQgdGVzdCBzZWNyZXQ=";
        var awsStyle = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
        var posixPath = "windows/src/AgentIsland.Core/Core/ReplyPreviewRedactor.cs";
        var winPath = @"C:\workspace\project\src\ReplyPreviewRedactor.cs";
        var mixed = $"Updated {posixPath} and {winPath} with {highEntropy}, {b64}, and {awsStyle}";
        var cleanMixed = ReplyPreviewRedactor.Redact(mixed);
        Expect(cleanMixed.Contains(posixPath, StringComparison.Ordinal), $"POSIX path preserved: {cleanMixed}");
        Expect(cleanMixed.Contains(winPath, StringComparison.Ordinal), $"Windows path preserved: {cleanMixed}");
        Expect(!cleanMixed.Contains(highEntropy, StringComparison.Ordinal), $"40+ high-entropy token redacted: {cleanMixed}");
        Expect(!cleanMixed.Contains(b64, StringComparison.Ordinal), $"24+ padded Base64 redacted: {cleanMixed}");
        Expect(!cleanMixed.Contains("wJalrXUtnFEMI", StringComparison.Ordinal), $"40+ unpadded Base64 with slashes redacted: {cleanMixed}");

        // CJK & fullwidth punctuation adjacent secrets (no ASCII spaces)
        var cjkHighEntropy = ReplyPreviewRedactor.Redact($"临时凭证：{highEntropy}（请妥善保管）");
        Expect(!cjkHighEntropy.Contains(highEntropy, StringComparison.Ordinal) && cjkHighEntropy.Contains("[redacted]", StringComparison.Ordinal),
            $"CJK-adjacent 40+ token redacted: {cjkHighEntropy}");
        var cjkB64 = ReplyPreviewRedactor.Redact($"密钥是{b64}，请保存");
        Expect(!cjkB64.Contains(b64, StringComparison.Ordinal) && cjkB64.Contains("[redacted]", StringComparison.Ordinal),
            $"CJK-adjacent Base64 redacted: {cjkB64}");
        var cjkPrefix = ReplyPreviewRedactor.Redact("密钥sk-ant-test0000000001请保管");
        Expect(!cjkPrefix.Contains("sk-ant-", StringComparison.Ordinal) && cjkPrefix.Contains("[redacted]", StringComparison.Ordinal),
            $"CJK-adjacent prefix key redacted: {cjkPrefix}");
        var cjkJwt = ReplyPreviewRedactor.Redact("令牌eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ1c2VyXzEyMyJ9.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw-c已过期");
        Expect(!cjkJwt.Contains("eyJ", StringComparison.Ordinal) && cjkJwt.Contains("[redacted]", StringComparison.Ordinal),
            $"CJK-adjacent JWT redacted: {cjkJwt}");
        var cjkMail = ReplyPreviewRedactor.Redact("联系alice@example.com处理");
        Expect(cjkMail == "联系<email>处理", $"CJK-adjacent email redacted: {cjkMail}");
        var cjkEnv = ReplyPreviewRedactor.Redact("配置API_KEY=demoSecret9988，勿泄露");
        Expect(!cjkEnv.Contains("demoSecret9988", StringComparison.Ordinal) && cjkEnv.Contains("勿泄露", StringComparison.Ordinal),
            $"CJK-adjacent env secret redacted while keeping trailing Chinese: {cjkEnv}");

        // B1 adversarial regression: Markdown wrappers, spaceless JSON/headers/key=val, sentence punctuation, escaped quotes
        var b1Cases = new (string Label, string Input, string Secret)[]
        {
            ("bold 44-char", $"Secret is **{highEntropy}** done", highEntropy),
            ("strike 32-char b64", $"Key is ~~{b64}~~ ok", b64),
            ("compact JSON", $$$"""{"data":"{{{highEntropy}}}"}""", highEntropy),
            ("colon header", $"X-Custom:{highEntropy}", highEntropy),
            ("val=b64", $"val={b64}", b64),
            ("bang suffix", $"Token: {highEntropy}!", highEntropy),
            ("period suffix b64", $"Key: {b64}.", b64),
            ("escaped quotes", $"\\\"{highEntropy}\\\"", highEntropy),
        };
        foreach (var (label, input, secret) in b1Cases)
        {
            var cleaned = ReplyPreviewRedactor.Redact(input);
            Expect(!cleaned.Contains(secret, StringComparison.Ordinal) && cleaned.Contains("[redacted]", StringComparison.Ordinal),
                $"B1 adversarial case '{label}' leaked secret: {cleaned}");
        }

        // B2 adversarial regression: URI userinfo passwords, JSON/YAML/Header colon secrets, Webhook URL path token
        var pgUri = ReplyPreviewRedactor.Redact("Connect postgresql://admin:S3cr3t!Pass@127.0.0.1:5432/prod now");
        Expect(!pgUri.Contains("S3cr3t!Pass", StringComparison.Ordinal) && pgUri.Contains("postgresql://admin:[redacted]@127.0.0.1:5432/prod", StringComparison.Ordinal),
            $"B2 postgres URI password redacted: {pgUri}");
        var redisUri = ReplyPreviewRedactor.Redact("Cache redis://:ProdPass99@localhost:6379 ready");
        Expect(!redisUri.Contains("ProdPass99", StringComparison.Ordinal) && redisUri.Contains("redis://:[redacted]@localhost:6379", StringComparison.Ordinal),
            $"B2 redis URI password redacted: {redisUri}");
        var sshUri = ReplyPreviewRedactor.Redact("Clone ssh://git@github.com/org/repo ok");
        Expect(sshUri == "Clone ssh://git@github.com/org/repo ok", $"B2 passwordless ssh URI preserved: {sshUri}");

        var jsonApiKey = ReplyPreviewRedactor.Redact("""{"apiKey": "mySecretValue9876"}""");
        Expect(!jsonApiKey.Contains("mySecretValue9876", StringComparison.Ordinal) && jsonApiKey.Contains("[redacted]", StringComparison.Ordinal),
            $"B2 JSON apiKey redacted: {jsonApiKey}");
        var yamlSecret = ReplyPreviewRedactor.Redact("client_secret: mySecretValue9876");
        Expect(!yamlSecret.Contains("mySecretValue9876", StringComparison.Ordinal) && yamlSecret.Contains("[redacted]", StringComparison.Ordinal),
            $"B2 YAML client_secret redacted: {yamlSecret}");
        var headerApiKey = ReplyPreviewRedactor.Redact("X-Api-Key: mySecretValue9876");
        Expect(!headerApiKey.Contains("mySecretValue9876", StringComparison.Ordinal) && headerApiKey.Contains("[redacted]", StringComparison.Ordinal),
            $"B2 HTTP header X-Api-Key redacted: {headerApiKey}");
        var webhookUrl = ReplyPreviewRedactor.Redact($"POST https://discord.com/api/webhooks/123456/{highEntropy} succeeded");
        Expect(!webhookUrl.Contains(highEntropy, StringComparison.Ordinal) && webhookUrl.Contains("https://discord.com/api/webhooks/123456/[redacted]", StringComparison.Ordinal),
            $"B2 webhook URL high-entropy path segment redacted: {webhookUrl}");

        // B3 adversarial regression: 16KB SafeSlice boundary without whitespace must NEVER slice & leak a secret prefix
        // AND must not time out (ReDoS-free) on 16KB runs or 5000-segment dotted identifiers.
        var boundaryPrefix = "![img](https://example.com/" + new string('x', 16322) + ")";
        var boundaryPayload = boundaryPrefix + highEntropy;
        var cleanBoundary = ReplyPreviewRedactor.Redact(boundaryPayload);
        Expect(cleanBoundary.Contains("img", StringComparison.Ordinal)
            && cleanBoundary.Contains("[redacted]", StringComparison.Ordinal)
            && !cleanBoundary.Contains(highEntropy[..16], StringComparison.Ordinal),
            $"B3 16KB boundary secret redacted cleanly without timeout: '{cleanBoundary}'");
        var boundaryLongTail = boundaryPrefix + highEntropy + new string('z', 2000);
        var cleanBoundaryLongTail = ReplyPreviewRedactor.Redact(boundaryLongTail);
        Expect(cleanBoundaryLongTail == "img" && !cleanBoundaryLongTail.Contains(highEntropy[..16], StringComparison.Ordinal),
            $"B3 16KB boundary secret with long tail must keep valid prefix without timeout or leak: '{cleanBoundaryLongTail}'");
        var normalLongImg = "Normal intro text. ![img](https://example.com/" + new string('x', 16000) + ") and summary.";
        var cleanLongImg = ReplyPreviewRedactor.Redact(normalLongImg);
        Expect(cleanLongImg.Contains("Normal intro text.", StringComparison.Ordinal)
            && cleanLongImg.Contains("and summary.", StringComparison.Ordinal),
            $"B1-ReDoS 16KB normal image markdown must not time out: '{cleanLongImg}'");
        var dottedBundle = "Fixed bug in bundle: " + string.Concat(Enumerable.Repeat("ab.", 5000));
        var cleanDotted = ReplyPreviewRedactor.Redact(dottedBundle);
        Expect(cleanDotted.StartsWith("Fixed bug in bundle:", StringComparison.Ordinal),
            $"B1-ReDoS 5000 dotted segments must not time out: '{cleanDotted}'");

        // 9. Markdown noise cleanup
        var md = "# Summary\n> Quoted **important** *result*\n- Item `one`\n1. Item two\n```csharp\nvar x = 1;\n```\n";
        var cleanMd = ReplyPreviewRedactor.Redact(md);
        Expect(!cleanMd.Contains('#') && !cleanMd.Contains('>') && !cleanMd.Contains("**") && !cleanMd.Contains('`') && !cleanMd.Contains("```"),
            $"Markdown stripped cleanly: {cleanMd}");
        Expect(cleanMd.Contains("Summary", StringComparison.Ordinal) && cleanMd.Contains("important", StringComparison.Ordinal),
            $"meaningful text kept: {cleanMd}");

        // 10. <= 280 truncation with ellipsis (redact BEFORE truncate)
        var longText = new string('a', 260) + " sk-ant-secret999999999 " + new string('b', 100);
        var truncated = ReplyPreviewRedactor.Redact(longText);
        Expect(truncated.Length <= ReplyPreviewRedactor.MaxPreviewLength, $"truncated length <= 280, got {truncated.Length}");
        Expect(truncated.EndsWith('…'), $"truncated text ends with ellipsis: {truncated[^10..]}");
        Expect(!truncated.Contains("secret999999999", StringComparison.Ordinal), "secret near truncation boundary redacted before truncation");

        // 11. Fail-closed on RegexMatchTimeoutException
        var prev = ReplyPreviewRedactor.TestBeforeRedactHook;
        try
        {
            ReplyPreviewRedactor.TestBeforeRedactHook = () => throw new RegexMatchTimeoutException("input", "pattern", TimeSpan.FromMilliseconds(50));
            Expect(ReplyPreviewRedactor.Redact("hello world") == "", "fail-closed returns empty string on RegexMatchTimeoutException");
        }
        finally
        {
            ReplyPreviewRedactor.TestBeforeRedactHook = prev;
        }
    }

    private static void TestReplyPreviewStoreAllHostsAndZeroIo()
    {
        RunIsolated("limen-n06-preview-store-", dir =>
        {
            // 1. Antigravity
            var agyPath = Path.Combine(dir, "agy.jsonl");
            File.WriteAllLines(agyPath, new[]
            {
                """{"step_index":1,"source":"USER_EXPLICIT","type":"USER_INPUT","status":"DONE","content":"Check tests"}""",
                """{"step_index":2,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","tool_calls":[{"name":"run_command"}],"content":"Running"}""",
                """{"step_index":3,"source":"MODEL","type":"PLANNER_RESPONSE","status":"DONE","content":"**All 42 tests passed** without errors."}""",
                """{"step_index":4,"source":"MODEL","type":"PLANNER_RESPONSE","status":"ERROR","error":"boom"}""",
            });

            // 2. Claude (skip thinking, redacted_thinking, tool_use; keep only text)
            var claudePath = Path.Combine(dir, "claude.jsonl");
            File.WriteAllLines(claudePath, new[]
            {
                """{"type":"user","message":{"role":"user","content":"Fix the bug"}}""",
                """{"type":"assistant","message":{"role":"assistant","stop_reason":"end_turn","content":[{"type":"thinking","thinking":"internal thought"},{"type":"redacted_thinking","data":"abc"},{"type":"tool_use","id":"t1","name":"Edit"},{"type":"text","text":"Patched the null check and verified tests."}]}}""",
                """{"type":"assistant","isSidechain":true,"message":{"role":"assistant","content":[{"type":"text","text":"sidechain ignored"}]}}""",
            });

            // 3. Codex (response_item assistant output_text)
            var codexPath = Path.Combine(dir, "codex.jsonl");
            File.WriteAllLines(codexPath, new[]
            {
                """{"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"Build it"}]}}""",
                """{"type":"response_item","payload":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"Build succeeded with 0 warnings."}]}}""",
                """{"type":"event_msg","payload":{"type":"task_complete"}}""",
            });

            // 4. Kimi (wire.jsonl)
            var kimiPath = Path.Combine(dir, "wire.jsonl");
            File.WriteAllLines(kimiPath, new[]
            {
                """{"type":"prompt.accepted","time":1000}""",
                """{"type":"context.append_loop_event","event":{"type":"content.part","part":{"type":"think","text":"hidden"}}}""",
                """{"type":"context.append_loop_event","event":{"type":"content.part","part":{"type":"text","text":"Kimi finished "}}}""",
                """{"type":"context.append_loop_event","event":{"type":"content.part","part":{"type":"text","text":"the refactor."}}}""",
                """{"type":"turn.ended","time":2000}""",
            });

            // 5. Grok (updates.jsonl)
            var grokPath = Path.Combine(dir, "updates.jsonl");
            File.WriteAllLines(grokPath, new[]
            {
                """{"timestamp":100,"params":{"update":{"sessionUpdate":"user_message_chunk","content":{"type":"text","text":"Hi"}}}}""",
                """{"timestamp":101,"params":{"update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"Grok summary: "}}}}""",
                """{"timestamp":102,"params":{"update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"ready for review."}}}}""",
                """{"timestamp":103,"params":{"update":{"sessionUpdate":"turn_completed"}}}""",
            });

            // 6. DeepSeek (.zstd compressed JSONL)
            var dsPath = Path.Combine(dir, "session.v4.jsonl.zstd");
            var dsRaw = string.Join('\n', new[]
            {
                """{"type":"turn/start","time":1000}""",
                """{"type":"assistant/message","time":1500,"data":{"message":{"content":[{"type":"thinking","text":"hidden"},{"type":"text","text":"DeepSeek diff verified cleanly."}]}}}""",
                """{"type":"turn/end","time":2000}""",
            }) + "\n";
            using (var fs = File.Create(dsPath))
            using (var zs = new CompressionStream(fs))
            {
                var bytes = Encoding.UTF8.GetBytes(dsRaw);
                zs.Write(bytes, 0, bytes.Length);
            }

            // 7. Cursor (reuses ScanCursor cache, 0 extra SQLite / disk reads; skips toolFormerData object bubbles)
            Expect(CursorConversations.AssistantReplyText("""{"type":2,"text":"running tool","toolFormerData":{"name":"bash"}}""") is null,
                "Cursor AssistantReplyText skips tool-call bubbles carrying object toolFormerData");
            Expect(CursorConversations.AssistantReplyText("""{"type":2,"text":"plain assistant answer"}""") == "plain assistant answer",
                "Cursor AssistantReplyText returns normal assistant text");
            SessionScanner.SetCursorReplyTextForTests("cur-1", "Cursor applied the CSS polish for alice@example.com.");
            try
            {
                var sessions = new[]
                {
                    new ScannedSession(TriggerTool.Antigravity, "ag-1", "", "AGY", T0, ActivityState.NeedsYou, agyPath, "ag:3", SessionLaunchTarget.Cli),
                    new ScannedSession(TriggerTool.Claude, "cl-1", "", "Claude", T0, ActivityState.NeedsYou, claudePath, "cl-t1", SessionLaunchTarget.Cli),
                    new ScannedSession(TriggerTool.Codex, "cx-1", "", "Codex", T0, ActivityState.NeedsYou, codexPath, "cx-t1", SessionLaunchTarget.Cli),
                    new ScannedSession(TriggerTool.Kimi, "km-1", "", "Kimi", T0, ActivityState.NeedsYou, kimiPath, "km-t1", SessionLaunchTarget.Cli),
                    new ScannedSession(TriggerTool.Grok, "gr-1", "", "Grok", T0, ActivityState.NeedsYou, grokPath, "gr-t1", SessionLaunchTarget.Cli),
                    new ScannedSession(TriggerTool.DeepSeek, "ds-1", "", "DeepSeek", T0, ActivityState.NeedsYou, dsPath, "ds-t1", SessionLaunchTarget.Cli),
                    new ScannedSession(TriggerTool.Cursor, "cur-1", "", "Cursor", T0, ActivityState.NeedsYou, "cursor:cur-1", "cursor:b1", SessionLaunchTarget.Cli),
                };

                var enabled = true;
                var store = new ReplyPreviewStore(() => enabled);
                ReplyPreviewStore.ResetDiskReadCountForTests();

                Expect(store.Refresh(sessions), "first Refresh updates snapshot");
                var firstReads = ReplyPreviewStore.DiskReadCountForTests;
                Expect(firstReads == 6, $"expected 6 disk reads (Cursor = 0 disk/SQLite), got {firstReads}");

                var snap = store.Snapshot();
                Expect(snap["antigravity:ag-1"] == "All 42 tests passed without errors.", $"AGY preview: {snap["antigravity:ag-1"]}");
                Expect(snap["claude:cl-1"] == "Patched the null check and verified tests.", $"Claude preview: {snap["claude:cl-1"]}");
                Expect(snap["codex:cx-1"] == "Build succeeded with 0 warnings.", $"Codex preview: {snap["codex:cx-1"]}");
                Expect(snap["kimi:km-1"] == "Kimi finished the refactor.", $"Kimi preview: {snap["kimi:km-1"]}");
                Expect(snap["grok:gr-1"] == "Grok summary: ready for review.", $"Grok preview: {snap["grok:gr-1"]}");
                Expect(snap["deepseek:ds-1"] == "DeepSeek diff verified cleanly.", $"DeepSeek preview: {snap["deepseek:ds-1"]}");
                Expect(snap["cursor:cur-1"] == "Cursor applied the CSS polish for <email>.", $"Cursor preview redacted: {snap["cursor:cur-1"]}");

                // Cold reuse: second Refresh on unchanged files MUST do 0 disk reads!
                Expect(!store.Refresh(sessions), "second Refresh reports unchanged");
                Expect(ReplyPreviewStore.DiskReadCountForTests == firstReads,
                    $"cold files reuse fingerprint cache with 0 disk I/O (reads={ReplyPreviewStore.DiskReadCountForTests})");

                // Privacy toggle off: short-circuits, clears cache, 0 disk I/O!
                enabled = false;
                Expect(store.Snapshot().Count == 0, "Snapshot returns empty immediately when ShowReplyPreview is off");
                Expect(store.Refresh(sessions), "Refresh clears previous cache when switched off");
                Expect(!store.Refresh(sessions), "subsequent Refresh while off returns false");
                Expect(ReplyPreviewStore.DiskReadCountForTests == firstReads,
                    "ShowReplyPreview=false performs strictly 0 disk I/O");
            }
            finally
            {
                SessionScanner.SetCursorReplyTextForTests("cur-1", null);
            }
        });
    }

    private static void TestBridgeAckAndPreviewContract()
    {
        RunIsolated("limen-n06-bridge-", _ =>
        {
            var now = T0;
            AppModel.ClockOverride = () => now;
            AppModel.HasScannedOverride = () => true;
            AppModel.IsOfflineOverride = () => false;
            AppModel.PresenceOverride = () => new Dictionary<TriggerTool, AgentPresence>
            {
                [TriggerTool.Claude] = AgentPresence.Open,
            };
            AppModel.QuotaInputOverride = () => new QuotaPoolInput(
                p => p == DisplayProvider.Claude,
                p => p == DisplayProvider.Claude,
                AppUsage.Empty, null, AppUsage.Empty, null,
                null, null, null, null, null, null, null,
                ShowsRemaining: true, Now: now, RefreshInterval: TimeSpan.FromMinutes(5));

            var rawSession = new ScannedSession(TriggerTool.Claude, "cl-bridge-1", @"C:\work\app", "Ship n06", now,
                ActivityState.NeedsYou, null, "turn-bridge-1", SessionLaunchTarget.Cli)
            {
                Model = "claude-opus-4-6",
            };
            AppModel.SessionsOverride = () => new[] { rawSession };
            AppModel.PhasesOverride = () => new Dictionary<string, PhaseReading>();
            AppModel.ReplyPreviewsOverride = () => new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["claude:cl-bridge-1"] = "Finished implementing n06 and all tests pass.",
            };

            // 1. Settings exposes showReplyPreview=true by default
            using (var settings = JsonDocument.Parse(BridgeApi.Handle("""{"method":"settings","english":true}""")))
            {
                Expect(settings.RootElement.GetProperty("drawer").GetProperty("showReplyPreview").GetBoolean(),
                    "settings.drawer.showReplyPreview defaults to true");
            }

            // 2. Frame puts Claude into Finished at t=10.0
            using (var f1 = JsonDocument.Parse(BridgeApi.Handle("""{"method":"frame","now":10.0,"shown":true,"cardOpen":true,"cardBot":"claude"}""")))
            {
                var claudeBot = f1.RootElement.GetProperty("bots").EnumerateArray().First(b => b.GetProperty("id").GetString() == "claude");
                Expect(claudeBot.GetProperty("phase").GetString() == "Finished", "Claude bot enters Finished");
            }

            // 3. Card emits canAck, ackKey, and replyPreview
            string? ackKey;
            using (var card1 = JsonDocument.Parse(BridgeApi.Handle("""{"method":"card","id":"claude"}""")))
            {
                var row = card1.RootElement.GetProperty("cards")[0].GetProperty("taskRows")[0];
                Expect(row.GetProperty("canAck").GetBoolean(), "card taskRow emits canAck=true");
                ackKey = row.GetProperty("ackKey").GetString();
                Expect(ackKey == "claude|cl-bridge-1|turn:turn-bridge-1", $"card emits expected ackKey: {ackKey}");
                Expect(row.GetProperty("replyPreview").GetString() == "Finished implementing n06 and all tests pass.",
                    "card emits replyPreview from snapshot");
            }

            // 4. Toggle showReplyPreview off via setDrawer & back on via set
            using (var off = JsonDocument.Parse(BridgeApi.Handle("""{"method":"setDrawer","showReplyPreview":false}""")))
            {
                Expect(off.RootElement.GetProperty("ok").GetBoolean(), "setDrawer showReplyPreview=false ok");
            }
            Expect(!DrawerStore.Shared.ShowReplyPreview, "DrawerStore.ShowReplyPreview persisted false");
            using (var cardOff = JsonDocument.Parse(BridgeApi.Handle("""{"method":"card","id":"claude"}""")))
            {
                var row = cardOff.RootElement.GetProperty("cards")[0].GetProperty("taskRows")[0];
                Expect(!row.TryGetProperty("replyPreview", out JsonElement _), "card omits replyPreview when ShowReplyPreview is false");
            }
            using (var on = JsonDocument.Parse(BridgeApi.Handle("""{"method":"set","showReplyPreview":true}""")))
            {
                Expect(on.RootElement.GetProperty("ok").GetBoolean(), "set showReplyPreview=true ok");
            }
            Expect(DrawerStore.Shared.ShowReplyPreview, "DrawerStore.ShowReplyPreview persisted true");

            // 5. ackWaiting bypasses 2s MinDwellSeconds (t=10.5 is only 0.5s after entering Finished!)
            using (var ackReply = JsonDocument.Parse(BridgeApi.Handle($$"""{"method":"ackWaiting","ackKey":"{{ackKey}}"}""")))
            {
                Expect(ackReply.RootElement.GetProperty("ok").GetBoolean(), "ackWaiting returned ok=true");
            }
            using (var f2 = JsonDocument.Parse(BridgeApi.Handle("""{"method":"frame","now":10.5,"shown":true,"cardOpen":true,"cardBot":"claude"}""")))
            {
                var claudeBot = f2.RootElement.GetProperty("bots").EnumerateArray().First(b => b.GetProperty("id").GetString() == "claude");
                Expect(claudeBot.GetProperty("phase").GetString() == "Idle",
                    $"ackWaiting bypasses 2s dwell and drops Claude bot to Idle immediately (got {claudeBot.GetProperty("phase").GetString()})");
            }
            using (var card2 = JsonDocument.Parse(BridgeApi.Handle("""{"method":"card","id":"claude"}""")))
            {
                var rows = card2.RootElement.GetProperty("cards")[0].GetProperty("taskRows");
                Expect(rows.GetArrayLength() == 0, "acked row disappears from card immediately");
            }

            // 6. Bilingual L10n keys via bridge tr
            L10n.Current = L10n.Language.SimplifiedChinese;
            using (var tr = JsonDocument.Parse(BridgeApi.Handle(
                """{"method":"tr","keys":["Show reply preview","Mark as read","Marked as read","Click to expand","Click to collapse"]}""")))
            {
                var strings = tr.RootElement.GetProperty("strings");
                Expect(strings.GetProperty("Show reply preview").GetString() == "显示回复预览", "zh Show reply preview");
                Expect(strings.GetProperty("Mark as read").GetString() == "标为已阅", "zh Mark as read");
                Expect(strings.GetProperty("Marked as read").GetString() == "已标为已阅", "zh Marked as read");
                Expect(strings.GetProperty("Click to expand").GetString() == "点击展开", "zh Click to expand");
                Expect(strings.GetProperty("Click to collapse").GetString() == "点击收起", "zh Click to collapse");
            }
        });
    }
}
