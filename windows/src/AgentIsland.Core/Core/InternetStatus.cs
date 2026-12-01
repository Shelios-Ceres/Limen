using System.Diagnostics.CodeAnalysis;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace AgentIsland.Core;

/// The computer's own verdict on internet access. On Windows that is the
/// network list manager behind the taskbar's "No internet" globe; elsewhere
/// the network interfaces' state. A drop counts only once it has lasted
/// OfflineAfter, so a blip never flags anyone, and a check that fails assumes
/// the computer is online.
internal static class InternetStatus
{
    private static readonly TimeSpan OfflineAfter = TimeSpan.FromSeconds(15);
    private static readonly object Gate = new();
    private static DateTimeOffset? _offlineSince;

    public static bool IsOffline(DateTimeOffset now)
    {
        var online = IsConnected();
        lock (Gate)
        {
            if (online)
            {
                _offlineSince = null;
                return false;
            }
            _offlineSince ??= now;
            return now - _offlineSince.Value >= OfflineAfter;
        }
    }

    /// A "connected" answer is reused this long. Asking means enumerating every
    /// network adapter (and, on Windows, the network list manager): about
    /// 12 ms of kernel time, once per activity scan, which ran every 2–6 s
    /// (2026-12-01). Only "connected" is reused: a "not connected" is asked
    /// again every time, so IsOffline's 15 s debounce still sees each check
    /// and a return is seen on the next scan. A network change clears the
    /// answer; a loss of internet behind a live link (the taskbar's globe)
    /// raises no such event and shows within ReuseFor. Test seam.
    internal static TimeSpan ReuseFor { get; set; } = TimeSpan.FromSeconds(30);

    /// Test seam: how the computer is asked.
    internal static Func<bool> Ask { get; set; } = AskConnected;

    private static long? _connectedAt;
    // Bumped by ForgetCached, so an answer asked before a network change is not stored after it.
    private static long _generation;
    private static int _subscribed;

    internal static bool IsConnected()
    {
        Subscribe();
        var now = Environment.TickCount64;
        long generation;
        lock (Gate)
        {
            if (_connectedAt is { } at && now - at < (long)ReuseFor.TotalMilliseconds) return true;
            generation = _generation;
        }
        var connected = Ask();
        lock (Gate)
        {
            if (generation == _generation) _connectedAt = connected ? now : null;
        }
        return connected;
    }

    internal static void ForgetCached()
    {
        lock (Gate)
        {
            _connectedAt = null;
            _generation++;
        }
    }

    private static void Subscribe()
    {
        if (Interlocked.Exchange(ref _subscribed, 1) == 1) return;
        try
        {
            NetworkChange.NetworkAvailabilityChanged += (_, _) => ForgetCached();
            NetworkChange.NetworkAddressChanged += (_, _) => ForgetCached();
        }
        catch
        {
            // Without the events the cache still expires after ReuseFor.
        }
    }

    private static bool AskConnected()
    {
        try
        {
            if (!NetworkInterface.GetIsNetworkAvailable()) return false;
            return !OperatingSystem.IsWindows() || WindowsManagerConnected();
        }
        catch
        {
            return true;
        }
    }

    // The network list manager is a COM class reached by reflection. That is
    // neither trim- nor AOT-safe, but this runs only on Windows, where the app
    // is neither trimmed nor compiled ahead of time; the macOS bridge never
    // reaches it (the OperatingSystem check above).
    [SupportedOSPlatform("windows")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Windows only; the Windows app is not trimmed.")]
    [UnconditionalSuppressMessage("Trimming", "IL2077", Justification = "Windows only; the Windows app is not trimmed.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Windows only; the Windows app is not trimmed.")]
    [UnconditionalSuppressMessage("Trimming", "IL2080", Justification = "Windows only; the Windows app is not trimmed.")]
    private static bool WindowsManagerConnected()
    {
        var type = ManagerType.Value;
        if (type is null) return true;
        var manager = Activator.CreateInstance(type);
        try
        {
            return type.InvokeMember("IsConnectedToInternet", BindingFlags.GetProperty, null, manager, null) is not false;
        }
        finally
        {
            if (manager is not null && Marshal.IsComObject(manager)) Marshal.ReleaseComObject(manager);
        }
    }

    [SupportedOSPlatform("windows")]
    private static readonly Lazy<Type?> ManagerType = new(() => Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B")));
}
