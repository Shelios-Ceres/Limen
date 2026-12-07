using System.ComponentModel;
using AgentIsland.Core;
using AgentIsland.Cost;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.Usage;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using static AgentIsland.WinUI.Settings.SettingsUi;

namespace AgentIsland.WinUI.Settings;

/// Settings in the Windows 11 idiom: Mica, a navigation pane and setting
/// cards. Agents leads, since that is what the app is about; the drawer,
/// usage and general preferences follow.
internal sealed partial class SettingsWindow : Window
{
    private enum Page
    {
        Models,
        Sources,
        Usage,
        Drawer,
        General,
    }

    private const string PageKey = "Settings.page";

    // This edition, and the original Agent Island it builds on.
    private const string Edition = "Shelios V1.0.0";

    private const string OriginalUrl = "https://github.com/tristan666666/agent-island";

    private static SettingsWindow? _shared;

    // Built for the look the window wears (Build): the pages are a list in
    // the kit's style.
    private bool _pixel;

    // 构建窗口壳时的主题/语言/DPI 签名；隐藏后再次打开时，仅在签名变化或被标记过期时重建壳。
    private (bool Pixel, bool Dark, bool HighContrast, bool Chinese, uint Dpi) _shellSignature;
    private bool _shellStale;

    private ListView _pages = null!;

    private List<IconElement> _pageIcons = new();

    private ScrollViewer _scroll = null!;

    private readonly Dictionary<DisplayProvider, ModelSection> _models = new();

    private readonly Dictionary<DisplayProvider, SourceSection> _sources = new();

    private readonly Shell.Subscriptions _subscriptions = new();

    private readonly DispatcherQueueTimer _tick;

    private Page _page;

    private bool _dirty = true;

    private int _ticks;

    public static void Open(DisplayProvider? focus = null) => Open(focus, null);

    /// On the Usage & cost page, where the drawer's and the tray's menus go.
    public static void OpenUsage() => Open(null, Page.Usage);

    private static Page ParseSavedPage(string? raw) => raw switch
    {
        "Agents" => Page.Models,
        _ when Enum.TryParse<Page>(raw, out var saved) => saved,
        _ => Page.Models,
    };

    private static void Open(DisplayProvider? focus, Page? page)
    {
        // A window already on screen moves to the model (M19) or the page
        // (M8); one that is appearing opens with them ready.
        var onScreen = _shared is { AppWindow.IsVisible: true };
        // A closed window was only hidden (Chrome.HideOnClose): it comes back
        // in the current look and language, on its last page.
        if (_shared is { AppWindow.IsVisible: false } hidden)
        {
            if (page is { } chosen) hidden._page = chosen;
            else if (focus is not null) hidden._page = Page.Models;
            if (hidden._shellStale || hidden._shellSignature != hidden.CurrentShellSignature())
            {
                hidden.Build();
            }
            else if (hidden._pages.SelectedIndex != (int)hidden._page)
            {
                hidden.SelectPage(hidden._page);
            }
            else
            {
                // SelectedIndex 未变时 ListView 不会触发 SelectionChanged，需直接重建当前页避免白屏。
                hidden.Show(hidden._page);
            }
            hidden._dirty = true;
            hidden.SyncTick();
        }
        _shared ??= new SettingsWindow(page ?? (focus is not null ? Page.Models : null));
        // Cursor shares Grok's model-family pet slot.
        if (focus is { } provider) _shared.Focus(provider.Character(), animate: onScreen);
        else if (page is { } next) _shared.SelectPage(next);
        Shell.Chrome.Show(_shared);
    }

    /// Rebuilds the open window in the current language and look, on the
    /// same page. In place: closing it for a new one would leak GDI objects
    /// (Chrome.Restyle). A hidden window is marked stale and rebuilt when it opens.
    public static void Relocalize()
    {
        if (_shared is null) return;
        if (_shared.AppWindow.IsVisible) _shared.Build();
        else _shared._shellStale = true;
    }

    private SettingsWindow(Page? page = null)
    {
        _page = page ?? ParseSavedPage(Preferences.Get<string?>(PageKey));
        // The live parts — phases, "synced 2m ago" — move every second on Models/Sources;
        // created before Build() so Show() can start/stop it cleanly by page.
        _tick = DispatcherQueue.CreateTimer();
        _tick.Interval = TimeSpan.FromSeconds(1);
        _tick.Tick += (_, _) => Tick();
        Build();
        // The other character style brings the other look.
        PropertyChangedEventHandler drawerChanged = (_, e) =>
        {
            if (e.PropertyName == nameof(DrawerStore.Theme) && Shell.Looks.Pixel != _pixel) DispatcherQueue.TryEnqueue(Relocalize);
            // A picked look changes a model's face and colour on its card.
            if (e.PropertyName == nameof(DrawerStore.LookId)) _dirty = true;
            // Probe-isolated model visibility / order changes rearrange the Models page directly
            // without requiring ProviderVisibilityStore to fire.
            if (e.PropertyName is DrawerStore.ModelVisibilityProperty or nameof(DrawerStore.Order) or nameof(DrawerStore.IsShown))
            {
                _dirty = true;
                DispatcherQueue.TryEnqueue(Rearrange);
            }
        };
        _subscriptions.Watch(DrawerStore.Shared, drawerChanged);
        // Host detection or visibility changes mark dirty and rearrange Models / refresh Sources.
        PropertyChangedEventHandler regroup = (_, _) =>
        {
            _dirty = true;
            DispatcherQueue.TryEnqueue(Rearrange);
        };
        _subscriptions.Watch(ProviderVisibilityStore.Shared, regroup);

        Watch(UsageStore.Shared);
        Watch(KimiUsageStore.Shared);
        Watch(AntigravityUsageStore.Shared);
        Watch(CostStore.Shared);
        Watch(QuotaDisplayModeStore.Shared);
        Watch(TokenCountModeStore.Shared);
        Watch(ActivityMonitor.Shared);
        SyncTick();

        // Closing hides the window; its pages and their updates go until it
        // opens again.
        Shell.Chrome.HideOnClose(this, ClearPageContent);
        _subscriptions.Add(() => FollowDrawerStore(null));
        _subscriptions.Add(DisposePageSections);
        Closed += (_, _) =>
        {
            ClearPageContent();
            _subscriptions.Dispose();
            _shared = null;
        };
    }

    private (bool Pixel, bool Dark, bool HighContrast, bool Chinese, uint Dpi) CurrentShellSignature() =>
        (Shell.Looks.Pixel, Shell.Brand.IsDark(), new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast,
            L10n.IsChinese, Platform.Win32.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)));

    /// 对称释放所有页面级控件（含 LookRow 计时器、SourceSection spinner、CostPage、QuotaSection）
    /// 并清空页面强引用，确保 5 页切换与隐藏关窗零泄漏。
    private void DisposePageSections()
    {
        foreach (var model in _models.Values) model.Dispose();
        _models.Clear();
        foreach (var source in _sources.Values) source.Dispose();
        _sources.Clear();
        _cards.Clear();
        _modelList = null;
        _lineup = Array.Empty<(DisplayProvider, bool)>();
        _lineupKey = "";
        _drag = null;
        _about = null;
        EndCostPage();
    }

    /// 隐藏或关闭窗口时停掉所有计时器与动效，并释放页面级强引用，避免后台持有整棵页面树。
    private void ClearPageContent()
    {
        _tick.Stop();
        StopMotions();
        FollowDrawerStore(null);
        DisposePageSections();
        _body = null;
        _waiting = null;
        if (_scroll is not null) _scroll.Content = null;
        Drawer.LookPreviews.Release();
    }

    /// The frame and the pages in the current look and language, on the
    /// open page: when the window opens, and again on every switch.
    private void Build()
    {
        StopMotions();
        FollowDrawerStore(null);
        DisposePageSections();
        var title = "Limen — " + L10n.Tr("Settings");
        var root = Content is null
            ? Shell.Chrome.Apply(this, title, 980, 720, 720, 520, Rescaled)
            : Shell.Chrome.Restyle(this, title);
        _pixel = Shell.Looks.Pixel;
        _shellSignature = CurrentShellSignature();
        _shellStale = false;
        _pages = new ListView { SelectionMode = ListViewSelectionMode.Single, Margin = _pixel ? new Thickness(4) : new Thickness(6, 4, 6, 4) };
        _pageIcons = new List<IconElement>();
        _scroll = PageScroller();
        var pages = new[]
        {
            (Page.Models, "Models", "\uE99A"),
            (Page.Sources, "Sources", "\uE8A7"),
            (Page.Usage, "Usage & cost", "\uE9D2"),
            (Page.Drawer, "Drawer", "\uE7F4"),
            (Page.General, "General", "\uE713"),
        };
        Shell.Chrome.SetBody(root, Pages(pages));
        SelectPage(_page);
    }

    /// The page list: a 200-DIP pane, the page on a layer panel beside it;
    /// the open page's icon turns to the accent.
    private FrameworkElement Pages(IEnumerable<(Page Page, string Label, string Glyph)> pages)
    {
        _pages.ItemContainerStyle = Shell.Looks.Kit<Style>("NavItemStyle");
        foreach (var (_, label, glyph) in pages)
        {
            var icon = Icon(glyph);
            icon.VerticalAlignment = VerticalAlignment.Center;
            _pageIcons.Add(icon);
            var item = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = _pixel ? 16 : 12,
                Children = { icon, new TextBlock { Text = L10n.Tr(label), VerticalAlignment = VerticalAlignment.Center } },
            };
            AutomationProperties.SetName(item, L10n.Tr(label));
            _pages.Items.Add(item);
        }
        var list = _pages;
        var icons = _pageIcons;
        var chosen = _pixel ? "PixelAccent" : "ClassicAccentText";
        var rest = Shell.Looks.Prefix + "Text";
        list.SelectionChanged += (_, e) =>
        {
            if (list.SelectedIndex < 0) return;
            for (var i = 0; i < icons.Count; i++) icons[i].Foreground = Res<Brush>(i == list.SelectedIndex ? chosen : rest);
            var before = e.RemovedItems.Count > 0 ? list.Items.IndexOf(e.RemovedItems[0]) : -1;
            Show((Page)list.SelectedIndex);
            if (before >= 0 && AppWindow.IsVisible) PlaySwitch(before, list.SelectedIndex);
            else
            {
                var next = _switched;
                _switched = null;
                next?.Invoke();
            }
        };
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _nav = new Grid();
        _slider = NavSlider();
        _nav.Children.Add(_slider);
        _nav.Children.Add(_pages);
        body.Children.Add(_nav);
        var page = new Border { Style = Shell.Looks.Kit<Style>("LayerStyle"), Child = _scroll };
        Grid.SetColumn(page, 1);
        body.Children.Add(page);
        return body;
    }

    /// The pixel kit sets its type and its cells in whole pixels of the
    /// window's scale, so on a display of another scale the window is rebuilt
    /// for it, as on a look switch.
    private void Rescaled()
    {
        if (_pixel) DispatcherQueue.TryEnqueue(Relocalize);
    }

    private void SelectPage(Page page) => _pages.SelectedIndex = (int)page;

    // The Drawer page's live controls follow the store through one handler,
    // replaced whenever the page is rebuilt and removed with the pages.
    private PropertyChangedEventHandler? _drawerPage;

    private void FollowDrawerStore(Action? update)
    {
        DrawerStore.Shared.PropertyChanged -= _drawerPage;
        _drawerPage = update is null ? null : (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            update();
        });
        DrawerStore.Shared.PropertyChanged += _drawerPage;
    }

    private void Watch(INotifyPropertyChanged source) => _subscriptions.Watch(source, (_, _) => _dirty = true);

    private void Tick()
    {
        if (_page == Page.Models)
        {
            if (_dirty || ++_ticks % 5 == 0)
            {
                _dirty = false;
                foreach (var section in _models.Values) section.Update();
            }
            else
            {
                foreach (var section in _models.Values) section.UpdateActivity();
            }
            return;
        }
        if (_page == Page.Sources)
        {
            if (_dirty || ++_ticks % 5 == 0)
            {
                _dirty = false;
                foreach (var (provider, section) in _sources) section.Update(AgentReports.ForHost(provider));
            }
        }
    }

    private void SyncTick()
    {
        if (_page is Page.Models or Page.Sources)
        {
            if (!_tick.IsRunning) _tick.Start();
        }
        else if (_tick.IsRunning)
        {
            _tick.Stop();
        }
    }

    private void Show(Page page, bool keepOffset = false)
    {
        CloseToolTips();
        _regroup?.Stop();
        _regroup = null;
        _arrive?.Stop();
        _arrive = null;
        StopGlow();
        _lift?.Stop();
        _lift = null;
        _room?.Stop();
        _room = null;
        _following?.Invoke();
        _following = null;
        FollowDrawerStore(null);
        _page = page;
        Preferences.Set(PageKey, page.ToString());
        DisposePageSections();
        var body = new StackPanel { Spacing = CardGap, MaxWidth = 1000, Padding = new Thickness(40, 28, 40, 40) };
        switch (page)
        {
            case Page.Models:
                BuildModels(body);
                break;
            case Page.Sources:
                BuildSources(body);
                break;
            case Page.Usage:
                BuildUsage(body);
                break;
            case Page.Drawer:
                BuildDrawer(body);
                break;
            default:
                BuildGeneral(body);
                break;
        }
        _body = body;
        SetPage(_scroll, body);
        if (!keepOffset) _scroll.ChangeView(null, 0, null, disableAnimation: true);
        SyncTick();
    }

    /// Tooltips open in popups of their own and outlive their controls: a
    /// page rebuilt under the pointer (a switch that regroups the Agents
    /// page) would leave the old one on screen under the next.
    private void CloseToolTips()
    {
        if (Content?.XamlRoot is not { } root) return;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
        {
            if (popup.Child is ToolTip) popup.IsOpen = false;
        }
    }
}
