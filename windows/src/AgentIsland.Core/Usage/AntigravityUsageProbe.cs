using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using AgentIsland.Core;
using AgentIsland.Model;

namespace AgentIsland.Usage;

/// Windows 与 macOS 上通过原生 `agy usage --json` 读取 Antigravity 4 桶额度（Gemini 5h/Weekly + 3P 5h/Weekly）。
///
/// 安全硬防线：
/// 1. 七件套完整空目录隔离：白名单构造环境，严禁透传真实 HOME/USERPROFILE/TMPDIR/XDG_*/ANTIGRAVITY_GEMINI_DIR 等；
///    隔离目录创建失败即 fail-closed 放弃启动，绝不回退真实环境。
/// 2. Windows 走原子 Job Object（KILL_ON_JOB_CLOSE），macOS 走 POSIX 进程组 posix_spawn（独立 pgid + 挂起态登记 OwnProcesses +
///    FD_CLOEXEC + stdin=/dev/null + 超时/取消整组 SIGTERM->400ms->SIGKILL）；强制注入 BROWSER/禁用自更新/非交互无头/禁用 Hook，
///    不经 shell，仅接受原生二进制（Windows .exe / macOS Mach-O），25s 超时。
/// 3. 1970 epoch 归一化（<= 1970-01-02T00:00:00Z 置为 null）与严格脱敏（绝不返回或记录原始 stderr/邮箱/token）。
public static class AntigravityUsageProbe
{
    /// 找不到原生 agy.exe。
    public const string NotInstalledMessage = "Install Antigravity CLI (agy) to see quota";

    /// 旧版 agy 不支持 usage --json。
    public const string UnsupportedVersionMessage = "Update Antigravity CLI (agy) to see quota";

    /// 登录态失效或未登录（中性文案，不含原始 stderr/邮箱/token）。
    public const string AuthFailedMessage = "Sign in to Antigravity again to refresh quota";

    /// 通用瞬态失败（断网、非零退出码、JSON 损坏等）。
    public const string NoResponseMessage = "Antigravity quota unavailable right now";

    /// 单次探测超时。
    public const string TimeoutMessage = "Antigravity quota check timed out";

    /// 断网暂停。
    public const string OfflineMessage = "Offline — Antigravity quota paused";

    /// Mac 端暂未启用。
    public const string MacNotEnabledMessage = "Antigravity quota is not enabled on Mac yet";

    /// 1970 epoch 归一化阈值：<= 1970-01-02T00:00:00Z 视为无效/未启动窗口（如 3p-5h 满额返回 1970-01-01T00:00:00Z）。
    internal static readonly DateTimeOffset EpochFloor = new(1970, 1, 2, 0, 0, 0, TimeSpan.Zero);

    /// 单次探测总超时上限（实测正常 11–14s，断网 7.8s）。
    internal static TimeSpan Budget { get; set; } = TimeSpan.FromSeconds(25);

    /// 探测结果分类。所有错误文案均为脱敏后的预定义静态常量。
    public abstract record Outcome
    {
        public sealed record Success(AntigravityQuotaSnapshot Snapshot) : Outcome;
        public sealed record NotInstalled : Outcome;
        public sealed record Unsupported : Outcome;
        public sealed record AuthFailed(string Message) : Outcome;
        public sealed record TransientFailed(string Message) : Outcome;
        public sealed record PlatformUnsupported : Outcome;
        /// 本次探测被取消或因单飞锁被跳过：不计入失败，不改熔断态。
        public sealed record Skipped : Outcome;
    }

    // 严格白名单：仅保留系统运行、网络代理与 TLS 证书变量；
    // 严禁透传真实 USERPROFILE / HOME / HOMEDRIVE / HOMEPATH / LOCALAPPDATA / APPDATA / TEMP / TMP / ANTIGRAVITY_GEMINI_DIR。
    private static readonly string[] KeptEnvironment =
    [
        "SystemRoot", "windir", "PATH", "PATHEXT", "ComSpec", "SystemDrive",
        "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432",
        "CommonProgramFiles", "CommonProgramFiles(x86)", "OS",
        "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER", "PROCESSOR_LEVEL", "PROCESSOR_REVISION",
        "NUMBER_OF_PROCESSORS", "COMPUTERNAME", "USERNAME", "USERDOMAIN",
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
        "http_proxy", "https_proxy", "all_proxy", "no_proxy",
        "NODE_EXTRA_CA_CERTS", "SSL_CERT_FILE", "SSL_CERT_DIR", "REQUESTS_CA_BUNDLE",
    ];

    // 七件套隔离环境变量名（Windows）。
    internal static readonly string[] IsolatedKeys =
    [
        "USERPROFILE",
        "HOME",
        "LOCALAPPDATA",
        "APPDATA",
        "TEMP",
        "TMP",
        "ANTIGRAVITY_GEMINI_DIR",
    ];

    // macOS 严格环境变量白名单：仅保留基础运行、区域、网络代理与 TLS 证书变量；
    // 严禁透传真实 HOME / TMPDIR / XDG_* / GEMINI_API_KEY / AGY_ADC_AUTH / SSH_* / TERM 等。
    private static readonly string[] MacKeptEnvironment =
    [
        "PATH", "LANG", "LC_ALL", "LC_CTYPE", "TZ",
        "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY",
        "http_proxy", "https_proxy", "all_proxy", "no_proxy",
        "NODE_EXTRA_CA_CERTS", "SSL_CERT_FILE", "SSL_CERT_DIR", "REQUESTS_CA_BUNDLE",
    ];

    // macOS POSIX 隔离七件套环境变量名。
    internal static readonly string[] MacIsolatedKeys =
    [
        "HOME",
        "TMPDIR",
        "XDG_CONFIG_HOME",
        "XDG_DATA_HOME",
        "XDG_CACHE_HOME",
        "XDG_STATE_HOME",
        "ANTIGRAVITY_GEMINI_DIR",
    ];

    private static readonly string[] MacUsageArguments = ["usage", "--json"];

    // 硬防线 2 固定注入的防御变量（BROWSER 单独按系统目录拼装）。
    private static readonly (string Name, string Value)[] ForcedDefenseEnvironment =
    [
        ("AGY_CLI_DISABLE_AUTO_UPDATE", "true"),
        ("AGY_CLI_NONINTERACTIVE_HEADLESS", "true"),
        ("NUNTIA_SKIP_HOOKS", "1"),
        ("MEMORIA_SKIP_HOOKS", "1"),
    ];

    private static readonly string[] UnsupportedPatterns =
    [
        "unknown command \"usage\"",
        "unknown command 'usage'",
        "unknown subcommand",
        "unrecognized subcommand",
        "invalid command \"usage\"",
        "command not found: usage",
    ];

    private static readonly string[] AuthFailurePatterns =
    [
        "unauthenticated",
        "unauthorized",
        "not logged in",
        "not signed in",
        "login required",
        "authentication required",
        "invalid_grant",
        "token expired",
        "credentials not found",
        "no credentials",
        "re-authenticate",
        "please login",
        "please sign in",
        "status 401",
        "http 401",
        "code 401",
        "status 403",
        "http 403",
        " 401 ",
        " 403 ",
        "errsecinteractionnotallowed",
        "keyring is locked",
        "keychain",
    ];

    // MARK: - Test seams

    /// 原生 agy 二进制路径；找不到返回 null。先直接查默认原生路径，避免无谓触发 CLILocator 全量扫描。
    internal static Func<string?> Locate { get; set; } = DefaultLocate;

    private static string? DefaultLocate()
    {
        if (OperatingSystem.IsMacOS()) return DefaultLocateMac();
        var localAppData = IslandPaths.LocalAppData;
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var native = Path.Combine(localAppData, "agy", "bin", "agy.exe");
            if (File.Exists(native)) return native;
        }
        return ChooseAgy(Trigger.CLILocator.PathFor(DisplayProvider.Antigravity), localAppData, File.Exists);
    }

    [SupportedOSPlatform("macos")]
    internal static string? DefaultLocateMac()
    {
        var home = IslandPaths.Home;
        if (ChooseAgyMac(
                located: null,
                home,
                IsRegularFile,
                ResolveSymlinkFinalTarget,
                PosixProcessGroupRunner.IsMachOBinary,
                PosixProcessGroupRunner.HasExecutePermission) is { } standard)
        {
            return standard;
        }
        return ChooseAgyMac(
            Trigger.CLILocator.PathFor(TriggerTool.Antigravity),
            home,
            IsRegularFile,
            ResolveSymlinkFinalTarget,
            PosixProcessGroupRunner.IsMachOBinary,
            PosixProcessGroupRunner.HasExecutePermission);
    }

    /// 隔离临时目录的父目录（Windows: %LOCALAPPDATA%\Limen\cache\agy-usage-iso；macOS: ~/Library/Caches/Limen/agy-usage-iso）。
    internal static Func<string> IsoBaseDirectory { get; set; } =
        () => Path.Combine(IslandPaths.CacheDir, "agy-usage-iso");

    /// 仅接受原生 .exe（拒绝 .cmd / .bat / .ps1）。优先检查标准安装路径 %LOCALAPPDATA%\agy\bin\agy.exe。
    internal static string? ChooseAgy(string? located, string localAppData, Func<string, bool> exists)
    {
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var native = Path.Combine(localAppData, "agy", "bin", "agy.exe");
            if (exists(native)) return native;
        }
        if (string.IsNullOrWhiteSpace(located)) return null;
        if (!located.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        return exists(located) ? located : null;
    }

    /// macOS 原生 agy 解析：仅接受绝对路径、解析符号链接最终目标、常规文件 + 真实 Mach-O 二进制 + X_OK 可执行位。
    /// 查找顺序：~/.local/agy/bin/agy -> ~/Library/Application Support/agy/bin/agy -> /opt/homebrew/bin/agy -> /usr/local/bin/agy -> located。
    internal static string? ChooseAgyMac(
        string? located,
        string homeDir,
        Func<string, bool> isRegularFile,
        Func<string, string?> resolveFinalTarget,
        Func<string, bool> isMachO,
        Func<string, bool> isExecutable)
    {
        var candidates = new List<string>(5);
        if (!string.IsNullOrWhiteSpace(homeDir))
        {
            candidates.Add(Path.Combine(homeDir, ".local", "agy", "bin", "agy"));
            candidates.Add(Path.Combine(homeDir, "Library", "Application Support", "agy", "bin", "agy"));
        }
        candidates.Add("/opt/homebrew/bin/agy");
        candidates.Add("/usr/local/bin/agy");
        if (!string.IsNullOrWhiteSpace(located))
        {
            candidates.Add(located);
        }

        foreach (var candidate in candidates)
        {
            if (ValidateMacBinary(candidate, isRegularFile, resolveFinalTarget, isMachO, isExecutable) is { } valid)
            {
                return valid;
            }
        }
        return null;
    }

    internal static string? ValidateMacBinary(
        string? candidate,
        Func<string, bool> isRegularFile,
        Func<string, string?> resolveFinalTarget,
        Func<string, bool> isMachO,
        Func<string, bool> isExecutable)
    {
        if (string.IsNullOrWhiteSpace(candidate) || !IsAbsolutePath(candidate)) return null;
        var resolved = resolveFinalTarget(candidate);
        if (string.IsNullOrWhiteSpace(resolved) || !IsAbsolutePath(resolved)) return null;
        if (!isRegularFile(resolved)) return null;
        if (!isMachO(resolved)) return null;
        if (!isExecutable(resolved)) return null;
        return resolved;
    }

    internal static bool IsAbsolutePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (OperatingSystem.IsMacOS()) return path.StartsWith('/');
        return Path.IsPathFullyQualified(path) || path.StartsWith('/');
    }

    internal static bool IsRegularFile(string path)
    {
        try
        {
            return File.Exists(path) && !Directory.Exists(path);
        }
        catch
        {
            return false;
        }
    }

    internal static string? ResolveSymlinkFinalTarget(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            var resolved = target is not null ? target.FullName : info.FullName;
            if (Directory.Exists(resolved) || !File.Exists(resolved)) return null;
            return resolved;
        }
        catch
        {
            return null;
        }
    }

    private static readonly SemaphoreSlim SingleFlight = new(1, 1);

    /// 执行一次隔离探测。Windows 走 Job Object，macOS 走 POSIX 进程组；其他平台安全降级为 PlatformUnsupported；绝不抛出未捕获异常。
    public static Task<Outcome> Fetch(CancellationToken ct = default)
    {
        if (OperatingSystem.IsWindows()) return FetchWindowsAsync(ct);
        if (OperatingSystem.IsMacOS()) return FetchMacAsync(ct);
        return Task.FromResult<Outcome>(new Outcome.PlatformUnsupported());
    }

    [SupportedOSPlatform("macos")]
    private static async Task<Outcome> FetchMacAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return new Outcome.Skipped();
        bool entered;
        try
        {
            entered = await SingleFlight.WaitAsync(0, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new Outcome.Skipped();
        }
        if (!entered)
        {
            return new Outcome.Skipped();
        }
        try
        {
            return await Task.Run(() => RunMac(ct), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            return new Outcome.TransientFailed(NoResponseMessage);
        }
        finally
        {
            SingleFlight.Release();
        }
    }

    [SupportedOSPlatform("macos")]
    private static Outcome RunMac(CancellationToken ct) =>
        ExecuteMacProbe(
            Locate,
            IsoBaseDirectory,
            Environment.GetEnvironmentVariable,
            (exe, args, cwd, env, timeout, token) => PosixProcessGroupRunner.RunCapture(exe, args, cwd, env, timeout, token),
            IsRegularFile,
            ResolveSymlinkFinalTarget,
            PosixProcessGroupRunner.IsMachOBinary,
            PosixProcessGroupRunner.HasExecutePermission,
            ct);

    /// macOS 隔离探测核心执行流（可跨平台离线单测 fail-closed 隔离目录创建失败、环境构造与清理）。
    internal static Outcome ExecuteMacProbe(
        Func<string?> locate,
        Func<string> isoBaseDirectory,
        Func<string, string?> readEnv,
        Func<string, IReadOnlyList<string>, string, IReadOnlyDictionary<string, string>, TimeSpan, CancellationToken, PosixProcessGroupRunner.CaptureOutput?> runCapture,
        Func<string, bool> isRegularFile,
        Func<string, string?> resolveFinalTarget,
        Func<string, bool> isMachO,
        Func<string, bool> isExecutable,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return new Outcome.Skipped();
        var resolved = ValidateMacBinary(locate(), isRegularFile, resolveFinalTarget, isMachO, isExecutable);
        if (resolved is null)
        {
            return new Outcome.NotInstalled();
        }

        string? isoRoot;
        try
        {
            isoRoot = CreateMacIsolationRoot(isoBaseDirectory());
        }
        catch
        {
            // 硬防线 1：隔离目录创建失败必须 fail-closed，绝不回退真实 HOME！
            return new Outcome.TransientFailed(NoResponseMessage);
        }

        try
        {
            var env = BuildMacEnvironment(isoRoot, readEnv);
            var captured = runCapture(resolved, MacUsageArguments, isoRoot, env, Budget, ct);
            if (captured is null) return new Outcome.TransientFailed(NoResponseMessage);
            if (captured.Cancelled) return new Outcome.Skipped();
            if (captured.TimedOut) return new Outcome.TransientFailed(TimeoutMessage);
            return ParseOutput(captured.Stdout, captured.Stderr, captured.ExitCode);
        }
        catch
        {
            return new Outcome.TransientFailed(NoResponseMessage);
        }
        finally
        {
            TryDeleteDirectory(isoRoot);
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task<Outcome> FetchWindowsAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return new Outcome.Skipped();
        bool entered;
        try
        {
            entered = await SingleFlight.WaitAsync(0, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new Outcome.Skipped();
        }
        if (!entered)
        {
            return new Outcome.Skipped();
        }
        try
        {
            return await Task.Run(() => RunWindows(ct), CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            return new Outcome.TransientFailed(NoResponseMessage);
        }
        finally
        {
            SingleFlight.Release();
        }
    }

    [SupportedOSPlatform("windows")]
    private static Outcome RunWindows(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return new Outcome.Skipped();
        var path = Locate();
        if (string.IsNullOrWhiteSpace(path)
            || !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            || !File.Exists(path))
        {
            return new Outcome.NotInstalled();
        }

        string? isoRoot = null;
        try
        {
            isoRoot = CreateIsolationRoot(IsoBaseDirectory());
        }
        catch
        {
            // 硬防线 1：隔离目录创建失败必须 fail-closed，绝不回退真实环境！
            return new Outcome.TransientFailed(NoResponseMessage);
        }

        try
        {
            var start = BuildStartInfo(path, isoRoot, Environment.GetEnvironmentVariable);
            var captured = WindowsJobProcess.RunCapture(start, Budget, singleProcess: false, ct: ct);
            if (captured is null) return new Outcome.TransientFailed(NoResponseMessage);
            if (captured.Cancelled) return new Outcome.Skipped();
            if (captured.TimedOut) return new Outcome.TransientFailed(TimeoutMessage);
            return ParseOutput(captured.Stdout, captured.Stderr, captured.ExitCode);
        }
        catch
        {
            return new Outcome.TransientFailed(NoResponseMessage);
        }
        finally
        {
            TryDeleteDirectory(isoRoot);
        }
    }

    /// 创建 macOS 独立空隔离目录（<baseDirectory>/<guid>）。任一步失败直接抛出，调用方必须 fail-closed 绝不回退真实 HOME。
    internal static string CreateMacIsolationRoot(string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            throw new ArgumentException("Isolation base directory cannot be empty.", nameof(baseDirectory));
        }
        var isoRoot = Path.GetFullPath(Path.Combine(baseDirectory, Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(isoRoot);
        return isoRoot;
    }

    /// 创建七件套隔离根目录及其子目录结构（Windows）。任一步失败直接抛出，调用方必须 fail-closed。
    internal static string CreateIsolationRoot(string baseDirectory)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            throw new ArgumentException("Isolation base directory cannot be empty.", nameof(baseDirectory));
        }
        var isoRoot = Path.GetFullPath(Path.Combine(baseDirectory, Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(isoRoot);
        Directory.CreateDirectory(Path.Combine(isoRoot, "AppData", "Local"));
        Directory.CreateDirectory(Path.Combine(isoRoot, "AppData", "Roaming"));
        Directory.CreateDirectory(Path.Combine(isoRoot, "Temp"));
        Directory.CreateDirectory(Path.Combine(isoRoot, ".gemini"));
        return isoRoot;
    }

    private static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // 退出清理为尽力而为，不影响已取得的探测结果。
        }
    }

    /// 构造无 shell 直调 agy.exe usage --json 的 ProcessStartInfo。
    internal static ProcessStartInfo BuildStartInfo(string exePath, string isoRoot, Func<string, string?> readEnv)
    {
        var start = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = "usage --json",
            WorkingDirectory = isoRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        start.Environment.Clear();
        foreach (var (name, value) in BuildEnvironment(isoRoot, readEnv))
        {
            start.Environment[name] = value;
        }
        return start;
    }

    /// 构造 macOS POSIX 七件套隔离 + 严格白名单 + 5 防御变量的环境变量表（纯函数，可直接离线单测）。
    /// 使用大小写敏感字典（StringComparer.Ordinal）以同时保留大小写代理环境变量。
    internal static Dictionary<string, string> BuildMacEnvironment(string isoRoot, Func<string, string?> baseEnv)
    {
        if (string.IsNullOrWhiteSpace(isoRoot))
        {
            throw new ArgumentException("Isolation root must not be empty.", nameof(isoRoot));
        }
        var fullRoot = Path.GetFullPath(isoRoot);
        var env = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var name in MacKeptEnvironment)
        {
            if (baseEnv(name) is { } value) env[name] = value;
        }

        // 硬防线 1：POSIX 七件套全部强制指向独立空隔离根目录，绝不透传真实 HOME / XDG_* / TMPDIR / ANTIGRAVITY_GEMINI_DIR。
        foreach (var key in MacIsolatedKeys)
        {
            env[key] = fullRoot;
        }

        // 硬防线 2：5 个防弹窗/防污染防御变量。
        env["BROWSER"] = "/usr/bin/true";
        foreach (var (name, value) in ForcedDefenseEnvironment)
        {
            env[name] = value;
        }
        return env;
    }

    /// 构造七件套完整隔离 + 白名单 + 5 防御变量的环境变量表（纯函数，可直接单测）。
    internal static Dictionary<string, string> BuildEnvironment(string isoRoot, Func<string, string?> baseEnv)
    {
        if (string.IsNullOrWhiteSpace(isoRoot))
        {
            throw new ArgumentException("Isolation root must not be empty.", nameof(isoRoot));
        }
        var fullRoot = Path.GetFullPath(isoRoot);
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in KeptEnvironment)
        {
            if (baseEnv(name) is { } value) env[name] = value;
        }

        // 硬防线 1：七件套全部强制指向独立隔离根目录，彻底覆盖且不透传真实路径。
        env["USERPROFILE"] = fullRoot;
        env["HOME"] = fullRoot;
        env["LOCALAPPDATA"] = Path.Combine(fullRoot, "AppData", "Local");
        env["APPDATA"] = Path.Combine(fullRoot, "AppData", "Roaming");
        env["TEMP"] = Path.Combine(fullRoot, "Temp");
        env["TMP"] = Path.Combine(fullRoot, "Temp");
        env["ANTIGRAVITY_GEMINI_DIR"] = Path.Combine(fullRoot, ".gemini");

        // 硬防线 2：5 个防御变量（禁弹浏览器、禁自更新、非交互无头、禁 Hook）。
        env["BROWSER"] = NoBrowser();
        foreach (var (name, value) in ForcedDefenseEnvironment)
        {
            env[name] = value;
        }
        return env;
    }

    internal static string NoBrowser()
    {
        var sys = Environment.SystemDirectory;
        return string.IsNullOrWhiteSpace(sys)
            ? @"C:\Windows\System32\hostname.exe"
            : Path.Combine(sys, "hostname.exe");
    }

    /// 解析 `agy usage --json` 输出并分类结果。
    /// 严格脱敏：返回的任何 Outcome 均不含 stdout/stderr 原始文本、邮箱、账号 ID 或 token。
    internal static Outcome ParseOutput(string? stdout, string? stderr, int exitCode)
    {
        var outText = stdout?.Trim() ?? "";
        var errText = stderr?.Trim() ?? "";

        if (IsUnsupportedCommand(outText, errText))
        {
            return new Outcome.Unsupported();
        }

        if (exitCode != 0)
        {
            return ContainsAuthFailure(errText) || ContainsAuthFailure(outText)
                ? new Outcome.AuthFailed(AuthFailedMessage)
                : new Outcome.TransientFailed(NoResponseMessage);
        }

        if (outText.Length == 0)
        {
            return ContainsAuthFailure(errText)
                ? new Outcome.AuthFailed(AuthFailedMessage)
                : new Outcome.TransientFailed(NoResponseMessage);
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(outText);
        }
        catch (JsonException)
        {
            return ContainsAuthFailure(outText) || ContainsAuthFailure(errText)
                ? new Outcome.AuthFailed(AuthFailedMessage)
                : new Outcome.TransientFailed(NoResponseMessage);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new Outcome.TransientFailed(NoResponseMessage);
            }

            if (Jsonl.GetString(root, "status") is { Length: > 0 } status
                && !string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase))
            {
                var responseText = Jsonl.GetString(root, "response") ?? "";
                var messageText = Jsonl.GetString(root, "message") ?? "";
                var errorText = ExtractErrorText(root);
                return ContainsAuthFailure(responseText)
                    || ContainsAuthFailure(messageText)
                    || ContainsAuthFailure(errorText)
                    || ContainsAuthFailure(errText)
                    ? new Outcome.AuthFailed(AuthFailedMessage)
                    : new Outcome.TransientFailed(NoResponseMessage);
            }

            if (Jsonl.GetObject(root, "command") is not { } command
                || !string.Equals(Jsonl.GetString(command, "name"), "usage", StringComparison.OrdinalIgnoreCase)
                || Jsonl.GetObject(command, "data") is not { } data
                || !data.TryGetProperty("groups", out var groups)
                || groups.ValueKind != JsonValueKind.Array)
            {
                return new Outcome.TransientFailed(NoResponseMessage);
            }

            AntigravityQuotaBucket? gemini5h = null;
            AntigravityQuotaBucket? geminiWeekly = null;
            AntigravityQuotaBucket? thirdParty5h = null;
            AntigravityQuotaBucket? thirdPartyWeekly = null;

            foreach (var group in groups.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object
                    || !group.TryGetProperty("buckets", out var buckets)
                    || buckets.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var bucket in buckets.EnumerateArray())
                {
                    if (bucket.ValueKind != JsonValueKind.Object) continue;
                    var id = Jsonl.GetString(bucket, "id");
                    if (string.IsNullOrEmpty(id)) continue;
                    var parsed = ParseBucket(bucket);
                    if (parsed is null) continue;

                    switch (id.ToLowerInvariant())
                    {
                        case "gemini-5h": gemini5h = parsed; break;
                        case "gemini-weekly": geminiWeekly = parsed; break;
                        case "3p-5h": thirdParty5h = parsed; break;
                        case "3p-weekly": thirdPartyWeekly = parsed; break;
                    }
                }
            }

            var snapshot = new AntigravityQuotaSnapshot(gemini5h, geminiWeekly, thirdParty5h, thirdPartyWeekly);
            return snapshot.HasAny
                ? new Outcome.Success(snapshot)
                : new Outcome.TransientFailed(NoResponseMessage);
        }
    }

    private static AntigravityQuotaBucket? ParseBucket(JsonElement bucket)
    {
        if (Jsonl.GetDouble(bucket, "remaining_fraction") is not { } remaining
            || double.IsNaN(remaining)
            || double.IsInfinity(remaining))
        {
            return null;
        }

        // remaining_fraction 为 [0, 1] 剩余比例 → UsedPercent 归一化为 [0, 1]（已用比例）。
        var used = Math.Clamp(1.0 - remaining, 0.0, 1.0);
        DateTimeOffset? resetAt = null;
        if (Jsonl.GetString(bucket, "reset_time") is { Length: > 0 } rawReset
            && DateTimeOffset.TryParse(rawReset, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedReset)
            && parsedReset > EpochFloor)
        {
            resetAt = parsedReset;
        }
        return new AntigravityQuotaBucket(used, resetAt);
    }

    private static bool IsUnsupportedCommand(string stdout, string stderr)
    {
        foreach (var pattern in UnsupportedPatterns)
        {
            if (stdout.Contains(pattern, StringComparison.OrdinalIgnoreCase)
                || stderr.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        // 旧版 agy 收到未知子命令可能直接打印顶层 help（不含 JSON command 结构）。
        if (!stdout.StartsWith('{')
            && (stdout.Contains("Usage: agy", StringComparison.OrdinalIgnoreCase)
                || stderr.Contains("Usage: agy", StringComparison.OrdinalIgnoreCase))
            && !stdout.Contains("Usage: agy.exe usage", StringComparison.OrdinalIgnoreCase)
            && !stderr.Contains("Usage: agy.exe usage", StringComparison.OrdinalIgnoreCase)
            && !stdout.Contains("Usage: agy usage", StringComparison.OrdinalIgnoreCase)
            && !stderr.Contains("Usage: agy usage", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    private static string ExtractErrorText(JsonElement root)
    {
        if (!root.TryGetProperty("error", out var error)) return "";
        return error.ValueKind switch
        {
            JsonValueKind.String => error.GetString() ?? "",
            JsonValueKind.Object => (Jsonl.GetString(error, "message") ?? "") + " " + (Jsonl.GetString(error, "code") ?? ""),
            _ => "",
        };
    }

    private static bool ContainsAuthFailure(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var pattern in AuthFailurePatterns)
        {
            if (text.Contains(pattern, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
