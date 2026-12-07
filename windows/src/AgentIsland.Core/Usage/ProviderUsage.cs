using AgentIsland.Connectors;
using AgentIsland.Model;

namespace AgentIsland.Usage;

/// One AppUsage per provider. Delegates to HostRegistry's IQuotaSource so
/// providers without an official quota return AppUsage.Empty automatically.
public static class ProviderUsage
{
    public static AppUsage For(DisplayProvider provider) =>
        HostRegistry.For(provider).QuotaSource?.AppUsageSnapshot() ?? AppUsage.Empty;
}
