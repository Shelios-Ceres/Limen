using AgentIsland.Core;

namespace AgentIsland.Model;

/// One authority for "what does this provider look like": display name,
/// brand colours, CLI executable. Colours are 0xRRGGBB so each UI framework
/// builds its own colour type from them.
public static class ProviderIdentity
{
    /// The short product name: host labels, Settings, macOS bridge.
    public static string DisplayName(DisplayProvider provider) => provider switch
    {
        DisplayProvider.Claude => "Claude",
        DisplayProvider.Codex => "Codex",
        DisplayProvider.Antigravity => "Antigravity",
        DisplayProvider.Grok => "Grok",
        DisplayProvider.Cursor => "Cursor",
        DisplayProvider.Kimi => "Kimi",
        DisplayProvider.DeepSeek => "DeepSeek",
        _ => "Claude",
    };

    public static string DisplayName(TriggerTool tool) => DisplayName(tool.ToDisplayProvider());

    /// Model-family display name used on model-first surfaces (HoverCard, drawer menu, tray).
    public static string ModelDisplayName(DisplayProvider provider) => provider switch
    {
        DisplayProvider.Antigravity => "Gemini",
        DisplayProvider.Claude => "Claude",
        DisplayProvider.Codex => "GPT",
        DisplayProvider.Kimi => "Kimi",
        DisplayProvider.DeepSeek => "DeepSeek",
        DisplayProvider.Grok or DisplayProvider.Cursor => "Grok",
        _ => "Claude",
    };

    public static string ModelDisplayName(TriggerTool tool) => ModelDisplayName(tool.ToDisplayProvider());

    /// Host application display name for provenance tags and quota pool labels.
    public static string HostDisplayName(DisplayProvider provider) => DisplayName(provider);

    public static string HostDisplayName(TriggerTool tool) => DisplayName(tool);

    /// Character title for the active routing mode: model family in ByModel, host name in ByHost.
    public static string CharacterDisplayName(DisplayProvider provider, PetRoutingMode mode) =>
        mode == PetRoutingMode.ByHost ? HostDisplayName(provider) : ModelDisplayName(provider);

    /// Brand accent. Grok's steel and Cursor's bone are near-white: on light
    /// surfaces use the ink stand-ins the UI themes define.
    public static uint Accent(DisplayProvider provider) => provider switch
    {
        DisplayProvider.Claude => 0xCC785C,      // terracotta
        DisplayProvider.Codex => 0x5AA8F0,       // sky blue
        DisplayProvider.Antigravity => 0x4285F4, // Google blue
        DisplayProvider.Grok => 0xD8DEE4,        // cool steel
        DisplayProvider.Cursor => 0xF5F3EE,      // bone
        DisplayProvider.Kimi => 0x2E8FF7,        // mascot blue
        DisplayProvider.DeepSeek => 0x4D6BFE,    // whale indigo
        _ => 0xCC785C,
    };

    public static uint Accent(TriggerTool tool) => Accent(tool.ToDisplayProvider());

    /// CLI executable name; null where the product is app-only.
    public static string? CliName(DisplayProvider provider) => provider switch
    {
        DisplayProvider.Claude => "claude",
        DisplayProvider.Codex => "codex",
        DisplayProvider.Antigravity => "agy",
        DisplayProvider.Grok => "grok",
        DisplayProvider.Kimi => "kimi",
        _ => null,
    };

    public static string? CliName(TriggerTool tool) => CliName(tool.ToDisplayProvider());
}
