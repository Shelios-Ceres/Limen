using AgentIsland.Core;
using AgentIsland.Cost;
using AgentIsland.Model;
using AgentIsland.Usage;

namespace AgentIsland.Connectors;

internal sealed class DelegateInstallationProbe(Func<bool> detect) : IInstallationProbe
{
    public bool IsDetected() => detect();
}

internal sealed class ProcessSurfaceSpec(
    HostId hostId,
    IReadOnlyList<ProcessMatchRule> processRules,
    IReadOnlyList<ProcessMatchRule> desktopAppRules,
    IReadOnlyList<string> presenceOnlyNames,
    IReadOnlyList<AgentSurface> surfaces) : IProcessSurfaceSpec
{
    public HostId HostId => hostId;
    public IReadOnlyList<ProcessMatchRule> ProcessRules => processRules;
    public IReadOnlyList<ProcessMatchRule> DesktopAppRules => desktopAppRules;
    public IReadOnlyList<string> PresenceOnlyNames => presenceOnlyNames;
    public IReadOnlyList<AgentSurface> Surfaces => surfaces;
}

internal sealed class DelegateSignInCapability(Func<SignInState> state, Func<bool> start) : ISignInCapability
{
    public SignInState SignIn() => state();
    public void StartSignIn() => _ = start();
    public bool TryStartSignIn() => start();
}

internal sealed class HostConnector(
    HostDescriptor descriptor,
    IInstallationProbe? installationProbe,
    IProcessSurfaceSpec? processSurfaceSpec,
    ITokenLedgerSource? tokenLedger,
    IQuotaSource? quotaSource,
    ISignInCapability? signInCapability) : IHostConnector
{
    public HostDescriptor Descriptor => descriptor;
    public IInstallationProbe? InstallationProbe => installationProbe;
    public IProcessSurfaceSpec? ProcessSurfaceSpec => processSurfaceSpec;
    public ITokenLedgerSource? TokenLedger => tokenLedger;
    public IQuotaSource? QuotaSource => quotaSource;
    public ISignInCapability? SignInCapability => signInCapability;
}

/// 7 宿主统一能力注册表：集中管理宿主元信息、安装探测、进程入口规范、账本读取、官方额度与登录能力。
public static class HostRegistry
{
    private const string ClaudeCodePackage = @"@anthropic-ai\claude-code";

    private static readonly IReadOnlySet<ModelFamilyId> GptOnly = new HashSet<ModelFamilyId> { ModelFamilyId.Gpt };
    private static readonly IReadOnlySet<ModelFamilyId> GrokOnly = new HashSet<ModelFamilyId> { ModelFamilyId.Grok };
    private static readonly IReadOnlySet<ModelFamilyId> DeepSeekOnly = new HashSet<ModelFamilyId> { ModelFamilyId.DeepSeek };

    private static readonly IHostConnector[] Connectors = BuildConnectors();
    private static readonly Dictionary<HostId, IHostConnector> ByHost =
        Connectors.ToDictionary(c => c.Descriptor.HostId);

    public static IReadOnlyList<IHostConnector> All => Connectors;

    public static IReadOnlyList<ITokenLedgerSource> LedgerSources { get; } =
        Connectors.Select(c => c.TokenLedger).OfType<ITokenLedgerSource>().ToArray();

    public static IReadOnlyList<IQuotaSource> QuotaSources { get; } =
        Connectors.Select(c => c.QuotaSource).OfType<IQuotaSource>().ToArray();

    public static IReadOnlyList<(HostId HostId, IInstallationProbe Probe)> InstallationProbes { get; } =
        Connectors
            .Where(c => c.InstallationProbe is not null)
            .Select(c => (c.Descriptor.HostId, c.InstallationProbe!))
            .ToArray();

    public static IHostConnector For(HostId host) =>
        ByHost.TryGetValue(host, out var connector) ? connector : ByHost[HostId.Claude];

    public static IHostConnector For(DisplayProvider provider) => For(provider.ToHostId());

    public static IHostConnector For(TriggerTool tool) => For(tool.ToHostId());

    private static IHostConnector[] BuildConnectors() =>
    [
        new HostConnector(
            new HostDescriptor(
                HostId.Claude,
                ModelFamilyId.Claude,
                DisplayName: "Claude",
                HostBadge: "via Claude",
                Accent: 0xCC785C,
                CliName: "claude",
                MissingCopy: "Not detected — install Claude Code and sign in",
                SignInHintCopy: "Opens a terminal running claude /login",
                ReprobePeriodically: false),
            new DelegateInstallationProbe(() =>
                IslandPaths.ClaudeConfigRoots.Any(Directory.Exists)
                || IslandPaths.ClaudeProjectRoots.Any(Directory.Exists)),
            new ProcessSurfaceSpec(
                HostId.Claude,
                [
                    new ProcessMatchRule("claude"),
                    new ProcessMatchRule("node", ClaudeCodePackage),
                    new ProcessMatchRule("bun", ClaudeCodePackage),
                ],
                Array.Empty<ProcessMatchRule>(),
                Array.Empty<string>(),
                [AgentSurface.ClaudeApp, AgentSurface.ClaudeCode]),
            new DelegateTokenLedgerSource(
                HostId.Claude,
                ModelFamilyIds.AllSet,
                ClaudeLogReader.Scan),
            new ClaudeQuotaSource(),
            new DelegateSignInCapability(
                () =>
                {
                    if (UsageStore.Shared.ClaudeReauthInProgress) return SignInState.Waiting;
                    return !ProviderVisibilityStore.Shared.ClaudeDetected ? SignInState.Available : SignInState.None;
                },
                () => UsageStore.Shared.SignInClaudeInTerminal())),

        new HostConnector(
            new HostDescriptor(
                HostId.Codex,
                ModelFamilyId.Gpt,
                DisplayName: "Codex",
                HostBadge: "via Codex",
                Accent: 0x5AA8F0,
                CliName: "codex",
                MissingCopy: "Not detected — install the Codex CLI and sign in",
                SignInHintCopy: "Opens a terminal running codex login",
                ReprobePeriodically: false),
            new DelegateInstallationProbe(() => Directory.Exists(IslandPaths.CodexHome)),
            new ProcessSurfaceSpec(
                HostId.Codex,
                [new ProcessMatchRule("codex")],
                Array.Empty<ProcessMatchRule>(),
                Array.Empty<string>(),
                [AgentSurface.CodexApp, AgentSurface.CodexCli]),
            new DelegateTokenLedgerSource(
                HostId.Codex,
                GptOnly,
                CodexLogReader.Scan),
            new CodexQuotaSource(),
            new DelegateSignInCapability(
                () =>
                {
                    var store = UsageStore.Shared;
                    if (store.CodexReauthInProgress) return SignInState.Waiting;
                    var codex = store.Codex;
                    return AgentReports.MentionsAuthFailure(codex.FiveHour.Error)
                        || AgentReports.MentionsAuthFailure(codex.Weekly.Error)
                        || !ProviderVisibilityStore.Shared.CodexDetected
                        ? SignInState.Available
                        : SignInState.None;
                },
                () => UsageStore.Shared.ReauthenticateCodex())),

        new HostConnector(
            new HostDescriptor(
                HostId.Antigravity,
                ModelFamilyId.Gemini,
                DisplayName: "Antigravity",
                HostBadge: "via AGY",
                Accent: 0x4285F4,
                CliName: "agy",
                MissingCopy: "Not detected — run antigravity once",
                SignInHintCopy: "Sign in with the antigravity CLI or the Antigravity app",
                ReprobePeriodically: true),
            new DelegateInstallationProbe(() => AntigravityCredentials.Detected),
            new ProcessSurfaceSpec(
                HostId.Antigravity,
                [new ProcessMatchRule("antigravity"), new ProcessMatchRule("agy")],
                Array.Empty<ProcessMatchRule>(),
                Array.Empty<string>(),
                [AgentSurface.AntigravityApp, AgentSurface.AgyCli]),
            new DelegateTokenLedgerSource(
                HostId.Antigravity,
                ModelFamilyIds.AllSet,
                AntigravityLogReader.Scan,
                AntigravityLogReader.ModelNames),
            new AntigravityQuotaSource(),
            signInCapability: null),

        new HostConnector(
            new HostDescriptor(
                HostId.Grok,
                ModelFamilyId.Grok,
                DisplayName: "Grok",
                HostBadge: "via Grok",
                Accent: 0xD8DEE4,
                CliName: "grok",
                MissingCopy: "Not detected — run grok once",
                SignInHintCopy: "Sign in with the grok CLI",
                ReprobePeriodically: true,
                CharacterMissingCopy: "Not detected — run grok once, or open Grok Build desktop (Cursor) once",
                CharacterSignInHintCopy: "Sign in with the grok CLI, or inside Grok Build desktop (Cursor)"),
            new DelegateInstallationProbe(() =>
                ProviderVisibilityStore.DetectGrok(Directory.Exists, File.Exists, GrokBot.Installed)),
            new ProcessSurfaceSpec(
                HostId.Grok,
                [new ProcessMatchRule("grok")],
                Array.Empty<ProcessMatchRule>(),
                [GrokBot.ProcessName],
                [AgentSurface.GrokBot, AgentSurface.GrokCli]),
            new DelegateTokenLedgerSource(
                HostId.Grok,
                GrokOnly,
                GrokLogReader.Scan),
            quotaSource: null,
            signInCapability: null),

        new HostConnector(
            new HostDescriptor(
                HostId.Cursor,
                ModelFamilyId.Grok,
                DisplayName: "Cursor",
                HostBadge: "via Cursor",
                Accent: 0xF5F3EE,
                CliName: null,
                MissingCopy: "Not detected — open Grok Build desktop (Cursor) once",
                SignInHintCopy: "Sign in inside Grok Build desktop (Cursor)",
                ReprobePeriodically: true),
            new DelegateInstallationProbe(() => File.Exists(IslandPaths.CursorStateDb)),
            new ProcessSurfaceSpec(
                HostId.Cursor,
                [new ProcessMatchRule("cursor")],
                Array.Empty<ProcessMatchRule>(),
                Array.Empty<string>(),
                [AgentSurface.Cursor]),
            new CursorTokenLedgerSource(),
            quotaSource: null,
            signInCapability: null),

        new HostConnector(
            new HostDescriptor(
                HostId.Kimi,
                ModelFamilyId.Kimi,
                DisplayName: "Kimi",
                HostBadge: "via Kimi",
                Accent: 0x2E8FF7,
                CliName: "kimi",
                MissingCopy: "Not detected — open Kimi once",
                SignInHintCopy: "Sign in inside Kimi Code; its plan usage syncs whenever the app or the CLI signs in",
                ReprobePeriodically: true),
            new DelegateInstallationProbe(() =>
                Directory.Exists(IslandPaths.KimiSessionsRoot)
                || Directory.Exists(IslandPaths.KimiWorkSessionsRoot)),
            new ProcessSurfaceSpec(
                HostId.Kimi,
                [new ProcessMatchRule("kimi", ".kimi-code"), new ProcessMatchRule("Kimi Code")],
                [
                    new ProcessMatchRule("Kimi", "kimi-desktop"),
                    new ProcessMatchRule("Kimi", @"Kimi.app\Contents\MacOS\Kimi"),
                ],
                Array.Empty<string>(),
                [AgentSurface.KimiApp, AgentSurface.KimiCli]),
            new DelegateTokenLedgerSource(
                HostId.Kimi,
                ModelFamilyIds.AllSet,
                KimiLogReader.Scan,
                KimiLogReader.ModelNames,
                KimiLogReader.RoutedModels),
            new KimiQuotaSource(),
            signInCapability: null),

        new HostConnector(
            new HostDescriptor(
                HostId.DeepSeek,
                ModelFamilyId.DeepSeek,
                DisplayName: "DeepSeek",
                HostBadge: "via DeepSeek",
                Accent: 0x4D6BFE,
                CliName: null,
                MissingCopy: "Not detected — open DeepSeek Harness once",
                SignInHintCopy: "Read from DeepSeek Harness's local sessions; no sign-in needed",
                ReprobePeriodically: true),
            new DelegateInstallationProbe(() => Directory.Exists(IslandPaths.DeepSeekSessionsRoot)),
            new ProcessSurfaceSpec(
                HostId.DeepSeek,
                [new ProcessMatchRule("DeepSeek Harness")],
                Array.Empty<ProcessMatchRule>(),
                Array.Empty<string>(),
                [AgentSurface.DeepSeekApp]),
            new DelegateTokenLedgerSource(
                HostId.DeepSeek,
                DeepSeekOnly,
                DeepSeekLogReader.Scan),
            quotaSource: null,
            signInCapability: null),
    ];
}
