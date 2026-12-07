using System.Text;
using AgentIsland.Bridge;
using AgentIsland.Core;
using AgentIsland.Usage;
using static AgentIsland.Tests.Check;

namespace AgentIsland.Tests;

/// Phase B2 macOS Antigravity (`agy usage --json`) 安全隔离探针、POSIX 进程组执行器与 ClassifyMac S1 回归单测。
/// 全程离线隔离，不触碰真实 settings.json，不拉起任何真实外部 CLI。
public static class PhaseB2MacAgyProbeTests
{
    public static void RunAll()
    {
        var tests = new (string Name, Action Test)[]
        {
            ("ClassifyMac S1: Frameworks first and strict agy basename/antigravity+/agy/ gating", TestClassifyMacS1Regression),
            ("BuildMacEnvironment: 7 isolated keys, 5 defense vars, strict whitelist, zero secret/SSH/TERM leak", TestBuildMacEnvironmentIsolationAndWhitelist),
            ("ChooseAgyMac & IsMachOBinary: accepts Mach-O 32/64/Fat, rejects shims, relative paths, dirs & non-executable", TestChooseAgyMacAndMachOValidation),
            ("AuthFailurePatterns: Keychain/errSecInteractionNotAllowed/keyring locked trips AuthOpen immediately", TestMacKeychainAuthFailureAndCircuitBreaker),
            ("PosixProcessGroupRunner: Darwin constants, pgid <= 0 guard, SIGTERM->SIGKILL escalation, DecodeWaitStatus & ReadBounded", TestPosixProcessGroupRunnerGuardsAndWaitStatus),
            ("ExecuteMacProbe: fail-closed when isolation dir creation fails (never falls back to real HOME) + cleanup", TestMacIsolationFailClosedAndCleanup),
            ("Windows 7-piece isolation & 5 hard defenses zero regression", TestWindowsSevenPieceAndFiveDefensesZeroRegression),
        };
        foreach (var (name, test) in tests)
        {
            test();
            Console.WriteLine($"PASS {name}");
        }
        Console.WriteLine("PhaseB2MacAgyProbeTests GREEN");
    }

    /// 1. ClassifyMac S1 回归：/Users/agy/other-tool 与 .../agy/Antigravity.app/Contents/Frameworks/... 绝不误判为 AgyCli。
    private static void TestClassifyMacS1Regression()
    {
        // 负例：用户名为 agy 导致的路径含 "/agy/"，以及 Frameworks 下的 Helper（含名为 agy 的假路径）
        var negatives = new List<MacProcessEntry>
        {
            new(100, 1, "other-tool", "/Users/agy/other-tool"),
            new(101, 1, "python3", "/Users/agy/venv/bin/python3"),
            new(102, 10, "Antigravity Helper (Renderer)", "/Users/agy/Antigravity.app/Contents/Frameworks/Antigravity Helper (Renderer).app/Contents/MacOS/Antigravity Helper (Renderer)"),
            new(103, 10, "Antigravity Helper", "/Applications/agy/Antigravity.app/Contents/Frameworks/Antigravity Helper.app/Contents/MacOS/Antigravity Helper"),
            new(104, 10, "agy", "/Applications/Some.app/Contents/Frameworks/agy"),
            new(105, 1, "antigravity-helper", "/Users/me/.local/agy/bin/antigravity-helper"),
            new(106, 1, "helper", "/Users/agy/Applications/Antigravity.app/Contents/Resources/antigravity"),
        };
        var negReading = ProcessSurfaceEngine.ClassifyMac(negatives, _ => "some-command");
        Expect(negReading.Open.Count == 0 && negReading.Unknown.Count == 0,
            $"S1 negatives must yield empty Open & Unknown (open={negReading.Open.Count}, unknown={negReading.Unknown.Count})");

        // 正例 1：用户名为 agy 时，/Users/agy/Applications/Antigravity.app/Contents/MacOS/Antigravity 仍识别为 AntigravityApp 而非 AgyCli
        var appUnderAgyUser = new List<MacProcessEntry>
        {
            new(200, 1, "Antigravity", "/Users/agy/Applications/Antigravity.app/Contents/MacOS/Antigravity"),
        };
        var appReading = ProcessSurfaceEngine.ClassifyMac(appUnderAgyUser, _ => "/Users/agy/Applications/Antigravity.app/Contents/MacOS/Antigravity");
        Expect(appReading.Open.Contains(AgentSurface.AntigravityApp) && !appReading.Open.Contains(AgentSurface.AgyCli),
            "Antigravity.app under /Users/agy/ must classify as AntigravityApp, not AgyCli");

        // .app/Contents/Resources/antigravity 即使路径含 "/agy/" 也不进入 AgyCli
        var resourcesAntigravity = new List<MacProcessEntry>
        {
            new(201, 1, "Antigravity", "/Users/agy/Applications/Antigravity.app/Contents/Resources/antigravity"),
        };
        var resReading = ProcessSurfaceEngine.ClassifyMac(resourcesAntigravity, _ => "antigravity --type=renderer");
        Expect(!resReading.Open.Contains(AgentSurface.AgyCli) && !resReading.Unknown.Contains(AgentSurface.AgyCli),
            ".app/Contents/Resources/antigravity under /Users/agy/ must never classify as AgyCli");

        // 正例 2：合法 agy（entry.Name == "agy" 或 basename == "agy"）与非 bundle 的 antigravity + "/agy/"
        var positives = new List<MacProcessEntry>
        {
            new(300, 1, "agy", "/opt/homebrew/bin/agy"),
            new(301, 1, "launcher", "/usr/local/bin/agy"),
            new(302, 1, "antigravity", "/Users/me/.local/agy/bin/antigravity"),
        };
        var posReadingA = ProcessSurfaceEngine.ClassifyMac([positives[0]], _ => "agy");
        var posReadingB = ProcessSurfaceEngine.ClassifyMac([positives[1]], _ => "/usr/local/bin/agy");
        var posReadingC = ProcessSurfaceEngine.ClassifyMac([positives[2]], _ => "antigravity");
        Expect(posReadingA.Open.Contains(AgentSurface.AgyCli), "direct entry.Name == agy -> AgyCli");
        Expect(posReadingB.Open.Contains(AgentSurface.AgyCli), "basename == agy -> AgyCli");
        Expect(posReadingC.Open.Contains(AgentSurface.AgyCli), "basename == antigravity under /agy/ -> AgyCli");

        // 无头参数排除 & 不可读命令行记 Unknown
        var headlessReading = ProcessSurfaceEngine.ClassifyMac([positives[2]], _ => "antigravity --print");
        Expect(headlessReading.Open.Count == 0 && headlessReading.Unknown.Count == 0,
            "headless antigravity --print under /agy/ excluded");

        var unreadReading = ProcessSurfaceEngine.ClassifyMac([positives[2]], _ => null);
        Expect(unreadReading.Open.Count == 0 && unreadReading.Unknown.Contains(AgentSurface.AgyCli),
            "unreadable cmdline on antigravity under /agy/ marks Unknown");
    }

    /// 2. BuildMacEnvironment 7 隔离键 + 5 防弹窗/防污染键 + 严禁透传敏感/SSH/TERM + 白名单保留。
    private static void TestBuildMacEnvironmentIsolationAndWhitelist()
    {
        var isoRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "limen-b2-mac-env-" + Guid.NewGuid().ToString("N")));
        var fakeEnv = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["PATH"] = "/usr/bin:/bin:/opt/homebrew/bin",
            ["LANG"] = "en_US.UTF-8",
            ["LC_ALL"] = "en_US.UTF-8",
            ["LC_CTYPE"] = "UTF-8",
            ["TZ"] = "Asia/Shanghai",
            ["HTTP_PROXY"] = "http://127.0.0.1:7890",
            ["HTTPS_PROXY"] = "http://127.0.0.1:7890",
            ["ALL_PROXY"] = "socks5://127.0.0.1:7891",
            ["NO_PROXY"] = "localhost,127.0.0.1",
            ["http_proxy"] = "http://127.0.0.1:7890",
            ["https_proxy"] = "http://127.0.0.1:7890",
            ["all_proxy"] = "socks5://127.0.0.1:7891",
            ["no_proxy"] = "localhost",
            ["NODE_EXTRA_CA_CERTS"] = "/etc/ssl/corp-ca.pem",
            ["SSL_CERT_FILE"] = "/etc/ssl/cert.pem",
            ["SSL_CERT_DIR"] = "/etc/ssl/certs",
            ["REQUESTS_CA_BUNDLE"] = "/etc/ssl/bundle.pem",
            // 真实路径（必须全部覆盖为 isoRoot）
            ["HOME"] = "/Users/real-mac-user",
            ["TMPDIR"] = "/var/folders/xx/real-tmp/",
            ["XDG_CONFIG_HOME"] = "/Users/real-mac-user/.config",
            ["XDG_DATA_HOME"] = "/Users/real-mac-user/.local/share",
            ["XDG_CACHE_HOME"] = "/Users/real-mac-user/.cache",
            ["XDG_STATE_HOME"] = "/Users/real-mac-user/.local/state",
            ["ANTIGRAVITY_GEMINI_DIR"] = "/Users/real-mac-user/.gemini",
            // 严禁透传的变量（含大小写变体，验证 StringComparer.Ordinal 严格白名单绝不放过小写键）
            ["GEMINI_API_KEY"] = "AIza-fake-secret-key",
            ["gemini_api_key"] = "AIza-fake-lower-key",
            ["AGY_ADC_AUTH"] = "1",
            ["agy_adc_auth"] = "1",
            ["SSH_CONNECTION"] = "10.0.0.1 54321 10.0.0.2 22",
            ["ssh_connection"] = "10.0.0.1 54321 10.0.0.2 22",
            ["SSH_CLIENT"] = "10.0.0.1 54321 22",
            ["ssh_client"] = "10.0.0.1 54321 22",
            ["SSH_TTY"] = "/dev/ttys001",
            ["ssh_tty"] = "/dev/ttys001",
            ["TERM"] = "xterm-256color",
            ["term"] = "xterm-256color",
            ["ANTHROPIC_API_KEY"] = "sk-ant-never",
            ["OPENAI_API_KEY"] = "sk-openai-never",
        };

        var env = AntigravityUsageProbe.BuildMacEnvironment(isoRoot, k => fakeEnv.TryGetValue(k, out var v) ? v : null);

        // 7 个 POSIX 隔离键全部精确等于 isoRoot
        Expect(AntigravityUsageProbe.MacIsolatedKeys.SequenceEqual([
            "HOME", "TMPDIR", "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME", "ANTIGRAVITY_GEMINI_DIR",
        ]), "MacIsolatedKeys contains exact 7 POSIX keys");

        foreach (var key in AntigravityUsageProbe.MacIsolatedKeys)
        {
            Expect(env.TryGetValue(key, out var val) && string.Equals(val, isoRoot, StringComparison.Ordinal),
                $"mac isolated key {key} must equal isoRoot ({isoRoot}), got '{val}'");
        }

        // 5 个防弹窗/防污染键
        Expect(env["BROWSER"] == "/usr/bin/true", "mac BROWSER pinned to /usr/bin/true");
        Expect(env["AGY_CLI_DISABLE_AUTO_UPDATE"] == "true", "AGY_CLI_DISABLE_AUTO_UPDATE=true");
        Expect(env["AGY_CLI_NONINTERACTIVE_HEADLESS"] == "true", "AGY_CLI_NONINTERACTIVE_HEADLESS=true");
        Expect(env["NUNTIA_SKIP_HOOKS"] == "1", "NUNTIA_SKIP_HOOKS=1");
        Expect(env["MEMORIA_SKIP_HOOKS"] == "1", "MEMORIA_SKIP_HOOKS=1");

        // 严禁透传敏感/SSH/TERM 变量（大小写均不得出现）
        foreach (var forbidden in new[]
        {
            "GEMINI_API_KEY", "gemini_api_key", "AGY_ADC_AUTH", "agy_adc_auth",
            "SSH_CONNECTION", "ssh_connection", "SSH_CLIENT", "ssh_client", "SSH_TTY", "ssh_tty",
            "TERM", "term", "ANTHROPIC_API_KEY", "OPENAI_API_KEY",
        })
        {
            Expect(!env.ContainsKey(forbidden), $"forbidden env var {forbidden} must not be passed through");
        }

        // 严格白名单保留（含大小写代理同时存在）
        foreach (var kept in new[]
        {
            "PATH", "LANG", "LC_ALL", "LC_CTYPE", "TZ",
            "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
            "http_proxy", "https_proxy", "all_proxy", "no_proxy",
            "NODE_EXTRA_CA_CERTS", "SSL_CERT_FILE", "SSL_CERT_DIR", "REQUESTS_CA_BUNDLE",
        })
        {
            Expect(env.TryGetValue(kept, out var val) && val == fakeEnv[kept],
                $"whitelisted env var {kept} must be preserved");
        }

        // 空 isoRoot fail-closed
        var threw = false;
        try { _ = AntigravityUsageProbe.BuildMacEnvironment("   ", _ => null); }
        catch (ArgumentException) { threw = true; }
        Expect(threw, "BuildMacEnvironment fails closed on empty isoRoot");
    }

    /// 3. ChooseAgyMac 与 IsMachOBinary（放行 Mach-O 32/64/Fat，拒绝 #! 脚本、相对路径、目录、缺失与无执行位）。
    private static void TestChooseAgyMacAndMachOValidation()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "limen-b2-macho-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            // 全部 8 个 Mach-O 魔数均放行
            var magics = new (string Name, byte[] Bytes)[]
            {
                ("macho64_be", [0xFE, 0xED, 0xFA, 0xCF, 0x00, 0x00]),
                ("macho64_le", [0xCF, 0xFA, 0xED, 0xFE, 0x00, 0x00]),
                ("macho32_be", [0xFE, 0xED, 0xFA, 0xCE, 0x00, 0x00]),
                ("macho32_le", [0xCE, 0xFA, 0xED, 0xFE, 0x00, 0x00]),
                ("fat_be",     [0xCA, 0xFE, 0xBA, 0xBE, 0x00, 0x00]),
                ("fat_le",     [0xBE, 0xBA, 0xFE, 0xCA, 0x00, 0x00]),
                ("fat64_be",   [0xCA, 0xFE, 0xBA, 0xBF, 0x00, 0x00]),
                ("fat64_le",   [0xBF, 0xBA, 0xFE, 0xCA, 0x00, 0x00]),
            };
            foreach (var (name, bytes) in magics)
            {
                var p = Path.Combine(tempDir, name);
                File.WriteAllBytes(p, bytes);
                Expect(PosixProcessGroupRunner.IsMachOBinary(p), $"IsMachOBinary must accept {name}");
            }

            // 拒绝 #! 文本脚本 shim、空文件、短文件、ELF、PE、目录、缺失文件
            var shimPath = Path.Combine(tempDir, "agy-shim");
            File.WriteAllText(shimPath, "#!/bin/sh\nexec node /tmp/agy.js \"$@\"\n", new UTF8Encoding(false));
            var emptyPath = Path.Combine(tempDir, "empty");
            File.WriteAllBytes(emptyPath, []);
            var shortPath = Path.Combine(tempDir, "short");
            File.WriteAllBytes(shortPath, [0xCF, 0xFA, 0xED]);
            var elfPath = Path.Combine(tempDir, "elf");
            File.WriteAllBytes(elfPath, [0x7F, (byte)'E', (byte)'L', (byte)'F', 0x02]);
            var pePath = Path.Combine(tempDir, "pe.exe");
            File.WriteAllBytes(pePath, [(byte)'M', (byte)'Z', 0x90, 0x00]);
            var subDir = Path.Combine(tempDir, "dir-agy");
            Directory.CreateDirectory(subDir);

            Expect(!PosixProcessGroupRunner.IsMachOBinary(shimPath), "rejects #!/bin/sh script shim");
            Expect(!PosixProcessGroupRunner.IsMachOBinary(emptyPath), "rejects empty file");
            Expect(!PosixProcessGroupRunner.IsMachOBinary(shortPath), "rejects <4 byte file");
            Expect(!PosixProcessGroupRunner.IsMachOBinary(elfPath), "rejects ELF binary");
            Expect(!PosixProcessGroupRunner.IsMachOBinary(pePath), "rejects PE binary");
            Expect(!PosixProcessGroupRunner.IsMachOBinary(subDir), "rejects directory");
            Expect(!PosixProcessGroupRunner.IsMachOBinary(Path.Combine(tempDir, "missing")), "rejects missing file");

            // ChooseAgyMac：拒绝相对路径、脚本 shim、无执行权限；按优先级选择原生路径；解析符号链接到真实 Mach-O 目标
            var validMachO = Path.Combine(tempDir, "macho64_le");
            var fakeHome = Path.Combine(tempDir, "home");

            // 1) 相对路径必须拒绝（即使 mock 认为该相对路径“存在且可执行”）
            Expect(AntigravityUsageProbe.ChooseAgyMac("agy", "", p => p == "agy", p => p == "agy" ? p : null, _ => true, _ => true) is null,
                "ChooseAgyMac rejects bare relative 'agy'");
            Expect(AntigravityUsageProbe.ChooseAgyMac("./agy", "", p => p == "./agy", p => p == "./agy" ? p : null, _ => true, _ => true) is null,
                "ChooseAgyMac rejects './agy'");
            Expect(AntigravityUsageProbe.ChooseAgyMac("../bin/agy", "", p => p == "../bin/agy", p => p == "../bin/agy" ? p : null, _ => true, _ => true) is null,
                "ChooseAgyMac rejects '../bin/agy'");
            Expect(AntigravityUsageProbe.ValidateMacBinary("agy", _ => true, p => p, _ => true, _ => true) is null,
                "ValidateMacBinary rejects bare relative 'agy'");
            Expect(AntigravityUsageProbe.ValidateMacBinary("./agy", _ => true, p => p, _ => true, _ => true) is null,
                "ValidateMacBinary rejects './agy'");

            // 2) shim 被 IsMachOBinary 拒绝
            Expect(AntigravityUsageProbe.ChooseAgyMac(shimPath, "", AntigravityUsageProbe.IsRegularFile, p => p,
                PosixProcessGroupRunner.IsMachOBinary, _ => true) is null,
                "ChooseAgyMac rejects script shim");

            // 3) 缺少 X_OK 可执行位被拒绝
            Expect(AntigravityUsageProbe.ChooseAgyMac(validMachO, "", AntigravityUsageProbe.IsRegularFile, p => p,
                PosixProcessGroupRunner.IsMachOBinary, _ => false) is null,
                "ChooseAgyMac rejects non-executable Mach-O");

            // 4) 合法 located Mach-O 通过
            Expect(AntigravityUsageProbe.ChooseAgyMac(validMachO, "", AntigravityUsageProbe.IsRegularFile, p => p,
                PosixProcessGroupRunner.IsMachOBinary, _ => true) == validMachO,
                "ChooseAgyMac accepts executable Mach-O at absolute path");

            // 5) 符号链接解析：/opt/homebrew/bin/agy -> real Mach-O（返回解析后的最终目标）；指向 shim 或悬空链接均必须拒绝
            var symlinkTarget = "/opt/homebrew/Cellar/agy/1.0/bin/agy";
            var resolvedBySymlink = AntigravityUsageProbe.ChooseAgyMac(
                located: null,
                homeDir: "",
                isRegularFile: p => p == symlinkTarget,
                resolveFinalTarget: p => p == "/opt/homebrew/bin/agy" ? symlinkTarget : null,
                isMachO: p => p == symlinkTarget,
                isExecutable: p => p == symlinkTarget);
            Expect(resolvedBySymlink == symlinkTarget, "ChooseAgyMac resolves symlink final target");

            // symlink -> script shim 必须拒绝
            var symlinkToShim = AntigravityUsageProbe.ValidateMacBinary(
                "/opt/homebrew/bin/agy",
                isRegularFile: AntigravityUsageProbe.IsRegularFile,
                resolveFinalTarget: p => p == "/opt/homebrew/bin/agy" ? shimPath : null,
                isMachO: PosixProcessGroupRunner.IsMachOBinary,
                isExecutable: _ => true);
            Expect(symlinkToShim is null, "ValidateMacBinary rejects symlink pointing to script shim");

            // dangling symlink（解析返回 null 或目标文件不存在）必须拒绝
            var danglingMissing = Path.Combine(tempDir, "does-not-exist");
            var danglingRejectedA = AntigravityUsageProbe.ValidateMacBinary(
                "/opt/homebrew/bin/agy",
                isRegularFile: AntigravityUsageProbe.IsRegularFile,
                resolveFinalTarget: _ => null,
                isMachO: PosixProcessGroupRunner.IsMachOBinary,
                isExecutable: _ => true);
            var danglingRejectedB = AntigravityUsageProbe.ValidateMacBinary(
                "/opt/homebrew/bin/agy",
                isRegularFile: AntigravityUsageProbe.IsRegularFile,
                resolveFinalTarget: _ => danglingMissing,
                isMachO: PosixProcessGroupRunner.IsMachOBinary,
                isExecutable: _ => true);
            Expect(danglingRejectedA is null && danglingRejectedB is null,
                "ValidateMacBinary rejects dangling symlink");

            // 若当前宿主具备符号链接创建权限，追加真实文件系统符号链接（symlink->Mach-O / symlink->shim / dangling）核验
            try
            {
                var realLinkMachO = Path.Combine(tempDir, "link-macho");
                var realLinkShim = Path.Combine(tempDir, "link-shim");
                var realLinkDangling = Path.Combine(tempDir, "link-dangling");
                File.CreateSymbolicLink(realLinkMachO, validMachO);
                File.CreateSymbolicLink(realLinkShim, shimPath);
                File.CreateSymbolicLink(realLinkDangling, danglingMissing);

                Expect(AntigravityUsageProbe.ValidateMacBinary(
                    realLinkMachO,
                    AntigravityUsageProbe.IsRegularFile,
                    AntigravityUsageProbe.ResolveSymlinkFinalTarget,
                    PosixProcessGroupRunner.IsMachOBinary,
                    _ => true) == Path.GetFullPath(validMachO),
                    "real symlink to Mach-O resolves to final target");
                Expect(AntigravityUsageProbe.ValidateMacBinary(
                    realLinkShim,
                    AntigravityUsageProbe.IsRegularFile,
                    AntigravityUsageProbe.ResolveSymlinkFinalTarget,
                    PosixProcessGroupRunner.IsMachOBinary,
                    _ => true) is null,
                    "real symlink to script shim is rejected");
                Expect(AntigravityUsageProbe.ResolveSymlinkFinalTarget(realLinkDangling) is null,
                    "real dangling symlink resolves to null");
            }
            catch (Exception error) when (error is UnauthorizedAccessException or IOException)
            {
                // Windows 无符号链接权限时安全跳过真实 symlink 创建，上述逻辑测试已完整覆盖解析与拒绝路径。
            }

            // 6) 优先级：~/.local/agy/bin/agy 优先于 ~/Library/Application Support/agy/bin/agy、/opt/homebrew/bin/agy、/usr/local/bin/agy 与 located
            var p1 = Path.Combine(fakeHome, ".local", "agy", "bin", "agy");
            var p2 = Path.Combine(fakeHome, "Library", "Application Support", "agy", "bin", "agy");
            var available = new HashSet<string>(StringComparer.Ordinal) { p1, p2, "/opt/homebrew/bin/agy", "/usr/local/bin/agy", validMachO };
            var chosen1 = AntigravityUsageProbe.ChooseAgyMac(validMachO, fakeHome, available.Contains, p => available.Contains(p) ? p : null, _ => true, _ => true);
            Expect(chosen1 == p1, $"expected ~/.local/agy/bin/agy first, got {chosen1}");

            available.Remove(p1);
            var chosen2 = AntigravityUsageProbe.ChooseAgyMac(validMachO, fakeHome, available.Contains, p => available.Contains(p) ? p : null, _ => true, _ => true);
            Expect(chosen2 == p2, $"expected ~/Library/Application Support/agy/bin/agy second, got {chosen2}");

            available.Remove(p2);
            var chosen3 = AntigravityUsageProbe.ChooseAgyMac(validMachO, fakeHome, available.Contains, p => available.Contains(p) ? p : null, _ => true, _ => true);
            Expect(chosen3 == "/opt/homebrew/bin/agy", $"expected /opt/homebrew/bin/agy third, got {chosen3}");

            available.Remove("/opt/homebrew/bin/agy");
            var chosen4 = AntigravityUsageProbe.ChooseAgyMac(validMachO, fakeHome, available.Contains, p => available.Contains(p) ? p : null, _ => true, _ => true);
            Expect(chosen4 == "/usr/local/bin/agy", $"expected /usr/local/bin/agy fourth, got {chosen4}");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    /// 4. Keychain / errSecInteractionNotAllowed / keyring is locked 命中 AuthFailed（脱敏）并驱动 Store 立即进入 AuthOpen 熔断。
    private static void TestMacKeychainAuthFailureAndCircuitBreaker()
    {
        const string fakeEmail = "mac.user@secret.example";
        const string fakeToken = "ya29.mac-secret-token";

        var samples = new[]
        {
            $"Error: SecItemCopyMatching failed with errSecInteractionNotAllowed (-25308) for {fakeEmail} {fakeToken}",
            $"ERRSECINTERACTIONNOTALLOWED while reading credentials for {fakeEmail}",
            $"Error: Keyring is locked; unlock login keychain ({fakeToken})",
            $"failed to read macOS Keychain entry for {fakeEmail}",
        };

        foreach (var stderr in samples)
        {
            var outcome = AntigravityUsageProbe.ParseOutput("", stderr, exitCode: 1);
            Expect(outcome is AntigravityUsageProbe.Outcome.AuthFailed, $"must classify as AuthFailed: {stderr}");
            var msg = ((AntigravityUsageProbe.Outcome.AuthFailed)outcome).Message;
            Expect(msg == AntigravityUsageProbe.AuthFailedMessage, "must use static AuthFailedMessage");
            Expect(!msg.Contains(fakeEmail) && !msg.Contains(fakeToken), "must never leak email or token");
        }

        // JSON 非 SUCCESS 中的 Keychain 错误也立即命中 AuthFailed
        var jsonOutcome = AntigravityUsageProbe.ParseOutput(
            "{\"status\":\"ERROR\",\"error\":{\"message\":\"Keychain error: errSecInteractionNotAllowed\"}}",
            "",
            exitCode: 0);
        Expect(jsonOutcome is AntigravityUsageProbe.Outcome.AuthFailed, "JSON error with errSecInteractionNotAllowed -> AuthFailed");

        // 驱动 AntigravityUsageStore：单次 Keychain AuthFailed 立即进入 AuthOpen 熔断
        var now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var calls = 0;
        var store = new AntigravityUsageStore(restore: false)
        {
            Clock = () => now,
            IsShown = () => true,
            IsDetected = () => true,
            IsConnected = () => true,
            SurfaceOpen = () => true,
            PollInterval = () => TimeSpan.FromMinutes(15),
            Fetcher = _ =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(AntigravityUsageProbe.ParseOutput("", "errSecInteractionNotAllowed", 1));
            },
        };

        store.KickRefresh();
        store.InFlightTask?.Wait(TimeSpan.FromSeconds(5));
        var until = DateTime.UtcNow.AddSeconds(5);
        while (store.Loading && DateTime.UtcNow < until) Thread.Sleep(10);

        Expect(calls == 1, "first KickRefresh invoked probe once");
        Expect(store.Circuit == AntigravityUsageStore.CircuitState.AuthOpen,
            $"Keychain AuthFailed must trip AuthOpen immediately (got {store.Circuit})");
        Expect(store.ErrorCaption == AntigravityUsageProbe.AuthFailedMessage, "ErrorCaption set to static AuthFailedMessage");

        // 后续后台轮询与网络恢复均不得解除 AuthOpen
        store.NotifyWakeOrNetworkRecovery(networkRecovered: true);
        Expect(store.Circuit == AntigravityUsageStore.CircuitState.AuthOpen, "network recovery must not clear AuthOpen");
        now = now.AddMinutes(30);
        store.KickRefresh();
        Expect(calls == 1, "AuthOpen blocks subsequent background KickRefresh");

        // BridgeApi.AntigravityReason 对 AuthFailedMessage 映射为简短可读 "auth_failed"（不被 SafeCaption 折为 "(other)"）
        Expect(BridgeApi.AntigravityReason(store, probeEnabled: true) == "auth_failed",
            $"BridgeApi.AntigravityReason maps AuthFailedMessage to 'auth_failed' (got '{BridgeApi.AntigravityReason(store, true)}')");
        Expect(BridgeApi.AntigravityReason(store, probeEnabled: false) == "PlatformUnsupported",
            "BridgeApi.AntigravityReason returns PlatformUnsupported when probe disabled");
    }

    /// 5. PosixProcessGroupRunner Darwin 常量、pgid <= 0 护栏、SIGTERM->400ms->SIGKILL 升级、DecodeWaitStatus 与 ReadBounded。
    private static void TestPosixProcessGroupRunnerGuardsAndWaitStatus()
    {
        // Darwin 精确常量核对（尤其 SIGCONT == 19 非 Linux 18）
        Expect(PosixProcessGroupRunner.LibSystem == "/usr/lib/libSystem.B.dylib", "LibSystem exact path");
        Expect(PosixProcessGroupRunner.POSIX_SPAWN_SETPGROUP == 0x0002, "POSIX_SPAWN_SETPGROUP");
        Expect(PosixProcessGroupRunner.POSIX_SPAWN_START_SUSPENDED == 0x0080, "POSIX_SPAWN_START_SUSPENDED");
        Expect(PosixProcessGroupRunner.POSIX_SPAWN_CLOEXEC_DEFAULT == 0x4000, "POSIX_SPAWN_CLOEXEC_DEFAULT");
        Expect(PosixProcessGroupRunner.SpawnFlags == 0x4082, "SpawnFlags combines all 3 flags");
        Expect(PosixProcessGroupRunner.O_RDONLY == 0, "O_RDONLY");
        Expect(PosixProcessGroupRunner.F_SETFD == 2, "F_SETFD");
        Expect(PosixProcessGroupRunner.FD_CLOEXEC == 1, "FD_CLOEXEC");
        Expect(PosixProcessGroupRunner.F_DUPFD_CLOEXEC == 67, "F_DUPFD_CLOEXEC");
        Expect(PosixProcessGroupRunner.SIGTERM == 15, "SIGTERM");
        Expect(PosixProcessGroupRunner.SIGKILL == 9, "SIGKILL");
        Expect(PosixProcessGroupRunner.SIGCONT == 19, "Darwin SIGCONT == 19 (not Linux 18)");
        Expect(PosixProcessGroupRunner.WNOHANG == 1, "WNOHANG");
        Expect(PosixProcessGroupRunner.EINTR == 4, "EINTR");
        Expect(PosixProcessGroupRunner.ECHILD == 10, "ECHILD");
        Expect(PosixProcessGroupRunner.X_OK == 1, "X_OK");

        // pgid <= 0 强杀护栏：严禁触发底层 kill
        foreach (var badPgid in new[] { 0, -1, -42, int.MinValue })
        {
            Expect(!PosixProcessGroupRunner.ShouldKillProcessGroup(badPgid), $"ShouldKillProcessGroup({badPgid}) must be false");
            var killInvoked = 0;
            var ok = PosixProcessGroupRunner.TryKillProcessGroup(badPgid, PosixProcessGroupRunner.SIGKILL, (_, _) =>
            {
                killInvoked++;
                return 0;
            });
            Expect(!ok && killInvoked == 0, $"TryKillProcessGroup({badPgid}) must never invoke kill");

            PosixProcessGroupRunner.TerminateGroupAndReap(
                badPgid,
                (_, _) => { killInvoked++; return 0; },
                (_, _) => { killInvoked++; return (0, 0, 0); },
                _ => { killInvoked++; });
            Expect(killInvoked == 0, $"TerminateGroupAndReap({badPgid}) must never invoke kill/wait/sleep");
        }

        // SIGTERM 优雅退出路径：leader 在 400ms 内退出且进程组已空（kill(-pid, 0) != 0）则不发送 SIGKILL
        var termSignals = new List<(int Target, int Sig)>();
        var termChecks = 0;
        var sleptMs = 0;
        PosixProcessGroupRunner.TerminateGroupAndReap(
            pid: 4321,
            killFn: (target, sig) =>
            {
                termSignals.Add((target, sig));
                return sig == 0 ? -1 : 0; // sig == 0 返回 -1（ESRCH）表示进程组已空
            },
            waitPidFn: (p, opt) =>
            {
                Expect(p == 4321 && opt == PosixProcessGroupRunner.WNOHANG, "graceful path polls with WNOHANG");
                termChecks++;
                return termChecks >= 2 ? (4321, 0, 0) : (0, 0, 0);
            },
            sleepMs: ms => sleptMs += ms);
        Expect(termSignals.Count == 2
            && termSignals[0] == (-4321, PosixProcessGroupRunner.SIGTERM)
            && termSignals[1] == (-4321, 0),
            "graceful exit sends SIGTERM then probes kill(-pid, 0) and skips SIGKILL when group empty");
        Expect(sleptMs == 25, $"expected 1 poll sleep of 25ms, got {sleptMs}");

        // Blocker 1 回归：leader 响应 SIGTERM 退出并已由 WNOHANG 回收，但抗 SIGTERM 的孙进程仍存活（kill(-pid, 0) == 0）
        // -> 必须走完 400ms grace 后升级发送 kill(-pid, SIGKILL)，且 leader 已回收不再调用阻塞 waitpid(0)！
        var stubbornSignals = new List<(int Target, int Sig)>();
        var stubbornWaitCalls = 0;
        var stubbornBlockingWaitCalls = 0;
        var stubbornSlept = 0;
        PosixProcessGroupRunner.TerminateGroupAndReap(
            pid: 6789,
            killFn: (target, sig) =>
            {
                stubbornSignals.Add((target, sig));
                return 0; // sig == 0 始终返回 0：孙进程抗 SIGTERM 仍存活
            },
            waitPidFn: (p, opt) =>
            {
                Expect(p == 6789, "waitpid targets child pid");
                stubbornWaitCalls++;
                if (opt == 0) stubbornBlockingWaitCalls++;
                return (6789, 0, 0); // 第一次 WNOHANG 即回收 leader
            },
            sleepMs: ms => stubbornSlept += ms);
        Expect(stubbornSlept == 400, $"stubborn grandchild waits full 400ms grace before SIGKILL (got {stubbornSlept})");
        Expect(stubbornSignals[0] == (-6789, PosixProcessGroupRunner.SIGTERM), "starts with SIGTERM");
        Expect(stubbornSignals[^1] == (-6789, PosixProcessGroupRunner.SIGKILL), "escalates to SIGKILL when grandchild survives");
        Expect(stubbornWaitCalls == 1 && stubbornBlockingWaitCalls == 0,
            $"leader already reaped via WNOHANG must not call blocking waitpid(0) (total={stubbornWaitCalls}, blocking={stubbornBlockingWaitCalls})");

        // Blocker 2 回归：正常退出零延迟清扫同组残留孙进程（受 ShouldKillProcessGroup 守门）
        var sweepSignals = new List<(int Target, int Sig)>();
        PosixProcessGroupRunner.SweepResidualProcessGroupOnExit(7777, (t, s) => { sweepSignals.Add((t, s)); return 0; });
        Expect(sweepSignals.Count == 1 && sweepSignals[0] == (-7777, PosixProcessGroupRunner.SIGKILL),
            "normal exit sweep immediately sends kill(-pid, SIGKILL)");
        sweepSignals.Clear();
        PosixProcessGroupRunner.SweepResidualProcessGroupOnExit(0, (t, s) => { sweepSignals.Add((t, s)); return 0; });
        PosixProcessGroupRunner.SweepResidualProcessGroupOnExit(-1, (t, s) => { sweepSignals.Add((t, s)); return 0; });
        Expect(sweepSignals.Count == 0, "normal exit sweep obeys ShouldKillProcessGroup(pgid <= 0)");

        // SIGTERM 无效升级路径：轮询满 400ms -> 发 kill(-pid, SIGKILL) -> 阻塞 waitpid(0) 重试 EINTR 直至回收
        var escSignals = new List<(int Target, int Sig)>();
        var escSlept = 0;
        var blockingCalls = 0;
        PosixProcessGroupRunner.TerminateGroupAndReap(
            pid: 5678,
            killFn: (target, sig) => { escSignals.Add((target, sig)); return 0; },
            waitPidFn: (p, opt) =>
            {
                Expect(p == 5678, "waitpid targets child pid");
                if (opt == PosixProcessGroupRunner.WNOHANG) return (0, 0, 0);
                Expect(opt == 0, "post-SIGKILL uses blocking waitpid(0)");
                blockingCalls++;
                // 前两次返回 EINTR，第 3 次回收成功
                return blockingCalls < 3
                    ? (-1, 0, PosixProcessGroupRunner.EINTR)
                    : (5678, PosixProcessGroupRunner.SIGKILL, 0);
            },
            sleepMs: ms => escSlept += ms);
        Expect(escSlept == 400, $"escalation polls full 400ms grace (got {escSlept})");
        Expect(escSignals.Count == 2
            && escSignals[0] == (-5678, PosixProcessGroupRunner.SIGTERM)
            && escSignals[1] == (-5678, PosixProcessGroupRunner.SIGKILL),
            "escalation sends SIGTERM then SIGKILL to -pid");
        Expect(blockingCalls == 3, $"blocking waitpid retries EINTR until reaped (got {blockingCalls})");

        // DecodeWaitStatus：正常退出、信号终止、带 core dump 位、暂停态
        var exit0 = PosixProcessGroupRunner.DecodeWaitStatus(0 << 8);
        Expect(exit0.ExitedNormally && exit0.ExitCode == 0 && exit0.TerminatingSignal is null && !exit0.Stopped, "exit 0 decoded");
        var exit7 = PosixProcessGroupRunner.DecodeWaitStatus(7 << 8);
        Expect(exit7.ExitedNormally && exit7.ExitCode == 7 && exit7.TerminatingSignal is null && !exit7.Stopped, "exit 7 decoded");
        var exit255 = PosixProcessGroupRunner.DecodeWaitStatus(255 << 8);
        Expect(exit255.ExitedNormally && exit255.ExitCode == 255, "exit 255 decoded");

        var sigKill = PosixProcessGroupRunner.DecodeWaitStatus(PosixProcessGroupRunner.SIGKILL);
        Expect(!sigKill.ExitedNormally && sigKill.TerminatingSignal == 9 && sigKill.ExitCode == 137 && !sigKill.Stopped,
            "SIGKILL decoded as signal 9 / exitCode 137");
        var sigTerm = PosixProcessGroupRunner.DecodeWaitStatus(PosixProcessGroupRunner.SIGTERM);
        Expect(!sigTerm.ExitedNormally && sigTerm.TerminatingSignal == 15 && sigTerm.ExitCode == 143 && !sigTerm.Stopped,
            "SIGTERM decoded as signal 15 / exitCode 143");
        var sigSegvCore = PosixProcessGroupRunner.DecodeWaitStatus(0x80 | 11);
        Expect(!sigSegvCore.ExitedNormally && sigSegvCore.TerminatingSignal == 11 && sigSegvCore.ExitCode == 139,
            "SIGSEGV with core dump bit decoded as signal 11 / exitCode 139");

        var stopped = PosixProcessGroupRunner.DecodeWaitStatus((PosixProcessGroupRunner.SIGCONT << 8) | 0x7F);
        Expect(!stopped.ExitedNormally && stopped.Stopped && stopped.TerminatingSignal == 19,
            "WIFSTOPPED decoded cleanly");

        // ReadBounded：超过 maxBytes 截断且完整 drain 底层流
        var payload = Encoding.UTF8.GetBytes(new string('A', 500) + new string('B', 500));
        using var ms = new MemoryStream(payload);
        var bounded = PosixProcessGroupRunner.ReadBounded(ms, new UTF8Encoding(false), maxBytes: 128);
        Expect(bounded.Length == 128 && bounded.All(c => c == 'A'), $"ReadBounded keeps first 128 bytes (got {bounded.Length})");
        Expect(ms.Position == payload.Length, "ReadBounded drains remaining bytes past maxBytes to EOF");
    }

    /// 6. fail-closed：隔离目录创建失败时绝不回退真实 HOME，0 次拉起子进程；正常执行后清理临时隔离目录。
    private static void TestMacIsolationFailClosedAndCleanup()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "limen-b2-iso-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var fakeBinary = Path.Combine(tempDir, "agy-macho");
            File.WriteAllBytes(fakeBinary, [0xCF, 0xFA, 0xED, 0xFE, 0x00, 0x00]);

            // (a) isoBaseDirectory 指向一个已存在的普通文件，导致 Directory.CreateDirectory 必然抛出 IOException
            var blockingFile = Path.Combine(tempDir, "not-a-directory");
            File.WriteAllText(blockingFile, "block");

            var spawnCount = 0;
            var failClosed = AntigravityUsageProbe.ExecuteMacProbe(
                locate: () => fakeBinary,
                isoBaseDirectory: () => blockingFile,
                readEnv: _ => "/Users/real-mac-user",
                runCapture: (_, _, _, _, _, _) =>
                {
                    spawnCount++;
                    return new PosixProcessGroupRunner.CaptureOutput("", "", 0, false, false);
                },
                isRegularFile: AntigravityUsageProbe.IsRegularFile,
                resolveFinalTarget: p => p,
                isMachO: PosixProcessGroupRunner.IsMachOBinary,
                isExecutable: _ => true,
                ct: CancellationToken.None);

            Expect(spawnCount == 0, "fail-closed MUST NOT spawn child when isolation dir creation fails");
            Expect(failClosed is AntigravityUsageProbe.Outcome.TransientFailed { Message: AntigravityUsageProbe.NoResponseMessage },
                $"fail-closed returns TransientFailed(NoResponseMessage), got {failClosed}");

            // (b) 正常路径：校验 args、cwd、7 隔离键、5 防御键、以及 finally 清理 <guid> 目录
            var isoBase = Path.Combine(tempDir, "iso-base");
            string? observedCwd = null;
            IReadOnlyList<string>? observedArgs = null;
            IReadOnlyDictionary<string, string>? observedEnv = null;

            const string okJson = """
            {
              "status": "SUCCESS",
              "command": {
                "name": "usage",
                "data": {
                  "groups": [
                    {
                      "buckets": [
                        { "id": "gemini-5h", "remaining_fraction": 0.75, "reset_time": "2026-12-08T00:00:00Z" }
                      ]
                    }
                  ]
                }
              }
            }
            """;

            var okOutcome = AntigravityUsageProbe.ExecuteMacProbe(
                locate: () => fakeBinary,
                isoBaseDirectory: () => isoBase,
                readEnv: k => k switch
                {
                    "HOME" => "/Users/real-mac-user",
                    "GEMINI_API_KEY" => "secret-never-pass",
                    "HTTPS_PROXY" => "http://127.0.0.1:7890",
                    _ => null,
                },
                runCapture: (exe, args, cwd, env, timeout, _) =>
                {
                    Expect(exe == fakeBinary, "resolved binary passed to runner");
                    Expect(Directory.Exists(cwd), "isolated cwd exists while running");
                    observedCwd = cwd;
                    observedArgs = args;
                    observedEnv = env;
                    return new PosixProcessGroupRunner.CaptureOutput(okJson, "", 0, false, false);
                },
                isRegularFile: AntigravityUsageProbe.IsRegularFile,
                resolveFinalTarget: p => p,
                isMachO: PosixProcessGroupRunner.IsMachOBinary,
                isExecutable: _ => true,
                ct: CancellationToken.None);

            Expect(okOutcome is AntigravityUsageProbe.Outcome.Success, $"expected Success, got {okOutcome}");
            Expect(observedArgs is not null && observedArgs.SequenceEqual(["usage", "--json"]), "exact args usage --json");
            Expect(observedCwd is not null && observedEnv is not null, "captured cwd and env");
            foreach (var key in AntigravityUsageProbe.MacIsolatedKeys)
            {
                Expect(observedEnv![key] == observedCwd, $"runtime env {key} equals isolated cwd");
            }
            Expect(!observedEnv!.ContainsKey("GEMINI_API_KEY"), "runtime env strips GEMINI_API_KEY");
            Expect(observedEnv["HTTPS_PROXY"] == "http://127.0.0.1:7890", "runtime env keeps HTTPS_PROXY");
            Expect(observedEnv["BROWSER"] == "/usr/bin/true", "runtime env sets BROWSER=/usr/bin/true");
            Expect(!Directory.Exists(observedCwd!), "finally removes temporary <guid> isolation directory");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    /// 7. Windows 既有 7 件套隔离与 5 防线 0 回归校验。
    private static void TestWindowsSevenPieceAndFiveDefensesZeroRegression()
    {
        Expect(AntigravityUsageProbe.IsolatedKeys.SequenceEqual([
            "USERPROFILE", "HOME", "LOCALAPPDATA", "APPDATA", "TEMP", "TMP", "ANTIGRAVITY_GEMINI_DIR",
        ]), "Windows IsolatedKeys unchanged");

        var winIso = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "limen-b2-win-iso-" + Guid.NewGuid().ToString("N")));
        var winEnv = AntigravityUsageProbe.BuildEnvironment(winIso, key => key switch
        {
            "SystemRoot" => @"C:\Windows",
            "USERPROFILE" => @"C:\Users\RealUser",
            "HOMEDRIVE" => "C:",
            "HOMEPATH" => @"\Users\RealUser",
            "GEMINI_API_KEY" => "secret-win-key",
            _ => null,
        });
        foreach (var key in AntigravityUsageProbe.IsolatedKeys)
        {
            Expect(winEnv.TryGetValue(key, out var val) && val.StartsWith(winIso, StringComparison.OrdinalIgnoreCase),
                $"Windows isolated key {key} remains under winIso");
        }
        Expect(!winEnv.ContainsKey("HOMEDRIVE") && !winEnv.ContainsKey("HOMEPATH") && !winEnv.ContainsKey("GEMINI_API_KEY"),
            "Windows BuildEnvironment still strips HOMEDRIVE/HOMEPATH/secrets");
        Expect(winEnv["BROWSER"].EndsWith("hostname.exe", StringComparison.OrdinalIgnoreCase),
            "Windows BROWSER still points to hostname.exe");
        Expect(winEnv["AGY_CLI_DISABLE_AUTO_UPDATE"] == "true"
            && winEnv["AGY_CLI_NONINTERACTIVE_HEADLESS"] == "true"
            && winEnv["NUNTIA_SKIP_HOOKS"] == "1"
            && winEnv["MEMORIA_SKIP_HOOKS"] == "1",
            "Windows forced defense variables unchanged");
        Expect(AntigravityUsageProbe.ChooseAgy(@"C:\fake\agy.cmd", "", _ => false) is null,
            "Windows ChooseAgy still rejects .cmd");
        Expect(AntigravityUsageStore.ManualProbeFloor == TimeSpan.FromSeconds(60),
            "ManualProbeFloor remains 60s");
        Expect(AntigravityUsageStore.TransientFailureThreshold == 2,
            "TransientFailureThreshold remains 2");
    }
}
