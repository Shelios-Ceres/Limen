using AgentIsland.Usage;

namespace AgentIsland.Localization;

/// Provider/network error strings are internal contract identifiers — the
/// activity monitor pattern-matches on the English text — so they stay
/// English in the stores and get localized only at display time.
public static class ErrorDisplay
{
    public static string Localize(string error)
    {
        if (!L10n.IsChinese) return error;
        return error switch
        {
            // 探测 Claude 额度的几种结果（ClaudeUsageProbe）。都不是“需要登录”。
            ClaudeUsageProbe.NoSubscriptionMessage => "当前登录没有订阅额度",
            ClaudeUsageProbe.NoAccountMessage => "Claude Code 里没有登录账号（或在用 API key）",
            ClaudeUsageProbe.NotInstalledMessage => "装 Claude Code 并登录一次就能看到额度",
            ClaudeUsageProbe.MacNotEnabledMessage => "Mac 上 Claude 额度暂未启用",
            ClaudeUsageProbe.NoReadingMessage => "这次没取到额度，请在 Claude Code 里重新登录",
            ClaudeUsageProbe.NoResponseMessage => "Claude Code 没有返回额度（可能需要更新）",
            // Antigravity 额度探测（AntigravityUsageProbe）。全部为脱敏静态文案。
            AntigravityUsageProbe.NotInstalledMessage => "安装 Antigravity CLI (agy) 后即可查看额度",
            AntigravityUsageProbe.UnsupportedVersionMessage => "请更新 Antigravity CLI (agy) 以查看额度",
            AntigravityUsageProbe.AuthFailedMessage => "请在 Antigravity 中重新登录以刷新额度",
            AntigravityUsageProbe.NoResponseMessage => "暂时无法获取 Antigravity 额度",
            AntigravityUsageProbe.TimeoutMessage => "获取 Antigravity 额度超时",
            AntigravityUsageProbe.OfflineMessage => "当前离线，已暂停刷新 Antigravity 额度",
            AntigravityUsageProbe.MacNotEnabledMessage => "Mac 上 Antigravity 额度暂未启用",
            "no codex auth" => "未找到 Codex 登录",
            "rate limited" => "已限流",
            "parse error" => "解析失败",
            "bad response" => "响应异常",
            _ when error.StartsWith("http ", StringComparison.OrdinalIgnoreCase) => "HTTP 错误 " + error[5..],
            _ => error,
        };
    }
}
