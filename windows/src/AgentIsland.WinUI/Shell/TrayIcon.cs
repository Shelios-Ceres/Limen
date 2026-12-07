using System.ComponentModel;
using AgentIsland.Core;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.Usage;
using AgentIsland.WinUI.Platform;
using AgentIsland.WinUI.Settings;
using H.NotifyIcon;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace AgentIsland.WinUI.Shell;

/// The notification-area icon: a click brings the drawer back with every
/// character's status; the menu opens the app's windows.
internal sealed class TrayIcon : IDisposable
{
    private readonly TaskbarIcon _icon;
    private readonly Drawer.DrawerWindow? _drawer;
    private System.Drawing.Icon _image;
    private (string File, int Size) _imageKey;
    private readonly DispatcherQueue _queue = DispatcherQueue.GetForCurrentThread();
    private int _updatePending;
    private volatile bool _disposed;

    public TrayIcon()
    {
        _imageKey = ImageKey();
        _image = Load(_imageKey);
        _icon = new TaskbarIcon
        {
            Icon = _image,
            ToolTipText = "Limen",
            NoLeftClickDelay = true,
            LeftClickCommand = new Command(() => App.Current.RevealDrawer()),
            RightClickCommand = new Command(() => ShowMenu()),
        };
        _icon.ForceCreate(enablesEfficiencyMode: false);

        UsageStore.Shared.PropertyChanged += OnDataChanged;
        AntigravityUsageStore.Shared.PropertyChanged += OnDataChanged;
        KimiUsageStore.Shared.PropertyChanged += OnDataChanged;
        QuotaDisplayModeStore.Shared.PropertyChanged += OnDataChanged;
        ActivityMonitor.Shared.PropertyChanged += OnDataChanged;
        ProviderVisibilityStore.Shared.PropertyChanged += OnDataChanged;
        DrawerStore.Shared.PropertyChanged += OnDrawerChanged;
        _drawer = App.Current.Drawer;
        if (_drawer is not null) _drawer.RestStateChanged += OnRestStateChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        Update();
    }

    /// Classic's icon is drawn smooth, so the shell may shrink its 200 %
    /// size. The pixel icon turns soft when scaled, so it comes at exactly
    /// the small-icon size of the primary display, where the notification
    /// area lives.
    private static (string File, int Size) ImageKey() => Looks.Pixel
        ? ("AgentIsland-pixel.ico", Win32.GetSystemMetricsForDpi(Win32.SmCxSmIcon, Win32.PrimaryDpi()))
        : ("AgentIsland.ico", Win32.GetSystemMetricsForDpi(Win32.SmCxSmIcon, 96 * 2));

    private static System.Drawing.Icon Load((string File, int Size) key)
    {
        var image = new System.Drawing.Icon(Path.Combine(AppContext.BaseDirectory, "Assets", key.File), key.Size, key.Size);
        DebugTrace.Write($"tray icon {key.File} {image.Width}x{image.Height}");
        return image;
    }

    private void OnDrawerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DrawerStore.Theme))
        {
            _queue.TryEnqueue(Reload);
            return;
        }
        if (e.PropertyName is null or "" or nameof(DrawerStore.Order)
            or nameof(DrawerStore.IsShown) or DrawerStore.ModelVisibilityProperty)
        {
            ScheduleUpdate();
        }
    }

    private void OnDisplayChanged(object? sender, EventArgs e) => _queue.TryEnqueue(Reload);

    /// The other character style, or a new scale on the primary display.
    private void Reload()
    {
        var key = ImageKey();
        if (key == _imageKey) return;
        var old = _image;
        _image = Load(key);
        _imageKey = key;
        _icon.Icon = _image;
        old.Dispose();
    }

    public void ShowMenu(bool keepOpen = false)
    {
        var menu = new MenuFlyout();
        var hidden = App.Current.Drawer?.DeliberatelyHidden ?? false;
        menu.Items.Add(MenuHost.Item(L10n.Tr(hidden ? "Show drawer" : "Hide drawer"), hidden ? "\uE890" : "\uED1A",
            () => App.Current.ToggleDrawer()));
        var agents = new MenuFlyoutSubItem
        {
            Text = L10n.Tr("Models"),
            Icon = MenuHost.Glyph("\uE99A"),
        };
        AutomationProperties.SetAutomationId(agents, "Tray.Agents");
        var visible = VisibleModels(QuotaPoolInput.FromStores(), ActivityMonitor.Shared.Sessions);
        // In the drawer's order, one per visible model character.
        foreach (var provider in DrawerStore.Shared.Order.Where(provider => provider.HasCharacter()
            && visible.TryGetValue(provider, out var isShown) && isShown))
        {
            var phase = App.Current.Drawer?.PhaseOf(provider).Phase ?? AgentPhase.Idle;
            var rest = App.Current.Drawer?.RestOf(provider);
            var item = MenuHost.Item($"{ProviderIdentity.ModelDisplayName(provider)} · {DrawerLooks.TrayMenuPhaseLabel(phase, rest)}", null,
                () => SettingsWindow.Open(provider));
            AutomationProperties.SetAutomationId(item, $"Tray.Agent.{provider.RawValue()}");
            agents.Items.Add(item);
        }
        menu.Items.Add(agents);
        menu.Items.Add(MenuHost.Item(L10n.Tr("Usage & cost…"), "\uE8C7", () => SettingsWindow.OpenUsage()));
        menu.Items.Add(MenuHost.Item(L10n.Tr("Settings…"), "\uE713", () => SettingsWindow.Open()));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(MenuHost.Item(L10n.Tr("Quit Limen"), "\uE7E8", () => App.Current.Quit()));
        MenuHost.Show(menu, keepOpen);
    }

    public void Relocalize() => Update();

    private void OnDataChanged(object? sender, PropertyChangedEventArgs e) => ScheduleUpdate();

    private void OnRestStateChanged() => ScheduleUpdate();

    private void ScheduleUpdate()
    {
        if (_disposed || Interlocked.Exchange(ref _updatePending, 1) != 0) return;
        if (!_queue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            Interlocked.Exchange(ref _updatePending, 0);
            if (!_disposed) Update();
        }))
        {
            Interlocked.Exchange(ref _updatePending, 0);
        }
    }

    private static IReadOnlyDictionary<DisplayProvider, bool> VisibleModels(
        QuotaPoolInput quotaInput,
        IReadOnlyList<ScannedSession> sessions)
    {
        var store = DrawerStore.Shared;
        var visibility = ProviderVisibilityStore.Shared;
        var presence = App.Current.Drawer?.PresenceSnapshot() ?? new Dictionary<TriggerTool, AgentPresence>();
        var requested = RoutedActivity.VisibleCharacters(
            DisplayProviders.All,
            visibility.IsShown,
            store.IsModelHidden,
            sessions,
            presence,
            DateTimeOffset.UtcNow,
            p => StatusTaskRows.HasLinkedCrossHostQuota(p, quotaInput),
            store.IsModelPinned);
        return DrawerVisibility.Characters(requested);
    }

    /// The tooltip carries the busiest routed state and each visible physical
    /// quota pool (deduplicated by PoolId, honoring Remaining/Used mode).
    private void Update()
    {
        if (_disposed) return;
        var monitor = ActivityMonitor.Shared;
        var store = DrawerStore.Shared;
        var quotaInput = QuotaPoolInput.FromStores();
        var sessions = monitor.Sessions;
        var visible = VisibleModels(quotaInput, sessions);

        var worst = ActivityState.Idle;
        foreach (var session in ActivityMonitor.LatestSessions(sessions))
        {
            var target = ModelFamilyRouter.Route(session.Tool, session.Model);
            if (!visible.TryGetValue(target, out var isShown) || !isShown) continue;
            if (session.Status > worst) worst = session.Status;
        }

        var visibleModels = new List<(DisplayProvider Provider, StatusQuota? Quota)>();
        foreach (var provider in store.Order)
        {
            if (!provider.HasCharacter() || !visible.TryGetValue(provider, out var isShown) || !isShown) continue;
            visibleModels.Add((provider, StatusTaskRows.ResolveQuota(provider, quotaInput)));
        }

        _icon.ToolTipText = StatusCards.BuildTrayTooltip(
            visibleModels, worst, QuotaDisplayModeStore.Shared.ShowsRemaining);
    }

    public void Dispose()
    {
        _disposed = true;
        UsageStore.Shared.PropertyChanged -= OnDataChanged;
        AntigravityUsageStore.Shared.PropertyChanged -= OnDataChanged;
        KimiUsageStore.Shared.PropertyChanged -= OnDataChanged;
        QuotaDisplayModeStore.Shared.PropertyChanged -= OnDataChanged;
        ActivityMonitor.Shared.PropertyChanged -= OnDataChanged;
        ProviderVisibilityStore.Shared.PropertyChanged -= OnDataChanged;
        DrawerStore.Shared.PropertyChanged -= OnDrawerChanged;
        if (_drawer is not null) _drawer.RestStateChanged -= OnRestStateChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        _icon.Dispose();
        _image.Dispose();
    }

    private sealed class Command(Action action) : System.Windows.Input.ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter) => action();
    }
}
