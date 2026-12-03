using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.WinUI.Shell;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static AgentIsland.WinUI.Settings.SettingsUi;

namespace AgentIsland.WinUI.Settings;

/// One host application on Settings' Sources page (all 7 hosts: Antigravity, Claude,
/// Codex, Kimi, DeepSeek, Grok, Cursor). Shows installation detection status, official
/// subscription Plan chip, official quota pools with reset countdowns (including AGY's
/// 4 buckets), manual Refresh button, terminal Sign in (Claude / Codex), and host-specific
/// notification hook toggles (ClaudeHooks / GrokHooks), completely decoupled from Models
/// drawer visibility.
internal sealed class SourceSection : IDisposable
{
    private readonly DisplayProvider _provider;
    private readonly TextBlock _plan = new();
    private readonly Border _planBadge;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly bool _pixel = Looks.Pixel;
    private readonly RichTextBlock? _pixelStatus;
    private readonly Button? _refreshButton;
    private readonly List<(SettingsCard Card, IQuotaBar Bar, TextBlock Value)> _meters = new();
    private readonly SettingsCard _note;
    private readonly SettingsCard _signIn;
    private readonly Button _signInButton = new();
    private readonly FaceSpinner _signInRing = new() { Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly PixelSpinner _signInSpinner = new() { Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly StackPanel _header;
    private bool _disposed;

    private static bool SupportsQuotaRefresh(DisplayProvider provider) =>
        provider is DisplayProvider.Antigravity or DisplayProvider.Claude or DisplayProvider.Codex or DisplayProvider.Kimi;

    public SourceSection(DisplayProvider provider, Func<XamlRoot?> root)
    {
        _provider = provider;
        if (_pixel) _pixelStatus = PixelStatusText();
        var hostName = ProviderIdentity.HostDisplayName(provider);
        _planBadge = Badge(_plan, provider);
        var header = _header = new StackPanel { Orientation = Orientation.Horizontal };
        AutomationProperties.SetName(header, hostName);
        header.Children.Add(new TextBlock { Text = hostName, VerticalAlignment = VerticalAlignment.Center });
        header.Children.Add(_planBadge);

        object? headerContent = null;
        if (SupportsQuotaRefresh(provider))
        {
            _refreshButton = Button(L10n.Tr("Refresh"), () =>
            {
                if (_disposed || !ProviderVisibilityStore.Shared.IsDetected(_provider)) return;
                AgentReports.RefreshNow(_provider);
            });
            Name(_refreshButton, "Refresh", L10n.Tr("Refresh"));
            headerContent = _refreshButton;
        }

        Expander = new SettingsExpander
        {
            Header = header,
            Description = _pixelStatus is null ? _status : _pixelStatus,
            HeaderIcon = new ImageIcon(),
        };
        if (headerContent is not null) Expander.Content = headerContent;
        Name(Expander, "Details", L10n.Tr("Settings"));
        _ = LoadMarkAsync();

        _note = new SettingsCard { HeaderIcon = Icon("\uE946") };
        Expander.Items.Add(_note);

        _signIn = new SettingsCard { Header = L10n.Tr("Sign in"), HeaderIcon = Icon("\uE8D7") };
        if (provider is DisplayProvider.Claude or DisplayProvider.Codex)
        {
            _signInButton.Click += async (_, _) =>
            {
                if (_disposed || AgentReports.StartSignIn(provider) || root() is not { } xamlRoot) return;
                await Alert(xamlRoot, L10n.Tr("Sign in"), L10n.Tr(provider == DisplayProvider.Claude
                    ? "Claude Code CLI not found. Log in from a terminal with: claude /login"
                    : "Codex CLI not found. Log in from a terminal with: codex login"));
            };
            _signIn.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { Looks.Pixel ? _signInSpinner : _signInRing, _signInButton },
            };
        }
        Expander.Items.Add(_signIn);

        if (provider == DisplayProvider.Claude) Expander.Items.Add(PromptHookCard(root));
        if (provider == DisplayProvider.Grok) Expander.Items.Add(GrokHookCard(root));
    }

    public SettingsExpander Expander { get; }

    public void Update(AgentReport report)
    {
        if (_disposed) return;
        _plan.Text = report.Plan ?? "";
        _planBadge.Visibility = string.IsNullOrEmpty(report.Plan) ? Visibility.Collapsed : Visibility.Visible;
        if (_pixelStatus is not null) SetStatus(_pixelStatus, report.Status, report.Warning);
        else SetStatus(_status, report.Status, report.Warning);

        _header.Opacity = report.Detected ? 1 : 0.65;
        if (Expander.HeaderIcon is { } icon) icon.Opacity = _header.Opacity;

        if (_refreshButton is not null)
        {
            _refreshButton.Visibility = report.Detected ? Visibility.Visible : Visibility.Collapsed;
            _refreshButton.IsEnabled = report.Detected && ProviderVisibilityStore.Shared.IsShown(_provider);
        }

        while (_meters.Count < report.Meters.Count)
        {
            FrameworkElement bar = Looks.Pixel
                ? new PixelBar(30) { VerticalAlignment = VerticalAlignment.Center }
                : new QuotaBar(8) { Width = 180, VerticalAlignment = VerticalAlignment.Center };
            var value = new TextBlock { MinWidth = Looks.Pixel ? 64 : 40, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, Children = { bar, value } };
            var card = new SettingsCard { HeaderIcon = Icon("\uE9D2"), Content = content };
            _meters.Add((card, (IQuotaBar)bar, value));
            Expander.Items.Insert(_meters.Count - 1, card);
        }
        for (var i = 0; i < _meters.Count; i++)
        {
            var (card, bar, value) = _meters[i];
            if (i >= report.Meters.Count)
            {
                card.Visibility = Visibility.Collapsed;
                continue;
            }
            var meter = report.Meters[i];
            card.Visibility = Visibility.Visible;
            card.Header = MeterTitle(meter.Label);
            SetDescription(card, meter.Resets);
            var text = meter.Value;
            var final = meter.Shown ?? 0;
            bar.Set(meter.Shown, Accent(), meter.Used >= 0.9, Brand.IsDark(), (share, warn) =>
            {
                if (_disposed) return;
                value.Text = QuotaCount.Percent(share, final, text);
                if (_pixel) return;
                value.Foreground = Res<Brush>(warn ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
                value.FontWeight = warn ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            });
        }

        _note.Visibility = report.Note is null ? Visibility.Collapsed : Visibility.Visible;
        _note.Header = report.Note ?? "";

        _signIn.Description = report.SignInHint;
        var waiting = report.SignIn == SignInOffer.Waiting;
        _signInRing.IsActive = _signInSpinner.IsActive = waiting;
        _signInRing.Visibility = _signInSpinner.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        _signInButton.IsEnabled = report.SignIn != SignInOffer.Waiting;
        _signInButton.Content = L10n.Tr(report.SignIn switch
        {
            SignInOffer.Waiting => "Waiting for login…",
            SignInOffer.Available => "Sign in",
            _ => "Sign in again",
        });
        Name(_signInButton, "SignIn", _signInButton.Content.ToString()!);
        if (report.SignIn == SignInOffer.Available) _signInButton.Style = Res<Style>("AccentButtonStyle");
        else _signInButton.ClearValue(FrameworkElement.StyleProperty);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _signInRing.IsActive = false;
        _signInSpinner.IsActive = false;
        _meters.Clear();
    }

    internal bool DebugCount(double share)
    {
        if (_meters.FirstOrDefault(meter => meter.Card.Visibility == Visibility.Visible) is not { Bar: { } bar, Value: { } value }) return false;
        bar.Set(share, Accent(), share >= 0.9, Brand.IsDark(), (shown, warn) =>
        {
            if (_disposed) return;
            value.Text = $"{(int)Math.Round(shown * 100)}%";
            if (_pixel) return;
            value.Foreground = Res<Brush>(warn ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
            value.FontWeight = warn ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        });
        return true;
    }

    private void Name(DependencyObject control, string id, string label)
    {
        AutomationProperties.SetName(control, $"{ProviderIdentity.HostDisplayName(_provider)} · {label}");
        AutomationProperties.SetAutomationId(control, $"Source.{_provider.RawValue()}.{id}");
    }

    private Windows.UI.Color Accent()
    {
        if (Looks.Pixel) return PixelTokens.Agent(_provider.Character(), Brand.IsDark());
        return Brand.Rgb(Brand.Readable(DrawerLooks.Swatch(_provider.Character(), DrawerStore.Shared.Theme), Brand.IsDark()));
    }

    private SettingsCard PromptHookCard(Func<XamlRoot?> root)
    {
        var toggle = new ToggleSwitch { IsOn = ClaudeHooks.IsInstalled(), OnContent = L10n.Tr("On"), OffContent = L10n.Tr("Off") };
        UseKit(toggle);
        AutomationProperties.SetName(toggle, $"Claude · {L10n.Tr("Permission prompts")}");
        AutomationProperties.SetAutomationId(toggle, "Source.claude.PermissionPrompts");
        var settling = false;
        var pending = 0;
        toggle.Toggled += async (_, _) =>
        {
            if (settling || _disposed) return;
            var wanted = toggle.IsOn;
            pending++;
            var error = await Task.Run(() => ClaudeHooks.SetInstalled(wanted));
            if (--pending == 0 && error is null && !_disposed && toggle.IsOn != ClaudeHooks.IsInstalled())
            {
                wanted = toggle.IsOn;
                error = await Task.Run(() => ClaudeHooks.SetInstalled(wanted));
            }
            if (error is null || _disposed) return;
            settling = true;
            toggle.IsOn = !wanted;
            settling = false;
            if (root() is { } xamlRoot) await Alert(xamlRoot, L10n.Tr("Couldn't change Claude Code's settings"), error);
        };
        return new SettingsCard
        {
            Header = L10n.Tr("Permission prompts"),
            Description = new TextBlock
            {
                Text = L10n.Tr("Shows when Claude Code waits for you to approve a tool. Adds a small hook to Claude Code's settings.json that records only the session and the prompt type; sessions started afterwards pick it up."),
                TextWrapping = TextWrapping.Wrap,
            },
            HeaderIcon = Icon("\uE8D7"),
            Content = toggle,
        };
    }

    private SettingsCard GrokHookCard(Func<XamlRoot?> root)
    {
        var conflict = GrokHooks.Conflicts();
        var toggle = new ToggleSwitch { IsOn = GrokHooks.IsInstalled(), IsEnabled = !conflict, OnContent = L10n.Tr("On"), OffContent = L10n.Tr("Off") };
        UseKit(toggle);
        AutomationProperties.SetName(toggle, $"Grok · {L10n.Tr("Permission prompts")}");
        AutomationProperties.SetAutomationId(toggle, "Source.grok.PermissionPrompts");
        var settling = false;
        var pending = 0;
        toggle.Toggled += async (_, _) =>
        {
            if (settling || _disposed) return;
            var wanted = toggle.IsOn;
            pending++;
            var error = await Task.Run(() => GrokHooks.SetInstalled(wanted));
            if (--pending == 0 && error is null && !_disposed && toggle.IsOn != GrokHooks.IsInstalled())
            {
                wanted = toggle.IsOn;
                error = await Task.Run(() => GrokHooks.SetInstalled(wanted));
            }
            DebugTrace.Write($"grok hook switch: wanted {wanted}, error {error ?? "none"}, installed {GrokHooks.IsInstalled()}");
            if (error is null || _disposed) return;
            settling = true;
            toggle.IsOn = !wanted;
            settling = false;
            if (root() is { } xamlRoot) await Alert(xamlRoot, L10n.Tr("Couldn't change Grok's hooks"), error);
        };
        return new SettingsCard
        {
            Header = L10n.Tr("Permission prompts"),
            Description = new TextBlock
            {
                Text = conflict
                    ? L10n.Tr("A file named agentisland-notify.json is already in ~/.grok/hooks and isn't Limen's, so this stays off.")
                    : L10n.Tr("Shows when Grok waits for you to approve a tool. Adds one hook file, agentisland-notify.json, to ~/.grok/hooks that records only the session and the prompt type; sessions started afterwards pick it up."),
                TextWrapping = TextWrapping.Wrap,
            },
            HeaderIcon = Icon("\uE8D7"),
            Content = toggle,
        };
    }

    private async Task LoadMarkAsync()
    {
        if (Looks.Pixel)
        {
            Expander.HeaderIcon = new ImageIcon { Source = PixelIcons.Face(_provider), Opacity = _header.Opacity };
            return;
        }
        var dark = Brand.IsDark();
        Puck.SetTint(Expander, new SolidColorBrush(ClassicTokens.Tint(ClassicTokens.Identity(_provider, dark), dark)));
        if (await Brand.MarkAsync(_provider, dark) is { } mark && !_disposed)
        {
            Expander.HeaderIcon = new ImageIcon { Source = mark, Width = 18, Height = 18, Opacity = _header.Opacity };
        }
    }
}
