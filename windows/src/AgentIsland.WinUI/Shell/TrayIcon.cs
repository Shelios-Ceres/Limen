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
        if (e.PropertyName is null or "" or nameof(DrawerStore.PetRoutingMode) or nameof(DrawerStore.Order)
            or nameof(DrawerStore.IsShown) or DrawerStore.ModelVisibilityProperty)
        {
            _queue.TryEnqueue(Update);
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
        var mode = DrawerStore.Shared.PetRoutingMode;
        var agents = new MenuFlyoutSubItem
        {
            Text = L10n.Tr(mode == PetRoutingMode.ByModel ? "Models" : "Agents"),
            Icon = MenuHost.Glyph("\uE99A"),
        };
        AutomationProperties.SetAutomationId(agents, "Tray.Agents");
        // In the drawer's order, one per character, without the ones the user hid.
        foreach (var provider in DrawerStore.Shared.Order.Where(provider => provider.HasCharacter()
            && !(mode == PetRoutingMode.ByModel ? DrawerStore.Shared.IsModelHidden(provider) : ProviderVisibilityStore.Shared.IsHidden(provider))))
        {
            var phase = App.Current.Drawer?.PhaseOf(provider).Phase ?? AgentPhase.Idle;
            var rest = App.Current.Drawer?.RestOf(provider);
            var item = MenuHost.Item($"{ProviderIdentity.CharacterDisplayName(provider, mode)} · {DrawerLooks.TrayMenuPhaseLabel(phase, rest)}", null,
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

    private void OnDataChanged(object? sender, PropertyChangedEventArgs e) => _queue.TryEnqueue(Update);

    private void OnRestStateChanged() => _queue.TryEnqueue(Update);

    /// The tooltip carries the busiest routed state and each visible physical
    /// quota pool (deduplicated by PoolId, honoring Remaining/Used mode).
    private void Update()
    {
        var monitor = ActivityMonitor.Shared;
        var store = DrawerStore.Shared;
        var visibility = ProviderVisibilityStore.Shared;
        var mode = store.PetRoutingMode;
        var quotaInput = QuotaPoolInput.FromStores();
        var sessions = monitor.Sessions;
        var requested = mode == PetRoutingMode.ByModel
            ? RoutedActivity.VisibleCharacters(
                DisplayProviders.All,
                mode,
                visibility.IsShown,
                store.IsModelHidden,
                sessions,
                new Dictionary<TriggerTool, AgentPresence>(),
                DateTimeOffset.UtcNow,
                p => StatusTaskRows.HasLinkedCrossHostQuota(p, quotaInput),
                store.IsModelPinned)
            : DisplayProviders.All.ToDictionary(p => p, visibility.IsShown);
        var visible = DrawerVisibility.Characters(requested);

        var worst = ActivityState.Idle;
        if (mode == PetRoutingMode.ByModel)
        {
            foreach (var session in ActivityMonitor.LatestSessions(sessions))
            {
                var target = ModelFamilyRouter.Route(session.Tool, session.Model, mode);
                if (!visible.TryGetValue(target, out var isShown) || !isShown) continue;
                if (session.Status > worst) worst = session.Status;
            }
        }
        else
        {
            foreach (var provider in DisplayProviders.All.Where(visibility.IsShown))
            {
                var state = monitor.StateFor(provider.ToTriggerTool());
                if (state > worst) worst = state;
            }
        }

        var visibleModels = new List<(DisplayProvider Provider, StatusQuota? Quota)>();
        foreach (var provider in store.Order)
        {
            if (!provider.HasCharacter() || !visible.TryGetValue(provider, out var isShown) || !isShown) continue;
            visibleModels.Add((provider, StatusTaskRows.ResolveQuota(provider, mode, quotaInput)));
        }

        _icon.ToolTipText = StatusCards.BuildTrayTooltip(
            visibleModels, worst, QuotaDisplayModeStore.Shared.ShowsRemaining, mode);
    }

    public void Dispose()
    {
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
