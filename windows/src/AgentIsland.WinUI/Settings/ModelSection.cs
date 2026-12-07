using System.Numerics;
using AgentIsland.Core;
using AgentIsland.Cost;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.WinUI.Shell;
using CommunityToolkit.WinUI.Controls;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using static AgentIsland.WinUI.Settings.SettingsUi;

namespace AgentIsland.WinUI.Settings;

/// One model-family pet card on Settings' Models page: name (Gemini / Claude / GPT /
/// Kimi / DeepSeek / Grok), drawer visibility/pin toggle (strictly probe-isolated via
/// DrawerStore.SetModelShown), reorder grip & arrows, LookRow appearance picker,
/// RoutedActivity-driven live status, linked quota pools summary, and cross-host model tokens.
internal sealed class ModelSection : IDisposable
{
    private readonly DisplayProvider _provider;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly bool _pixel = Looks.Pixel;
    private readonly ToggleSwitch _shown;
    private readonly SettingsCard _activity;
    private readonly TextBlock _activityText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly SettingsCard _quota;
    private readonly TextBlock _quotaText = new() { TextWrapping = TextWrapping.Wrap };
    private readonly SettingsCard _tokens;
    private readonly TextBlock _tokensText = new();
    private readonly StackPanel _header;
    private readonly LookRow? _look;
    private long _expandedCallbackToken;
    private Microsoft.UI.Xaml.Controls.Primitives.ToggleButton? _headerButton;
    private string? _markLook;
    private bool _updating;
    private bool _disposed;

    public ModelSection(DisplayProvider provider, Action<int> move, Action openSources)
    {
        _provider = provider.Character();
        var modelName = ProviderIdentity.ModelDisplayName(_provider);
        var header = _header = new StackPanel { Orientation = Orientation.Horizontal };
        AutomationProperties.SetName(header, modelName);
        header.Children.Add(new TextBlock { Text = modelName, VerticalAlignment = VerticalAlignment.Center });

        _shown = Toggle(false, on =>
        {
            if (_updating || _disposed) return;
            // Probe-isolation invariant: strictly toggle model drawer slot visibility
            // without touching ProviderVisibilityStore host probes or cross-host quota pools.
            DrawerStore.Shared.SetModelShown(_provider, on);
        });
        _shown.OnContent = L10n.Tr("Shown");
        _shown.OffContent = L10n.Tr("Hidden");
        AutomationProperties.SetAutomationId(_shown, $"Model.{_provider.RawValue()}.ShowInDrawer");
        NameShownSwitch(_shown, modelName);

        Button Arrow(string glyph, int step)
        {
            var icon = Icon(glyph);
            if (icon is FontIcon font) font.FontSize = 14;
            var button = new Button { Content = icon, Style = Looks.Kit<Style>("IconButtonStyle"), VerticalAlignment = VerticalAlignment.Center };
            button.Click += (_, _) => move(step);
            return button;
        }

        Up = Arrow("\uE70E", -1);
        Down = Arrow("\uE70D", 1);
        Name(Up, "Up", L10n.Tr("Move up"));
        Name(Down, "Down", L10n.Tr("Move down"));

        var grip = Icon("\uE76F");
        if (grip is FontIcon gripGlyph) gripGlyph.FontSize = Looks.Pixel ? 14 : 16;
        grip.Foreground = Res<Brush>("TextFillColorTertiaryBrush");
        grip.HorizontalAlignment = HorizontalAlignment.Center;
        grip.VerticalAlignment = VerticalAlignment.Center;
        Grip = new DragGrip { Width = GripWidth, VerticalAlignment = VerticalAlignment.Top, Children = { grip } };
        Name(Grip, "Grip", L10n.Tr("Drag to reorder"));
        SetTip(Grip, L10n.Tr("Drag to reorder"));

        if (_pixel)
        {
            Shadow = new PixelSurface { Fill = Res<Brush>("PixelShadow"), Outline = Res<Brush>("PixelShadow"), Visibility = Visibility.Collapsed };
        }
        else
        {
            var paper = new Rectangle { RadiusX = 14, RadiusY = 14, Fill = Res<Brush>("ClassicPaper") };
            Shadow = new Grid { IsHitTestVisible = false, Visibility = Visibility.Collapsed, Children = { new SoftShadow { Kind = "Paper", Target = paper }, paper } };
            Outline = new Border { BorderBrush = Res<Brush>("ClassicAccent"), BorderThickness = new Thickness(1.5), CornerRadius = new CornerRadius(14), IsHitTestVisible = false, Opacity = 0 };
        }

        _shown.Margin = new Thickness(8, 0, 0, 0);
        Expander = new SettingsExpander
        {
            Header = header,
            Description = _status,
            HeaderIcon = new ImageIcon(),
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { Up, Down, _shown } },
        };
        Name(Expander, "Details", L10n.Tr("Settings"));
        _ = LoadMarkAsync();
        Expander.Loaded += OnExpanderLoaded;

        if (_provider.HasCharacter() && LookCatalog.For(_pixel ? CharacterTheme.Pixel : CharacterTheme.Classic, _provider).Count > 1)
        {
            _look = new LookRow(_provider, () => !_disposed && Expander.IsExpanded);
            Expander.Items.Add(_look.Element);
            _expandedCallbackToken = Expander.RegisterPropertyChangedCallback(
                SettingsExpander.IsExpandedProperty,
                (_, _) => _look?.Wake());
        }

        _activity = new SettingsCard { Header = L10n.Tr("Right now"), Description = _activityText, HeaderIcon = Icon("\uE9D9") };
        Name(_activity, "Activity", L10n.Tr("Right now"));
        Expander.Items.Add(_activity);

        var sourcesLink = new HyperlinkButton
        {
            Content = L10n.Tr("Manage in Sources"),
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        sourcesLink.Click += (_, _) => openSources();
        _quota = new SettingsCard
        {
            Header = L10n.Tr("Linked quota pools"),
            Description = _quotaText,
            HeaderIcon = Icon("\uE9D2"),
            Content = sourcesLink,
        };
        Expander.Items.Add(_quota);

        _tokens = new SettingsCard { Header = L10n.Tr("Tokens"), HeaderIcon = Icon("\uE8EF"), Content = _tokensText };
        Expander.Items.Add(_tokens);
    }

    public SettingsExpander Expander { get; }

    public const double GripWidth = 28;

    public FrameworkElement Grip { get; }

    public Button Up { get; }

    public Button Down { get; }

    public ToggleSwitch ShownSwitch => _shown;

    public FrameworkElement Shadow { get; }

    public FrameworkElement? Outline { get; }

    public double Shifted { get; private set; }

    public void Hold(double share)
    {
        if (share <= 0) Shift(0);
        Shadow.Visibility = share > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (Outline is { } outline)
        {
            outline.Opacity = Shadow.Opacity = share;
            return;
        }
        if (share <= 0)
        {
            Expander.ClearValue(Control.BorderBrushProperty);
            return;
        }
        var scale = Shadow.XamlRoot?.RasterizationScale ?? 1;
        var cell = Math.Round(PixelPlate.Cell * scale) / scale;
        Shadow.Margin = new Thickness(cell, cell, -cell, -cell);
        Expander.BorderBrush = Res<Brush>("PixelAccent");
    }

    public void Shift(double x)
    {
        Shifted = x;
        var offset = new Vector3((float)x, 0, 0);
        Grip.Translation = Shadow.Translation = Expander.Translation = offset;
        if (Outline is not null) Outline.Translation = offset;
    }

    public void Place(int index, int shownCount, bool shown)
    {
        var focused = Up.FocusState != FocusState.Unfocused ? Up : Down.FocusState != FocusState.Unfocused ? Down : null;
        _updating = true;
        _shown.IsOn = shown;
        _updating = false;
        Up.Visibility = Down.Visibility = Grip.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
        Up.IsEnabled = shown && index > 0;
        Down.IsEnabled = shown && index < shownCount - 1;
        _header.Opacity = shown ? 1 : 0.5;
        if (Expander.HeaderIcon is { } icon) icon.Opacity = _header.Opacity;
        if (focused is { IsEnabled: false })
        {
            var other = focused == Up ? Down : Up;
            if (other.IsEnabled) other.Focus(focused.FocusState);
        }
    }

    /// Refreshes linked quota pool summary, cross-host model tokens, and header look.
    public void Update()
    {
        if (_disposed) return;
        _updating = true;
        if (_markLook != PickedLook()) _ = LoadMarkAsync();
        _look?.Sync();

        var quota = StatusTaskRows.Quota(_provider);
        if (quota is { Sources.Count: > 0 })
        {
            _quota.Visibility = Visibility.Visible;
            _quotaText.Text = FormatQuotaSummary(quota);
        }
        else
        {
            _quota.Visibility = Visibility.Collapsed;
        }

        var nativeDetected = ProviderVisibilityStore.Shared.IsDetected(_provider.Character());
        var tokens = StatusCards.TokensForModel(_provider);
        if (tokens is not null && (nativeDetected || HasDisplayableTokens(tokens)))
        {
            _tokens.Visibility = Visibility.Visible;
            _tokens.Description = TokenDisplayText.ModeLabel(TokenCountModeStore.Shared.Mode);
            _tokensText.Text = $"{tokens.Today}  ·  {tokens.Month}";
        }
        else
        {
            _tokens.Visibility = Visibility.Collapsed;
        }

        UpdateActivity();
        _updating = false;
    }

    /// Refreshes the RoutedActivity-driven status summary and live activity row.
    public void UpdateActivity()
    {
        if (_disposed) return;
        var now = DateTimeOffset.UtcNow;
        var sessions = ActivityMonitor.Shared.Sessions;
        var routed = ActivityMonitor.LatestSessions(sessions)
            .Where(s => ModelFamilyRouter.Route(s.Tool, s.Model) == _provider)
            .OrderByDescending(ActivityMonitor.SelectionPriority)
            .ThenByDescending(s => s.Modified)
            .ToList();

        var (phase, detail) = App.Current.Drawer?.PhaseOf(_provider) ?? (AgentPhase.Idle, null);
        var rest = App.Current.Drawer?.RestOf(_provider);
        var theme = Looks.Pixel ? CharacterTheme.Pixel : CharacterTheme.Classic;
        var phaseLabel = DrawerLooks.CardPhase(phase, rest is not null, theme);
        var parts = new List<string> { phaseLabel };
        if (rest is { } why)
        {
            var restDetail = Drawer.DrawerWindow.RestDetail(why, _provider);
            if (RoutedActivity.ShouldAppendRestDetail(phaseLabel, restDetail))
                parts.Add(restDetail);
        }
        else if (detail is { Length: > 0 } shown)
        {
            parts.Add(shown);
        }

        var lead = routed.FirstOrDefault();
        if (lead is not null)
        {
            parts.Add(ProviderIdentity.HostDisplayName(lead.Tool));
        }

        var costs = CostStore.Shared.SummaryForModel(_provider);
        if (costs.RecentModels.FirstOrDefault(m =>
            m.Model != KimiLogReader.MemoryModel
            && !string.Equals(m.Model, "cursor", StringComparison.OrdinalIgnoreCase)) is { } model)
        {
            parts.Add(costs.NameOf(model.Model));
        }

        if (lead is not null)
        {
            if (Project(lead.Cwd) is { } project) parts.Add(project);
            parts.Add(L10n.TrFormat("active {0}", Formatting.RelativeAgo(now - lead.Modified, L10n.IsChinese)));
        }
        _activityText.Text = string.Join("  ·  ", parts);

        // Header summary line: live routed state first, then linked quota pools, then tokens/availability.
        var headerParts = new List<string>();
        if (phase != AgentPhase.Idle && rest is null)
        {
            headerParts.Add(phaseLabel);
            if (lead is not null) headerParts.Add(ProviderIdentity.HostDisplayName(lead.Tool));
        }
        var quota = StatusTaskRows.Quota(_provider);
        if (quota is { Sources.Count: > 0 })
        {
            headerParts.Add(FormatQuotaSummary(quota));
        }
        else if (headerParts.Count == 0)
        {
            var nativeDetected = ProviderVisibilityStore.Shared.IsDetected(_provider.Character());
            var tokens = StatusCards.TokensForModel(_provider);
            if (HasDisplayableTokens(tokens))
            {
                headerParts.Add($"{tokens!.Today} · {tokens.Month}");
            }
            else
            {
                headerParts.Add(L10n.Tr(nativeDetected
                    ? "Local sessions only — no quota to sync"
                    : "Available via other hosts"));
            }
        }
        _status.Text = string.Join("  ·  ", headerParts);
    }

    /// 共用口径：检查 StatusCards.TokensForModel 返回的今日或本月数字是否有效（排除未扫、0、过期 "—"），
    /// 确保同卡折叠头与展开行在冷启动与跨日时始终一致。
    private static bool HasDisplayableTokens(StatusTokens? tokens) =>
        tokens is not null
        && (IsPositiveTokenNumber(tokens.TodayNumber) || IsPositiveTokenNumber(tokens.MonthNumber));

    private static bool IsPositiveTokenNumber(string? number) =>
        !string.IsNullOrWhiteSpace(number) && number != "0" && number != "—";

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Expander.Loaded -= OnExpanderLoaded;
        if (_headerButton is not null)
        {
            _headerButton.SizeChanged -= OnHeaderSizeChanged;
            _headerButton = null;
        }
        if (_expandedCallbackToken != 0)
        {
            Expander.UnregisterPropertyChangedCallback(SettingsExpander.IsExpandedProperty, _expandedCallbackToken);
            _expandedCallbackToken = 0;
        }
        _look?.Dispose();
    }

    private void OnExpanderLoaded(object sender, RoutedEventArgs e) => FollowHeader();

    private void OnHeaderSizeChanged(object sender, SizeChangedEventArgs e) => Grip.Height = e.NewSize.Height;

    private void FollowHeader()
    {
        if (_disposed || _headerButton is not null
            || First<Microsoft.UI.Xaml.Controls.Primitives.ToggleButton>(Expander) is not { } header) return;
        _headerButton = header;
        Grip.Height = header.ActualHeight;
        header.SizeChanged += OnHeaderSizeChanged;
    }

    private static string FormatQuotaSummary(StatusQuota quota)
    {
        var entries = new List<string>(quota.Sources.Count);
        foreach (var source in quota.Sources)
        {
            var label = string.IsNullOrWhiteSpace(source.SourceLabel) ? "" : source.SourceLabel + " ";
            entries.Add($"{label}{source.Text}");
        }
        return string.Join("  ·  ", entries);
    }

    private static string? Project(string cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd)) return null;
        var trimmed = cwd.TrimEnd('\\', '/');
        var name = System.IO.Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? trimmed : name;
    }

    private void Name(DependencyObject control, string id, string label)
    {
        AutomationProperties.SetName(control, $"{ProviderIdentity.ModelDisplayName(_provider)} · {label}");
        AutomationProperties.SetAutomationId(control, $"Model.{_provider.RawValue()}.{id}");
    }

    private string PickedLook() =>
        LookCatalog.Of(Looks.Pixel ? CharacterTheme.Pixel : CharacterTheme.Classic, _provider).Id;

    private async Task LoadMarkAsync()
    {
        _markLook = PickedLook();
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

    private static T? First<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found) return found;
            if (First<T>(child) is { } deeper) return deeper;
        }
        return null;
    }

    private sealed class DragGrip : Grid
    {
        public DragGrip()
        {
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.SizeNorthSouth);
        }
    }
}
