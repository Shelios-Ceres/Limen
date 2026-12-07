using AgentIsland.Core;
using AgentIsland.Cost;
using AgentIsland.Model;
using AgentIsland.Usage;

namespace AgentIsland.Connectors;

/// 宿主静态元信息（数据源维度的名称、微标、主题色、CLI 名、未检测/登录文案与重探周期）。
public sealed record HostDescriptor(
    HostId HostId,
    ModelFamilyId NativeFamily,
    string DisplayName,
    string HostBadge,
    uint Accent,
    string? CliName,
    string MissingCopy,
    string SignInHintCopy,
    bool ReprobePeriodically,
    string? CharacterMissingCopy = null,
    string? CharacterSignInHintCopy = null)
{
    public string MissingCopyForCharacter => CharacterMissingCopy ?? MissingCopy;
    public string SignInHintCopyForCharacter => CharacterSignInHintCopy ?? SignInHintCopy;
}

/// 宿主安装态只读探测能力（仅看目录/文件存在或无状态实时进程，不读敏感内容）。
public interface IInstallationProbe
{
    bool IsDetected();
}

/// 单条进程名与可选路径提示规则。
public readonly record struct ProcessMatchRule(string Name, string? PathHint = null);

/// 宿主进程与入口面匹配规范声明。
public interface IProcessSurfaceSpec
{
    HostId HostId { get; }
    IReadOnlyList<ProcessMatchRule> ProcessRules { get; }
    IReadOnlyList<ProcessMatchRule> DesktopAppRules { get; }
    IReadOnlyList<string> PresenceOnlyNames { get; }
    IReadOnlyList<AgentSurface> Surfaces { get; }
}

/// 账本扫描三态：正常产出 / 宿主不可用或已卸载（不连坐）/ 真实故障（仅跳过 AffectedFamilies）。
public enum LedgerScanStatus
{
    Ok,
    Unavailable,
    Faulted,
}

public sealed record LedgerScanResult(
    LedgerScanStatus Status,
    IReadOnlyList<TokenEvent> Events,
    Exception? Error = null,
    bool PruneSavedHostTotals = false);

public readonly record struct LedgerScanContext(
    bool EverHadNonZeroHost,
    bool HasSavedNonZeroHostTotals);

/// 本地 Token 账本数据源能力。
public interface ITokenLedgerSource
{
    HostId HostId { get; }

    /// 当该宿主账本扫描 Faulted 时，受影响而需跳过提交的模型家族集合。
    IReadOnlySet<ModelFamilyId> AffectedFamilies { get; }

    LedgerScanResult Scan(int lookbackDays, LedgerScanContext context);

    IReadOnlyDictionary<string, string> ModelNames();

    IReadOnlyDictionary<string, string>? RoutedModels();
}

/// 标准化物理额度池读数，通过 ServedFamilies 显式声明其供电的模型家族。
public sealed record QuotaPoolReading(
    string PoolId,
    HostId SourceHost,
    string SourceLabel,
    IReadOnlyList<ModelFamilyId> ServedFamilies,
    bool IsNativeDirect,
    IReadOnlyList<StatusQuotaWindow> Windows,
    bool Stale,
    string? Plan,
    DateTimeOffset? UpdatedAt,
    string? ErrorCaption,
    IReadOnlyList<StatusPhrase> Notes)
{
    public bool HasReading => Windows.Any(w => w.Used is { } used && double.IsFinite(used));

    public StatusQuotaSource ToStatusQuotaSource() =>
        new(PoolId, SourceLabel, IsNativeDirect, Windows, Stale, Plan);
}

/// 官方额度数据源能力（支持多池与跨宿主 ServedFamilies 声明）。
public interface IQuotaSource
{
    HostId HostId { get; }

    /// 该宿主可能产出的跨宿主供电目标模型家族（供兼容路径与静态能力矩阵查询）。
    IReadOnlyList<ModelFamilyId> DeclaredCrossHostFamilies { get; }

    IReadOnlyList<QuotaPoolReading> CurrentPools(DateTimeOffset now, TimeSpan refreshInterval, bool showsRemaining);

    IReadOnlyList<StatusMeter> Meters(DateTimeOffset now, bool showsRemaining);

    AppUsage AppUsageSnapshot();

    string? PlanBadge { get; }

    DateTimeOffset? LastUpdated { get; }

    string? ErrorCaption { get; }

    string AwaitingText { get; }

    /// 仅包含过期/等待同步提示（供 QuotaStale 判定，不含 Kimi 月度拆分等附注）。
    IReadOnlyList<StatusPhrase> QuotaAgeParts(DateTimeOffset now, TimeSpan refreshInterval);

    /// 完整卡片附注（含 QuotaAgeParts 以及宿主特有附注如 Kimi 月度拆分/加油包）。
    IReadOnlyList<StatusPhrase> NoteParts(DateTimeOffset now, TimeSpan refreshInterval);

    /// 所有可触发重置边沿自动刷新的窗口 ResetAt 时间戳。
    IReadOnlyList<DateTimeOffset> ResetBoundaries();

    void Refresh(bool manual);

    void NotifyWakeOrNetwork(bool networkRecovered);

    void CancelIfDisabled();

    void OnActivityTick();
}

public enum SignInState
{
    None,
    Available,
    Waiting,
}

/// 宿主登录发起能力（仅支持内置终端登录流的宿主实现，其余为 null）。
public interface ISignInCapability
{
    SignInState SignIn();

    void StartSignIn();

    bool TryStartSignIn();
}

/// 能力驱动宿主连接器：组合静态描述与可选能力接口（不支持的能力为 null）。
public interface IHostConnector
{
    HostDescriptor Descriptor { get; }
    IInstallationProbe? InstallationProbe { get; }
    IProcessSurfaceSpec? ProcessSurfaceSpec { get; }
    ITokenLedgerSource? TokenLedger { get; }
    IQuotaSource? QuotaSource { get; }
    ISignInCapability? SignInCapability { get; }
}
