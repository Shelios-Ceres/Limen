using AgentIsland.Connectors;
using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Usage;

namespace AgentIsland.Model;

public enum SignInOffer
{
    None,
    Available,
    Waiting,
}

/// Everything Settings says about one agent: whether this machine has it,
/// its plan and account, how fresh its numbers are, what is wrong if
/// anything, its quota windows and tokens, and whether the app can start a
/// sign-in for it.
public sealed record AgentReport(
    DisplayProvider Provider,
    bool Detected,
    string? Plan,
    string Status,
    string? Warning,
    IReadOnlyList<StatusMeter> Meters,
    StatusTokens? Tokens,
    string? Note,
    SignInOffer SignIn,
    string SignInHint);

public static class AgentReports
{
    /// Grok's report covers Cursor too, which works under its character.
    public static AgentReport For(DisplayProvider provider)
    {
        var detected = ProviderVisibilityStore.Shared.IsCharacterDetected(provider);
        var warnings = detected ? Warnings(provider) : Array.Empty<string>();
        return new AgentReport(
            provider,
            detected,
            detected ? Plan(provider) : null,
            detected ? Status(provider) : L10n.Tr(Missing(provider)),
            warnings.Count > 0 ? string.Join(" · ", warnings) : null,
            detected ? StatusCards.Meters(provider) : Array.Empty<StatusMeter>(),
            detected ? StatusCards.Tokens(provider) : null,
            detected ? StatusCards.Note(provider) : null,
            SignIn(provider),
            L10n.Tr(SignInHint(provider)));
    }

    /// Strict per-host report for the Settings Sources page: checks IsDetected(provider)
    /// directly so Grok and Cursor each show their own true installation status,
    /// independent of model-family drawer visibility.
    public static AgentReport ForHost(DisplayProvider provider)
    {
        var detected = ProviderVisibilityStore.Shared.IsDetected(provider);
        var warnings = detected ? Warnings(provider) : Array.Empty<string>();
        return new AgentReport(
            provider,
            detected,
            detected ? Plan(provider) : null,
            detected ? Status(provider) : L10n.Tr(MissingHost(provider)),
            warnings.Count > 0 ? string.Join(" · ", warnings) : null,
            detected ? StatusCards.Meters(provider) : Array.Empty<StatusMeter>(),
            null,
            detected ? StatusCards.Note(provider) : null,
            SignIn(provider),
            L10n.Tr(SignInHintHost(provider)));
    }

    private static string MissingHost(DisplayProvider provider) =>
        HostRegistry.For(provider).Descriptor.MissingCopy;

    private static string SignInHintHost(DisplayProvider provider) =>
        HostRegistry.For(provider).Descriptor.SignInHintCopy;

    private static string Missing(DisplayProvider provider) =>
        HostRegistry.For(provider).Descriptor.MissingCopyForCharacter;

    /// Where signing in happens. Only hosts with ISignInCapability can be started from
    /// here; the others own their login flows.
    private static string SignInHint(DisplayProvider provider) =>
        HostRegistry.For(provider).Descriptor.SignInHintCopyForCharacter;

    internal static string? Plan(DisplayProvider provider) =>
        HostRegistry.For(provider).QuotaSource?.PlanBadge;

    /// Freshness first: when the numbers were last synced, or that only local
    /// logs are read (Grok, Cursor and DeepSeek have no quota).
    private static string Status(DisplayProvider provider)
    {
        if (HostRegistry.For(provider).QuotaSource is not { } quota)
            return L10n.Tr("Local sessions only — no quota to sync");
        return quota.LastUpdated is { } stamp
            ? L10n.TrFormat("synced {0}", Formatting.RelativeAgo(DateTimeOffset.Now - stamp, L10n.IsChinese))
            : quota.HostId == HostId.Codex ? quota.AwaitingText : L10n.Tr("Waiting for the first sync");
    }

    internal static IReadOnlyList<string> Warnings(DisplayProvider provider) =>
        Warning(provider) is { } own ? new[] { own } : Array.Empty<string>();

    internal static string? Warning(DisplayProvider provider)
    {
        var raw = HostRegistry.For(provider).QuotaSource?.ErrorCaption;
        // Some stores localize their caption when they set it; the pixel
        // panels read in English, so it is relocalized as it is shown.
        return raw is null ? null : L10n.Relocalize(ErrorDisplay.Localize(raw));
    }

    /// A failed refresh still needs an explanation when old numbers survive.
    internal static string? WindowError(AppUsage usage)
    {
        foreach (var window in new[] { usage.FiveHour, usage.Weekly })
        {
            if (window.Error is { Length: > 0 } error && error != "no data") return error;
        }
        return null;
    }

    private static SignInOffer SignIn(DisplayProvider provider) =>
        HostRegistry.For(provider).SignInCapability?.SignIn() switch
        {
            SignInState.Available => SignInOffer.Available,
            SignInState.Waiting => SignInOffer.Waiting,
            _ => SignInOffer.None,
        };

    internal static bool MentionsAuthFailure(string? message) =>
        message is not null
        && (message.Contains("auth", StringComparison.OrdinalIgnoreCase)
            || message.Contains("login", StringComparison.OrdinalIgnoreCase)
            || message.Contains("401", StringComparison.Ordinal)
            || message.Contains("403", StringComparison.Ordinal));

    /// Starts the provider's own sign-in; false when its CLI is missing.
    public static bool StartSignIn(DisplayProvider provider) =>
        HostRegistry.For(provider).SignInCapability?.TryStartSignIn() ?? false;

    /// A fetch now instead of at the next poll, for the provider's own store.
    public static void RefreshNow(DisplayProvider provider)
    {
        if (!ProviderVisibilityStore.Shared.IsShown(provider)) return;
        QuotaCoordinator.Shared.RefreshHost(provider.ToHostId(), manual: true);
        Cost.CostStore.Shared.Refresh();
    }
}
