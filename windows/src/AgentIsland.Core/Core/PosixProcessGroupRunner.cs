using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AgentIsland.Core;

/// macOS POSIX 进程组安全执行器：
/// - 经由 posix_spawn（POSIX_SPAWN_SETPGROUP | POSIX_SPAWN_START_SUSPENDED | POSIX_SPAWN_CLOEXEC_DEFAULT）
///   创建独立进程组，挂起态立即登记 OwnProcesses 后再 SIGCONT 恢复；
/// - stdin 钉死 /dev/null（无 TTY fail-fast），cwd 钉死隔离目录，stdout/stderr 管道均设 FD_CLOEXEC
///   且若 FD < 3 自动迁至 >= 3，杜绝 adddup2 src==dst 冲突；
/// - 超时或取消时在 waitpid 回收前整组强杀（SIGTERM -> 400ms 轮询 -> SIGKILL -> 阻塞 waitpid 彻底回收）；
/// - 严格无 unsafe、全 blittable P/Invoke（NativeAOT 0 警告），严格遵循 Darwin 指针层级（out/ref nint）。
internal static class PosixProcessGroupRunner
{
    // MARK: - Darwin (arm64 & x86_64) 精确 ABI 常量

    internal const string LibSystem = "/usr/lib/libSystem.B.dylib";

    internal const short POSIX_SPAWN_SETPGROUP = 0x0002;
    internal const short POSIX_SPAWN_START_SUSPENDED = 0x0080;
    internal const short POSIX_SPAWN_CLOEXEC_DEFAULT = 0x4000;

    internal const int O_RDONLY = 0;
    internal const int F_SETFD = 2;
    internal const int FD_CLOEXEC = 1;
    internal const int F_DUPFD_CLOEXEC = 67;

    internal const int SIGTERM = 15;
    internal const int SIGKILL = 9;
    /// 注意：Darwin 上 SIGCONT 为 19（Linux 为 18），绝不可混用。
    internal const int SIGCONT = 19;

    internal const int WNOHANG = 1;
    internal const int EINTR = 4;
    internal const int ECHILD = 10;
    internal const int X_OK = 1;

    internal const int TerminateGraceMs = 400;
    internal const int PollIntervalMs = 25;
    internal const int DefaultMaxBytes = 256 * 1024;

    internal static short SpawnFlags =>
        (short)(POSIX_SPAWN_SETPGROUP | POSIX_SPAWN_START_SUSPENDED | POSIX_SPAWN_CLOEXEC_DEFAULT);

    internal sealed record CaptureOutput(string Stdout, string Stderr, int ExitCode, bool TimedOut, bool Cancelled);

    internal readonly record struct DecodedWaitStatus(
        bool ExitedNormally,
        int ExitCode,
        int? TerminatingSignal,
        bool Stopped);

    // MARK: - 跨平台纯逻辑护栏与二进制校验（Windows 离线可单测）

    /// 整组强杀护栏：pgid <= 0 严禁调用 kill(-pgid, ...)，绝不误杀父进程组 kill(0) 或广播 kill(-1)。
    internal static bool ShouldKillProcessGroup(int pgid) => pgid > 0;

    /// 受护栏保护的进程组发信号封装；pgid <= 0 直接返回 false 且不触发底层 kill。
    internal static bool TryKillProcessGroup(int pgid, int signal, Func<int, int, int> killFn)
    {
        if (!ShouldKillProcessGroup(pgid)) return false;
        return killFn(-pgid, signal) == 0;
    }

    /// 解码 Darwin waitpid(2) 返回的 status 位字段。
    internal static DecodedWaitStatus DecodeWaitStatus(int status)
    {
        var low7 = status & 0x7F;
        if (low7 == 0)
        {
            return new DecodedWaitStatus(
                ExitedNormally: true,
                ExitCode: (status >> 8) & 0xFF,
                TerminatingSignal: null,
                Stopped: false);
        }
        if (low7 == 0x7F)
        {
            var stopSig = (status >> 8) & 0xFF;
            return new DecodedWaitStatus(
                ExitedNormally: false,
                ExitCode: 128 + stopSig,
                TerminatingSignal: stopSig,
                Stopped: true);
        }
        return new DecodedWaitStatus(
            ExitedNormally: false,
            ExitCode: 128 + low7,
            TerminatingSignal: low7,
            Stopped: false);
    }

    /// 校验 4 字节大端魔数是否属于 Mach-O（32/64-bit 及 Fat Binary，双字节序）。
    internal static bool IsMachOMagic(uint magic) => magic is
        0xFEEDFACF or 0xCFFAEDFE or
        0xFEEDFACE or 0xCEFAEDFE or
        0xCAFEBABE or 0xBEBAFECA or
        0xCAFEBABF or 0xBFBAFECA;

    /// 校验路径是否为真实 Mach-O 原生可执行二进制（严格拒绝 #! 文本脚本 shim、目录与空/短文件）。
    internal static bool IsMachOBinary(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            if (Directory.Exists(path) || !File.Exists(path)) return false;
            Span<byte> header = stackalloc byte[4];
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            var total = 0;
            while (total < header.Length)
            {
                var n = stream.Read(header[total..]);
                if (n <= 0) return false;
                total += n;
            }
            var magic = BinaryPrimitives.ReadUInt32BigEndian(header);
            return IsMachOMagic(magic);
        }
        catch
        {
            return false;
        }
    }

    /// 整组终止与彻底回收状态机（依赖注入可离线单测）：
    /// 1. 仅当 ShouldKillProcessGroup(pid) 为真时，向 -pid 发送 SIGTERM；
    /// 2. 最多轮询 graceMs（默认 400ms，每 25ms 一次）：
    ///    - leader 未回收前调 waitpid(pid, WNOHANG) 检查退出；
    ///    - leader 回收后继续用 kill(-pid, 0) 探测同组是否仍有抗 SIGTERM 的残留孙进程，仅当整组已空才提前返回；
    /// 3. graceMs 结束若 leader 仍在或组内仍有残留成员，向 -pid 发送 SIGKILL；
    ///    仅当 leader 尚未回收时执行阻塞 waitpid(0)（处理 EINTR 重试）彻底回收。
    internal static void TerminateGroupAndReap(
        int pid,
        Func<int, int, int> killFn,
        Func<int, int, (int Result, int Status, int Errno)> waitPidFn,
        Action<int> sleepMs,
        int graceMs = TerminateGraceMs,
        int pollIntervalMs = PollIntervalMs)
    {
        if (!ShouldKillProcessGroup(pid)) return;

        _ = killFn(-pid, SIGTERM);

        var leaderReaped = false;
        var elapsed = 0;
        while (elapsed < graceMs)
        {
            if (!leaderReaped)
            {
                var (r, _, err) = waitPidFn(pid, WNOHANG);
                if (r == pid || (r < 0 && err == ECHILD))
                {
                    leaderReaped = true;
                }
                else if (r < 0 && err == EINTR)
                {
                    continue;
                }
            }

            if (leaderReaped && killFn(-pid, 0) != 0)
            {
                return;
            }

            var step = Math.Min(pollIntervalMs, graceMs - elapsed);
            sleepMs(step);
            elapsed += step;
        }

        if (!leaderReaped)
        {
            while (true)
            {
                var (finalCheck, _, finalErr) = waitPidFn(pid, WNOHANG);
                if (finalCheck == pid || (finalCheck < 0 && finalErr == ECHILD))
                {
                    leaderReaped = true;
                }
                else if (finalCheck < 0 && finalErr == EINTR)
                {
                    continue;
                }
                break;
            }
        }

        if (leaderReaped && killFn(-pid, 0) != 0)
        {
            return;
        }

        _ = killFn(-pid, SIGKILL);

        if (leaderReaped) return;

        while (true)
        {
            var (r, _, err) = waitPidFn(pid, 0);
            if (r == pid) return;
            if (r < 0 && err == EINTR) continue;
            return;
        }
    }

    /// 主进程正常退出并由 waitpid 检出回收后，零延迟无条件清扫同组残留孙进程（等价 Windows KILL_ON_JOB_CLOSE）。
    internal static void SweepResidualProcessGroupOnExit(int pid, Func<int, int, int> killFn)
    {
        _ = TryKillProcessGroup(pid, SIGKILL, killFn);
    }

    /// 有界读取输出流：保留前 maxBytes 字节，超限后继续 drain 直至 EOF，防止子进程写管道阻塞。
    internal static string ReadBounded(Stream stream, Encoding encoding, int maxBytes)
    {
        try
        {
            using var ms = new MemoryStream();
            var buffer = new byte[4096];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                var remaining = maxBytes - (int)ms.Length;
                if (remaining > 0) ms.Write(buffer, 0, Math.Min(read, remaining));
            }
            return encoding.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        catch
        {
            return "";
        }
    }

    // MARK: - macOS 运行时执行入口

    /// 检查文件在 macOS 上是否具有可执行权限（access(path, X_OK) == 0）。
    [SupportedOSPlatform("macos")]
    internal static bool HasExecutePermission(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        nint pathPtr = 0;
        try
        {
            pathPtr = Marshal.StringToCoTaskMemUTF8(path);
            return Native.access(pathPtr, X_OK) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (pathPtr != 0) Marshal.FreeCoTaskMem(pathPtr);
        }
    }

    /// 在独立 POSIX 进程组内运行原生二进制并捕获有界 stdout/stderr 与退出码。启动失败返回 null。
    [SupportedOSPlatform("macos")]
    internal static CaptureOutput? RunCapture(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        TimeSpan timeout,
        CancellationToken ct = default,
        int maxBytes = DefaultMaxBytes)
    {
        if (ct.IsCancellationRequested)
        {
            return new CaptureOutput("", "", -1, TimedOut: false, Cancelled: true);
        }
        if (string.IsNullOrWhiteSpace(executablePath) || string.IsNullOrWhiteSpace(workingDirectory))
        {
            return null;
        }

        int stdoutRead = -1, stdoutWrite = -1;
        int stderrRead = -1, stderrWrite = -1;
        nint fileActions = 0;
        bool fileActionsInit = false;
        nint spawnAttr = 0;
        bool spawnAttrInit = false;
        var allocs = new List<nint>();
        nint argvPtr = 0;
        nint envpPtr = 0;
        int childPid = 0;
        bool childReaped = false;
        IDisposable? ownRegistration = null;
        SafeFileHandle? outHandle = null;
        SafeFileHandle? errHandle = null;
        FileStream? stdoutStream = null;
        FileStream? stderrStream = null;

        try
        {
            if (!CreateSafePipe(out stdoutRead, out stdoutWrite)) return null;
            if (!CreateSafePipe(out stderrRead, out stderrWrite)) return null;

            if (Native.posix_spawn_file_actions_init(out fileActions) != 0) return null;
            fileActionsInit = true;

            var devNullPtr = AllocUtf8("/dev/null", allocs);
            var cwdPtr = AllocUtf8(workingDirectory, allocs);
            if (Native.posix_spawn_file_actions_addopen(ref fileActions, 0, devNullPtr, O_RDONLY, 0) != 0) return null;
            if (Native.posix_spawn_file_actions_adddup2(ref fileActions, stdoutWrite, 1) != 0) return null;
            if (Native.posix_spawn_file_actions_adddup2(ref fileActions, stderrWrite, 2) != 0) return null;
            if (Native.posix_spawn_file_actions_addchdir_np(ref fileActions, cwdPtr) != 0) return null;

            if (Native.posix_spawnattr_init(out spawnAttr) != 0) return null;
            spawnAttrInit = true;
            if (Native.posix_spawnattr_setpgroup(ref spawnAttr, 0) != 0) return null;
            if (Native.posix_spawnattr_setflags(ref spawnAttr, SpawnFlags) != 0) return null;

            var exePtr = AllocUtf8(executablePath, allocs);
            var argvList = new List<string>(arguments.Count + 1) { executablePath };
            foreach (var arg in arguments) argvList.Add(arg);
            argvPtr = BuildNativeStringArray(argvList, allocs);

            var envList = new List<string>(environment.Count);
            foreach (var (k, v) in environment) envList.Add(k + "=" + v);
            envpPtr = BuildNativeStringArray(envList, allocs);

            var spawnErr = Native.posix_spawn(out var pid, exePtr, ref fileActions, ref spawnAttr, argvPtr, envpPtr);
            if (spawnErr != 0 || pid <= 0) return null;
            childPid = pid;

            // 挂起态立即登记 OwnProcesses，再关闭父端写口并发送 SIGCONT 恢复运行。
            ownRegistration = OwnProcesses.Register(childPid);
            CloseFd(ref stdoutWrite);
            CloseFd(ref stderrWrite);

            if (Native.kill(childPid, SIGCONT) != 0)
            {
                KillGroupAndReapNative(childPid);
                childReaped = true;
                return null;
            }

            outHandle = new SafeFileHandle((nint)stdoutRead, ownsHandle: true);
            stdoutRead = -1;
            errHandle = new SafeFileHandle((nint)stderrRead, ownsHandle: true);
            stderrRead = -1;

            stdoutStream = new FileStream(outHandle, FileAccess.Read, bufferSize: 4096, isAsync: false);
            stderrStream = new FileStream(errHandle, FileAccess.Read, bufferSize: 4096, isAsync: false);

            var utf8 = new UTF8Encoding(false);
            var stdoutTask = Task.Run(() => ReadBounded(stdoutStream, utf8, maxBytes), CancellationToken.None);
            var stderrTask = Task.Run(() => ReadBounded(stderrStream, utf8, maxBytes), CancellationToken.None);

            var sw = Stopwatch.StartNew();
            var rawStatus = 0;
            var exited = false;
            var waitFailed = false;
            while (true)
            {
                var (waited, status, err) = WaitPidNative(childPid, WNOHANG);
                if (waited == childPid)
                {
                    rawStatus = status;
                    exited = true;
                    childReaped = true;
                    break;
                }
                if (waited < 0)
                {
                    if (err == EINTR) continue;
                    waitFailed = true;
                    exited = true;
                    childReaped = true;
                    break;
                }
                if (ct.IsCancellationRequested || sw.Elapsed >= timeout)
                {
                    break;
                }
                var remainingMs = (int)Math.Ceiling((timeout - sw.Elapsed).TotalMilliseconds);
                if (remainingMs <= 0) break;
                Thread.Sleep(Math.Min(PollIntervalMs, remainingMs));
            }

            if (!exited)
            {
                var cancelled = ct.IsCancellationRequested;
                KillGroupAndReapNative(childPid);
                childReaped = true;
                Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(1));
                return new CaptureOutput(
                    stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : "",
                    stderrTask.IsCompletedSuccessfully ? stderrTask.Result : "",
                    -1,
                    TimedOut: !cancelled,
                    Cancelled: cancelled);
            }

            var exitCode = waitFailed ? -1 : DecodeWaitStatus(rawStatus).ExitCode;
            // 主进程已退出并拿到退出码：立即零延迟清扫同组残留后台/继承管道孙进程（等价 Windows KILL_ON_JOB_CLOSE），
            // 既杜绝已关闭 stdout/stderr 的后台 helper/MCP 孙进程漏网，也促使残留管道写端立刻 EOF。
            SweepResidualProcessGroupOnExit(childPid, Native.kill);
            Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(2));

            return new CaptureOutput(
                stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : "",
                stderrTask.IsCompletedSuccessfully ? stderrTask.Result : "",
                exitCode,
                TimedOut: false,
                Cancelled: false);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (childPid > 0 && !childReaped)
            {
                try { KillGroupAndReapNative(childPid); } catch { }
            }
            ownRegistration?.Dispose();
            stdoutStream?.Dispose();
            stderrStream?.Dispose();
            outHandle?.Dispose();
            errHandle?.Dispose();
            CloseFd(ref stdoutRead);
            CloseFd(ref stdoutWrite);
            CloseFd(ref stderrRead);
            CloseFd(ref stderrWrite);
            if (fileActionsInit) Native.posix_spawn_file_actions_destroy(ref fileActions);
            if (spawnAttrInit) Native.posix_spawnattr_destroy(ref spawnAttr);
            if (argvPtr != 0) Marshal.FreeHGlobal(argvPtr);
            if (envpPtr != 0) Marshal.FreeHGlobal(envpPtr);
            foreach (var ptr in allocs)
            {
                if (ptr != 0) Marshal.FreeCoTaskMem(ptr);
            }
        }
    }

    [SupportedOSPlatform("macos")]
    private static bool CreateSafePipe(out int readFd, out int writeFd)
    {
        readFd = -1;
        writeFd = -1;
        var fds = new int[2];
        if (Native.pipe(fds) != 0) return false;
        var r = fds[0];
        var w = fds[1];
        if (!SecurePipeFd(ref r) || !SecurePipeFd(ref w))
        {
            CloseFd(ref r);
            CloseFd(ref w);
            return false;
        }
        readFd = r;
        writeFd = w;
        return true;
    }

    /// 为管道 FD 设置 FD_CLOEXEC；若父进程关闭了 0/1/2 导致分配到 < 3，迁移至 >= 3 避免 adddup2 冲突。
    [SupportedOSPlatform("macos")]
    private static bool SecurePipeFd(ref int fd)
    {
        if (fd < 0) return false;
        if (fd < 3)
        {
            var moved = Native.FcntlInt(fd, F_DUPFD_CLOEXEC, 3);
            CloseFd(ref fd);
            if (moved < 0) return false;
            fd = moved;
            return true;
        }
        return Native.FcntlInt(fd, F_SETFD, FD_CLOEXEC) == 0;
    }

    [SupportedOSPlatform("macos")]
    private static void CloseFd(ref int fd)
    {
        if (fd < 0) return;
        _ = Native.close(fd);
        fd = -1;
    }

    private static nint AllocUtf8(string value, List<nint> allocs)
    {
        var ptr = Marshal.StringToCoTaskMemUTF8(value);
        allocs.Add(ptr);
        return ptr;
    }

    private static nint BuildNativeStringArray(IReadOnlyList<string> items, List<nint> allocs)
    {
        var array = Marshal.AllocHGlobal((items.Count + 1) * IntPtr.Size);
        for (var i = 0; i < items.Count; i++)
        {
            var strPtr = AllocUtf8(items[i], allocs);
            Marshal.WriteIntPtr(array, i * IntPtr.Size, strPtr);
        }
        Marshal.WriteIntPtr(array, items.Count * IntPtr.Size, 0);
        return array;
    }

    [SupportedOSPlatform("macos")]
    private static (int Result, int Status, int Errno) WaitPidNative(int pid, int options)
    {
        var r = Native.waitpid(pid, out var status, options);
        var err = r < 0 ? Marshal.GetLastPInvokeError() : 0;
        return (r, status, err);
    }

    [SupportedOSPlatform("macos")]
    private static void KillGroupAndReapNative(int pid) =>
        TerminateGroupAndReap(pid, Native.kill, WaitPidNative, Thread.Sleep);

    [SupportedOSPlatform("macos")]
    private static class Native
    {
        [DllImport(LibSystem, SetLastError = true)]
        internal static extern int pipe(int[] fds);

        /// Apple Silicon (arm64) ABI 中 variadic 参数必须落在栈上（第 9 个整数参数位），
        /// 因此在 arm64 上通过 6 个占位寄存器将 arg 精确压至 [sp+0]，x64 走常规第 3 寄存器。
        [DllImport(LibSystem, EntryPoint = "fcntl", SetLastError = true)]
        private static extern int fcntl_arm64(
            int fd,
            int cmd,
            nint padX2,
            nint padX3,
            nint padX4,
            nint padX5,
            nint padX6,
            nint padX7,
            nint stackArg);

        [DllImport(LibSystem, EntryPoint = "fcntl", SetLastError = true)]
        private static extern int fcntl_x64(int fd, int cmd, nint arg);

        internal static int FcntlInt(int fd, int cmd, int arg) =>
            RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? fcntl_arm64(fd, cmd, 0, 0, 0, 0, 0, 0, arg)
                : fcntl_x64(fd, cmd, arg);

        [DllImport(LibSystem, SetLastError = true)]
        internal static extern int close(int fd);

        [DllImport(LibSystem, SetLastError = true)]
        internal static extern int access(nint path, int mode);

        [DllImport(LibSystem, SetLastError = true)]
        internal static extern int kill(int pid, int sig);

        [DllImport(LibSystem, SetLastError = true)]
        internal static extern int waitpid(int pid, out int status, int options);

        // Darwin <spawn.h>: posix_spawn_file_actions_t 与 posix_spawnattr_t 均为不透明 void*，
        // 所有 API 接收指向该句柄的指针，故 C# 严格使用 out nint / ref nint。
        [DllImport(LibSystem, SetLastError = true)]
        internal static extern int posix_spawn_file_actions_init(out nint fileActions);

        [DllImport(LibSystem, SetLastError = true)]
        internal static extern int posix_spawn_file_actions_destroy(ref nint fileActions);

        [DllImport(LibSystem, SetLastError = true)]
        internal static extern int posix_spawn_file_actions_addopen(
            ref nint fileActions,
            int fildes,
            nint path,
            int oflag,
            ushort mode);

        [DllImport(LibSystem, SetLastError = true)]
        internal static extern int posix_spawn_file_actions_adddup2(
            ref nint fileActions,
            int fildes,
            int newfildes);

        [DllImport(LibSystem, SetLastError = true)]
        internal static extern int posix_spawn_file_actions_addchdir_np(
            ref nint fileActions,
            nint path);

        [DllImport(LibSystem, SetLastError = true)]
        internal static extern int posix_spawnattr_init(out nint attr);

        [DllImport(LibSystem, SetLastError = true)]
        internal static extern int posix_spawnattr_destroy(ref nint attr);

        [DllImport(LibSystem, SetLastError = true)]
        internal static extern int posix_spawnattr_setflags(ref nint attr, short flags);

        [DllImport(LibSystem, SetLastError = true)]
        internal static extern int posix_spawnattr_setpgroup(ref nint attr, int pgroup);

        [DllImport(LibSystem, SetLastError = true)]
        internal static extern int posix_spawn(
            out int pid,
            nint path,
            ref nint fileActions,
            ref nint attr,
            nint argv,
            nint envp);
    }
}
