using AgentIsland.Core;

namespace AgentIsland.Model;

/// 纯宿主数据源标识（7 个本机工具/应用），与展示槽位/模型家族正交。
/// 序列化边界保持小写原值（与 DisplayProvider.RawValue / settings.json 100% 兼容）。
public enum HostId
{
    Claude,
    Codex,
    Antigravity,
    Grok,
    Cursor,
    Kimi,
    DeepSeek,
}

/// 纯模型家族宠物槽位（6 个互斥模型桶），与底层宿主数据源正交。
public enum ModelFamilyId
{
    Claude,
    Gpt,
    Gemini,
    Grok,
    Kimi,
    DeepSeek,
}

public static class HostIds
{
    public static readonly HostId[] All =
    {
        HostId.Claude,
        HostId.Codex,
        HostId.Antigravity,
        HostId.Grok,
        HostId.Cursor,
        HostId.Kimi,
        HostId.DeepSeek,
    };

    public static HostId? Parse(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "claude" => HostId.Claude,
        "codex" => HostId.Codex,
        "antigravity" => HostId.Antigravity,
        // 兼容早期 Gemini 时代持久化配置键。
        "gemini" => HostId.Antigravity,
        "grok" => HostId.Grok,
        "cursor" => HostId.Cursor,
        "kimi" => HostId.Kimi,
        "deepseek" => HostId.DeepSeek,
        _ => null,
    };
}

public static class ModelFamilyIds
{
    public static readonly ModelFamilyId[] All =
    {
        ModelFamilyId.Claude,
        ModelFamilyId.Gpt,
        ModelFamilyId.Gemini,
        ModelFamilyId.Grok,
        ModelFamilyId.Kimi,
        ModelFamilyId.DeepSeek,
    };

    public static readonly IReadOnlySet<ModelFamilyId> AllSet = new HashSet<ModelFamilyId>(All);

    public static ModelFamilyId? Parse(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        "claude" => ModelFamilyId.Claude,
        "gpt" or "codex" => ModelFamilyId.Gpt,
        "gemini" or "antigravity" => ModelFamilyId.Gemini,
        "grok" or "cursor" => ModelFamilyId.Grok,
        "kimi" => ModelFamilyId.Kimi,
        "deepseek" => ModelFamilyId.DeepSeek,
        _ => null,
    };
}

public static class HostAndModelIdExtensions
{
    public static HostId ToHostId(this TriggerTool tool) => tool switch
    {
        TriggerTool.Claude => HostId.Claude,
        TriggerTool.Codex => HostId.Codex,
        TriggerTool.Antigravity => HostId.Antigravity,
        TriggerTool.Grok => HostId.Grok,
        TriggerTool.Cursor => HostId.Cursor,
        TriggerTool.Kimi => HostId.Kimi,
        TriggerTool.DeepSeek => HostId.DeepSeek,
        _ => HostId.Claude,
    };

    public static HostId ToHostId(this DisplayProvider provider) => provider switch
    {
        DisplayProvider.Claude => HostId.Claude,
        DisplayProvider.Codex => HostId.Codex,
        DisplayProvider.Antigravity => HostId.Antigravity,
        DisplayProvider.Grok => HostId.Grok,
        DisplayProvider.Cursor => HostId.Cursor,
        DisplayProvider.Kimi => HostId.Kimi,
        DisplayProvider.DeepSeek => HostId.DeepSeek,
        _ => HostId.Claude,
    };

    public static TriggerTool ToTriggerTool(this HostId host) => host switch
    {
        HostId.Claude => TriggerTool.Claude,
        HostId.Codex => TriggerTool.Codex,
        HostId.Antigravity => TriggerTool.Antigravity,
        HostId.Grok => TriggerTool.Grok,
        HostId.Cursor => TriggerTool.Cursor,
        HostId.Kimi => TriggerTool.Kimi,
        HostId.DeepSeek => TriggerTool.DeepSeek,
        _ => TriggerTool.Claude,
    };

    public static DisplayProvider ToDisplayProvider(this HostId host) => host switch
    {
        HostId.Claude => DisplayProvider.Claude,
        HostId.Codex => DisplayProvider.Codex,
        HostId.Antigravity => DisplayProvider.Antigravity,
        HostId.Grok => DisplayProvider.Grok,
        HostId.Cursor => DisplayProvider.Cursor,
        HostId.Kimi => DisplayProvider.Kimi,
        HostId.DeepSeek => DisplayProvider.DeepSeek,
        _ => DisplayProvider.Claude,
    };

    public static string RawValue(this HostId host) => host switch
    {
        HostId.Claude => "claude",
        HostId.Codex => "codex",
        HostId.Antigravity => "antigravity",
        HostId.Grok => "grok",
        HostId.Cursor => "cursor",
        HostId.Kimi => "kimi",
        HostId.DeepSeek => "deepseek",
        _ => "claude",
    };

    public static ModelFamilyId ToModelFamilyId(this DisplayProvider provider) => provider switch
    {
        DisplayProvider.Claude => ModelFamilyId.Claude,
        DisplayProvider.Codex => ModelFamilyId.Gpt,
        DisplayProvider.Antigravity => ModelFamilyId.Gemini,
        DisplayProvider.Grok or DisplayProvider.Cursor => ModelFamilyId.Grok,
        DisplayProvider.Kimi => ModelFamilyId.Kimi,
        DisplayProvider.DeepSeek => ModelFamilyId.DeepSeek,
        _ => ModelFamilyId.Claude,
    };

    public static ModelFamilyId ToModelFamilyId(this HostId host) => host switch
    {
        HostId.Claude => ModelFamilyId.Claude,
        HostId.Codex => ModelFamilyId.Gpt,
        HostId.Antigravity => ModelFamilyId.Gemini,
        HostId.Grok or HostId.Cursor => ModelFamilyId.Grok,
        HostId.Kimi => ModelFamilyId.Kimi,
        HostId.DeepSeek => ModelFamilyId.DeepSeek,
        _ => ModelFamilyId.Claude,
    };

    public static DisplayProvider ToDisplayProvider(this ModelFamilyId family) => family switch
    {
        ModelFamilyId.Claude => DisplayProvider.Claude,
        ModelFamilyId.Gpt => DisplayProvider.Codex,
        ModelFamilyId.Gemini => DisplayProvider.Antigravity,
        ModelFamilyId.Grok => DisplayProvider.Grok,
        ModelFamilyId.Kimi => DisplayProvider.Kimi,
        ModelFamilyId.DeepSeek => DisplayProvider.DeepSeek,
        _ => DisplayProvider.Claude,
    };

    public static string DisplayName(this ModelFamilyId family) => family switch
    {
        ModelFamilyId.Claude => "Claude",
        ModelFamilyId.Gpt => "GPT",
        ModelFamilyId.Gemini => "Gemini",
        ModelFamilyId.Grok => "Grok",
        ModelFamilyId.Kimi => "Kimi",
        ModelFamilyId.DeepSeek => "DeepSeek",
        _ => "Claude",
    };
}
