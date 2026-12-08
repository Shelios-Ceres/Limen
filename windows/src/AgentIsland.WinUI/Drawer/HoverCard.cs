using System.Numerics;
using System.Diagnostics;
using AgentIsland.Localization;
using AgentIsland.Model;
using AgentIsland.WinUI.Platform;
using AgentIsland.WinUI.Shell;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace AgentIsland.WinUI.Drawer;

/// The drawer's hover card beside the character it describes, each quota
/// window as a filled bar in that character's colour. It is a windowed
/// popup, so it can extend past the drawer's narrow window. With the classic
/// characters it is paper: an opaque pane with a soft tail aimed at the
/// character and a soft shadow. With the pixel bots it is a pixel panel: an
/// opaque plate on their 2-DIP grid, outlined in the character's colour and
/// pointing at it, with block bars, its English set in a pixel face.
internal sealed partial class HoverCard : IDisposable
{
    private const double CardWidth = HoverCardLayout.ClassicCardWidth;
    // English in the pixel face runs wider than the system font.
    private const double PixelCardWidth = HoverCardLayout.PixelCardWidth;
    private const double PixelLabelWidth = 52;
    private const double PixelValueWidth = 72;
    private const double Gap = 10;
    private const double LabelWidth = 40;
    private const double ValueWidth = 58;
    private static readonly Thickness PaperPadding = new(16, 13, 16, 14);
    private static readonly Thickness PixelPadding = new(16, 14, 16, 14);
    // WinUI 中 Transparent 画刷可命中测试（与 null 穿透不同），仅在卡片开启滚动态时赋给 _card 本体。
    private static readonly SolidColorBrush TransparentHitBrush = new(Windows.UI.Color.FromArgb(0, 0, 0, 0));

    // The paper's tail: how far it reaches past the card's side.
    private const double TailReach = 9;
    // Room around the card for its motion and the paper's shadow.
    private const double MotionMargin = 24;

    private readonly Popup _popup;
    private readonly Canvas _stage = new() { IsHitTestVisible = false };
    private readonly Grid _host = new();
    private readonly Grid _plate = new() { VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false };
    private readonly PaperPlate _paper = new();
    // Pinned to the card's corner: ghosts are placed from it.
    private readonly PixelPlate _pixelPlate = new()
    {
        Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
    };
    private readonly Border _card;
    private ScrollViewer _scroller = CreateScroller();
    private StackPanel _body = new();
    private readonly Panel _root;
    private readonly IntPtr _ownerHwnd;
    private IntPtr _popupHwnd;
    private readonly Compositor _compositor;
    private readonly CompositionPropertySet _size;
    private readonly InsetClip _contentClip;
    // The moment playing (M3), and the old content fading out in a switch.
    private UiMoment? _motion;
    private Border? _outgoing;
    // 第二行放不下完整说法、改用短词的任务，和回退成两行的 token 行：卡关闭前不再变回去，
    // 免得说法一换卡就跟着长一行、缩一行。
    private readonly HashSet<string> _shortened = new();
    // 展开为 4 行的回复预览任务 id，挂在卡实例上，500ms 刷新保留，仅 Close() 时清空。
    private readonly HashSet<string> _expandedPreviews = new(StringComparer.Ordinal);
    // 已点击勾选但尚在短暂勾选反馈淡出窗口内的 AckKey，仅 Close() 时清空。
    private readonly HashSet<string> _optimisticAcked = new(StringComparer.Ordinal);
    private readonly List<(Microsoft.UI.Dispatching.DispatcherQueueTimer Timer, string AckKey)> _pendingAckCommits = new();
    // 上次构建时各任务行的状态，用来认出“刚进入等你”，只在这时播一次入场。
    private Dictionary<string, StatusTaskState> _rowStates = new();
    // The texts a Classic refresh is swapping in (M4), with their own margins.
    private readonly List<(FrameworkElement Text, Thickness Margin)> _swapping = new();

    public event Action? CardPointerEntered;
    public event Action? CardPointerExited;
    public event Action<string>? AckRequested;

    private int _generation;
    private int _pressedInteractive;
    private bool _closing;
    private bool _animating;
    private bool _disposed;
    private bool _scrollable;
    private bool DeferringRefresh => _pressedInteractive > 0 || _pendingAckCommits.Count > 0;
    private double? _pendingScrollOffset;
    private ScrollViewer? _scrollRestoreTarget;
    private double _width = CardWidth;
    private static bool _dark;
    // The card being built is paper (Classic): its inks are Classic's tokens.
    private static bool _paperInk;
    private Request? _displayed;
    private Request? _refresh;
    private string? _contentKey;
    private Size _contentSize;
    private Rect _bounds;
    // The card's aim at its bot's centre, in the drawer's DIPs.
    private double _aim;
    private Rect? _stageBounds;
    private double _travelTop;
    private double _travelBottom;
    private int _requests;
    private int _builds;
    private int _measures;
    private int _skips;
    private int _transitions;
    private double _lastShowMs;

    private sealed record Request(
        IReadOnlyList<(StatusCard Card, uint Swatch)> Sections, bool Pixel,
        bool CharacterRight, Rect Anchor, Rect Area, bool ReducedMotion,
        double Scale, bool Dark, string Key, string Identity, HoverCardPanel? Panel);

    internal double DebugDurationScale { get; set; } = 1;

    internal string DiagnosticsSummary =>
        $"requests={_requests} builds={_builds} measures={_measures} skips={_skips} transitions={_transitions} lastShow={_lastShowMs:F2}ms";

    /// inWindow keeps the card inside root's window (the preview harness,
    /// whose prints then show the paper's shadow on its surface).
    public HoverCard(Panel root, bool inWindow = false, IntPtr ownerHwnd = default)
    {
        _root = root;
        _ownerHwnd = ownerHwnd;
        _body.Margin = BodyMargin(pixel: false);
        _scroller.Content = _body;
        _card = new Border
        {
            Child = _scroller,
            Width = CardWidth,
            Padding = CardPadding(pixel: false),
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };
        _card.PointerEntered += OnCardPointerEntered;
        _card.PointerExited += OnCardPointerExited;
        _host.Width = CardWidth;
        _plate.Children.Add(_paper);
        _plate.Children.Add(_pixelPlate);
        _host.Children.Add(_plate);
        _host.Children.Add(_card);
        _stage.Children.Add(_host);
        // The content is clipped to the plate while a switch changes its
        // height; any compositor will do.
        _compositor = CompositionTarget.GetCompositorForCurrentThread();
        _size = _compositor.CreatePropertySet();
        _size.InsertScalar("Height", 1);
        _size.InsertScalar("TargetHeight", 1);
        _contentClip = _compositor.CreateInsetClip();
        using (var clip = _compositor.CreateExpressionAnimation("Max(0, size.TargetHeight - size.Height)"))
        {
            clip.SetReferenceParameter("size", _size);
            _contentClip.StartAnimation("BottomInset", clip);
        }
        ElementCompositionPreview.GetElementVisual(_card).Clip = _contentClip;
        _popup = new Popup
        {
            Child = _stage,
            ShouldConstrainToRootBounds = inWindow,
            IsHitTestVisible = false,
        };
        root.Children.Add(_popup);
    }

    private static ScrollViewer CreateScroller() => new()
    {
        HorizontalScrollMode = ScrollMode.Disabled,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollMode = ScrollMode.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
        ZoomMode = ZoomMode.Disabled,
        IsTabStop = false,
    };

    /// _card.Padding 只保留上下内边距（及 Pixel 左右 2 DIP 像素边框避让），
    /// 水平留白交由 _body.Margin 承载，使 _scroller 铺满卡片内宽，overlay 滚动条落在右侧留白带中不遮挡文字。
    private static Thickness CardPadding(bool pixel)
    {
        var full = pixel ? PixelPadding : PaperPadding;
        var side = pixel ? PixelPlate.Cell : 0;
        return new Thickness(side, full.Top, side, full.Bottom);
    }

    private static Thickness BodyMargin(bool pixel)
    {
        var full = pixel ? PixelPadding : PaperPadding;
        var side = pixel ? PixelPlate.Cell : 0;
        return new Thickness(full.Left - side, 0, full.Right - side, 0);
    }

    /// 全开卡（未关闭时）开启本体命中，支持移入留驻、已阅打勾、回复预览展开与滚轮；
    /// _stage 不设 Background、_plate.IsHitTestVisible = false，保证外围 24 DIP MotionMargin 透明区永不拦截点击；
    /// 关闭动画期间恢复全穿透，避免影响底层窗口。
    private void SetInteractive(bool interactive)
    {
        _popup.IsHitTestVisible = interactive;
        _stage.IsHitTestVisible = interactive;
        _card.IsHitTestVisible = interactive;
        _card.Background = interactive ? TransparentHitBrush : null;
        if (interactive) EnsurePopupNoActivate();
    }

    private void EnsurePopupNoActivate(HashSet<IntPtr>? before = null)
    {
        if (_disposed || !_popup.IsOpen || _popup.ShouldConstrainToRootBounds || _ownerHwnd == IntPtr.Zero) return;
        if (_popupHwnd != IntPtr.Zero && Win32.IsWindow(_popupHwnd))
        {
            Win32.ApplyNoActivate(_popupHwnd);
            return;
        }
        _popupHwnd = IntPtr.Zero;
        var popups = Win32.ProcessPopupWindows(_ownerHwnd);
        if (popups.Count == 0) return;

        if (before is not null)
        {
            foreach (var hwnd in popups)
            {
                if (!before.Contains(hwnd))
                {
                    _popupHwnd = hwnd;
                    Win32.ApplyNoActivate(hwnd);
                    return;
                }
            }
        }

        if (_stageBounds is not { } stage || _displayed is not { } shown) return;
        var origin = new Win32.POINT { X = 0, Y = 0 };
        if (!Win32.ClientToScreen(_ownerHwnd, ref origin)) return;
        var expectedLeft = origin.X + (int)Math.Round(stage.Left * shown.Scale);
        var expectedTop = origin.Y + (int)Math.Round(stage.Top * shown.Scale);
        var expectedWidth = (int)Math.Round(stage.Width * shown.Scale);
        var expectedHeight = (int)Math.Round(stage.Height * shown.Scale);

        foreach (var hwnd in popups)
        {
            if (!Win32.IsWindowVisible(hwnd) || !Win32.GetWindowRect(hwnd, out var rect)) continue;
            var w = rect.Right - rect.Left;
            var h = rect.Bottom - rect.Top;
            if (Math.Abs(rect.Left - expectedLeft) <= 16
                && Math.Abs(rect.Top - expectedTop) <= 16
                && Math.Abs(w - expectedWidth) <= 24
                && Math.Abs(h - expectedHeight) <= 24)
            {
                _popupHwnd = hwnd;
                Win32.ApplyNoActivate(hwnd);
                return;
            }
        }
    }

    private void OnCardPointerEntered(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_disposed && IsOpen) CardPointerEntered?.Invoke();
    }

    private void OnCardPointerExited(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        if (!_disposed && IsOpen) CardPointerExited?.Invoke();
    }

    /// Open and not on its way out.
    public bool IsOpen => _popup.IsOpen && !_closing;

    /// 卡此刻盖住了这个点（抽屉窗口的 DIP）。卡本身不接指针，D5 靠它判断指针停在卡上。
    public bool Covers(Point point) => IsOpen && _bounds.Contains(point);

    /// AGENTISLAND_DEBUG_PIXEL_SCALE=1.25：Pixel 的字号按这个缩放挑，在别的缩放下看 125% 的最坏情况。
    private static readonly double? DebugPixelScale =
        double.TryParse(Environment.GetEnvironmentVariable("AGENTISLAND_DEBUG_PIXEL_SCALE"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var scale) && scale > 0 ? scale : null;

    private static double FontScale(double scale) => DebugPixelScale ?? scale;

    /// The card's content, for the verification snapshot.
    public UIElement Visual => _host;

    /// Saves the card as shown. Its Translation places it in drawer
    /// coordinates, which leaves a rendered bitmap empty, so the snapshot
    /// draws it at the origin for the moment it takes.
    internal async Task SnapshotAsync(string path)
    {
        var translation = _host.Translation;
        _host.Translation = Vector3.Zero;
        try { await Snapshot.SaveAsync(_host, path); }
        finally { _host.Translation = translation; }
    }

    /// anchor and area are in the drawer window's DIPs; characterRight means
    /// the character is to the card's right (drawer on the right edge); pixel
    /// draws the pixel panel instead of the paper.
    /// The transparent popup is a staging area; plate and content move as
    /// one element within it, without moving a native window on every frame.
    public void Show(IReadOnlyList<(StatusCard Card, uint Swatch)> sections, bool pixel, bool characterRight, Rect anchor, Rect area, bool reducedMotion,
        HoverCardPanel? panel = null)
    {
        var started = Stopwatch.GetTimestamp();
        _requests++;
        try
        {
            if (_disposed || _root.XamlRoot is not { } xamlRoot) return;
            if (sections.Count == 0) { Hide(); return; }
            _popup.XamlRoot = xamlRoot;
            var dark = Brand.IsDark();
            var request = new Request(sections.ToArray(), pixel, characterRight, anchor, area, reducedMotion,
                xamlRoot.RasterizationScale, dark,
                HoverCardContentKey.Create(sections, dark, pixel, FontScale(xamlRoot.RasterizationScale), panel, _expandedPreviews, _optimisticAcked),
                string.Join(",", sections.Select(s => (int)s.Card.Provider)), panel);
            if (_displayed is { } before && !SameFrame(before, request)) Hide();
            if (!_popup.IsOpen)
            {
                Open(request);
                return;
            }
            if (_displayed?.Identity != request.Identity)
            {
                Switch(request);
                return;
            }
            if (_closing)
            {
                _closing = false;
                _refresh = request;
                Return(request);
                return;
            }
            if (SamePresentation(_displayed!, request))
            {
                UpdateMetrics(request.Sections.Select(section => section.Card));
                _refresh = null;
                _skips++;
                return;
            }
            if (_animating || DeferringRefresh)
            {
                _refresh = request;
                _skips++;
                return;
            }
            // M4: the same card with new content. Classic glides and swaps
            // what changed.
            if (!request.Pixel && !request.ReducedMotion)
            {
                Refresh(request);
                return;
            }
            Present(request);
            Rest();
        }
        finally { _lastShowMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds; }
    }

    /// animated plays its close (M3); otherwise it goes at once (drags,
    /// menus, a click, the drawer hiding).
    public void Hide(bool animated = false)
    {
        if (!_popup.IsOpen) return;
        if (!animated || _displayed is not { } shown) { Close(); return; }
        if (_closing) return;
        _closing = true;
        _refresh = null;
        SetInteractive(false);
        if (shown.Pixel)
        {
            // The content goes and a ghost at half the card is left at the
            // pointer for a tick, then nothing.
            if (shown.ReducedMotion) { Close(); return; }
            Play(2 * Motion.TickMs, t =>
            {
                if (Motion.Tick(t) >= 1) Ghost(0.5);
            }, Close);
            return;
        }
        // Classic fades and shrinks a little toward the tail; reduced, it fades.
        var opacity = _host.Opacity;
        var scale = _host.Scale.X;
        var reduced = shown.ReducedMotion;
        Play(reduced ? 83 : 167, t =>
        {
            _host.Opacity = (float)(opacity * (1 - (reduced ? Motion.Linear(t / 83) : Motion.In(t / 167))));
            if (!reduced) _host.Scale = Uniform(Lerp(scale, 0.96, Motion.In(t / 167)));
        }, Close);
    }

    private static bool SameFrame(Request a, Request b) =>
        a.CharacterRight == b.CharacterRight && a.Scale == b.Scale && a.Area == b.Area
        && a.ReducedMotion == b.ReducedMotion;

    private static bool SamePresentation(Request a, Request b) =>
        a.Key == b.Key && a.Anchor == b.Anchor && SameFrame(a, b);

    private void Present(Request request, bool resetScroll = false, double? restoreScrollOffset = null)
    {
        _pixelPlate.Visibility = request.Pixel ? Visibility.Visible : Visibility.Collapsed;
        _paper.Visibility = request.Pixel ? Visibility.Collapsed : Visibility.Visible;
        var sameIdentity = _displayed?.Identity == request.Identity;
        var room = Room(request);
        if (_contentKey != request.Key || _room != room)
        {
            var savedOffset = restoreScrollOffset ?? (!resetScroll && sameIdentity ? CurrentScrollOffset() : 0);
            CancelPendingScrollRestore();
            _dark = request.Dark;
            _paperInk = !request.Pixel;
            var cardPadding = CardPadding(request.Pixel);
            _card.Padding = cardPadding;
            _body.Margin = BodyMargin(request.Pixel);
            Build(request);
            _room = room;
            _builds++;
            // 两步精确测量：_body 携带水平 Margin，可用宽度传 _scroller 内宽（_width - cardPadding 左右），
            // Measure 自动扣除水平 Margin 后按实际列宽排版；上下 Margin 为 0，DesiredSize.Height 即内容自然高。
            var scrollerWidth = Math.Max(0, _width - cardPadding.Left - cardPadding.Right);
            _body.Measure(new Size(scrollerWidth, double.PositiveInfinity));
            var heightResult = HoverCardLayout.ResolveHeight(_body.DesiredSize.Height, cardPadding.Top, cardPadding.Bottom, request.Area.Height);
            _scrollable = heightResult.Scrollable;
            _scroller.VerticalScrollMode = _scrollable ? ScrollMode.Auto : ScrollMode.Disabled;
            _scroller.VerticalScrollBarVisibility = _scrollable ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
            // 非滚动态不硬锁 _scroller / _card 高度，保证 Classic M4 收缩动画自然过渡；仅滚动态锁视口与卡片高度。
            _scroller.Height = _scrollable ? heightResult.ViewportHeight : double.NaN;
            _card.Width = _host.Width = _width;
            _card.Height = _scrollable ? heightResult.CardHeight : double.NaN;
            _host.Height = _plate.Height = heightResult.CardHeight;
            _contentSize = new Size(_width, heightResult.CardHeight);
            _measures++;
            _contentKey = request.Key;
            _size.InsertScalar("TargetHeight", (float)Math.Max(1, heightResult.CardHeight));
            if (!_scrollable || resetScroll || !sameIdentity || savedOffset <= 0)
            {
                _scroller.ChangeView(null, 0, null, disableAnimation: true);
            }
            else
            {
                ScheduleScrollRestore(_scroller, savedOffset);
            }
        }
        else if (resetScroll)
        {
            CancelPendingScrollRestore();
            _scroller.ChangeView(null, 0, null, disableAnimation: true);
        }
        SetInteractive(_popup.IsOpen && !_closing);
        var aim = _aim = request.Anchor.Y + request.Anchor.Height / 2;
        var top = HoverCardLayout.ClampTop(aim, _contentSize.Height, request.Area.Top, request.Area.Bottom);
        var preferredLeft = request.CharacterRight ? request.Anchor.Left - Gap - _width : request.Anchor.Right + Gap;
        var left = HoverCardLayout.ClampLeft(preferredLeft, _width, request.Area.Left, request.Area.Right);
        _bounds = new Rect(Pixels.Snap(left, request.Scale), Pixels.Snap(top, request.Scale), _width, _contentSize.Height);
        _travelTop = Math.Min(_bounds.Top, _popup.IsOpen ? _travelTop : _bounds.Top);
        _travelBottom = Math.Max(_bounds.Bottom, _popup.IsOpen ? _travelBottom : _bounds.Bottom);
        ExtendStage(new Rect(_bounds.Left, _travelTop, _width, _travelBottom - _travelTop), request);
        // Classic grows and shrinks about the tail's tip.
        var tip = request.Sections.Count == 1 && !request.Pixel ? TailReach : 0;
        _host.CenterPoint = new Vector3((float)(request.CharacterRight ? _width + tip : -tip),
            (float)Math.Clamp(aim - _bounds.Top, 0, _bounds.Height), 0);
        _displayed = request;
        DrawRest(request);
    }

    private double CurrentScrollOffset() => _pendingScrollOffset ?? (_scrollable ? _scroller.VerticalOffset : 0);

    private void ScheduleScrollRestore(ScrollViewer scroller, double offset)
    {
        CancelPendingScrollRestore();
        _pendingScrollOffset = offset;
        _scrollRestoreTarget = scroller;
        if (scroller.ScrollableHeight > 0)
        {
            ApplyPendingScrollRestore();
            return;
        }
        scroller.LayoutUpdated += OnScrollRestoreLayoutUpdated;
        scroller.ViewChanged += OnScrollRestoreViewChanged;
    }

    private void OnScrollRestoreLayoutUpdated(object? sender, object e)
    {
        if (_disposed || _scrollRestoreTarget is not { } scroller || !ReferenceEquals(_scroller, scroller) || !_scrollable)
        {
            CancelPendingScrollRestore();
            return;
        }
        if (scroller.ScrollableHeight > 0)
        {
            ApplyPendingScrollRestore();
        }
        else if (scroller.ExtentHeight > 0)
        {
            // 已完成首次布局但无可滚动高度，及时解绑避免残留监听。
            CancelPendingScrollRestore();
        }
    }

    private void OnScrollRestoreViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        // 用户在恢复生效前已主动滚轮，放弃恢复旧偏移避免把视图拉回。
        if (_scrollRestoreTarget is { } scroller && scroller.VerticalOffset > 0.5)
        {
            CancelPendingScrollRestore();
        }
    }

    private void ApplyPendingScrollRestore()
    {
        var scroller = _scrollRestoreTarget;
        var offset = _pendingScrollOffset;
        CancelPendingScrollRestore();
        if (scroller is null || offset is null || _disposed || !ReferenceEquals(_scroller, scroller) || !_scrollable) return;
        scroller.ChangeView(null, Math.Min(offset.Value, scroller.ScrollableHeight), null, disableAnimation: true);
    }

    private void CancelPendingScrollRestore()
    {
        if (_scrollRestoreTarget is { } scroller)
        {
            scroller.LayoutUpdated -= OnScrollRestoreLayoutUpdated;
            scroller.ViewChanged -= OnScrollRestoreViewChanged;
            _scrollRestoreTarget = null;
        }
        _pendingScrollOffset = null;
    }

    /// The plate at the card's own size, aimed at its bot.
    private void DrawRest(Request request)
    {
        var aim = _aim - _bounds.Top;
        if (request.Pixel) DrawPlate(request, _width, _contentSize.Height, aim);
        else DrawPaper(request, _contentSize.Height, aim, request.Sections.Count == 1 ? TailReach : 0);
        _pixelPlate.RenderTransform = null;
    }

    // The paper as last drawn: its height and tail reach, for a switch.
    private double _plateHeight;
    private double _reach;

    /// One character's card has a tail aimed at it; the all-characters card
    /// points nowhere (no reach). aim is from the plate's top.
    private void DrawPaper(Request request, double height, double aim, double reach)
    {
        _plateHeight = height;
        _reach = reach;
        _paper.Set(_width, height, radius: 16, halfBase: 10, reach: reach, pointLeft: !request.CharacterRight,
            tailY: reach > 0.01 ? aim : null, ClassicTokens.Get("Paper", request.Dark), ClassicTokens.Get("Hairline", request.Dark));
    }

    /// One character's card is outlined in its colour and points at it; the
    /// all-characters card is neutral and points nowhere. aim is from the
    /// plate's top.
    private void DrawPlate(Request request, double width, double height, double aim)
    {
        var single = request.Sections.Count == 1;
        var outline = single
            ? Brand.Rgb(request.Sections[0].Swatch)
            : Brand.Rgb(request.Dark ? 0x5A5B66u : 0x2B2B33u);
        _pixelPlate.Set(width, height, outline, PixelFill(request.Dark),
            pointLeft: !request.CharacterRight, pointerY: single ? aim : null);
    }

    /// A pixel ghost: the plate at a share of the card's size and no content,
    /// grown from the pointer, on the edge facing the bot and centred on it.
    /// Never under three cells a side, so its corners still draw.
    private void Ghost(double share)
    {
        if (_displayed is not { } shown) return;
        _card.Visibility = Visibility.Collapsed;
        var cell = PixelPlate.Cell;
        var width = Math.Max(3 * cell, Motion.Cell(_width * share));
        var height = Math.Max(3 * cell, Motion.Cell(_contentSize.Height * share));
        var aim = _aim - _bounds.Top;
        var x = shown.CharacterRight ? _width - width : 0;
        var y = Math.Clamp(Motion.Cell(aim - height / 2), 0, Math.Max(0, _contentSize.Height - height));
        DrawPlate(shown, width, height, aim - y);
        _pixelPlate.RenderTransform = new TranslateTransform { X = x, Y = y };
    }

    /// The card whole, with its content.
    private void Whole()
    {
        _card.Visibility = Visibility.Visible;
        _host.Opacity = 1;
        if (_displayed is { } shown) DrawRest(shown);
    }

    /// The content as it is, lifted onto a layer of its own to fade out while
    /// new content is built in its place.
    private Border Detach()
    {
        CancelPendingScrollRestore();
        if (_outgoing is { } previous) Drop(previous);
        var oldScroller = _scroller;
        oldScroller.IsHitTestVisible = false;
        oldScroller.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
        _body = new StackPanel();
        _scroller = CreateScroller();
        _scroller.Content = _body;
        _card.Child = _scroller;
        var layer = new Border
        {
            Child = oldScroller,
            Width = _width,
            Height = _scrollable ? _contentSize.Height : double.NaN,
            Padding = _card.Padding,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
        };
        _host.Children.Add(layer);
        _contentKey = null;
        return _outgoing = layer;
    }

    private void Drop(Border layer)
    {
        _host.Children.Remove(layer);
        if (layer.Child is ScrollViewer scroller) scroller.Content = null;
        layer.Child = null;
        if (_outgoing == layer) _outgoing = null;
    }

    /// The pixel panels' paper: warm white, or a deep ink in dark mode.
    internal static Windows.UI.Color PixelFill(bool dark) => Brand.Rgb(dark ? 0x1F2027u : 0xFFFDF7u);

    private void ExtendStage(Rect bounds, Request request, bool shrink = false)
    {
        var left = Math.Max(request.Area.Left, bounds.Left - MotionMargin);
        var top = Math.Max(request.Area.Top, bounds.Top - MotionMargin);
        var right = Math.Min(request.Area.Right, bounds.Right + MotionMargin);
        var bottom = Math.Max(top + bounds.Height, Math.Min(request.Area.Bottom, bounds.Bottom + MotionMargin));
        if (!shrink && _stageBounds is { } old)
        {
            left = Math.Min(left, old.Left);
            top = Math.Min(top, old.Top);
            right = Math.Max(right, old.Right);
            bottom = Math.Max(bottom, old.Bottom);
        }
        left = Pixels.Snap(left, request.Scale);
        top = Pixels.Snap(top, request.Scale);
        var stage = new Rect(left, top, Math.Max(_width, right - left), Math.Max(bounds.Height, bottom - top));
        if (_stageBounds == stage) return;
        _stageBounds = stage;
        _stage.Width = stage.Width;
        _stage.Height = stage.Height;
        // Translation remains in drawer coordinates. Moving the stage origin
        // and applying its inverse here preserves an in-flight card's position.
        Canvas.SetLeft(_host, -stage.Left);
        Canvas.SetTop(_host, -stage.Top);
        _popup.HorizontalOffset = stage.Left;
        _popup.VerticalOffset = stage.Top;
    }

    private Vector3 Target => new((float)_bounds.Left, (float)_bounds.Top, 0);

    private void Rest(bool shrinkStage = true)
    {
        _motion?.Stop();
        _motion = null;
        EndLeaving();
        if (_outgoing is { } layer) Drop(layer);
        // A refresh cut short (a close, a switch) leaves its texts mid-swap;
        // the same content shown again isn't rebuilt.
        foreach (var (text, margin) in _swapping)
        {
            text.Margin = margin;
            text.Clip = null;
            text.Opacity = 1;
            text.Translation = Vector3.Zero;
        }
        _swapping.Clear();
        _card.Height = _scrollable ? _contentSize.Height : double.NaN;
        _host.Height = _plate.Height = _contentSize.Height;
        _host.Opacity = 1;
        _host.Scale = Vector3.One;
        _host.Translation = Target;
        _card.Opacity = 1;
        _card.Visibility = Visibility.Visible;
        if (_displayed is { } shown)
        {
            DrawRest(shown);
            // 动画落定后收缩 _stageBounds 到当前卡片紧贴范围，避免历史并集残留幽灵空白区；
            // 跨宽切卡（SwitchWidth）起手归位时传 shrinkStage: false，避免截断正在淡出的旧卡。
            if (shrinkStage && _popup.IsOpen && !_closing) ExtendStage(_bounds, shown, shrink: true);
        }
        SetInteractive(_popup.IsOpen && !_closing);
        SettleHeight();
        _travelTop = _bounds.Top;
        _travelBottom = _bounds.Bottom;
    }

    private void ReapplyCurrent()
    {
        if (_disposed || !IsOpen || (_refresh ?? _displayed) is not { } shown) return;
        var nextKey = HoverCardContentKey.Create(
            shown.Sections, shown.Dark, shown.Pixel, FontScale(shown.Scale), shown.Panel, _expandedPreviews, _optimisticAcked);
        var next = shown with { Key = nextKey };
        if (_animating || _pendingAckCommits.Count > 0)
        {
            _refresh = next;
            return;
        }
        _refresh = null;
        Present(next, resetScroll: false);
        Rest();
    }

    private void FlushDeferredRefreshIfIdle()
    {
        if (_disposed || !IsOpen || _animating || DeferringRefresh || _refresh is null) return;
        _root.DispatcherQueue?.TryEnqueue(FlushDeferredRefreshNow);
    }

    private void FlushDeferredRefreshNow()
    {
        if (_disposed || !IsOpen || _animating || DeferringRefresh || _refresh is not { } refresh) return;
        _refresh = null;
        Present(refresh, resetScroll: false);
        Rest();
    }

    private void FlushPendingAckCommits()
    {
        if (_pendingAckCommits.Count == 0) return;
        var pending = _pendingAckCommits.ToList();
        _pendingAckCommits.Clear();
        foreach (var (timer, ackKey) in pending)
        {
            timer.Stop();
            AckRequested?.Invoke(ackKey);
        }
    }

    private void Close()
    {
        _generation++;
        FlushPendingAckCommits();
        CancelPendingScrollRestore();
        _popup.IsOpen = false;
        _popupHwnd = IntPtr.Zero;
        _pressedInteractive = 0;
        _scrollable = false;
        SetInteractive(false);
        _scroller.ChangeView(null, 0, null, disableAnimation: true);
        // 标记动画（和减少动效的开关）只在构建时启动：关掉以后再打开同样的内容也要重建。
        _contentKey = null;
        _shortened.Clear();
        _expandedPreviews.Clear();
        _optimisticAcked.Clear();
        _metricsBelow.Clear();
        _metricParts.Clear();
        _rowStates = new();
        StopMarkers();
        Rest();
        _closing = _animating = false;
        _refresh = null;
        _stageBounds = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        Close();
        _disposed = true;
        _card.PointerEntered -= OnCardPointerEntered;
        _card.PointerExited -= OnCardPointerExited;
        _popup.Child = null;
        _root.Children.Remove(_popup);
        ElementCompositionPreview.GetElementVisual(_card).Clip = null;
        _contentClip.Dispose();
        _size.Dispose();
    }
}
