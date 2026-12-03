using AgentIsland.Model;

namespace AgentIsland.Core;

/// Pure router mapping model identifiers and host tools to desktop characters.
/// Never alters ScannedSession.Tool or ProviderVisibilityStore detection/shown state.
public static class ModelFamilyRouter
{
    /// Resolves a raw model identifier (including provider-prefixed forms such as
    /// "anthropic/claude-opus-4-6" or "openrouter/openai/gpt-5") to its canonical
    /// model-family DisplayProvider, or null when unknown / synthetic so callers
    /// safely fall back to the host tool.
    public static DisplayProvider? FamilyOf(string? modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return null;
        var normalized = modelId.Trim().ToLowerInvariant();
        if (IsSynthetic(normalized)) return null;

        var slash = normalized.LastIndexOf('/');
        if (slash >= 0 && slash + 1 < normalized.Length)
        {
            var leaf = normalized[(slash + 1)..];
            if (IsSynthetic(leaf)) return null;
            if (MatchFamily(leaf) is { } leafFamily) return leafFamily;
        }

        return MatchFamily(normalized);
    }

    /// Routes a session to its target desktop character under the chosen mode.
    public static DisplayProvider Route(TriggerTool hostTool, string? modelId, PetRoutingMode mode) => mode switch
    {
        PetRoutingMode.ByHost => hostTool.ToDisplayProvider().Character(),
        _ => (FamilyOf(modelId) ?? hostTool.ToDisplayProvider()).Character(),
    };

    /// Compact host provenance badge shown on cross-host HoverCard task rows.
    public static string HostBadge(TriggerTool hostTool) => hostTool switch
    {
        TriggerTool.Antigravity => "via AGY",
        TriggerTool.Claude => "via Claude",
        TriggerTool.Codex => "via Codex",
        TriggerTool.DeepSeek => "via DeepSeek",
        TriggerTool.Kimi => "via Kimi",
        TriggerTool.Grok => "via Grok",
        TriggerTool.Cursor => "via Cursor",
        _ => "via " + hostTool,
    };

    internal static bool IsSynthetic(string value) =>
        value.Equals("<synthetic>", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("synthetic", StringComparison.OrdinalIgnoreCase);

    private static DisplayProvider? MatchFamily(string value)
    {
        if (value.Length == 0 || value == "cursor") return null;

        if (value.StartsWith("gemini", StringComparison.Ordinal))
            return DisplayProvider.Antigravity;

        if (value == "claude"
            || value.StartsWith("claude-", StringComparison.Ordinal)
            || value.StartsWith("claude_", StringComparison.Ordinal))
        {
            return DisplayProvider.Claude;
        }

        if (value == "gpt"
            || value.StartsWith("gpt-", StringComparison.Ordinal)
            || value == "o1"
            || value.StartsWith("o1-", StringComparison.Ordinal)
            || value == "o3"
            || value.StartsWith("o3-", StringComparison.Ordinal)
            || value == "o4"
            || value.StartsWith("o4-", StringComparison.Ordinal)
            || value.StartsWith("codex", StringComparison.Ordinal))
        {
            return DisplayProvider.Codex;
        }

        if (value == "deepseek"
            || value.StartsWith("deepseek-", StringComparison.Ordinal)
            || value.StartsWith("deepseek_", StringComparison.Ordinal))
        {
            return DisplayProvider.DeepSeek;
        }

        if (value == "kimi"
            || value.StartsWith("kimi-", StringComparison.Ordinal)
            || value.StartsWith("kimi_", StringComparison.Ordinal)
            || value == "moonshot"
            || value.StartsWith("moonshot-", StringComparison.Ordinal)
            || value.StartsWith("moonshot_", StringComparison.Ordinal)
            || value.StartsWith("k2", StringComparison.Ordinal)
            || value == "k3"
            || value.StartsWith("k3-", StringComparison.Ordinal)
            || value.StartsWith("k3.", StringComparison.Ordinal)
            || value.StartsWith("k3_", StringComparison.Ordinal)
            || value.StartsWith("k3d1", StringComparison.Ordinal))
        {
            return DisplayProvider.Kimi;
        }

        if (value == "grok"
            || value.StartsWith("grok-", StringComparison.Ordinal)
            || value.StartsWith("grok_", StringComparison.Ordinal))
        {
            return DisplayProvider.Grok;
        }

        return null;
    }
}
