using System.Diagnostics;
using System.Runtime.Versioning;
using AgentIsland.Core;
using AgentIsland.Usage;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// Antigravity `agy usage --json` 安全接入全套单测：
/// 1) 4 桶 JSON 解析与 UsedPercent；
/// 2) 1970-01-01 epoch 归一化为 ResetAt = null；
/// 3) 缺桶 / 坏 JSON / 旧版无 usage / 认证失效分类与严格脱敏；
/// 4) 七件套隔离环境变量与 BuildStartInfo 强断言 + 白名单 + 5 防御变量 + 原生 .exe 校验；
/// 5) 断网 / 唤醒 2m 宽限 / 在场门控 / 连续 2 次瞬态熔断 / 认证与旧版不可降级 / Skipped 回退 / .v2 缓存；
/// 6) WindowsJobProcess.RunCapture（stdout/stderr/exitCode、maxBytes 排空、超时/取消杀树、孙进程占管道脱困）。
/// 全程不拉起真实 agy.exe，零联网。
public static class AntigravityUsageTests
{
    public static void RunAll()
    {
        ParsesFourBucketsAndNormalizesEpoch();
        ClassifiesErrorsAndRedactsSensitiveStrings();
        AcceptsOnlyNativeExe();
        EnforcesSevenPieceIsolationAndDefenseVariables();
        AntigravitySurfacePresenceMatchesContract();
        StoreGatesCircuitBreakerAndManualRecovery();
        CacheKeyV2SurvivesRetiredSweepAndRoundTrips();
        if (OperatingSystem.IsWindows()) RunCaptureHandlesPipesTimeoutsAndInheritedGrandchild();
        Console.WriteLine("AntigravityUsageTests GREEN");
    }

    private static void ParsesFourBucketsAndNormalizesEpoch()
    {
        const string json = """
        {
          "conversation_id": "",
          "status": "SUCCESS",
          "response": "Gemini Models\tWeekly Limit Remaining\t83%\t2026-12-08T06:18:30Z\n",
          "duration_seconds": 0,
          "num_turns": 0,
          "usage": { "input_tokens": 0, "output_tokens": 0, "total_tokens": 0 },
          "command": {
            "name": "usage",
            "data": {
              "description": "account summary",
              "groups": [
                {
                  "name": "Gemini Models",
                  "buckets": [
                    {
                      "id": "gemini-weekly",
                      "name": "Weekly Limit Remaining",
                      "window": "weekly",
                      "remaining_fraction": 0.8275,
                      "reset_time": "2026-12-08T06:18:30Z"
                    },
                    {
                      "id": "gemini-5h",
                      "name": "Five Hour Limit Remaining",
                      "window": "5h",
                      "remaining_fraction": 0.8125,
                      "reset_time": "2026-12-02T16:35:36Z"
                    }
                  ]
                },
                {
                  "name": "Claude and GPT models",
                  "buckets": [
                    {
                      "id": "3p-weekly",
                      "name": "Weekly Limit Remaining",
                      "window": "weekly",
                      "remaining_fraction": 0.925,
                      "reset_time": "2026-12-03T07:09:23Z"
                    },
                    {
                      "id": "3p-5h",
                      "name": "Five Hour Limit Remaining",
                      "window": "5h",
                      "remaining_fraction": 1,
                      "reset_time": "1970-01-01T00:00:00Z"
                    }
                  ]
                }
              ]
            }
          }
        }
        """;

        var outcome = AntigravityUsageProbe.ParseOutput(json, "", exitCode: 0);
        Expect(outcome is AntigravityUsageProbe.Outcome.Success, "valid 4-bucket JSON parses as Success");
        var snap = ((AntigravityUsageProbe.Outcome.Success)outcome).Snapshot;
        Expect(snap.GeminiFiveHour is not null, "gemini-5h parsed");
        Expect(snap.GeminiWeekly is not null, "gemini-weekly parsed");
        Expect(snap.ThirdPartyFiveHour is not null, "3p-5h parsed");
        Expect(snap.ThirdPartyWeekly is not null, "3p-weekly parsed");

        Expect(Math.Abs(snap.GeminiFiveHour!.UsedPercent - 0.1875) < 1e-6, $"gemini-5h used expected 0.1875, got {snap.GeminiFiveHour.UsedPercent}");
        Expect(Math.Abs(snap.GeminiWeekly!.UsedPercent - 0.1725) < 1e-6, $"gemini-weekly used expected 0.1725, got {snap.GeminiWeekly.UsedPercent}");
        Expect(Math.Abs(snap.ThirdPartyWeekly!.UsedPercent - 0.075) < 1e-6, $"3p-weekly used expected 0.075, got {snap.ThirdPartyWeekly.UsedPercent}");
        Expect(Math.Abs(snap.ThirdPartyFiveHour!.UsedPercent - 0.0) < 1e-6, $"3p-5h full remaining => 0 used, got {snap.ThirdPartyFiveHour.UsedPercent}");

        Expect(snap.GeminiWeekly.ResetAt == new DateTimeOffset(2026, 12, 8, 6, 18, 30, TimeSpan.Zero), "valid future reset_time preserved");
        Expect(snap.ThirdPartyFiveHour.ResetAt is null, "1970-01-01T00:00:00Z normalized to ResetAt = null");

        // 边界：1970-01-02T00:00:00Z 也归为 null，越界 remaining_fraction 被 clamp 到 [0, 1]。
        const string edgeJson = """
        {
          "status": "SUCCESS",
          "command": {
            "name": "usage",
            "data": {
              "groups": [
                {
                  "buckets": [
                    { "id": "gemini-5h", "remaining_fraction": -0.2, "reset_time": "1970-01-02T00:00:00Z" },
                    { "id": "gemini-weekly", "remaining_fraction": 1.5, "reset_time": "1970-01-02T00:00:01Z" }
                  ]
                }
              ]
            }
          }
        }
        """;
        var edge = (AntigravityUsageProbe.Outcome.Success)AntigravityUsageProbe.ParseOutput(edgeJson, "", 0);
        Expect(edge.Snapshot.GeminiFiveHour!.UsedPercent == 1.0, "negative remaining clamps to 1.0 used");
        Expect(edge.Snapshot.GeminiFiveHour.ResetAt is null, "1970-01-02T00:00:00Z normalized to null");
        Expect(edge.Snapshot.GeminiWeekly!.UsedPercent == 0.0, "remaining > 1 clamps to 0.0 used");
        Expect(edge.Snapshot.GeminiWeekly.ResetAt is not null, "timestamp after 1970-01-02T00:00:00Z preserved");
        Console.WriteLine("PASS antigravity parse: 4 buckets, UsedPercent clamping, and 1970 epoch normalization");
    }

    private static void ClassifiesErrorsAndRedactsSensitiveStrings()
    {
        const string fakeEmail = "alice.secret@example.com";
        const string fakeToken = "ya29.fake-secret-oauth-token-9999";

        // 1. 缺桶
        const string emptyBuckets = """{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[{"buckets":[]}]}}}""";
        Expect(AntigravityUsageProbe.ParseOutput(emptyBuckets, "", 0) is AntigravityUsageProbe.Outcome.TransientFailed,
            "empty buckets classified as TransientFailed");

        // 2. 坏 JSON
        var badJson = AntigravityUsageProbe.ParseOutput("{broken " + fakeEmail + " " + fakeToken, "", 0);
        Expect(badJson is AntigravityUsageProbe.Outcome.TransientFailed, "broken JSON classified as TransientFailed");
        var badMsg = ((AntigravityUsageProbe.Outcome.TransientFailed)badJson).Message;
        Expect(!badMsg.Contains(fakeEmail) && !badMsg.Contains(fakeToken), "broken JSON error never leaks email or token");

        // 3. 旧版无 usage 子命令（同时确认 `Usage: agy usage` 不误判为旧版不支持）
        Expect(AntigravityUsageProbe.ParseOutput("", "Error: unknown command \"usage\" for \"agy\"", 1) is AntigravityUsageProbe.Outcome.Unsupported,
            "unknown command usage classified as Unsupported");
        Expect(AntigravityUsageProbe.ParseOutput("Usage: agy [flags]\nCommands:\n  chat", "", 0) is AntigravityUsageProbe.Outcome.Unsupported,
            "top-level usage help classified as Unsupported");
        Expect(AntigravityUsageProbe.ParseOutput("Usage: agy usage [flags]", "", 1) is AntigravityUsageProbe.Outcome.TransientFailed,
            "usage subcommand help is not misclassified as Unsupported");

        // 4. 认证失效（带邮箱与 token 噪声，含非 SUCCESS JSON 的 error/message 字段）
        var auth = AntigravityUsageProbe.ParseOutput("", $"Error: HTTP 401 Unauthenticated for {fakeEmail} token={fakeToken}", 1);
        Expect(auth is AntigravityUsageProbe.Outcome.AuthFailed, "401/unauthenticated classified as AuthFailed");
        var authMsg = ((AntigravityUsageProbe.Outcome.AuthFailed)auth).Message;
        Expect(authMsg == AntigravityUsageProbe.AuthFailedMessage, "auth error uses static neutral message");
        Expect(!authMsg.Contains(fakeEmail) && !authMsg.Contains(fakeToken), "auth error never leaks email or token");

        var authJson = AntigravityUsageProbe.ParseOutput(
            "{\"status\":\"ERROR\",\"error\":{\"code\":\"401\",\"message\":\"Token expired for " + fakeEmail + "\"}}", "", 0);
        Expect(authJson is AntigravityUsageProbe.Outcome.AuthFailed, "non-SUCCESS JSON error object detects auth failure");
        Expect(!((AntigravityUsageProbe.Outcome.AuthFailed)authJson).Message.Contains(fakeEmail), "JSON auth error redacted");

        // 5. 断网非零退出码（带敏感串）
        var net = AntigravityUsageProbe.ParseOutput("", $"proxyconnect tcp: refused for {fakeEmail} bearer {fakeToken}", 1);
        Expect(net is AntigravityUsageProbe.Outcome.TransientFailed, "network failure classified as TransientFailed");
        var netMsg = ((AntigravityUsageProbe.Outcome.TransientFailed)net).Message;
        Expect(!netMsg.Contains(fakeEmail) && !netMsg.Contains(fakeToken), "transient error never leaks email or token");
        Console.WriteLine("PASS antigravity parse: error classification and strict redaction");
    }

    private static void AcceptsOnlyNativeExe()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\fake\npm\agy.cmd",
            @"C:\fake\npm\agy.bat",
            @"C:\fake\npm\agy.ps1",
            @"C:\fake\bin\agy.exe",
        };
        bool Exists(string p) => existing.Contains(p);

        Expect(AntigravityUsageProbe.ChooseAgy(@"C:\fake\npm\agy.cmd", @"C:\no-local", Exists) is null, ".cmd rejected");
        Expect(AntigravityUsageProbe.ChooseAgy(@"C:\fake\npm\agy.bat", @"C:\no-local", Exists) is null, ".bat rejected");
        Expect(AntigravityUsageProbe.ChooseAgy(@"C:\fake\npm\agy.ps1", @"C:\no-local", Exists) is null, ".ps1 rejected");
        Expect(AntigravityUsageProbe.ChooseAgy(@"C:\fake\bin\agy.exe", @"C:\no-local", Exists) == @"C:\fake\bin\agy.exe", "native .exe accepted");

        var nativeDefault = Path.Combine(@"C:\fake\Local", "agy", "bin", "agy.exe");
        existing.Add(nativeDefault);
        Expect(AntigravityUsageProbe.ChooseAgy(@"C:\fake\npm\agy.cmd", @"C:\fake\Local", Exists) == nativeDefault,
            "native %LOCALAPPDATA%\\agy\\bin\\agy.exe preferred over shim");
        Console.WriteLine("PASS antigravity locate: only native .exe accepted, shims rejected");
    }

    private static void EnforcesSevenPieceIsolationAndDefenseVariables()
    {
        var isoRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "limen-agy-iso-test-" + Guid.NewGuid().ToString("N")));
        var fakeReal = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = @"C:\Windows",
            ["PATH"] = @"C:\Windows\System32",
            ["USERPROFILE"] = @"C:\Users\RealVictim",
            ["HOME"] = @"C:\Users\RealVictim",
            ["HOMEDRIVE"] = "C:",
            ["HOMEPATH"] = @"\Users\RealVictim",
            ["LOCALAPPDATA"] = @"C:\Users\RealVictim\AppData\Local",
            ["APPDATA"] = @"C:\Users\RealVictim\AppData\Roaming",
            ["TEMP"] = @"C:\Users\RealVictim\AppData\Local\Temp",
            ["TMP"] = @"C:\Users\RealVictim\AppData\Local\Temp",
            ["ANTIGRAVITY_GEMINI_DIR"] = @"C:\Users\RealVictim\.gemini",
            ["HTTPS_PROXY"] = "http://127.0.0.1:7890",
            ["http_proxy"] = "http://127.0.0.1:7890",
            ["NO_PROXY"] = "localhost,127.0.0.1",
            ["NODE_EXTRA_CA_CERTS"] = @"C:\corp\ca.pem",
            ["SSL_CERT_FILE"] = @"C:\corp\ca.pem",
            ["ANTHROPIC_API_KEY"] = "sk-ant-should-never-pass",
            ["OPENAI_API_KEY"] = "sk-openai-should-never-pass",
        };

        var env = AntigravityUsageProbe.BuildEnvironment(isoRoot, k => fakeReal.TryGetValue(k, out var v) ? v : null);

        var realProcessPaths = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            fakeReal["USERPROFILE"],
            fakeReal["LOCALAPPDATA"],
            fakeReal["APPDATA"],
            fakeReal["TEMP"],
            fakeReal["ANTIGRAVITY_GEMINI_DIR"],
        }.Where(p => !string.IsNullOrWhiteSpace(p))
         .Select(p => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
         .ToList();

        var isoPrefix = isoRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // 强断言：七件套全部存在、严格位于 isoRoot 下，且绝不等于任何真实路径！
        foreach (var key in AntigravityUsageProbe.IsolatedKeys)
        {
            Expect(env.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val), $"isolated key {key} must be present");
            var full = Path.GetFullPath(val!).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var underIso = full.Equals(isoPrefix, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(isoPrefix + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            Expect(underIso, $"{key}={full} must be strictly under isoRoot {isoPrefix}");
            foreach (var real in realProcessPaths)
            {
                Expect(!full.Equals(real, StringComparison.OrdinalIgnoreCase), $"{key} must never equal real path {real}");
            }
        }

        // 严禁透传 HOMEDRIVE / HOMEPATH 或无关凭证环境变量
        Expect(!env.ContainsKey("HOMEDRIVE"), "HOMEDRIVE must not be passed through");
        Expect(!env.ContainsKey("HOMEPATH"), "HOMEPATH must not be passed through");
        Expect(!env.ContainsKey("ANTHROPIC_API_KEY"), "unrelated secrets must not be passed through");
        Expect(!env.ContainsKey("OPENAI_API_KEY"), "unrelated secrets must not be passed through");

        // 代理与证书白名单保留
        Expect(env["HTTPS_PROXY"] == "http://127.0.0.1:7890", "HTTPS_PROXY preserved");
        Expect(env["http_proxy"] == "http://127.0.0.1:7890", "http_proxy preserved");
        Expect(env["NO_PROXY"] == "localhost,127.0.0.1", "NO_PROXY preserved");
        Expect(env["NODE_EXTRA_CA_CERTS"] == @"C:\corp\ca.pem", "NODE_EXTRA_CA_CERTS preserved");
        Expect(env["SSL_CERT_FILE"] == @"C:\corp\ca.pem", "SSL_CERT_FILE preserved");

        // 硬防线 2：5 个防御变量强制注入
        Expect(env.TryGetValue("BROWSER", out var browser) && browser.EndsWith("hostname.exe", StringComparison.OrdinalIgnoreCase),
            $"BROWSER must point to system hostname.exe, got {browser}");
        Expect(env["AGY_CLI_DISABLE_AUTO_UPDATE"] == "true", "AGY_CLI_DISABLE_AUTO_UPDATE=true");
        Expect(env["AGY_CLI_NONINTERACTIVE_HEADLESS"] == "true", "AGY_CLI_NONINTERACTIVE_HEADLESS=true");
        Expect(env["NUNTIA_SKIP_HOOKS"] == "1", "NUNTIA_SKIP_HOOKS=1");
        Expect(env["MEMORIA_SKIP_HOOKS"] == "1", "MEMORIA_SKIP_HOOKS=1");

        // fail-closed：空 isoRoot 必须抛异常
        var threw = false;
        try { _ = AntigravityUsageProbe.BuildEnvironment("", _ => null); }
        catch (ArgumentException) { threw = true; }
        Expect(threw, "empty isoRoot fails closed with ArgumentException");

        // BuildStartInfo 强断言：清空真实进程默认继承的 HOMEDRIVE/HOMEPATH/USERPROFILE/LOCALAPPDATA/APPDATA，无 shell 直调
        var start = AntigravityUsageProbe.BuildStartInfo(@"C:\fake\agy.exe", isoRoot, k => fakeReal.TryGetValue(k, out var v) ? v : null);
        Expect(start.FileName == @"C:\fake\agy.exe", "BuildStartInfo targets exe directly");
        Expect(start.Arguments == "usage --json", "BuildStartInfo passes exact arguments");
        Expect(!start.UseShellExecute, "UseShellExecute must be false");
        Expect(start.CreateNoWindow, "CreateNoWindow must be true");
        Expect(start.WorkingDirectory == isoRoot, "WorkingDirectory pinned to isoRoot");
        Expect(!start.Environment.ContainsKey("HOMEDRIVE"), "StartInfo must clear inherited HOMEDRIVE");
        Expect(!start.Environment.ContainsKey("HOMEPATH"), "StartInfo must clear inherited HOMEPATH");
        foreach (var key in AntigravityUsageProbe.IsolatedKeys)
        {
            Expect(start.Environment.TryGetValue(key, out var val) && val is not null, $"StartInfo contains {key}");
            var full = Path.GetFullPath(val!).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var underIso = full.Equals(isoPrefix, StringComparison.OrdinalIgnoreCase)
                || full.StartsWith(isoPrefix + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            Expect(underIso, $"StartInfo {key}={full} strictly under isoRoot");
        }
        Console.WriteLine("PASS antigravity env: 7-piece isolation, BuildStartInfo, whitelist, and 5 defense vars verified");
    }

    private static void AntigravitySurfacePresenceMatchesContract()
    {
        var tracker = new AgentSurfaces.Tracker();
        Expect(!AgentSurfaces.AntigravityMayBeOpen(tracker, TimeSpan.FromSeconds(5)), "unseen within grace => false");
        Expect(AgentSurfaces.AntigravityMayBeOpen(tracker, AgentSurfaces.NoReadingGrace), "unseen past grace => true");

        tracker.Observe(new AgentSurfaces.Reading(new HashSet<AgentSurface>(), new HashSet<AgentSurface>()));
        Expect(!AgentSurfaces.AntigravityMayBeOpen(tracker, TimeSpan.FromMinutes(5)), "seen empty => false");

        var withApp = new AgentSurfaces.Tracker();
        withApp.Observe(new AgentSurfaces.Reading(new HashSet<AgentSurface> { AgentSurface.AntigravityApp }, new HashSet<AgentSurface>()));
        Expect(AgentSurfaces.AntigravityMayBeOpen(withApp, TimeSpan.Zero), "AntigravityApp open => true");

        var withCli = new AgentSurfaces.Tracker();
        withCli.Observe(new AgentSurfaces.Reading(new HashSet<AgentSurface> { AgentSurface.AgyCli }, new HashSet<AgentSurface>()));
        Expect(AgentSurfaces.AntigravityMayBeOpen(withCli, TimeSpan.Zero), "AgyCli open => true");

        var withUnknown = new AgentSurfaces.Tracker();
        withUnknown.Observe(new AgentSurfaces.Reading(new HashSet<AgentSurface>(), new HashSet<AgentSurface> { AgentSurface.AntigravityApp }));
        Expect(AgentSurfaces.AntigravityMayBeOpen(withUnknown, TimeSpan.Zero), "unknown AntigravityApp => true");
        Console.WriteLine("PASS antigravity surfaces: AntigravityMayBeOpen matches ClaudeMayBeOpen contract");
    }

    private static void StoreGatesCircuitBreakerAndManualRecovery()
    {
        var now = new DateTimeOffset(2026, 12, 3, 1, 0, 0, TimeSpan.Zero);
        var shown = true;
        var detected = true;
        var connected = true;
        var surfaceOpen = true;
        var calls = 0;
        var goodSnapshot = new AntigravityQuotaSnapshot(
            new AntigravityQuotaBucket(0.2, now.AddHours(4)),
            new AntigravityQuotaBucket(0.15, now.AddDays(5)),
            new AntigravityQuotaBucket(0.0, null),
            new AntigravityQuotaBucket(0.1, now.AddDays(3)));
        AntigravityUsageProbe.Outcome nextOutcome = new AntigravityUsageProbe.Outcome.Success(goodSnapshot);

        var store = new AntigravityUsageStore(restore: false)
        {
            Clock = () => now,
            IsShown = () => shown,
            IsDetected = () => detected,
            IsConnected = () => connected,
            SurfaceOpen = () => surfaceOpen,
            PollInterval = () => TimeSpan.FromMinutes(15),
            Fetcher = _ =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(nextOutcome);
            },
        };

        void Settle()
        {
            store.InFlightTask?.Wait(TimeSpan.FromSeconds(5));
            var until = DateTime.UtcNow.AddSeconds(5);
            while (store.Loading && DateTime.UtcNow < until) Thread.Sleep(10);
            Expect(!store.Loading, "store finished loading");
        }

        // 1. 断网跳过
        connected = false;
        store.KickRefresh();
        Expect(calls == 0, "offline skips background KickRefresh");
        connected = true;

        // 2. 未在场跳过
        surfaceOpen = false;
        store.KickRefresh();
        Expect(calls == 0, "surface closed skips background KickRefresh");
        surfaceOpen = true;

        // 3. 唤醒 2m 宽限跳过，满 2m 后执行
        store.NotifyWakeOrNetworkRecovery(networkRecovered: false);
        now = now.AddSeconds(90);
        store.KickRefresh();
        Expect(calls == 0, "within 2m wake grace skips KickRefresh");

        now = now.AddSeconds(31); // 总计 121s >= 2m
        store.KickRefresh();
        Settle();
        Expect(calls == 1, "after 2m wake grace KickRefresh runs");
        Expect(store.Snapshot == goodSnapshot && store.ErrorCaption is null, "good snapshot stored");
        Expect(store.Circuit == AntigravityUsageStore.CircuitState.Closed, "circuit stays closed on success");

        // 4. 周期去重（15m 周期内再次 KickRefresh 不触发）
        now = now.AddMinutes(5);
        store.KickRefresh();
        Expect(calls == 1, "within poll interval KickRefresh is deduped");

        // 5. 连续 2 次瞬态失败 → 熔断（TransientOpen），保留上次有效快照
        nextOutcome = new AntigravityUsageProbe.Outcome.TransientFailed(AntigravityUsageProbe.NoResponseMessage);
        now = now.AddMinutes(15);
        store.KickRefresh();
        Settle();
        Expect(calls == 2 && store.ConsecutiveFailures == 1 && store.Circuit == AntigravityUsageStore.CircuitState.Closed,
            "1st transient failure does not trip breaker yet");
        Expect(store.Snapshot == goodSnapshot && store.ErrorCaption == AntigravityUsageProbe.NoResponseMessage,
            "previous good snapshot kept after 1st failure");

        now = now.AddMinutes(15);
        store.KickRefresh();
        Settle();
        Expect(calls == 3 && store.ConsecutiveFailures == 2 && store.Circuit == AntigravityUsageStore.CircuitState.TransientOpen,
            "2nd consecutive transient failure trips TransientOpen breaker");
        Expect(store.Snapshot == goodSnapshot, "previous good snapshot still kept after tripping breaker");

        // 熔断后后台轮询不再拉起
        now = now.AddMinutes(30);
        store.KickRefresh();
        Expect(calls == 3, "TransientOpen blocks background KickRefresh");

        // 网络恢复解除 TransientOpen，但仍遵守 2m 宽限
        store.NotifyWakeOrNetworkRecovery(networkRecovered: true);
        Expect(store.Circuit == AntigravityUsageStore.CircuitState.Closed && store.ConsecutiveFailures == 0,
            "network recovery resets TransientOpen to Closed");
        now = now.AddSeconds(60);
        store.KickRefresh();
        Expect(calls == 3, "network recovery enforces 2m grace before background poll");

        // 6. 认证失效立即熔断（1 次即 AuthOpen），网络恢复不解除，且后续手动遇 2 次 TransientFailed 严禁降级为 TransientOpen
        nextOutcome = new AntigravityUsageProbe.Outcome.AuthFailed(AntigravityUsageProbe.AuthFailedMessage);
        now = now.AddSeconds(61);
        store.KickRefresh();
        Settle();
        Expect(calls == 4 && store.Circuit == AntigravityUsageStore.CircuitState.AuthOpen && store.ConsecutiveFailures == 0,
            "AuthFailed trips AuthOpen immediately without incrementing transient failure count");

        // AuthOpen 下手动刷新遇连续两次 TransientFailed 仍必须保持 AuthOpen，绝不能降级成 TransientOpen 被网络恢复误解！
        nextOutcome = new AntigravityUsageProbe.Outcome.TransientFailed(AntigravityUsageProbe.NoResponseMessage);
        now = now.AddSeconds(65);
        store.RefreshManual();
        Settle();
        now = now.AddSeconds(65);
        store.RefreshManual();
        Settle();
        Expect(calls == 6 && store.Circuit == AntigravityUsageStore.CircuitState.AuthOpen,
            "2x TransientFailed during AuthOpen must not downgrade circuit to TransientOpen");

        store.NotifyWakeOrNetworkRecovery(networkRecovered: true);
        Expect(store.Circuit == AntigravityUsageStore.CircuitState.AuthOpen,
            "network recovery does not clear AuthOpen");
        now = now.AddMinutes(20);
        store.KickRefresh();
        Expect(calls == 6, "AuthOpen blocks background KickRefresh");

        // 7. 手动刷新绕过「未在场」与「AuthOpen」，成功后恢复 Closed，并受 ManualProbeFloor (60s) 保护
        surfaceOpen = false;
        nextOutcome = new AntigravityUsageProbe.Outcome.Success(goodSnapshot);
        store.RefreshManual();
        Settle();
        Expect(calls == 7 && store.Circuit == AntigravityUsageStore.CircuitState.Closed && store.ErrorCaption is null,
            "RefreshManual bypasses surface+circuit and recovers on success");

        now = now.AddSeconds(30);
        store.RefreshManual();
        Expect(calls == 7, "RefreshManual respects 60s ManualProbeFloor");

        // 7b. Skipped 不改 ErrorCaption、不递增失败计数、不改熔断态，且回退门控时间戳（紧接着可立即再次手动刷新）
        now = now.AddSeconds(35);
        nextOutcome = new AntigravityUsageProbe.Outcome.Skipped();
        store.RefreshManual();
        Settle();
        Expect(calls == 8 && store.Circuit == AntigravityUsageStore.CircuitState.Closed
            && store.ConsecutiveFailures == 0 && store.ErrorCaption is null,
            "Skipped does not count as failure or alter circuit/caption");
        nextOutcome = new AntigravityUsageProbe.Outcome.TransientFailed(AntigravityUsageProbe.NoResponseMessage);
        store.RefreshManual(); // 因为 Skipped 回退了 _lastProbeAt，无需再等 60s 即可重试
        Settle();
        Expect(calls == 9 && store.ConsecutiveFailures == 1 && store.Circuit == AntigravityUsageStore.CircuitState.Closed,
            "Skipped reverted probe gate allowing immediate retry");

        // 7c. Closed 态下 1 次瞬态失败后网络恢复，应清零残留失败计数
        store.NotifyWakeOrNetworkRecovery(networkRecovered: true);
        Expect(store.ConsecutiveFailures == 0 && store.Circuit == AntigravityUsageStore.CircuitState.Closed,
            "network recovery clears residual transient failure count in Closed state");

        // 8. 旧版不支持立即熔断（UnsupportedOpen），手动遇两次 TransientFailed 亦不可降级
        now = now.AddSeconds(65);
        nextOutcome = new AntigravityUsageProbe.Outcome.Unsupported();
        store.RefreshManual();
        Settle();
        Expect(calls == 10 && store.Circuit == AntigravityUsageStore.CircuitState.UnsupportedOpen,
            "Unsupported trips UnsupportedOpen immediately");

        nextOutcome = new AntigravityUsageProbe.Outcome.TransientFailed(AntigravityUsageProbe.NoResponseMessage);
        now = now.AddSeconds(65);
        store.RefreshManual();
        Settle();
        now = now.AddSeconds(65);
        store.RefreshManual();
        Settle();
        Expect(calls == 12 && store.Circuit == AntigravityUsageStore.CircuitState.UnsupportedOpen,
            "2x TransientFailed during UnsupportedOpen must not downgrade circuit");

        surfaceOpen = true;
        now = now.AddMinutes(30);
        store.KickRefresh();
        Expect(calls == 12, "UnsupportedOpen blocks background KickRefresh");

        Console.WriteLine("PASS antigravity store: offline/wake-grace/presence/2x-transient/auth/unsupported/skipped/manual-floor");
    }

    private static void CacheKeyV2SurvivesRetiredSweepAndRoundTrips()
    {
        var when = new DateTimeOffset(2026, 12, 3, 2, 0, 0, TimeSpan.Zero);
        var cached = new AntigravityCachedSnapshot
        {
            Snapshot = new AntigravityQuotaSnapshot(
                new AntigravityQuotaBucket(0.25, when.AddHours(3)),
                new AntigravityQuotaBucket(0.40, when.AddDays(4)),
                new AntigravityQuotaBucket(0.0, null),
                new AntigravityQuotaBucket(0.10, when.AddDays(2))),
            UpdatedAt = when,
        };
        Preferences.Set(AntigravityUsageStore.CacheKey, cached);
        Preferences.RemoveRetiredKeys();
        Preferences.Forget();
        var restored = Preferences.Get<AntigravityCachedSnapshot?>(AntigravityUsageStore.CacheKey);
        Expect(restored is { Snapshot.HasAny: true } && restored.UpdatedAt == when,
            "AntigravityUsageStore.lastSnapshot.v2 round-trips and survives RemoveRetiredKeys");
        Expect(restored!.Snapshot!.ThirdPartyFiveHour!.ResetAt is null, "null ResetAt preserved across JSON cache");
        Preferences.Remove(AntigravityUsageStore.CacheKey);
        Console.WriteLine("PASS antigravity cache: .v2 key round-trips and survives retired-key sweep");
    }

    [SupportedOSPlatform("windows")]
    private static void RunCaptureHandlesPipesTimeoutsAndInheritedGrandchild()
    {
        var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var ping = Path.Combine(Environment.SystemDirectory, "ping.exe");

        ProcessStartInfo Cmd(string args) => new()
        {
            FileName = cmd,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        // 1. 捕获 stdout / stderr / 非零 exitCode
        var basic = WindowsJobProcess.RunCapture(Cmd("/d /c \"echo out-marker & echo err-marker 1>&2 & exit /b 7\""),
            TimeSpan.FromSeconds(10), singleProcess: false);
        Expect(basic is not null && !basic.TimedOut && !basic.Cancelled, "RunCapture basic succeeds");
        Expect(basic!.ExitCode == 7, $"expected exitCode 7, got {basic.ExitCode}");
        Expect(basic.Stdout.Contains("out-marker", StringComparison.Ordinal), "stdout captured");
        Expect(basic.Stderr.Contains("err-marker", StringComparison.Ordinal), "stderr captured");

        // 2. maxBytes 截断且继续排空管道，不死锁
        var bounded = WindowsJobProcess.RunCapture(
            Cmd("/d /c \"for /l %i in (1,1,200) do @echo 0123456789abcdefghijklmnopqrstuvwxyz0123456789\""),
            TimeSpan.FromSeconds(10), singleProcess: false, maxBytes: 64);
        Expect(bounded is not null && !bounded.TimedOut && bounded.ExitCode == 0, "bounded capture exits cleanly without deadlock");
        Expect(bounded!.Stdout.Length <= 64 && bounded.Stdout.Length > 0, $"stdout truncated to <= 64 bytes, got {bounded.Stdout.Length}");

        // 3. 超时与取消均快速关 Job 杀进程树
        var swTimeout = Stopwatch.StartNew();
        var timedOut = WindowsJobProcess.RunCapture(new ProcessStartInfo
        {
            FileName = ping,
            Arguments = "-n 30 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
        }, TimeSpan.FromMilliseconds(350), singleProcess: false);
        swTimeout.Stop();
        Expect(timedOut is { TimedOut: true, Cancelled: false }, "timeout reports TimedOut=true");
        Expect(swTimeout.Elapsed < TimeSpan.FromSeconds(5), $"timeout returned promptly ({swTimeout.ElapsedMilliseconds} ms)");

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var swCancel = Stopwatch.StartNew();
        var cancelled = WindowsJobProcess.RunCapture(new ProcessStartInfo
        {
            FileName = ping,
            Arguments = "-n 30 127.0.0.1",
            UseShellExecute = false,
            CreateNoWindow = true,
        }, TimeSpan.FromSeconds(15), singleProcess: false, ct: cts.Token);
        swCancel.Stop();
        Expect(cancelled is { Cancelled: true, TimedOut: false }, "cancel reports Cancelled=true");
        Expect(swCancel.Elapsed < TimeSpan.FromSeconds(5), $"cancel returned promptly ({swCancel.ElapsedMilliseconds} ms)");

        // 4. singleProcess: false 下孙进程继承 stdout 写端不关闭：父进程退出后 2s 宽限内关 Job 脱困并返回已写 stdout（守住 12/01 坑）
        var swGrandchild = Stopwatch.StartNew();
        var grandchild = WindowsJobProcess.RunCapture(
            Cmd("/d /c \"echo parent-done & start /b ping -n 30 127.0.0.1 >nul\""),
            TimeSpan.FromSeconds(15), singleProcess: false);
        swGrandchild.Stop();
        Expect(grandchild is { TimedOut: false, Cancelled: false, ExitCode: 0 },
            $"inherited grandchild escaped cleanly (timedOut={grandchild?.TimedOut}, exit={grandchild?.ExitCode})");
        Expect(grandchild!.Stdout.Contains("parent-done", StringComparison.Ordinal),
            "stdout written before parent exit is preserved");
        Expect(swGrandchild.Elapsed < TimeSpan.FromSeconds(8),
            $"escaped via 2s grace + Job close rather than hanging to 15s ({swGrandchild.ElapsedMilliseconds} ms)");

        Console.WriteLine("PASS windows job capture: stdout/stderr/exit, bounded drain, timeout/cancel, and inherited grandchild escape");
    }
}
