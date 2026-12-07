using AgentIsland.Core;
using AgentIsland.Cost;
using AgentIsland.Model;

namespace AgentIsland.Connectors;

/// 通用文件日志账本数据源适配器：正常扫描返回 Ok，捕获异常返回 Faulted（零未观察异常）。
internal sealed class DelegateTokenLedgerSource(
    HostId hostId,
    IReadOnlySet<ModelFamilyId> affectedFamilies,
    Func<int, List<TokenEvent>> scan,
    Func<IReadOnlyDictionary<string, string>>? modelNames = null,
    Func<IReadOnlyDictionary<string, string>>? routedModels = null) : ITokenLedgerSource
{
    private static readonly IReadOnlyDictionary<string, string> EmptyNames =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public HostId HostId => hostId;

    public IReadOnlySet<ModelFamilyId> AffectedFamilies => affectedFamilies;

    public LedgerScanResult Scan(int lookbackDays, LedgerScanContext context)
    {
        try
        {
            return new LedgerScanResult(LedgerScanStatus.Ok, scan(lookbackDays));
        }
        catch (Exception error)
        {
            return new LedgerScanResult(LedgerScanStatus.Faulted, Array.Empty<TokenEvent>(), error);
        }
    }

    public IReadOnlyDictionary<string, string> ModelNames() => modelNames?.Invoke() ?? EmptyNames;

    public IReadOnlyDictionary<string, string>? RoutedModels() => routedModels?.Invoke();
}

/// Cursor 账本数据源：严格区分「未安装 / 已卸载 / 历史全零」（Unavailable + PruneSavedHostTotals）
/// 与「数据库存在但读取失败，或目录在且曾有非零历史但库暂缺」（Faulted，仅跳过 Grok 桶，不连坐其余 5 桶）。
internal sealed class CursorTokenLedgerSource : ITokenLedgerSource
{
    private static readonly IReadOnlySet<ModelFamilyId> Families =
        new HashSet<ModelFamilyId> { ModelFamilyId.Grok };

    private static readonly IReadOnlyDictionary<string, string> EmptyNames =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public HostId HostId => HostId.Cursor;

    public IReadOnlySet<ModelFamilyId> AffectedFamilies => Families;

    public LedgerScanResult Scan(int lookbackDays, LedgerScanContext context)
    {
        var dbPath = IslandPaths.CursorStateDb;
        if (!File.Exists(dbPath))
        {
            var storageDirExists = Path.GetDirectoryName(dbPath) is { } dir && Directory.Exists(dir);
            if (!storageDirExists || (!context.EverHadNonZeroHost && !context.HasSavedNonZeroHostTotals))
            {
                return new LedgerScanResult(
                    LedgerScanStatus.Unavailable,
                    Array.Empty<TokenEvent>(),
                    Error: null,
                    PruneSavedHostTotals: true);
            }
            return new LedgerScanResult(
                LedgerScanStatus.Faulted,
                Array.Empty<TokenEvent>(),
                new FileNotFoundException("Cursor ledger unavailable", dbPath));
        }

        try
        {
            return new LedgerScanResult(LedgerScanStatus.Ok, CursorLogReader.Scan(lookbackDays));
        }
        catch (Exception error)
        {
            return new LedgerScanResult(LedgerScanStatus.Faulted, Array.Empty<TokenEvent>(), error);
        }
    }

    public IReadOnlyDictionary<string, string> ModelNames() => EmptyNames;

    public IReadOnlyDictionary<string, string>? RoutedModels() => null;
}
