using AgentIsland.Core;
using AgentIsland.Model;

namespace AgentIsland.Usage;

/// Antigravity 4 桶额度状态管理（继承 GuestUsageStore，无独立定时器，随 UsageStore 周期联动）。
///
/// 硬防线 3 & 4：
/// - 后台自动轮询需同时满足：可见 + 已检测 + 联网 + 距系统唤醒/网络恢复 >= 2m (EventRefreshFloor)
///   + Antigravity 在场 (AgentSurfaces.AntigravityMayBeOpen) + 未熔断 + 周期去重 (RefreshIntervalStore * 0.9)；
/// - 手动刷新绕过「在场」与「熔断态」，但仍受 ManualProbeFloor (60s)、联网状态与并发锁保护；
/// - 熔断状态机：认证失效 / 旧版不支持 / 未安装立即熔断停止后台轮询；瞬态失败连续 2 次触发临时熔断，
///   保留上次有效快照并标记 ErrorCaption（ProviderUsage 标 Kept），直至手动刷新或网络恢复解除临时熔断。
public sealed class AntigravityUsageStore : GuestUsageStore
{
    public static AntigravityUsageStore Shared { get; } = new(restore: true);

    /// 使用 .v2 避开 Preferences.RetiredKeys 中的 .v1 清理键。
    internal const string CacheKey = "AntigravityUsageStore.lastSnapshot.v2";

    /// 连续瞬态失败达到此次数后进入临时熔断，停止后台自动轮询。
    internal const int TransientFailureThreshold = 2;

    public enum CircuitState
    {
        Closed,
        TransientOpen,
        AuthOpen,
        UnsupportedOpen,
    }

    private static TimeSpan CacheMaxAge => UsageCachePolicy.KeepFor;
    internal static TimeSpan ManualProbeFloor => UsageStore.ManualProbeFloor;

    private AntigravityQuotaSnapshot? _snapshot;
    private string? _errorCaption;
    private DateTimeOffset? _lastUpdated;
    private DateTimeOffset? _lastProbeAt;
    private DateTimeOffset? _lastSystemEventAt;
    private int _consecutiveFailures;
    private CircuitState _circuit = CircuitState.Closed;
    private Task? _inFlightTask;

    // MARK: - Test seams

    internal Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.Now;
    internal Func<bool> IsShown { get; set; } = () => ProviderVisibilityStore.Shared.IsShown(DisplayProvider.Antigravity);
    internal Func<bool> IsDetected { get; set; } = () => ProviderVisibilityStore.Shared.IsDetected(DisplayProvider.Antigravity);
    internal Func<bool> IsConnected { get; set; } = InternetStatus.IsConnected;
    internal Func<bool> SurfaceOpen { get; set; } = AgentSurfaces.AntigravityMayBeOpen;
    internal Func<TimeSpan> PollInterval { get; set; } = () => TimeSpan.FromSeconds(RefreshIntervalStore.Shared.Seconds);
    internal Func<CancellationToken, Task<AntigravityUsageProbe.Outcome>> Fetcher { get; set; } = AntigravityUsageProbe.Fetch;
    internal Action<AntigravityCachedSnapshot>? SaveCache { get; set; }
    internal Task? InFlightTask => _inFlightTask;

    internal AntigravityUsageStore(bool restore)
    {
        if (!restore) return;
        SaveCache = cached => Preferences.Set(CacheKey, cached);
        if (Preferences.Get<AntigravityCachedSnapshot?>(CacheKey) is not { Snapshot: { HasAny: true } restored } entry) return;
        if (DateTimeOffset.Now - entry.UpdatedAt > CacheMaxAge) return;
        _snapshot = restored;
        _lastUpdated = entry.UpdatedAt;
    }

    public AntigravityQuotaSnapshot? Snapshot
    {
        get => _snapshot;
        private set => Change(ref _snapshot, value, nameof(Snapshot));
    }

    /// 最近一次刷新失败时的脱敏提示；有旧快照时旧数字仍保留显示。
    public string? ErrorCaption
    {
        get => _errorCaption;
        private set => Change(ref _errorCaption, value, nameof(ErrorCaption));
    }

    public DateTimeOffset? LastUpdated
    {
        get => _lastUpdated;
        private set => Change(ref _lastUpdated, value, nameof(LastUpdated));
    }

    public CircuitState Circuit
    {
        get => _circuit;
        private set => Change(ref _circuit, value, nameof(Circuit));
    }

    public int ConsecutiveFailures => _consecutiveFailures;

    /// 后台自动轮询入口（由 UsageStore.KickOtherProviders 周期性调用）。
    public void KickRefresh()
    {
        if (!IsShown() || !IsDetected()) return;
        if (!IsConnected()) return;
        if (WithinSystemEventGrace()) return;
        if (!SurfaceOpen()) return;
        if (Circuit != CircuitState.Closed) return;

        var gap = PollInterval() * 0.9;
        if (WithinGap(gap)) return;

        StartProbe();
    }

    /// 用户显式手动刷新：绕过「在场」与「熔断态」，但仍受 ManualProbeFloor (60s)、联网与并发锁保护。
    public void RefreshManual()
    {
        if (!IsShown()) return;
        if (!IsConnected())
        {
            ErrorCaption = AntigravityUsageProbe.OfflineMessage;
            return;
        }
        if (WithinGap(ManualProbeFloor)) return;

        StartProbe();
    }

    /// 系统唤醒或网络恢复通知：
    /// - 记录事件时刻以启用 2 分钟 EventRefreshFloor 宽限，避免唤醒/断网恢复瞬间抖动拉起子进程；
    /// - 网络恢复时解除临时瞬态熔断（TransientOpen → Closed），认证失败或旧版不支持熔断不受影响。
    public void NotifyWakeOrNetworkRecovery(bool networkRecovered)
    {
        _lastSystemEventAt = Clock();
        if (networkRecovered && Circuit is CircuitState.Closed or CircuitState.TransientOpen)
        {
            _consecutiveFailures = 0;
            Circuit = CircuitState.Closed;
        }
    }

    /// 隐藏 Antigravity 时取消进行中的探测，并重置门控以免重新显示时被挡住。
    internal new void CancelPending()
    {
        _lastProbeAt = null;
        base.CancelPending();
    }

    /// 供测试重置内部门控时间戳。
    internal void ResetClockGatesForTests()
    {
        _lastProbeAt = null;
        _lastSystemEventAt = null;
        ForgetAttemptFloorForTests();
    }

    private bool WithinSystemEventGrace()
    {
        if (_lastSystemEventAt is not { } ev) return false;
        var elapsed = Clock() - ev;
        return elapsed >= TimeSpan.Zero && elapsed < UsageStore.EventRefreshFloor;
    }

    private bool WithinGap(TimeSpan gap)
    {
        if (_lastProbeAt is not { } last) return false;
        var elapsed = Clock() - last;
        return elapsed >= TimeSpan.Zero && elapsed < gap;
    }

    private void StartProbe()
    {
        // 用 GuestUsageStore.TryStart(TimeSpan.Zero) 仅作并发 Loading 锁，时间门控完全走 Clock() 以保证可单测性。
        if (!TryStart(TimeSpan.Zero)) return;
        var startedAt = Clock();
        var probeAtBefore = _lastProbeAt;
        _lastProbeAt = startedAt;
        _inFlightTask = RunVisibleFetch(
            ct => Fetcher(ct),
            _ => new AntigravityUsageProbe.Outcome.TransientFailed(AntigravityUsageProbe.NoResponseMessage),
            () => IsShown(),
            outcome => Apply(outcome, startedAt, probeAtBefore));
    }

    private void Apply(AntigravityUsageProbe.Outcome outcome, DateTimeOffset startedAt, DateTimeOffset? probeAtBefore)
    {
        Loading = false;
        switch (outcome)
        {
            case AntigravityUsageProbe.Outcome.Skipped:
                // 被取消或单飞锁跳过：不占周期/手动间隔名额，不计入失败，不改旧提示或熔断态。
                if (_lastProbeAt == startedAt) _lastProbeAt = probeAtBefore;
                break;

            case AntigravityUsageProbe.Outcome.Success success:
                _consecutiveFailures = 0;
                Circuit = CircuitState.Closed;
                Snapshot = success.Snapshot;
                ErrorCaption = null;
                var now = Clock();
                LastUpdated = now;
                SaveCache?.Invoke(new AntigravityCachedSnapshot { Snapshot = success.Snapshot, UpdatedAt = now });
                break;

            case AntigravityUsageProbe.Outcome.AuthFailed auth:
                Circuit = CircuitState.AuthOpen;
                ErrorCaption = auth.Message;
                break;

            case AntigravityUsageProbe.Outcome.Unsupported:
                Circuit = CircuitState.UnsupportedOpen;
                ErrorCaption = AntigravityUsageProbe.UnsupportedVersionMessage;
                break;

            case AntigravityUsageProbe.Outcome.NotInstalled:
                Circuit = CircuitState.UnsupportedOpen;
                ErrorCaption = Snapshot is null ? AntigravityUsageProbe.NotInstalledMessage : null;
                break;

            case AntigravityUsageProbe.Outcome.PlatformUnsupported:
                Circuit = CircuitState.UnsupportedOpen;
                ErrorCaption = null;
                break;

            case AntigravityUsageProbe.Outcome.TransientFailed failed:
                // 仅在 Closed 态累计瞬态失败并触发 TransientOpen，严禁降级 AuthOpen / UnsupportedOpen。
                if (Circuit == CircuitState.Closed)
                {
                    _consecutiveFailures++;
                    if (_consecutiveFailures >= TransientFailureThreshold)
                    {
                        Circuit = CircuitState.TransientOpen;
                    }
                }
                ErrorCaption = failed.Message;
                break;
        }
    }
}
