using AgentIsland.Connectors;
using AgentIsland.Core;

namespace AgentIsland.Model;

/// One authority for "what does this provider look like": display name,
/// brand colours, CLI executable. Delegates to HostRegistry and ModelFamilyId
/// so host metadata has a single source of truth.
public static class ProviderIdentity
{
    /// The short product name: host labels, Settings, macOS bridge.
    public static string DisplayName(DisplayProvider provider) =>
        HostRegistry.For(provider).Descriptor.DisplayName;

    public static string DisplayName(TriggerTool tool) => DisplayName(tool.ToDisplayProvider());

    public static string DisplayName(HostId host) => HostRegistry.For(host).Descriptor.DisplayName;

    /// Model-family display name used on model-first surfaces (HoverCard, drawer menu, tray).
    public static string ModelDisplayName(DisplayProvider provider) =>
        provider.ToModelFamilyId().DisplayName();

    public static string ModelDisplayName(TriggerTool tool) => ModelDisplayName(tool.ToDisplayProvider());

    public static string ModelDisplayName(ModelFamilyId family) => family.DisplayName();

    /// Host application display name for provenance tags and quota pool labels.
    public static string HostDisplayName(DisplayProvider provider) => DisplayName(provider);

    public static string HostDisplayName(TriggerTool tool) => DisplayName(tool);

    public static string HostDisplayName(HostId host) => DisplayName(host);

    /// Brand accent. Grok's steel and Cursor's bone are near-white: on light
    /// surfaces use the ink stand-ins the UI themes define.
    public static uint Accent(DisplayProvider provider) =>
        HostRegistry.For(provider).Descriptor.Accent;

    public static uint Accent(TriggerTool tool) => Accent(tool.ToDisplayProvider());

    public static uint Accent(HostId host) => HostRegistry.For(host).Descriptor.Accent;

    /// CLI executable name; null where the product is app-only.
    public static string? CliName(DisplayProvider provider) =>
        HostRegistry.For(provider).Descriptor.CliName;

    public static string? CliName(TriggerTool tool) => CliName(tool.ToDisplayProvider());

    public static string? CliName(HostId host) => HostRegistry.For(host).Descriptor.CliName;
}
