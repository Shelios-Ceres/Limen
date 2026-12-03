using System.ComponentModel;
using AgentIsland.Core;

namespace AgentIsland.Model;

public enum DrawerSide
{
    Right,
    Left,
}

/// The drawer's character set: the bundled pixel bots, one per agent, or the
/// classic shapes that can be reshaped and recoloured, drawn by the bundled
/// Classic engine.
public enum CharacterTheme
{
    Pixel,
    Classic,
}

/// Persisted side-drawer layout: which edge, where along it, which providers
/// it shows and how each provider's character looks. Visibility defaults to
/// detection, so a provider with no footprint on this machine stays out
/// until the user adds it from the drawer's menu.
public sealed class DrawerStore : INotifyPropertyChanged
{
    private const string SideKey = "AgentIsland.drawer.side";
    private const string OffsetKey = "AgentIsland.drawer.offset";
    private const string ShownKey = "AgentIsland.drawer.shown";
    private const string HiddenKey = "AgentIsland.drawer.hidden";
    private const string ModelPinnedKey = "AgentIsland.drawer.modelPinned";
    private const string ModelHiddenKey = "AgentIsland.drawer.modelHidden";
    internal const string ModelVisibilityProperty = "ModelVisibility";
    private const string LookKeyPrefix = "AgentIsland.drawer.look.";
    private const string FrameRateKey = "AgentIsland.drawer.fps";
    private const string SaveBatteryKey = "AgentIsland.drawer.saveBattery";
    private const string OverFullscreenKey = "AgentIsland.drawer.overFullscreen";
    private const string SpeechKey = "AgentIsland.drawer.speech";
    private const string ThemeKey = "AgentIsland.drawer.theme";
    private const string LockedKey = "AgentIsland.drawer.locked";
    private const string PinnedTopKey = "AgentIsland.drawer.pinnedTop";
    private const string OrderKey = "AgentIsland.drawer.order";

    public static DrawerStore Shared { get; } = new();

    private DrawerSide _side;
    private double _offset;
    private HashSet<string> _shown;
    private HashSet<string> _hidden;
    private HashSet<string> _modelPinned;
    private HashSet<string> _modelHidden;

    public event PropertyChangedEventHandler? PropertyChanged;

    private DrawerStore()
    {
        _side = Enum.TryParse<DrawerSide>(Preferences.Get<string?>(SideKey), out var side) ? side : DrawerSide.Right;
        _offset = Math.Clamp(Preferences.Get<double?>(OffsetKey) ?? 0.5, 0, 1);
        _shown = new HashSet<string>(Preferences.Get<List<string>?>(ShownKey) ?? new List<string>());
        _hidden = new HashSet<string>(Preferences.Get<List<string>?>(HiddenKey) ?? new List<string>());
        _modelPinned = new HashSet<string>(Preferences.Get<List<string>?>(ModelPinnedKey) ?? new List<string>());
        _modelHidden = new HashSet<string>(Preferences.Get<List<string>?>(ModelHiddenKey) ?? new List<string>());
    }

    public DrawerSide Side
    {
        get => _side;
        set
        {
            if (_side == value) return;
            _side = value;
            Preferences.Set(SideKey, value.ToString());
            Raise(nameof(Side));
        }
    }

    /// Vertical position of the drawer's centre along the work area, 0..1.
    public double Offset
    {
        get => _offset;
        set
        {
            var clamped = Math.Clamp(value, 0, 1);
            if (Math.Abs(_offset - clamped) < 0.0001) return;
            _offset = clamped;
            Preferences.Set(OffsetKey, clamped);
            Raise(nameof(Offset));
        }
    }

    private readonly object _visibilityGate = new();

    // Runs the action only while the provider is shown, and keeps it from
    // overlapping a hide of that provider.
    internal bool WhileVisible(DisplayProvider provider, Func<bool> action)
    {
        lock (_visibilityGate) return !_hidden.Contains(provider.RawValue()) && action();
    }

    public bool IsShown(DisplayProvider provider, bool detected)
    {
        var raw = provider.RawValue();
        lock (_visibilityGate) return !_hidden.Contains(raw) && (_shown.Contains(raw) || detected);
    }

    /// Hidden by the user, as opposed to off for want of the agent on this
    /// computer.
    public bool IsHidden(DisplayProvider provider)
    {
        lock (_visibilityGate) return _hidden.Contains(provider.RawValue());
    }

    public void SetShown(DisplayProvider provider, bool shown)
    {
        var raw = provider.Character().RawValue();
        lock (_visibilityGate)
        {
            if (shown)
            {
                _hidden.Remove(raw);
                _shown.Add(raw);
                if (_modelHidden.Remove(raw)) Preferences.Set(ModelHiddenKey, _modelHidden.OrderBy(v => v).ToList());
            }
            else
            {
                _shown.Remove(raw);
                _hidden.Add(raw);
                if (_modelPinned.Remove(raw)) Preferences.Set(ModelPinnedKey, _modelPinned.OrderBy(v => v).ToList());
            }
            Preferences.Set(ShownKey, _shown.OrderBy(v => v).ToList());
            Preferences.Set(HiddenKey, _hidden.OrderBy(v => v).ToList());
        }
        Raise(nameof(IsShown));
    }

    /// 用户在 ByModel 模式下手动固定显示的模型槽位（独立于原生宿主探针闸门）。
    public bool IsModelPinned(DisplayProvider provider)
    {
        lock (_visibilityGate) return _modelPinned.Contains(provider.Character().RawValue());
    }

    /// 用户在 ByModel 模式下手动隐藏的模型槽位（含原生隐藏）。
    public bool IsModelHidden(DisplayProvider provider)
    {
        var raw = provider.Character().RawValue();
        lock (_visibilityGate) return _modelHidden.Contains(raw) || _hidden.Contains(raw);
    }

    /// ByModel 模式下在抽屉右键菜单切换模型显隐：
    /// - 当原生宿主未安装（nativeDetected == false）时，仅更新独立的 modelPinned / modelHidden，
    ///   绝不把未安装宿主写入 _shown，确保 ProviderVisibilityStore.IsShown 恒为 false、0 触发探针；
    /// - 当原生宿主已安装时，同步更新原生 _shown / _hidden 与模型显隐偏好。
    public void SetModelShown(DisplayProvider provider, bool shown, bool nativeDetected)
    {
        var raw = provider.Character().RawValue();
        var nativeChanged = false;
        lock (_visibilityGate)
        {
            if (!nativeDetected)
            {
                // 未安装原生宿主绝不能留在 _shown：无论隐藏还是固定，先清除历史可能残留的脏 _shown，
                // 防止同时残留 _shown + _hidden 时移除 _hidden 反向把 ProviderVisibilityStore.IsShown 翻为 true。
                if (_shown.Remove(raw))
                {
                    Preferences.Set(ShownKey, _shown.OrderBy(v => v).ToList());
                    nativeChanged = true;
                }
                if (shown)
                {
                    _modelHidden.Remove(raw);
                    _modelPinned.Add(raw);
                    // 清除历史可能残留的原生隐藏标记，但绝不加入 _shown（未安装宿主 IsShown 恒为 false）。
                    if (_hidden.Remove(raw)) Preferences.Set(HiddenKey, _hidden.OrderBy(v => v).ToList());
                }
                else
                {
                    _modelPinned.Remove(raw);
                    _modelHidden.Add(raw);
                }
                Preferences.Set(ModelPinnedKey, _modelPinned.OrderBy(v => v).ToList());
                Preferences.Set(ModelHiddenKey, _modelHidden.OrderBy(v => v).ToList());
            }
            else
            {
                if (shown)
                {
                    _modelHidden.Remove(raw);
                    _modelPinned.Remove(raw);
                    _hidden.Remove(raw);
                    _shown.Add(raw);
                }
                else
                {
                    _modelPinned.Remove(raw);
                    _modelHidden.Add(raw);
                    _shown.Remove(raw);
                    _hidden.Add(raw);
                }
                Preferences.Set(ModelPinnedKey, _modelPinned.OrderBy(v => v).ToList());
                Preferences.Set(ModelHiddenKey, _modelHidden.OrderBy(v => v).ToList());
                Preferences.Set(ShownKey, _shown.OrderBy(v => v).ToList());
                Preferences.Set(HiddenKey, _hidden.OrderBy(v => v).ToList());
                nativeChanged = true;
            }
        }
        if (nativeChanged) Raise(nameof(IsShown));
        Raise(ModelVisibilityProperty);
    }

    internal void ReloadVisibilityFromPreferencesForTests()
    {
        lock (_visibilityGate)
        {
            _shown = new HashSet<string>(Preferences.Get<List<string>?>(ShownKey) ?? new List<string>());
            _hidden = new HashSet<string>(Preferences.Get<List<string>?>(HiddenKey) ?? new List<string>());
            _modelPinned = new HashSet<string>(Preferences.Get<List<string>?>(ModelPinnedKey) ?? new List<string>());
            _modelHidden = new HashSet<string>(Preferences.Get<List<string>?>(ModelHiddenKey) ?? new List<string>());
        }
    }

    /// Frame-rate ceiling for busy characters: 60 by default; 0 follows the
    /// display's refresh rate.
    public int FrameRate
    {
        get => Preferences.Get<int?>(FrameRateKey) ?? 60;
        set
        {
            if (FrameRate == value) return;
            Preferences.Set(FrameRateKey, value);
            Raise(nameof(FrameRate));
        }
    }

    /// On battery the ceiling drops to 60 fps unless the user turned this off.
    public bool SaveBattery
    {
        get => Preferences.Get<bool?>(SaveBatteryKey) ?? true;
        set
        {
            if (SaveBattery == value) return;
            Preferences.Set(SaveBatteryKey, value);
            Raise(nameof(SaveBattery));
        }
    }

    /// Whether the drawer keeps showing over a full-screen app. Off (the default) steps aside until the
    /// full-screen app is left.
    public bool ShowOverFullscreen
    {
        get => Preferences.Get<bool?>(OverFullscreenKey) ?? false;
        set
        {
            if (ShowOverFullscreen == value) return;
            Preferences.Set(OverFullscreenKey, value);
            Raise(nameof(ShowOverFullscreen));
        }
    }

    /// Characters say a line when their agent needs you.
    public bool SpeechBubbles
    {
        get => Preferences.Get<bool?>(SpeechKey) ?? true;
        set
        {
            if (SpeechBubbles == value) return;
            Preferences.Set(SpeechKey, value);
            Raise(nameof(SpeechBubbles));
        }
    }

    /// Which character set the drawer shows; the pixel bots unless chosen otherwise.
    public CharacterTheme Theme
    {
        get => Enum.TryParse<CharacterTheme>(Preferences.Get<string?>(ThemeKey), out var theme) ? theme : CharacterTheme.Pixel;
        set
        {
            if (Theme == value) return;
            Preferences.Set(ThemeKey, value.ToString());
            Raise(nameof(Theme));
        }
    }

    /// Whether sessions drive characters by the active model family (default) or by host app.
    public PetRoutingMode PetRoutingMode
    {
        get => PetRouting.Parse(Preferences.Get<string?>(PetRouting.PreferenceKey));
        set
        {
            if (PetRoutingMode == value) return;
            Preferences.Set(PetRouting.PreferenceKey, value.RawValue());
            Raise(nameof(PetRoutingMode));
        }
    }

    /// The characters stay put: dragging does not move the drawer, and a
    /// character appearing or leaving does not shift the ones above it.
    public bool Locked
    {
        get => Preferences.Get<bool?>(LockedKey) ?? false;
        set
        {
            if (Locked == value) return;
            Preferences.Set(LockedKey, value);
            Raise(nameof(Locked));
        }
    }

    /// While locked: the drawer's top edge, in DIPs below the work area's top.
    public double? PinnedTop
    {
        get => Preferences.Get<double?>(PinnedTopKey);
        set
        {
            if (PinnedTop == value) return;
            if (value is { } top) Preferences.Set(PinnedTopKey, top);
            else Preferences.Remove(PinnedTopKey);
            Raise(nameof(PinnedTop));
        }
    }

    /// The characters' order down the drawer, top first (DrawerPlacement.Order).
    public IReadOnlyList<DisplayProvider> Order => DrawerPlacement.Order(Preferences.Get<List<string>?>(OrderKey));

    /// Providers left out keep their slots (DrawerPlacement.Reordered).
    public void SetOrder(IEnumerable<DisplayProvider> order)
    {
        var current = Order;
        var next = DrawerPlacement.Reordered(current, order);
        if (next.SequenceEqual(current)) return;
        Preferences.Set(OrderKey, next.Select(provider => provider.RawValue()).ToList());
        Raise(nameof(Order));
    }

    /// Where a character set keeps an agent's picked look.
    public static string LookKey(CharacterTheme theme, DisplayProvider provider) =>
        $"{LookKeyPrefix}{theme.ToString().ToLowerInvariant()}.{provider.Character().RawValue()}";

    /// The look id picked for an agent in a set, or null for its default.
    /// Cursor draws Grok's character, so it wears Grok's pick. An id the
    /// engine no longer knows reads as the default (LookCatalog.Resolve).
    public string? LookId(CharacterTheme theme, DisplayProvider provider) =>
        Preferences.Get<string?>(LookKey(theme, provider));

    /// Saves a pick; null (or the default's id) clears it.
    public void SetLookId(CharacterTheme theme, DisplayProvider provider, string? id)
    {
        var key = LookKey(theme, provider);
        if (id is null || LookCatalog.For(theme, provider)[0].Id == id) Preferences.Remove(key);
        else Preferences.Set(key, id);
        Raise(nameof(LookId));
    }

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
