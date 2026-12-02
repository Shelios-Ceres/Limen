namespace AgentIsland.Usage;

/// Antigravity 单个额度桶：UsedPercent 归一化为 [0, 1]（与 WindowUsage / KimiQuotaWindow 一致），
/// ResetAt 为 null 表示窗口未开始或无有效重置时间（如 1970-01-01 epoch 归一化结果）。
public sealed record AntigravityQuotaBucket(double UsedPercent, DateTimeOffset? ResetAt);

/// Antigravity 4 桶额度快照：仅含脱敏后的数值与重置时间，绝不保存邮箱、账号 ID 或原始响应。
public sealed record AntigravityQuotaSnapshot(
    AntigravityQuotaBucket? GeminiFiveHour,
    AntigravityQuotaBucket? GeminiWeekly,
    AntigravityQuotaBucket? ThirdPartyFiveHour,
    AntigravityQuotaBucket? ThirdPartyWeekly)
{
    public bool HasAny =>
        GeminiFiveHour is not null
        || GeminiWeekly is not null
        || ThirdPartyFiveHour is not null
        || ThirdPartyWeekly is not null;
}

/// 24h 本地持久化信封（存储于 AntigravityUsageStore.lastSnapshot.v2）。
public sealed class AntigravityCachedSnapshot
{
    public AntigravityQuotaSnapshot? Snapshot { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}
