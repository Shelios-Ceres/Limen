using AgentIsland.Model;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace AgentIsland.WinUI.Shell;

/// 2-DIP 精确像素网格电池条（纯轻量 Canvas + Rectangle，零 Path/GeometryGroup）：
/// 默认 10 格（每格 4×6 DIP、格间距 2 DIP、内部宽 58 DIP、边框+内边距各 2 DIP → 主体 66×14 DIP，
/// 右侧正极凸起 2×6 DIP 位于 x=66, y=4 → 总尺寸 68×14 DIP）。
internal sealed class PixelBattery : Canvas, IQuotaBar
{
    private const double Cell = PixelPlate.Cell; // 2 DIP
    private const double BarWidth = 2 * Cell;    // 4 DIP
    private const double BarHeight = 3 * Cell;   // 6 DIP
    private const double BarGap = Cell;          // 2 DIP
    private const double BarStep = BarWidth + BarGap; // 6 DIP

    private readonly int _cells;
    private readonly Rectangle[] _frame;
    private readonly Rectangle[] _bars;
    private int? _filled;
    private double _share;
    private bool _warn;
    private UiMoment? _count;

    public PixelBattery(int cells = 10)
    {
        _cells = Math.Max(1, cells);
        var innerW = _cells * BarWidth + (_cells - 1) * BarGap;
        var bodyW = innerW + 4 * Cell; // 左右各 2 DIP 边框 + 2 DIP 内边距
        Width = bodyW + Cell;          // 右侧 2 DIP 正极凸起
        Height = 7 * Cell;             // 14 DIP
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;

        // 阶梯外框 4 条 Rectangle + 右侧正极凸起 1 条 Rectangle（四角缩进 2 DIP）
        _frame = new[]
        {
            RectAt(Cell, 0, bodyW - 2 * Cell, Cell),           // 上边
            RectAt(Cell, 6 * Cell, bodyW - 2 * Cell, Cell),    // 下边
            RectAt(0, Cell, Cell, 5 * Cell),                   // 左边
            RectAt(bodyW - Cell, Cell, Cell, 5 * Cell),        // 右边
            RectAt(bodyW, 2 * Cell, Cell, 3 * Cell),           // 右侧正极凸起
        };
        foreach (var part in _frame) Children.Add(part);

        _bars = new Rectangle[_cells];
        for (var i = 0; i < _cells; i++)
        {
            var bar = RectAt(2 * Cell + i * BarStep, 2 * Cell, BarWidth, BarHeight);
            _bars[i] = bar;
            Children.Add(bar);
        }

        Unloaded += (_, _) => _count?.Stop();
    }

    public void Set(double? ratio, Color color, bool warn, bool dark, Action<double, bool>? follow = null) =>
        Set(ratio, color, warn, dark, stale: false, follow);

    public void Set(double? ratio, Color color, bool warn, bool dark, bool stale, Action<double, bool>? follow = null)
    {
        _count?.Stop();
        double? safe = ratio is { } raw && !double.IsNaN(raw) ? Math.Clamp(raw, 0, 1) : null;
        var to = QuotaBatteryMath.FilledCells(safe, _cells);
        var final = safe ?? 0;
        Opacity = safe is null ? 0.5 : stale ? 0.62 : 1.0;

        if (_filled is not { } from || from == to || Motion.ReducedMotion || !IsLoaded)
        {
            Paint(to, color, warn, dark);
            _filled = to;
            _share = final;
            _warn = warn;
            follow?.Invoke(final, warn);
            return;
        }

        var line = QuotaCount.Line((double)from / _cells, final, _warn, warn);
        var step = (int)Math.Ceiling(Math.Abs(to - from) / 4.0);
        var ticks = (int)Math.Ceiling(Math.Abs(to - from) / (double)step);
        var sign = Math.Sign(to - from);
        var start = _share;
        _count = UiMoment.Play(ticks * Motion.TickMs, t =>
        {
            var k = Math.Min(Motion.Tick(t), ticks);
            var blocks = k >= ticks ? to : from + sign * k * step;
            var share = (double)blocks / _cells;
            var past = line is { } at && (sign > 0 ? share >= at : share <= at);
            var shownWarn = line is null ? warn : past ? warn : !warn;
            Paint(blocks, color, shownWarn, dark);
            _filled = blocks;
            _share = k == 0 ? start : k >= ticks ? final : share;
            follow?.Invoke(_share, shownWarn);
        });
        _warn = warn;
    }

    private void Paint(int filled, Color color, bool warn, bool dark)
    {
        var critical = PixelTokens.Get("Critical", dark);
        var frameInk = warn ? critical : PixelTokens.Get("Line", dark);
        var fillInk = warn ? critical : color;
        var frameBrush = new SolidColorBrush(frameInk);
        var fillBrush = new SolidColorBrush(fillInk);
        var trackBrush = new SolidColorBrush(Color.FromArgb((byte)(dark ? 0x40 : 0x2E), fillInk.R, fillInk.G, fillInk.B));

        foreach (var part in _frame) part.Fill = frameBrush;
        for (var i = 0; i < _cells; i++) _bars[i].Fill = i < filled ? fillBrush : trackBrush;
    }

    private static Rectangle RectAt(double left, double top, double width, double height)
    {
        var rect = new Rectangle { Width = width, Height = height };
        SetLeft(rect, left);
        SetTop(rect, top);
        return rect;
    }
}

/// 圆角 Fluent 电池条（主体 62×14 DIP + 右侧正极凸起 2.5×5 DIP，总宽 65.5×14 DIP）。
internal sealed class ClassicBattery : StackPanel, IQuotaBar
{
    private const double BodyWidth = 62.0;
    private const double BodyHeight = 14.0;
    private const double BorderSize = 1.4;
    private const double InnerPadding = 1.6;
    private const double InnerMaxWidth = BodyWidth - 2 * BorderSize - 2 * InnerPadding; // 56 DIP

    private readonly Border _body;
    private readonly Grid _track;
    private readonly Border _fill;
    private readonly Border _cap;
    private double? _shown;
    private Color _ink;
    private bool _warn;
    private UiMoment? _count;

    public ClassicBattery()
    {
        Orientation = Orientation.Horizontal;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;

        _fill = new Border
        {
            CornerRadius = new CornerRadius(1.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
        };
        _track = new Grid
        {
            CornerRadius = new CornerRadius(1.5),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        _track.Children.Add(_fill);

        _body = new Border
        {
            Width = BodyWidth,
            Height = BodyHeight,
            BorderThickness = new Thickness(BorderSize),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(InnerPadding),
            VerticalAlignment = VerticalAlignment.Center,
            Child = _track,
        };
        _cap = new Border
        {
            Width = 2.5,
            Height = 5,
            CornerRadius = new CornerRadius(0, 1.2, 1.2, 0),
            Margin = new Thickness(1, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        Children.Add(_body);
        Children.Add(_cap);
        Unloaded += (_, _) => _count?.Stop();
    }

    public void Set(double? ratio, Color color, bool warn, bool dark, Action<double, bool>? follow = null) =>
        Set(ratio, color, warn, dark, stale: false, follow);

    public void Set(double? ratio, Color color, bool warn, bool dark, bool stale, Action<double, bool>? follow = null)
    {
        _count?.Stop();
        double? safe = ratio is { } raw && !double.IsNaN(raw) ? Math.Clamp(raw, 0, 1) : null;
        var to = safe ?? 0;
        var critical = ClassicTokens.Get("Critical", dark);
        var ink = warn ? critical : color;
        Opacity = safe is null ? 0.45 : stale ? 0.65 : 1.0;

        if (_shown is not { } from || Math.Abs(from - to) < 0.0005 || Motion.ReducedMotion || !IsLoaded)
        {
            Paint(safe, ink, warn, dark);
            _shown = to;
            _warn = warn;
            follow?.Invoke(to, warn);
            return;
        }

        var line = QuotaCount.Line(from, to, _warn, warn);
        var was = _ink;
        double? crossed = null;
        _count = UiMoment.Play(line is null ? 500 : 667, t =>
        {
            var share = from + (to - from) * Motion.Out(Math.Min(t, 500) / 500);
            var past = line is { } at && (to > from ? share >= at : share <= at);
            if (past && crossed is null) crossed = t;
            var shownWarn = line is null ? warn : past ? warn : !warn;
            var blend = crossed is { } since ? Motion.Linear((t - since) / 167) : line is null ? 1 : 0;
            Paint(share, QuotaCount.Mix(was, ink, blend), shownWarn, dark);
            _shown = share;
            follow?.Invoke(share, shownWarn);
        }, () =>
        {
            Paint(safe, ink, warn, dark);
            _shown = to;
            follow?.Invoke(to, warn);
        });
        _warn = warn;
    }

    private void Paint(double? ratio, Color ink, bool warn, bool dark)
    {
        _ink = ink;
        var frameInk = warn ? ClassicTokens.Get("Critical", dark) : ClassicTokens.Get("Text3", dark);
        var frameBrush = new SolidColorBrush(frameInk);
        _body.BorderBrush = frameBrush;
        _cap.Background = frameBrush;
        _fill.Background = new SolidColorBrush(ink);
        _track.Background = new SolidColorBrush(Color.FromArgb((byte)(dark ? 0x40 : 0x2E), ink.R, ink.G, ink.B));

        var fillWidth = QuotaBatteryMath.ClassicFillWidth(ratio, InnerMaxWidth);
        _fill.Visibility = fillWidth > 0 ? Visibility.Visible : Visibility.Collapsed;
        _fill.Width = fillWidth;
    }
}
